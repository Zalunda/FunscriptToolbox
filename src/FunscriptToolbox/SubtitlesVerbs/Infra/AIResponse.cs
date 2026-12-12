using System.Collections.Generic;
using System.Linq;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    public class AIResponse
    {
        public AIRequest Request { get; }
        public string AssistantMessage { get; }
        public Cost Cost { get; }
        public List<Cost> AdditionalCosts { get; }

        /// <summary>
        /// The provider refused the request for its content (ex. Google "PromptFeedback.BlockReason: PROHIBITED_CONTENT"): no answer to read
        /// (not a JSON error to fix), see AIRefusal. null: an answer.
        /// </summary>
        public string RefusalReason { get; set; }

        public AIResponse(
            AIRequest request, 
            string assistantMessage,
            Cost cost,
            IEnumerable<Cost> additionalCosts = null)
        {
            Request = request;
            AssistantMessage = assistantMessage;
            Cost = cost;
            AdditionalCosts = additionalCosts?.ToList() ?? new List<Cost>();
        }
    }
}