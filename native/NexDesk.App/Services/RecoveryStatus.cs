using System;

namespace NexDesk.App.Services;

internal sealed record RecoveryStatus(int Attempts = 0, int UnhealthyProbes = 0, DateTimeOffset? RetryAt = null,
    DateTimeOffset? HealthySince = null)
{
    internal const int MaxAttempts = 4;

    internal bool CanRetry(DateTimeOffset now) =>
        Attempts < MaxAttempts && RetryAt is { } retry && now >= retry;

    internal RecoveryStatus Observe(bool ready, DateTimeOffset now)
    {
        if (ready)
        {
            var since = HealthySince ?? now;
            // A brief recovery must not reset the budget in a crash loop.
            return now - since >= TimeSpan.FromSeconds(30) ? new(HealthySince: since) :
                this with { UnhealthyProbes = 0, HealthySince = since, RetryAt = null };
        }

        int failures = Math.Min(UnhealthyProbes + 1, 2);
        return this with
        {
            UnhealthyProbes = failures,
            HealthySince = null,
            RetryAt = failures == 2 && Attempts < MaxAttempts
                ? RetryAt ?? now.AddSeconds(1 << Attempts) : null,
        };
    }

    internal RecoveryStatus RecordAttempt() => this with { Attempts = Attempts + 1, RetryAt = null, UnhealthyProbes = 0 };
}
