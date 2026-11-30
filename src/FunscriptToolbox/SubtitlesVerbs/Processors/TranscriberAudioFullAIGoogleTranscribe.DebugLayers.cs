using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Processors
{
    /// <summary>
    /// For the Viewer: the layers of the transcription (see IProvidesDebugLayers; its analysts: see .Analysts.cs). Built again from the
    /// answers of the job state, with the rules of now (like RebuildItems), without any request.
    /// </summary>
    public partial class TranscriberAudioFullAIGoogleTranscribe : IProvidesDebugLayers
    {
        /// <summary>What a chunk of the job state was in its run (see CachedChunk.Kind / Pass; an older run: found from its times).</summary>
        private readonly struct ReadingInfo
        {
            public ReadingInfo(ReadingKind kind, int? pass, bool isGuessed)
            {
                this.Kind = kind;
                this.Pass = pass;
                this.IsGuessed = isGuessed;
            }

            public ReadingKind Kind { get; }
            public int? Pass { get; }
            public bool IsGuessed { get; }
        }

        /// <summary>Not used by the last run (ex. a chunk of other settings, kept in the cache): see the end of DoWork.</summary>
        private const string UnusedChunkKind = "Unused";

        /// <summary>
        /// What the chunk was. Saved by the runs since this was added (CachedChunk.Kind); otherwise found from its times: a gap retry when it's
        /// in GapRetries, a chunk of the main pass k when it starts on the grid of the audio tokens of pass k (see DoWork), otherwise a boundary
        /// retry (on another grid, see RetryGridShift). null: not used by the last run.
        /// </summary>
        private ReadingInfo? GetReadingInfo(CachedChunk chunk, List<GapRetry> gapRetries, TimeSpan searchStart)
        {
            if (chunk.Kind == UnusedChunkKind)
                return null;
            if (chunk.Kind != null && Enum.TryParse<ReadingKind>(chunk.Kind, out var kind))
                return new ReadingInfo(kind, chunk.Pass, isGuessed: false);
            if (gapRetries.Any(g => g.WindowStart == chunk.StartTime && g.WindowEnd == chunk.EndTime))
                return new ReadingInfo(ReadingKind.Gap, null, isGuessed: true);
            var tokenTicks = AudioTokenDuration.Ticks;
            var phase = (chunk.StartTime - searchStart).Ticks % tokenTicks;
            if (phase < 0)
                phase += tokenTicks;
            for (var pass = 0; pass < this.MainPassCount; pass++)
            {
                var expected = tokenTicks * pass / this.MainPassCount;
                if (Math.Abs(phase - expected) < TimeSpan.TicksPerMillisecond)
                    return new ReadingInfo(ReadingKind.Chunk, pass + 1, isGuessed: true);
            }
            return new ReadingInfo(ReadingKind.Boundary, null, isGuessed: true);
        }

        private static string DescribeRequest(CachedChunk chunk, ReadingInfo info)
        {
            var what = info.Kind == ReadingKind.Chunk ? $"pass {info.Pass} chunk"
                : info.Kind == ReadingKind.Boundary ? "boundary retry" + (info.Pass != null ? $" (pass {info.Pass})" : string.Empty)
                : "gap retry";
            return $"{what} {chunk.StartTime:hh\\:mm\\:ss\\.fff}-{chunk.EndTime:hh\\:mm\\:ss\\.fff}" + (info.IsGuessed ? " (found from its times)" : string.Empty);
        }

        private static string DescribeScore(double score)
            => score == double.MaxValue ? "start / end of the audio" : string.Format(CultureInfo.InvariantCulture, "{0:0.0} s from the edge of its request", score);

        /// <summary>The answers of the job state (the ones used by the last run), and the subtitles of the track: copied with the lock of the .wipsubtitles.</summary>
        private sealed class ViewerSnapshot
        {
            /// <summary>In the order of a run: the main passes, the boundary retries, the gap retries (see DoWork).</summary>
            public List<(CachedChunk Chunk, ReadingInfo Info)> All { get; set; }
            public TimeSpan SearchStart { get; set; }
            public TimeSpan AudioEnd { get; set; }
            public List<TimedItemWithMetadata> TrackItems { get; set; }

            public List<(CachedChunk Chunk, ReadingInfo Info)> Of(ReadingKind kind) => this.All.Where(x => x.Info.Kind == kind).ToList();
            public List<int> Passes => Of(ReadingKind.Chunk).Select(x => x.Info.Pass ?? 0).Distinct().OrderBy(p => p).ToList();
            public List<(CachedChunk Chunk, ReadingInfo Info)> OfPass(int pass) => Of(ReadingKind.Chunk).Where(x => (x.Info.Pass ?? 0) == pass).ToList();
        }

        /// <returns>null: no answer yet.</returns>
        private ViewerSnapshot TakeViewerSnapshot(SubtitleGeneratorContext context)
        {
            var wip = context.WIP;
            if (wip == null)
                return null;

            // (the step can be running: copied with the lock; the answers themselves don't change once received)
            List<CachedChunk> chunks = null;
            List<GapRetry> gapRetries = null;
            List<TimedItemWithMetadata> trackItems = null;
            var searchStart = TimeSpan.Zero;
            var audioEnd = TimeSpan.Zero;
            wip.ExecuteLocked(() =>
            {
                var transcription = wip.Tracks?.FirstOrDefault(t => t.Id == this.Id);
                if (transcription?.CurrentJobState is JobState jobState && jobState.Chunks != null)
                {
                    chunks = jobState.Chunks.ToList();
                    gapRetries = (jobState.GapRetries ?? new List<GapRetry>()).ToList();
                    searchStart = jobState.PreviousTypeEndTime ?? TimeSpan.Zero;
                    trackItems = transcription.Items.ToList();
                    // (the end of the audio, like DoWork)
                    audioEnd = GetPcmAudio(context)?.EndTime ?? TimeSpan.Zero;
                }
            });
            if (chunks == null || chunks.Count == 0)
                return null;

            var all = chunks
                .Select(c => (Chunk: c, Info: GetReadingInfo(c, gapRetries, searchStart)))
                .Where(x => x.Info != null)
                .Select(x => (x.Chunk, Info: x.Info.Value))
                .OrderBy(x => x.Info.Kind)
                .ThenBy(x => x.Info.Pass ?? 0)
                .ThenBy(x => x.Chunk.StartTime)
                .ToList();
            if (all.Count == 0)
                return null;
            // (no audio, ex. not extracted anymore: the end of the last answer)
            if (audioEnd <= TimeSpan.Zero)
                audioEnd = all.Max(x => x.Chunk.EndTime);
            return new ViewerSnapshot { All = all, SearchStart = searchStart, AudioEnd = audioEnd, TrackItems = trackItems };
        }

        /// <summary>The subtitles built only from these answers (as if they were the only ones).</summary>
        private BuiltItems BuildFrom(SubtitleGeneratorContext context, ViewerSnapshot snapshot, List<(CachedChunk Chunk, ReadingInfo Info)> selection)
            => BuildItems(context, selection.Select(x => new Reading(x.Chunk, x.Info.Kind)).ToList(), new List<TimedItemWithMetadata>(), snapshot.SearchStart, snapshot.AudioEnd, isFinal: false);

        private static Dictionary<string, string> InfoOf(Candidate candidate, List<(CachedChunk Chunk, ReadingInfo Info)> selection)
        {
            var (chunk, info) = selection[candidate.ReadingIndex];
            var result = new Dictionary<string, string>
            {
                ["Request"] = DescribeRequest(chunk, info),
                ["Score"] = DescribeScore(candidate.Score)
            };
            if (candidate.Speaker != null)
                result["Speaker"] = candidate.Speaker;
            return result;
        }

        /// <summary>The phrase where a subtitle built starts (the request it comes from).</summary>
        private static Candidate PhraseAt(BuiltItems built, TimedItemWithMetadata item)
            => built.Accepted.FirstOrDefault(a => a.Item.StartTime <= item.StartTime && a.Item.EndTime >= item.StartTime);

        /// <summary>Why a phrase was left out (see BuildItems).</summary>
        private static string ReasonLeftOut(BuiltItems built, Candidate candidate, List<(CachedChunk Chunk, ReadingInfo Info)> selection)
        {
            var kept = built.Duplicates.Where(d => d.Dropped == candidate).Select(d => d.Kept).FirstOrDefault();
            if (kept != null)
                return $"the same text as the phrase at {kept.Item.StartTime:hh\\:mm\\:ss\\.fff} of the {DescribeRequest(selection[kept.ReadingIndex].Chunk, selection[kept.ReadingIndex].Info)}";
            var winner = built.Accepted
                .Where(a => a.ReadingIndex != candidate.ReadingIndex && Overlaps(a.Item, candidate.Item))
                .OrderByDescending(a => a.Score)
                .FirstOrDefault();
            return winner != null
                ? $"overlaps the phrase at {winner.Item.StartTime:hh\\:mm\\:ss\\.fff} of the {DescribeRequest(selection[winner.ReadingIndex].Chunk, selection[winner.ReadingIndex].Info)} ({DescribeScore(winner.Score)})"
                : "replaced by a longer phrase of another request";
        }

        // ---- The layers ----

        public IEnumerable<DebugLayer> GetDebugLayers(SubtitleGeneratorContext context)
        {
            var snapshot = TakeViewerSnapshot(context);
            if (snapshot == null)
                return Array.Empty<DebugLayer>();

            DebugLayer BuildLayer(string name, string description, List<(CachedChunk Chunk, ReadingInfo Info)> selection)
            {
                var built = BuildFrom(context, snapshot, selection);
                return new DebugLayer(name, description, built.Merged.Select(item =>
                {
                    var from = PhraseAt(built, item);
                    var info = from != null ? InfoOf(from, selection) : new Dictionary<string, string>();
                    foreach (var metadata in item.Metadata.Where(m => m.Key != this.MetadataProduced))
                        info[metadata.Key] = metadata.Value;
                    return new DebugLayerItem(item.StartTime, item.EndTime, item.Metadata.Get(this.MetadataProduced), info);
                }));
            }

            var layers = new List<DebugLayer>();
            var passes = snapshot.Passes;
            foreach (var pass in passes)
            {
                layers.Add(BuildLayer(
                    $"pass {pass}/{passes.Count}",
                    $"The subtitles built only from the chunks of the main pass {pass} (as if it was the only one).",
                    snapshot.OfPass(pass)));
            }
            var boundaries = snapshot.Of(ReadingKind.Boundary);
            if (boundaries.Count > 0)
                layers.Add(BuildLayer("boundary retries", "The subtitles built only from the boundary retries (the places where a chunk hands over to the next one; the times of the words).", boundaries));
            var gaps = snapshot.Of(ReadingKind.Gap);
            if (gaps.Count > 0)
                layers.Add(BuildLayer("gap retries", "The subtitles built only from the gap retries (the gaps between the subtitles, asked again; the times of the words).", gaps));

            // Everything put together (the subtitles of the track): the phrases kept, and the ones left out (why)
            var final = BuildFrom(context, snapshot, snapshot.All);
            layers.Add(new DebugLayer(
                "phrases kept",
                "All the requests together (the subtitles of the track are built from these phrases): each phrase kept, with the request it comes from.",
                final.Accepted.OrderBy(a => a.Item.StartTime).Select(a => new DebugLayerItem(a.Item.StartTime, a.Item.EndTime, a.Item.Metadata.Get(this.MetadataProduced), InfoOf(a, snapshot.All)))));
            // (kept: the phrases kept, and the ones kept as another person talking at the same time (cross-talk))
            var accepted = new HashSet<Candidate>(final.Accepted.Concat(final.OtherSpeakers));
            layers.Add(new DebugLayer(
                "phrases left out",
                "All the requests together: the phrases of a request left out, because another request heard the same place farther from its edges (or the same text near there).",
                final.Candidates
                    .Where(c => !accepted.Contains(c))
                    .OrderBy(c => c.Item.StartTime)
                    .Select(c =>
                    {
                        var info = InfoOf(c, snapshot.All);
                        info["Reason"] = ReasonLeftOut(final, c, snapshot.All);
                        return new DebugLayerItem(c.Item.StartTime, c.Item.EndTime, c.Item.Metadata.Get(this.MetadataProduced), info);
                    })));
            return layers;
        }
    }
}
