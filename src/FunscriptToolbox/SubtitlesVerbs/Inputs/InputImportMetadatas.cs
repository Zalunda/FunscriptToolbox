using FunscriptToolbox.SubtitlesVerbs.Infra;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Inputs
{
    [ConfigDoc("Imports a .srt next to the video (FileSuffix, ex. '.manual-input.srt', the file reviewed by the user): its subtitles, their timings, and the metadata " +
        "written in them ('{Name:Value}' lines, ex. {Speaker:...}, {GrabOnScreenText}). The scene waits until the file exists " +
        "(and, with ProcessOnlyWhenStringIsRemoved, until that text is removed from it: the sign that the review is done).",
        Advice = "With CanBeUpdated, the file is imported again at each run: a change in it is used by the next steps.")]
    public class InputImportMetadatas : Infra.TrackProducer
    {
        [ConfigDoc("The suffix of the file imported, next to the video (ex. \".manual-input.srt\"). A scene in several parts: one file by part (read as one).")]
        [JsonProperty(Order = 20, Required = Required.Always)]
        public string FileSuffix { get; set; }
        [ConfigDoc("A text that the file must not contain anymore before it's imported (ex. a marker written in the file prepared for the review, removed by the user when done). null: imported as soon as it exists.")]
        [JsonProperty(Order = 21)]
        public string ProcessOnlyWhenStringIsRemoved { get; internal set; }

        [ConfigDoc("The text of each subtitle, as reviewed, kept in this metadata (ex. \"VoiceTextReviewed\"): its lines without the metadata ('{Name:Value}'), " +
            "the review lines ('[REVIEW:...]', '[CHECKED:...]') and the [TRACES] of the snapping. null: not kept (only the metadata).",
            Advice = "Set when a next step should work from the text you fixed in the review (ex. the draft of the analysis), instead of finding it again by its time.")]
        [JsonProperty(Order = 22)]
        public string TextMetadata { get; set; }

        protected override string GetMetadataProduced() => null;
        protected override Language GetTrackLanguage(SubtitleGeneratorContext context) => context.Config.SourceLanguage;
        protected override string GetDefaultVerb() => "Importing";

        protected override void DescribeDataFlow(Infra.WorkerDataFlow flow)
        {
            base.DescribeDataFlow(flow);
            flow.Input(Infra.DataKind.File, this.FileSuffix, "imported");
        }

        protected override bool IsPrerequisitesMet(
            SubtitleGeneratorContext context, 
            out string reason)
        {
            var subtitleFile = context.WIP.LoadVirtualSubtitleFile(this.FileSuffix);
            if (subtitleFile == null)
            {
                reason = $"File(s) '{this.FileSuffix}' does not exists yet.";
                context.AddUserTodo($"Create file '{this.FileSuffix}'.");
                return false;
            }

            if (!string.IsNullOrEmpty(ProcessOnlyWhenStringIsRemoved) 
                && subtitleFile.Subtitles.Any(s => s.Text.Contains(ProcessOnlyWhenStringIsRemoved)))
            {
                reason = $"File '{this.FileSuffix}' requires user revision.";
                context.AddUserTodo($"Please edit '{this.FileSuffix}' and remove the text '{ProcessOnlyWhenStringIsRemoved}'.");
                return false;
            }

            reason = null;
            return true;
        }

        protected override void DoWorkInternal(SubtitleGeneratorContext context, Track transcription)
        {
            var subtitleFile = context.WIP.LoadVirtualSubtitleFile(this.FileSuffix);

            transcription.Items.Clear();
            if (subtitleFile != null)
            {
                // Subtitles past the end of the video are ignored, the ones that overlap the end are cut
                // (not done when the duration is not known).
                var videoDuration = context.WIP.TimelineMap.Duration;
                var nbRemoved = 0;
                var nbCut = 0;
                // (the subtitles of the file, in the same order as their metadata)
                var subtitles = subtitleFile.Subtitles.ToList();
                var items = ReadMetadataSubtitles(subtitles).ToList();
                for (var index = 0; index < items.Count; index++)
                {
                    var item = items[index];
                    if (!string.IsNullOrEmpty(this.TextMetadata))
                    {
                        var text = GetReviewedText(subtitles[index].Text);
                        if (text.Length > 0)
                            item.Metadata[this.TextMetadata] = text;
                    }
                    var endTime = item.EndTime;
                    if (videoDuration > TimeSpan.Zero)
                    {
                        if (item.StartTime >= videoDuration)
                        {
                            nbRemoved++;
                            continue;
                        }
                        if (endTime > videoDuration)
                        {
                            endTime = videoDuration;
                            nbCut++;
                        }
                    }
                    transcription.Items.Add(new TimedItemWithMetadata(item.StartTime, endTime, item.Metadata));
                }

                if (nbRemoved > 0 || nbCut > 0)
                {
                    context.WriteInfo($"  '{this.FileSuffix}': {nbRemoved} subtitle(s) after the end of the video ({videoDuration:hh\\:mm\\:ss\\.fff}) ignored, {nbCut} cut.", ConsoleColor.Yellow);
                }
            }
            transcription.MarkAsFinished();
            context.WIP.Save();
        }

        private static readonly System.Text.RegularExpressions.Regex rs_metadataInText = new System.Text.RegularExpressions.Regex(@"{[^}]*}");

        /// <summary>
        /// The text of a subtitle of the reviewed file (see TextMetadata): its lines without the metadata ('{Name:Value}', removed where they
        /// are), the review lines of the preparer ('[REVIEW:...]', '[CHECKED:...]' once checked in the Review editor), the [TRACES] of the
        /// snapping (up to the next empty line), the marker of the file to revise ('[USER-REVISION-NEEDED]...') and the line of the Review
        /// editor that says how long the review took ('(Review: ...', in the first subtitle). "": no text (ex. a title card).
        /// </summary>
        internal static string GetReviewedText(string subtitleText)
        {
            var lines = new List<string>();
            var inTraces = false;
            foreach (var rawLine in (subtitleText ?? string.Empty).Replace("\r\n", "\n").Split('\n'))
            {
                var line = rawLine.Trim();
                if (line == "[TRACES]")
                {
                    inTraces = true;
                    continue;
                }
                if (inTraces)
                {
                    if (line.Length == 0)
                        inTraces = false;
                    continue;
                }
                if (line.StartsWith(Processors.Refiner.ValidationNote.ReviewLinePrefix, StringComparison.Ordinal)
                    || line.StartsWith("[CHECKED:", StringComparison.Ordinal)
                    || line.StartsWith("[USER-REVISION-NEEDED]", StringComparison.Ordinal)
                    || line.StartsWith(Processors.TransformReview.ReviewTimeLinePrefix, StringComparison.Ordinal))
                    continue;
                line = rs_metadataInText.Replace(line, string.Empty).Trim();
                if (line.Length > 0)
                    lines.Add(line);
            }
            return string.Join("\n", lines);
        }
    }
}