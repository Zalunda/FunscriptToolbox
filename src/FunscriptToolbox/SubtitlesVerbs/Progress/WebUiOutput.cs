using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace FunscriptToolbox.SubtitlesVerbs.Progress
{
    /// <summary>
    /// Keeps the tree of tasks in memory so a web page can display it (see <see cref="WebUiServer"/>).
    /// Everything is thread-safe: sequences are processed in parallel, each on its own thread.
    /// </summary>
    public class WebUiOutput : IUserOutput
    {
        private const int MaxLogLinesPerNode = 5000;

        internal readonly object Gate = new object();
        private readonly List<UiNode> m_roots = new List<UiNode>();
        private readonly Dictionary<int, UiNode> m_nodesById = new Dictionary<int, UiNode>();
        private readonly List<PendingPrompt> m_prompts = new List<PendingPrompt>();
        private readonly UiNode m_general;
        private int m_nextId = 0;
        private int m_nextPromptId = 0;
        private long m_version = 0;

        public SharedLocks Locks { get; }
        public bool IsFinished { get; private set; }

        public WebUiOutput(SharedLocks locks)
        {
            this.Locks = locks;
            m_general = new UiNode(this, null, "General", "General");
            m_general.StartInternal(setAsCurrent: false);
        }


        internal long Version => Interlocked.Read(ref m_version);
        internal long Touch() => Interlocked.Increment(ref m_version);

        /// <summary>True when all the scenes are done (false again when a 'Rescan' starts something).</summary>
        public void SetFinished(bool isFinished)
        {
            lock (this.Gate)
            {
                this.IsFinished = isFinished;
                Touch();
            }
        }

        // ---- A value of the .private.config entered in the page (ex. an API key asked by a scene, 'needs you') ----

        /// <summary>Writes a value in the .private.config, for the scenes running too (set by the command that owns it). Null: not possible.</summary>
        public Action<string, string> SetPrivateValue { get; set; }

        // ---- 'Getting started' (see SetupAssistant): null when not possible ----

        /// <summary>The workflows, the API keys they use (present or not), Whisper.</summary>
        public Func<object> GetSetupInfo { get; set; }

        /// <summary>Where a scene can be moved ('Move to'): the workflow folders (also the ones that run nothing, ex. to put scenes aside).</summary>
        public Func<string[]> GetMoveTargets { get; set; }

        /// <summary>Tests an API key (name, value; value null: the saved one) with a free request of its provider.</summary>
        public Func<string, string, object> TestKey { get; set; }

        /// <summary>Uses this Whisper (the path of its .exe) for all the workflows.</summary>
        public Func<string, object> UseWhisperPath { get; set; }

        /// <summary>Checks the Whisper configured: its .exe found, and it starts.</summary>
        public Func<object> CheckWhisper { get; set; }

        /// <summary>Downloads Whisper (the program, its model) in the background; its progress: in GetSetupInfo.</summary>
        public Func<object> DownloadWhisper { get; set; }

        // ---- A new version of FunscriptToolbox (see AppUpdater): null when not possible (ex. in Docker) ----

        /// <summary>The version of this application, the new one (if any), the download, for the page.</summary>
        public Func<object> GetUpdateInfo { get; set; }

        /// <summary>'⬆ &lt;version&gt;': downloaded, then installed once nothing runs (see RequestCloseForUpdate). Null: OK; otherwise, why not.</summary>
        public Func<string> RequestUpdate { get; set; }

        /// <summary>The update is not installed anymore ('Don't update').</summary>
        public Action CancelUpdate { get; set; }

        /// <summary>The closing mode is for an update: once nothing runs, the new version is installed and started (see AppUpdater).</summary>
        public bool IsClosingForUpdate { get; private set; }

        /// <summary>The update is downloaded and asked: the closing mode (each scene pauses at its next safe point), then installed.</summary>
        internal void RequestCloseForUpdate()
        {
            lock (this.Gate)
            {
                if (IsClosing)
                    return; // (already closing, ex. 'Close' of the user: no update)
                IsClosing = true;
                IsClosingForUpdate = true;
                Touch();
            }
            ResumeLocksPausedByUser();
            r_requestReceived.Set();
        }

        /// <summary>'Don't update': the update is not installed (also leaves the closing mode it started).</summary>
        internal void CancelUpdateRequest()
        {
            var isClosingForUpdate = false;
            lock (this.Gate)
            {
                isClosingForUpdate = IsClosingForUpdate;
            }
            if (isClosingForUpdate)
                CancelClose();
            else
                CancelUpdate?.Invoke();
        }

        /// <summary>'Fix configuration' of a scene whose configuration can't be read: its configuration files (see ConfigFileFixer).</summary>
        internal Infra.ConfigFileFixer ConfigFiles { get; set; }

        /// <summary>The folder of a scene (its node in the page), from the scene, never from the page; null: unknown scene.</summary>
        internal string GetSceneFolder(int rootNodeId)
        {
            lock (this.Gate)
            {
                return m_nodesById.TryGetValue(rootNodeId, out var node) && node.Parent == null ? node.Info?.Folder : null;
            }
        }

        // ---- The folders created in a workflow folder, without a scene yet ('Next step' of the page: '↻ Rescan' once its files are copied) ----

        private string[] m_newFolders = Array.Empty<string>();

        public void SetNewFolders(string[] folders)
        {
            lock (this.Gate)
            {
                if (folders.SequenceEqual(m_newFolders))
                    return;
                m_newFolders = folders;
                Touch();
            }
        }

        // ---- 'Rescan' (asked from the page, done by the main thread) ----

        private readonly ManualResetEventSlim r_requestReceived = new ManualResetEventSlim(false);
        private int m_rescanRequested;

        internal void RequestRescan()
        {
            if (IsClosing)
                return; // (closing: nothing new is started)
            Interlocked.Exchange(ref m_rescanRequested, 1);
            // (shown right away in the page: the scan of the disk can take a few seconds)
            SetRescanState(isRescanning: true, result: null);
            r_requestReceived.Set();
        }

        // ---- What went wrong / what's next, by scene (for the 2 buttons of the page) ----

        private object[] m_sceneReports = Array.Empty<object>();

        /// <summary>The errors and the 'to do' of each scene (only the scenes that have some), for the 'What went wrong' / 'What's next' views.</summary>
        public void SetSceneReports(IEnumerable<(ITaskNode Node, string[] Errors, string[] Todos)> reports)
        {
            var list = reports
                .Where(r => r.Errors.Length > 0 || r.Todos.Length > 0)
                .Select(r => (object)new { sceneId = (r.Node as UiNode)?.Id, errors = r.Errors, todos = r.Todos })
                .ToArray();
            var changed = JsonConvertForCompare(list) != JsonConvertForCompare(m_sceneReports);
            lock (this.Gate)
            {
                m_sceneReports = list;
                if (changed) Touch();
            }
        }

        private static string JsonConvertForCompare(object value) => Newtonsoft.Json.JsonConvert.SerializeObject(value);

        /// <summary>True from the click on 'Rescan' until the scenes on disk are listed again (and the new / blocked ones started).</summary>
        public bool IsRescanning { get; private set; }

        /// <summary>What the last 'Rescan' did (ex. "2 new scene(s) started, 1 blocked scene(s) checked again"), shown for a moment in the page.</summary>
        public string LastRescanResult { get; private set; }
        private long m_lastRescanResultMs;

        public void SetRescanState(bool isRescanning, string result)
        {
            lock (this.Gate)
            {
                IsRescanning = isRescanning;
                if (result != null)
                {
                    LastRescanResult = result;
                    m_lastRescanResultMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                Touch();
            }
        }

        /// <summary>Wakes up the main thread waiting in <see cref="WaitForRequest"/> (ex. 'Close' was clicked).</summary>
        internal void RequestWakeUp() => r_requestReceived.Set();

        // ---- 'Close' ----

        /// <summary>
        /// 'Closing' mode: the application closes when the running scenes are finished, and nothing new is started
        /// meanwhile ('Rescan' and 'Retry' are refused). The user can leave this mode ('Don't close').
        /// </summary>
        public bool IsClosing { get; private set; }

        /// <summary>The user confirmed to close right away, even if some scenes are still running.</summary>
        public bool IsForceClose { get; private set; }

        /// <summary>
        /// --runasserver: the page has no 'Close' button (its close requests are refused), only 'Pause all' / 'Resume all' (also there without it).
        /// </summary>
        public bool IsServer { get; set; }

        /// <summary>False as a server: the page can't close the application.</summary>
        public bool AllowCloseFromPage => !IsServer;

        /// <summary>'Pause all': the scenes pause at their next safe point, until 'Resume all'. The application stays open.</summary>
        public bool IsPausedAll { get; private set; }

        internal void SetPausedAll(bool isPaused)
        {
            lock (this.Gate)
            {
                IsPausedAll = isPaused;
                Touch();
            }
        }

        /// <summary>
        /// A click on a lock in the top bar (shortName, ex. 'VID'): paused (nobody gets it until it's resumed, see ResourceLock.IsPausedByUser)
        /// or resumed. Not 'USER' (the prompts would wait forever). False: unknown lock, or 'USER'.
        /// </summary>
        internal bool SetLockPausedByUser(string shortName, bool isPaused)
        {
            var resourceLock = this.Locks?.All.FirstOrDefault(l => string.Equals(l.ShortName, shortName, StringComparison.OrdinalIgnoreCase));
            if (resourceLock == null || resourceLock == this.Locks.UserInteraction)
                return false;
            resourceLock.SetPausedByUser(isPaused);
            lock (this.Gate)
            {
                Touch();
            }
            return true;
        }

        /// <summary>'Close' (or an update): the locks paused by the user are resumed, otherwise a scene waiting for one would never reach its safe point.</summary>
        private void ResumeLocksPausedByUser()
        {
            foreach (var resourceLock in this.Locks?.All ?? Enumerable.Empty<ResourceLock>())
                resourceLock.SetPausedByUser(false);
        }

        public string PauseAtSafePointReason =>
            IsClosing ? "paused: the application closes when the running steps are finished"
            : IsPausedAll ? "paused: 'Pause all' (click on 'Resume all' to continue)"
            : null;

        /// <summary>The scenes paused by the user ('Pause scene'), by their name: still paused when they are started again (Rescan, Retry).</summary>
        private readonly HashSet<string> r_pausedScenes = new HashSet<string>();
        /// <summary>Why each scene of r_pausedScenes is on hold (by its name; none: no reason known, ex. a .wipsubtitles saved by an older version).</summary>
        private readonly Dictionary<string, string> r_holdReasons = new Dictionary<string, string>();

        /// <summary>The reason of a hold asked from the page ('Pause scene', 'Pause after this request', '⏸ Pause' of a free work).</summary>
        public const string PausedByUserReason = "Paused by you";
        /// <summary>The reason of a hold when the user stops the main work of a scene: it stays stopped (also after a Rescan or a restart).</summary>
        public const string StoppedByUserReason = "Stopped by you";

        /// <summary>
        /// 'Pause scene' / 'Resume scene' (rootNodeId: the node of the scene). False: unknown scene. reason: see IUserOutput.SetScenePaused.
        /// The change is also queued for the main thread, which saves it in the .wipsubtitles of the scene (see <see cref="ConsumeScenePauseChange"/>).
        /// </summary>
        public bool SetScenePaused(int rootNodeId, bool isPaused, string reason = null)
        {
            lock (this.Gate)
            {
                if (!m_nodesById.TryGetValue(rootNodeId, out var node) || node.Parent != null)
                    return false;
                if (isPaused)
                {
                    r_pausedScenes.Add(node.Name);
                    if (reason != null)
                        r_holdReasons[node.Name] = reason;
                    r_holdReasons.TryGetValue(node.Name, out reason);
                }
                else
                {
                    r_pausedScenes.Remove(node.Name);
                    r_holdReasons.Remove(node.Name);
                    reason = null;
                }
                Touch();
            }
            r_scenePauseChanges.Enqueue((rootNodeId, isPaused, reason));
            r_requestReceived.Set();
            return true;
        }

        public string GetSceneHoldReason(int rootNodeId)
        {
            lock (this.Gate)
            {
                return m_nodesById.TryGetValue(rootNodeId, out var node) && r_pausedScenes.Contains(node.Name)
                    && r_holdReasons.TryGetValue(node.Name, out var reason) ? reason : null;
            }
        }

        public bool IsSceneRemoved(int sceneNodeId)
        {
            lock (this.Gate)
            {
                return r_removedSceneIds.Contains(sceneNodeId);
            }
        }

        /// <summary>The scenes asked to end at their next safe point, to be started again (see IsSceneRestartRequested).</summary>
        private readonly HashSet<int> r_restartSceneIds = new HashSet<int>();

        public bool IsSceneRestartRequested(int sceneNodeId)
        {
            lock (this.Gate)
            {
                return r_restartSceneIds.Contains(sceneNodeId);
            }
        }

        internal void SetSceneRestartRequested(int sceneNodeId, bool requested)
        {
            lock (this.Gate)
            {
                if (requested) r_restartSceneIds.Add(sceneNodeId); else r_restartSceneIds.Remove(sceneNodeId);
                Touch();
            }
        }

        /// <summary>The scene (rootNodeId: the node of the scene) is paused by the user ('Pause scene').</summary>
        public bool IsScenePaused(int rootNodeId)
        {
            lock (this.Gate)
            {
                return m_nodesById.TryGetValue(rootNodeId, out var node) && r_pausedScenes.Contains(node.Name);
            }
        }

        private readonly System.Collections.Concurrent.ConcurrentQueue<(int RootNodeId, bool IsPaused, string Reason)> r_scenePauseChanges
            = new System.Collections.Concurrent.ConcurrentQueue<(int, bool, string)>();

        /// <summary>The next 'Pause scene' / 'Resume scene' to save in the .wipsubtitles of the scene (done by the main thread), or null.</summary>
        public (int RootNodeId, bool IsPaused, string Reason)? ConsumeScenePauseChange()
            => r_scenePauseChanges.TryDequeue(out var change) ? change : ((int, bool, string)?)null;

        public string GetFreeWorkPauseReason(int? sceneNodeId)
        {
            lock (this.Gate)
            {
                if (IsClosing)
                    return null;
                if (IsPausedAll)
                    return "paused: 'Pause all' ('Resume all' to continue)";
                return sceneNodeId is int id && m_nodesById.TryGetValue(id, out var node) && r_pausedScenes.Contains(node.Name)
                    ? "paused: 'Pause scene' ('Resume scene' to continue)"
                    : null;
            }
        }

        public string GetPauseAtSafePointReason(int? sceneNodeId, bool beforePaidRequest = false)
        {
            var reason = PauseAtSafePointReason;
            if (reason != null)
                return reason;
            lock (this.Gate)
            {
                if (sceneNodeId != null)
                {
                    if (r_removedSceneIds.Contains(sceneNodeId.Value))
                        return "removed from the list: not on disk anymore at this place (moved or deleted)";
                    if (m_nodesById.TryGetValue(sceneNodeId.Value, out var node) && r_pausedScenes.Contains(node.Name))
                        return $"on hold ({(r_holdReasons.TryGetValue(node.Name, out var holdReason) ? holdReason : "'Pause scene'")}): 'Resume scene' continues";
                }
                return beforePaidRequest && IsSpendingPaused ? SpendingPausedReason : null;
            }
        }

        /// <summary>The reason of a scene waiting before a paid AI request ("Spending $ allowed" unchecked): the page knows it by its start ('$').</summary>
        public const string SpendingPausedReason = "$: paid AI request, waiting until you check \"Spending $ allowed\" (top bar)";

        /// <summary>
        /// "Spending $ allowed" unchecked (top bar): the paid AI requests are not sent, the scenes wait just before them (the free work goes on:
        /// the audio, Whisper, the screenshots, the preparation of the requests, a local AI); the ones already sent finish. Unchecked by default
        /// (also for a new user), saved in SpendingStateFile (a restart or an update never starts to spend by surprise).
        /// </summary>
        public bool IsSpendingPaused { get; private set; } = true;

        /// <summary>The file where "Spending $ allowed" is saved (next to the main configuration). Missing: unchecked.</summary>
        public string SpendingStateFile { get; set; }

        /// <summary>Reads "Spending $ allowed" from SpendingStateFile (missing: unchecked; unreadable: unchecked, and the error is shown).</summary>
        internal void LoadSpendingState()
        {
            if (SpendingStateFile == null || !File.Exists(SpendingStateFile))
                return;
            try
            {
                var json = JObject.Parse(File.ReadAllText(SpendingStateFile));
                IsSpendingPaused = json.Value<bool?>("SpendingAllowed") != true;
            }
            catch (Exception ex)
            {
                IsSpendingPaused = true;
                WriteError($"Can't read '{SpendingStateFile}' (\"Spending $ allowed\" stays unchecked): {ex.Message}");
            }
        }

        /// <summary>"Spending $ allowed" checked / unchecked in the page, saved right away.</summary>
        internal void SetSpendingPaused(bool isPaused)
        {
            lock (this.Gate)
            {
                if (IsSpendingPaused == isPaused)
                    return;
                IsSpendingPaused = isPaused;
                Touch();
                if (SpendingStateFile != null)
                {
                    try
                    {
                        File.WriteAllText(SpendingStateFile, new JObject { ["SpendingAllowed"] = !isPaused }.ToString() + Environment.NewLine);
                    }
                    catch (Exception ex)
                    {
                        WriteError($"Can't save \"Spending $ allowed\" in '{SpendingStateFile}': {ex.Message}");
                    }
                }
            }
        }

        internal void RequestClose(bool force)
        {
            var wasClosingForUpdate = false;
            lock (this.Gate)
            {
                IsClosing = true;
                IsForceClose |= force;
                // ('Close' of the user while it waits to install an update: it only closes)
                wasClosingForUpdate = IsClosingForUpdate;
                IsClosingForUpdate = false;
                Touch();
            }
            ResumeLocksPausedByUser();
            if (wasClosingForUpdate)
                CancelUpdate?.Invoke();
            r_requestReceived.Set();
        }

        private int m_nbPausedForClose;

        /// <summary>How many scenes are paused at a safe point, waiting for the application to close.</summary>
        public int NbPausedForClose => Volatile.Read(ref m_nbPausedForClose);

        public IDisposable EnterPauseForClose()
        {
            Interlocked.Increment(ref m_nbPausedForClose);
            Touch();
            r_requestReceived.Set(); // (the main thread checks if all the scenes are paused)
            return new PauseReleaser(this);
        }

        private sealed class PauseReleaser : IDisposable
        {
            private WebUiOutput m_owner;
            public PauseReleaser(WebUiOutput owner) { m_owner = owner; }
            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref m_owner, null);
                if (owner != null)
                {
                    Interlocked.Decrement(ref owner.m_nbPausedForClose);
                    owner.Touch();
                }
            }
        }

        /// <summary>Leaves the 'closing' mode (not possible after a force close).</summary>
        internal void CancelClose()
        {
            var wasClosingForUpdate = false;
            lock (this.Gate)
            {
                if (!IsForceClose)
                {
                    IsClosing = false;
                    // ('Don't update': the update is not installed)
                    wasClosingForUpdate = IsClosingForUpdate;
                    IsClosingForUpdate = false;
                }
                Touch();
            }
            if (wasClosingForUpdate)
                CancelUpdate?.Invoke();
        }

        /// <summary>True once for each 'Rescan' asked by the user.</summary>
        public bool ConsumeRescanRequest() => Interlocked.Exchange(ref m_rescanRequested, 0) == 1;

        // ---- 'Retry' of one scene (asked from the page, done by the main thread) ----

        private readonly System.Collections.Concurrent.ConcurrentQueue<int> r_retryRequests = new System.Collections.Concurrent.ConcurrentQueue<int>();

        internal bool RequestRetry(int rootNodeId)
        {
            lock (this.Gate)
            {
                if (IsClosing)
                    return false; // (closing: nothing new is started)
                if (!m_nodesById.TryGetValue(rootNodeId, out var node) || node.Parent != null || !m_roots.Contains(node))
                    return false;
            }
            r_retryRequests.Enqueue(rootNodeId);
            r_requestReceived.Set();
            return true;
        }

        /// <summary>The id of the first-level node (scene) that the user asked to start again, or null.</summary>
        public int? ConsumeRetryRequest() => r_retryRequests.TryDequeue(out var id) ? id : (int?)null;

        // ---- 'Reload' of one scene (its configuration changed): started again whatever its state (a scene that runs / is on hold first
        // ends at its next safe point) ----

        private readonly System.Collections.Concurrent.ConcurrentQueue<int> r_reloadRequests = new System.Collections.Concurrent.ConcurrentQueue<int>();

        /// <summary>
        /// Opens the folder of a scene in the file explorer (its first result selected, see RootNodeInfo.Results). The folder comes from the
        /// scene, never from the page. False: unknown scene, or server mode (the folder would open on the computer of the application,
        /// not the one of the page: the page doesn't show the button).
        /// </summary>
        internal bool OpenSceneFolder(int rootNodeId)
        {
            if (this.IsServer)
                return false;
            string folder, selected;
            lock (this.Gate)
            {
                if (!m_nodesById.TryGetValue(rootNodeId, out var node) || node.Parent != null || node.Info?.Folder == null)
                    return false;
                folder = node.Info.Folder;
                selected = node.Info.Results?.Select(r => System.IO.Path.Combine(folder, r)).FirstOrDefault(System.IO.File.Exists);
            }
            if (!System.IO.Directory.Exists(folder))
                return false;
            // (Windows: its window brought to the front, otherwise it opens behind the browser, see ExplorerWindow)
            if (OperatingSystem.IsWindows())
                ExplorerWindow.Open(folder, selected);
            else
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
            return true;
        }

        public bool RequestReload(int rootNodeId)
        {
            lock (this.Gate)
            {
                if (IsClosing)
                    return false;
                if (!m_nodesById.TryGetValue(rootNodeId, out var node) || node.Parent != null || !m_roots.Contains(node))
                    return false;
            }
            r_reloadRequests.Enqueue(rootNodeId);
            r_requestReceived.Set();
            return true;
        }

        /// <summary>The id of the first-level node (scene) that the user asked to reload, or null.</summary>
        public int? ConsumeReloadRequest() => r_reloadRequests.TryDequeue(out var id) ? id : (int?)null;

        // ---- 'Move to' (a scene to another workflow folder): its folder renamed, then the scene started at its new place (a scene that
        // runs / is on hold first ends at its next safe point). Checked and done by the main loop. ----

        private readonly System.Collections.Concurrent.ConcurrentQueue<(int SceneId, string Workflow)> r_moveRequests = new System.Collections.Concurrent.ConcurrentQueue<(int, string)>();

        internal bool RequestMove(int rootNodeId, string workflow)
        {
            if (string.IsNullOrWhiteSpace(workflow))
                return false;
            lock (this.Gate)
            {
                if (IsClosing)
                    return false;
                if (!m_nodesById.TryGetValue(rootNodeId, out var node) || node.Parent != null || !m_roots.Contains(node))
                    return false;
            }
            r_moveRequests.Enqueue((rootNodeId, workflow));
            r_requestReceived.Set();
            return true;
        }

        /// <summary>A scene that the user asked to move to another workflow folder (the name of the folder, from the page), or null.</summary>
        public (int SceneId, string Workflow)? ConsumeMoveRequest() => r_moveRequests.TryDequeue(out var request) ? request : ((int, string)?)null;

        // ---- 'Redo this step' (the Flow inspector, on a step): what it produced is kept under another id, then the scene is started again ----

        // ('Skip this step' (a step stopped or failed, see ITaskNode.SetSkippableStep): the same way, the step done without the rest, see
        //  SubtitleWorker.SkipByUser)
        private readonly System.Collections.Concurrent.ConcurrentQueue<(int SceneId, string WorkerKey, bool IsSkip)> r_redoStepRequests = new System.Collections.Concurrent.ConcurrentQueue<(int, string, bool)>();

        /// <param name="isSkip">'Skip this step' instead of 'Redo this step'.</param>
        internal bool RequestRedoStep(int rootNodeId, string workerKey, bool isSkip = false)
        {
            lock (this.Gate)
            {
                if (IsClosing || string.IsNullOrEmpty(workerKey))
                    return false;
                if (!m_nodesById.TryGetValue(rootNodeId, out var node) || node.Parent != null || !m_roots.Contains(node))
                    return false;
            }
            r_redoStepRequests.Enqueue((rootNodeId, workerKey, isSkip));
            r_requestReceived.Set();
            return true;
        }

        /// <summary>A step that the user asked to do again or to skip (the scene node, the key of the worker in its graph, ex. "w3"), or null.</summary>
        public (int SceneId, string WorkerKey, bool IsSkip)? ConsumeRedoStepRequest() => r_redoStepRequests.TryDequeue(out var request) ? request : ((int, string, bool)?)null;

        /// <summary>The id of a node in the page (null: not a node of the web UI).</summary>
        public int? GetNodeId(ITaskNode node) => (node as UiNode)?.Id;

        /// <summary>Waits for a request from the page (ex. 'Rescan'), at most for the given time.</summary>
        public void WaitForRequest(TimeSpan timeout)
        {
            if (r_requestReceived.Wait(timeout))
            {
                r_requestReceived.Reset();
            }
        }

        /// <summary>
        /// Replaces a first-level node that is finished by a new one, at the same place in the list (ex. a blocked scene
        /// started again by a 'Rescan'). The old node and all its sub-tasks are forgotten.
        /// </summary>
        public ITaskNode ReplaceRootNode(ITaskNode oldNode, string kind, string name, RootNodeInfo info = null)
        {
            lock (this.Gate)
            {
                var old = oldNode as UiNode;
                var index = old != null ? m_roots.IndexOf(old) : -1;
                if (old != null)
                {
                    foreach (var forgotten in old.GetSelfAndDescendants())
                    {
                        m_nodesById.Remove(forgotten.Id);
                    }
                }

                var node = new UiNode(this, null, kind, name) { Info = info };
                if (index >= 0)
                    m_roots[index] = node;
                else
                    m_roots.Add(node);
                Touch();
                return node;
            }
        }

        /// <summary>The scenes removed from the list while their thread was paused at a safe point (by the id of their node): they stay paused.</summary>
        private readonly HashSet<int> r_removedSceneIds = new HashSet<int>();

        /// <summary>
        /// Removes a first-level node (ex. a scene that is not on disk anymore: moved or deleted). The node and all its sub-tasks are forgotten.
        /// If the thread of the scene is still alive (ex. on hold), it never continues: it stays paused at its next safe point.
        /// </summary>
        public void RemoveRootNode(ITaskNode oldNode)
        {
            lock (this.Gate)
            {
                if (!(oldNode is UiNode old))
                    return;
                r_removedSceneIds.Add(old.Id);
                r_pausedScenes.Remove(old.Name);
                r_holdReasons.Remove(old.Name);
                foreach (var forgotten in old.GetSelfAndDescendants())
                {
                    m_nodesById.Remove(forgotten.Id);
                }
                m_roots.Remove(old);
                Touch();
            }
        }

        public ITaskNode CreateRootNode(string kind, string name, RootNodeInfo info = null)
        {
            lock (this.Gate)
            {
                var node = new UiNode(this, null, kind, name) { Info = info };
                m_roots.Add(node);
                return node;
            }
        }

        private UiNode CurrentNode => TaskScope.Current as UiNode ?? m_general;

        public void WriteInfo(string message, ConsoleColor? color, bool isProgress)
        {
            if (isProgress)
            {
                CurrentNode.SetStatus(message?.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(message))
            {
                // (an empty line: the spacing of the old console output, not shown; the page separates the tasks by itself)
                CurrentNode.AddLogLine(message, color);
            }
        }

        public void WriteVerbose(string message, ConsoleColor? color, bool isProgress, bool isVerboseEnabled)
        {
            if (isProgress)
            {
                CurrentNode.SetStatus(message?.Trim());
            }
            else if (isVerboseEnabled && !string.IsNullOrWhiteSpace(message))
            {
                CurrentNode.AddLogLine(message, color);
            }
        }

        public void WriteError(string message)
        {
            // (only in the page: 'What went wrong'. They are also in the log file. The console only gets a summary at the end)
            CurrentNode.AddLogLine(message, ConsoleColor.Red, isError: true);
        }

        // The text streamed by the AIs goes in the log of the task (as lines, the last one can be incomplete).
        public void WriteStream(string text)
        {
            if (!string.IsNullOrEmpty(text)) CurrentNode.AppendStream(text);
        }

        public void WriteStreamLine(string text)
        {
            CurrentNode.AppendStream((text ?? string.Empty) + "\n");
        }

        public bool PollStopRequest() => CurrentNode.ConsumeCancelRequest();

        public UserAnswer Ask(UserPrompt prompt)
        {
            var node = CurrentNode;
            var pending = new PendingPrompt { Node = node, Prompt = prompt };
            lock (this.Gate)
            {
                pending.Id = ++m_nextPromptId;
                m_prompts.Add(pending);
                Touch();
            }
            node.SetState(TaskState.WaitingForUser, prompt.Title);
            try
            {
                pending.Done.Wait();
            }
            finally
            {
                lock (this.Gate)
                {
                    m_prompts.Remove(pending);
                    Touch();
                }
                node.SetState(TaskState.Running);
            }
            return pending.Answer;
        }

        // ---- Used by the web server ----

        internal bool AnswerPrompt(int promptId, string choice, string text)
        {
            PendingPrompt pending;
            lock (this.Gate)
            {
                pending = m_prompts.FirstOrDefault(p => p.Id == promptId);
            }
            if (pending == null || pending.Done.IsSet) return false;
            pending.Answer = new UserAnswer { Choice = choice, Text = text };
            pending.Done.Set();
            return true;
        }

        /// <summary>
        /// A Stop button of a task: 'now' (right away) or 'skip' (the button of ITaskNode.SetSkippable).
        /// ('Pause after this request' is 'Pause scene', see SetScenePaused.)
        /// </summary>
        internal bool RequestCancel(int nodeId, string mode)
        {
            lock (this.Gate)
            {
                if (!m_nodesById.TryGetValue(nodeId, out var node)) return false;
                switch (mode)
                {
                    case "now":
                        node.RequestCancelInternal();
                        // (the main work of a scene stopped: the scene ends after this step and stays stopped, on hold, also after a Rescan
                        //  or a restart, until 'Resume scene'; a work in the background: only it, it has its own '⏸ Pause')
                        var root = node;
                        var isBackground = false;
                        while (root.Parent != null)
                        {
                            isBackground |= root.IsBackground;
                            root = root.Parent;
                        }
                        if (!isBackground && root != node && root.Kind == "Sequence")
                            SetScenePaused(root.Id, true, StoppedByUserReason);
                        return true;
                    case "skip": return node.RequestSkipInternal();
                    default: return false;
                }
            }
        }

        /// <param name="since">
        /// The version of the last state the page has (null: all of it): only the tasks of the scenes changed since are sent ('partial'),
        /// the page keeps the others. (all the tasks of all the scenes were ~2 MB, every 0.7 s; the page asks for all of it every 10 s anyway)
        /// </param>
        internal object CreateSnapshot(long? since = null)
        {
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (this.Gate)
            {
                // (the version first: a change made after it is sent at the next poll; a version the application never gave, ex. a page of
                //  a previous run: all of it)
                var version = Version;
                var isPartial = since is long s && s >= 0 && s <= version;
                var sentRoots = new HashSet<UiNode>();
                var nodes = new List<object>();
                foreach (var node in m_nodesById.Values.OrderBy(n => n.Id))
                {
                    var root = node.Root;
                    if (isPartial && root.SceneChangedAt <= since.Value)
                        continue;
                    sentRoots.Add(root);
                    nodes.Add(node.ToSnapshot());
                }
                return new
                {
                    version,
                    // (partial: 'nodes' has only the tasks of the scenes in 'changedRoots'; the page keeps the tasks it has of the other scenes
                    //  still in 'rootIds', the first-level tasks there are)
                    partial = isPartial,
                    changedRoots = isPartial ? sentRoots.Select(r => r.Id).ToArray() : null,
                    rootIds = isPartial ? m_nodesById.Values.Where(n => n.Parent == null).Select(n => n.Id).ToArray() : null,
                    nowMs,
                    finished = IsFinished,
                    closing = IsClosing,
                    // (the closing mode is for an update: installed once nothing runs, the page reloads by itself after)
                    closingForUpdate = IsClosingForUpdate,
                    update = GetUpdateInfo?.Invoke(),
                    // (the version of this application, next to the title: always, also when it can't be updated from the page, ex. Docker)
                    appVersion = AppUpdater.CurrentVersion,
                    canClose = AllowCloseFromPage,
                    server = IsServer,
                    pausedAll = IsPausedAll,
                    // ("Spending $ allowed" unchecked: the paid AI requests wait, see SpendingPausedReason)
                    spendingPaused = IsSpendingPaused,
                    pausedScenes = r_pausedScenes.ToArray(),
                    // (why each one is on hold: shown on its line and in 'Next step'; none: no reason known)
                    // (a list, not a dictionary: the keys of a dictionary would be camel-cased like the property names)
                    holdReasons = r_pausedScenes.Where(r_holdReasons.ContainsKey).Select(n => new { name = n, reason = r_holdReasons[n] }).ToArray(),
                    // (the scenes whose 'Reload' waits for their next safe point, ex. the response of an AI request: '↻ reload pending')
                    reloadPending = r_restartSceneIds.ToArray(),
                    rescanning = IsRescanning,
                    // (the folders created in a workflow folder, without a scene yet: 'Next step')
                    newFolders = m_newFolders,
                    sceneReports = m_sceneReports,
                    // The errors that are not about a scene (ex. a configuration problem), shown in 'What went wrong'
                    generalErrors = m_general.GetErrorLines(),
                    lastRescan = LastRescanResult == null ? null : new { text = LastRescanResult, ms = m_lastRescanResultMs },
                    pausedForClose = NbPausedForClose,
                    // (the scenes in their order of the list: a scene started again keeps its place)
                    rootOrder = m_roots.Select(r => r.Id).ToArray(),
                    nodes,
                    prompts = m_prompts.Select(p => new
                    {
                        id = p.Id,
                        nodeId = p.Node.Id,
                        nodePath = p.Node.GetPath(),
                        title = p.Prompt.Title,
                        message = p.Prompt.Message,
                        editableText = p.Prompt.EditableText,
                        textFieldLabel = p.Prompt.TextFieldLabel,
                        choices = p.Prompt.Choices
                    }).ToArray(),
                    locks = this.Locks.All.Select(l =>
                    {
                        // (the lock state is copied under its own lock: no node is called while it is held)
                        var (holders, waiters) = l.GetUsage();
                        return new
                        {
                            name = l.Name,
                            shortName = l.ShortName,
                            description = l.Description,
                            max = l.MaxConcurrent,
                            paused = l.IsPausedByUser,
                            canPause = l != this.Locks.UserInteraction,
                            holders = holders.Select(h => new { nodeId = (h.Node as UiNode)?.Id, description = h.Description }).ToArray(),
                            waiters = waiters.Select(w => new { nodeId = (w.Node as UiNode)?.Id, description = w.Description }).ToArray()
                        };
                    }).ToArray()
                };
            }
        }

        /// <summary>The items of a box of the 'Flow' graph of a scene (null: unknown scene, or no inspector).</summary>
        internal object InspectFlow(int sceneNodeId, string key)
        {
            Func<string, object> inspector;
            lock (this.Gate)
            {
                if (!m_nodesById.TryGetValue(sceneNodeId, out var node)) return null;
                inspector = node.FlowInspector;
            }
            if (inspector == null) return null;

            // (called without the gate: it reads the .wipsubtitles of the scene, the scene can be using it and writing in the page)
            try
            {
                return inspector(key);
            }
            catch (Exception ex)
            {
                return new { title = key, note = $"Can't read it right now: {ex.Message}", sections = Array.Empty<object>() };
            }
        }

        /// <summary>The screenshot sent to the AI for an item, by a worker of the 'Flow' graph of a scene (null: none).</summary>
        internal byte[] GetFlowImage(int sceneNodeId, string workerKey, string field, TimeSpan start, TimeSpan end, bool onlyIfAvailable)
        {
            Func<string, string, TimeSpan, TimeSpan, bool, byte[]> provider;
            lock (this.Gate)
            {
                // (not a node anymore: the scene was started again, ex. 'Retry', the page still asks with the id of the old node)
                if (!m_nodesById.TryGetValue(sceneNodeId, out var node))
                    throw new InvalidOperationException("the scene was started again (Continue / Rescan): click on the box again in its graph.");
                provider = node.FlowImageProvider;
            }
            // (called without the gate: it can take a screenshot with ffmpeg, and wait for the ffmpeg lock of the video)
            return provider?.Invoke(workerKey, field, start, end, onlyIfAvailable);
        }

        /// <summary>The data of the 'Timing' editor of a scene (null: unknown scene, or no editor). Its methods are called without the gate.</summary>
        internal ITimingEditor GetTimingEditor(int sceneNodeId)
        {
            lock (this.Gate)
            {
                return m_nodesById.TryGetValue(sceneNodeId, out var node) ? node.TimingEditor : null;
            }
        }

        /// <summary>The configuration of the steps of a scene (null: unknown scene, or not loaded). Its methods are called without the gate.</summary>
        internal ISceneConfigView GetConfigView(int sceneNodeId)
        {
            lock (this.Gate)
            {
                return m_nodesById.TryGetValue(sceneNodeId, out var node) ? node.ConfigView : null;
            }
        }

        /// <summary>
        /// The configuration files of a scene changed on disk since it was started (null: no; "changed": the configuration it would use now
        /// is not the one it uses; otherwise: why it can't be read anymore). A scene that is done is shown in the section 'config changed'
        /// (Retry / 'Reload all': started again with the new configuration).
        /// </summary>
        internal void SetSceneConfigChange(ITaskNode sceneNode, string change)
        {
            lock (this.Gate)
            {
                if (sceneNode is UiNode node && node.ConfigChange != change)
                {
                    node.ConfigChange = change;
                    node.Changed();
                }
            }
        }

        /// <summary>The files of a scene (null: unknown scene, or not known yet). Its methods are called without the gate.</summary>
        internal ISceneFilesView GetFilesView(int sceneNodeId)
        {
            lock (this.Gate)
            {
                return m_nodesById.TryGetValue(sceneNodeId, out var node) ? node.FilesView : null;
            }
        }

        internal object CreateNodeDetail(int nodeId)
        {
            // A scene: the number of items of the boxes of its graph (read without the gate: it reads the .wipsubtitles of the scene)
            // (and the total cost of the AI of its scene, for any task of the scene: a pill beside its name)
            Func<object> counter;
            Func<double?> costProvider;
            lock (this.Gate)
            {
                if (!m_nodesById.TryGetValue(nodeId, out var found)) return null;
                counter = found.FlowCounter;
                var root = found;
                while (root.Parent != null) root = root.Parent;
                costProvider = root.CostProvider;
            }
            object flowCounts = null;
            if (counter != null)
            {
                try { flowCounts = counter(); } catch (Exception) { /* (only an indicator: not shown this time) */ }
            }
            double? sceneCost = null;
            if (costProvider != null)
            {
                try { sceneCost = costProvider(); } catch (Exception) { /* (only an indicator: not shown this time) */ }
            }

            lock (this.Gate)
            {
                if (!m_nodesById.TryGetValue(nodeId, out var node)) return null;
                return node.ToDetail(flowCounts, sceneCost);
            }
        }

        private class PendingPrompt
        {
            public int Id;
            public UiNode Node;
            public UserPrompt Prompt;
            public UserAnswer Answer;
            public ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private static long? ToMs(DateTime? value) => value == null ? (long?)null : new DateTimeOffset(value.Value).ToUnixTimeMilliseconds();

        private class LogLine
        {
            public long TimeMs;
            public string Text;
            public string Color;
            public bool IsError;
            /// <summary>Text streamed by an AI (its response, shown a bit lighter).</summary>
            public bool IsStream;
        }

        private const int MaxCombinedLogLines = 5000;

        /// <summary>The kinds of tasks whose start / end are shown in the combined log of a parent task (the 'high level' view).</summary>
        private static readonly HashSet<string> rs_kindsWithEvents = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Worker", "AI request", "Background" };

        private sealed class UiNode : ITaskNode
        {
            private readonly WebUiOutput r_owner;
            private readonly List<UiNode> r_children = new List<UiNode>();
            private readonly List<LogLine> r_log = new List<LogLine>();
            private ITaskNode m_previousCurrent;
            private bool m_isCurrent;

            public int Id { get; }
            public UiNode Parent { get; }
            public string Kind { get; }
            public string Name { get; }
            public TaskState State { get; private set; } = TaskState.Pending;
            public string Reason { get; private set; }
            public string Status { get; private set; }
            public DateTime? StartedAt { get; private set; }
            public DateTime? EndedAt { get; private set; }
            public string CancelHint { get; private set; }
            public int CancelRequests { get; private set; }
            private int m_cancelConsumed;
            /// <summary>'Pause after this request' is offered (an AI request): the page shows it, it's 'Pause scene' (see SetScenePaused).</summary>
            public bool CanPauseAfter { get; private set; }
            /// <summary>Work that costs nothing (see ITaskNode.SetFreeWork).</summary>
            public bool IsFreeWork { get; private set; }
            /// <summary>A 'Stop now' changed into a stop after this request (see ConvertToStopAfter).</summary>
            private volatile bool m_stopAfterRequested;
            public bool IsStopAfterRequested => m_stopAfterRequested;
            /// <summary>The button of <see cref="SetSkippable"/> (null: not offered) and its tooltip.</summary>
            public string SkipLabel { get; private set; }
            public string SkipHint { get; private set; }
            private volatile bool m_skipRequested;
            public bool IsSkipRequested => m_skipRequested;
            public string StopNowWarning { get; private set; }
            public int ErrorCount { get; private set; }
            public bool IsBackground { get; private set; }
            /// <summary>Only for the first-level nodes (videos): short name, metadata.</summary>
            public RootNodeInfo Info { get; set; }
            /// <summary>Only for the first-level nodes: see <see cref="SetSceneConfigChange"/>.</summary>
            public string ConfigChange { get; set; }
            private long m_progressDone;
            private long? m_progressTotal;
            private string m_progressUnit;

            public UiNode(WebUiOutput owner, UiNode parent, string kind, string name, bool isBackground = false)
            {
                r_owner = owner;
                Parent = parent;
                Kind = kind;
                Name = name;
                IsBackground = isBackground;
                lock (owner.Gate)
                {
                    Id = ++owner.m_nextId;
                    owner.m_nodesById[Id] = this;
                    parent?.r_children.Add(this);
                    Changed();
                }
            }

            /// <summary>
            /// The version of the last change of a task of this scene (on its first-level node): the page asks only for the scenes
            /// changed since its last poll (see CreateSnapshot).
            /// </summary>
            private long m_sceneChangedAt;
            internal long SceneChangedAt => Interlocked.Read(ref m_sceneChangedAt);

            internal UiNode Root
            {
                get
                {
                    var node = this;
                    while (node.Parent != null)
                        node = node.Parent;
                    return node;
                }
            }

            /// <summary>Something shown by the page changed: a new version, and its scene is sent again (see SceneChangedAt).</summary>
            internal void Changed()
            {
                Interlocked.Exchange(ref Root.m_sceneChangedAt, r_owner.Touch());
            }

            private bool IsTerminal => State.IsTerminal();

            public string GetPath() => Parent == null ? Name : $"{Parent.GetPath()} > {Name}";

            public ITaskNode AddPendingChild(string kind, string name, bool isBackground = false) => new UiNode(r_owner, this, kind, name, isBackground);

            public void MarkAsBackground()
            {
                lock (r_owner.Gate)
                {
                    IsBackground = true;
                    Changed();
                }
            }

            public void Start() => StartInternal(setAsCurrent: true);

            internal void StartInternal(bool setAsCurrent)
            {
                lock (r_owner.Gate)
                {
                    if (State == TaskState.Pending)
                    {
                        State = TaskState.Running;
                        StartedAt = DateTime.UtcNow;
                    }
                    Changed();
                }
                if (setAsCurrent)
                {
                    m_previousCurrent = TaskScope.Current;
                    m_isCurrent = true;
                    TaskScope.Current = this;
                }
            }

            public void SetState(TaskState state, string reason = null)
            {
                lock (r_owner.Gate)
                {
                    if (IsTerminal) return;
                    if (state.IsTerminal())
                    {
                        if (StartedAt == null) StartedAt = DateTime.UtcNow;
                        Finish(state, reason);
                        return;
                    }
                    State = state;
                    Reason = reason;
                    if (state == TaskState.Running && StartedAt == null) StartedAt = DateTime.UtcNow;
                    Changed();
                }
            }

            public void SetStatus(string text)
            {
                lock (r_owner.Gate)
                {
                    if (Status == text) return;
                    Status = text;
                    Changed();
                }
            }

            public void SetProgress(long done, long? total, string unit = null)
            {
                lock (r_owner.Gate)
                {
                    m_progressDone = done;
                    m_progressTotal = total;
                    if (unit != null) m_progressUnit = unit;
                    Changed();
                }
            }

            public void IncrementProgress(long by = 1)
            {
                lock (r_owner.Gate)
                {
                    m_progressDone += by;
                    Changed();
                }
            }

            private readonly StringBuilder r_streamPartial = new StringBuilder();
            private long m_streamPartialTimeMs;

            /// <summary>Streamed text: each complete line becomes a log line (the incomplete one is shown at the end of the log).</summary>
            public void AppendStream(string text)
            {
                lock (r_owner.Gate)
                {
                    if (r_streamPartial.Length == 0) m_streamPartialTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    r_streamPartial.Append(text);
                    var content = r_streamPartial.ToString();
                    var lastNewLine = content.LastIndexOf('\n');
                    if (lastNewLine >= 0)
                    {
                        foreach (var line in content.Substring(0, lastNewLine).Split('\n'))
                        {
                            AddLogLineInternal(line.TrimEnd('\r'), null, false, isStream: true);
                        }
                        r_streamPartial.Clear();
                        r_streamPartial.Append(content.Substring(lastNewLine + 1));
                        m_streamPartialTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    }
                    Changed();
                }
            }

            public void AddLogLine(string text, ConsoleColor? color = null, bool isError = false)
            {
                lock (r_owner.Gate)
                {
                    AddLogLineInternal(text, color, isError, isStream: false);
                }
            }

            private void AddLogLineInternal(string text, ConsoleColor? color, bool isError, bool isStream)
            {
                // Called with the gate held.
                {
                    r_log.Add(new LogLine
                    {
                        TimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Text = text ?? string.Empty,
                        Color = color?.ToString(),
                        IsError = isError,
                        IsStream = isStream
                    });
                    if (r_log.Count > MaxLogLinesPerNode) r_log.RemoveRange(0, r_log.Count - MaxLogLinesPerNode);
                    if (isError)
                    {
                        for (var n = this; n != null; n = n.Parent) n.ErrorCount++;
                    }
                    Changed();
                }
            }


            public void SetCancellable(string hint)
            {
                lock (r_owner.Gate)
                {
                    CancelHint = hint;
                    if (hint == null)
                    {
                        // Not cancellable anymore: a click that was not consumed must not stop something else later.
                        m_cancelConsumed = CancelRequests;
                    }
                    Changed();
                }
            }

            internal void RequestCancelInternal()
            {
                // Called with the gate held.
                if (CancelRequests > m_cancelConsumed)
                    return; // (already asked, not handled yet: a second click changes nothing)
                CancelRequests++;
                AddLogLine("'Stop now' requested by the user.");
            }

            public void ConvertToStopAfter(string reason)
            {
                lock (r_owner.Gate)
                {
                    m_stopAfterRequested = true;
                    AddLogLine($"'Stop now' changed to a stop after this request: {reason}");
                    Changed();
                }
            }

            public void SetSkippable(string label, string hint)
            {
                lock (r_owner.Gate)
                {
                    SkipLabel = label;
                    SkipHint = label == null ? null : hint;
                    Changed();
                }
            }

            /// <summary>See <see cref="ITaskNode.SetSkippableStep"/> (null: not offered).</summary>
            private string m_skippableStepKey, m_skippableStepLabel, m_skippableStepHint;

            public void SetSkippableStep(string workerKey, string label, string hint)
            {
                lock (r_owner.Gate)
                {
                    m_skippableStepKey = workerKey;
                    m_skippableStepLabel = label;
                    m_skippableStepHint = hint;
                    Changed();
                }
            }

            internal bool RequestSkipInternal()
            {
                // Called with the gate held.
                if (SkipLabel == null || IsTerminal || m_skipRequested)
                    return false;
                m_skipRequested = true;
                // (it stops what it's doing right away, like 'Stop now': the code sees IsSkipRequested and ends the step with what it has)
                if (CancelRequests <= m_cancelConsumed)
                    CancelRequests++;
                AddLogLine($"'{SkipLabel}' requested by the user.");
                return true;
            }

            public void SetPauseAfterSupported()
            {
                lock (r_owner.Gate)
                {
                    CanPauseAfter = true;
                    Changed();
                }
            }

            public void SetFreeWork()
            {
                lock (r_owner.Gate)
                {
                    IsFreeWork = true;
                    Changed();
                }
            }

            public void SetStopNowWarning(string warning)
            {
                lock (r_owner.Gate)
                {
                    if (StopNowWarning == warning) return;
                    StopNowWarning = warning;
                    Changed();
                }
            }

            /// <summary>(see ITaskNode.SetEngine) The model and the provider of an AI request, shown on its line.</summary>
            public string Engine { get; private set; }

            public void SetEngine(string text)
            {
                lock (r_owner.Gate)
                {
                    if (Engine == text) return;
                    Engine = text;
                    Changed();
                }
            }

            public bool ConsumeCancelRequest()
            {
                lock (r_owner.Gate)
                {
                    for (var n = this; n != null; n = n.Parent)
                    {
                        if (n.CancelRequests > n.m_cancelConsumed)
                        {
                            n.m_cancelConsumed++;
                            Changed();
                            return true;
                        }
                    }
                    return false;
                }
            }

            int? ITaskNode.Id => Id;

            /// <summary>See <see cref="ITaskNode.SetFlowGraph"/> (sent with the details of the node).</summary>
            private object m_flowGraph;

            public void SetFlowGraph(object graph)
            {
                lock (r_owner.Gate)
                {
                    m_flowGraph = graph;
                    Changed();
                }
            }

            /// <summary>See <see cref="ITaskNode.SetFlowInspector"/>.</summary>
            internal Func<string, object> FlowInspector { get; private set; }

            public void SetFlowInspector(Func<string, object> inspector)
            {
                lock (r_owner.Gate)
                {
                    FlowInspector = inspector;
                }
            }

            /// <summary>See <see cref="ITaskNode.SetFlowImageProvider"/>.</summary>
            internal Func<string, string, TimeSpan, TimeSpan, bool, byte[]> FlowImageProvider { get; private set; }

            public void SetFlowImageProvider(Func<string, string, TimeSpan, TimeSpan, bool, byte[]> provider)
            {
                lock (r_owner.Gate)
                {
                    FlowImageProvider = provider;
                }
            }

            /// <summary>See <see cref="ITaskNode.SetTimingEditor"/>.</summary>
            internal ITimingEditor TimingEditor { get; private set; }

            public void SetTimingEditor(ITimingEditor editor)
            {
                lock (r_owner.Gate)
                {
                    TimingEditor = editor;
                    // (the page shows the button of the Viewer)
                    Changed();
                }
            }

            /// <summary>See <see cref="ITaskNode.SetConfigView"/>.</summary>
            internal ISceneConfigView ConfigView { get; private set; }

            public void SetConfigView(ISceneConfigView view)
            {
                lock (r_owner.Gate)
                {
                    ConfigView = view;
                }
            }

            /// <summary>See <see cref="ITaskNode.SetFilesView"/>.</summary>
            internal ISceneFilesView FilesView { get; private set; }

            public void SetFilesView(ISceneFilesView view)
            {
                lock (r_owner.Gate)
                {
                    FilesView = view;
                }
            }

            /// <summary>See <see cref="ITaskNode.SetFlowCounter"/>.</summary>
            internal Func<object> FlowCounter { get; private set; }

            public void SetFlowCounter(Func<object> counter)
            {
                lock (r_owner.Gate)
                {
                    FlowCounter = counter;
                }
            }

            /// <summary>See <see cref="ITaskNode.SetCostProvider"/>.</summary>
            internal Func<double?> CostProvider { get; private set; }

            public void SetCostProvider(Func<double?> provider)
            {
                lock (r_owner.Gate)
                {
                    CostProvider = provider;
                }
            }

            /// <summary>See <see cref="ITaskNode.MarkAsRefreshOnly"/>.</summary>
            public bool IsRefreshOnly { get; private set; }

            public void MarkAsRefreshOnly()
            {
                lock (r_owner.Gate)
                {
                    IsRefreshOnly = true;
                    Reason ??= "refresh only (CanBeUpdated)";
                    Changed();
                }
            }

            /// <summary>See <see cref="ITaskNode.SetUserAction"/>.</summary>
            public string UserAction { get; private set; }

            public void SetUserAction(string action)
            {
                lock (r_owner.Gate)
                {
                    if (UserAction == action) return;
                    UserAction = action;
                    Changed();
                }
            }

            public void Fail(string message)
            {
                lock (r_owner.Gate)
                {
                    if (!string.IsNullOrEmpty(message)) AddLogLine(message, ConsoleColor.Red, isError: true);
                    Finish(TaskState.Failed, message);
                }
            }

            private void Finish(TaskState finalState, string reason)
            {
                // Called with the gate held.
                if (IsTerminal) return;
                State = finalState;
                Reason = reason ?? Reason;
                EndedAt = DateTime.UtcNow;
                CancelHint = null;
                foreach (var child in r_children)
                {
                    // What was planned but never started
                    if (child.State == TaskState.Pending)
                    {
                        child.State = TaskState.Skipped;
                        child.Reason = "not reached";
                    }
                }
                Changed();
            }

            public void Dispose()
            {
                lock (r_owner.Gate)
                {
                    if (State != TaskState.Pending)
                    {
                        Finish(TaskState.Succeeded, null);
                        EndedAt ??= DateTime.UtcNow;
                    }
                }
                if (m_isCurrent)
                {
                    m_isCurrent = false;
                    TaskScope.Current = m_previousCurrent;
                }
            }

            public object ToSnapshot()
            {
                return new
                {
                    id = Id,
                    parentId = Parent?.Id,
                    kind = Kind,
                    name = Name,
                    state = State.ToString(),
                    reason = Reason,
                    status = Status,
                    startedMs = ToMs(StartedAt),
                    endedMs = ToMs(EndedAt),
                    errors = ErrorCount,
                    cancelHint = CancelHint,
                    stopNowRequested = CancelRequests > m_cancelConsumed,
                    canPauseAfter = CanPauseAfter && !IsTerminal,
                    freeWork = IsFreeWork && !IsTerminal,
                    stopAfter = m_stopAfterRequested,
                    skipLabel = IsTerminal ? null : SkipLabel,
                    skipHint = SkipHint,
                    skipRequested = m_skipRequested,
                    // (a step that can be skipped once it's stopped or failed: the button on the scene, see SetSkippableStep)
                    skippableStep = m_skippableStepKey == null ? null : new { key = m_skippableStepKey, label = m_skippableStepLabel, hint = m_skippableStepHint },
                    stopWarning = StopNowWarning,
                    engine = Engine,
                    background = IsBackground,
                    progressDone = (m_progressTotal != null || m_progressDone > 0) ? m_progressDone : (long?)null,
                    progressTotal = m_progressTotal,
                    progressUnit = m_progressUnit,
                    refreshOnly = IsRefreshOnly,
                    userAction = UserAction,
                    // (a scene loaded: its Viewer can be opened)
                    viewer = TimingEditor != null,
                    logLines = r_log.Count,
                    shortName = Info?.ShortName,
                    meta = Info?.Metadata,
                    priority = Info?.PriorityText,
                    inactive = Info?.IsInactive == true,
                    // (days since its .wipsubtitles was saved, before this run; null: none)
                    workAgeDays = Info?.WorkLastSavedUtc is DateTime saved ? (DateTime.UtcNow - saved).TotalDays : (double?)null,
                    // (older than this, in days: 'untouched' when nothing was done in this run; null: never)
                    untouchedAfterDays = Info?.UntouchedAfterDays,
                    // (the subtitles made for the user, their file names: 'Your subtitles')
                    results = Info?.Results?.Length > 0 ? Info.Results : null,
                    // (its workflow folder, ex. 'Staging': 'Next step' guides each workflow until its first subtitles)
                    workflow = Info?.Workflow,
                    // (the stages of its work in plain words: their names and the names of their steps)
                    stages = Info?.Stages?.Length > 0 ? Info.Stages.Select(s => new { name = s.Name, steps = s.Steps }).ToArray() : null,
                    // (a list, not a dictionary: the camel case of the JSON of the page would change its keys, the names of the tasks)
                    stepNames = Info?.StepDisplayNames?.Count > 0 ? Info.StepDisplayNames.Select(kv => new { step = kv.Key, name = kv.Value }).ToArray() : null,
                    configError = Info?.ConfigError,
                    configChange = ConfigChange
                };
            }

            public object ToDetail(object flowCounts = null, double? sceneCost = null)
            {
                // Called with the gate held.
                // A task with sub-tasks: its log is combined with the log of all its sub-tasks (including the responses streamed by the AIs),
                // with a line when an important sub-task starts / ends (worker, AI request, background task): a 'high level' view.
                var lines = new List<(long t, long order, object line)>();
                long order = 0;
                foreach (var l in r_log)
                {
                    lines.Add((l.TimeMs, order++, new { t = l.TimeMs, text = l.Text, color = l.Color, error = l.IsError, stream = l.IsStream }));
                }
                if (r_streamPartial.Length > 0)
                {
                    lines.Add((m_streamPartialTimeMs, order++, new { t = m_streamPartialTimeMs, text = r_streamPartial.ToString(), stream = true }));
                }
                foreach (var descendant in GetDescendants())
                {
                    var task = descendant.GetPathFrom(this);
                    foreach (var l in descendant.r_log)
                    {
                        lines.Add((l.TimeMs, order++, new { t = l.TimeMs, text = l.Text, color = l.Color, error = l.IsError, stream = l.IsStream, task }));
                    }
                    if (descendant.r_streamPartial.Length > 0)
                    {
                        // (the line of the response that is being received)
                        lines.Add((descendant.m_streamPartialTimeMs, order++, new { t = descendant.m_streamPartialTimeMs, text = descendant.r_streamPartial.ToString(), stream = true, task }));
                    }
                    foreach (var ev in descendant.GetEvents())
                    {
                        lines.Add((ev.t, order++, new { t = ev.t, text = ev.text, ev = ev.kind, task }));
                    }
                }

                return new
                {
                    id = Id,
                    path = GetPath(),
                    combined = r_children.Count > 0,
                    flow = m_flowGraph,
                    flowCounts,
                    sceneCost,
                    log =lines.OrderBy(x => x.t).ThenBy(x => x.order).Select(x => x.line).TakeLast(MaxCombinedLogLines).ToArray()
                };
            }

            /// <summary>The error lines of the log of this task (called with the gate held).</summary>
            internal string[] GetErrorLines() => r_log.Where(l => l.IsError).Select(l => l.Text).ToArray();

            internal IEnumerable<UiNode> GetSelfAndDescendants() => new[] { this }.Concat(GetDescendants());

            private IEnumerable<UiNode> GetDescendants()
            {
                foreach (var child in r_children)
                {
                    yield return child;
                    foreach (var descendant in child.GetDescendants())
                        yield return descendant;
                }
            }

            private string GetPathFrom(UiNode ancestor) => Parent == null || Parent == ancestor ? Name : $"{Parent.GetPathFrom(ancestor)} > {Name}";

            /// <summary>The start / end of this task, for the combined log of a parent (only the important tasks, and what went wrong).</summary>
            private IEnumerable<(long t, string text, string kind)> GetEvents()
            {
                var important = rs_kindsWithEvents.Contains(Kind);
                if (important && StartedAt != null && State != TaskState.Skipped && State != TaskState.Blocked)
                {
                    yield return (ToMs(StartedAt).Value, $"Started: {Name}", "start");
                }
                if (EndedAt == null)
                    yield break;

                var duration = StartedAt != null ? $" ({EndedAt.Value - StartedAt.Value:hh\\:mm\\:ss})" : string.Empty;
                var reason = string.IsNullOrEmpty(Reason) ? string.Empty : $": {Reason}";
                switch (State)
                {
                    case TaskState.Failed: yield return (ToMs(EndedAt).Value, $"Failed: {Name}{reason}", "fail"); break;
                    case TaskState.Cancelled: yield return (ToMs(EndedAt).Value, $"Stopped: {Name}{reason}", "stop"); break;
                    case TaskState.Blocked: yield return (ToMs(EndedAt).Value, $"Blocked: {Name}{reason}", "block"); break;
                    case TaskState.Succeeded when important: yield return (ToMs(EndedAt).Value, $"Finished: {Name}{duration}", "ok"); break;
                    case TaskState.Skipped when important && Kind == "Worker": yield return (ToMs(EndedAt).Value, $"Skipped: {Name}{reason}", "skip"); break;
                }
            }
        }
    }
}
