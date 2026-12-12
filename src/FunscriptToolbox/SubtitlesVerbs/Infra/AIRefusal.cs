using FunscriptToolbox.SubtitlesVerbs.Progress;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// A request refused by the AI provider for its content (ex. Google "PROHIBITED_CONTENT"): there is no answer, so it's not a JSON error
    /// to fix (was the prompt 'AI JSON parsing error' / 'Fix response', the reason only in the response file). The engines set
    /// AIResponse.RefusalReason (see GetReason); the steps check it before they read the answer.
    /// </summary>
    internal static class AIRefusal
    {
        /// <summary>The reasons of an answer stopped for its content (Google: its finishReason; OpenAI-compatible: 'content_filter').</summary>
        private static readonly HashSet<string> rs_blockingFinishReasons = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "SAFETY", "PROHIBITED_CONTENT", "BLOCKLIST", "SPII", "IMAGE_SAFETY", "RECITATION", "content_filter"
        };

        /// <summary>
        /// The refusal of an answer, or null: the request itself blocked (blockReason, ex. Google's PromptFeedback), or the answer stopped for
        /// its content before anything was written (a part written, then stopped: read as an answer, its JSON can still be fixed).
        /// </summary>
        public static string GetReason(string blockReason, IEnumerable<string> finishReasons, string answerText)
        {
            if (!string.IsNullOrWhiteSpace(blockReason))
                return blockReason.Trim();
            if (!string.IsNullOrWhiteSpace(answerText))
                return null;
            return finishReasons?.FirstOrDefault(r => r != null && rs_blockingFinishReasons.Contains(r));
        }

        /// <summary>The reason of an answer written in plain text instead of JSON (see GetTextRefusal).</summary>
        public const string AnsweredWithoutJson = "answered in text, without JSON";

        /// <summary>
        /// A refusal written as text, or null: an answer with no '[' and no '{' at all (ex. a local AI: "I'm unable to assist with translating
        /// adult content", its finish reason 'stop'). The steps that expect JSON check it (there is nothing to fix in it: was the prompt to
        /// fix the JSON); a damaged JSON answer always has one of them.
        /// </summary>
        public static string GetTextRefusal(string answerText)
            => !string.IsNullOrWhiteSpace(answerText) && answerText.IndexOf('[') < 0 && answerText.IndexOf('{') < 0
                ? AnsweredWithoutJson
                : null;

        /// <summary>What a request is, for the user (ex. "Request #12 (Items 34 to 60 out of 400)").</summary>
        public static string Describe(AIRequest request)
            => string.IsNullOrWhiteSpace(request?.UpdateMessage) ? $"Request #{request?.Number}" : $"Request #{request.Number} ({request.UpdateMessage})";

        /// <summary>Why the scene is on hold after a refusal (see SubtitleGeneratorContext.HoldSceneAfterStep), ex. "Refused by the AI ('analysis-and-translation-en')".</summary>
        public static string HoldReason(IEnumerable<AIResponse> refused)
        {
            var taskIds = refused.Select(r => r.Request?.TaskId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray();
            return taskIds.Length == 0 ? "Refused by the AI" : $"Refused by the AI ('{string.Join("', '", taskIds)}')";
        }

        /// <summary>The error of a refusal (the step stops with it): what was refused, why, what to do.</summary>
        public static string ErrorMessage(IEnumerable<AIResponse> refused, string whatToDo)
            => string.Join("\n", refused.Select(r => $"{Describe(r.Request)}: refused by the AI provider for its content ({r.RefusalReason}), there is no answer.")) +
               (string.IsNullOrWhiteSpace(whatToDo) ? "" : "\n" + whatToDo);

        /// <summary>
        /// The tags that keep a line out of the requests of the step, or send it without its image (read from the configuration of the step:
        /// the '!Name' of its MetadataNeeded, the MetadataForSkipping of its image extractors), for the user. null: none.
        /// </summary>
        public static string SkipHint(IEnumerable<string> skipTags, IEnumerable<(string Tag, string DataName)> imageSkipTags)
        {
            var parts = (skipTags ?? Enumerable.Empty<string>()).Select(t => $"{{{t}}}: the line isn't sent (so it gets nothing from this step)")
                .Concat((imageSkipTags ?? Enumerable.Empty<(string, string)>()).Select(t => $"{{{t.Tag}}}: the line is sent without its {t.DataName}"))
                .ToArray();
            return parts.Length == 0 ? null : "To leave a line out, add a tag to it (in the same file): " + string.Join("; ", parts) + ".";
        }

        public enum Choice { SendAgain, SendSmaller, StartSceneAgain, Stop }

        private const string SendAgainChoice = "Send it again";
        private const string StartSceneAgainChoice = "I changed it: start the scene again";
        private const string StopChoice = "Stop";

        /// <summary>
        /// Asks the user what to do with requests refused for their content (one prompt at a time, like the JSON corrections). whereToChange:
        /// where the context of these requests can be changed (ex. {OngoingContext} in the .manual-input.srt); skipHint: see SkipHint;
        /// smallerSize: the number of lines of a smaller request (half), null: no such choice (a request of one line). addedText: a text the
        /// user typed, to add at the end of the request sent again ('Send it again' / 'Send a smaller request'), or null.
        /// </summary>
        public static Choice Ask(SubtitleGeneratorContext context, IReadOnlyCollection<AIResponse> refused, string whereToChange, string skipHint, int? smallerSize, out string addedText)
        {
            addedText = null;
            var reasons = string.Join(", ", refused.Select(r => r.RefusalReason).Distinct());
            var sendSmallerChoice = smallerSize.HasValue ? $"Send a smaller request ({smallerSize} line(s))" : null;
            // (what the AI wrote instead of its JSON, ex. "I'm unable to assist with...": shown, see GetTextRefusal)
            static string WhatItWrote(AIResponse r)
            {
                if (string.IsNullOrWhiteSpace(r.AssistantMessage))
                    return "";
                var text = r.AssistantMessage.Trim();
                return $"\n    It wrote: \"{(text.Length > 400 ? text.Substring(0, 400) + "..." : text)}\"";
            }
            using (context.EnterUserInteraction("AI refusal"))
            {
                var answer = context.Output.Ask(new UserPrompt
                {
                    Title = $"The AI refused {(refused.Count == 1 ? "this request" : $"these {refused.Count} requests")} ({reasons})",
                    Message =
                        string.Join("\n", refused.Select(r => Describe(r.Request) + WhatItWrote(r))) + "\n\n" +
                        "The AI refused it for its content: there is no answer (nothing to fix in a response).\n" +
                        "It usually comes from words of the request: its text, or the context of the scene (ex. an age, or a word that sounds like one). " +
                        "With Google, the images of a refused request are tested one by one first, and the ones refused are removed (ValidateImagesOnProbititedResponse).\n\n" +
                        (string.IsNullOrWhiteSpace(whereToChange) ? "" : whereToChange + "\n") +
                        (string.IsNullOrWhiteSpace(skipHint) ? "" : skipHint + "\n") +
                        "\n" +
                        $"'{SendAgainChoice}': the same request, again (sometimes accepted the second time).\n" +
                        (sendSmallerChoice == null ? "" : $"'{sendSmallerChoice}': half of its lines by request, until they are done (the lines that are " +
                            "accepted are kept; the one refused, alone in a smaller request, is easier to find).\n") +
                        $"'{StartSceneAgainChoice}': after your change, the scene starts again and the request is made again with it.\n" +
                        $"'{StopChoice}': the step stops here (what was received is kept), the scene on hold (a restart doesn't send it again); 'Resume scene' sends it again later.",
                    TextFieldLabel = $"Text to add at the end of the request (optional, for '{SendAgainChoice}'" +
                        (sendSmallerChoice == null ? "" : " and 'Send a smaller request'") + "; only for these lines, not saved):",
                    Choices = new[] { SendAgainChoice, sendSmallerChoice, StartSceneAgainChoice, StopChoice }.Where(c => c != null).ToArray()
                });
                var choice = answer?.Choice;
                addedText = string.IsNullOrWhiteSpace(answer?.Text) ? null : answer.Text.Trim();
                if (choice == SendAgainChoice) return Choice.SendAgain;
                if (choice != null && choice == sendSmallerChoice) return Choice.SendSmaller;
                if (choice == StartSceneAgainChoice) return Choice.StartSceneAgain;
                return Choice.Stop;
            }
        }
    }
}
