namespace ForgeFleet.LlmGateway;

/// <summary>
/// Cheap, conservative upper-bound estimate of a request's input tokens. It counts characters
/// rather than tokens because a tokenizer per model is not worth the dependency for a
/// reservation that is reconciled against real usage afterwards. Over-estimating is the safe
/// direction: it holds budget earlier and never lets a request through on a guess that is too
/// low. SPEC LLM-02, §15.2.
/// </summary>
public static class TokenEstimator
{
    /// <summary>Rough characters-per-token ratio; deliberately low so the estimate errs high.</summary>
    private const int CharactersPerToken = 3;

    public static long EstimateInputTokens(string requestBody)
    {
        ArgumentNullException.ThrowIfNull(requestBody);

        if (requestBody.Length == 0)
        {
            return 1;
        }

        return Math.Max(1, (long)Math.Ceiling(requestBody.Length / (double)CharactersPerToken));
    }
}
