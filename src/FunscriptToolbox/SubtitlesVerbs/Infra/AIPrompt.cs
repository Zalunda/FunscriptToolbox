using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    [JsonObject]
    public class AIPrompt
    {
        public const string TranscriptionLanguageToken = "[TranscriptionLanguage]";
        public const string TranslationLanguageToken = "[TranslationLanguage]";

        [ConfigDoc("The text of the prompt. [TranscriptionLanguage] / [TranslationLanguage] are replaced by the languages (ex. \"Japanese\", \"English\").\n" +
            "In the files, a long text can be written on several lines between '=___...' and '___=' (no '\\n' needed).")]
        [JsonProperty(Order = 1, Required = Required.Always)]
        public string Text { get; }

        [ConfigDoc("Changes made to Text, by name, in the order they were added (the main configuration, then the override files, then the choices): " +
            "{ \"<name>\": { \"Append\": \"...\" } }, { \"Prepend\": \"...\" } or { \"Replace\": { \"Old\": \"...\", \"New\": \"...\" } }. An override adds its own " +
            "by a new name, changes one by repeating its name, removes one with \"<name>\": null.",
            Advice = "The best place for your own instructions (ex. the tones of the translation, in your .override.user.config): the prompt itself can be " +
            "replaced by a new version of the main configuration, your changes stay.")]
        [JsonProperty(Order = 2)]
        public Dictionary<string, PromptTransform> Transforms { get; set; }

        [JsonConstructor]
        public AIPrompt(string text)
        {
            this.Text = text;
        }

        /// <summary>Text with its Transforms applied (in their order).</summary>
        /// <exception cref="Exception">A transform that can't be applied (ex. a Replace whose text is not found).</exception>
        public string GetTransformedText()
        {
            // (the line breaks as '\n': a text written on Windows (ex. a long text of a file) has '\r\n', a Replace must still find it)
            var text = NormalizeNewLines(this.Text);
            foreach (var (name, transform) in this.Transforms ?? new Dictionary<string, PromptTransform>())
            {
                if (transform == null)
                    continue;   // (removed by an override: "<name>": null)
                text = transform.Apply(name, text);
            }
            return text;
        }

        /// <summary>
        /// The change that turns the text of a prompt (with its transforms) into an edited version, as one transform (see the 'Config'
        /// tab: an edited prompt is saved as a change, so a new version of the prompt still applies): Append / Prepend when it's only
        /// text added at the end / the start as a new paragraph, otherwise one Replace of the lines changed (with the lines around them
        /// until the text replaced is found only once). null: nothing changed.
        /// </summary>
        /// <summary>The start of the name of the transforms made from an edit of the prompt in the 'Config' tab (made again at each edit).</summary>
        internal const string EditTransformPrefix = "my-edit-";

        internal static string NormalizeNewLines(string text) => (text ?? string.Empty).Replace("\r\n", "\n");

        /// <summary>
        /// The same text for the AI, the empty lines aside (ex. an edited prompt saved as an Append, which adds its text as a new paragraph:
        /// an empty line where only a line break was typed).
        /// </summary>
        internal static bool SameIgnoringEmptyLines(string a, string b)
        {
            static string Collapsed(string text) => System.Text.RegularExpressions.Regex.Replace(NormalizeNewLines(text), @"\n[ \t]*(?:\n[ \t]*)+", "\n").Trim();
            return Collapsed(a) == Collapsed(b);
        }

        /// <summary>
        /// The changes that turn the text of a prompt (with its transforms) into an edited version: one small transform per block of lines
        /// changed (see BuildTransformFromEdit), each made on the text given by the ones before it (they are applied in that order).
        /// Empty: nothing changed.
        /// </summary>
        internal static List<Newtonsoft.Json.Linq.JObject> BuildTransformsFromEdit(string current, string edited)
        {
            current = NormalizeNewLines(current);
            edited = NormalizeNewLines(edited);
            var result = new List<Newtonsoft.Json.Linq.JObject>();
            if (edited.TrimEnd() == current.TrimEnd())
                return result;
            var a = current.Split('\n');
            var b = edited.Split('\n');
            var text = current;
            foreach (var (_, aEnd, _, bEnd) in DiffLines(a, b))
            {
                // (the text once this block is changed: the edited lines up to its end, then the lines of the prompt after it)
                var next = string.Join("\n", b.Take(bEnd).Concat(a.Skip(aEnd)));
                var transform = BuildTransformFromEdit(text, next);
                if (transform == null)
                    continue;
                result.Add(transform);
                text = transform.ToObject<PromptTransform>().Apply("edit", text);
            }
            return result;
        }

        /// <summary>The blocks of lines that differ (start / end in a, start / end in b), from their longest common subsequence.</summary>
        private static List<(int AStart, int AEnd, int BStart, int BEnd)> DiffLines(string[] a, string[] b)
        {
            int n = a.Length, m = b.Length;
            var lcs = new int[n + 1, m + 1];
            for (var i = n - 1; i >= 0; i--)
                for (var j = m - 1; j >= 0; j--)
                    lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            var hunks = new List<(int, int, int, int)>();
            int x = 0, y = 0;
            while (x < n || y < m)
            {
                if (x < n && y < m && a[x] == b[y])
                {
                    x++;
                    y++;
                    continue;
                }
                int sx = x, sy = y;
                while ((x < n || y < m) && !(x < n && y < m && a[x] == b[y]))
                {
                    if (y < m && (x == n || lcs[x, y + 1] >= lcs[x + 1, y]))
                        y++;
                    else
                        x++;
                }
                hunks.Add((sx, x, sy, y));
            }
            return hunks;
        }

        internal static Newtonsoft.Json.Linq.JObject BuildTransformFromEdit(string current, string edited)
        {
            // (compared with '\n' line breaks, like GetTransformedText)
            current = NormalizeNewLines(current);
            edited = NormalizeNewLines(edited);
            if (edited.TrimEnd() == current.TrimEnd())
                return null;

            // (text added on its own line(s) at the end / at the start: Append / Prepend (they add it as a new paragraph: an empty line
            //  more than typed, maybe, see SameIgnoringEmptyLines))
            var trimmedCurrent = current.Trim('\n');
            if (trimmedCurrent.Length > 0 && edited.StartsWith(current.TrimEnd(), StringComparison.Ordinal))
            {
                var rest = edited.Substring(current.TrimEnd().Length);
                var added = rest.Trim('\n');
                if (added.Length > 0 && rest.StartsWith("\n", StringComparison.Ordinal))
                    return new Newtonsoft.Json.Linq.JObject { [nameof(PromptTransform.Append)] = added };
            }
            var currentStart = current.TrimStart('\n').TrimEnd();
            if (trimmedCurrent.Length > 0 && edited.TrimEnd().EndsWith(currentStart, StringComparison.Ordinal))
            {
                var rest = edited.TrimEnd().Substring(0, edited.TrimEnd().Length - currentStart.Length);
                var added = rest.Trim('\n');
                if (added.Length > 0 && rest.EndsWith("\n", StringComparison.Ordinal))
                    return new Newtonsoft.Json.Linq.JObject { [nameof(PromptTransform.Prepend)] = added };
            }

            // One Replace: the characters between the ones that didn't change at the start / at the end, widened to whole words
            var prefix = 0;
            while (prefix < current.Length && prefix < edited.Length && current[prefix] == edited[prefix])
                prefix++;
            var suffix = 0;
            while (suffix < current.Length - prefix && suffix < edited.Length - prefix && current[current.Length - 1 - suffix] == edited[edited.Length - 1 - suffix])
                suffix++;
            // (start / end in current; the same text around it in edited: endE = end + (edited.Length - current.Length))
            int start = prefix, end = current.Length - suffix, delta = edited.Length - current.Length;
            static bool IsSpace(char c) => char.IsWhiteSpace(c);
            int WordStart(int i) { while (i > 0 && !IsSpace(current[i - 1])) i--; return i; }
            int WordEnd(int i) { while (i < current.Length && !IsSpace(current[i])) i++; return i; }
            start = WordStart(start);
            end = WordEnd(end);
            // (Old and New never start / end with a space or a line break: a long text of the files is trimmed; a word more on that side)
            static bool StartsWithSpace(string s) => s.Length > 0 && IsSpace(s[0]);
            static bool EndsWithSpace(string s) => s.Length > 0 && IsSpace(s[s.Length - 1]);
            while (start > 0 && (StartsWithSpace(current.Substring(start, end - start)) || StartsWithSpace(edited.Substring(start, end + delta - start))))
            {
                start--;
                while (start > 0 && IsSpace(current[start - 1])) start--;
                start = WordStart(start);
            }
            while (end < current.Length && (EndsWithSpace(current.Substring(start, end - start)) || EndsWithSpace(edited.Substring(start, end + delta - start))))
            {
                end++;
                while (end < current.Length && IsSpace(current[end])) end++;
                end = WordEnd(end);
            }
            string Old() => current.Substring(start, end - start);
            string New() => edited.Substring(start, end + delta - start);
            bool IsUnique(string text)
            {
                if (text.Trim().Length == 0)
                    return false;
                var first = current.IndexOf(text, StringComparison.Ordinal);
                return first >= 0 && current.IndexOf(text, first + 1, StringComparison.Ordinal) < 0;
            }
            // (the words around it, one before / one after in turn, until the text replaced is found only once)
            var before = true;
            while (!IsUnique(Old()))
            {
                if ((before || end >= current.Length) && start > 0)
                {
                    start--;
                    while (start > 0 && IsSpace(current[start])) start--;
                    start = WordStart(start);
                }
                else if (end < current.Length)
                {
                    while (end < current.Length && IsSpace(current[end])) end++;
                    end = WordEnd(end);
                }
                else
                    break;
                before = !before;
            }
            if (!IsUnique(Old()))
                throw new Exception("The change can't be placed in the prompt (the text around it is found more than once).");
            return new Newtonsoft.Json.Linq.JObject
            {
                [nameof(PromptTransform.Replace)] = new Newtonsoft.Json.Linq.JObject
                {
                    [nameof(PromptReplace.Old)] = Old(),
                    [nameof(PromptReplace.New)] = New()
                }
            };
        }

        public string GetFinalText(
            Language transcribedLanguage = null,
            Language translatedLanguage = null)
        {
            return GetTransformedText()
                .Replace(TranscriptionLanguageToken, transcribedLanguage?.LongName ?? TranscriptionLanguageToken)
                .Replace(TranslationLanguageToken, translatedLanguage?.LongName ?? TranslationLanguageToken);
        }
    }

    /// <summary>A change made to the text of a prompt (see AIPrompt.Transforms): one of Append, Prepend, Replace.</summary>
    [ConfigDoc("A change made to the text of a prompt: one of Append, Prepend or Replace.")]
    public class PromptTransform
    {
        [ConfigDoc("Text added at the end of the prompt, as a new paragraph (an empty line between them). null: another kind of change (Prepend or Replace).")]
        [JsonProperty(Order = 1)]
        public string Append { get; set; }

        [ConfigDoc("Text added at the start of the prompt, as a new paragraph (an empty line between them). null: another kind of change (Append or Replace).")]
        [JsonProperty(Order = 2)]
        public string Prepend { get; set; }

        [ConfigDoc("A text of the prompt replaced by another one. It must be in the prompt exactly once: not found (the prompt changed) or found several " +
            "times (add the text around it): an error. null: another kind of change (Append or Prepend).")]
        [JsonProperty(Order = 3)]
        public PromptReplace Replace { get; set; }

        internal string Apply(string name, string text)
        {
            var count = (this.Append != null ? 1 : 0) + (this.Prepend != null ? 1 : 0) + (this.Replace != null ? 1 : 0);
            if (count != 1)
                throw new Exception($"The prompt transform '{name}' must have exactly one of Append, Prepend or Replace (it has {count}).");
            // (a long text of the files ('=___...___=') is trimmed: the empty line between is added here)
            // (the line breaks as '\n', like the text, see AIPrompt.GetTransformedText)
            text = AIPrompt.NormalizeNewLines(text);
            if (this.Append != null)
            {
                var append = AIPrompt.NormalizeNewLines(this.Append);
                return string.IsNullOrWhiteSpace(text) ? append : text.TrimEnd() + "\n\n" + append.Trim('\n');
            }
            if (this.Prepend != null)
            {
                var prepend = AIPrompt.NormalizeNewLines(this.Prepend);
                return string.IsNullOrWhiteSpace(text) ? prepend : prepend.Trim('\n') + "\n\n" + text.TrimStart('\n');
            }
            var old = AIPrompt.NormalizeNewLines(this.Replace.Old);
            if (old.Length == 0)
                throw new Exception($"The prompt transform '{name}': Replace needs the text to replace (Old).");
            // (exactly once: not found, the prompt changed; found several times, it would change more than what was meant)
            var shown = old.Length > 60 ? old.Substring(0, 60) + "..." : old;
            var first = text.IndexOf(old, StringComparison.Ordinal);
            if (first < 0)
                throw new Exception($"The prompt transform '{name}': the text to replace is not in the prompt ('{shown}'). The prompt changed? Change the transform.");
            if (text.IndexOf(old, first + 1, StringComparison.Ordinal) >= 0)
                throw new Exception($"The prompt transform '{name}': the text to replace is in the prompt more than once ('{shown}'). Add the text around it to Old (and New).");
            return text.Substring(0, first) + AIPrompt.NormalizeNewLines(this.Replace.New) + text.Substring(first + old.Length);
        }
    }

    [ConfigDoc("A text of a prompt replaced by another one.")]
    public class PromptReplace
    {
        [ConfigDoc("The text to find (exactly, once).")]
        [JsonProperty(Order = 1, Required = Required.Always)]
        public string Old { get; set; }

        [ConfigDoc("The text that replaces it (null or \"\": removed).")]
        [JsonProperty(Order = 2)]
        public string New { get; set; }
    }
}
