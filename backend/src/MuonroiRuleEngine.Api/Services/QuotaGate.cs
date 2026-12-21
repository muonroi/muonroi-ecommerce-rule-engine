namespace MuonroiRuleEngine.Api.Services;

/// <summary>
/// Serializes quota check + insert so parallel requests cannot race past
/// a plan limit (verified: 12 parallel registrations created 6 users on a
/// Free tenant capped at 3 — BillingService.CheckAsync counts, then the
/// caller inserts, with no atomicity between the two).
///
/// A process-wide semaphore is deliberately simple: this is a single-
/// instance demo (SQLite/Postgres, one container), quota-gated creations
/// are rare, and the critical section is one count + one insert. A
/// multi-instance deployment would need a DB-level guard instead
/// (serializable transaction / advisory lock per tenant).
/// Usage: acquire BEFORE the quota check and hold until after
/// SaveChangesAsync (using-declaration at action scope).
/// </summary>
public static class QuotaGate
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static async Task<IDisposable> AcquireAsync(
        CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        return new Releaser();
    }

    private sealed class Releaser : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Gate.Release();
        }
    }
}
