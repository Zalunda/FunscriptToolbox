using Newtonsoft.Json;
using System;

namespace FunscriptToolbox.Core
{
    /// <summary>
    /// The audio signature of a video: the peaks of its audio (NbSamplesPerSecond: 120), compressed (Version, see AudioSignatureCodec).
    /// Saved as it is in a .funscript / .asig (JSON: Version, NbSamplesPerSecond, CompressedSamples) and hidden in a .srt (see
    /// SrtAudioSignatureBlocks). The samples are decompressed when used.
    /// </summary>
    public class AudioSignature
    {
        /// <param name="version">How the samples are compressed (see AudioSignatureCodec); null: lossless (a signature in memory, its
        /// version chosen when it's saved, see WithVersion).</param>
        public static AudioSignature FromSamples(int nbSamplesPerSecond, ushort[] samples, string version = null)
        {
            version ??= AudioSignatureCodec.Lossless(nbSamplesPerSecond);
            var audioSignature = new AudioSignature(
                nbSamplesPerSecond,
                AudioSignatureCodec.Compress(samples, nbSamplesPerSecond, version),
                version);

            // Validation
            var uncompressedSamples = audioSignature.UncompressedSamples;
            var validationErrors = 0;
            if (uncompressedSamples.Length != samples.Length)
            {
                throw new Exception("Compress/Decompress: Size mismatch");
            }
            // (lossy: the samples read are not the same, by design)
            if (!AudioSignatureCodec.IsLossless(version, nbSamplesPerSecond))
            {
                return audioSignature;
            }
            for (int i = 0; i < uncompressedSamples.Length; i++)
            {
                if (uncompressedSamples[i] != samples[i])
                {
                    validationErrors++;
                }
            }
            if (validationErrors > 0)
            {
                throw new Exception($"Compress/Decompress: {validationErrors} validation errors ");
            }

            return audioSignature;
        }

        /// <param name="version">How the samples are compressed (see AudioSignatureCodec).</param>
        public AudioSignature(int nbSamplesPerSecond, byte[] compressedSamples, string version)
        {
            NbSamplesPerSecond = nbSamplesPerSecond;
            CompressedSamples = compressedSamples;
            Version = version;
        }

        /// <summary>This signature stored with another version (ex. a lossy one, to save it in a file); itself when it already has it.</summary>
        public AudioSignature WithVersion(string version)
            => version == this.Version ? this : FromSamples(NbSamplesPerSecond, UncompressedSamples, version);

        public string Version { get; }
        public int NbSamplesPerSecond { get; }
        public byte[] CompressedSamples { get; }

        /// <summary>The samples (decompressed the first time: an InvalidDataException when the data is damaged).</summary>
        [JsonIgnore]
        public ushort[] UncompressedSamples => m_uncompressedSamples ??= AudioSignatureCodec.Decompress(CompressedSamples, NbSamplesPerSecond, Version);
        private ushort[] m_uncompressedSamples;

        [JsonIgnore]
        public TimeSpan Duration => TimeSpan.FromSeconds((double)UncompressedSamples.Length / NbSamplesPerSecond);
    }
}
