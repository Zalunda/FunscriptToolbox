using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using FunscriptToolbox.SubtitlesVerbs.Processors.Refiner;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Processors
{
    /// <summary>
    /// The analyst of the Viewer (see IProvidesViewerAnalysts) for the transcription, built from the answers of the job state (see
    /// TakeViewerSnapshot), without any request. With the review of the transcription (what the user kept: the truth, see FindReview): the
    /// subtitles of the review compared with the track, with the snapped ones and with what each request heard (AnalyzeVersusReview).
    /// Without it (no review, or not started): the subtitles of the track colored by what heard them (AnalyzeTranscription).
    /// Both show, for each main pass and each kind of retry, a row of its words (colored by what became of them) and a row of its subtitles.
    /// Also written in a file by OutputAnalysis (its numbers, every subtitle analyzed, what produced them).
    /// </summary>
    public partial class TranscriberAudioFullAIGoogleTranscribe : IProvidesViewerAnalysts
    {
        public IEnumerable<ViewerAnalyst> GetViewerAnalysts(SubtitleGeneratorConfig config)
        {
            var review = FindReview(config);
            yield return new ViewerAnalyst(
                "transcription:" + this.Id,
                $"Transcription ({this.Id})",
                (review != null
                    ? $"The subtitles of your review '{review.Id}' (the truth) compared with the track '{this.Id}': found, timing off, missed (heard by a request or not), " +
                      "with the timings snapped by the preparer; above the waveform: for each main pass / retry, its words and its subtitles, the track (in red: deleted " +
                      "by you), the snapped subtitles (in yellow: moved by you). Before the review: the track alone."
                    : $"No review of '{this.Id}' found in the configuration: the subtitles of the track, colored by what heard them (all the main passes, only some, " +
                      "only the retries) and the probable moans; above the waveform, for each main pass / retry: its words and its subtitles."),
                context => review != null ? AnalyzeVersusReview(context, review) : AnalyzeTranscription(context))
            {
                Kind = "transcription",
                FileKey = string.Concat(this.Id.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)),
                GetNotReadyReason = context => GetNotReadyReason(context, review)
            };
        }

        /// <summary>The preparer that snaps this transcription (its TimingsSource, through the aliases), null: none.</summary>
        private TransformManualInputPreparer FindPreparer(SubtitleGeneratorConfig config)
            => (config?.Workers ?? Array.Empty<SubtitleWorker>())
                .OfType<TransformManualInputPreparer>()
                .FirstOrDefault(p => p.Enabled && ResolveAlias(config, p.Metadatas?.TimingsSource) == this.Id);

        /// <summary>
        /// The review of this transcription: the enabled one whose subtitles are this transcription or its preparer (through the aliases);
        /// otherwise the only enabled one; several and none of them: no review (not guessed).
        /// </summary>
        private TransformReview FindReview(SubtitleGeneratorConfig config)
        {
            var reviews = (config?.Workers ?? Array.Empty<SubtitleWorker>()).OfType<TransformReview>().Where(r => r.Enabled).ToList();
            var preparer = FindPreparer(config);
            var match = reviews.FirstOrDefault(r =>
            {
                var source = ResolveAlias(config, r.Metadatas?.TimingsSource);
                return source == this.Id || (preparer != null && source == preparer.Id);
            });
            return match ?? (reviews.Count == 1 ? reviews[0] : null);
        }

        /// <summary>The step of ImproveTimingsOf when it's enabled (its subtitles are the ones of the track, with the timings of the words); null: not used.</summary>
        private TrackProducer FindImproveTimingsStepForAnalysis(SubtitleGeneratorConfig config)
            => string.IsNullOrWhiteSpace(this.ImproveTimingsOf)
                ? null
                : (config?.Workers ?? Array.Empty<SubtitleWorker>()).OfType<TrackProducer>().FirstOrDefault(w => w.Id == this.ImproveTimingsOf && w.Enabled);

        /// <summary>
        /// The steps that can have the final text of each line (ex. 'analysis-and-translation-en': the AI listens to each line again): the
        /// enabled TransformAI after the review, in their order; the first one whose subtitles have MetadataProduced is used (see AnalyzeVersusReview).
        /// </summary>
        private static List<TransformAI> FindFinalTranscriptionCandidates(SubtitleGeneratorConfig config, TransformReview review)
        {
            var workers = (config?.Workers ?? Array.Empty<SubtitleWorker>()).ToList();
            var index = workers.IndexOf(review);
            return index < 0 ? new List<TransformAI>() : workers.Skip(index + 1).OfType<TransformAI>().Where(w => w.Enabled).ToList();
        }

        /// <summary>The id of the step that produces a track (the name given by a choice: the Step of the choice made, see Choice).</summary>
        private static string ResolveAlias(SubtitleGeneratorConfig config, string id)
        {
            try
            {
                return id == null ? null : Choice.Resolve(config, id);
            }
            catch (InvalidOperationException)
            {
                return null;   // (the choices loop: no preparer / review found)
            }
        }

        /// <summary>Why the analysis is not complete yet (null: it is): the transcription not finished, the review not done.</summary>
        private string GetNotReadyReason(SubtitleGeneratorContext context, TransformReview review)
        {
            var wip = context.WIP;
            if (wip == null)
                return "the scene is not loaded";
            string reason = null;
            wip.ExecuteLocked(() =>
            {
                var track = wip.Tracks?.FirstOrDefault(t => t.Id == this.Id);
                if (track == null || !track.IsFinished)
                    reason = $"the transcription '{this.Id}' is not finished";
                else if (review != null)
                {
                    // (like AnalyzeVersusReview: a review going on must be done; no review state: a review done the old way, its file)
                    var jobState = review.GetJobState(wip);
                    if (jobState != null ? !jobState.IsDone : wip.LoadVirtualSubtitleFile(review.FileSuffix) == null)
                        reason = $"the review '{review.Id}' is not done";
                }
            });
            return reason;
        }

        // ---- Helpers ----

        /// <summary>Two times overlap by at least this (or by half of the shorter one): the same line.</summary>
        private static readonly TimeSpan AnalystMinOverlap = TimeSpan.FromMilliseconds(150);

        /// <summary>A title card (added by the preparer, read later: see TransformManualInputPreparer): ignored by the analysts.</summary>
        private const string TitleCardMarker = "{GrabOnScreenText";

        /// <summary>A start / end farther than this from the truth: shown (a timing to look at; the limit of the filters can be changed in the page).</summary>
        private static readonly TimeSpan AnalystTimingTolerance = TimeSpan.FromMilliseconds(100);

        private static TimeSpan OverlapOf(TimeSpan aStart, TimeSpan aEnd, TimeSpan bStart, TimeSpan bEnd)
            => TimeSpanExtensions.Min(aEnd, bEnd) - TimeSpanExtensions.Max(aStart, bStart);

        private static bool IsSameLine(TimeSpan aStart, TimeSpan aEnd, TimeSpan bStart, TimeSpan bEnd)
        {
            var overlap = OverlapOf(aStart, aEnd, bStart, bEnd);
            var shorter = TimeSpanExtensions.Min(aEnd - aStart, bEnd - bStart);
            return overlap >= AnalystMinOverlap || (overlap > TimeSpan.Zero && overlap.Ticks * 2 >= shorter.Ticks);
        }

        private static string Ms(TimeSpan delta) => $"{(long)delta.TotalMilliseconds:+0;-0;0} ms";

        /// <summary>The characters ignored to find a repeated syllable (punctuation, spaces, long vowel, small tsu).</summary>
        private const string AnalystNoiseCharacters = "、。，,.!！?？…・ー〜~っッ 　\t\r\n";

        /// <summary>The text is one character repeated (ex. 'おおおおおおお'): probably a moan. null otherwise.</summary>
        private static (char Character, int Count)? GetRepeatedSyllable(string text)
        {
            var letters = (text ?? string.Empty).Where(c => AnalystNoiseCharacters.IndexOf(c) < 0).ToList();
            return letters.Count >= 3 && letters.Distinct().Count() == 1 ? (letters[0], letters.Count) : ((char, int)?)null;
        }

        /// <summary>What every request heard, put together (the subtitles of the track): built once by analysis.</summary>
        private sealed class AnalystContext
        {
            public ViewerSnapshot Snapshot { get; set; }
            public BuiltItems Final { get; set; }
            public HashSet<Candidate> Accepted { get; set; }
            /// <summary>The phrase each word is in (all the requests together; a word in no phrase: left out by TranscriptionToIgnorePatterns).</summary>
            public Dictionary<AIEngineAPIGoogle.TranscribedWordInfo, Candidate> PhraseOfWord { get; set; }
            public List<(int Pass, List<(CachedChunk Chunk, ReadingInfo Info)> Selection, BuiltItems Built)> Passes { get; set; }
            public List<(ReadingKind Kind, string Name, List<(CachedChunk Chunk, ReadingInfo Info)> Selection, BuiltItems Built)> Retries { get; set; }
        }

        private AnalystContext CreateAnalystContext(SubtitleGeneratorContext context, ViewerSnapshot snapshot)
        {
            var final = BuildFrom(context, snapshot, snapshot.All);
            var phraseOfWord = new Dictionary<AIEngineAPIGoogle.TranscribedWordInfo, Candidate>();
            foreach (var candidate in final.Candidates)
                foreach (var word in candidate.Phrase.Words)
                    phraseOfWord[word] = candidate;
            return new AnalystContext
            {
                Snapshot = snapshot,
                Final = final,
                Accepted = new HashSet<Candidate>(final.Accepted),
                PhraseOfWord = phraseOfWord,
                Passes = snapshot.Passes.Select(p => (p, snapshot.OfPass(p), BuildFrom(context, snapshot, snapshot.OfPass(p)))).ToList(),
                Retries = new[] { (ReadingKind.Boundary, "boundary retries"), (ReadingKind.Gap, "gap retries") }
                    .Select(r => (r.Item1, r.Item2, snapshot.Of(r.Item1)))
                    .Where(r => r.Item3.Count > 0)
                    .Select(r => (r.Item1, r.Item2, r.Item3, BuildFrom(context, snapshot, r.Item3)))
                    .ToList()
            };
        }

        /// <summary>
        /// The words of these requests, as the model gave them: green = in a phrase kept, grey = in a phrase left out (another request heard it
        /// better: why), red = not used (a broken time, a repetition of the model, TranscriptionToIgnorePatterns).
        /// </summary>
        private ViewerAnalysisRow BuildWordsRow(AnalystContext analyst, string name, List<(CachedChunk Chunk, ReadingInfo Info)> selection)
        {
            var row = new ViewerAnalysisRow($"{name} · words", $"The words of the {name}, as the model gave them: green = in a phrase kept, grey = in a phrase left out, red = not used.");
            var reasons = new Dictionary<Candidate, string>();
            foreach (var (chunk, info) in selection)
            {
                var usable = new HashSet<AIEngineAPIGoogle.TranscribedWordInfo>(GetUsableWords(chunk, out _, out _));
                foreach (var word in chunk.Words ?? Array.Empty<AIEngineAPIGoogle.TranscribedWordInfo>())
                {
                    var start = chunk.StartTime + word.StartTime;
                    var end = TimeSpanExtensions.Max(chunk.StartTime + word.EndTime, start);
                    var item = new ViewerAnalysisItem(start, end, (word.Text ?? string.Empty).Trim());
                    item.Info["Request"] = DescribeRequest(chunk, info);
                    if (word.Speaker != null)
                        item.Info["Speaker"] = word.Speaker;
                    if (!usable.Contains(word))
                    {
                        item.Color = ViewerAnalysisItem.ColorError;
                        item.Note = IsLooping(chunk) ? "not used: the answer is ignored (the model repeated itself)" : "not used: a broken time, or the repetition at the end of the answer";
                    }
                    else if (!analyst.PhraseOfWord.TryGetValue(word, out var phrase))
                    {
                        item.Color = ViewerAnalysisItem.ColorError;
                        item.Note = start < analyst.Snapshot.SearchStart
                            ? "not used: in the part made by the previous type of the step"
                            : "not used: its phrase matches TranscriptionToIgnorePatterns";
                    }
                    else if (analyst.Accepted.Contains(phrase))
                    {
                        item.Color = ViewerAnalysisItem.ColorOk;
                    }
                    else if (analyst.Final.OtherSpeakers.Contains(phrase))
                    {
                        item.Color = ViewerAnalysisItem.ColorOk;
                        item.Note = "kept as another person talking at the same time (cross-talk: CrossTalkMaxDuration)";
                    }
                    else
                    {
                        // (the same reason for all the words of a phrase: found once)
                        if (!reasons.TryGetValue(phrase, out var reason))
                            reasons[phrase] = reason = ReasonLeftOut(analyst.Final, phrase, analyst.Snapshot.All);
                        item.Color = ViewerAnalysisItem.ColorMuted;
                        item.Note = "its phrase is left out: " + reason;
                    }
                    row.Items.Add(item);
                }
            }
            return row;
        }

        /// <summary>The subtitles built only from these requests (the times of the words), colored by 'color' (null: the usual color).</summary>
        private ViewerAnalysisRow BuildSubtitlesRow(
            string name,
            List<(CachedChunk Chunk, ReadingInfo Info)> selection,
            BuiltItems built,
            Func<TimedItemWithMetadata, (string Color, string Note)?> color)
        {
            var row = new ViewerAnalysisRow($"{name} · subtitles", $"The subtitles built only from the {name} (as if they were the only requests).");
            foreach (var item in built.Merged)
            {
                // (diarization: the speaker of the line first, ex. '[spk:1] ...'; its numbers are those of its request only)
                var from = PhraseAt(built, item);
                var result = new ViewerAnalysisItem(item.StartTime, item.EndTime, (from?.Speaker != null ? $"[{from.Speaker}] " : string.Empty) + item.Metadata.Get(this.MetadataProduced));
                if (from != null)
                    foreach (var info in InfoOf(from, selection))
                        result.Info[info.Key] = info.Value;
                var c = color(item);
                if (c != null)
                {
                    result.Color = c.Value.Color;
                    result.Note = c.Value.Note;
                }
                row.Items.Add(result);
            }
            return row;
        }

        /// <summary>For each main pass and each kind of retry: its words, then its subtitles.</summary>
        /// <summary>
        /// For each main pass, then each kind of retry, in the order of the work (the rows are above the waveform, read from the top): its
        /// words, its subtitles (in red behind them: the audio without a usable answer, see GetUnavailable). Its requests (minutes long):
        /// a lane on the whole scene (see Overview).
        /// </summary>
        private void AddRequestRows(ViewerAnalysis analysis, AnalystContext analyst, Func<TimedItemWithMetadata, (string Color, string Note)?> colorSubtitle)
        {
            var groups = analyst.Passes.Select(p => (Name: $"pass {p.Pass}/{analyst.Passes.Count}", IsMainPass: true, p.Selection, p.Built))
                .Concat(analyst.Retries.Select(r => (r.Name, IsMainPass: false, r.Selection, r.Built)));
            foreach (var (name, isMainPass, selection, built) in groups)
            {
                var unavailable = GetUnavailable(selection, isMainPass, analyst.Snapshot.SearchStart, analyst.Snapshot.AudioEnd);
                var words = BuildWordsRow(analyst, name, selection);
                var subtitles = BuildSubtitlesRow(name, selection, built, colorSubtitle);
                foreach (var row in new[] { words, subtitles })
                    foreach (var (start, end) in unavailable)
                        row.Zones.Add((start, end, ViewerAnalysisItem.ColorError));
                analysis.Rows.Add(words);
                analysis.Rows.Add(subtitles);
                analysis.Overview.Add(BuildRequestsRow(name, selection, analyst.Snapshot.AudioEnd));
            }
        }

        /// <summary>
        /// The audio these requests didn't give a usable answer for: the part of an answer cut (incomplete) after its last word, an answer
        /// ignored (the model repeated itself); a main pass: also the audio no request of the pass covers. (a retry only covers its windows)
        /// </summary>
        private static List<(TimeSpan Start, TimeSpan End)> GetUnavailable(List<(CachedChunk Chunk, ReadingInfo Info)> selection, bool isMainPass, TimeSpan searchStart, TimeSpan audioEnd)
        {
            var heard = new List<(TimeSpan Start, TimeSpan End)>();
            var missing = new List<(TimeSpan Start, TimeSpan End)>();
            foreach (var (chunk, _) in selection)
            {
                if (IsLooping(chunk))
                {
                    missing.Add((chunk.StartTime, chunk.EndTime));
                    continue;
                }
                var end = chunk.IncompleteReason != null ? GetLastWordEnd(chunk) ?? chunk.StartTime : chunk.EndTime;
                heard.Add((chunk.StartTime, end));
                if (end < chunk.EndTime)
                    missing.Add((end, chunk.EndTime));
            }
            if (isMainPass)
                return Subtract((searchStart, audioEnd), heard).ToList();
            // (a retry: what is missing in its windows, not heard by another one)
            return missing.SelectMany(m => Subtract(m, heard)).Where(m => m.End > m.Start).ToList();
        }

        /// <summary>
        /// The requests (the audio sent, where a chunk hands over to the next one): red = its answer is cut (incomplete) or ignored (the model
        /// repeated itself), yellow = the model stopped writing early (nothing in its last part, see EarlyStopMinDuration).
        /// </summary>
        private ViewerAnalysisRow BuildRequestsRow(string name, List<(CachedChunk Chunk, ReadingInfo Info)> selection, TimeSpan audioEnd)
        {
            var row = new ViewerAnalysisRow($"{name} · requests", $"The requests of the {name}: the audio sent (blue, the shade changes where a new request starts); the part where nothing came back: yellow (an early stop) / red (an answer cut, or ignored); the dot: where the request ends.");
            var number = 0;
            foreach (var (chunk, info) in selection.OrderBy(x => x.Chunk.StartTime))
            {
                number++;
                var nbWords = chunk.Words?.Length ?? 0;
                var lastWordEnd = GetLastWordEnd(chunk);
                var item = new ViewerAnalysisItem(chunk.StartTime, chunk.EndTime, $"#{number} {chunk.StartTime:hh\\:mm\\:ss\\.fff}-{chunk.EndTime:hh\\:mm\\:ss\\.fff} ({nbWords} words)");
                item.Info["Request"] = DescribeRequest(chunk, info);
                item.Info["Words"] = nbWords.ToString(CultureInfo.InvariantCulture);
                if (lastWordEnd != null)
                    item.Info["LastWord"] = $"{lastWordEnd:hh\\:mm\\:ss\\.fff}";
                // (the request stays blue: only the part where nothing came back is colored, with a dot where the request ends)
                // (a loop first: the model repeating a syllable until its limit also ends 'incomplete', the answer is ignored as a whole)
                if (IsLooping(chunk))
                {
                    var repeated = (chunk.Words ?? Array.Empty<AIEngineAPIGoogle.TranscribedWordInfo>())
                        .GroupBy(w => (w.Text ?? string.Empty).Trim())
                        .OrderByDescending(g => g.Count())
                        .FirstOrDefault();
                    item.Note = $"the answer is ignored: the model repeated itself ({repeated?.Count()} x '{repeated?.Key}' in {chunk.EndTime - chunk.StartTime:mm\\:ss})" +
                        (chunk.IncompleteReason != null ? ", until it was cut ('incomplete')" : string.Empty);
                    row.Zones.Add((chunk.StartTime, chunk.EndTime, ViewerAnalysisItem.ColorError));
                    row.Points.Add((chunk.EndTime, ViewerAnalysisItem.ColorError));
                }
                else if (chunk.IncompleteReason != null)
                {
                    item.Note = $"the answer is cut (incomplete: {chunk.IncompleteReason})" + (lastWordEnd != null ? $", the last word ends at {lastWordEnd:hh\\:mm\\:ss\\.fff}" : string.Empty);
                    row.Zones.Add((lastWordEnd ?? chunk.StartTime, chunk.EndTime, ViewerAnalysisItem.ColorError));
                    row.Points.Add((chunk.EndTime, ViewerAnalysisItem.ColorError));
                }
                else if (this.EarlyStopMinDuration is TimeSpan earlyStop
                    && lastWordEnd is TimeSpan lastEnd
                    && chunk.EndTime < audioEnd
                    && chunk.EndTime - lastEnd >= earlyStop
                    && lastEnd - chunk.StartTime >= earlyStop)
                {
                    // (like DoWork: not the last chunk of the audio, and only after it got EarlyStopMinDuration past its start)
                    item.Note = $"early stop: nothing in its last {chunk.EndTime - lastEnd:hh\\:mm\\:ss}";
                    row.Zones.Add((lastEnd, chunk.EndTime, ViewerAnalysisItem.ColorWarn));
                    row.Points.Add((chunk.EndTime, ViewerAnalysisItem.ColorWarn));
                }
                row.Items.Add(item);
            }
            return row;
        }

        /// <summary>The terrain the preparer snaps on (the same settings: see TimingRefiner), computed once (null: no snapping, or no audio).</summary>
        private static AudioTerrainMapping GetTerrainOf(SubtitleGeneratorContext context, TransformManualInputPreparer preparer)
        {
            var settings = preparer.RefineTiming;
            var wip = context.WIP;
            if (wip == null || settings?.Enabled != true || string.IsNullOrEmpty(settings.SourceAudioIdForTerrain))
                return null;
            Inputs.PcmAudio pcm = null;
            wip.ExecuteLocked(() => pcm = wip.AudioExtractions?.FirstOrDefault(a => a.Id == settings.SourceAudioIdForTerrain && a.IsFinished)?.PcmAudio);
            return pcm == null ? null : AudioTerrainMapping.GetOrCompute(pcm, settings.ValleyReach).Result;
        }

        private static string Describe(AnalystContext analyst, Candidate candidate)
            => DescribeRequest(analyst.Snapshot.All[candidate.ReadingIndex].Chunk, analyst.Snapshot.All[candidate.ReadingIndex].Info);

        // ---- 'Transcription' ----

        private ViewerAnalysis AnalyzeTranscription(SubtitleGeneratorContext context)
        {
            var analysis = new ViewerAnalysis();
            var snapshot = TakeViewerSnapshot(context);
            if (snapshot == null)
            {
                analysis.Summary.Add("Nothing to analyze: no answer of the model in the job state yet.");
                analysis.Main = new ViewerAnalysisRow(this.Id, "The subtitles of the track.");
                return analysis;
            }
            var analyst = CreateAnalystContext(context, snapshot);
            var nbPasses = analyst.Passes.Count;
            var trackItems = snapshot.TrackItems ?? new List<TimedItemWithMetadata>();

            analysis.Filters.Add(new ViewerAnalysisFilter("moan", "probable moans", ViewerAnalysisItem.ColorError, "The subtitles that are only one syllable repeated (ex. 'おおおお'): a pattern of TranscriptionToIgnorePatterns is missing?"));
            analysis.Filters.Add(new ViewerAnalysisFilter("some-passes", "heard by some passes", ViewerAnalysisItem.ColorWarn, "The subtitles that only some of the main passes heard."));
            analysis.Filters.Add(new ViewerAnalysisFilter("retries-only", "retries only", ViewerAnalysisItem.ColorInfo, "The subtitles that no main pass heard (only the boundary / gap retries)."));

            var main = new ViewerAnalysisRow($"{this.Id} (track)", "The subtitles of the track, colored by what heard them.");
            int nbAll = 0, nbSome = 0, nbRetriesOnly = 0, nbMoans = 0;
            foreach (var item in trackItems.OrderBy(i => i.StartTime))
            {
                var text = item.Metadata.Get(this.MetadataProduced);
                var result = new ViewerAnalysisItem(item.StartTime, item.EndTime, text);
                main.Items.Add(result);
                if (item.StartTime < snapshot.SearchStart)
                {
                    result.Color = ViewerAnalysisItem.ColorMuted;
                    result.Note = "made by the previous type of the step (TranscriberAudioFullAI): not analyzed";
                    continue;
                }

                var heardBy = analyst.Passes.Where(p => p.Built.Merged.Any(i => IsSameLine(i.StartTime, i.EndTime, item.StartTime, item.EndTime))).Select(p => p.Pass).ToList();
                var phrases = analyst.Final.Accepted.Where(a => a.Item.StartTime < item.EndTime && a.Item.EndTime > item.StartTime).ToList();
                result.Info["Passes"] = heardBy.Count == 0 ? "none" : string.Join(", ", heardBy);
                result.Info["From"] = string.Join(" + ", phrases.Select(a => Describe(analyst, a)).Distinct().Take(3));

                var moan = GetRepeatedSyllable(text);
                if (moan != null)
                {
                    nbMoans++;
                    result.Color = ViewerAnalysisItem.ColorError;
                    result.Note = $"only '{moan.Value.Character}' repeated ({moan.Value.Count} times): probably a moan, not left out by TranscriptionToIgnorePatterns";
                    result.Tags.Add("moan");
                }
                else if (nbPasses >= 2 && heardBy.Count == 0)
                {
                    nbRetriesOnly++;
                    result.Color = ViewerAnalysisItem.ColorInfo;
                    result.Note = "heard only by the retries (no main pass heard it)";
                    result.Tags.Add("retries-only");
                }
                else if (nbPasses >= 2 && heardBy.Count < nbPasses)
                {
                    nbSome++;
                    result.Color = ViewerAnalysisItem.ColorWarn;
                    result.Note = $"heard by {heardBy.Count} of the {nbPasses} main passes";
                    result.Tags.Add("some-passes");
                }
                else
                {
                    nbAll++;
                    result.Color = ViewerAnalysisItem.ColorOk;
                }
            }
            analysis.Main = main;

            // (the subtitles of a request: in yellow, what is not in the track)
            AddRequestRows(analysis, analyst, item => trackItems.Any(t => IsSameLine(t.StartTime, t.EndTime, item.StartTime, item.EndTime))
                ? ((string, string)?)null
                : (ViewerAnalysisItem.ColorWarn, "not in the track"));

            // (ImproveTimingsOf: the transcription whose timings are improved, with its own timings)
            var aiStep = FindImproveTimingsStepForAnalysis(context.Config);
            if (aiStep != null && context.WIP != null)
            {
                List<TimedItemWithMetadata> aiItems = null;
                context.WIP.ExecuteLocked(() => aiItems = context.WIP.Tracks?.FirstOrDefault(t => t.Id == aiStep.Id && t.IsFinished)?.Items.ToList());
                if (aiItems != null)
                {
                    var aiMetadata = aiStep is TranscriberAudioFullAI aiTranscriber ? aiTranscriber.MetadataProduced : this.MetadataProduced;
                    var aiRow = new ViewerAnalysisRow($"{aiStep.Id} (AI alone)", $"The subtitles of '{aiStep.Id}' with its own timings (the track: the same ones, with the timings of the words).");
                    foreach (var item in aiItems.Where(i => i.EndTime > snapshot.SearchStart).OrderBy(i => i.StartTime))
                        aiRow.Items.Add(new ViewerAnalysisItem(item.StartTime, item.EndTime, item.Metadata.Get(aiMetadata) ?? string.Empty));
                    analysis.Rows.Add(aiRow);
                }
            }

            // (the subtitles snapped by the preparer, when it ran: the last row above the waveform)
            var preparer = FindPreparer(context.Config);
            if (preparer != null && context.WIP != null)
            {
                List<TimedItemWithMetadata> snapped = null;
                context.WIP.ExecuteLocked(() => snapped = context.WIP.Tracks?.FirstOrDefault(t => t.Id == preparer.Id)?.Items.ToList());
                if (snapped != null && snapped.Count > 0)
                    analysis.Rows.Add(BuildSnappedRow(context, preparer, snapped, null));
            }

            // (the numbers, in short; the counts of the filters are on their buttons)
            analysis.Metrics.Add(("track", $"{main.Items.Count} ({nbAll} by all passes)", $"The subtitles of the track; {nbAll} heard by all the {nbPasses} main passes."));
            foreach (var (pass, _, built) in analyst.Passes)
                analysis.Metrics.Add(($"pass {pass}", built.Merged.Count.ToString(CultureInfo.InvariantCulture), $"The subtitles of the main pass {pass} alone."));
            foreach (var (kind, name, selection, _) in analyst.Retries)
                analysis.Metrics.Add((name, $"{analyst.Final.Accepted.Count(a => a.Kind == kind)} kept", $"The {name}: {selection.Count} request(s), {analyst.Final.Accepted.Count(a => a.Kind == kind)} of their phrases kept in the track."));
            analysis.Metrics.Add(("left out", (analyst.Final.Candidates.Count - analyst.Final.Accepted.Count - analyst.Final.OtherSpeakers.Count).ToString(CultureInfo.InvariantCulture), "The phrases of a request left out (another request heard the same place better)."));
            if (analyst.Final.OtherSpeakers.Count > 0)
                analysis.Metrics.Add(("other persons", analyst.Final.OtherSpeakers.Count.ToString(CultureInfo.InvariantCulture), "Cross-talk (CrossTalkMaxDuration): the phrases of another request kept as another person talking at the same time."));
            AddCommonSummary(analysis, snapshot);

            // (the numbers, as numbers: the files of OutputAnalysis)
            analysis.Steps.Add(this);
            analysis.Numbers["track.count"] = main.Items.Count;
            analysis.Numbers["track.heardByAllPasses"] = nbAll;
            analysis.Numbers["track.heardBySomePasses"] = nbSome;
            analysis.Numbers["track.heardOnlyByRetries"] = nbRetriesOnly;
            analysis.Numbers["track.probableMoans"] = nbMoans;
            foreach (var (pass, selection, built) in analyst.Passes)
            {
                analysis.Numbers[$"pass{pass}.requests"] = selection.Count;
                analysis.Numbers[$"pass{pass}.subtitles"] = built.Merged.Count;
            }
            foreach (var (kind, name, selection, _) in analyst.Retries)
            {
                analysis.Numbers[$"{kind.ToString().ToLowerInvariant()}Retries.requests"] = selection.Count;
                analysis.Numbers[$"{kind.ToString().ToLowerInvariant()}Retries.phrasesKept"] = analyst.Final.Accepted.Count(a => a.Kind == kind);
            }
            analysis.Numbers["phrases.leftOut"] = analyst.Final.Candidates.Count - analyst.Final.Accepted.Count - analyst.Final.OtherSpeakers.Count;
            analysis.Numbers["phrases.otherSpeakers"] = analyst.Final.OtherSpeakers.Count;
            analysis.Numbers["track.multiple"] = main.Items.Count(i => (i.Text ?? string.Empty).StartsWith("- "));
            AddConventions(analysis);

            analysis.Legend.Add((ViewerAnalysisItem.ColorOk, "heard by all the main passes / a word kept"));
            analysis.Legend.Add((ViewerAnalysisItem.ColorWarn, "heard by only some main passes / not in the track"));
            analysis.Legend.Add((ViewerAnalysisItem.ColorInfo, "only from the retries"));
            analysis.Legend.Add((ViewerAnalysisItem.ColorError, "probable moan / a word not used"));
            analysis.Legend.Add((ViewerAnalysisItem.ColorMuted, "a word left out (another request heard it better)"));
            return analysis;
        }

        /// <summary>What the numbers and the values of the analysis mean (written in the files of OutputAnalysis).</summary>
        private static void AddConventions(ViewerAnalysis analysis)
        {
            analysis.Conventions["times"] = "ms, in the time of the whole scene (all its parts, one after the other)";
            analysis.Conventions["delta"] = "what you changed to an edge of the step's subtitle: + = longer at that edge (a start earlier, an end later), - = shorter, in ms (startDelta / endDelta: the track; snapStartDelta / snapEndDelta: the snapped one)";
            analysis.Conventions["sameLine"] = $"two subtitles are the same line when they overlap by at least {AnalystMinOverlap.TotalMilliseconds:0} ms, or by half of the shorter one";
            analysis.Conventions["tolerance"] = $"a start / end farther than {AnalystTimingTolerance.TotalMilliseconds:0} ms: 'timing off' (yellow)";
            analysis.Conventions["distribution"] = "*.median: the median of the deltas; *.p90Abs: 90 % of the deltas are this close to 0 or closer; only the subtitles you validated";
        }

        /// <summary>A distribution of deltas, in the numbers: its count, its median, its p90 of the distance to 0 (none: nothing written).</summary>
        private static void AddDistribution(ViewerAnalysis analysis, string key, List<double> values)
        {
            if (values.Count == 0)
                return;
            var sorted = values.OrderBy(v => v).ToList();
            var distances = values.Select(Math.Abs).OrderBy(v => v).ToList();
            analysis.Numbers[key + ".count"] = values.Count;
            analysis.Numbers[key + ".median"] = sorted[sorted.Count / 2];
            analysis.Numbers[key + ".p90Abs"] = distances[Math.Min(distances.Count - 1, (int)Math.Ceiling(distances.Count * 0.9) - 1)];
        }

        private void AddCommonSummary(ViewerAnalysis analysis, ViewerSnapshot snapshot)
        {
            if (this.TranscriptionToIgnorePatterns == null || this.TranscriptionToIgnorePatterns.Length == 0)
                analysis.Summary.Add("TranscriptionToIgnorePatterns is empty for this step: the moans are not left out.");
            if (snapshot.All.Any(x => x.Info.IsGuessed))
                analysis.Summary.Add("Some requests were made before the type of each request was saved: their pass is found from their times (a Retry with CanBeUpdated saves it, without any request).");
        }

        // ---- 'Transcription vs review' ----

        private ViewerAnalysis AnalyzeVersusReview(SubtitleGeneratorContext context, TransformReview review)
        {
            var analysis = new ViewerAnalysis();
            var snapshot = TakeViewerSnapshot(context);

            // The subtitles of the review (its job state; a review done the old way: its file), and the ones snapped by the preparer that uses
            // this transcription (what the review started from)
            var wip = context.WIP;
            var preparer = FindPreparer(context.Config);
            List<(TimeSpan Start, TimeSpan End, string[] Lines, bool Finalized)> reviewed = null;
            List<TimedItemWithMetadata> snapped = null;
            var hasReviewState = false;
            // (the other transcriptions, to compare with: the one whose timings are improved (ImproveTimingsOf), the final text)
            var aiStep = FindImproveTimingsStepForAnalysis(context.Config);
            var finalCandidates = FindFinalTranscriptionCandidates(context.Config, review);
            List<TimedItemWithMetadata> aiItems = null;
            TransformAI finalStep = null;
            List<TimedItemWithMetadata> finalItems = null;
            wip?.ExecuteLocked(() =>
            {
                if (aiStep != null)
                    aiItems = wip.Tracks?.FirstOrDefault(t => t.Id == aiStep.Id && t.IsFinished)?.Items.ToList();
                foreach (var candidate in finalCandidates)
                {
                    var items = wip.Tracks?.FirstOrDefault(t => t.Id == candidate.Id)?.Items;
                    if (items != null && items.Any(i => i.Metadata.Get(this.MetadataProduced) != null))
                    {
                        finalStep = candidate;
                        finalItems = items.ToList();
                        break;
                    }
                }
                // (only a review done: before that, its subtitles are only the proposal of the preparer, not the truth)
                var jobState = review.GetJobState(wip);
                hasReviewState = jobState != null;
                if (jobState?.Items != null && jobState.IsDone)
                    reviewed = jobState.Items.Select(i => (i.StartTime, i.EndTime, i.Lines ?? Array.Empty<string>(), i.Finalized)).ToList();
                if (preparer != null)
                    snapped = wip.Tracks?.FirstOrDefault(t => t.Id == preparer.Id)?.Items.ToList();
            });
            // (a review done the old way: its file, edited by hand; not when a review is going on: the file is the one of before)
            if (reviewed == null && !hasReviewState && wip != null)
            {
                var file = wip.LoadVirtualSubtitleFile(review.FileSuffix);
                reviewed = file?.Subtitles.Select(s => (s.StartTime, s.EndTime, s.Lines.ToArray(), false)).ToList();
            }

            analysis.Main = new ViewerAnalysisRow($"{review.Id} (review)", "The subtitles of the review: what you kept (the truth).");
            if (snapshot == null)
            {
                analysis.Summary.Add("Nothing to analyze: no answer of the model in the job state yet.");
                return analysis;
            }
            if (reviewed == null)
            {
                // (no review done yet: the track alone, without what needs the review)
                var trackOnly = AnalyzeTranscription(context);
                trackOnly.Summary.Add($"The review '{review.Id}' is not done yet: the track alone, without the comparison with your review.");
                return trackOnly;
            }
            var analyst = CreateAnalystContext(context, snapshot);
            var trackItems = snapshot.TrackItems ?? new List<TimedItemWithMetadata>();
            // (the title cards ({GrabOnScreenText}, added by the preparer): not something the transcription can hear)
            static bool IsTitleCard(IEnumerable<string> values) => values.Any(v => v != null && v.IndexOf(TitleCardMarker, StringComparison.OrdinalIgnoreCase) >= 0);
            var nbTitleCards = reviewed.Count(r => IsTitleCard(r.Lines));
            reviewed = reviewed.Where(r => r.End > snapshot.SearchStart && !IsTitleCard(r.Lines)).OrderBy(r => r.Start).ToList();
            snapped = snapped?.Where(s => !IsTitleCard(s.Metadata.Values)).ToList();

            analysis.Filters.Add(new ViewerAnalysisFilter("missed", "missed", ViewerAnalysisItem.ColorError, "Kept by you, not in the track: no request heard it."));
            analysis.Filters.Add(new ViewerAnalysisFilter("missed-heard", "missed but heard", ViewerAnalysisItem.ColorError, "Kept by you, not in the track, but a request heard it (its phrase was left out)."));
            var tolerance = AnalystTimingTolerance.TotalMilliseconds;
            analysis.Filters.Add(new ViewerAnalysisFilter("timing", "timing off", ViewerAnalysisItem.ColorWarn, "In the track, but its start or its end is farther from yours than these limits (ms).",
                new ViewerAnalysisLimit("startDelta", "start", tolerance),
                new ViewerAnalysisLimit("endDelta", "end", tolerance)));
            analysis.Filters.Add(new ViewerAnalysisFilter("several", "several in the track", ViewerAnalysisItem.ColorInfo, "Several subtitles of the track for one of yours (merged by you)."));
            if (snapped != null)
            {
                analysis.Filters.Add(new ViewerAnalysisFilter("snap-off", "snap off", ViewerAnalysisItem.ColorWarn, $"The timing snapped by '{preparer.Id}' (what the review started from): its start or its end is farther from yours than these limits (ms): you moved it.",
                    new ViewerAnalysisLimit("snapStartDelta", "start", tolerance),
                    new ViewerAnalysisLimit("snapEndDelta", "end", tolerance)));
                analysis.Filters.Add(new ViewerAnalysisFilter("snap-worse", "snap made it worse", ViewerAnalysisItem.ColorWarn, "The snapped start or end is farther from yours than the one of the track (by more than 100 ms)."));
            }
            analysis.Filters.Add(new ViewerAnalysisFilter("validated", "validated", ViewerAnalysisItem.ColorOk, "The ones whose timing you finalized in the review (the most reliable truth)."));

            int nbFound = 0, nbTiming = 0, nbMissed = 0, nbMissedHeard = 0, nbValidated = 0;
            var startDeltas = new List<double>();
            var endDeltas = new List<double>();
            var snapStartDeltas = new List<double>();
            var snapEndDeltas = new List<double>();
            int nbSnapOff = 0, nbSnapWorse = 0;
            var matchedTrack = new HashSet<TimedItemWithMetadata>();
            foreach (var (start, end, lines, finalized) in reviewed)
            {
                var result = new ViewerAnalysisItem(start, end, string.Join("\n", lines));
                analysis.Main.Items.Add(result);
                if (finalized)
                {
                    nbValidated++;
                    result.Tags.Add("validated");
                    result.Info["Validated"] = "yes";
                }

                // (the timing snapped by the preparer: what the review started from)
                TimeSpan? snapStartDelta = null, snapEndDelta = null;
                var snaps = snapped?.Where(s => IsSameLine(s.StartTime, s.EndTime, start, end)).ToList();
                if (snaps != null && snaps.Count > 0)
                {
                    var snapStart = snaps.Min(s => s.StartTime);
                    var snapEnd = snaps.Max(s => s.EndTime);
                    snapStartDelta = snapStart - start;
                    // (what you changed: + = you made it longer at that edge (a start earlier, an end later), - = shorter)
                    snapEndDelta = end - snapEnd;
                    result.Info["Snapped"] = $"{snapStart:hh\\:mm\\:ss\\.fff}-{snapEnd:hh\\:mm\\:ss\\.fff}";
                    result.Info["SnapStartΔ"] = Ms(snapStartDelta.Value);
                    result.Info["SnapEndΔ"] = Ms(snapEndDelta.Value);
                    result.Values["snapStartDelta"] = snapStartDelta.Value.TotalMilliseconds;
                    result.Values["snapEndDelta"] = snapEndDelta.Value.TotalMilliseconds;
                    if (snapStartDelta.Value.Duration() > AnalystTimingTolerance || snapEndDelta.Value.Duration() > AnalystTimingTolerance)
                        nbSnapOff++;
                    if (finalized)
                    {
                        snapStartDeltas.Add(snapStartDelta.Value.TotalMilliseconds);
                        snapEndDeltas.Add(snapEndDelta.Value.TotalMilliseconds);
                    }
                }

                var matches = trackItems.Where(t => IsSameLine(t.StartTime, t.EndTime, start, end)).ToList();
                if (matches.Count == 0)
                {
                    nbMissed++;
                    var heard = analyst.Final.Candidates
                        .Where(c => IsSameLine(c.Item.StartTime, c.Item.EndTime, start, end))
                        .OrderByDescending(c => OverlapOf(c.Item.StartTime, c.Item.EndTime, start, end))
                        .FirstOrDefault();
                    result.Color = ViewerAnalysisItem.ColorError;
                    result.Summary = heard != null ? "missed (heard)" : "missed";
                    if (heard != null)
                    {
                        nbMissedHeard++;
                        result.Tags.Add("missed-heard");
                        result.Note = $"not in the track, but the {Describe(analyst, heard)} heard it: " +
                            (analyst.Accepted.Contains(heard) ? "its phrase was kept, the subtitle was left out (TranscriptionToIgnorePatterns?)" : "left out, " + ReasonLeftOut(analyst.Final, heard, snapshot.All));
                    }
                    else
                    {
                        result.Tags.Add("missed");
                        result.Note = "not in the track: no request heard it";
                    }
                    continue;
                }

                nbFound++;
                matches.ForEach(m => matchedTrack.Add(m));
                var trackStart = matches.Min(m => m.StartTime);
                var trackEnd = matches.Max(m => m.EndTime);
                var startDelta = trackStart - start;
                // (what you changed: + = you made it longer at that edge (a start earlier, an end later), - = shorter)
                var endDelta = end - trackEnd;
                result.Info["Track"] = $"{trackStart:hh\\:mm\\:ss\\.fff}-{trackEnd:hh\\:mm\\:ss\\.fff}";
                result.Info["StartΔ"] = Ms(startDelta);
                result.Info["EndΔ"] = Ms(endDelta);
                result.Values["startDelta"] = startDelta.TotalMilliseconds;
                result.Values["endDelta"] = endDelta.TotalMilliseconds;
                // (in the list: only the offsets of the start / end, of the track then of the snapped one, in ms)
                static string Short(TimeSpan delta) => $"{(long)delta.TotalMilliseconds:+0;-0;0}";
                result.Summary = $"track {Short(startDelta)} / {Short(endDelta)}" +
                    (snapStartDelta != null ? $" · snap {Short(snapStartDelta.Value)} / {Short(snapEndDelta.Value)}" : string.Empty);
                result.Info["Passes"] = string.Join(", ", analyst.Passes.Where(p => p.Built.Merged.Any(i => IsSameLine(i.StartTime, i.EndTime, start, end))).Select(p => p.Pass).DefaultIfEmpty(0).Select(p => p == 0 ? "none" : p.ToString(CultureInfo.InvariantCulture)));
                if (finalized)
                {
                    startDeltas.Add(startDelta.TotalMilliseconds);
                    endDeltas.Add(endDelta.TotalMilliseconds);
                }
                if (matches.Count > 1)
                    result.Tags.Add("several");
                var snapWorseBy = TimeSpan.FromMilliseconds(100);
                if (snapStartDelta != null
                    && (snapStartDelta.Value.Duration() > startDelta.Duration() + snapWorseBy || snapEndDelta.Value.Duration() > endDelta.Duration() + snapWorseBy))
                {
                    nbSnapWorse++;
                    result.Tags.Add("snap-worse");
                }
                if (startDelta.Duration() > AnalystTimingTolerance || endDelta.Duration() > AnalystTimingTolerance)
                {
                    nbTiming++;
                    result.Color = ViewerAnalysisItem.ColorWarn;
                    result.Note = $"you changed the track: start {Ms(startDelta)}, end {Ms(endDelta)} (+ = longer)" + (matches.Count > 1 ? $" ({matches.Count} subtitles of the track)" : string.Empty);
                }
                else
                {
                    result.Color = ViewerAnalysisItem.ColorOk;
                    if (matches.Count > 1)
                        result.Note = $"{matches.Count} subtitles of the track";
                }
            }

            // The track: in red, what you deleted
            var trackRow = new ViewerAnalysisRow($"{this.Id} (track)", "The subtitles of the track: green = kept by you, red = not in the review (deleted, or not worth it).");
            var nbDeleted = 0;
            foreach (var item in trackItems.Where(t => t.StartTime >= snapshot.SearchStart).OrderBy(t => t.StartTime))
            {
                var result = new ViewerAnalysisItem(item.StartTime, item.EndTime, item.Metadata.Get(this.MetadataProduced));
                if (matchedTrack.Contains(item) || reviewed.Any(r => IsSameLine(r.Start, r.End, item.StartTime, item.EndTime)))
                {
                    result.Color = ViewerAnalysisItem.ColorOk;
                }
                else
                {
                    nbDeleted++;
                    result.Color = ViewerAnalysisItem.ColorError;
                    result.Note = GetRepeatedSyllable(result.Text) != null ? "not in the review (a probable moan)" : "not in the review (deleted, or not worth it)";
                }
                trackRow.Items.Add(result);
            }

            // (the rows, above the waveform, in the order of the work: each pass / retry (the subtitles of a request: green = you kept it,
            //  grey = not in the review), the track, the snapped subtitles; then the waveform, with the review)
            AddRequestRows(analysis, analyst, item => reviewed.Any(r => IsSameLine(r.Start, r.End, item.StartTime, item.EndTime))
                ? (ViewerAnalysisItem.ColorOk, "kept by you")
                : (ViewerAnalysisItem.ColorMuted, "not in the review"));

            // (the final text of each line of the review, to compare the texts of the transcriptions with)
            var finalTexts = reviewed.Select(r => finalItems?
                .Where(f => IsSameLine(f.StartTime, f.EndTime, r.Start, r.End))
                .OrderByDescending(f => OverlapOf(f.StartTime, f.EndTime, r.Start, r.End))
                .Select(f => f.Metadata.Get(this.MetadataProduced))
                .FirstOrDefault(t => t != null)).ToList();
            static List<(TimeSpan Start, TimeSpan End, string Text)> Texts(IEnumerable<TimedItemWithMetadata> items, string metadata, TimeSpan from)
                => items.Where(i => i.EndTime > from).OrderBy(i => i.StartTime).Select(i => (i.StartTime, i.EndTime, i.Metadata.Get(metadata) ?? string.Empty)).ToList();
            var comparison = new ReviewComparison(analysis, reviewed, finalTexts);
            if (aiItems != null)
            {
                // (the track is the AI transcription with the timings of the words: each one alone, then both (the track))
                var aiMetadata = aiStep is TranscriberAudioFullAI aiTranscriber ? aiTranscriber.MetadataProduced : this.MetadataProduced;
                analysis.Rows.Add(comparison.Compare("google", "Google alone", $"The subtitles built from the words of '{this.Id}' alone (what the track would be without ImproveTimingsOf)",
                    Texts(analyst.Final.Items, this.MetadataProduced, snapshot.SearchStart)));
                analysis.Rows.Add(comparison.Compare("ai", $"{aiStep.Id} (AI alone)", $"The subtitles of '{aiStep.Id}' with its own timings",
                    Texts(aiItems, aiMetadata, snapshot.SearchStart)));
                comparison.Compare("combined", "AI + Google", $"The track: the subtitles of '{aiStep.Id}' with the timings of the words of '{this.Id}'",
                    Texts(trackItems, this.MetadataProduced, snapshot.SearchStart), annotateMain: false);
                analysis.Summary.Add($"The track is the transcription '{aiStep.Id}' with the timings of the words (ImproveTimingsOf): compared with the review, " +
                    "Google alone, the AI alone, and both (the track).");
            }
            else if (finalItems != null)
            {
                comparison.Compare("google", "Google", $"The track '{this.Id}'", Texts(trackItems, this.MetadataProduced, snapshot.SearchStart), annotateMain: false);
            }
            analysis.Rows.Add(trackRow);

            if (snapped != null)
                analysis.Rows.Add(BuildSnappedRow(context, preparer, snapped, reviewed));

            // (the final text of each line: the transcription the translation used)
            if (finalItems != null)
            {
                analysis.Rows.Add(comparison.FinalRow(finalStep.Id, Texts(finalItems, this.MetadataProduced, snapshot.SearchStart)));
                analysis.Steps.Add(finalStep);
            }
            if (aiStep != null)
                analysis.Steps.Add(aiStep);

            static string Median(List<double> values)
            {
                if (values.Count == 0)
                    return "-";
                var sorted = values.OrderBy(v => v).ToList();
                return $"{sorted[sorted.Count / 2]:+0;-0;0} ms";
            }
            // (the numbers, in short; the counts of the filters are on their buttons)
            analysis.Metrics.Add(("review", $"{reviewed.Count} ({nbValidated} validated)", $"Your subtitles (the title cards ignored: {nbTitleCards}). Validated: their timing finalized by you."));
            analysis.Metrics.Add(("deleted", $"{nbDeleted} / {trackRow.Items.Count}", "The subtitles of the track that are not in your review (deleted by you, or not worth it)."));
            analysis.Metrics.Add(("track Δ", $"{Median(startDeltas)} / {Median(endDeltas)}", "The validated ones: the median of what you changed to the start / the end of the track (+ = you made it longer at that edge, - = shorter)."));
            if (snapped != null)
                analysis.Metrics.Add(("snapped Δ", $"{Median(snapStartDeltas)} / {Median(snapEndDeltas)}", $"The validated ones: the median of what you changed to the start / the end snapped by '{preparer.Id}' (+ = you made it longer at that edge, - = shorter)."));
            else
                analysis.Summary.Add($"No preparer uses '{this.Id}' (TimingsSource): no snapped timings to compare.");
            foreach (var (pass, _, built) in analyst.Passes)
            {
                var heard = reviewed.Count(r => built.Merged.Any(i => IsSameLine(i.StartTime, i.EndTime, r.Start, r.End)));
                var notKept = built.Merged.Count(i => !reviewed.Any(r => IsSameLine(r.Start, r.End, i.StartTime, i.EndTime)));
                analysis.Metrics.Add(($"pass {pass}", $"{heard} / {reviewed.Count} (+{notKept})", $"Pass {pass} alone heard {heard} of your {reviewed.Count} subtitles; {notKept} of its subtitles are not in your review."));
                analysis.Numbers[$"pass{pass}.heard"] = heard;
                analysis.Numbers[$"pass{pass}.notInReview"] = notKept;
            }
            AddCommonSummary(analysis, snapshot);

            // (the numbers, as numbers: the files of OutputAnalysis; from the same lists as the metrics)
            analysis.Steps.Add(this);
            if (preparer != null)
                analysis.Steps.Add(preparer);
            analysis.Steps.Add(review);
            analysis.Numbers["review.count"] = reviewed.Count;
            analysis.Numbers["review.validated"] = nbValidated;
            analysis.Numbers["review.titleCardsIgnored"] = nbTitleCards;
            analysis.Numbers["review.found"] = nbFound;
            analysis.Numbers["review.timingOff"] = nbTiming;
            analysis.Numbers["review.missed"] = nbMissed;
            analysis.Numbers["review.missedButHeard"] = nbMissedHeard;
            analysis.Numbers["track.count"] = trackRow.Items.Count;
            analysis.Numbers["track.notInReview"] = nbDeleted;
            AddDistribution(analysis, "track.startDelta", startDeltas);
            AddDistribution(analysis, "track.endDelta", endDeltas);
            if (snapped != null)
            {
                analysis.Numbers["snapped.off"] = nbSnapOff;
                analysis.Numbers["snapped.worseThanTrack"] = nbSnapWorse;
                AddDistribution(analysis, "snapped.startDelta", snapStartDeltas);
                AddDistribution(analysis, "snapped.endDelta", snapEndDeltas);
            }
            AddConventions(analysis);

            analysis.Legend.Add((ViewerAnalysisItem.ColorOk, "found / kept by you / a word kept"));
            analysis.Legend.Add((ViewerAnalysisItem.ColorWarn, "timing off"));
            analysis.Legend.Add((ViewerAnalysisItem.ColorError, "missed / deleted by you / a word not used"));
            analysis.Legend.Add((ViewerAnalysisItem.ColorMuted, "not in the review / a word left out"));
            return analysis;
        }

        /// <summary>
        /// Other subtitles compared with the review (the truth), ex. the AI transcription alone, Google alone: for each line of the review, the
        /// same line there or not, how far its start / end are, how close its text is to the final text of the line; a row, the metrics, the
        /// numbers (under its key), the filter of the lines it missed.
        /// </summary>
        private sealed class ReviewComparison
        {
            private readonly ViewerAnalysis r_analysis;
            private readonly List<(TimeSpan Start, TimeSpan End, string[] Lines, bool Finalized)> r_reviewed;
            private readonly List<string> r_finalTexts;

            /// <param name="reviewed">In the order of the subtitles of analysis.Main (one each).</param>
            /// <param name="finalTexts">The final text of each line of the review (null: none).</param>
            public ReviewComparison(ViewerAnalysis analysis, List<(TimeSpan Start, TimeSpan End, string[] Lines, bool Finalized)> reviewed, List<string> finalTexts)
            {
                r_analysis = analysis;
                r_reviewed = reviewed;
                r_finalTexts = finalTexts;
            }

            private static string MedianMs(List<double> values)
                => values.Count == 0 ? "-" : $"{values.OrderBy(v => v).ElementAt(values.Count / 2):+0;-0;0} ms";

            /// <param name="annotateMain">Its match written in the subtitles of the review (Info, the filter of what it missed); false: only the numbers.</param>
            public ViewerAnalysisRow Compare(string key, string label, string description, List<(TimeSpan Start, TimeSpan End, string Text)> items, bool annotateMain = true)
            {
                var row = new ViewerAnalysisRow(label, description + ": green = kept by you, its timing close to yours; yellow = you changed its timing; red = not in the review.");
                var matched = new HashSet<int>();
                int found = 0, missed = 0;
                var startDeltas = new List<double>();
                var endDeltas = new List<double>();
                var textRatios = new List<double>();
                for (var r = 0; r < r_reviewed.Count; r++)
                {
                    var (start, end, _, finalized) = r_reviewed[r];
                    var main = annotateMain ? r_analysis.Main.Items[r] : null;
                    var matches = Enumerable.Range(0, items.Count).Where(i => IsSameLine(items[i].Start, items[i].End, start, end)).ToList();
                    if (matches.Count == 0)
                    {
                        missed++;
                        if (main != null)
                        {
                            main.Tags.Add(key + "-missed");
                            main.Info[label] = "missed";
                        }
                        continue;
                    }
                    found++;
                    matches.ForEach(i => matched.Add(i));
                    var matchStart = matches.Min(i => items[i].Start);
                    var matchEnd = matches.Max(i => items[i].End);
                    // (what you changed: + = longer at that edge, like the track)
                    var startDelta = matchStart - start;
                    var endDelta = end - matchEnd;
                    if (finalized)
                    {
                        startDeltas.Add(startDelta.TotalMilliseconds);
                        endDeltas.Add(endDelta.TotalMilliseconds);
                    }
                    var textInfo = string.Empty;
                    if (r_finalTexts[r] != null)
                    {
                        var ratio = Refiner.TextSimilarity.Ratio(string.Join(" ", matches.Select(i => items[i].Text)), r_finalTexts[r]);
                        textRatios.Add(ratio);
                        textInfo = string.Format(CultureInfo.InvariantCulture, ", text {0:0.00} of the final", ratio);
                    }
                    if (main != null)
                        main.Info[label] = $"{matchStart:hh\\:mm\\:ss\\.fff}-{matchEnd:hh\\:mm\\:ss\\.fff} (start {Ms(startDelta)}, end {Ms(endDelta)}{textInfo})";
                }

                for (var i = 0; i < items.Count; i++)
                {
                    var (start, end, text) = items[i];
                    var result = new ViewerAnalysisItem(start, end, text);
                    var mine = r_reviewed.Where(rv => IsSameLine(rv.Start, rv.End, start, end)).ToList();
                    if (mine.Count == 0)
                    {
                        result.Color = ViewerAnalysisItem.ColorError;
                        result.Note = "not in the review";
                    }
                    else
                    {
                        var startDelta = start - mine.Min(m => m.Start);
                        var endDelta = mine.Max(m => m.End) - end;
                        var isOff = startDelta.Duration() > AnalystTimingTolerance || endDelta.Duration() > AnalystTimingTolerance;
                        result.Color = isOff ? ViewerAnalysisItem.ColorWarn : ViewerAnalysisItem.ColorOk;
                        result.Note = isOff ? $"you changed it: start {Ms(startDelta)}, end {Ms(endDelta)} (+ = longer)" : null;
                        result.Info["StartΔ"] = Ms(startDelta);
                        result.Info["EndΔ"] = Ms(endDelta);
                    }
                    row.Items.Add(result);
                }

                var notInReview = items.Count - matched.Count;
                var textMedian = textRatios.Count == 0 ? (double?)null : textRatios.OrderBy(v => v).ElementAt(textRatios.Count / 2);
                r_analysis.Metrics.Add((label,
                    $"{found} / {r_reviewed.Count} (+{notInReview}) · Δ {MedianMs(startDeltas)} / {MedianMs(endDeltas)}" +
                        (textMedian != null ? string.Format(CultureInfo.InvariantCulture, " · text {0:0.00}", textMedian) : string.Empty),
                    $"{description}: {found} of your {r_reviewed.Count} subtitles found ({missed} missed), {notInReview} of its {items.Count} subtitles not in your review; " +
                    "the validated ones: the median of what you changed to its start / end (+ = longer)" +
                    (textMedian != null ? "; its text vs the final text of the line (1 = the same, median)." : ".")));
                r_analysis.Numbers[key + ".count"] = items.Count;
                r_analysis.Numbers[key + ".found"] = found;
                r_analysis.Numbers[key + ".missed"] = missed;
                r_analysis.Numbers[key + ".notInReview"] = notInReview;
                AddDistribution(r_analysis, key + ".startDelta", startDeltas);
                AddDistribution(r_analysis, key + ".endDelta", endDeltas);
                if (textMedian != null)
                {
                    r_analysis.Numbers[key + ".textRatioToFinal.count"] = textRatios.Count;
                    r_analysis.Numbers[key + ".textRatioToFinal.median"] = textMedian.Value;
                    r_analysis.Numbers[key + ".textRatioToFinal.below80"] = textRatios.Count(v => v < 0.8);
                }
                if (annotateMain)
                    r_analysis.Filters.Add(new ViewerAnalysisFilter(key + "-missed", $"{label} missed", ViewerAnalysisItem.ColorError, $"Kept by you, not in {label}: {description}."));
                return row;
            }

            /// <summary>The final text of each line (ex. after 'analysis-and-translation-en'), compared with the text of your review.</summary>
            public ViewerAnalysisRow FinalRow(string stepId, List<(TimeSpan Start, TimeSpan End, string Text)> items)
            {
                var row = new ViewerAnalysisRow($"{stepId} (final text)", $"The text of each line after '{stepId}' (the AI listened to each line again): green = close to the text of your review, yellow = changed (less than 80 % alike).");
                var ratios = new List<double>();
                foreach (var (start, end, text) in items)
                {
                    var result = new ViewerAnalysisItem(start, end, text);
                    var mine = r_reviewed.Where(rv => IsSameLine(rv.Start, rv.End, start, end)).OrderByDescending(rv => OverlapOf(rv.Start, rv.End, start, end)).ToList();
                    if (mine.Count > 0)
                    {
                        var reviewText = string.Join(" ", mine[0].Lines);
                        var ratio = Refiner.TextSimilarity.Ratio(text, reviewText);
                        ratios.Add(ratio);
                        result.Info["Review"] = reviewText;
                        result.Info["Alike"] = ratio.ToString("0.00", CultureInfo.InvariantCulture);
                        result.Color = ratio >= 0.8 ? ViewerAnalysisItem.ColorOk : ViewerAnalysisItem.ColorWarn;
                        if (ratio < 0.8)
                            result.Note = "the text changed from the one of your review";
                    }
                    row.Items.Add(result);
                }
                for (var r = 0; r < r_reviewed.Count; r++)
                    if (r_finalTexts[r] != null)
                        r_analysis.Main.Items[r].Info["Final"] = r_finalTexts[r];
                r_analysis.Numbers["final.count"] = items.Count;
                if (ratios.Count > 0)
                {
                    r_analysis.Numbers["final.textRatioToReview.median"] = ratios.OrderBy(v => v).ElementAt(ratios.Count / 2);
                    r_analysis.Numbers["final.textRatioToReview.below80"] = ratios.Count(v => v < 0.8);
                }
                r_analysis.Conventions["textRatio"] = "how alike two texts are, once normalized: 1 - edit distance / length of the longest (TextSimilarity.Ratio). " +
                    "*.textRatioToFinal: the text of a transcription vs the final text of the line; the final text started from your review, itself from the track: biased toward the track.";
                return row;
            }
        }

        /// <summary>
        /// The subtitles snapped by the preparer (what the review starts from); with the review done (reviewed): green = where you left them,
        /// yellow = moved by you, red = deleted. Behind them, the terrain the preparer snapped on: the silences (grey), the places where speech
        /// starts / ends (the dots).
        /// </summary>
        private ViewerAnalysisRow BuildSnappedRow(
            SubtitleGeneratorContext context,
            TransformManualInputPreparer preparer,
            List<TimedItemWithMetadata> snapped,
            List<(TimeSpan Start, TimeSpan End, string[] Lines, bool Finalized)> reviewed)
        {
            {
                var snapRow = new ViewerAnalysisRow($"{preparer.Id} (snapped)", $"The subtitles snapped on the terrain of the audio by '{preparer.Id}' (what the review starts from)" +
                    (reviewed != null ? ": green = left there by you, yellow = moved by you, red = not in the review. " : ". ") +
                    "Behind them: the silences of the terrain (grey; a breath / a click is a silence too) and the places where a subtitle can be snapped (the dots: the starts / ends of the speech).");
                var terrain = GetTerrainOf(context, preparer);
                var speechStarts = terrain?.Segments.Where(s => s.IsSpeech).Select(s => s.StartTime).ToList() ?? new List<TimeSpan>();
                var speechEnds = terrain?.Segments.Where(s => s.IsSpeech).Select(s => s.EndTime).ToList() ?? new List<TimeSpan>();
                static string DescribeDistance(TimeSpan time, List<TimeSpan> places)
                {
                    // (sorted: the closest is next to where it would be inserted)
                    var index = places.BinarySearch(time);
                    if (index < 0)
                        index = ~index;
                    var closest = new[] { index - 1, index }
                        .Where(i => i >= 0 && i < places.Count)
                        .Select(i => places[i])
                        .OrderBy(p => (p - time).Duration())
                        .First();
                    return (closest - time).Duration() < TimeSpan.FromMilliseconds(2) ? "on it" : $"{Ms(time - closest)} from the closest";
                }
                if (terrain != null)
                {
                    foreach (var segment in terrain.Segments.Where(s => !s.IsSpeech))
                        snapRow.Zones.Add((segment.StartTime, segment.EndTime, ViewerAnalysisItem.ColorMuted));
                    // (the places a start / an end can be snapped to: the edges of the pieces of speech, also the cuts inside a continuous
                    //  sound (a valley), not only next to a silence: possible places, not real starts / ends)
                    foreach (var time in speechStarts.Concat(speechEnds).Distinct().OrderBy(t => t))
                        snapRow.Points.Add((time, null));
                }
                foreach (var item in snapped.OrderBy(s => s.StartTime))
                {
                    var result = new ViewerAnalysisItem(item.StartTime, item.EndTime, item.Metadata.Get(TimingMeta.VoiceTextValidated) ?? string.Empty);
                    // (its edges: on a place where speech starts / ends, or how far from the closest one)
                    if (speechStarts.Count > 0)
                    {
                        result.Info["StartOnTerrain"] = DescribeDistance(item.StartTime, speechStarts);
                        result.Info["EndOnTerrain"] = DescribeDistance(item.EndTime, speechEnds);
                    }
                    // (no review done: no color)
                    var mine = reviewed?.Where(r => IsSameLine(r.Start, r.End, item.StartTime, item.EndTime)).ToList();
                    if (mine == null)
                    {
                    }
                    else if (mine.Count == 0)
                    {
                        result.Color = ViewerAnalysisItem.ColorError;
                        result.Note = "not in the review";
                    }
                    else
                    {
                        var startDelta = item.StartTime - mine.Min(r => r.Start);
                        // (what you changed: + = longer at that edge)
                        var endDelta = mine.Max(r => r.End) - item.EndTime;
                        var isOff = startDelta.Duration() > AnalystTimingTolerance || endDelta.Duration() > AnalystTimingTolerance;
                        result.Color = isOff ? ViewerAnalysisItem.ColorWarn : ViewerAnalysisItem.ColorOk;
                        result.Note = isOff ? $"you changed it: start {Ms(startDelta)}, end {Ms(endDelta)} (+ = longer)" : null;
                        result.Info["StartΔ"] = Ms(startDelta);
                        result.Info["EndΔ"] = Ms(endDelta);
                    }
                    snapRow.Items.Add(result);
                }
                return snapRow;
            }
        }
    }
}
