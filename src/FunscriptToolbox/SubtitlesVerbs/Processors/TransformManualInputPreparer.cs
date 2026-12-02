using FunscriptToolbox.Core;
using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using FunscriptToolbox.SubtitlesVerbs.Inputs;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using FunscriptToolbox.SubtitlesVerbs.Processors.Refiner;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FunscriptToolbox.SubtitlesVerbs.Processors
{
    /// <summary>
    /// Prepares the subtitles of a transcription for the manual-input file: the nodes that are clean, and the ones
    /// that need the user's attention ('[REVIEW:Code:Detail] message' lines). It does up to three things, each with its own settings and Enabled
    /// (all disabled: the result is a clone of the source):
    ///   - RefineTiming: snaps the boundaries of each subtitle on the terrain of the audio.
    ///   - Validation: checks the snapped subtitles and flags what needs a look.
    ///   - TitleCardsSource: adds a node for each title card found in the videos (the track of the step VideoProcessor).
    /// </summary>
    [ConfigDoc("Prepares the subtitles of a transcription for the manual-input file: snaps their timings on the audio terrain (RefineTiming), adds the title cards (TitleCardsSource), " +
        "and flags what needs a look (Validation: '[REVIEW:Code:Detail] reason' lines, checked one by one in the Review editor). All three disabled: a clone of the source.")]
    public class TransformManualInputPreparer : Transform, IProvidesDebugLayers
    {
        // ---------------------------------------------------------------------
        // Settings: the task does up to three things, each with its own settings and its own Enabled.
        // All three disabled: the output is a clone of the source.
        // ---------------------------------------------------------------------

        [ConfigDoc("The subtitles (TimingsSource) and the sources of their text (Sources).")]
        [JsonProperty(Order = 20, Required = Required.Always)]
        internal MetadataAggregator Metadatas { get; set; }

        [ConfigDoc("Only MetadataNeeded (the text, ex. \"VoiceText\") and MetadataAlwaysProduced (the result, ex. \"VoiceTextForManualReview\") are used: no AI.")]
        [JsonProperty(Order = 21, Required = Required.Always)]
        public AIOptions Options { get; set; } = new AIOptions();

        [ConfigDoc("Adds the [TRACES] of the snapping to every subtitle of the manual-input file.",
            Advice = "Leave false (long subtitles to read); to look at the snapping, IncludeTraceInVoiceTextForManualReviewOnError adds them only where something was flagged.")]
        [JsonProperty(Order = 27)]
        public bool IncludeTraceInVoiceTextForManualReviewAlways { get; set; } = false;

        [ConfigDoc("Adds the [TRACES] of the snapping to the subtitles that were flagged: to understand why.",
            Advice = "Leave false, except to look at the snapping: the traces are in the text of the subtitle, in the list of the Review editor.")]
        [JsonProperty(Order = 28)]
        public bool IncludeTraceInVoiceTextForManualReviewOnError { get; set; } = false;

        [ConfigDoc("Adds the transcribed text to the subtitles of the manual-input file (false: only the timings and the review lines).")]
        [JsonProperty(Order = 29)]
        public bool IncludeTextInVoiceTextForManualReview { get; set; } = true;

        [ConfigDoc("The step that finds the title cards (a VideoProcessor, ex. \"video-processing\"): a subtitle is added for each card of its track " +
            "(with {GrabOnScreenText}: its text is read later). That step disabled: no title cards. null: no title cards.")]
        [JsonProperty(Order = 30)]
        public string TitleCardsSource { get; set; }

        [ConfigDoc("Snaps the Start and End of each subtitle on the terrain of the audio.")]
        [JsonProperty(Order = 31)]
        public TimingRefinerSettings RefineTiming { get; set; } = new TimingRefinerSettings();

        [ConfigDoc("Checks the snapped subtitles and flags what needs a look (checked one by one in the Review editor). Needs RefineTiming. " +
            "(Disabled: nothing is flagged at all.)")]
        [JsonProperty(Order = 32)]
        public TimingValidatorSettings Validation { get; set; } = new TimingValidatorSettings();

        /// <summary>
        /// The step that finds the title cards (TitleCardsSource), when it's enabled. null: no title cards (none asked, or that step disabled).
        /// A TitleCardsSource that is not a VideoProcessor of the config: an error (a typo must not silently remove the title cards).
        /// </summary>
        private VideoProcessor GetTitleCardsStep(SubtitleGeneratorContext context)
        {
            if (string.IsNullOrWhiteSpace(this.TitleCardsSource))
                return null;
            var step = (context.Config.Workers ?? Array.Empty<SubtitleWorker>())
                .OfType<VideoProcessor>()
                .FirstOrDefault(w => w.Id == this.TitleCardsSource)
                ?? throw new InvalidOperationException(
                    $"'{this.Id}': TitleCardsSource '{this.TitleCardsSource}' is not a step of the config that finds the title cards (a VideoProcessor). Use its Id, or null for no title cards.");
            return step.Enabled ? step : null;
        }

        /// <summary>A clear error when the settings can't work (a missing setting, or a combination that makes no sense).</summary>
        private void ValidateConfiguration()
        {
            if (this.RefineTiming == null)
                throw new InvalidOperationException("The 'RefineTiming' settings are missing (use {\"Enabled\": false} to not snap the timings).");
            if (this.Validation == null)
                throw new InvalidOperationException("The 'Validation' settings are missing (use {\"Enabled\": false} to not validate).");

            if (this.Validation.Enabled && !this.RefineTiming.Enabled)
            {
                throw new InvalidOperationException(
                    "Validation is enabled but RefineTiming is disabled: the validation needs the terrain of the audio (RefineTiming enabled). " +
                    "Enable RefineTiming or disable Validation.");
            }

            this.RefineTiming.Validate();
            this.Validation.Validate();
        }

        // ---------------------------------------------------------------------
        // Prerequisites
        // ---------------------------------------------------------------------

        protected override string GetMetadataProduced() => this.Options.MetadataAlwaysProduced;
        protected override string GetDefaultVerb() => "Preparing";

        /// <summary>
        /// The layer of the Viewer (see IProvidesDebugLayers): the subtitles received, before the snapping (RefineTiming), each one with where it
        /// was snapped (its subtitle in the track: the one with its text, see TimingMeta.VoiceTextValidated, the closest).
        /// </summary>
        public IEnumerable<DebugLayer> GetDebugLayers(SubtitleGeneratorContext context)
        {
            var wip = context.WIP;
            if (wip == null || this.RefineTiming?.Enabled != true)
                return Array.Empty<DebugLayer>();
            // (copied with the lock of the .wipsubtitles (the scene can be running), compared without it)
            List<TimedItemWithMetadata> outputs = null;
            TimedItemWithMetadata[] inputs = null;
            wip.ExecuteLocked(() =>
            {
                outputs = wip.Tracks?.FirstOrDefault(t => t.Id == this.Id)?.Items.ToList();
                if (outputs != null && outputs.Count > 0)
                    inputs = this.Metadatas?.Aggregate(context).ReferenceTimingsWithMetadata?.ToArray();
            });
            if (outputs == null || outputs.Count == 0 || inputs == null)
                return Array.Empty<DebugLayer>();

            var outputsByText = outputs
                .GroupBy(i => i.Metadata.Get(TimingMeta.VoiceTextValidated) ?? string.Empty)
                .ToDictionary(g => g.Key, g => g.ToList());
            static string Ms(TimeSpan delta) => $"{(long)delta.TotalMilliseconds:+0;-0;0} ms";
            var items = inputs
                .OrderBy(i => i.StartTime)
                .Select(input =>
                {
                    var text = input.Metadata.Get(this.Options.MetadataNeeded) ?? string.Empty;
                    var snapped = outputsByText.TryGetValue(text, out var candidates)
                        ? candidates.OrderBy(o => (o.StartTime - input.StartTime).Duration()).FirstOrDefault()
                        : null;
                    var info = new Dictionary<string, string>();
                    if (snapped == null)
                    {
                        info["Snapped"] = "not in the track (ex. left out by IncludedInTestExtension)";
                    }
                    else
                    {
                        info["Snapped"] = $"{snapped.StartTime:hh\\:mm\\:ss\\.fff}-{snapped.EndTime:hh\\:mm\\:ss\\.fff}";
                        info["StartMoved"] = Ms(snapped.StartTime - input.StartTime);
                        info["EndMoved"] = Ms(snapped.EndTime - input.EndTime);
                    }
                    return new DebugLayerItem(input.StartTime, input.EndTime, text, info);
                })
                .ToList();
            return new[]
            {
                new DebugLayer(
                    "before snapping",
                    $"The subtitles received ('{this.Metadatas.TimingsSource}'), before they were snapped on the terrain of the audio: each one with where it was snapped (the subtitles of the track).",
                    items)
            };
        }

        protected override void DescribeDataFlow(WorkerDataFlow flow)
        {
            base.DescribeDataFlow(flow);
            flow.InputMetadatas(this.Metadatas);
            if (this.RefineTiming?.Enabled == true)
            {
                flow.Input(DataKind.Audio, this.RefineTiming.SourceAudioIdForTerrain, "terrain");
            }
            if (!string.IsNullOrWhiteSpace(this.TitleCardsSource))
            {
                flow.Input(DataKind.Track, this.TitleCardsSource, "title cards");
            }
        }

        protected override bool IsPrerequisitesMet(
            SubtitleGeneratorContext context,
            out string reason)
        {
            if (this.RefineTiming?.Enabled == true)
            {
                var terrainId = this.RefineTiming.SourceAudioIdForTerrain;
                if (context.WIP.AudioExtractions.Any(f => f.Id == terrainId)
                    && context.WIP.AudioExtractions.FirstOrDefault(f => f.Id == terrainId && f.IsFinished) == null)
                {
                    reason = $"Audio extraction '{terrainId}' is not done yet.";
                    return false;
                }
            }

            if (Metadatas?.Aggregate(context).IsPrerequisitesMetWithTimings(out reason) == false)
            {
                return false;
            }

            // (the title cards, when the step that finds them is enabled: its track must be finished; not for the preparer already done)
            var titleCardsStep = GetTitleCardsStep(context);
            if (titleCardsStep != null && !IsFinished(context) && !context.WIP.Tracks.Any(t => t.Id == titleCardsStep.Id && t.IsFinished))
            {
                reason = $"The title cards ('{titleCardsStep.Id}') are not found yet.";
                return false;
            }

            reason = null;
            return true;
        }

        // ---------------------------------------------------------------------
        // Main flow
        // ---------------------------------------------------------------------

        /// <summary>A subtitle given to the preparer, and where it comes from.</summary>
        private class RefineInput
        {
            public TimedItemWithMetadata Item;
            public TimingOrigin Origin;
        }

        protected override void DoWorkInternal(SubtitleGeneratorContext context, Track transcription)
        {
            ValidateConfiguration();
            RefineAndExport(context, transcription);
        }

        // ---------------------------------------------------------------------
        // Title cards: found by the step TitleCardsSource (its track), spliced in at the end
        // ---------------------------------------------------------------------

        /// <summary>Adds a node for each title card of the track of TitleCardsSource (when that step is enabled).</summary>
        private void SpliceTitleCards(
            SubtitleGeneratorContext context,
            TimingRefiner refiner,
            VideoProcessor titleCardsStep)
        {
            List<TimedItemWithMetadata> items = null;
            context.WIP.ExecuteLocked(() =>
                items = context.WIP.Tracks.FirstOrDefault(t => t.Id == titleCardsStep.Id && t.IsFinished)?.Items.ToList());
            if (items == null)
                throw new InvalidOperationException($"The title cards ('{titleCardsStep.Id}') are not found yet.");

            var cards = items
                .Where(c => IsIncludedInTest(c.StartTime, c.EndTime)) // (test mode: the cards outside of the test are left out)
                .ToList();
            refiner.SpliceTitleCards(cards.Select(c => (c.StartTime, c.EndTime)));
            context.WriteInfo($"  Title cards: {cards.Count} from '{titleCardsStep.Id}'.");
        }

        private void RefineAndExport(
            SubtitleGeneratorContext context,
            Track transcription)
        {
            var inputs = context.RunStep("Load the subtitles to prepare", _ => LoadInputs(context));

            var refiner = CreateRefiner(context, transcription);

            if (this.RefineTiming.Enabled)
            {
                LoadCandidates(context, refiner, inputs);
                if (this.RefineTiming.CutOverlapsAtNextLine)
                {
                    context.RunStep("Cut the overlaps made by the snapping", _ =>
                    {
                        var nbCut = refiner.CutOverlapsAtNextLine();
                        context.WriteInfo($"  {nbCut} overlap(s) made by the snapping cut where the next line starts in the transcription.");
                    });
                }
                context.RunStep("Finalize the overlaps", _ => refiner.FinalizeOverlaps());
            }
            else
            {
                // Nothing is snapped: the subtitles are kept as they are
                context.WriteInfo($"  RefineTiming is disabled: keeping the {inputs.Count} subtitles as they are.");
                foreach (var input in inputs)
                {
                    input.Item.Metadata.TryGetValue(this.Options.MetadataNeeded, out var originalText);
                    refiner.AddCandidateUnrefined(input.Item, originalText ?? "");
                }
            }

            var titleCardsStep = GetTitleCardsStep(context);
            if (titleCardsStep != null)
                context.RunStep("Add the title cards", _ => SpliceTitleCards(context, refiner, titleCardsStep));
            else
                context.WriteInfo(string.IsNullOrWhiteSpace(this.TitleCardsSource)
                    ? "  No title cards (TitleCardsSource: none)."
                    : $"  No title cards (the step '{this.TitleCardsSource}' is disabled).");
            if (this.Validation.Enabled)
                context.RunStep("Validate the timings", _ => new TimingValidator(refiner, this.Validation).Run());

            context.RunStep("Export the subtitles (CLEAN / REVIEW)", _ =>
            {
                UpdateTranscription(transcription, refiner.Candidates);
                DoExportSrt(context, transcription.Id, refiner.Candidates.Where(c => !c.NeedsReview).Select(c => c.ToSubtitle()), "CLEAN");
                DoExportSrt(context, transcription.Id, refiner.Candidates.Where(c => c.NeedsReview).Select(c => c.ToReviewSubtitle()), "REVIEW");
            });
            if (this.RefineTiming.Enabled)
                context.RunStep("Summary", _ => PrintSummary(context, transcription, refiner));
            if (!string.IsNullOrWhiteSpace(this.GroundTruthExtension))
                context.RunStep("Ground truth analysis", _ => RunGroundTruthAnalysis(context, transcription, refiner));
            context.RunStep("Save the report", _ =>
            {
                SaveReport(context, transcription.Id);
                transcription.MarkAsFinished();
                context.WIP.Save();
            });
        }

        private TimingRefiner CreateRefiner(SubtitleGeneratorContext context, Track transcription)
        {
            // Without snapping there is no terrain (and no audio needed): the refiner is only the list of candidates
            var fullPcmAudioForRefiner = this.RefineTiming.Enabled
                ? context.WIP.AudioExtractions
                    .First(f => f.Id == this.RefineTiming.SourceAudioIdForTerrain && f.IsFinished)
                    .PcmAudio
                : null;

            var refiner = context.RunStep(
                this.RefineTiming.Enabled ? "Map the audio terrain" : "Prepare the refiner",
                _ => new TimingRefiner(fullPcmAudioForRefiner, this.RefineTiming, this.Validation));

            if (this.RefineTiming.Enabled)
            {
                context.RunStep("Export the TERRAIN-MAP", _ =>
                {
                    DoExportSrt(context, transcription.Id, refiner.TerrainMapping.ToSegmentSubtitles(), "TERRAIN-MAP");
                });
            }

            return refiner;
        }

        [ConfigDoc("Test only (to use fewer tokens): the suffix of a subtitle file next to the video (ex. \".included-in-test.srt\"). Only the subtitles (and title cards) " +
            "that overlap one of its subtitles are refined, validated, written...: the others are left out, as if they did not exist. The file must exist. null: everything is included.")]
        public string IncludedInTestExtension { get; set; }

        /// <summary>The time ranges of the file of IncludedInTestExtension (null = everything is included).</summary>
        private List<(TimeSpan Start, TimeSpan End)> m_includedInTest;

        private bool IsIncludedInTest(TimeSpan start, TimeSpan end)
            => m_includedInTest == null || m_includedInTest.Any(r => start < r.End && end > r.Start);

        private List<RefineInput> LoadInputs(SubtitleGeneratorContext context)
        {
            var aggregation = this.Metadatas?.Aggregate(context);
            var inputs = (aggregation?.ReferenceTimingsWithMetadata ?? Array.Empty<TimedItemWithMetadata>())
                .OrderBy(f => f.StartTime)
                .Select(item => new RefineInput { Item = item, Origin = TimingOrigin.Original })
                .ToList();

            m_includedInTest = null;
            if (string.IsNullOrWhiteSpace(this.IncludedInTestExtension))
                return inputs;

            var testFile = context.WIP.LoadVirtualSubtitleFile(this.IncludedInTestExtension)
                ?? throw new InvalidOperationException(
                    $"IncludedInTestExtension is '{this.IncludedInTestExtension}' but no such subtitle file was found (create it, or remove the setting to include every subtitle).");
            m_includedInTest = testFile.Subtitles.Select(s => (s.StartTime, s.EndTime)).ToList();

            var kept = inputs.Where(i => IsIncludedInTest(i.Item.StartTime, i.Item.EndTime)).ToList();
            if (kept.Count == 0)
                throw new InvalidOperationException(
                    $"None of the {inputs.Count} subtitles overlaps a subtitle of '{this.IncludedInTestExtension}' ({m_includedInTest.Count} subtitles in that file): nothing would be refined.");

            context.WriteInfo($"  TEST MODE: only {kept.Count} of the {inputs.Count} subtitles are included (the ones overlapping the {m_includedInTest.Count} subtitles of '{this.IncludedInTestExtension}'); the others are ignored.");
            return kept;
        }

        private void LoadCandidates(SubtitleGeneratorContext context, TimingRefiner refiner, List<RefineInput> inputs)
        {
            context.WriteInfo($"  Preparation: Snapping acoustic bounds on {inputs.Count} candidates...");
            context.RunStep("Load the candidates (acoustic bounds)", node =>
            {
                node.SetProgress(0, inputs.Count, "candidates");
                foreach (var input in inputs)
                {
                    input.Item.Metadata.TryGetValue(this.Options.MetadataNeeded, out var originalText);
                    refiner.AddCandidate(input.Item, originalText ?? "", input.Origin);
                    node.IncrementProgress();
                }
            });
        }

        // ---------------------------------------------------------------------
        // Output
        // ---------------------------------------------------------------------

        private void UpdateTranscription(
            Track transcription,
            List<TimingCandidate> candidates)
        {
            var newItems = new List<TimedItemWithMetadata>();
            foreach (var candidate in candidates)
            {
                var meta = new MetadataCollection();
                foreach (var kvp in candidate.OriginalItem.Metadata)
                    meta[kvp.Key] = kvp.Value;

                meta[TimingMeta.VoiceTextValidated] = candidate.Origin == TimingOrigin.TitleCard ? "" : candidate.OriginalText ?? "";
                meta[this.Options.MetadataAlwaysProduced] = BuildOutputText(candidate);
                meta[TimingMeta.TimingTrace] = string.Join("\n", candidate.Traces);

                newItems.Add(new TimedItemWithMetadata(
                    candidate.Start.Current,
                    candidate.End.Current,
                    meta));
            }

            transcription.Items.Clear();
            transcription.Items.AddRange(newItems);
        }

        private const string GrabOnScreenTextMarker = "{GrabOnScreenText}";

        private string BuildOutputText(TimingCandidate candidate)
        {
            var sb = new StringBuilder();

            if (candidate.NeedsReview)
            {
                // One line per finding: '[REVIEW:Code]' or '[REVIEW:Code:Detail]', then the message (the Timing editor groups them by code / detail)
                foreach (var note in candidate.ValidationNotes)
                    sb.AppendLine(note.ToReviewLine());
            }

            if (this.IncludeTraceInVoiceTextForManualReviewAlways || (this.IncludeTraceInVoiceTextForManualReviewOnError && candidate.NeedsReview))
            {
                sb.AppendLine("[TRACES]");
                foreach (var trace in candidate.Traces)
                    sb.AppendLine($"  {trace}");
            }

            if (candidate.Origin == TimingOrigin.TitleCard)
            {
                // This metadata is what triggers the reading (OCR, translation...) of the title card
                if (sb.Length > 0)
                    sb.AppendLine();
                sb.AppendLine(GrabOnScreenTextMarker);
            }
            else if (this.IncludeTextInVoiceTextForManualReview)
            {
                if (sb.Length > 0)
                    sb.AppendLine();
                sb.AppendLine(candidate.FinalText);
            }

            return sb.ToString();
        }

        /// <summary>The lines of the final report (summary): shown, and saved in the report file when ExportMetadataSrt is on.</summary>
        private class ReportBuffer
        {
            public readonly List<string> Lines = new List<string>();

            public void Add(SubtitleGeneratorContext context, string message)
            {
                Lines.Add(message);
                context.WriteInfo(message);
            }
        }

        private readonly ReportBuffer m_report = new ReportBuffer();

        private void SaveReport(SubtitleGeneratorContext context, string transcriptionId)
        {
            if (!this.ExportMetadataSrt || m_report.Lines.Count == 0)
                return;

            var path = context.WIP.BaseFilePath + $".Worker.{transcriptionId}.report.txt";
            File.WriteAllLines(path, m_report.Lines, new UTF8Encoding(true));
            m_report.Lines.Clear();
        }

        private void DoExportSrt(
            SubtitleGeneratorContext context,
            string transcriptionId,
            IEnumerable<Subtitle> subtitles,
            string name)
        {
            if (this.ExportMetadataSrt)
            {
                var extension = $".Worker.{transcriptionId}.{name}.srt";
                var virtualSubtitleFile = context.WIP.CreateVirtualSubtitleFile();
                virtualSubtitleFile.Subtitles.AddRange(subtitles);
                virtualSubtitleFile.Save(context.WIP.ParentPath, extension, context.SoftDelete);
            }
        }

        private void PrintSummary(
            SubtitleGeneratorContext context,
            Track transcription,
            TimingRefiner refiner)
        {
            var s = refiner.ComputeStats();
            if (s == null)
                return;

            const string line = "================================================================================";
            m_report.Add(context, line);
            m_report.Add(context, $"  TIMING REFINER SUMMARY ({transcription.Id})");
            m_report.Add(context, line);
            m_report.Add(context, $"  Total Candidates: {s.Total}");
            if (s.TitleCards > 0)
                m_report.Add(context, $"  Title cards detected: {s.TitleCards} (not in the numbers below)");

            m_report.Add(context, "");
            m_report.Add(context, "  QUALITY BREAKDOWN:");
            m_report.Add(context, $"    [OK]   Clean / Full Coverage:       {s.Clean,4}  ({Percent(s.Clean, s.Total):0.0}%)  No warnings");
            m_report.Add(context, $"    [WARN] Review Needed:               {s.Review,4}  ({Percent(s.Review, s.Total):0.0}%)");

            foreach (var (key, label) in TimingRefinerStats.NoteCategories)
                PrintReviewLine(context, label, s.NoteCounts[key]);

            m_report.Add(context, "");
            m_report.Add(context, "  TIMING ADJUSTMENTS & ACCURACY:");
            m_report.Add(context, $"    - Avg Duration:                     {s.AvgOriginalDuration:0.00}s -> {s.AvgFinalDuration:0.00}s (diff: {(s.AvgFinalDuration - s.AvgOriginalDuration):+0.00;-0.00;0.00}s)");
            m_report.Add(context, $"    - Avg Start Drift:                  {s.AvgStartDrift:+0.00;-0.00;0.00}s (max outward: {s.MaxOutwardStartDrift:0.00}s)");
            m_report.Add(context, $"    - Avg End Drift:                    {s.AvgEndDrift:+0.00;-0.00;0.00}s (max outward: {s.MaxOutwardEndDrift:+0.00;-0.00;0.00}s)");
            m_report.Add(context, $"    - Overlaps / Squashed (<=0.05s):    {s.Overlaps} / {s.Squashed}");
            m_report.Add(context, line);
        }

        private static double Percent(int count, int total) => count * 100.0 / Math.Max(1, total);

        private void PrintReviewLine(SubtitleGeneratorContext context, string label, int count)
        {
            if (count > 0)
                m_report.Add(context, $"           - {(label + ":"),-33}{count,4}");
        }

        /// <summary>(see <see cref="TimingGroundTruthAnalyzer"/>)</summary>
        [ConfigDoc("Debug: the suffix of the files (ex. \".manual-input.srt\") that the user fixed by hand from the result of a previous run. " +
            "The final timings are compared with them (the truth), and the differences written in the report. null: not done.")]
        public string GroundTruthExtension { get; set; }

        private void RunGroundTruthAnalysis(SubtitleGeneratorContext context, Track transcription, TimingRefiner refiner)
        {
            if (string.IsNullOrWhiteSpace(this.GroundTruthExtension))
                return;

            new TimingGroundTruthAnalyzer(context, transcription.Id, message => m_report.Add(context, message))
                .Run(refiner.Candidates, refiner.TerrainMapping, this.GroundTruthExtension);
        }
    }
}
