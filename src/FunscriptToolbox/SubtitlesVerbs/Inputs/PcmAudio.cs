using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace FunscriptToolbox.SubtitlesVerbs.Inputs
{
    public class PcmAudio
    {
        private const int NbBytesPerSamples = 2;

        public int SamplingRate { get; }

        private Func<byte[]> r_loadPcmFunc;
        private byte[] r_data = null;
        // (the samples are read when they're needed; the last time they were used: released after a while, see ReleaseIdleSamples)
        private readonly object r_dataLock = new object();
        private long m_lastAccessMs;
        private bool m_isTracked;

        [JsonIgnore]
        public byte[] Data
        {
            get
            {
                lock (r_dataLock)
                {
                    m_lastAccessMs = Environment.TickCount64;
                    if (r_data == null)
                    {
                        r_data = r_loadPcmFunc();
                        TrackIfFromFile();
                    }
                    return r_data;
                }
            }
        }
        [JsonIgnore]
        public TimeSpan Offset { get; }
        public TimeSpan Duration { get; }
        [JsonIgnore]
        public TimeSpan StartTime => this.Offset;
        [JsonIgnore]
        public TimeSpan EndTime => this.Offset + this.Duration;

        [JsonConstructor]
        public PcmAudio(int samplingRate, TimeSpan duration, TimeSpan? offset = null)
        {
            SamplingRate = samplingRate;
            r_data = null;
            Duration = duration;
            Offset = offset ?? TimeSpan.Zero;
        }


        public PcmAudio(int samplingRate, byte[] data, TimeSpan? offset = null)
            : this(samplingRate, IndexToTimeSpan(data.Length, samplingRate), offset)
        {
            r_data = data;
        }

        internal void RegisterLoadPcmFunc(Func<byte[]> loadPcmFunc)
        {
            lock (r_dataLock)
            {
                r_loadPcmFunc = loadPcmFunc;
                // (ex. an audio just extracted, written in its .wav: can be released, see ReleaseIdleSamples)
                if (r_data != null)
                {
                    m_lastAccessMs = Environment.TickCount64;
                    TrackIfFromFile();
                }
            }
        }

        // ---- The samples in memory: each scene keeps its audio as long as the application runs. Read when a step (or the Review editor)
        //      needs them, released when they're not used for a while (see ReleaseIdleSamples), read again from the .wav when needed ----

        // (the audios of a scene, kept in its .wav, whose samples were read at least once; weak: a scene started again drops its old audio)
        private static readonly List<WeakReference<PcmAudio>> rs_fromFile = new List<WeakReference<PcmAudio>>();

        // (under r_dataLock; once by audio, it stays in the list while it exists, its samples in memory or not)
        private void TrackIfFromFile()
        {
            if (m_isTracked || r_data == null || r_loadPcmFunc == null)
                return;
            m_isTracked = true;
            lock (rs_fromFile)
                rs_fromFile.Add(new WeakReference<PcmAudio>(this));
        }

        // (copied, then each audio locked alone: Data takes its r_dataLock, then rs_fromFile; the other way here would be a deadlock)
        private static PcmAudio[] GetTracked()
        {
            lock (rs_fromFile)
            {
                rs_fromFile.RemoveAll(reference => !reference.TryGetTarget(out _));
                return rs_fromFile.Select(reference => reference.TryGetTarget(out var audio) ? audio : null).Where(audio => audio != null).ToArray();
            }
        }

        /// <summary>
        /// Releases the samples of the audios of the scenes not used for 'idleFor'; read again from their .wav the next time they're needed
        /// (a step that has them, its own reference, keeps them until it's done). Returns the number of bytes released.
        /// </summary>
        public static long ReleaseIdleSamples(TimeSpan idleFor)
        {
            var nowMs = Environment.TickCount64;
            long released = 0;
            foreach (var audio in GetTracked())
            {
                lock (audio.r_dataLock)
                {
                    if (audio.r_data == null || audio.r_loadPcmFunc == null || nowMs - audio.m_lastAccessMs < idleFor.TotalMilliseconds)
                        continue;
                    released += audio.r_data.LongLength;
                    audio.r_data = null;
                }
            }
            return released;
        }

        public PcmAudio(IEnumerable<PcmAudio> parts)
        {
            SamplingRate = parts.First().SamplingRate;
            var dataBuilder = new MemoryStream();
            foreach (var part in parts)
            { 
                dataBuilder.Write(part.Data, 0, part.Data.Length);
            }
            r_data = dataBuilder.ToArray();
            Duration = IndexToTimeSpan(r_data.Length, SamplingRate);
            Offset = TimeSpan.Zero;
        }

        public PcmAudio ExtractSnippet(TimeSpan startTime, TimeSpan endTime)
        {
            var data = this.Data;
            var startIndex = Math.Max(0, TimeSpanToIndex(startTime));
            var endIndex = Math.Min(TimeSpanToIndex(endTime), data.Length);
            var durationLength = endIndex - startIndex;

            byte[] snippetData = new byte[durationLength];
            Array.Copy(data, startIndex, snippetData, 0, durationLength);

            return new PcmAudio(SamplingRate, snippetData, startTime);
        }

        public PcmAudio GetSilenceAudio(TimeSpan duration)
        {
            var data = new byte[TimeSpanToIndex(duration)];
            return new PcmAudio(SamplingRate, data);
        }

        public float[] ToFloat()
        {
            byte[] bytes = this.Data;
            int numSamples = bytes.Length / 2;
            float[] samples = new float[numSamples];

            for (int i = 0; i < numSamples; i++)
            {
                short sample = (short)(bytes[i * 2] | (bytes[i * 2 + 1] << 8));
                samples[i] = sample / 32768.0f;
            }

            return samples;
        }

        /// <param name="samples">The samples of ToFloat if the caller has them already (null: made here; a copy of 2 times the size of the audio).</param>
        public float[] ToPeak(int frameSizeInMs, float[] samples = null)
        {
            samples ??= this.ToFloat();
            int frameSize = (SamplingRate * frameSizeInMs) / 1000;
            int n = samples.Length / frameSize;
            float[] peaks = new float[n];
            for (int i = 0; i < n; i++)
            {
                float maxAbs = 0f;
                int offset = i * frameSize;
                for (int j = 0; j < frameSize; j++)
                {
                    float abs = Math.Abs(samples[offset + j]);
                    if (abs > maxAbs)
                        maxAbs = abs;
                }
                peaks[i] = maxAbs;
            }
            return peaks;
        }

        /// <summary>The audio as a .wav file (the samples as they are, after a 44-bytes header: mono, 16 bits, at its sampling rate). No ffmpeg needed.</summary>
        public byte[] ToWavBytes()
        {
            var data = this.Data;
            var header = CreateWavHeader(this.SamplingRate, data.Length);
            var bytes = new byte[header.Length + data.Length];
            Array.Copy(header, bytes, header.Length);
            Array.Copy(data, 0, bytes, header.Length, data.Length);
            return bytes;
        }

        /// <summary>
        /// Writes the audio as a .wav file (see ToWavBytes), without a copy of the samples in memory; under a temporary name, then renamed (a
        /// file that is there is complete).
        /// </summary>
        public void WriteWavFile(string path)
        {
            var data = this.Data;
            var tempPath = path + ".temp";
            using (var file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var header = CreateWavHeader(this.SamplingRate, data.Length);
                file.Write(header, 0, header.Length);
                file.Write(data, 0, data.Length);
            }
            File.Move(tempPath, path, overwrite: true);
        }

        /// <summary>
        /// The samples of a .wav file written by WriteWavFile (PCM, mono, 16 bits, at 'expectedSamplingRate'): its 'data' chunk, read directly
        /// (the other chunks skipped). Another format: an error (the file was changed by something else).
        /// </summary>
        public static byte[] ReadWavData(string path, int expectedSamplingRate)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var reader = new BinaryReader(file);
            string Tag() => Encoding.ASCII.GetString(reader.ReadBytes(4));
            if (Tag() != "RIFF") throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a .wav file (no 'RIFF').");
            reader.ReadInt32();
            if (Tag() != "WAVE") throw new InvalidDataException($"'{Path.GetFileName(path)}' is not a .wav file (no 'WAVE').");
            var hasFormat = false;
            while (file.Position + 8 <= file.Length)
            {
                var chunk = Tag();
                var size = reader.ReadInt32();
                if (chunk == "fmt ")
                {
                    var format = reader.ReadInt16();
                    var channels = reader.ReadInt16();
                    var samplingRate = reader.ReadInt32();
                    reader.ReadInt32();
                    reader.ReadInt16();
                    var bits = reader.ReadInt16();
                    if (format != 1 || channels != 1 || bits != NbBytesPerSamples * 8 || samplingRate != expectedSamplingRate)
                        throw new InvalidDataException($"'{Path.GetFileName(path)}': PCM mono {NbBytesPerSamples * 8} bits at {expectedSamplingRate} Hz expected " +
                            $"(it's format {format}, {channels} channel(s), {bits} bits, {samplingRate} Hz).");
                    hasFormat = true;
                    file.Seek(size - 16 + (size & 1), SeekOrigin.Current);
                }
                else if (chunk == "data")
                {
                    if (!hasFormat) throw new InvalidDataException($"'{Path.GetFileName(path)}': its 'data' comes before its 'fmt '.");
                    var data = reader.ReadBytes(size);
                    if (data.Length != size) throw new InvalidDataException($"'{Path.GetFileName(path)}' is incomplete ({data.Length} bytes of {size}).");
                    return data;
                }
                else
                {
                    file.Seek(size + (size & 1), SeekOrigin.Current);
                }
            }
            throw new InvalidDataException($"'{Path.GetFileName(path)}' has no 'data' (the samples).");
        }

        /// <summary>The header of a .wav file of PCM samples (mono, 16 bits), followed by 'dataLength' bytes of samples.</summary>
        public static byte[] CreateWavHeader(int samplingRate, int dataLength)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataLength);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            writer.Write(16);
            writer.Write((short)1);                                     // PCM
            writer.Write((short)1);                                     // mono
            writer.Write(samplingRate);
            writer.Write(samplingRate * NbBytesPerSamples);             // bytes per second
            writer.Write((short)NbBytesPerSamples);                     // bytes per sample
            writer.Write((short)(NbBytesPerSamples * 8));               // bits per sample
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(dataLength);
            writer.Flush();
            return stream.ToArray();
        }

        private static TimeSpan IndexToTimeSpan(int index, int samplingRate) => TimeSpan.FromSeconds((double)index / samplingRate / NbBytesPerSamples);
        private int TimeSpanToIndex(TimeSpan index) => (int)(index.TotalSeconds * SamplingRate) * NbBytesPerSamples;
    }
}