using Newtonsoft.Json;
using System;

namespace FunscriptToolbox.Core
{
    /// <summary>
    /// The audio signature of a video: the peaks of its audio (MaximumSamplingRate per second), compressed (Format, see
    /// AudioSignatureFormat / AudioSignatureCodec). Saved as it is in a .funscript / .asig (JSON: Format, ex. "2/L4/120", and
    /// CompressedSamples; no Format: an old file, version 1, its other fields not read) and hidden in a .srt (see
    /// SrtAudioSignatureBlocks). The samples are decompressed when used, always at MaximumSamplingRate.
    /// </summary>
    public class AudioSignature
    {
        /// <summary>The samples per second of all the signatures in memory (extracted, compared); a format can store fewer.</summary>
        public const int MaximumSamplingRate = 120;

        /// <param name="samples">At MaximumSamplingRate.</param>
        /// <param name="format">How the samples are compressed; null: lossless (a signature in memory, its format chosen when it's
        /// saved, see WithFormat).</param>
        public static AudioSignature FromSamples(ushort[] samples, AudioSignatureFormat format = null)
        {
            format ??= AudioSignatureFormat.Lossless;
            var audioSignature = new AudioSignature(
                format,
                AudioSignatureCodec.Compress(samples, format));

            // Validation
            var uncompressedSamples = audioSignature.UncompressedSamples;
            var validationErrors = 0;
            if (uncompressedSamples.Length != samples.Length)
            {
                throw new Exception("Compress/Decompress: Size mismatch");
            }
            // (lossy: the samples read are not the same, by design)
            if (!format.IsLossless)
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

        /// <param name="format">How the samples are compressed; null: an old file, read from JSON (version 1: no Format, its fields
        /// Version / NbSamplesPerSecond not read, always "1.0" / 120).</param>
        [JsonConstructor]
        public AudioSignature(AudioSignatureFormat format, byte[] compressedSamples)
        {
            Format = format ?? AudioSignatureFormat.Version1;
            CompressedSamples = compressedSamples;
        }

        /// <summary>This signature stored with another format (ex. a lossy one, to save it in a file); itself when it already has it.</summary>
        public AudioSignature WithFormat(AudioSignatureFormat format)
            => format == this.Format ? this : FromSamples(UncompressedSamples, format);

        /// <summary>In the files: "2/L4/60" (see AudioSignatureFormat.JsonFormatConverter).</summary>
        public AudioSignatureFormat Format { get; }
        public byte[] CompressedSamples { get; }

        /// <summary>The samples, at MaximumSamplingRate (decompressed the first time: an InvalidDataException when the data is damaged).</summary>
        [JsonIgnore]
        public ushort[] UncompressedSamples => m_uncompressedSamples ??= AudioSignatureCodec.Decompress(CompressedSamples, Format);
        private ushort[] m_uncompressedSamples;

        [JsonIgnore]
        public TimeSpan Duration => TimeSpan.FromSeconds((double)UncompressedSamples.Length / MaximumSamplingRate);
    }
}
