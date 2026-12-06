using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Inputs;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using FunscriptToolbox.SubtitlesVerbs.Outputs;
using FunscriptToolbox.SubtitlesVerbs.Processors;
using FunscriptToolbox.SubtitlesVerbs.Processors.Refiner;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FunscriptToolbox.SubtitlesVerbs
{
    public class SubtitleGeneratorConfigLoader
    {
        /// <summary>
        /// The serializer of the configurations, one by thread: a JsonSerializer that preserves the references is NOT thread safe (its
        /// reference resolver numbers the objects with a counter: two threads at the same time => the same number twice, "Error writing /
        /// reading object reference"). The configurations are read by the threads of the scenes, of the main loop and of the web server.
        /// </summary>
        public static JsonSerializer rs_serializer => rs_serializerByThread.Value;

        private static readonly SimpleTypeNameSerializationBinder rs_binder = new SimpleTypeNameSerializationBinder(
            new[] {
                typeof(AIEngine),
                typeof(AIOptions),
                typeof(AIPrompt),
                typeof(BinaryDataExtractor),
                typeof(SubtitleWorker),
                typeof(TranscriberToolAudio)
            });

        private static readonly System.Threading.ThreadLocal<JsonSerializer> rs_serializerByThread = new System.Threading.ThreadLocal<JsonSerializer>(() =>
        {
            var serializer = JsonSerializer.Create(new JsonSerializerSettings
            {
                Formatting = Formatting.Indented,
                SerializationBinder = rs_binder,
                TypeNameHandling = TypeNameHandling.Auto,
                PreserveReferencesHandling = PreserveReferencesHandling.Objects
            });
            serializer.Converters.Add(new StringEnumConverter());
            serializer.ReferenceResolver = new ValidatingReferenceResolver(serializer.ReferenceResolver);
            return serializer;
        });
        // This pattern looks for two letters inside square brackets, e.g., "[ja]".
        private static readonly Regex s_languageInFolderNameRegex = new Regex(@"\[(?<name>[a-zA-Z]{2})\]", RegexOptions.Compiled);

        /// <summary>
        /// Loads a base configuration and merges all override files found in the path
        /// leading from the base config's directory down to the target file's directory.
        /// </summary>
        /// <param name="baseConfigPath">The full path to the main configuration file.</param>
        /// <param name="targetFileFullPath">The full path of the video/wipsub file being processed.</param>
        /// <returns>A fully resolved and merged SubtitleGeneratorConfig object.</returns>
        // Helper function to read and parse a config file.
        private static JObject ReadHybridJsonFile(string path)
        {
            var content = File.ReadAllText(path);
            var adjustedContent = PreprocessHybridJsonFile(content);
            // We'll define a local version of HandleJsonException for simplicity.
            try
            {
                // Use JsonLoadSettings to enable line number tracking.
                var settings = new JsonLoadSettings
                {
                    LineInfoHandling = LineInfoHandling.Load
                };

                // Use a JsonTextReader to apply the settings.
                using (var reader = new JsonTextReader(new StringReader(adjustedContent)))
                {
                    return JObject.Load(reader, settings);
                }
            }
            catch (JsonException ex)
            {
                // (the line numbers are the ones of the file, see PreprocessHybridJsonFile)
                throw new ConfigFileException($"Error parsing configuration file '{path}': {ex.Message}", path, ex);
            }
        }

        /// <summary>
        /// The configuration files of a scene, in the order they are read (the main configuration, then for each folder down to the scene:
        /// its configuration that replaces the one before, its '.override.config', its '.override.user.config'): the ones that exist, and
        /// the '.override.user.config' of each folder, even when it doesn't exist yet. Never the '.private.config'. For 'Fix configuration'
        /// of the web UI (a scene whose configuration can't be read).
        /// </summary>
        /// <summary>
        /// A folder in a sub-folder of another (full paths; '\' on Windows, '/' on Linux, ex. in Docker).
        /// </summary>
        private static bool IsUnder(string folder, string parentFolder)
            => folder.StartsWith(parentFolder.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        internal static List<(string Path, string Folder, string Kind, bool Exists)> GetSceneConfigFiles(string baseConfigPath, string targetFileFullPath)
        {
            var list = new List<(string Path, string Folder, string Kind, bool Exists)>();
            var baseConfigDir = Path.GetFullPath(Path.GetDirectoryName(baseConfigPath));
            var targetFileDir = Path.GetFullPath(Path.GetDirectoryName(targetFileFullPath));
            list.Add((Path.GetFullPath(baseConfigPath), string.Empty, ConfigSource.KindMain, File.Exists(baseConfigPath)));
            var directories = new List<string> { baseConfigDir };
            if (IsUnder(targetFileDir, baseConfigDir))
            {
                var relative = Path.GetRelativePath(baseConfigDir, targetFileDir).Split(Path.DirectorySeparatorChar);
                for (var i = 0; i < relative.Length; i++)
                    directories.Add(Path.Combine(baseConfigDir, string.Join(Path.DirectorySeparatorChar.ToString(), relative.Take(i + 1))));
            }
            var overrideNames = GetOverrideConfigFileNames(baseConfigPath).ToArray();
            foreach (var dir in directories)
            {
                var folder = Path.GetRelativePath(baseConfigDir, dir);
                if (folder == ".") folder = string.Empty;
                var root = Path.Combine(dir, Path.GetFileName(baseConfigPath));
                if (folder.Length > 0 && File.Exists(root))
                    list.Add((root, folder, ConfigSource.KindReplace, true));
                for (var index = 0; index < overrideNames.Length; index++)
                {
                    var path = Path.Combine(dir, overrideNames[index]);
                    var isUser = index == overrideNames.Length - 1;
                    if (File.Exists(path) || isUser)
                        list.Add((path, folder, isUser ? ConfigSource.KindUserOverride : ConfigSource.KindOverride, File.Exists(path)));
                }
            }
            return list;
        }

        // (a '[...]' in the name of a folder / of a video)
        private static readonly Regex rs_bracketInNameRegex = new Regex(@"\[(?<tag>[^\[\]]*)\]", RegexOptions.Compiled);

        /// <summary>
        /// What the merged configuration of a scene depends on, besides the content of its files (see LoadHierarchically): FilesKey, its
        /// configuration files (GetSceneConfigFiles); SceneKey, the same with the tags in the names of its folders / of its video that can
        /// change it: a language ('[ja]') and the NameTags of the choices ('[2D]'; nameTags null: not known yet, every '[...]' counts, ex.
        /// '[chubbybogs, 2026-12]'). Two scenes with the same SceneKey, the files unchanged meanwhile: the same configuration (ex. the scenes
        /// of a workflow folder, each one in its own folder, read once).
        /// </summary>
        internal static (string FilesKey, string SceneKey) GetSceneConfigKey(string baseConfigPath, string targetFileFullPath, ISet<string> nameTags)
        {
            var filesKey = string.Join("|", GetSceneConfigFiles(baseConfigPath, targetFileFullPath).Where(f => f.Exists).Select(f => f.Path));
            var baseConfigDir = Path.GetFullPath(Path.GetDirectoryName(baseConfigPath));
            var targetFileDir = Path.GetFullPath(Path.GetDirectoryName(targetFileFullPath));
            // (the same names as LoadHierarchically: the folders under the main configuration, then the video)
            var names = new List<string>();
            if (IsUnder(targetFileDir, baseConfigDir))
                names.AddRange(Path.GetRelativePath(baseConfigDir, targetFileDir).Split(Path.DirectorySeparatorChar));
            names.Add(Path.GetFileName(targetFileFullPath));
            var tags = names.Select(name => string.Join(",", rs_bracketInNameRegex.Matches(name)
                .Select(m => m.Groups["tag"].Value)
                .Where(tag => nameTags == null || nameTags.Contains(tag) || s_languageInFolderNameRegex.IsMatch($"[{tag}]"))));
            return (filesKey, filesKey + "||" + string.Join("/", tags));
        }

        /// <summary>The NameTags of the choices of a configuration (see GetSceneConfigKey).</summary>
        internal static HashSet<string> GetNameTags(SubtitleGeneratorConfig config)
            => new HashSet<string>(
                config.Workers.OfType<Processors.Choice>()
                    .SelectMany(c => c.Choices ?? Array.Empty<Processors.ChoiceOption>())
                    .SelectMany(o => o.NameTags ?? Array.Empty<string>())
                    .Where(t => t != null),
                StringComparer.OrdinalIgnoreCase);

        /// <summary>Checks that a text can be read as a configuration file (see ReadHybridJsonFile): the error (with its line), or null.</summary>
        internal static ConfigFileException CheckConfigText(string path, string text)
        {
            try
            {
                using (var reader = new JsonTextReader(new StringReader(PreprocessHybridJsonFile(text))))
                    JObject.Load(reader, new JsonLoadSettings { LineInfoHandling = LineInfoHandling.Load });
                return null;
            }
            catch (JsonException ex)
            {
                return new ConfigFileException($"Error parsing configuration file '{path}': {ex.Message}", path, ex);
            }
        }

        /// <summary>
        /// The override files of a folder, in the order they are merged: '.override.config' (from the installation, replaced
        /// by a new version), then '.override.user.config' (the user's own changes: never created / replaced by the installation).
        /// </summary>
        private static readonly string[] rs_overrideConfigSuffixes = { ".override.config", ".override.user.config" };

        private static IEnumerable<string> GetOverrideConfigFileNames(string baseConfigPath)
        {
            return rs_overrideConfigSuffixes.Select(suffix => Path.GetFileNameWithoutExtension(baseConfigPath) + suffix);
        }

        /// <summary>
        /// The settings shared by all the scenes processed at the same time ('GlobalShared' section): only read from the main
        /// configuration file and the override files in the same folder (one value for the whole run).
        /// </summary>
        public static SubtitleGeneratorGlobalSharedSettings LoadGlobalShared(string baseConfigPath)
        {
            var config = ReadHybridJsonFile(baseConfigPath);
            var baseConfigDir = Path.GetDirectoryName(Path.GetFullPath(baseConfigPath));
            foreach (var overrideConfigFileName in GetOverrideConfigFileNames(baseConfigPath))
            {
                var overrideConfigPath = Path.Combine(baseConfigDir, overrideConfigFileName);
                if (File.Exists(overrideConfigPath))
                {
                    MergeConfigFile(config, ReadHybridJsonFile(overrideConfigPath), overrideConfigPath);
                }
            }

            var section = config.Property(GlobalSharedSectionName, StringComparison.OrdinalIgnoreCase)?.Value;
            try
            {
                return section?.ToObject<SubtitleGeneratorGlobalSharedSettings>(rs_serializer);
            }
            catch (JsonException ex)
            {
                throw new Exception($"Error in the '{GlobalSharedSectionName}' section of '{baseConfigPath}' (or its override files): {ex.Message}", ex);
            }
        }

        private const string GlobalSharedSectionName = "GlobalShared";

        /// <summary>A 'GlobalShared' section in a configuration file of a sub-folder can't be applied (one value for the whole run): error.</summary>
        private static void EnsureNoGlobalShared(JObject config, string path)
        {
            if (config.Property(GlobalSharedSectionName, StringComparison.OrdinalIgnoreCase) != null)
            {
                throw new ConfigFileException(
                    $"The '{GlobalSharedSectionName}' section is only read from the main configuration file (and the override files in the same folder), "
                    + $"because it applies to all the scenes at the same time. Remove it from '{path}'.", path, null);
            }
        }

        public static SubtitleGeneratorConfig LoadHierarchically(string baseConfigPath, string targetFileFullPath)
        {
            return LoadHierarchically(baseConfigPath, targetFileFullPath, tracking: null);
        }

        /// <summary>
        /// Same as LoadHierarchically, but each value of the merged configuration knows where it comes from (the 'Config' tab of the
        /// inspector of the web UI): a ConfigSource annotation on its JToken (and a ConfigSourceHistory with the values it replaced).
        /// Never throws, and writes nothing on disk: an error is returned in 'Error' (with the merged configuration when it could be merged).
        /// </summary>
        public static SubtitleGeneratorConfigWithSources LoadHierarchicallyWithSources(string baseConfigPath, string targetFileFullPath)
        {
            var result = new SubtitleGeneratorConfigWithSources();
            try
            {
                result.Config = LoadHierarchically(baseConfigPath, targetFileFullPath, result);
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
            }
            return result;
        }

        /// <summary>A configuration file, read like the others (comments, long texts '=____ ... ____='): for the writer of the 'Config' tab of the web UI.</summary>
        internal static JObject ReadConfigFile(string path) => ReadHybridJsonFile(path);

        /// <summary>
        /// The text of a configuration file (a '.override.user.config' written by the web UI): indented, the texts on several lines in the
        /// long text format ('=____ ... ____='), after the 'header' (comment lines).
        /// </summary>
        internal static string ToHybridConfigText(JObject config, string header)
        {
            var copy = (JObject)config.DeepClone();
            foreach (var value in copy.Descendants().OfType<JValue>().Where(v => v.Type == JTokenType.String && ((string)v).Contains('\n')).ToList())
                value.Value = CreateLongString((string)value.Value);
            var text = ReplaceLongStringFromJsonToHybrid(copy.ToString(Formatting.Indented));
            return (header == null ? string.Empty : header + Environment.NewLine) + text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        }

        /// <summary>A '.override.user.config' written by the application (the web UI): with its comment lines at the top (UTF-8 with BOM).</summary>
        internal static void WriteUserConfigFile(string filePath, JObject file)
        {
            var text = ToHybridConfigText(file,
                "// Your own changes (see the comment at the top of the '.override.config'). Also written by the web UI ('Config' tab of a step):" + Environment.NewLine
                + "// the comments are not kept, the file before the last change is in '.bak'.");
            File.WriteAllText(filePath, text, new System.Text.UTF8Encoding(true));
            NotifyConfigFileWritten(filePath);
        }

        /// <summary>
        /// A configuration file written (or deleted) by the application itself: the full path of the file, after the change. Taken like an
        /// event of the watcher of the configuration files (see subtitles.create), which doesn't always get one (ex. Docker on Windows: a
        /// folder of the host mounted in the container).
        /// </summary>
        internal static event Action<string> ConfigFileWritten;

        /// <summary>See ConfigFileWritten: to call after the application wrote (or deleted) a configuration file.</summary>
        internal static void NotifyConfigFileWritten(string filePath) => ConfigFileWritten?.Invoke(Path.GetFullPath(filePath));

        /// <summary>A short hash of the merged configuration (to know if the files changed since a scene loaded its configuration).</summary>
        private static string HashOfMergedConfig(string finalConfigText)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                return Convert.ToBase64String(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(finalConfigText)));
            }
        }

        /// <summary>Each JToken of a file read gets its source (only when the sources are tracked).</summary>
        private static void AddSource(SubtitleGeneratorConfigWithSources tracking, JObject fileConfig, ConfigSource source)
        {
            if (tracking == null)
                return;
            tracking.Sources.Add(source);
            if (fileConfig == null)
                return;
            foreach (var token in fileConfig.DescendantsAndSelf())
                token.AddAnnotation(source);
        }

        /// <summary>
        /// A value of the configuration replaced (by a file, or by a shortcut): the new one keeps the old one (and the ones it had
        /// replaced) in a ConfigSourceHistory. Only when the sources are tracked (the old one has a ConfigSource).
        /// </summary>
        private static void RecordOverridden(JToken oldToken, JToken newToken, JToken userToken)
        {
            var oldSource = oldToken?.Annotation<ConfigSource>();
            if (oldSource == null || newToken == null)
                return;
            var overridden = new List<ConfigOverriddenValue>(oldToken.Annotation<ConfigSourceHistory>()?.Overridden ?? new List<ConfigOverriddenValue>())
            {
                new ConfigOverriddenValue(oldSource, ConfigOverriddenValue.ToText(oldToken))
            };
            // (a value that already replaced others: ex. a '$ref' with overrides, written in several files, then merged in the copy of
            // the shared object: the values of the shared object, then the ones it replaced in the step)
            overridden.AddRange(userToken?.Annotation<ConfigSourceHistory>()?.Overridden ?? Enumerable.Empty<ConfigOverriddenValue>());
            if (ReferenceEquals(oldToken, newToken))
            {
                // (the same value written again: Newtonsoft.Json keeps the old token, it gets the source of the file that wrote it again)
                var userSource = userToken?.Annotation<ConfigSource>();
                if (userSource == null)
                    return;
                newToken.RemoveAnnotations<ConfigSource>();
                newToken.AddAnnotation(userSource);
            }
            newToken.RemoveAnnotations<ConfigSourceHistory>();
            newToken.AddAnnotation(new ConfigSourceHistory(overridden));
        }

        /// <summary>The language of a shortcut ('[ja]' in the name of a folder / of the video) replaces 'SourceLanguage'.</summary>
        private static void SetSourceLanguageFromShortcut(JObject finalConfig, string langCode, SubtitleGeneratorConfigWithSources tracking, ConfigSource source)
        {
            var oldToken = finalConfig.Property("SourceLanguage", StringComparison.OrdinalIgnoreCase)?.Value;
            var newValue = new JValue(langCode);
            finalConfig["SourceLanguage"] = newValue;
            if (tracking != null)
            {
                tracking.Sources.Add(source);
                newValue.AddAnnotation(source);
                RecordOverridden(oldToken, finalConfig["SourceLanguage"], newValue);
            }
        }

        private static SubtitleGeneratorConfig LoadHierarchically(string baseConfigPath, string targetFileFullPath, SubtitleGeneratorConfigWithSources tracking)
        {
            // 1. Load the base configuration file.
            var finalConfig = ReadHybridJsonFile(baseConfigPath);
            var lastFullPath = baseConfigPath;
            // (the steps as the override files write them, by their id, in the order of the files: see ApplyChoices (a choice that replaces
            // what a file says: a warning); the main configuration writes every value, ex. "Enabled": false for every step: not counted)
            var writtenByOverrides = new Dictionary<string, List<JObject>>(StringComparer.Ordinal);

            // 2. Determine paths and the name for override files.
            var baseConfigDir = Path.GetFullPath(Path.GetDirectoryName(baseConfigPath));
            var targetFileDir = Path.GetFullPath(Path.GetDirectoryName(targetFileFullPath));
            AddSource(tracking, finalConfig, new ConfigSource("0", 0, ConfigSource.KindMain, Path.GetFullPath(baseConfigPath), string.Empty));

            // The name of the file that acts as a new root/base for a subtree.
            var rootConfigFileName = Path.GetFileName(baseConfigPath);
            var overrideConfigFileNames = GetOverrideConfigFileNames(baseConfigPath).ToArray();

            // 3. Ensure the target file is in a subdirectory of the base config.
            // If not, no overrides can be applied: only the base config.
            if (IsUnder(targetFileDir, baseConfigDir))
            {
                // 4. Create a list of all directories to scan, from the base down to the target.
                var directoriesToScan = new List<string>();
                var currentDir = new DirectoryInfo(targetFileDir);

                // Traverse upwards from the target and add to list
                while (currentDir != null && currentDir.FullName.Length >= baseConfigDir.Length)
                {
                    directoriesToScan.Add(currentDir.FullName);
                    if (string.Equals(currentDir.FullName, baseConfigDir, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                    currentDir = currentDir.Parent;
                }
                // Reverse the list to process from top-down (base -> target)
                directoriesToScan.Reverse();

                // 5. Traverse the directories, applying folder-name shortcuts and merging override files.
                for (var depth = 0; depth < directoriesToScan.Count; depth++)
                {
                    var dirPath = directoriesToScan[depth];
                    var dirInfo = new DirectoryInfo(dirPath);
                    var relativeFolder = Path.GetRelativePath(baseConfigDir, dirPath);
                    if (relativeFolder == ".") relativeFolder = string.Empty;

                    // Check the directory name for a language code like "[ja]".
                    var languageMatch = s_languageInFolderNameRegex.Match(dirInfo.Name);
                    if (languageMatch.Success)
                    {
                        string langCode = languageMatch.Groups["name"].Value;
                        // Validate that it's a real language.
                        if (Language.FromString(langCode) != null)
                        {
                            // It's valid, so override the "SourceLanguage" property in our JObject.
                            SetSourceLanguageFromShortcut(finalConfig, langCode, tracking,
                                new ConfigSource($"{depth} (folder name)", depth, ConfigSource.KindFolderName, dirPath, relativeFolder));
                        }
                    }

                    // (the 'GlobalShared' section is only allowed in the folder of the main configuration)
                    var isMainFolder = string.Equals(Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar), baseConfigDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

                    var rootConfigPath = Path.Combine(dirPath, rootConfigFileName);
                    if (File.Exists(rootConfigPath))
                    {
                        // Replace the config for the one we just found.
                        finalConfig = ReadHybridJsonFile(rootConfigPath);
                        lastFullPath = rootConfigPath;
                        if (!isMainFolder) EnsureNoGlobalShared(finalConfig, rootConfigPath);
                        // (the main configuration, read again: already in the sources)
                        if (tracking != null)
                        {
                            if (isMainFolder)
                                foreach (var token in finalConfig.DescendantsAndSelf())
                                    token.AddAnnotation(tracking.Sources[0]);
                            else
                                AddSource(tracking, finalConfig, new ConfigSource($"{depth}-R", depth, ConfigSource.KindReplace, rootConfigPath, relativeFolder));
                        }
                    }

                    // Now, check for the override files in the same directory ('.override.config', then '.override.user.config').
                    // This allows the file to override the folder-name shortcut if needed.
                    for (var index = 0; index < overrideConfigFileNames.Length; index++)
                    {
                        var overrideConfigPath = Path.Combine(dirPath, overrideConfigFileNames[index]);
                        var isUserOverride = index == overrideConfigFileNames.Length - 1;
                        var source = tracking == null
                            ? null
                            : new ConfigSource(
                                $"{depth}-{(isUserOverride ? "U" : "S")}",
                                depth,
                                isUserOverride ? ConfigSource.KindUserOverride : ConfigSource.KindOverride,
                                overrideConfigPath,
                                relativeFolder);
                        if (File.Exists(overrideConfigPath))
                        {
                            var overrideConfig = ReadHybridJsonFile(overrideConfigPath);
                            if (!isMainFolder) EnsureNoGlobalShared(overrideConfig, overrideConfigPath);
                            lastFullPath = overrideConfigPath;
                            RecordWorkersWritten(overrideConfig, writtenByOverrides);
                            AddSource(tracking, overrideConfig, source);
                            MergeConfigFile(finalConfig, overrideConfig, overrideConfigPath);
                        }
                        else if (tracking != null && isUserOverride)
                        {
                            // (a '.override.user.config' that could be created there)
                            source.Exists = false;
                            tracking.Sources.Add(source);
                        }
                    }
                }

                // 6. Final Override from Filename (Highest Precedence) ---
                string targetFileName = Path.GetFileName(targetFileFullPath);
                Match fileNameMatch = s_languageInFolderNameRegex.Match(targetFileName);
                if (fileNameMatch.Success)
                {
                    string langCode = fileNameMatch.Groups["name"].Value;
                    if (Language.FromString(langCode) != null)
                    {
                        // This will overwrite any language setting from the base config,
                        // folder names, or override files.
                        SetSourceLanguageFromShortcut(finalConfig, langCode, tracking,
                            new ConfigSource("file name", directoriesToScan.Count - 1, ConfigSource.KindFileName, targetFileFullPath, Path.GetRelativePath(baseConfigDir, targetFileDir)));
                    }
                }
            }

            if (tracking != null)
                tracking.Merged = finalConfig;

            // 6b. The choices (Choice): the steps of the choice made enabled, the others disabled, the settings of the choice made applied
            // (before 7: a '$ref' with other properties in the settings is expanded like the others)
            List<string> choiceWarnings;
            var touchedSteps = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            try
            {
                // (the names where a choice can be found between brackets, see ChoiceOption.NameTags: the folders under the main configuration, then the video)
                var sceneNames = new List<(string Name, ConfigSource Source)>();
                if (IsUnder(targetFileDir, baseConfigDir))
                {
                    var relative = Path.GetRelativePath(baseConfigDir, targetFileDir);
                    var parts = relative.Split(Path.DirectorySeparatorChar);
                    for (var i = 0; i < parts.Length; i++)
                    {
                        var folder = string.Join(Path.DirectorySeparatorChar.ToString(), parts.Take(i + 1));
                        sceneNames.Add((parts[i], new ConfigSource($"{i + 1} (folder name)", i + 1, ConfigSource.KindFolderName, Path.Combine(baseConfigDir, folder), folder)));
                    }
                }
                sceneNames.Add((Path.GetFileName(targetFileFullPath), new ConfigSource("file name", sceneNames.Count, ConfigSource.KindFileName, targetFileFullPath,
                    IsUnder(targetFileDir, baseConfigDir) ? Path.GetRelativePath(baseConfigDir, targetFileDir) : string.Empty)));
                choiceWarnings = ApplyChoices(finalConfig, writtenByOverrides, tracking?.Sources, baseConfigPath, sceneNames, touchedSteps);
            }
            catch (Exception ex) when (!(ex is JsonException))
            {
                throw new Exception($"Error in the merged configuration for '{lastFullPath}': {ex.Message}", ex);
            }

            // 7. The '$ref' with other properties are replaced by a copy of their object, with these properties merged in it.
            try
            {
                ExpandReferencesWithOverrides(finalConfig);
            }
            catch (Exception ex)
            {
                throw new Exception($"Error in the merged configuration for '{lastFullPath}': {ex.Message}", ex);
            }

            // 8. Deserialize the final JObject into a config object.
            var finalConfigText = finalConfig.ToString();
            try
            {
                var config = rs_serializer.Deserialize<SubtitleGeneratorConfig>(
                    new JsonTextReader(
                        new StringReader(finalConfigText)));
                config.MergedConfigHash = HashOfMergedConfig(finalConfigText);
                ValidateTrackIds(config, lastFullPath);
                config.ChoiceWarnings.AddRange(choiceWarnings);
                foreach (var choice in config.Workers.OfType<Processors.Choice>())
                    if (choice.Id != null && touchedSteps.TryGetValue(choice.Id, out var touched))
                        choice.TouchedSteps = touched;
                return config;
            }
            catch (JsonException ex) when (tracking == null)
            {
                var adjustedFileName = lastFullPath + ".as.json";
                File.WriteAllText(adjustedFileName, "ERROR:\n" + ex.Message + "\n\n--- JSON CONTENT ---\n" + finalConfigText);
                throw new Exception($"Error during final deserialization of merged config for '{lastFullPath}'. Details written to '{adjustedFileName}'.\n\nDetails: {ex.Message}", ex);
            }
            catch (JsonException ex)
            {
                // (the sources are tracked: nothing written on disk)
                throw new Exception($"Error during final deserialization of merged config for '{lastFullPath}': {ex.Message}", ex);
            }
        }

        // Internal class to define the rules for merging arrays.
        private class ArrayMergeRule
        {
            public string[] Path { get; }
            public string[] Keys { get; }
            public string FallbackIdentifierKey { get; }
            public Action<JArray, List<JObject>, ArrayMergeRule> NewItemHandler { get; }
            public string[] RequiredPropertiesForNewItems { get; }
            /// <summary>An override whose items have no key replaces the whole list (a list that had no key before: its old overrides work the same).</summary>
            public bool ReplaceWhenNoKey { get; }

            public ArrayMergeRule(
                string[] path,
                string[] keys,
                string fallbackIdentifierKey = null,
                Action<JArray, List<JObject>, ArrayMergeRule> newItemHandler = null,
                string[] requiredPropertiesForNewItems = null,
                bool replaceWhenNoKey = false)
            {
                Path = path;
                Keys = keys;
                FallbackIdentifierKey = fallbackIdentifierKey;
                ReplaceWhenNoKey = replaceWhenNoKey;
                RequiredPropertiesForNewItems = requiredPropertiesForNewItems ?? new string[0];
                // Default behavior for new items is to simply append them.
                NewItemHandler = newItemHandler ?? ((baseArray, newItems, rule) =>
                {
                    // Before adding, perform the generic validation for required properties.
                    ValidateNewItems(newItems, rule);
                    foreach (var item in newItems) baseArray.Add(item);
                });
            }
        }

        // Centralized configuration for all custom array merging logic.
        private static readonly List<ArrayMergeRule> s_arrayMergeRules = new List<ArrayMergeRule>
        {
            new ArrayMergeRule(
                path: new [] { "SharedObjects" },
                keys: new [] { "$id" },
                newItemHandler: HandleNewItemInsertions,
                requiredPropertiesForNewItems: new[] { "$type" }
            ),
            new ArrayMergeRule(
                path: new [] { "Workers" },
                keys: new [] { "Id" },
                newItemHandler: HandleNewItemInsertions,
                requiredPropertiesForNewItems: new[] { "$type" }
            ),
            // (the ways of a choice (Choice.Choices): an override changes one of them by repeating its Id)
            new ArrayMergeRule(
                path: new [] { "Workers", "Choices" },
                keys: new [] { "Id" },
                newItemHandler: HandleNewItemInsertions,
                requiredPropertiesForNewItems: new[] { "Id" }
            ),
            new ArrayMergeRule(
                path: new [] { "*", "BinaryDataExtractors" },
                keys: new [] { "OutputFieldName" },
                newItemHandler: HandleNewItemInsertions,
                requiredPropertiesForNewItems: new[] { "$type" }
            ),
            // (lists of values found by their 'Name': an override that gives a 'Name' to all its items changes them one by one; one that
            //  gives none replaces the whole list, as before, see ReplaceWhenNoKey)
            NamedList(nameof(Processors.TransformSubtitleConformer.SplitPatterns)),
            NamedList(nameof(Outputs.OutputSrt.SubtitlesToInject)),
            NamedList(nameof(SubtitleGeneratorGlobalSharedSettings.ScenePriorities)),
            NamedList(nameof(Processors.Refiner.TimingChecksSettings.MaybePointlessPatterns)),
            NamedList(nameof(Processors.TranscriberAudioFullAI.TranscriptionToIgnorePatterns))
        };

        private static ArrayMergeRule NamedList(string propertyName)
            => new ArrayMergeRule(
                path: new[] { "*", propertyName },
                keys: new[] { "Name" },
                newItemHandler: HandleNewItemInsertions,
                requiredPropertiesForNewItems: new[] { "Name" },
                replaceWhenNoKey: true);

        /// <summary>
        /// The key of the items of a list merged by key, by the name of its property (ex. "Id" for 'Choices', "Name" for 'SplitPatterns');
        /// null: a list replaced as a whole. Not 'Workers' / 'SharedObjects' (their items are the steps / the shared objects). For the
        /// 'Config' tab of the web UI: the same rules as the merge.
        /// </summary>
        internal static string GetListKey(string propertyName)
        {
            if (string.Equals(propertyName, nameof(SubtitleGeneratorConfig.Workers), StringComparison.OrdinalIgnoreCase)
                || string.Equals(propertyName, nameof(SubtitleGeneratorConfig.SharedObjects), StringComparison.OrdinalIgnoreCase))
                return null;
            return s_arrayMergeRules.FirstOrDefault(r => string.Equals(r.Path[r.Path.Length - 1], propertyName, StringComparison.OrdinalIgnoreCase))?.Keys[0];
        }

        /// <summary>The marker of an override that removes an item of a list merged by key, or a property: { "$remove": true }.</summary>
        internal const string RemoveMarker = "$remove";
        internal const string InsertBeforeMarker = "$insertBefore";
        internal const string InsertAfterMarker = "$insertAfter";

        private static bool HasRemoveMarker(JObject obj)
            => obj?.Property(RemoveMarker, StringComparison.OrdinalIgnoreCase)?.Value is JValue value && value.Type == JTokenType.Boolean && (bool)value;

        /// <summary>{ "$remove": true } alone: the property is removed (ex. a key of a dictionary written by another file).</summary>
        private static bool IsRemoveValue(JToken token)
            => token is JObject obj && obj.Count == 1 && HasRemoveMarker(obj);

        /// <summary>
        /// What an override removed (an item of a list merged by key, a property), noted on the list / the object it was in: shown in the
        /// 'Config' tab ("removed by ..."). Source: the file of the override (tracked loading only).
        /// </summary>
        internal sealed class RemovedEntry
        {
            public RemovedEntry(string key, ConfigSource source) { this.Key = key; this.Source = source; }
            public string Key { get; }
            public ConfigSource Source { get; }
        }

        /// <summary>The markers ($remove, $insertBefore / $insertAfter) of a list that is not merged with another one: the items removed are dropped.</summary>
        private static void StripListMarkers(JArray array)
        {
            foreach (var item in array.OfType<JObject>().ToList())
            {
                if (HasRemoveMarker(item))
                {
                    item.Remove();
                    continue;
                }
                item.Remove(RemoveMarker);
                item.Remove(InsertBeforeMarker);
                item.Remove(InsertAfterMarker);
            }
        }
        /// <summary>
        /// The public entry point for merging configurations. It starts the recursive merge process.
        /// </summary>
        /// <param name="baseConfig">The base configuration JObject to merge into.</param>
        /// <param name="userConfig">The user override JObject.</param>
        /// <summary>
        /// Merges an override file, with the name of the file in the error (ex. an item that can't be merged).
        /// (the line numbers are the ones of the file, see PreprocessHybridJsonFile)
        /// </summary>
        private static void MergeConfigFile(JObject baseConfig, JObject userConfig, string path)
        {
            try
            {
                MergeConfigs(baseConfig, userConfig);
            }
            catch (JsonException ex)
            {
                throw new ConfigFileException($"Error merging configuration file '{path}': {ex.Message}", path, ex);
            }
        }

        private static void MergeConfigs(JObject baseConfig, JObject userConfig)
        {
            // Start the recursive merge at the root of the JSON structure (with an empty path).
            MergeConfigs(baseConfig, userConfig, new List<string>());
        }

        /// <summary>
        /// Recursively merges a user override configuration into a base configuration, tracking the
        /// current path to apply rule-based array merges at any depth.
        /// </summary>
        /// <param name="baseConfig">The base JObject for the current level.</param>
        /// <param name="userConfig">The override JObject for the current level.</param>
        /// <param name="currentPath">The path from the root to the current level.</param>
        private static void MergeConfigs(JObject baseConfig, JObject userConfig, List<string> currentPath)
        {
            foreach (var userProp in userConfig.Properties())
            {
                var baseProp = baseConfig.Property(userProp.Name, StringComparison.OrdinalIgnoreCase);
                var newPath = new List<string>(currentPath) { userProp.Name };

                // Find a rule that matches the full path to this property.
                var matchingRule = s_arrayMergeRules.FirstOrDefault(r => IsPathMatch(r.Path, newPath));

                // --- Property Removed --- ({ "$remove": true }: ex. a key of a dictionary written by another file; nothing if it's not there)
                if (IsRemoveValue(userProp.Value))
                {
                    if (baseProp != null)
                    {
                        baseConfig.AddAnnotation(new RemovedEntry(baseProp.Name, userProp.Value.Annotation<ConfigSource>()));
                        baseProp.Remove();
                    }
                    continue;
                }

                // (a list whose items can be found by a key, but none of them has one: the whole list is replaced, as before)
                if (matchingRule != null && matchingRule.ReplaceWhenNoKey && userProp.Value is JArray candidateArray)
                {
                    var items = candidateArray.OfType<JObject>().ToList();
                    var withKey = items.Count(i => GetItemId(i, matchingRule) != null);
                    if (withKey > 0 && withKey < items.Count)
                        throw new JsonException($"'{string.Join(".", newPath)}': some items have a '{matchingRule.Keys[0]}', others don't. " +
                            $"All of them (to change the items one by one, by their '{matchingRule.Keys[0]}'), or none (to replace the whole list).");
                    if (withKey == 0)
                        matchingRule = null;
                }

                if (baseProp != null && userProp.Value is JArray userArray && baseProp.Value is JArray baseArray && matchingRule != null)
                {
                    // --- Custom Array Merge ---
                    // A rule was found for this array, so merge its items based on the rule's keys.
                    MergeArraysByKey(baseArray, userArray, matchingRule, newPath);
                }
                else if (baseProp != null && userProp.Value is JObject userObject && baseProp.Value is JObject baseObject)
                {
                    if (IsAnotherObject(baseObject, userObject))
                    {
                        // --- Object Replaced ---
                        // The override points to another object (another '$ref', or another '$type'): its properties replace the
                        // whole object (the properties of the old one would not apply to it).
                        var baseId = baseObject.Property("$id");
                        if (baseId != null)
                        {
                            throw new Exception(
                                $"'{string.Join(".", newPath)}' defines the object '$id': '{baseId.Value}' (it can be used elsewhere with a '$ref'): " +
                                "it can't be replaced by another '$ref' or '$type'. Change its properties instead, or define it in 'SharedObjects'.");
                        }
                        var oldValue = baseProp.Value;
                        baseProp.Value = userObject;
                        RecordOverridden(oldValue, baseProp.Value, userObject);
                    }
                    else
                    {
                        // --- Recursive Object Merge ---
                        // This property is an object, so we continue the merge recursively, passing the updated path.
                        MergeConfigs(baseObject, userObject, newPath);
                    }
                }
                else
                {
                    // --- Simple Value Merge ---
                    // This is a simple value (string, int, etc.) or a property new to the base config.
                    // We can add or replace it directly.
                    // (a list: its markers are not for a merge here, the items removed are dropped)
                    if (userProp.Value is JArray copiedArray)
                        StripListMarkers(copiedArray);
                    if (baseProp != null)
                    {
                        var oldValue = baseProp.Value;
                        baseProp.Value = userProp.Value;
                        RecordOverridden(oldValue, baseProp.Value, userProp.Value);
                    }
                    else
                    {
                        baseConfig.Add(userProp);
                    }
                }
            }
        }

        /// <summary>
        /// True when the override is another object than the base, and replaces it instead of being merged in it:
        /// another '$ref', a '$ref' over an object defined in place (or the reverse), or another '$type'.
        /// The same '$ref' (ex. { "$ref": "X", "Runs": 3 } then { "Runs": 4 }) or no '$ref' / '$type' in the override: merged.
        /// </summary>
        private static bool IsAnotherObject(JObject baseObject, JObject userObject)
        {
            var userRef = (string)userObject["$ref"];
            var baseRef = (string)baseObject["$ref"];
            if (userRef != null)
                return !string.Equals(userRef, baseRef, StringComparison.Ordinal);

            var userType = (string)userObject["$type"];
            if (userType != null)
                return baseRef != null || !string.Equals(userType, (string)baseObject["$type"], StringComparison.Ordinal);

            return false;
        }

        /// <summary>
        /// A '$ref' with other properties (ex. "Engine": { "$ref": "AIEngineGemini4", "UseBatchMode": false }): replaced by a copy of
        /// the object it points to, with these properties merged in it (same rules as an override file). The shared object itself is not
        /// changed (the other '$ref' to it are not affected). Done once, after all the override files are merged, so the copy has the final
        /// values of the shared object. (Newtonsoft.Json refuses a '$ref' with other properties.)
        /// </summary>
        private static void ExpandReferencesWithOverrides(JObject root)
        {
            var definitions = root.DescendantsAndSelf()
                .OfType<JObject>()
                .Where(o => o.Property("$id")?.Value.Type == JTokenType.String)
                .GroupBy(o => (string)o["$id"], StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            ExpandReferencesWithOverrides(root, definitions, new List<string>(), new List<string>());
        }

        private static void ExpandReferencesWithOverrides(
            JToken token,
            Dictionary<string, List<JObject>> definitions,
            List<string> path,
            List<string> expanding)
        {
            if (token is JArray array)
            {
                // (the items of an array have the path of the array, like in MergeArraysByKey)
                foreach (var item in array.ToList())
                    ExpandReferencesWithOverrides(item, definitions, path, expanding);
                return;
            }
            if (!(token is JObject obj))
                return;

            var referenceProp = obj.Property("$ref");
            var overrides = obj.Properties().Where(p => p.Name != "$ref").ToList();
            if (referenceProp != null && overrides.Count > 0)
            {
                var id = (string)referenceProp.Value;
                var where = path.Count == 0 ? "(root)" : string.Join(".", path);
                if (id == null)
                    throw new Exception($"'{where}': '$ref' must be the name of an object ('$id').");
                if (expanding.Contains(id, StringComparer.Ordinal))
                    throw new Exception($"'{where}': the object '{id}' contains a '$ref' to itself with other properties ({string.Join(" -> ", expanding.Append(id))}).");
                if (!definitions.TryGetValue(id, out var candidates))
                    throw new Exception($"'{where}': '$ref' to '{id}' with other properties, but no object has '$id': '{id}'.");
                if (candidates.Count > 1)
                    throw new Exception($"'{where}': '$ref' to '{id}' with other properties, but {candidates.Count} objects have '$id': '{id}'.");

                // A copy of the shared object (without any '$id': they are defined once, by the original), then the properties given with the '$ref'
                var expanded = (JObject)candidates[0].DeepClone();
                foreach (var idProp in expanded.DescendantsAndSelf().OfType<JObject>().Select(o => o.Property("$id")).Where(p => p != null).ToList())
                    idProp.Remove();
                MergeConfigs(expanded, new JObject(overrides.Select(p => new JProperty(p.Name, p.Value.DeepClone()))), path);

                // ('$type' must be the first property, to be read as the type of the object)
                var typeProp = expanded.Property("$type");
                if (typeProp != null && expanded.Properties().First() != typeProp)
                {
                    typeProp.Remove();
                    expanded.AddFirst(typeProp);
                }

                // (the sources are tracked: the copy knows which shared object it is, and where the '$ref' was written)
                var referenceSource = referenceProp.Value.Annotation<ConfigSource>();
                if (referenceSource != null)
                    expanded.AddAnnotation(new ConfigExpandedReference(id, referenceSource));

                obj.Replace(expanded);
                expanding.Add(id);
                ExpandReferencesWithOverrides(expanded, definitions, path, expanding);
                expanding.RemoveAt(expanding.Count - 1);
                return;
            }

            foreach (var prop in obj.Properties().ToList())
                ExpandReferencesWithOverrides(prop.Value, definitions, new List<string>(path) { prop.Name }, expanding);
        }

        /// <summary>
        /// Checks if an actual JSON path matches a rule's path, supporting wildcards.
        /// The match is performed from the end of the path backwards.
        /// </summary>
        /// <param name="rulePath">The path defined in the rule (e.g., ["*", "BinaryDataExtractors"]).</param>
        /// <param name="actualPath">The full path to the property being checked (e.g., ["Workers", "Options", "BinaryDataExtractors"]).</param>
        /// <returns>True if the path matches the rule.</returns>
        private static bool IsPathMatch(string[] rulePath, List<string> actualPath)
        {
            // The actual path must be at least as long as the rule's path.
            if (actualPath.Count < rulePath.Length)
            {
                return false;
            }

            int ruleIndex = rulePath.Length - 1;
            int actualIndex = actualPath.Count - 1;

            // Compare backwards from the end of both paths.
            while (ruleIndex >= 0)
            {
                if (rulePath[ruleIndex] != "*" && !string.Equals(rulePath[ruleIndex], actualPath[actualIndex], StringComparison.OrdinalIgnoreCase))
                {
                    return false; // Segments don't match, and it's not a wildcard.
                }

                ruleIndex--;
                actualIndex--;
            }

            return true; // All segments of the rule path were matched.
        }


        /// <summary>
        /// Performs a generic, key-based merge of two JArrays based on a provided merge rule.
        /// </summary>
        /// <param name="baseArray">The base array to merge into.</param>
        /// <param name="userArray">The override array.</param>
        /// <param name="rule">The rule defining how to match items.</param>
        /// <param name="arrayPath">The path to this array, to be passed for recursive merges.</param>
        private static void MergeArraysByKey(JArray baseArray, JArray userArray, ArrayMergeRule rule, List<string> arrayPath)
        {
            var newItems = new List<JObject>();
            // (an existing item moved: { key, "$insertBefore" / "$insertAfter": the key of another item })
            var moves = new List<(JObject Item, string TargetId, bool After)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var userItemToken in userArray)
            {
                if (!(userItemToken is JObject userItem)) continue; // Skip non-object items.

                // (two items with the same key in the same file: which one counts?)
                var userId = GetItemId(userItem, rule);
                if (userId != null && !seen.Add(userId))
                    throw new JsonException($"'{string.Join(".", arrayPath)}': 2 items have the {rule.Keys[0]} '{userId}' in the same file.");

                JObject baseItemToUpdate = FindMatchingItem(baseArray, userItem, rule);

                // --- Item Removed --- ({ key, "$remove": true }; not there anymore (ex. renamed by a new version): nothing to remove)
                if (HasRemoveMarker(userItem))
                {
                    if (baseItemToUpdate != null)
                    {
                        baseArray.AddAnnotation(new RemovedEntry(GetItemId(baseItemToUpdate, rule), userItem.Annotation<ConfigSource>()));
                        baseItemToUpdate.Remove();
                    }
                    continue;
                }

                if (baseItemToUpdate != null)
                {
                    // (moved: done once all the items are merged)
                    var before = userItem.GetValue(InsertBeforeMarker, StringComparison.OrdinalIgnoreCase);
                    var after = userItem.GetValue(InsertAfterMarker, StringComparison.OrdinalIgnoreCase);
                    userItem.Remove(InsertBeforeMarker);
                    userItem.Remove(InsertAfterMarker);
                    if (before != null || after != null)
                        moves.Add((baseItemToUpdate, (before ?? after).ToString(), after != null));

                    // Found a matching item in the base array. Recursively merge its properties.
                    // This is crucial for handling nested rules, like BinaryDataExtractors inside a Worker.
                    MergeConfigs(baseItemToUpdate, userItem, arrayPath);
                }
                else
                {
                    // This is a new item that doesn't exist in the base array.
                    newItems.Add(userItem);
                }
            }

            // The items moved: next to their target (not there anymore: they stay where they are)
            foreach (var (item, targetId, isAfter) in moves)
            {
                var target = baseArray.OfType<JObject>().FirstOrDefault(i => i != item && string.Equals(GetItemId(i, rule), targetId, StringComparison.OrdinalIgnoreCase));
                if (target == null)
                    continue;
                item.Remove();
                if (isAfter)
                    target.AddAfterSelf(item);
                else
                    target.AddBeforeSelf(item);
            }

            // Use the rule's specified handler to add the new items to the base array.
            rule.NewItemHandler(baseArray, newItems, rule);
        }
        /// <summary>
        /// Finds an item in a base array that matches a user-provided item, based on the keys defined in a rule.
        /// </summary>
        private static JObject FindMatchingItem(JArray baseArray, JObject userItem, ArrayMergeRule rule)
        {
            // If a FallbackIdentifierKey is defined (like "Id" for Workers), get its value.
            var fallbackIdValue = !string.IsNullOrEmpty(rule.FallbackIdentifierKey)
                ? userItem[rule.FallbackIdentifierKey]?.ToString()
                : null;

            // The fallback key from a user item (e.g., "Id") should not be part of the final config,
            // so we remove it after getting its value.
            if (fallbackIdValue != null)
            {
                userItem.Remove(rule.FallbackIdentifierKey);
            }

            foreach (var baseItemToken in baseArray)
            {
                if (!(baseItemToken is JObject baseItem)) continue;

                var baseItemId = GetItemId(baseItem, rule);
                if (baseItemId == null) continue;

                // Check each key defined in the rule to see if we have a match.
                foreach (var key in rule.Keys)
                {
                    // Use the fallback ID if the specific key is missing from the user item.
                    var userValue = userItem[key]?.ToString() ?? fallbackIdValue;
                    if (userValue != null && string.Equals(userValue, baseItemId, StringComparison.OrdinalIgnoreCase))
                    {
                        return baseItem; // Found a match.
                    }
                }
            }

            return null; // No match found.
        }

        /// <summary>
        /// Gets the unique identifier of an item within an array according to the merge rule.
        /// It checks each key specified in the rule and returns the first value it finds.
        /// </summary>
        private static string GetItemId(JObject item, ArrayMergeRule rule)
        {
            foreach (var key in rule.Keys)
            {
                var id = item[key]?.ToString();
                if (!string.IsNullOrEmpty(id))
                {
                    return id;
                }
            }
            // Check the fallback key as a last resort (primarily for base items).
            if (!string.IsNullOrEmpty(rule.FallbackIdentifierKey))
            {
                return item[rule.FallbackIdentifierKey]?.ToString();
            }
            return null;
        }

        /// <summary>The steps an override file writes (copies, by their 'Id'), added to 'written' in the order of the files.</summary>
        private static void RecordWorkersWritten(JObject overrideConfig, Dictionary<string, List<JObject>> written)
        {
            foreach (var worker in GetWorkersJson(overrideConfig))
            {
                var id = GetString(worker, "Id");
                if (id == null)
                    continue;
                if (!written.TryGetValue(id, out var list))
                    written[id] = list = new List<JObject>();
                list.Add((JObject)worker.DeepClone());
            }
        }

        private static List<JObject> GetWorkersJson(JObject config)
            => (config?.Property(nameof(SubtitleGeneratorConfig.Workers), StringComparison.OrdinalIgnoreCase)?.Value as JArray)?.OfType<JObject>().ToList()
               ?? new List<JObject>();

        private static string GetString(JObject obj, string name)
            => obj?.Property(name, StringComparison.OrdinalIgnoreCase)?.Value is JValue value && value.Type == JTokenType.String ? (string)value : null;

        private static bool IsChoiceJson(JObject worker) => string.Equals(GetString(worker, "$type"), nameof(Processors.Choice), StringComparison.Ordinal);

        private static bool IsEnabledJson(JObject worker)
            => worker.Property(nameof(SubtitleWorker.Enabled), StringComparison.OrdinalIgnoreCase)?.Value is JValue value && value.Type == JTokenType.Boolean && (bool)value;

        /// <summary>The steps of a choice (a ChoiceOption in JSON): its Step, then AlsoRuns (each once).</summary>
        private static List<string> GetChoiceStepsJson(JObject option)
        {
            var steps = new List<string>();
            var step = GetString(option, nameof(Processors.ChoiceOption.Step));
            if (step != null)
                steps.Add(step);
            foreach (var also in (option.Property(nameof(Processors.ChoiceOption.AlsoRuns), StringComparison.OrdinalIgnoreCase)?.Value as JArray)?.OfType<JValue>() ?? Enumerable.Empty<JValue>())
            {
                if (also.Type == JTokenType.String && !steps.Contains((string)also))
                    steps.Add((string)also);
            }
            return steps;
        }

        /// <summary>
        /// The choices (Choice, enabled), applied to the merged configuration (before it's read): the steps of the choice made are
        /// enabled, the steps only in the other choices are disabled, and the Settings of the choice made replace the values of the steps.
        /// A tag of a choice in the name of a folder of the scene / of its video (ChoiceOption.NameTags, ex. '[2D]'): that choice, whatever
        /// Selected. The steps it changes (touchedSteps, by choice): see Choice.TouchedSteps.
        /// Nothing while the choice is still a hint to replace ("[TOREPLACE-...]"). A value written by an override file that the choice
        /// replaces: a warning (returned). Tracked sources: the values set get a ConfigSource of kind 'choice' ('◇ &lt;choice&gt;').
        /// </summary>
        /// <exception cref="Exception">A choice that can't be applied (an unknown step, a Selected that is not one of the choices...).</exception>
        private static List<string> ApplyChoices(JObject finalConfig, Dictionary<string, List<JObject>> writtenByOverrides, List<ConfigSource> trackedSources,
            string baseConfigPath, List<(string Name, ConfigSource Source)> sceneNames, Dictionary<string, HashSet<string>> touchedSteps)
        {
            var track = trackedSources != null;
            var warnings = new List<string>();
            var workers = GetWorkersJson(finalConfig);
            var byId = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (var worker in workers)
            {
                var id = GetString(worker, "Id");
                if (id != null && !byId.ContainsKey(id))
                    byId[id] = worker;
            }
            var sharedById = new Dictionary<string, JObject>(StringComparer.Ordinal);
            foreach (var shared in (finalConfig.Property(nameof(SubtitleGeneratorConfig.SharedObjects), StringComparison.OrdinalIgnoreCase)?.Value as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                var id = GetString(shared, "$id");
                if (id != null && !sharedById.ContainsKey(id))
                    sharedById[id] = shared;
            }
            var choices = workers.Where(w => IsChoiceJson(w) && IsEnabledJson(w)).ToList();
            bool IsStep(string id) => id != null && byId.TryGetValue(id, out var w) && !IsChoiceJson(w);

            // (the shared objects a step uses: its '$ref', and theirs)
            static IEnumerable<string> RefsOf(JToken token) => (token as JContainer)?.DescendantsAndSelf().OfType<JObject>()
                .Select(o => GetString(o, "$ref")).Where(r => r != null) ?? Enumerable.Empty<string>();
            HashSet<string> SharedUsedBy(JObject worker)
            {
                var used = new HashSet<string>(StringComparer.Ordinal);
                var queue = new Queue<string>(RefsOf(worker));
                while (queue.Count > 0)
                {
                    var id = queue.Dequeue();
                    if (used.Add(id) && sharedById.TryGetValue(id, out var shared))
                        foreach (var r in RefsOf(shared))
                            queue.Enqueue(r);
                }
                return used;
            }

            // The names given by the choices (OutputId): not the id of a step, each once
            var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var choice in choices)
            {
                var choiceId = GetString(choice, "Id");
                var output = GetString(choice, nameof(Processors.Choice.OutputId));
                if (output == null)
                    continue;
                if (byId.ContainsKey(output))
                    throw new Exception($"The choice '{choiceId}': its OutputId '{output}' is also the id of a step: the next steps wouldn't know which one to use, give it another name.");
                if (outputs.TryGetValue(output, out var other))
                    throw new Exception($"The choices '{other}' and '{choiceId}' have the same OutputId '{output}'.");
                outputs[output] = choiceId;
            }

            var decidedBy = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var choice in choices)
            {
                var choiceId = GetString(choice, "Id");
                var options = (choice.Property(nameof(Processors.Choice.Choices), StringComparison.OrdinalIgnoreCase)?.Value as JArray)?.OfType<JObject>().ToList()
                    ?? new List<JObject>();
                if (options.Count == 0)
                    throw new Exception($"The choice '{choiceId}' has no Choices.");

                // (checked: each choice has an Id (once), and a Step when the choice gives a name (OutputId); the steps exist (Step: or the
                // OutputId of another choice); Settings: steps or shared objects)
                var choiceOutput = GetString(choice, nameof(Processors.Choice.OutputId));
                var optionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var allSteps = new List<string>();
                var touched = new HashSet<string>(StringComparer.Ordinal);
                var touchedShared = new HashSet<string>(StringComparer.Ordinal);
                foreach (var option in options)
                {
                    var optionId = GetString(option, "Id") ?? throw new Exception($"The choice '{choiceId}': one of its Choices has no Id.");
                    if (!optionIds.Add(optionId))
                        throw new Exception($"The choice '{choiceId}': 2 of its Choices have the Id '{optionId}'.");
                    var step = GetString(option, nameof(Processors.ChoiceOption.Step));
                    if (step == null && choiceOutput != null)
                        throw new Exception($"The choice '{choiceId}': '{optionId}' has no Step (the choice gives the name '{choiceOutput}': the track of its Step).");
                    foreach (var s in GetChoiceStepsJson(option))
                    {
                        if (s == step && outputs.ContainsKey(s))
                            continue;   // (the OutputId of another choice: that choice decides what runs)
                        if (!IsStep(s))
                            throw new Exception($"The choice '{choiceId}': '{s}' (in '{optionId}') is not the id of a step" + (s == step ? " nor the OutputId of another choice." : "."));
                        if (!allSteps.Contains(s))
                            allSteps.Add(s);
                    }
                    var settings = option.Property(nameof(Processors.ChoiceOption.Settings), StringComparison.OrdinalIgnoreCase)?.Value;
                    if (settings != null && settings.Type != JTokenType.Null && !(settings is JObject))
                        throw new Exception($"The choice '{choiceId}': the Settings of '{optionId}' must be an object ({{ \"<id of a step>\": {{ ... }} }}).");
                    foreach (var p in (settings as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
                    {
                        if (IsStep(p.Name))
                            touched.Add(p.Name);
                        else if (sharedById.ContainsKey(p.Name))
                            touchedShared.Add(p.Name);
                        else
                            throw new Exception($"The choice '{choiceId}': the Settings of '{optionId}' are for '{p.Name}', which is not the id of a step nor the $id of a shared object.");
                        if (!(p.Value is JObject))
                            throw new Exception($"The choice '{choiceId}': the Settings of '{optionId}' for '{p.Name}' must be an object (its values).");
                    }
                }
                // (the steps that depend on the choice made: they ask the user before they start while nothing is chosen, see SubtitleWorker)
                touched.UnionWith(allSteps);
                if (touchedShared.Count > 0)
                    touched.UnionWith(byId.Where(w => IsStep(w.Key) && SharedUsedBy(w.Value).Overlaps(touchedShared)).Select(w => w.Key));
                touchedSteps[choiceId] = touched;
                var suggested = GetString(choice, nameof(Processors.Choice.Suggested));
                if (suggested != null && !optionIds.Contains(suggested))
                    throw new Exception($"The choice '{choiceId}': Suggested '{suggested}' is not one of its Choices ({string.Join(", ", optionIds)}).");
                foreach (var step in allSteps)
                {
                    if (decidedBy.TryGetValue(step, out var other) && other != choiceId)
                        throw new Exception($"The step '{step}' is in 2 choices ('{other}' and '{choiceId}'): only one can decide if it runs.");
                    decidedBy[step] = choiceId;
                }

                // A tag in the name of a folder of the scene, or of its video (ex. '[2D]'): that choice, whatever Selected
                var tagged = options
                    .SelectMany(o => ((o.Property(nameof(Processors.ChoiceOption.NameTags), StringComparison.OrdinalIgnoreCase)?.Value as JArray)?.OfType<JValue>()
                            .Where(t => t.Type == JTokenType.String).Select(t => (string)t) ?? Enumerable.Empty<string>())
                        .SelectMany(tag => sceneNames.Where(n => n.Name.Contains($"[{tag}]", StringComparison.OrdinalIgnoreCase)).Select(n => (Option: o, Tag: tag, n.Source))))
                    .ToList();
                var taggedIds = tagged.Select(t => GetString(t.Option, "Id")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (taggedIds.Count > 1)
                {
                    warnings.Add($"'{choiceId}': the names of the folders / of the video have tags of several choices " +
                        $"({string.Join(", ", tagged.Select(t => $"[{t.Tag}] => '{GetString(t.Option, "Id")}'"))}): not used, Selected is.");
                }
                else if (taggedIds.Count == 1)
                {
                    var last = tagged.Last();
                    var tagSource = track
                        ? new ConfigSource($"[{last.Tag}] ({(last.Source.Kind == ConfigSource.KindFileName ? "file name" : "folder name")})", last.Source.Depth,
                            last.Source.Kind, last.Source.FilePath, last.Source.Folder)
                        : null;
                    // (listed with the files read, like the language of a '[ja]')
                    trackedSources?.Add(tagSource);
                    SetChoiceValue(choice, nameof(Processors.Choice.Selected), new JValue(taggedIds[0]), tagSource);
                }

                var selectedProperty = choice.Property(nameof(Processors.Choice.Selected), StringComparison.OrdinalIgnoreCase);
                var selected = GetString(choice, nameof(Processors.Choice.Selected));
                if (selected == null || Processors.Choice.IsPlaceholder(selected))
                    continue;
                var chosen = options.FirstOrDefault(o => string.Equals(GetString(o, "Id"), selected, StringComparison.OrdinalIgnoreCase));
                if (chosen == null)
                {
                    // (ex. a choice removed since: like nothing chosen, the steps that use it ask the user, see Choice.NeedsChoice)
                    warnings.Add($"'{choiceId}': Selected '{selected}' is not one of its choices ({string.Join(", ", optionIds)}): to choose again.");
                    continue;
                }
                var chosenSteps = GetChoiceStepsJson(chosen);
                var label = GetString(chosen, nameof(Processors.ChoiceOption.DisplayName)) ?? GetString(chosen, "Id");
                var selectedSource = selectedProperty?.Value.Annotation<ConfigSource>();
                var source = track
                    ? new ConfigSource($"◇ {choiceId}", 999, ConfigSource.KindChoice, selectedSource?.FilePath ?? baseConfigPath, selectedSource?.Folder ?? string.Empty)
                    : null;

                // The steps: the ones of the choice made run, the others don't
                foreach (var step in allSteps)
                {
                    var on = chosenSteps.Contains(step);
                    if (LastWritten(writtenByOverrides, step, new[] { nameof(SubtitleWorker.Enabled) }) is JValue written && written.Type == JTokenType.Boolean && (bool)written != on)
                    {
                        warnings.Add(on
                            ? $"'{step}' runs: it's in the choice made by '{choiceId}' ('{label}'), its \"Enabled\": false in the files is not used."
                            : $"'{step}' doesn't run: '{choiceId}' chose '{label}', its \"Enabled\": true in the files is not used " +
                              $"(to use it: \"Selected\": {string.Join(" or ", options.Where(o => GetChoiceStepsJson(o).Contains(step)).Select(o => $"\"{GetString(o, "Id")}\""))} for '{choiceId}').");
                    }
                    SetChoiceValue(byId[step], nameof(SubtitleWorker.Enabled), new JValue(on), source);
                }

                // The settings of the choice made: merged like an override file read after all the others (the lists by key, a '$ref' with
                // other properties...), in a step or a shared object
                foreach (var p in (chosen.Property(nameof(Processors.ChoiceOption.Settings), StringComparison.OrdinalIgnoreCase)?.Value as JObject)?.Properties() ?? Enumerable.Empty<JProperty>())
                {
                    var isStep = IsStep(p.Name);
                    if (isStep)
                        CollectChoiceWarnings((JObject)p.Value, new List<string>(), p.Name, choiceId, label, writtenByOverrides, warnings);
                    var settings = (JObject)p.Value.DeepClone();
                    if (source != null)
                    {
                        foreach (var token in settings.DescendantsAndSelf())
                        {
                            token.RemoveAnnotations<ConfigSource>();
                            token.AddAnnotation(source);
                        }
                    }
                    MergeConfigs(isStep ? byId[p.Name] : sharedById[p.Name], settings,
                        new List<string> { isStep ? nameof(SubtitleGeneratorConfig.Workers) : nameof(SubtitleGeneratorConfig.SharedObjects) });
                }
            }
            return warnings;
        }

        /// <summary>The values of the settings of a choice made that replace a value written by an override file for this step: a warning each.</summary>
        private static void CollectChoiceWarnings(JObject settings, List<string> path, string stepId, string choiceId, string label,
            Dictionary<string, List<JObject>> writtenByOverrides, List<string> warnings)
        {
            foreach (var p in settings.Properties())
            {
                var valuePath = new List<string>(path) { p.Name };
                if (p.Value is JObject sub && sub.Property("$ref") == null)
                {
                    CollectChoiceWarnings(sub, valuePath, stepId, choiceId, label, writtenByOverrides, warnings);
                    continue;
                }
                var written = LastWritten(writtenByOverrides, stepId, valuePath);
                if (written != null && !JToken.DeepEquals(written, p.Value))
                {
                    warnings.Add($"'{stepId}': {string.Join(".", valuePath)} = {written.ToString(Formatting.None)} in the files is replaced by the choice '{choiceId}' " +
                        $"('{label}'): {p.Value.ToString(Formatting.None)} (to change it: the Settings of that choice).");
                }
            }
        }

        /// <summary>A value set by a choice: the old one in its history, the source of the choice on it (and on what's inside).</summary>
        private static void SetChoiceValue(JObject target, string name, JToken value, ConfigSource source)
        {
            var property = target.Property(name, StringComparison.OrdinalIgnoreCase);
            var oldToken = property?.Value;
            var newToken = value.DeepClone();
            if (property != null)
                property.Value = newToken;
            else
                target.Add(new JProperty(name, newToken));
            if (source == null)
                return;
            RecordOverridden(oldToken, newToken, null);
            foreach (var token in newToken is JContainer container ? container.DescendantsAndSelf() : new[] { newToken })
            {
                token.RemoveAnnotations<ConfigSource>();
                token.AddAnnotation(source);
            }
        }

        /// <summary>The value the last override file that writes it gives (a step, by its id, then the path of the value), or null.</summary>
        private static JToken LastWritten(Dictionary<string, List<JObject>> writtenByOverrides, string stepId, IList<string> path)
        {
            if (!writtenByOverrides.TryGetValue(stepId, out var list))
                return null;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                JToken current = list[i];
                foreach (var name in path)
                {
                    current = (current as JObject)?.Property(name, StringComparison.OrdinalIgnoreCase)?.Value;
                    if (current == null)
                        break;
                }
                if (current != null)
                    return current;
            }
            return null;
        }

        /// <summary>
        /// Every step is found by its 'Id' (the merge of the files, the sources, the tracks of the .wipsubtitles): two steps can't have
        /// the same id, whatever their kind (ex. defined twice in the same file; an override file changes the step with the same 'Id' instead).
        /// </summary>
        private static void ValidateTrackIds(SubtitleGeneratorConfig config, string lastFullPath)
        {
            var duplicates = (config.Workers ?? Array.Empty<SubtitleWorker>())
                .GroupBy(w => w.Id)
                .Where(g => g.Key != null && g.Count() > 1)
                .Select(g => $"'{g.Key}' ({string.Join(", ", g.Select(w => w.GetType().Name))})")
                .ToArray();
            if (duplicates.Length > 0)
                throw new Exception($"Error in the merged configuration for '{lastFullPath}': more than one step has the same id: {string.Join("; ", duplicates)}. " +
                    "Each step needs its own id.");
        }

        /// <summary>
        /// Validates that new items being added to an array contain all required properties as defined by a rule.
        /// </summary>
        private static void ValidateNewItems(List<JObject> newItems, ArrayMergeRule rule)
        {
            if (rule.RequiredPropertiesForNewItems.Length == 0) return;

            foreach (var newItem in newItems)
            {
                foreach (var requiredProp in rule.RequiredPropertiesForNewItems)
                {
                    if (newItem[requiredProp] == null)
                    {
                        string errorContext = newItem.ToString(Formatting.None);
                        // (the usual cause: the item was meant to change an existing one, but its key is missing, commented or misspelled)
                        var keys = string.Join(" / ", rule.Keys.Concat(rule.FallbackIdentifierKey == null ? Array.Empty<string>() : new[] { rule.FallbackIdentifierKey }).Select(k => $"'{k}'"));
                        var hint = $"An item of '{string.Join(".", rule.Path)}' without {keys} matching an existing item is a new item. "
                            + $"If it's meant to change an existing item, its {keys} is missing, commented or misspelled.";
                        if (newItem is IJsonLineInfo lineInfo && lineInfo.HasLineInfo())
                        {
                            throw new JsonException($"A new item is missing the required '{requiredProp}' property. The item starts on line {lineInfo.LineNumber}:\n{errorContext}\n{hint}");
                        }
                        throw new JsonException($"A new item is missing the required '{requiredProp}' property:\n{errorContext}\n{hint}");
                    }
                }
            }
        }

        /// <summary>
        /// A generic method to insert new items into a base array. It supports insertion relative to existing
        /// items using '$insertBefore' and '$insertAfter' meta-properties.
        /// </summary>
        private static void HandleNewItemInsertions(JArray baseArray, List<JObject> newItems, ArrayMergeRule rule)
        {
            // 1. First, validate all new items to ensure they meet the rule's requirements.
            ValidateNewItems(newItems, rule);

            var itemsToAppend = new List<JObject>();
            // A list of items to insert, paired with their target ID and whether to insert before or after.
            var pendingInsertions = new List<(JObject item, string targetId, bool insertAfter)>();

            foreach (var newItem in newItems)
            {
                var insertBefore = newItem.GetValue("$insertBefore", StringComparison.OrdinalIgnoreCase);
                var insertAfter = newItem.GetValue("$insertAfter", StringComparison.OrdinalIgnoreCase);

                newItem.Remove("$insertBefore");
                newItem.Remove("$insertAfter");
                newItem.Remove(RemoveMarker);

                if (insertBefore != null)
                {
                    pendingInsertions.Add((newItem, insertBefore.ToString(), false));
                }
                else if (insertAfter != null)
                {
                    pendingInsertions.Add((newItem, insertAfter.ToString(), true));
                }
                else
                {
                    itemsToAppend.Add(newItem);
                }
            }

            if (pendingInsertions.Count == 0)
            {
                itemsToAppend.ForEach(i => baseArray.Add(i));
                return;
            }

            // 2. Iterate backwards through the base array to handle insertions without shifting indices incorrectly.
            for (int i = baseArray.Count - 1; i >= 0; i--)
            {
                if (!(baseArray[i] is JObject baseItem)) continue;

                var baseItemId = GetItemId(baseItem, rule);
                if (baseItemId == null) continue;

                // Find all items that should be inserted relative to the current baseItem.
                var insertionsForThisItem = pendingInsertions.Where(p => string.Equals(p.targetId, baseItemId, StringComparison.OrdinalIgnoreCase)).ToList();
                if (insertionsForThisItem.Count == 0) continue;

                // To preserve the order from the override file, we process the found items in reverse.
                for (int j = insertionsForThisItem.Count - 1; j >= 0; j--)
                {
                    var pending = insertionsForThisItem[j];
                    if (pending.insertAfter)
                    {
                        baseArray.Insert(i + 1, pending.item);
                    }
                    else // insertBefore
                    {
                        baseArray.Insert(i, pending.item);
                    }
                    // Remove the processed item so it doesn't get appended later.
                    pendingInsertions.Remove(pending);
                }
            }

            // 3. Any remaining pending insertions had a targetId that was not found. Append them.
            foreach (var remaining in pendingInsertions)
            {
                itemsToAppend.Add(remaining.item);
            }

            // 4. Append all remaining items to the end of the array.
            foreach (var item in itemsToAppend)
            {
                baseArray.Add(item);
            }
        }

        const string STARTLONGSTRING = "=_______________________________________";
        const string ENDLONGSTRING   = "_______________________________________=";

        public static string CreateLongString(string text)
        {
            return STARTLONGSTRING + text + ENDLONGSTRING;
        }

        /// <summary>
        /// The hybrid text as JSON. The lines are kept where they are (a comment line becomes an empty line, a long string is followed by
        /// as many line breaks as it had), so the line numbers of an error are the ones of the file.
        /// </summary>
        private static string PreprocessHybridJsonFile(string originalText)
        {
            var textWithoutComment = Regex.Replace(originalText, @"^[ \t]*\/\/[^\n]*?(?=\r?$)", string.Empty, RegexOptions.Multiline);
            return ReplaceLongStringFromHybridToJson(textWithoutComment);
        }

        public static string ReplaceLongStringFromJsonToHybrid(string originalJson)
        {
            return Regex.Replace(
                originalJson,
                @"=_{3,}(?<text>.*?)_{3,}=",
                match => {
                    // Extract the captured text. This is the content of the JSON string.
                    string capturedText = match.Groups["text"].Value;

                    // To properly deserialize the string content, we must wrap it in quotes
                    // to make it a valid JSON string literal.
                    string jsonStringLiteral = "\"" + capturedText + "\"";

                    // Use Newtonsoft.Json to deserialize the string.
                    // This correctly handles all JSON escape sequences like \", \n, \r, \\, \t, etc.
                    string decodedText = JsonConvert.DeserializeObject<string>(jsonStringLiteral);

                    // Construct the final replacement string.
                    return "\n" + STARTLONGSTRING + "\n\n" + decodedText.Trim() + "\n\n" + ENDLONGSTRING;
                });
        }

        private static string ReplaceLongStringFromHybridToJson(string originalText)
        {
            // (the line breaks around: '\n' or '\r\n', a file saved on Windows: its '\r' would otherwise start the string)
            return Regex.Replace(
                originalText,
                @"[\r\n]*=_{3,}(?<text>.*?)_{3,}=(?:[\r\n]*[ \t]*(?<quote>"")|[\r\n]*)",
                match =>
                {
                    string capturedText = match.Groups["text"].Value.Trim();

                    // Serialize the string to correctly escape all necessary characters.
                    // This will also wrap the string in double quotes.
                    string jsonString = JsonConvert.SerializeObject(capturedText);

                    // Remove the surrounding quotes added by the serializer
                    // to get just the escaped content.
                    // (after the closing quote of the string: the line breaks it had, so the next lines keep their number)
                    var quote = match.Groups["quote"].Value;
                    var lineBreaks = quote.Length == 0 ? string.Empty : new string('\n', match.Value.Count(c => c == '\n'));
                    return jsonString.Substring(1, jsonString.Length - 2) + quote + lineBreaks;
                },
                RegexOptions.Singleline);
        }

        public static string GetMinimalFileContent(
                    SubtitleGeneratorConfig originalConfig,
                    bool removeUnusedTasks = true,
                    bool removeUnusedSharedObjects = true)
        {
            // 1. Serialize the full current configuration to a JObject
            var rootConfig = JObject.FromObject(originalConfig, rs_serializer);

            var workersArray = rootConfig[nameof(SubtitleGeneratorConfig.Workers)] as JArray;
            var sharedObjectsArray = rootConfig[nameof(SubtitleGeneratorConfig.SharedObjects)] as JArray;

            // 2. Filter out disabled workers (only if requested)
            if (removeUnusedTasks && workersArray != null)
            {
                var workersToRemove = workersArray
                    .Where(w =>
                    {
                        var enabledToken = w[nameof(SubtitleWorker.Enabled)];
                        return enabledToken == null || enabledToken.Value<bool>() == false;
                    })
                    .ToList();

                foreach (var w in workersToRemove)
                {
                    w.Remove();
                }
            }

            var neededIds = new HashSet<string>();
            var idMap = new Dictionary<string, string>();
            var refContext = new Dictionary<string, (string WorkerId, string PropertyName)>();

            // 3. Find and filter the required SharedObjects based on reference mapping
            if (sharedObjectsArray != null && workersArray != null)
            {
                var queue = new Queue<(string RefId, string WorkerId, string PropertyName)>();

                // Get initial required references from all active workers
                foreach (var worker in workersArray)
                {
                    string workerId = GetWorkerId(worker);
                    foreach (var (refId, propName) in GetRefs(worker))
                    {
                        queue.Enqueue((refId, workerId, propName));
                    }
                }

                // 4. Iteratively resolve dependencies in SharedObjects
                while (queue.Count > 0)
                {
                    var (id, workerId, propName) = queue.Dequeue();

                    if (neededIds.Add(id))
                    {
                        refContext[id] = (workerId, propName);

                        var sharedObj = sharedObjectsArray.FirstOrDefault(o => o["$id"]?.Value<string>() == id);
                        if (sharedObj != null)
                        {
                            foreach (var (nestedRef, nestedProp) in GetRefs(sharedObj))
                            {
                                if (!neededIds.Contains(nestedRef))
                                {
                                    // Pass down the same workerId, but use the new nested property name
                                    queue.Enqueue((nestedRef, workerId, nestedProp));
                                }
                            }
                        }
                    }
                }

                var usedNames = new HashSet<string>();

                // 5. Process SharedObjects: Remove unused, rename intelligently, format prompts
                var objectsToRemove = sharedObjectsArray
                    .Where(o =>
                    {
                        var oldId = o["$id"]?.Value<string>();
                        bool isReferenced = oldId != null && neededIds.Contains(oldId);

                        if (removeUnusedSharedObjects && !isReferenced)
                        {
                            return true; // Remove it
                        }

                        if (oldId != null && !isReferenced)
                        {
                            neededIds.Add(oldId);
                        }

                        var typeName = o["$type"]?.Value<string>() ?? nameof(SubtitleGeneratorConfig.SharedObjects);
                        string baseId = typeName;

                        // --- AIPrompt Specific Naming and Formatting strongly typed ---
                        if (typeName == nameof(AIPrompt))
                        {
                            if (oldId != null && refContext.TryGetValue(oldId, out var context))
                            {
                                // Look at the property name to see if it matches SystemPrompt or UserPrompt
                                if (context.PropertyName.Contains(nameof(AIOptions.SystemPrompt)))
                                {
                                    // Generates "AISystemPrompt"
                                    baseId = $"AI{nameof(AIOptions.SystemPrompt)}";
                                }
                                else if (context.PropertyName.Contains(nameof(AIOptions.UserPrompt)))
                                {
                                    // Generates "AIUserPrompt"
                                    baseId = $"AI{nameof(AIOptions.UserPrompt)}";
                                }

                                if (!string.IsNullOrEmpty(context.WorkerId))
                                {
                                    baseId = $"{baseId}_{context.WorkerId}";
                                }
                            }

                            // (the text, and the texts of its transforms: Append, Prepend, Replace.Old / New)
                            var textContainers = new List<(JObject Container, string Field)> { ((JObject)o, nameof(AIPrompt.Text)) };
                            foreach (var transform in (o[nameof(AIPrompt.Transforms)] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>() ?? Enumerable.Empty<JObject>())
                            {
                                textContainers.Add((transform, nameof(PromptTransform.Append)));
                                textContainers.Add((transform, nameof(PromptTransform.Prepend)));
                                if (transform[nameof(PromptTransform.Replace)] is JObject replace)
                                {
                                    textContainers.Add((replace, nameof(PromptReplace.Old)));
                                    textContainers.Add((replace, nameof(PromptReplace.New)));
                                }
                            }

                            foreach (var (container, field) in textContainers)
                            {
                                var token = container[field];
                                if (token != null && token.Type == JTokenType.String)
                                {
                                    string val = token.Value<string>();
                                    if (!string.IsNullOrEmpty(val) && !val.StartsWith(STARTLONGSTRING))
                                    {
                                        container[field] = CreateLongString(val);
                                    }
                                }
                            }
                        }

                        string newId = baseId;
                        int counter = 2;

                        // Ensure name is strictly unique
                        while (usedNames.Contains(newId))
                        {
                            newId = $"{baseId}_{counter}";
                            counter++;
                        }

                        usedNames.Add(newId);

                        if (oldId != null)
                        {
                            idMap[oldId] = newId;
                        }

                        return false; // Don't remove it
                    })
                    .ToList();

                foreach (var o in objectsToRemove)
                {
                    o.Remove();
                }
            }

            // 5.5 Clean up ExpandoObject metadata and unwrap $values collections
            CleanDynamicAndCollectionTypes(rootConfig);

            // 6. Strip unreferenced IDs and rename the needed ones (and their references)
            CleanupAndRenameIds(rootConfig, neededIds, idMap);

            // 7. Convert back to string and apply the hybrid long-string visual formatting
            string jsonContent = rootConfig.ToString(Formatting.Indented);
            return ReplaceLongStringFromJsonToHybrid(jsonContent);
        }

        /// <summary>
        /// Extracts the most logical identifier from a Worker object using strongly-typed property names.
        /// </summary>
        private static string GetWorkerId(JToken workerToken)
        {
            if (workerToken is JObject workerObj)
            {
                // Strongly typed keys resilient to refactoring
                string[] idKeys = {
                    nameof(Transform.Id),
                    nameof(Transcriber.Id),
                    nameof(AudioExtractor.Id),
                    nameof(SubtitleOutput.Id),
                    "Id" // Kept as string literal since it's an abstract fallback concept in your array merge rule
                };

                foreach (var key in idKeys)
                {
                    var val = workerObj[key]?.Value<string>();
                    if (!string.IsNullOrEmpty(val))
                    {
                        return val;
                    }
                }
            }
            return null;
        }

        /// <summary>
        /// Recursively removes "$id" properties that aren't needed, and renames needed "$id"s and "$ref"s.
        /// </summary>
        private static void CleanupAndRenameIds(JToken token, HashSet<string> neededIds, Dictionary<string, string> idMap)
        {
            if (token is JObject obj)
            {
                // Handle $id
                var idToken = obj["$id"];
                if (idToken != null)
                {
                    var oldId = idToken.Value<string>();
                    if (!neededIds.Contains(oldId))
                    {
                        obj.Remove("$id");
                    }
                    else if (idMap.TryGetValue(oldId, out string descriptiveName))
                    {
                        obj["$id"] = descriptiveName;
                    }
                }

                // Handle $ref
                var refToken = obj["$ref"];
                if (refToken != null)
                {
                    var oldRef = refToken.Value<string>();
                    if (idMap.TryGetValue(oldRef, out string descriptiveName))
                    {
                        obj["$ref"] = descriptiveName;
                    }
                }

                // Recurse (using ToList() to avoid modification exceptions)
                foreach (var prop in obj.Properties().ToList())
                {
                    CleanupAndRenameIds(prop.Value, neededIds, idMap);
                }
            }
            else if (token is JArray arr)
            {
                foreach (var item in arr)
                {
                    CleanupAndRenameIds(item, neededIds, idMap);
                }
            }
        }

        /// <summary>
        /// Recursively removes JSON.NET type metadata ($type and $values) from dynamic objects 
        /// and generic collections to produce clean JSON output.
        /// </summary>
        private static void CleanDynamicAndCollectionTypes(JToken token)
        {
            if (token is JObject obj)
            {
                // Process children bottom-up first so replacements don't break our traversal
                foreach (var prop in obj.Properties().ToList())
                {
                    CleanDynamicAndCollectionTypes(prop.Value);
                }

                var typeToken = obj["$type"];
                if (typeToken != null)
                {
                    string typeValue = typeToken.Value<string>();
                    var valuesToken = obj["$values"];

                    if (valuesToken != null && obj.Parent != null)
                    {
                        // It's a wrapped collection (e.g., List<object>). 
                        // Replace the metadata wrapper object directly with the array.
                        obj.Replace(valuesToken);
                    }
                    else if (typeValue != null && typeValue.Contains("System.Dynamic.ExpandoObject"))
                    {
                        // It's a dynamic dictionary. Just remove the type property.
                        obj.Remove("$type");
                    }
                }
            }
            else if (token is JArray arr)
            {
                foreach (var item in arr.ToList())
                {
                    CleanDynamicAndCollectionTypes(item);
                }
            }
        }

        /// <summary>
        /// Recursively searches the JToken hierarchy for "$ref" properties and extracts their values alongside the property name that holds them.
        /// </summary>
        private static IEnumerable<(string RefId, string PropertyName)> GetRefs(JToken token)
        {
            var refs = new List<(string, string)>();
            GetRefsRecursive(token, refs);
            return refs;
        }

        private static void GetRefsRecursive(JToken token, List<(string, string)> refs)
        {
            if (token is JObject obj)
            {
                if (obj.TryGetValue("$ref", out var refToken))
                {
                    string propName = (obj.Parent as JProperty)?.Name ?? "UnknownProperty";
                    refs.Add((refToken.Value<string>(), propName));
                }

                foreach (var prop in obj.Properties())
                {
                    GetRefsRecursive(prop.Value, refs);
                }
            }
            else if (token is JArray arr)
            {
                foreach (var item in arr)
                {
                    GetRefsRecursive(item, refs);
                }
            }
        }

        internal class ValidatingReferenceResolver : IReferenceResolver
        {
            private readonly IReferenceResolver r_parent;

            public ValidatingReferenceResolver(IReferenceResolver parentResolver)
            {
                r_parent = parentResolver;
            }

            public void AddReference(object context, string reference, object value) => r_parent.AddReference(context, reference, value);
            public string GetReference(object context, object value) => r_parent.GetReference(context, value);
            public bool IsReferenced(object context, object value) => r_parent.IsReferenced(context, value);
            public object ResolveReference(object context, string reference) => r_parent.ResolveReference(context, reference) 
                    ?? throw new Exception($"Reference '{reference}' cannot be resolved.");
        }

        public class JTokenIdOverride
        { 
            public string TypeName { get; }
            public string NewId { get; }
            public string OldId { get; set; }

            public JTokenIdOverride(string typeName, string newId)
            {
                TypeName = typeName;
                NewId = newId;
                OldId = null;
            }
        }

        static public JToken OverridesIdInJObject(JToken token, List<JTokenIdOverride> replacements)
            => OverridesIdInJObject(token, replacements, "$", null);

        static public JToken OverridesIdInJObject(
            JToken token,
            List<JTokenIdOverride> replacements,
            string path,
            Action<string> log)
        {
            try
            {
                if (token is JObject obj)
                {
                    // Log node enter (optional, might be chatty)
                    // log?.Invoke($"Visiting {path} (type={obj["$type"]?.ToString() ?? "n/a"})");

                    var type = (string)obj["$type"];
                    if (type?.StartsWith("<>") == true)
                    {
                        log?.Invoke($"[{path}] Removing compiler-generated $type '{type}'.");
                        obj.Remove("$type");
                        type = null;
                    }

                    // Replace $id if it matches a first-time TypeName
                    var match = replacements.FirstOrDefault(t => t.TypeName == type && t.OldId == null);
                    if (match != null)
                    {
                        match.OldId = (string)obj["$id"];
                        var oldId = match.OldId ?? "(null)";
                        obj["$id"] = match.NewId;
                        log?.Invoke($"[{path}] Overriding $id: {oldId} -> {match.NewId} for type '{type}'.");
                    }
                    else
                    {
                        if (obj.Property("$id") != null)
                        {
                            log?.Invoke($"[{path}] Removing unneeded $id '{obj["$id"]}'.");
                            obj.Remove("$id");
                        }
                    }

                    // Resolve $ref
                    var reference = (string)obj["$ref"];
                    if (reference != null)
                    {
                        var byOldId = replacements.FirstOrDefault(t => t.OldId == reference);
                        if (byOldId != null)
                        {
                            log?.Invoke($"[{path}] Rewriting $ref: {reference} -> {byOldId.NewId}.");
                            obj["$ref"] = byOldId.NewId;
                        }
                        else
                        {
                            var message = $"Unresolvable $ref '{reference}' at {path} (token.Path='{token.Path}'). " +
                                          "No matching OldId recorded. " +
                                          "Hints: verify SharedObjects order and that all owners with $id were visited before $ref nodes.";
                            throw new Exception(message);
                        }
                    }

                    // Recurse into properties
                    foreach (var property in obj.Properties().ToList())
                    {
                        var childPath = path + "." + property.Name;
                        OverridesIdInJObject(property.Value, replacements, childPath, log);
                    }
                }
                else if (token is JArray array)
                {
                    for (int i = 0; i < array.Count; i++)
                    {
                        var childPath = $"{path}[{i}]";
                        OverridesIdInJObject(array[i], replacements, childPath, log);
                    }
                }
                // JValue: nothing to do
                return token;
            }
            catch (Exception ex)
            {
                // Wrap to add path context if not already present
                throw new Exception($"While processing {path} (token.Path='{token.Path}'):\n{ex.Message}", ex);
            }
        }
    }
}