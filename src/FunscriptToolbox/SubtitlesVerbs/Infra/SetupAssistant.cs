using FunscriptToolbox.SubtitlesVerbs.Processors;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// 'Getting started' of the web UI (a new user, until his first subtitles): the workflows (the folders next to the main configuration
    /// that have a .override.config, with their Description), the API keys their steps can use (present or not: the values are never given),
    /// Whisper (the path configured, the places where it's usually installed), and the actions: test a key, use a Whisper found.
    /// </summary>
    internal sealed class SetupAssistant
    {
        private readonly string r_baseConfigPath;
        private readonly SubtitleGeneratorPrivateConfig r_privateConfig;

        public SetupAssistant(string baseConfigPath, SubtitleGeneratorPrivateConfig privateConfig)
        {
            r_baseConfigPath = Path.GetFullPath(baseConfigPath);
            r_privateConfig = privateConfig;
        }

        private string RootFolder => Path.GetDirectoryName(r_baseConfigPath);
        private string OverrideFileName => Path.GetFileNameWithoutExtension(r_baseConfigPath) + ".override.config";
        private string UserOverridePath => Path.Combine(RootFolder, Path.GetFileNameWithoutExtension(r_baseConfigPath) + ".override.user.config");

        /// <summary>A workflow: its folder, its configuration (as for a scene in a sub-folder of it), or the error that stops it from loading.</summary>
        private sealed class Workflow
        {
            public string Folder;
            public string FullPath;
            public SubtitleGeneratorConfig Config;
            public string Error;
        }

        private List<Workflow> LoadWorkflows()
        {
            var list = new List<Workflow>();
            if (!Directory.Exists(RootFolder))
                return list;
            foreach (var dir in Directory.EnumerateDirectories(RootFolder).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                if (!File.Exists(Path.Combine(dir, OverrideFileName)))
                    continue;
                var workflow = new Workflow { Folder = Path.GetFileName(dir), FullPath = dir };
                try
                {
                    // (a scene in a sub-folder of the workflow: the folder of the scene doesn't need to exist)
                    workflow.Config = SubtitleGeneratorConfigLoader.LoadHierarchically(r_baseConfigPath, Path.Combine(dir, "_scene_", "_scene_.mp4"));
                }
                catch (Exception ex)
                {
                    workflow.Error = ex.Message;
                }
                // (a folder whose configuration runs nothing, ex. a folder to put scenes aside: not a workflow)
                if (workflow.Config != null && !GetPossibleSteps(workflow.Config).Any())
                    continue;
                list.Add(workflow);
            }
            return list;
        }

        /// <summary>
        /// The steps that will run in a workflow: the ones enabled (the choices made applied), and for a choice with nothing chosen yet,
        /// the steps of its suggested choice (what a new user will most likely choose; not the other choices: ex. Whisper, only one of the
        /// ways to transcribe, is not needed by every workflow).
        /// </summary>
        private static IEnumerable<SubtitleWorker> GetPossibleSteps(SubtitleGeneratorConfig config)
        {
            var workers = config.Workers ?? Array.Empty<SubtitleWorker>();
            var suggestedSteps = new HashSet<string>(Choice.GetChoices(config)
                .Where(c => c.NeedsChoice)
                .SelectMany(c => (c.Choices ?? Array.Empty<ChoiceOption>())
                    .Where(o => o != null && string.Equals(o.Id, c.Suggested, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(o => o.GetSteps())), StringComparer.Ordinal);
            return workers.Where(w => w != null && w.IsTask && (w.Enabled || suggestedSteps.Contains(w.Id)));
        }

        /// <summary>The AI engines of a step (its properties that are an engine).</summary>
        private static IEnumerable<AIEngine> GetEngines(SubtitleWorker worker)
            => worker.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => typeof(AIEngine).IsAssignableFrom(p.PropertyType) && p.GetIndexParameters().Length == 0)
                .Select(p => p.GetValue(worker) as AIEngine)
                .Where(e => e != null);

        /// <summary>The engines that call an API, and the names of the keys they use (a collection: any one of them is enough).</summary>
        private static IEnumerable<AIEngineAPI> GetApiEngines(AIEngine engine)
            => engine is AIEngineCollection collection ? collection.Engines.Where(e => e != null)
                : engine is AIEngineAPI api ? new[] { api }
                : Enumerable.Empty<AIEngineAPI>();

        /// <summary>All the engines that call an API in a configuration: the ones of its steps (enabled or not) and its shared objects.</summary>
        private static IEnumerable<AIEngineAPI> GetAllApiEngines(SubtitleGeneratorConfig config)
            => (config.Workers ?? Array.Empty<SubtitleWorker>()).Where(w => w != null).SelectMany(GetEngines)
                .Concat((config.SharedObjects ?? Array.Empty<object>()).OfType<AIEngine>())
                .SelectMany(GetApiEngines);

        public object GetInfo()
        {
            var workflows = LoadWorkflows();
            var keyGroups = new List<(string[] Names, List<string> Workflows)>();
            var whisperWorkflows = new List<string>();
            string whisperPath = null;
            string whisperModel = null;
            foreach (var workflow in workflows.Where(w => w.Config != null))
            {
                foreach (var step in GetPossibleSteps(workflow.Config))
                {
                    foreach (var engine in GetEngines(step))
                    {
                        var names = GetApiEngines(engine).Select(e => e.APIKeyName).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        if (names.Length == 0)
                            continue;
                        var group = keyGroups.FirstOrDefault(g => g.Names.SequenceEqual(names, StringComparer.OrdinalIgnoreCase));
                        if (group.Names == null)
                        {
                            group = (names, new List<string>());
                            keyGroups.Add(group);
                        }
                        if (!group.Workflows.Contains(workflow.Folder))
                            group.Workflows.Add(workflow.Folder);
                    }
                    if (step is TranscriberAudioFull full && full.TranscriberTool is TranscriberToolAudioPurfviewWhisper whisper)
                    {
                        if (!whisperWorkflows.Contains(workflow.Folder))
                            whisperWorkflows.Add(workflow.Folder);
                        whisperPath ??= whisper.ApplicationFullPath;
                        whisperModel ??= whisper.Model;
                    }
                }
            }
            // (a group that is the same as another one with more names: kept, they are said separately (ex. a step that needs Gemini only))
            var keys = keyGroups.Select(g => new
            {
                names = g.Names.Select(n => new { name = n, present = !string.IsNullOrEmpty(r_privateConfig.GetValue(n)) }).ToArray(),
                workflows = g.Workflows.ToArray()
            }).ToArray();

            // (every key the configuration knows: the ones of all its engines (the shared objects too, ex. a Poe engine no step uses yet), for
            // the 'API keys' window of the page: set in advance, replaced; the workflows that use each one now)
            var allKeys = workflows.Where(w => w.Config != null)
                .SelectMany(w => GetAllApiEngines(w.Config))
                .Select(e => e.APIKeyName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Select(n => new
                {
                    name = n,
                    present = !string.IsNullOrEmpty(r_privateConfig.GetValue(n)),
                    workflows = keyGroups.Where(g => g.Names.Contains(n, StringComparer.OrdinalIgnoreCase)).SelectMany(g => g.Workflows).Distinct().ToArray()
                })
                .ToArray();

            var whisperConfigured = whisperPath != null && !Choice.IsPlaceholder(whisperPath);
            var whisperExists = whisperConfigured && File.Exists(whisperPath);
            whisperModel = string.IsNullOrWhiteSpace(whisperModel) ? null : whisperModel.Trim();
            return new
            {
                privateConfigFile = Path.GetFileNameWithoutExtension(r_baseConfigPath) + ".private.config",
                workflows = workflows.Select(w => new
                {
                    folder = w.Folder,
                    description = w.Config?.Description,
                    error = w.Error,
                    keys = keys.Where(k => k.workflows.Contains(w.Folder)).Select(k => k.names.Select(n => n.name).ToArray()).ToArray(),
                    whisper = whisperWorkflows.Contains(w.Folder)
                }).ToArray(),
                keys,
                allKeys,
                whisper = whisperWorkflows.Count == 0 ? null : new
                {
                    workflows = whisperWorkflows.ToArray(),
                    path = whisperConfigured ? whisperPath : null,
                    exists = whisperExists,
                    found = FindWhisper().Where(p => !string.Equals(p, whisperPath, StringComparison.OrdinalIgnoreCase)).ToArray(),
                    // (its model: next to it; the one configured missing: 'Download' only gets it)
                    model = whisperModel,
                    hasModel = whisperModel == null || (whisperExists && WhisperInstaller.HasModel(whisperPath, whisperModel)),
                    // ('Download': where it goes, null: no build for this system; the download going on / the last one)
                    downloadFolder = WhisperInstaller.SystemName == null ? null : WhisperInstaller.InstallFolder,
                    download = WhisperInstaller.GetState(),
                    // (the one configured was started at the end of the download: no 'Check')
                    startedAfterDownload = whisperExists && WhisperInstaller.StartedAfterDownload(whisperPath)
                }
            };
        }

        /// <summary>Where Purfview's faster-whisper usually is (installed by Subtitle Edit, see the wiki), and the folders of PATH: the ones that exist.</summary>
        internal static IEnumerable<string> FindWhisper()
        {
            const string relative = @"Whisper\Purfview-Whisper-Faster\faster-whisper-xxl.exe";
            var candidates = new List<string>();
            void AddUnder(Environment.SpecialFolder folder, string sub)
            {
                var root = Environment.GetFolderPath(folder);
                if (!string.IsNullOrEmpty(root))
                    candidates.Add(Path.Combine(root, sub, relative));
            }
            AddUnder(Environment.SpecialFolder.ApplicationData, "Subtitle Edit");
            AddUnder(Environment.SpecialFolder.LocalApplicationData, "Subtitle Edit");
            AddUnder(Environment.SpecialFolder.ProgramFiles, "Subtitle Edit");
            AddUnder(Environment.SpecialFolder.ProgramFilesX86, "Subtitle Edit");
            AddUnder(Environment.SpecialFolder.LocalApplicationData, Path.Combine("Programs", "Subtitle Edit"));
            // (the one downloaded by 'Download', see WhisperInstaller)
            candidates.Add(WhisperInstaller.InstalledExe);
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Where(d => !string.IsNullOrWhiteSpace(d)))
            {
                try { candidates.Add(Path.Combine(dir.Trim().Trim('"'), WhisperInstaller.ExeName)); } catch (ArgumentException) { }
            }
            return candidates.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        /// <summary>
        /// Checks an API key with a free request of its provider (the list of its models, see AIEngineAPI.CreateKeyCheckRequest), made like
        /// the engine that uses it in the workflows. value null: the key saved in the .private.config.
        /// </summary>
        public object TestKey(string name, string value)
        {
            var key = string.IsNullOrWhiteSpace(value) ? r_privateConfig.GetValue(name) : value.Trim();
            if (string.IsNullOrEmpty(key))
                return new { ok = false, message = "No key to test: enter it first." };
            // (the engine of a step that will run first; otherwise any engine of the configuration with this key, ex. a Poe engine no step
            // uses yet: the key set in advance)
            var configs = LoadWorkflows().Where(w => w.Config != null).Select(w => w.Config).ToList();
            var engine = configs.SelectMany(GetPossibleSteps).SelectMany(GetEngines).SelectMany(GetApiEngines)
                .Concat(configs.SelectMany(GetAllApiEngines))
                .FirstOrDefault(e => string.Equals(e.APIKeyName, name, StringComparison.OrdinalIgnoreCase));
            if (engine == null)
                return new { ok = false, message = $"No engine of the configuration uses '{name}': nothing to test it with." };
            using var request = engine.CreateKeyCheckRequest(key);
            if (request == null)
                return new { ok = (bool?)null, message = $"Can't be checked for free with {engine.ToolName}: it's checked by the first request of a scene." };
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                using var response = client.Send(request);
                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode)
                {
                    // (a provider that answers this request without checking the key (ex. Poe): the same request with a key surely wrong
                    //  is accepted too: nothing was checked)
                    using var control = engine.CreateKeyCheckRequest("not-a-key-" + Guid.NewGuid().ToString("N"));
                    using var controlResponse = client.Send(control);
                    if (controlResponse.IsSuccessStatusCode)
                        return new { ok = (bool?)null, message = $"Can't be checked for free: {engine.ToolName} answers without checking the key. It's checked by the first request of a scene." };
                    return new { ok = (bool?)true, message = $"Accepted by {engine.ToolName}." };
                }
                var detail = ErrorMessageOf(body);
                var why = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.BadRequest => "Refused: check the key (copied whole, for the right provider).",
                    HttpStatusCode.TooManyRequests => "The key works, but its limit is reached for now (quota, or too many requests).",
                    _ => $"{engine.ToolName} answered {(int)response.StatusCode}."
                };
                return new { ok = false, message = why + (detail != null ? $" ({detail})" : "") };
            }
            catch (Exception ex)
            {
                return new { ok = false, message = $"Can't reach {engine.ToolName}: {ex.Message}" };
            }
        }

        /// <summary>The message of an error answer (JSON { "error": { "message" } } or { "error": "..." }), short; null: none.</summary>
        private static string ErrorMessageOf(string body)
        {
            try
            {
                var json = JToken.Parse(body);
                var message = (json["error"] as JObject)?["message"]?.ToString() ?? (json["error"] as JValue)?.ToString() ?? json["message"]?.ToString();
                return message == null ? null : message.Length > 160 ? message.Substring(0, 160) + "…" : message;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The path of Whisper (Purfview's faster-whisper .exe) written in the .override.user.config of the main folder (the shared object
        /// 'TranscriberToolPurfviewWhisper', for all the workflows). Only a file that exists.
        /// </summary>
        public object UseWhisperPath(string path)
        {
            // (tested first: only a Whisper that starts is saved)
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                var notStarting = WhisperInstaller.StartsAsync(path, TimeSpan.FromMinutes(2)).GetAwaiter().GetResult();
                if (notStarting != null)
                    return new { ok = false, message = $"Not saved: {notStarting}", savedIn = (string)null };
            }
            var error = SaveWhisperPath(path);
            return error != null
                ? new { ok = false, message = error, savedIn = (string)null }
                : new { ok = true, message = "It works.", savedIn = $"Saved in '{Path.GetFileName(UserOverridePath)}' (main folder)." };
        }

        /// <summary>See UseWhisperPath: the error, or null.</summary>
        private string SaveWhisperPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || (OperatingSystem.IsWindows() && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) || !File.Exists(path))
                return OperatingSystem.IsWindows() ? "Not an .exe that exists." : "Not a file that exists.";
            var file = File.Exists(UserOverridePath) ? SubtitleGeneratorConfigLoader.ReadConfigFile(UserOverridePath) : new JObject();
            if (!(file["SharedObjects"] is JArray shared))
            {
                shared = new JArray();
                file.AddFirst(new JProperty("SharedObjects", shared));
            }
            var item = shared.OfType<JObject>().FirstOrDefault(o => string.Equals((string)o["$id"], WhisperSharedObjectId, StringComparison.Ordinal));
            if (item == null)
            {
                item = new JObject { ["$id"] = WhisperSharedObjectId };
                shared.Add(item);
            }
            item["ApplicationFullPath"] = path;
            // (the file before: in '.bak', like the 'Config' tab)
            if (File.Exists(UserOverridePath))
                File.Copy(UserOverridePath, UserOverridePath + ".bak", overwrite: true);
            SubtitleGeneratorConfigLoader.WriteUserConfigFile(UserOverridePath, file);
            return null;
        }

        /// <summary>The Whisper of the workflows (the first one that uses it), or null.</summary>
        private TranscriberToolAudioPurfviewWhisper GetWhisperTool()
            => LoadWorkflows().Where(w => w.Config != null)
                .SelectMany(w => GetPossibleSteps(w.Config))
                .OfType<TranscriberAudioFull>()
                .Select(t => t.TranscriberTool)
                .OfType<TranscriberToolAudioPurfviewWhisper>()
                .FirstOrDefault();

        /// <summary>
        /// 'Download' (see WhisperInstaller): the Whisper configured when it exists, only its model if missing; otherwise the one downloaded
        /// before when it's there, or the program (in 'Tools' next to FunscriptToolbox), then its model, then its path saved like 'Use
        /// it' (not before: the configuration doesn't point to a Whisper without its model).
        /// </summary>
        public object DownloadWhisper()
        {
            var tool = GetWhisperTool();
            if (tool == null)
                return new { ok = (bool?)false, message = "No workflow uses Whisper." };
            var configured = string.IsNullOrWhiteSpace(tool.ApplicationFullPath) || Choice.IsPlaceholder(tool.ApplicationFullPath) ? null : tool.ApplicationFullPath;
            var notStarted = configured != null && File.Exists(configured)
                ? WhisperInstaller.Start(configured, tool.Model, saveExePath: null)
                : WhisperInstaller.Start(File.Exists(WhisperInstaller.InstalledExe) ? WhisperInstaller.InstalledExe : null, tool.Model, SaveWhisperPath);
            return new { ok = notStarted == null ? (bool?)null : false, message = notStarted ?? "Started." };
        }

        /// <summary>
        /// Checks the Whisper configured (the first workflow that uses it): its path set, its .exe found, and it starts ('--help', at most
        /// 2 minutes). Its model: looked for in the '_models' folder next to it (where Subtitle Edit downloads them), only said.
        /// </summary>
        public object CheckWhisper()
        {
            var tool = GetWhisperTool();
            if (tool == null)
                return new { ok = (bool?)null, message = "No workflow uses Whisper." };
            var path = tool.ApplicationFullPath;
            if (string.IsNullOrWhiteSpace(path) || Choice.IsPlaceholder(path))
                return new { ok = (bool?)false, message = "Its path is not set yet." };
            if (!File.Exists(path))
                return new { ok = (bool?)false, message = $"Not found: '{path}'." };
            try
            {
                using var process = new System.Diagnostics.Process
                {
                    StartInfo = new System.Diagnostics.ProcessStartInfo(path, "--help")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        // (its own input, closed: not the console of the application, which waits for ENTER (see
                        //  WebUiServer.StartConsoleExitListener); inherited, faster-whisper can block at its start (seen in VS Code))
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    }
                };
                process.Start();
                process.StandardInput.Close();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                // (the first start after an install can be slow, ex. an antivirus that looks at its thousands of files)
                if (!process.WaitForExit(120_000))
                {
                    try { process.Kill(true); } catch (Exception) { }
                    return new { ok = (bool?)false, message = "It started but didn't answer in 2 minutes. The first start after an install is the slowest: Check again." };
                }
                var output = (stdout.Result ?? "") + (stderr.Result ?? "");
                if (process.ExitCode != 0 && output.IndexOf("usage", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    var first = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                    return new { ok = (bool?)false, message = $"It doesn't start correctly (exit code {process.ExitCode}){(first != null ? $": {first}" : ".")}" };
                }
                // (its help names it: another program that ends without error is not Whisper)
                if (output.IndexOf("whisper", StringComparison.OrdinalIgnoreCase) < 0)
                    return new { ok = (bool?)false, message = "It's not Faster-Whisper (it doesn't answer like it)." };
            }
            catch (Exception ex)
            {
                return new { ok = (bool?)false, message = $"Can't start it: {ex.Message}" };
            }
            // (its model: in '_models' next to it, ex. 'faster-whisper-large-v2' for the model 'Large-V2'; missing: 'Download' in the page)
            var model = (tool.Model ?? "").Trim();
            return new
            {
                ok = (bool?)true,
                message = "It works." + (model.Length == 0 || WhisperInstaller.HasModel(path, model) ? ""
                    : $" Its model '{model}' is not in '{Path.GetDirectoryName(WhisperInstaller.ModelFolder(path, model))}' yet.")
            };
        }

        /// <summary>The $id of the shared object of Whisper in the main configuration (see SubtitleGeneratorConfigExample).</summary>
        internal const string WhisperSharedObjectId = "TranscriberToolPurfviewWhisper";
    }
}
