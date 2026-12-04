using Newtonsoft.Json;
using System;
using System.IO;

namespace FunscriptToolbox.Core
{
    /// <summary>How the samples of an audio signature are compressed (see AudioSignatureCodec).</summary>
    public enum AudioSignatureScheme
    {
        /// <summary>Gzip of the samples (version 1 only: read, never saved).</summary>
        GZ,
        /// <summary>Lossless.</summary>
        LL,
        /// <summary>The log2 of the values, in steps of 1/4 octave (~19%).</summary>
        L4
    }

    /// <summary>
    /// The format of a saved audio signature: its version, its scheme and the values stored per second (SamplingRate: 120, 60 or 30;
    /// the samples, when read, are always at AudioSignature.MaximumSamplingRate). Written "2/[scheme]/[rate]" in the files (ex.
    /// "2/L4/60"). The signatures of version 1 (the old files, without Format: gzip, always 120 samples per second) are read, never
    /// saved.
    /// </summary>
    [JsonConverter(typeof(JsonFormatConverter))]
    public sealed record AudioSignatureFormat
    {
        /// <summary>In JSON: its text ("2/L4/60", see Parse); a version 1 can't be written (only read).</summary>
        public sealed class JsonFormatConverter : JsonConverter<AudioSignatureFormat>
        {
            public override void WriteJson(JsonWriter writer, AudioSignatureFormat value, JsonSerializer serializer)
            {
                if (value == null)
                    writer.WriteNull();
                else if (!value.CanBeSaved)
                    throw new InvalidOperationException($"The audio signatures of format '{value}' are only read (convert it with WithFormat first).");
                else
                    writer.WriteValue(value.ToString());
            }

            public override AudioSignatureFormat ReadJson(JsonReader reader, Type objectType, AudioSignatureFormat existingValue, bool hasExistingValue, JsonSerializer serializer)
                => reader.TokenType switch
                {
                    JsonToken.Null => null,
                    JsonToken.String => Parse((string)reader.Value),
                    _ => throw new InvalidDataException($"The format of the audio signature is not a text ({reader.TokenType}).")
                };
        }

        /// <summary>The signatures made before version 2 (an old file: no Format).</summary>
        public static readonly AudioSignatureFormat Version1 = new AudioSignatureFormat(1, AudioSignatureScheme.GZ, AudioSignature.MaximumSamplingRate);

        /// <summary>Lossless (the signatures in memory; a version 1 saved again).</summary>
        public static readonly AudioSignatureFormat Lossless = new AudioSignatureFormat(2, AudioSignatureScheme.LL, AudioSignature.MaximumSamplingRate);

        private AudioSignatureFormat(int version, AudioSignatureScheme scheme, int samplingRate)
        {
            Version = version;
            Scheme = scheme;
            SamplingRate = samplingRate;
        }

        public int Version { get; }
        public AudioSignatureScheme Scheme { get; }
        public int SamplingRate { get; }

        /// <summary>Version 1 is only read.</summary>
        public bool CanBeSaved => Version >= 2;

        public bool IsLossless => Scheme != AudioSignatureScheme.L4 && SamplingRate == AudioSignature.MaximumSamplingRate;

        /// <summary>The samples (at AudioSignature.MaximumSamplingRate) per stored value.</summary>
        internal int SamplesPerValue => AudioSignature.MaximumSamplingRate / SamplingRate;

        /// <summary>The steps per octave of the stored values (0: the values themselves).</summary>
        internal int StepsPerOctave => Scheme == AudioSignatureScheme.L4 ? 4 : 0;

        /// <summary>"2/L4/60" (an InvalidDataException that says why when it's not a format; version 1 is never written).</summary>
        public static AudioSignatureFormat Parse(string text)
        {
            if (text == null)
                throw new InvalidDataException("The audio signature has no format.");
            var parts = text.Split('/');
            if (parts.Length != 3 || parts[0] != "2")
                throw new InvalidDataException($"Unknown format of audio signature '{text}' (made by a newer version of FunscriptToolbox?).");
            // (only the ones tested: see AudioSignatureCodec)
            var scheme = parts[1] switch
            {
                "LL" => AudioSignatureScheme.LL,
                "L4" => AudioSignatureScheme.L4,
                _ => throw new InvalidDataException($"Audio signature '{text}': unknown precision '{parts[1]}' (LL: lossless, L4: steps of 1/4 octave).")
            };
            var rate = parts[2] switch
            {
                "120" => 120,
                "60" => 60,
                "30" => 30,
                _ => throw new InvalidDataException($"Audio signature '{text}': unknown rate '{parts[2]}' (120, 60 or 30 values per second).")
            };
            return new AudioSignatureFormat(2, scheme, rate);
        }

        public override string ToString() => $"{Version}/{Scheme}/{SamplingRate}";
    }
}
