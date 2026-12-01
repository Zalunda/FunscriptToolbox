using System;
using System.Linq;
using System.Net.Http;
using System.Net;
using System.Runtime.Serialization;
using System.Text;

namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    [Serializable]
    public class AIEngineAPIException : Exception
    {
        public AIEngineErrorType ErrorType { get; }
        public string EngineIdentifier { get; }

        public AIEngineAPIException()
        {
            ErrorType = AIEngineErrorType.Other;
        }

        public AIEngineAPIException(string message) : base(message)
        {
            ErrorType = AIEngineErrorType.Other;
        }

        public AIEngineAPIException(string message, AIEngineErrorType errorType, string engineIdentifier = null)
            : base(message)
        {
            ErrorType = errorType;
            EngineIdentifier = engineIdentifier;
        }

        public AIEngineAPIException(string message, Exception innerException) : base(message, innerException)
        {
            ErrorType = AIEngineErrorType.Other;
        }

        public AIEngineAPIException(string message, Exception innerException, AIEngineErrorType errorType, string engineIdentifier = null)
            : base(message, innerException)
        {
            ErrorType = errorType;
            EngineIdentifier = engineIdentifier;
        }

        public static AIEngineAPIException FromAggregateException(AggregateException ex, string engineIdentifier)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Error while communicating with the API (aggregate): {ex.Message}");
            var errorType = AIEngineErrorType.Other;
            foreach (var innerException in ex.InnerExceptions)
            {
                sb.AppendLine($"    InnerException: {innerException.Message}");
                var innerErrorType = ClassifyException(innerException);
                if (innerErrorType != AIEngineErrorType.Other)
                {
                    errorType = innerErrorType;
                }
            }
            throw new AIEngineAPIException(sb.ToString(), ex, errorType, engineIdentifier);
        }

        public static Exception FromHttpRequestException(HttpRequestException ex, string engineIdentifier)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Error while communicating with the API (http): {ex.Message}");
            if (ex.InnerException != null)
            {
                sb.AppendLine($"    InnerException: {ex.InnerException.Message}");
            }
            var errorType = ClassifyException(ex);
            throw new AIEngineAPIException(sb.ToString(), ex, errorType, engineIdentifier);
        }

        public static Exception FromHttpStatusCode(HttpResponseMessage response, string engineIdentifier)
        {
            var errorType = ClassifyHttpStatusCode(response.StatusCode);
            // (the body says why, ex. Google: 400 with 'API_KEY_INVALID': a key refused)
            string body = null;
            try { body = response.Content?.ReadAsStringAsync().GetAwaiter().GetResult(); } catch (Exception) { }
            if (errorType == AIEngineErrorType.Other && ClassifyErrorMessage(body) == AIEngineErrorType.KeyRefused)
                errorType = AIEngineErrorType.KeyRefused;
            var detail = string.IsNullOrWhiteSpace(body) ? "" : " " + (body.Length > 300 ? body.Substring(0, 300) + "…" : body).Replace("\r", " ").Replace("\n", " ");
            throw new AIEngineAPIException(
                $"Error: {response.StatusCode} - {response.ReasonPhrase}{detail}",
                errorType,
                engineIdentifier);
        }

        /// <summary>
        /// An API key refused (see AIEngineErrorType.KeyRefused), in this exception or inside it: the user asked for it again ('needs you'),
        /// with the name of the key of the engine. null: not a key refused (or the name of the key is not known).
        /// </summary>
        internal static NeedsUserException AsKeyRefused(Exception ex)
        {
            if (ex is AggregateException aggregate)
                return aggregate.InnerExceptions.Select(AsKeyRefused).FirstOrDefault(n => n != null);
            for (var e = ex; e != null; e = e.InnerException)
            {
                if (e is AIEngineAPIException api && api.ErrorType == AIEngineErrorType.KeyRefused)
                {
                    // (EngineIdentifier: '<BaseAddress>|<APIKeyName>|<Model>', see AIEngineAPI)
                    var keyName = api.EngineIdentifier?.Split('|').Skip(1).FirstOrDefault();
                    if (string.IsNullOrEmpty(keyName))
                        return null;
                    // (the reason of the provider: a 403 can also be about billing, a region, the access to a model: not always the key)
                    var reason = api.Message?.Replace("\r", " ").Replace("\n", " ").Trim();
                    if (reason?.Length > 240)
                        reason = reason.Substring(0, 240) + "…";
                    return new NeedsUserException(
                        $"The API key '{keyName}' was refused by the provider: enter it again (copied whole, for the right provider), unless its answer " +
                        $"says otherwise: {reason}",
                        NeedsUserException.PrivateKeyActionPrefix + keyName);
                }
                if (e is AggregateException inner)
                    return AsKeyRefused(inner);
            }
            return null;
        }

        public static Exception FromErrorInResponseBody(dynamic errorInResponseBody, string engineIdentifier)
        {
            var errorType = errorInResponseBody.type?.ToString();
            var message = errorInResponseBody?.message?.ToString();
            var errorCode = errorInResponseBody?.code?.ToString();
            var classifiedError = ClassifyErrorMessage(message, errorCode);

            throw new AIEngineAPIException(
                $"type={errorType}, errorCode={errorCode}, message={message}",
                classifiedError,
                engineIdentifier);
        }

        private static AIEngineErrorType ClassifyException(Exception ex)
        {
            if (ex is HttpRequestException httpEx)
            {
                var message = httpEx.Message;
                if (message.Contains("429"))
                    return AIEngineErrorType.QuotasUsed;
                if (message.Contains("502") || message.Contains("503") || message.Contains("504"))
                    return AIEngineErrorType.ServiceUnavailable;
            }
            return AIEngineErrorType.Other;
        }

        private static AIEngineErrorType ClassifyHttpStatusCode(HttpStatusCode statusCode)
        {
            switch ((int)statusCode)
            {
                case 401: // Unauthorized
                case 403: // Forbidden
                    return AIEngineErrorType.KeyRefused;
                case 429: // Too Many Requests
                    return AIEngineErrorType.QuotasUsed;
                case 402: // Payment Required
                    return AIEngineErrorType.QuotasUsed;
                case 503: // Service Unavailable
                    return AIEngineErrorType.ServiceUnavailable;
                case 502: // Bad Gateway
                    return AIEngineErrorType.ServiceUnavailable;
                case 504: // Gateway Timeout
                    return AIEngineErrorType.ServiceUnavailable;
                case 500: // Internal Server Error
                    return AIEngineErrorType.ServiceUnavailable;
                default:
                    return AIEngineErrorType.Other;
            }
        }

        private static AIEngineErrorType ClassifyErrorMessage(string message, string errorCode = null)
        {
            if (string.IsNullOrEmpty(message) && string.IsNullOrEmpty(errorCode))
                return AIEngineErrorType.Other;

            var lowerMessage = (message ?? "").ToLowerInvariant();
            var lowerCode = (errorCode ?? "").ToLowerInvariant();

            // The API key refused (Google: 'API_KEY_INVALID' / 'API key not valid'; OpenAI: 'Incorrect API key'; Anthropic: 'invalid x-api-key')
            if (lowerMessage.Contains("api_key_invalid") ||
                lowerMessage.Contains("api key not valid") ||
                lowerMessage.Contains("incorrect api key") ||
                lowerMessage.Contains("invalid api key") ||
                lowerMessage.Contains("invalid x-api-key") ||
                lowerMessage.Contains("invalid_api_key") ||
                lowerCode.Contains("invalid_api_key") ||
                lowerCode.Contains("api_key_invalid"))
            {
                return AIEngineErrorType.KeyRefused;
            }

            // Quota/Rate limit related
            if (lowerMessage.Contains("rate limit") ||
                lowerMessage.Contains("rate_limit") ||
                lowerMessage.Contains("quota") ||
                lowerMessage.Contains("exceeded") ||
                lowerMessage.Contains("too many requests") ||
                lowerMessage.Contains("insufficient_quota") ||
                lowerMessage.Contains("billing") ||
                lowerMessage.Contains("credit") ||
                lowerMessage.Contains("limit reached") ||
                lowerCode.Contains("rate_limit") ||
                lowerCode.Contains("quota") ||
                lowerCode.Contains("insufficient"))
            {
                return AIEngineErrorType.QuotasUsed;
            }

            // Service unavailable related
            if (lowerMessage.Contains("service unavailable") ||
                lowerMessage.Contains("temporarily unavailable") ||
                lowerMessage.Contains("overloaded") ||
                lowerMessage.Contains("capacity") ||
                lowerMessage.Contains("server error") ||
                lowerCode.Contains("unavailable") ||
                lowerCode.Contains("overloaded"))
            {
                return AIEngineErrorType.ServiceUnavailable;
            }

            return AIEngineErrorType.Other;
        }
    }
}