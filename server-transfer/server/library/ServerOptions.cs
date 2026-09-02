namespace ServerTransfer.Server;

public sealed class ServerOptions
{
    public const long MaxTransferBytes = 20L * 1024 * 1024 * 1024;
    public const long MaxStoredBytes = 25L * 1024 * 1024 * 1024;
    public const long RequiredFreeBytes = 20L * 1024 * 1024 * 1024;
    public const int MaxChunkBytes = 8 * 1024 * 1024 + 16;
    public const int MaxManifestBytes = 16 * 1024 * 1024;
    public const int MaxCommitBytes = 4096;

    public string StateDatabase { get; set; } = Path.Combine(AppContext.BaseDirectory, "state", "state.db");
    public string DataDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "data");
    public int MaxPendingEnrollments { get; set; } = 10;
    public TimeSpan EnrollmentLifetime { get; set; } = TimeSpan.FromMinutes(10);
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(1);
    public TimeSpan SessionIdleTimeout { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan TransferLifetime { get; set; } = TimeSpan.FromHours(24);
}
