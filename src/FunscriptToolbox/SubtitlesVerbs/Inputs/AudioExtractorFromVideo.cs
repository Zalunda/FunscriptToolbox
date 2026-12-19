using FunscriptToolbox.SubtitlesVerbs.Infra;
using Newtonsoft.Json;
using System.Collections.Generic;
using System;
using System.IO;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Inputs
{
    [ConfigDoc("The audio of the scene (all its parts, one after the other, as one audio): what the transcribers, the audio clips sent to the AI and the timing refiner use. Kept next to the scene as '<scene>.<id>.wav'.")]
    public class AudioExtractorFromVideo : AudioExtractor
    {
        [ConfigDoc("Additional ffmpeg parameters for the extraction (ex. a filter: \"-af \\\"loudnorm\\\"\"). Empty: the audio as it is.",
            Advice = "Keep this one as it is (the original audio) and make a filtered version with an AudioExtractorFromPcm: the steps can then use one or the other.")]
        [JsonProperty(Order = 10, Required = Required.DisallowNull)]
        public string FfmpegParameters { get; set; } = "";

        protected override void DescribeDataFlow(Infra.WorkerDataFlow flow)
        {
            base.DescribeDataFlow(flow);
            flow.Input(Infra.DataKind.Video, "video", "audio");
        }

        protected override bool IsPrerequisitesMet(SubtitleGeneratorContext context, out string reason)
        {
            reason = null;
            return true;
        }

        protected override void DoWork(
            SubtitleGeneratorContext context)
        {
            var audioExtraction = context.WIP.AudioExtractions.First(t => t.Id == this.Id);
            // (the samples of each part, put together at the end in an array of the exact size: one part, its array as it is; was a
            //  MemoryStream that grows by doubling, then copied, up to 4 times the size of the audio at once, ex. 460 MB for an hour)
            var partsData = new List<byte[]>();

            // The initial TimelineMap only has filenames. We now populate the durations, while accumulating the PcmAudioData
            var currentOffset = TimeSpan.Zero;
            var newSegments = new List<TimelineSegment>();

            // All the parts with the lock 'VID' kept: the parts of several scenes are not mixed (each scene gets all its audio before the next one)
            var segments = context.WIP.TimelineMap.Segments.ToArray();
            using (context.Locks.VideoSource.Acquire(segments.Length > 1
                ? $"ffmpeg: extracting the audio of the {segments.Length} parts"
                : "ffmpeg: extracting audio from the video"))
            {
                foreach (var segment in segments)
                {
                    string fullPartPath = Path.Combine(context.WIP.ParentPath, segment.Filename);

                    context.WriteInfo($"   Extracting PCM audio from '{Path.GetFileName(fullPartPath)}'...");
                    PcmAudio partPcm = context.RunStep(
                        $"Extract the audio from '{Path.GetFileName(fullPartPath)}'",
                        _ => context.FfmpegHelper.ExtractPcmAudio(fullPartPath, this.FfmpegParameters));
                    partsData.Add(partPcm.Data);

                    // Add the updated segment with its real duration to our new list.
                    newSegments.Add(new TimelineSegment(segment.Filename, partPcm.Duration, currentOffset));
                    currentOffset += partPcm.Duration;
                }
            }

            // Replace the old TimelineMap with the new one that includes durations.
            context.WIP.TimelineMap = new TimelineMap(newSegments.ToArray());

            byte[] mergedData;
            if (partsData.Count == 1)
            {
                mergedData = partsData[0];
            }
            else
            {
                mergedData = new byte[partsData.Sum(d => (long)d.Length)];
                var position = 0;
                foreach (var data in partsData)
                {
                    Array.Copy(data, 0, mergedData, position, data.Length);
                    position += data.Length;
                }
            }
            partsData.Clear();
            var finalMergedPcm = new PcmAudio(16000, mergedData);
            audioExtraction.SetPcmAudio(context, finalMergedPcm);

            context.WIP.Save();
        }
    }
}