using FunscriptToolbox.SubtitlesVerbs.Infra;
using FunscriptToolbox.SubtitlesVerbs.Processors.Refiner;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Processors
{
    /// <summary>
    /// Reads each part of the video once (one ffmpeg) and, from it:
    /// - makes its light video ("video.mp4" => "video.FAST.mp4", MakeLightVideo): small and quick to seek (all key frames), with a clear
    ///   audio, played by the Review editor of the web UI (see SceneTimingEditor: the suffix of this step);
    /// - finds its title cards (TitleCardDetection: the frames of the zone of the cards, given to the detection while ffmpeg runs): they are
    ///   the items of its track, used by the preparer (TransformManualInputPreparer.TitleCardsSource).
    /// One part after the other: the lock 'ENC' is kept for all the parts of the scene (the parts of several scenes are not mixed). A part
    /// stopped is done again from its start; a part done is kept (its light video, its cards in the job state). A light video is written under
    /// a temporary name, then renamed: a file that is there is complete.
    /// The ffmpeg: the video decoded once (InputOptions: ex. by a graphic card), split, each branch shrunk first (LightVideoShrinkFilter,
    /// TitleCardDetection.ShrinkFilter: they depend on what decodes the video), then its own filters. Nothing here depends on a graphic card:
    /// it's all in the settings (see 'video-decoder-choice').
    /// </summary>
    [ConfigDoc("Reads each part of the video once, and makes its light video ('<video>.FAST.mp4': small and quick to seek, for the Review editor of the web UI) " +
        "and finds its title cards (the items of its track, added to the subtitles by the preparer, see its TitleCardsSource). One scene at a time (lock 'ENC'). " +
        "Decoding the video sets the pace (8K: ~1.2x real time on the CPU, ~2.5x with an NVIDIA graphic card): the light video costs little more.",
        Advice = "Run or not: 'video-processing-choice'; what decodes the video: 'video-decoder-choice'. The zone of the cards: TitleCardDetection.FfmpegFilter " +
            "(to set from what is seen in the light video, for the next scenes).")]
    public class VideoProcessor : TrackProducer
    {
        public class JobState
        {
            /// <summary>The cards found in each part, in the time of the part, by its file name (a part is there once it's done).</summary>
            public Dictionary<string, List<TitleCardSegment>> TitleCards { get; set; } = new Dictionary<string, List<TitleCardSegment>>(StringComparer.OrdinalIgnoreCase);

            /// <summary>
            /// 'Skip this step' (see SkipByUser): done with the parts already processed, the others are not processed (no title cards, no light
            /// video), even after a restart. 'Redo this step' (a new track) processes them again.
            /// </summary>
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public bool SkippedByUser { get; set; }
        }

        [ConfigDoc("The ffmpeg options before the input: what decodes the video (ex. an NVIDIA graphic card: \"-hwaccel cuda -hwaccel_output_format cuda\", " +
            "the frames kept on the card). null: the CPU.",
            Advice = "Set by 'video-decoder-choice', with the shrink filters that go with it (LightVideoShrinkFilter, TitleCardDetection.ShrinkFilter).")]
        [JsonProperty(Order = 20)]
        public string InputOptions { get; set; }

        [ConfigDoc("Makes the light video ('LightVideoFileSuffix'): smooth playback in the Review editor (mostly for VR videos).")]
        [JsonProperty(Order = 21)]
        public bool MakeLightVideo { get; set; } = true;

        [ConfigDoc("The light video: replaces the extension of the video (ex. \".FAST.mp4\"; a name that ends with '.FAST.mp4' is never taken for a scene).")]
        [JsonProperty(Order = 22, Required = Required.Always)]
        public string LightVideoFileSuffix { get; set; }

        [ConfigDoc("The light video: the ffmpeg filter that shrinks the decoded image first (ex. 512 high: \"scale=-2:512\"). It depends on what decodes the video " +
            "and must give frames in the memory (ex. with a graphic card: shrunk there, then 'hwdownload').",
            Advice = "Set by 'video-decoder-choice'.")]
        [JsonProperty(Order = 23, Required = Required.Always)]
        public string LightVideoShrinkFilter { get; set; }

        [ConfigDoc("The light video: the ffmpeg filter after the shrink, ex. the left eye of a VR video: \"crop=iw/2:ih:0:0\". null: none (ex. a 2D video, all of it).",
            Advice = "Set by the choice of the kind of video (VR / 2D).")]
        [JsonProperty(Order = 24)]
        public string LightVideoFilter { get; set; }

        [ConfigDoc("The light video: the rest of its ffmpeg parameters (after its video filters): the audio filter, the codecs.")]
        [JsonProperty(Order = 25, Required = Required.Always)]
        public string LightVideoEncodingParameters { get; set; }

        [ConfigDoc("The detection of the title cards (text on a black background), while the video is read: its zone, its levels.")]
        [JsonProperty(Order = 26, Required = Required.Always)]
        public TitleCardDetectorOptions TitleCardDetection { get; set; }

        [ConfigDoc("Runs beside the next steps of the scene (ex. the transcription): only the steps that need it wait for it (the preparer, for the title cards). " +
            "The videos of the scenes are still processed one at a time (lock 'ENC'). false: the scene waits for it here.")]
        [JsonProperty(Order = 27)]
        public bool RunInBackground { get; set; } = true;

        internal override bool RunsInBackground => this.RunInBackground;

        protected override string GetMetadataProduced() => null;
        protected override Language GetTrackLanguage(SubtitleGeneratorContext context) => context.Config.SourceLanguage;
        protected override string GetDefaultVerb() => "Processing";

        /// <summary>The light video of a part (null: not made by this step).</summary>
        internal string GetLightVideoPath(string partPath)
            => this.MakeLightVideo ? Path.ChangeExtension(partPath, this.LightVideoFileSuffix) : null;

        protected override void DescribeDataFlow(WorkerDataFlow flow)
        {
            base.DescribeDataFlow(flow);
            flow.Input(DataKind.Video, "video", "source");
            if (this.MakeLightVideo)
                flow.Output(DataKind.File, this.LightVideoFileSuffix);
        }

        protected override bool IsPrerequisitesMet(SubtitleGeneratorContext context, out string reason)
        {
            var missing = context.WIP.TimelineMap.GetFullPaths(context.WIP.ParentPath).FirstOrDefault(path => !File.Exists(path));
            if (missing != null)
            {
                reason = $"The video '{Path.GetFileName(missing)}' is not there.";
                return false;
            }
            reason = null;
            return true;
        }

        /// <summary>
        /// Done: its track (the cards of all the parts), and the light videos when they're made (one deleted: made again). Skipped by the user
        /// (SkipByUser): its track only (the parts not processed have no light video).
        /// </summary>
        protected override bool IsFinished(SubtitleGeneratorContext context)
        {
            return base.IsFinished(context)
                && (IsSkippedByUser(context)
                    || context.WIP.TimelineMap.GetFullPaths(context.WIP.ParentPath).All(path => GetLightVideoPath(path) is not string light || File.Exists(light)));
        }

        private bool IsSkippedByUser(SubtitleGeneratorContext context)
        {
            var skipped = false;
            context.WIP.ExecuteLocked(() => skipped = (context.WIP.Tracks.FirstOrDefault(t => t.Id == this.Id)?.CurrentJobState as JobState)?.SkippedByUser == true);
            return skipped;
        }

        internal override string SkipByUserLabel => this.MakeLightVideo ? "Skip the video processing" : "Skip the title cards";

        internal override string SkipByUserHint =>
            "Done without the parts not processed yet: the title cards of the parts already done are kept, the others have none"
            + (this.MakeLightVideo ? " and no light video" : "")
            + ". The scene then continues without waiting for it. Kept after a restart; 'Redo this step' (Flow tab) processes them again.";

        /// <summary>(see SubtitleWorker.SkipByUser) The track: the cards of the parts already processed, finished; JobState.SkippedByUser.</summary>
        internal override void SkipByUser(SubtitleGeneratorContext context)
        {
            EnsureDataObjectExists(context);
            var nbParts = context.WIP.TimelineMap.Segments.Count();
            var nbDone = 0;
            context.WIP.ExecuteLocked(() =>
            {
                var track = context.WIP.Tracks.First(t => t.Id == this.Id);
                if (track.CurrentJobState is not JobState jobState)
                {
                    jobState = new JobState();
                    track.CurrentJobState = jobState;
                }
                jobState.SkippedByUser = true;
                nbDone = context.WIP.TimelineMap.Segments.Count(s => jobState.TitleCards.ContainsKey(s.Filename));
                FillTrack(context, track, jobState);
            });
            context.WriteInfo($"{TypeAndId} skipped by you: the title cards of {nbDone} of {nbParts} part(s) are kept, the other parts are not processed.");
        }

        /// <summary>The track: the cards of the parts processed, in the time of the whole scene; finished. (with the lock of the .wipsubtitles)</summary>
        private static void FillTrack(SubtitleGeneratorContext context, Track track, JobState jobState)
        {
            track.Items.Clear();
            foreach (var segment in context.WIP.TimelineMap.Segments)
            {
                if (jobState.TitleCards.TryGetValue(segment.Filename, out var cards))
                    track.Items.AddRange(cards.Select(c => new TimedItemWithMetadata(segment.Offset + c.StartTime, segment.Offset + c.EndTime)));
            }
            track.MarkAsFinished();
        }

        protected override void DoWorkInternal(SubtitleGeneratorContext context, Track track)
        {
            var options = this.TitleCardDetection ?? throw new Exception($"'{this.Id}': the 'TitleCardDetection' settings (the zone of the cards...) are missing.");
            // (fails here, not in the middle of the video: a filter missing)
            var detector = new TitleCardDetector(options);
            JobState jobState = null;
            context.WIP.ExecuteLocked(() =>
            {
                jobState = track.CurrentJobState as JobState;
                if (jobState == null)
                {
                    jobState = new JobState();
                    track.CurrentJobState = jobState;
                }
            });

            var segments = context.WIP.TimelineMap.Segments.ToArray();
            // (taken for the first part to do, kept until the last one)
            IDisposable encodingLock = null;
            var lockDescription = segments.Length > 1
                ? $"ffmpeg: processing the videos of the {segments.Length} parts"
                : "ffmpeg: processing the video";
            // 'Pause scene' / 'Pause all' during a part: ffmpeg suspended where it is, the lock 'ENC' released (another scene can process its
            // video); resumed: 'ENC' taken back (it can wait), then ffmpeg resumed. Stop while paused: ffmpeg killed, the part is done again
            // from its start at the next run. A 'Reload': the part in progress is finished first (paused: once resumed), see the loop.
            const string stopHint = "Stop the processing of the video (this part is done again, from its start, at the next run).";
            // (it costs nothing: paused while it waits for 'ENC' too, see AcquireUntilSceneEnds)
            var stepNode = TaskScope.Current;
            stepNode.SetFreeWork();
            // 'Skip the title cards' beside its Stop: what it's doing stops right away (ffmpeg killed, the wait for 'ENC' ended), the step
            // ends with the parts already done (like SkipByUser, the button of a step stopped or failed)
            stepNode.SetSkippable(this.SkipByUserLabel, this.SkipByUserHint);
            var skipped = false;
            bool IsSkipping(Exception ex) => (ex is OperationCanceledException || ex is UserStoppedWorkerException)
                && stepNode.IsSkipRequested
                && !context.BackgroundCancellation.IsCancellationRequested;
            bool PauseIfRequested(Action suspend, Action resume) => context.PauseFreeWorkIfRequested(
                TaskScope.Current,
                suspend,
                resume,
                () => { encodingLock?.Dispose(); encodingLock = null; },
                // (resumed: waiting for 'ENC' again, ended by Stop (the task of the part; ffmpeg killed then, see FfmpegHelper), not by a
                //  'Reload' (the part is finished first). The end of the wait clears the Stop of the task: set again)
                () =>
                {
                    encodingLock ??= context.AcquireUntilSceneEnds(context.Locks.VideoEncoding, lockDescription, cancellable: true, endOnRestart: false);
                    TaskScope.Current.SetCancellable(stopHint);
                },
                () => context.PollStopRequest(),
                stopOnRestart: false);
            try
            {
                for (var index = 0; index < segments.Length; index++)
                {
                    var segment = segments[index];
                    var partPath = Path.Combine(context.WIP.ParentPath, segment.Filename);
                    var lightPath = GetLightVideoPath(partPath);
                    var needsLight = lightPath != null && !File.Exists(lightPath);
                    var needsCards = !jobState.TitleCards.ContainsKey(segment.Filename);
                    // (skipped by the user: the parts not processed stay that way, ex. run again for a change of its configuration)
                    if (jobState.SkippedByUser || (!needsLight && !needsCards))
                        continue;

                    // (skip asked between two parts: its stop request, not seen by anything, used here)
                    if (stepNode.IsSkipRequested)
                    {
                        stepNode.ConsumeCancelRequest();
                        skipped = true;
                        break;
                    }

                    // ('Reload' of the scene: the part in progress was finished (not stopped for it), the scene is started again before the next one)
                    context.ThrowIfRestartRequested();

                    // (safe point between two parts: a part that is done is kept; Pause / Close stop here, before the next one.
                    //  While paused, the lock is released: the other scenes can process their videos. Checked again once the lock is
                    //  obtained: a pause asked while waiting for it (other scenes) is seen before a new part)
                    while (true)
                    {
                        if (context.Output.GetPauseAtSafePointReason(context.SceneNodeId) != null)
                        {
                            encodingLock?.Dispose();
                            encodingLock = null;
                            context.PauseIfClosing();
                        }
                        if (encodingLock != null)
                            break;
                        // (the wait ends when the scene ends: in the background, or a 'Reload'; or its Stop. Its '⏸ Pause': it lets the
                        //  others go first, see AcquireUntilSceneEnds)
                        encodingLock = context.AcquireUntilSceneEnds(context.Locks.VideoEncoding, lockDescription, cancellable: true);
                    }

                    var partText = segments.Length > 1 ? $" (part {index + 1} of {segments.Length})" : string.Empty;
                    var what = needsLight && needsCards ? $"'{Path.GetFileName(lightPath)}' and the title cards" : needsLight ? $"'{Path.GetFileName(lightPath)}'" : "the title cards";
                    context.RunStep($"Process '{segment.Filename}': {what}{partText}", node =>
                    {
                        // (not the real name until it's complete: a stopped ffmpeg leaves no incomplete file that looks done.
                        //  '.partial': not a video extension, so not found as a new video by a rescan)
                        var partialPath = needsLight ? lightPath + ".partial" : null;
                        try
                        {
                            node.SetFreeWork();
                            var cards = ProcessPart(context, detector, partPath, needsLight ? partialPath : null, needsLight ? GetFfmpegFormat(lightPath) : null,
                                needsCards, segment.Duration, stopHint, PauseIfRequested);
                            if (needsCards)
                            {
                                context.WIP.ExecuteLocked(() => jobState.TitleCards[segment.Filename] = cards ?? new List<TitleCardSegment>());
                                node.AddLogLine($"{cards?.Count ?? 0} title card(s) found in '{segment.Filename}'.");
                            }
                            if (needsLight)
                                File.Move(partialPath, lightPath, overwrite: true);
                        }
                        catch (Exception ex) when (IsSkipping(ex))
                        {
                            // ('Skip the title cards': this part is not processed, the step ends with the parts done)
                            node.SetState(TaskState.Skipped, "skipped by you");
                            skipped = true;
                        }
                        catch (OperationCanceledException) when (!context.BackgroundCancellation.IsCancellationRequested)
                        {
                            // (the Stop button (a 'Reload' doesn't stop a part); when the scene ends, see SubtitleWorker: not stopped by the user)
                            throw new UserStoppedWorkerException();
                        }
                        finally
                        {
                            // (an incomplete file that can't be deleted (ex. still open somewhere) doesn't hide why it ended:
                            //  stopped by the user, ffmpeg failed; it's overwritten the next time)
                            try
                            {
                                if (partialPath != null && File.Exists(partialPath))
                                    File.Delete(partialPath);
                            }
                            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                            {
                                node.AddLogLine($"Can't delete '{Path.GetFileName(partialPath)}' (it's overwritten the next time): {ex.Message}", ConsoleColor.Yellow);
                            }
                        }
                    });
                    if (skipped)
                        break;
                    // (the cards of this part: saved, kept if the next part is stopped; in the background, by the scene at its next safe point)
                    context.SaveWip();
                }
            }
            catch (Exception ex) when (IsSkipping(ex))
            {
                // (asked while it waits for 'ENC' or while it's paused)
                skipped = true;
            }
            finally
            {
                encodingLock?.Dispose();
                stepNode.SetSkippable(null, null);
            }

            // (asked once all the parts were done: nothing skipped, its stop request not seen by anything, used here)
            if (!skipped && stepNode.IsSkipRequested)
                stepNode.ConsumeCancelRequest();

            // The track: the cards of all the parts, in the time of the whole scene
            var nbDone = 0;
            context.WIP.ExecuteLocked(() =>
            {
                if (skipped)
                    jobState.SkippedByUser = true;
                nbDone = segments.Count(s => jobState.TitleCards.ContainsKey(s.Filename));
                FillTrack(context, track, jobState);
            });
            context.WriteInfo(skipped
                ? $"  {TypeAndId} skipped by you: {track.Items.Count} title card(s) found in {nbDone} of {segments.Length} part(s), the other parts are not processed."
                : $"  {track.Items.Count} title card(s) found.");
            context.SaveWip();
        }

        /// <summary>
        /// One ffmpeg for a part: its light video (lightPath not null) and / or its title cards (withCards: the cards, otherwise null).
        /// The video decoded once (InputOptions), split, each branch shrunk first (where the video is decoded, ex. on a graphic card: copying the
        /// full frames of an 8K video to the memory costs more than the card saves), then its own filters; its outputs used with -map.
        /// </summary>
        private List<TitleCardSegment> ProcessPart(
            SubtitleGeneratorContext context,
            TitleCardDetector detector,
            string partPath,
            string lightPath,
            string lightFormat,
            bool withCards,
            TimeSpan duration,
            string stopHint,
            Func<Action, Action, bool> pauseIfRequested)
        {
            // (the Stop button, the end of the scene (the part is done again from its start). 'Close' and a 'Reload' wait for the end of
            //  the part (see the safe point between the parts); 'Pause scene' / 'Pause all': suspended, see pauseIfRequested)
            bool ShouldStop() => context.PollStopRequest();

            double fps = 0;
            int frameSize = 0;
            if (withCards)
            {
                fps = detector.GetFpsAsync(partPath).GetAwaiter().GetResult();
                frameSize = detector.GetFrameSizeAsync(partPath, fps, this.InputOptions).GetAwaiter().GetResult();
            }
            List<TitleCardSegment> cards = null;
            Func<System.IO.Stream, System.Threading.CancellationToken, System.Threading.Tasks.Task> readFrames = withCards
                ? async (stream, ct) => cards = await detector.AnalyzeFramesAsync(stream, frameSize, fps, TimeSpan.Zero, null, ct)
                : null;

            var branches = new List<string>();
            if (lightPath != null)
                branches.Add($"{this.LightVideoShrinkFilter}{(string.IsNullOrWhiteSpace(this.LightVideoFilter) ? string.Empty : "," + this.LightVideoFilter)}[light]");
            if (withCards)
                branches.Add($"{detector.GetFramesFilter(fps)}[cards]");
            var filterComplex = branches.Count == 1
                ? $"[0:v]{branches[0]}"
                : $"[0:v]split=2[v1][v2];[v1]{branches[0]};[v2]{branches[1]}";
            context.FfmpegHelper.CreateVideosWithFrames(
                partPath,
                this.InputOptions,
                filterComplex,
                lightPath != null
                    // (the audio of the video: '?', a video without audio works too)
                    ? new[] { (lightPath, lightFormat, $"-map \"[light]\" -map \"0:a?\" {this.LightVideoEncodingParameters}") }
                    : Array.Empty<(string, string, string)>(),
                withCards ? "-map \"[cards]\"" : null,
                readFrames,
                duration,
                stopHint,
                ShouldStop,
                pauseIfRequested);
            return cards;
        }

        /// <summary>The container of the video (ffmpeg -f), from the extension of its real name (the temporary name doesn't tell it).</summary>
        private static string GetFfmpegFormat(string outputPath)
        {
            var extension = Path.GetExtension(outputPath).TrimStart('.').ToLowerInvariant();
            switch (extension)
            {
                case "mp4":
                case "mov":
                case "webm":
                case "avi":
                    return extension;
                case "mkv":
                    return "matroska";
                default:
                    throw new Exception($"The extension of '{Path.GetFileName(outputPath)}' (LightVideoFileSuffix) is not a video format known by this step: use .mp4, .mov, .webm, .avi or .mkv.");
            }
        }
    }
}
