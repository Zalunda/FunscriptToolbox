using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;

namespace FunscriptToolbox.Core
{
    /// <summary>
    /// The audio signature of a video hidden in its .srt (like the one of a .funscript): blocks after the end of the video (a player
    /// never shows them), each one '[FunscriptToolbox audio signature 3/42, v1.0, 120/s]' then a piece of the signature in base64.
    /// Read by SubtitleFile.FromSrtFile (the blocks taken out of the subtitles: SubtitleFile.AudioSignature), written by SaveSrt.
    /// </summary>
    public static class SubtitleAudioSignature
    {
        private const string Marker = "FunscriptToolbox audio signature";
        private static readonly Regex rs_header = new Regex(
            @"^\[" + Marker + @" (?<part>\d+)/(?<count>\d+), v(?<version>[^,\]]+), (?<rate>\d+)/s\]$",
            RegexOptions.Compiled);

        /// <summary>The characters of base64 in each block (~170 blocks per hour of video).</summary>
        private const int CharactersPerBlock = 4000;

        /// <summary>After the end of the video (and of the last subtitle): the first block.</summary>
        private static readonly TimeSpan rs_gapAfterEnd = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan rs_blockDuration = TimeSpan.FromSeconds(1);

        public static bool IsSignatureBlock(Subtitle subtitle)
            => subtitle.Lines.Length > 0 && subtitle.Lines[0].StartsWith("[" + Marker + " ", StringComparison.Ordinal);

        /// <summary>
        /// Takes the blocks of the signature out of these subtitles. The signature: null when there is none, or when it can't be read
        /// (then 'error' says why, ex. a block removed by an editor).
        /// </summary>
        public static List<Subtitle> Extract(IEnumerable<Subtitle> subtitles, out FunscriptAudioSignature signature, out string error)
        {
            signature = null;
            error = null;
            var others = new List<Subtitle>();
            var blocks = new List<(int Part, int Count, string Version, int Rate, string Data)>();
            foreach (var subtitle in subtitles)
            {
                if (!IsSignatureBlock(subtitle))
                {
                    others.Add(subtitle);
                    continue;
                }
                var match = rs_header.Match(subtitle.Lines[0].Trim());
                if (!match.Success)
                {
                    error ??= $"a block of the audio signature can't be read ('{subtitle.Lines[0]}').";
                    continue;
                }
                blocks.Add((
                    int.Parse(match.Groups["part"].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups["count"].Value, CultureInfo.InvariantCulture),
                    match.Groups["version"].Value,
                    int.Parse(match.Groups["rate"].Value, CultureInfo.InvariantCulture),
                    // (the lines joined: an editor may have cut a long line)
                    string.Concat(subtitle.Lines.Skip(1).Select(l => l.Trim()))));
            }
            if (blocks.Count == 0 || error != null)
                return others;

            var first = blocks[0];
            if (blocks.Any(b => b.Count != first.Count || b.Version != first.Version || b.Rate != first.Rate))
            {
                error = "the blocks of the audio signature don't belong together (two signatures?).";
                return others;
            }
            var parts = blocks.GroupBy(b => b.Part).ToDictionary(g => g.Key, g => g.First().Data);
            var missing = Enumerable.Range(1, first.Count).Where(p => !parts.ContainsKey(p)).ToArray();
            if (missing.Length > 0)
            {
                error = $"the audio signature is incomplete: {missing.Length} of its {first.Count} blocks are missing (ex. {missing[0]}).";
                return others;
            }
            try
            {
                var bytes = Convert.FromBase64String(string.Concat(Enumerable.Range(1, first.Count).Select(p => parts[p])));
                GetDuration(first.Rate, bytes);
                signature = new FunscriptAudioSignature(first.Rate, bytes, first.Version);
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidDataException)
            {
                error = $"the audio signature is damaged ({ex.Message}).";
            }
            return others;
        }

        /// <summary>The blocks of the signature, placed after the end of the video (its duration, from the signature) and of the last subtitle.</summary>
        public static IEnumerable<Subtitle> ToBlocks(FunscriptAudioSignature signature, TimeSpan lastSubtitleEnd)
        {
            var text = Convert.ToBase64String(signature.CompressedSamples);
            var count = Math.Max(1, (text.Length + CharactersPerBlock - 1) / CharactersPerBlock);
            var end = TimeSpanMax(lastSubtitleEnd, GetDuration(signature.NbSamplesPerSecond, signature.CompressedSamples));
            var start = TimeSpan.FromSeconds(Math.Ceiling(end.TotalSeconds)) + rs_gapAfterEnd;
            for (var part = 1; part <= count; part++)
            {
                var data = text.Substring((part - 1) * CharactersPerBlock, Math.Min(CharactersPerBlock, text.Length - (part - 1) * CharactersPerBlock));
                yield return new Subtitle(
                    start,
                    start + rs_blockDuration,
                    new[]
                    {
                        string.Create(CultureInfo.InvariantCulture, $"[{Marker} {part}/{count}, v{signature.Version}, {signature.NbSamplesPerSecond}/s]"),
                        data
                    });
                start += rs_blockDuration;
            }
        }

        /// <summary>The duration of the audio of a signature (its samples: 2 bytes each, compressed with gzip).</summary>
        private static TimeSpan GetDuration(int nbSamplesPerSecond, byte[] compressedSamples)
        {
            if (nbSamplesPerSecond <= 0)
                throw new InvalidDataException($"{nbSamplesPerSecond} samples per second.");
            using var gzip = new GZipStream(new MemoryStream(compressedSamples), CompressionMode.Decompress);
            var buffer = new byte[1 << 16];
            long length = 0;
            int read;
            while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
                length += read;
            return TimeSpan.FromSeconds(length / 2.0 / nbSamplesPerSecond);
        }

        private static TimeSpan TimeSpanMax(TimeSpan a, TimeSpan b) => a > b ? a : b;
    }
}
