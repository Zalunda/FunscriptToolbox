using Newtonsoft.Json;
using System.IO;

namespace FunscriptToolbox.SubtitlesVerbs.Inputs
{
    public class AudioExtraction
    {
        [JsonProperty(Order = 1)]
        public string Id { get; }

        [JsonProperty(Order = 2)]
        public PcmAudio PcmAudio { get; private set; }

        [JsonIgnore]
        public bool IsFinished => PcmAudio != null;

        public AudioExtraction(string id, PcmAudio pcmAudio = null)
        {
            this.Id = id;
            this.PcmAudio = pcmAudio;
        }

        // The samples are not in the .wipsubtitles (too big): next to it, in '<scene>.<id>.wav' (the samples as they are, after a 44-bytes header:
        // as fast to write / read as the raw samples, and any player opens it). In memory: the samples (PcmAudio), read when they're needed.
        // (before: '<scene>.<id>.pcm', the raw samples: still read, then written as a .wav, see FinalizeLoad)
        private string GetWavPath(string wipBasePath) => wipBasePath + $".{this.Id}.wav";
        private string GetOldPcmPath(string wipBasePath) => wipBasePath + $".{this.Id}.pcm";

        public void SetPcmAudio(SubtitleGeneratorContext context, PcmAudio pcmAudio)
        {
            this.PcmAudio = pcmAudio;
            var wavPath = GetWavPath(context.WIP.BaseFilePath);
            pcmAudio.WriteWavFile(wavPath);
            // (its samples can be read again from the .wav, like an audio loaded with its scene: see PcmAudio.ReleaseIdleSamples)
            pcmAudio.RegisterLoadPcmFunc(() => PcmAudio.ReadWavData(wavPath, pcmAudio.SamplingRate));
            // (the samples of before, if any: replaced by the .wav)
            var oldPcmPath = GetOldPcmPath(context.WIP.BaseFilePath);
            if (File.Exists(oldPcmPath))
                File.Delete(oldPcmPath);
        }

        internal void FinalizeLoad(string wipBasePath)
        {
            var wavPath = GetWavPath(wipBasePath);
            var oldPcmPath = GetOldPcmPath(wipBasePath);
            var audio = this.PcmAudio;
            if (audio == null)
                return;
            if (File.Exists(wavPath))
            {
                audio.RegisterLoadPcmFunc(() => PcmAudio.ReadWavData(wavPath, audio.SamplingRate));
            }
            else if (File.Exists(oldPcmPath))
            {
                // (a scene of before: its raw samples read the first time they're needed, then written as a .wav (the .pcm deleted))
                audio.RegisterLoadPcmFunc(() =>
                {
                    var data = File.ReadAllBytes(oldPcmPath);
                    new PcmAudio(audio.SamplingRate, data).WriteWavFile(wavPath);
                    File.Delete(oldPcmPath);
                    // (read from the .wav from now on: the .pcm is gone)
                    audio.RegisterLoadPcmFunc(() => PcmAudio.ReadWavData(wavPath, audio.SamplingRate));
                    return data;
                });
            }
            else
            {
                this.PcmAudio = null; // Force reload
            }
        }
    }
}