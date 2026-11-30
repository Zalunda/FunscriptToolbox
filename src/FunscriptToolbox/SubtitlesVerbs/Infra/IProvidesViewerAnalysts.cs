using System;
using System.Collections.Generic;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// A step that offers analysts to the Viewer of the web UI (ex. the analyst of a transcription: what each pass heard, the words, the
    /// subtitles to look at). An analyst chooses what is shown (the subtitles in the list, the rows under the waveform) and colors the items
    /// it finds suspicious, with a note. Read only, nothing is saved, no request is sent.
    /// </summary>
    public interface IProvidesViewerAnalysts
    {
        /// <param name="config">The configuration of the scene (ex. an analyst that compares with a review of the scene).</param>
        IEnumerable<ViewerAnalyst> GetViewerAnalysts(SubtitleGeneratorConfig config);
    }

    /// <summary>An analyst of the Viewer (see <see cref="IProvidesViewerAnalysts"/>).</summary>
    public class ViewerAnalyst
    {
        public ViewerAnalyst(string id, string name, string description, Func<SubtitleGeneratorContext, ViewerAnalysis> analyze)
        {
            this.Id = id;
            this.Name = name;
            this.Description = description;
            this.Analyze = analyze;
        }

        /// <summary>Unique in the scene (ex. "transcription:transcription-from-google-ai-transcribe").</summary>
        public string Id { get; }
        public string Name { get; }
        public string Description { get; }

        /// <summary>What it analyses, the same for every scene (ex. "transcription"): to group the files of several scenes (see OutputAnalysis).</summary>
        public string Kind { get; set; }

        /// <summary>Its part of the name of its file (OutputAnalysis: '&lt;scene&gt;.analysis.&lt;FileKey&gt;.json'): only characters allowed in a file name.</summary>
        public string FileKey { get; set; }

        /// <summary>
        /// Why its analysis is not complete yet (ex. the review is not done), null: complete. The Viewer shows it anyway; OutputAnalysis waits.
        /// (called like Analyze: copies what it needs with the lock of the .wipsubtitles)
        /// </summary>
        public Func<SubtitleGeneratorContext, string> GetNotReadyReason { get; set; }

        /// <summary>
        /// Called from a thread of the web server, while the scene can be running: it copies what it needs with the lock of the .wipsubtitles
        /// (WorkInProgressSubtitles.ExecuteLocked), then analyses without it. Something changed while it was copied (an
        /// InvalidOperationException): it's called again.
        /// </summary>
        public Func<SubtitleGeneratorContext, ViewerAnalysis> Analyze { get; }
    }

    /// <summary>What an analyst shows: the subtitles of the list (Main), the rows under the waveform, a summary, the meaning of its colors.</summary>
    public class ViewerAnalysis
    {
        public List<string> Summary { get; } = new List<string>();

        /// <summary>The meaning of each color used (see <see cref="ViewerAnalysisItem.Color"/>).</summary>
        public List<(string Color, string Text)> Legend { get; } = new List<(string, string)>();

        /// <summary>The filters of the list: each one shows only the subtitles of Main with its tag (see <see cref="ViewerAnalysisItem.Tags"/>).</summary>
        public List<ViewerAnalysisFilter> Filters { get; } = new List<ViewerAnalysisFilter>();

        /// <summary>The numbers of the analysis, shown in short (ex. "pass 1 heard: 204 / 254"), with what they mean.</summary>
        public List<(string Label, string Value, string Description)> Metrics { get; } = new List<(string, string, string)>();

        /// <summary>
        /// The same numbers, as numbers (for the files of OutputAnalysis, to be combined over many scenes; ex. "track.startDelta.median": 88),
        /// computed from the same lists as the Metrics (never parsed from them).
        /// </summary>
        public Dictionary<string, double> Numbers { get; } = new Dictionary<string, double>();

        /// <summary>What the numbers and the values mean (the sign of the offsets, the tolerances...), written with them in the files.</summary>
        public Dictionary<string, string> Conventions { get; } = new Dictionary<string, string>();

        /// <summary>The steps that produced what is analyzed (their settings are written in the files: what produced the numbers).</summary>
        public List<SubtitleWorker> Steps { get; } = new List<SubtitleWorker>();

        /// <summary>
        /// Lanes on the whole scene (under the bar of the scene), for what is on another scale than the rows (ex. the requests of each pass,
        /// a few minutes each).
        /// </summary>
        public List<ViewerAnalysisRow> Overview { get; } = new List<ViewerAnalysisRow>();

        public ViewerAnalysisRow Main { get; set; }
        public List<ViewerAnalysisRow> Rows { get; } = new List<ViewerAnalysisRow>();
    }

    /// <summary>
    /// A filter of the list (see <see cref="ViewerAnalysis.Filters"/>): the subtitles tagged with its Id; with Limits: the subtitles with one of
    /// these values (see <see cref="ViewerAnalysisItem.Values"/>) farther from 0 than its limit (the limits can be changed in the page).
    /// </summary>
    public class ViewerAnalysisFilter
    {
        public ViewerAnalysisFilter(string id, string label, string color, string description, params ViewerAnalysisLimit[] limits)
        {
            this.Id = id;
            this.Label = label;
            this.Color = color;
            this.Description = description;
            this.Limits = new List<ViewerAnalysisLimit>(limits ?? Array.Empty<ViewerAnalysisLimit>());
        }

        public string Id { get; }
        public string Label { get; }
        /// <summary>The color of its subtitles (see ViewerAnalysisItem.Color): the color of its button.</summary>
        public string Color { get; }
        public string Description { get; }
        public List<ViewerAnalysisLimit> Limits { get; }
    }

    /// <summary>A limit of a filter: a value of the items (ex. "StartDelta", in ms), shown as Label, at most Default (by default).</summary>
    public class ViewerAnalysisLimit
    {
        public ViewerAnalysisLimit(string valueKey, string label, double defaultLimit)
        {
            this.ValueKey = valueKey;
            this.Label = label;
            this.Default = defaultLimit;
        }

        public string ValueKey { get; }
        public string Label { get; }
        public double Default { get; }
    }

    public class ViewerAnalysisRow
    {
        public ViewerAnalysisRow(string name, string description)
        {
            this.Name = name;
            this.Description = description;
        }

        public string Name { get; }
        public string Description { get; }
        public List<ViewerAnalysisItem> Items { get; } = new List<ViewerAnalysisItem>();

        /// <summary>Parts of the time drawn behind the items, in one of the colors (ex. the silences of the terrain).</summary>
        public List<(TimeSpan Start, TimeSpan End, string Color)> Zones { get; } = new List<(TimeSpan, TimeSpan, string)>();

        /// <summary>Moments drawn as dots on the row, in one of the colors (ex. where the speech starts / ends).</summary>
        public List<(TimeSpan Time, string Color)> Points { get; } = new List<(TimeSpan, string)>();
    }

    public class ViewerAnalysisItem
    {
        /// <summary>The colors of the page: an item that is fine, to look at, a probable error, an information, not used.</summary>
        public const string ColorOk = "ok";
        public const string ColorWarn = "warn";
        public const string ColorError = "err";
        public const string ColorInfo = "accent";
        public const string ColorMuted = "muted";

        public ViewerAnalysisItem(TimeSpan startTime, TimeSpan endTime, string text)
        {
            this.StartTime = startTime;
            this.EndTime = endTime;
            this.Text = text;
        }

        public TimeSpan StartTime { get; }
        public TimeSpan EndTime { get; }
        public string Text { get; }

        /// <summary>One of the colors (ColorOk, ColorWarn, ColorError, ColorInfo, ColorMuted); null: the usual color.</summary>
        public string Color { get; set; }

        /// <summary>Why it has this color (shown with it).</summary>
        public string Note { get; set; }

        /// <summary>
        /// A subtitle of Main: the only information shown in the list, in short (ex. its offsets: "+88 / -475"); its Note and its Info are
        /// shown when it's selected. (the items of the rows: their Info is shown when they are clicked)
        /// </summary>
        public string Summary { get; set; }

        /// <summary>The filters it's in (the ids of <see cref="ViewerAnalysis.Filters"/>; only for the subtitles of Main).</summary>
        public List<string> Tags { get; } = new List<string>();

        /// <summary>
        /// Its values for the filters with limits (see <see cref="ViewerAnalysisFilter.Limits"/>; ex. "startDelta" in ms). The keys in camelCase:
        /// the web server writes the keys of a dictionary in camelCase (a "StartDelta" would reach the page as "startDelta").
        /// </summary>
        public Dictionary<string, double> Values { get; } = new Dictionary<string, double>();

        /// <summary>What the step knows about it (ex. the request it comes from), in the order of the keys.</summary>
        public Dictionary<string, string> Info { get; } = new Dictionary<string, string>();
    }
}
