using PoMode.Api.Infrastructure;

namespace PoMode.Api.Features.Analysis;

/// <summary>Hourly sweep deleting job folders older than 7 days, plus a size cap: when the store
/// outgrows the budget, the oldest completed jobs go first.</summary>
public sealed class JobCleanupService(
    JobStore store,
    ILogger<JobCleanupService> logger) : BackgroundService
{
    /// <summary>2 GB locally (~50 average jobs of stem WAVs), 512 MB on Azure F1 (1 GB disk quota).</summary>
    private const long MaxStoreBytesLocal = 2L * 1024 * 1024 * 1024;
    private const long MaxStoreBytesHosted = 512L * 1024 * 1024;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var maxStoreBytes = EnvironmentDetector.IsAzureHosted() ? MaxStoreBytesHosted : MaxStoreBytesLocal;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                var purged = store.PurgeOlderThan(TimeSpan.FromDays(7))
                    + store.PurgeToSizeBudget(maxStoreBytes);
                if (purged > 0)
                {
                    logger.LogInformation("Purged {Count} expired job folder(s).", purged);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Job cleanup sweep failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
