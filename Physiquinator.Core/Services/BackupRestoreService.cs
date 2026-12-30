using Physiquinator.Core.Data;
using Physiquinator.Core.Serialization;
using System.Text.Json;

namespace Physiquinator.Core.Services;

/// <summary>
/// Compiles a complete snapshot of all active-profile data into a single JSON export, and
/// restores it on import.
///
/// What is included:
/// - Workout plans (WorkoutPlans + ExercisePlans tables)
/// - Workout history (WorkoutSessionLogs + WorkoutSetLogs tables)
/// - Bodyweight log (BodyweightLogs table)
/// - Training-schedule history (WorkoutScheduleHistory table)
/// - All persisted app preferences (theme, rest timer, AI settings, update settings, ...)
///
/// Preference keys are stripped of their profile-ID suffix on export and re-applied on import,
/// so a backup is always portable across devices and profiles.
///
/// Adding a new preference in the future: add its base key to <see cref="KnownPreferenceBaseKeys"/>.
/// If the owning service scopes the preference per profile, also add the key to
/// the always-suffixed or profile-specific set below. Import then writes the key
/// the service reads.
/// Adding a new database table: add its export and import logic below (see "Plans" and "History" as examples).
/// </summary>
public sealed class BackupRestoreService(
    IAppPreferences preferences,
    UserProfileService userProfileService,
    WorkoutPlanService planService,
    WorkoutHistoryService historyService,
    WorkoutScheduleService scheduleService,
    AppDatabase database,
    WorkoutPlanRepository planRepository,
    WorkoutStatsService? statsService = null,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Sync prunes tombstones older than this retention window. The sync payload
    /// then stays bounded over time.
    /// </summary>
    public TimeSpan TombstoneRetention { get; set; } = TimeSpan.FromDays(90);

    /// <summary>
    /// Maximum allowed future wall-clock skew for incoming remote timestamps.
    /// Timestamps beyond <c>now + MaxClockDrift</c> are clamped so a misconfigured
    /// device clock cannot permanently win last-write-wins merges.
    /// </summary>
    public TimeSpan MaxClockDrift { get; set; } = TimeSpan.FromMinutes(5);
    // ---------------------------------------------------------------------------
    //  Preference key registry
    //  Add the *base* key (without any profile-ID suffix) for every preference that
    //  should be included in a full-data export.  That is the only change needed
    //  when a new setting is introduced.
    // ---------------------------------------------------------------------------

    /// <summary>
    /// All base preference keys whose values belong to the active user profile.
    /// "Base" means the canonical key without the "_&lt;profileId&gt;" suffix that some
    /// services append for multi-profile isolation.
    /// </summary>
    public static readonly IReadOnlyList<string> KnownPreferenceBaseKeys =
    [
        PreferenceKeys.ThemePreference,
        PreferenceKeys.RestAlertsEnabled,
        PreferenceKeys.RestAddTimeSeconds,
        PreferenceKeys.AutoUpdateCheckEnabled,
        PreferenceKeys.AiEnabled,
        PreferenceKeys.AiProvider,
        PreferenceKeys.AiBaseUrl,
        PreferenceKeys.AiApiKey,
        PreferenceKeys.AiModelName,
        PreferenceKeys.AiSystemPrompt,
        // WorkoutScheduleDays is the legacy single-value preference. The full
        // history lives in the DB and is captured in AllDataBackup.Schedules.
        PreferenceKeys.WorkoutScheduleDays,
        PreferenceKeys.WeightUnitPreference,
        PreferenceKeys.RestNotifSoundVibration,
        PreferenceKeys.WorkoutWakeLockMode,
    ];

    /// <summary>
    /// Keys whose owning service always appends <c>_&lt;profileId&gt;</c>, even
    /// for the demo profile. Other profile-scoped keys use
    /// <see cref="ProfilePreferenceKeys.For"/>, which returns the bare key for
    /// the demo profile.
    /// </summary>
    private static readonly HashSet<string> s_alwaysSuffixedKeys =
    [
        PreferenceKeys.ThemePreference,
        PreferenceKeys.WeightUnitPreference,
    ];

    /// <summary>
    /// Keys stored as booleans via <see cref="IAppPreferences.Set(string, bool)"/>.
    /// Android SharedPreferences throws <c>ClassCastException</c> if read or written
    /// with the string overload, so export/import must dispatch on type.
    /// </summary>
    private static readonly HashSet<string> s_booleanKeys =
    [
        PreferenceKeys.RestAlertsEnabled,
        PreferenceKeys.AutoUpdateCheckEnabled,
        PreferenceKeys.AiEnabled,
        PreferenceKeys.RestNotifSoundVibration,
    ];

    /// <summary>
    /// Keys stored per profile. The rest are app-scoped and use the bare key.
    /// </summary>
    private static readonly HashSet<string> s_profileSpecificKeys =
    [
        PreferenceKeys.ThemePreference,
        PreferenceKeys.WeightUnitPreference,
        PreferenceKeys.RestAlertsEnabled,
        PreferenceKeys.RestAddTimeSeconds,
        PreferenceKeys.RestNotifSoundVibration,
        PreferenceKeys.WorkoutWakeLockMode,
        PreferenceKeys.WorkoutScheduleDays,
    ];

    /// <summary>
    /// Preference keys excluded from automatic cloud/device sync because they are
    /// secrets (API keys) or hardware/platform-specific settings.
    /// Manual full-data export/import still includes them.
    /// </summary>
    private static readonly HashSet<string> s_syncExcludedKeys =
    [
        PreferenceKeys.AiApiKey,
        PreferenceKeys.WorkoutWakeLockMode,
        PreferenceKeys.RestAlertsEnabled,
        PreferenceKeys.RestNotifSoundVibration,
        PreferenceKeys.AutoUpdateCheckEnabled,
    ];

    private static readonly JsonSerializerOptions s_writeOptions =
        new(PhysiquinatorJsonContext.Default.Options) { WriteIndented = true };

    private static readonly JsonSerializerOptions s_compactWriteOptions =
        new(PhysiquinatorJsonContext.Default.Options) { WriteIndented = false };

    // ---------------------------------------------------------------------------
    //  Export
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Exports all data for the active profile to a JSON string (manual backup).
    /// </summary>
    public Task<string> ExportAllDataAsync() => ExportCoreAsync(forCloudSync: false, indented: true, includeSyncMetadata: false);

    /// <summary>
    /// Exports a human-readable local auto-backup. The export omits secrets and
    /// device-local preferences such as API keys.
    /// </summary>
    public Task<string> ExportSafeBackupAsync() => ExportCoreAsync(forCloudSync: true, indented: true, includeSyncMetadata: false);

    /// <summary>
    /// Exports a compact snapshot for cross-device sync. The snapshot includes
    /// tombstones, per-preference timestamps, and the profile ID. It omits secrets
    /// and device-local preferences.
    /// </summary>
    public Task<string> ExportSyncSnapshotAsync() => ExportCoreAsync(forCloudSync: true, indented: false, includeSyncMetadata: true);

    private async Task<string> ExportCoreAsync(bool forCloudSync, bool indented, bool includeSyncMetadata)
    {
        await PruneExpiredTombstonesAsync().ConfigureAwait(false);

        var activeId = userProfileService.GetActiveProfile().Id;
        var (prefs, prefTimestamps) = ReadPreferencesWithTimestamps(activeId, excludeSyncLocal: forCloudSync);

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var backup = new AllDataBackup
        {
            ExportedAtUtc = includeSyncMetadata ? nowUtc : null,
            TombstoneHorizonUtc = includeSyncMetadata && TombstoneRetention > TimeSpan.Zero ? nowUtc - TombstoneRetention : null,
            ProfileId = activeId,
            Plans = await planService.GetAllPlansAsync(),
            History = await historyService.CreateSnapshotAsync(),
            Schedules = await GetScheduleHistoryAsync(),
            Tombstones = await GetTombstonesAsync(),
            Preferences = prefs,
            PreferenceTimestamps = prefTimestamps.Count > 0 ? prefTimestamps : null,
        };

        return JsonSerializer.Serialize(backup, indented ? s_writeOptions : s_compactWriteOptions);
    }

    private async Task PruneExpiredTombstonesAsync()
    {
        if (TombstoneRetention <= TimeSpan.Zero)
            return;

        await database.EnsureInitializedAsync().ConfigureAwait(false);
        var cutoffUtc = _timeProvider.GetUtcNow().UtcDateTime - TombstoneRetention;
        await database.Database.ExecuteAsync(
            "DELETE FROM SyncTombstones WHERE DeletedAtUtc < ?",
            cutoffUtc).ConfigureAwait(false);
    }

    private async Task<List<SyncTombstoneEntity>> GetTombstonesAsync()
    {
        await database.EnsureInitializedAsync();
        return await database.Database
            .Table<SyncTombstoneEntity>()
            .OrderBy(t => t.Key)
            .ToListAsync();
    }

    private async Task<List<WorkoutScheduleHistoryEntity>> GetScheduleHistoryAsync()
    {
        await database.EnsureInitializedAsync();
        return await database.Database
            .Table<WorkoutScheduleHistoryEntity>()
            .OrderBy(x => x.EffectiveFrom)
            .ToListAsync();
    }

    /// <summary>
    /// Reads every known preference key for the active profile and reconciles
    /// per-preference last-modified timestamps for LWW cloud merging.
    /// </summary>
    private (Dictionary<string, string> Values, Dictionary<string, DateTime> Timestamps) ReadPreferencesWithTimestamps(
        Guid activeId,
        bool excludeSyncLocal)
    {
        var allCurrent = ReadAllPreferencesForProfile(activeId);
        var (_, allTimestamps) = ReconcileLocalPreferenceTimestamps(activeId, allCurrent);

        if (!excludeSyncLocal)
        {
            var filteredTs = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (var key in allCurrent.Keys)
            {
                if (allTimestamps.TryGetValue(key, out var ts))
                    filteredTs[key] = ts;
            }
            return (allCurrent, filteredTs);
        }

        var syncValues = new Dictionary<string, string>(StringComparer.Ordinal);
        var syncTimestamps = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var (key, value) in allCurrent)
        {
            if (s_syncExcludedKeys.Contains(key))
                continue;
            syncValues[key] = value;
            if (allTimestamps.TryGetValue(key, out var ts))
                syncTimestamps[key] = ts;
        }

        return (syncValues, syncTimestamps);
    }

    private (Dictionary<string, string> Snapshot, Dictionary<string, DateTime> Timestamps) ReconcileLocalPreferenceTimestamps(
        Guid activeId,
        Dictionary<string, string> currentValues)
    {
        var snapshotKey = $"{PreferenceKeys.SyncPreferenceValuesSnapshot}_{activeId}";
        var timestampsKey = $"{PreferenceKeys.SyncPreferenceTimestamps}_{activeId}";

        var snapshot = DeserializeDictionary<string>(preferences.Get(snapshotKey, string.Empty));
        var timestamps = DeserializeDictionary<DateTime>(preferences.Get(timestampsKey, string.Empty));
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var dirty = false;

        foreach (var (baseKey, value) in currentValues)
        {
            if (!snapshot.TryGetValue(baseKey, out var previous)
                || !string.Equals(previous, value, StringComparison.Ordinal)
                || !timestamps.ContainsKey(baseKey))
            {
                snapshot[baseKey] = value;
                timestamps[baseKey] = nowUtc;
                dirty = true;
            }
        }

        if (dirty)
        {
            preferences.Set(snapshotKey, JsonSerializer.Serialize(snapshot, PhysiquinatorJsonContext.Default.DictionaryStringString));
            preferences.Set(timestampsKey, JsonSerializer.Serialize(timestamps, PhysiquinatorJsonContext.Default.DictionaryStringDateTime));
        }

        return (snapshot, timestamps);
    }

    private static Dictionary<string, T> DeserializeDictionary<T>(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        try
        {
            Dictionary<string, T>? parsed = typeof(T) == typeof(string)
                ? JsonSerializer.Deserialize(raw, PhysiquinatorJsonContext.Default.DictionaryStringString) as Dictionary<string, T>
                : JsonSerializer.Deserialize(raw, PhysiquinatorJsonContext.Default.DictionaryStringDateTime) as Dictionary<string, T>;
            return parsed is not null
                ? new(parsed, StringComparer.Ordinal)
                : [];
        }
        catch
        {
            return [];
        }
    }

    private Dictionary<string, string> ReadAllPreferencesForProfile(Guid activeId)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var baseKey in KnownPreferenceBaseKeys)
        {
            var key = KeyFor(baseKey, activeId);
            var isBoolean = s_booleanKeys.Contains(baseKey);
            var value = TryReadPreference(key, isBoolean);
            if (value is null && key != baseKey && activeId == UserProfileService.DemoProfileId)
            {
                // Older builds stored a few profile keys without the demo suffix.
                value = TryReadPreference(baseKey, isBoolean);
            }

            if (value is not null)
                result[baseKey] = value;
        }

        return result;
    }

    private string? TryReadPreference(string key, bool isBoolean)
    {
        if (isBoolean)
        {
            var ifTrue = preferences.Get(key, true);
            var ifFalse = preferences.Get(key, false);
            if (ifTrue != ifFalse)
                return null;

            return ifTrue ? "true" : "false";
        }

        var value = preferences.Get(key, "\0");
        return value == "\0" ? null : value;
    }

    // ---------------------------------------------------------------------------
    //  Import
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Deserialises a full-data backup and merges it into the active profile.
    /// Returns a summary of what was restored.
    /// </summary>
    public async Task<AllDataImportResult> ImportAllDataAsync(string json)
    {
        AllDataBackup backup = ParseBackup(json);

        var plansImported = await ImportPlansAsync(backup);
        var (sessions, sets) = await ImportHistoryAsync(backup);
        var schedulesImported = await ImportSchedulesAsync(backup);
        var prefsImported = ImportPreferences(backup);
        statsService?.InvalidateCache();

        return new AllDataImportResult(plansImported, sessions, sets, schedulesImported, prefsImported);
    }

    /// <summary>
    /// Conflict-safe two-way merge for cross-device sync.
    /// Respects per-record <c>UpdatedAtUtc</c> timestamps (newest wins) and
    /// <see cref="SyncTombstoneEntity"/> soft deletes so deletions stay deleted
    /// and concurrent offline edits on two devices do not clobber each other.
    /// </summary>
    public async Task<AllDataImportResult> MergeAllDataAsync(string json)
    {
        AllDataBackup remote = ParseBackup(json);
        await database.EnsureInitializedAsync();
        await PruneExpiredTombstonesAsync().ConfigureAwait(false);

        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var maxAllowedUtc = nowUtc + MaxClockDrift;
        var horizonUtc = TombstoneRetention > TimeSpan.Zero ? nowUtc - TombstoneRetention : DateTime.MinValue;
        var horizonExpired = remote.ExportedAtUtc is { } exportedAt && exportedAt != default && exportedAt < horizonUtc;

        ClampRemoteTimestamps(remote, maxAllowedUtc);

        // 1. Merge tombstones. Keep the newest DeletedAtUtc for each key.
        // Ignore tombstones past the retention window.
        var mergedTombstones = await MergeTombstonesAsync(remote.Tombstones).ConfigureAwait(false);

        // 2. Merge plans per plan and per exercise. The newest timestamp wins.
        // Apply tombstone deletion.
        var plansMerged = await MergePlansAsync(remote.Plans, mergedTombstones).ConfigureAwait(false);

        // 3. Merge history. Compare each session, set, and bodyweight entry.
        // The newest timestamp wins. Apply tombstones.
        var (sessionsMerged, setsMerged) = await MergeHistoryAsync(remote.History, mergedTombstones).ConfigureAwait(false);

        // 4. Merge schedules. Compare each EffectiveFrom value. The newest timestamp wins.
        var schedulesMerged = await MergeSchedulesAsync(remote.Schedules).ConfigureAwait(false);

        // 5. Merge sync-safe preferences. Compare timestamps per key. The newest
        // timestamp wins. Exclude API keys and device-local preferences.
        var prefsMerged = MergePreferencesLww(remote);

        planService.InvalidatePlanCache();
        await scheduleService.ResetCacheAsync().ConfigureAwait(false);
        statsService?.InvalidateCache();

        return new AllDataImportResult(plansMerged, sessionsMerged, setsMerged, schedulesMerged, prefsMerged, horizonExpired);
    }

    private async Task<Dictionary<string, DateTime>> MergeTombstonesAsync(List<SyncTombstoneEntity>? remoteTombstones)
    {
        var localList = await database.Database.Table<SyncTombstoneEntity>().ToListAsync().ConfigureAwait(false);
        var merged = new Dictionary<string, DateTime>(StringComparer.Ordinal);

        foreach (var t in localList.Where(t => !string.IsNullOrWhiteSpace(t.Key)))
        {
            merged[t.Key] = t.DeletedAtUtc;
        }

        if (remoteTombstones is { Count: > 0 })
        {
            var cutoffUtc = TombstoneRetention > TimeSpan.Zero
                ? _timeProvider.GetUtcNow().UtcDateTime - TombstoneRetention
                : DateTime.MinValue;
            var toUpsert = new List<SyncTombstoneEntity>();
            foreach (var rt in remoteTombstones)
            {
                if (rt is null || string.IsNullOrWhiteSpace(rt.EntityType) || string.IsNullOrWhiteSpace(rt.EntityId))
                    continue;

                if (rt.DeletedAtUtc < cutoffUtc)
                    continue;

                var key = string.IsNullOrWhiteSpace(rt.Key)
                    ? SyncTombstoneEntity.MakeKey(rt.EntityType, rt.EntityId)
                    : rt.Key;

                if (!merged.TryGetValue(key, out var existingUtc) || rt.DeletedAtUtc > existingUtc)
                {
                    merged[key] = rt.DeletedAtUtc;
                    toUpsert.Add(new SyncTombstoneEntity
                    {
                        Key = key,
                        EntityType = rt.EntityType,
                        EntityId = rt.EntityId,
                        DeletedAtUtc = rt.DeletedAtUtc
                    });
                }
            }

            if (toUpsert.Count > 0)
            {
                await database.Database.RunInTransactionAsync(conn =>
                {
                    foreach (var t in toUpsert)
                        conn.InsertOrReplace(t);
                }).ConfigureAwait(false);
            }
        }

        return merged;
    }

    private async Task<int> MergePlansAsync(
        List<Models.WorkoutPlan>? remotePlans,
        Dictionary<string, DateTime> tombstones)
    {
        var localPlans = await planRepository.GetAllPlansAsync().ConfigureAwait(false);
        var localById = localPlans.ToDictionary(p => p.Id.ToString(), StringComparer.Ordinal);

        // Apply newer tombstones to local plans.
        var toDeleteLocal = new List<string>();
        foreach (var (planId, localPlan) in localById)
        {
            var key = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypePlan, planId);
            if (tombstones.TryGetValue(key, out var deletedUtc) && deletedUtc > EffectivePlanTimestamp(localPlan))
            {
                toDeleteLocal.Add(planId);
            }
        }

        if (toDeleteLocal.Count > 0)
        {
            await database.Database.RunInTransactionAsync(conn =>
            {
                foreach (var id in toDeleteLocal)
                {
                    conn.Execute("DELETE FROM ExercisePlans WHERE WorkoutPlanId = ?", id);
                    conn.Execute("DELETE FROM WorkoutPlans WHERE Id = ?", id);
                }
            }).ConfigureAwait(false);

            foreach (var id in toDeleteLocal)
                localById.Remove(id);
        }

        // Apply newer exercise-level tombstones to remaining local plans.
        var tombstonedLocalPlans = new List<Models.WorkoutPlan>();
        foreach (var localPlan in localById.Values)
        {
            var planTs = EffectivePlanTimestamp(localPlan);
            var filtered = new List<Models.ExercisePlan>(localPlan.Exercises.Count);
            var removedAny = false;
            foreach (var ex in localPlan.Exercises)
            {
                var exKey = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeExercise, ex.Id.ToString());
                var exTs = EffectiveExerciseTimestamp(ex, planTs);
                if (tombstones.TryGetValue(exKey, out var deletedUtc) && deletedUtc > exTs)
                {
                    removedAny = true;
                }
                else
                {
                    filtered.Add(ex);
                }
            }

            if (removedAny)
            {
                localPlan.Exercises = filtered;
                tombstonedLocalPlans.Add(localPlan);
            }
        }

        if (remotePlans is not { Count: > 0 })
        {
            if (tombstonedLocalPlans.Count > 0)
                await planRepository.SavePlansAsync(tombstonedLocalPlans, preserveTimestamps: true).ConfigureAwait(false);
            return 0;
        }

        var plansToWrite = new List<Models.WorkoutPlan>();
        var writtenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var remotePlan in remotePlans)
        {
            if (remotePlan is null)
                continue;

            var planId = remotePlan.Id.ToString();
            var remoteTs = EffectivePlanTimestamp(remotePlan);
            var key = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypePlan, planId);

            if (tombstones.TryGetValue(key, out var deletedUtc) && deletedUtc >= remoteTs)
                continue;

            if (!localById.TryGetValue(planId, out var localPlan))
            {
                // Brand-new remote plan. Filter out exercises that have a tombstone.
                remotePlan.Exercises = FilterRemoteExercises(remotePlan.Exercises, remoteTs, tombstones);
                if (remotePlan.UpdatedAtUtc == default)
                    remotePlan.UpdatedAtUtc = remoteTs;
                plansToWrite.Add(remotePlan);
                writtenIds.Add(planId);
                continue;
            }

            // The plan exists on both devices. Merge plan metadata and exercises
            // per exercise. The newest timestamp wins. Apply tombstones.
            var localTs = EffectivePlanTimestamp(localPlan);
            var mergedPlan = MergePlanWithExercises(localPlan, localTs, remotePlan, remoteTs, tombstones, out var changed);
            if (changed)
            {
                plansToWrite.Add(mergedPlan);
                writtenIds.Add(planId);
            }
        }

        // Persist local plans that lost exercises to tombstones.
        foreach (var lp in tombstonedLocalPlans.Where(lp => !writtenIds.Contains(lp.Id.ToString())))
        {
            plansToWrite.Add(lp);
        }

        if (plansToWrite.Count > 0)
            await planRepository.SavePlansAsync(plansToWrite, preserveTimestamps: true).ConfigureAwait(false);

        return writtenIds.Count;
    }

    private static List<Models.ExercisePlan> FilterRemoteExercises(
        List<Models.ExercisePlan>? exercises,
        DateTime parentPlanTs,
        Dictionary<string, DateTime> tombstones)
    {
        if (exercises is not { Count: > 0 })
            return [];

        var result = new List<Models.ExercisePlan>(exercises.Count);
        foreach (var ex in exercises)
        {
            if (ex is null) continue;
            var exTs = EffectiveExerciseTimestamp(ex, parentPlanTs);
            var exKey = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeExercise, ex.Id.ToString());
            if (tombstones.TryGetValue(exKey, out var deletedUtc) && deletedUtc >= exTs)
                continue;
            if (ex.UpdatedAtUtc == default)
                ex.UpdatedAtUtc = exTs;
            result.Add(ex);
        }

        return [.. result.OrderBy(e => e.Order)];
    }

    private static Models.WorkoutPlan MergePlanWithExercises(
        Models.WorkoutPlan localPlan,
        DateTime localTs,
        Models.WorkoutPlan remotePlan,
        DateTime remoteTs,
        Dictionary<string, DateTime> tombstones,
        out bool changed)
    {
        var remoteHeaderWins = remoteTs > localTs;
        var winner = remoteHeaderWins ? remotePlan : localPlan;
        changed = remoteHeaderWins;

        var localExercises = localPlan.Exercises.ToDictionary(e => e.Id, e => e);
        var mergedExercises = new Dictionary<Guid, Models.ExercisePlan>();

        foreach (var localEx in localPlan.Exercises)
        {
            var exTs = EffectiveExerciseTimestamp(localEx, localTs);
            var exKey = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeExercise, localEx.Id.ToString());
            if (tombstones.TryGetValue(exKey, out var deletedUtc) && deletedUtc > exTs)
            {
                changed = true;
                continue;
            }
            mergedExercises[localEx.Id] = localEx;
        }

        if (remotePlan.Exercises is { Count: > 0 })
        {
            foreach (var remoteEx in remotePlan.Exercises)
            {
                if (remoteEx is null) continue;
                var remoteExTs = EffectiveExerciseTimestamp(remoteEx, remoteTs);
                var exKey = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeExercise, remoteEx.Id.ToString());
                if (tombstones.TryGetValue(exKey, out var deletedUtc) && deletedUtc >= remoteExTs)
                    continue;

                if (localExercises.TryGetValue(remoteEx.Id, out var localEx))
                {
                    var localExTs = EffectiveExerciseTimestamp(localEx, localTs);
                    if (remoteExTs > localExTs)
                    {
                        if (remoteEx.UpdatedAtUtc == default)
                            remoteEx.UpdatedAtUtc = remoteExTs;
                        mergedExercises[remoteEx.Id] = remoteEx;
                        changed = true;
                    }
                }
                else
                {
                    if (remoteEx.UpdatedAtUtc == default)
                        remoteEx.UpdatedAtUtc = remoteExTs;
                    mergedExercises[remoteEx.Id] = remoteEx;
                    changed = true;
                }
            }
        }

        var mergedTs = remoteTs > localTs ? remoteTs : localTs;
        return new Models.WorkoutPlan
        {
            Id = localPlan.Id,
            Name = winner.Name,
            RestIntervalSeconds = winner.RestIntervalSeconds,
            DefaultSetCount = winner.DefaultSetCount,
            CreatedAt = localPlan.CreatedAt != default ? localPlan.CreatedAt : remotePlan.CreatedAt,
            UpdatedAtUtc = mergedTs,
            SortOrder = winner.SortOrder,
            Exercises = [.. mergedExercises.Values.OrderBy(e => e.Order)]
        };
    }

    private async Task<(int Sessions, int Sets)> MergeHistoryAsync(
        WorkoutHistoryBackup? remoteHistory,
        Dictionary<string, DateTime> tombstones)
    {
        var sessionsMerged = 0;
        var setsMerged = 0;

        await database.Database.RunInTransactionAsync(conn =>
        {
            // Load local sessions and apply newer tombstones.
            var localSessions = conn.Table<WorkoutSessionLogEntity>().ToList();
            var localSessionById = new Dictionary<string, WorkoutSessionLogEntity>(StringComparer.Ordinal);
            foreach (var ls in localSessions)
            {
                var key = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeSession, ls.Id);
                if (tombstones.TryGetValue(key, out var deletedUtc) && deletedUtc > EffectiveSessionTimestamp(ls))
                {
                    conn.Execute("DELETE FROM WorkoutSetLogs WHERE SessionId = ?", ls.Id);
                    conn.Execute("DELETE FROM WorkoutSessionLogs WHERE Id = ?", ls.Id);
                }
                else
                {
                    localSessionById[ls.Id] = ls;
                }
            }

            // Load local sets and apply newer set-level tombstones across all sessions.
            var localSets = conn.Table<WorkoutSetLogEntity>().ToList();
            var localSetsBySession = new Dictionary<string, Dictionary<string, WorkoutSetLogEntity>>(StringComparer.Ordinal);
            foreach (var ls in localSets)
            {
                if (!localSessionById.TryGetValue(ls.SessionId, out var parentSession))
                    continue;

                var setKey = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeSet, ls.Id);
                var setTs = EffectiveSetTimestamp(ls, EffectiveSessionTimestamp(parentSession));
                if (tombstones.TryGetValue(setKey, out var deletedUtc) && deletedUtc > setTs)
                {
                    conn.Delete(ls);
                    continue;
                }

                if (!localSetsBySession.TryGetValue(ls.SessionId, out var sessionMap))
                {
                    sessionMap = [];
                    localSetsBySession[ls.SessionId] = sessionMap;
                }
                sessionMap[ls.Id] = ls;
            }

            // Merge remote sessions and sets. Compare the session header and each
            // set. The newest timestamp wins. Apply set tombstones.
            if (remoteHistory?.Sessions is { Count: > 0 })
            {
                foreach (var entry in remoteHistory.Sessions)
                {
                    if (entry?.Session is null || string.IsNullOrWhiteSpace(entry.Session.Id))
                        continue;

                    var sessionId = entry.Session.Id;
                    var remoteTs = EffectiveSessionTimestamp(entry.Session);
                    var key = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeSession, sessionId);

                    if (tombstones.TryGetValue(key, out var deletedUtc) && deletedUtc >= remoteTs)
                        continue;

                    var hasLocal = localSessionById.TryGetValue(sessionId, out var localSession);
                    var localTs = hasLocal ? EffectiveSessionTimestamp(localSession!) : default;
                    var sessionChanged = false;

                    if (!hasLocal || remoteTs > localTs)
                    {
                        if (entry.Session.UpdatedAtUtc == default)
                            entry.Session.UpdatedAtUtc = remoteTs;

                        conn.InsertOrReplace(entry.Session);
                        conn.Execute("DELETE FROM SyncTombstones WHERE Key = ?", key);
                        sessionChanged = true;
                    }

                    localSetsBySession.TryGetValue(sessionId, out var existingSets);

                    if (entry.Sets is { Count: > 0 })
                    {
                        foreach (var set in entry.Sets)
                        {
                            if (set is null) continue;
                            set.SessionId = sessionId;
                            if (string.IsNullOrWhiteSpace(set.Id))
                                set.Id = Guid.NewGuid().ToString();

                            var remoteSetTs = EffectiveSetTimestamp(set, remoteTs);
                            var setKey = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeSet, set.Id);
                            if (tombstones.TryGetValue(setKey, out var setDeletedUtc) && setDeletedUtc >= remoteSetTs)
                                continue;

                            if (existingSets is not null
                                && existingSets.TryGetValue(set.Id, out var localSet)
                                && EffectiveSetTimestamp(localSet, localTs) >= remoteSetTs)
                            {
                                continue;
                            }

                            if (set.UpdatedAtUtc == default)
                                set.UpdatedAtUtc = remoteSetTs;

                            conn.InsertOrReplace(set);
                            conn.Execute("DELETE FROM SyncTombstones WHERE Key = ?", setKey);
                            setsMerged++;
                            sessionChanged = true;
                        }
                    }

                    if (sessionChanged)
                        sessionsMerged++;
                }
            }

            // Load local bodyweight entries and apply newer tombstones.
            var localBw = conn.Table<BodyweightLogEntity>().ToList();
            var localBwByDate = new Dictionary<string, BodyweightLogEntity>(StringComparer.Ordinal);
            foreach (var bw in localBw)
            {
                var key = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeBodyweight, bw.Date);
                if (tombstones.TryGetValue(key, out var deletedUtc) && deletedUtc > bw.UpdatedAtUtc)
                {
                    conn.Delete(bw);
                }
                else
                {
                    localBwByDate[bw.Date] = bw;
                }
            }

            // Merge remote bodyweight entries.
            if (remoteHistory?.BodyweightEntries is { Count: > 0 })
            {
                foreach (var remoteBw in remoteHistory.BodyweightEntries)
                {
                    if (remoteBw is null || string.IsNullOrWhiteSpace(remoteBw.Date))
                        continue;

                    var key = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeBodyweight, remoteBw.Date);
                    if (tombstones.TryGetValue(key, out var deletedUtc) && deletedUtc >= remoteBw.UpdatedAtUtc)
                        continue;

                    if (localBwByDate.TryGetValue(remoteBw.Date, out var existing)
                        && existing.UpdatedAtUtc >= remoteBw.UpdatedAtUtc)
                    {
                        continue;
                    }

                    conn.InsertOrReplace(remoteBw);
                    conn.Execute("DELETE FROM SyncTombstones WHERE Key = ?", key);
                }
            }
        }).ConfigureAwait(false);

        return (sessionsMerged, setsMerged);
    }

    private async Task<int> MergeSchedulesAsync(List<WorkoutScheduleHistoryEntity>? remoteSchedules)
    {
        if (remoteSchedules is not { Count: > 0 })
            return 0;

        var count = 0;
        await database.Database.RunInTransactionAsync(conn =>
        {
            foreach (var entry in remoteSchedules)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.EffectiveFrom))
                    continue;

                var existing = conn
                    .Table<WorkoutScheduleHistoryEntity>()
                    .FirstOrDefault(e => e.EffectiveFrom == entry.EffectiveFrom);

                if (existing is not null)
                {
                    if (existing.UpdatedAtUtc != default && (entry.UpdatedAtUtc == default || existing.UpdatedAtUtc >= entry.UpdatedAtUtc))
                        continue;

                    if (existing.DaysBitmask == entry.DaysBitmask)
                        continue;

                    existing.DaysBitmask = entry.DaysBitmask;
                    existing.UpdatedAtUtc = entry.UpdatedAtUtc == default ? _timeProvider.GetUtcNow().UtcDateTime : entry.UpdatedAtUtc;
                    conn.Update(existing);
                }
                else
                {
                    entry.Id = 0;
                    conn.Insert(entry);
                }

                count++;
            }
        }).ConfigureAwait(false);

        return count;
    }

    private static DateTime ClampUtc(DateTime value, DateTime maxAllowedUtc) =>
        value > maxAllowedUtc ? maxAllowedUtc : value;

    private static void ClampRemoteTimestamps(AllDataBackup remote, DateTime maxAllowedUtc)
    {
        if (remote.Tombstones is { Count: > 0 })
        {
            foreach (var t in remote.Tombstones)
                t?.DeletedAtUtc = ClampUtc(t.DeletedAtUtc, maxAllowedUtc);
        }

        if (remote.Plans is { Count: > 0 })
        {
            foreach (var plan in remote.Plans)
            {
                if (plan is null) continue;
                plan.UpdatedAtUtc = ClampUtc(plan.UpdatedAtUtc, maxAllowedUtc);
                if (plan.Exercises is { Count: > 0 })
                {
                    foreach (var ex in plan.Exercises)
                        ex?.UpdatedAtUtc = ClampUtc(ex.UpdatedAtUtc, maxAllowedUtc);
                }
            }
        }

        if (remote.History?.Sessions is { Count: > 0 })
        {
            foreach (var entry in remote.History.Sessions)
            {
                entry?.Session?.UpdatedAtUtc = ClampUtc(entry.Session.UpdatedAtUtc, maxAllowedUtc);
                if (entry?.Sets is { Count: > 0 })
                {
                    foreach (var set in entry.Sets)
                        set?.UpdatedAtUtc = ClampUtc(set.UpdatedAtUtc, maxAllowedUtc);
                }
            }
        }

        if (remote.History?.BodyweightEntries is { Count: > 0 })
        {
            foreach (var bw in remote.History.BodyweightEntries)
                bw?.UpdatedAtUtc = ClampUtc(bw.UpdatedAtUtc, maxAllowedUtc);
        }

        if (remote.Schedules is { Count: > 0 })
        {
            foreach (var s in remote.Schedules)
                s?.UpdatedAtUtc = ClampUtc(s.UpdatedAtUtc, maxAllowedUtc);
        }

        if (remote.PreferenceTimestamps is { Count: > 0 })
        {
            foreach (var key in remote.PreferenceTimestamps.Keys.ToList())
                remote.PreferenceTimestamps[key] = ClampUtc(remote.PreferenceTimestamps[key], maxAllowedUtc);
        }
    }

    private static DateTime EffectivePlanTimestamp(Models.WorkoutPlan plan) =>
        plan.UpdatedAtUtc != default ? plan.UpdatedAtUtc : plan.CreatedAt;

    private static DateTime EffectiveExerciseTimestamp(Models.ExercisePlan exercise, DateTime parentPlanTs) =>
        exercise.UpdatedAtUtc != default ? exercise.UpdatedAtUtc : parentPlanTs;

    private static DateTime EffectiveSessionTimestamp(WorkoutSessionLogEntity session) =>
        session.UpdatedAtUtc != default
            ? session.UpdatedAtUtc
            : (session.EndedAtUtc ?? session.StartedAtUtc);

    private static DateTime EffectiveSetTimestamp(WorkoutSetLogEntity set, DateTime parentSessionTs)
    {
        if (set.UpdatedAtUtc != default)
            return set.UpdatedAtUtc;
        return set.CompletedAtUtc != default ? set.CompletedAtUtc : parentSessionTs;
    }

    private int MergePreferencesLww(AllDataBackup remote)
    {
        if (remote.Preferences is not { Count: > 0 })
            return 0;

        Guid activeId = userProfileService.GetActiveProfile().Id;
        var currentValues = ReadAllPreferencesForProfile(activeId);
        var (snapshot, localTimestamps) = ReconcileLocalPreferenceTimestamps(activeId, currentValues);

        var knownSet = new HashSet<string>(KnownPreferenceBaseKeys, StringComparer.Ordinal);
        var remoteTimestamps = remote.PreferenceTimestamps;
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
        var count = 0;
        var metadataDirty = false;

        foreach (var (baseKey, remoteValue) in remote.Preferences)
        {
            if (!knownSet.Contains(baseKey)) continue;
            if (s_syncExcludedKeys.Contains(baseKey)) continue;

            var hasLocal = currentValues.TryGetValue(baseKey, out var localValue);
            var localTs = localTimestamps.GetValueOrDefault(baseKey);
            var remoteTs = remoteTimestamps is not null && remoteTimestamps.TryGetValue(baseKey, out var rts)
                ? rts
                : default;

            if (hasLocal && string.Equals(localValue, remoteValue, StringComparison.Ordinal))
            {
                if (remoteTs > localTs)
                {
                    localTimestamps[baseKey] = remoteTs;
                    metadataDirty = true;
                }
                continue;
            }

            // Keep the local value when its timestamp is at or after the remote timestamp.
            if (hasLocal && localTs >= remoteTs)
                continue;

            var storageKey = KeyFor(baseKey, activeId);
            if (s_booleanKeys.Contains(baseKey) && bool.TryParse(remoteValue, out var boolValue))
                preferences.Set(storageKey, boolValue);
            else
                preferences.Set(storageKey, remoteValue);

            snapshot[baseKey] = remoteValue;
            localTimestamps[baseKey] = remoteTs != default ? remoteTs : nowUtc;
            metadataDirty = true;
            count++;
        }

        if (metadataDirty)
        {
            var snapshotKey = $"{PreferenceKeys.SyncPreferenceValuesSnapshot}_{activeId}";
            var timestampsKey = $"{PreferenceKeys.SyncPreferenceTimestamps}_{activeId}";
            preferences.Set(snapshotKey, JsonSerializer.Serialize(snapshot, PhysiquinatorJsonContext.Default.DictionaryStringString));
            preferences.Set(timestampsKey, JsonSerializer.Serialize(localTimestamps, PhysiquinatorJsonContext.Default.DictionaryStringDateTime));
        }

        return count;
    }

    /// <summary>
    /// Counts what a full-backup JSON file contains, without importing anything.
    /// </summary>
    public static Task<AllDataImportResult> PreviewImportAsync(string json)
    {
        AllDataBackup backup = ParseBackup(json);

        var plans = backup.Plans?.Count ?? 0;
        var (sessions, sets) = CountHistory(backup.History);
        var schedules = backup.Schedules?.Count ?? 0;
        var prefs = CountPreferences(backup.Preferences);

        return Task.FromResult(new AllDataImportResult(plans, sessions, sets, schedules, prefs));
    }

    private static AllDataBackup ParseBackup(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        var backup = JsonSerializer.Deserialize(json, PhysiquinatorJsonContext.Default.AllDataBackup)
            ?? throw new InvalidOperationException("Failed to deserialize full-data backup.");

        if (backup.FormatVersion is < 1 or > 1)
            throw new InvalidOperationException(
                $"Unsupported full-data backup format version {backup.FormatVersion} (supported: 1).");

        return backup;
    }

    private static (int Sessions, int Sets) CountHistory(WorkoutHistoryBackup? history)
    {
        if (history is null) return (0, 0);

        var sessions = 0;
        var sets = 0;
        foreach (WorkoutHistoryBackupEntry? entry in history.Sessions ?? [])
        {
            if (entry is null || entry.Session is null || string.IsNullOrWhiteSpace(entry.Session.Id))
                continue;
            sessions++;
            sets += (entry.Sets ?? []).Count(s => s is not null);
        }

        return (sessions, sets);
    }

    private static int CountPreferences(Dictionary<string, string>? preferences)
    {
        if (preferences is not { Count: > 0 })
            return 0;

        var knownSet = new HashSet<string>(KnownPreferenceBaseKeys, StringComparer.Ordinal);
        return preferences.Count(kv => knownSet.Contains(kv.Key));
    }

    private async Task<int> ImportPlansAsync(AllDataBackup backup)
    {
        var plans = backup.Plans;
        if (plans is not { Count: > 0 })
            return 0;

        await planRepository.SavePlansAsync(plans);
        planService.InvalidatePlanCache();
        return plans.Count;
    }

    private async Task<(int Sessions, int Sets)> ImportHistoryAsync(AllDataBackup backup)
    {
        if (backup.History is null)
            return (0, 0);

        var historyJson = JsonSerializer.Serialize(
            backup.History, PhysiquinatorJsonContext.Default.WorkoutHistoryBackup);
        return await historyService.ImportFromJsonAsync(historyJson);
    }

    private async Task<int> ImportSchedulesAsync(AllDataBackup backup)
    {
        if (backup.Schedules is not { Count: > 0 })
            return 0;

        await database.EnsureInitializedAsync();
        var count = 0;

        await database.Database.RunInTransactionAsync(conn =>
        {
            foreach (var entry in backup.Schedules)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.EffectiveFrom)) continue;

                var existing = conn
                    .Table<WorkoutScheduleHistoryEntity>()
                    .FirstOrDefault(e => e.EffectiveFrom == entry.EffectiveFrom);

                if (existing is not null)
                {
                    existing.DaysBitmask = entry.DaysBitmask;
                    existing.UpdatedAtUtc = entry.UpdatedAtUtc != default
                        ? entry.UpdatedAtUtc
                        : _timeProvider.GetUtcNow().UtcDateTime;
                    conn.Update(existing);
                }
                else
                {
                    entry.Id = 0; // Let SQLite assign a new auto-increment id.
                    conn.Insert(entry);
                }

                count++;
            }
        });

        await scheduleService.ResetCacheAsync().ConfigureAwait(false);
        planService.InvalidatePlanCache();
        return count;
    }

    private int ImportPreferences(AllDataBackup backup)
    {
        if (backup.Preferences is not { Count: > 0 })
            return 0;

        Guid activeId = userProfileService.GetActiveProfile().Id;
        var knownSet = new HashSet<string>(KnownPreferenceBaseKeys, StringComparer.Ordinal);
        var count = 0;

        foreach (var (baseKey, value) in backup.Preferences)
        {
            if (!knownSet.Contains(baseKey)) continue; // forward-compat: ignore unknown keys

            var storageKey = KeyFor(baseKey, activeId);
            if (s_booleanKeys.Contains(baseKey) && bool.TryParse(value, out var boolValue))
                preferences.Set(storageKey, boolValue);
            else
                preferences.Set(storageKey, value);

            count++;
        }

        return count;
    }

    // ---------------------------------------------------------------------------
    //  Helpers
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Resolves the storage key for a known preference. Always-suffixed keys
    /// such as theme and weight unit include the demo id. The remaining
    /// profile-scoped keys use <see cref="ProfilePreferenceKeys.For"/>.
    /// </summary>
    private static string KeyFor(string baseKey, Guid profileId)
    {
        if (s_alwaysSuffixedKeys.Contains(baseKey))
            return $"{baseKey}_{profileId}";

        return s_profileSpecificKeys.Contains(baseKey)
            ? ProfilePreferenceKeys.For(baseKey, profileId)
            : baseKey;
    }
}

/// <summary>Summary of what was restored by <see cref="BackupRestoreService.ImportAllDataAsync"/>.</summary>
public sealed record AllDataImportResult(
    int PlansImported,
    int SessionsImported,
    int SetsImported,
    int SchedulesImported,
    int PreferencesImported,
    bool TombstoneHorizonExpired = false);
