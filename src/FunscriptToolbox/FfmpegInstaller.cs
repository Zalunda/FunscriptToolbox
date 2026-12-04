using Newtonsoft.Json.Linq;
using SharpCompress.Common;
using SharpCompress.Readers;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FunscriptToolbox
{
    /// <summary>
    /// ffmpeg / ffprobe for all the verbs, downloaded in '&lt;ToolsFolder&gt;\ffmpeg\&lt;version&gt;' (see ToolsLocation; by default 'Tools'
    /// next to FunscriptToolbox; a folder per version: a
    /// change of version doesn't touch the one in use by another FunscriptToolbox, and going back to a version downloads nothing).
    /// Which version: the setting 'FfmpegVersion' (FunscriptToolbox.dll.config): a version (the one tested with FunscriptToolbox; nothing
    /// is asked to internet when it's there), or 'latest' (the last release, looked for at each start).
    /// Where from: Windows: the 'full_build' of Gyan (GitHub 'GyanD/codexffmpeg', a release per version, kept), Linux: 'BtbN/FFmpeg-Builds'
    /// (with the NVIDIA decoding; only its last builds of the recent versions), macOS: the build server of Martin Riedl (a history of the
    /// versions). Linux and macOS: not tested.
    /// </summary>
    internal static class FfmpegInstaller
    {
        public const string LatestVersion = "latest";

        public static string ToolsFolder => Path.Combine(ToolsLocation.Folder, "ffmpeg");

        private static readonly string[] s_programs = { "ffmpeg", "ffprobe" };

        private static string ProgramFileName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

        public static bool IsInstalled(string folder) => s_programs.All(p => File.Exists(Path.Combine(folder, ProgramFileName(p))));

        /// <summary>
        /// The folder of the ffmpeg to use, downloaded first when it's not there (noDownload: never; then null when there is none).
        /// 'info' (text, isProgress) and 'warning': what is said to the user.
        /// </summary>
        public static string Prepare(string wantedVersion, bool noDownload, Action<string, bool> info, Action<string> warning)
        {
            var wanted = wantedVersion?.Trim();
            if (string.IsNullOrEmpty(wanted) || (wanted != LatestVersion && ToVersion(wanted) == null))
                throw new Exception($"The setting 'FfmpegVersion' of FunscriptToolbox.dll.config is '{wantedVersion}': it should be a version of ffmpeg (ex. '9.1') or '{LatestVersion}'.");

            if (wanted != LatestVersion)
            {
                var folder = Path.Combine(ToolsFolder, wanted);
                if (IsInstalled(folder))
                    return folder;
                if (noDownload)
                {
                    warning($"ffmpeg {wanted} is not in '{folder}' and it's not downloaded (--skipupdate): the videos can't be read.");
                    return null;
                }
                return InstallAsync(FindReleaseAsync(wanted).GetAwaiter().GetResult(), info).GetAwaiter().GetResult();
            }

            // ('latest': the last release; the newest version already there when internet doesn't answer)
            var newest = Directory.Exists(ToolsFolder)
                ? Directory.GetDirectories(ToolsFolder)
                    .Where(IsInstalled)
                    .Select(f => (folder: f, version: ToVersion(Path.GetFileName(f))))
                    .Where(x => x.version != null)
                    .OrderByDescending(x => x.version)
                    .Select(x => x.folder)
                    .FirstOrDefault()
                : null;
            if (noDownload)
            {
                if (newest == null)
                    warning($"There is no ffmpeg in '{ToolsFolder}' and it's not downloaded (--skipupdate): the videos can't be read.");
                return newest;
            }
            try
            {
                var release = FindReleaseAsync(null).GetAwaiter().GetResult();
                var folder = Path.Combine(ToolsFolder, release.Version);
                return IsInstalled(folder) ? folder : InstallAsync(release, info).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (newest != null)
            {
                warning($"The last version of ffmpeg can't be downloaded ({ex.Message}): ffmpeg {Path.GetFileName(newest)} is used.");
                return newest;
            }
        }

        /// <summary>'9.1' => 9.1.0.0 (a single number: '9' => 9.0); null: not a version (ex. '2026-11-30-git-b26a28e9f1').</summary>
        private static Version ToVersion(string text)
        {
            if (text == null || !Regex.IsMatch(text, @"^\d+(\.\d+){0,3}$"))
                return null;
            return Version.TryParse(text.Contains('.') ? text : text + ".0", out var version) ? version : null;
        }

        /// <summary>A version to download: the archives that have ffmpeg and ffprobe.</summary>
        private sealed record Release(string Version, string[] Urls);

        private static readonly HttpClient s_http = CreateHttpClient();

        /// <summary>The client for the downloads of the application (with the 'User-Agent' that GitHub needs; ex. the updates, see AppUpdater).</summary>
        internal static HttpClient Http => s_http;

        private static HttpClient CreateHttpClient()
        {
            // (the time to get an answer; a download that stalls: see DownloadFileAsync)
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            // (GitHub refuses a request without it)
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("FunscriptToolbox", "1.0"));
            return client;
        }

        /// <summary>Where a version (null: the last release) is downloaded from, for this system.</summary>
        private static async Task<Release> FindReleaseAsync(string version)
        {
            var arch = RuntimeInformation.OSArchitecture;
            if (OperatingSystem.IsWindows())
            {
                // (only x64 builds: they also run on Windows on ARM)
                if (version == null)
                {
                    var releases = JArray.Parse(await s_http.GetStringAsync("https://api.github.com/repos/GyanD/codexffmpeg/releases?per_page=100"));
                    version = releases
                        .Select(r => (string)r["tag_name"])
                        .Where(t => ToVersion(t) != null)
                        .OrderByDescending(ToVersion)
                        .FirstOrDefault()
                        ?? throw new Exception("no release of ffmpeg in 'GyanD/codexffmpeg' on GitHub.");
                }
                return new Release(version, new[] { $"https://github.com/GyanD/codexffmpeg/releases/download/{version}/ffmpeg-{version}-full_build.zip" });
            }
            if (OperatingSystem.IsLinux())
            {
                var system = arch == Architecture.X64 ? "linux64"
                    : arch == Architecture.Arm64 ? "linuxarm64"
                    : throw new Exception($"there is no ffmpeg to download for Linux on {arch}: install it yourself in '{ToolsFolder}\\<version>'.");
                var release = JObject.Parse(await s_http.GetStringAsync("https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/latest"));
                var offered = (release["assets"] as JArray ?? new JArray())
                    .Select(a => (name: (string)a["name"] ?? "", url: (string)a["browser_download_url"]))
                    .Select(a => (a.url, match: Regex.Match(a.name, $@"^ffmpeg-n(?<v>[\d.]+)-latest-{system}-gpl-\k<v>\.tar\.xz$")))
                    .Where(a => a.match.Success && ToVersion(a.match.Groups["v"].Value) != null)
                    .Select(a => (version: a.match.Groups["v"].Value, a.url))
                    .OrderByDescending(a => ToVersion(a.version))
                    .ToArray();
                var chosen = offered.FirstOrDefault(a => version == null || a.version == version);
                if (chosen.url == null)
                    throw new Exception(version == null
                        ? $"no ffmpeg for '{system}' in the last release of 'BtbN/FFmpeg-Builds' on GitHub."
                        : $"'BtbN/FFmpeg-Builds' doesn't offer ffmpeg {version} anymore (only: {string.Join(", ", offered.Select(a => a.version))}): change the setting 'FfmpegVersion'.");
                return new Release(chosen.version, new[] { chosen.url });
            }
            if (OperatingSystem.IsMacOS())
            {
                var system = arch == Architecture.X64 ? "amd64"
                    : arch == Architecture.Arm64 ? "arm64"
                    : throw new Exception($"there is no ffmpeg to download for macOS on {arch}: install it yourself in '{ToolsFolder}/<version>'.");
                const string server = "https://ffmpeg.martin-riedl.de";
                var page = await s_http.GetStringAsync($"{server}/info/history/macos/{system}/release");
                var builds = Regex.Matches(page, $@"/info/detail/macos/{system}/(?<id>\d+)_(?<v>[\d.]+)""")
                    .Select(m => (id: long.Parse(m.Groups["id"].Value), version: m.Groups["v"].Value))
                    .Where(b => ToVersion(b.version) != null)
                    .ToArray();
                var chosen = builds
                    .Where(b => version == null || b.version == version)
                    .OrderByDescending(b => ToVersion(b.version))
                    .ThenByDescending(b => b.id)
                    .FirstOrDefault();
                if (chosen.version == null)
                    throw new Exception(version == null
                        ? $"no release of ffmpeg for macOS {system} on '{server}'."
                        : $"no ffmpeg {version} for macOS {system} on '{server}': change the setting 'FfmpegVersion'.");
                var folder = $"{server}/download/macos/{system}/{chosen.id}_{chosen.version}";
                return new Release(chosen.version, s_programs.Select(p => $"{folder}/{p}.zip").ToArray());
            }
            throw new Exception($"there is no ffmpeg to download for this system: install it yourself in '{ToolsFolder}'.");
        }

        /// <summary>Downloads a version and unpacks ffmpeg / ffprobe in its folder (only once there: a folder without them is not used).</summary>
        private static async Task<string> InstallAsync(Release release, Action<string, bool> info)
        {
            var folder = Path.Combine(ToolsFolder, release.Version);
            using var installLock = TakeInstallLock(info);
            // (downloaded by another FunscriptToolbox while this one waited)
            if (IsInstalled(folder))
                return folder;

            info($"Downloading ffmpeg {release.Version} (needed to read the videos; once per version, it can take a few minutes) into '{folder}'...", false);
            var downloadFolder = folder + ".download";
            Directory.CreateDirectory(downloadFolder);
            var archives = release.Urls
                .Select(url => (url, path: Path.Combine(downloadFolder, Path.GetFileName(new Uri(url).LocalPath))))
                .ToArray();
            try
            {
                foreach (var (url, path) in archives)
                    await DownloadFileAsync(url, path, $"Downloading '{Path.GetFileName(path)}'", info);
            }
            catch (Exception) when (!Directory.EnumerateFileSystemEntries(downloadFolder).Any())
            {
                // (nothing to continue from, ex. a version that doesn't exist: no empty folder left)
                Directory.Delete(downloadFolder);
                throw;
            }

            // (unpacked aside, then moved: the folder of the version is there only with everything in it)
            var unpackFolder = folder + ".unpacking";
            if (Directory.Exists(unpackFolder))
                Directory.Delete(unpackFolder, recursive: true);
            Directory.CreateDirectory(unpackFolder);
            foreach (var (_, path) in archives)
                Unpack(path, unpackFolder, s_programs.Select(ProgramFileName).ToArray());
            var missing = s_programs.Where(p => !File.Exists(Path.Combine(unpackFolder, ProgramFileName(p)))).ToArray();
            if (missing.Length > 0)
                throw new Exception($"'{string.Join("', '", missing)}' is not in what was downloaded ({string.Join(", ", release.Urls)}).");
            if (!OperatingSystem.IsWindows())
            {
                // (an archive doesn't always keep 'executable')
                foreach (var p in s_programs)
                {
                    var file = Path.Combine(unpackFolder, ProgramFileName(p));
                    File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
            }
            // (a folder of the version without ffmpeg / ffprobe, ex. emptied by hand: replaced)
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            Directory.Move(unpackFolder, folder);
            Directory.Delete(downloadFolder, recursive: true);
            info($"ffmpeg {release.Version} downloaded.", false);
            return folder;
        }

        /// <summary>One download at a time, between all the FunscriptToolbox started (ex. the subtitles server and another verb).</summary>
        private static FileStream TakeInstallLock(Action<string, bool> info)
        {
            Directory.CreateDirectory(ToolsFolder);
            var path = Path.Combine(ToolsFolder, ".download.lock");
            var said = false;
            while (true)
            {
                try
                {
                    return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException)
                {
                    if (!said)
                        info("Another FunscriptToolbox is downloading ffmpeg: waiting for it...", false);
                    said = true;
                    Thread.Sleep(1000);
                }
            }
        }

        /// <summary>Takes files (ex. 'ffmpeg.exe', 'ffprobe.exe') from an archive (.zip, or .tar.xz), wherever they are in it, into the folder.</summary>
        private static void Unpack(string archivePath, string folder, string[] wanted)
        {
            if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.OpenRead(archivePath);
                foreach (var entry in zip.Entries.Where(e => wanted.Contains(e.Name)))
                    entry.ExtractToFile(Path.Combine(folder, entry.Name), overwrite: true);
                return;
            }
            // (the .tar.xz of BtbN needs a bigger LZMA2 dictionary than what SharpCompress allows by default (64 MB); it comes from its
            //  release on GitHub)
            DictionarySizeLimits.Lzma2 = Math.Max(DictionarySizeLimits.Lzma2, 1536L << 20);
            using var stream = File.OpenRead(archivePath);
            using var reader = ReaderFactory.OpenReader(stream);
            var found = 0;
            while (found < wanted.Length && reader.MoveToNextEntry())
            {
                var name = Path.GetFileName((reader.Entry.Key ?? "").Replace('\\', '/'));
                if (reader.Entry.IsDirectory || !wanted.Contains(name))
                    continue;
                using (var output = File.Create(Path.Combine(folder, name)))
                    reader.WriteEntryTo(output);
                found++;
            }
        }

        /// <summary>
        /// Downloads a file, continued from its '.part' when there is one; a download that gets nothing for a minute stops.
        /// (notFoundHint: what a '404 not found' can mean, in its error)
        /// </summary>
        internal static async Task DownloadFileAsync(string url, string path, string label, Action<string, bool> info,
            string notFoundHint = "a version that can't be downloaded? see the setting 'FfmpegVersion'")
        {
            if (File.Exists(path))
                return;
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
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new Exception($"'{url}' doesn't exist ({notFoundHint}).");
            if (!response.IsSuccessStatusCode)
                throw new Exception($"'{url}' can't be downloaded: {(int)response.StatusCode} {response.ReasonPhrase}.");
            if (response.StatusCode != HttpStatusCode.PartialContent)
                have = 0;
            var total = have + (response.Content.Headers.ContentLength ?? 0);
            using (var source = await response.Content.ReadAsStreamAsync())
            using (var output = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write))
            {
                var buffer = new byte[1 << 20];
                var done = have;
                var lastPercent = -1L;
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
                    var percent = total > 0 ? done * 100 / total : done >> 20;
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        info(total > 0 ? $"{label}: {done >> 20} / {total >> 20} MB" : $"{label}: {done >> 20} MB", true);
                    }
                }
                if (total > 0 && done < total)
                    throw new Exception($"the download of '{Path.GetFileName(path)}' ended early ({done >> 20} / {total >> 20} MB).");
            }
            File.Move(part, path);
        }
    }
}
