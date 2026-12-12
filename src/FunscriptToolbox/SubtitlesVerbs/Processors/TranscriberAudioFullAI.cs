using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using FunscriptToolbox.SubtitlesVerbs.Inputs;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FunscriptToolbox.SubtitlesVerbs.Processors
{
    [ConfigDoc("A transcription of the whole audio (SourceAudioId) by an AI that listens to it: the audio is sent in chunks (MaxChunkDuration), the AI answers the subtitles with their timings (the prompts: SystemPrompt / UserPrompt), in the language of the video. What starts at the end of a chunk is done again by the next one.",
        Advice = "The engine must give exact timings: some API / models shorten the audio (silences removed) before the model hears it, and their timings are wrong.")]
    public class TranscriberAudioFullAI : TranscriberAudio
    {
        public class JobState
        {
            /// <summary>The start of the audio of the next chunk to send.</summary>
            public TimeSpan NextStartTime { get; set; }

            /// <summary>
            /// The subtitles of the next chunk are kept from this time (the ones before are done: the chunk starts earlier, see ChunkLead).
            /// null (one chunk at a time, or a job state of before): NextStartTime.
            /// </summary>
            public TimeSpan? KeepFrom { get; set; }
        }

        /// <summary>The end of a chunk that is done again by the next one (a subtitle that starts there can be cut by the end of the audio).</summary>
        internal static readonly TimeSpan ChunkBufferZone = TimeSpan.FromSeconds(10);

        /// <summary>
        /// BatchMaxMBSize: a chunk starts this long before the zone it keeps (not in the middle of a sentence; its first seconds are the
        /// least reliable). One chunk at a time: not used (the next chunk starts where the subtitles kept end).
        /// </summary>
        internal static readonly TimeSpan ChunkLead = TimeSpan.FromSeconds(20);

        [ConfigDoc("The metadata the text goes in (ex. \"VoiceText\").")]
        [JsonProperty(Order = 20, Required = Required.Always)]
        public string MetadataProduced { get; set; }

        [ConfigDoc("The audio is sent in chunks of at most this duration (one request each).",
            Advice = "Shorter chunks: the timings drift less toward the end of a chunk, but more requests.")]
        [JsonProperty(Order = 21)]
        public TimeSpan MaxChunkDuration { get; set; } = TimeSpan.FromMinutes(15);

        [ConfigDoc("Sends several chunks in one call (a batch of the engine, ex. Google with UseBatchMode): as many as fit in this size, in MB (the whole batch, " +
            "the audio encoded: ~38 MB for 15 minutes). The chunks are then planned in advance, each one starting 20 s before the zone it keeps (a subtitle " +
            "already kept by the chunk before is left out). null: one chunk at a time, each one starting where the subtitles kept by the previous one end.",
            Advice = "Batches: fewer waits in the queue of the engine (a 2-hour scene: 4 batches of 2 chunks at 95 MB, instead of 8 requests one after the other). " +
                "Needs an engine that sends a batch (Google with UseBatchMode); another engine: the same chunks, sent one by one.")]
        [JsonProperty(Order = 22)]
        public double? BatchMaxMBSize { get; set; }

        [ConfigDoc("Keeps the audio chunks sent to the AI in the backup folder of the scene.")]
        [JsonProperty(Order = 23)]
        public bool KeepTemporaryFiles { get; set; } = false;

        [ConfigDoc("The AI engine that transcribes the whole audio.",
            Advice = "An engine that receives the audio as is: the Google API (on Poe, or with some models, the silences can be removed before the model hears the audio: the timings are then wrong).")]
        [JsonProperty(Order = 30, Required = Required.Always)]
        public AIEngine Engine { get; set; }

        [ConfigDoc("The system prompt: the instructions to the AI.")]
        [JsonProperty(Order = 32)]
        public AIPrompt SystemPrompt { get; set; }

        [ConfigDoc("The user prompt, sent with the audio.")]
        [JsonProperty(Order = 33)]
        public AIPrompt UserPrompt { get; set; }

        [ConfigDoc("A subtitle whose whole text matches one of these patterns is left out of the result (ex. a phrase the AI writes on silences). Each pattern: { \"Name\", \"Pattern\" }.")]
        [JsonProperty(Order = 34)]
        public TranscriptioToIgnorePattern[] TranscriptionToIgnorePatterns { get; set; }

        [ConfigDoc("When the answer of the AI can't be read (ex. broken JSON), the web UI asks you to fix the text (false: an error right away).")]
        [JsonProperty(Order = 35)]
        public bool PromptUserOnError { get; set; } = true;

        protected override string GetMetadataProduced() => this.MetadataProduced;

        protected override void DoWorkInternal(SubtitleGeneratorContext context, Track transcription)
        {
            // (an API key missing, no engine chosen: asked before the requests are prepared, not when the first one is sent)
            this.Engine?.ThrowIfNeedsUser(context);
            var processStartTime = DateTime.Now;

            var fullPcmAudio = base.GetPcmAudio(context);

            var binaryDataExtractors = new BinaryDataExtractorCachedCollection(
                new[] {
                    new BinaryDataExtractorExtended {
                        Extractor = new BinaryDataExtractorAudio() { OutputFieldName = "Audio" },
                        TrainingContentLists = null,
                        GetData = (section, timing, _, __) =>
                        {
                            context.DefaultProgressUpdateHandler("ffmpeg", $"{timing.StartTime}", $"Generating .wav for {timing.StartTime} to {timing.EndTime}");
                            var snippet = fullPcmAudio.ExtractSnippet(timing.StartTime, timing.EndTime);
                            var audioBytes = snippet.ToWavBytes();
                            var data = new[]
                            {
                                new AIRequestPartAudio(
                                    section,
                                    $"{timing.StartTime:hh\\-mm\\-ss\\-fff}.wav",
                                    audioBytes,
                                    snippet.Duration,
                                    timing.StartTime)
                            };

                            if (this.KeepTemporaryFiles)
                                context.CreateVerboseBinaryFile($"{transcription.Id}_{timing.StartTime:hh\\-mm\\-ss\\-fff}.wav", audioBytes, processStartTime);
                            return data;
                        } 
                    } 
                });

            var jobState = transcription.CurrentJobState as JobState;
            if (jobState == null)
            {
                jobState = new JobState
                {
                    NextStartTime = TimeSpan.Zero
                };
                transcription.CurrentJobState = jobState;
            }

            if (this.BatchMaxMBSize == null)
                TranscribeChunkByChunk(context, transcription, jobState, fullPcmAudio, binaryDataExtractors, processStartTime);
            else
                TranscribeInBatches(context, transcription, jobState, fullPcmAudio, binaryDataExtractors, processStartTime);

            transcription.MarkAsFinished();
            context.WIP.Save();
        }

        /// <summary>
        /// One chunk at a time (BatchMaxMBSize null): each chunk starts where the subtitles kept by the previous one end (what starts in its
        /// last ChunkBufferZone is done again by the next one).
        /// </summary>
        private void TranscribeChunkByChunk(
            SubtitleGeneratorContext context,
            Track transcription,
            JobState jobState,
            PcmAudio fullPcmAudio,
            BinaryDataExtractorCachedCollection binaryDataExtractors,
            DateTime processStartTime)
        {
            var requestNumber = 1;
            // (a job state of the batches: what is before KeepFrom is done)
            var nextStartTime = TimeSpanExtensions.Max(jobState.NextStartTime, jobState.KeepFrom ?? TimeSpan.Zero);
            var isStopAfterRequested = false;
            while (nextStartTime < fullPcmAudio.EndTime)
            {
                // (safe point: the previous chunk is saved)
                // A 'Stop now' that came too late (ex. the batch had already finished, its response is kept): the worker stops here.
                if (isStopAfterRequested)
                {
                    throw new UserStoppedWorkerException("Stopped after the request, as asked by the user.");
                }
                // When the application is closing, no new request is sent.
                // (also 'Pause scene', and 'Pause after this request' on the previous request, which is the same: it waits here)
                context.PauseIfClosing();

                var chunkStartTime = nextStartTime;
                var chunkEndTime = nextStartTime + this.MaxChunkDuration;
                var chunkTiming = new Timing(
                        chunkStartTime,
                        chunkEndTime < fullPcmAudio.EndTime ? chunkEndTime : fullPcmAudio.EndTime);
                // (the number of the chunk is the number of its request)
                var chunkName = GetChunkName(requestNumber, chunkTiming, fullPcmAudio.EndTime);
                var request = context.RunStep(
                    $"Prepare {chunkName}",
                    _ => CreateRequestForFullAudio(
                        context,
                        processStartTime,
                        requestNumber++,
                        chunkTiming,
                        binaryDataExtractors));
                // A pause asked while the chunk was being prepared: it waits here, before the request is sent. Also "Spending $ allowed" unchecked.
                context.PauseIfClosing(this.Engine);
                var response = SendRequests(context, new[] { request }, chunkName, out isStopAfterRequested)[0];
                AddChunkInfoToCost(response, chunkTiming);
                var chunkItems = context.RunStep("Read the response", _ => HandleResponse(context, transcription, response, chunkStartTime, chunkEndTime));

                var isLastChunk = chunkEndTime >= fullPcmAudio.EndTime;
                if (isLastChunk)
                {
                    transcription.Items.AddRange(chunkItems);
                    nextStartTime = fullPcmAudio.EndTime;
                }
                else
                {
                    var startOfBufferZone = chunkEndTime - ChunkBufferZone;

                    // Only items that START inside the buffer zone are suspect (possibly cut at the chunk end).
                    // Anything starting before it is a complete subtitle (subtitles are assumed to be < 10s).
                    var itemsToRedo = chunkItems.Where(i => i.StartTime >= startOfBufferZone).ToList();
                    var itemsToKeep = chunkItems.Where(i => i.StartTime < startOfBufferZone).ToList();
                    transcription.Items.AddRange(itemsToKeep);

                    // 1) Never before the buffer zone (redo <= 10s) and never inside the audio of a kept subtitle
                    var keptEnd = itemsToKeep.Count > 0 ? itemsToKeep.Max(i => i.EndTime) : chunkStartTime;
                    nextStartTime = TimeSpanExtensions.Max(startOfBufferZone, keptEnd);
                    // 2) Never skip the beginning of a subtitle we just removed (only matters with overlapping items)
                    if (itemsToRedo.Count > 0)
                    {
                        nextStartTime = TimeSpanExtensions.Min(nextStartTime, itemsToRedo.Min(i => i.StartTime));
                    }
                    context.WriteInfo($"Buffer zone: kept {itemsToKeep.Count}, will redo {itemsToRedo.Count} item(s), next chunk starts at {nextStartTime:hh\\:mm\\:ss\\.fff}.");
                }
                context.WriteInfo($"Current number of subtitles: {transcription.Items.Count}");
                jobState.NextStartTime = nextStartTime;
                jobState.KeepFrom = null;
                context.WIP.Save();
            }
        }

        /// <summary>A chunk planned in advance (see PlanChunks): its audio, and the zone of the subtitles it keeps (by their start).</summary>
        internal sealed record PlannedChunk(TimeSpan Start, TimeSpan End, TimeSpan KeepUntil)
        {
            public Timing Timing => new Timing(Start, End);
        }

        /// <summary>
        /// The chunks from 'start' to the end of the audio, planned in advance (they don't depend on the answers: they can be sent together).
        /// Each one keeps the subtitles that start before its last ChunkBufferZone (KeepUntil; the last one: all); the next one starts
        /// ChunkLead before that.
        /// </summary>
        internal static List<PlannedChunk> PlanChunks(TimeSpan start, TimeSpan audioEnd, TimeSpan maxChunkDuration)
        {
            if (maxChunkDuration <= ChunkBufferZone + ChunkLead + TimeSpan.FromSeconds(30))
                throw new InvalidOperationException($"MaxChunkDuration ({maxChunkDuration}) is too short for the batches: it must be more than {ChunkBufferZone + ChunkLead + TimeSpan.FromSeconds(30)} (the overlap of the chunks, and some audio).");
            var chunks = new List<PlannedChunk>();
            var chunkStart = start;
            while (chunkStart < audioEnd)
            {
                var chunkEnd = chunkStart + maxChunkDuration;
                if (chunkEnd >= audioEnd)
                {
                    chunks.Add(new PlannedChunk(chunkStart, audioEnd, TimeSpan.MaxValue));
                    break;
                }
                var keepUntil = chunkEnd - ChunkBufferZone;
                chunks.Add(new PlannedChunk(chunkStart, chunkEnd, keepUntil));
                chunkStart = keepUntil - ChunkLead;
            }
            return chunks;
        }

        /// <summary>
        /// The subtitles of a chunk that are kept: the ones that start in its zone (keepFrom - KeepUntil), except the ones already transcribed
        /// by the chunk before (in 'done'), a subtitle kept that it overlaps and that has:
        /// - its text (ex. the end of a sentence that started before keepFrom, heard again);
        /// - or, when it's mostly inside it (more than half of it), a similar text (60% of its pairs of characters: the same speech, cut
        ///   differently). A different text inside a long subtitle is kept: someone else talking at the same time (ex. a short "うん").
        ///   When in doubt, kept (a duplicate is seen in the review, a line lost is not).
        /// Not a subtitle that only touches one kept: two chunks don't give the same time to the same moment (ex. the next sentence, 300 ms
        /// before the end of the last one kept).
        /// </summary>
        internal static List<TimedItemWithMetadata> MergeChunkItems(
            IReadOnlyList<TimedItemWithMetadata> done,
            IReadOnlyList<TimedItemWithMetadata> chunkItems,
            TimeSpan keepFrom,
            TimeSpan keepUntil,
            string metadataName,
            out int nbOutside,
            out int nbAlreadyDone)
        {
            static string Normalize(string text) => new string((text ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c) && !char.IsSymbol(c)).ToArray());
            static TimeSpan Overlap(TimedItemWithMetadata a, TimedItemWithMetadata b)
            {
                var overlap = TimeSpanExtensions.Min(a.EndTime, b.EndTime) - TimeSpanExtensions.Max(a.StartTime, b.StartTime);
                return overlap > TimeSpan.Zero ? overlap : TimeSpan.Zero;
            }
            // (the share of the pairs of characters of 'text' that are in 'other'; a text of one character: none)
            static double PairsInOther(string text, string other)
            {
                if (text.Length < 2)
                    return 0;
                var pairs = Enumerable.Range(0, text.Length - 1).Select(i => text.Substring(i, 2)).ToList();
                return (double)pairs.Count(p => other.Contains(p, StringComparison.Ordinal)) / pairs.Count;
            }

            // (the subtitles done that can overlap this chunk: the end of the chunk before)
            var neighbors = done.Where(d => d.EndTime > keepFrom - TimeSpan.FromMinutes(1)).ToList();
            var inZone = chunkItems.Where(i => i.StartTime >= keepFrom && i.StartTime < keepUntil).ToList();
            nbOutside = chunkItems.Count - inZone.Count;
            var kept = new List<TimedItemWithMetadata>();
            nbAlreadyDone = 0;
            foreach (var item in inZone)
            {
                var text = Normalize(item.Metadata.Get(metadataName));
                var isAlreadyDone = neighbors.Any(d =>
                {
                    var overlap = Overlap(d, item);
                    if (overlap <= TimeSpan.Zero)
                        return false;
                    var doneText = Normalize(d.Metadata.Get(metadataName));
                    if (text.Length > 0 && doneText.Contains(text, StringComparison.Ordinal))
                        return true;
                    // (when in doubt, kept: a duplicate is seen in the review, a line lost is not; ex. measured: "そうね" inside "そうだよ、..."
                    //  is at 0.5, the same words spelled otherwise (kana / kanji) at 0.33)
                    return overlap.Ticks * 2 > (item.EndTime - item.StartTime).Ticks && PairsInOther(text, doneText) >= 0.6;
                });
                if (isAlreadyDone)
                    nbAlreadyDone++;
                else
                    kept.Add(item);
            }
            return kept;
        }

        /// <summary>
        /// BatchMaxMBSize: the chunks planned in advance (PlanChunks), sent in batches (as many as fit in BatchMaxMBSize), their subtitles
        /// merged in the order of the chunks (MergeChunkItems). Saved after each batch: a stop continues with the next one.
        /// </summary>
        private void TranscribeInBatches(
            SubtitleGeneratorContext context,
            Track transcription,
            JobState jobState,
            PcmAudio fullPcmAudio,
            BinaryDataExtractorCachedCollection binaryDataExtractors,
            DateTime processStartTime)
        {
            const double MB = 1024 * 1024;
            var maxBytes = (long)(this.BatchMaxMBSize.Value * MB);
            var keepFrom = jobState.KeepFrom ?? jobState.NextStartTime;
            var chunks = PlanChunks(jobState.NextStartTime, fullPcmAudio.EndTime, this.MaxChunkDuration);
            // (an engine that sends one request by call, ex. Google without UseBatchMode: the same chunks, one by call; was 'Multiple requests
            //  in IndependentMode are only supported when UseBatchMode is true' after the first chunk)
            var oneByCall = !this.Engine.CanSendSeveralRequests;
            context.WriteInfo(oneByCall
                ? $"{chunks.Count} chunk(s) planned, sent one by one (the engine doesn't send batches: BatchMaxMBSize is not used)."
                : $"{chunks.Count} chunk(s) planned, sent in batches of at most {this.BatchMaxMBSize:0.#} MB.");

            var index = 0;
            var isStopAfterRequested = false;
            while (index < chunks.Count)
            {
                // (safe point: the previous batch is saved)
                if (isStopAfterRequested)
                {
                    throw new UserStoppedWorkerException("Stopped after the request, as asked by the user.");
                }
                context.PauseIfClosing();

                // The chunks of this batch: as many as fit in BatchMaxMBSize (at least one)
                var batch = new List<(PlannedChunk Chunk, AIRequest Request)>();
                long batchBytes = 0;
                context.RunStep($"Prepare the batch from {GetChunkName(index + 1, chunks[index].Timing, fullPcmAudio.EndTime)}", _ =>
                {
                    while (index + batch.Count < chunks.Count)
                    {
                        var chunk = chunks[index + batch.Count];
                        var request = CreateRequestForFullAudio(context, processStartTime, index + batch.Count + 1, chunk.Timing, binaryDataExtractors);
                        var size = request.SystemParts.Concat(request.UserParts).Sum(p => p.EstimatedRequestBytes);
                        if (size > maxBytes && !oneByCall)
                            throw new Exception($"'{this.Id}': one chunk is {size / MB:0.0} MB, more than BatchMaxMBSize ({this.BatchMaxMBSize:0.#} MB): lower MaxChunkDuration or raise BatchMaxMBSize.");
                        if (batch.Count > 0 && (oneByCall || batchBytes + size > maxBytes))
                            break;
                        batchBytes += size;
                        batch.Add((chunk, request));
                    }
                    context.WriteInfo($"  {batch.Count} chunk(s), {batchBytes / MB:0.0} MB.");
                });
                // A pause asked while the batch was being prepared: it waits here, before it's sent. Also "Spending $ allowed" unchecked.
                context.PauseIfClosing(this.Engine);

                var first = batch[0].Chunk;
                var last = batch[batch.Count - 1].Chunk;
                var name = batch.Count == 1
                    ? GetChunkName(index + 1, first.Timing, fullPcmAudio.EndTime)
                    : $"chunks #{index + 1} to #{index + batch.Count}, {first.Start:hh\\:mm\\:ss} to {last.End:hh\\:mm\\:ss} of {fullPcmAudio.EndTime:hh\\:mm\\:ss}";
                var responses = SendRequests(context, batch.Select(b => b.Request).ToArray(), name, out isStopAfterRequested);
                if (responses.Length != batch.Count)
                    throw new Exception($"'{this.Id}': {batch.Count} chunk(s) sent, {responses.Length} response(s) received.");

                // The subtitles, in the order of the chunks (each chunk: compared with what the chunk before kept)
                for (var i = 0; i < batch.Count; i++)
                {
                    var (chunk, _) = batch[i];
                    var response = responses[i];
                    AddChunkInfoToCost(response, chunk.Timing);
                    // (an answer in text, without JSON (ex. "I'm unable to assist with..."): a refusal, see AIRefusal.GetTextRefusal)
                    response.RefusalReason ??= AIRefusal.GetTextRefusal(response.AssistantMessage);
                    if (response.RefusalReason != null && i > 0)
                    {
                        // (refused for its content, see AIRefusal: the chunks of the batch before it are kept, 'Continue' starts at this one)
                        jobState.NextStartTime = chunk.Start;
                        jobState.KeepFrom = keepFrom;
                        context.WIP.Save();
                    }
                    var chunkItems = context.RunStep(
                        $"Read the response of {GetChunkName(index + i + 1, chunk.Timing, fullPcmAudio.EndTime)}",
                        _ => HandleResponse(context, transcription, response, chunk.Start, chunk.End));
                    var kept = MergeChunkItems(transcription.Items, chunkItems, keepFrom, chunk.KeepUntil, this.MetadataProduced, out var nbOutside, out var nbAlreadyDone);
                    transcription.Items.AddRange(kept);
                    context.WriteInfo($"Chunk #{index + i + 1}: {kept.Count} subtitle(s) kept, {nbOutside} outside of its zone (done by the chunk before / after), {nbAlreadyDone} already kept by the chunk before.");
                    keepFrom = chunk.KeepUntil;
                }

                index += batch.Count;
                context.WriteInfo($"Current number of subtitles: {transcription.Items.Count}");
                jobState.NextStartTime = index < chunks.Count ? chunks[index].Start : fullPcmAudio.EndTime;
                jobState.KeepFrom = index < chunks.Count ? keepFrom : (TimeSpan?)null;
                context.WIP.Save();
            }
        }

        private static string GetChunkName(int number, ITiming timing, TimeSpan audioEnd)
            => $"chunk #{number}, {timing.StartTime:hh\\:mm\\:ss} to {timing.EndTime:hh\\:mm\\:ss} of {audioEnd:hh\\:mm\\:ss}";

        /// <summary>Sends the requests (one call: a batch when there are several), in an 'AI request' task that can be stopped / paused after.</summary>
        private AIResponse[] SendRequests(SubtitleGeneratorContext context, AIRequest[] requests, string name, out bool isStopAfterRequested)
        {
            AIResponse[] responses;
            // (the name of the transcription is already the name of the parent task)
            using (var requestNode = context.BeginTask("AI request", name))
            {
                AIEngineAPI.SetUpRequestNode(requestNode, this.Engine);
                try
                {
                    responses = this.Engine.Execute(context, requests);
                    isStopAfterRequested = requestNode.IsStopAfterRequested;
                }
                catch (UserStoppedWorkerException)
                {
                    requestNode.SetState(TaskState.Cancelled, "stopped by the user");
                    throw;
                }
                catch (NeedsUserException ex)
                {
                    // (not sent: the step waits for the user, ex. an API key)
                    requestNode.SetState(TaskState.Skipped, ex.Message);
                    throw;
                }
                catch (NotSupportedException ex) when (requests.Length > 1)
                {
                    requestNode.Fail(ex.Message);
                    throw new Exception($"'{this.Id}': the engine can't send several chunks in one call ({ex.Message}). Use an engine that sends a batch " +
                        "(Google with UseBatchMode), or set BatchMaxMBSize to null (one chunk at a time).", ex);
                }
                catch (Exception ex)
                {
                    requestNode.Fail(ex.Message);
                    throw;
                }
            }
            foreach (var response in responses)
            {
                if (response.AssistantMessage == null)
                {
                    throw new Exception($"'{this.GetType().Name}' does not support AIEngine type '{this.Engine.GetType().Name}'.");
                }
            }
            return responses;
        }

        private static void AddChunkInfoToCost(AIResponse response, ITiming chunkTiming)
        {
            if (response.Cost != null)
            {
                dynamic customInfos = response.Cost.CustomInfos ?? new ExpandoObject();
                customInfos.ChunkStartTime = $"{chunkTiming.StartTime:hh\\:mm\\:ss\\.fff}";
                customInfos.ChunkEndTime = $"{chunkTiming.EndTime:hh\\:mm\\:ss\\.fff}";
                customInfos.Duration = $"{chunkTiming.Duration:hh\\:mm\\:ss\\.fff}";
                response.Cost.CustomInfos = customInfos;
            }
        }

        private AIRequest CreateRequestForFullAudio(
            SubtitleGeneratorContext context,
            DateTime processStartTime,
            int requestNumber,
            ITiming timing,
            BinaryDataExtractorCachedCollection binaryDataExtractors)
        {
            var systemParts = new AIRequestPartCollection();
            var userParts = new AIRequestPartCollection();
            if (this.SystemPrompt != null)
            {
                systemParts.AddText(AIRequestSection.SystemPrompt, this.SystemPrompt.GetFinalText(context.Config.SourceLanguage));
            }

            if (this.UserPrompt != null)
            {
                userParts.AddText(AIRequestSection.SystemValidation, this.UserPrompt.GetFinalText(context.Config.SourceLanguage));
            }

            userParts.AddRange(binaryDataExtractors.GetNamedContentListForTiming(AIRequestSection.PrimaryNodes, timing).First().Value);

            return new AIRequest(
                processStartTime,
                requestNumber,
                this.Id,
                null,
                systemParts,
                userParts,
                this.MetadataProduced,
                $"{timing.StartTime:hh\\:mm\\:ss\\.fff} to {timing.EndTime:hh\\:mm\\:ss\\.fff} out of {context.WIP.TimelineMap.Duration:hh\\:mm\\:ss\\.fff}",
                timing.StartTime);
        }

        private class TranscriptionNode
        {
            public string StartTime { get; set; }
            public string EndTime { get; set; }
        }

        /// <summary>The subtitles of a response (all of them, or an error): the caller keeps the ones it wants. Its costs are added to the transcription.</summary>
        private List<TimedItemWithMetadata> HandleResponse(
                   SubtitleGeneratorContext context,
                   Track transcription,
                   AIResponse response,
                   TimeSpan chunkStartTime,
                   TimeSpan chunkEndTime,
                   string prefix = "")
        {
            transcription.Costs.Add(response.Cost);
            transcription.Costs.AddRange(response.AdditionalCosts);

            // (refused by the AI provider for its content: no answer, not a JSON error to fix (was 'AI JSON parsing error'), see AIRefusal)
            response.RefusalReason ??= AIRefusal.GetTextRefusal(response.AssistantMessage);
            if (response.RefusalReason != null)
            {
                // (the scene on hold: a restart doesn't send the same request again by itself (paid, refused again))
                context.HoldSceneAfterStep(AIRefusal.HoldReason(new[] { response }));
                if (response.RefusalReason == AIRefusal.AnsweredWithoutJson)
                    context.WriteError($"The AI wrote: \"{response.AssistantMessage.Trim()}\"");
                throw new Exception(AIRefusal.ErrorMessage(new[] { response },
                    "'Resume scene' sends it again (sometimes accepted the second time; otherwise, a shorter MaxChunkDuration changes what is sent together)."));
            }

            static string GetSegmentInformation(JToken segment)
            {
                var lineInfo = (IJsonLineInfo)segment;
                return (lineInfo != null && lineInfo.HasLineInfo())
                    ? $"Error in segment starting at line {lineInfo.LineNumber}, position {lineInfo.LinePosition}."
                    : $"Error in segment at unknown location.";
            }

            string textToParse = response.AssistantMessage;
            while (true)
            {
                string fixedJson = null;
                try
                {
                    fixedJson = AIEngineRunner.TryToFixReceivedJson(response.Request, textToParse, tryToFixEnd: false);
                    JArray responseArray;
                    using (var stringReader = new StringReader(fixedJson))
                    using (var jsonReader = new JsonTextReader(stringReader))
                    {
                        responseArray = JArray.Load(jsonReader);
                    }

                    if (responseArray == null) throw new Exception("Parsed JSON resulted in null.");

                    var pendingItems = new List<TimedItemWithMetadata>();
                    foreach (var segment in responseArray)
                    {
                        if (!(segment is JObject segmentObj))
                        {
                            throw new Exception($"Expected JSON object in array. {GetSegmentInformation(segment)}");
                        }

                        var node = segmentObj.ToObject<TranscriptionNode>();

                        if (string.IsNullOrWhiteSpace(node.StartTime))
                        {
                            throw new Exception($"StartTime is missing or empty. {GetSegmentInformation(segment)}");
                        }
                        if (string.IsNullOrWhiteSpace(node.EndTime))
                        {
                            throw new Exception($"EndTime is missing or empty. {GetSegmentInformation(segment)}");
                        }

                        var nodeStartTime = TimeSpanExtensions.FlexibleTimeSpanParse(node.StartTime);
                        var nodeEndTime = TimeSpanExtensions.FlexibleTimeSpanParse(node.EndTime);
                        var startTime = chunkStartTime + nodeStartTime;
                        var endTime = chunkStartTime + nodeEndTime;

                        if (endTime > chunkEndTime + TimeSpan.FromSeconds(1))
                        {
                            throw new Exception($"Received node with endtime {nodeEndTime} [{context.WIP.TimelineMap.ConvertToPartSpecificFileIndexAndTime(endTime)}] when audio chunk end is [{context.WIP.TimelineMap.ConvertToPartSpecificFileIndexAndTime(chunkEndTime)}]. {GetSegmentInformation(segment)}");
                        }

                        // Everything left is metadata
                        var extraMetadatas = new MetadataCollection();
                        foreach (var prop in segmentObj.Properties())
                        {
                            if (prop.Value != null
                              && !string.Equals(prop.Name, nameof(TranscriptionNode.StartTime), StringComparison.OrdinalIgnoreCase)
                              && !string.Equals(prop.Name, nameof(TranscriptionNode.EndTime), StringComparison.OrdinalIgnoreCase))
                            {
                                extraMetadatas[prop.Name] = prop.Value.ToString();
                            }
                        }

                        if (!extraMetadatas.ContainsKey(this.MetadataProduced))
                        {
                            if (extraMetadatas.TryGetValue(this.MetadataProduced, out var vt))
                            {
                                extraMetadatas[this.MetadataProduced] = vt;
                            }
                            else
                            {
                                throw new Exception($"Required metadata '{this.MetadataProduced}' is not present. {GetSegmentInformation(segment)}");
                            }
                        }

                        if (!string.IsNullOrEmpty(prefix))
                        {
                            extraMetadatas[this.MetadataProduced] = prefix + extraMetadatas[this.MetadataProduced];
                        }

                        var voiceText = extraMetadatas.Get(this.MetadataProduced) ?? string.Empty;

                        var pattern = this.TranscriptionToIgnorePatterns?.FirstOrDefault(p => p.Regex.IsMatch(voiceText));
                        if (pattern == null)
                        {
                            pendingItems.Add(new TimedItemWithMetadata(
                                startTime,
                                endTime,
                                extraMetadatas));
                        }
                        else
                        {
                            context.WriteInfo($"Ignoring '{pattern.Name}' transcription at [{context.WIP.TimelineMap.ConvertToPartSpecificFileIndexAndTime(startTime)}]: {voiceText}");
                        }
                    }

                    // --- SUCCESS ---
                    // (the entire chunk was parsed: the caller adds the subtitles it keeps)
                    response.Cost.NbItemsInResponse += pendingItems.Count;
                    return pendingItems;
                }
                catch (Exception ex)
                {
                    if (this.PromptUserOnError)
                    {
                        // Show the UI with the partially fixed JSON (if available) or the raw text
                        string userFixedText = JsonCorrectionHelper.PromptForFix(context, ex.Message, fixedJson ?? textToParse);

                        if (userFixedText != null)
                        {
                            textToParse = userFixedText;
                            continue; // Restart the loop with the user's manual fix
                        }
                        // If they cancel, let it fall through
                        // ('Cancel / Fail': the scene on hold, a restart doesn't send the chunk again by itself; 'Resume scene' sends it again)
                        context.HoldSceneAfterStep($"Answer to fix ('{GetId()}')");
                    }

                    throw;
                }
            }
        }

        public class TranscriptioToIgnorePattern
        {
            [ConfigDoc("The name of the pattern (shown in the warning, ex. \"MaybePointless:Kimochii\").")]
            [JsonProperty(Required = Required.DisallowNull)]
            public string Name { get; set; }
            [ConfigDoc("A regular expression on the text as it is (not case sensitive). It should take its own trailing spaces / punctuation (ex. \"[、。\\\\s…!！]*\"), so that the patterns can follow each other.")]
            [JsonProperty(Required = Required.DisallowNull)]
            public string Pattern { get; set; }
            private Regex _regex;

            [JsonIgnore]
            public Regex Regex
            {
                get
                {
                    _regex = _regex ?? new Regex($"^({this.Pattern})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
                    return _regex;
                }
            }

            public TranscriptioToIgnorePattern(string name, string pattern)
            {
                this.Name = name;
                this.Pattern = pattern;
                _regex = null;
            }
        }
    }
}