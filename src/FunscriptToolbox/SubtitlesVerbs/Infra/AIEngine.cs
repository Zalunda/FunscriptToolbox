using Newtonsoft.Json;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    public abstract class AIEngine
    {
        [ConfigDoc("false: an AIEngineCollection skips this engine (it goes to the next one of its list).")]
        [JsonProperty(Order = 1)]
        public bool Enabled { get; set; } = true;

        [ConfigDoc("The model accepts audio. false: the audio clips are removed from the requests (the AI only gets the text and the images).",
            Advice = "Set it to what the model / the provider really accepts: a request with audio sent to a model that doesn't support it is rejected.")]
        [JsonProperty(Order = 40)]
        public bool SupportAudio { get; set; } = false;
        [ConfigDoc("The model accepts images. false: the screenshots are removed from the requests.")]
        [JsonProperty(Order = 41)]
        public bool SupportImage { get; set; } = false;

        public AIResponse Execute(
            SubtitleGeneratorContext context,
            AIRequest request)
        {
            return Execute(context, new[] { request }).First();
        }

        public abstract AIResponse[] Execute(
            SubtitleGeneratorContext context,
            AIRequest[] requests);

        /// <summary>
        /// Several requests can be sent in one call of Execute (a batch, ex. Google with UseBatchMode). false: one request by call (several:
        /// NotSupportedException), ex. a step that groups its requests sends them one by one instead (see TranscriberAudioFullAI).
        /// </summary>
        internal virtual bool CanSendSeveralRequests => false;

        /// <summary>
        /// Its requests cost nothing (an engine on this computer): sent even when "Spending $ allowed" is unchecked (see
        /// SubtitleGeneratorContext.PauseIfClosing). false: a paid request, it waits until the user allows them.
        /// </summary>
        internal virtual bool IsFree => false;

        /// <summary>
        /// Called by a step at the start of its work, before it prepares its requests (screenshots, audio clips...): NeedsUserException
        /// when it already knows that no request can be sent (ex. no API key), so the user is asked first; once answered, the step starts
        /// again without having prepared anything for nothing. The same checks are done again when a request is sent (see Execute).
        /// </summary>
        public virtual void ThrowIfNeedsUser(SubtitleGeneratorContext context)
        {
        }

        protected bool IsSupported(AIRequestPart part)
        {
            return part.AssociatedDataType switch
            {
                BinaryDataType.Audio => this.SupportAudio,
                BinaryDataType.Image => this.SupportImage,
                _ => true
            };
        }
    }
}