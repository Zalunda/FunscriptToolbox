using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Progress;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Net.Http;
using System.Threading;
using System.Text.RegularExpressions;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    public abstract class AIEngineAPI : AIEngine
    {
        [JsonIgnore]
        public abstract string ToolName { get; }

        public bool IsAPIKeyAvailableIfNeeded(SubtitleGeneratorContext context) => (this.APIKeyName == null || !string.IsNullOrEmpty(context.GetPrivateConfig(this.APIKeyName)));

        /// <summary>(the engine of the step: its API key is needed, see AIEngine.ThrowIfNeedsUser; its lock must exist, see GetLocalResourceLock)</summary>
        public override void ThrowIfNeedsUser(SubtitleGeneratorContext context)
        {
            GetLocalResourceLock(context);
            if (!IsAPIKeyAvailableIfNeeded(context))
                throw context.CreateNeedsAnyPrivateConfig(new[] { this.APIKeyName });
        }

        [ConfigDoc("The root address of the API (ex. \"https://generativelanguage.googleapis.com/v1beta\", \"https://api.poe.com/v1\", \"http://localhost:10000/v1\" for a local server).")]
        [JsonProperty(Order = 10, Required = Required.Always)]
        public string BaseAddress { get; set; } = "http://localhost:10000";

        [ConfigDoc("The name of the model, as the provider writes it (ex. \"gemini-2.5-pro\", \"claude-opus-5\", \"GPT-5\" on Poe).")]
        [JsonProperty(Order = 11, Required = Required.Always)]
        public string Model { get; set; }

        [ConfigDoc("Checks that the answer comes from the model asked for (an error otherwise).",
            Advice = "Useful with a local server (ex. LM Studio), which can answer with another model than the one asked for.")]
        [JsonProperty(Order = 12)]
        public bool ValidateModelNameInResponse { get; set; } = false;

        [ConfigDoc("The name of the API key in the '.private.config' next to the main configuration (ex. \"APIKeyGemini\"). null: no key (ex. a local server).\n" +
            "When the key is not in the private config, an AIEngineCollection skips this engine.")]
        [JsonProperty(Order = 13)]
        public string APIKeyName { get; set; }

        [ConfigDoc("JSON added as is to the body of each request: the settings of the provider that have no setting here (ex. Google: \"safetySettings\", \"generationConfig\" with \"thinkingConfig\" / \"mediaResolution\"; " +
            "Anthropic: \"max_tokens\" (required), \"thinking\"; Poe: \"extra_body\").",
            Advice = "See the API documentation of the provider for the names. Google: \"temperature\" / \"maxOutputTokens\" must be inside \"generationConfig\" (at the top level, the request is rejected).")]
        [JsonProperty(Order = 14, TypeNameHandling = TypeNameHandling.None)]
        public ExpandoObject RequestBodyExtension { get; set; }

        [ConfigDoc("How long to wait for the answer of one request (not used for the wait of a batch, see UseBatchMode).")]
        [JsonProperty(Order = 15)]
        public TimeSpan TimeOut { get; set; } = TimeSpan.FromMinutes(15);

        [ConfigDoc("The price of 1 million input tokens ($), for the costs shown in the web UI and in the .cost.txt. Only an estimate: the real bill is the one of the provider.",
            Advice = "Take the price on the page of the provider (with Poe, the price of the vendor is a good approximation). The batch discount is applied by UseBatchModeSaving: put the normal price here.")]
        [JsonProperty(Order = 16)]
        public double EstimatedCostPerInputMillionTokens { get; set; } = 0.0;

        [ConfigDoc("The price of 1 million output tokens ($), thinking tokens included. Only an estimate (see EstimatedCostPerInputMillionTokens).")]
        [JsonProperty(Order = 17)]
        public double EstimatedCostPerOutputMillionTokens { get; set; } = 0.0;

        public double GetInputCost(int nbTokens) => (double)nbTokens / 1_000_000 * EstimatedCostPerInputMillionTokens * CostSaving;
        public double GetOutputCost(int nbTokens) => (double)nbTokens / 1_000_000 * EstimatedCostPerOutputMillionTokens * CostSaving;

        [JsonIgnore]
        protected virtual double CostSaving => 1.0;

        [ConfigDoc("The engine is an AI server of your own (ex. LM Studio, on this computer or another one): free, and its requests take a lock, all the scenes " +
            "together (one at a time by default). The lock: LocalResourceLock.",
            Advice = "true for a server of your own; false for an online API.")]
        [JsonProperty(Order = 19)]
        public bool UseLocalResourceLock { get; set; } = false;

        [ConfigDoc("With UseLocalResourceLock: the lock its requests take. Empty: 'GPU', the GPU of this computer (shared with Purfview whisper). " +
            "Otherwise a lock of your own, from 'GlobalShared.CustomLocks' of the main configuration (ex. \"GPU2\": a server on another computer, with its own GPU: " +
            "its requests don't wait for Whisper anymore).",
            Advice = "Empty when the server runs on this computer. Another computer: a lock of GlobalShared.CustomLocks, its number = how many requests that GPU takes at the same time.")]
        [JsonProperty(Order = 20)]
        public string LocalResourceLock { get; set; }

        /// <summary>(see AIEngine.IsFree) An engine on this computer (UseLocalResourceLock), like the 'Stop' of its requests without warning.</summary>
        internal override bool IsFree => this.UseLocalResourceLock;

        /// <summary>
        /// The lock of its requests (UseLocalResourceLock, LocalResourceLock; null: none). A LocalResourceLock without UseLocalResourceLock, or
        /// a lock that doesn't exist: a configuration error (see ThrowIfNeedsUser: checked before the step prepares its requests).
        /// </summary>
        internal ResourceLock GetLocalResourceLock(SubtitleGeneratorContext context)
        {
            if (!this.UseLocalResourceLock)
            {
                if (!string.IsNullOrWhiteSpace(this.LocalResourceLock))
                    throw new Exception($"The AI engine '{EngineIdentifier}' has \"LocalResourceLock\": \"{this.LocalResourceLock}\" but not \"UseLocalResourceLock\": true (its requests would take no lock). Set both, or remove LocalResourceLock.");
                return null;
            }
            return context.Locks.GetLockOfAIEngine(this.LocalResourceLock, $"'{EngineIdentifier}'");
        }

        /// <remarks>Called by each engine at the start of its requests (Execute, Transcribe): also where the request shows its engine.</remarks>
        protected IDisposable AcquireLocalResourceLockIfNeeded(SubtitleGeneratorContext context)
        {
            ShowOnRequestNode();
            return GetLocalResourceLock(context)?.Acquire($"AI engine '{EngineIdentifier}'"); // 'using' accepts null
        }

        [ConfigDoc("Debug: waits for a confirmation in the web UI before sending each request (the prompt is shown).",
            Advice = "Leave false, except to look at a request before paying for it.")]
        [JsonProperty(Order = 21)]
        public bool PauseBeforeSendingRequest { get; set; } = false;
        [ConfigDoc("Debug: waits for a confirmation in the web UI before saving each answer.",
            Advice = "Leave false.")]
        [JsonProperty(Order = 22)]
        public bool PauseBeforeSavingResponse { get; set; } = false;

        /// <summary>
        /// A free request that checks an API key (ex. the list of the models of the provider), sent with the key the way this engine sends
        /// it ('Getting started' of the web UI, see SetupAssistant.TestKey). null: the provider has no such request.
        /// </summary>
        internal virtual HttpRequestMessage CreateKeyCheckRequest(string key) => null;

        /// <summary>BaseAddress, ending with '/' (the relative paths of the requests are added to it).</summary>
        protected Uri BaseUri => new Uri(this.BaseAddress.EndsWith("/") ? this.BaseAddress : this.BaseAddress + "/");

        /// <summary>
        /// The line of the request in the web UI shows the engine that sends it (see ITaskNode.SetEngine): its model and its provider, ex.
        /// "gemini-4-neon · Google API (batch)", "GPT-5 · Poe" (in a collection: the engine actually used, not the first one).
        /// </summary>
        private void ShowOnRequestNode()
        {
            var host = Uri.TryCreate(this.BaseAddress ?? "", UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : "";
            var provider =
                host.EndsWith("googleapis.com") ? "Google API"
                : host.EndsWith("poe.com") ? "Poe"
                : host.EndsWith("anthropic.com") ? "Anthropic"
                : host.EndsWith("openai.com") ? "OpenAI"
                : this.UseLocalResourceLock || host == "localhost" || host == "127.0.0.1" ? "local"
                : host;
            var mode = this.EngineIdentifier.EndsWith("+Batch", StringComparison.Ordinal) ? " (batch)" : "";
            TaskScope.Current?.SetEngine($"{this.Model} · {provider}{mode}");
        }

        [JsonIgnore]
        public string EngineIdentifierWithoutModel => $"{BaseAddress}|{APIKeyName}";
        [JsonIgnore]
        public virtual string EngineIdentifier => $"{EngineIdentifierWithoutModel}|{Model}";

        protected dynamic CreateRequestBodyWithExtension()
        {
            dynamic requestBody = new ExpandoObject();
            requestBody = Merge(requestBody, this.RequestBodyExtension);
            return requestBody;
        }

        private static dynamic Merge(ExpandoObject item1, ExpandoObject item2)
        {
            if (item2 == null) return item1 ?? new ExpandoObject();
            if (item1 == null) return item2;

            var result = new ExpandoObject();
            var d = result as IDictionary<string, object>;

            foreach (var pair in (IDictionary<string, object>)item1)
            {
                d[pair.Key] = pair.Value;
            }
            foreach (var pair in (IDictionary<string, object>)item2)
            {
                // Recursive merge for nested objects (e.g. generationConfig)
                if (d.TryGetValue(pair.Key, out var existingVal)
                    && existingVal is ExpandoObject expando1
                    && pair.Value is ExpandoObject expando2)
                {
                    d[pair.Key] = Merge(expando1, expando2);
                }
                else
                {
                    d[pair.Key] = pair.Value;
                }
            }

            return result;
        }

        private static Regex rs_timeRegex = new Regex(@"(?<Grab>\""(StartTime|EndTime)\"":\s*\""(?<Time>[^\""]*))\""", RegexOptions.Compiled);

        protected string AddRealTime(SubtitleGeneratorContext context, TimeSpan startOffset, string assistantMessage)
        {
            return rs_timeRegex.Replace(
                assistantMessage,
                match =>
                {
                    try
                    {
                        var grab = match.Groups["Grab"].Value;
                        var requestSpecificTime = TimeSpanExtensions.FlexibleTimeSpanParse(
                            match.Groups["Time"].Value);
                        var globalTime = startOffset + requestSpecificTime;
                        return context.WIP.TimelineMap.IsMultipart
                            ? $"{grab} [{context.WIP.TimelineMap.ConvertToPartSpecificFileIndexAndTime(globalTime)}]\""
                            : $"{grab}\"";
                    }
                    catch (Exception)
                    {
                        return match.Value;
                    }
                });
        }

        /// <summary>'Stop now' on an AI request: shown to the user, to confirm (the engines can change it, ex. a batch still queued: null).</summary>
        internal const string StopNowCostWarning =
            "The request was already sent to the AI: what it already processed may still be billed (the tokens of the request, and what was generated so far), "
            + "and the response is lost.\n\n'Pause after this request' keeps the response (and its cost) and pauses the scene right after ('Resume scene' to continue).";

        /// <summary>The hint of the 'Stop now' button of an AI request.</summary>
        internal const string StopNowHint = "Stops right away: a streaming/normal request is aborted (the response is lost), a batch is cancelled on the server.";

        /// <summary>
        /// The task of an AI request sent: 'Pause after this request', 'Stop now' with the warning of its cost. An engine on this computer
        /// (UseLocalResourceLock): it costs nothing, its 'Stop' without warning and a 'Reload' without asking (see Progress.ITaskNode.SetFreeWork).
        /// </summary>
        internal static void SetUpRequestNode(Progress.ITaskNode requestNode, AIEngine engine)
        {
            requestNode.SetCancellable(StopNowHint);
            requestNode.SetPauseAfterSupported();
            if (engine is AIEngineAPI api && api.UseLocalResourceLock)
                requestNode.SetFreeWork();
            else
                requestNode.SetStopNowWarning(StopNowCostWarning);
        }

        /// <summary>
        /// Lets the user stop a request that is not a batch (streaming/normal), by clicking 'Stop'
        /// on its task. Aborts the connection (disposing the response is what unblocks a pending read).
        /// Batch requests handle the stop request themselves in their polling loop (they must not be used with this).
        /// </summary>
        protected T RunStoppable<T>(SubtitleGeneratorContext context, HttpClient client, Func<T> work)
        {
            using var watcher = new StopWatcher(context, client);
            try
            {
                var result = work();
                if (watcher.Stopped)
                {
                    throw new UserStoppedWorkerException();
                }
                return result;
            }
            catch (Exception) when (watcher.Stopped)
            {
                // The abort made the pending read/send fail: that's the stop, not an error.
                throw new UserStoppedWorkerException();
            }
        }

        /// <summary>A wait inside <see cref="RunStoppable"/> (ex. before trying a request again): 'Stop now' ends it right away.</summary>
        protected static void WaitStoppable(TimeSpan delay, Action<TimeSpan> onRemaining = null)
        {
            var end = DateTime.UtcNow + delay;
            while (DateTime.UtcNow < end)
            {
                if (StopWatcher.Current?.Stopped == true)
                {
                    throw new UserStoppedWorkerException();
                }
                onRemaining?.Invoke(end - DateTime.UtcNow);
                Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(1000, Math.Max(1, (end - DateTime.UtcNow).TotalMilliseconds))));
            }
        }

        /// <summary>Gives the response to abort if the user asks to stop (see <see cref="RunStoppable"/>).</summary>
        protected static void AttachToStopWatcher(HttpResponseMessage response)
        {
            StopWatcher.Current?.Attach(response);
        }

        private sealed class StopWatcher : IDisposable
        {
            private static readonly AsyncLocal<StopWatcher> rs_current = new AsyncLocal<StopWatcher>();
            public static StopWatcher Current => rs_current.Value;

            private readonly HttpClient r_client;
            private readonly Timer r_timer;
            private HttpResponseMessage m_response;
            private volatile bool m_stopped;

            public bool Stopped => m_stopped;

            public StopWatcher(SubtitleGeneratorContext context, HttpClient client)
            {
                r_client = client;
                rs_current.Value = this;
                // (the timer keeps the current task of this thread, so the poll finds the Stop button of the right task)
                r_timer = new Timer(_ =>
                {
                    if (!m_stopped && context.PollStopRequest())
                    {
                        Stop();
                    }
                }, null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
            }

            public void Attach(HttpResponseMessage response)
            {
                m_response = response;
                if (m_stopped)
                {
                    TryDispose(response);
                }
            }

            private void Stop()
            {
                m_stopped = true;
                try { r_client.CancelPendingRequests(); } catch { }
                TryDispose(m_response);
            }

            private static void TryDispose(HttpResponseMessage response)
            {
                try { response?.Dispose(); } catch { }
            }

            public void Dispose()
            {
                r_timer.Dispose();
                rs_current.Value = null;
            }
        }

        protected void PauseIfEnabled(SubtitleGeneratorContext context, bool isEnabled, string content = null)
        {
            if (!isEnabled)
                return;

            using (context.EnterUserInteraction("Paused"))
            {
                var answer = context.Output.Ask(new UserPrompt
                {
                    Title = "Paused (PauseBeforeSendingRequest / PauseBeforeSavingResponse)",
                    Message = content,
                    Choices = new[] { "Continue", "Stop this worker" }
                });
                if (answer.Choice != "Continue")
                {
                    throw new UserStoppedWorkerException();
                }
            }
        }

    }
}