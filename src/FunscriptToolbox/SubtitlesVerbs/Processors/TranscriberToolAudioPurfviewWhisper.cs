using FunscriptToolbox.Core;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using FunscriptToolbox.SubtitlesVerbs.Inputs;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Dynamic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FunscriptToolbox.SubtitlesVerbs.Processors
{
    [ConfigDoc("Whisper on this computer, with Purfview's faster-whisper (ApplicationFullPath: its .exe, ex. the one installed with Subtitle Edit), with a Whisper model (Model).",
        Advice = "A GPU makes it much faster. It takes the lock 'GPU' (one at a time by default: GlobalShared.MaxConcurrent).")]
    public class TranscriberToolAudioPurfviewWhisper : TranscriberToolAudio
    {
        private object r_lock = new object();

        // Ex. "  2% |  126/5384 | 00:01<<01:17 | 68.03 audio seconds/s"
        private static readonly Regex rs_progressRegex = new Regex(
            @"^\s*(?<Percent>\d+)%\s*\|\s*(?<Done>\d+)/(?<Total>\d+)\s*\|\s*(?<Elapsed>[\d:]+)<<(?<Remaining>[\d:]+)\s*\|\s*(?<Speed>.*?)\s*$",
            RegexOptions.Compiled);

        private const string ToolName = "PurfviewWhisper";

        public TranscriberToolAudioPurfviewWhisper()
        {
        }

        [ConfigDoc("The full path of faster-whisper-xxl.exe (ex. \"C:\\\\...\\\\SubtitleEdit\\\\Whisper\\\\Purfview-Whisper-Faster\\\\faster-whisper-xxl.exe\", with '\\\\' doubled in the file).",
            Advice = "Install it from Subtitle Edit (Video > Audio to text (Whisper), engine 'Purfview's Faster-Whisper'): it downloads the .exe and the model.")]
        [JsonProperty(Order = 1, Required = Required.Always)]
        public string ApplicationFullPath { get; set; }
        [ConfigDoc("More command-line parameters for faster-whisper (added after --model, --language, --task transcribe, --output_format json). \"\": none.")]
        [JsonProperty(Order = 2, Required = Required.DisallowNull)]
        public string AdditionalParameters { get; set; } = "";
        [ConfigDoc("The Whisper model (the --model parameter of faster-whisper), ex. \"Large-V2\".")]
        [JsonProperty(Order = 3, Required = Required.Always)]
        public string Model { get; set; } = "Large-V2";
        [ConfigDoc("The words are grouped into subtitles at each end of sentence (。.?!); true: also at each comma (、,), shorter subtitles.")]
        [JsonProperty(Order = 4)]
        public bool ForceSplitOnComma { get; set; } = true;
        [ConfigDoc("The subtitles shorter than this are left out (ex. a word of a few ms, a mistake of the model).")]
        [JsonProperty(Order = 5)]
        public TimeSpan IgnoreSubtitleShorterThen { get; set; } = TimeSpan.FromMilliseconds(20);

        public override TimedItemWithMetadata[] TranscribeAudio(
            SubtitleGeneratorContext context,
            Track transcription,
            PcmAudio[] items,
            string metadataProduced)
        {
            return TranscribeAudioInternal(
                context,
                transcription,
                items,
                metadataProduced);
        }

        private TimedItemWithMetadata[] TranscribeAudioInternal(
            SubtitleGeneratorContext context,
            Track transcription,
            PcmAudio[] audios,
            string metadataProduced)
        {
            if (!File.Exists(this.ApplicationFullPath))
            {
                throw new Exception($"Cannot find application '{this.ApplicationFullPath}'.");
            }

            // Only one tool using the local machine at a time (when several videos are processed in parallel)
            using var localResourceLock = context.UseLocalResource($"{ToolName}");

            // Only allows one thread doing transcription at a times
            lock (r_lock)
            {
                var tempFiles = new List<string>();
                var processStartTime = DateTime.Now;
                var fullSrtTempFile = context.GetPotentialVerboseFilePath($"{transcription.Id}_all.srt", processStartTime);
                var transcribedItems = new List<TimedItemWithMetadata>();

                try
                {
                    // Convert each input PCM audio to WAV format and store as temporary files
                    var indexAudio = 0;
                    var totalDuration = TimeSpan.Zero;
                    context.RunStep("Convert the audio to .wav", convertNode =>
                    {
                        convertNode.SetProgress(0, audios.Length, "files");
                        foreach (var audio in audios)
                        {
                            var audioId = (audios.Length == 1) ? "all" : indexAudio++.ToString("D5");
                            var tempFile = context.GetPotentialVerboseFilePath($"{transcription.Id}_{audioId}.wav", processStartTime);
                            tempFiles.Add(tempFile);
                            // (the step counts the files: no ffmpeg % on it)
                            context.FfmpegHelper.ConvertPcmAudioToOtherFormat(audio, tempFile, showProgress: false);
                            totalDuration += audio.Duration;
                            convertNode.IncrementProgress();
                        }
                    });

                    // Construct command-line arguments for transcription
                    var arguments = new StringBuilder();
                    arguments.Append($" --model {this.Model}");
                    if (transcription.Language != null)
                        arguments.Append($" --language {transcription.Language.ShortName}");
                    arguments.Append($" --task transcribe");
                    arguments.Append($" --output_format json");
                    arguments.Append($" {this.AdditionalParameters}");
                    arguments.Append($" --batch_recursive");
                    arguments.Append($" --print_progress");
                    arguments.Append($" --beep_off");
                    arguments.Append($" \"{context.GetPotentialVerboseFilePath($"*.wav", processStartTime)}\"");

                    // Start a new process to perform transcription
                    var process = new Process();
                    process.StartInfo.FileName = this.ApplicationFullPath;
                    process.StartInfo.Arguments = arguments.ToString();
                    process.StartInfo.RedirectStandardOutput = true;
                    process.StartInfo.RedirectStandardError = true;
                    process.StartInfo.UseShellExecute = false;

                    var logs = new StringBuilder();
                    var stopwatch = Stopwatch.StartNew();
                    var errorMessageIfJsonMissing = new StringBuilder();
                    errorMessageIfJsonMissing.AppendLine("Command:");
                    errorMessageIfJsonMissing.AppendLine($"{process.StartInfo.FileName} {process.StartInfo.Arguments}");
                    errorMessageIfJsonMissing.AppendLine();
                    errorMessageIfJsonMissing.AppendLine("Output:");
                    int currentFileIndex = 0;
                    ITaskNode runNode = null; // (the task of the tool: the output is received on another thread)
                    void dataHandler(object s, DataReceivedEventArgs e)
                    {
                        logs.AppendLine(e.Data);
                        errorMessageIfJsonMissing.AppendLine(e.Data);

                        var match = Regex.Match(e.Data ?? string.Empty, "Starting.*:.*-(?<Index>\\d+).wav$", RegexOptions.IgnoreCase);
                        if (match.Success)
                        {
                            currentFileIndex = int.Parse(match.Groups["Index"].Value) + 1;
                        }

                        // Progress lines of the tool, ex. "  2% |  126/5384 | 00:01<<01:17 | 68.03 audio seconds/s" (seconds of audio done / total)
                        var progressMatch = rs_progressRegex.Match(e.Data ?? string.Empty);
                        if (progressMatch.Success && runNode != null)
                        {
                            runNode.SetProgress(int.Parse(progressMatch.Groups["Percent"].Value), 100, "%");
                            runNode.SetStatus(
                                (audios.Length > 1 ? $"file {currentFileIndex}/{audios.Length}, " : string.Empty)
                                + $"{progressMatch.Groups["Done"].Value}/{progressMatch.Groups["Total"].Value} s of audio, "
                                + $"{progressMatch.Groups["Remaining"].Value} left, {progressMatch.Groups["Speed"].Value}");
                            return;
                        }

                        context.DefaultProgressUpdateHandler(
                            ToolName,
                            audios.Length == 1
                            ? "all"
                            : $"{currentFileIndex}/{audios.Length}",
                            e.Data);
                    }
                    process.ErrorDataReceived += dataHandler;
                    process.OutputDataReceived += dataHandler;
                    // (the output of the tool is shown as the status of this step)
                    context.RunStep($"Run {ToolName}", node =>
                    {
                        runNode = node;
                        process.Start();
                        process.BeginErrorReadLine();
                        process.BeginOutputReadLine();
                        process.WaitForExit();
                    });

                    dynamic customInfos = new ExpandoObject();
                    customInfos.TotalDuration = $"{totalDuration:hh\\:mm\\:ss\\.fff}";

                    transcription.Costs.Add(
                        new Cost(
                            transcription.Id,
                            ToolName,
                            stopwatch.Elapsed,
                            audios.Length,
                            customInfos: customInfos));

                    // Process transcription results for each temporary audio file
                    for (int i = 0; i < tempFiles.Count; i++)
                    {
                        string tempFile = tempFiles[i];
                        var pcmAudio = audios[i];

                        // Read and parse the JSON file containing transcription results
                        var jsonFilename = Path.ChangeExtension(tempFile, ".json");
                        if (!File.Exists(jsonFilename))
                        {
                            throw new Exception($"Whisper did not create needed file: {jsonFilename}\n\n{errorMessageIfJsonMissing}");
                        }

                        using (var reader = File.OpenText(jsonFilename))
                        using (var jsonReader = new JsonTextReader(reader))
                        {
                            JsonSerializer serializer = new JsonSerializer();
                            var content = serializer.Deserialize<dynamic>(jsonReader);
                            foreach (var segment in content.segments)
                            {
                                var words = new List<TranscribedWord>();
                                foreach (var word in segment.words)
                                {
                                    words.Add(
                                        new TranscribedWord(
                                            pcmAudio.Offset + TimeSpan.FromSeconds((double)word.start),
                                            pcmAudio.Offset + TimeSpan.FromSeconds((double)word.end),
                                            (string)word.word,
                                            (double)word.probability));
                                }

                                // Process and segment the transcribed text based on punctuation marks
                                TimeSpan? currentStartTime = null;
                                string currentText = null;
                                var currentWords = new List<TranscribedWord>();

                                for (int indexWord = 0; indexWord < words.Count; indexWord++)
                                {
                                    var word = words[indexWord];

                                    currentStartTime ??= word.StartTime;
                                    currentText = (currentText ?? string.Empty) + word.Text;
                                    currentWords.Add(word);

                                    // Check for punctuation marks or if its the last word in the segment to create segments.
                                    if (indexWord == words.Count - 1 ||
                                        (this.ForceSplitOnComma && (currentText.EndsWith("\u3001") || currentText.EndsWith(",")) /* , */) ||
                                        currentText.EndsWith("\u3002") /* . */ ||
                                        currentText.EndsWith(".") ||
                                        currentText.EndsWith("?") ||
                                        currentText.EndsWith("!"))
                                    {
                                        transcribedItems.Add(
                                            new TimedItemWithMetadata(
                                                currentStartTime.Value,
                                                word.EndTime,
                                                MetadataCollection.CreateSimple(metadataProduced, currentText)));
                                        currentStartTime = null;
                                        currentText = null;
                                        currentWords.Clear();
                                    }
                                }

                                if (currentStartTime != null)
                                {
                                    throw new Exception("BUG");
                                }
                            }
                        }
                    }

                    var subtitleFile = new SubtitleFile();
                    subtitleFile.Subtitles.AddRange(
                        transcription.Items
                        .Select(f => new Subtitle(f.StartTime, f.EndTime, f.Metadata.Get(metadataProduced))));
                    subtitleFile.SaveSrt(fullSrtTempFile);

                    // Add the text only when we are sure that everything is working
                    return transcribedItems
                        .Where(f => f.Duration >= this.IgnoreSubtitleShorterThen)
                        .ToArray();
                }
                finally
                {
                    if (!context.IsVerbose)
                    {
                        File.Delete(fullSrtTempFile);

                        foreach (var tempFile in tempFiles)
                        {
                            File.Delete(tempFile);
                            File.Delete(Path.ChangeExtension(tempFile, ".json"));
                        }
                    }
                }
            }
        }

        /// <summary>A word of the .json written by Whisper (its times, its text).</summary>
        private class TranscribedWord : ITiming
        {
            public TimeSpan StartTime { get; private set; }
            public TimeSpan EndTime { get; private set; }
            public TimeSpan Duration => EndTime - StartTime;
            public string Text { get; }
            public double Probability { get; }

            public TranscribedWord(
                TimeSpan startTime,
                TimeSpan endTime,
                string text,
                double probability = 0.0)
            {
                StartTime = startTime;
                EndTime = endTime;
                Text = text;
                Probability = probability;
            }

            public override string ToString()
            {
                return $"{this.StartTime},{this.EndTime},{this.Text}";
            }
        }
    }
}