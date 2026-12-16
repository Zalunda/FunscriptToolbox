using FunscriptToolbox.Core;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    public abstract class SubtitleWorker
    {
        [ConfigDoc("The id of the step: the other steps use what it produces with this id (ex. in Metadatas.Sources), and an override file uses it to change this step.\n" +
            "What it produces is kept in the .wipsubtitles under this id: a new id = done again from the start.")]
        [JsonProperty(Order = 1, Required = Required.Always)]
        public string Id { get; set; }

        [ConfigDoc("What the step does, in plain words: the title of its box in the 'Flow' view and of its 'Config' tab (ex. \"Full audio transcription with Whisper\"). " +
            "A choice: the question asked (ex. \"How many people talk?\"). null: its class and its Id (a choice: its OutputId, otherwise its Id).")]
        [JsonProperty(Order = 2)]
        public string DisplayName { get; set; }

        [ConfigDoc("false: the step is skipped (and the steps that need what it produces wait). The main configuration defines the steps disabled; each workflow override enables the ones it uses.")]
        [JsonProperty(Order = 3)]
        public bool Enabled { get; set; } = false;

        [ConfigDoc("The stage of the work this step is part of, shown on the scene in the web UI in plain words (ex. \"Transcription\", \"Your review\"): " +
            "the stages in the order of their first step, done / now / to come. null: not shown.")]
        [JsonProperty(Order = 4)]
        public string Stage { get; set; }

        [ConfigDoc("What the step does, in the logs: '<Verb> '<Id>'...' (ex. \"Translating\"). null: the verb of its kind of step (ex. \"Transcribing\").")]
        [JsonProperty(Order = 5)]
        public string Verb { get; set; }

        [ConfigDoc("true: the step runs again each time the scene is processed, even when it's already done (ex. an output file written again with the latest data).",
            Advice = "Leave false. Set it to true temporarily to see the effect of a change on a step that is already done (or use 'Redo this step' in the Flow view).")]
        [JsonProperty(Order = 6)]
        public bool CanBeUpdated { get; set; } = false;

        protected string GetId() => this.Id;

        /// <summary>The verb of the kind of step (when Verb is not set), ex. "Transcribing".</summary>
        protected abstract string GetDefaultVerb();

        private string GetVerbLabel() => string.IsNullOrWhiteSpace(this.Verb) ? GetDefaultVerb() : this.Verb;

        /// <summary>False: the worker is not run and has no task (ex. a choice, applied when the configuration is read).</summary>
        internal virtual bool IsTask => true;

        /// <summary>How the worker is named in the logs and the task tree (and under its DisplayName in the web UI): its class and its Id,
        /// ex. "TranscriberAudioFullAI 'transcription-from-ai'" (how it's found in the files).</summary>
        internal string TypeAndId => $"{GetType().Name} '{GetId()}'";

        /// <summary>What the worker uses and produces (the 'Flow' view of the web UI).</summary>
        internal WorkerDataFlow GetDataFlow()
        {
            var flow = new WorkerDataFlow();
            DescribeDataFlow(flow);
            return flow;
        }

        /// <summary>
        /// Adds what the worker uses (flow.Input...) and produces (flow.Output...). Only used to show the 'Flow' view:
        /// it must follow what the worker really reads / writes (overrides call the base first).
        /// </summary>
        protected virtual void DescribeDataFlow(WorkerDataFlow flow)
        {
        }

        public void Execute(SubtitleGeneratorContext context)
        {
            // --- Pre-Execution Guards ---
            if (!this.Enabled || !this.IsTask)
            {
                return;
            }

            var previousCurrent = TaskScope.Current;
            var node = context.BeginWorkerTask(this, TypeAndId);
            var isHandedToBackground = false;
            try
            {
                isHandedToBackground = ExecuteInNode(context, node, previousCurrent);
            }
            finally
            {
                // (in the background: its node is ended by the background, see SubtitleGeneratorContext.StartBackgroundRun)
                if (!isHandedToBackground)
                    node.Dispose();
            }
        }

        /// <summary>
        /// true: the work of the step runs in the background (see RunsInBackground), the scene continues with the next steps; the steps that
        /// use what it produces wait for it (see SubtitleGeneratorContext.WaitForBackgroundRuns).
        /// </summary>
        internal virtual bool RunsInBackground => false;

        /// <summary>
        /// 'Skip this step' (the button of the page, on a scene where this step was stopped or failed): the text of the button. null: the step
        /// can't be skipped (the steps after it need all of what it makes).
        /// </summary>
        internal virtual string SkipByUserLabel => null;

        /// <summary>The tooltip of the button of <see cref="SkipByUserLabel"/> (also its confirmation).</summary>
        internal virtual string SkipByUserHint => null;

        /// <summary>
        /// 'Skip this step' (see SkipByUserLabel), the scene not running: the step is marked as done with what it already made (saved in the
        /// .wipsubtitles: not done again by a restart, a Rescan; 'Redo this step' does it again). The caller saves the .wipsubtitles.
        /// </summary>
        internal virtual void SkipByUser(SubtitleGeneratorContext context)
            => throw new NotSupportedException($"'{TypeAndId}' can't be skipped.");

        /// <returns>true when the work was handed to the background (its node too).</returns>
        private bool ExecuteInNode(SubtitleGeneratorContext context, ITaskNode node, ITaskNode previousCurrent)
        {
            var inputIds = GetDataFlow().Inputs.SelectMany(input => (input.Id ?? string.Empty).Split(',').Select(s => s.Trim())).ToArray();

            // The name of a choice that it uses (ex. 'transcription'), or a step that a choice runs or not (ex. 'video-processing'), with
            // nothing chosen yet: blocked, the user is asked to choose ('needs you': a popup with the choices). Also when the step was done
            // before: what it uses isn't known until a choice is made.
            {
                var choiceWithPlaceholder = Processors.Choice.FindNotChosen(context.Config, inputIds);
                if (choiceWithPlaceholder != null)
                {
                    PauseBeforeWork(context);
                    BlockForChoice(context, node, choiceWithPlaceholder);
                    return false;
                }
            }

            // What it uses that a step in the background is still producing (ex. the title cards of 'video-processing'): waits for it,
            // when it can run (a step already done doesn't wait, ex. the preparer of a scene already reviewed)
            if (!IsFinished(context) || this.CanBeUpdated || HasChangedSinceLastRun(context, out _))
                context.WaitForBackgroundRuns(inputIds.Concat(inputIds.Select(context.ResolveSourceId)).Where(id => !string.IsNullOrEmpty(id)));

            // (in the page, the start / end of the worker are shown from its task: "Started: ...", "Finished: ... (duration)",
            //  "Skipped: ...: already done", "Blocked: ...: reason". The same messages here only go in the log file)
            if (!IsPrerequisitesMet(context, out var reasonPrerequisites))
            {
                context.WriteLog($"{TypeAndId} can't be done yet: {reasonPrerequisites}");
                node.SetState(TaskState.Blocked, reasonPrerequisites);
                context.AddBlockedWorker(TypeAndId);
                return false;
            }

            // --- Core Execution Logic ---
            // Already finished: runs again only when something changed since the last run, or when the worker can be updated.
            // In the second case, it's only a refresh (the UI doesn't count the scene as changed).
            string reasonNeedsToRun = null;
            var wasFinished = IsFinished(context);
            var needsToRun = !wasFinished;
            var isRefreshOnly = false;
            if (wasFinished)
            {
                if (HasChangedSinceLastRun(context, out reasonNeedsToRun))
                {
                    needsToRun = true;
                }
                else if (this.CanBeUpdated)
                {
                    needsToRun = true;
                    isRefreshOnly = true;
                    reasonNeedsToRun = "worker is updatable";
                    node.MarkAsRefreshOnly();
                }
            }

            // (only a refresh, ex. an output written again: quick, the scene doesn't stop for it)
            if (needsToRun && !isRefreshOnly)
                PauseBeforeWork(context);

            // A value of its configuration still to set (a hint of the installation, ex. "[TOREPLACE-WITH-PathToPurfview]\..."), when
            // the step has to run (a step already done doesn't need it): blocked, the user is asked to set it ('needs you')
            // A choice with nothing chosen that changes what the step does (ex. its settings, a prompt it uses), when the step has to run
            // (a step already done doesn't ask): blocked, the user is asked to choose ('needs you')
            if (needsToRun)
            {
                var notChosen = Processors.Choice.FindNotChosenTouching(context.Config, this.Id).FirstOrDefault();
                if (notChosen != null)
                {
                    BlockForChoice(context, node, notChosen);
                    return false;
                }
            }

            if (needsToRun)
            {
                var placeholderPath = FindPlaceholder(this, null, new HashSet<object>(ReferenceEqualityComparer.Instance), out var placeholderValue);
                if (placeholderPath != null)
                {
                    BlockForUser(context, node, new NeedsUserException(
                        $"'{placeholderPath}' must be set: its value is still '{placeholderValue}' (set it in the Config tab, or in a .override.user.config).",
                        NeedsUserException.ConfigActionPrefix + placeholderPath));
                    return false;
                }
            }

            // (a step that the user can skip, once it's stopped or failed: the button on the scene, see SkipByUser)
            if (needsToRun && this.SkipByUserLabel != null)
            {
                var workerIndex = Array.IndexOf(SceneFlowGraph.GetWorkers(context.Config), this);
                if (workerIndex >= 0)
                    node.SetSkippableStep($"w{workerIndex}", this.SkipByUserLabel, this.SkipByUserHint);
            }

            if (needsToRun)
            {
                var added = reasonNeedsToRun != null ? $" ({reasonNeedsToRun})" : string.Empty;
                context.WriteLog($"{GetVerbLabel()} '{GetId()}'...{added}");
                if (reasonNeedsToRun != null)
                    context.WriteInfo($"Done again: {reasonNeedsToRun}.");
                if (this.RunsInBackground)
                {
                    // (its data object made here: the list of the .wipsubtitles is not changed by two threads)
                    context.WIP.ExecuteLocked(() => EnsureDataObjectExists(context));
                    context.WriteInfo($"{TypeAndId} runs in the background: the next steps start now (the ones that need it wait for it).");
                    context.StartBackgroundRun(this, node, previousCurrent, () => DoWorkAndReport(context, node));
                    return true;
                }
                DoWorkAndReport(context, node);
            }
            else
            {
                context.WriteLog($"{TypeAndId} has already been done.");
                foreach (var line in GetAdditionalStatusLines(context))
                {
                    context.WriteInfoAlreadyDone(line);
                }
                AfterWork(context, wasAlreadyFinished: true);
                node.SetState(TaskState.Skipped, "already done");
            }
            return false;
        }

        /// <summary>
        /// The safe point between two steps ('Close', 'Pause all', 'Pause scene'), just before a step that has something to do (a step already
        /// done doesn't stop the scene): the scene waits here, on the line of this step (the page shows the step it's paused before).
        /// </summary>
        private static void PauseBeforeWork(SubtitleGeneratorContext context) => context.PauseIfClosing();

        /// <summary>The work of the step, with what it tells at the end (finished, stopped, an error...): on the scene, or in the background.</summary>
        private void DoWorkAndReport(SubtitleGeneratorContext context, ITaskNode node)
        {
            {
                var watch = Stopwatch.StartNew();
                try
                {
                    EnsureDataObjectExists(context);
                    DoWork(context);
                    watch.Stop();

                    if (IsFinished(context))
                        context.WriteLog($"Finished in {watch.Elapsed}:");
                    else
                        context.WriteInfo($"Not finished yet in {watch.Elapsed}.");
                    foreach (var line in GetAdditionalStatusLines(context))
                    {
                        context.WriteInfo(line);
                    }
                }
                catch (SceneRestartException ex) when (context.IsInBackground)
                {
                    // (in the background: 'Reload' of the scene, at a safe point of the step (ex. between two parts of the video); what was done
                    //  is kept, it continues when the scene is started again)
                    node.SetState(TaskState.Cancelled, "the scene is started again");
                    context.WriteInfo($"{TypeAndId} ended for the 'Reload' of the scene: what was done is kept, it continues when the scene starts again.", ConsoleColor.Yellow);
                    context.WriteLog(ex.ToString());
                }
                catch (UserStoppedWorkerException ex)
                {
                    // (not an error: the user asked for it, like a pause of the scene)
                    node.SetState(TaskState.Cancelled, "stopped by the user");
                    context.WriteInfo($"{TypeAndId} stopped by the user: what was already received is kept, it continues at the next run (Continue or Rescan).", ConsoleColor.Yellow);
                    // (the main work: the scene ends after this step when the stop put it on hold, see VerbSubtitlesCreate)
                    if (!context.IsInBackground)
                        context.WasStoppedByUser = true;
                    context.WriteLog(ex.ToString());
                }
                catch (OperationCanceledException ex) when (context.BackgroundCancellation.IsCancellationRequested)
                {
                    // (in the background: the scene ended (an error, 'Redo this step'...); what was done is kept, it continues at the next run)
                    node.SetState(TaskState.Cancelled, "the scene ended");
                    context.WriteInfo($"{TypeAndId} stopped: the scene ended. What was done is kept, it continues at the next run.", ConsoleColor.Yellow);
                    context.WriteLog(ex.ToString());
                }
                catch (NeedsUserException ex)
                {
                    // (not an error: something only the user can give, ex. an API key; what was already done is kept)
                    BlockForUser(context, node, ex);
                }
                catch (Exception ex) when (AIEngineAPIException.AsKeyRefused(ex) is NeedsUserException keyRefused)
                {
                    // (an API key refused by the provider: asked again, like a key missing; what was already done is kept)
                    context.WriteLog(ex.ToString());
                    BlockForUser(context, node, keyRefused);
                }
                catch (Exception ex)
                {
                    node.Fail(null);
                    context.WriteError($"An error occured while {GetVerbLabel().ToLower()} '{GetId()}':\n{ex.Message}");
                    context.WriteLog(ex.ToString());
                }
                finally
                {
                    AfterWork(context, wasAlreadyFinished: false);
                }
            }
        }


        /// <summary>The step waits for the user (see NeedsUserException): blocked, with the action offered in the web UI ('needs you').</summary>
        private void BlockForUser(SubtitleGeneratorContext context, ITaskNode node, NeedsUserException ex)
        {
            context.WriteInfo($"{TypeAndId} needs you: {ex.Message}", ConsoleColor.Yellow);
            node.SetState(TaskState.Blocked, ex.Message);
            node.SetUserAction(ex.UserAction);
            context.AddBlockedWorker(TypeAndId);
            context.AddUserTodo($"{TypeAndId}: {ex.Message}");
        }

        /// <summary>
        /// The step waits for a choice (nothing chosen yet, or not one of its choices): 'needs you', with all the choices of the scene with
        /// nothing chosen (this one first): "choice:&lt;workflow ids&gt;|&lt;scene ids&gt;" (by their SaveIn: the page asks the ones of the
        /// workflow first, 'Configure workflow', then the ones of the scene, 'Describe scene').
        /// </summary>
        private void BlockForChoice(SubtitleGeneratorContext context, ITaskNode node, Processors.Choice choice)
        {
            var options = (choice.Choices ?? Array.Empty<Processors.ChoiceOption>()).Where(c => c != null).ToArray();
            var suggested = options.FirstOrDefault(c => string.Equals(c.Id, choice.Suggested, StringComparison.OrdinalIgnoreCase));
            var open = new[] { choice }.Concat(Processors.Choice.GetChoices(context.Config).Where(c => c.NeedsChoice && c != choice)).ToArray();
            string IdsOf(Processors.ChoiceSaveIn saveIn) => string.Join(",", open.Where(c => c.SaveIn == saveIn).Select(c => c.Id));
            // (the scene stops here, the next steps don't start: answered, it starts again right away, nothing running to wait for)
            context.StopSceneForChoice(choice.ShownName);
            BlockForUser(context, node, new NeedsUserException(
                (choice.HasPlaceholder ? "" : $"'{choice.Selected}' is not one of the choices of '{choice.Id}'. ") +
                $"Choose '{choice.ShownName}':{string.Join(", ", options.Select(c => $"'{Processors.Choice.Label(c)}'"))}" +
                (suggested != null ? $" (suggested: '{Processors.Choice.Label(suggested)}')." : "."),
                NeedsUserException.ChoiceActionPrefix + IdsOf(Processors.ChoiceSaveIn.Workflow) + "|" + IdsOf(Processors.ChoiceSaveIn.Scene)));
        }

        /// <summary>The start of a value still to set (a hint of the installation files, ex. "[TOREPLACE-WITH-PathToPurfview]\...").</summary>
        internal const string PlaceholderPrefix = "[TOREPLACE";

        /// <summary>
        /// The first value of the configuration of the object that is still a hint to replace (see PlaceholderPrefix): its path (the names of
        /// the properties, as in the configuration files, '[n]' for an item of a list), or null. The same properties as the files (the contract
        /// of the serializer of the configuration), also in the shared objects used (ex. the transcriber tool of a step).
        /// </summary>
        private static string FindPlaceholder(object obj, string path, HashSet<object> seen, out string value)
        {
            value = null;
            if (obj == null)
                return null;
            if (obj is string text)
            {
                if (text.Contains(PlaceholderPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    value = text;
                    return path;
                }
                return null;
            }
            var type = obj.GetType();
            if (type.IsValueType || !seen.Add(obj))
                return null;
            string Join(string name) => path == null ? name : $"{path}/{name}";
            if (obj is System.Collections.IDictionary dictionary)
            {
                foreach (System.Collections.DictionaryEntry entry in dictionary)
                {
                    var found = FindPlaceholder(entry.Value, Join(Convert.ToString(entry.Key)), seen, out value);
                    if (found != null)
                        return found;
                }
                return null;
            }
            if (obj is System.Collections.IEnumerable list)
            {
                var index = 0;
                foreach (var item in list)
                {
                    var found = FindPlaceholder(item, Join($"[{index++}]"), seen, out value);
                    if (found != null)
                        return found;
                }
                return null;
            }
            // (only the classes of the application: not a Regex, an HttpClient...)
            if (type.Namespace == null || !type.Namespace.StartsWith(nameof(FunscriptToolbox)))
                return null;
            if (!(SubtitleGeneratorConfigLoader.rs_serializer.ContractResolver.ResolveContract(type) is Newtonsoft.Json.Serialization.JsonObjectContract contract))
                return null;
            foreach (var property in contract.Properties)
            {
                if (property.Ignored || !property.Readable)
                    continue;
                object propertyValue;
                try { propertyValue = property.ValueProvider.GetValue(obj); }
                catch (Exception) { continue; }
                var found = FindPlaceholder(propertyValue, Join(property.PropertyName), seen, out value);
                if (found != null)
                    return found;
            }
            return null;
        }

        protected abstract bool IsPrerequisitesMet(SubtitleGeneratorContext context, out string reason);
        protected abstract bool IsFinished(SubtitleGeneratorContext context);
        protected abstract void EnsureDataObjectExists(SubtitleGeneratorContext context);
        protected abstract void DoWork(SubtitleGeneratorContext context);
        protected virtual void AfterWork(SubtitleGeneratorContext context, bool wasAlreadyFinished) 
        { 
        }
        /// <summary>
        /// For a worker already finished: true when something it depends on changed since its last run (it must run again).
        /// (a worker with 'CanBeUpdated' also runs again, but only as a refresh: see Execute)
        /// </summary>
        protected virtual bool HasChangedSinceLastRun(SubtitleGeneratorContext context, out string reason)
        {
            reason = null;
            return false;
        }
        protected virtual IEnumerable<string> GetAdditionalStatusLines(SubtitleGeneratorContext context) 
        { 
            yield break; 
        }

        protected void DoExportMetatadaSrt(
            SubtitleGeneratorContext context,
            TimedItemWithMetadataCollection container,
            bool wasAlreadyFinished)
        {
            var extension = $".Worker.{container.Id}.srt";
            if (!wasAlreadyFinished || !context.WIP.TimelineMap.GetFullPaths(context.WIP.ParentPath)
                .Any(fullpath => File.Exists(Path.ChangeExtension(fullpath, extension))))
            {
                var virtualSubtitleFile = context.WIP.CreateVirtualSubtitleFile();
                virtualSubtitleFile.Subtitles.AddRange(CreateMetadataSubtitles(container));
                virtualSubtitleFile.Save(
                context.WIP.ParentPath,
                extension,
                context.SoftDelete);

                var fullfilePath = context.WIP.BaseFilePath + extension;
                if (context.WIP.TimelineMap.IsMultipart && (!wasAlreadyFinished || File.Exists(fullfilePath)))
                {
                    var newFullFile = new SubtitleFile();
                    newFullFile.Subtitles.AddRange(
                        virtualSubtitleFile.Subtitles.Select(item =>
                            new Subtitle(item.StartTime, item.EndTime, item.Text)));
                    newFullFile.SaveSrt(fullfilePath);
                }
            }
        }

        protected static IEnumerable<Subtitle> CreateMetadataSubtitles(TimedItemWithMetadataCollection container)
        {
            return container.GetItems().Select(item =>
                new Subtitle(
                    item.StartTime,
                    item.EndTime,
                    string.Join("\n", item.Metadata.Select(kvp => $"{{{kvp.Key}:{AddNewLineIfMultilines(kvp.Value)}}}"))));
        }

        protected static IEnumerable<TimedItemWithMetadata> ReadMetadataSubtitles(IEnumerable<Subtitle> subtitles)
        {
            const string MetadataExtractionRegex = @"{(?<name>[^}:]*)(\:(?<value>[^}]*))?}";
            foreach (var subtitle in subtitles)
            {
                var metadatas = new MetadataCollection();
                foreach (var match in Regex
                        .Matches(subtitle.Text, MetadataExtractionRegex)
                        .Cast<Match>())
                {
                    metadatas[match.Groups["name"].Value] = match.Groups["value"].Success ? match.Groups["value"].Value : string.Empty;
                }
                yield return new TimedItemWithMetadata(
                    subtitle.StartTime,
                    subtitle.EndTime,
                    metadata: metadatas);
            }
        }

        protected static string[] GetPrivateMetadataNamesArray(string privateMetadataNames)
        {
            return (privateMetadataNames == null)
                ? Array.Empty<string>()
                : privateMetadataNames.Split(',').Select(f => f.Trim()).ToArray();
        }

        protected static string AddNewLineIfMultilines(string value)
        {
            return value == null
                ? null
                : (value.Contains("\n")) 
                    ? "\n" + value
                    : value;
        }
    }
}