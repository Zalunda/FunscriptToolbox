using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xabe.FFmpeg;

namespace FunscriptToolbox.SubtitlesVerbs.Inputs
{
    public class FfmpegHelper
    {
        protected const int SamplingRate = 16000;

        private readonly SharedLocks r_locks;

        /// <param name="locks">
        /// When several videos are processed in parallel, the ffmpeg processes are limited, by kind of work (see <see cref="SharedLocks"/>):
        /// reading the original video, working on a whole audio. (The audio clips sent to the AIs are made in memory: no ffmpeg.)
        /// </param>
        public FfmpegHelper(SharedLocks locks)
        {
            r_locks = locks;
        }

        /// <summary>The ffmpeg executable, from the folder given to Xabe.FFmpeg (a clear error when it is not configured or not there).</summary>
        public string FfmpegPath => GetExecutablePath("ffmpeg");

        /// <summary>The ffprobe executable (same rules as <see cref="FfmpegPath"/>).</summary>
        public string FfprobePath => GetExecutablePath("ffprobe");

        private static string GetExecutablePath(string name)
        {
            if (string.IsNullOrEmpty(FFmpeg.ExecutablesPath))
                throw new InvalidOperationException($"The folder of ffmpeg/ffprobe is not configured, so '{name}' can't be found.");

            var path = Path.Combine(FFmpeg.ExecutablesPath, OperatingSystem.IsWindows() ? name + ".exe" : name);
            if (!File.Exists(path))
                throw new FileNotFoundException($"'{name}' was not found in the ffmpeg folder '{FFmpeg.ExecutablesPath}'.", path);
            return path;
        }

        public string EscapeFfmpegDrawtext(string text)
        {
            // The order is important. Backslash must be escaped first.
            return text.Replace("\\", "\\\\")
                       .Replace("'", "\\'")
                       .Replace(":", "\\:")
                       .Replace("%", "\\%");
        }

        /// <remarks>The caller holds the lock 'VID' (SharedLocks.VideoSource): ex. for all the parts of a scene, one after the other.</remarks>
        public PcmAudio ExtractPcmAudio(
            string inputPath,
            string extractionParameters = null, 
            int samplingRate = SamplingRate)
        {
            if (!File.Exists(inputPath))
            {
                throw new ArgumentException($"File '{inputPath}' doesn't exists.");
            }

            var tempPcmFile = PathExtension.GetTempFileName(".pcm");
            try
            {
                IMediaInfo mediaInfo = FFmpeg.GetMediaInfo(inputPath).GetAwaiter().GetResult();
                IStream audioStream = mediaInfo.AudioStreams.FirstOrDefault();
                var conversion = FFmpeg.Conversions.New()
                    .AddStream(audioStream)
                    .SetOverwriteOutput(true)
                    .AddParameter($"-f s16le -acodec pcm_s16le -vn -ac 1 -ar {SamplingRate} {extractionParameters}")
                    .SetOutput(tempPcmFile);
                // The input is the real video (its duration is known): the progress of ffmpeg is shown on the current task.
                // (the node is taken now: the event is raised on another thread)
                var node = TaskScope.Current;
                conversion.OnProgress += (_, args) => node.SetProgress(args.Percent, 100, "%");
                conversion
                    .Start()
                    .Wait();
                return new PcmAudio(samplingRate, File.ReadAllBytes(tempPcmFile));
            }
            finally
            {
                File.Delete(tempPcmFile);
            }
        }

        /// <param name="showProgress">Shows the progress of ffmpeg (%) on the current task (false when the task already counts something else, ex. files).</param>
        public void ConvertPcmAudioToOtherFormat(
            PcmAudio pcmAudio,
            string outputFilepath,
            string ffmpegParameters = null,
            bool showProgress = true)
        {
            using var localLock = r_locks.Audio.Acquire("ffmpeg: converting audio");
            var tempPcmFile = PathExtension.GetTempFileName(".pcm");
            try
            {
                using (var writer = File.Create(tempPcmFile))
                {
                    writer.Write(pcmAudio.Data, 0, pcmAudio.Data.Length);
                }
                var conversion = FFmpeg.Conversions.New()
                    .SetOverwriteOutput(true)
                    .AddParameter($"-f s16le -ar {pcmAudio.SamplingRate} -ac 1 -i \"{tempPcmFile}\" -acodec pcm_s16le -vn -ar 16000 {ffmpegParameters}")
                    .SetOutput(outputFilepath);
                if (showProgress)
                {
                    ShowProgressOnCurrentTask(conversion, pcmAudio.Duration);
                }
                conversion
                    .Start()
                    .Wait();
            }
            finally
            {
                File.Delete(tempPcmFile);
            }
        }

        internal PcmAudio TransformPcmAudio(
            PcmAudio pcmAudio, 
            string ffmpegParameters)
        {
            using var localLock = r_locks.Audio.Acquire("ffmpeg: transforming audio");
            var tempPcmSourceFile = PathExtension.GetTempFileName(".pcm");
            var tempPcmDestinationFile = PathExtension.GetTempFileName(".pcm");
            try
            {
                using (var writer = File.Create(tempPcmSourceFile))
                {
                    writer.Write(pcmAudio.Data, 0, pcmAudio.Data.Length);
                }
                var conversion = FFmpeg.Conversions.New()
                    .SetOverwriteOutput(true)
                    .AddParameter($"-f s16le -ar {pcmAudio.SamplingRate} -ac 1 -i \"{tempPcmSourceFile}\" {ffmpegParameters} -f s16le -acodec pcm_s16le -vn -ar {pcmAudio.SamplingRate} -ac 1")
                    .SetOutput(tempPcmDestinationFile);
                ShowProgressOnCurrentTask(conversion, pcmAudio.Duration);
                conversion
                    .Start()
                    .Wait();
                return new PcmAudio(pcmAudio.SamplingRate, File.ReadAllBytes(tempPcmDestinationFile));

            }
            finally
            {
                File.Delete(tempPcmSourceFile);
                File.Delete(tempPcmDestinationFile);
            }
        }

        /// <summary>
        /// The input is raw PCM: ffmpeg doesn't know its duration (no percent), but we do. The progress is computed from
        /// the position reached by ffmpeg, and shown on the current task (taken now: the event is raised on another thread).
        /// </summary>
        private static void ShowProgressOnCurrentTask(IConversion conversion, TimeSpan inputDuration)
        {
            if (inputDuration <= TimeSpan.Zero)
                return;

            var node = TaskScope.Current;
            conversion.OnProgress += (_, args) =>
            {
                var percent = Math.Max(0, Math.Min(100, (int)(100 * args.Duration.TotalSeconds / inputDuration.TotalSeconds)));
                node.SetProgress(percent, 100, "%");
            };
        }

        /// <summary>
        /// Makes videos from a video (ex. the light video of a part) and / or gives its frames to an analysis while ffmpeg runs (ex. the title
        /// card detection), the video decoded once. ffmpeg is started here, not by Xabe.FFmpeg: stopped, Xabe asks ffmpeg to quit and returns
        /// without waiting for it (ffmpeg went on writing the output); here, it's killed (with its children) and waited for.
        /// inputOptions: before the input (ex. the decoding by a graphic card); filterComplex: '-filter_complex' (its outputs used with '-map').
        /// Each output: its path, its container (null: from its name) and its parameters (ex. '-map "[light]"', the codecs).
        /// The frames: 'framesOutputOptions' (ex. '-map "[cards]"'), 'rawvideo' 'gray', on the standard output, read by 'readFrames' (on another
        /// thread; ffmpeg waits for it). 'outputs' can be empty (only the analysis); framesOutputOptions / readFrames null: no frames (only the
        /// outputs). The progress (%, speed) on the current task, from the standard error (the standard output has the frames). Long: one at a
        /// time (lock 'ENC', held by the caller), and it can be stopped (the current task shows a 'Stop' button): 'shouldStop' is asked regularly.
        /// pauseIfRequested (null: never paused): asked regularly with how to suspend / resume ffmpeg, see SubtitleGeneratorContext
        /// .PauseFreeWorkIfRequested (paused: it returns when it's resumed; false: stop, ffmpeg killed).
        /// </summary>
        /// <exception cref="OperationCanceledException">Stopped: what was written is incomplete, the analysis is cancelled.</exception>
        internal void CreateVideosWithFrames(
            string inputPath,
            string inputOptions,
            string filterComplex,
            IReadOnlyList<(string OutputPath, string OutputFormat, string FfmpegParameters)> outputs,
            string framesOutputOptions,
            Func<Stream, CancellationToken, Task> readFrames,
            TimeSpan inputDuration,
            string stopHint,
            Func<bool> shouldStop,
            Func<Action, Action, bool> pauseIfRequested = null)
        {
            if ((framesOutputOptions == null) != (readFrames == null))
                throw new ArgumentException("The frames: both their options and their reader, or none.");
            var node = TaskScope.Current;
            var outputArguments = string.Join(" ", outputs.Select(o =>
                $"{o.FfmpegParameters}{(o.OutputFormat == null ? string.Empty : $" -f {o.OutputFormat}")} \"{o.OutputPath}\""));
            var inputArguments = string.IsNullOrWhiteSpace(inputOptions) ? string.Empty : inputOptions + " ";
            var filterArguments = string.IsNullOrWhiteSpace(filterComplex) ? string.Empty : $" -filter_complex \"{filterComplex}\"";
            var framesArguments = framesOutputOptions == null ? string.Empty : $" {framesOutputOptions} -f rawvideo -pix_fmt gray pipe:1";
            var psi = new ProcessStartInfo(this.FfmpegPath)
            {
                // (-progress pipe:2: the position reached, with the errors; -nostdin and its own input, closed: never waits for a key)
                Arguments = $"-hide_banner -nostdin -y -progress pipe:2 -nostats {inputArguments}-i \"{inputPath}\"{filterArguments} {outputArguments}{framesArguments}",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            var errorLines = new Queue<string>();
            node.SetCancellable(stopHint);
            using var process = new Process { StartInfo = psi };
            using var cancellation = new CancellationTokenSource();
            Task reading = null;
            try
            {
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null) return;
                    // The lines of the progress ('key=value', ex. 'out_time_us=', 'speed=', 'frame='); the other lines: the end of the
                    // errors, for the message when it fails
                    if (e.Data.Contains('=') && !e.Data.Contains(' '))
                    {
                        ReportProgressLine(node, e.Data, inputDuration);
                        return;
                    }
                    lock (errorLines)
                    {
                        errorLines.Enqueue(e.Data);
                        if (errorLines.Count > 20) errorLines.Dequeue();
                    }
                };
                process.Start();
                // (ends with the application, even suspended, see ChildProcesses)
                ChildProcesses.EndWithApplication(process);
                process.StandardInput.Close();
                process.BeginErrorReadLine();
                var stream = process.StandardOutput.BaseStream;
                reading = readFrames == null ? Task.CompletedTask : Task.Run(() => readFrames(stream, cancellation.Token));
                while (!process.WaitForExit(250))
                {
                    if (shouldStop())
                    {
                        cancellation.Cancel();
                        KillAndWait(process);
                        throw new OperationCanceledException("The processing of the video was stopped.");
                    }
                    if (reading.IsFaulted)
                    {
                        // (the analysis failed: ffmpeg would wait for it forever)
                        KillAndWait(process);
                        reading.GetAwaiter().GetResult();
                    }
                    // ('Pause scene' / 'Pause all': ffmpeg suspended where it is (the frames not read meanwhile: the analysis waits too),
                    //  resumed later; stopped while paused: killed (a suspended process can be killed))
                    if (pauseIfRequested != null && !process.HasExited
                        && !pauseIfRequested(() => ChildProcesses.Suspend(process), () => ChildProcesses.Resume(process)))
                    {
                        cancellation.Cancel();
                        KillAndWait(process);
                        throw new OperationCanceledException("The processing of the video was stopped while paused.");
                    }
                }
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    cancellation.Cancel();
                    string errors;
                    lock (errorLines) { errors = string.Join(Environment.NewLine, errorLines); }
                    var names = string.Join("', '", outputs.Select(o => Path.GetFileName(o.OutputPath)));
                    throw new Exception($"ffmpeg failed (exit code {process.ExitCode}) processing '{Path.GetFileName(inputPath)}'{(names.Length > 0 ? $" ('{names}')" : string.Empty)}:{Environment.NewLine}{errors}");
                }
                // (the end of the frames: the analysis finishes what it read)
                reading.GetAwaiter().GetResult();
            }
            finally
            {
                // (an exception of ours, ex. the application closing: ffmpeg doesn't stay behind, the analysis stops)
                cancellation.Cancel();
                KillAndWait(process);
                try { reading?.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
                node.SetCancellable(null);
            }
        }

        /// <summary>
        /// A line of '-progress': 'out_time_us=' (the position reached, in microseconds) gives the %, 'speed=' (ex. '1.23x': seconds of video
        /// per second; 'N/A' at the start) the status of the task. The other lines are ignored.
        /// </summary>
        private static void ReportProgressLine(ITaskNode node, string line, TimeSpan inputDuration)
        {
            if (line == null)
                return;
            if (line.StartsWith("out_time_us="))
            {
                if (inputDuration > TimeSpan.Zero
                    && long.TryParse(line.Substring("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                    node.SetProgress(Math.Max(0, Math.Min(100, (int)(100 * us / 1_000_000.0 / inputDuration.TotalSeconds))), 100, "%");
            }
            else if (line.StartsWith("speed="))
            {
                var speed = line.Substring("speed=".Length).Trim();
                if (speed.EndsWith("x") && double.TryParse(speed.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out var factor))
                    node.SetStatus(string.Create(CultureInfo.InvariantCulture, $"speed {factor:0.00}x"));
            }
        }

        /// <summary>Kills a process that is still running, with its children, and waits for it (its files are released after).</summary>
        private static void KillAndWait(Process process)
        {
            try
            {
                if (process.HasExited)
                    return;
                process.Kill(entireProcessTree: true);
                process.WaitForExit(10000);
            }
            catch (InvalidOperationException)
            {
                // (not started, or already gone)
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // (ending by itself at the same time)
            }
        }

        /// <param name="inputOptions">Before the input: what decodes the video (ex. a graphic card, see BinaryDataExtractorImage.InputOptions). null: the CPU.</param>
        internal byte[] TakeScreenshotAsBytes(string videoPath, TimeSpan time, string extension = ".jpg", string filter = null, string inputOptions = null)
        {
            using var localLock = r_locks.VideoSource.Acquire("ffmpeg: taking screenshot");
            var tempFile = PathExtension.GetTempFileName(extension);
            try
            {
                var filterAddon = filter == null ? string.Empty : $"-vf \"{filter}\"";
                var inputAddon = string.IsNullOrWhiteSpace(inputOptions) ? string.Empty : inputOptions + " ";
                FFmpeg.Conversions.New()
                    .SetOverwriteOutput(true)
                    .AddParameter($"{inputAddon}-ss {time} -i \"{videoPath}\" -frames:v 1 -update 1 {filterAddon}")
                    .SetOutput(tempFile)
                    .Start()
                    .Wait();
                return File.Exists(tempFile) ? File.ReadAllBytes(tempFile) : null;

            }
            finally
            {
                File.Delete(tempFile);
            }
        }
    }
}