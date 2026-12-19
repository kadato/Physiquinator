using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.Core.Services.Sync;
using Physiquinator.Tests.TestDoubles;
using System.Security.Cryptography;
using System.Text;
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
    public async Task FineGrainedMerge_DifferentExercisesInSamePlan_BothEditsPreserved()
    {
        var planId = Guid.NewGuid();
        var ex1Id = Guid.NewGuid();
        var ex2Id = Guid.NewGuid();
        var plan = new WorkoutPlan
        {
            Id = planId,
            Name = "Upper",
            Exercises =
            [
                new ExercisePlan { Id = ex1Id, Name = "Bench Press", SetCount = 3, Order = 0 },
                new ExercisePlan { Id = ex2Id, Name = "Barbell Row", SetCount = 3, Order = 1 }
            ]
        };

        await _deviceA.PlanService.SavePlanAsync(plan);
        await _deviceA.CloudSync.ConnectAsync();
        await _deviceB.CloudSync.ConnectAsync();

        // Device A edits Exercise 1 at t+1 min.
        _clock.Advance(TimeSpan.FromMinutes(1));
        var planA = (await _deviceA.PlanService.GetPlanAsync(planId))!;
        planA.Exercises.First(e => e.Id == ex1Id).SetCount = 5;
        await _deviceA.PlanService.SavePlanAsync(planA);
        await _deviceA.CloudSync.SyncNowAsync();

        // Device B edits Exercise 2 offline at t+2 min.
        _clock.Advance(TimeSpan.FromMinutes(1));
        var planB = (await _deviceB.PlanService.GetPlanAsync(planId))!;
        planB.Exercises.First(e => e.Id == ex2Id).SetCount = 4;
        await _deviceB.PlanService.SavePlanAsync(planB);
        await _deviceB.CloudSync.SyncNowAsync();

        // Sync back to Device A.
        await _deviceA.CloudSync.SyncNowAsync();

        var finalA = (await _deviceA.PlanService.GetPlanAsync(planId))!;
        var finalB = (await _deviceB.PlanService.GetPlanAsync(planId))!;
        Assert.Equal(5, finalA.Exercises.First(e => e.Id == ex1Id).SetCount);
        Assert.Equal(4, finalA.Exercises.First(e => e.Id == ex2Id).SetCount);
        Assert.Equal(5, finalB.Exercises.First(e => e.Id == ex1Id).SetCount);
        Assert.Equal(4, finalB.Exercises.First(e => e.Id == ex2Id).SetCount);
    }

    [Fact]
    public async Task FineGrainedMerge_ConcurrentSetsInSameSession_BothSetsPreserved()
    {
        var planId = Guid.NewGuid();
        var sessionId = await _deviceA.HistoryRepo.BeginSessionAsync(planId, "Push");
        await _deviceA.HistoryRepo.LogSetAsync(sessionId, 0, "Bench", 0, reps: 8, weightKg: 80);
        await _deviceA.CloudSync.ConnectAsync();
        await _deviceB.CloudSync.ConnectAsync();

        // Device A logs set index 1.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _deviceA.HistoryRepo.LogSetAsync(sessionId, 0, "Bench", 1, reps: 8, weightKg: 85);
        await _deviceA.CloudSync.SyncNowAsync();

        // Device B logs set index 2 offline.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _deviceB.HistoryRepo.LogSetAsync(sessionId, 0, "Bench", 2, reps: 6, weightKg: 90);
        await _deviceB.CloudSync.SyncNowAsync();
        await _deviceA.CloudSync.SyncNowAsync();

        var setsA = await _deviceA.Db.Database.Table<WorkoutSetLogEntity>().Where(s => s.SessionId == sessionId).ToListAsync();
        var setsB = await _deviceB.Db.Database.Table<WorkoutSetLogEntity>().Where(s => s.SessionId == sessionId).ToListAsync();
        Assert.Equal(3, setsA.Count);
        Assert.Equal(3, setsB.Count);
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
    public async Task TombstonePruning_RemovesExpiredTombstonesDuringExport()
    {
        var plan = new WorkoutPlan { Id = Guid.NewGuid(), Name = "Old Plan", Exercises = [] };
        await _deviceA.PlanService.SavePlanAsync(plan);
        await _deviceA.PlanService.DeletePlanAsync(plan.Id);

        var before = await _deviceA.Db.Database.Table<SyncTombstoneEntity>().ToListAsync();
        Assert.Single(before);

        // Advance past 90-day tombstone retention.
        _clock.Advance(TimeSpan.FromDays(91));
        var json = await _deviceA.BackupRestore.ExportSyncSnapshotAsync();

        var after = await _deviceA.Db.Database.Table<SyncTombstoneEntity>().ToListAsync();
        Assert.Empty(after);
        Assert.DoesNotContain(plan.Id.ToString(), json);
    }

    [Fact]
    public async Task PreferencesLww_NewerLocalPreferenceIsNotOverwrittenByOlderRemoteSync()
    {
        var unitKey = $"{PreferenceKeys.WeightUnitPreference}_{UserProfileService.DemoProfileId}";
        _deviceA.Prefs.Set(unitKey, "kg");
        await _deviceA.CloudSync.ConnectAsync();
        await _deviceB.CloudSync.ConnectAsync();

        // Device B logs a plan at t+1 min while still on "kg".
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _deviceB.PlanService.SavePlanAsync(new WorkoutPlan { Id = Guid.NewGuid(), Name = "B Plan", Exercises = [] });
        await _deviceB.CloudSync.SyncNowAsync();

        // Device A changes the weight unit to "lb" offline at t+5 min. The change
        // is newer than Device B's "kg" change.
        _clock.Advance(TimeSpan.FromMinutes(4));
        _deviceA.Prefs.Set(unitKey, "lb");

        // Device A syncs. It pulls B Plan and keeps its newer "lb" preference.
        await _deviceA.CloudSync.SyncNowAsync();
        Assert.Equal("lb", _deviceA.Prefs.Get(unitKey, string.Empty));

        // Device B syncs and receives "lb".
        await _deviceB.CloudSync.SyncNowAsync();
        Assert.Equal("lb", _deviceB.Prefs.Get(unitKey, string.Empty));
    }

    [Fact]
    public async Task MetadataMd5Check_SkipsDownloadWhenRemoteUnchanged()
    {
        await _deviceA.PlanService.SavePlanAsync(new WorkoutPlan { Id = Guid.NewGuid(), Name = "Push", Exercises = [] });
        await _deviceA.CloudSync.ConnectAsync();

        var downloadsBefore = _drive.DownloadCount;
        var uploadsBefore = _drive.UploadCount;

        var res = await _deviceA.CloudSync.SyncNowAsync();

        Assert.True(res.Succeeded);
        Assert.False(res.PulledChanges);
        Assert.False(res.PushedChanges);
        Assert.Equal(downloadsBefore, _drive.DownloadCount);
        Assert.Equal(uploadsBefore, _drive.UploadCount);
    }

    [Fact]
    public async Task ETagConflict_RetriesPullMergeAndPushWithoutLosingData()
    {
        await _deviceA.PlanService.SavePlanAsync(new WorkoutPlan { Id = Guid.NewGuid(), Name = "Base", Exercises = [] });
        await _deviceA.CloudSync.ConnectAsync();
        await _deviceB.CloudSync.ConnectAsync();

        // Device A adds a plan locally.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _deviceA.PlanService.SavePlanAsync(new WorkoutPlan { Id = Guid.NewGuid(), Name = "Plan A", Exercises = [] });

        // Simulate a concurrent write from Device B right before Device A's first upload attempt.
        _drive.FailNextUploadWithConflictOnce = true;

        var res = await _deviceA.CloudSync.SyncNowAsync();
        Assert.True(res.Succeeded);
        Assert.True(res.PushedChanges);

        var plansA = await _deviceA.PlanService.GetAllPlansAsync();
        Assert.Equal(2, plansA.Count);
    }

    [Fact]
    public async Task DuplicateRemoteFiles_AreMergedAndCleanedUp()
    {
        var planA = new WorkoutPlan { Id = Guid.NewGuid(), Name = "From File 1", Exercises = [] };
        var planB = new WorkoutPlan { Id = Guid.NewGuid(), Name = "From File 2", Exercises = [] };

        await _deviceA.PlanService.SavePlanAsync(planA);
        var jsonA = await _deviceA.BackupRestore.ExportSyncSnapshotAsync();
        await _deviceB.PlanService.SavePlanAsync(planB);
        var jsonB = await _deviceB.BackupRestore.ExportSyncSnapshotAsync();

        var fileName = CloudSyncService.GetSyncFileName(UserProfileService.DemoProfileId);
        _drive.SeedDuplicate(fileName, jsonA);
        _drive.SeedDuplicate(fileName, jsonB);

        var res = await _deviceA.CloudSync.ConnectAsync();
        Assert.True(res.Succeeded);
        Assert.True(res.PulledChanges);
        Assert.True(res.PushedChanges);
        Assert.Single(_drive.GetFiles(fileName));

        var plansA = await _deviceA.PlanService.GetAllPlansAsync();
        Assert.Equal(2, plansA.Count);
        Assert.Contains(plansA, p => p.Name == "From File 1");
        Assert.Contains(plansA, p => p.Name == "From File 2");
    }

    [Fact]
    public async Task ConnectivityRestored_AutomaticallyRetriesPendingOfflineSync()
    {
        await _deviceA.CloudSync.ConnectAsync();
        _deviceA.Connectivity.SetOnline(false);

        await _deviceA.PlanService.SavePlanAsync(new WorkoutPlan { Id = Guid.NewGuid(), Name = "Offline Plan", Exercises = [] });
        var offlineResult = await _deviceA.CloudSync.SyncNowAsync();
        Assert.False(offlineResult.Succeeded);
        Assert.True(_deviceA.CloudSync.HasPendingSync);

        // Come back online. The connectivity monitor triggers automatic sync.
        var syncedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _deviceA.CloudSync.Changed += () =>
        {
            if (_deviceA.CloudSync.State == CloudSyncState.Idle && !_deviceA.CloudSync.HasPendingSync)
                syncedTcs.TrySetResult();
        };

        _deviceA.Connectivity.SetOnline(true);
        await syncedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(_deviceA.CloudSync.HasPendingSync);
        await _deviceB.CloudSync.ConnectAsync();
        var plansB = await _deviceB.PlanService.GetAllPlansAsync();
        Assert.Contains(plansB, p => p.Name == "Offline Plan");
    }

    [Fact]
    public async Task RemoteDataMergedEvent_FiresWhenRemoteChangesArePulled()
    {
        var remoteMergedCount = 0;
        _deviceB.ChangeNotifier.RemoteDataMerged += () => remoteMergedCount++;

        await _deviceA.PlanService.SavePlanAsync(new WorkoutPlan { Id = Guid.NewGuid(), Name = "Remote Plan", Exercises = [] });
        await _deviceA.CloudSync.ConnectAsync();
        await _deviceB.CloudSync.ConnectAsync();

        Assert.Equal(1, remoteMergedCount);
    }

    [Fact]
    public async Task ExportSyncSnapshot_ExcludesSecretsAndDeviceLocalPreferences_AndIsMinified()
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
        Assert.DoesNotContain("\n", syncJson);
    }

    [Fact]
    public void GzipPayload_RoundTripsAndReadsLegacyUncompressedJson()
    {
        const string sample = "{\"FormatVersion\":1,\"Plans\":[]}";
        var compressed = GoogleDriveAppFolderClient.CompressUtf8(sample);
        Assert.Equal(sample, GoogleDriveAppFolderClient.DecodePayload(compressed));
        Assert.Equal(sample, GoogleDriveAppFolderClient.DecodePayload(Encoding.UTF8.GetBytes(sample)));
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
        Assert.Null(_deviceA.CloudSync.LastSyncSummary);
        Assert.Single(await _deviceA.PlanService.GetAllPlansAsync());
    }

    [Fact]
    public async Task OfflineSync_SetsOfflineStateAndPendingFlag()
    {
        await _deviceA.CloudSync.ConnectAsync();
        _deviceA.Connectivity.SetOnline(false);

        var result = await _deviceA.CloudSync.SyncNowAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(CloudSyncState.Offline, _deviceA.CloudSync.State);
        Assert.True(_deviceA.CloudSync.HasPendingSync);
    }

    [Fact]
    public async Task ExpiredSessionWithoutRefresh_SetsNeedsReconnectState_AndCancelPreservesIt()
    {
        await _deviceA.CloudSync.ConnectAsync();
        _deviceA.Auth.FailRefresh = true;
        _clock.Advance(TimeSpan.FromHours(2));

        var result = await _deviceA.CloudSync.SyncNowAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(CloudSyncState.NeedsReconnect, _deviceA.CloudSync.State);

        _deviceA.Auth.CancelSignIn = true;
        var cancelResult = await _deviceA.CloudSync.ConnectAsync();

        Assert.False(cancelResult.Succeeded);
        Assert.Equal(CloudSyncState.NeedsReconnect, _deviceA.CloudSync.State);
    }

    [Fact]
    public async Task SyncNow_SetsLastSyncSummaryForPushPullAndUpToDate()
    {
        await _deviceA.PlanService.SavePlanAsync(new WorkoutPlan { Id = Guid.NewGuid(), Name = "Initial", Exercises = [] });
        await _deviceA.CloudSync.ConnectAsync();
        Assert.Equal("Uploaded your changes", _deviceA.CloudSync.LastSyncSummary);

        var secondSync = await _deviceA.CloudSync.SyncNowAsync();
        Assert.True(secondSync.Succeeded);
        Assert.Equal("Up to date", _deviceA.CloudSync.LastSyncSummary);

        await _deviceB.CloudSync.ConnectAsync();
        Assert.Equal("Downloaded latest updates", _deviceB.CloudSync.LastSyncSummary);
    }

    private sealed class DeviceNode : IAsyncDisposable
    {
        public required string DbPath { get; init; }
        public required AppDatabase Db { get; init; }
        public required InMemoryPreferences Prefs { get; init; }
        public required SyncChangeNotifier ChangeNotifier { get; init; }
        public required WorkoutPlanService PlanService { get; init; }
        public required WorkoutHistoryRepository HistoryRepo { get; init; }
        public required BackupRestoreService BackupRestore { get; init; }
        public required FakeGoogleAuthProvider Auth { get; init; }
        public required FakeConnectivityMonitor Connectivity { get; init; }
        public required CloudSyncService CloudSync { get; init; }

        public static async Task<DeviceNode> CreateAsync(TimeProvider clock, InMemoryGoogleDrive drive)
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"physiquinator-sync-test-{Guid.NewGuid():N}.db3");
            var db = new AppDatabase(dbPath);
            await db.EnsureInitializedAsync();
            var prefs = new InMemoryPreferences();
            var notifier = new SyncChangeNotifier();

            var historyRepo = new WorkoutHistoryRepository(db, clock, notifier);
            var planRepo = new WorkoutPlanRepository(db, clock, notifier);
            var planService = new WorkoutPlanService(planRepo);
            var historyService = new WorkoutHistoryService(historyRepo);

            var sessionService = new WorkoutSessionService(clock);
            var dbPathProvider = new LambdaDbPathProvider(_ => dbPath);
            var profileService = new UserProfileService(db, sessionService, prefs, dbPathProvider, clock);
            var scheduleService = new WorkoutScheduleService(prefs, profileService, db, clock, notifier);

            var backupRestore = new BackupRestoreService(
                prefs,
                profileService,
                planService,
                historyService,
                scheduleService,
                db,
                planRepo,
                statsService: null,
                timeProvider: clock);

            var auth = new FakeGoogleAuthProvider(clock);
            var tokenStore = new PreferenceTokenStore(prefs);
            var connectivity = new FakeConnectivityMonitor();
            var cloudSync = new CloudSyncService(
                auth,
                drive,
                tokenStore,
                backupRestore,
                prefs,
                clock,
                notifier,
                profileService,
                sessionService,
                connectivity)
            {
                DebounceDelay = TimeSpan.FromHours(1),
                ActiveWorkoutDebounceDelay = TimeSpan.FromHours(1)
            };
            cloudSync.SetClientId("test-client-id.apps.googleusercontent.com");

            return new DeviceNode
            {
                DbPath = dbPath,
                Db = db,
                Prefs = prefs,
                ChangeNotifier = notifier,
                PlanService = planService,
                HistoryRepo = historyRepo,
                BackupRestore = backupRestore,
                Auth = auth,
                Connectivity = connectivity,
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

    private sealed class FakeConnectivityMonitor : ISyncConnectivityMonitor
    {
        private bool _isOnline = true;
        public bool IsOnline => _isOnline;
        public event Action? ConnectivityRestored;

        public void SetOnline(bool online)
        {
            var restored = !_isOnline && online;
            _isOnline = online;
            if (restored)
                ConnectivityRestored?.Invoke();
        }

        public void Dispose() { }
    }

    private sealed class FakeGoogleAuthProvider(TimeProvider clock) : IGoogleAuthProvider
    {
        public int RefreshCount { get; private set; }
        public bool FailRefresh { get; set; }
        public bool CancelSignIn { get; set; }
        public bool IsSupported => true;
        public string DefaultClientId => string.Empty;

        public Task<GoogleAuthToken?> SignInAsync(string clientId, CancellationToken cancellationToken = default) =>
            CancelSignIn
                ? Task.FromResult<GoogleAuthToken?>(null)
                : Task.FromResult<GoogleAuthToken?>(new GoogleAuthToken(
                    "access-token-1",
                    "refresh-token-1",
                    clock.GetUtcNow().AddHours(1),
                    "athlete@example.com"));

        public Task<GoogleAuthToken?> RefreshTokenAsync(string clientId, string refreshToken, CancellationToken cancellationToken = default)
        {
            RefreshCount++;
            if (FailRefresh)
                return Task.FromResult<GoogleAuthToken?>(null);

            return Task.FromResult<GoogleAuthToken?>(new GoogleAuthToken(
                $"access-token-refreshed-{RefreshCount}",
                refreshToken,
                clock.GetUtcNow().AddHours(1)));
        }

        public Task SignOutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class InMemoryGoogleDrive : IGoogleDriveClient
    {
        private sealed record StoredFile(string Id, string FileName, byte[] Bytes, string Md5, string ETag);

        private readonly List<StoredFile> _files = [];
        private int _etagCounter;

        public int DownloadCount { get; private set; }
        public int UploadCount { get; private set; }
        public bool FailNextUploadWithConflictOnce { get; set; }

        public IReadOnlyList<string> GetFiles(string fileName) =>
            [.. _files.Where(f => f.FileName == fileName).Select(f => f.Id)];

        public void SeedDuplicate(string fileName, string jsonContent)
        {
            var bytes = GoogleDriveAppFolderClient.CompressUtf8(jsonContent);
            var id = Guid.NewGuid().ToString("N");
            _files.Add(new StoredFile(id, fileName, bytes, ComputeMd5(bytes), $"\"etag-{++_etagCounter}\""));
        }

        public Task<IReadOnlyList<GoogleDriveFileMetadata>> ListFilesAsync(
            string accessToken,
            string fileName,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<GoogleDriveFileMetadata> list =
            [
                .. _files
                    .Where(f => f.FileName == fileName)
                    .Select(f => new GoogleDriveFileMetadata(f.Id, f.Md5))
            ];
            return Task.FromResult(list);
        }

        public Task<GoogleDriveFileResult?> DownloadFileByIdAsync(
            string accessToken,
            string fileId,
            CancellationToken cancellationToken = default)
        {
            DownloadCount++;
            var found = _files.FirstOrDefault(f => f.Id == fileId);
            if (found is null)
                return Task.FromResult<GoogleDriveFileResult?>(null);

            var content = GoogleDriveAppFolderClient.DecodePayload(found.Bytes);
            return Task.FromResult<GoogleDriveFileResult?>(new GoogleDriveFileResult(found.Id, content, found.Md5, found.ETag));
        }

        public Task<GoogleDriveUploadResult> UploadFileAsync(
            string accessToken,
            string? existingFileId,
            string fileName,
            string jsonContent,
            bool compress = true,
            string? expectedETag = null,
            CancellationToken cancellationToken = default)
        {
            UploadCount++;

            if (FailNextUploadWithConflictOnce)
            {
                FailNextUploadWithConflictOnce = false;
                throw new GoogleDriveConflictException("Simulated 412 conflict");
            }

            var bytes = compress ? GoogleDriveAppFolderClient.CompressUtf8(jsonContent) : Encoding.UTF8.GetBytes(jsonContent);
            var md5 = ComputeMd5(bytes);
            var newETag = $"\"etag-{++_etagCounter}\"";

            if (!string.IsNullOrEmpty(existingFileId))
            {
                var idx = _files.FindIndex(f => f.Id == existingFileId);
                if (idx >= 0)
                {
                    if (!string.IsNullOrEmpty(expectedETag) && _files[idx].ETag != expectedETag)
                        throw new GoogleDriveConflictException("ETag mismatch");

                    _files[idx] = new StoredFile(existingFileId, fileName, bytes, md5, newETag);
                    return Task.FromResult(new GoogleDriveUploadResult(existingFileId, md5, newETag));
                }
            }

            var id = Guid.NewGuid().ToString("N");
            _files.Add(new StoredFile(id, fileName, bytes, md5, newETag));
            return Task.FromResult(new GoogleDriveUploadResult(id, md5, newETag));
        }

        public Task DeleteFileAsync(string accessToken, string fileId, CancellationToken cancellationToken = default)
        {
            _files.RemoveAll(f => f.Id == fileId);
            return Task.CompletedTask;
        }

        public Task<string?> FetchAccountEmailAsync(string accessToken, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("athlete@example.com");

        private static string ComputeMd5(byte[] bytes) =>
            Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
    }

    private sealed class LambdaDbPathProvider(Func<Guid, string> getPath) : IDatabasePathProvider
    {
        public string GetDatabasePath(Guid profileId) => getPath(profileId);
    }
}
