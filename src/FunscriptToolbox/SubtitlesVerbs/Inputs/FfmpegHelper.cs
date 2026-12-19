using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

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

        public static string EscapeFfmpegDrawtext(string text)
        {
            // The order is important. Backslash must be escaped first.
            return text.Replace("\\", "\\\\")
                       .Replace("'", "\\'")
                       .Replace(":", "\\:")
                       .Replace("%", "\\%");
        }

        /// <summary>
        /// A path in a quoted value of a filter (ex. drawtext=fontfile='&lt;here&gt;'): '/' as separator on Windows, then escaped for the 2 levels
        /// that read it: the options of the filter (':' separates them, '\' escapes) and the filter graph (a "'" can't be in a quote: the quote
        /// closed, an escaped "'", the quote opened again). Tested with ffmpeg 9.1 and "C:\...\a b's [x],y;z\DejaVuSans.ttf".
        /// </summary>
        public static string EscapeFfmpegQuotedPath(string path)
        {
            if (Path.DirectorySeparatorChar == '\\')
                path = path.Replace('\\', '/');
            // The order is important: the '\' of the path first, the ones added after are escapes.
            return path.Replace("\\", "\\\\")
                       .Replace(":", "\\:")
                       .Replace("'", @"'\\\''");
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
                var mediaInfo = Ffmpeg.Probe(inputPath);
                var audioStream = mediaInfo.Audio
                    ?? throw new InvalidOperationException($"'{Path.GetFileName(inputPath)}' has no audio.");
                // The input is the real video (its duration is known): the progress of ffmpeg is shown on the current task.
                // (the node is taken now: the progress is given on another thread)
                var node = TaskScope.Current;
                Ffmpeg.Run(
                    $"-i \"{inputPath}\" -map 0:{audioStream.Index} -f s16le -acodec pcm_s16le -vn -ac 1 -ar {SamplingRate} {extractionParameters} \"{tempPcmFile}\"",
                    new FfmpegRunOptions
                    {
                        InputDuration = mediaInfo.Duration,
                        OnProgress = p => { if (p.Percent != null) node.SetProgress(p.Percent.Value, 100, "%"); }
                    });
                var pcmAudio = new PcmAudio(samplingRate, File.ReadAllBytes(tempPcmFile));

                // The audio must be as long as the file says: shorter, the file is incomplete (ex. still being copied: its size is reserved
                // at the start of the copy, ffprobe already gives the full duration, ffmpeg stops where the data ends). Its audio would make
                // the timeline of the scene wrong (the next parts placed too early) and everything made from it (ex. SIVR-201: a part of 26:06
                // read as 0:18, found after the paid transcriptions).
                var expectedDuration = audioStream.Duration ?? mediaInfo.Duration;
                if (expectedDuration is TimeSpan expected)
                {
                    var tolerance = TimeSpan.FromSeconds(Math.Max(2, expected.TotalSeconds * 0.01));
                    if (pcmAudio.Duration < expected - tolerance)
                        throw new InvalidOperationException(
                            $"The audio of '{Path.GetFileName(inputPath)}' is {pcmAudio.Duration:h\\:mm\\:ss} long, but the file says {expected:h\\:mm\\:ss}: " +
                            "the file is incomplete or damaged (still being copied?). Once it's complete, run the scene again.");
                }
                return pcmAudio;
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
                Ffmpeg.Run(
                    $"-f s16le -ar {pcmAudio.SamplingRate} -ac 1 -i \"{tempPcmFile}\" -acodec pcm_s16le -vn -ar 16000 {ffmpegParameters} \"{outputFilepath}\"",
                    showProgress ? ProgressOnCurrentTask(pcmAudio.Duration) : null);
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
                Ffmpeg.Run(
                    $"-f s16le -ar {pcmAudio.SamplingRate} -ac 1 -i \"{tempPcmSourceFile}\" {ffmpegParameters} -f s16le -acodec pcm_s16le -vn -ar {pcmAudio.SamplingRate} -ac 1 \"{tempPcmDestinationFile}\"",
                    ProgressOnCurrentTask(pcmAudio.Duration));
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
        /// the position reached by ffmpeg, and shown on the current task (taken now: the progress is given on another thread).
        /// </summary>
        private static FfmpegRunOptions ProgressOnCurrentTask(TimeSpan inputDuration)
        {
            if (inputDuration <= TimeSpan.Zero)
                return null;

            var node = TaskScope.Current;
            return new FfmpegRunOptions
            {
                InputDuration = inputDuration,
                OnProgress = p => { if (p.Percent != null) node.SetProgress(p.Percent.Value, 100, "%"); }
            };
        }

        /// <summary>
        /// Makes videos from a video (ex. the light video of a part) and / or gives its frames to an analysis while ffmpeg runs (ex. the title
        /// card detection), the video decoded once (see Ffmpeg.Run: stopped, ffmpeg is killed, with its children, and waited for).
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
            node.SetCancellable(stopHint);
            try
            {
                // (the frames on the standard output, read by the analysis; ffmpeg ends with the application, see Ffmpeg.Run)
                Ffmpeg.Run(
                    $"{inputArguments}-i \"{inputPath}\"{filterArguments} {outputArguments}{framesArguments}",
                    new FfmpegRunOptions
                    {
                        InputDuration = inputDuration > TimeSpan.Zero ? inputDuration : null,
                        // (the %, and in the status of the task: the speed (seconds of video per second) and the time left at that speed)
                        OnProgress = p =>
                        {
                            if (p.Percent != null)
                                node.SetProgress(p.Percent.Value, 100, "%");
                            if (p.Speed > 0)
                            {
                                var left = inputDuration > p.Position
                                    ? TimeSpan.FromSeconds((inputDuration - p.Position).TotalSeconds / p.Speed.Value)
                                    : TimeSpan.Zero;
                                var leftText = left.TotalHours >= 1 ? left.ToString(@"h\:mm\:ss") : left.ToString(@"m\:ss");
                                node.SetStatus(string.Create(CultureInfo.InvariantCulture, $"speed {p.Speed.Value:0.00}x, {leftText} left"));
                            }
                        },
                        ReadOutput = readFrames,
                        ShouldStop = shouldStop,
                        // ('Pause scene' / 'Pause all': ffmpeg suspended where it is (the frames not read meanwhile: the analysis waits too),
                        //  resumed later; stopped while paused: killed)
                        PauseIfRequested = pauseIfRequested
                    });
            }
            catch (FfmpegException ex)
            {
                var names = string.Join("', '", outputs.Select(o => Path.GetFileName(o.OutputPath)));
                throw new Exception($"ffmpeg failed (exit code {ex.ExitCode}) processing '{Path.GetFileName(inputPath)}'{(names.Length > 0 ? $" ('{names}')" : string.Empty)}:{Environment.NewLine}{ex.Messages}", ex);
            }
            catch (OperationCanceledException ex)
            {
                throw new OperationCanceledException("The processing of the video was stopped.", ex);
            }
            finally
            {
                node.SetCancellable(null);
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
                Ffmpeg.Run($"{inputAddon}-ss {time} -i \"{videoPath}\" -frames:v 1 -update 1 {filterAddon} \"{tempFile}\"");
                return File.Exists(tempFile) ? File.ReadAllBytes(tempFile) : null;

            }
            finally
            {
                File.Delete(tempFile);
            }
        }
    }
}