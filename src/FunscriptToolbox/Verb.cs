using CommandLine;
using FunscriptToolbox.Core;
using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.Properties;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace FunscriptToolbox
{
    internal class Verb
    {
        protected readonly static JsonSerializer Serializer = JsonSerializer
            .Create(new JsonSerializerSettings
            {
                Formatting = Formatting.Indented,
                ContractResolver = new CamelCasePropertyNamesContractResolver()
            });

        public class OptionsBase
        {
            [Option('v', "verbose", Required = false, HelpText = "Set output to verbose messages.")]
            public bool Verbose { get; set; }

            [Option("skipupdate", Required = false, HelpText = "Skip ffmpeg download/update.")]
            public bool SkipFfmpegUpdate { get; set; }

            protected int ValidateMinValue(int value, int minValue)
            { 
                return ValidateValue(value, (v) => v < minValue, $"value cannot be lower then {minValue}");
            }

            protected T ValidateValue<T>(T value, Func<T, bool> func, string message)
            {
                if (func(value)) 
                    throw new ArgumentException(message);
                return value;
            }
        }

        public static UnParserSettings DefaultUnparserSettings => new UnParserSettings { PreferShortName = true, SkipDefault = true };

        public const string ApplicationName = "FunscriptToolbox";

        private readonly ILog r_log;
        private readonly OptionsBase r_options;

        public FunscriptVault FunscriptVault { get; }

        public int NbErrors { get; private set; }

        public Verb(ILog log, OptionsBase options)
        {
            var appDataFolder = Environment.ExpandEnvironmentVariables(Settings.Default.AppDataSettings);

            r_log = log;
            r_options = options;

            this.FunscriptVault = new FunscriptVault(Path.Combine(appDataFolder, "Vault"));

            // (null: no ffmpeg, --skipupdate; then what needs it says so)
            var ffmpegFolder = FfmpegInstaller.Prepare(
                Settings.Default.FfmpegVersion,
                r_options.SkipFfmpegUpdate,
                (message, isProgress) => WriteInfo(message, isProgress: isProgress),
                message => WriteInfo(message, ConsoleColor.Yellow));
            Ffmpeg.Folder = ffmpegFolder;
            Ffmpeg.MissingReason = ffmpegFolder == null
                ? "ffmpeg is not installed (started with --skipupdate): start once without it to download it."
                : null;
        }

        protected string GetApplicationFolder(string relativePath = null)
        {
            var applicationFolder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            return relativePath == null
                ? applicationFolder
                : Path.Combine(applicationFolder, relativePath);
        }

        /// <summary>
        /// Runs ffmpeg with these arguments (the output file is added after them): it writes a temporary file, renamed to outputFile at
        /// the end. outputDuration: the duration expected for the output, for the % and the time left (null: not shown). The messages of
        /// ffmpeg: in verbose mode.
        /// </summary>
        protected void StartAndHandleFfmpegProgress(string arguments, string outputFile, TimeSpan? outputDuration)
        {
            var stopwatch = Stopwatch.StartNew();
            var tempFile = Path.Combine(
                    Path.GetDirectoryName(outputFile) ?? ".",
                    $"{Path.GetFileName(outputFile)}.temp{Path.GetExtension(outputFile)}");

            var fullArguments = $"{arguments} \"{tempFile}\"";
            r_log.Info($"Starting process: ffmpeg {fullArguments}");
            Ffmpeg.Run(fullArguments, new FfmpegRunOptions
            {
                InputDuration = outputDuration,
                OnMessage = message => WriteVerbose($"[ffmpeg]   {message}"),
                OnProgress = p =>
                {
                    if (p.Percent > 0 && !r_options.Verbose)
                    {
                        var percent = p.Percent.Value;
                        var timeLeft = TimeSpan.FromMilliseconds(stopwatch.ElapsedMilliseconds / (double)percent * (100 - percent));
                        WriteInfo($"[ffmpeg]   [{p.Position} / {outputDuration}] {percent}% => elapsed : {stopwatch.Elapsed} left: {timeLeft}", isProgress: true);
                    }
                }
            });

            File.Move(tempFile, outputFile);
            WriteInfo($"[ffmpeg]   Handling a video of {outputDuration} took {stopwatch.Elapsed}.");
        }

        private bool m_lastWriteIsProgress = false;

        // The output in a file / a pipe (ex. '> log.txt', started by another program, docker without -t): no line rewritten with '\r'
        // (Console.WindowWidth throws there), a progress line written as a line, at most one every 10 s.
        private static readonly bool rs_isOutputRedirected = Console.IsOutputRedirected;
        private static readonly TimeSpan rs_redirectedProgressInterval = TimeSpan.FromSeconds(10);
        private DateTime m_nextRedirectedProgress = DateTime.MinValue;

        private static int GetConsoleWidth()
        {
            try
            {
                return Console.WindowWidth;
            }
            catch (IOException)
            {
                return 0;
            }
        }

        private void ClearProgressLine()
        {
            if (m_lastWriteIsProgress && !rs_isOutputRedirected)
            {
                Console.Write($"{new string(' ', Math.Max(0, GetConsoleWidth() - 1))}\r");
            }
        }

        private void WriteProgressLine(string message)
        {
            if (!rs_isOutputRedirected)
            {
                Console.Write($"{message}{new string(' ', Math.Max(0, GetConsoleWidth() - message.Length - 1))}\r");
            }
            else if (!string.IsNullOrEmpty(message) && DateTime.UtcNow >= m_nextRedirectedProgress)
            {
                Console.WriteLine(message);
                m_nextRedirectedProgress = DateTime.UtcNow + rs_redirectedProgressInterval;
            }
        }

        public void WriteInfo(string message = "", ConsoleColor? color = null, bool isProgress = false)
        {
            ClearProgressLine();

            r_log.Info(message);
            if (color != null) Console.ForegroundColor = color.Value;
            if (isProgress)
            {
                WriteProgressLine(message);
            }
            else
            {
                Console.WriteLine(message);
            }
            Console.ResetColor();
            m_lastWriteIsProgress = isProgress;
        }

        public void WriteVerbose(string message = "") => WriteVerbose(message, null, false);

        public void WriteVerbose(string message = "", ConsoleColor? color = null, bool isProgress = false)
        {
            ClearProgressLine();

            r_log.Debug(message);
            if (r_options.Verbose)
            {
                if (color != null) Console.ForegroundColor = color.Value;
                if (isProgress)
                {
                    WriteProgressLine(message);
                }
                else
                {
                    Console.WriteLine(message);
                }
                Console.ResetColor();
            }
            m_lastWriteIsProgress = isProgress;
        }

        public void WriteDebug(string message = "")
        {
            r_log.Debug(message);
        }

        public void WriteError(string message = "")
        {
            ClearProgressLine();

            r_log.Error(message);
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine(message);
            Console.ResetColor();
            this.NbErrors++;
        }

        protected IEnumerable<string> HandleStarAndRecusivity(
            string pathWithPossibleStar, 
            bool recursive = false, 
            string skipIfFolderEndsWith = null)
        {
            if (pathWithPossibleStar.Contains("*"))
            {
                return HandleStarAndRecusivityInternal(
                    PathExtension.SafeGetDirectoryName(pathWithPossibleStar, Environment.CurrentDirectory),
                    Path.GetFileName(pathWithPossibleStar),
                    recursive,
                    skipIfFolderEndsWith);
            }
            else
                return new[] { pathWithPossibleStar };
        }


        protected IEnumerable<string> HandleStarAndRecusivityInternal(
            string parent, 
            string filename, 
            bool recursive,
            string skipIfFolderEndsWith)
        {
            foreach (var file in Directory
                .GetFiles(parent, filename))
            {
                yield return file;
            }

            if (recursive)
            {
                foreach (var subfolder in Directory
                    .GetDirectories(parent)
                    .Where(sf => skipIfFolderEndsWith == null || !sf.EndsWith(skipIfFolderEndsWith, StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var file in HandleStarAndRecusivityInternal(subfolder, filename, recursive, skipIfFolderEndsWith))
                    {
                        yield return file;
                    }
                }
            }
        }
    }
}
