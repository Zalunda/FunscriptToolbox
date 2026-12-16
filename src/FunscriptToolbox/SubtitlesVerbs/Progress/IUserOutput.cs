using System;
using System.Collections.Generic;

namespace FunscriptToolbox.SubtitlesVerbs.Progress
{
    public class UserPrompt
    {
        public string Title { get; set; }
        public string Message { get; set; }
        /// <summary>When not null, the user can edit this text before answering.</summary>
        public string EditableText { get; set; }
        /// <summary>
        /// When not null (and no EditableText): a small text field under the message, with this label, empty, that the user can fill in
        /// before answering (ex. a text to add to a request). Its text comes back in UserAnswer.Text.
        /// </summary>
        public string TextFieldLabel { get; set; }
        public string[] Choices { get; set; }
    }

    public class UserAnswer
    {
        public string Choice { get; set; }
        public string Text { get; set; }
    }

    /// <summary>How a first-level node (a video/vseq) is shown in the UI.</summary>
    public class RootNodeInfo
    {
        /// <summary>The short name shown everywhere in the UI (null: the name of the node).</summary>
        public string ShortName { get; set; }

        /// <summary>The metadata extracted from the path (see SubtitleGeneratorGlobalSettings.SceneMetadata), shown in the tooltip.</summary>
        public IReadOnlyDictionary<string, string> Metadata { get; set; }

        /// <summary>A problem with the configuration of the short name / metadata (shown on the node), or null.</summary>
        public string ConfigError { get; set; }

        /// <summary>
        /// The configuration of the scene has no enabled worker: it's listed (state 'inactive'), but not started
        /// (its .wipsubtitles is not created). 'Retry' / 'Rescan' start it when its configuration has enabled workers.
        /// </summary>
        public bool IsInactive { get; set; }

        /// <summary>
        /// When its .wipsubtitles was last saved, before this run (null: none yet). A scene where nothing was done in this run is
        /// 'untouched' only when it's old (see the page, UntouchedAfterDays), otherwise 'finished'.
        /// </summary>
        public DateTime? WorkLastSavedUtc { get; set; }

        /// <summary>Global.UntouchedAfterDays of its configuration (null: its configuration can't be read, or the value is wrong: never 'untouched').</summary>
        public int? UntouchedAfterDays { get; set; }

        /// <summary>The folder of the scene (its video / .vseq): 'Open folder' in the page (never sent to the page).</summary>
        public string Folder { get; set; }

        /// <summary>
        /// The name of the workflow folder of the scene (a folder of the main folder with a .override.config, ex. 'Staging'), null: in
        /// none. 'Next step' of the page guides the scenes of a workflow until its first subtitles.
        /// </summary>
        public string Workflow { get; set; }

        /// <summary>
        /// The subtitles made for the user that exist (the files of the OutputSrt with IsResult, their names), set when the scene ends:
        /// 'Your subtitles' in the page. Empty: none (yet).
        /// </summary>
        public string[] Results { get; set; } = Array.Empty<string>();

        /// <summary>
        /// The stages of the work of the scene, in plain words (SubtitleWorker.Stage of its enabled steps, in the order of their first step):
        /// each with the names of its steps (their tasks in the page), to show them done / now / to come. Empty: none.
        /// </summary>
        public SceneStage[] Stages { get; set; } = Array.Empty<SceneStage>();

        /// <summary>
        /// The names shown for the steps (their DisplayName), by the name of their task ("Class 'id'"): the lines of a scene in the page
        /// (the task tree keeps the names of the tasks). A step without DisplayName: not in it.
        /// </summary>
        public Dictionary<string, string> StepDisplayNames { get; set; } = new Dictionary<string, string>();

        /// <summary>The priority of the scene on the shared resources (0 = the highest, see SubtitleGeneratorGlobalSharedSettings.ScenePriorities).</summary>
        public int PriorityLevel { get; set; }

        /// <summary>Why the scene has this priority (ex. "1st rule: Type ~ 'ManualHQWorkflow-G4'"), or null when there is no rule.</summary>
        public string PriorityText { get; set; }
    }

    /// <summary>A stage of the work of a scene (see RootNodeInfo.Stages).</summary>
    public class SceneStage
    {
        public string Name { get; set; }
        public string[] Steps { get; set; }
    }

    /// <summary>
    /// Everything the subtitle creation process shows to the user.
    /// Implementation: the web page (<see cref="WebUiOutput"/>).
    /// The "current task" comes from <see cref="TaskScope.Current"/>.
    /// </summary>
    public interface IUserOutput
    {
        /// <summary>Creates a first-level node (one per video/vseq).</summary>
        /// <param name="info">How the node is shown (short name, metadata), or null.</param>
        ITaskNode CreateRootNode(string kind, string name, RootNodeInfo info = null);

        void WriteInfo(string message, ConsoleColor? color, bool isProgress);
        void WriteVerbose(string message, ConsoleColor? color, bool isProgress, bool isVerboseEnabled);
        void WriteError(string message);

        /// <summary>Raw text, without line ending added (ex. tokens of an AI response as they are received).</summary>
        void WriteStream(string text);
        void WriteStreamLine(string text);

        /// <summary>True once each time the user asks to stop what is currently done (the Stop button of the task in the UI).</summary>
        bool PollStopRequest();

        /// <summary>Blocks until the user answers (a prompt in the web page).</summary>
        UserAnswer Ask(UserPrompt prompt);

        /// <summary>
        /// Why the scenes must pause at their next safe point (between two steps: what was received is saved), or null.
        /// Web UI: 'Close' while scenes are running (until it closes, or until the user cancels the close), or 'Pause all' (server).
        /// </summary>
        string PauseAtSafePointReason { get; }

        /// <summary>
        /// The same, for a scene (sceneNodeId: the node of the scene): also when this scene is paused by the user ('Pause scene').
        /// beforePaidRequest: the safe point is just before a paid AI request is sent: also when "Spending $ allowed" is unchecked.
        /// </summary>
        string GetPauseAtSafePointReason(int? sceneNodeId, bool beforePaidRequest = false);

        /// <summary>
        /// Why the work of a scene that costs nothing (ffmpeg, Whisper, the preparation of a request) must pause where it is, right away
        /// ('Pause scene', 'Pause all'), or null. Never for 'Close': it goes on to its next safe point (a suspended program would stay frozen).
        /// </summary>
        string GetFreeWorkPauseReason(int? sceneNodeId);

        /// <summary>The scene (sceneNodeId: the node of the scene) is paused by the user ('Pause scene').</summary>
        bool IsScenePaused(int sceneNodeId);

        /// <summary>The scene was removed from the list (not on disk anymore at its place, see 'Rescan'): it never continues.</summary>
        bool IsSceneRemoved(int sceneNodeId);

        /// <summary>The scene must end at its next safe point, to be started again ('Redo this step' while it runs or is on hold).</summary>
        bool IsSceneRestartRequested(int sceneNodeId);

        /// <summary>
        /// 'Pause scene' / 'Resume scene' (ex. a scene loaded on hold: paused again). reason: why it's on hold, shown in the page (ex. "Stopped by you",
        /// "Paused before ... (PauseOnFirstExecution)"); null: the reason it already has (none: shown as 'on hold' only). False: unknown scene.
        /// </summary>
        bool SetScenePaused(int sceneNodeId, bool isPaused, string reason = null);

        /// <summary>Why the scene is on hold (see SetScenePaused), or null (not on hold, or no reason known).</summary>
        string GetSceneHoldReason(int sceneNodeId);

        /// <summary>
        /// '↻ Reload' of a scene (rootNodeId: the node of the scene), also asked by a step (ex. a request refused by the AI, after the user
        /// changed its context): it ends at its next safe point, then starts again with its files read again. False: unknown scene, or closing.
        /// </summary>
        bool RequestReload(int rootNodeId);

        /// <summary>Counts a scene paused at a safe point while closing (dispose when it continues). Null when not supported.</summary>
        IDisposable EnterPauseForClose();
    }
}
