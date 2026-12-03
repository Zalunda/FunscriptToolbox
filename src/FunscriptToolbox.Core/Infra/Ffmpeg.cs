using log4net;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FunscriptToolbox.Core.Infra
{
    /// <summary>
    /// ffmpeg and ffprobe, started by the application itself (no library in between): <see cref="Run"/> (a conversion, its progress, its
    /// errors, stopped / paused when asked) and <see cref="Probe"/> (what a file contains). The folder of the programs: <see cref="Folder"/>
    /// (set at the start, see FfmpegInstaller). Each program started ends with the application (see <see cref="ChildProcesses"/>), has its
    /// own standard input, closed, and '-nostdin' (it never waits for a key).
    /// </summary>
    public static class Ffmpeg
    {
        private static readonly ILog rs_log = LogManager.GetLogger(typeof(Ffmpeg));

        /// <summary>The folder of ffmpeg / ffprobe (null: not configured, ex. not downloaded with --skipupdate: what needs it says so).</summary>
        public static string Folder { get; set; }

        /// <summary>Why there is no <see cref="Folder"/>, and what to do (ex. started with --skipupdate); in the error of what needs it.</summary>
        public static string MissingReason { get; set; }

        /// <summary>The ffmpeg executable (a clear error when the folder is not configured or the program is not there).</summary>
        public static string FfmpegPath => GetExecutablePath("ffmpeg");

        /// <summary>The ffprobe executable (same rules as <see cref="FfmpegPath"/>).</summary>
        public static string FfprobePath => GetExecutablePath("ffprobe");

        private static string GetExecutablePath(string name)
        {
            if (string.IsNullOrEmpty(Folder))
                throw new InvalidOperationException(MissingReason ?? $"The folder of ffmpeg/ffprobe is not configured, so '{name}' can't be found.");
            var path = Path.Combine(Folder, OperatingSystem.IsWindows() ? name + ".exe" : name);
            if (!File.Exists(path))
                throw new FileNotFoundException($"'{name}' was not found in the ffmpeg folder '{Folder}'.", path);
            return path;
        }

        // (a line of '-progress': 'key=value', ex. 'out_time_us=1234', 'speed=1.23x'; the other lines of the standard error: the messages)
        private static readonly Regex rs_progressLine = new Regex(@"^[a-z0-9_]+=\s*\S*$", RegexOptions.Compiled);

        /// <summary>
        /// Runs ffmpeg with these arguments (the inputs, filters, outputs...: before them, '-hide_banner -nostdin -y -progress pipe:2 -nostats').
        /// It waits for its end; it fails (<see cref="FfmpegException"/>, with the last messages of ffmpeg) when ffmpeg fails. Stopped
        /// (options.ShouldStop, options.CancellationToken): ffmpeg is killed (with its children) and waited for (its files are released),
        /// then <see cref="OperationCanceledException"/> (what was written is incomplete).
        /// </summary>
        public static void Run(string arguments, FfmpegRunOptions options = null)
        {
            options ??= new FfmpegRunOptions();
            var fullArguments = $"-hide_banner -nostdin -y -progress pipe:2 -nostats {arguments}";
            rs_log.Debug($"Starting ffmpeg {fullArguments}");
            var psi = new ProcessStartInfo(FfmpegPath)
            {
                Arguments = fullArguments,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            var messages = new Queue<string>();
            var progress = new ProgressState(options);
            using var process = new Process { StartInfo = psi };
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken);
            Task reading = null;
            try
            {
                process.ErrorDataReceived += (_, e) =>
                {
                    if (e.Data == null)
                        return;
                    // (a callback that fails is only logged: an exception here, on the thread reading the standard error, would end the
                    //  application)
                    if (rs_progressLine.IsMatch(e.Data))
                    {
                        try { progress.OnLine(e.Data); }
                        catch (Exception ex) { rs_log.Error("The progress of ffmpeg failed.", ex); }
                        return;
                    }
                    try { options.OnMessage?.Invoke(e.Data); }
                    catch (Exception ex) { rs_log.Error("A message of ffmpeg failed.", ex); }
                    lock (messages)
                    {
                        messages.Enqueue(e.Data);
                        if (messages.Count > 20) messages.Dequeue();
                    }
                };
                process.Start();
                // (ends with the application, even suspended)
                ChildProcesses.EndWithApplication(process);
                process.StandardInput.Close();
                process.BeginErrorReadLine();
                var output = process.StandardOutput.BaseStream;
                // (the standard output is always read: a program that writes there and isn't read would wait forever)
                reading = options.ReadOutput == null
                    ? output.CopyToAsync(Stream.Null, cancellation.Token)
                    : Task.Run(() => options.ReadOutput(output, cancellation.Token));
                while (!process.WaitForExit(250))
                {
                    if (options.CancellationToken.IsCancellationRequested || (options.ShouldStop?.Invoke() ?? false))
                    {
                        cancellation.Cancel();
                        KillAndWait(process);
                        throw new OperationCanceledException("ffmpeg was stopped.");
                    }
                    if (reading.IsFaulted)
                    {
                        // (the reader of the output failed: ffmpeg would wait for it forever)
                        KillAndWait(process);
                        reading.GetAwaiter().GetResult();
                    }
                    // (paused: suspended where it is (the output not read meanwhile: its reader waits too), resumed later; stopped while
                    //  paused: killed (a suspended process can be killed))
                    if (options.PauseIfRequested != null && !process.HasExited
                        && !options.PauseIfRequested(() => ChildProcesses.Suspend(process), () => ChildProcesses.Resume(process)))
                    {
                        cancellation.Cancel();
                        KillAndWait(process);
                        throw new OperationCanceledException("ffmpeg was stopped while paused.");
                    }
                }
                // (the end of the standard error: its last lines handled)
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    cancellation.Cancel();
                    string text;
                    lock (messages) { text = string.Join(Environment.NewLine, messages); }
                    throw new FfmpegException(process.ExitCode, $"ffmpeg failed (exit code {process.ExitCode}):{Environment.NewLine}{text}", text);
                }
                // (the end of the output: its reader finishes what it read)
                reading.GetAwaiter().GetResult();
            }
            finally
            {
                // (an exception of ours, ex. the application closing: ffmpeg doesn't stay behind, the reader stops)
                cancellation.Cancel();
                KillAndWait(process);
                try { reading?.Wait(TimeSpan.FromSeconds(10)); } catch (AggregateException) { }
            }
        }

        /// <summary><see cref="Run"/> on another thread (for async code).</summary>
        public static Task RunAsync(string arguments, FfmpegRunOptions options = null)
            => Task.Run(() => Run(arguments, options));

        /// <summary>
        /// What a file contains (ffprobe: its format and its streams). Fails (<see cref="FfmpegException"/>) when ffprobe can't read it.
        /// </summary>
        public static FfmpegMediaInfo Probe(string path, CancellationToken cancellationToken = default)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException($"'{path}' doesn't exist.", path);
            var arguments = $"-v error -print_format json -show_format -show_streams \"{path}\"";
            rs_log.Debug($"Starting ffprobe {arguments}");
            var psi = new ProcessStartInfo(FfprobePath, arguments)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = new Process { StartInfo = psi };
            try
            {
                process.Start();
                ChildProcesses.EndWithApplication(process);
                process.StandardInput.Close();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                while (!process.WaitForExit(250))
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        KillAndWait(process);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    var text = stderr.GetAwaiter().GetResult().Trim();
                    throw new FfmpegException(process.ExitCode, $"ffprobe can't read '{path}' (exit code {process.ExitCode}): {text}", text);
                }
                return FfmpegMediaInfo.FromJson(path, JObject.Parse(stdout.GetAwaiter().GetResult()));
            }
            finally
            {
                KillAndWait(process);
            }
        }

        /// <summary><see cref="Probe"/> on another thread (for async code).</summary>
        public static Task<FfmpegMediaInfo> ProbeAsync(string path, CancellationToken cancellationToken = default)
            => Task.Run(() => Probe(path, cancellationToken), cancellationToken);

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

        /// <summary>
        /// The lines of '-progress' of a run: a block of 'key=value' lines ended by 'progress=continue' / 'progress=end'; at its end, the
        /// position reached ('out_time_us': microseconds; 'N/A' at the start) and the speed ('speed=1.23x') given to options.OnProgress.
        /// </summary>
        private sealed class ProgressState
        {
            private readonly FfmpegRunOptions r_options;
            private TimeSpan? m_position;
            private double? m_speed;

            public ProgressState(FfmpegRunOptions options) => r_options = options;

            public void OnLine(string line)
            {
                var equal = line.IndexOf('=');
                var key = line.Substring(0, equal);
                var value = line.Substring(equal + 1).Trim();
                switch (key)
                {
                    case "out_time_us":
                        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0)
                            m_position = TimeSpan.FromTicks(us * 10);
                        break;
                    case "speed":
                        m_speed = value.EndsWith("x") && double.TryParse(value.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out var factor)
                            ? factor
                            : null;
                        break;
                    case "progress":
                        if (m_position != null && r_options.OnProgress != null)
                        {
                            var duration = r_options.InputDuration;
                            var isEnd = value == "end";
                            // (the end: 100 %, even when the position stops a little before the duration, ex. an audio stream 1 ms shorter)
                            int? percent = duration > TimeSpan.Zero
                                ? (isEnd ? 100 : Math.Max(0, Math.Min(100, (int)(100 * m_position.Value.TotalSeconds / duration.Value.TotalSeconds))))
                                : null;
                            r_options.OnProgress(new FfmpegProgress(m_position.Value, percent, m_speed, isEnd));
                        }
                        break;
                }
            }
        }
    }

    /// <summary>How <see cref="Ffmpeg.Run"/> is followed and controlled (all optional).</summary>
    public sealed class FfmpegRunOptions
    {
        /// <summary>The duration of what ffmpeg reads (ex. the input, or the part read with -ss / -t): gives the % of the progress. null: no %.</summary>
        public TimeSpan? InputDuration { get; set; }

        /// <summary>The progress, regularly (called on another thread).</summary>
        public Action<FfmpegProgress> OnProgress { get; set; }

        /// <summary>Each message of ffmpeg (its standard error, without the lines of the progress; called on another thread).</summary>
        public Action<string> OnMessage { get; set; }

        /// <summary>
        /// Reads the standard output of ffmpeg (ex. frames written to 'pipe:1'), on another thread, while ffmpeg runs (ffmpeg waits for it).
        /// null: the output is read and ignored.
        /// </summary>
        public Func<Stream, CancellationToken, Task> ReadOutput { get; set; }

        /// <summary>Asked regularly (4 times per second): true stops ffmpeg.</summary>
        public Func<bool> ShouldStop { get; set; }

        /// <summary>Stops ffmpeg (like <see cref="ShouldStop"/>).</summary>
        public CancellationToken CancellationToken { get; set; }

        /// <summary>
        /// Asked regularly with how to suspend / resume ffmpeg (ex. SubtitleGeneratorContext.PauseFreeWorkIfRequested): paused, it returns
        /// when it's resumed; false: stop (ffmpeg killed). null: never paused.
        /// </summary>
        public Func<Action, Action, bool> PauseIfRequested { get; set; }
    }

    /// <summary>Where ffmpeg is: the position reached in what it reads, the % (when the duration is known), its speed (ex. 1.23 = 1.23x).</summary>
    public sealed record FfmpegProgress(TimeSpan Position, int? Percent, double? Speed, bool IsEnd);

    /// <summary>ffmpeg / ffprobe failed (the message has its last messages).</summary>
    public sealed class FfmpegException : Exception
    {
        public int ExitCode { get; }

        /// <summary>The last messages of the program (ex. for a message of the caller, with what it was doing).</summary>
        public string Messages { get; }

        public FfmpegException(int exitCode, string message, string messages) : base(message)
        {
            ExitCode = exitCode;
            Messages = messages;
        }
    }
}
