using FunscriptToolbox.SubtitlesVerbs.Inputs;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using FunscriptToolbox.SubtitlesVerbs.Processors;
using FunscriptToolbox.SubtitlesVerbs.Processors.Refiner;
using System;
using Newtonsoft.Json;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// The data of the 'Timing' editor of the web UI, for a scene (see <see cref="ITimingEditor"/>).
    /// What can be edited comes from the configuration of the scene:
    /// - the reviews: the ones of the enabled 'TransformReview' (their subtitles are in the job state of their transcription,
    ///   in the .wipsubtitles; the file, ex. '.manual-input.srt', is written by the worker when the review is done),
    /// - the terrain settings: the ones of the enabled 'TranscriberAIManualInputPreparer' that refine the timings (for their audio).
    /// The context of the scene is read each time (the scene can be loaded again, ex. 'Retry').
    /// </summary>
    internal class SceneTimingEditor : ITimingEditor
    {
        /// <summary>
        /// The suffix of the light video of a part, next to it, replacing its extension (ex. "video.FAST.mp4"): the one of the step that
        /// makes it (VideoProcessor, enabled or not: a light video made before is played). null: none in the configuration.
        /// </summary>
        private string LightVideoSuffix => (r_context.Config?.Workers ?? Array.Empty<SubtitleWorker>())
            .OfType<Processors.VideoProcessor>()
            .Select(w => w.LightVideoFileSuffix)
            .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));

        private const int MaxNbBins = 8000;

        private readonly SubtitleGeneratorContext r_context;

        public SceneTimingEditor(SubtitleGeneratorContext context)
        {
            r_context = context;
        }

        private WorkInProgressSubtitles Wip => r_context.WIP
            ?? throw new TimingEditorException("The scene is not loaded (yet).");

        private SubtitleGeneratorConfig Config => r_context.Config
            ?? throw new TimingEditorException("The configuration of the scene is not loaded (yet).");

        // ---- What can be edited / played ----

        private IEnumerable<TransformReview> GetReviewWorkers()
            => (Config.Workers ?? Array.Empty<SubtitleWorker>())
                .OfType<TransformReview>()
                .Where(w => w.Enabled);

        private IEnumerable<TransformManualInputPreparer> GetTerrainWorkers()
            => (Config.Workers ?? Array.Empty<SubtitleWorker>())
                .OfType<TransformManualInputPreparer>()
                .Where(w => w.Enabled && w.RefineTiming?.Enabled == true && !string.IsNullOrEmpty(w.RefineTiming.SourceAudioIdForTerrain));

        /// <summary>The parts of the scene, with known durations (otherwise the subtitles can't be placed in the time of the scene).</summary>
        private TimelineSegment[] GetParts(WorkInProgressSubtitles wip)
        {
            var map = wip.TimelineMap;
            if (map?.Segments == null || map.Segments.Length == 0)
                throw new TimingEditorException("The scene has no video part.");
            if (map.Duration <= TimeSpan.Zero)
                throw new TimingEditorException("The duration of the video(s) is not known yet (the audio is not extracted yet).");
            return map.Segments;
        }

        private TransformReview GetReviewWorker(string reviewId)
            => GetReviewWorkers().FirstOrDefault(w => w.Id == reviewId)
                ?? throw new TimingEditorException($"'{reviewId}' is not a review of this scene (TransformReview).");

        private AudioExtraction[] GetAudioExtractions(WorkInProgressSubtitles wip)
        {
            AudioExtraction[] result = null;
            // (the scene can be adding an audio extraction right now)
            for (var attempt = 0; result == null; attempt++)
            {
                try
                {
                    wip.ExecuteLocked(() => result = wip.AudioExtractions?.ToArray() ?? Array.Empty<AudioExtraction>());
                }
                catch (InvalidOperationException) when (attempt < 3) { }
            }
            return result;
        }

        private PcmAudio GetPcmAudio(string audioId)
        {
            var extraction = GetAudioExtractions(Wip).FirstOrDefault(a => a.Id == audioId)
                ?? throw new TimingEditorException($"Unknown audio '{audioId}'.");
            return extraction.IsFinished
                ? extraction.PcmAudio
                : throw new TimingEditorException($"The audio '{audioId}' is not extracted yet.");
        }

        public object GetInfo()
        {
            var wip = Wip;
            var parts = GetParts(wip);
            var terrainWorkers = GetTerrainWorkers().ToArray();
            return new
            {
                durationMs = (long)wip.TimelineMap.Duration.TotalMilliseconds,
                parts = parts.Select((p, index) => new
                {
                    index,
                    filename = p.Filename,
                    offsetMs = (long)p.Offset.TotalMilliseconds,
                    durationMs = (long)p.Duration.TotalMilliseconds,
                    // "light": its .FAST.mp4; "original": the video itself (no light video: can be heavy to play); null: none
                    video = GetPlayedVideo(wip, p, false).kind,
                    // (the videos there are: the user chooses which one is played)
                    hasLight = File.Exists(GetLightVideoFullPath(wip, p)),
                    hasOriginal = File.Exists(Path.Combine(wip.ParentPath, p.Filename))
                }).ToArray(),
                lightVideoSuffix = LightVideoSuffix,
                reviews = GetReviewWorkers().Select(w =>
                {
                    TransformReview.JobState jobState = null;
                    wip.ExecuteLocked(() => jobState = w.GetJobState(wip));
                    return new
                    {
                        id = w.Id,
                        worker = w.TypeAndId,
                        fileSuffix = w.FileSuffix,
                        state = jobState == null ? "not started" : jobState.IsDone ? "done" : "to review"
                    };
                }).ToArray(),
                audios = GetAudioExtractions(wip).Select(a => new
                {
                    id = a.Id,
                    finished = a.IsFinished
                }).ToArray(),
                // (the audio of the terrain of the preparer: the one the timings were refined with)
                terrainSources = terrainWorkers.Select(w => new
                {
                    audioId = w.RefineTiming.SourceAudioIdForTerrain,
                    worker = w.TypeAndId,
                    valleyReach = w.RefineTiming.ValleyReach
                }).ToArray()
            };
        }

        /// <summary>The light video of a part (null: no light video in the configuration).</summary>
        private string GetLightVideoFullPath(WorkInProgressSubtitles wip, TimelineSegment part)
        {
            var suffix = LightVideoSuffix;
            return suffix == null ? null : Path.ChangeExtension(Path.Combine(wip.ParentPath, part.Filename), suffix);
        }

        /// <summary>
        /// The video played for a part: its light video (made by the 'video-processing' step), otherwise the video itself
        /// (ex. a 2D video doesn't need a light one; a big one, ex. 8K, can be choppy, and the browser may not be able to play its codec).
        /// preferOriginal (chosen by the user, ex. for a sharper image): the video itself first, otherwise its light video.
        /// </summary>
        private (string path, string kind) GetPlayedVideo(WorkInProgressSubtitles wip, TimelineSegment part, bool preferOriginal)
        {
            var light = GetLightVideoFullPath(wip, part);
            var original = Path.Combine(wip.ParentPath, part.Filename);
            if (preferOriginal && File.Exists(original))
                return (original, "original");
            if (light != null && File.Exists(light))
                return (light, "light");
            if (File.Exists(original))
                return (original, "original");
            return (null, null);
        }

        public string GetVideoPath(int partIndex, bool original)
        {
            var wip = Wip;
            var parts = GetParts(wip);
            if (partIndex < 0 || partIndex >= parts.Length)
                return null;
            return GetPlayedVideo(wip, parts[partIndex], original).path;
        }

        public byte[] GetTrainingImage(string metadataName, TimeSpan start, TimeSpan end)
        {
            if (string.IsNullOrWhiteSpace(metadataName))
                throw new TimingEditorException("Invalid or missing 'meta'.");
            // (the first enabled worker with a screenshot extractor for this metadata (MetadataForTraining): its screenshot, the same as
            //  the one it sends to the AI for a reference node (the original video, its filter: ex. the projection of a VR video))
            var workers = SceneFlowGraph.GetWorkers(Config);
            for (var index = 0; index < workers.Length; index++)
            {
                if (!workers[index].Enabled)
                    continue;
                var extractor = SceneFlowInspector.GetImageExtractors(workers[index])
                    .FirstOrDefault(e => string.Equals(e.MetadataForTraining, metadataName, StringComparison.OrdinalIgnoreCase));
                if (extractor != null)
                    return SceneFlowInspector.GetImage(r_context, $"w{index}", extractor.OutputFieldName, start, end)
                        ?? throw new TimingEditorException($"The screenshot of '{extractor.OutputFieldName}' could not be taken.");
            }
            throw new TimingEditorException($"No enabled step sends a screenshot for {{{metadataName}}} (MetadataForTraining of a screenshot).");
        }

        // ---- The subtitles ----

        // (the subtitles of a review are in the job state of its transcription: read / changed while no save of the .wipsubtitles is in progress)

        private static string KeyOf(TimeSpan start, TimeSpan end) => $"{(long)start.TotalMilliseconds}-{(long)end.TotalMilliseconds}";

        private static string StampOf(TransformReview.JobState jobState) => $"v{jobState.Version}";

        /// <summary>Changes the job state of a review (not done), then saves the .wipsubtitles.</summary>
        private T ChangeReview<T>(string reviewId, Func<TransformReview.JobState, T> change)
        {
            var wip = Wip;
            var worker = GetReviewWorker(reviewId);
            T result = default;
            wip.ExecuteLocked(() =>
            {
                var jobState = worker.GetJobState(wip)
                    ?? throw new TimingEditorException("The review hasn't started yet.");
                if (jobState.IsDone)
                    throw new TimingEditorException("The review is done: it can't be changed here anymore (the file can still be edited by hand: its metadata are always used, its timings only until they are frozen by the next steps).");
                result = change(jobState);
            });
            SaveWip(wip);
            return result;
        }

        private static void SaveWip(WorkInProgressSubtitles wip)
        {
            // (the scene can be changing something in it right now: tried again)
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    wip.Save();
                    return;
                }
                catch (InvalidOperationException) when (attempt < 5)
                {
                    System.Threading.Thread.Sleep(200);
                }
            }
        }

        public object LoadSubtitles(string reviewId)
        {
            var wip = Wip;
            var worker = GetReviewWorker(reviewId);
            // A review done: its file as it is now (maybe changed by hand since), its timings locked, its metadata can still be changed
            // (see SaveDoneReviewMetadata). (read before the lock of the .wipsubtitles: it's on the disk)
            var isDone = ReadWip(wip, () => worker.GetJobState(wip)?.IsDone == true);
            var fileSubtitles = isDone ? worker.ReadFileSubtitles(wip) : null;
            object result = null;
            wip.ExecuteLocked(() =>
            {
                var jobState = worker.GetJobState(wip);
                if (jobState == null)
                    return;
                var byKey = new Dictionary<string, TransformReview.ReviewItem>();
                foreach (var item in jobState.Items)
                    byKey[KeyOf(item.StartTime, item.EndTime)] = item;
                result = new
                {
                    stamp = fileSubtitles != null ? StampOfFile(fileSubtitles) : StampOf(jobState),
                    done = jobState.IsDone,
                    // (done, with its file: only its metadata can be changed, saved in the file)
                    metadataOnly = fileSubtitles != null,
                    origin = jobState.Origin,
                    activeMs = (long)jobState.ActiveTime.TotalMilliseconds,
                    fileSuffix = worker.FileSuffix,
                    // The 'Speakers' pass: the metadata to set (null: no 'Speakers' pass), and the list of the speakers
                    speakersConfig = worker.HasSpeakersPass
                        ? new { speaker = worker.SpeakerMetadata, ongoing = worker.OngoingSpeakersMetadata }
                        : null,
                    speakers = (jobState.Speakers ?? new List<TransformReview.ReviewSpeaker>()).Select(sp => new { name = sp.Name, alias = sp.Alias, image = sp.Image, noIdentification = sp.NoIdentification }).ToArray(),
                    // (the parts listened to, to validate the gaps)
                    gaps = (jobState.ValidatedGaps ?? new List<TransformReview.ReviewTimeRange>())
                        .Select(r => new { s = (long)r.Start.TotalMilliseconds, e = (long)r.End.TotalMilliseconds }).ToArray(),
                    subtitles = fileSubtitles != null
                        ? fileSubtitles.Select(f =>
                        {
                            byKey.TryGetValue(KeyOf(f.StartTime, f.EndTime), out var item);
                            return new
                            {
                                s = (long)f.StartTime.TotalMilliseconds,
                                e = (long)f.EndTime.TotalMilliseconds,
                                lines = f.Lines,
                                f = item?.Finalized ?? false,
                                sc = item?.SpeakerConfirmed ?? false
                            };
                        }).ToArray()
                        : jobState.Items.OrderBy(i => i.StartTime).Select(i => new
                        {
                            s = (long)i.StartTime.TotalMilliseconds,
                            e = (long)i.EndTime.TotalMilliseconds,
                            lines = i.Lines ?? Array.Empty<string>(),
                            // (its timing finalized by the user)
                            f = i.Finalized,
                            // (its speaker chosen / confirmed by the user, ex. {Speaker:Multiple} from the AI: to do until then)
                            sc = i.SpeakerConfirmed
                        }).ToArray()
                };
            });
            return result;
        }

        /// <summary>The stamp of the file of a review done: its content (changed since it was loaded, ex. by hand: a conflict).</summary>
        private static string StampOfFile(IEnumerable<FunscriptToolbox.Core.Subtitle> subtitles)
        {
            var text = string.Join("\n\n", subtitles.Select(s => $"{(long)s.StartTime.TotalMilliseconds}-{(long)s.EndTime.TotalMilliseconds}\n{string.Join("\n", s.Lines)}"));
            using var sha = System.Security.Cryptography.SHA256.Create();
            return "f" + Convert.ToHexString(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text))).Substring(0, 16);
        }

        private static readonly System.Text.RegularExpressions.Regex rs_metadataInLine = new System.Text.RegularExpressions.Regex(@"\{[^{}]*\}");

        /// <summary>The lines of a subtitle without its metadata ({Name:Value}): what can't change in a review done.</summary>
        private static string TextWithoutMetadata(IEnumerable<string> lines)
            => string.Join("\n", (lines ?? Array.Empty<string>()).Select(l => rs_metadataInLine.Replace(l ?? string.Empty, string.Empty).Trim()).Where(l => l.Length > 0));

        /// <summary>
        /// A review done: its metadata changed in the Review editor (ex. {OngoingContext:...}), written in its file (its timings and its text
        /// can't change: the next steps used them). Used at the next run of the scene (the file is imported again); the steps already done
        /// keep what they had, unless they are done again. Returns the new stamp.
        /// </summary>
        public string SaveDoneReviewMetadata(string reviewId, string stamp, bool force, TimingEditorSubtitle[] subtitles)
        {
            if (subtitles == null)
                throw new TimingEditorException("No subtitles received.");
            var wip = Wip;
            var worker = GetReviewWorker(reviewId);
            if (!ReadWip(wip, () => worker.GetJobState(wip)?.IsDone == true))
                throw new TimingEditorException("The review isn't done: it's saved with its timings (💾 Save).");
            var current = worker.ReadFileSubtitles(wip)
                ?? throw new TimingEditorException($"The file '{worker.FileSuffix}' isn't there anymore: it's written again at the next run of the scene.");
            if (!force && StampOfFile(current) != stamp)
                throw new TimingEditorConflictException($"The file '{worker.FileSuffix}' was changed since it was loaded in this page (by hand, or from another page).");
            var sent = subtitles.OrderBy(s => s.S).ThenBy(s => s.E).ToArray();
            if (sent.Length != current.Length)
                throw new TimingEditorException("The review is done: subtitles can't be added or removed anymore (only their metadata changed).");
            var updated = new FunscriptToolbox.Core.Subtitle[current.Length];
            for (var i = 0; i < current.Length; i++)
            {
                var before = current[i];
                if (sent[i].S != (long)before.StartTime.TotalMilliseconds || sent[i].E != (long)before.EndTime.TotalMilliseconds)
                    throw new TimingEditorException($"#{i + 1}: the review is done, its timings can't be changed anymore (only the metadata).");
                var lines = TransformReview.SplitLines(sent[i].Lines ?? Array.Empty<string>());
                if (TextWithoutMetadata(lines) != TextWithoutMetadata(before.Lines))
                    throw new TimingEditorException($"#{i + 1}: the review is done, only its metadata ({{Name:Value}}) can be changed.");
                updated[i] = new FunscriptToolbox.Core.Subtitle(before.StartTime, before.EndTime, lines);
            }
            worker.RewriteFile(r_context, updated);
            SaveWip(wip);
            return StampOfFile(updated);
        }

        // ---- The Viewer: the subtitles of the scene, read only (see GetSources) ----

        private const string ReviewSourcePrefix = "review:";
        private const string TrackSourcePrefix = "track:";
        private const string SrtSourcePrefix = "srt:";
        /// <summary>A layer of a step (see IProvidesDebugLayers): 'layer:&lt;id of the step&gt;|&lt;name of the layer&gt;'.</summary>
        private const string LayerSourcePrefix = "layer:";
        private const char LayerSeparator = '|';

        private IEnumerable<SubtitleWorker> GetLayerWorkers()
            => (Config.Workers ?? Array.Empty<SubtitleWorker>())
                .Where(w => w.Enabled && w is IProvidesDebugLayers);

        /// <summary>
        /// The layers built by GetSources, by id of step: the rows read right after (ex. when the Viewer opens) don't build them again.
        /// GetSources (⟳ in the Viewer) always builds them again (a step running changes them).
        /// </summary>
        private static readonly TimeSpan LayersCacheDuration = TimeSpan.FromSeconds(15);
        private readonly object r_layersLock = new object();
        private readonly Dictionary<string, (DateTime BuiltAt, List<DebugLayer> Layers)> r_layersCache = new Dictionary<string, (DateTime, List<DebugLayer>)>();

        /// <summary>The layers of a step (built outside the lock of the .wipsubtitles: the step takes what it needs, see IProvidesDebugLayers).</summary>
        private List<DebugLayer> GetLayers(SubtitleWorker worker, bool useCache)
        {
            lock (r_layersLock)
            {
                if (useCache && r_layersCache.TryGetValue(worker.Id, out var cached) && DateTime.UtcNow - cached.BuiltAt < LayersCacheDuration)
                    return cached.Layers;
            }
            List<DebugLayer> layers = null;
            // (the step can be changing what it reads right now: tried again)
            for (var attempt = 0; layers == null; attempt++)
            {
                try
                {
                    layers = ((IProvidesDebugLayers)worker).GetDebugLayers(r_context)?.ToList() ?? new List<DebugLayer>();
                }
                catch (InvalidOperationException) when (attempt < 3) { }
            }
            lock (r_layersLock)
            {
                r_layersCache[worker.Id] = (DateTime.UtcNow, layers);
            }
            return layers;
        }

        /// <summary>The lines of an item of a layer: its text, then what the step knows about it, one '{Key:Value}' by line (shown as chips).</summary>
        private static string[] LinesOf(DebugLayerItem item)
        {
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(item.Text))
                lines.AddRange(TransformReview.SplitLines(new[] { item.Text }));
            foreach (var info in item.Info)
                lines.Add($"{{{info.Key}:{(info.Value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Replace("}", ")")}}}");
            return lines.ToArray();
        }

        /// <summary>Reads something of the .wipsubtitles (the scene can be changing it right now: tried again).</summary>
        private static T ReadWip<T>(WorkInProgressSubtitles wip, Func<T> read)
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    T result = default;
                    wip.ExecuteLocked(() => result = read());
                    return result;
                }
                catch (InvalidOperationException) when (attempt < 3) { }
            }
        }

        private static Track[] GetTracks(WorkInProgressSubtitles wip)
            => ReadWip(wip, () => wip.Tracks?.ToArray() ?? Array.Empty<Track>());

        /// <summary>
        /// The suffixes of the .srt files of the scene (ex. ".en.srt", ".manual-input.srt"): the files next to its first part,
        /// named like it (the other parts have the same suffixes, see VirtualSubtitleFile.Load).
        /// </summary>
        private static string[] GetSrtSuffixes(WorkInProgressSubtitles wip, TimelineSegment[] parts)
        {
            var firstPart = Path.Combine(wip.ParentPath, parts[0].Filename);
            var folder = Path.GetDirectoryName(firstPart);
            var baseName = Path.GetFileNameWithoutExtension(firstPart);
            if (folder == null || !Directory.Exists(folder))
                return Array.Empty<string>();
            return Directory.EnumerateFiles(folder, baseName + "*.srt")
                .Select(Path.GetFileName)
                .Where(name => name.Length > baseName.Length && name[baseName.Length] == '.' && name.StartsWith(baseName, StringComparison.OrdinalIgnoreCase))
                .Select(name => name.Substring(baseName.Length))
                .OrderBy(suffix => suffix, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public object GetSources()
        {
            var wip = Wip;
            var parts = GetParts(wip);
            var sources = new List<object>();
            foreach (var worker in GetReviewWorkers())
            {
                var jobState = ReadWip(wip, () => new[] { worker.GetJobState(wip) })[0];
                sources.Add(new
                {
                    id = ReviewSourcePrefix + worker.Id,
                    kind = "review",
                    label = $"{worker.Id} (review{(jobState == null ? ", not started" : jobState.IsDone ? ", done" : string.Empty)})",
                    count = jobState?.Items.Count
                });
            }
            foreach (var track in GetTracks(wip))
            {
                var count = ReadWip(wip, () => new[] { track.Items.Count })[0];
                sources.Add(new
                {
                    id = TrackSourcePrefix + track.Id,
                    kind = "track",
                    label = track.Id + (track.IsFinished ? string.Empty : " (not finished)"),
                    count = (int?)count,
                    description = (string)null
                });
            }
            foreach (var worker in GetLayerWorkers())
            {
                List<DebugLayer> layers;
                try
                {
                    layers = GetLayers(worker, useCache: false);
                }
                catch (Exception ex) when (!(ex is TimingEditorException))
                {
                    // (shown in the list: loading it says why)
                    sources.Add(new
                    {
                        id = LayerSourcePrefix + worker.Id + LayerSeparator,
                        kind = "layer",
                        label = $"{worker.Id} · layers (error)",
                        count = (int?)null,
                        description = $"The layers of '{worker.Id}' can't be built: {ex.Message}"
                    });
                    continue;
                }
                foreach (var layer in layers)
                {
                    sources.Add(new
                    {
                        id = LayerSourcePrefix + worker.Id + LayerSeparator + layer.Name,
                        kind = "layer",
                        label = $"{worker.Id} · {layer.Name}",
                        count = (int?)layer.Items.Count,
                        description = layer.Description
                    });
                }
            }
            foreach (var suffix in GetSrtSuffixes(wip, parts))
            {
                sources.Add(new
                {
                    id = SrtSourcePrefix + suffix,
                    kind = "srt",
                    label = "file " + suffix,
                    count = (int?)null
                });
            }
            // (the analysts: each one chooses what is shown, see RunAnalyst)
            var analysts = GetAnalysts()
                .Select(a => new { id = a.Id, name = a.Name, description = a.Description })
                .ToArray();
            return new { sources, analysts };
        }

        // ---- The analysts of the Viewer (see IProvidesViewerAnalysts) ----

        private IEnumerable<ViewerAnalyst> GetAnalysts()
            => (Config.Workers ?? Array.Empty<SubtitleWorker>())
                .Where(w => w.Enabled)
                .OfType<IProvidesViewerAnalysts>()
                .SelectMany(w => w.GetViewerAnalysts(Config));

        /// <summary>
        /// An item of an analysis. A subtitle of Main (isMain): its text, its Summary ('{Δ:...}', the only chip of the list); its note and what the
        /// step knows about it: in 'details' (shown when it's selected). An item of a row: its text, its note ('{Check:...}'), its Info
        /// ('{Key:Value}'), shown when it's clicked.
        /// </summary>
        private static object ToJson(ViewerAnalysisItem item, bool isMain)
        {
            static string Clean(string value) => (value ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Replace("}", ")");
            var lines = new List<string>();
            if (isMain && !string.IsNullOrEmpty(item.Summary))
                lines.Add($"{{Δ:{Clean(item.Summary)}}}");
            if (!string.IsNullOrEmpty(item.Text))
                lines.AddRange(TransformReview.SplitLines(new[] { item.Text }));
            var details = (string.IsNullOrEmpty(item.Note) ? new string[0] : new[] { item.Note })
                .Concat(item.Info.Select(info => $"{info.Key}: {Clean(info.Value)}"))
                .ToArray();
            if (!isMain)
            {
                if (!string.IsNullOrEmpty(item.Note))
                    lines.Add($"{{Check:{Clean(item.Note)}}}");
                foreach (var info in item.Info)
                    lines.Add($"{{{info.Key}:{Clean(info.Value)}}}");
            }
            return new
            {
                s = (long)item.StartTime.TotalMilliseconds,
                e = (long)item.EndTime.TotalMilliseconds,
                lines = lines.ToArray(),
                c = item.Color,
                note = item.Note,
                details = isMain ? string.Join(" · ", details) : null,
                t = item.Tags,
                v = item.Values
            };
        }

        private static object ToJson(ViewerAnalysisRow row) => ToJson(row, isMain: false);

        private static object ToJson(ViewerAnalysisRow row, bool isMain)
            => row == null ? null : new
            {
                label = row.Name,
                description = row.Description,
                items = row.Items.OrderBy(i => i.StartTime).Select(i => ToJson(i, isMain)).ToArray(),
                // (compact: [start ms, end ms, color] / [time ms, color])
                zones = row.Zones.Select(z => new object[] { (long)z.Start.TotalMilliseconds, (long)z.End.TotalMilliseconds, z.Color }).ToArray(),
                points = row.Points.Select(p => new object[] { (long)p.Time.TotalMilliseconds, p.Color }).ToArray()
            };

        public object RunAnalyst(string analystId)
        {
            GetParts(Wip);
            var analyst = GetAnalysts().FirstOrDefault(a => a.Id == analystId)
                ?? throw new TimingEditorException($"Unknown analyst '{analystId}' (its step is not enabled anymore?).");
            ViewerAnalysis analysis = null;
            // (the step can be changing what it reads right now: tried again)
            for (var attempt = 0; analysis == null; attempt++)
            {
                try
                {
                    analysis = analyst.Analyze(r_context);
                }
                catch (InvalidOperationException) when (attempt < 3) { }
                catch (Exception ex) when (!(ex is TimingEditorException))
                {
                    throw new TimingEditorException($"The analyst '{analyst.Name}' failed: {ex.Message}");
                }
            }
            return new
            {
                id = analyst.Id,
                name = analyst.Name,
                summary = analysis.Summary,
                legend = analysis.Legend.Select(l => new { c = l.Color, text = l.Text }).ToArray(),
                filters = analysis.Filters.Select(f => new
                {
                    id = f.Id,
                    label = f.Label,
                    c = f.Color,
                    description = f.Description,
                    limits = f.Limits.Select(l => new { key = l.ValueKey, label = l.Label, def = l.Default }).ToArray()
                }).ToArray(),
                metrics = analysis.Metrics.Select(m => new { label = m.Label, value = m.Value, description = m.Description }).ToArray(),
                main = ToJson(analysis.Main, isMain: true),
                rows = analysis.Rows.Select(r => ToJson(r)).ToArray(),
                overview = analysis.Overview.Select(r => ToJson(r)).ToArray()
            };
        }

        public object LoadSource(string sourceId)
        {
            var wip = Wip;
            var parts = GetParts(wip);
            sourceId ??= string.Empty;

            if (sourceId.StartsWith(ReviewSourcePrefix, StringComparison.Ordinal))
            {
                var worker = GetReviewWorker(sourceId.Substring(ReviewSourcePrefix.Length));
                var subtitles = ReadWip(wip, () =>
                {
                    var jobState = worker.GetJobState(wip);
                    return (jobState?.Items ?? new List<TransformReview.ReviewItem>())
                        .OrderBy(i => i.StartTime)
                        .Select(i => (object)new { s = (long)i.StartTime.TotalMilliseconds, e = (long)i.EndTime.TotalMilliseconds, lines = i.Lines ?? Array.Empty<string>() })
                        .ToArray();
                });
                return new { id = sourceId, subtitles };
            }

            if (sourceId.StartsWith(TrackSourcePrefix, StringComparison.Ordinal))
            {
                var trackId = sourceId.Substring(TrackSourcePrefix.Length);
                var track = GetTracks(wip).FirstOrDefault(t => t.Id == trackId)
                    ?? throw new TimingEditorException($"The track '{trackId}' is not in the .wipsubtitles (anymore).");
                // (like the subtitles of a review, see TransformReview.CreateJobState: the text, then the metadata, one by line)
                var subtitles = ReadWip(wip, () => track.Items
                    .OrderBy(i => i.StartTime)
                    .Select(i =>
                    {
                        var lines = new List<string>();
                        var text = track.MetadataAlwaysProduced == null ? null : i.Metadata?.Get(track.MetadataAlwaysProduced);
                        if (text != null)
                            lines.AddRange(TransformReview.SplitLines(new[] { text }));
                        foreach (var metadata in i.Metadata ?? new MetadataCollection())
                        {
                            if (metadata.Key != track.MetadataAlwaysProduced)
                                lines.AddRange(TransformReview.SplitLines(new[] { $"{{{metadata.Key}:{metadata.Value}}}" }));
                        }
                        return (object)new { s = (long)i.StartTime.TotalMilliseconds, e = (long)i.EndTime.TotalMilliseconds, lines = lines.ToArray() };
                    })
                    .ToArray());
                return new { id = sourceId, subtitles };
            }

            if (sourceId.StartsWith(SrtSourcePrefix, StringComparison.Ordinal))
            {
                // (only a suffix found next to the scene: never a path given by the page)
                var suffix = sourceId.Substring(SrtSourcePrefix.Length);
                if (!GetSrtSuffixes(wip, parts).Contains(suffix, StringComparer.OrdinalIgnoreCase))
                    throw new TimingEditorException($"No file '{suffix}' next to the scene.");
                var file = wip.LoadVirtualSubtitleFile(suffix)
                    ?? throw new TimingEditorException($"No file '{suffix}' next to the scene.");
                var subtitles = file.Subtitles
                    .Select(s => (object)new { s = (long)s.StartTime.TotalMilliseconds, e = (long)s.EndTime.TotalMilliseconds, lines = TransformReview.SplitLines(s.Lines) })
                    .ToArray();
                return new { id = sourceId, subtitles };
            }

            if (sourceId.StartsWith(LayerSourcePrefix, StringComparison.Ordinal))
            {
                var rest = sourceId.Substring(LayerSourcePrefix.Length);
                var separator = rest.IndexOf(LayerSeparator);
                var workerId = separator < 0 ? rest : rest.Substring(0, separator);
                var layerName = separator < 0 ? string.Empty : rest.Substring(separator + 1);
                var worker = GetLayerWorkers().FirstOrDefault(w => w.Id == workerId)
                    ?? throw new TimingEditorException($"'{workerId}' is not a step with layers of this scene.");
                List<DebugLayer> layers;
                try
                {
                    layers = GetLayers(worker, useCache: true);
                }
                catch (Exception ex) when (!(ex is TimingEditorException))
                {
                    throw new TimingEditorException($"The layers of '{workerId}' can't be built: {ex.Message}");
                }
                var layer = layers.FirstOrDefault(l => l.Name == layerName)
                    ?? throw new TimingEditorException($"'{workerId}' has no layer '{layerName}' (anymore).");
                var subtitles = layer.Items
                    .OrderBy(i => i.StartTime)
                    .Select(i => (object)new { s = (long)i.StartTime.TotalMilliseconds, e = (long)i.EndTime.TotalMilliseconds, lines = LinesOf(i) })
                    .ToArray();
                return new { id = sourceId, subtitles };
            }

            throw new TimingEditorException($"Unknown source '{sourceId}'.");
        }

        public void AddActiveTime(string reviewId, long ms)
        {
            if (ms <= 0 || ms > 10 * 60 * 1000)
                throw new TimingEditorException($"Invalid active time: {ms} ms.");
            ChangeReview(reviewId, jobState => jobState.ActiveTime += TimeSpan.FromMilliseconds(ms));
        }

        public void SaveValidatedGaps(string reviewId, TimingEditorRange[] ranges)
        {
            if (ranges == null)
                throw new TimingEditorException("No ranges received.");
            if (ranges.Length > 100000)
                throw new TimingEditorException($"Too many ranges: {ranges.Length}.");
            foreach (var r in ranges)
            {
                if (r == null || r.S < 0 || r.E <= r.S)
                    throw new TimingEditorException($"Invalid range: {r?.S}-{r?.E} ms.");
            }
            // (sorted, the ones that touch / overlap merged)
            var merged = new List<TransformReview.ReviewTimeRange>();
            foreach (var r in ranges.OrderBy(r => r.S))
            {
                var last = merged.LastOrDefault();
                if (last != null && r.S <= (long)last.End.TotalMilliseconds)
                {
                    if (r.E > (long)last.End.TotalMilliseconds)
                        last.End = TimeSpan.FromMilliseconds(r.E);
                }
                else
                {
                    merged.Add(new TransformReview.ReviewTimeRange { Start = TimeSpan.FromMilliseconds(r.S), End = TimeSpan.FromMilliseconds(r.E) });
                }
            }
            ChangeReview(reviewId, jobState => jobState.ValidatedGaps = merged);
        }

        public void MarkReviewDone(string reviewId)
        {
            ChangeReview(reviewId, jobState => jobState.IsDone = true);
        }

        /// <summary>
        /// What the user finalized: the subtitles known by their timing as saved ("start ms-end ms"). The other subtitles are not changed
        /// (ex. their timing changed in the page and isn't saved yet: whether they are finalized is saved with them, see SaveSubtitles).
        /// </summary>
        public void SaveFinalized(string reviewId, TimingEditorFinalized[] items)
        {
            var byKey = new Dictionary<string, TimingEditorFinalized>();
            foreach (var x in items ?? Array.Empty<TimingEditorFinalized>())
                if (x?.K != null)
                    byKey[x.K] = x;
            ChangeReview(reviewId, jobState =>
            {
                foreach (var item in jobState.Items)
                {
                    if (byKey.TryGetValue(KeyOf(item.StartTime, item.EndTime), out var x))
                    {
                        item.Finalized = x.F;
                    }
                }
                return true;
            });
        }

        public string SaveSubtitles(string reviewId, string stamp, bool force, TimingEditorSubtitle[] subtitles, TimingEditorSpeaker[] speakers)
        {
            if (subtitles == null)
                throw new TimingEditorException("No subtitles received.");
            if (speakers == null)
                throw new TimingEditorException("No list of speakers received.");
            foreach (var speaker in speakers)
            {
                var error = TransformReview.GetSpeakerNameError(speaker?.Name)
                    ?? (string.IsNullOrWhiteSpace(speaker.Alias) ? null : TransformReview.GetSpeakerNameError(speaker.Alias))
                    ?? GetSpeakerImageError(speaker.Name, speaker.Image);
                if (error != null)
                    throw new TimingEditorException(error);
            }
            foreach (var sub in subtitles)
            {
                if (sub.S < 0 || sub.E <= sub.S)
                    throw new TimingEditorException($"Invalid timing: {TimeSpan.FromMilliseconds(sub.S):hh\\:mm\\:ss\\.fff} to {TimeSpan.FromMilliseconds(sub.E):hh\\:mm\\:ss\\.fff}.");
                // (a line break in a line: they are separate lines in the file. A subtitle without text, or with empty lines,
                // is read back the same way, see SubtitleFile.FromSrtFile)
                sub.Lines = TransformReview.SplitLines(sub.Lines);
            }

            return ChangeReview(reviewId, jobState =>
            {
                if (!force && StampOf(jobState) != stamp)
                    throw new TimingEditorConflictException("The review was saved from somewhere else (another page?) since it was loaded in this page.");

                // (finalized or not comes with the subtitles: a finalized subtitle stays finalized when it's moved;
                // not sent, ex. an older page: what was saved for the same timing)
                var saved = new Dictionary<string, TransformReview.ReviewItem>();
                foreach (var item in jobState.Items)
                    saved[KeyOf(item.StartTime, item.EndTime)] = item;
                jobState.Items = subtitles
                    .OrderBy(s => s.S)
                    .Select(s =>
                    {
                        var start = TimeSpan.FromMilliseconds(s.S);
                        var end = TimeSpan.FromMilliseconds(s.E);
                        saved.TryGetValue(KeyOf(start, end), out var before);
                        return new TransformReview.ReviewItem
                        {
                            StartTime = start,
                            EndTime = end,
                            Lines = s.Lines,
                            Finalized = s.F ?? before?.Finalized ?? false,
                            SpeakerConfirmed = s.Sc ?? before?.SpeakerConfirmed ?? false
                        };
                    })
                    .ToList();
                jobState.Speakers = speakers
                    .GroupBy(sp => sp.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                    .Select(g => new TransformReview.ReviewSpeaker
                    {
                        Name = g.Key,
                        Alias = string.IsNullOrWhiteSpace(g.First().Alias) ? null : g.First().Alias.Trim(),
                        Image = string.IsNullOrEmpty(g.First().Image) ? null : g.First().Image,
                        NoIdentification = g.First().NoIdentification
                    })
                    .ToList();
                jobState.Version++;
                return StampOf(jobState);
            });
        }

        /// <summary>The image of a speaker (a part of a frame, made by the page): a JPEG / PNG data URL, not too big (it's in the .wipsubtitles).</summary>
        private const int MaxSpeakerImageLength = 1024 * 1024;
        private static string GetSpeakerImageError(string name, string image)
        {
            if (string.IsNullOrEmpty(image))
                return null;
            if (!image.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal) && !image.StartsWith("data:image/png;base64,", StringComparison.Ordinal))
                return $"The image of the speaker '{name}' is not a JPEG / PNG image.";
            if (image.Length > MaxSpeakerImageLength)
                return $"The image of the speaker '{name}' is too big ({image.Length / 1024} KB, at most {MaxSpeakerImageLength / 1024} KB).";
            return null;
        }

        // ---- The audio ----

        /// <summary>
        /// The settings of the terrain: the ones of the preparer that uses this audio for its terrain,
        /// otherwise the default settings of <see cref="AudioTerrainMapping"/> (said in the answer: 'settingsFrom').
        /// </summary>
        private (float? valleyReach, string from) GetTerrainSettings(string audioId)
        {
            var worker = GetTerrainWorkers().FirstOrDefault(w => w.RefineTiming.SourceAudioIdForTerrain == audioId);
            return worker != null
                ? (worker.RefineTiming.ValleyReach, worker.TypeAndId)
                : ((float?)null, null);
        }

        public object GetTerrain(string audioId)
        {
            var pcm = GetPcmAudio(audioId);
            var (valleyReach, from) = GetTerrainSettings(audioId);
            // (shared with the analysts of the Viewer: computed once)
            var task = AudioTerrainMapping.GetOrCompute(pcm, valleyReach);

            // (it can take a while: the page asks again until it's done)
            try
            {
                if (!task.Wait(TimeSpan.FromSeconds(1)))
                    return new { computing = true };
            }
            catch (AggregateException ex)
            {
                throw new TimingEditorException($"Can't map the terrain of '{audioId}': {ex.InnerException?.Message ?? ex.Message}");
            }

            var result = task.Result;
            return new
            {
                computing = false,
                settingsFrom = from,
                // [start ms, end ms, kind] of what is not silence: 'S' speech, 'B' breath, 'C' click
                segments = result.DetailedSegments
                    .Where(s => !s.IsSilence)
                    .Select(s => new object[]
                    {
                        (long)s.StartTime.TotalMilliseconds,
                        (long)s.EndTime.TotalMilliseconds,
                        s.Kind == AudioTerrainMapping.SegmentKind.Speech ? "S" : s.Kind == AudioTerrainMapping.SegmentKind.Breath ? "B" : "C"
                    }).ToArray()
            };
        }

        public byte[] GetPeaks(string audioId, TimeSpan start, TimeSpan end, int nbBins)
        {
            var pcm = GetPcmAudio(audioId);
            nbBins = Math.Max(1, Math.Min(nbBins, MaxNbBins));
            var data = pcm.Data;
            var nbSamples = data.Length / 2;
            var startSample = (long)Math.Floor((start - pcm.Offset).TotalSeconds * pcm.SamplingRate);
            var endSample = (long)Math.Ceiling((end - pcm.Offset).TotalSeconds * pcm.SamplingRate);
            var samplesPerBin = Math.Max(1.0, (double)(endSample - startSample) / nbBins);

            // (a long range: only some of the samples are read, it's only an overview)
            var stride = Math.Max(1, (int)(samplesPerBin / 4096));

            // (16 bits: the quiet parts keep their shape)
            var result = new byte[nbBins * 4];
            for (var bin = 0; bin < nbBins; bin++)
            {
                var from = Math.Max(0, startSample + (long)(bin * samplesPerBin));
                var to = Math.Min(nbSamples, startSample + (long)((bin + 1) * samplesPerBin));
                short min = 0, max = 0;
                for (var i = from; i < to; i += stride)
                {
                    var sample = (short)(data[i * 2] | (data[i * 2 + 1] << 8));
                    if (sample < min) min = sample;
                    if (sample > max) max = sample;
                }
                result[bin * 4] = (byte)min;
                result[bin * 4 + 1] = (byte)(min >> 8);
                result[bin * 4 + 2] = (byte)max;
                result[bin * 4 + 3] = (byte)(max >> 8);
            }
            return result;
        }

        public (int samplingRate, byte[] pcm) GetAudio(string audioId)
        {
            var pcm = GetPcmAudio(audioId);
            if (pcm.Offset != TimeSpan.Zero)
                throw new TimingEditorException($"The audio '{audioId}' doesn't start at the start of the scene.");
            return (pcm.SamplingRate, pcm.Data);
        }
    }
}
