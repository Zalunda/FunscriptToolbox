using System;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// The step can't go on without something only the user can give: a value of the configuration still to set (ex. a path that is
    /// still "[TOREPLACE-...]", an AI engine still the placeholder), an API key that is not in the .private.config. Not an error: the step
    /// is blocked, and the scene is in 'needs you' in the web UI, with a button for it (see UserAction).
    /// </summary>
    public class NeedsUserException : Exception
    {
        /// <summary>A value of the configuration of the step to set (the path of its properties, ex. "TranscriberTool/ApplicationFullPath").</summary>
        public const string ConfigActionPrefix = "config:";

        /// <summary>A value of the whole configuration of the scene to set, ex. one of another step that has no box in the 'Flow' view:
        /// the path from its root, ex. "Workers/[12]/Selected".</summary>
        public const string ConfigAllActionPrefix = "configall:";

        /// <summary>An API key to enter (its name in the .private.config, ex. "APIKeyGemini"; several, separated by ',': at least one).</summary>
        public const string PrivateKeyActionPrefix = "privatekey:";

        /// <summary>
        /// Choices to make: "&lt;ids of the choices saved in the workflow&gt;|&lt;ids of the ones saved in the scene&gt;" (see Choice.SaveIn, ids
        /// separated by ','): the web UI asks the ones of the workflow first ('Configure workflow'), then the ones of the scene ('Describe
        /// scene'), in a popup (their choices, the one suggested), then restarts the scene.
        /// </summary>
        public const string ChoiceActionPrefix = "choice:";

        /// <summary>
        /// The configuration of the scene can't be read: "&lt;the file, relative to the main folder (empty: not known, ex. an error in the merged
        /// configuration)&gt;|&lt;its line (empty: not known)&gt;". The web UI opens the file in an editor ('Fix configuration').
        /// </summary>
        public const string ConfigFixActionPrefix = "configfix:";

        /// <summary>What the web UI offers (see ITaskNode.SetUserAction): ConfigActionPrefix / ConfigAllActionPrefix + path, PrivateKeyActionPrefix + names, or ChoiceActionPrefix + id.</summary>
        public string UserAction { get; }

        public NeedsUserException(string message, string userAction)
            : base(message)
        {
            this.UserAction = userAction;
        }
    }
}
