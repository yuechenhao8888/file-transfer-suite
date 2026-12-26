using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ServerTransfer.Server;

public sealed class CleanupService(TransferService transfers, SeatManager seats, StateStore store, ILogger<CleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await CleanupAsync(stoppingToken);
            var transfer = await store.GetTransferAsync(stoppingToken);
            var enrollmentExpiry = await store.GetNextPendingEnrollmentExpiryAsync(stoppingToken);
            var nextExpiry = transfer?.ExpiresAt;
            if (enrollmentExpiry is not null && (nextExpiry is null || enrollmentExpiry < nextExpiry)) nextExpiry = enrollmentExpiry;
            var untilExpiry = nextExpiry is null ? TimeSpan.FromMinutes(10) : nextExpiry.Value - DateTimeOffset.UtcNow;
            var delay = untilExpiry <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromMinutes(10) < untilExpiry ? TimeSpan.FromMinutes(10) : untilExpiry;
            await seats.WaitForCleanupAsync(delay, stoppingToken);
        }
    }

    private async Task CleanupAsync(CancellationToken cancellationToken)
    {
        try { _ = await seats.OnlineAsync(cancellationToken); await transfers.ExpireAsync(cancellationToken); transfers.CleanupOrphanUploads(); await store.CleanupEphemeralAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { logger.LogError(exception, "Cleanup failed with {ErrorCode}", "CLEANUP_FAILED"); }
    }
}
