namespace Libation.Mobile.Core;

/// <param name="Skipped">Nothing to do for this source (not connected, nothing changed); left out of the summary.</param>
public sealed record SourceSyncOutcome(bool Success, string Message, bool Skipped = false);

public interface ISourceSyncJob
{
    string Name { get; }
    Task<SourceSyncOutcome> RunAsync(CancellationToken cancellationToken);
}

public sealed class SourceSyncJob(string name, Func<CancellationToken, Task<SourceSyncOutcome>> run) : ISourceSyncJob
{
    public string Name => name;
    public Task<SourceSyncOutcome> RunAsync(CancellationToken cancellationToken) => run(cancellationToken);
}

public sealed record SourceSyncReport(string Name, SourceSyncOutcome Outcome);

public sealed record LibrarySyncSummary(IReadOnlyList<SourceSyncReport> Reports)
{
    public bool AnyFailed => Reports.Any(r => !r.Outcome.Success && !r.Outcome.Skipped);
    public bool AnySucceeded => Reports.Any(r => r.Outcome.Success && !r.Outcome.Skipped);

    public string Text
    {
        get
        {
            var shown = Reports.Where(r => !r.Outcome.Skipped).ToList();
            if (shown.Count == 0) return "Nothing to sync yet. Sign in to Audible or connect Telegram.";
            return string.Join("\n", shown.Select(r => r.Outcome.Success
                ? $"{r.Name}: {r.Outcome.Message}".TrimEnd(' ', ':')
                : $"{r.Name} could not sync: {r.Outcome.Message}".TrimEnd(' ', ':')));
        }
    }
}

/// <summary>
/// Runs every source's sync as its own job. A failing or cancelled-by-error job is reported and the others still
/// run; each job only touches its own source's data, so one source failing never removes another's books.
/// </summary>
public sealed class LibrarySyncCoordinator
{
    public async Task<LibrarySyncSummary> RunAsync(IEnumerable<ISourceSyncJob> jobs, CancellationToken cancellationToken = default)
    {
        var reports = new List<SourceSyncReport>();
        foreach (var job in jobs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SourceSyncOutcome outcome;
            try { outcome = await job.RunAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { outcome = new SourceSyncOutcome(false, ex.Message); }
            reports.Add(new SourceSyncReport(job.Name, outcome));
        }
        return new LibrarySyncSummary(reports);
    }
}
