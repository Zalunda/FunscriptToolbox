using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace FunscriptToolbox.Core.Infra
{
    /// <summary>What a file contains, as read by ffprobe (see <see cref="Ffmpeg.Probe"/>). A value that ffprobe doesn't give: null.</summary>
    public sealed class FfmpegMediaInfo
    {
        public string Path { get; }

        /// <summary>The duration of the file (its format; ex. none for an image).</summary>
        public TimeSpan? Duration { get; }

        public IReadOnlyList<FfmpegStreamInfo> Streams { get; }

        public IEnumerable<FfmpegStreamInfo> VideoStreams => this.Streams.Where(s => s.CodecType == "video");

        public IEnumerable<FfmpegStreamInfo> AudioStreams => this.Streams.Where(s => s.CodecType == "audio");

        /// <summary>The first video stream (null: none).</summary>
        public FfmpegStreamInfo Video => this.VideoStreams.FirstOrDefault();

        /// <summary>The first audio stream (null: none).</summary>
        public FfmpegStreamInfo Audio => this.AudioStreams.FirstOrDefault();

        private FfmpegMediaInfo(string path, TimeSpan? duration, IReadOnlyList<FfmpegStreamInfo> streams)
        {
            this.Path = path;
            this.Duration = duration;
            this.Streams = streams;
        }

        /// <summary>From the output of 'ffprobe -print_format json -show_format -show_streams'.</summary>
        internal static FfmpegMediaInfo FromJson(string path, JObject json)
        {
            var streams = (json["streams"] as JArray ?? new JArray())
                .OfType<JObject>()
                .Select(s => new FfmpegStreamInfo(
                    index: (int?)s["index"] ?? -1,
                    codecType: (string)s["codec_type"],
                    codecName: (string)s["codec_name"],
                    width: (int?)s["width"],
                    height: (int?)s["height"],
                    pixelFormat: (string)s["pix_fmt"],
                    framerate: ParseRate((string)s["avg_frame_rate"]),
                    duration: ParseSeconds((string)s["duration"]),
                    sampleRate: int.TryParse((string)s["sample_rate"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rate) ? rate : null,
                    channels: (int?)s["channels"]))
                .ToArray();
            return new FfmpegMediaInfo(path, ParseSeconds((string)json["format"]?["duration"]), streams);
        }

        /// <summary>'2292.459000' (seconds) => a TimeSpan; null when missing or 'N/A'.</summary>
        private static TimeSpan? ParseSeconds(string text)
            => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? TimeSpan.FromSeconds(seconds) : null;

        /// <summary>
        /// '60000/1001' => 59.94: rounded to 3 decimals, like Xabe.FFmpeg did (the frame rates written in the ffmpeg filters, ex. 'fps=59.94',
        /// stay the same). null: '0/0' (unknown, ex. an audio stream).
        /// </summary>
        private static double? ParseRate(string text)
        {
            var parts = text?.Split('/');
            if (parts?.Length != 2
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator)
                || numerator <= 0 || denominator <= 0)
                return null;
            return Math.Round(numerator / denominator, 3);
        }
    }

    /// <summary>A stream of a file (ffprobe). The frame rate: its average ('avg_frame_rate'; ex. 22.881 for a variable frame rate).</summary>
    public sealed class FfmpegStreamInfo
    {
        /// <summary>Its index in the file (ex. for '-map 0:1').</summary>
        public int Index { get; }
        /// <summary>'video', 'audio', 'subtitle', 'data'...</summary>
        public string CodecType { get; }
        public string CodecName { get; }
        public int? Width { get; }
        public int? Height { get; }
        public string PixelFormat { get; }
        public double? Framerate { get; }
        public TimeSpan? Duration { get; }
        public int? SampleRate { get; }
        public int? Channels { get; }

        public FfmpegStreamInfo(int index, string codecType, string codecName, int? width, int? height, string pixelFormat, double? framerate, TimeSpan? duration, int? sampleRate, int? channels)
        {
            this.Index = index;
            this.CodecType = codecType;
            this.CodecName = codecName;
            this.Width = width;
            this.Height = height;
            this.PixelFormat = pixelFormat;
            this.Framerate = framerate;
            this.Duration = duration;
            this.SampleRate = sampleRate;
            this.Channels = channels;
        }
    }
}
