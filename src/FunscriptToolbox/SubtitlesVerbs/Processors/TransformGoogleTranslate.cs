using FunscriptToolbox.SubtitlesVerbs.Infra;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace FunscriptToolbox.SubtitlesVerbs.Processors
{
    [ConfigDoc("A quick translation of a track (SourceId) by Google Translate (its free web API, no key needed), subtitle by subtitle, into Language: free and fast, but basic, to see something early (ex. a first .srt), not for the final subtitles.")]
    internal class TransformGoogleTranslate : Transform
    {
        private const string ToolName = "GoogleV1-API";

        public TransformGoogleTranslate()
        {
        }

        [ConfigDoc("The Id of the track translated (ex. \"transcription-from-whisper\", or the name given by a choice, ex. \"audio-transcription\").")]
        [JsonProperty(Order = 20, Required = Required.Always)]
        public string SourceId { get; set; }
        [ConfigDoc("The metadata of each item that is translated (ex. \"VoiceText\").")]
        [JsonProperty(Order = 21, Required = Required.Always)]
        public string MetadataNeeded { get; set; }
        [ConfigDoc("The metadata the translation goes in (ex. \"TranslatedText\").")]
        [JsonProperty(Order = 22, Required = Required.Always)]
        public string MetadataProduced { get; set; }
        [ConfigDoc("How many items are sent to Google Translate at the same time.",
            Advice = "Keep it low: the free API can refuse too many requests at once.")]
        [JsonProperty(Order = 23)]
        public int MaxConcurrency { get; set; } = 2;

        protected override string GetMetadataProduced() => this.MetadataProduced;
        protected override string GetDefaultVerb() => "Translating";

        protected override void DescribeDataFlow(WorkerDataFlow flow)
        {
            base.DescribeDataFlow(flow);
            flow.InputSources(this.SourceId, "translated");
        }

        protected override bool IsPrerequisitesMet(
            SubtitleGeneratorContext context,
            out string reason)
        {
            var transcriptionId = context.ResolveSourceId(SourceId);   // (the name given by a choice: the track of the choice made)
            if (context.WIP.Tracks.FirstOrDefault(f => f.Id == transcriptionId && f.IsFinished) == null)
            {
                reason = $"'{this.SourceId}' is not done yet.";
                return false;
            }

            reason = null;
            return true;
        }

        protected override void DoWorkInternal(SubtitleGeneratorContext context, Track translation)
        {
            var transcriptionId = context.ResolveSourceId(SourceId);
            var transcription = context.WIP.Tracks.FirstOrDefault(f => f.Id == transcriptionId && f.IsFinished);

            var missingTranscriptions = transcription.Items
                .Where(transcribedItem => !translation.Items.Any(x => x.StartTime == transcribedItem.StartTime))
                .ToArray();
            var nbAlreadyDone = transcription.Items.Count - missingTranscriptions.Length;

            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add("user-agent", "Mozilla/5.0 (Windows NT 6.1) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/41.0.2228.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Content-Type", "application/json; charset=UTF-8");
            client.BaseAddress = new Uri("https://translate.googleapis.com/");

            var watch = Stopwatch.StartNew();
            var nbAdded = 0;
            var failed = false;
            try
            {
                // (a step with its progress, shown in the page: the subtitles translated / all of them)
                context.RunStep("Translating with Google Translate", progressNode =>
                {
                    progressNode.SetProgress(nbAlreadyDone, transcription.Items.Count, "subtitles");
                    // (it costs nothing: Stop right away, '⏸ Pause' before the next subtitle; what's translated is kept, see 'finally')
                    progressNode.SetFreeWork();
                    progressNode.SetCancellable("Stop the translation (what's translated is kept: the rest is done at the next run).");
                    void StopOrPauseIfRequested()
                    {
                        context.ThrowIfRestartRequested();
                        if (progressNode.ConsumeCancelRequest()
                            || !context.PauseFreeWorkIfRequested(progressNode, null, null, null, null, progressNode.ConsumeCancelRequest))
                        {
                            context.ThrowIfRestartRequested();
                            throw new UserStoppedWorkerException("The translation was stopped by the user.");
                        }
                    }
                    var currentIndex = 1;
                    var sourceLanguage = transcription.Language?.ShortName ?? "auto";

                    // Local helper method to start a background HTTP request task
                    Task<(bool IsSuccess, string Text, string Error)> StartTask(TimedItemWithMetadata transcribedItem)
                    {
                        return Task.Run(() =>
                        {
                            try
                            {
                                string apiUrl = $"https://translate.googleapis.com/translate_a/single" +
                                    "?client=gtx" +
                                    $"&sl={sourceLanguage}" +
                                    $"&tl={translation.Language.ShortName}" +
                                    $"&dt=t" +
                                    $"&q={Uri.EscapeDataString(transcribedItem.Metadata.Get(this.MetadataNeeded) ?? string.Empty)}";

                                var response = GetWithRetry(client, apiUrl);
                                if (!response.IsSuccessStatusCode)
                                {
                                    return (false, (string)null, $"Error: {response.StatusCode} - {response.ReasonPhrase}");
                                }

                                string responseAsJson = response.Content.ReadAsStringAsync().Result;
                                dynamic responseBody = JsonConvert.DeserializeObject(responseAsJson);
                                var translatedText = (string)ExtractTranslatedText(responseBody);

                                return (true, translatedText, (string)null);
                            }
                            catch (Exception ex)
                            {
                                return (false, (string)null, $"Exception: {ex.Message}");
                            }
                        });
                    }

                    // A queue to hold our running tasks in exact chronological order
                    var runningTasks = new Queue<(TimedItemWithMetadata Item, Task<(bool IsSuccess, string Text, string Error)> Task)>();

                    int missingIndex = 0;

                    // 1. Fill the initial pipeline with up to 'maxConcurrency' tasks
                    while (runningTasks.Count < this.MaxConcurrency && missingIndex < missingTranscriptions.Length)
                    {
                        var item = missingTranscriptions[missingIndex++];
                        runningTasks.Enqueue((item, StartTask(item)));
                    }

                    // 2. Process tasks sequentially. As one finishes, enqueue a new one.
                    while (runningTasks.Count > 0)
                    {
                        // Dequeue the oldest item to guarantee sequential, ordered writing
                        var (transcribedItem, task) = runningTasks.Dequeue();

                        // Block and wait ONLY for this specific oldest task to finish
                        var result = task.Result;

                        // If an error occurred, log it and stop.
                        // The 'finally' block below guarantees previously succeeded items are saved!
                        if (!result.IsSuccess)
                        {
                            context.WriteError(result.Error);
                            failed = true;
                            return;
                        }

                        // Write the successful translation to our list
                        translation.Items.Add(
                            new TimedItemWithMetadata(
                                transcribedItem.StartTime,
                                transcribedItem.EndTime,
                                MetadataCollection.CreateSimple(this.MetadataProduced, result.Text)));

                        nbAdded++;
                        progressNode.SetProgress(nbAlreadyDone + nbAdded, transcription.Items.Count, "subtitles");
                        context.DefaultUpdateHandler(ToolName, $"{nbAlreadyDone + currentIndex++}/{transcription.Items.Count}", result.Text);

                        // 3. Because we just finished one, start exactly ONE new task to replace it (if any are left)
                        if (missingIndex < missingTranscriptions.Length)
                        {
                            // (Stop / 'Reload' / '⏸ Pause' before the next one is sent; the ones already sent are lost when stopped)
                            StopOrPauseIfRequested();
                            var nextItem = missingTranscriptions[missingIndex++];
                            runningTasks.Enqueue((nextItem, StartTask(nextItem)));
                        }
                    }
                });
                if (failed)
                    return;

                translation.MarkAsFinished();
            }
            finally
            {
                watch.Stop();
                translation.Costs.Add(
                    new Cost(transcription.Id, ToolName, watch.Elapsed, nbAdded));
                context.WIP.Save();
            }
        }
        public static Language DetectLanguage(IEnumerable<TimedItemWithMetadata> items, string metadataNeeded)
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add("user-agent", "Mozilla/5.0 (Windows NT 6.1) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/41.0.2228.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Content-Type", "application/json; charset=UTF-8");
            client.BaseAddress = new Uri("https://translate.googleapis.com/");

            var guesses = new Dictionary<string, int>();
            var nbOccurencesToBeSure = 5;
            foreach (var transcribedItem in items ?? Array.Empty<TimedItemWithMetadata>())
            {
                string apiUrl = $"https://translate.googleapis.com/translate_a/single" +
                    "?client=gtx" +
                    $"&sl=auto" +
                    $"&tl=en" +
                    $"&dt=t" +
                    $"&q={Uri.EscapeDataString(transcribedItem.Metadata.Get(metadataNeeded))}";

                // Call the API with Retry Logic
                var response = GetWithRetry(client, apiUrl);
                if (!response.IsSuccessStatusCode)
                {
                    throw new Exception($"Can't detect language using Google API. Error: {response.StatusCode} - {response.ReasonPhrase}");
                }

                string responseAsJson = response.Content.ReadAsStringAsync().Result;

                dynamic responseBody = JsonConvert.DeserializeObject(responseAsJson);
                string detectedSourceLanguage = (string)responseBody[2];

                if (!guesses.TryGetValue(detectedSourceLanguage, out var occurence))
                {
                    occurence = 1;
                }
                else
                {
                    occurence++;
                }
                guesses[detectedSourceLanguage] = occurence;

                if (occurence >= nbOccurencesToBeSure)
                {
                    return Language.FromString(detectedSourceLanguage);
                }
            }

            var bestGuess = guesses
                .OrderByDescending(item => item.Value)
                .Select(item => item.Key)
                .FirstOrDefault()
                ?? "ja";
            return Language.FromString(bestGuess);
        }

        public static string SimpleTranslate(
            string originalText,
            string shortOriginalLanguage,
            string shortTranslationLanguage)
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.Add("user-agent", "Mozilla/5.0 (Windows NT 6.1) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/41.0.2228.0 Safari/537.36");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Content-Type", "application/json; charset=UTF-8");
            client.BaseAddress = new Uri("https://translate.googleapis.com/");

            string apiUrl = $"https://translate.googleapis.com/translate_a/single" +
                "?client=gtx" +
                $"&sl={shortOriginalLanguage}" +
                $"&tl={shortTranslationLanguage}" +
                $"&dt=t" +
                $"&q={Uri.EscapeDataString(originalText)}";

            // Call the API with Retry Logic
            var response = GetWithRetry(client, apiUrl);
            if (!response.IsSuccessStatusCode)
            {
                throw new Exception($"Error: {response.StatusCode} - {response.ReasonPhrase}");
            }

            string responseAsJson = response.Content.ReadAsStringAsync().Result;
            dynamic responseBody = JsonConvert.DeserializeObject(responseAsJson);

            return (string)ExtractTranslatedText(responseBody);
        }

        private static HttpResponseMessage GetWithRetry(HttpClient client, string apiUrl, int maxRetries = 3)
        {
            int delayMs = 1000; // Start with a 1 second delay
            int attempts = 0;

            while (true)
            {
                attempts++;
                try
                {
                    var response = client.GetAsync(apiUrl).Result;

                    // If successful OR it's the very last attempt, return the response.
                    // (If it failed on the last attempt, the caller will log the StatusCode)
                    if (response.IsSuccessStatusCode || attempts == maxRetries)
                    {
                        return response;
                    }

                    // Dispose the failed response to prevent memory leaks before retrying
                    response.Dispose();
                }
                catch (Exception)
                {
                    // If an actual network Exception occurs on the last attempt, re-throw the exact exception
                    if (attempts >= maxRetries)
                    {
                        throw;
                    }
                }

                // Pause thread before retrying (Exponential Backoff: 1s, 2s, 4s...)
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
        }

        private static string ExtractTranslatedText(dynamic result)
        {
            var translatedText = "";
            foreach (var item in result[0])
            {
                if (translatedText.Length > 0)
                    translatedText += " ";
                translatedText += item[0].Value;
            }
            return translatedText;
        }
    }
}