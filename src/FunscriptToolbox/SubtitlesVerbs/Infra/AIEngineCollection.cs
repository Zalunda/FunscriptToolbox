using Newtonsoft.Json;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    [ConfigDoc("A list of engines tried in order: when one fails (no quota left, service unavailable, no API key...), the next one is used (ex. Google first, then Poe).")]
    public sealed class AIEngineCollection : AIEngine
    {
        private static readonly ConcurrentDictionary<string, SkippedEngineInfo> s_skippedEngines =
            new ConcurrentDictionary<string, SkippedEngineInfo>();

        [ConfigDoc("The engines, in order of preference (usually { \"$ref\": \"<id>\" }): the first one that is enabled and has its API key is used; when it fails (no quota left, service unavailable...), the next one.",
            Advice = "Change the order to use another provider first (ex. put the Poe engine first to use your Poe points first).")]
        [JsonProperty(Order = 10, Required = Required.Always)]
        public List<AIEngineAPI> Engines { get; set; } = new List<AIEngineAPI>();

        [ConfigDoc("When an engine says that its quota is used (HTTP 429), the request goes to the next engine anyway. " +
            "true: the engine is also skipped for the next requests (all the scenes), for QuotasUsedRetryDelay. false: it's tried again on the next request.",
            Advice = "true: a quota used up usually stays used for a while (no time lost on requests that will fail).")]
        [JsonProperty(Order = 11)]
        public bool SkipOnQuotasUsed { get; set; } = true;

        [ConfigDoc("When an engine is unavailable (HTTP 503...), the request goes to the next engine anyway. " +
            "true: the engine is also skipped for the next requests (all the scenes), for ServiceUnavailableRetryDelay. false: it's tried again on the next request.",
            Advice = "false when the engines after it are more expensive: an outage is often short.")]
        [JsonProperty(Order = 12)]
        public bool SkipOnServiceUnavailable { get; set; } = true;

        [ConfigDoc("How long an unavailable engine is skipped (see SkipOnServiceUnavailable).")]
        [JsonProperty(Order = 13)]
        public TimeSpan ServiceUnavailableRetryDelay { get; set; } = TimeSpan.FromMinutes(2);

        [ConfigDoc("How long an engine without quota is skipped (see SkipOnQuotasUsed).")]
        [JsonProperty(Order = 14)]
        public TimeSpan QuotasUsedRetryDelay { get; set; } = TimeSpan.FromHours(1);

        /// <summary>
        /// (see AIEngine.ThrowIfNeedsUser) None of the enabled engines has its API key: the user is asked for them (at least one, in their
        /// order), like Execute does when none could run. One with its key is enough, even if it's skipped for a while (a quota used...):
        /// Execute decides. No engine enabled: nothing here (Execute says it). The lock of each enabled engine must exist (a configuration error).
        /// </summary>
        public override void ThrowIfNeedsUser(SubtitleGeneratorContext context)
        {
            var enabled = (Engines ?? new List<AIEngineAPI>()).Where(e => e != null && e.Enabled).ToArray();
            foreach (var engine in enabled)
                engine.GetLocalResourceLock(context);
            if (enabled.Length == 0 || enabled.Any(e => e.IsAPIKeyAvailableIfNeeded(context)))
                return;
            throw context.CreateNeedsAnyPrivateConfig(enabled.Select(e => e.APIKeyName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }

        /// <summary>(see AIEngine.CanSendSeveralRequests) Only when all its enabled engines can: the requests can go to any of them.</summary>
        internal override bool CanSendSeveralRequests
        {
            get
            {
                var enabled = (Engines ?? new List<AIEngineAPI>()).Where(e => e != null && e.Enabled).ToArray();
                return enabled.Length > 0 && enabled.All(e => e.CanSendSeveralRequests);
            }
        }

        /// <summary>(see AIEngine.IsFree) Only when all its enabled engines are free: a request can go to any of them.</summary>
        internal override bool IsFree
        {
            get
            {
                var enabled = (Engines ?? new List<AIEngineAPI>()).Where(e => e != null && e.Enabled).ToArray();
                return enabled.Length > 0 && enabled.All(e => e.IsFree);
            }
        }

        public override AIResponse[] Execute(
            SubtitleGeneratorContext context,
            AIRequest[] requests)
        {
            if (Engines == null || Engines.Count == 0)
            {
                throw new InvalidOperationException("AIEngineCollection has no engines configured.");
            }

            var exceptions = new List<Exception>();
            var now = DateTime.UtcNow;
            var missingAPIKeyNames = new List<string>();   // (the engines skipped because their API key is not set, in their order)

            foreach (var engine in Engines)
            {
                var engineId = engine.EngineIdentifierWithoutModel;

                // Check if this engine should be skipped
                if (s_skippedEngines.TryGetValue(engineId, out var skipInfo))
                {
                    if (now < skipInfo.SkipUntil)
                    {
                        var remainingTime = skipInfo.SkipUntil - now;
                        context.WriteInfo($"Skipping engine '{engineId}' due to {skipInfo.ErrorType}. " +
                            $"Will retry in {remainingTime.TotalMinutes:F1} minutes.");
                        continue;
                    }
                    else
                    {
                        // Retry delay has passed, remove from skipped list
                        s_skippedEngines.TryRemove(engineId, out _);
                        context.WriteInfo($"Retry delay passed for engine '{engineId}'. Attempting to use it again.");
                    }
                }

                if (!engine.Enabled)
                {
                    context.WriteInfo($"Skipping engine '{engineId}' because it's disabled.");
                    continue;
                }
                if (!engine.IsAPIKeyAvailableIfNeeded(context))
                {
                    context.WriteInfo($"Skipping engine '{engineId}' because it's disabled (API key not set).");
                    if (!missingAPIKeyNames.Contains(engine.APIKeyName, StringComparer.OrdinalIgnoreCase))
                        missingAPIKeyNames.Add(engine.APIKeyName);
                    continue;
                }

                try
                {
                    context.WriteInfo($"Attempting to use engine: {engine.BaseAddress}, Model: {engine.Model}");
                    var responses = engine.Execute(context, requests);

                    // Success - make sure engine is not in skipped list
                    s_skippedEngines.TryRemove(engineId, out _);

                    return responses;
                }
                catch (AIEngineAPIException ex)
                {
                    exceptions.Add(ex);
                    context.WriteInfo($"Engine '{engineId}' failed with {ex.ErrorType}: {ex.Message}");

                    bool shouldSkip = false;
                    TimeSpan retryDelay = TimeSpan.Zero;

                    switch (ex.ErrorType)
                    {
                        case AIEngineErrorType.QuotasUsed:
                            if (SkipOnQuotasUsed)
                            {
                                shouldSkip = true;
                                retryDelay = QuotasUsedRetryDelay;
                            }
                            break;
                        case AIEngineErrorType.ServiceUnavailable:
                            if (SkipOnServiceUnavailable)
                            {
                                shouldSkip = true;
                                retryDelay = ServiceUnavailableRetryDelay;
                            }
                            break;
                        case AIEngineErrorType.KeyRefused:
                            // (its key is refused: the next engine (another key) is tried; none works: the user is asked for this key)
                            break;
                        default:
                            throw;
                    }

                    if (shouldSkip && retryDelay > TimeSpan.Zero)
                    {
                        var skipUntil = DateTime.UtcNow + retryDelay;
                        s_skippedEngines[engineId] = new SkippedEngineInfo(ex.ErrorType, skipUntil, ex.Message);
                        context.WriteInfo($"Engine '{engineId}' will be skipped until {skipUntil:u} ({retryDelay.TotalMinutes:F1} minutes).");
                    }

                    // Continue to next engine
                    continue;
                }
            }

            // All engines failed
            if (exceptions.Count == 0)
            {
                // (none could run, at least one only because its API key is not set: the user is asked for them, 'needs you'; one is enough)
                if (missingAPIKeyNames.Count > 0)
                {
                    throw context.CreateNeedsAnyPrivateConfig(missingAPIKeyNames);
                }
                throw new AIEngineAPIException($"All engines are disabled/skipped.");
            }
            if (exceptions.Count == 1)
            {
                throw exceptions[0];
            }
            // (a key refused among the errors: that one, the user can fix it, see AIEngineAPIException.AsKeyRefused)
            var keyRefused = exceptions.OfType<AIEngineAPIException>().FirstOrDefault(e => e.ErrorType == AIEngineErrorType.KeyRefused);
            if (keyRefused != null)
            {
                throw keyRefused;
            }

            var allEnginesFailed = new AggregateException(
                $"All {Engines.Count} engines in the collection failed.",
                exceptions);
            throw new AIEngineAPIException(
                $"All engines failed. Errors: {string.Join("; ", exceptions.Select(e => e.Message))}",
                allEnginesFailed,
                AIEngineErrorType.Other);
        }

        private class SkippedEngineInfo
        {
            public AIEngineErrorType ErrorType { get; }
            public DateTime SkipUntil { get; }
            public string LastErrorMessage { get; }

            public SkippedEngineInfo(AIEngineErrorType errorType, DateTime skipUntil, string lastErrorMessage)
            {
                ErrorType = errorType;
                SkipUntil = skipUntil;
                LastErrorMessage = lastErrorMessage;
            }
        }
    }
}