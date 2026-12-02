using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xabe.FFmpeg;

namespace FunscriptToolbox.SubtitlesVerbs.Processors.Refiner
{
    public sealed record TitleCardSegment(TimeSpan StartTime, TimeSpan EndTime);

    [ConfigDoc("Looks for title cards (text on a black background) while the video is processed (see VideoProcessor): the cards found are its track, and the " +
        "preparer adds a subtitle for each (with {GrabOnScreenText}: its text is read later by the AI).")]
    public sealed class TitleCardDetectorOptions
    {
        [ConfigDoc("The ffmpeg filter that shrinks the image first (less to analyse), before FfmpegFilter: it depends on what decodes the video (see " +
            "'video-decoder-choice'), and it must give frames in the memory (ex. with a graphic card: shrunk there, then 'hwdownload'). null: not shrunk " +
            "(the video decoded in the memory only).",
            Advice = "Keep the exact levels of the pixels ('neighbor' / 'nearest') and a width of 2048: measured on IPVR-399 (8K), the same cards as the full image " +
                "(the same starts, the ends 50-100 ms earlier); 1024, or a shrink that averages the pixels ('area'), lost the thin text of a card.")]
        public string ShrinkFilter { get; init; }

        [ConfigDoc("How many frames per second are looked at. null: every frame of the video.")]
        public double? SampleFps { get; init; }
        [ConfigDoc("The ffmpeg filter that gives the zone of the image where the text of a card is (ex. a crop of the left eye of a VR video, around its middle).",
            Advice = "Adjust it to the place of the cards of a studio when they're not found (the zone must be mostly black, with the text in it).")]
        [JsonProperty(Required = Required.DisallowNull)]
        public string FfmpegFilter { get; init; } = "crop=iw*0.20:ih*0.06:iw*0.15:ih*0.47";

        [ConfigDoc("A pixel at or below this level (0 - 255) is black.")]
        public byte DarkLevel { get; init; } = 24;         // pixel <= this is "black"
        [ConfigDoc("A pixel at or above this level (0 - 255) is text.")]
        public byte BrightLevel { get; init; } = 140;      // pixel >= this is "text"
        [ConfigDoc("The share of the zone that must be black for a card (0 to 1).")]
        public double MinDarkRatio { get; init; } = 0.95;  // share of the zone that must be black
        [ConfigDoc("The minimum share of the zone that is text (0 to 1): below, it's an empty black screen.")]
        public double MinBrightRatio { get; init; } = 0.0005;
        [ConfigDoc("The maximum share of the zone that is text (0 to 1): above, it's not a card.")]
        public double MaxBrightRatio { get; init; } = 0.30; // zone is tight, text fills more of it
        [ConfigDoc("The share of the text pixels that must be new for a new card (0 to 1): below, it's the same card.")]
        public double ChangeRatio { get; init; } = 0.30;   // share of text pixels that are new = new card
        [ConfigDoc("A card shown for less than this is ignored.")]
        public TimeSpan MinDuration { get; init; } = TimeSpan.FromSeconds(1);

        [ConfigDoc("The fade in / out of a card is followed (through the brightness of the text) for at most this long on each side, to get the whole time the card is visible. Zero: the fades are not followed.")]
        public TimeSpan MaxFadeDuration { get; init; } = TimeSpan.FromSeconds(1.5);
    }

    public sealed class TitleCardDetector
    {
        /// How often (in video time) the progress is reported.
        private static readonly TimeSpan ProgressInterval = TimeSpan.FromMinutes(1);

        // Fades: the brightness of the text is averaged over this many frames to follow its trend.
        private const int FadeSmoothingFrames = 5;

        private readonly TitleCardDetectorOptions _o;
        private readonly string _videoFilter;

        /// <summary>The frames are read by AnalyzeFramesAsync, from the ffmpeg of VideoProcessor (see GetFramesFilter).</summary>
        public TitleCardDetector(TitleCardDetectorOptions options)
        {
            _o = options ?? throw new ArgumentNullException(nameof(options));
            _videoFilter = _o.FfmpegFilter; // fails now, not in the middle of the detection
        }

        /// <summary>
        /// The ffmpeg filter that gives the frames the detection analyses, from the decoded video: shrunk (ShrinkFilter: it depends on what
        /// decodes the video), the frames per second, the zone of the cards (FfmpegFilter), in grey. Its output: 'rawvideo', 'gray'.
        /// </summary>
        public string GetFramesFilter(double fps)
            => string.Create(CultureInfo.InvariantCulture,
                $"{(string.IsNullOrWhiteSpace(_o.ShrinkFilter) ? string.Empty : _o.ShrinkFilter + ",")}fps={fps},{_videoFilter},format=gray");

        /// <summary>The frames per second analysed for a video (SampleFps, otherwise the one of the video).</summary>
        public async Task<double> GetFpsAsync(string videoPath, CancellationToken ct = default)
        {
            var info = await FFmpeg.GetMediaInfo(videoPath, ct);
            var video = info.VideoStreams.FirstOrDefault()
                ?? throw new InvalidOperationException("No video stream found.");
            double fps = _o.SampleFps ?? video.Framerate;
            return fps <= 0 || double.IsNaN(fps) ? 25 : fps;
        }

        /// <summary>
        /// The size (in bytes, one byte per pixel) of a frame given by GetFramesFilter for this video, decoded with these ffmpeg options
        /// (before the input, ex. a graphic card; null: none).
        /// </summary>
        public async Task<int> GetFrameSizeAsync(string videoPath, double fps, string inputOptions, CancellationToken ct = default)
        {
            var (w, h) = await GetFilteredSizeAsync(videoPath, GetFramesFilter(fps), ct, inputOptions);
            return w * h;
        }

        /// <summary>
        /// Detects the title cards in frames read from a stream ('rawvideo', 'gray', frameSize bytes each, at fps frames per second, the
        /// first one at startAt): ex. the output of an ffmpeg that also makes another video of the same input (see VideoProcessor).
        /// Times are in the video. The stream ends: the end of the video. (see DetectAsync for onProgress / onScanned)
        /// </summary>
        public async Task<List<TitleCardSegment>> AnalyzeFramesAsync(
            Stream stream,
            int frameSize,
            double fps,
            TimeSpan startAt,
            Action<IReadOnlyList<TitleCardSegment>, TimeSpan> onProgress,
            CancellationToken ct = default,
            Action<TimeSpan> onScanned = null)
        {
            var raw = new List<TitleCardSegment>();
            var buf = new byte[frameSize];
            var prev = new bool[frameSize];
            var cur = new bool[frameSize];
            bool hasPrev = false;
            TimeSpan? segStart = null;
            long index = 0;
            int reported = 0;
            var nextReport = startAt + ProgressInterval;

            // Mean brightness of the zone for every frame (see Analyze), to follow the fades
            var levels = new List<double>();
            int maxFadeFrames = (int)Math.Ceiling(_o.MaxFadeDuration.TotalSeconds * fps);
            int smoothing = FadeSmoothingFrames;
            long lastEndFrame = 0;      // the frame where the last segment was closed (a fade-in cannot go before it)
            bool fadingOut = false;     // the card is over, its fade out is being followed (segStart is still open)
            long fadeOutFrame = 0;      // first frame after the card

            TimeSpan TimeAt(long frame) => startAt + TimeSpan.FromSeconds(frame / fps);

            void Close(long frame)
            {
                var end = TimeAt(frame);
                if (segStart is { } s && end > s) raw.Add(new TitleCardSegment(s, end));
                segStart = null;
                lastEndFrame = frame;
            }

            double Mean(long from, long to)
            {
                from = Math.Max(0, from);
                to = Math.Min(levels.Count - 1, to);
                if (to < from) return double.NaN;
                double sum = 0;
                for (long i = from; i <= to; i++) sum += levels[(int)i];
                return sum / (to - from + 1);
            }

            // The text of the card was fading in before 'frame' (its first detected frame): where does the fade start?
            long FadeInStart(long frame)
            {
                long limit = Math.Max(lastEndFrame, frame - maxFadeFrames);
                long start = frame;
                while (start - 1 >= limit)
                {
                    // Still brightening: the average of the frames from j on is above the average of the frames before j
                    long j = start - 1;
                    double after = Mean(j, j + smoothing - 1);
                    double before = Mean(j - smoothing, j - 1);
                    if (double.IsNaN(before) || before >= after)
                        break;
                    start = j;
                }
                return start;
            }

            // The card is over: is the text still dimming at 'frame'? (average of the last frames below the average of the ones before)
            bool FadeOutContinues(long frame)
            {
                if (frame - fadeOutFrame >= maxFadeFrames)
                    return false;

                double older = Mean(frame - 2 * smoothing + 1, frame - smoothing);
                double recent = Mean(frame - smoothing + 1, frame);
                return !double.IsNaN(older) && older > recent;
            }

            // The cards that cannot change anymore, and the time up to which everything is final.
            void Report(TimeSpan now, bool final)
            {
                if (onProgress == null) return;

                var settled = new List<TitleCardSegment>(raw);
                var boundary = final ? now : (segStart ?? now);
                if (!final)
                {
                    // A short fragment touching the card in progress will be merged into it (see Cleanup): not final yet
                    while (settled.Count > 0
                        && settled[^1].EndTime == boundary
                        && settled[^1].EndTime - settled[^1].StartTime < _o.MinDuration)
                    {
                        boundary = settled[^1].StartTime;
                        settled.RemoveAt(settled.Count - 1);
                    }

                    // The next card may start with a fade in, going back before 'now' (but not before the last segment)
                    if (segStart == null)
                        boundary = TimeSpan.FromTicks(Math.Min(boundary.Ticks, Math.Max((now - _o.MaxFadeDuration).Ticks, TimeAt(lastEndFrame).Ticks)));
                }

                var cleaned = Cleanup(settled);
                var fresh = cleaned.Skip(reported).ToList();
                reported = cleaned.Count;
                onProgress(fresh, boundary);
            }

            var scanWatch = Stopwatch.StartNew();
            var nextScanReport = TimeSpan.FromSeconds(1);
            {
                while (await ReadFullAsync(stream, buf, ct))
                {
                    long frame = index++;
                    var t = TimeAt(frame);

                    Analyze(buf, cur, prev, hasPrev, out bool isCard, out bool changed, out double level);
                    levels.Add(level);

                    if (fadingOut)
                    {
                        if (!isCard && FadeOutContinues(frame))
                        {
                            hasPrev = false;
                            goto frameDone;
                        }
                        fadingOut = false;
                        Close(frame); // the fade is over (or a new card starts)
                    }

                    if (!isCard)
                    {
                        if (segStart != null)
                        {
                            // The card is over: follow its fade out (the trend cannot be seen yet, the card was flat until now)
                            fadeOutFrame = frame;
                            if (maxFadeFrames > 0)
                                fadingOut = true;
                            else
                                Close(frame);
                        }
                        hasPrev = false;
                    }
                    else
                    {
                        if (segStart != null && changed) Close(frame); // new card right after previous one
                        segStart ??= TimeAt(FadeInStart(frame));

                        (prev, cur) = (cur, prev);
                        hasPrev = true;
                    }

                frameDone:

                    if (t >= nextReport)
                    {
                        Report(t, final: false);
                        nextReport = t + ProgressInterval;
                    }

                    if (onScanned != null && scanWatch.Elapsed >= nextScanReport)
                    {
                        onScanned(t);
                        nextScanReport = scanWatch.Elapsed + TimeSpan.FromSeconds(1);
                    }
                }
            }
            var videoEnd = TimeAt(index);
            Close(index); // video ended during a card

            Report(videoEnd, final: true);
            return Cleanup(raw);
        }

        // Single pass: classify the frame, build the text mask, compare with previous mask.
        // Also gives the mean brightness of the zone ('level'), whether or not the frame is a card:
        // a fading text raises it smoothly, even when it is too dim to count as bright pixels.
        private bool Analyze(byte[] f, bool[] mask, bool[] prev, bool hasPrev, out bool isCard, out bool changed, out double level)
        {
            int dark = 0, bright = 0, diff = 0;
            long sum = 0;
            for (int i = 0; i < f.Length; i++)
            {
                byte p = f[i];
                sum += p;
                bool b = p >= _o.BrightLevel;
                mask[i] = b;
                if (p <= _o.DarkLevel) dark++;
                else if (b) bright++;
                if (hasPrev && b && !prev[i]) diff++; // only new text: a text that dims (fade out) is not a new card
            }
            double n = f.Length;
            isCard = dark / n >= _o.MinDarkRatio
                && bright / n >= _o.MinBrightRatio
                && bright / n <= _o.MaxBrightRatio;
            changed = hasPrev && diff > Math.Max(8, bright * _o.ChangeRatio);
            level = sum / n;
            return true;
        }

        // Short fragments touching the next segment (text fading in) are merged into it;
        // other short ones (flashes) are dropped.
        private List<TitleCardSegment> Cleanup(List<TitleCardSegment> raw)
        {
            var result = new List<TitleCardSegment>();
            TimeSpan? carryStart = null;
            for (int i = 0; i < raw.Count; i++)
            {
                var s = raw[i];
                var start = carryStart ?? s.StartTime;
                carryStart = null;

                if (s.EndTime - s.StartTime >= _o.MinDuration && s.EndTime - start >= _o.MinDuration)
                {
                    result.Add(new TitleCardSegment(start, s.EndTime));
                }
                else if (i + 1 < raw.Count && raw[i + 1].StartTime == s.EndTime)
                {
                    carryStart = start; // adjacent: extend the next card backwards
                }
            }
            return result;
        }

        // Runs the filter on 1 frame via Xabe and reads the resulting image size.
        private static async Task<(int w, int h)> GetFilteredSizeAsync(string videoPath, string filter, CancellationToken ct, string inputOptions = null)
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"tc_{Guid.NewGuid():N}.png");
            try
            {
                await FFmpeg.Conversions.New()
                    .SetOverwriteOutput(true)
                    .AddParameter($"{(string.IsNullOrWhiteSpace(inputOptions) ? string.Empty : inputOptions + " ")}-i \"{videoPath}\" -frames:v 1 -vf \"{filter}\"")
                    .SetOutput(tmp)
                    .Start(ct);

                var img = await FFmpeg.GetMediaInfo(tmp, ct);
                var v = img.VideoStreams.First();
                return (v.Width, v.Height);
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
        }

        private static async Task<bool> ReadFullAsync(Stream s, byte[] buf, CancellationToken ct)
        {
            int read = 0;
            while (read < buf.Length)
            {
                int n = await s.ReadAsync(buf.AsMemory(read), ct);
                if (n == 0) return false;
                read += n;
            }
            return true;
        }
    }
}
