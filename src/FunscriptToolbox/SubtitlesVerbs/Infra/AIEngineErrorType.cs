namespace FunscriptToolbox.SubtitlesVerbs.Infra
{
    public enum AIEngineErrorType
    {
        None,
        QuotasUsed,
        ServiceUnavailable,
        Other,
        /// <summary>The API key is refused (not valid, revoked, not for this provider): the user is asked for it again ('needs you').</summary>
        KeyRefused
    }
}