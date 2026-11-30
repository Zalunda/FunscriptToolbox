using Newtonsoft.Json;
using System;

namespace FunscriptToolbox.SubtitlesVerbs.Processors.Refiner
{
    /// <summary>
    /// Settings for snapping subtitle boundaries on the terrain of the audio (see <see cref="TimingRefiner"/>).
    /// </summary>
    public class TimingRefinerSettings
    {
        [ConfigDoc("Snaps the Start and End of each subtitle on the terrain of the audio (where the speech is).\n" +
            "false: the timings are kept as they are (no terrain; Validation can't be used).")]
        [JsonProperty(Order = 1)]
        public bool Enabled { get; set; } = true;

        [ConfigDoc("The audio used to map the terrain (where the speech is): the Id of an audio extraction (ex. \"audio\"). Required when Enabled (null: only when it's disabled).")]
        [JsonProperty(Order = 2)]
        public string SourceAudioIdForTerrain { get; set; }

        [ConfigDoc("The terrain: inside a stretch of sound, a dip of the volume is a cut (a possible boundary) when it goes down at least to this fraction of the way " +
            "from the noise floor to the lower of the two peaks around it (0 to 1). Lower = fewer cuts.",
            Advice = "Leave it as it is, unless the boundaries offered on the terrain (Review editor) are clearly too many / too few.")]
        [JsonProperty(Order = 3)]
        public float ValleyReach { get; set; } = 0.25f;

        [ConfigDoc("When the snapping makes two lines overlap that didn't overlap in the transcription (the terrain can't separate two voices: one that " +
            "goes on while the next person starts talking is one continuous sound), the boundary is put where the next line starts in the transcription " +
            "(its first word, a little earlier: when the next person starts talking): the first line ends there, the next one starts there. Lines that " +
            "overlap in the transcription too (said at the same time) are not changed (flagged 'Overlap' for the review).",
            Advice = "Leave true (scenes with several speakers: the bleeding of a line into the next one).")]
        [JsonProperty(Order = 4)]
        public bool CutOverlapsAtNextLine { get; set; } = true;

        /// <summary>A clear error when something needed is not configured (nothing is checked when not Enabled).</summary>
        public void Validate()
        {
            if (!this.Enabled)
                return;

            if (string.IsNullOrWhiteSpace(this.SourceAudioIdForTerrain))
                throw new InvalidOperationException("RefineTiming is enabled but 'SourceAudioIdForTerrain' is not set.");
        }
    }
}
