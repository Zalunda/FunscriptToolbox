using FunscriptToolbox.Core;
using FunscriptToolbox.Core.Infra;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace AudioSynchronization
{
    public static class AudioTracksAnalyzer
    {
        public static AudioSignature ExtractSignature(string filename, int nbSamplesPerSeconds = 120)
        {
            return AudioSignature.FromSamples(
                nbSamplesPerSeconds,
                ExtractSamples(filename, nbSamplesPerSeconds).ToArray());
        }

        /// <summary>The peaks of the first audio stream: ffmpeg gives its samples (16 bits, mono) on its standard output, read as they come.</summary>
        private static IEnumerable<ushort> ExtractSamples(string filename, int nbSamplesPerSeconds)
        {
            var nbSamplesPerPeak = 200;

            var mediaInfo = Ffmpeg.Probe(filename);
            var audioStream = mediaInfo.Audio
                ?? throw new InvalidOperationException($"'{Path.GetFileName(filename)}' has no audio.");
            var peaks = new List<ushort>();
            Ffmpeg.Run(
                $"-i \"{filename}\" -map 0:{audioStream.Index} -f s16le -acodec pcm_s16le -vn -ac 1 -ar {nbSamplesPerSeconds * nbSamplesPerPeak} pipe:1",
                new FfmpegRunOptions
                {
                    ReadOutput = (stream, _) =>
                    {
                        using var input = new BufferedStream(stream, 1 << 16);
                        var nbSampleInCurrentPeak = nbSamplesPerPeak / 2;
                        var maxValue = ushort.MinValue;

                        while (true)
                        {
                            var b1 = input.ReadByte();
                            var b2 = input.ReadByte();
                            if (b1 < 0 || b2 < 0)
                            {
                                peaks.Add(maxValue);
                                return Task.CompletedTask;
                            }
                            var value = (short)((b2 << 8) + b1);

                            nbSampleInCurrentPeak--;
                            if (nbSampleInCurrentPeak <= 0)
                            {
                                peaks.Add(maxValue);
                                nbSampleInCurrentPeak = nbSamplesPerPeak;
                                maxValue = ushort.MinValue;
                            }
                            else
                            {
                                maxValue = Math.Max(maxValue, (ushort)Math.Abs((int)value));
                            }
                        }
                    }
                });
            return peaks;
        }
    }
}
