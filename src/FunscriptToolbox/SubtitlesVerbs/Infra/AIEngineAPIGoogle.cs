using FunscriptToolbox.Properties;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <remarks>The transcription models (ex. 'gemini-3.5-transcribe', another API): see AIEngineAPIGoogle.Transcribe.cs.</remarks>
    [ConfigDoc("Google's Gemini API (https://generativelanguage.googleapis.com/v1beta): audio, images, thinking, batch mode (half price). Also the transcription models (ex. 'gemini-3.5-transcribe').",
        Advice = "The best choice for the audio steps: Google receives the audio as is (Poe can shorten the silences, which breaks the timings).")]
    public partial class AIEngineAPIGoogle : AIEngineAPI
    {
        private const string PROHIBITED_CONTENT = "PROHIBITED_CONTENT";
        public override string ToolName { get; } = "Google-API";

        // (the list of the models: free; the key in 'x-goog-api-key', like the transcription model)
        internal override HttpRequestMessage CreateKeyCheckRequest(string key)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, "models?pageSize=1"));
            request.Headers.TryAddWithoutValidation("x-goog-api-key", key);
            return request;
        }

        [ConfigDoc("Sends the requests to the batch queue of Google instead of waiting for each answer: cheaper (see UseBatchModeSaving), but the answers can take minutes (sometimes hours) to come back.",
            Advice = "true for the scenes that can wait (the default workflows). Set it to false to remove the wait time (but without the cost saving). Must be false for the transcription models (no batch).")]
        [JsonProperty(Order = 30)]
        public bool UseBatchMode { get; set; } = true;

        [ConfigDoc("The cost multiplier when UseBatchMode is true (0.5 = half price), for the costs shown (only an estimate).")]
        [JsonProperty(Order = 31)]
        public double UseBatchModeSaving { get; set; } = 0.5;

        [ConfigDoc("When Google refuses a request with images (PROHIBITED_CONTENT), each image is tested alone, the ones refused are removed, and the request is sent again. Each test: one image, with the RequestBodyExtension of this engine (the same safety settings, thinking and image resolution as the real request), its answer cut at 16 tokens (thinking included: the refusal is decided on the request, before the answer).",
            Advice = "Leave true: otherwise, one refused image blocks the whole batch.")]
        [JsonProperty(Order = 32)]
        public bool ValidateImagesOnProbititedResponse { get; set; } = true;

        [ConfigDoc("The model that tests the images one by one (see ValidateImagesOnProbititedResponse), ex. a cheaper one. Empty: the Model of this engine. The costs shown for the tests use the prices of this engine.",
            Advice = "A model of the same family as Model, that accepts the RequestBodyExtension of this engine (ex. its thinking level): the images it refuses must be the ones Model refuses.")]
        [JsonProperty(Order = 33)]
        public string ValidateImagesModel { get; set; }

        /// <summary>
        /// The answer of a test of an image is cut there (thinking included): only its refusal counts (PROHIBITED_CONTENT, decided on the request,
        /// before the answer). Without it, a test of a 'Yes' / 'No' could think for hundreds of tokens (seen: ~500 by image, up to ~4000).
        /// </summary>
        private const int ValidateImageMaxOutputTokens = 16;

        /// <summary>
        /// The request that tests one image: the RequestBodyExtension of the engine (the same safety settings, thinking and image resolution
        /// as the real request), the question with the image (ValidateImageRequest.json), the answer cut at ValidateImageMaxOutputTokens.
        /// </summary>
        private JObject CreateValidateImageRequestBody(AIRequestPartImage part)
        {
            var body = this.RequestBodyExtension == null ? new JObject() : JObject.FromObject(this.RequestBodyExtension);
            body.Merge(
                JObject.Parse(Resources.ValidateImageRequest.Replace("[IMAGE_BASE64_DATA]", Convert.ToBase64String(part.Content))),
                new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
            var generationConfig = body["generationConfig"] as JObject ?? new JObject();
            generationConfig["maxOutputTokens"] = ValidateImageMaxOutputTokens;
            body["generationConfig"] = generationConfig;
            return body;
        }

        [ConfigDoc("Debug: writes each answer of the polling of a batch in the log.", Advice = "Leave false.")]
        [JsonProperty(Order = 34)]
        public bool DebugBatchPollingResponse { get; set; }

        /// <summary>The model of the tests of the images (ValidateImagesModel, or the Model of the engine when it's empty).</summary>
        private string ValidationModel => string.IsNullOrWhiteSpace(this.ValidateImagesModel) ? this.Model : this.ValidateImagesModel.Trim();

        /// <summary>The key of an image in WorkInProgressSubtitles.ImageTestVerdicts: the model of the test and the SHA-256 of the image (null: no content).</summary>
        private string GetImageVerdictKey(AIRequestPartImage part)
            => part.Content == null ? null : $"{ValidationModel}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(part.Content))}";

        /// <summary>What the test of this image answered before (true: refused alone, false: accepted alone), or null: never tested.</summary>
        private bool? GetKnownImageVerdict(SubtitleGeneratorContext context, AIRequestPartImage part)
        {
            var key = GetImageVerdictKey(part);
            return key != null && context.WIP.ImageTestVerdicts.TryGetValue(key, out var isRefused) ? isRefused : null;
        }

        private void RememberImageVerdict(SubtitleGeneratorContext context, AIRequestPartImage part, bool isRefused)
        {
            var key = GetImageVerdictKey(part);
            if (key != null)
                context.WIP.ImageTestVerdicts[key] = isRefused;
        }

        /// <summary>
        /// The request without the images refused before (see WorkInProgressSubtitles.ImageTestVerdicts), replaced by 'IMAGE_UNAVAILABLE'
        /// like after a test: they are not sent again (a request sent again after a refusal, ex. 'Send it again', 'Resume scene'). The same
        /// request when there are none.
        /// </summary>
        private AIRequest LeaveOutImagesRefusedBefore(SubtitleGeneratorContext context, AIRequest request)
        {
            var refusedBefore = request.SystemParts.Concat(request.UserParts).OfType<AIRequestPartImage>()
                .Where(p => GetKnownImageVerdict(context, p) == true)
                .ToHashSet();
            if (refusedBefore.Count == 0)
                return request;
            context.WriteInfo($"Request #{request.Number}: {refusedBefore.Count} image(s) refused before by Google (tested with '{ValidationModel}') left out: " +
                string.Join(", ", refusedBefore.Select(p => $"'{p.FileName}' [{context.WIP.TimelineMap.ConvertToPartSpecificFileIndexAndTime(p.ExtractTime)}]")) + ".");
            AIRequestPart LeaveOut(AIRequestPart part)
                => part is AIRequestPartImage image && refusedBefore.Contains(image)
                    ? new AIRequestPartText(part.Section, "IMAGE_UNAVAILABLE", part.AssociatedDataType)
                    : part;
            return new AIRequest(
                request.ProcessStartTime,
                request.Number,
                request.TaskId,
                request.ItemsIncluded,
                request.SystemParts.Select(LeaveOut),
                request.UserParts.Select(LeaveOut),
                request.MetadataAlwaysProduced,
                request.UpdateMessage,
                request.StartOffset);
        }

        /// <summary>The costs of the tests of the images (the same as before when the model is the one of the engine).</summary>
        private string ValidationEngineIdentifier => $"{EngineIdentifierWithoutModel}|{ValidationModel}{(UseBatchMode ? "+Batch" : "+Stream")}+ValidateImage";

        protected override double CostSaving => UseBatchMode ? UseBatchModeSaving : 1.0;
        public override string EngineIdentifier => base.EngineIdentifier + (UseBatchMode ? "+Batch" : "+Stream");
        internal override bool CanSendSeveralRequests => this.UseBatchMode;

        public override AIResponse[] Execute(
            SubtitleGeneratorContext context,
            AIRequest[] requests)
        {
            if (requests == null || requests.Length == 0)
            {
                return Array.Empty<AIResponse>();
            }

            if (!this.UseBatchMode && requests.Length > 1)
            {
                throw new NotSupportedException("Multiple requests in IndependentMode are only supported when UseBatchMode is true.");
            }

            using var localResourceLock = AcquireLocalResourceLockIfNeeded(context);

            // (the images refused before by a test, see ValidateImagesOnProbititedResponse: not sent again)
            requests = requests.Select(r => LeaveOutImagesRefusedBefore(context, r)).ToArray();

            try
            {
                using var client = new HttpClient();
                client.DefaultRequestHeaders.Add("user-agent", "Mozilla/5.0 (Windows NT 6.1) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/41.0.2228.0 Safari/537.36");
                client.DefaultRequestHeaders.TryAddWithoutValidation("Content-Type", "application/json; charset=UTF-8");
                client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
                client.BaseAddress = new Uri(this.BaseAddress.EndsWith("/") ? this.BaseAddress : this.BaseAddress + "/");
                client.Timeout = this.TimeOut;

                foreach (var req in requests)
                {
                    var reqPrefix = req.GetVerbosePrefix();
                    context.CreateVerboseTextFile($"{reqPrefix}-Req.txt", $"Base Adress: {this.BaseAddress}\nModel: {this.Model}\n\n{req.FullPrompt}", req.ProcessStartTime);
                    PauseIfEnabled(context, this.PauseBeforeSendingRequest, req.FullPrompt);
                }

                return this.UseBatchMode
                    ? ProcessBatchResponses(context, client, requests, TaskScope.Current)
                    : RunStoppable(context, client, () => new[] { ProcessStreamingResponse(context, client, requests[0], requests[0].GetVerbosePrefix()) });
            }
            catch (AggregateException ex)
            {
                context.WriteLog(ex.ToString());
                throw AIEngineAPIException.FromAggregateException(ex, this.EngineIdentifier);
            }
            catch (HttpRequestException ex)
            {
                context.WriteLog(ex.ToString());
                throw AIEngineAPIException.FromHttpRequestException(ex, this.EngineIdentifier);
            }
        }

        private dynamic CreateRequestBody(AIRequest request)
        {
            dynamic requestBody = base.CreateRequestBodyWithExtension();

            if (request.SystemParts.Any())
            {
                requestBody.systemInstruction = new
                {
                    parts = request.SystemParts.Where(IsSupported).Select(ConvertPart).ToArray()
                };
            }
            if (request.UserParts.Any())
            {
                requestBody.contents = new
                {
                    role = "user",
                    parts = request.UserParts.Where(IsSupported).Select(ConvertPart).ToArray()
                };
            }
            return requestBody;
        }

        private static dynamic ConvertPart(AIRequestPart part)
        {
            if (part is AIRequestPartAudio partAudio)
            {
                return new
                {
                    inlineData = new
                    {
                        mimeType = "audio/wav",
                        data = Convert.ToBase64String(partAudio.Content)
                    }
                };
            }
            else if (part is AIRequestPartImage partImage)
            {
                return new
                {
                    inlineData = new
                    {
                        mimeType = "image/jpeg",
                        data = Convert.ToBase64String(partImage.Content)
                    }
                };
            }
            else if (part is AIRequestPartText partText)
            {
                return new
                {
                    text = partText.Content
                };
            }
            else
            {
                throw new NotSupportedException();
            }
        }

        private sealed class BatchExecutionResult
        {
            public GoogleInlinedResponseLayer2[] InlinedResponses { get; set; }
            public TimeSpan TotalElapsed { get; set; }
            public TimeSpan PendingElapsed { get; set; }
            public TimeSpan RunningElapsed { get; set; }
        }

        private BatchExecutionResult ExecuteBatch(
            SubtitleGeneratorContext context,
            HttpClient client,
            string batchJsonPrefix,
            AIRequest firstRequest,
            (string Key, object RequestBody)[] batchItems,
            ITaskNode requestNode,
            bool isFollowUpBatch,
            string displayName = "my-batch",
            string model = null)
        {
            // (null: the Model of the engine; ex. the tests of the images: ValidationModel)
            model ??= this.Model;
            Timer waitingTimer = null;

            try
            {
                var watch = Stopwatch.StartNew();

                dynamic batchRequest = new ExpandoObject();
                batchRequest.batch = new
                {
                    display_name = displayName,
                    input_config = new
                    {
                        requests = new
                        {
                            requests = batchItems.Select(item => (dynamic)new
                            {
                                request = item.RequestBody,
                                metadata = new
                                {
                                    key = item.Key
                                }
                            }).ToArray()
                        }
                    }
                };

                var batchRequestAsJson = JsonConvert.SerializeObject(batchRequest, Formatting.Indented);
                context.CreateVerboseTextFile($"{batchJsonPrefix}-Req.json", batchRequestAsJson, firstRequest.ProcessStartTime);

                context.AIRequestProgressUpdateHandler(ToolName, $"Opening connection...");
                var httpRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(client.BaseAddress, $"models/{model}:batchGenerateContent?key={context.GetValidatedPrivateConfig(this.APIKeyName)}"))
                {
                    Content = new StringContent(batchRequestAsJson, Encoding.UTF8, "application/json")
                };

                context.AIRequestProgressUpdateHandler(ToolName, $"Sending request...");
                var response = client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead).Result;

                if (!response.IsSuccessStatusCode)
                {
                    throw AIEngineAPIException.FromHttpStatusCode(response, this.EngineIdentifier);
                }

                // Start a timer that will print waiting messages
                GoogleOperation operation = null;
                var startTime = DateTime.Now;
                int? lastErrorCodeReceived = null;
                string lastErrorMessageReceived = null;
                DateTime? firstTimeLastCodeReceived = null;
                var pendingWatch = Stopwatch.StartNew();
                bool cancelRequestedWhileQueuing = false;
                // (the task of this request: its 'Stop now' asks for a confirmation only once the batch is running, when it costs something.
                // A follow-up batch (images tested, filtered request): the first batch already cost something, the warning stays)
                if (!isFollowUpBatch)
                {
                    requestNode.SetStopNowWarning(null);
                }

                waitingTimer = new Timer(_ =>
                {
                    var stateText = lastErrorCodeReceived != null
                        ? $" (in ErrorState \"{lastErrorCodeReceived}, {lastErrorMessageReceived}\")"
                        : string.Empty;

                    if (operation?.GetState() == "BATCH_STATE_RUNNING")
                    {
                        if (!isFollowUpBatch)
                        {
                            requestNode.SetStopNowWarning(StopNowCostWarning);
                        }
                        pendingWatch.Stop();
                        var durationPending = pendingWatch.Elapsed;
                        context.AIRequestProgressUpdateHandler(ToolName, $"Running (after {(int)durationPending.TotalMinutes}:{durationPending:ss} in the queue){stateText}...");
                    }
                    else
                    {
                        context.AIRequestProgressUpdateHandler(ToolName, $"Queued{stateText}...");
                    }
                }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

                string initialResponseAsJson = response.Content.ReadAsStringAsync().Result;

                operation = JsonConvert.DeserializeObject<GoogleOperation>(initialResponseAsJson);

                if (string.IsNullOrEmpty(operation.Name))
                {
                    throw new AIResponseException(firstRequest, "Batch API returned an empty operation name.");
                }

                if (this.DebugBatchPollingResponse)
                {
                    context.CreateVerboseTextFile($"{batchJsonPrefix}-Batch-Init-Resp.json", initialResponseAsJson, firstRequest.ProcessStartTime);
                }

                string pollJson = null;
                GoogleInlinedResponseLayer2[] inlinedResponses = null;
                int pollNumber = 1;

                // We use the 'name' property (e.g., "batches/zoop...") directly on the BaseAddress
                var operationUrl = $"{operation.Name}?key={context.GetValidatedPrivateConfig(this.APIKeyName)}";
                var cancelOperationUrl = $"{operation.Name}:cancel?key={context.GetValidatedPrivateConfig(this.APIKeyName)}";

                void CancelBatchOnServerAndThrow()
                {
                    waitingTimer?.Dispose();
                    waitingTimer = null;

                    context.AIRequestProgressUpdateHandler(ToolName, "Cancelling batch on Google servers...");

                    try
                    {
                        var cancelUri = new Uri(client.BaseAddress, cancelOperationUrl);

                        var cancelRequest = new HttpRequestMessage(HttpMethod.Post, cancelUri);
                        cancelRequest.Content = new StringContent("{}", Encoding.UTF8, "application/json");

                        var cancelResponse = client.SendAsync(cancelRequest).Result;

                        if (cancelResponse.IsSuccessStatusCode)
                        {
                            context.WriteLog($"Batch {operation?.Name} cancelled successfully.");
                            context.WriteInfo($"Batch cancelled successfully.");
                        }
                        else
                        {
                            var errorContent = cancelResponse.Content.ReadAsStringAsync().Result;
                            context.WriteError($"Warning: Failed to cancel batch. Status: {cancelResponse.StatusCode}. Details: {errorContent}");
                        }
                    }
                    catch (Exception ex)
                    {
                        context.WriteError($"Error trying to cancel batch: {ex.Message}");
                    }

                    throw new UserStoppedWorkerException();
                }

                while (true)
                {
                    var waitStart = DateTime.Now;
                    var waitDuration = TimeSpan.FromSeconds(10);

                    while (DateTime.Now - waitStart < waitDuration)
                    {
                        // 'Stop now' button of the task ('Pause after this request' is handled by the caller, once the response is saved)
                        if (context.PollStopRequest())
                        {
                            var isCurrentlyQueuing = operation?.GetState() != "BATCH_STATE_RUNNING";
                            if (isCurrentlyQueuing)
                            {
                                // Still queuing: break out of wait to do a final poll (it may have finished meanwhile), then cancel on server.
                                cancelRequestedWhileQueuing = true;
                                waitDuration = TimeSpan.Zero;
                            }
                            else
                            {
                                // Running: the user confirmed that it may still be billed.
                                CancelBatchOnServerAndThrow();
                            }
                        }

                        // Small sleep to prevent high CPU usage while waiting for input
                        Thread.Sleep(100);
                    }

                    var pollResponse = client.GetAsync(operationUrl).Result;
                    if (!pollResponse.IsSuccessStatusCode)
                    {
                        throw AIEngineAPIException.FromHttpStatusCode(pollResponse, this.EngineIdentifier);
                    }

                    pollJson = pollResponse.Content.ReadAsStringAsync().Result;
                    if (this.DebugBatchPollingResponse)
                    {
                        context.CreateVerboseTextFile($"{batchJsonPrefix}-Batch-Polling-{pollNumber++}-Resp.json", pollJson, firstRequest.ProcessStartTime);
                    }

                    operation = JsonConvert.DeserializeObject<GoogleOperation>(pollJson);
                    var state = operation.GetState();
                    var error = operation.GetError();

                    if (error == null)
                    {
                        lastErrorCodeReceived = null;
                        lastErrorMessageReceived = null;
                        firstTimeLastCodeReceived = null;
                    }
                    else
                    {
                        if (lastErrorCodeReceived == null || error.Code != lastErrorCodeReceived)
                        {
                            firstTimeLastCodeReceived = DateTime.Now;
                        }
                        lastErrorCodeReceived = error.Code;
                        lastErrorMessageReceived = error.Message;
                    }

                    // Check cancellation requested while queuing
                    if (cancelRequestedWhileQueuing)
                    {
                        if (error == null && state == "BATCH_STATE_SUCCEEDED")
                        {
                            // (already done: the response is kept, it costs the same)
                            inlinedResponses = operation.GetInlinedResponses();
                            requestNode.ConvertToStopAfter("the batch had already finished, its response is kept.");
                            break;
                        }

                        if (error == null && state == "BATCH_STATE_RUNNING")
                        {
                            // (it started meanwhile: the user didn't confirm a cancel that costs something, so the response is kept)
                            cancelRequestedWhileQueuing = false;
                            requestNode.ConvertToStopAfter("the batch had started running before it could be cancelled, its response will be kept.");
                        }
                        else
                        {
                            CancelBatchOnServerAndThrow();
                        }
                    }

                    if (error != null)
                    {
                        // Ignore errors, keep polling
                    }
                    else if (state == "BATCH_STATE_SUCCEEDED")
                    {
                        inlinedResponses = operation.GetInlinedResponses();
                        break;
                    }
                    else if (!(state == "BATCH_STATE_PENDING" || state == "BATCH_STATE_RUNNING"))
                    {
                        throw new AIResponseException(firstRequest, $"Batch API returned state: {state}. Expecting: BATCH_STATE_SUCCEEDED, BATCH_STATE_PENDING or BATCH_STATE_RUNNING");
                    }
                }

                waitingTimer?.Dispose();
                waitingTimer = null;

                context.CreateVerboseTextFile($"{batchJsonPrefix}-Resp.json", pollJson, firstRequest.ProcessStartTime);

                if (inlinedResponses == null || inlinedResponses.Length == 0)
                {
                    throw new AIResponseException(firstRequest, $"Batch API returned {operation.GetState()} but it didn't include any AI responses.");
                }

                return new BatchExecutionResult
                {
                    InlinedResponses = inlinedResponses,
                    TotalElapsed = watch.Elapsed,
                    PendingElapsed = pendingWatch.Elapsed,
                    RunningElapsed = watch.Elapsed - pendingWatch.Elapsed
                };
            }
            finally
            {
                waitingTimer?.Dispose();
            }
        }

        private AIResponse[] ProcessBatchResponses(
            SubtitleGeneratorContext context,
            HttpClient client,
            AIRequest[] requests,
            ITaskNode requestNode,
            string jsonSuffix = "",
            bool isFirstCall = true)
        {
            var firstRequest = requests[0];
            var batchJsonPrefix = (requests.Length == 1 ? firstRequest.GetVerbosePrefix() : firstRequest.TaskId) + jsonSuffix;
            var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var batchItems = requests
                .Select((req, idx) => (Key: $"request-{timestamp}-{idx + 1}", RequestBody: (object)CreateRequestBody(req)))
                .ToArray();

            var batchResult = ExecuteBatch(context, client, batchJsonPrefix, firstRequest, batchItems, requestNode, isFollowUpBatch: !isFirstCall);
            var inlinedResponses = batchResult.InlinedResponses;
            var results = new AIResponse[requests.Length];
            var prohibitedRequestsToValidate = new List<(int Index, AIRequest Request, Cost UnfilteredCost, string VerbosePrefix)>();

            for (int idx = 0; idx < requests.Length; idx++)
            {
                var req = requests[idx];
                var expectedKey = batchItems[idx].Key;
                var inlinedItem = inlinedResponses.FirstOrDefault(r => r.Metadata?.Key == expectedKey)
                    ?? (idx < inlinedResponses.Length ? inlinedResponses[idx] : null);

                var finalResult = inlinedItem?.Response;
                if (finalResult == null)
                {
                    var errMsg = inlinedItem?.Error != null
                        ? $"Sub-request {expectedKey} failed with error {inlinedItem.Error.Code}: {inlinedItem.Error.Message}"
                        : $"Batch API did not return a response for {expectedKey}.";
                    results[idx] = new AIResponse(req, errMsg, Cost.Create(
                        req.TaskId,
                        this.EngineIdentifier,
                        req.SystemParts.Concat(req.UserParts).ToArray(),
                        TimeSpan.FromTicks(batchResult.TotalElapsed.Ticks / requests.Length),
                        req.ItemsIncluded?.Length ?? 1,
                        0,
                        this.EstimatedCostPerInputMillionTokens,
                        this.EstimatedCostPerOutputMillionTokens,
                        0, 0, 0, 0, 0));
                    // (a sub-request refused for its content: not an error to fix, see AIRefusal)
                    if (inlinedItem?.Error?.Message?.IndexOf(PROHIBITED_CONTENT, StringComparison.OrdinalIgnoreCase) >= 0)
                        results[idx].RefusalReason = PROHIBITED_CONTENT;
                    continue;
                }

                var candidates = new StringBuilder();
                var thoughtContent = new StringBuilder();
                var extraContent = new StringBuilder();
                GoogleUsageMetadata googleUsageMetadata = finalResult.UsageMetadata;

                if (finalResult.PromptFeedback != null)
                {
                    extraContent.AppendLine();
                    extraContent.AppendLine($"PromptFeedback.BlockReason: {finalResult.PromptFeedback.BlockReason}");
                }
                foreach (var candidate in finalResult.Candidates ?? Array.Empty<GoogleCandidate>())
                {
                    foreach (var part in candidate.Content?.Parts ?? Array.Empty<GooglePart>())
                    {
                        if (part.Thought == true)
                        {
                            thoughtContent.Append(part.Text);
                        }
                        else
                        {
                            candidates.Append(part.Text);
                        }
                    }

                    if (candidate.FinishReason != null)
                    {
                        extraContent.AppendLine();
                        extraContent.AppendLine($"FinishReason: {candidate.FinishReason}");
                    }
                }

                context.WriteStreamLine();
                context.WriteStreamLine(thoughtContent.ToString());
                context.WriteStreamLine(AddRealTime(context, req.StartOffset, candidates.ToString()));

                extraContent.AppendLine($"PendingTime: {batchResult.PendingElapsed}");
                extraContent.AppendLine($"RunningTime: {batchResult.RunningElapsed}");
                dynamic customInfos = new ExpandoObject();
                customInfos.PendingTime = $"{batchResult.PendingElapsed:hh\\:mm\\:ss\\.fff}";
                customInfos.RunningTime = $"{batchResult.RunningElapsed:hh\\:mm\\:ss\\.fff}";

                if (googleUsageMetadata != null)
                {
                    extraContent.AppendLine($"InputTokensByModality:     {googleUsageMetadata.PromptTokenCount,7}, {GetInputCost(googleUsageMetadata.PromptTokenCount):C}");
                    foreach (var item in googleUsageMetadata.PromptTokensDetails ?? Array.Empty<GooglePromptTokensDetails>())
                    {
                        extraContent.AppendLine($"   {item.Modality,10}: {item.TokenCount,7}");
                    }
                    var totalOutputTokens = googleUsageMetadata.ThoughtsTokenCount + googleUsageMetadata.CandidatesTokenCount;
                    extraContent.AppendLine($"OutputTextTokensBySection: {totalOutputTokens,7}, {GetOutputCost(totalOutputTokens):C}");
                    extraContent.AppendLine($"     Thoughts: {googleUsageMetadata.ThoughtsTokenCount,7}");
                    extraContent.AppendLine($"   Candidates: {googleUsageMetadata.CandidatesTokenCount,7}");
                }

                context.WriteStreamLine(extraContent.ToString());

                string assistantMessageExtended = candidates.ToString() + extraContent.ToString();
                var reqVerbosePrefix = req.GetVerbosePrefix() + jsonSuffix;
                context.CreateVerboseTextFile($"{reqVerbosePrefix}-Resp.txt", thoughtContent.ToString() + "\n" + new string('*', 80) + "\n" + assistantMessageExtended, req.ProcessStartTime);

                var unfilteredResponseCost = Cost.Create(
                    req.TaskId,
                    this.EngineIdentifier,
                    req.SystemParts.Concat(req.UserParts).ToArray(),
                    TimeSpan.FromTicks(batchResult.TotalElapsed.Ticks / requests.Length),
                    req.ItemsIncluded?.Length ?? 1,
                    0,
                    this.EstimatedCostPerInputMillionTokens * CostSaving,
                    this.EstimatedCostPerOutputMillionTokens * CostSaving,
                    inputTokens: googleUsageMetadata?.PromptTokenCount,
                    outputThoughtsChars: thoughtContent.Length,
                    outputThoughtsTokens: googleUsageMetadata?.ThoughtsTokenCount,
                    outputCandidatesChars: candidates.Length,
                    outputCandidatesTokens: googleUsageMetadata?.CandidatesTokenCount,
                    rawUsageInput: (googleUsageMetadata?.PromptTokensDetails ?? Array.Empty<GooglePromptTokensDetails>())
                        .ToDictionary(item => item.Modality, item => item.TokenCount),
                    customInfos: customInfos);

                results[idx] = new AIResponse(req, assistantMessageExtended, unfilteredResponseCost)
                {
                    // (refused for its content: no answer to read, see AIRefusal)
                    RefusalReason = AIRefusal.GetReason(
                        finalResult.PromptFeedback?.BlockReason,
                        (finalResult.Candidates ?? Array.Empty<GoogleCandidate>()).Select(c => c.FinishReason),
                        candidates.ToString())
                };

                if (isFirstCall
                    && this.ValidateImagesOnProbititedResponse
                    && finalResult.PromptFeedback?.BlockReason == PROHIBITED_CONTENT
                    && req.SystemParts.Concat(req.UserParts).OfType<AIRequestPartImage>().Any())
                {
                    prohibitedRequestsToValidate.Add((idx, req, unfilteredResponseCost, reqVerbosePrefix));
                }
            }

            if (prohibitedRequestsToValidate.Count > 0)
            {
                ValidateAndRetryProhibitedRequestsBatch(context, client, prohibitedRequestsToValidate, results, requestNode);
            }

            if (isFirstCall)
            {
                PauseIfEnabled(context, this.PauseBeforeSavingResponse);
            }

            return results;
        }

        private void ValidateAndRetryProhibitedRequestsBatch(
            SubtitleGeneratorContext context,
            HttpClient client,
            List<(int Index, AIRequest Request, Cost UnfilteredCost, string VerbosePrefix)> prohibitedRequests,
            AIResponse[] results,
            ITaskNode requestNode)
        {
            var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var imagesToValidate = new List<(int RequestListIndex, AIRequest Request, AIRequestPartImage Part, string Key)>();
            var nbAcceptedBefore = 0;
            for (int i = 0; i < prohibitedRequests.Count; i++)
            {
                var item = prohibitedRequests[i];
                foreach (var part in item.Request.SystemParts.Concat(item.Request.UserParts).OfType<AIRequestPartImage>())
                {
                    // (accepted alone by a test before: not tested again, see ImageTestVerdicts)
                    if (GetKnownImageVerdict(context, part) == false)
                    {
                        nbAcceptedBefore++;
                        continue;
                    }
                    imagesToValidate.Add((i, item.Request, part, $"validate-{timestamp}-{imagesToValidate.Count + 1}"));
                }
            }

            var reqNumbers = string.Join(", ", prohibitedRequests.Select(p => $"#{p.Request.Number}"));
            var acceptedBeforeText = nbAcceptedBefore == 0 ? "" : $" ({nbAcceptedBefore} other(s) accepted by a test before: not tested again)";
            if (imagesToValidate.Count == 0)
            {
                context.WriteInfo($"Received 'PromptFeedback.BlockReason: {PROHIBITED_CONTENT}' on request(s) {reqNumbers}: its {nbAcceptedBefore} image(s) were all accepted by a test before, none to test: the response stays '{PROHIBITED_CONTENT}'.");
                return;
            }
            context.WriteInfo($"Received 'PromptFeedback.BlockReason: {PROHIBITED_CONTENT}' on request(s) {reqNumbers}, testing its {imagesToValidate.Count} image(s) one by one (in a batch, model '{ValidationModel}'){acceptedBeforeText}...");

            var additionalCostsByRequest = prohibitedRequests.Select(_ => new List<Cost>()).ToArray();
            var prohibitedParts = new HashSet<AIRequestPartImage>();

            // (a step of the request: the request waits for it, its status shows the queue of the batch)
            context.RunStep($"Test the {imagesToValidate.Count} images ({PROHIBITED_CONTENT})", stepNode =>
            {
                stepNode.SetProgress(0, imagesToValidate.Count, "images");
                TestImagesInBatch(context, client, prohibitedRequests, imagesToValidate, requestNode, additionalCostsByRequest, prohibitedParts);
                stepNode.SetProgress(
                    imagesToValidate.Count,
                    imagesToValidate.Count,
                    prohibitedParts.Count == 0 ? "images, none refused" : $"images, {prohibitedParts.Count} refused");
                if (prohibitedParts.Count == 0)
                {
                    context.WriteInfo($"None of the images was refused alone: the response stays '{PROHIBITED_CONTENT}'.");
                }
            });

            FilterAndRetryProhibitedRequests(context, client, prohibitedRequests, results, requestNode, additionalCostsByRequest, prohibitedParts);
        }

        private void TestImagesInBatch(
            SubtitleGeneratorContext context,
            HttpClient client,
            List<(int Index, AIRequest Request, Cost UnfilteredCost, string VerbosePrefix)> prohibitedRequests,
            List<(int RequestListIndex, AIRequest Request, AIRequestPartImage Part, string Key)> imagesToValidate,
            ITaskNode requestNode,
            List<Cost>[] additionalCostsByRequest,
            HashSet<AIRequestPartImage> prohibitedParts)
        {
            var batchItems = imagesToValidate
                .Select(img => (
                    img.Key,
                    RequestBody: (object)CreateValidateImageRequestBody(img.Part)))
                .ToArray();

            var firstReq = prohibitedRequests[0].Request;
            var validatePrefix = (prohibitedRequests.Count == 1 ? prohibitedRequests[0].VerbosePrefix : firstReq.TaskId) + "-validate-images";
            var batchResult = ExecuteBatch(context, client, validatePrefix, firstReq, batchItems, requestNode, isFollowUpBatch: true, displayName: "validate-images", model: ValidationModel);

            var perImageTime = TimeSpan.FromTicks(batchResult.TotalElapsed.Ticks / imagesToValidate.Count);
            dynamic customInfos = new ExpandoObject();
            customInfos.PendingTime = $"{batchResult.PendingElapsed:hh\\:mm\\:ss\\.fff}";
            customInfos.RunningTime = $"{batchResult.RunningElapsed:hh\\:mm\\:ss\\.fff}";

            for (int idx = 0; idx < imagesToValidate.Count; idx++)
            {
                var img = imagesToValidate[idx];
                var inlinedItem = batchResult.InlinedResponses.FirstOrDefault(r => r.Metadata?.Key == img.Key)
                    ?? (idx < batchResult.InlinedResponses.Length ? batchResult.InlinedResponses[idx] : null);
                var usage = inlinedItem?.Response?.UsageMetadata;

                additionalCostsByRequest[img.RequestListIndex].Add(
                    Cost.Create(
                        img.Request.TaskId,
                        ValidationEngineIdentifier,
                        new AIRequestPart[] {
                            new AIRequestPartText(img.Part.Section, "X"),
                            img.Part
                        },
                        perImageTime,
                        1,
                        1,
                        this.EstimatedCostPerInputMillionTokens * CostSaving,
                        this.EstimatedCostPerOutputMillionTokens * CostSaving,
                        inputTokens: usage?.PromptTokenCount,
                        outputThoughtsChars: 1,
                        outputThoughtsTokens: usage?.ThoughtsTokenCount,
                        outputCandidatesChars: 1,
                        outputCandidatesTokens: usage?.CandidatesTokenCount,
                        rawUsageInput: (usage?.PromptTokensDetails ?? Array.Empty<GooglePromptTokensDetails>())
                            .ToDictionary(item => item.Modality, item => item.TokenCount),
                        customInfos: customInfos));

                // (only the images refused, or that couldn't be tested, are written: not the ones accepted)
                // (the answer remembered, see ImageTestVerdicts; an error or no answer: nothing remembered, tested again next time)
                if (IsProhibitedResponse(inlinedItem))
                {
                    prohibitedParts.Add(img.Part);
                    RememberImageVerdict(context, img.Part, isRefused: true);
                    context.WriteInfo($"Tested image '{img.Part.FileName}' [{context.WIP.TimelineMap.ConvertToPartSpecificFileIndexAndTime(img.Part.ExtractTime)}] => {PROHIBITED_CONTENT} (removed from request)");
                }
                else if (inlinedItem?.Error != null)
                {
                    context.WriteInfo($"Tested image '{img.Part.FileName}' [{context.WIP.TimelineMap.ConvertToPartSpecificFileIndexAndTime(img.Part.ExtractTime)}] => Error {inlinedItem.Error.Code}: {inlinedItem.Error.Message} (kept in request)");
                }
                else if (inlinedItem?.Response != null)
                {
                    RememberImageVerdict(context, img.Part, isRefused: false);
                }
            }
        }

        private void FilterAndRetryProhibitedRequests(
            SubtitleGeneratorContext context,
            HttpClient client,
            List<(int Index, AIRequest Request, Cost UnfilteredCost, string VerbosePrefix)> prohibitedRequests,
            AIResponse[] results,
            ITaskNode requestNode,
            List<Cost>[] additionalCostsByRequest,
            HashSet<AIRequestPartImage> prohibitedParts)
        {
            var filteredToRetry = new List<(int ResultIndex, AIRequest FilteredRequest, Cost UnfilteredCost, List<Cost> ValidationCosts)>();
            for (int i = 0; i < prohibitedRequests.Count; i++)
            {
                var item = prohibitedRequests[i];
                var validationCosts = additionalCostsByRequest[i];
                var nbImagesRemoved = 0;

                AIRequestPart FilterPart(AIRequestPart part)
                {
                    if (part is AIRequestPartImage partImage && prohibitedParts.Contains(partImage))
                    {
                        nbImagesRemoved++;
                        return new AIRequestPartText(part.Section, "IMAGE_UNAVAILABLE", part.AssociatedDataType);
                    }
                    return part;
                }

                var filteredRequest = new AIRequest(
                    item.Request.ProcessStartTime,
                    item.Request.Number,
                    item.Request.TaskId,
                    item.Request.ItemsIncluded,
                    item.Request.SystemParts.Select(FilterPart),
                    item.Request.UserParts.Select(FilterPart),
                    item.Request.MetadataAlwaysProduced,
                    item.Request.UpdateMessage,
                    item.Request.StartOffset);

                if (nbImagesRemoved > 0)
                {
                    filteredToRetry.Add((item.Index, filteredRequest, item.UnfilteredCost, validationCosts));
                }
                else
                {
                    results[item.Index].AdditionalCosts.AddRange(validationCosts);
                }
            }

            if (filteredToRetry.Count > 0)
            {
                var filteredNumbers = string.Join(", ", filteredToRetry.Select(f => $"#{f.FilteredRequest.Number}"));
                var stepName = filteredToRetry.Count == 1
                    ? $"Send the request again without the {prohibitedParts.Count} refused image(s)"
                    : $"Send the requests {filteredNumbers} again without the {prohibitedParts.Count} refused image(s)";
                context.RunStep(stepName, _ =>
                {
                    var filteredResponses = ProcessBatchResponses(
                        context,
                        client,
                        filteredToRetry.Select(f => f.FilteredRequest).ToArray(),
                        requestNode,
                        "-filtered",
                        isFirstCall: false);

                    for (int i = 0; i < filteredToRetry.Count; i++)
                    {
                        var retryItem = filteredToRetry[i];
                        var filteredResponse = filteredResponses[i];
                        filteredResponse.AdditionalCosts.Add(retryItem.UnfilteredCost);
                        filteredResponse.AdditionalCosts.AddRange(retryItem.ValidationCosts);
                        results[retryItem.ResultIndex] = filteredResponse;
                    }
                });
            }
        }

        private static bool IsProhibitedResponse(GoogleInlinedResponseLayer2 inlinedItem)
        {
            if (inlinedItem == null)
            {
                return false;
            }
            if (string.Equals(inlinedItem.Response?.PromptFeedback?.BlockReason, PROHIBITED_CONTENT, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (inlinedItem.Response?.Candidates?.Any(c => string.Equals(c.FinishReason, PROHIBITED_CONTENT, StringComparison.OrdinalIgnoreCase)) == true)
            {
                return true;
            }
            if (inlinedItem.Error?.Message?.IndexOf(PROHIBITED_CONTENT, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            return false;
        }

        private AIResponse ProcessStreamingResponse(
            SubtitleGeneratorContext context,
            HttpClient client,
            AIRequest request,
            string verbosePrefix,
            bool isFirstCall = true)
        {
            Timer waitingTimer = null;

            try
            {
                var watch = Stopwatch.StartNew();

                dynamic requestBody = CreateRequestBody(request);
                var requestBodyAsJson = JsonConvert.SerializeObject(requestBody, Formatting.Indented);
                context.CreateVerboseTextFile($"{verbosePrefix}-Req.json", requestBodyAsJson, request.ProcessStartTime);

                context.AIRequestProgressUpdateHandler(ToolName, $"Opening connection...");
                var httpRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(client.BaseAddress, $"models/{this.Model}:streamGenerateContent?key={context.GetValidatedPrivateConfig(this.APIKeyName)}"))
                {
                    Content = new StringContent(requestBodyAsJson, Encoding.UTF8, "application/json")
                };

                var startTime = DateTime.Now;
                waitingTimer = new Timer(_ =>
                {
                    context.AIRequestProgressUpdateHandler(ToolName, "Waiting for the 1st token...");
                }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

                context.AIRequestProgressUpdateHandler(ToolName, $"Sending request...");
                var response = client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead).Result;
                AttachToStopWatcher(response);

                if (!response.IsSuccessStatusCode)
                {
                    throw AIEngineAPIException.FromHttpStatusCode(response, this.EngineIdentifier);
                }

                var serializer = new JsonSerializer();

                var chunksReceived = new StringBuilder();
                var candidates = new StringBuilder();
                var thoughtContent = new StringBuilder();
                var extraContent = new StringBuilder();
                var currentLineBuffer = new StringBuilder();
                string promptFeedbackBlockReason = null;
                var finishReasons = new List<string>();
                GoogleUsageMetadata googleUsageMetadata = null;

                try
                {
                    using (var stream = response.Content.ReadAsStreamAsync().Result)
                    using (var reader = new StreamReader(stream))
                    using (var jsonReader = new JsonTextReader(reader))
                    {
                        while (jsonReader.Read())
                        {
                            if (jsonReader.TokenType == JsonToken.StartObject)
                            {
                                if (waitingTimer != null)
                                {
                                    context.WriteStreamLine();
                                    waitingTimer?.Dispose();
                                    waitingTimer = null;
                                }

                                var chunk = serializer.Deserialize<dynamic>(jsonReader);
                                var chunkAsString = chunk.ToString();
                                chunksReceived.AppendLine(chunkAsString);

                                var googleEvent = serializer.Deserialize<GoogleResultItem>(new JsonTextReader(new StringReader(chunkAsString)));

                                foreach (var part in googleEvent.GetParts())
                                {
                                    if (part.Thought == true)
                                    {
                                        thoughtContent.Append(part.Text);
                                    }
                                    else
                                    {
                                        candidates.Append(part.Text);
                                    }

                                    var indexOfLastNewLine = part.Text.LastIndexOf('\n');
                                    if (indexOfLastNewLine >= 0)
                                    {
                                        currentLineBuffer.Append(part.Text.Substring(0, indexOfLastNewLine + 1));
                                        context.WriteStream(AddRealTime(context, request.StartOffset, currentLineBuffer.ToString()));
                                        currentLineBuffer.Clear();
                                        currentLineBuffer.Append(part.Text.Substring(indexOfLastNewLine + 1));
                                    }
                                    else
                                    {
                                        currentLineBuffer.Append(part.Text);
                                    }
                                }

                                var candidate = googleEvent.GetFinishReason();
                                if (candidate != null)
                                {
                                    finishReasons.Add(candidate.FinishReason);
                                    extraContent.AppendLine();
                                    extraContent.AppendLine($"FinishReason: {candidate.FinishReason}");
                                }

                                if (googleEvent.PromptFeedback != null)
                                {
                                    promptFeedbackBlockReason = googleEvent.PromptFeedback.BlockReason;
                                    extraContent.AppendLine();
                                    extraContent.AppendLine($"PromptFeedback.BlockReason: {googleEvent.PromptFeedback.BlockReason}");
                                }

                                googleUsageMetadata = googleEvent.UsageMetadata ?? googleUsageMetadata;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    extraContent.AppendLine();
                    extraContent.AppendLine();
                    extraContent.AppendLine($"==> An exception occured while receiving the AI response: {ex.Message}");
                    context.WriteLog(ex.ToString());
                }

                waitingTimer?.Dispose();
                waitingTimer = null;

                context.WriteStream(AddRealTime(context, request.StartOffset, currentLineBuffer.ToString()));
                context.WriteStreamLine();

                extraContent.AppendLine($"RunningTime: {watch.Elapsed}");

                if (googleUsageMetadata != null)
                {
                    extraContent.AppendLine($"InputTokensByModality:     {googleUsageMetadata.PromptTokenCount,7}, {GetInputCost(googleUsageMetadata.PromptTokenCount):C}");
                    foreach (var item in googleUsageMetadata.PromptTokensDetails ?? Array.Empty<GooglePromptTokensDetails>())
                    {
                        extraContent.AppendLine($"   {item.Modality,10}: {item.TokenCount,7}");
                    }
                    var totalOutputTokens = googleUsageMetadata.ThoughtsTokenCount + googleUsageMetadata.CandidatesTokenCount;
                    extraContent.AppendLine($"OutputTextTokensBySection: {totalOutputTokens,7}, {GetOutputCost(totalOutputTokens):C}");
                    extraContent.AppendLine($"     Thoughts: {googleUsageMetadata.ThoughtsTokenCount,7}");
                    extraContent.AppendLine($"   Candidates: {googleUsageMetadata.CandidatesTokenCount,7}");
                }

                context.WriteStreamLine(extraContent.ToString());

                string assistantMessageExtended = candidates.ToString() + extraContent.ToString();
                context.CreateVerboseTextFile($"{verbosePrefix}-Resp.json", chunksReceived.ToString(), request.ProcessStartTime);
                context.CreateVerboseTextFile($"{verbosePrefix}-Resp.txt", thoughtContent.ToString() + "\n" + new string('*', 80) + "\n" + assistantMessageExtended, request.ProcessStartTime);

                var unfilteredResponseCost = Cost.Create(
                    request.TaskId,
                    this.EngineIdentifier,
                    request.SystemParts.Concat(request.UserParts).ToArray(),
                    watch.Elapsed,
                    request.ItemsIncluded?.Length ?? 1,
                    0,
                    this.EstimatedCostPerInputMillionTokens,
                    this.EstimatedCostPerOutputMillionTokens,
                    inputTokens: googleUsageMetadata?.PromptTokenCount,
                    outputThoughtsChars: thoughtContent.Length,
                    outputThoughtsTokens: googleUsageMetadata?.ThoughtsTokenCount,
                    outputCandidatesChars: candidates.Length,
                    outputCandidatesTokens: googleUsageMetadata?.CandidatesTokenCount,
                    (googleUsageMetadata?.PromptTokensDetails ?? Array.Empty<GooglePromptTokensDetails>())
                        .ToDictionary(item => item.Modality, item => item.TokenCount));
                var additionalCostsForImageValidation = new List<Cost>();

                if (isFirstCall
                    && this.ValidateImagesOnProbititedResponse
                    && promptFeedbackBlockReason == PROHIBITED_CONTENT
                    && requestBodyAsJson.IndexOf("image/jpeg", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var nbImages = request.SystemParts.Concat(request.UserParts).OfType<AIRequestPartImage>().Count();
                    // (accepted alone by a test before: not tested again, see ImageTestVerdicts)
                    var nbAcceptedBefore = request.SystemParts.Concat(request.UserParts).OfType<AIRequestPartImage>().Count(p => GetKnownImageVerdict(context, p) == false);
                    if (nbAcceptedBefore == nbImages)
                    {
                        context.WriteInfo($"Received 'PromptFeedback.BlockReason: {promptFeedbackBlockReason}': its {nbImages} image(s) were all accepted by a test before, none to test: the response stays '{PROHIBITED_CONTENT}'.");
                        PauseIfEnabled(context, this.PauseBeforeSavingResponse);
                        return new AIResponse(request, assistantMessageExtended, unfilteredResponseCost, additionalCostsForImageValidation)
                        {
                            RefusalReason = AIRefusal.GetReason(promptFeedbackBlockReason, finishReasons, candidates.ToString())
                        };
                    }
                    context.WriteInfo($"Received 'PromptFeedback.BlockReason: {promptFeedbackBlockReason}', testing its {nbImages - nbAcceptedBefore} image(s) one by one (model '{ValidationModel}')" +
                        (nbAcceptedBefore == 0 ? "" : $" ({nbAcceptedBefore} other(s) accepted by a test before: not tested again)") + "...");
                    var nbImagesRemoved = 0;
                    // (a step of the request: the request waits for it)
                    var filteredRequest = context.RunStep($"Test the {nbImages} images ({PROHIBITED_CONTENT})", stepNode =>
                    {
                        stepNode.SetProgress(0, nbImages, "images");
                        var filtered = new AIRequest(
                            request.ProcessStartTime,
                            request.Number,
                            request.TaskId,
                            request.ItemsIncluded,
                            request.SystemParts.Select(part => ReplaceProhibitedImage(context, client, request, verbosePrefix, part, additionalCostsForImageValidation, ref nbImagesRemoved)),
                            request.UserParts.Select(part => ReplaceProhibitedImage(context, client, request, verbosePrefix, part, additionalCostsForImageValidation, ref nbImagesRemoved)),
                            request.MetadataAlwaysProduced,
                            request.UpdateMessage,
                            request.StartOffset);
                        stepNode.SetProgress(nbImages, nbImages, nbImagesRemoved == 0 ? "images, none refused" : $"images, {nbImagesRemoved} refused");
                        if (nbImagesRemoved == 0)
                        {
                            context.WriteInfo($"None of the images was refused alone: the response stays '{PROHIBITED_CONTENT}'.");
                        }
                        return filtered;
                    });
                    if (nbImagesRemoved > 0)
                    {
                        var filteredResponse = context.RunStep(
                            $"Send the request again without the {nbImagesRemoved} refused image(s)",
                            _ => ProcessStreamingResponse(context, client, filteredRequest, verbosePrefix + "-filtered", isFirstCall: false));
                        filteredResponse.AdditionalCosts.Add(unfilteredResponseCost);
                        filteredResponse.AdditionalCosts.AddRange(additionalCostsForImageValidation);
                        return filteredResponse;
                    }
                }

                PauseIfEnabled(context, this.PauseBeforeSavingResponse);

                return new AIResponse(request, assistantMessageExtended, unfilteredResponseCost, additionalCostsForImageValidation)
                {
                    // (refused for its content: no answer to read, see AIRefusal)
                    RefusalReason = AIRefusal.GetReason(promptFeedbackBlockReason, finishReasons, candidates.ToString())
                };
            }
            finally
            {
                waitingTimer?.Dispose();
            }
        }

        private AIRequestPart ReplaceProhibitedImage(SubtitleGeneratorContext context, HttpClient client, AIRequest request, string verbosePrefix, AIRequestPart part, List<Cost> additionalCosts, ref int nbImagesRemoved)
        {
            if (part is AIRequestPartImage partImage)
            {
                // (accepted alone by a test before: not tested again, see ImageTestVerdicts; the ones refused before were left out already)
                if (GetKnownImageVerdict(context, partImage) == false)
                {
                    TaskScope.Current.IncrementProgress();
                    return part;
                }

                var watch = Stopwatch.StartNew();

                var requestBodyAsJson = CreateValidateImageRequestBody(partImage).ToString(Formatting.Indented);
                context.CreateVerboseTextFile($"{verbosePrefix}-Test-{partImage.FileName}-Req.json", requestBodyAsJson, request.ProcessStartTime);

                var httpRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(client.BaseAddress, $"models/{ValidationModel}:generateContent?key={context.GetValidatedPrivateConfig(this.APIKeyName)}"))
                {
                    Content = new StringContent(requestBodyAsJson, Encoding.UTF8, "application/json")
                };

                var response = client.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead).Result;
                if (!response.IsSuccessStatusCode)
                {
                    throw AIEngineAPIException.FromHttpStatusCode(response, this.EngineIdentifier);
                }

                string responseAsJson = response.Content.ReadAsStringAsync().Result;
                context.CreateVerboseTextFile($"{verbosePrefix}-Test-{partImage.FileName}-Resp.json", responseAsJson, request.ProcessStartTime);

                var serializer = new JsonSerializer();
                var googleEvent = serializer.Deserialize<GoogleResultItem>(new JsonTextReader(new StringReader(responseAsJson)));
                additionalCosts.Add(
                    Cost.Create(
                        request.TaskId,
                        ValidationEngineIdentifier,
                        new AIRequestPart[] {
                            new AIRequestPartText(part.Section, "X"),
                            part
                        },
                        watch.Elapsed,
                        1,
                        1,
                        this.EstimatedCostPerInputMillionTokens,
                        this.EstimatedCostPerOutputMillionTokens,
                        inputTokens: googleEvent.UsageMetadata?.PromptTokenCount,
                        outputThoughtsChars: 1,
                        outputThoughtsTokens: googleEvent.UsageMetadata?.ThoughtsTokenCount,
                        outputCandidatesChars: 1,
                        outputCandidatesTokens: googleEvent.UsageMetadata?.CandidatesTokenCount,
                        (googleEvent.UsageMetadata?.PromptTokensDetails ?? Array.Empty<GooglePromptTokensDetails>())
                    .ToDictionary(item => item.Modality, item => item.TokenCount)));

                TaskScope.Current.IncrementProgress();
                if (responseAsJson.IndexOf(PROHIBITED_CONTENT, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    // (only the images refused are written: not the ones accepted)
                    RememberImageVerdict(context, partImage, isRefused: false);
                    return part;
                }
                else
                {
                    RememberImageVerdict(context, partImage, isRefused: true);
                    nbImagesRemoved++;
                    context.WriteInfo($"Tested image '{partImage.FileName}' [{context.WIP.TimelineMap.ConvertToPartSpecificFileIndexAndTime(partImage.ExtractTime)}] => {PROHIBITED_CONTENT} (removed from request)");
                    return new AIRequestPartText(part.Section, "IMAGE_UNAVAILABLE", part.AssociatedDataType);
                }
            }
            else
            {
                return part;
            }
        }

        private class GoogleOperation
        {
            public string Name { get; set; }
            public GoogleBatchMetadata Metadata { get; set; }
            public GoogleBatchResponse Response { get; set; }
            public GoogleError Error { get; set; }

            public string GetState() => Metadata?.State;
            public GoogleError GetError() => this.Error;
            public GoogleInlinedResponseLayer2[] GetInlinedResponses() => this?.Response?.InlinedResponses?.InlinedResponses;
        }

        private class GoogleBatchMetadata
        {
            public string State { get; set; }
        }

        private class GoogleBatchResponse
        {
            public GoogleInlinedResponseLayer1 InlinedResponses { get; set; }
        }

        private class GoogleInlinedResponseLayer1
        {
            public GoogleInlinedResponseLayer2[] InlinedResponses { get; set; }
        }

        private class GoogleInlinedResponseLayer2
        {
            public GoogleResultItem Response { get; set; }
            public GoogleError Error { get; set; }
            public GoogleRequestMetadata Metadata { get; set; }
        }

        private class GoogleRequestMetadata
        {
            public string Key { get; set; }
        }

        private class GoogleError
        {
            public int Code { get; set; }
            public string Message { get; set; }
        }

        private class GoogleResultItem
        {
            public GoogleCandidate[] Candidates { get; set; }
            public GooglePromptFeedback PromptFeedback { get; set; }
            public GoogleUsageMetadata UsageMetadata { get; set; }

            public IEnumerable<GooglePart> GetParts()
            {
                foreach (var candidate in this.Candidates ?? Array.Empty<GoogleCandidate>())
                {
                    foreach (var part in candidate.Content?.Parts ?? Array.Empty<GooglePart>())
                    {
                        if (part.Text != null)
                        {
                            yield return part;
                        }
                    }
                }
            }

            public GoogleCandidate GetFinishReason()
            {
                return this.Candidates?.LastOrDefault(candidate => candidate.FinishReason != null);
            }
        }

        private class GoogleUsageMetadata
        {
            public int PromptTokenCount { get; set; }
            public GooglePromptTokensDetails[] PromptTokensDetails { get; set; }

            public int CandidatesTokenCount { get; set; }
            public int ThoughtsTokenCount { get; set; }

            public int CachedContentTokenCount { get; set; }
            public GooglePromptTokensDetails[] CacheTokensDetails { get; set; }
        }

        public class GooglePromptFeedback
        {
            public string BlockReason { get; set; }
        }

        public class GooglePromptTokensDetails
        {
            public string Modality { get; set; }
            public int TokenCount { get; set; }
        }

        private class GoogleCandidate
        {
            public GoogleContent Content { get; set; }
            public string FinishReason { get; set; }
            public string FinishMessage { get; set; }
        }

        private class GoogleContent
        {
            public GooglePart[] Parts { get; set; }
            public string Role { get; set; }
            public int index { get; set; }
        }

        private class GooglePart
        {
            public string Text { get; set; }
            public bool? Thought { get; set; }
        }
    }
}