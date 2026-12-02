using FunscriptToolbox.SubtitlesVerbs.Infra;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Processors
{
    /// <summary>
    /// A choice between several ways of doing something: the steps of the choice made run, the steps only in the other choices don't, and
    /// the settings of the choice made are applied to the steps (see SubtitleGeneratorConfigLoader.ApplyChoices, when the files are merged).
    /// With an OutputId, the next steps use that name: it stands for the track of the Step of the choice made (resolved each time, see
    /// <see cref="Resolve"/>). It's not a task: it's not run, it's not in the task tree; a diamond in the 'Flow' view.
    /// </summary>
    [ConfigDoc("A choice between several ways of doing something (Choices): the steps of the choice made (Selected) run, a step that is only in the other choices " +
        "doesn't (whatever its 'Enabled'), and the Settings of the choice made are applied to the steps. To do it another way, only Selected changes " +
        "(ex. in an override: { \"Id\": \"audio-transcription-choice\", \"Selected\": \"google\" }). With an OutputId, the next steps use that name for " +
        "the track of the choice made; without, it only chooses (ex. several presets of the same step, the next steps keep the id of the step).")]
    public class Choice : SubtitleWorker
    {
        // (the question asked: SubtitleWorker.DisplayName)

        [ConfigDoc("The name the next steps use (ex. \"audio-transcription\"): it stands for the track of the Step of the choice made. Not the id of a step, " +
            "nor of another choice. null: no name, the choice only decides what runs and with which settings.")]
        [JsonProperty(Order = 10)]
        public string OutputId { get; set; }

        [ConfigDoc("Where the choice made is saved when it's asked: \"Workflow\" (the .override.user.config of the folder of the workflow: the same for all its " +
            "scenes) or \"Scene\" (the one of the folder of the scene: this scene only). The user can pick another one.")]
        [JsonProperty(Order = 14)]
        public ChoiceSaveIn SaveIn { get; set; } = ChoiceSaveIn.Workflow;

        [ConfigDoc("The Id of the choice made (one of Choices). Still \"[TOREPLACE-...]\", or not one of Choices: nothing chosen, the steps keep their own " +
            "'Enabled' and the steps that use OutputId, or the track of one of its steps, ask you to choose ('needs you').")]
        [JsonProperty(Order = 11, Required = Required.Always)]
        public string Selected { get; set; }

        [ConfigDoc("The Id of the choice suggested to the user (marked '★ suggested' when the choice is asked, and in the 'Config' tab). Only a suggestion: " +
            "nothing runs until Selected is set. null: none.")]
        [JsonProperty(Order = 12)]
        public string Suggested { get; set; }

        [ConfigDoc("The ways it can be done. An override changes one of them by repeating its Id (ex. { \"Id\": \"google\", \"Settings\": { ... } }), like a step in 'Workers'.")]
        [JsonProperty(Order = 13)]
        public ChoiceOption[] Choices { get; set; }

        /// <summary>The name shown for the choice: DisplayName, otherwise OutputId, otherwise its Id.</summary>
        internal string ShownName =>!string.IsNullOrWhiteSpace(this.DisplayName) ? this.DisplayName : this.OutputId ?? this.Id;

        /// <summary>
        /// The steps whose work depends on the choice made (set when the configuration is read, see SubtitleGeneratorConfigLoader.ApplyChoices):
        /// the steps of its choices, the steps of their Settings, and the steps that use a shared object of their Settings. Nothing chosen: they
        /// ask the user before they start.
        /// </summary>
        [JsonIgnore]
        internal HashSet<string> TouchedSteps { get; set; } = new HashSet<string>(StringComparer.Ordinal);

        internal override bool IsTask => false;

        protected override string GetDefaultVerb() => "Choosing";

        // (nothing is produced: the steps that use OutputId are linked to the diamond, see SceneFlowGraph)
        protected override void DescribeDataFlow(WorkerDataFlow flow)
        {
        }

        protected override bool IsPrerequisitesMet(SubtitleGeneratorContext context, out string reason)
        {
            reason = null;
            return true;
        }

        protected override bool IsFinished(SubtitleGeneratorContext context) => true;
        protected override void EnsureDataObjectExists(SubtitleGeneratorContext context) { }
        protected override void DoWork(SubtitleGeneratorContext context) { }

        internal bool HasPlaceholder => IsPlaceholder(this.Selected);

        /// <summary>Nothing chosen: Selected is still a hint to replace, or not one of the choices (ex. a choice removed since): asked to the user.</summary>
        internal bool NeedsChoice => this.ChosenOption == null;

        internal static bool IsPlaceholder(string value) => value?.Contains(PlaceholderPrefix, StringComparison.OrdinalIgnoreCase) == true;

        /// <summary>The choice made, or null (nothing chosen yet, or not one of the choices).</summary>
        internal ChoiceOption ChosenOption => this.HasPlaceholder
            ? null
            : this.Choices?.FirstOrDefault(c => string.Equals(c?.Id, this.Selected, StringComparison.OrdinalIgnoreCase));

        /// <summary>The steps of all the choices (each once, in their order): their Step, then AlsoRuns.</summary>
        internal string[] AllSteps => (this.Choices ?? Array.Empty<ChoiceOption>())
            .Where(c => c != null)
            .SelectMany(c => c.GetSteps())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        /// <summary>The name shown for a choice: its DisplayName, otherwise its Id.</summary>
        internal static string Label(ChoiceOption option) => string.IsNullOrWhiteSpace(option?.DisplayName) ? option?.Id : option.DisplayName;

        /// <summary>The enabled choices of a configuration.</summary>
        internal static Choice[] GetChoices(SubtitleGeneratorConfig config)
            => (config?.Workers ?? Array.Empty<SubtitleWorker>()).OfType<Choice>().Where(c => c.Enabled).ToArray();

        /// <summary>The enabled choice whose OutputId is this id, or null.</summary>
        internal static Choice FindByOutputId(SubtitleGeneratorConfig config, string id)
            => id == null ? null : GetChoices(config).FirstOrDefault(c => c.OutputId != null && string.Equals(c.OutputId, id, StringComparison.Ordinal));

        /// <summary>The enabled choice that decides if this step runs (it's in one of its choices), or null.</summary>
        internal static Choice FindChoiceOf(SubtitleGeneratorConfig config, string workerId)
            => GetChoices(config).FirstOrDefault(c => c.AllSteps.Contains(workerId, StringComparer.Ordinal));

        /// <summary>The enabled choices with nothing chosen that this step depends on (see TouchedSteps).</summary>
        internal static Choice[] FindNotChosenTouching(SubtitleGeneratorConfig config, string workerId)
            => GetChoices(config).Where(c => c.NeedsChoice && c.TouchedSteps.Contains(workerId)).ToArray();

        /// <summary>
        /// The first choice met from these ids (following an OutputId to the Step of the choice made, which can be the OutputId of another
        /// choice) with nothing chosen (see NeedsChoice), or null. Also the id of a step that a choice with nothing chosen runs or not (ex.
        /// 'video-processing' of 'video-processing-choice', read by the preparer): until it's chosen, what that step gives isn't known.
        /// </summary>
        internal static Choice FindNotChosen(SubtitleGeneratorConfig config, IEnumerable<string> ids)
        {
            foreach (var id in ids)
            {
                if (FindChoiceOf(config, id) is Choice stepChoice && stepChoice.NeedsChoice)
                    return stepChoice;

                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (var choice = FindByOutputId(config, id); choice != null && seen.Add(choice.Id); choice = FindByOutputId(config, choice.ChosenOption?.Step))
                {
                    if (choice.NeedsChoice)
                        return choice;
                }
            }
            return null;
        }

        /// <summary>
        /// The id of the track that an id really is: an OutputId gives the Step of the choice made (following the OutputId of other choices),
        /// otherwise the id itself. Nothing chosen: Selected as it is (no track has that id).
        /// </summary>
        /// <exception cref="InvalidOperationException">The choices loop (ex. 'a' => 'b' => 'a').</exception>
        internal static string Resolve(SubtitleGeneratorConfig config, string id)
        {
            var seen = new List<string>();
            var current = id;
            while (true)
            {
                var choice = FindByOutputId(config, current);
                if (choice == null)
                    return current;
                if (seen.Contains(current))
                    throw new InvalidOperationException($"The choices (OutputId => Step) make a loop: {string.Join(" => ", seen)} => {current}.");
                seen.Add(current);
                current = choice.ChosenOption?.Step ?? choice.Selected;
            }
        }
    }

    /// <summary>Where the choice made is saved when it's asked (see Choice.SaveIn).</summary>
    public enum ChoiceSaveIn
    {
        Workflow,
        Scene
    }

    /// <summary>A way of doing it, in a <see cref="Choice"/>.</summary>
    [ConfigDoc("A way of doing it: the steps that run (Step, AlsoRuns) and the values they use (Settings).")]
    public class ChoiceOption
    {
        [ConfigDoc("Its name for the files (Selected, and an override that changes it). Doesn't change: DisplayName is the one shown.")]
        [JsonProperty(Order = 1, Required = Required.Always)]
        public string Id { get; set; }

        [ConfigDoc("What the user sees (the 'Flow' view, the 'Config' tab, the logs). null: its Id.")]
        [JsonProperty(Order = 2)]
        public string DisplayName { get; set; }

        [ConfigDoc("What helps to choose it (ex. its cost, its quality), shown in small under its DisplayName. null: nothing.")]
        [JsonProperty(Order = 3)]
        public string Details { get; set; }

        [ConfigDoc("Chosen without asking when a folder of the path of the scene, or the name of its video, has one of these between brackets (ex. " +
            "\"2D\": a folder 'Some scene [2D]'). It wins over Selected. Tags of two choices found: not used (a warning), Selected is.")]
        [JsonProperty(Order = 4)]
        public string[] NameTags { get; set; }

        [ConfigDoc("The step that runs and gives the track (the next steps get it through the OutputId of the choice). Can also be the OutputId of another " +
            "choice (that choice decides what runs). null: none, only Settings (a choice without OutputId).")]
        [JsonProperty(Order = 5)]
        public string Step { get; set; }

        [ConfigDoc("Other steps that run with it (ex. a step that Step needs). null: none.")]
        [JsonProperty(Order = 6)]
        public string[] AlsoRuns { get; set; }

        [ConfigDoc("The values changed when this choice is made, by the id of a step or the $id of a shared object (ex. { \"transcription-from-google-ai-transcribe\": " +
            "{ \"MainPassCount\": 1 } }, or a prompt: { \"<its $id>\": { \"Transforms\": { \"<name>\": { \"Append\": \"...\" } } } }). Merged like an override file " +
            "read after all the others (shown as '◇ <choice>' in the 'Config' tab of the step). null: none.")]
        [JsonProperty(Order = 7)]
        public Dictionary<string, JObject> Settings { get; set; }

        /// <summary>Step, then AlsoRuns (each once).</summary>
        internal IEnumerable<string> GetSteps()
            => new[] { this.Step }.Concat(this.AlsoRuns ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal);
    }
}
