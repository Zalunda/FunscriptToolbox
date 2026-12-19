using FunscriptToolbox.Core.Infra;
using FunscriptToolbox.SubtitlesVerbs.Inputs;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using FunscriptToolbox.SubtitlesVerbs.Processors;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;

namespace FunscriptToolbox.SubtitlesVerbs
{
    [JsonObject(IsReference = false)]
    public class WorkInProgressSubtitles
    {
        /// <remarks>
        /// 3.0: one list of tracks ('Tracks') instead of 'Transcriptions' and 'Translations' (a 2.x file is read into 'Tracks', and
        /// saved in 3.0: a version before 3.3 can't open it anymore).
        /// </remarks>
        public const string CURRENT_FORMAT_VERSION = "3.0";
        public const string BACKUP_FOLDER_SUFFIX = "_Backup";

        /// <summary>
        /// The serializer of the .wipsubtitles, one by thread: a JsonSerializer that preserves the references is NOT thread safe (its
        /// reference resolver numbers the objects with a counter shared by all its calls: two scenes saving at the same time => the same
        /// number twice, "Error writing object reference for '...TranscribedItem'", the file not saved).
        /// </summary>
        private static JsonSerializer rs_serializer => rs_serializerByThread.Value;

        private static readonly System.Threading.ThreadLocal<JsonSerializer> rs_serializerByThread = new System.Threading.ThreadLocal<JsonSerializer>(() =>
        {
            var serializer = JsonSerializer.Create(new JsonSerializerSettings
            {
                Formatting = Formatting.Indented,
                PreserveReferencesHandling = PreserveReferencesHandling.Objects
            });
            serializer.Converters.Add(new StringEnumConverter());
            return serializer;
        });
        public const string Extension = ".wipsubtitles";

        /// <summary>The file compressed (Global.CompressWorkInProgressFile): the same JSON (indented), in gzip.</summary>
        public const string CompressedExtension = Extension + ".gz";

        /// <summary>'&lt;scene&gt;.wipsubtitles' for '&lt;scene&gt;.wipsubtitles.gz' (the path the scene is known by, whatever its format).</summary>
        private static string ToPlainPath(string path)
            => path.EndsWith(CompressedExtension, StringComparison.OrdinalIgnoreCase) ? path.Substring(0, path.Length - 3) : path;

        public static bool IsCompressedFile(string path) => path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The file of a scene ('&lt;scene&gt;.wipsubtitles' given): '&lt;scene&gt;.wipsubtitles' or '&lt;scene&gt;.wipsubtitles.gz'; both: the most
        /// recent one (the other is moved to the backup folder at the next save); none: null.
        /// </summary>
        public static string FindFile(string fullpath)
        {
            var plain = ToPlainPath(fullpath);
            var compressed = plain + ".gz";
            var plainExists = File.Exists(plain);
            var compressedExists = File.Exists(compressed);
            if (plainExists && compressedExists)
                return File.GetLastWriteTimeUtc(compressed) >= File.GetLastWriteTimeUtc(plain) ? compressed : plain;
            return compressedExists ? compressed : plainExists ? plain : null;
        }

        /// <summary>The text of a .wipsubtitles (compressed or not; it can be written by the scene at the same time).</summary>
        public static string ReadText(string path)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var stream = IsCompressedFile(path) ? new GZipStream(file, CompressionMode.Decompress) : (Stream)file;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }

        /// <param name="fullpath">'&lt;scene&gt;.wipsubtitles' or '&lt;scene&gt;.wipsubtitles.gz' (see FindFile).</param>
        public static WorkInProgressSubtitles FromFile(string fullpath)
        {
            var fileContent = ReadText(fullpath);
            if (fileContent.IndexOf("\"FormatVersion\": \"1.", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new Exception($"File format for '{Path.GetFileName(fullpath)}' has changed. You need to delete or rename the file and start from the start.");
            }

            try
            {
                using var jsonReader = new JsonTextReader(new StringReader(fileContent));
                var content = rs_serializer.Deserialize<WorkInProgressSubtitles>(jsonReader);
                content.SetPaths(ToPlainPath(fullpath));
                // (saved in the same format until the configuration says otherwise, see SetCompression)
                content.IsCompressed = IsCompressedFile(fullpath);

                // (read in the current format, ex. the 2 lists of a 2.x file merged in 'Tracks': saved in the current format)
                content.WasMadeBy32OrBefore = content.FormatVersion?.StartsWith("2.", StringComparison.Ordinal) == true;
                content.UpdateFormatVersion();
                return content;
            }
            catch (JsonException ex)
            {
                ex.Data.Add("File", fullpath);
                throw new Exception($"Error parsing file '{fullpath}': {ex.Message}", ex);
            }
        }

        [JsonConstructor]
        public WorkInProgressSubtitles()
        {
            this.AudioExtractions = new List<AudioExtraction>();
            this.Tracks = new List<Track>();
        }

        public WorkInProgressSubtitles(string fullpath, string[] videoPaths)
            : this()
        {
            SetPaths(fullpath);
            this.TimelineMap = new TimelineMap(videoPaths);
        }

        private void SetPaths(string fullpath)
        {
            this.OriginalFilePath = fullpath;
            this.ParentPath = PathExtension.SafeGetDirectoryName(this.OriginalFilePath);
            this.BaseFilePath = Path.Combine(
                this.ParentPath,
                Path.GetFileNameWithoutExtension(this.OriginalFilePath));
            this.BackupFolder = $"{BaseFilePath}{BACKUP_FOLDER_SUFFIX}";
        }

        /// <summary>
        /// Moves the backup folder under another parent folder (see SubtitleGeneratorGlobalSettings.BackupParentFolder).
        /// null: the backup folder stays next to the video.
        /// </summary>
        public void SetBackupParentFolder(string backupParentFolder)
        {
            if (backupParentFolder == null)
            {
                this.BackupFolder = $"{BaseFilePath}{BACKUP_FOLDER_SUFFIX}";
                return;
            }

            if (!Path.IsPathFullyQualified(backupParentFolder))
            {
                throw new Exception($"The configuration 'Global.BackupParentFolder' must be a full path (ex. \"D:\\\\FSTB-Backups\"), received: '{backupParentFolder}'.");
            }

            this.BackupFolder = Path.Combine(
                backupParentFolder,
                $"{Path.GetFileName(BaseFilePath)}{BACKUP_FOLDER_SUFFIX}");
        }

        /// <summary>Saved as '&lt;scene&gt;.wipsubtitles.gz' (see Global.CompressWorkInProgressFile).</summary>
        [JsonIgnore]
        public bool IsCompressed { get; private set; }

        /// <summary>
        /// The format of the next saves (Global.CompressWorkInProgressFile): compressed ('.wipsubtitles.gz', gzip 'Fastest') or not
        /// ('.wipsubtitles'). The file in the other format is moved to the backup folder at the next save.
        /// </summary>
        public void SetCompression(bool compress)
        {
            this.IsCompressed = compress;
        }

        /// <summary>'&lt;scene&gt;.wipsubtitles', whatever the format of the file (see IsCompressed).</summary>
        [JsonIgnore]
        public string OriginalFilePath { get; private set; }
        [JsonIgnore]
        public string BaseFilePath { get; private set; }
        [JsonIgnore]
        public string ParentPath { get; private set; }
        [JsonIgnore]
        public string BackupFolder { get; private set; }

        public string FormatVersion { get; set; } = CURRENT_FORMAT_VERSION;

        /// <summary>
        /// 'Pause scene' in the web UI, remembered: the scene pauses at its first safe point each time it's loaded (also after a restart
        /// of the application), until 'Resume scene'. (not written when false)
        /// </summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool IsOnHold { get; set; }

        /// <summary>
        /// Why it's on hold (see IsOnHold), shown in the web UI: ex. "Paused by you", "Stopped by you", "Paused before ... (PauseOnFirstExecution)".
        /// null: not on hold, or no reason known (a file saved by an older version). (not written when null)
        /// </summary>
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public string HoldReason { get; set; }

        /// <summary>
        /// The images already tested one by one after a request refused by Google (AIEngineAPIGoogle.ValidateImagesOnProbititedResponse),
        /// by "&lt;model of the test&gt;:&lt;SHA-256 of the image&gt;": true = refused alone, false = accepted alone. A request sent again (Send it
        /// again, Resume, a restart) leaves out the images refused before, and only tests the ones never tested (the same image, the same
        /// model: the same answer). An image made differently (ex. another filter of the screenshots) is tested again. (not written when empty)
        /// </summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, bool> ImageTestVerdicts { get; set; } = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        public bool ShouldSerializeImageTestVerdicts() => this.ImageTestVerdicts?.Count > 0;

        /// <summary>
        /// Read from a 2.x file (last saved by 3.2 or before; 3.0 came with 4.0.0): loaded for the first time by this version. Not saved
        /// (the file is saved in the current format).
        /// </summary>
        [JsonIgnore]
        public bool WasMadeBy32OrBefore { get; private set; }

        public TimelineMap TimelineMap { get; set; }
        public List<AudioExtraction> AudioExtractions { get; set; }

        /// <summary>What the steps produced (transcriptions, translations...), each under the id of its step.</summary>
        public List<Track> Tracks { get; set; }

        /// <summary>(read only: the 2 lists of the format 2.x, added to Tracks; the transcriptions first, like before)</summary>
        [JsonProperty("Transcriptions")]
        private List<Track> LegacyTranscriptions { set => this.Tracks.AddRange(value ?? new List<Track>()); }

        /// <summary>(read only, see LegacyTranscriptions)</summary>
        [JsonProperty("Translations")]
        private List<Track> LegacyTranslations
        {
            set
            {
                this.Tracks.AddRange(value ?? new List<Track>());
                r_legacyTranslations.AddRange(value ?? new List<Track>());
            }
        }

        /// <summary>(the tracks read from 'Translations' of a 2.x file: only to say where a duplicate id comes from, see ThrowIfAmbiguousIds)</summary>
        private readonly List<Track> r_legacyTranslations = new List<Track>();

        /// <summary>
        /// One list now: two tracks with the same id (ex. a transcription and a translation with the same id in a 2.x file, or a track
        /// renamed '&lt;id&gt;-OLD' twice) are ambiguous only for a step of the configuration that makes or reads that id (enabled or not):
        /// stopped then (the first one would be taken, maybe the wrong one). The others are kept as they are (nothing uses them; a
        /// lookup takes the first one, like before).
        /// </summary>
        public void ThrowIfAmbiguousIds(IEnumerable<SubtitleWorker> workers)
        {
            var usedIds = new HashSet<string>(
                workers.SelectMany(w => w.GetDataFlow().Outputs.Concat(w.GetDataFlow().Inputs))
                    .Where(d => d.Id != null && (d.Kind == DataKind.Track || d.Kind == DataKind.Sources))
                    .SelectMany(d => d.Id.Split(',').Select(id => id.Trim())),
                StringComparer.Ordinal);
            var ambiguous = this.Tracks
                .GroupBy(t => t.Id, StringComparer.Ordinal)
                .Where(g => g.Count() > 1 && usedIds.Contains(g.Key))
                .Select(g =>
                {
                    var nbTranslations = g.Count(t => r_legacyTranslations.Any(x => ReferenceEquals(x, t)));
                    var nbTranscriptions = g.Count() - nbTranslations;
                    var what = r_legacyTranslations.Count == 0 && nbTranslations == 0
                        ? $"{g.Count()} tracks"
                        : string.Join(" and ", new[]
                            {
                                nbTranscriptions == 0 ? null : nbTranscriptions == 1 ? "a transcription" : $"{nbTranscriptions} transcriptions",
                                nbTranslations == 0 ? null : nbTranslations == 1 ? "a translation" : $"{nbTranslations} translations"
                            }.Where(s => s != null));
                    return $"'{g.Key}' ({what})";
                })
                .ToArray();
            if (ambiguous.Length > 0)
            {
                throw new Exception(
                    $"File '{Path.GetFileName(this.OriginalFilePath)}': these ids, used by a step of the configuration, are given to more than one track: " +
                    $"{string.Join(", ", ambiguous)}. Rename the ones not to use in the file (ex. '<id>-OLD', a different name for each).");
            }
        }

        public VirtualSubtitleFile CreateVirtualSubtitleFile()
        {
            return new VirtualSubtitleFile(this.TimelineMap);
        }

        public VirtualSubtitleFile LoadVirtualSubtitleFile(string fileSuffix)
        {
            return VirtualSubtitleFile.Load(this.TimelineMap, this.ParentPath, fileSuffix);
        }


        [JsonIgnore]
        public IEnumerable<TimedItemWithMetadataCollection> WorkersResult => (IEnumerable<TimedItemWithMetadataCollection>)this.Tracks ?? Array.Empty<TimedItemWithMetadataCollection>();

        public TimeSpan GetVideoDuration()
        {
            return this.AudioExtractions.FirstOrDefault().PcmAudio.Duration;
        }

        public void FinalizeLoad()
        {
            foreach (var audioFile in this.AudioExtractions)
            {
                audioFile.FinalizeLoad(this.BaseFilePath);
            }
        }

        public void UpdateFormatVersion()
        {
            this.FormatVersion = CURRENT_FORMAT_VERSION;
        }

        /// <summary>
        /// The ids of the steps renamed in 3.3 (old => the new ids it can have: a workflow has only one of them, ex. 'singlevad-ai-refined'
        /// translates in ManualHQWorkflow-G4, it doesn't in the older workflows).
        /// </summary>
        private static readonly Dictionary<string, string[]> rs_renamedTrackIds = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["full-whisper"] = new[] { "transcription-from-whisper" },
            ["full-whisper_google"] = new[] { "quick-translation-of-whisper-using-google" },
            ["full-whisper_local-api"] = new[] { "quick-translation-of-whisper-using-local-api" },
            ["full-ai"] = new[] { "transcription-from-ai" },
            ["full-transcribe"] = new[] { "transcription-from-google-ai-transcribe" },
            ["full-ai_google"] = new[] { "quick-translation-of-ai-using-google" },
            ["manual-input-preparer"] = new[] { "annotated-timings-proposal" },
            ["manual-input-review"] = new[] { "annotated-timings-review-in-editor" },
            ["manual-input"] = new[] { "annotated-timings" },
            ["singlevad-ai-refined"] = new[] { "analysis-and-translation-en", "analysis-and-transcription" },
            ["translated-texts_maverick"] = new[] { "translation-en" },
            ["finalized_maverick"] = new[] { "final-subtitles-en" },
            ["translated-texts_french"] = new[] { "translation-fr" },
            ["finalized_french"] = new[] { "final-subtitles-fr" },
        };

        /// <summary>
        /// The tracks of the steps renamed in 3.3: under their new id (the work done is kept). An old id with several new ids: the one of
        /// the configuration of the scene (enabled first). Not when the configuration has no step with the new id, or a track already has
        /// it. The 'SourceIdUsed' of a clone too (otherwise it's done again). Returns the ids renamed ("old => new").
        /// </summary>
        public List<string> RenameOldTrackIds(IEnumerable<SubtitleWorker> workers)
        {
            var workerList = workers.ToList();
            string NewId(string oldId)
            {
                if (oldId == null || !rs_renamedTrackIds.TryGetValue(oldId, out var candidates))
                    return null;
                return candidates.FirstOrDefault(c => workerList.Any(w => w.Enabled && w.Id == c))
                    ?? candidates.FirstOrDefault(c => workerList.Any(w => w.Id == c));
            }

            var renamed = new List<string>();
            foreach (var track in this.Tracks.ToList())
            {
                var newId = NewId(track.Id);
                if (newId != null && !this.Tracks.Any(t => t.Id == newId))
                {
                    renamed.Add($"{track.Id} => {newId}");
                    track.ChangeId(newId);
                }
            }
            foreach (var clone in this.Tracks.Select(t => t.CurrentJobState).OfType<TransformClone.JobState>())
            {
                var newId = NewId(clone.SourceIdUsed);
                if (newId != null)
                    clone.SourceIdUsed = newId;
            }
            return renamed;
        }

        private readonly object r_saveLock = new object();

        /// <summary>
        /// Runs 'action' while no save is in progress. A thread that changes data that is saved (while another thread may call Save)
        /// must do it in here, otherwise the save can see the data half changed.
        /// </summary>
        public void ExecuteLocked(Action action)
        {
            lock (r_saveLock)
            {
                action();
            }
        }

        /// <summary>
        /// Thread safe: the saves (and the changes made with <see cref="ExecuteLocked"/>) wait for each other. Always indented, compressed
        /// or not (see IsCompressed: 'filepath' is then '&lt;...&gt;.wipsubtitles', '.gz' added).
        /// </summary>
        public void Save(string filepath = null)
        {
            lock (r_saveLock)
            {
                var plainPath = ToPlainPath(filepath ?? OriginalFilePath);
                var path = this.IsCompressed ? plainPath + ".gz" : plainPath;
                using (var file = new FileStream(path + ".temp", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                using (var stream = this.IsCompressed ? new GZipStream(file, CompressionLevel.Fastest) : (Stream)file)
                // (16K characters: its buffers, ~32 KB + ~48 KB, stay under 85 KB, freed by the next small collect; with 64K, ~320 KB
                //  by save went to the large objects, only freed by a full collect)
                using (var writer = new StreamWriter(stream, Encoding.UTF8, 1 << 14))
                {
                    rs_serializer.Serialize(writer, this);
                }

                // (replaced in one move: never a moment without the file, ex. while another thread loads it)
                try
                {
                    File.Move(path + ".temp", path, overwrite: true);
                }
                catch
                {
                    Thread.Sleep(TimeSpan.FromSeconds(2));
                    File.Move(path + ".temp", path, overwrite: true);
                }

                // (the file in the other format: an older version (the compression was changed), moved to the backup folder: never two
                // versions of the scene next to each other; if it can't be moved, the most recent one is loaded anyway, see FindFile)
                var otherPath = this.IsCompressed ? plainPath : plainPath + ".gz";
                if (File.Exists(otherPath))
                {
                    try
                    {
                        Directory.CreateDirectory(this.BackupFolder);
                        var otherName = Path.GetFileName(otherPath);
                        var extension = IsCompressedFile(otherPath) ? CompressedExtension : Extension;
                        File.Move(otherPath, Path.Combine(
                            this.BackupFolder,
                            $"{otherName.Substring(0, otherName.Length - extension.Length)}-{DateTime.Now:yyyyMMddHHmmss}{extension}"));
                    }
                    catch
                    {
                        // (tried again at the next save)
                    }
                }
            }
        }
    }
}
