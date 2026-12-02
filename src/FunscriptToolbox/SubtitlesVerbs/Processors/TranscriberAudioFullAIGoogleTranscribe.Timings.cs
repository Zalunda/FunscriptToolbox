using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using FunscriptToolbox.SubtitlesVerbs.Processors.Refiner;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace FunscriptToolbox.SubtitlesVerbs.Processors
{
    /// <summary>
    /// ImproveTimingsOf: the subtitles of another transcription (ex. the one of a multimodal AI: it rarely misses speech, its timings are
    /// imprecise) with the timings of the words heard by this step, when they say the same thing. Its text and its metadata are kept.
    /// </summary>
    public partial class TranscriberAudioFullAIGoogleTranscribe
    {
        [ConfigDoc("Another transcription (the Id of its step, ex. \"transcription-from-ai\") whose subtitles become the ones of this step, with the timings " +
            "of the words heard here when they say the same thing (its text and its metadata are kept; a subtitle without a match keeps its timings). " +
            "Only when that step is enabled (this step then waits for it); disabled: the subtitles built from the words, as usual. null: never.",
            Advice = "Enabled by a choice that runs both (ex. 'audio-transcription-choice': AI + Google Transcribe).")]
        [JsonProperty(Order = 61)]
        public string ImproveTimingsOf { get; set; }

        /// <summary>ImproveTimingsOf: the words that match a subtitle are searched this much before its start / after its end.</summary>
        private static readonly TimeSpan ImproveTimingsWindow = TimeSpan.FromSeconds(3);

        /// <summary>ImproveTimingsOf: the words match a subtitle when they say the same thing at least this much (F1 of their characters, see MatchScore).</summary>
        private const double ImproveTimingsMinScore = 0.6;

        /// <summary>
        /// ImproveTimingsOf: the words just before the ones that match, said without a pause longer than ImproveTimingsMaxPause, from this
        /// much before the start of the subtitle, are its beginning too (see ImproveTimings).
        /// </summary>
        private static readonly TimeSpan ImproveTimingsStartReach = TimeSpan.FromSeconds(1);

        /// <summary>ImproveTimingsOf: the longest pause between the words of the beginning of a subtitle (see ImproveTimingsStartReach).</summary>
        private static readonly TimeSpan ImproveTimingsMaxPause = TimeSpan.FromMilliseconds(500);

        /// <summary>The step of ImproveTimingsOf, when it's enabled in this configuration (null: not used).</summary>
        /// <exception cref="Exception">ImproveTimingsOf is not the id of a step of the configuration.</exception>
        private TrackProducer GetImproveTimingsStep(SubtitleGeneratorContext context)
        {
            if (string.IsNullOrWhiteSpace(this.ImproveTimingsOf))
                return null;
            var step = (context.Config?.Workers ?? Array.Empty<SubtitleWorker>()).OfType<TrackProducer>().FirstOrDefault(w => w.Id == this.ImproveTimingsOf)
                ?? throw new Exception($"'{this.Id}': ImproveTimingsOf '{this.ImproveTimingsOf}' is not the id of a step that makes a transcription.");
            return step.Enabled ? step : null;
        }

        /// <summary>The track of ImproveTimingsOf when its step is enabled and done (only then: a track of a step not enabled, kept from before, is not used).</summary>
        private Track GetImproveTimingsTrack(SubtitleGeneratorContext context)
        {
            var step = GetImproveTimingsStep(context);
            return step == null ? null : context.WIP.Tracks.FirstOrDefault(t => t.Id == step.Id && t.IsFinished);
        }

        protected override void DescribeDataFlow(WorkerDataFlow flow)
        {
            base.DescribeDataFlow(flow);
            if (!string.IsNullOrWhiteSpace(this.ImproveTimingsOf))
                flow.InputSources(this.ImproveTimingsOf, "timings improved");
        }

        protected override bool IsPrerequisitesMet(SubtitleGeneratorContext context, out string reason)
        {
            if (!base.IsPrerequisitesMet(context, out reason))
                return false;
            var step = GetImproveTimingsStep(context);
            if (step != null && GetImproveTimingsTrack(context) == null)
            {
                reason = $"'{step.Id}' is not done yet (this step improves its timings).";
                return false;
            }
            return true;
        }

        /// <summary>Done before with other subtitles to improve (or none, or now some): built again (from the answers already received).</summary>
        protected override bool HasChangedSinceLastRun(SubtitleGeneratorContext context, out string reason)
        {
            var jobState = context.WIP.Tracks.FirstOrDefault(t => t.Id == this.Id)?.CurrentJobState as JobState;
            var track = GetImproveTimingsTrack(context);
            var id = track?.Id;
            var hash = track == null ? null : HashOfItems(track.GetItems());
            if (jobState != null && (jobState.ImprovedTimingsOf != id || jobState.ImprovedTimingsHash != hash))
            {
                reason = id == null
                    ? $"the timings of '{jobState.ImprovedTimingsOf}' are not improved anymore"
                    : jobState.ImprovedTimingsOf == id ? $"the subtitles of '{id}' changed" : $"the timings of '{id}' are improved now";
                return true;
            }
            return base.HasChangedSinceLastRun(context, out reason);
        }

        /// <summary>A short hash of subtitles: their times and their text (ex. a step done again with the same number of subtitles: another hash).</summary>
        private string HashOfItems(IEnumerable<TimedItemWithMetadata> items)
        {
            var text = new StringBuilder();
            foreach (var item in items)
                text.Append(item.StartTime.Ticks).Append('|').Append(item.EndTime.Ticks).Append('|').Append(item.Metadata.Get(this.MetadataProduced)).Append('\n');
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()))).Substring(0, 16);
        }

        /// <summary>
        /// The subtitles of ImproveTimingsOf with the timings of the words (see ImproveTimings), instead of the ones built from the words.
        /// The job state remembers what was used (see HasChangedSinceLastRun). Returns null when not used.
        /// </summary>
        private List<TimedItemWithMetadata> BuildImprovedTimings(SubtitleGeneratorContext context, JobState jobState, BuiltItems built, bool log)
        {
            var track = GetImproveTimingsTrack(context);
            jobState.ImprovedTimingsOf = track?.Id;
            jobState.ImprovedTimingsHash = track == null ? null : HashOfItems(track.GetItems());
            if (track == null)
                return null;

            // (the words of the phrases kept, each once: the passes overlap, their words would be found twice)
            var words = built.Accepted.Concat(built.OtherSpeakers)
                .SelectMany(c => c.Phrase.Words.Select(w => (
                    Start: c.Phrase.Chunk.StartTime + w.StartTime,
                    End: c.Phrase.Chunk.StartTime + TimeSpanExtensions.Max(w.EndTime, w.StartTime + TimeSpan.FromMilliseconds(100)),
                    Text: w.Text ?? string.Empty)))
                .OrderBy(w => w.Start)
                .ToList();
            var baseItems = track.GetItems().OrderBy(i => i.StartTime).ToList();
            var results = ImproveTimings(baseItems.Select(i => (i.StartTime, i.EndTime, i.Metadata.Get(this.MetadataProduced))).ToList(), words, ImproveTimingsWindow, ImproveTimingsMinScore,
                ImproveTimingsStartReach, ImproveTimingsMaxPause);

            var items = new List<TimedItemWithMetadata>();
            for (var index = 0; index < baseItems.Count; index++)
            {
                var (start, end, _) = results[index];
                items.Add(new TimedItemWithMetadata(start ?? baseItems[index].StartTime, end ?? baseItems[index].EndTime, new MetadataCollection(baseItems[index].Metadata)));
            }
            if (log)
            {
                var nbImproved = results.Count(r => r.Start != null);
                context.WriteInfo($"Timings of '{track.Id}' improved with the words: {nbImproved} of {baseItems.Count} subtitles ({(baseItems.Count == 0 ? 0 : 100.0 * nbImproved / baseItems.Count):0}%), the others keep their timings.");
            }
            return items;
        }

        /// <summary>
        /// For each subtitle (in the order of the time), the words that say the same thing: a span of consecutive words around it (from
        /// 'window' before its start to 'window' after its end), the best one by MatchScore, at least minScore; its start, and the later end
        /// (the words', the subtitle's) (null: no match, the subtitle keeps its timings). Each word is used once, in order: a span starts after the last word used by the subtitles before.
        /// The start: the words just before the span are its beginning too when they are said without a pause longer than maxPause, from
        /// startReach before the start of the subtitle (the two transcriptions often hear the first words differently, ex. 'うわー' / 'うわあ',
        /// a stutter one of them left out: the span that says the same thing starts later than the speech).
        /// </summary>
        internal static List<(TimeSpan? Start, TimeSpan? End, double Score)> ImproveTimings(
            IReadOnlyList<(TimeSpan Start, TimeSpan End, string Text)> subtitles,
            IReadOnlyList<(TimeSpan Start, TimeSpan End, string Text)> words,
            TimeSpan window,
            double minScore,
            TimeSpan startReach,
            TimeSpan maxPause)
        {
            var normalizedWords = words.Select(w => TextSimilarity.Normalize(w.Text)).ToArray();
            var results = new List<(TimeSpan?, TimeSpan?, double)>();
            var firstFree = 0;
            foreach (var subtitle in subtitles)
            {
                var text = TextSimilarity.Normalize(subtitle.Text);
                if (text.Length == 0)
                {
                    results.Add((null, null, 0));
                    continue;
                }
                var from = subtitle.Start - window;
                var to = subtitle.End + window;
                var maxChars = text.Length * 2 + 4;
                double bestScore = 0;
                int bestI = -1, bestJ = -1;
                for (var i = firstFree; i < words.Count && words[i].Start <= to; i++)
                {
                    if (words[i].Start < from || normalizedWords[i].Length == 0)
                        continue;
                    // (the longest common subsequence of the text and of the words from i: one row updated by character added)
                    var lcs = new int[text.Length + 1];
                    var spanChars = 0;
                    for (var j = i; j < words.Count && words[j].End <= to && spanChars <= maxChars; j++)
                    {
                        foreach (var c in normalizedWords[j])
                        {
                            var diagonal = 0;
                            for (var k = 1; k <= text.Length; k++)
                            {
                                var previous = lcs[k];
                                lcs[k] = text[k - 1] == c ? diagonal + 1 : Math.Max(lcs[k], lcs[k - 1]);
                                diagonal = previous;
                            }
                            spanChars++;
                        }
                        if (spanChars == 0)
                            continue;
                        var score = MatchScore(lcs[text.Length], text.Length, spanChars);
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestI = i;
                            bestJ = j;
                        }
                    }
                }
                if (bestI >= 0 && bestScore >= minScore)
                {
                    // (the start of the words; the end: the later one, the last word of the model often ends too early. Measured on
                    // GOPJ-328 against the review: start 160 => 100 ms (median), end 230 => 220 ms; with the end of the words: 195 ms,
                    // but 47 subtitles worse by more than 0.3 s instead of 18)
                    // (the beginning heard differently: the words just before, without a pause, from about the start of the subtitle)
                    var first = bestI;
                    while (first - 1 >= firstFree
                        && words[first - 1].Start >= subtitle.Start - startReach
                        && words[first].Start - words[first - 1].End <= maxPause)
                        first--;
                    results.Add((words[first].Start, TimeSpanExtensions.Max(words[bestJ].End, subtitle.End), bestScore));
                    firstFree = bestJ + 1;
                }
                else
                {
                    results.Add((null, null, bestScore));
                }
            }
            return results;
        }

        /// <summary>How much the words say the same thing as the subtitle: the F1 of the characters in common (in order) over both lengths.</summary>
        private static double MatchScore(int common, int textLength, int spanLength)
        {
            if (common == 0)
                return 0;
            var recall = (double)common / textLength;
            var precision = (double)common / spanLength;
            return 2 * precision * recall / (precision + recall);
        }
    }
}
