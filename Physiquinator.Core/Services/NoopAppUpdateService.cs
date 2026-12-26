namespace Physiquinator.Core.Services;

/// <summary>Update service for hosts without in-app updates: it never reports an update.</summary>
public sealed class NoopAppUpdateService(Version? currentVersion = null, bool throwOnInstall = false) : IAppUpdateService
{
    public Version CurrentVersion { get; } = currentVersion ?? new Version(1, 0, 0);

    public bool IsSupported => false;

    public Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new UpdateCheckResult(null, false, null));

    public Task DownloadAndInstallAsync(UpdateCheckResult update, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        if (throwOnInstall)
            throw new NotSupportedException("In-app updates are not supported on this platform.");
        return Task.CompletedTask;
    }
}
