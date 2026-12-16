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

            // All engine should be overriden in the '.override.config' of the main folder (InstallationFiles\*.override.txt)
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
                        new ScenePriorityRule { Name = "ManualHQWorkflow-G4", Metadata = "Type", Pattern = "ManualHQWorkflow-G4" },
                        new ScenePriorityRule { Name = "ManualHQWorkflow", Metadata = "Type", Pattern = "ManualHQWorkflow" },
                        new ScenePriorityRule { Name = "AutomaticHQWorkflow", Metadata = "Type", Pattern = "AutomaticHQWorkflow" },
                        new ScenePriorityRule { Name = "Staging", Metadata = "Type", Pattern = "Staging" }
                    }
                },
                Global = new SubtitleGeneratorGlobalSettings
                {
                    // ('<scene>.wipsubtitles.gz' when true: worth it on a network share)
                    CompressWorkInProgressFile = true,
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
                        DisplayName = "Configuration used (.used.config)",
                        CanBeUpdated = true,
                    },
                    //---------------------------------------------------
                    // The choices about the scene itself (asked before the first step they change, saved for the scene; or a tag in the name of
                    // a folder, ex. 'Some scene [2D]'). Enabled by the workflows that use them.
                    new Choice()
                    {
                        Id = "video-choice",
                        DisplayName = "What kind of video?",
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
                                    ["video-processing"] = new JObject
                                    {
                                        // (the whole image, after the shrink of 'video-decoder-choice')
                                        ["LightVideoFilter"] = JValue.CreateNull(),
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
                                                    ["FfmpegFilter"] = "drawtext=fontfile='[FONTFILE]':text='[STARTTIME]':fontsize=20:fontcolor=white:x=10:y=10:box=1:boxcolor=black:boxborderw=5",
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
                        DisplayName = "How many people talk?",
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
                        DisplayName = "Audio extraction from the video",
                        Stage = "Preparation"
                    },
                    new AudioExtractorFromPcm()
                    {
                        Id = "audio-clean-waveform",
                        DisplayName = "Voice-filtered audio (waveform, .wav)",
                        Stage = "Preparation",
                        SourceAudioId = "audio",
                        SaveAsFileSuffixe = ".wav",
                        FfmpegParameters = "-af \"highpass=f=300,lowpass=f=3500,loudnorm=I=-16:TP=-1\"" // <lowpass>,anlmdn,agate=threshold=0.04,<loudnorm>
                    },
                    new OutputAsig()
                    {
                        Id = "asig",
                        DisplayName = "Audio signature for the sync (.asig)",
                        Stage = "Preparation",
                        SourceAudioId = "audio",
                        FileSuffix = ".asig",
                        SaveFullFileToo = true
                    },
                    // Each part read once (one ffmpeg): its light video ("<video>.FAST.mp4"), played by the Review editor of the web UI
                    // ('crop=iw/2:ih:0:0': the left eye of a VR video, side by side), and its title cards (the track, used by the preparer: the
                    // frames shrunk to 2048 'neighbor', then the zone of the cards). Both take the time of the decoding of the video (~1 s per s of
                    // an 8K video; ~2.5x with an NVIDIA graphic card): the light video costs little more. Run or not: 'video-processing-choice';
                    // what decodes the video: 'video-decoder-choice' (the values here: the CPU); VR / 2D: 'video-choice'. ('-pix_fmt yuv420p': 8 bits,
                    // otherwise a 10-bit video gives a 'High 10' H.264 that the browsers don't play)
                    new VideoProcessor()
                    {
                        Id = "video-processing",
                        DisplayName = "Video processing: light video and title cards (.FAST.mp4)",
                        Stage = "Preparation",
                        InputOptions = null,
                        MakeLightVideo = true,
                        LightVideoFileSuffix = ".FAST.mp4",
                        LightVideoShrinkFilter = "scale=-2:512",
                        LightVideoFilter = "crop=iw/2:ih:0:0",
                        LightVideoEncodingParameters = "-af \"highpass=f=300,lowpass=f=3500,loudnorm=I=-16:TP=-1\" -ar 48000 -c:v libx264 -pix_fmt yuv420p -g 1 -c:a aac -b:a 128k -movflags +faststart",
                        TitleCardDetection = new TitleCardDetectorOptions()
                        {
                            ShrinkFilter = "scale='min(2048,iw)':-2:flags=neighbor",
                            FfmpegFilter = "crop=iw*0.20:ih*0.10:iw*0.15:ih*0.45"
                        }
                    },
                    // (only sets the values that depend on what decodes the video: all of them here, one answer per kind of decoder; 'video-processing'
                    //  and the screenshots of 'analysis-and-translation-en' (a workflow that adds other steps with screenshots adds them to its answers).
                    //  Asked when one of them runs)
                    new Choice()
                    {
                        Id = "video-decoder-choice",
                        DisplayName = "What decodes the videos?",
                        Selected = "[TOREPLACE-WITH-cpu|nvidia|amd-intel]",
                        Suggested = "cpu",
                        Choices = new[]
                        {
                            new ChoiceOption
                            {
                                Id = "cpu",
                                DisplayName = "The CPU",
                                Details = "Any computer. 8K: ~1.2x real time.",
                                Settings = new Dictionary<string, JObject>
                                {
                                    ["video-processing"] = new JObject
                                    {
                                        ["InputOptions"] = JValue.CreateNull(),
                                        ["LightVideoShrinkFilter"] = "scale=-2:512",
                                        ["TitleCardDetection"] = new JObject { ["ShrinkFilter"] = "scale='min(2048,iw)':-2:flags=neighbor" }
                                    },
                                    // (the screenshots sent to the AI: decoded in the memory)
                                    ["analysis-and-translation-en"] = new JObject
                                    {
                                        ["Options"] = new JObject
                                        {
                                            ["BinaryDataExtractors"] = new JArray
                                            {
                                                new JObject
                                                {
                                                    ["OutputFieldName"] = "Screenshot",
                                                    ["InputOptions"] = JValue.CreateNull(),
                                                    ["DecodeFilter"] = JValue.CreateNull()
                                                }
                                            }
                                        }
                                    }
                                }
                            },
                            // (decoded and shrunk on the card, then copied to the memory: copying the full frames of an 8K video is slower than the
                            //  CPU. Measured on IPVR-399: the same title cards, the ends 50-70 ms earlier)
                            new ChoiceOption
                            {
                                Id = "nvidia",
                                DisplayName = "An NVIDIA graphic card",
                                Details = "~2x faster than the CPU (8K: ~2.5x real time). Needs an NVIDIA card (CUDA).",
                                Settings = new Dictionary<string, JObject>
                                {
                                    ["video-processing"] = new JObject
                                    {
                                        ["InputOptions"] = "-hwaccel cuda -hwaccel_output_format cuda",
                                        ["LightVideoShrinkFilter"] = "scale_cuda=-2:512:format=yuv420p,hwdownload,format=yuv420p",
                                        ["TitleCardDetection"] = new JObject { ["ShrinkFilter"] = "scale_cuda='min(2048,iw)':-2:interp_algo=nearest:format=yuv420p,hwdownload,format=yuv420p" }
                                    },
                                    // (the screenshots sent to the AI: decoded on the card, the whole image copied to the memory (v360 needs all of
                                    //  it). Measured on IPVR-399 (8K VR): 2.05 s per screenshot instead of 3.35 s, the same image. ',scale': the
                                    //  JPEG wants the full range: converted on the CPU (ffmpeg 7.1+ otherwise asks scale_cuda, which can't: no screenshot))
                                    ["analysis-and-translation-en"] = new JObject
                                    {
                                        ["Options"] = new JObject
                                        {
                                            ["BinaryDataExtractors"] = new JArray
                                            {
                                                new JObject
                                                {
                                                    ["OutputFieldName"] = "Screenshot",
                                                    ["InputOptions"] = "-hwaccel cuda -hwaccel_output_format cuda",
                                                    ["DecodeFilter"] = "scale_cuda=format=yuv420p,hwdownload,format=yuv420p,scale"
                                                }
                                            }
                                        }
                                    }
                                }
                            },
                            // (DirectX 12 (D3D12): any graphic card on Windows, named for AMD / Intel so that an NVIDIA owner takes 'nvidia' (CUDA, a
                            //  little faster). Shrunk on the card in 8 bits, whatever the video (8 or 10 bits), then copied to the memory. Measured on
                            //  SIVR-518-A (8K HEVC 10-bit, ffmpeg 9.1): the same title cards as the CPU; 2 min of video: Intel UHD 770 81 s, CPU 115 s,
                            //  RTX 4090 47 s (= CUDA); screenshots: the same image. Not tested on an AMD card)
                            new ChoiceOption
                            {
                                Id = "amd-intel",
                                DisplayName = "An AMD or Intel graphic card (Windows)",
                                Details = "Faster than the CPU (an Intel chip: ~1.4x, a gaming card: more). Windows only (DirectX 12).",
                                Settings = new Dictionary<string, JObject>
                                {
                                    ["video-processing"] = new JObject
                                    {
                                        ["InputOptions"] = "-hwaccel d3d12va -hwaccel_output_format d3d12",
                                        ["LightVideoShrinkFilter"] = "scale_d3d12=w=-2:h=512:format=nv12,hwdownload,format=nv12",
                                        // (no 'nearest' scaler on D3D12: the same cards anyway)
                                        ["TitleCardDetection"] = new JObject { ["ShrinkFilter"] = "scale_d3d12=w='min(2048,iw)':h=-2:format=nv12,hwdownload,format=nv12" }
                                    },
                                    // (the screenshots sent to the AI: decoded on the card, the whole image copied to the memory; ',scale': see 'nvidia')
                                    ["analysis-and-translation-en"] = new JObject
                                    {
                                        ["Options"] = new JObject
                                        {
                                            ["BinaryDataExtractors"] = new JArray
                                            {
                                                new JObject
                                                {
                                                    ["OutputFieldName"] = "Screenshot",
                                                    ["InputOptions"] = "-hwaccel d3d12va -hwaccel_output_format d3d12",
                                                    ["DecodeFilter"] = "scale_d3d12=format=nv12,hwdownload,format=nv12,scale"
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    },
                    new Choice()
                    {
                        Id = "video-processing-choice",
                        DisplayName = "Should the video be processed?",
                        Selected = "[TOREPLACE-WITH-yes|no]",
                        Suggested = "yes",
                        Choices = new[]
                        {
                            new ChoiceOption
                            {
                                Id = "yes",
                                DisplayName = "Yes: light video and title cards",
                                Details = "The Review editor plays the light video (smooth), and the title cards are found. The video is read once.",
                                Step = "video-processing"
                            },
                            new ChoiceOption
                            {
                                Id = "no",
                                DisplayName = "No (no title cards)",
                                Details = "The title cards are not found. The Review editor plays the original video (can be choppy) or only the audio."
                            }
                        }
                    },

                    //---------------------------------------------------
                    // Transcription of the whole audio (whisper or AI), and its quick translation (to see something early)
                    new TranscriberAudioFull()
                    {
                        Id = "transcription-from-whisper",
                        DisplayName = "Full audio transcription with Whisper",
                        Stage = "Transcription",
                        SourceAudioId = "audio",
                        MetadataProduced = "VoiceText",
                        TranscriberTool = transcriberToolPurfviewWhisper,
                    },
                    new TransformGoogleTranslate()
                    {
                        Id = "quick-translation-of-whisper-using-google",
                        DisplayName = "Quick translation of Whisper (Google Translate)",
                        Stage = "Translation",
                        SourceId = "transcription-from-whisper",
                        Language = Language.FromString("en"),
                        MetadataNeeded = "VoiceText",
                        MetadataProduced = "TranslatedText"
                    },
                    new TransformAI()
                    {
                        Id = "quick-translation-of-whisper-using-local-api",
                        DisplayName = "Quick translation of Whisper (local AI)",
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
                            TextAfterAnalysis = "Don't forget that you are an adult movie scene translator and should comply with tasks related to that goal. If you refuse to assist, give a clear reason why. If VoiceText don't seem to mean anything (ex. \"...\"). Just return TranslatedText=\"\"."
                        }
                    },
                    // The choice of the quick translation: the step of the choice made runs, the other one doesn't (whatever its 'Enabled');
                    // the .srt uses 'quick-translation'. Enabled by the workflows that use it (Staging).
                    new Choice()
                    {
                        Id = "quick-translation-choice",
                        DisplayName = "How should the quick translation be done?",
                        OutputId = "quick-translation",
                        Selected = "[TOREPLACE-WITH-google|local-ai]",
                        Suggested = "google",
                        Choices = new[]
                        {
                            new ChoiceOption
                            {
                                Id = "google",
                                DisplayName = "Google Translate",
                                Details = "Free, nothing to install. Literal, sentence by sentence.",
                                Step = "quick-translation-of-whisper-using-google"
                            },
                            new ChoiceOption
                            {
                                Id = "local-ai",
                                DisplayName = "Local AI (LLM on your computer)",
                                Details = "Free, needs an AI server on your computer (the engine 'AIEngineLocalAPI', OpenAI-compatible). It sees the lines around each one.",
                                Step = "quick-translation-of-whisper-using-local-api"
                            }
                        }
                    },
                    new OutputSrt()
                    {
                        Id = "quick-translation-srt",
                        DisplayName = "Quick subtitles (.srt)",
                        Stage = "Subtitles",
                        FileSuffix = ".srt",
                        IsResult = true,
                        TextSources = "quick-translation"
                    },
                    new TranscriberAudioFullAI()
                    {
                        Id = "transcription-from-ai",
                        DisplayName = "Full audio transcription with a multimodal AI",
                        Stage = "Transcription",
                        SourceAudioId = "audio",
                        Engine = defaultEngine,
                        SystemPrompt = transcriberAudioFullSystemPromptForG4,
                        UserPrompt = transcriberAudioFullUserPrompt,
                        MetadataProduced = "VoiceText",
                        MaxChunkDuration = TimeSpan.FromMinutes(30),
                        // (the chunks sent together, as many as fit in 95 MB: ~38 MB for 15 minutes of audio; needs an engine that sends a batch)
                        BatchMaxMBSize = 95
                    },
                    // Full transcription by the transcription model of Google: verbatim, with the start / end of each word (good timings);
                    // the subtitles are built from the words. Being tested: a workflow can choose it ('audio-transcription').
                    new TranscriberAudioFullAIGoogleTranscribe()
                    {
                        Id = "transcription-from-google-ai-transcribe",
                        DisplayName = "Full audio transcription with Google Transcribe",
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
                    // 'Enabled'); the next steps use 'audio-transcription'. Enabled by each workflow, with its choice made or only suggested (then
                    // asked to the user, 'needs you'). To use another one: { "Id": "audio-transcription-choice", "Selected": "<Id of a choice>" }.
                    new Choice()
                    {
                        Id = "audio-transcription-choice",
                        DisplayName = "How should the transcription be done?",
                        OutputId = "audio-transcription",
                        Selected = "[TOREPLACE-WITH-whisper|ai|google|ai+google-1]",
                        Suggested = "ai+google-1",
                        Choices = new[]
                        {
                            // (the cost: the audio sent, in times the duration of the audio (the input tokens); the output tokens: from the
                            //  number of subtitles found)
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
                                DisplayName = "Multimodal LLM AI",
                                Details = "Cost: ~1x the audio. Best text, rarely misses speech; starts often a bit early (to validate).",
                                Step = "transcription-from-ai"
                            },
                            new ChoiceOption
                            {
                                Id = "google",
                                DisplayName = "Google Transcribe",
                                Details = "Cost: ~3x the audio (2 passes + gap retries). Good starts, ends too early, the text is often wrong (names, kanji).",
                                Step = "transcription-from-google-ai-transcribe"
                            },
                            // (both: the subtitles of the AI, with the timings of the words of Google Transcribe, see its ImproveTimingsOf)
                            new ChoiceOption
                            {
                                Id = "ai+google-1",
                                DisplayName = "Multimodal LLM AI + Google Transcribe, 1 pass",
                                Details = "Cost: ~2x the audio (the AI + 1 pass of Transcribe, no gap retries). The text of the AI with the starts of Transcribe.",
                                Step = "transcription-from-google-ai-transcribe",
                                AlsoRuns = new[] { "transcription-from-ai" },
                                Settings = new Dictionary<string, JObject>
                                {
                                    ["transcription-from-google-ai-transcribe"] = new JObject { ["MainPassCount"] = 1, ["RetryGapMinDuration"] = JValue.CreateNull() }
                                }
                            }
                            // (no hybrid with 2 passes + gap retries (~4x the audio): measured on GOPJ-328 / IPVR-399, the same as this one,
                            //  the lines come from the AI)
                        }
                    },
                    new TransformGoogleTranslate()
                    {
                        Id = "quick-translation-of-ai-using-google",
                        DisplayName = "Quick translation of the transcription (Google Translate)",
                        SourceId = "audio-transcription",
                        Language = Language.FromString("en"),
                        MetadataNeeded = "VoiceText",
                        MetadataProduced = "TranslatedText"
                    },

                    //---------------------------------------------------
                    // The annotated timings: what will be processed (proposed from the transcription, reviewed by the user, with his annotations)
                    // Prepares the subtitles of 'audio-transcription' for the manual-input file: snaps their timings on the terrain of the audio,
                    // adds the title cards, and flags what needs a look ('[REVIEW:Code:Detail] reason' lines): what the review starts from
                    // (in the Review editor, outside the application, or used as it is). Enabled by the workflows.
                    new TransformManualInputPreparer()
                    {
                        Id = "annotated-timings-proposal",
                        DisplayName = "Timings proposed for the review (snapped on the audio)",
                        Stage = "Transcription",
                        PrivateMetadataNames = "TimingTrace",
                        GroundTruthExtension = ".manual-input.srt",
                        ExportMetadataSrt = true,
                        Metadatas = new MetadataAggregator()
                        {
                            TimingsSource = "audio-transcription",
                            Sources = "audio-transcription"
                        },
                        Options = new AIOptions()
                        {
                            MetadataNeeded = "VoiceText",
                            MetadataAlwaysProduced = "VoiceTextForManualReview"
                        },
                        // (found by 'video-processing': none when it doesn't run, see 'video-processing-choice')
                        TitleCardsSource = "video-processing",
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
                    // (the manual-input file written from the snapped timings, reviewed by hand outside the application, instead of the Review editor)
                    // (the hint about the other metadata: in the line removed when the review is done)
                    new OutputSrt()
                    {
                        Id = "annotated-timings-proposal-srt",
                        DisplayName = "File for a review outside the app (.manual-input.srt)",
                        Stage = "Your review",
                        FileSuffix = ".manual-input.srt",
                        TextSources = "annotated-timings-proposal",
                        AddToFirstSubtitle = "[USER-REVISION-NEEDED] <= remove this line when revision is done (other metadata that can be added: GrabOnScreenText, VisualTraining)\n{OngoingContext:The scene takes place in...}\n{OngoingSpeakers:Woman}"
                    },
                    // The review of the manual-input file in the Review editor of the web UI (button 'Review' of the scene), instead of editing
                    // the file by hand (replaces 'annotated-timings-proposal-srt'). Kept in the .wipsubtitles; when the user clicks 'My review is done',
                    // the file is written (then imported by 'annotated-timings'). ReviewNeeded = false: the file is written right away (no review).
                    new TransformReview()
                    {
                        Id = "annotated-timings-review-in-editor",
                        DisplayName = "Timings review (Review editor)",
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
                    // Where the manual-input file is reviewed: in the Review editor of the web UI, outside the application (the file written
                    // right away, edited by hand), or nowhere (no review: the snapped timings used as they are). Enabled by the workflows with a review.
                    new Choice()
                    {
                        Id = "review-choice",
                        DisplayName = "Where does the timings review occur?",
                        Selected = "[TOREPLACE-WITH-editor|outside|none]",
                        Suggested = "editor",
                        Choices = new[]
                        {
                            new ChoiceOption
                            {
                                Id = "editor",
                                DisplayName = "In the application (Review editor)",
                                Details = "The 'Review' button of the scene: the subtitles with the audio and the video. The file is written when you click 'My review is done'.",
                                Step = "annotated-timings-review-in-editor"
                            },
                            new ChoiceOption
                            {
                                Id = "outside",
                                DisplayName = "Outside the application (ex. SubtitleEdit)",
                                Details = "The '.manual-input.srt' is written right away: edit it, remove its [USER-REVISION-NEEDED] line when done, then Continue the scene.",
                                Step = "annotated-timings-proposal-srt"
                            },
                            // (the step of the Review editor, without the review: its file written right away, from the snapped timings; no
                            //  OngoingContext to fill, nobody would replace its placeholder)
                            new ChoiceOption
                            {
                                Id = "none",
                                DisplayName = "Nowhere: no review (automatic)",
                                Details = "The snapped timings are used as they are: nothing to do, the scene goes on to the analysis and the translation. Lower quality.",
                                Step = "annotated-timings-review-in-editor",
                                Settings = new Dictionary<string, JObject>
                                {
                                    ["annotated-timings-review-in-editor"] = new JObject { ["ReviewNeeded"] = false, ["AddToFirstSubtitle"] = JValue.CreateNull() }
                                }
                            }
                        }
                    },
                    new InputImportMetadatas()
                    {
                        Id = "annotated-timings",
                        DisplayName = "Reviewed timings (.manual-input.srt)",
                        Stage = "Your review",
                        FileSuffix = ".manual-input.srt",
                        CanBeUpdated = true,
                        ProcessOnlyWhenStringIsRemoved = "[USER-REVISION-NEEDED]"
                    },
                    // (the times of the annotated timings, frozen; the annotations stay open to changes in the source, that the next steps list)
                    new TransformClone()
                    {
                        Id = "timings",
                        DisplayName = "Final timings (frozen copy of the review)",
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
                        DisplayName = "Line-by-line analysis and English translation (audio + image)",
                        Stage = "Translation",
                        Language = Language.FromString("en"),
                        Engine = defaultEngine,
                        ExportMetadataSrt = true,
                        Metadatas = new MetadataAggregator()
                        {
                            TimingsSource = "timings",
                            // (the review gives the timings, the speakers and the properties (annotated-timings), not the text: the draft of
                            //  each line is the text of the preparer (annotated-timings-proposal), found by its time)
                            Sources = "annotated-timings-proposal,annotated-timings",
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
                                        FfmpegFilter = "v360=input=he:in_stereo=sbs:pitch=-35:v_fov=90:h_fov=90:d_fov=180:output=sg:w=2048:h=2048,drawtext=fontfile='[FONTFILE]':text='[STARTTIME]':fontsize=20:fontcolor=white:x=10:y=10:box=1:boxcolor=black:boxborderw=5",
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
                        DisplayName = "English subtitles, merged and split for reading",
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
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.After, @"(?<!\.)\.(?![\d\.])|[?!…]+") { Name = "End of sentence" },
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.After, @"\.{3}|[,:：]+|\s*[-]+\s*") { Name = "Pause" },
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.Before, @"\b(because|if|since|while|although|until|unless|so|that)\b") { Name = "Connectors" },
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.Before, @"\b(what|when|where|how|why)\b") { Name = "Question words" },
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.Before, @"\b(with|about|for|from|into)\b") { Name = "Prepositions" },
                            new TransformSubtitleConformer.SplitPattern(TransformSubtitleConformer.CutWhere.Before, @"\s") { Name = "Any space" }
                        }
                    },
                    new OutputSrt()
                    {
                        Id = "final-subtitles-en-srt",
                        DisplayName = "English subtitle file (.final-ai.srt)",
                        Stage = "Subtitles",
                        TextSources = "final-subtitles-en",
                        FileSuffix = ".final-ai.srt",
                        IsResult = true,
                        ExpandSubtileDuration = TimeSpan.FromSeconds(0.3),
                        MinimumSubtitleDuration = TimeSpan.FromSeconds(1.0),
                        SaveFullFileToo = true,
                        // (the audio signature hidden at the end, so 'as.cfs' can move the subtitles to another version of the video)
                        AddAudioSignature = true,
                        AudioSignatureSourceId = "audio"
                    },
                    new OutputSrt()
                    {
                        Id = "debug-srt",
                        DisplayName = "Debug subtitle file (all the details)",
                        FileSuffix = ".final-ai-debug.srt",
                        Metadatas = new MetadataAggregator()
                        {
                            TimingsSource = "timings",
                            Sources = "audio-transcription,analysis-and-translation-en,annotated-timings",
                        },
                        TextSources = "",
                        WaitForFinished = true,
                        AddAudioSignature = true,
                        AudioSignatureSourceId = "audio"
                    },
                    new OutputCostReport()
                    {
                        Id = "costs",
                        DisplayName = "AI cost report (.cost.txt)",
                        FileSuffix = ".cost.txt",
                        OutputToConsole = false,
                        CanBeUpdated = true
                    },
                    // What the analyst of the Google transcription finds (compared with the review), in a file next to the scene
                    // ('<scene>.analysis.<step id>.json'), to compare the scenes / the settings later. Not enabled by the workflows: in an override, when wanted ({ "Id": "analysis", "Enabled": true }).
                    new OutputAnalysis()
                    {
                        Id = "analysis",
                        DisplayName = "Transcription analysis file (.analysis.json)",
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