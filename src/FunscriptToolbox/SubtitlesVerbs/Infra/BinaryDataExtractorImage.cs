using FunscriptToolbox.SubtitlesVerbs.Inputs;
using Newtonsoft.Json;
using System;
using System.IO;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    [ConfigDoc("Adds to each subtitle sent to the AI a screenshot of the video, taken in the middle of the subtitle (FfmpegFilter: ex. the left eye of a VR video, a resize); AddContextNodes: also screenshots of the gaps between the subtitles.")]
    public class BinaryDataExtractorImage : BinaryDataExtractor
    {
        public override BinaryDataType DataType => BinaryDataType.Image;

        [ConfigDoc("The ffmpeg options before the input: what decodes the video (ex. an NVIDIA graphic card: \"-hwaccel cuda -hwaccel_output_format cuda\"). null: the CPU.",
            Advice = "Set by 'video-decoder-choice', with DecodeFilter.")]
        [JsonProperty(Order = 8)]
        internal string InputOptions { get; set; }

        [ConfigDoc("The ffmpeg filter right after the decoding, before FfmpegFilter: it depends on what decodes the video, and must give the whole image in the memory " +
            "(ex. an NVIDIA graphic card: \"scale_cuda=format=yuv420p,hwdownload,format=yuv420p\"). null: none (the CPU).",
            Advice = "Set by 'video-decoder-choice', with InputOptions. Measured on IPVR-399 (8K VR): 2.05 s per screenshot with an NVIDIA card instead of 3.35 s, the same image.")]
        [JsonProperty(Order = 9)]
        internal string DecodeFilter { get; set; }

        [ConfigDoc("The ffmpeg filter applied to each screenshot (taken in the middle of the subtitle): ex. a crop of the left eye of a VR video, a resize, the time written on the image " +
            "(drawtext with '[STARTTIME]', so that the AI can anchor what it sees to the right node; its font: fontfile='[FONTFILE]', the font that comes with the application, " +
            "the same on all the systems).")]
        [JsonProperty(Order = 10)]
        internal string FfmpegFilter { get; set; }

        /// <summary>In FfmpegFilter: the time of the screenshot (the text of drawtext).</summary>
        internal const string StartTimePlaceholder = "[STARTTIME]";

        /// <summary>In FfmpegFilter: the font that comes with the application (the fontfile of drawtext): the same on all the systems
        /// (a font of the system: Windows only, ex. 'C:/Windows/Fonts/Arial.ttf'; elsewhere ffmpeg needs fontconfig and a font installed).</summary>
        internal const string FontFilePlaceholder = "[FONTFILE]";

        /// <summary>The font that comes with the application: 'Fonts' next to it (see Fonts/DejaVuSans-LICENSE.txt).</summary>
        internal static string FontFilePath => Path.Combine(AppContext.BaseDirectory, "Fonts", "DejaVuSans.ttf");

        /// <summary>
        /// The whole filter of a screenshot: DecodeFilter, then FfmpegFilter, its '[STARTTIME]' replaced by this time (null: nothing) and its
        /// '[FONTFILE]' by the font of the application. null: none.
        /// </summary>
        internal string GetFullFilter(string startTime)
        {
            var filter = this.FfmpegFilter;
            if (filter != null)
            {
                filter = filter.Replace(StartTimePlaceholder, startTime == null ? string.Empty : FfmpegHelper.EscapeFfmpegDrawtext(startTime));
                if (filter.Contains(FontFilePlaceholder))
                {
                    var font = FontFilePath;
                    if (!File.Exists(font))
                        throw new Exception($"The font of the screenshots ('{FontFilePlaceholder}' in FfmpegFilter) is not there: '{font}'. It comes with the application: install it again.");
                    filter = filter.Replace(FontFilePlaceholder, FfmpegHelper.EscapeFfmpegQuotedPath(font));
                }
            }
            var parts = new[] { this.DecodeFilter, filter }.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
            return parts.Length == 0 ? null : string.Join(",", parts);
        }
    }
}