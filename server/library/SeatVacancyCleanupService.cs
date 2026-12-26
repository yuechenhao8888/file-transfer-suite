using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ServerTransfer.Server;

public sealed class SeatVacancyCleanupService(SeatManager seats, TransferService transfers, ILogger<SeatVacancyCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await DeleteTransferAsync(0, stoppingToken);
        transfers.CleanupOrphanUploads(ignoreAge: true);
        await foreach (var generation in seats.SeatVacancies.ReadAllAsync(stoppingToken))
            await DeleteTransferAsync(generation, stoppingToken);
    }

    private async Task DeleteTransferAsync(long generation, CancellationToken cancellationToken)
    {
        try { await transfers.DeleteVacatedAsync(generation, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) { logger.LogError(exception, "Seat vacancy transfer cleanup failed with {ErrorCode}", "SEAT_VACANCY_CLEANUP_FAILED"); }
    }
}
