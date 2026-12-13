using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.Core.Services.Sync;
using Physiquinator.Tests.TestDoubles;
using Xunit;

namespace Physiquinator.Tests.Services;

public sealed class CloudSyncServiceTests : IAsyncLifetime
{
    private readonly ManualTimeProvider _clock = new();
    private InMemoryGoogleDrive _drive = null!;
    private DeviceNode _deviceA = null!;
    private DeviceNode _deviceB = null!;

    static CloudSyncServiceTests() => SQLitePCL.Batteries_V2.Init();

    public async Task InitializeAsync()
    {
        _clock.SetUtcNow(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        _drive = new InMemoryGoogleDrive();
        _deviceA = await DeviceNode.CreateAsync(_clock, _drive);
        _deviceB = await DeviceNode.CreateAsync(_clock, _drive);
    }

    public async Task DisposeAsync()
    {
        await _deviceA.DisposeAsync();
        await _deviceB.DisposeAsync();
    }

    [Fact]
    public async Task TwoDevices_ConcurrentOfflinePlans_MergeWithoutDataLoss()
    {
        var planA = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Phone Push", Exercises = [] };
        var planB = new WorkoutPlan { Id = Guid.NewGuid(), Name = "PC Pull", Exercises = [] };

        await _deviceA.PlanService.SavePlanAsync(planA);
        await _deviceB.PlanService.SavePlanAsync(planB);

        // Device A connects and pushes Plan A.
        var resA1 = await _deviceA.CloudSync.ConnectAsync();
        Assert.True(resA1.Succeeded);
        Assert.True(resA1.PushedChanges);

        // Device B connects -> pulls Plan A, merges with Plan B, pushes combined state.
        var resB1 = await _deviceB.CloudSync.ConnectAsync();
        Assert.True(resB1.Succeeded);
        Assert.True(resB1.PulledChanges);
        Assert.True(resB1.PushedChanges);

        // Device A syncs -> pulls Plan B.
        var resA2 = await _deviceA.CloudSync.SyncNowAsync();
        Assert.True(resA2.Succeeded);
        Assert.True(resA2.PulledChanges);

        var plansA = await _deviceA.PlanService.GetAllPlansAsync();
        var plansB = await _deviceB.PlanService.GetAllPlansAsync();
        Assert.Equal(2, plansA.Count);
        Assert.Equal(2, plansB.Count);
        Assert.Contains(plansA, p => p.Name == "Phone Push");
        Assert.Contains(plansA, p => p.Name == "PC Pull");
        Assert.Contains(plansB, p => p.Name == "Phone Push");
        Assert.Contains(plansB, p => p.Name == "PC Pull");
    }

    [Fact]
    public async Task MergeAllData_NewerTimestampWins_AndOlderRemoteDoesNotOverwrite()
    {
        var sharedId = Guid.NewGuid();
        var plan = new WorkoutPlan { Id = sharedId, Name = "Initial", Exercises = [] };
        await _deviceA.PlanService.SavePlanAsync(plan);
        await _deviceA.CloudSync.ConnectAsync();
        await _deviceB.CloudSync.ConnectAsync();

        // Device A edits at t+1 min
        _clock.Advance(TimeSpan.FromMinutes(1));
        var aCopy = (await _deviceA.PlanService.GetPlanAsync(sharedId))!;
        aCopy.Name = "Older Edit";
        await _deviceA.PlanService.SavePlanAsync(aCopy);
        await _deviceA.CloudSync.SyncNowAsync();

        // Device B edits offline at t+5 min (newer!)
        _clock.Advance(TimeSpan.FromMinutes(4));
        var bCopy = (await _deviceB.PlanService.GetPlanAsync(sharedId))!;
        bCopy.Name = "Newer Edit";
        await _deviceB.PlanService.SavePlanAsync(bCopy);

        // Device B syncs: remote has "Older Edit" from t+1, local has "Newer Edit" from t+5.
        await _deviceB.CloudSync.SyncNowAsync();

        var bAfter = await _deviceB.PlanService.GetPlanAsync(sharedId);
        Assert.Equal("Newer Edit", bAfter?.Name);

        // Device A syncs and receives "Newer Edit".
        await _deviceA.CloudSync.SyncNowAsync();
        var aAfter = await _deviceA.PlanService.GetPlanAsync(sharedId);
        Assert.Equal("Newer Edit", aAfter?.Name);
    }

    [Fact]
    public async Task Tombstones_DeletePlanOnDeviceA_DeletesOnDeviceB_WithoutResurrection()
    {
        var plan = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Leg Day", Exercises = [] };
        await _deviceA.PlanService.SavePlanAsync(plan);
        await _deviceA.CloudSync.ConnectAsync();
        await _deviceB.CloudSync.ConnectAsync();

        Assert.Single(await _deviceB.PlanService.GetAllPlansAsync());

        // Device A deletes the plan later.
        _clock.Advance(TimeSpan.FromMinutes(2));
        await _deviceA.PlanService.DeletePlanAsync(plan.Id);
        await _deviceA.CloudSync.SyncNowAsync();

        // Device B syncs -> plan is removed, not resurrected.
        await _deviceB.CloudSync.SyncNowAsync();
        Assert.Empty(await _deviceB.PlanService.GetAllPlansAsync());

        // Another round-trip keeps it deleted on both devices.
        await _deviceA.CloudSync.SyncNowAsync();
        Assert.Empty(await _deviceA.PlanService.GetAllPlansAsync());
    }

    [Fact]
    public async Task ExportSyncSnapshot_ExcludesSecretsAndDeviceLocalPreferences()
    {
        _deviceA.Prefs.Set(PreferenceKeys.AiApiKey, "sk-super-secret-key");
        _deviceA.Prefs.Set(PreferenceKeys.WorkoutWakeLockMode, "always");
        _deviceA.Prefs.Set(PreferenceKeys.RestAlertsEnabled, false);
        _deviceA.Prefs.Set($"{PreferenceKeys.WeightUnitPreference}_{UserProfileService.DemoProfileId}", "lb");

        var syncJson = await _deviceA.BackupRestore.ExportSyncSnapshotAsync();

        Assert.DoesNotContain("sk-super-secret-key", syncJson);
        Assert.DoesNotContain(PreferenceKeys.WorkoutWakeLockMode, syncJson);
        Assert.DoesNotContain(PreferenceKeys.RestAlertsEnabled, syncJson);
        Assert.Contains(PreferenceKeys.WeightUnitPreference, syncJson);
    }

    [Fact]
    public async Task ExpiredToken_RefreshesAutomaticallyDuringSync()
    {
        await _deviceA.CloudSync.ConnectAsync();
        Assert.Equal(0, _deviceA.Auth.RefreshCount);

        // Advance past token expiry (1 hour).
        _clock.Advance(TimeSpan.FromHours(2));
        var plan = new WorkoutPlan { Id = Guid.NewGuid(), Name = "After Expiry", Exercises = [] };
        await _deviceA.PlanService.SavePlanAsync(plan);

        var result = await _deviceA.CloudSync.SyncNowAsync();
        Assert.True(result.Succeeded);
        Assert.Equal(1, _deviceA.Auth.RefreshCount);
    }

    [Fact]
    public async Task Disconnect_ClearsSyncState_AndPreservesLocalData()
    {
        var plan = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Keep Me", Exercises = [] };
        await _deviceA.PlanService.SavePlanAsync(plan);
        await _deviceA.CloudSync.ConnectAsync();

        Assert.True(_deviceA.CloudSync.IsConnected);
        Assert.Equal("athlete@example.com", _deviceA.CloudSync.AccountEmail);

        await _deviceA.CloudSync.DisconnectAsync();

        Assert.False(_deviceA.CloudSync.IsConnected);
        Assert.Equal(CloudSyncState.Disconnected, _deviceA.CloudSync.State);
        Assert.Single(await _deviceA.PlanService.GetAllPlansAsync());
    }

    private sealed class DeviceNode : IAsyncDisposable
    {
        public required string DbPath { get; init; }
        public required AppDatabase Db { get; init; }
        public required InMemoryPreferences Prefs { get; init; }
        public required SyncChangeNotifier ChangeNotifier { get; init; }
        public required WorkoutPlanService PlanService { get; init; }
        public required BackupRestoreService BackupRestore { get; init; }
        public required FakeGoogleAuthProvider Auth { get; init; }
        public required CloudSyncService CloudSync { get; init; }

        public static async Task<DeviceNode> CreateAsync(TimeProvider clock, InMemoryGoogleDrive drive)
        {
            // Use a unique temp file per device because sqlite-net pools connections by path
            // (so two ":memory:" connections would share the same database).
            var dbPath = Path.Combine(Path.GetTempPath(), $"physiquinator-sync-test-{Guid.NewGuid():N}.db3");
            var db = new AppDatabase(dbPath);
            await db.EnsureInitializedAsync();
            var prefs = new InMemoryPreferences();
            var notifier = new SyncChangeNotifier();

            var historyRepo = new WorkoutHistoryRepository(db, clock, notifier);
            var planRepo = new WorkoutPlanRepository(db, clock, notifier);
            var planService = new WorkoutPlanService(planRepo);
            var historyService = new WorkoutHistoryService(historyRepo);

            var dbPathProvider = new LambdaDbPathProvider(_ => dbPath);
            var profileService = new UserProfileService(db, new WorkoutSessionService(clock), prefs, dbPathProvider, clock);
            var scheduleService = new WorkoutScheduleService(prefs, profileService, db, clock, notifier);

            var backupRestore = new BackupRestoreService(
                prefs,
                profileService,
                planService,
                historyService,
                scheduleService,
                db,
                planRepo);

            var auth = new FakeGoogleAuthProvider(clock);
            var tokenStore = new PreferenceTokenStore(prefs);
            var cloudSync = new CloudSyncService(auth, drive, tokenStore, backupRestore, prefs, clock, notifier)
            {
                // Disable background debounce in deterministic unit tests; call SyncNowAsync explicitly.
                DebounceDelay = TimeSpan.FromHours(1)
            };
            cloudSync.SetClientId("test-client-id.apps.googleusercontent.com");

            return new DeviceNode
            {
                DbPath = dbPath,
                Db = db,
                Prefs = prefs,
                ChangeNotifier = notifier,
                PlanService = planService,
                BackupRestore = backupRestore,
                Auth = auth,
                CloudSync = cloudSync
            };
        }

        public async ValueTask DisposeAsync()
        {
            CloudSync.Dispose();
            await Db.Database.CloseAsync();
            TryDelete(DbPath);
            TryDelete(DbPath + "-wal");
            TryDelete(DbPath + "-shm");
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private sealed class FakeGoogleAuthProvider(TimeProvider clock) : IGoogleAuthProvider
    {
        public int RefreshCount { get; private set; }
        public bool IsSupported => true;
        public string DefaultClientId => string.Empty;

        public Task<GoogleAuthToken?> SignInAsync(string clientId, CancellationToken cancellationToken = default) =>
            Task.FromResult<GoogleAuthToken?>(new GoogleAuthToken(
                "access-token-1",
                "refresh-token-1",
                clock.GetUtcNow().AddHours(1),
                "athlete@example.com"));

        public Task<GoogleAuthToken?> RefreshTokenAsync(string clientId, string refreshToken, CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            return Task.FromResult<GoogleAuthToken?>(new GoogleAuthToken(
                $"access-token-refreshed-{RefreshCount}",
                refreshToken,
                clock.GetUtcNow().AddHours(1)));
        }

        public Task SignOutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class InMemoryGoogleDrive : IGoogleDriveClient
    {
        private readonly Dictionary<string, (string Id, string Content)> _files = [];

        public Task<GoogleDriveFileResult?> DownloadFileAsync(string accessToken, string fileName, CancellationToken cancellationToken = default)
        {
            if (_files.TryGetValue(fileName, out var entry))
                return Task.FromResult<GoogleDriveFileResult?>(new GoogleDriveFileResult(entry.Id, entry.Content));

            return Task.FromResult<GoogleDriveFileResult?>(null);
        }

        public Task<string> UploadFileAsync(string accessToken, string? existingFileId, string fileName, string jsonContent, CancellationToken cancellationToken = default)
        {
            var id = existingFileId ?? Guid.NewGuid().ToString("N");
            _files[fileName] = (id, jsonContent);
            return Task.FromResult(id);
        }

        public Task<string?> FetchAccountEmailAsync(string accessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("athlete@example.com");
    }

    private sealed class LambdaDbPathProvider(Func<Guid, string> getPath) : IDatabasePathProvider
    {
        public string GetDatabasePath(Guid profileId) => getPath(profileId);
    }
}
