using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Inputs;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    /// <summary>
    /// A step that produces a Track (kept in the .wipsubtitles under its Id): the transcribers, the transforms and the imports. What they
    /// have in common is here (the track, the import / export of a '.Worker.&lt;id&gt;.srt', PauseOnFirstExecution); a subclass gives the
    /// language of what it produces, and does the work (DoWorkInternal).
    /// </summary>
    public abstract class TrackProducer : SubtitleWorker
    {
        [ConfigDoc("Metadata of this step that the next steps don't receive (ex. \"TimingTrace\", only useful to debug). ',' = several. null: none.")]
        [JsonProperty(Order = 6)]
        public string PrivateMetadataNames { get; set; }

        [ConfigDoc("Writes the result with all its metadata in '<video>.Worker.<id>.srt'. A '<video>.Worker.<id>.import.srt' (edited) is imported instead of doing the step " +
            "(the old result is kept as '<id>-OLD').",
            Advice = "Useful to look at the result of a step in a subtitle editor, or to fix it by hand.")]
        [JsonProperty(Order = 7)]
        public bool ExportMetadataSrt { get; set; } = false;

        [ConfigDoc("The first time the step is reached, the scene pauses before doing it, like 'Pause scene' (to look at the result of the steps before it); " +
            "'Resume scene' continues: the step is done. Paused once per scene (also after a restart of the application, it's saved in the .wipsubtitles).")]
        [JsonProperty(Order = 8)]
        public bool PauseOnFirstExecution { get; set; } = false;

        /// <summary>The language of the text produced.</summary>
        protected abstract Language GetTrackLanguage(SubtitleGeneratorContext context);

        protected abstract string GetMetadataProduced();

        protected abstract void DoWorkInternal(SubtitleGeneratorContext context, Track track);

        protected override void DescribeDataFlow(WorkerDataFlow flow)
        {
            base.DescribeDataFlow(flow);
            flow.Output(DataKind.Track, this.Id);
            if (this.ExportMetadataSrt)
                flow.Output(DataKind.File, $".Worker.{this.Id}.srt");
        }

        // (the list of the tracks: read / changed with the lock of the .wipsubtitles, a step can run in the background, see RunsInBackground)
        protected override bool IsFinished(SubtitleGeneratorContext context)
        {
            var isFinished = false;
            context.WIP.ExecuteLocked(() => isFinished = context.WIP.Tracks.Any(t => t.Id == this.Id && t.IsFinished));
            return isFinished;
        }

        protected override void EnsureDataObjectExists(SubtitleGeneratorContext context)
        {
            context.WIP.ExecuteLocked(() =>
            {
                if (!context.WIP.Tracks.Any(t => t.Id == this.Id))
                {
                    context.WIP.Tracks.Add(new Track(
                        this.Id,
                        this.GetMetadataProduced(),
                        GetPrivateMetadataNamesArray(this.PrivateMetadataNames),
                        GetTrackLanguage(context)));
                }
            });
        }

        protected override void DoWork(SubtitleGeneratorContext context)
        {
            Track track = null;
            context.WIP.ExecuteLocked(() => track = context.WIP.Tracks.FirstOrDefault(t => t.Id == this.Id));
            var importedTrack = TryImportMetadatasSrt(context, track);

            if (importedTrack != null)
            {
                track = importedTrack;
            }
            else
            {
                // (the first time: the scene on hold, like 'Pause scene' (saved in the .wipsubtitles), then it waits here, at a safe point:
                //  'Resume scene' continues, the step is done)
                if (this.PauseOnFirstExecution && !track.HasPausedOnFirstExecution && context.SceneNodeId is int sceneNodeId)
                {
                    context.WriteInfo($"Paused before {TypeAndId} (PauseOnFirstExecution): to look at the result of the steps before it. 'Resume scene' continues.", ConsoleColor.Yellow);
                    track.HasPausedOnFirstExecution = true;
                    var holdReason = $"Paused before '{GetId()}' (PauseOnFirstExecution)";
                    context.WIP.IsOnHold = true;
                    context.WIP.HoldReason = holdReason;
                    context.SaveWip();
                    context.Output.SetScenePaused(sceneNodeId, true, holdReason);
                    context.PauseIfClosing();
                }
                DoWorkInternal(context, track);
            }
        }

        private Track TryImportMetadatasSrt(
            SubtitleGeneratorContext context,
            Track track)
        {
            var virtualSubtitleFile = context.WIP.LoadVirtualSubtitleFile(
                $".Worker.{this.Id}.import.srt");
            if (virtualSubtitleFile == null)
            {
                return null;
            }

            RenameOldTrack(context, track);

            var importedTrack = new Track(
                this.Id,
                this.GetMetadataProduced(),
                GetPrivateMetadataNamesArray(this.PrivateMetadataNames),
                GetTrackLanguage(context),
                true,
                ReadMetadataSubtitles(virtualSubtitleFile.Subtitles).
                    Select(f => new TimedItemWithMetadata(f.StartTime, f.EndTime, f.Metadata)));
            context.WIP.Tracks.Add(importedTrack);
            context.WIP.Save();

            return importedTrack;
        }

        private static void RenameOldTrack(SubtitleGeneratorContext context, Track track)
        {
            int i = 2;
            string newId = $"{track.Id}-OLD";
            while (context.WIP.Tracks.Any(t => t.Id == newId))
            {
                newId = $"{track.Id}-OLD{i++}";
            }
            track.ChangeId(newId);
        }

        protected override void AfterWork(SubtitleGeneratorContext context, bool wasAlreadyFinished)
        {
            Track track = null;
            context.WIP.ExecuteLocked(() => track = context.WIP.Tracks.FirstOrDefault(t => t.Id == this.Id));
            if (track != null && this.ExportMetadataSrt)
            {
                DoExportMetatadaSrt(context, track, wasAlreadyFinished);
            }
        }

        protected override IEnumerable<string> GetAdditionalStatusLines(SubtitleGeneratorContext context)
        {
            Track track = null;
            context.WIP.ExecuteLocked(() => track = context.WIP.Tracks.First(t => t.Id == this.Id));

            yield return $"Number of subtitles = {track.Items.Count}";
            yield return $"Total subtitles duration = {track.Items.Sum(f => f.Duration)}";
            yield return $"Language = {track.Language.LongName}";
        }
    }
}
