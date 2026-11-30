using System;
using System.Collections.Generic;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// A step that can show what it did inside (ex. each pass of a transcription, the phrases left out), for the Viewer of the web UI:
    /// 'layers', shown like the tracks (one row each, under the waveform). Built from what the step keeps (its job state, its track):
    /// read only, nothing is saved, no request is sent. They are not tracks: the other steps never see them.
    /// </summary>
    public interface IProvidesDebugLayers
    {
        /// <summary>
        /// The layers of the step (none: an empty list, ex. the step hasn't started yet). Called from a thread of the web server, while the step
        /// can be running: it copies what it needs with the lock of the .wipsubtitles (WorkInProgressSubtitles.ExecuteLocked), then builds the
        /// layers without it (the saves of the scene don't wait). Something changed while it was copied (an InvalidOperationException): it's
        /// called again.
        /// </summary>
        IEnumerable<DebugLayer> GetDebugLayers(SubtitleGeneratorContext context);
    }

    /// <summary>A layer of a step (see <see cref="IProvidesDebugLayers"/>).</summary>
    public class DebugLayer
    {
        public DebugLayer(string name, string description, IEnumerable<DebugLayerItem> items)
        {
            this.Name = name;
            this.Description = description;
            this.Items = new List<DebugLayerItem>(items ?? Array.Empty<DebugLayerItem>());
        }

        /// <summary>Its name, unique in the step (ex. "pass 1/3"): with the id of the step, it's the id of the layer in the Viewer.</summary>
        public string Name { get; }

        /// <summary>What it is, for the user (ex. "The subtitles built only from the chunks of the main pass 1").</summary>
        public string Description { get; }

        public List<DebugLayerItem> Items { get; }
    }

    /// <summary>An item of a layer: its times (in the time of the whole scene), its text, and what the step knows about it (debug).</summary>
    public class DebugLayerItem
    {
        public DebugLayerItem(TimeSpan startTime, TimeSpan endTime, string text, Dictionary<string, string> info = null)
        {
            this.StartTime = startTime;
            this.EndTime = endTime;
            this.Text = text;
            this.Info = info ?? new Dictionary<string, string>();
        }

        public TimeSpan StartTime { get; }
        public TimeSpan EndTime { get; }
        public string Text { get; }

        /// <summary>
        /// What the step knows about the item (ex. "Request": the request it comes from, "Score"), in the order of the keys: shown with it,
        /// and used later by the analysis of the layers.
        /// </summary>
        public Dictionary<string, string> Info { get; }
    }
}
