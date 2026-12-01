using FunscriptToolbox.Properties;
using FunscriptToolbox.SubtitlesVerbs.Inputs;
using FunscriptToolbox.SubtitlesVerbs.Infra;
using FunscriptToolbox.SubtitlesVerbs.Outputs;
using FunscriptToolbox.SubtitlesVerbs.Processors;
using FunscriptToolbox.SubtitlesVerbs.Processors.Refiner;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Dynamic;

namespace FunscriptToolbox.SubtitlesVerbs
{
    public static class SubtitleGeneratorConfigExample
    {
        public static string GetExample()
        {
            var jtokenIdOverrides = new List<SubtitleGeneratorConfigLoader.JTokenIdOverride>();
            var sharedObjects = new List<object>();

            T AddSharedObject<T>(string name, T obj) where T : class
            {
                jtokenIdOverrides.Add(new SubtitleGeneratorConfigLoader.JTokenIdOverride(obj.GetType().Name, name));
                sharedObjects.Add(obj);
                return obj;
            }

            AIPrompt AddPromptToSharedObjects(string name, string value)
            {
                var prompt = new AIPrompt(SubtitleGeneratorConfigLoader.CreateLongString(value));
                return AddSharedObject(name, prompt);
            }

            var transcriberToolPurfviewWhisper = AddSharedObject("TranscriberToolPurfviewWhisper", new TranscriberToolAudioPurfviewWhisper
            {
                ApplicationFullPath = @"[TOREPLACE-WITH-PathToPurfview]\Purfview-Whisper-Faster\faster-whisper-xxl.exe",
                Model = "Large-V2",
                ForceSplitOnComma = false
            });

            // All engine should be overriden in --FSTB-SubtitleGenerator.override.txt
            var defaultEngine = AddSharedObject("AIEngineNeedToBeOverriden", new AIEngineNeedToBeOverriden());

            // The transcription model of Google (another API than the other Gemini models, no batch mode): see TranscriberAudioFullAIGoogleTranscribe.
            var googleTranscribeEngine = AddSharedObject("AIEngineGeminiTranscribeOnGoogle", new AIEngineAPIGoogle
            {
                BaseAddress = "https://generativelanguage.googleapis.com/v1beta",
                Model = "gemini-3.5-transcribe",
                APIKeyName = "APIKeyGemini",
                UseBatchMode = false,
                SupportAudio = true,
                EstimatedCostPerInputMillionTokens = 2,
                EstimatedCostPerOutputMillionTokens = 12,
                TranscribeMinTimeBetweenRequests = TimeSpan.FromSeconds(1),
                TranscribeMaxRetriesOnTooManyRequests = 5
            });

            var transcriberAudioFullSystemPromptForG4 = AddPromptToSharedObjects(nameof(Resources.TranscriberAudioFullSystemPromptForG4), Resources.TranscriberAudioFullSystemPromptForG4);
            var transcriberAudioFullUserPrompt = AddPromptToSharedObjects(nameof(Resources.TranscriberAudioFullUserPrompt), Resources.TranscriberAudioFullUserPrompt);

            var transcriberAudioSingleVADRefinerSystemPromptForG4 = AddPromptToSharedObjects(nameof(Resources.TranscriberAudioSingleVADRefinerSystemPromptForG4), Resources.TranscriberAudioSingleVADRefinerSystemPromptForG4);
            var transcriberAudioSingleVADRefinerUserPromptForG4 = AddPromptToSharedObjects(nameof(Resources.TranscriberAudioSingleVADRefinerUserPromptForG4), Resources.TranscriberAudioSingleVADRefinerUserPromptForG4);

            // (the prompts of the older workflows: also defined in their override, so they can be removed from here in a next version)
            AddPromptToSharedObjects(nameof(Resources.TranscriberAudioFullSystemPrompt), Resources.TranscriberAudioFullSystemPrompt);
            AddPromptToSharedObjects(nameof(Resources.TranscriberAudioSingleVADRefinerSystemPrompt), Resources.TranscriberAudioSingleVADRefinerSystemPrompt);
            AddPromptToSharedObjects(nameof(Resources.TranscriberAudioSingleVADRefinerUserPrompt), Resources.TranscriberAudioSingleVADRefinerUserPrompt);
            AddPromptToSharedObjects(nameof(Resources.TranscriberOnScreenTextSystemPrompt), Resources.TranscriberOnScreenTextSystemPrompt);
            AddPromptToSharedObjects(nameof(Resources.TranslatorMaverickUserPrompt), Resources.TranslatorMaverickUserPrompt);

            var translatorSystemPrompt = AddPromptToSharedObjects(nameof(Resources.TranslatorSystemPrompt), Resources.TranslatorSystemPrompt);
            // (a translation to any language, [TranslationLanguage]: ex. the French example in a workflow override)
            AddPromptToSharedObjects(nameof(Resources.TranslatorUniversalSystemPrompt), Resources.TranslatorUniversalSystemPrompt);

            var config = new SubtitleGeneratorConfig()
            {
                GlobalShared = new SubtitleGeneratorGlobalSharedSettings
                {
                    MaxConcurrent = new Dictionary<string, int> { { "GPU", 1 }, { "VID", 1 }, { "AUD", 3 }, { "PREP", 1 }, { "ENC", 1 } },
                    ScenePriorities = new[]
                    {
                        new ScenePriorityRule { Metadata = "Type", Pattern = "ManualHQWorkflow-G4" },
                        new ScenePriorityRule { Metadata = "Type", Pattern = "ManualHQWorkflow" },
                        new ScenePriorityRule { Metadata = "Type", Pattern = "AutomaticHQWorkflow" },
                        new ScenePriorityRule { Metadata = "Type", Pattern = "Staging" }
                    }
                },
                Global = new SubtitleGeneratorGlobalSettings
                {
                    // ('<scene>.wipsubtitles.gz' when true: worth it on a network share)
                    CompressWorkInProgressFile = false,
                    // Ex. for 'ManualHQWorkflow-G4\3DSVR-1072\3DSVR-1072- - Mei Miyajima - Night Bus Sex [zalunda].vseq' => '3DSVR-1072 (ManualHQWorkflow-G4)':
                    //   1. ShortName: '<digit?><letters>-<digits>' in the file name (ex. '3DSVR-1072', 'nhdtb-273'),
                    //   2. else ShortName: '<digit?><letters><digits>' in the file name (ex. '3dsvr01866'),
                    //   3. Type: the first folder of the path (ex. 'ManualHQWorkflow-G4', '01-Staging').
                    SceneMetadata = new[]
                    {
                        @"(?<![A-Za-z0-9.])(?<ShortName>\d?[A-Za-z]{2,}-\d+)[^\\]*$",
                        @"(?<![A-Za-z0-9.])(?<ShortName>\d?[A-Za-z]{2,}\d+)[^\\]*$",
                        @"^(?<Type>[^\\]+)\\"
                    },
                    SceneDisplayName = "{ShortName}[ ({Type})]"
                },
                SharedObjects = sharedObjects.ToArray(),
                Workers = new SubtitleWorker[]
                {
                    new OutputUsedConfig()
                    {
                        Id = "used-config",
                        CanBeUpdated = true,
                    },
                    //---------------------------------------------------
                    // The choices about the scene itself (asked before the first step they change, saved for the scene; or a tag in the name of
                    // a folder, ex. 'Some scene [2D]'). Enabled by the workflows that use them.
                    new Choice()
                    {
                        Id = "video-choice",
                        DisplayName = "Video",
                        Selected = "[TOREPLACE-WITH-vr|2d]",
                        Suggested = "vr",
                        SaveIn = ChoiceSaveIn.Scene,
                        Choices = new[]
                        {
                            new ChoiceOption
                            {
                                Id = "vr",
                                DisplayName = "VR"
                            },
                            new ChoiceOption
                            {
                                Id = "2d",
                                DisplayName = "2D",
                                Details = "Not a VR video: the whole image (no left eye), the title cards in the middle.",
                                NameTags = new[] { "2D" },
                                Settings = new Dictionary<string, JObject>
                                {
                                    ["fast-video"] = new JObject
                                    {
                                        ["FfmpegParameters"] = "-vf \"scale=-2:512\" -af \"highpass=f=300,lowpass=f=3500,loudnorm=I=-16:TP=-1\" -ar 48000 -c:v libx264 -g 1 -c:a aac -b:a 128k -movflags +faststart"
                                    },
                                    ["annotated-timings-proposal"] = new JObject
                                    {
                                        ["TitleCardDetection"] = new JObject { ["FfmpegFilter"] = "crop=iw*0.40:ih*0.10:iw*0.30:ih*0.45" }
                                    },
                                    ["analysis-and-translation-en"] = new JObject
                                    {
                                        ["Options"] = new JObject
                                        {
                                            ["BinaryDataExtractors"] = new JArray
                                            {
                                                new JObject
                                                {
                                                    ["OutputFieldName"] = "Screenshot",
                                                    ["FfmpegFilter"] = "drawtext=fontfile='C\\:/Windows/Fonts/Arial.ttf':text='[STARTTIME]':fontsize=20:fontcolor=white:x=10:y=10:box=1:boxcolor=black:boxborderw=5",
                                                    ["KeepTemporaryFiles"] = false
                                                }
                                            }
                                        }
                                    },
                                    [nameof(Resources.TranscriberAudioSingleVADRefinerSystemPromptForG4)] = new JObject
                                    {
                                        ["Transforms"] = new JObject
                                        {
                                            ["2d"] = new JObject { ["Append"] = "Note: This is not a VR scene so the camera might move around more." }
                                        }
                                    }
                                }
                            }
                        }
                    },
                    new Choice()
                    {
                        Id = "speakers-choice",
                        DisplayName = "Speakers",
                        Selected = "[TOREPLACE-WITH-one|several]",
                        Suggested = "one",
                        SaveIn = ChoiceSaveIn.Scene,
                        Choices = new[]
                        {
                            new ChoiceOption
                            {
                                Id = "one",
                                DisplayName = "One person talks (most of the time)"
                            },
                            new ChoiceOption
                            {
                                Id = "several",
                                DisplayName = "Several people talk",
                                Details = "Shorter requests for the AI transcription, the cross-talk kept by Google Transcribe, the prompts tell how to split the speakers.",
                                NameTags = new[] { "Multi", "Multi-Speakers" },
                                Settings = new Dictionary<string, JObject>
                                {
                                    ["transcription-from-ai"] = new JObject { ["MaxChunkDuration"] = "00:15:00" },
                                    ["transcription-from-google-ai-transcribe"] = new JObject { ["CrossTalkMaxDuration"] = "00:00:05" },
                                    [nameof(Resources.TranscriberAudioFullSystemPromptForG4)] = new JObject
                                    {
                                        ["Transforms"] = new JObject
                                        {
                                            ["multi-speakers"] = new JObject { ["Append"] = SubtitleGeneratorConfigLoader.CreateLongString(Resources.TranscriberAudioFullSystemPromptForG4MultiSpeakers) }
                                        }
                                    },
                                    [nameof(Resources.TranscriberAudioSingleVADRefinerSystemPromptForG4)] = new JObject
                                    {
                                        ["Transforms"] = new JObject
                                        {
                                            ["multi-speakers"] = new JObject { ["Append"] = SubtitleGeneratorConfigLoader.CreateLongString(Resources.TranscriberAudioSingleVADRefinerSystemPromptForG4MultiSpeakers) }
                                        }
                                    }
                                }
                            }
                        }
                    },
                    //---------------------------------------------------
                    // Audio extraction
                    new AudioExtractorFromVideo()
                    {
                        Id = "audio",
                        Stage = "Preparation"
                    },
                    new AudioExtractorFromPcm()
                    {
                        Id = "audio-clean-waveform",
                        Stage = "Preparation",
                        SourceAudioId = "audio",
                        SaveAsFileSuffixe = ".wav",
                        FfmpegParameters = "-af \"highpass=f=300,lowpass=f=3500,loudnorm=I=-16:TP=-1\"" // <lowpass>,anlmdn,agate=threshold=0.04,<loudnorm>
                    },
                    new OutputAsig()
                    {
                        Id = "asig",
                        Stage = "Preparation",
                        SourceAudioId = "audio",
                        FileSuffix = ".asig",
                        SaveFullFileToo = true
                    },
                    // The light video of each part ("<video>.FAST.mp4"), for the Review editor of the web UI and the speaker correction.
                    // 'crop=iw/2:ih:0:0': the left eye of a VR video (side by side).
                    new OutputFastVideo()
                    {
                        Id = "fast-video",
                        Stage = "Preparation",
                        FileSuffix = ".FAST.mp4",
                        FfmpegParameters = "-vf \"crop=iw/2:ih:0:0,scale=-2:512\" -af \"highpass=f=300,lowpass=f=3500,loudnorm=I=-16:TP=-1\" -ar 48000 -c:v libx264 -g 1 -c:a aac -b:a 128k -movflags +faststart"
                    },
                    // (a choice that only decides if a step runs: 'no' runs nothing)
                    new Choice()
                    {
                        Id = "fast-video-choice",
                        DisplayName = "Light video (.FAST.mp4)",
                        Selected = "[TOREPLACE-WITH-yes|no]",
                        Choices = new[]
                        {
                            new ChoiceOption
                            {
                                Id = "yes",
                                DisplayName = "Yes",
                                Details = "A light copy of each video, smooth to play in the Review editor. Made by ffmpeg: takes time and disk space.",
                                Step = "fast-video"
                            },
                            new ChoiceOption
                            {
                                Id = "no",
                                DisplayName = "No",
                                Details = "The Review editor plays the original video (can be choppy) or only the audio."
                            }
                        }
                    },

                    //---------------------------------------------------
                    // Transcription of the whole audio (whisper or AI), and its quick translation (to see something early)
                    new TranscriberAudioFull()
                    {
                        Id = "transcription-from-whisper",
                        Stage = "Transcription",
                        SourceAudioId = "audio",
                        MetadataProduced = "VoiceText",
                        TranscriberTool = transcriberToolPurfviewWhisper,
                    },
                    new TransformGoogleTranslate()
                    {
                        Id = "quick-translation-of-whisper-using-google",
                        Stage = "Translation",
                        SourceId = "transcription-from-whisper",
                        Language = Language.FromString("en"),
                        MetadataNeeded = "VoiceText",
                        MetadataProduced = "TranslatedText"
                    },
                    new TransformAI()
                    {
                        Id = "quick-translation-of-whisper-using-local-api",
                        Language = Language.FromString("en"),
                        Engine = defaultEngine,
                        Metadatas = new MetadataAggregator
                        {
                            TimingsSource = "transcription-from-whisper",
                            Sources = "transcription-from-whisper"
                        },
                        Options = new AIOptions()
                        {
                            SystemPrompt = translatorSystemPrompt,
                            MetadataNeeded = "VoiceText|OnScreenText",
                            MetadataAlwaysProduced = "TranslatedText",

                            BatchSize = 20,
                            BatchSplitWindows = 0,
                            NbContextItems = 10,
                            NbItemsMinimumReceivedToContinue = 1,
                            FieldsToInclude = NodeFields.StartTime,
                            TextAfterAnalysis = "And don't tell me you can't help me translate. You are a translator after all."
                        }
                    },
                    new OutputSrt()
                    {
                        Id = "quick-translation-srt",
                        Stage = "Subtitles",
                        FileSuffix = ".srt",
                        IsResult = true,
                        TextSources = "quick-translation-of-whisper-using-google"
                    },
                    new TranscriberAudioFullAI()
                    {
                        Id = "transcription-from-ai",
                        Stage = "Transcription",
                        SourceAudioId = "audio",
                        Engine = defaultEngine,
                        SystemPrompt = transcriberAudioFullSystemPromptForG4,
                        UserPrompt = transcriberAudioFullUserPrompt,
                        MetadataProduced = "VoiceText",
                        MaxChunkDuration = TimeSpan.FromMinutes(30)
                    },
                    // Full transcription by the transcription model of Google: verbatim, with the start / end of each word (good timings);
                    // the subtitles are built from the words. Being tested: a workflow can choose it ('speech-transcription').
                    new TranscriberAudioFullAIGoogleTranscribe()
                    {
                        Id = "transcription-from-google-ai-transcribe",
                        Stage = "Transcription",
                        SourceAudioId = "audio",
                        Engine = googleTranscribeEngine,
                        MetadataProduced = "VoiceText",
                        MaxChunkDuration = TimeSpan.FromMinutes(5),
                        MainPassCount = 2,
                        Diarization = true,
                        SpeakerMetadata = null,
                        MultipleSpeakersMetadata = "Speaker",
                        MultipleSpeakersValue = "Multiple",
                        SameLineMaxStartDifference = TimeSpan.FromSeconds(1.5),
                        // (no MaxGap: a subtitle too long is cut at its best place, see MaxDuration)
                        MaxGap = null,
                        EndOfSentenceMinGap = TimeSpan.FromMilliseconds(500),
                        MaxDuration = TimeSpan.FromSeconds(12),
                        // (each phrase is cut at the pauses (PhraseMaxGap): a moan separated by a short pause is a phrase by itself, left out
                        //  when it matches one of these; a subtitle that only has them too)
                        TranscriptionToIgnorePatterns = new[]
                        {
                            new TranscriberAudioFullAI.TranscriptioToIgnorePattern("A-Moans", "[あぁーっ、。\\s…!！]+"),
                            new TranscriberAudioFullAI.TranscriptioToIgnorePattern("O-Moans", "[おぉーっ、。\\s…!！]+"),
                            new TranscriberAudioFullAI.TranscriptioToIgnorePattern("N-Hums", "[んっー、。\\s…!！]+"),
                            new TranscriberAudioFullAI.TranscriptioToIgnorePattern("U-Grunts", "[うぅーっ、。\\s…!！]+"),
                            new TranscriberAudioFullAI.TranscriptioToIgnorePattern("Breathing", "[はぁーっ、。\\s…!！]+"),
                            new TranscriberAudioFullAI.TranscriptioToIgnorePattern("Giggle", "ふふ[っ]*[。！？]*"),
                            new TranscriberAudioFullAI.TranscriptioToIgnorePattern("CombinedFiller", "[あぁうぅおぉんっーは、。\\s…!！]+")
                        },
                        // (only when 'transcription-from-ai' runs too, ex. a choice that runs both: its subtitles with the timings of the words)
                        ImproveTimingsOf = "transcription-from-ai"
                    },
                    // The choice of the transcription of the whole audio: the step of the choice made runs, the other ones don't (whatever their
                    // 'Enabled'); the next steps use 'speech-transcription'. Enabled by each workflow, with its choice made or only suggested (then
                    // asked to the user, 'needs you'). To use another one: { "Id": "speech-transcription-choice", "Selected": "<Id of a choice>" }.
                    new Choice()
                    {
                        Id = "speech-transcription-choice",
                        DisplayName = "Speech transcription",
                        OutputId = "speech-transcription",
                        Selected = "[TOREPLACE-WITH-whisper|ai|google|ai+google-1|ai+google-2]",
                        Choices = new[]
                        {
                            new ChoiceOption
                            {
                                Id = "whisper",
                                DisplayName = "Whisper",
                                Details = "Free, runs locally. Subpar transcription, bad timings.",
                                Step = "transcription-from-whisper"
                            },
                            new ChoiceOption
                            {
                                Id = "ai",
                                DisplayName = "Multimodal LLM AI (usually Google)",
                                Details = "Input tokens: fixed, from the duration. Output tokens: from the number of subtitles found. Usually doesn't miss speech, imprecise timings.",
                                Step = "transcription-from-ai"
                            },
                            new ChoiceOption
                            {
                                Id = "google",
                                DisplayName = "Google Transcribe",
                                Details = "Input tokens: fixed, from the duration and the number of passes. Output tokens: from the number of subtitles found. " +
                                    "Might miss speech with only one pass. Timings a bit better than the LLM, still to validate.",
                                Step = "transcription-from-google-ai-transcribe"
                            },
                            // (both: the subtitles of the AI, with the timings of the words of Google Transcribe, see its ImproveTimingsOf)
                            new ChoiceOption
                            {
                                Id = "ai+google-1",
                                DisplayName = "Multimodal LLM AI + Google Transcribe (1 pass)",
                                Details = "Same as Multimodal LLM AI + the cost of Transcribe. Most subtitles get better timings, a few get worse.",
                                Step = "transcription-from-google-ai-transcribe",
                                AlsoRuns = new[] { "transcription-from-ai" },
                                Settings = new Dictionary<string, JObject>
                                {
                                    ["transcription-from-google-ai-transcribe"] = new JObject { ["MainPassCount"] = 1 }
                                }
                            },
                            new ChoiceOption
                            {
                                Id = "ai+google-2",
                                DisplayName = "Multimodal LLM AI + Google Transcribe (2 passes)",
                                Details = "Same as above, costs more. A few more subtitles might get better timings.",
                                Step = "transcription-from-google-ai-transcribe",
                                AlsoRuns = new[] { "transcription-from-ai" },
                                Settings = new Dictionary<string, JObject>
                                {
                                    ["transcription-from-google-ai-transcribe"] = new JObject { ["MainPassCount"] = 2 }
                                }
                            }
                        }
                    },
                    new TransformGoogleTranslate()
                    {
                        Id = "quick-translation-of-ai-using-google",
                        SourceId = "speech-transcription",
                        Language = Language.FromString("en"),
                        MetadataNeeded = "VoiceText",
                        MetadataProduced = "TranslatedText"
                    },

                    //---------------------------------------------------
                    // The annotated timings: what will be processed (proposed from the transcription, reviewed by the user, with his annotations)
                    // Prepares the subtitles of 'speech-transcription' for the manual-input file: snaps their timings on the terrain of the audio,
                    // adds the title cards, and flags what needs a look ('[REVIEW:Code:Detail] reason' lines).
                    // Enabled by the workflows (with 'transcription' using it as its source).
                    new TransformManualInputPreparer()
                    {
                        Id = "annotated-timings-proposal",
                        Stage = "Transcription",
                        PrivateMetadataNames = "TimingTrace",
                        Metadatas = new MetadataAggregator()
                        {
                            TimingsSource = "speech-transcription",
                            Sources = "speech-transcription"
                        },
                        Options = new AIOptions()
                        {
                            MetadataNeeded = "VoiceText",
                            MetadataAlwaysProduced = "VoiceTextForManualReview"
                        },
                        TitleCardDetection = new TitleCardDetectorOptions()
                        {
                            Enabled = true,
                            FfmpegFilter = "crop=iw*0.20:ih*0.10:iw*0.15:ih*0.45"
                        },
                        RefineTiming = new TimingRefinerSettings()
                        {
                            Enabled = true,
                            SourceAudioIdForTerrain = "audio-clean-waveform"
                        },
                        Validation = new TimingValidatorSettings()
                        {
                            Enabled = true,
                            // Warn / Ignore
                            Validations = new Dictionary<ValidationCode, ValidationMode>()
                            {
                                { ValidationCode.Overlap, ValidationMode.Warn },
                                { ValidationCode.NoSpeechInside, ValidationMode.Warn },
                                { ValidationCode.TooShort, ValidationMode.Warn },
                                { ValidationCode.TooFast, ValidationMode.Warn },
                                { ValidationCode.TinyGap, ValidationMode.Warn },
                                { ValidationCode.SpeechRateHigh, ValidationMode.Warn },
                                { ValidationCode.SpeechRateLow, ValidationMode.Warn },
                                { ValidationCode.RepeatedText, ValidationMode.Warn },
                                { ValidationCode.TextLoop, ValidationMode.Warn },
                                { ValidationCode.MaybePointless, ValidationMode.Warn },
                                { ValidationCode.LongWithSilence, ValidationMode.Warn },
                                { ValidationCode.TitleCard, ValidationMode.Warn }
                            },
                            // (made for Japanese)
                            Checks = new TimingChecksSettings()
                            {
                                MinDuration = TimeSpan.FromMilliseconds(300),
                                MaxCharsPerSecond = 15,
                                MinGap = TimeSpan.FromMilliseconds(50),
                                MaxCharsPerSpeechSecond = 14,
                                MinCharsPerSpeechSecond = 1.0,
                                MaxSubtitleDuration = TimeSpan.FromSeconds(5),
                                MinSilenceToSplit = TimeSpan.FromSeconds(1),
                                RepeatedTextMinSimilarity = 0.9,
                                RepeatedTextMinChars = 8,
                                MaybePointlessPatterns = new[]
                                {
                                    // Moans, grunt, etc (ignored in the name of a combination: "ああ、きもちいい" is "Kimochii")
                                    new TimingChecksSettings.MaybePointlessPattern("A-Moans", @"[あぁーっ、。\s…!！]+", ignoredInCombination: true),
                                    new TimingChecksSettings.MaybePointlessPattern("N-Hums", @"[んっー、。\s…!！]+", ignoredInCombination: true),
                                    new TimingChecksSettings.MaybePointlessPattern("U-Grunts", @"[うぅーっ、。\s…!！]+", ignoredInCombination: true),
                                    new TimingChecksSettings.MaybePointlessPattern("Breathing", @"[はぁーっ、。\s…!！]+", ignoredInCombination: true),
                                    new TimingChecksSettings.MaybePointlessPattern("Giggle", @"ふふ[っ]*[。！？]*", ignoredInCombination: true),
                                    new TimingChecksSettings.MaybePointlessPattern("CombinedFiller", @"[あぁうぅんっーは、。\s…!！]+", ignoredInCombination: true),
                                    // Words said over and over
                                    new TimingChecksSettings.MaybePointlessPattern("Sugoi (すごい = incredible)", @"(すご|スゴ|凄)[いイーっッ]+[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Kimochii (きもちいい = it feels good)", @"(きもち|キモチ|気持ち)[いイーっッ]+[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Ii (いい = good)", @"[いイ][いイー]+[っッ]*[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Iku (いく = I'm coming)", @"[いイ](く|ク|[っッ]く|[っッ]ク|きそう|キソウ|[っッ]ちゃう|[っッ]ちゃいそう)[ーっ]*[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Dame (だめ = no, stop)", @"(だめ|ダメ|駄目)[ーっ]*[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Iya (いや, やだ = no, stop it)", @"(いや|イヤ|やだ|ヤダ|やん)[あんーっ]*[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Yabai (やばい = crazy, damn)", @"(やば|ヤバ)[いイー]+[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Motto (もっと = more)", @"(もっと|モット)[ーっ]*[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Nee (ねえ = hey)", @"[ねネ][えぇエェーっ]+[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Hai (はい = yes)", @"(はい|ハイ)[ーっ]*[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Soko (そこ = right there)", @"(そこ|ソコ)[ーっ]*[、。\s…!！?？]*"),
                                    new TimingChecksSettings.MaybePointlessPattern("Hora (ほら = look, here)", @"(ほら|ホラ)[ーっ]*[、。\s…!！?？]*")
                                }
                            }
                        }
                    },
                    // The subtitles the next steps start from ('transcription'): the transcription as it is, or snapped by the preparer (then
                    // reviewed). Enabled by each workflow, with its choice.
                    new Choice()
                    {
                        Id = "transcription-choice",
                        DisplayName = "Subtitles to start from",
                        OutputId = "transcription",
                        Selected = "[TOREPLACE-WITH-speech|proposal]",
                        Choices = new[]
                        {
                            new ChoiceOption { Id = "speech", DisplayName = "The transcription as it is", Step = "speech-transcription" },
                            new ChoiceOption { Id = "proposal", DisplayName = "The transcription snapped on the audio (for the review)", Step = "annotated-timings-proposal" }
                        }
                    },

                    // (the manual-input file written by hand from the transcription, instead of the Review editor)
                    new OutputSrt()
                    {
                        Id = "annotated-timings-proposal-srt",
                        Stage = "Your review",
                        FileSuffix = ".manual-input.srt",
                        TextSources = "transcription",
                        AddToFirstSubtitle = "[USER-REVISION-NEEDED] <= remove this line when revision is done\n{OngoingContext:The scene takes place in...}\n{OngoingSpeakers:Woman}\nOther metadatas to use in the file:\n- GrabOnScreenText\n- VisualTraining (for visual-analyst)"
                    },
                    // The review of the manual-input file in the Review editor of the web UI (button 'Review' of the scene), instead of editing
                    // the file by hand (replaces 'annotated-timings-proposal-srt'). Kept in the .wipsubtitles; when the user clicks 'Review done',
                    // the file is written (then imported by 'annotated-timings'). ReviewNeeded = false: the file is written right away (no review).
                    new TransformReview()
                    {
                        Id = "annotated-timings-review-in-editor",
                        Stage = "Your review",
                        FileSuffix = ".manual-input.srt",
                        // (the text of each source: its own metadata, ex. VoiceTextForManualReview for the preparer, with its review warnings.
                        // Several sources, ex. "annotated-timings-proposal,quick-translation-of-ai-using-google": each one is under a line with its name)
                        TextSources = "annotated-timings-proposal",
                        Metadatas = new MetadataAggregator()
                        {
                            TimingsSource = "annotated-timings-proposal",
                            Sources = "annotated-timings-proposal",
                            MergeRules = new MergeRuleDictionary()
                            {
                                { "VoiceText", null },
                                { "VoiceTextValidated", null },
                                { "VoiceTextForManualReview", null }
                            }
                        },
                        // (the speakers are set with the 'Speakers' pass of the Review editor)
                        // (the other properties, ex. GrabOnScreenText, VisualTraining: added in the Properties tab of the Review editor)
                        AddToFirstSubtitle = "{OngoingContext:The scene takes place in...}",
                        SpeakerMetadata = "Speaker",
                        OngoingSpeakersMetadata = "OngoingSpeakers"
                    },
                    // Where the manual-input file is reviewed: in the Review editor of the web UI, or outside the application (the file written
                    // right away, edited by hand). Enabled by the workflows with a review.
                    new Choice()
                    {
                        Id = "review-choice",
                        DisplayName = "Review",
                        Selected = "[TOREPLACE-WITH-editor|outside]",
                        Suggested = "editor",
                        Choices = new[]
                        {
                            new ChoiceOption
                            {
                                Id = "editor",
                                DisplayName = "In the application (Review editor)",
                                Details = "The 'Review' button of the scene: the subtitles with the audio and the video. The file is written when you click 'Review done'.",
                                Step = "annotated-timings-review-in-editor"
                            },
                            new ChoiceOption
                            {
                                Id = "outside",
                                DisplayName = "Outside the application (ex. SubtitleEdit)",
                                Details = "The '.manual-input.srt' is written right away: edit it, remove its [USER-REVISION-NEEDED] line when done, then Continue the scene.",
                                Step = "annotated-timings-proposal-srt"
                            }
                        }
                    },
                    new InputImportMetadatas()
                    {
                        Id = "annotated-timings",
                        Stage = "Your review",
                        FileSuffix = ".manual-input.srt",
                        CanBeUpdated = true,
                        ProcessOnlyWhenStringIsRemoved = "[USER-REVISION-NEEDED]",
                    },
                    // (the times of the annotated timings, frozen; the annotations stay open to changes in the source, that the next steps list)
                    new TransformClone()
                    {
                        Id = "timings",
                        SourceId = "annotated-timings",
                        Metadatas = new MetadataAggregator()
                        {
                            MergeRules = new MergeRuleDictionary() { { "*", null } }
                        }
                    },

                    //---------------------------------------------------
                    // Filling the timings: the analysis and the translation of each one, then the final subtitles
                    // (the older workflows define their own steps, in their override)
                    new TransformAI()
                    {
                        Id = "analysis-and-translation-en",
                        Stage = "Translation",
                        Language = Language.FromString("en"),
                        Engine = defaultEngine,
                        ExportMetadataSrt = true,
                        Metadatas = new MetadataAggregator()
                        {
                            TimingsSource = "timings",
                            Sources = "transcription,annotated-timings",
                            MergeRules = new MergeRuleDictionary()
                            {
                                { "VoiceText", null },
                                { "VoiceTextValidated", "VoiceTextDraft" },
                                { "VoiceTextForManualReview", null }
                            }
                        },
                        Options = new AIOptions()
                        {
                            SystemPrompt = transcriberAudioSingleVADRefinerSystemPromptForG4,
                            UserPrompt = transcriberAudioSingleVADRefinerUserPromptForG4,
                            MetadataNeeded = "!SkipAnalysis",
                            MetadataAlwaysProduced = "TranslatedText",
                            BinaryDataExtractors = new BinaryDataExtractor[]
                                {
                                    new BinaryDataExtractorAudio
                                    {
                                        OutputFieldName = "AudioClip",
                                        SourceAudioId = "audio",
                                        MetadataForTraining = "AudioTraining",
                                        MetadataForSkipping = "GrabOnScreenText",
                                        ExpandStart = TimeSpan.FromMilliseconds(200),
                                        ExpandEnd = TimeSpan.FromMilliseconds(300),
                                        FillGapSmallerThen = TimeSpan.FromSeconds(0.2)
                                    },
                                    new BinaryDataExtractorImage
                                    {
                                        OutputFieldName = "Screenshot",
                                        MetadataForTraining = "VisualTraining",
                                        MetadataForSkipping = "SkipScreenshot",
                                        FfmpegFilter = "v360=input=he:in_stereo=sbs:pitch=-35:v_fov=90:h_fov=90:d_fov=180:output=sg:w=2048:h=2048,drawtext=fontfile='C\\:/Windows/Fonts/Arial.ttf':text='[STARTTIME]':fontsize=20:fontcolor=white:x=10:y=10:box=1:boxcolor=black:boxborderw=5",
                                        AddContextNodes = true,
                                        ContextShortGap = TimeSpan.FromSeconds(5),
                                        ContextLongGap = TimeSpan.FromSeconds(30),
                                        KeepTemporaryFiles = true
                                    }
                                },

                            BatchSize = 200,
                            BatchSplitWindows = 15,
                            BatchKeepTogetherThreshold = TimeSpan.FromMilliseconds(30),
                            BatchMaxMBSize = 95,
                            NbContextItems = 10000,
                            NbItemsMinimumReceivedToContinue = 75,
                            FieldsToInclude = NodeFields.StartTime | NodeFields.EndTime,
                            MetadataInContextLimits = new Dictionary<string, int>
                            {
                                { "StartTime", 50 },
                                { "EndTime", 50 },
                                { "TranslationAnalysis", 10 },
                                { "VoiceTextDraft", 0 },
                                { "VoiceText", 10 },
                                { "OnScreenText", 10 },
                                { "Overlap", 5 }
                            }
                        }
                    },
                    new TransformSubtitleConformer()
                    {
                        Id = "final-subtitles-en",
                        Stage = "Subtitles",
                        Language = Language.FromString("en"),
                        MetadataSpeaker = "Speaker",
                        Metadatas = new MetadataAggregator()
                        {
                            TimingsSource = "timings",
                            Sources = "analysis-and-translation-en,annotated-timings",
                            MergeRules = new MergeRuleDictionary()
                            {
                                { "TranslatedText", "OriginalTranslatedText" }
                            }
                        },
                        Options = new AIOptions()
                        {
                            MetadataNeeded = "OriginalTranslatedText",
                            MetadataAlwaysProduced = "TranslatedText",
                        },
                        MaxMergeGapSameSpeaker = TimeSpan.Zero,
                        MaxMergeGapDialogue = TimeSpan.FromSeconds(0.5),
                        MaxMergeDuration = TimeSpan.FromSeconds(2),
                        RemoveMissing = true,
                        AddReviewIfTooLong = false,
                        SplitPatterns = new[]
                        {
                            // (the end of a sentence, a pause (comma, colon, dash), then the conjunctions, then any space)
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.After, @"(?<!\.)\.(?![\d\.])|[?!…]+"),
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.After, @"\.{3}|[,:：]+|\s*[-]+\s*"),
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.Before, @"\b(because|if|since|while|although|until|unless|so|that)\b"),
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.Before, @"\b(what|when|where|how|why)\b"),
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.Before, @"\b(with|about|for|from|into)\b"),
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.Before, @"\s")
                        }
                    },
                    new OutputSrt()
                    {
                        Id = "final-subtitles-en-srt",
                        Stage = "Subtitles",
                        TextSources = "final-subtitles-en",
                        FileSuffix = ".final-ai.srt",
                        IsResult = true,
                        ExpandSubtileDuration = TimeSpan.FromSeconds(0.3),
                        MinimumSubtitleDuration = TimeSpan.FromSeconds(1.0),
                        SaveFullFileToo = true
                    },
                    new OutputSrt()
                    {
                        Id = "debug-srt",
                        FileSuffix = ".final-ai-debug.srt",
                        Metadatas = new MetadataAggregator()
                        {
                            TimingsSource = "timings",
                            Sources = "speech-transcription,analysis-and-translation-en,annotated-timings",
                        },
                        TextSources = "",
                        WaitForFinished = true
                    },
                    new OutputCostReport()
                    {
                        Id = "costs",
                        FileSuffix = ".cost.txt",
                        OutputToConsole = false,
                        CanBeUpdated = true
                    },
                    // What the analyst of the Google transcription finds (compared with the review), in a file next to the scene
                    // ('<scene>.analysis.<step id>.json'), to compare the scenes / the settings later. Not enabled by the workflows: in an override, when wanted ({ "Id": "analysis", "Enabled": true }).
                    new OutputAnalysis()
                    {
                        Id = "analysis",
                        StepIds = "transcription-from-google-ai-transcribe",
                        CanBeUpdated = true
                    }
                }
            };

            return SubtitleGeneratorConfigLoader.ReplaceLongStringFromJsonToHybrid(
                SubtitleGeneratorConfigLoader.OverridesIdInJObject(JObject.FromObject(config, SubtitleGeneratorConfigLoader.rs_serializer), jtokenIdOverrides)
                .ToString());
        }

        static ExpandoObject Expando(params (string key, object value)[] items)
        {
            var e = new ExpandoObject();
            var dict = (IDictionary<string, object>)e;
            foreach (var (k, v) in items) dict[k] = v!;
            return e;
        }
    }
}