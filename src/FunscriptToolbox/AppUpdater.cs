using FunscriptToolbox.Properties;
using log4net;
using Newtonsoft.Json.Linq;
using SharpCompress.Readers;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;

namespace FunscriptToolbox
{
    /// <summary>
    /// A new version of FunscriptToolbox (the web UI of subtitles.create):
    /// - only with 'subtitles.create --appupdate' (in the scripts installed, '--FSTB-CreateSubtitles' / 'FSTB-SubtitlesServer', and in
    ///   FSTB_EXTRA_ARGS of docker/docker-compose.yml: the user can remove it);
    /// - in Docker: only said ('⬆ &lt;version&gt;': update the image, see DockerUpdateHint), never installed;
    /// - looked for at the start, then every day: the last release of GitHub that is not a prerelease (stable versions only);
    /// - '⬆ &lt;version&gt;' in the page: the package of the same kind as this one (the same system, 'full' / 'partial') is downloaded in
    ///   '.update\&lt;version&gt;' (next to the application: the same disk, the files are only renamed), checked (its size, its sha256) and unpacked;
    /// - then, once no scene is running (the scenes pause at their next safe point, like 'Close'; 'Don't update' cancels it), it's
    ///   installed: each file of the application renamed '&lt;name&gt;.fstb-old' (possible while it runs), the new one moved in its place
    ///   (everything put back if one fails), and the application is started again with the same arguments (the page reloads by itself);
    ///   the old files are deleted at the next start (see CleanUpAfterUpdate);
    /// - kept: the settings changed in FunscriptToolbox.dll.config (the ones not at the default value of this version: written in the new
    ///   one), a script changed by the user (ex. 'FSTB-SubtitlesServer.bat', its WORK_FOLDER: the new one written next to it, '.new'; not
    ///   changed: the same as the one the last update installed, see InstalledScriptsFileName; before the first update: kept), and
    ///   everything that is not in the package (ex. 'Tools': ffmpeg, Whisper).
    /// Never installed over a build of the developer (not 'Release', or a version of 'git describe' between two tags, ex. '-2-g100dfab').
    /// </summary>
    internal sealed class AppUpdater
    {
        private static readonly ILog rs_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private const string LatestReleaseApiUrl = "https://api.github.com/repos/Zalunda/FunscriptToolbox/releases/latest";
        private const string ReleasesPageUrl = "https://github.com/Zalunda/FunscriptToolbox/releases";
        private static readonly TimeSpan rs_checkInterval = TimeSpan.FromHours(24);

        private static string AppFolder => AppContext.BaseDirectory;
        private static string UpdateFolder => Path.Combine(AppFolder, ".update");
        /// <summary>The file of the application replaced by an update, until it's deleted (see CleanUpAfterUpdate).</summary>
        private const string OldSuffix = ".fstb-old";
        /// <summary>In UpdateFolder: the old files to delete at the next start (they are still in use until the application ends).</summary>
        private const string CleanUpListFileName = "to-delete.txt";
        private const string SettingsFileName = "FunscriptToolbox.dll.config";

        // ---- The version of this application ----

        /// <summary>The version of this application (ex. '3.4.0', '4.0.0-alpha2-2-g100dfab'), without the commit added by the build ('+...').</summary>
        public static string CurrentVersion { get; } = ReadCurrentVersion();

        private static string ReadCurrentVersion()
        {
            var assembly = Assembly.GetExecutingAssembly();
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString()
                ?? "?";
            var plus = version.IndexOf('+');
            return (plus >= 0 ? version.Substring(0, plus) : version).TrimStart('v');
        }

        /// <summary>
        /// The version compared with the releases: a build between two tags (ex. '3.2.0-15-gabc1234', the image ':edge') as the tag it
        /// comes after ('3.2.0'; otherwise, as a prerelease, it would be older than it).
        /// </summary>
        private static string ComparableCurrentVersion => Regex.Replace(CurrentVersion, @"-\d+-g[0-9a-f]{7,}$", "", RegexOptions.IgnoreCase);

        /// <summary>In Docker: how to update (the image, not the application in it).</summary>
        private const string DockerUpdateHint = "update the image: 'docker compose pull', then 'docker compose up -d' (see the README of Docker)";

        /// <summary>Why this application is a build of the developer, never replaced by an update (null: a release).</summary>
        private static string DevelopmentBuildReason
        {
            get
            {
                var configuration = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration;
                if (!string.Equals(configuration, "Release", StringComparison.OrdinalIgnoreCase))
                    return $"this is a '{configuration ?? "?"}' build, not a release";
                if (Regex.IsMatch(CurrentVersion, @"-\d+-g[0-9a-f]{7,}$", RegexOptions.IgnoreCase))
                    return $"this is a build between two versions ({CurrentVersion}), not a release";
                return null;
            }
        }

        /// <summary>'4.0.0-alpha4' => (4.0.0, "alpha4"); null: not a version.</summary>
        private static (Version Number, string PreRelease)? ParseVersion(string text)
        {
            var match = Regex.Match(text?.Trim() ?? "", @"^v?(?<n>\d+(\.\d+){0,3})(-(?<p>[0-9A-Za-z.-]+))?(\+.*)?$");
            if (!match.Success)
                return null;
            var parts = match.Groups["n"].Value.Split('.').Select(int.Parse).ToList();
            while (parts.Count < 3)
                parts.Add(0);
            var number = parts.Count == 3 ? new Version(parts[0], parts[1], parts[2]) : new Version(parts[0], parts[1], parts[2], parts[3]);
            return (number, match.Groups["p"].Success ? match.Groups["p"].Value : null);
        }

        /// <summary>Like semantic versioning: the numbers, then a prerelease before its release ('4.0.0-alpha4' &lt; '4.0.0'). Null: one isn't a version.</summary>
        internal static int? CompareVersions(string a, string b)
        {
            var va = ParseVersion(a);
            var vb = ParseVersion(b);
            if (va == null || vb == null)
                return null;
            var byNumber = va.Value.Number.CompareTo(vb.Value.Number);
            if (byNumber != 0)
                return byNumber;
            var pa = va.Value.PreRelease;
            var pb = vb.Value.PreRelease;
            if (pa == null || pb == null)
                return pa == null ? (pb == null ? 0 : 1) : -1;
            var ia = pa.Split('.');
            var ib = pb.Split('.');
            for (var i = 0; i < Math.Min(ia.Length, ib.Length); i++)
            {
                var isNumberA = int.TryParse(ia[i], out var na);
                var isNumberB = int.TryParse(ib[i], out var nb);
                var byPart = isNumberA && isNumberB ? na.CompareTo(nb)
                    : isNumberA ? -1
                    : isNumberB ? 1
                    : string.CompareOrdinal(ia[i], ib[i]);
                if (byPart != 0)
                    return byPart;
            }
            return ia.Length.CompareTo(ib.Length);
        }

        // ---- The package of this application ----

        /// <summary>The system in the name of the packages (ex. 'windows-x64'); null: there is none for this system.</summary>
        private static string PackageSystem =>
            OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64 ? "windows-x64"
            : OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.X64 ? "linux-x64"
            : OperatingSystem.IsMacOS() && RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "osx-arm64"
            : null;

        private static string PackageExtension => OperatingSystem.IsWindows() ? ".zip" : ".tar.gz";

        /// <summary>
        /// 'full' (.NET included: its runtimeconfig.json has 'includedFrameworks') or 'partial' (.NET installed on the computer: 'framework' /
        /// 'frameworks'); null: unknown.
        /// </summary>
        private static string ReadPackageKind(string folder)
        {
            var runtimeOptions = ReadRuntimeOptions(folder);
            if (runtimeOptions == null)
                return null;
            return runtimeOptions["includedFrameworks"] != null ? "full"
                : runtimeOptions["framework"] != null || runtimeOptions["frameworks"] != null ? "partial"
                : null;
        }

        private static JObject ReadRuntimeOptions(string folder)
        {
            var path = Path.Combine(folder, "FunscriptToolbox.runtimeconfig.json");
            return File.Exists(path) ? JObject.Parse(File.ReadAllText(path))["runtimeOptions"] as JObject : null;
        }

        /// <summary>The version of .NET a 'partial' package needs (null: none found).</summary>
        private static Version ReadNeededDotNetVersion(string folder)
        {
            var runtimeOptions = ReadRuntimeOptions(folder);
            var frameworks = runtimeOptions?["frameworks"] as JArray ?? new JArray(runtimeOptions?["framework"] ?? new JObject());
            var version = frameworks.OfType<JObject>()
                .Where(f => (string)f["name"] == "Microsoft.NETCore.App")
                .Select(f => (string)f["version"])
                .FirstOrDefault();
            return version != null && Version.TryParse(version, out var parsed) ? parsed : null;
        }

        /// <summary>Why an update can't be installed here, whatever the version (null: it can).</summary>
        private static string FindInstallImpossibleReason(string packageKind)
        {
            var reason = DevelopmentBuildReason;
            if (reason != null)
                return reason;
            if (PackageSystem == null)
                return $"there is no package of FunscriptToolbox for this system ({RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture})";
            if (packageKind == null)
                return $"the kind of this installation ('full' or 'partial') is unknown: 'FunscriptToolbox.runtimeconfig.json' not found / not understood in '{AppFolder}'";
            try
            {
                var test = Path.Combine(AppFolder, $".write-test-{Environment.ProcessId}");
                File.WriteAllText(test, "");
                File.Delete(test);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return $"FunscriptToolbox can't write in its folder '{AppFolder}' ({ex.Message})";
            }
            return null;
        }

        // ---- State (shown in the page, see GetInfo) ----

        private enum Step { None, Downloading, Ready, Failed }

        private readonly object r_lock = new object();
        private readonly Action r_onReadyToInstall;
        private readonly Action<string> r_info;
        private readonly Action<string> r_warn;
        private readonly string r_packageKind;
        private readonly string r_installImpossibleReason;
        private readonly bool r_isInContainer;

        private string m_latestVersion;     // (only when it's newer than this one)
        private string m_releasePageUrl;
        private string m_assetName;
        private string m_assetUrl;
        private string m_assetDigest;
        private long m_assetSize;
        private string m_assetMissingReason;
        private string m_checkError;
        private string m_announcedVersion;
        private Step m_step;
        private string m_progress;
        private string m_error;
        private bool m_isInstallRequested;
        private string m_preparedVersion;
        private string m_preparedFolder;

        /// <param name="onReadyToInstall">Asked to install (downloaded, and the user asked for it): the closing mode, see WebUiOutput.RequestCloseForUpdate.</param>
        /// <param name="info">A message for the user (the General log).</param>
        /// <param name="warn">A problem for the user.</param>
        /// <param name="isInContainer">In Docker: a new version is only said (the image is updated, not the application in it).</param>
        public AppUpdater(Action onReadyToInstall, Action<string> info, Action<string> warn, bool isInContainer)
        {
            r_onReadyToInstall = onReadyToInstall;
            r_info = info;
            r_warn = warn;
            r_isInContainer = isInContainer;
            if (isInContainer)
            {
                r_installImpossibleReason = $"in Docker, {DockerUpdateHint}";
                return;
            }
            try
            {
                r_packageKind = ReadPackageKind(AppFolder);
            }
            catch (Exception ex)
            {
                rs_log.Warn("Can't read FunscriptToolbox.runtimeconfig.json.", ex);
            }
            r_installImpossibleReason = FindInstallImpossibleReason(r_packageKind);
        }

        /// <summary>A message for the user: in the page (the General log) and in the log file.</summary>
        private void Info(string message)
        {
            rs_log.Info(message);
            r_info(message);
        }

        private void Warn(string message)
        {
            rs_log.Warn(message);
            r_warn(message);
        }

        /// <summary>What the installation did: also written in the console when the new version is started (the page is gone by then).</summary>
        private readonly List<(string Message, bool IsWarning)> r_installNotes = new List<(string, bool)>();

        private void InstallNote(string message, bool isWarning = false)
        {
            if (isWarning) Warn(message); else Info(message);
            r_installNotes.Add((message, isWarning));
        }

        /// <summary>Looks for a new version now, then every day (in the background).</summary>
        public void StartChecking()
        {
            new Thread(() =>
            {
                while (true)
                {
                    Check();
                    Thread.Sleep(rs_checkInterval);
                }
            })
            { IsBackground = true, Name = "AppUpdaterCheck" }.Start();
        }

        private void Check()
        {
            try
            {
                var release = JObject.Parse(FfmpegInstaller.Http.GetStringAsync(LatestReleaseApiUrl).GetAwaiter().GetResult());
                var version = ((string)release["tag_name"] ?? "").Trim().TrimStart('v');
                var isNewer = CompareVersions(version, ComparableCurrentVersion) > 0;
                var suffix = $"-{PackageSystem}-{r_packageKind}{PackageExtension}";
                var asset = (release["assets"] as JArray ?? new JArray())
                    .OfType<JObject>()
                    .FirstOrDefault(a => PackageSystem != null && r_packageKind != null
                        && ((string)a["name"] ?? "").EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
                rs_log.Info($"Last version of FunscriptToolbox on GitHub: {version} (this one: {CurrentVersion}){(isNewer ? ": newer" : "")}.");
                var announce = false;
                lock (r_lock)
                {
                    m_checkError = null;
                    // (a download / an installation in progress: for the version it started with)
                    if (m_step == Step.Downloading || m_step == Step.Ready)
                        return;
                    m_latestVersion = isNewer ? version : null;
                    m_releasePageUrl = (string)release["html_url"] ?? ReleasesPageUrl;
                    m_assetName = (string)asset?["name"];
                    m_assetUrl = (string)asset?["browser_download_url"];
                    m_assetDigest = (string)asset?["digest"];
                    m_assetSize = (long?)asset?["size"] ?? 0;
                    m_assetMissingReason = asset == null && r_installImpossibleReason == null
                        ? $"the version {version} has no package '{suffix.TrimStart('-')}' on GitHub"
                        : null;
                    if (isNewer && m_announcedVersion != version)
                    {
                        m_announcedVersion = version;
                        announce = true;
                    }
                }
                if (announce)
                    Info(r_isInContainer
                        ? $"FunscriptToolbox {version} is available (this one: {CurrentVersion}): {DockerUpdateHint}."
                        : $"FunscriptToolbox {version} is available (this one: {CurrentVersion}): '⬆ {version}' at the top of the page.");
            }
            catch (Exception ex)
            {
                rs_log.Warn("Can't look for a new version of FunscriptToolbox.", ex);
                lock (r_lock)
                {
                    m_checkError = ex.Message;
                }
            }
        }

        /// <summary>For the page (the state of the web UI, see WebUiOutput.CreateSnapshot).</summary>
        public object GetInfo()
        {
            lock (r_lock)
            {
                var reason = r_installImpossibleReason ?? m_assetMissingReason;
                return new
                {
                    current = CurrentVersion,
                    latest = m_latestVersion,
                    url = m_releasePageUrl ?? ReleasesPageUrl,
                    sizeMb = m_assetSize > 0 ? Math.Round(m_assetSize / 1048576.0, 1) : (double?)null,
                    canInstall = reason == null,
                    reason,
                    inContainer = r_isInContainer,
                    step = m_step.ToString().ToLowerInvariant(),
                    progress = m_progress,
                    error = m_error,
                    requested = m_isInstallRequested,
                    checkError = m_checkError
                };
            }
        }

        /// <summary>'⬆ &lt;version&gt;' in the page: downloaded (if not yet), then installed once nothing runs. Null: OK; otherwise, why not.</summary>
        public string RequestInstall()
        {
            bool isReady;
            lock (r_lock)
            {
                if (m_latestVersion == null)
                    return "There is no new version.";
                var reason = r_installImpossibleReason ?? m_assetMissingReason;
                if (reason != null)
                    return $"It can't be installed from here: {reason}.";
                m_isInstallRequested = true;
                isReady = m_step == Step.Ready;
                if (!isReady && m_step != Step.Downloading)
                {
                    m_step = Step.Downloading;
                    m_error = null;
                    m_progress = null;
                    var (version, name, url, digest, size) = (m_latestVersion, m_assetName, m_assetUrl, m_assetDigest, m_assetSize);
                    new Thread(() => Download(version, name, url, digest, size)) { IsBackground = true, Name = "AppUpdaterDownload" }.Start();
                }
            }
            rs_log.Info($"Update of FunscriptToolbox asked ({(isReady ? "already downloaded" : "downloading")}).");
            if (isReady)
                r_onReadyToInstall();
            return null;
        }

        /// <summary>'Don't update': not installed (what is downloaded is kept: not downloaded again if it's asked again).</summary>
        public void CancelInstall()
        {
            lock (r_lock)
            {
                m_isInstallRequested = false;
            }
            rs_log.Info("Update of FunscriptToolbox cancelled.");
        }

        private void Download(string version, string assetName, string assetUrl, string digest, long size)
        {
            try
            {
                var folder = Path.Combine(UpdateFolder, version);
                Directory.CreateDirectory(folder);
                var archive = Path.Combine(folder, assetName);
                const string label = "Download";
                Info($"Downloading FunscriptToolbox {version} ('{assetName}') into '{folder}'...");
                FfmpegInstaller.DownloadFileAsync(
                    assetUrl,
                    archive,
                    label,
                    (text, isProgress) =>
                    {
                        lock (r_lock)
                        {
                            m_progress = text.StartsWith(label + ": ") ? text.Substring(label.Length + 2) : text;
                        }
                    },
                    notFoundHint: "the release was removed from GitHub?").GetAwaiter().GetResult();

                // (what GitHub says of the file: its size, its sha256; a file that doesn't match: deleted, downloaded again next time)
                var length = new FileInfo(archive).Length;
                if (size > 0 && length != size)
                {
                    File.Delete(archive);
                    throw new Exception($"'{assetName}' doesn't have the size given by GitHub ({length} bytes instead of {size}): deleted, try again.");
                }
                if (digest != null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    string actual;
                    using (var stream = File.OpenRead(archive))
                        actual = Convert.ToHexString(SHA256.HashData(stream));
                    if (!string.Equals(actual, digest.Substring("sha256:".Length), StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(archive);
                        throw new Exception($"'{assetName}' is not the file published on GitHub (its sha256 is different): deleted, try again.");
                    }
                }

                lock (r_lock)
                {
                    m_progress = "unpacking";
                }
                var files = Path.Combine(folder, "files");
                if (Directory.Exists(files))
                    Directory.Delete(files, recursive: true);
                Unpack(archive, files);
                var program = OperatingSystem.IsWindows() ? "FunscriptToolbox.exe" : "FunscriptToolbox";
                if (!File.Exists(Path.Combine(files, "FunscriptToolbox.dll")) || !File.Exists(Path.Combine(files, program)))
                    throw new Exception($"'{assetName}' doesn't have 'FunscriptToolbox.dll' / '{program}': not a package of FunscriptToolbox?");
                if (ReadPackageKind(files) == "partial")
                {
                    // (.NET installed on the computer: the version needed by the new one)
                    var needed = ReadNeededDotNetVersion(files);
                    if (needed != null && needed.Major > Environment.Version.Major)
                        throw new Exception($"FunscriptToolbox {version} needs .NET {needed.Major} (this one runs with .NET {Environment.Version.Major}): install .NET {needed.Major} (its 'runtime'), or install the 'full' package of {ReleasesPageUrl} by hand.");
                }

                bool isRequested;
                lock (r_lock)
                {
                    m_step = Step.Ready;
                    m_progress = null;
                    m_preparedVersion = version;
                    m_preparedFolder = files;
                    isRequested = m_isInstallRequested;
                }
                Info($"FunscriptToolbox {version} downloaded{(isRequested ? ": installed once no scene is running" : "")}.");
                if (isRequested)
                    r_onReadyToInstall();
            }
            catch (Exception ex)
            {
                rs_log.Error($"Can't download FunscriptToolbox {version}.", ex);
                lock (r_lock)
                {
                    m_step = Step.Failed;
                    m_error = ex.Message;
                    m_progress = null;
                    m_isInstallRequested = false;
                }
                Warn($"FunscriptToolbox {version} can't be downloaded: {ex.Message}");
            }
        }

        /// <summary>Unpacks a package (.zip, .tar.gz) in a folder; nothing outside of it.</summary>
        private static void Unpack(string archive, string folder)
        {
            Directory.CreateDirectory(folder);
            if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                // (refuses an entry outside of the folder)
                ZipFile.ExtractToDirectory(archive, folder);
                return;
            }
            var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            using var stream = File.OpenRead(archive);
            using var reader = ReaderFactory.OpenReader(stream);
            while (reader.MoveToNextEntry())
            {
                if (reader.Entry.IsDirectory)
                    continue;
                var key = (reader.Entry.Key ?? "").Replace('\\', '/').TrimStart('/');
                if (key.StartsWith("./"))
                    key = key.Substring(2);
                if (key.Length == 0)
                    continue;
                var path = Path.GetFullPath(Path.Combine(folder, key));
                if (!path.StartsWith(root, StringComparison.Ordinal))
                    throw new Exception($"the package has a file outside of its folder ('{reader.Entry.Key}').");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                using var output = File.Create(path);
                reader.WriteEntryTo(output);
            }
        }

        // ---- Installation ----

        /// <summary>
        /// Installs the version downloaded (once nothing runs anymore, and the web page is closed: its port is free for the new one), then
        /// starts it with the same arguments. Returns the exit code of the application (null: nothing installed, it ends as usual).
        /// </summary>
        public int? InstallAndRestart(string[] arguments, bool isBackgroundChild)
        {
            string version, files;
            lock (r_lock)
            {
                if (!m_isInstallRequested || m_step != Step.Ready)
                    return null;
                version = m_preparedVersion;
                files = m_preparedFolder;
            }

            // (another FunscriptToolbox of this folder installing it too: only one)
            FileStream installLock;
            try
            {
                installLock = new FileStream(Path.Combine(UpdateFolder, ".install.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                Warn($"FunscriptToolbox {version} is being installed by another FunscriptToolbox: not installed by this one.");
                return null;
            }
            using (installLock)
            {
                if (!Install(version, files))
                    return null;
            }
            return Restart(version, arguments, isBackgroundChild);
        }

        private bool Install(string version, string files)
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var replaced = new List<(string Target, string Old)>();
            var keptScripts = new List<string>();
            // (the scripts as installed by the last update: one still the same was not changed by the user, it's replaced)
            var installedScripts = ReadInstalledScripts();
            var newInstalledScripts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var file in Directory.GetFiles(files, "*", SearchOption.AllDirectories))
                {
                    var relative = Path.GetRelativePath(files, file);
                    var target = Path.Combine(AppFolder, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target));

                    // A script of the folder of the application changed by the user (ex. 'FSTB-SubtitlesServer.bat', its WORK_FOLDER): kept, the
                    // new one next to it. Changed: not the one of this version, nor the one installed by the last update (no update yet: we
                    // can't know, kept).
                    var isScript = relative.IndexOfAny(new[] { '\\', '/' }) < 0
                        && (relative.EndsWith(".bat", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".sh", StringComparison.OrdinalIgnoreCase));
                    if (isScript)
                    {
                        var newHash = HashFile(file);
                        newInstalledScripts[relative] = newHash;
                        if (File.Exists(target))
                        {
                            var currentHash = HashFile(target);
                            var isChangedByUser = currentHash != newHash
                                && !(installedScripts.TryGetValue(relative, out var installedHash) && installedHash == currentHash);
                            if (isChangedByUser)
                            {
                                File.Copy(file, target + ".new", overwrite: true);
                                keptScripts.Add(relative);
                                continue;
                            }
                        }
                    }

                    if (string.Equals(relative, SettingsFileName, StringComparison.OrdinalIgnoreCase) && File.Exists(target))
                        MergeSettings(target, file, stamp);

                    string old = null;
                    if (File.Exists(target))
                    {
                        old = target + OldSuffix;
                        if (File.Exists(old))
                        {
                            // (left by the update before, still in use: another name)
                            try { File.Delete(old); }
                            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { old = $"{target}{OldSuffix}-{stamp}"; }
                        }
                        // (possible while it runs, also on Windows: a file in use can be renamed, not replaced)
                        File.Move(target, old);
                    }
                    replaced.Add((target, old));
                    File.Move(file, target);
                    if (!OperatingSystem.IsWindows() && old != null)
                        File.SetUnixFileMode(target, File.GetUnixFileMode(old));
                }
                if (!OperatingSystem.IsWindows())
                {
                    // (an archive doesn't always keep 'executable')
                    var program = Path.Combine(AppFolder, "FunscriptToolbox");
                    File.SetUnixFileMode(program, File.GetUnixFileMode(program) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
            }
            catch (Exception ex)
            {
                // Everything put back as it was
                rs_log.Error($"Can't install FunscriptToolbox {version}: putting back the files of {CurrentVersion}.", ex);
                var problems = new List<string>();
                foreach (var (target, old) in Enumerable.Reverse(replaced))
                {
                    try
                    {
                        if (File.Exists(target))
                            File.Delete(target);
                        if (old != null)
                            File.Move(old, target);
                    }
                    catch (Exception undoException)
                    {
                        rs_log.Error($"Can't put back '{target}'.", undoException);
                        problems.Add(target);
                    }
                }
                lock (r_lock)
                {
                    m_step = Step.Failed;
                    m_error = ex.Message;
                    m_isInstallRequested = false;
                    // (what was unpacked is partly moved: unpacked again next time)
                    m_preparedFolder = null;
                }
                InstallNote($"FunscriptToolbox {version} can't be installed: {ex.Message}" + (problems.Count == 0
                    ? $" (the files of {CurrentVersion} were put back)."
                    : $" Some files of {CurrentVersion} couldn't be put back ({string.Join(", ", problems.Select(p => $"'{p}'"))}): install a version of {ReleasesPageUrl} by hand in '{AppFolder}'."),
                    isWarning: true);
                WriteInstallNotes();
                return false;
            }

            // (the old files: deleted at the next start, they are in use until this application ends)
            try
            {
                File.AppendAllLines(Path.Combine(UpdateFolder, CleanUpListFileName), replaced.Where(r => r.Old != null).Select(r => r.Old));
            }
            catch (Exception ex)
            {
                rs_log.Warn("Can't write the list of the old files to delete.", ex);
            }
            try
            {
                File.WriteAllText(Path.Combine(UpdateFolder, InstalledScriptsFileName), new JObject(newInstalledScripts.Select(kv => new JProperty(kv.Key, kv.Value))).ToString());
            }
            catch (Exception ex)
            {
                rs_log.Warn("Can't write the list of the scripts installed.", ex);
            }
            InstallNote($"FunscriptToolbox {version} installed in '{AppFolder}' (was {CurrentVersion}).");
            if (keptScripts.Count > 0)
                InstallNote($"Your version of {string.Join(", ", keptScripts.Select(s => $"'{s}'"))} is kept: the one of {version} is next to it ('.new'), to compare.", isWarning: true);
            return true;
        }

        /// <summary>In UpdateFolder: the scripts of the folder of the application as the last update installed them (their name, their sha256).</summary>
        private const string InstalledScriptsFileName = "installed-scripts.json";

        private static Dictionary<string, string> ReadInstalledScripts()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var path = Path.Combine(UpdateFolder, InstalledScriptsFileName);
                if (File.Exists(path))
                    foreach (var property in JObject.Parse(File.ReadAllText(path)).Properties())
                        result[property.Name] = (string)property.Value;
            }
            catch (Exception ex)
            {
                rs_log.Warn("Can't read the list of the scripts installed: the scripts that are not the ones of the new version are kept.", ex);
            }
            return result;
        }

        private static string HashFile(string path)
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }

        /// <summary>
        /// FunscriptToolbox.dll.config: the settings changed by the user (not at the default value of this version) written in the new one
        /// (its old file kept: '.bak-&lt;date&gt;').
        /// </summary>
        private void MergeSettings(string currentPath, string newPath, string stamp)
        {
            static IEnumerable<XElement> SettingsOf(XDocument document) => document.Root?
                .Element("applicationSettings")?
                .Elements()
                .SelectMany(section => section.Elements("setting"))
                ?? Enumerable.Empty<XElement>();
            static string ValueOf(XElement setting) => setting.Element("value")?.Value.Trim() ?? "";

            XDocument current;
            try
            {
                current = XDocument.Load(currentPath);
            }
            catch (Exception ex)
            {
                File.Copy(currentPath, $"{currentPath}.bak-{stamp}", overwrite: true);
                InstallNote($"'{SettingsFileName}' can't be read ({ex.Message}): the one of the new version is used (yours: '.bak-{stamp}').", isWarning: true);
                return;
            }
            var defaults = Settings.Default.Properties.Cast<SettingsProperty>()
                .ToDictionary(p => p.Name, p => (p.DefaultValue as string)?.Trim() ?? "");
            var changed = SettingsOf(current)
                .Select(s => (Name: (string)s.Attribute("name"), Value: ValueOf(s)))
                .Where(s => s.Name != null && defaults.TryGetValue(s.Name, out var defaultValue) && defaultValue != s.Value)
                .ToArray();
            if (changed.Length == 0)
                return;

            var updated = XDocument.Load(newPath, LoadOptions.PreserveWhitespace);
            var kept = new List<string>();
            var dropped = new List<string>();
            foreach (var (name, value) in changed)
            {
                var setting = SettingsOf(updated).FirstOrDefault(s => (string)s.Attribute("name") == name);
                var valueElement = setting?.Element("value");
                if (valueElement == null)
                {
                    dropped.Add($"{name} = '{value}'");
                    continue;
                }
                valueElement.Value = value;
                kept.Add($"{name} = '{value}'");
            }
            using (var writer = new StreamWriter(newPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
                updated.Save(writer, SaveOptions.DisableFormatting);
            File.Copy(currentPath, $"{currentPath}.bak-{stamp}", overwrite: true);
            if (kept.Count > 0)
                InstallNote($"'{SettingsFileName}': your settings kept: {string.Join(", ", kept)} (your old file: '.bak-{stamp}').");
            if (dropped.Count > 0)
                InstallNote($"'{SettingsFileName}': these settings of yours are not in the new version anymore: {string.Join(", ", dropped)} (your old file: '.bak-{stamp}').", isWarning: true);
        }

        /// <summary>What the installation did, in the console (the page is gone).</summary>
        private void WriteInstallNotes()
        {
            foreach (var (message, isWarning) in r_installNotes)
            {
                if (isWarning) Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine(message);
                Console.ResetColor();
            }
            r_installNotes.Clear();
        }

        /// <summary>Starts the new version with the same arguments (the page, opened, reloads by itself).</summary>
        private int? Restart(string version, string[] arguments, bool isBackgroundChild)
        {
            WriteInstallNotes();
            var dotnetHost = string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase);
            var program = dotnetHost
                ? Environment.ProcessPath
                : Path.Combine(AppFolder, OperatingSystem.IsWindows() ? "FunscriptToolbox.exe" : "FunscriptToolbox");
            var programArguments = (dotnetHost ? new[] { Path.Combine(AppFolder, "FunscriptToolbox.dll") } : Array.Empty<string>())
                .Concat(arguments.Where(a => !string.Equals(a, "--openbrowser", StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            // (with a console on Windows: in a new window, this one ends (its script continues, ex. its 'pause'); in the background: hidden;
            //  on Linux / macOS: in the same terminal, this one waits for it)
            var inNewWindow = OperatingSystem.IsWindows() && !isBackgroundChild;
            var waitForIt = !OperatingSystem.IsWindows() && !isBackgroundChild;
            var startInfo = new ProcessStartInfo(program)
            {
                UseShellExecute = inNewWindow,
                CreateNoWindow = isBackgroundChild,
                WorkingDirectory = Environment.CurrentDirectory
            };
            if (inNewWindow)
                startInfo.Arguments = string.Join(" ", programArguments.Select(QuoteWindowsArgument));
            else
                foreach (var argument in programArguments)
                    startInfo.ArgumentList.Add(argument);

            rs_log.Info($"Starting FunscriptToolbox {version}: {program} {string.Join(" ", programArguments)}");
            Process process;
            try
            {
                // (its log in the usual log file: this one stops writing in it)
                LogManager.Shutdown();
                process = Process.Start(startInfo) ?? throw new Exception("not started");
            }
            catch (Exception ex)
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine($"FunscriptToolbox {version} is installed, but it can't be started ({ex.Message}): start it again yourself.");
                Console.ResetColor();
                return 1;
            }
            if (waitForIt)
            {
                process.WaitForExit();
                return process.ExitCode;
            }
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine(isBackgroundChild
                ? $"FunscriptToolbox {version} installed and started (process {process.Id})."
                : $"FunscriptToolbox {version} installed: it continues in a new window (process {process.Id}). This one can be closed.");
            Console.ResetColor();
            return 0;
        }

        /// <summary>An argument for the command line of Windows (the rules of CommandLineToArgvW).</summary>
        private static string QuoteWindowsArgument(string argument)
        {
            if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
                return argument;
            var result = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in argument)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                result.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes);
                backslashes = 0;
                result.Append(c);
            }
            result.Append('\\', backslashes * 2);
            return result.Append('"').ToString();
        }

        /// <summary>
        /// At the start: the files replaced by the last update (not in use anymore) deleted, and the versions downloaded that are not newer
        /// than this one. Nothing to do: nothing is done (no folder read).
        /// </summary>
        public static void CleanUpAfterUpdate()
        {
            try
            {
                if (!Directory.Exists(UpdateFolder))
                    return;
                var list = Path.Combine(UpdateFolder, CleanUpListFileName);
                if (File.Exists(list))
                {
                    var remaining = new List<string>();
                    foreach (var old in File.ReadAllLines(list).Where(l => !string.IsNullOrWhiteSpace(l)).Distinct())
                    {
                        try
                        {
                            if (File.Exists(old))
                                File.Delete(old);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            // (still in use, ex. the application before is still closing, or another FunscriptToolbox: next time)
                            remaining.Add(old);
                        }
                    }
                    if (remaining.Count > 0)
                        File.WriteAllLines(list, remaining);
                    else
                        File.Delete(list);
                }
                foreach (var folder in Directory.GetDirectories(UpdateFolder))
                {
                    if (CompareVersions(Path.GetFileName(folder), CurrentVersion) <= 0)
                    {
                        try { Directory.Delete(folder, recursive: true); }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
                    }
                }
            }
            catch (Exception ex)
            {
                rs_log.Warn("Can't clean up after the last update.", ex);
            }
        }
    }
}
