using FunscriptToolbox.Properties;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// The configuration files installed with the application, in the root folder of the subtitles (next to the main configuration):
    /// the main configuration and the '.override.config' of the root folder and of the workflow folders. They come with the application:
    /// a new version replaces them (the user's own changes: in the '.override.user.config', never touched; nor the '.private.config').
    /// Update: done by 'subtitles.create --updateconfig', at each start (the '_FSTB-CreateSubtitles' scripts, Docker; 'installation' only
    /// creates the scripts):
    /// - a file missing: created; except a file the user deleted (ex. a workflow folder not used): the installed files are listed in
    ///   '&lt;main&gt;.installation.json' (the version, and each file with the hash of what was installed), one listed but missing is not
    ///   created again (to get it back: remove its line, or the whole file); the main configuration: always created again;
    /// - a file the same as the one of this version: nothing;
    /// - a file different: renamed '&lt;name&gt;.bak-&lt;date&gt;-&lt;time&gt;' (not read by the application), then the one of this version written;
    ///   different from what was installed: changed by hand, said (the changes: to put in the '.override.user.config').
    /// </summary>
    internal static class ConfigInstaller
    {
        /// <summary>The files, by their path from the root folder ('/' between the folders), with their content.</summary>
        private static (string Path, string Content)[] GetFiles(string baseName)
        {
            var overrideName = baseName + ".override.config";
            return new[]
            {
                (baseName + ".config", SubtitleGeneratorConfigExample.GetExample()),
                (overrideName, Resources.__FSTB_SubtitleGenerator_override),
                ("Staging/" + overrideName, Resources.__FSTB_SubtitleGenerator_Staging_override),
                ("ManualHQWorkflow/" + overrideName, Resources.__FSTB_SubtitleGenerator_ManualHQWorkflow_override),
                ("ManualHQWorkflow-G4/" + overrideName, Resources.__FSTB_SubtitleGenerator_ManualHQWorkflow_G4_override),
                // (several speakers, 2D: choices of the scene now, 'speakers-choice' / 'video-choice' (a '[2D]' / '[Multi]' in a folder name))
                ("AutomaticHQWorkflow/" + overrideName, Resources.__FSTB_SubtitleGenerator_AutomaticHQWorkflow_override),
                // (where to move a scene once it's finished: nothing runs, what its steps made is shown in its Flow graph)
                ("FINISHED/" + overrideName, Resources.__FSTB_SubtitleGenerator_FINISHED_override)
            };
        }

        /// <summary>The version of the application (ex. '3.4.0', or '3.3.0-15-gabc1234' for a test build).</summary>
        private static string ApplicationVersion
        {
            get
            {
                var assembly = Assembly.GetExecutingAssembly();
                var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? assembly.GetName().Version?.ToString()
                    ?? "?";
                // (without the commit added by the build after a '+')
                var plus = version.IndexOf('+');
                return plus >= 0 ? version.Substring(0, plus) : version;
            }
        }

        /// <summary>Creates / updates the files in the folder of this main configuration (see the class); info / warn: what was done.</summary>
        public static void Update(string mainConfigPath, Action<string> info, Action<string> warn)
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(mainConfigPath));
            var baseName = Path.GetFileNameWithoutExtension(mainConfigPath);
            var mainName = Path.GetFileName(mainConfigPath);
            var listPath = Path.Combine(root, baseName + ".installation.json");
            var version = ApplicationVersion;

            // (what was installed before: none, ex. the first start, or an installation older than the list)
            JObject list = null;
            if (File.Exists(listPath))
            {
                try
                {
                    list = JObject.Parse(File.ReadAllText(listPath));
                }
                catch (Exception ex)
                {
                    warn($"'{Path.GetFileName(listPath)}' can't be read ({ex.Message}): read as if there was none (the files deleted are created again).");
                }
            }
            var previousVersion = (string)list?["Version"];
            var installed = list?["Files"] as JObject ?? new JObject();
            var newVersion = previousVersion != version;

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var created = new List<string>();
            var replaced = new List<string>();
            var changedByHand = new List<string>();
            var keptDeleted = new List<string>();
            var files = new JObject();
            foreach (var (relative, content) in GetFiles(baseName))
            {
                var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                var hash = Hash(content);
                var installedHash = (string)installed[relative];
                if (!File.Exists(path))
                {
                    // (listed but missing: deleted by the user, not created again; the main configuration is needed)
                    if (installedHash != null && !string.Equals(relative, mainName, StringComparison.OrdinalIgnoreCase))
                    {
                        keptDeleted.Add(relative);
                        files[relative] = installedHash;
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, content, Encoding.UTF8);
                    created.Add(relative);
                }
                else
                {
                    var onDisk = Hash(File.ReadAllText(path));
                    if (onDisk != hash)
                    {
                        var backup = path + ".bak-" + stamp;
                        File.Move(path, backup);
                        File.WriteAllText(path, content, Encoding.UTF8);
                        replaced.Add($"{relative} (the old one: {Path.GetFileName(backup)})");
                        if (installedHash != null && onDisk != installedHash)
                            changedByHand.Add(relative);
                    }
                }
                files[relative] = hash;
            }

            // (the list written only when it changed: not at each start)
            var newList = new JObject
            {
                ["Comment"] = "The configuration files installed by FunscriptToolbox (replaced by a new version). One deleted is not created again: to get it back, remove its line.",
                ["Version"] = version,
                ["Files"] = files
            };
            if (list == null || !JToken.DeepEquals(list, newList))
                File.WriteAllText(listPath, newList.ToString(Formatting.Indented), new UTF8Encoding(false));

            var from = previousVersion != null && newVersion ? $" (was {previousVersion})" : "";
            if (created.Count > 0)
                info($"Configuration of version {version}{from}: created {string.Join(", ", created.Select(f => $"'{f}'"))}.");
            if (replaced.Count > 0)
                info($"Configuration of version {version}{from}: replaced {string.Join(", ", replaced.Select(f => $"'{f}'"))}.");
            if (changedByHand.Count > 0)
                warn($"These files were changed by hand since they were installed: {string.Join(", ", changedByHand.Select(f => $"'{f}'"))}. " +
                    $"Your version is in its '.bak-{stamp}'. Your changes: in a '{baseName}.override.user.config' (never replaced); your own " +
                    "workflow: in a folder with another name (never replaced either).");
            if (keptDeleted.Count > 0 && newVersion)
                info($"Not created again (deleted): {string.Join(", ", keptDeleted.Select(f => $"'{f}'"))}. To get one back: remove its line in '{Path.GetFileName(listPath)}'.");
        }

        /// <summary>The hash of a text (its line endings and its BOM ignored: the same file, saved on Windows or Linux).</summary>
        private static string Hash(string text)
        {
            var normalized = text.TrimStart('﻿').Replace("\r\n", "\n");
            return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        }
    }
}
