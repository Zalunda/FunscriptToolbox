using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FunscriptToolbox.Core
{
    /// <summary>
    /// The blocks of a .srt that hide the audio signature of its video (like the one of a .funscript): after the end of the video (a
    /// player never shows them). The signature in base64, cut in pieces, one per block, each one '[n]' + its piece; the first one
    /// starts with '[FunscriptToolboxAudioSignature v2/L4/60, 27 blocks]' (the version: how the samples are compressed, see
    /// AudioSignatureCodec; the count of blocks), ex. '[FunscriptToolboxAudioSignature v2/L4/60, 27 blocks][1]PL4DAAAA...', then
    /// '[2]Q0hBZ7mp...'. The samples per second: always 120 (like all the signatures, see AudioTracksAnalyzer).
    /// Read by SubtitleFile.FromSrtFile (the blocks taken out of the subtitles: SubtitleFile.AudioSignature), written by SaveSrt.
    /// </summary>
    public static class SrtAudioSignatureBlocks
    {
        private const string Key = "FunscriptToolboxAudioSignature";
        private static readonly Regex rs_header = new Regex(
            @"^\[" + Key + @" v(?<version>[^,\]\s]+), (?<count>\d+) blocks?\](?<piece>.*)$",
            RegexOptions.Compiled);
        private static readonly Regex rs_piece = new Regex(@"^\[(?<part>\d+)\](?<data>[A-Za-z0-9+/]+={0,2})$", RegexOptions.Compiled);

        private const int NbSamplesPerSecond = 120;

        /// <summary>The characters of base64 in each block (~27 blocks per hour of video with '2/L4/60').</summary>
        private const int CharactersPerBlock = 4000;

        /// <summary>After the end of the video (and of the last subtitle): the first block.</summary>
        private static readonly TimeSpan rs_gapAfterEnd = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan rs_blockDuration = TimeSpan.FromSeconds(1);

        private static bool IsHeader(Subtitle subtitle)
            => subtitle.Lines.Length > 0 && subtitle.Lines[0].TrimStart().StartsWith("[" + Key, StringComparison.Ordinal);

        /// <summary>The text of a block, its lines joined (an editor may have cut a long line).</summary>
        private static string Join(Subtitle subtitle)
            => string.Concat(subtitle.Lines.Select(l => l.Trim()));

        /// <summary>'[n]piece': its number and its piece; null: not one.</summary>
        private static (int Part, string Data)? GetPiece(string text)
        {
            var match = rs_piece.Match(text);
            return match.Success && int.TryParse(match.Groups["part"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var part)
                ? (part, match.Groups["data"].Value)
                : null;
        }

        /// <summary>
        /// Takes the blocks of the signature out of these subtitles (in the order of the file): the header, then the blocks after it.
        /// The signature: null when there is none, or when it can't be read (then 'error' says why, ex. a block removed by an editor).
        /// </summary>
        public static List<Subtitle> Extract(IEnumerable<Subtitle> subtitles, out AudioSignature signature, out string error)
        {
            signature = null;
            error = null;
            var all = subtitles.ToList();
            var headers = all.Select((subtitle, index) => (subtitle, index)).Where(f => IsHeader(f.subtitle)).ToArray();
            if (headers.Length == 0)
                return all;
            if (headers.Length > 1)
            {
                error = "the file has two audio signatures.";
                return all.Where(f => !IsHeader(f)).ToList();
            }

            var headerIndex = headers[0].index;
            var header = all[headerIndex];
            var match = rs_header.Match(Join(header));
            if (!match.Success)
            {
                error = $"the header of the audio signature can't be read ('{header.Lines[0]}').";
                all.RemoveAt(headerIndex);
                return all;
            }
            var version = match.Groups["version"].Value;
            var count = int.Parse(match.Groups["count"].Value, CultureInfo.InvariantCulture);

            // The piece in the header, then the blocks '[n]piece' after it
            var pieces = new Dictionary<int, string>();
            var mixedUp = false;
            void Add((int Part, string Data) piece)
                => mixedUp |= piece.Part < 1 || piece.Part > count || !pieces.TryAdd(piece.Part, piece.Data);
            if (GetPiece(match.Groups["piece"].Value) is { } first)
                Add(first);
            var end = headerIndex + 1;
            while (end < all.Count && GetPiece(Join(all[end])) is { } piece)
            {
                Add(piece);
                end++;
            }
            all.RemoveRange(headerIndex, end - headerIndex);

            if (mixedUp)
            {
                error = $"the blocks of the audio signature don't belong together (a number twice, or not between 1 and {count}).";
                return all;
            }
            var missing = Enumerable.Range(1, count).Where(p => !pieces.ContainsKey(p)).ToArray();
            if (missing.Length > 0)
            {
                error = $"the audio signature is incomplete: {missing.Length} of its {count} blocks are missing (ex. {missing[0]}).";
                return all;
            }
            try
            {
                var bytes = Convert.FromBase64String(string.Concat(Enumerable.Range(1, count).Select(p => pieces[p])));
                var read = new AudioSignature(NbSamplesPerSecond, bytes, version);
                _ = read.UncompressedSamples; // (damaged: an error now, not when it's used)
                signature = read;
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidDataException)
            {
                error = $"the audio signature can't be read: {ex.Message}";
            }
            return all;
        }

        /// <summary>The blocks of the signature, placed after the end of the video (its duration, from the signature) and of the last subtitle.</summary>
        public static IEnumerable<Subtitle> ToBlocks(AudioSignature signature, TimeSpan lastSubtitleEnd)
        {
            if (signature.NbSamplesPerSecond != NbSamplesPerSecond)
                throw new InvalidOperationException($"A signature of {signature.NbSamplesPerSecond} samples per second can't be saved in a .srt (only {NbSamplesPerSecond}).");
            var text = Convert.ToBase64String(signature.CompressedSamples);
            var count = Math.Max(1, (text.Length + CharactersPerBlock - 1) / CharactersPerBlock);
            var end = TimeSpanMax(lastSubtitleEnd, signature.Duration);
            var start = TimeSpan.FromSeconds(Math.Ceiling(end.TotalSeconds)) + rs_gapAfterEnd;
            for (var part = 1; part <= count; part++)
            {
                var data = text.Substring((part - 1) * CharactersPerBlock, Math.Min(CharactersPerBlock, text.Length - (part - 1) * CharactersPerBlock));
                yield return new Subtitle(
                    start,
                    start + rs_blockDuration,
                    new[]
                    {
                        part == 1
                            ? string.Create(CultureInfo.InvariantCulture, $"[{Key} v{signature.Version}, {count} {(count == 1 ? "block" : "blocks")}][{part}]{data}")
                            : string.Create(CultureInfo.InvariantCulture, $"[{part}]{data}")
                    });
                start += rs_blockDuration;
            }
        }

        private static TimeSpan TimeSpanMax(TimeSpan a, TimeSpan b) => a > b ? a : b;
    }
}
