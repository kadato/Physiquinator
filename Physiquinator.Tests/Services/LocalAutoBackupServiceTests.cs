using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.Tests.TestDoubles;
using Xunit;

namespace Physiquinator.Tests.Services;

public sealed class LocalAutoBackupServiceTests : IAsyncLifetime
{
    private AppDatabase _db = null!;
    private InMemoryPreferences _prefs = null!;
    private WorkoutPlanRepository _planRepo = null!;
    private WorkoutPlanService _planService = null!;
    private WorkoutHistoryService _historyService = null!;
    private BackupRestoreService _backupRestore = null!;
    private InMemoryBackupDestination _destination = null!;
    private LocalAutoBackupService _sut = null!;

    static LocalAutoBackupServiceTests() => SQLitePCL.Batteries_V2.Init();

    public async Task InitializeAsync()
    {
        _db = new AppDatabase(":memory:");
        await _db.EnsureInitializedAsync();
        _prefs = new InMemoryPreferences();
        var historyRepo = new WorkoutHistoryRepository(_db, TimeProvider.System);
        _planRepo = new WorkoutPlanRepository(_db);
        _planService = new WorkoutPlanService(_planRepo);
        _historyService = new WorkoutHistoryService(historyRepo);

        var dbPathProvider = new LambdaDatabasePathProvider(_ => ":memory:");
        var profileService = new UserProfileService(_db, new WorkoutSessionService(TimeProvider.System), _prefs, dbPathProvider, TimeProvider.System);
        var scheduleService = new WorkoutScheduleService(_prefs, profileService, _db);

        _backupRestore = new BackupRestoreService(
            _prefs,
            profileService,
            _planService,
            _historyService,
            scheduleService,
            _db,
            _planRepo);

        _destination = new InMemoryBackupDestination();
        _sut = new LocalAutoBackupService(_destination, _backupRestore, _prefs, TimeProvider.System);
    }

    public async Task DisposeAsync() => await _db.Database.CloseAsync();

    [Fact]
    public async Task BackupIfEnabledAsync_SkipsDuplicateWrites_WhenContentUnchanged()
    {
        await _planService.SavePlanAsync(new WorkoutPlan { Id = Guid.NewGuid(), Name = "Push", Exercises = [] });

        var first = await _sut.BackupIfEnabledAsync();
        var second = await _sut.BackupIfEnabledAsync();

        Assert.True(first);
        Assert.False(second);
        Assert.Equal(1, _destination.WriteCount);
        Assert.NotNull(_sut.LastBackupUtc);
    }

    [Fact]
    public async Task SyncFromDestinationIfNewerAsync_MergesExternalChanges_AndSkipsSecondPass()
    {
        var remotePlan = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Synced From PC", Exercises = [] };
        await _planService.SavePlanAsync(remotePlan);
        var json = await _backupRestore.ExportAllDataAsync();
        await _db.ClearAllUserDataAsync();
        _planService.InvalidatePlanCache();

        _destination.Seed(LocalAutoBackupService.BackupFileName, json);

        var firstSync = await _sut.SyncFromDestinationIfNewerAsync();
        var secondSync = await _sut.SyncFromDestinationIfNewerAsync();

        Assert.NotNull(firstSync);
        Assert.Equal(1, firstSync.PlansImported);
        Assert.Null(secondSync);

        var plans = await _planService.GetAllPlansAsync();
        Assert.Single(plans);
        Assert.Equal("Synced From PC", plans[0].Name);
    }

    [Fact]
    public async Task BackupIfEnabledAsync_DoesNothing_WhenDisabled()
    {
        _sut.SetEnabled(false);

        var result = await _sut.BackupIfEnabledAsync();

        Assert.False(result);
        Assert.Equal(0, _destination.WriteCount);
    }

    private sealed class InMemoryBackupDestination : IBackupSyncDestination
    {
        private readonly Dictionary<string, BackupSnapshot> _files = [];

        public int WriteCount { get; private set; }

        public bool IsSupported => true;

        public string DisplayLocation => $"Documents/Physiquinator/{LocalAutoBackupService.BackupFileName}";

        public void Seed(string fileName, string json) =>
            _files[fileName] = new BackupSnapshot(json, DateTimeOffset.UtcNow);

        public Task<bool> WriteAsync(string fileName, string json, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            _files[fileName] = new BackupSnapshot(json, DateTimeOffset.UtcNow);
            return Task.FromResult(true);
        }

        public Task<BackupSnapshot?> ReadAsync(string fileName, CancellationToken cancellationToken = default) =>
            Task.FromResult(_files.GetValueOrDefault(fileName));
    }
}

file sealed class LambdaDatabasePathProvider(Func<Guid, string> getPath) : IDatabasePathProvider
{
    public string GetDatabasePath(Guid profileId) => getPath(profileId);
}
