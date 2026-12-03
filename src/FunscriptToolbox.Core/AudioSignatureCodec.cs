using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace FunscriptToolbox.Core
{
    /// <summary>
    /// How the samples of an audio signature (16 bits, the peaks of the audio, NbSamplesPerSecond: 120) are stored, by the 'Version'
    /// of the signature:
    /// - "1.0": gzip of the samples (2 bytes each, big-endian). Still read (the signatures made before).
    /// - "2/[precision]/[rate]": a range coder with a small adaptive model (each value: its difference with the previous one; the
    ///   context: the level of the previous value and the size of the previous difference).
    ///   - precision: 'LL' lossless; 'L4': the log2 of the value, in steps of 1/4 octave (~19%).
    ///   - rate: the values stored per second, 120, 60 or 30; lower than NbSamplesPerSecond (that it divides): each one is the
    ///     largest of its samples, and the samples between them are made again by a linear interpolation (back to NbSamplesPerSecond).
    ///   Only these (tested); the code takes any count of steps per octave (Quantize), but fewer than 3 was never tested.
    ///   Ex. "2/LL/120" (lossless, ~26% smaller than "1.0"), "2/L4/120" (~27% of "1.0"), "2/L4/60" (~14% of "1.0"). Tested: the
    ///   offsets found by the synchronization are the same as with lossless signatures (also with a "1.0" one on the other side).
    ///   Format: the count of samples (at NbSamplesPerSecond; 4 bytes, little-endian), then the bytes of the range coder (the one
    ///   of LZMA).
    /// </summary>
    public static class AudioSignatureCodec
    {
        public const string VersionGzip = "1.0";

        /// <summary>The lossless version (for the signatures kept in memory).</summary>
        public static string Lossless(int nbSamplesPerSecond) => $"2/LL/{nbSamplesPerSecond}";

        /// <summary>The signature can't be read with this version (an exception that says why).</summary>
        public static void Validate(string version, int nbSamplesPerSecond)
        {
            if (version != VersionGzip)
                Parse(version, nbSamplesPerSecond);
        }

        public static bool IsLossless(string version, int nbSamplesPerSecond)
        {
            if (version == VersionGzip)
                return true;
            var format = Parse(version, nbSamplesPerSecond);
            return format.Levels == 0 && format.Factor == 1;
        }

        public static byte[] Compress(ushort[] samples, int nbSamplesPerSecond, string version)
        {
            if (version == VersionGzip)
                return GzipCodec.Compress(samples);
            var format = Parse(version, nbSamplesPerSecond);
            var values = format.Factor == 1 ? samples : Largest(samples, format.Factor);
            if (format.Levels > 0)
                values = Quantize(values, format.Levels);
            return RangeCoderCodec.Compress(values, samples.Length);
        }

        public static ushort[] Decompress(byte[] data, int nbSamplesPerSecond, string version)
        {
            if (version == VersionGzip)
                return GzipCodec.Decompress(data);
            var format = Parse(version, nbSamplesPerSecond);
            var count = RangeCoderCodec.GetSampleCount(data);
            var values = RangeCoderCodec.Decompress(data, (int)(((long)count + format.Factor - 1) / format.Factor));
            if (format.Levels > 0)
                values = Dequantize(values, format.Levels);
            return format.Factor == 1 ? values : Interpolate(values, format.Factor, count);
        }

        /// <summary>The count of samples (without decoding them when the format says it).</summary>
        public static int GetSampleCount(byte[] data, int nbSamplesPerSecond, string version)
        {
            if (version == VersionGzip)
                return GzipCodec.Decompress(data).Length;
            Parse(version, nbSamplesPerSecond);
            return RangeCoderCodec.GetSampleCount(data);
        }

        /// <summary>A version of the family "2/[precision]/[rate]": Levels (0: lossless), Factor (the samples per stored value).</summary>
        private static (int Levels, int Factor) Parse(string version, int nbSamplesPerSecond)
        {
            if (version == null)
                throw new InvalidDataException("The audio signature has no version.");
            var parts = version.Split('/');
            if (parts.Length != 3 || parts[0] != "2")
                throw new InvalidDataException($"Unknown version of audio signature '{version}' (made by a newer version of FunscriptToolbox?).");
            // (only the ones tested: see the class)
            int levels;
            if (parts[1] == "LL")
                levels = 0;
            else if (parts[1] == "L4")
                levels = 4;
            else
                throw new InvalidDataException($"Audio signature '{version}': unknown precision '{parts[1]}' (LL: lossless, L4: steps of 1/4 octave).");
            var rate = parts[2] switch { "120" => 120, "60" => 60, "30" => 30, _ => 0 };
            if (rate == 0)
                throw new InvalidDataException($"Audio signature '{version}': unknown rate '{parts[2]}' (120, 60 or 30 values per second).");
            if (nbSamplesPerSecond <= 0 || rate > nbSamplesPerSecond || nbSamplesPerSecond % rate != 0)
                throw new InvalidDataException($"Audio signature '{version}': its rate ({rate}) must divide {nbSamplesPerSecond} (the samples per second).");
            return (levels, nbSamplesPerSecond / rate);
        }

        /// <summary>The largest sample of each group of 'factor' samples (the peaks are kept).</summary>
        private static ushort[] Largest(ushort[] samples, int factor)
        {
            var values = new ushort[(samples.Length + factor - 1) / factor];
            for (var i = 0; i < samples.Length; i++)
                values[i / factor] = Math.Max(values[i / factor], samples[i]);
            return values;
        }

        /// <summary>The samples between the stored values (each one at the middle of its group), by a linear interpolation.</summary>
        private static ushort[] Interpolate(ushort[] values, int factor, int count)
        {
            var samples = new ushort[count];
            if (values.Length == 0)
                return samples;
            for (var i = 0; i < count; i++)
            {
                var position = (i + 0.5) / factor - 0.5;
                var k = (int)Math.Floor(position);
                var weight = position - k;
                var before = values[Math.Min(Math.Max(k, 0), values.Length - 1)];
                var after = values[Math.Min(Math.Max(k + 1, 0), values.Length - 1)];
                samples[i] = (ushort)Math.Round(before * (1 - weight) + after * weight);
            }
            return samples;
        }

        private static ushort[] Quantize(ushort[] values, int levels)
        {
            var result = new ushort[values.Length];
            for (var i = 0; i < values.Length; i++)
                result[i] = (ushort)Math.Round(Math.Log(values[i] + 1.0, 2) * levels);
            return result;
        }

        private static ushort[] Dequantize(ushort[] values, int levels)
        {
            var result = new ushort[values.Length];
            for (var i = 0; i < values.Length; i++)
                result[i] = (ushort)Math.Min(Math.Max(Math.Round(Math.Pow(2, values[i] / (double)levels) - 1), 0), ushort.MaxValue);
            return result;
        }

        private static class GzipCodec
        {
            public static byte[] Compress(ushort[] samples)
            {
                var bytes = new byte[samples.Length * 2];
                for (var i = 0; i < samples.Length; i++)
                {
                    bytes[2 * i] = (byte)(samples[i] >> 8);
                    bytes[2 * i + 1] = (byte)(samples[i] & 0xFF);
                }
                var memoryStream = new MemoryStream();
                using (var gzipStream = new GZipStream(memoryStream, CompressionLevel.Optimal))
                    gzipStream.Write(bytes, 0, bytes.Length);
                return memoryStream.ToArray();
            }

            public static ushort[] Decompress(byte[] data)
            {
                var output = new MemoryStream();
                using (var gzipStream = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
                    gzipStream.CopyTo(output);
                var bytes = output.GetBuffer();
                var samples = new ushort[output.Length / 2];
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = (ushort)(bytes[2 * i] << 8 | bytes[2 * i + 1]);
                return samples;
            }
        }

        private static class RangeCoderCodec
        {
            // (the classes of a value: its count of bits, 0..17)
            private const int Classes = 18;
            private const int ProbabilityBits = 12;
            private const int AdaptationShift = 5;
            // (the bits under the leading 1 of a difference that have their own context; the others: by class and position)
            private const int ModeledMantissaBits = 2;

            /// <param name="sampleCount">The count of samples of the signature (in the header; the values: fewer when they are groups).</param>
            public static byte[] Compress(ushort[] values, int sampleCount)
            {
                var coder = new RangeCoder(sampleCount, values.Length);
                Code(coder, values);
                return coder.Finish();
            }

            public static ushort[] Decompress(byte[] data, int valueCount)
            {
                var values = new ushort[valueCount];
                Code(new RangeCoder(data), values);
                return values;
            }

            public static int GetSampleCount(byte[] data)
            {
                if (data.Length < 4)
                    throw new InvalidDataException("The audio signature is too short.");
                var count = BitConverter.ToInt32(data, 0);
                if (!BitConverter.IsLittleEndian)
                    count = (int)((uint)count >> 24 | ((uint)count >> 8 & 0xFF00) | ((uint)count << 8 & 0xFF0000) | (uint)count << 24);
                // (more than ~9 days at 120/s: not a signature)
                if (count < 0 || count > 100_000_000)
                    throw new InvalidDataException("The audio signature is damaged (its count of samples).");
                return count;
            }

            private static int Class(int value)
            {
                var c = 0;
                while (value > 0) { c++; value >>= 1; }
                return c;
            }

            /// <summary>Encodes or decodes (the same model on both sides: the coder gives the bit it codes).</summary>
            private static void Code(RangeCoder coder, ushort[] samples)
            {
                var contexts = Classes * Classes;
                var classTree = NewProbabilities(contexts * 32);
                var signs = NewProbabilities(contexts * Classes);
                var mantissa = NewProbabilities(Classes * Classes * 8);
                var lowBits = NewProbabilities(Classes * Classes);
                var previousDifference = 0;
                for (var i = 0; i < samples.Length; i++)
                {
                    int previous = i > 0 ? samples[i - 1] : 0;
                    var level = Math.Min(Class(previous), Classes - 1);
                    var context = level * Classes + Math.Min(Class(Math.Abs(previousDifference)), Classes - 1);

                    var difference = coder.Decoding ? 0 : samples[i] - previous;
                    var magnitude = Math.Abs(difference);

                    // Its class, with a tree of 5 bits.
                    var magnitudeClass = Class(magnitude);
                    var node = 1;
                    for (var bit = 4; bit >= 0; bit--)
                        node = node * 2 + coder.Bit(ref classTree[context * 32 + node], (magnitudeClass >> bit) & 1);
                    magnitudeClass = node - 32;
                    // (a difference of 16 bits at most)
                    if (magnitudeClass > 16)
                        throw new InvalidDataException("The audio signature is damaged.");

                    // The bits under its leading 1.
                    var value = magnitudeClass > 0 ? 1 : 0;
                    for (var bit = magnitudeClass - 2; bit >= 0; bit--)
                    {
                        var input = (magnitude >> bit) & 1;
                        value = value * 2 + (magnitudeClass - 2 - bit < ModeledMantissaBits
                            ? coder.Bit(ref mantissa[(magnitudeClass * Classes + level) * 8 + value], input)
                            : coder.Bit(ref lowBits[magnitudeClass * Classes + bit], input));
                    }
                    magnitude = value;

                    // Its sign.
                    difference = magnitude != 0 && coder.Bit(ref signs[context * Classes + magnitudeClass], difference < 0 ? 1 : 0) == 1
                        ? -magnitude
                        : magnitude;

                    if (coder.Decoding)
                    {
                        var sample = previous + difference;
                        if (sample < 0 || sample > ushort.MaxValue)
                            throw new InvalidDataException("The audio signature is damaged.");
                        samples[i] = (ushort)sample;
                    }
                    previousDifference = difference;
                }
            }

            private static ushort[] NewProbabilities(int count)
            {
                var probabilities = new ushort[count];
                for (var i = 0; i < count; i++)
                    probabilities[i] = 1 << (ProbabilityBits - 1);
                return probabilities;
            }

            /// <summary>The binary range coder of LZMA (probabilities of 12 bits, adapted after each bit).</summary>
            private sealed class RangeCoder
            {
                private const uint TopValue = 1 << 24;
                public bool Decoding { get; }

                // (encoder)
                private readonly List<byte> r_output;
                private ulong m_low;
                private uint m_range = 0xFFFFFFFF;
                private byte m_cache;
                private long m_cacheSize = 1;
                // (decoder)
                private readonly byte[] r_input;
                private int m_position;
                private uint m_code;

                public RangeCoder(int sampleCount, int valueCount)
                {
                    r_output = new List<byte>(valueCount + 16);
                    for (var i = 0; i < 4; i++)
                        r_output.Add((byte)(sampleCount >> (8 * i)));
                }

                public RangeCoder(byte[] input)
                {
                    Decoding = true;
                    r_input = input;
                    m_position = 4;
                    for (var i = 0; i < 5; i++)
                        m_code = (m_code << 8) | NextByte();
                }

                private byte NextByte()
                {
                    if (m_position >= r_input.Length)
                        throw new InvalidDataException("The audio signature is damaged (too short).");
                    return r_input[m_position++];
                }

                public int Bit(ref ushort probability, int bit)
                {
                    var bound = (m_range >> ProbabilityBits) * probability;
                    if (Decoding)
                    {
                        if (m_code < bound)
                        {
                            m_range = bound;
                            bit = 0;
                        }
                        else
                        {
                            m_code -= bound;
                            m_range -= bound;
                            bit = 1;
                        }
                        while (m_range < TopValue)
                        {
                            m_range <<= 8;
                            m_code = (m_code << 8) | NextByte();
                        }
                    }
                    else
                    {
                        if (bit == 0)
                            m_range = bound;
                        else
                        {
                            m_low += bound;
                            m_range -= bound;
                        }
                        while (m_range < TopValue)
                        {
                            m_range <<= 8;
                            ShiftLow();
                        }
                    }
                    if (bit == 0)
                        probability += (ushort)(((1 << ProbabilityBits) - probability) >> AdaptationShift);
                    else
                        probability -= (ushort)(probability >> AdaptationShift);
                    return bit;
                }

                private void ShiftLow()
                {
                    if ((uint)m_low < 0xFF000000u || (m_low >> 32) != 0)
                    {
                        var carry = (byte)(m_low >> 32);
                        var temp = m_cache;
                        do
                        {
                            r_output.Add((byte)(temp + carry));
                            temp = 0xFF;
                        }
                        while (--m_cacheSize != 0);
                        m_cache = (byte)((uint)m_low >> 24);
                    }
                    m_cacheSize++;
                    m_low = (m_low & 0x00FFFFFF) << 8;
                }

                public byte[] Finish()
                {
                    for (var i = 0; i < 5; i++)
                        ShiftLow();
                    return r_output.ToArray();
                }
            }
        }
    }
}
