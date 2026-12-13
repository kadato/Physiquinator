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
    WorkoutStatsService? statsService = null)
{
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

    // ---------------------------------------------------------------------------
    //  Export
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Exports all data for the active profile to a JSON string (manual backup).
    /// </summary>
    public Task<string> ExportAllDataAsync() => ExportCoreAsync(forCloudSync: false);

    /// <summary>
    /// Exports a sync-safe snapshot for cross-device sync: includes tombstones and
    /// timestamps, and omits secrets/device-local preferences (e.g. AI API key, wake lock).
    /// </summary>
    public Task<string> ExportSyncSnapshotAsync() => ExportCoreAsync(forCloudSync: true);

    private async Task<string> ExportCoreAsync(bool forCloudSync)
    {
        var backup = new AllDataBackup
        {
            Plans = await planService.GetAllPlansAsync(),
            History = await BuildHistoryBackupAsync(),
            Schedules = await GetScheduleHistoryAsync(),
            Tombstones = await GetTombstonesAsync(),
            Preferences = ReadAllPreferences(forCloudSync),
        };

        return JsonSerializer.Serialize(backup, s_writeOptions);
    }

    private async Task<List<SyncTombstoneEntity>> GetTombstonesAsync()
    {
        await database.EnsureInitializedAsync();
        return await database.Database
            .Table<SyncTombstoneEntity>()
            .OrderBy(t => t.Key)
            .ToListAsync();
    }

    private async Task<WorkoutHistoryBackup> BuildHistoryBackupAsync()
    {
        // Reuse the existing repository-level snapshot which includes sessions,
        // set logs, and all bodyweight entries. It is returned as an object, so a
        // large history does not pass through JSON and hold a second full copy
        // in memory.
        return await historyService.CreateSnapshotAsync();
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
    /// Reads every known preference key for the active profile, stripping the profile-ID suffix
    /// so the resulting dictionary uses bare base keys and is portable across profiles/devices.
    /// Only keys that differ from their default (that is, they have an explicit stored value) are included.
    /// Keys that were never written are omitted so import does not overwrite defaults with defaults.
    /// </summary>
    private Dictionary<string, string> ReadAllPreferences(bool excludeSyncLocal = false)
    {
        Guid activeId = userProfileService.GetActiveProfile().Id;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var baseKey in KnownPreferenceBaseKeys)
        {
            if (excludeSyncLocal && s_syncExcludedKeys.Contains(baseKey))
                continue;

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
        var prefsImported = ImportPreferences(backup, excludeSyncLocal: false);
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

        // 1. Merge tombstones (keep newest DeletedAtUtc per key).
        var mergedTombstones = await MergeTombstonesAsync(remote.Tombstones).ConfigureAwait(false);

        // 2. Merge plans (per-plan LWW + tombstone deletion).
        var plansMerged = await MergePlansAsync(remote.Plans, mergedTombstones).ConfigureAwait(false);

        // 3. Merge history (sessions, sets, bodyweight with LWW + tombstones).
        var (sessionsMerged, setsMerged) = await MergeHistoryAsync(remote.History, mergedTombstones).ConfigureAwait(false);

        // 4. Merge schedules (per EffectiveFrom LWW).
        var schedulesMerged = await MergeSchedulesAsync(remote.Schedules).ConfigureAwait(false);

        // 5. Merge sync-safe preferences (excludes API keys & device-local prefs).
        var prefsMerged = ImportPreferences(remote, excludeSyncLocal: true);

        planService.InvalidatePlanCache();
        await scheduleService.ResetCacheAsync().ConfigureAwait(false);
        statsService?.InvalidateCache();

        return new AllDataImportResult(plansMerged, sessionsMerged, setsMerged, schedulesMerged, prefsMerged);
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
            var toUpsert = new List<SyncTombstoneEntity>();
            foreach (var rt in remoteTombstones)
            {
                if (rt is null || string.IsNullOrWhiteSpace(rt.EntityType) || string.IsNullOrWhiteSpace(rt.EntityId))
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

        if (remotePlans is not { Count: > 0 })
            return 0;

        var plansToWrite = new List<Models.WorkoutPlan>();
        foreach (var remotePlan in remotePlans)
        {
            if (remotePlan is null)
                continue;

            var planId = remotePlan.Id.ToString();
            var remoteTs = EffectivePlanTimestamp(remotePlan);
            var key = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypePlan, planId);

            if (tombstones.TryGetValue(key, out var deletedUtc) && deletedUtc >= remoteTs)
                continue;

            if (localById.TryGetValue(planId, out var localPlan) && EffectivePlanTimestamp(localPlan) >= remoteTs)
                continue;

            if (remotePlan.UpdatedAtUtc == default)
                remotePlan.UpdatedAtUtc = remoteTs;

            plansToWrite.Add(remotePlan);
        }

        if (plansToWrite.Count > 0)
            await planRepository.SavePlansAsync(plansToWrite, preserveTimestamps: true).ConfigureAwait(false);

        return plansToWrite.Count;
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

            // Merge remote sessions.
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

                    if (localSessionById.TryGetValue(sessionId, out var localSession)
                        && EffectiveSessionTimestamp(localSession) >= remoteTs)
                    {
                        continue;
                    }

                    if (entry.Session.UpdatedAtUtc == default)
                        entry.Session.UpdatedAtUtc = remoteTs;

                    conn.InsertOrReplace(entry.Session);
                    conn.Execute("DELETE FROM SyncTombstones WHERE Key = ?", key);
                    conn.Execute("DELETE FROM WorkoutSetLogs WHERE SessionId = ?", sessionId);

                    if (entry.Sets is { Count: > 0 })
                    {
                        foreach (var set in entry.Sets)
                        {
                            if (set is null) continue;
                            set.SessionId = sessionId;
                            if (string.IsNullOrWhiteSpace(set.Id))
                                set.Id = Guid.NewGuid().ToString();
                            conn.InsertOrReplace(set);
                            setsMerged++;
                        }
                    }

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
                    if (existing.UpdatedAtUtc != default && entry.UpdatedAtUtc != default && existing.UpdatedAtUtc >= entry.UpdatedAtUtc)
                        continue;

                    if (existing.DaysBitmask == entry.DaysBitmask)
                        continue;

                    existing.DaysBitmask = entry.DaysBitmask;
                    existing.UpdatedAtUtc = entry.UpdatedAtUtc == default ? DateTime.UtcNow : entry.UpdatedAtUtc;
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

    private static DateTime EffectivePlanTimestamp(Models.WorkoutPlan plan) =>
        plan.UpdatedAtUtc != default ? plan.UpdatedAtUtc : plan.CreatedAt;

    private static DateTime EffectiveSessionTimestamp(WorkoutSessionLogEntity session) =>
        session.UpdatedAtUtc != default
            ? session.UpdatedAtUtc
            : (session.EndedAtUtc ?? session.StartedAtUtc);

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
                if (string.IsNullOrWhiteSpace(entry.EffectiveFrom)) continue;

                var existing = conn
                    .Table<WorkoutScheduleHistoryEntity>()
                    .FirstOrDefault(e => e.EffectiveFrom == entry.EffectiveFrom);

                if (existing is not null)
                {
                    existing.DaysBitmask = entry.DaysBitmask;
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

    private int ImportPreferences(AllDataBackup backup, bool excludeSyncLocal = false)
    {
        if (backup.Preferences is not { Count: > 0 })
            return 0;

        Guid activeId = userProfileService.GetActiveProfile().Id;
        var knownSet = new HashSet<string>(KnownPreferenceBaseKeys, StringComparer.Ordinal);
        var count = 0;

        foreach (var (baseKey, value) in backup.Preferences)
        {
            if (!knownSet.Contains(baseKey)) continue; // forward-compat: ignore unknown keys
            if (excludeSyncLocal && s_syncExcludedKeys.Contains(baseKey)) continue;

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
    int PreferencesImported);
