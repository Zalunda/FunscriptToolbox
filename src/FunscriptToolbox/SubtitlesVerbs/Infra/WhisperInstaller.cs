using Newtonsoft.Json.Linq;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// 'Download' of Whisper in the web UI ('Next step'), instead of installing it with Subtitle Edit: Purfview's Faster-Whisper-XXL (the
    /// last free release on GitHub, for Windows or Linux) unpacked in '&lt;ToolsFolder&gt;\Purfview-Whisper-Faster' (see ToolsLocation; by
    /// default 'Tools' next to FunscriptToolbox; not in AppData: several GB, in a place the user sees), and its model (Hugging Face 'Systran/faster-whisper-&lt;model&gt;') in the '_models'
    /// folder next to it, where faster-whisper looks for it. One download at a time, in the background (its state: GetState). What was
    /// downloaded is kept ('.part') and continued by the next download.
    /// </summary>
    internal static class WhisperInstaller
    {
        private const string ReleaseUrl = "https://api.github.com/repos/Purfview/whisper-standalone-win/releases/tags/Faster-Whisper-XXL";
        // (the folder of the program in the archive; 'license.txt' is next to it)
        private const string ArchiveTopFolder = "Faster-Whisper-XXL/";

        /// <summary>Where the program is installed: '&lt;ToolsFolder&gt;\Purfview-Whisper-Faster' (see ToolsLocation).</summary>
        public static string InstallFolder => Path.Combine(ToolsLocation.Folder, "Purfview-Whisper-Faster");

        public static string ExeName => OperatingSystem.IsWindows() ? "faster-whisper-xxl.exe" : "faster-whisper-xxl";

        public static string InstalledExe => Path.Combine(InstallFolder, ExeName);

        /// <summary>The name of this system in the files of the release ('_windows.7z', '_linux.7z'); null: no build for it (ex. macOS).</summary>
        public static string SystemName => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : null;

        /// <summary>
        /// The name of a model for faster-whisper (its --model) and for its folder: in lowercase (ex. 'large-v2' for 'Large-V2'), like the
        /// folders of Subtitle Edit and the models on Hugging Face; on Linux, the case of the folder must be the one given to --model.
        /// </summary>
        public static string ModelName(string model) => model?.Trim().ToLowerInvariant();

        /// <summary>The folder of a model next to a faster-whisper (ex. '_models\faster-whisper-large-v2' for 'Large-V2').</summary>
        public static string ModelFolder(string exePath, string model)
            => Path.Combine(Path.GetDirectoryName(exePath), "_models", "faster-whisper-" + ModelName(model));

        public static bool HasModel(string exePath, string model)
            => File.Exists(Path.Combine(ModelFolder(exePath, model), "model.bin"));

        // ---- The state of the download (shown by the page) ----

        private static readonly object s_gate = new object();
        private static bool s_running;
        private static bool? s_ok;
        private static string s_text;
        private static int? s_percent;
        // (the .exe of the last download that ended well: it was started once, see Start)
        private static string s_startedExe;

        /// <summary>This .exe was started once at the end of a download (it works: no 'Check' needed).</summary>
        public static bool StartedAfterDownload(string exePath)
        {
            lock (s_gate)
                return s_startedExe != null && exePath != null && string.Equals(
                    Path.GetFullPath(s_startedExe),
                    Path.GetFullPath(exePath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        /// <summary>{ running, ok (null while running), text, percent }; null: no download since the start.</summary>
        public static object GetState()
        {
            lock (s_gate)
                return s_text == null ? null : new { running = s_running, ok = s_ok, text = s_text, percent = s_percent };
        }

        private static void Report(string text, int? percent = null)
        {
            lock (s_gate)
            {
                s_text = text;
                s_percent = percent;
            }
        }

        /// <summary>
        /// Starts the download in the background: the program when exePath is null, and the model when it's not next to the program yet;
        /// then, when saveExePath is given, saveExePath(its .exe) (the error, or null): the configuration changed only once the program
        /// and its model are both there. Returns the error that stops it from starting, or null.
        /// </summary>
        public static string Start(string exePath, string model, Func<string, string> saveExePath)
        {
            lock (s_gate)
            {
                if (s_running)
                    return "It's already downloading.";
                if (exePath == null && SystemName == null)
                    return "There is no Faster-Whisper-XXL for this system (only Windows and Linux): install Whisper yourself, then give its path.";
                s_running = true;
                s_ok = null;
                s_text = "Starting…";
                s_percent = null;
            }
            Task.Run(async () =>
            {
                bool ok;
                string text;
                string startedExe = null;
                try
                {
                    var exe = exePath ?? await InstallProgramAsync();
                    if (!string.IsNullOrWhiteSpace(model) && !HasModel(exe, model))
                        await DownloadModelAsync(exe, model);
                    if (saveExePath != null)
                    {
                        var error = saveExePath(exe);
                        if (error != null)
                            throw new Exception($"installed in '{Path.GetDirectoryName(exe)}', but its path can't be saved: {error}");
                    }
                    // (started once: the first start after a download can take minutes (ex. an antivirus that looks at its thousands of
                    //  new files); done here, it's not the first transcription or 'Check' that waits)
                    Report("Starting it once (the first start can take a few minutes)…");
                    var notStarting = await StartsAsync(exe, TimeSpan.FromMinutes(5));
                    if (notStarting != null)
                        throw new Exception(notStarting);
                    ok = true;
                    text = "Whisper is ready.";
                    startedExe = exe;
                }
                catch (Exception ex)
                {
                    ok = false;
                    text = $"Stopped: {ex.Message} 'Download' again continues where it stopped.";
                }
                lock (s_gate)
                {
                    s_running = false;
                    s_ok = ok;
                    s_startedExe = startedExe;
                    s_text = text;
                    s_percent = null;
                }
            });
            return null;
        }

        /// <summary>Starts faster-whisper with '--version': null when it answers in time, otherwise what went wrong.</summary>
        internal static async Task<string> StartsAsync(string exe, TimeSpan timeout)
        {
            try
            {
                using var process = new System.Diagnostics.Process
                {
                    StartInfo = new System.Diagnostics.ProcessStartInfo(exe, "--version")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        // (its own input, closed: see SetupAssistant.CheckWhisper)
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    }
                };
                process.Start();
                process.StandardInput.Close();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var cancel = new CancellationTokenSource(timeout);
                try
                {
                    await process.WaitForExitAsync(cancel.Token);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(true); } catch (Exception) { }
                    return $"it didn't answer in {timeout.TotalMinutes:0} minutes.";
                }
                var output = (await stdout) + (await stderr);
                if (process.ExitCode != 0)
                {
                    var first = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                    return $"it doesn't start correctly (exit code {process.ExitCode}){(first != null ? $": {first}" : ".")}";
                }
                // (ex. 'faster-whisper-xxl.exe 1.1.1': another program that ends without error is not Whisper)
                if (output.IndexOf("whisper", StringComparison.OrdinalIgnoreCase) < 0)
                    return "it's not Faster-Whisper (it doesn't answer like it).";
                return null;
            }
            catch (Exception ex)
            {
                return $"it can't be started: {ex.Message}";
            }
        }

        private static readonly HttpClient s_http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            // (the time to get an answer; a download that stalls: see DownloadFileAsync)
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("FunscriptToolbox", "1.0"));
            return client;
        }

        /// <summary>Downloads the program (the archive of the last release for this system) and unpacks it in InstallFolder; returns its .exe.</summary>
        private static async Task<string> InstallProgramAsync()
        {
            Report("Looking for the last release of Faster-Whisper-XXL…");
            var release = JObject.Parse(await s_http.GetStringAsync(ReleaseUrl));
            var asset = (release["assets"] as JArray ?? new JArray())
                .OfType<JObject>()
                .Where(a => ((string)a["name"] ?? "").EndsWith($"_{SystemName}.7z", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => (DateTime?)a["created_at"] ?? DateTime.MinValue)
                .FirstOrDefault()
                ?? throw new Exception($"no '_{SystemName}.7z' file in the release on GitHub.");
            var name = (string)asset["name"];

            var toolsFolder = Path.GetDirectoryName(InstallFolder);
            Directory.CreateDirectory(toolsFolder);
            var downloadFolder = InstallFolder + ".download";
            // (the archive, what's unpacked from it (about 3.5 times its size, both there until the end), the model (about 3 GB); minus
            //  what's already downloaded)
            CheckFreeSpace(toolsFolder, (long)asset["size"] * 9 / 2 + (3L << 30) - SizeOf(downloadFolder));
            Directory.CreateDirectory(downloadFolder);
            var archivePath = Path.Combine(downloadFolder, name);
            await DownloadFileAsync((string)asset["browser_download_url"], archivePath, "Downloading the program");

            // (unpacked aside, then moved: a folder without its .exe until everything is there)
            var unpackFolder = InstallFolder + ".unpacking";
            if (Directory.Exists(unpackFolder))
                Directory.Delete(unpackFolder, recursive: true);
            Unpack(archivePath, unpackFolder);
            if (!Directory.Exists(InstallFolder))
                Directory.Move(unpackFolder, InstallFolder);
            else
            {
                // (already there, ex. its '_models' downloaded before: the rest replaced)
                foreach (var dir in Directory.GetDirectories(unpackFolder))
                {
                    var dest = Path.Combine(InstallFolder, Path.GetFileName(dir));
                    if (Directory.Exists(dest))
                        Directory.Delete(dest, recursive: true);
                    Directory.Move(dir, dest);
                }
                foreach (var file in Directory.GetFiles(unpackFolder))
                    File.Move(file, Path.Combine(InstallFolder, Path.GetFileName(file)), overwrite: true);
                Directory.Delete(unpackFolder, recursive: true);
            }
            Directory.Delete(downloadFolder, recursive: true);

            var exe = InstalledExe;
            if (!File.Exists(exe))
                throw new Exception($"'{ExeName}' is not in what was downloaded.");
            // (Linux: the archive doesn't keep 'executable')
            if (!OperatingSystem.IsWindows())
            {
                foreach (var file in new[] { exe, Path.Combine(InstallFolder, "ffmpeg") }.Where(File.Exists))
                    File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
            return exe;
        }

        private static void Unpack(string archivePath, string folder)
        {
            // (this archive needs a big LZMA2 dictionary, more than what SharpCompress allows by default; it comes from the release of
            //  Purfview on GitHub)
            DictionarySizeLimits.Lzma2 = 1536L << 20;
            DictionarySizeLimits.Lzma = 1536L << 20;
            var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            using var archive = SevenZipArchive.OpenArchive(archivePath);
            var total = Math.Max(1, archive.Entries.Where(e => !e.IsDirectory).Sum(e => e.Size));
            long done = 0;
            // (a solid archive: read in its order, in one pass)
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                if (reader.Entry.IsDirectory)
                    continue;
                var key = (reader.Entry.Key ?? "").Replace('\\', '/');
                var relative = key.StartsWith(ArchiveTopFolder, StringComparison.OrdinalIgnoreCase) ? key.Substring(ArchiveTopFolder.Length) : key;
                var dest = Path.GetFullPath(Path.Combine(folder, relative));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new Exception($"a file of the archive goes outside of its folder ('{key}').");
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                using (var output = File.Create(dest))
                    reader.WriteEntryTo(output);
                done += reader.Entry.Size;
                Report($"Unpacking the program: {done >> 20} / {total >> 20} MB", (int)(done * 100 / total));
            }
        }

        /// <summary>Downloads the files of the model (Hugging Face 'Systran/faster-whisper-&lt;model&gt;') in the '_models' folder next to the .exe.</summary>
        private static async Task DownloadModelAsync(string exe, string model)
        {
            var repo = "Systran/faster-whisper-" + ModelName(model);
            Report($"Looking for the model '{model}'…");
            JObject info;
            try
            {
                info = JObject.Parse(await s_http.GetStringAsync($"https://huggingface.co/api/models/{repo}"));
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound || ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new Exception($"there is no model '{model}' to download ('{repo}' on Hugging Face).");
            }
            var files = (info["siblings"] as JArray ?? new JArray())
                .Select(s => (string)s["rfilename"])
                .Where(f => !string.IsNullOrEmpty(f) && !f.StartsWith(".") && !f.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (!files.Contains("model.bin"))
                throw new Exception($"'{repo}' on Hugging Face has no 'model.bin'.");

            var folder = ModelFolder(exe, model);
            var downloadFolder = folder + ".download";
            Directory.CreateDirectory(downloadFolder);
            CheckFreeSpace(downloadFolder, (3L << 30) - SizeOf(downloadFolder));
            foreach (var file in files)
                await DownloadFileAsync($"https://huggingface.co/{repo}/resolve/main/{file}", Path.Combine(downloadFolder, file), $"Downloading the model '{model}' ({file})");
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            Directory.Move(downloadFolder, folder);
        }

        private static long SizeOf(string folder)
            => Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;

        /// <summary>Stops when the disk of the folder has less than 'needed' bytes free (not known, ex. a network path: not checked).</summary>
        private static void CheckFreeSpace(string folder, long needed)
        {
            long free;
            try
            {
                free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))).AvailableFreeSpace;
            }
            catch (Exception)
            {
                return;
            }
            if (free < needed)
                throw new Exception($"not enough space on the disk of '{folder}': about {(needed >> 30) + 1} GB needed, {free >> 30} GB free.");
        }

        /// <summary>Downloads a file, continued from its '.part' when there is one; a download that gets nothing for a minute stops.</summary>
        private static async Task DownloadFileAsync(string url, string path, string label)
        {
            if (File.Exists(path))
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var part = path + ".part";
            var have = File.Exists(part) ? new FileInfo(part).Length : 0;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (have > 0)
                request.Headers.Range = new RangeHeaderValue(have, null);
            using var response = await s_http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (have > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                // (the '.part' was complete)
                File.Move(part, path);
                return;
            }
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.PartialContent)
                have = 0;
            var total = have + (response.Content.Headers.ContentLength ?? 0);
            using (var source = await response.Content.ReadAsStreamAsync())
            using (var output = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write))
            {
                var buffer = new byte[1 << 20];
                var done = have;
                while (true)
                {
                    int read;
                    using (var stalled = new CancellationTokenSource(TimeSpan.FromMinutes(1)))
                    {
                        try
                        {
                            read = await source.ReadAsync(buffer, stalled.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            throw new Exception($"the download of '{Path.GetFileName(path)}' stalled (nothing received for a minute).");
                        }
                    }
                    if (read == 0)
                        break;
                    await output.WriteAsync(buffer.AsMemory(0, read));
                    done += read;
                    Report(total > 0 ? $"{label}: {done >> 20} / {total >> 20} MB" : $"{label}: {done >> 20} MB", total > 0 ? (int)(done * 100 / total) : null);
                }
                if (total > 0 && done < total)
                    throw new Exception($"the download of '{Path.GetFileName(path)}' ended early ({done >> 20} / {total >> 20} MB).");
            }
            File.Move(part, path);
        }
    }
}
