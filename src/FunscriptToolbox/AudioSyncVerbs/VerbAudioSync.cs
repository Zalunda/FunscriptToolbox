using AudioSynchronization;
using FunscriptToolbox.Core;
using log4net;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FunscriptToolbox.AudioSyncVerbs
{
    internal abstract class VerbAudioSync : Verb
    {
        protected const string NotesSynchronizedByFunscriptToolbox = "This is not the original funscript file. It's a synchronized version for a different video, done by " + ApplicationName + ".";
        private readonly string r_videoExtension;

        protected VerbAudioSync(ILog log, OptionsBase options, string videoExtension)
            : base(log, options)
        {
            r_videoExtension = videoExtension;
        }

        protected AudioSignatureWithLinkedFiles LoadAudioSignature(string id, string mainFilename)
        {
            WriteInfo($"{id} : {mainFilename}");
            return new AudioSignatureWithLinkedFiles(
                id,
                mainFilename,
                GetAudioSignature(mainFilename));
        }

        /// <summary>
        /// A file and the .funscript / .srt next to it (same name). Its audio signature: the one of the file (see GetAudioSignature),
        /// except for a .srt with its own signature when a .funscript next to it also has one: the one of the .funscript. The other
        /// signatures of these files are compared to it: a warning when they don't seem to be of the same video.
        /// </summary>
        protected AudioSignatureWithLinkedFiles LoadAudioSignatureWithExtras(string id, string mainFilename, CompareOptions compareOptions)
        {
            WriteInfo($"{id} : {mainFilename}");
            var mainFullPath = Path.GetFullPath(mainFilename);
            var folder = Path.GetDirectoryName(mainFullPath);
            var baseFilename = Path.GetFileNameWithoutExtension(mainFullPath);
            var funscripts = Directory.GetFiles(folder, baseFilename + "*.funscript")
                .Select(path => (Path: path, File: Funscript.FromFile(path)))
                .Select(f => (f.Path, f.File, Signature: f.File.AudioSignature))
                .ToArray();
            var subtitles = Directory.GetFiles(folder, baseFilename + "*.srt")
                .Select(path => (Path: path, File: SubtitleFile.FromSrtFile(path)))
                .ToArray();

            AudioSignature signature = null;
            var signatureSource = mainFullPath;
            if (IsSrt(mainFullPath) && subtitles.Any(s => IsSamePath(s.Path, mainFullPath) && s.File.AudioSignature != null))
            {
                // (the one of the .funscript with the same name first)
                var funscript = funscripts
                    .Where(f => f.Signature != null)
                    .OrderBy(f => string.Equals(Path.GetFileNameWithoutExtension(f.Path), baseFilename, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                if (funscript.Signature != null)
                {
                    WriteInfo($"    Loading audio signature from '{Path.GetFileName(funscript.Path)}' (the .funscript, not the .srt)...");
                    signature = funscript.Signature;
                    signatureSource = Path.GetFullPath(funscript.Path);
                }
            }
            signature ??= GetAudioSignature(mainFilename);

            var fileWithExtras = new AudioSignatureWithLinkedFiles(id, mainFilename, signature);
            foreach (var funscript in funscripts)
            {
                var suffixe = fileWithExtras.AddFunscriptFile(funscript.Path, funscript.File);
                WriteInfo($"    Loading '{suffixe}' file...");
            }
            foreach (var subtitle in subtitles)
            {
                var suffixe = fileWithExtras.AddSubtitleFile(subtitle.Path, subtitle.File);
                WriteInfo($"    Loading '{suffixe}' file...");
            }

            // The other signatures in these files: of the same video?
            foreach (var other in funscripts.Select(f => (f.Path, f.Signature, Error: (string)null))
                .Concat(subtitles.Select(s => (s.Path, Signature: s.File.AudioSignature, Error: s.File.AudioSignatureError)))
                .Where(f => !IsSamePath(f.Path, signatureSource)))
            {
                if (other.Error != null)
                    WriteInfo($"    WARNING: '{Path.GetFileName(other.Path)}': {other.Error}", ConsoleColor.Yellow);
                else if (other.Signature != null)
                    WarnIfNotSameVideo(signature, signatureSource, other.Signature, other.Path, compareOptions);
            }
            return fileWithExtras;
        }

        /// <summary>
        /// A warning when an audio signature doesn't seem to be of the same video as the one used (less than 95% of the video at the
        /// same time, ±0.1 s; tested: the same audio saved in another version, 100%; a cut of 2 s at the start, 0%; of 30 s in the
        /// middle, 6% to 19%; the last 3 s cut, 100%).
        /// </summary>
        private void WarnIfNotSameVideo(AudioSignature used, string usedPath, AudioSignature other, string otherPath, CompareOptions compareOptions)
        {
            if (other.Version == used.Version && other.CompressedSamples.AsSpan().SequenceEqual(used.CompressedSamples))
                return;

            WriteInfo($"    Comparing the audio signature of '{Path.GetFileName(otherPath)}' to the one used...");
            AudioOffsetCollection offsets;
            try
            {
                offsets = new SamplesComparer(used, other, compareOptions).FindAudioOffsets(WriteVerbose);
            }
            catch (Exception ex)
            {
                WriteInfo($"    WARNING: the audio signature of '{Path.GetFileName(otherPath)}' can't be compared to the one of '{Path.GetFileName(usedPath)}' ({ex.Message}).", ConsoleColor.Yellow);
                return;
            }

            var tolerance = TimeSpan.FromSeconds(0.1);
            bool IsSameTime(AudioOffset o) => o.Offset != null && o.Offset.Value.Duration() <= tolerance;
            var sameTime = offsets.Where(IsSameTime).Sum(o => o.Duration.TotalSeconds);
            var total = Math.Max(used.Duration.TotalSeconds, other.Duration.TotalSeconds);
            if (total <= 0 || sameTime >= 0.95 * total)
                return;

            var differences = offsets
                .Where(o => !IsSameTime(o))
                .OrderByDescending(o => o.Duration)
                .Take(3)
                .OrderBy(o => o.StartTime)
                .Select(o => $"{FormatTimeSpan(o.StartTime)} to {FormatTimeSpan(o.EndTime)}: {(o.Offset == null ? "not found" : FormatTimeSpan(o.Offset.Value))}");
            WriteInfo($"    WARNING: the audio signature of '{Path.GetFileName(otherPath)}' doesn't match the one of '{Path.GetFileName(usedPath)}' "
                + $"(another version of the video? the same at {sameTime / total:P0} of the video; {string.Join(", ", differences)}). "
                + $"It is synchronized with the signature of '{Path.GetFileName(usedPath)}'.", ConsoleColor.Yellow);
        }

        private static bool IsSrt(string path)
            => string.Equals(Path.GetExtension(path), SubtitleFile.SrtExtension, StringComparison.OrdinalIgnoreCase);

        private static bool IsSamePath(string a, string b)
            => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        protected AudioSignature GetAudioSignature(string filename)
        {
            // A .srt: the signature hidden in it (see SrtAudioSignatureBlocks); otherwise, the one of its video
            if (string.Equals(Path.GetExtension(filename), SubtitleFile.SrtExtension, StringComparison.OrdinalIgnoreCase))
            {
                var subtitleFile = SubtitleFile.FromSrtFile(filename);
                if (subtitleFile.AudioSignature != null)
                {
                    WriteInfo($"    Loading audio signature from '{Path.GetExtension(filename)}'...");
                    return subtitleFile.AudioSignature;
                }
                if (subtitleFile.AudioSignatureError != null)
                    throw new Exception($"'{filename}': {subtitleFile.AudioSignatureError}");
                var videoOfSubtitles = FindVideoOfSubtitleFile(filename)
                    ?? throw new Exception($"'{filename}' has no audio signature, and its video ('{r_videoExtension}') was not found next to it.");
                WriteInfo($"    Extraction audio signature from '{Path.GetFileName(videoOfSubtitles)}'...");
                return AudioTracksAnalyzer.ExtractSignature(videoOfSubtitles);
            }

            var funscript = (string.Equals(Path.GetExtension(filename), Funscript.FunscriptExtension, StringComparison.OrdinalIgnoreCase))
                    ? Funscript.FromFile(filename)
                    : null;
            var asigFilename = Path.ChangeExtension(filename, Funscript.AudioSignatureExtension);
            if (funscript?.AudioSignature != null)
            {
                WriteInfo($"    Loading audio signature from '{Path.GetExtension(filename)}'...");
                return funscript.AudioSignature;
            }
            else if (File.Exists(asigFilename))
            {
                WriteInfo($"    Loading audio signature from '{Funscript.AudioSignatureExtension}'...");
                return Funscript.FromFile(asigFilename).AudioSignature;
            }
            else if (funscript != null)
            {
                WriteInfo($"    Extraction audio signature from '{r_videoExtension}'...");
                var videoFilename = Path.ChangeExtension(filename, r_videoExtension);
                return AudioTracksAnalyzer.ExtractSignature(videoFilename);
            }
            else
            {
                WriteInfo($"    Extraction audio signature from '{Path.GetExtension(filename)}'...");
                return AudioTracksAnalyzer.ExtractSignature(filename);
            }
        }

        /// <summary>
        /// The video of a subtitle file: its name without its extensions, one at a time, + the video extension (ex. 'video.final-ai.srt':
        /// 'video.final-ai.mp4', then 'video.mp4'). null: none.
        /// </summary>
        protected string FindVideoOfSubtitleFile(string subtitlePath)
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(subtitlePath));
            var name = Path.GetFileNameWithoutExtension(subtitlePath);
            while (!string.IsNullOrEmpty(name))
            {
                var candidate = Path.Combine(folder, name + r_videoExtension);
                if (File.Exists(candidate))
                    return candidate;
                var dot = name.LastIndexOf('.');
                if (dot <= 0)
                    break;
                name = name.Substring(0, dot);
            }
            return null;
        }

        protected FunscriptAction[] TransformsActions(AudioOffsetCollection audioOffsets, IEnumerable<FunscriptAction> originalActions)
        {
            audioOffsets.ResetUsages();

            var newActions = new List<FunscriptAction>();
            foreach (var action in originalActions)
            {
                var newAt = audioOffsets.TransformPosition(TimeSpan.FromMilliseconds(action.At));
                if (newAt != null)
                {
                    newActions.Add(new FunscriptAction { At = (int)newAt.Value.TotalMilliseconds, Pos = action.Pos });
                }
            }

            foreach (var item in audioOffsets)
            {
                if (item.Offset == null)
                    WriteInfo($"   From {FormatTimeSpan(item.StartTime),-12} to {FormatTimeSpan(item.EndTime),-12}, {item.NbTimesUsed,5} actions have been DROPPED");
                else if (item.Offset == TimeSpan.Zero)
                    WriteInfo($"   From {FormatTimeSpan(item.StartTime),-12} to {FormatTimeSpan(item.EndTime),-12}, {item.NbTimesUsed,5} actions copied as is");
                else
                    WriteInfo($"   From {FormatTimeSpan(item.StartTime),-12} to {FormatTimeSpan(item.EndTime),-12}, {item.NbTimesUsed,5} actions have been MOVED by {FormatTimeSpan(item.Offset.Value)}");
            }

            return newActions.ToArray();
        }

        protected Subtitle[] TransformsSubtitles(AudioOffsetCollection audioOffsets, IEnumerable<Subtitle> originalSubtitles)
        {
            audioOffsets.ResetUsages();

            var newSubtitles = new List<Subtitle>();
            foreach (var subtitle in originalSubtitles)
            {
                var newStart = audioOffsets.TransformPosition(subtitle.StartTime);
                if (newStart != null)
                {
                    newSubtitles.Add(new Subtitle(newStart.Value, newStart.Value + subtitle.Duration, subtitle.Lines));
                }
            }

            foreach (var item in audioOffsets)
            {
                if (item.Offset == null)
                    WriteInfo($"   From {FormatTimeSpan(item.StartTime),-12} to {FormatTimeSpan(item.EndTime),-12}, {item.NbTimesUsed,5} subtitles have been DROPPED");
                else if (item.Offset == TimeSpan.Zero)
                    WriteInfo($"   From {FormatTimeSpan(item.StartTime),-12} to {FormatTimeSpan(item.EndTime),-12}, {item.NbTimesUsed,5} subtitles copied as is");
                else
                    WriteInfo($"   From {FormatTimeSpan(item.StartTime),-12} to {FormatTimeSpan(item.EndTime),-12}, {item.NbTimesUsed,5} subtitles have been MOVED by {FormatTimeSpan(item.Offset.Value)}");
            }

            return newSubtitles.ToArray();
        }

        protected static string FormatTimeSpan(TimeSpan? value)
        {
            if (value == null)
                return string.Empty;
            return Regex.Replace(value.ToString(), @"\d{4}$", "");
        }
    }
}
