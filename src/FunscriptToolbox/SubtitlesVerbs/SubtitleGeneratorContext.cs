using FunscriptToolbox.SubtitlesVerbs.Progress;
using FunscriptToolbox.SubtitlesVerbs.Inputs;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using log4net;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FunscriptToolbox.SubtitlesVerbs
{
    public delegate void ProgressUpdateDelegate(string toolName, string toolAction, string message);

    public class SubtitleGeneratorContext : VerbContext
    {
        public FfmpegHelper FfmpegHelper { get; }
        private readonly SubtitleGeneratorPrivateConfig r_privateConfig;

        public List<string> UserTodoList { get; }

        public SubtitleGeneratorConfig Config { get; private set; }
        public WorkInProgressSubtitles WIP { get; private set; }

        /// <summary>The locks shared by all the sequences processed at the same time.</summary>
        public SharedLocks Locks { get; }

        private readonly Dictionary<object, ITaskNode> r_plannedNodes = new Dictionary<object, ITaskNode>();

        public SubtitleGeneratorContext(
            ILog log,
            bool isVerbose,
            FfmpegHelper ffmpegAudioHelper,
            SubtitleGeneratorPrivateConfig privateConfig,
            IUserOutput output,
            SharedLocks locks)
            : base(log, isVerbose, null, output)
        {
            this.FfmpegHelper = ffmpegAudioHelper;
            r_privateConfig = privateConfig;
            this.Locks = locks;

            this.UserTodoList = new List<string>();
            this.Config = null;
            this.WIP = null;
        }

        public void ChangeCurrentFile(
            SubtitleGeneratorConfig config,
            WorkInProgressSubtitles wipsub)
        {
            this.Config = config;
            this.WIP = wipsub;
            this.ChangePrefix((wipsub != null)
                ? Path.GetFileNameWithoutExtension(wipsub.OriginalFilePath) + ": "
                : string.Empty);
        }

        public void ForgetCurrentFile()
        {
            this.WIP = null;
            this.ChangePrefix(string.Empty);
        }

        public string GetPrivateConfig(string itemName)
        {
            return r_privateConfig.GetValue(itemName);
        }

        public string GetValidatedPrivateConfig(string itemName)
        {
            return r_privateConfig.GetValidatedValue(itemName);
        }

        /// <summary>The scene waits for the user: at least one of these API keys is needed (see SubtitleGeneratorPrivateConfig.CreateNeedsAnyOf).</summary>
        public NeedsUserException CreateNeedsAnyPrivateConfig(IReadOnlyList<string> itemNames)
        {
            return r_privateConfig.CreateNeedsAnyOf(itemNames);
        }

        internal void WriteInfoAlreadyDone(string message = null)
        {
            WriteInfo(message, ConsoleColor.DarkGray);
        }

        internal void WriteNumeredPoint(int number, string message, ConsoleColor? color = null)
        {
            var split = message.Split('\n');
            WriteInfo($"{number,3}. {split[0]}", color);
            for (int i = 1; i < split.Length; i++)
            {
                WriteInfo($"     {split[i]}", color);
            }
        }

        internal void DefaultProgressUpdateHandler(string toolName, string toolAction, string message)
        {
            var toolActionString = toolAction == null ? string.Empty : $"[{toolAction}]";
            WriteInfo($"    [{toolName}]{toolActionString} {message}", isProgress: true);
        }

        /// <summary>
        /// The progress of an AI request. The request is already named by its task in the UI (shown right before its status),
        /// so it's not repeated.
        /// </summary>
        internal void AIRequestProgressUpdateHandler(string toolName, string message)
        {
            DefaultProgressUpdateHandler(toolName, null, message);
        }

        internal void ClearProgressUpdate()
        {
            WriteInfo(string.Empty, isProgress: true);
        }

        internal void DefaultUpdateHandler(string toolName, string toolAction, string message)
        {
            var toolActionString = toolAction == null ? string.Empty : $"[{toolAction}]";
            WriteInfo($"    [{toolName}]{toolActionString} {message}", isProgress: false);
        }

        /// <summary>
        /// A safe point (between two steps: what was received is already saved, no lock is held): when the application is closing,
        /// the scene pauses here, until the application closes, or until the user cancels the close (then it continues normally).
        /// Also for 'Pause all' and 'Pause scene' (web UI), until it's resumed.
        /// </summary>
        /// <summary>The node of the scene in the web UI: for 'Pause scene'.</summary>
        public int? SceneNodeId { get; set; }

        /// <summary>Put on hold at its load because it was made by an older version: the hold is removed if no step had something to do.</summary>
        internal bool ReleaseHoldIfNothingDone { get; set; }

        /// <summary>The scene of this context waited at a safe point (paused) at least once.</summary>
        internal bool HasWaitedAtSafePoint { get; private set; }

        /// <param name="engineOfNextRequest">Given just before an AI request is sent: a paid one (see AIEngine.IsFree) also waits while the
        /// user hasn't checked "Spending $ allowed".</param>
        internal void PauseIfClosing(AIEngine engineOfNextRequest = null)
        {
            var beforePaidRequest = engineOfNextRequest != null && !engineOfNextRequest.IsFree;

            // (a step running in the background: its own safe point, see BackgroundRun)
            if (rs_currentBackgroundRun.Value is BackgroundRun run)
            {
                PauseBackgroundAtSafePoint(run, beforePaidRequest);
                return;
            }

            // ('Redo this step' while the scene runs or is on hold: it ends here, at a safe point, to be started again)
            ThrowIfRestartRequested();
            SaveIfRequestedByBackground();
            var reason = this.Output.GetPauseAtSafePointReason(this.SceneNodeId, beforePaidRequest);
            if (reason == null)
                return;

            this.HasWaitedAtSafePoint = true;
            var node = TaskScope.Current;
            node.SetState(TaskState.WaitingForLock, reason);
            // (the scene is counted as paused for 'Close' once its steps in the background are at a safe point too, ex. between two
            //  parts of the video: a part being processed is finished first)
            IDisposable pauseForClose = null;
            try
            {
                string currentReason;
                while ((currentReason = this.Output.GetPauseAtSafePointReason(this.SceneNodeId, beforePaidRequest)) != null)
                {
                    ThrowIfRestartRequested();
                    SaveIfRequestedByBackground();
                    if (pauseForClose == null && AreBackgroundRunsAtSafePoint())
                        pauseForClose = this.Output.EnterPauseForClose();
                    // (removed from the list, ex. its folder was moved: it never continues, and it's not counted anymore
                    // in the scenes paused for 'Close', since it's not in the list)
                    if (this.SceneNodeId is int sceneNodeId && this.Output.IsSceneRemoved(sceneNodeId))
                    {
                        pauseForClose?.Dispose();
                        Thread.Sleep(Timeout.Infinite);
                    }

                    // (ex. 'Pause all', then 'Close': the reason shown changes)
                    if (currentReason != reason)
                    {
                        reason = currentReason;
                        node.SetState(TaskState.WaitingForLock, reason);
                    }
                    Thread.Sleep(250);
                }
            }
            finally
            {
                pauseForClose?.Dispose();
            }
            node.SetState(TaskState.Running);
        }

        /// <summary>
        /// A step waits for a choice (see SubtitleWorker.BlockForChoice): the scene stops after it, the next steps don't start (null: it goes on).
        /// Answered ('Configure workflow' / 'Describe scene'), the scene starts again right away: nothing is running, no response to wait for.
        /// </summary>
        internal string SceneStoppedForChoice { get; private set; }

        /// <summary>
        /// A step of the main work ended in a way that a new run would only repeat (stopped by the user, its Stop button; a request refused
        /// by the AI, see HoldSceneAfterStep): with the scene on hold, the next steps don't start.
        /// </summary>
        internal bool WasStoppedByUser { get; set; }

        /// <summary>
        /// The scene on hold (saved in the .wipsubtitles: a restart, a Rescan or a Reload doesn't start it again by itself) and, in the main
        /// work, ended after this step. Ex. a request refused by the AI: started again, it would be sent (and paid) again for the same refusal.
        /// 'Resume scene' starts it again.
        /// </summary>
        internal void HoldSceneAfterStep(string reason)
        {
            if (this.SceneNodeId is not int sceneNodeId)
                return;
            this.WIP.IsOnHold = true;
            this.WIP.HoldReason = reason;
            SaveWip();
            this.Output.SetScenePaused(sceneNodeId, true, reason);
            if (!IsInBackground)
                this.WasStoppedByUser = true;
        }

        internal void StopSceneForChoice(string choiceName) => this.SceneStoppedForChoice ??= choiceName;

        // ---- Steps running in the background (see SubtitleWorker.RunsInBackground) ----

        /// <summary>
        /// A step running in the background, beside the next steps of the scene: the steps that use what it produces wait for it
        /// (WaitForBackgroundRuns), and so does the end of the scene (the scene is running until it's done).
        /// </summary>
        private sealed class BackgroundRun
        {
            public SubtitleWorker Worker;
            public ITaskNode Node;
            public Task Task;

            /// <summary>The scene ends (an error, 'Redo this step'...): the step stops as soon as it can (see PollStopRequest, BackgroundCancellation).</summary>
            public readonly CancellationTokenSource Cancellation = new CancellationTokenSource();

            public bool IsCancelRequested => Cancellation.IsCancellationRequested;

            /// <summary>Waiting at a safe point (paused) or done: 'Close' doesn't wait for it.</summary>
            public volatile bool IsAtSafePoint;
        }

        private static readonly AsyncLocal<BackgroundRun> rs_currentBackgroundRun = new AsyncLocal<BackgroundRun>();
        private readonly List<BackgroundRun> r_backgroundRuns = new List<BackgroundRun>();
        private volatile bool m_isSaveRequestedByBackground;

        /// <summary>True in the code of a step running in the background.</summary>
        internal bool IsInBackground => rs_currentBackgroundRun.Value != null;

        /// <summary>In the background: cancelled when the scene ends (ex. to stop waiting for a lock). Otherwise: never cancelled.</summary>
        internal CancellationToken BackgroundCancellation => rs_currentBackgroundRun.Value?.Cancellation.Token ?? CancellationToken.None;

        /// <summary>
        /// Runs the work of a step in the background: the scene continues with the next steps. Its node (started, the current task) is
        /// given to the background: it ends it (Dispose) when the work is done; here, the current task is the one before it again.
        /// </summary>
        internal void StartBackgroundRun(SubtitleWorker worker, ITaskNode node, ITaskNode previousCurrent, Action work)
        {
            var run = new BackgroundRun { Worker = worker, Node = node };
            lock (r_backgroundRuns)
                r_backgroundRuns.Add(run);
            // (the web UI: its own line ('bg'), the next step is the main work of the scene; its 'waiting for a lock' doesn't make the scene 'waiting')
            node.MarkAsBackground();
            // (the flow of the task: its node as the current task, see TaskScope; its own thread: it can wait hours for the lock 'ENC',
            //  the pool is kept for the short work, ex. the AI requests in parallel)
            run.Task = Task.Factory.StartNew(() =>
            {
                rs_currentBackgroundRun.Value = run;
                TaskScope.Current = node;
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    // (what the work doesn't report itself: not shown as a success, and the task never faults)
                    node.Fail(ex.Message);
                    WriteError($"An error occured in the background ({worker.TypeAndId}):\n{ex.Message}");
                    WriteLog(ex.ToString());
                }
                finally
                {
                    run.IsAtSafePoint = true;
                    m_isSaveRequestedByBackground = true;
                    node.Dispose();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            TaskScope.Current = previousCurrent;
        }

        /// <summary>
        /// Saves the .wipsubtitles: right away, or, in the background, by the scene at its next safe point (WaitForBackgroundRuns,
        /// PauseIfClosing): the other steps change it meanwhile, without the lock of the save.
        /// </summary>
        internal void SaveWip()
        {
            if (IsInBackground)
                m_isSaveRequestedByBackground = true;
            else
                this.WIP.Save();
        }

        private void SaveIfRequestedByBackground()
        {
            if (m_isSaveRequestedByBackground && this.WIP != null)
            {
                m_isSaveRequestedByBackground = false;
                this.WIP.Save();
            }
        }

        private bool AreBackgroundRunsAtSafePoint()
        {
            lock (r_backgroundRuns)
                return r_backgroundRuns.All(r => r.IsAtSafePoint || r.Task.IsCompleted);
        }

        /// <summary>
        /// Waits for the steps running in the background with these ids (null: all of them), shown on the current task. A safe point:
        /// paused meanwhile ('Pause scene', 'Close'...).
        /// </summary>
        internal void WaitForBackgroundRuns(IEnumerable<string> ids)
        {
            var wanted = ids == null ? null : new HashSet<string>(ids, StringComparer.Ordinal);
            var node = TaskScope.Current;
            string shown = null;
            while (true)
            {
                BackgroundRun running;
                lock (r_backgroundRuns)
                    running = r_backgroundRuns.FirstOrDefault(r => !r.Task.IsCompleted && (wanted == null || wanted.Contains(r.Worker.Id)));
                if (running == null)
                    break;

                PauseIfClosing();
                var reason = $"waiting for {running.Worker.TypeAndId} (in the background)";
                if (reason != shown)
                {
                    node.SetState(TaskState.WaitingForLock, reason);
                    shown = reason;
                }
                // (without throwing: what went wrong is on its node)
                ((IAsyncResult)running.Task).AsyncWaitHandle.WaitOne(250);
            }
            if (shown != null)
                node.SetState(TaskState.Running);
            SaveIfRequestedByBackground();
        }

        /// <summary>
        /// The end of the scene (finished or not): its steps still in the background are stopped and waited for. A 'Reload' (or 'Redo
        /// this step'): not stopped, they end at their next safe point (ex. the video processing: the part in progress is finished, an
        /// encoding of 20 minutes isn't thrown away); then the scene is started again.
        /// </summary>
        internal void StopBackgroundRuns()
        {
            BackgroundRun[] runs;
            lock (r_backgroundRuns)
                runs = r_backgroundRuns.ToArray();
            if (!IsRestartRequested)
            {
                foreach (var run in runs)
                    run.Cancellation.Cancel();
            }
            foreach (var run in runs)
            {
                try { run.Task.Wait(); } catch (AggregateException) { }
            }
            lock (r_backgroundRuns)
            {
                r_backgroundRuns.Clear();
                // (the watch of SceneEndToken: not needed anymore, the scene ended)
                m_sceneEndWatch?.Dispose();
                m_sceneEndWatch = null;
            }
            try { SaveIfRequestedByBackground(); } catch (Exception ex) { WriteError($"Can't save the .wipsubtitles: {ex.Message}"); }
        }

        /// <summary>A safe point of a step in the background: paused there like the scene ('Pause scene', 'Close'...), not counted on its own for 'Close'.</summary>
        private void PauseBackgroundAtSafePoint(BackgroundRun run, bool beforePaidRequest)
        {
            // (the scene ended: OperationCanceledException; a 'Reload': SceneRestartException, see SubtitleWorker)
            if (run.IsCancelRequested)
                throw new OperationCanceledException("The scene ends: the step in the background is stopped.");
            ThrowIfRestartRequested();
            var reason = this.Output.GetPauseAtSafePointReason(this.SceneNodeId, beforePaidRequest);
            if (reason == null)
                return;
            run.IsAtSafePoint = true;
            try
            {
                string shown = null;
                while ((reason = this.Output.GetPauseAtSafePointReason(this.SceneNodeId, beforePaidRequest)) != null)
                {
                    if (run.IsCancelRequested)
                        throw new OperationCanceledException("The scene ends: the step in the background is stopped.");
                    ThrowIfRestartRequested();
                    if (reason != shown)
                    {
                        run.Node.SetState(TaskState.WaitingForLock, reason);
                        shown = reason;
                    }
                    Thread.Sleep(250);
                }
            }
            finally
            {
                run.IsAtSafePoint = false;
            }
            run.Node.SetState(TaskState.Running);
        }

        internal void ThrowIfRestartRequested()
        {
            if (IsRestartRequested)
            {
                throw new SceneRestartException();
            }
        }

        /// <summary>
        /// 'Reload' / 'Redo this step': the scene ends to be started again, at its next safe point (an AI request sent: once its response
        /// is saved; a video part or Whisper in progress: once it's done; the preparation of a request: right away).
        /// </summary>
        internal bool IsRestartRequested => this.SceneNodeId is int sceneNodeId && this.Output.IsSceneRestartRequested(sceneNodeId);

        private CancellationTokenSource m_sceneEnd;
        private Timer m_sceneEndWatch;

        /// <summary>
        /// Cancelled when the scene must end (a restart asked: 'Reload', 'Redo this step'; a step in the background: the scene ended):
        /// ex. to stop waiting for a lock (see ResourceLock.Acquire).
        /// </summary>
        internal CancellationToken SceneEndToken
        {
            get
            {
                lock (r_backgroundRuns)
                {
                    if (m_sceneEnd == null)
                    {
                        m_sceneEnd = new CancellationTokenSource();
                        m_sceneEndWatch = new Timer(_ =>
                        {
                            try { if (IsRestartRequested && !m_sceneEnd.IsCancellationRequested) m_sceneEnd.Cancel(); } catch (ObjectDisposedException) { }
                        }, null, 250, 250);
                    }
                    var background = BackgroundCancellation;
                    return background.CanBeCanceled
                        ? CancellationTokenSource.CreateLinkedTokenSource(m_sceneEnd.Token, background).Token
                        : m_sceneEnd.Token;
                }
            }
        }

        /// <summary>
        /// Takes a lock, the wait ended when the scene must end (see SceneEndToken): a restart asked ('Reload') => SceneRestartException
        /// (the scene is started again, not an error); a step in the background whose scene ended => OperationCanceledException.
        /// cancellable: the Stop of the current task also ends the wait (UserStoppedWorkerException).
        /// For the work that costs nothing (see PauseFreeWorkIfRequested): 'Pause scene' / 'Pause all' while it waits => it stays in
        /// the queue but doesn't take the lock (the next scene gets it), shown paused.
        /// endOnRestart false: a 'Reload' doesn't end the wait (ex. ffmpeg / Whisper paused in the middle of their work: finished first).
        /// </summary>
        internal IDisposable AcquireUntilSceneEnds(ResourceLock resourceLock, string description, bool cancellable = false, bool endOnRestart = true)
        {
            try
            {
                return resourceLock.Acquire(description, cancellable, endOnRestart ? this.SceneEndToken : this.BackgroundCancellation, () => this.Output.GetFreeWorkPauseReason(this.SceneNodeId));
            }
            catch (OperationCanceledException) when (IsRestartRequested)
            {
                throw new SceneRestartException();
            }
        }

        /// <summary>
        /// The work that costs nothing (ffmpeg, Whisper, the preparation of a request), at a point where it can wait: 'Pause scene' / 'Pause
        /// all' (not 'Close', see IUserOutput.GetFreeWorkPauseReason) pause it here, right away: suspend (ex. the program suspended), then
        /// releaseLocks (ex. 'ENC': the other scenes go on), the node shown paused; resumed: reacquireLocks (can wait: another scene took
        /// them; stopped by shouldStop / the end of the scene, see SceneEndToken), then resume. Returns false when it must stop instead
        /// (shouldStop, or a restart asked: the caller ends its work, ex. the program killed); true: it goes on.
        /// stopOnRestart false: a restart asked ('Reload') doesn't stop it (ex. a video part, Whisper: finished first, it stays paused until
        /// resumed).
        /// </summary>
        internal bool PauseFreeWorkIfRequested(ITaskNode node, Action suspend, Action resume, Action releaseLocks, Action reacquireLocks, Func<bool> shouldStop, bool stopOnRestart = true)
        {
            bool MustStop() => shouldStop() || (stopOnRestart && IsRestartRequested);
            var reason = this.Output.GetFreeWorkPauseReason(this.SceneNodeId);
            if (reason == null)
                return true;
            if (MustStop())
                return false;

            suspend?.Invoke();
            var isSuspended = true;
            releaseLocks?.Invoke();
            try
            {
                string shown = null;
                while ((reason = this.Output.GetFreeWorkPauseReason(this.SceneNodeId)) != null)
                {
                    if (MustStop())
                        return false;
                    if (reason != shown)
                    {
                        node.SetState(TaskState.WaitingForLock, "⏸ " + reason);
                        shown = reason;
                    }
                    Thread.Sleep(250);
                }
                if (MustStop())
                    return false;
                // (the locks taken back first: the work goes on only when it has them again)
                node.SetState(TaskState.Running);
                reacquireLocks?.Invoke();
                if (MustStop())
                    return false;
                resume?.Invoke();
                isSuspended = false;
                return true;
            }
            finally
            {
                // (stopped while suspended: the caller ends the program (a suspended process can be killed); nothing else to undo)
                if (isSuspended)
                    node.SetState(TaskState.Running);
            }
        }

        /// <summary>The workers that could not run yet (prerequisites not met). A blocked scene can be checked again ('Rescan' in the web UI).</summary>
        public List<string> BlockedWorkers { get; } = new List<string>();

        internal void AddBlockedWorker(string workerName)
        {
            lock (this.BlockedWorkers)
            {
                this.BlockedWorkers.Add(workerName);
            }
        }

        internal void AddUserTodo(string message)
        {
            lock (this.UserTodoList)
            {
                this.UserTodoList.Add(this.Prefix + message);
            }
        }

        // ---- Task tree (shown in the web UI) ----

        /// <summary>Starts a sub-task of the current task. Dispose it when done.</summary>
        internal ITaskNode BeginTask(string kind, string name)
        {
            var node = TaskScope.Current.AddPendingChild(kind, name);
            node.Start();
            return node;
        }

        /// <summary>Starts a step of the current task (even an instant one: the tree then shows every step that was done). Dispose it when done.</summary>
        internal ITaskNode BeginStep(string name) => BeginTask("Step", name);

        /// <summary>Runs a step: completed when the work returns, Failed on an exception, Cancelled when stopped by the user.</summary>
        internal T RunStep<T>(string name, Func<ITaskNode, T> work)
        {
            using var node = BeginStep(name);
            try
            {
                return work(node);
            }
            catch (UserStoppedWorkerException)
            {
                node.SetState(TaskState.Cancelled, "stopped by the user");
                throw;
            }
            catch (Exception ex)
            {
                // Not Fail(): the error is already logged where it happened (an error line on each nested step would count it many times)
                node.SetState(TaskState.Failed, ex.Message);
                throw;
            }
        }

        /// <inheritdoc cref="RunStep{T}(string, Func{ITaskNode, T})"/>
        internal void RunStep(string name, Action<ITaskNode> work)
        {
            RunStep<object>(name, node => { work(node); return null; });
        }

        /// <summary>
        /// Creates a step that will run in the background, beside the current work. It is NOT started:
        /// the background code must call Start() and Dispose() on it itself (so the 'current task' of the main work is not changed).
        /// </summary>
        internal ITaskNode PlanBackgroundStep(string name)
        {
            return TaskScope.Current.AddPendingChild("Background", name, isBackground: true);
        }

        /// <summary>Shows a worker as 'pending' in the task tree, until it is started with <see cref="BeginWorkerTask"/>.</summary>
        internal void PlanWorkerTask(object worker, string name)
        {
            r_plannedNodes[worker] = TaskScope.Current.AddPendingChild("Worker", name);
        }

        /// <summary>The node planned for a worker by <see cref="PlanWorkerTask"/> (until it's started), or null.</summary>
        internal ITaskNode GetPlannedWorkerTask(object worker) => r_plannedNodes.TryGetValue(worker, out var node) ? node : null;

        internal ITaskNode BeginWorkerTask(object worker, string name)
        {
            if (r_plannedNodes.Remove(worker, out var planned))
            {
                planned.Start();
                return planned;
            }
            return BeginTask("Worker", name);
        }

        internal void WriteStream(string text) => this.Output.WriteStream(text);

        internal void WriteStreamLine(string text = "") => this.Output.WriteStreamLine(text);

        /// <summary>True once each time the user asks to stop what is currently done ('Stop' button of the task in the web UI).</summary>
        /// <remarks>In the background: also when the scene ends (see StopBackgroundRuns).</remarks>
        internal bool PollStopRequest()
            => this.Output.PollStopRequest() || rs_currentBackgroundRun.Value?.IsCancelRequested == true;

        /// <summary>The id that an id really is: for the name given by a choice, the track of the choice made (see <see cref="Processors.Choice"/>), or the id itself.</summary>
        internal string ResolveSourceId(string id) => Processors.Choice.Resolve(this.Config, id);

        /// <summary>The transcription / translation with this id (an alias: its source), finished or not; null when there is none (yet).</summary>
        internal TimedItemWithMetadataCollection FindSource(string id)
        {
            if (this.WIP == null || id == null)
                return null;
            var resolvedId = ResolveSourceId(id);
            return this.WIP.Tracks.FirstOrDefault(t => t.Id == resolvedId);
        }

        /// <summary>Only one prompt/dialog at a time (the others wait, and show as 'waiting for user'). The wait can be cancelled in --ui mode.</summary>
        internal IDisposable EnterUserInteraction(string description)
        {
            return this.Locks.UserInteraction.Acquire(description, cancellable: true);
        }

        /// <summary>Only one process using the local machine (local transcription tool, local AI server) at a time. (The ffmpeg work has its own, finer limits: see SharedLocks.)</summary>
        internal IDisposable UseLocalResource(string description)
        {
            return this.Locks.LocalResource.Acquire(description);
        }

        internal string GetPotentialVerboseFilePath(string suffixe, DateTime? processStartTime = null)
        {
            Directory.CreateDirectory(this.WIP.BackupFolder);
            return processStartTime == null
                ? Path.Combine(
                    this.WIP.BackupFolder,
                    suffixe)
                : Path.Combine(
                        this.WIP.BackupFolder,
                        processStartTime.Value.ToString("yyyyMMddHHmmss") + "_" + suffixe);
        }

        /// <remarks>Only with --verbose. The web UI shows them in the 'Files' tab of the scene (see Infra.SceneFilesView).</remarks>
        internal void CreateVerboseTextFile(string suffixe, string content, DateTime? processStartTime = null)
        {
            if (IsVerbose)
            {
                File.WriteAllText(
                    GetPotentialVerboseFilePath(suffixe, processStartTime),
                    content,
                    Encoding.UTF8);
            }
        }

        internal void CreateVerboseBinaryFile(string suffixe, byte[] content, DateTime? processStartTime = null)
        {
            if (IsVerbose)
            {
                File.WriteAllBytes(
                    GetPotentialVerboseFilePath(suffixe, processStartTime),
                    content);
            }
        }

        internal void SoftDelete(string fullpath)
        {
            if (File.Exists(fullpath))
            {
                Directory.CreateDirectory(this.WIP.BackupFolder);
                var crc = ComputeFileHash(fullpath);

                var targetPath = Path.Combine(
                        this.WIP.BackupFolder,
                        $"{Path.GetFileNameWithoutExtension(fullpath)}-{crc}{Path.GetExtension(fullpath)}");
                if (File.Exists(targetPath))
                {
                    File.Delete(fullpath);
                }
                else
                {
                    File.Move(fullpath, targetPath);
                }
            }
        }

        static private string ComputeFileHash(string filePath)
        {
            using FileStream stream = File.OpenRead(filePath);
            using SHA256 sha256 = SHA256.Create();
            byte[] hashBytes = sha256.ComputeHash(stream);
            return BitConverter.ToString(hashBytes).Replace("-", "").Substring(0, 12).ToLower();
        }
    }
}