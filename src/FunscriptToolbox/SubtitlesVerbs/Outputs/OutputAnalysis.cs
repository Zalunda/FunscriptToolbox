using FunscriptToolbox.SubtitlesVerbs.Infra;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace FunscriptToolbox.SubtitlesVerbs.Outputs
{
    [ConfigDoc("Writes what the analysts of some steps find (the same as the 'Analyst' of the Viewer of the web UI), next to the scene, one file per step " +
        "('<scene>.analysis.<step id>.json'): the numbers (counts, medians of the offsets...), every subtitle analyzed (its times, its offsets, its tags, its note), " +
        "what they mean, and what produced them (the settings of the steps and a hash of their configuration). To compare the scenes and the settings later, " +
        "with the files of many scenes put together. An analysis not complete yet (ex. the review not done: the track alone) is written anyway, marked as such " +
        "('complete': false, 'incompleteReason'), and written again at the next run.",
        Advice = "Keep CanBeUpdated: written again at each run (ex. after a change of the settings of the step analyzed).")]
    internal class OutputAnalysis : SubtitleOutput
    {
        /// <summary>The version of the content of the files (changed when what is written changes: the files of several versions can be put together).</summary>
        public const int FileFormatVersion = 1;

        [ConfigDoc("The ids of the steps whose analysts are written, separated by ',' (ex. \"transcription-from-google-ai-transcribe\"): steps that have an analyst " +
            "in the Viewer of the web UI. A step not enabled is left out (nothing to analyze).")]
        [JsonProperty(Order = 5, Required = Required.Always)]
        public string StepIds { get; set; }

        private string[] GetStepIds()
            => (this.StepIds ?? string.Empty).Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

        protected override void DescribeDataFlow(WorkerDataFlow flow)
        {
            base.DescribeDataFlow(flow);
            foreach (var id in GetStepIds())
            {
                flow.Input(DataKind.Track, id, "analyzed");
                flow.Output(DataKind.File, $".analysis.{id}.json");
            }
        }

        /// <summary>
        /// The analysts of the enabled steps (a step not enabled: nothing to analyze, left out; none: nothing to write). null: a step can't be
        /// analyzed (see reason).
        /// </summary>
        private List<ViewerAnalyst> GetAnalysts(SubtitleGeneratorContext context, out string reason)
        {
            reason = null;
            var ids = GetStepIds();
            if (ids.Length == 0)
            {
                reason = "StepIds is empty: no step to analyze.";
                return null;
            }
            var analysts = new List<ViewerAnalyst>();
            foreach (var id in ids)
            {
                var step = (context.Config.Workers ?? Array.Empty<SubtitleWorker>()).FirstOrDefault(w => w.Id == id);
                if (step == null)
                {
                    reason = $"StepIds: no step has the id '{id}'.";
                    return null;
                }
                // (ex. a workflow where the step analyzed is not used)
                if (!step.Enabled)
                    continue;
                if (!(step is IProvidesViewerAnalysts provider))
                {
                    reason = $"StepIds: the step '{id}' has no analyst.";
                    return null;
                }
                analysts.AddRange(provider.GetViewerAnalysts(context.Config));
            }
            return analysts;
        }

        private static string GetFilePath(SubtitleGeneratorContext context, ViewerAnalyst analyst)
            => context.WIP.BaseFilePath + $".analysis.{analyst.FileKey}.json";

        // (never waits for the analysis to be complete (ex. the review not done): what can be analyzed is written, with why it's not
        //  complete yet ('complete' / 'incompleteReason' in the file); written again at the next run (CanBeUpdated))
        protected override bool IsPrerequisitesMet(SubtitleGeneratorContext context, out string reason)
            => GetAnalysts(context, out reason) != null;

        protected override bool IsFinished(SubtitleGeneratorContext context)
        {
            var analysts = GetAnalysts(context, out _);
            return analysts != null && analysts.All(a => File.Exists(GetFilePath(context, a)));
        }

        protected override void DoWork(SubtitleGeneratorContext context)
        {
            foreach (var analyst in GetAnalysts(context, out var reason) ?? throw new InvalidOperationException(reason))
            {
                ViewerAnalysis analysis = null;
                // (a step running beside it can change what is read: tried again)
                for (var attempt = 0; analysis == null; attempt++)
                {
                    try
                    {
                        analysis = analyst.Analyze(context);
                    }
                    catch (InvalidOperationException) when (attempt < 3) { }
                }

                var notReady = analyst.GetNotReadyReason?.Invoke(context);
                var filePath = GetFilePath(context, analyst);
                context.SoftDelete(filePath);
                File.WriteAllText(filePath, BuildFileContent(context, analyst, analysis, notReady), Encoding.UTF8);
                context.WriteInfo($"{analyst.Name}: '{Path.GetFileName(filePath)}' written ({analysis.Main?.Items.Count ?? 0} subtitles analyzed" +
                    (notReady != null ? $"; not complete yet: {notReady}, written again at the next run" : string.Empty) + ").");
            }
        }

        /// <summary>
        /// The file: what it is and what produced it (indented, to be read), then every subtitle analyzed, one by line (to be read by a program,
        /// and still readable). The keys of the numbers / values are the ones of the analysis (see ViewerAnalysis.Conventions).
        /// </summary>
        private static string BuildFileContent(SubtitleGeneratorContext context, ViewerAnalyst analyst, ViewerAnalysis analysis, string notReadyReason)
        {
            var wip = context.WIP;
            var header = new JObject
            {
                ["format"] = FileFormatVersion,
                ["createdAt"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
                // (not complete: ex. the review not done yet, the subtitles analyzed are the ones of the track; to leave out when put together)
                ["complete"] = notReadyReason == null,
                ["incompleteReason"] = notReadyReason,
                ["analyst"] = new JObject { ["kind"] = analyst.Kind, ["id"] = analyst.Id, ["name"] = analyst.Name },
                ["app"] = GetApplicationInfo(),
                ["scene"] = new JObject
                {
                    ["name"] = Path.GetFileName(wip.BaseFilePath),
                    ["durationMs"] = (long)(wip.TimelineMap?.Duration.TotalMilliseconds ?? 0),
                    ["parts"] = new JArray((wip.TimelineMap?.Segments ?? Array.Empty<TimelineSegment>()).Select(p => new JObject
                    {
                        ["file"] = p.Filename,
                        ["offsetMs"] = (long)p.Offset.TotalMilliseconds,
                        ["durationMs"] = (long)p.Duration.TotalMilliseconds
                    }))
                },
                ["conventions"] = JObject.FromObject(analysis.Conventions),
                ["steps"] = new JArray(analysis.Steps.Distinct().Select(DescribeStep)),
                ["numbers"] = JObject.FromObject(analysis.Numbers),
                ["warnings"] = new JArray(analysis.Summary)
            };

            var items = (analysis.Main?.Items ?? new List<ViewerAnalysisItem>())
                .OrderBy(i => i.StartTime)
                .Select(i => new JObject
                {
                    ["s"] = (long)i.StartTime.TotalMilliseconds,
                    ["e"] = (long)i.EndTime.TotalMilliseconds,
                    ["text"] = i.Text,
                    ["color"] = i.Color,
                    ["tags"] = new JArray(i.Tags),
                    ["values"] = JObject.FromObject(i.Values),
                    ["note"] = i.Note,
                    ["info"] = JObject.FromObject(i.Info)
                }.ToString(Formatting.None))
                .ToList();

            var text = header.ToString(Formatting.Indented);
            var builder = new StringBuilder(text.Substring(0, text.LastIndexOf('}')).TrimEnd());
            builder.Append(",\n  \"items\": [\n    ");
            builder.Append(string.Join(",\n    ", items));
            builder.Append("\n  ]\n}\n");
            return builder.ToString();
        }

        /// <summary>A step: its type, its id, its configuration (as used) and a short hash of it (the same settings: the same hash).</summary>
        private static JObject DescribeStep(SubtitleWorker step)
        {
            var result = new JObject { ["id"] = step.Id, ["type"] = step.GetType().Name };
            try
            {
                var config = JObject.FromObject(step, SubtitleGeneratorConfigLoader.rs_serializer);
                using var sha = SHA256.Create();
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(config.ToString(Formatting.None)));
                result["configHash"] = string.Concat(hash.Take(6).Select(b => b.ToString("x2")));
                result["config"] = config;
            }
            catch (Exception ex)
            {
                result["configError"] = ex.Message;
            }
            return result;
        }

        /// <summary>The version of the application; a debug build: also its git commit, and whether the code had changes not committed.</summary>
        private static JObject GetApplicationInfo()
        {
            var result = new JObject
            {
                ["assemblyVersion"] = Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
                ["wipFormatVersion"] = WorkInProgressSubtitles.CURRENT_FORMAT_VERSION
            };
#if DEBUG
            var commit = RunGit("rev-parse --short HEAD");
            if (commit != null)
            {
                result["commit"] = commit;
                var status = RunGit("status --porcelain");
                if (status != null)
                    result["uncommittedChanges"] = status.Length > 0;
            }
#endif
            return result;
        }

#if DEBUG
        /// <summary>(debug build) A git command in the folder of the application (inside the repository): its output, null when it fails.</summary>
        private static string RunGit(string arguments)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo("git", arguments)
                {
                    WorkingDirectory = AppContext.BaseDirectory,
                    // (its own input, closed: not the console of the application, see TitleCardDetector)
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(3000) || process.ExitCode != 0)
                    return null;
                return output.Result.Trim();
            }
            catch (Exception)
            {
                return null;
            }
        }
#endif
    }
}
