namespace ServerTransfer.Authority;

public sealed class AuthorityCoordinator(
    AuthoritySettingsStore settingsStore,
    CngAuthority cng,
    SshAdminClient ssh)
{
    public AuthoritySettings Settings { get; private set; } = settingsStore.Load();
    public bool HasRootKey => cng.Exists(Settings.RootKeyName);
    public bool HasPendingRoot => cng.Exists(Settings.PendingRootKeyName);

    public void SaveConnection(string target, int port, string remotePath)
    {
        var normalizedTarget = target.Trim();
        var normalizedPath = remotePath.Trim();
        AuthoritySettingsStore.ValidateConnection(normalizedTarget, port, normalizedPath);
        Settings.SshTarget = normalizedTarget;
        Settings.SshPort = port;
        Settings.RemoteAdminPath = normalizedPath;
        settingsStore.Save(Settings);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (HasRootKey) throw new AuthorityException("授权根已经初始化。", "The root key is already initialized.");
        var staged = HasPendingRoot ? Settings.PendingRootKeyName! : cng.CreateStagedKey();
        Settings.PendingRootKeyName = staged;
        settingsStore.Save(Settings);
        await ssh.InitializeAsync(Settings, cng.ExportPublicKey(staged), cancellationToken);
        Settings.RootKeyName = staged;
        Settings.PendingRootKeyName = null;
        settingsStore.Save(Settings);
    }

    public async Task ResetAsync(CancellationToken cancellationToken)
    {
        var previous = Settings.RootKeyName;
        var staged = HasPendingRoot ? Settings.PendingRootKeyName! : cng.CreateStagedKey();
        Settings.PendingRootKeyName = staged;
        settingsStore.Save(Settings);
        await ssh.ResetAsync(Settings, cng.ExportPublicKey(staged), cancellationToken);
        Settings.RootKeyName = staged;
        Settings.PendingRootKeyName = null;
        settingsStore.Save(Settings);
        cng.Delete(previous);
    }

    public Task<IReadOnlyList<PendingEnrollment>> ListEnrollmentsAsync(CancellationToken cancellationToken) => ssh.ListEnrollmentsAsync(Settings, cancellationToken);
    public Task<IReadOnlyList<AuthorizedDevice>> ListDevicesAsync(CancellationToken cancellationToken) => ssh.ListDevicesAsync(Settings, cancellationToken);
    public Task<ClientConnectionInfo> GetClientConnectionInfoAsync(CancellationToken cancellationToken) => ssh.GetClientConnectionInfoAsync(Settings, cancellationToken);
    public Task OpenEnrollmentAsync(CancellationToken cancellationToken) => ssh.OpenEnrollmentAsync(Settings, cancellationToken);
    public Task CloseEnrollmentAsync(CancellationToken cancellationToken) => ssh.CloseEnrollmentAsync(Settings, cancellationToken);

    public async Task ApproveAsync(PendingEnrollment enrollment, CancellationToken cancellationToken)
    {
        if (!HasRootKey) throw new AuthorityException("请先初始化授权根。", "Initialize the root key first.");
        var certificate = cng.SignDevice(Settings.RootKeyName!, enrollment);
        await ssh.ApproveAsync(Settings, enrollment.EnrollmentId, certificate, cancellationToken);
    }

    public Task RenameAsync(AuthorizedDevice device, string name, CancellationToken cancellationToken)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 100 || name.Any(char.IsControl)) throw new AuthorityException("设备名称无效。", "Invalid device name.");
        return ssh.RenameAsync(Settings, device.DeviceId, name, cancellationToken);
    }

    public Task RevokeAsync(AuthorizedDevice device, CancellationToken cancellationToken) => ssh.RevokeAsync(Settings, device.DeviceId, cancellationToken);

    public Task DeleteAsync(AuthorizedDevice device, CancellationToken cancellationToken)
    {
        if (device.Status != "revoked") throw new AuthorityException("请先撤销设备，再执行永久删除。", "Revoke access before permanently deleting the device.");
        return ssh.DeleteAsync(Settings, device.DeviceId, cancellationToken);
    }
}
