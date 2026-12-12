namespace WoD.Sdk.Beta.Be.Messaging.Reliability.Ef;

/// <summary>Exponential retry delay for one outbox row, from its attempt count, with jitter and a cap.</summary>
internal static class OutboxBackoff
{
    /// <summary>The wait before the next attempt, after <paramref name="attempts"/> failed ones.</summary>
    /// <param name="attempts">Failed attempts so far, at least 1.</param>
    /// <param name="baseDelay">The wait after the first failure; each further failure doubles it.</param>
    /// <param name="maxDelay">The cap on the wait, before jitter.</param>
    /// <param name="jitterSample">A sample in [0, 1): the wait lands between half and all of the exponential delay.</param>
    public static TimeSpan Delay(int attempts, TimeSpan baseDelay, TimeSpan maxDelay, double jitterSample)
    {
        var exponent = Math.Clamp(attempts - 1, 0, 30);
        var seconds = Math.Min(maxDelay.TotalSeconds, baseDelay.TotalSeconds * Math.Pow(2, exponent));
        return TimeSpan.FromSeconds(seconds * (0.5 + (0.5 * jitterSample)));
    }
}
