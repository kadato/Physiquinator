using Physiquinator.Core.Models;
using Physiquinator.Core.Serialization;
using Physiquinator.Core.Services;
using System.Globalization;
using System.Text.Json;

namespace Physiquinator.Core.Data;

/// <summary>Reps and weight from the most recent log row for an exercise (same plan).</summary>
public sealed record LastSetMetrics(int? Reps, double? WeightKg);

/// <summary>Per-session aggregates for one exercise under a plan (newest sessions first).</summary>
public sealed record ExerciseSessionProgressEntry(
    string SessionId,
    DateTime StartedAtUtc,
    double? BestWeightKg,
    int TotalReps,
    int SetCount,
    double TotalVolumeKg);

/// <summary>Per-session aggregates for one exercise, including its name (newest sessions first per exercise).</summary>
public sealed record ExerciseProgressRow(
    string ExerciseName,
    string SessionId,
    DateTime StartedAtUtc,
    double? BestWeightKg,
    int TotalReps,
    int SetCount,
    double TotalVolumeKg);

public sealed class WorkoutHistoryRepository(AppDatabase db, TimeProvider time, SyncChangeNotifier? changeNotifier = null)
{
#pragma warning disable S1144 // Unused private types or members should be removed
#pragma warning disable S3459 // Unassigned members should be removed
    private sealed class LastSetMetricsRow
    {
        public int? Reps { get; set; }
        public double? WeightKg { get; set; }
    }

    private sealed class SessionStartUtcRow
    {
        public DateTime StartedAtUtc { get; set; }
    }

    private abstract class ExerciseProgressRowBase
    {
        public string SessionId { get; set; } = "";
        public DateTime StartedAtUtc { get; set; }
        public double? BestWeightKg { get; set; }
        public int TotalReps { get; set; }
        public int SetCount { get; set; }
        public double TotalVolumeKg { get; set; }
    }

    private sealed class ExerciseProgressAggRow : ExerciseProgressRowBase
    {
    }

    private sealed class ExerciseProgressByNameRow : ExerciseProgressRowBase
    {
        public string ExerciseName { get; set; } = "";
    }

    private sealed class LatestMetricsByExerciseRow
    {
        public string ExerciseName { get; set; } = "";
        public int? Reps { get; set; }
        public double? WeightKg { get; set; }
    }

    private sealed class LastSessionSetMetricsRow
    {
        public int ExerciseIndex { get; set; }
        public string ExerciseName { get; set; } = "";
        public int SetIndex { get; set; }
        public int? Reps { get; set; }
        public double? WeightKg { get; set; }
    }

    private sealed class SessionCandidateRow
    {
        public string Id { get; set; } = "";
        public string? PlanSnapshotJson { get; set; }
    }

    private sealed class StringValueRow
    {
        public string Value { get; set; } = "";
    }

    private sealed class PlanLastSessionRow
    {
        public string WorkoutPlanId { get; set; } = "";
        public DateTime StartedAtUtc { get; set; }
    }

    private sealed class SetLogRow
    {
        public string ExerciseName { get; set; } = "";
        public string SessionId { get; set; } = "";
        public DateTime SessionStartedAtUtc { get; set; }
        public DateTime CompletedAtUtc { get; set; }
        public int? Reps { get; set; }
        public double? WeightKg { get; set; }
    }

    private sealed record BodyweightPoint(DateOnly Date, double BodyweightKg);

    private sealed class BackupJoinRow
    {
        public string SessionId { get; set; } = "";
        public string SessionWorkoutPlanId { get; set; } = "";
        public string SessionPlanName { get; set; } = "";
        public DateTime SessionStartedAtUtc { get; set; }
        public DateTime? SessionEndedAtUtc { get; set; }
        public string? SessionPlanSnapshotJson { get; set; }
        public DateTime SessionUpdatedAtUtc { get; set; }
        public string? SetId { get; set; }
        public string? SetSessionId { get; set; }
        public int SetExerciseIndex { get; set; }
        public string? SetExerciseName { get; set; }
        public int SetSetIndex { get; set; }
        public DateTime SetCompletedAtUtc { get; set; }
        public int? SetReps { get; set; }
        public double? SetWeightKg { get; set; }
        public bool SetIsWarmup { get; set; }
    }
#pragma warning restore S1144
#pragma warning restore S3459

    private readonly AppDatabase _db = db;
    private readonly TimeProvider _time = time;
    private readonly SyncChangeNotifier? _changeNotifier = changeNotifier;

    public async Task<string> BeginSessionAsync(Guid planId, string planName, string? planSnapshotJson = null)
    {
        await _db.EnsureInitializedAsync();
        var id = Guid.NewGuid().ToString();
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        await _db.Database.InsertAsync(new WorkoutSessionLogEntity
        {
            Id = id,
            WorkoutPlanId = planId.ToString(),
            PlanName = planName,
            StartedAtUtc = nowUtc,
            PlanSnapshotJson = planSnapshotJson,
            UpdatedAtUtc = nowUtc
        });
        _changeNotifier?.NotifyDataChanged();
        return id;
    }

    public async Task LogSetAsync(string sessionId, int exerciseIndex, string exerciseName, int setIndex, int? reps = null, double? weightKg = null, bool isWarmup = false)
    {
        await _db.EnsureInitializedAsync();
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        await _db.Database.InsertAsync(new WorkoutSetLogEntity
        {
            Id = Guid.NewGuid().ToString(),
            SessionId = sessionId,
            ExerciseIndex = exerciseIndex,
            ExerciseName = exerciseName,
            SetIndex = setIndex,
            CompletedAtUtc = nowUtc,
            Reps = reps,
            WeightKg = weightKg,
            IsWarmup = isWarmup,
            UpdatedAtUtc = nowUtc
        });
        await _db.Database.ExecuteAsync(
            "UPDATE WorkoutSessionLogs SET UpdatedAtUtc = ? WHERE Id = ?",
            nowUtc,
            sessionId);
        _changeNotifier?.NotifyDataChanged();
    }

    public async Task EndSessionAsync(string? sessionId)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        await _db.EnsureInitializedAsync();
        WorkoutSessionLogEntity row = await _db.Database.FindAsync<WorkoutSessionLogEntity>(sessionId);
        if (row == null) return;
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        row.EndedAtUtc = nowUtc;
        row.UpdatedAtUtc = nowUtc;
        await _db.Database.UpdateAsync(row);
        _changeNotifier?.NotifyDataChanged();
    }

    public async Task<IReadOnlyList<WorkoutSessionLogEntity>> GetRecentSessionsAsync(int limit = 100, int offset = 0)
    {
        await _db.EnsureInitializedAsync();
        return await _db.Database.Table<WorkoutSessionLogEntity>()
            .OrderByDescending(s => s.StartedAtUtc)
            .Skip(Math.Max(0, offset))
            .Take(Math.Clamp(limit, 1, 500))
            .ToListAsync();
    }

    /// <summary>Most recent open session for a plan, or null if none.</summary>
    public async Task<WorkoutSessionLogEntity?> GetInProgressSessionForPlanAsync(Guid planId)
    {
        await _db.EnsureInitializedAsync();
        var planIdStr = planId.ToString();
        return await _db.Database.Table<WorkoutSessionLogEntity>()
            .Where(s => s.WorkoutPlanId == planIdStr && s.EndedAtUtc == null)
            .OrderByDescending(s => s.StartedAtUtc)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// Adjacent sessions by start time for the history pager. Works for any
    /// session, not only the newest page.
    /// </summary>
    public async Task<(WorkoutSessionLogEntity? Older, WorkoutSessionLogEntity? Newer)> GetAdjacentSessionsAsync(
        WorkoutSessionLogEntity session)
    {
        ArgumentNullException.ThrowIfNull(session);
        await _db.EnsureInitializedAsync();

        List<WorkoutSessionLogEntity> older = await _db.Database.QueryAsync<WorkoutSessionLogEntity>(
            @"SELECT * FROM WorkoutSessionLogs
              WHERE StartedAtUtc < ? OR (StartedAtUtc = ? AND Id < ?)
              ORDER BY StartedAtUtc DESC, Id DESC
              LIMIT 1",
            session.StartedAtUtc, session.StartedAtUtc, session.Id);

        List<WorkoutSessionLogEntity> newer = await _db.Database.QueryAsync<WorkoutSessionLogEntity>(
            @"SELECT * FROM WorkoutSessionLogs
              WHERE StartedAtUtc > ? OR (StartedAtUtc = ? AND Id > ?)
              ORDER BY StartedAtUtc ASC, Id ASC
              LIMIT 1",
            session.StartedAtUtc, session.StartedAtUtc, session.Id);

        return (older.FirstOrDefault(), newer.FirstOrDefault());
    }

    /// <summary>Any open session (newest first), for home banner and cross-plan prompts.</summary>
    public async Task<WorkoutSessionLogEntity?> GetAnyInProgressSessionAsync()
    {
        await _db.EnsureInitializedAsync();
        return await _db.Database.Table<WorkoutSessionLogEntity>()
            .Where(s => s.EndedAtUtc == null)
            .OrderByDescending(s => s.StartedAtUtc)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// Counts workout sessions started on each local calendar day for rows in
    /// <paramref name="utcRangeStart"/> ≤ StartedAtUtc &lt; <paramref name="utcRangeEndExclusive"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<DateOnly, int>> GetSessionCountsByLocalDayAsync(
        DateTime utcRangeStart,
        DateTime utcRangeEndExclusive)
    {
        await _db.EnsureInitializedAsync();
        List<SessionStartUtcRow> rows = await _db.Database.QueryAsync<SessionStartUtcRow>(
            "SELECT StartedAtUtc FROM WorkoutSessionLogs WHERE StartedAtUtc >= ? AND StartedAtUtc < ?",
            utcRangeStart,
            utcRangeEndExclusive);

        var map = new Dictionary<DateOnly, int>();
        foreach (SessionStartUtcRow row in rows)
        {
            var localDay = DateOnly.FromDateTime(row.StartedAtUtc.ToLocalTime().Date);
            map.TryGetValue(localDay, out var n);
            map[localDay] = n + 1;
        }

        return map;
    }

    /// <summary>
    /// Sessions whose start time falls on <paramref name="localDay"/> in the device local time zone (newest first).
    /// </summary>
    public Task<IReadOnlyList<WorkoutSessionLogEntity>> GetSessionsForLocalDayAsync(DateOnly localDay) =>
        GetSessionsForLocalDaysAsync([localDay]);

    /// <summary>
    /// Sessions whose start time falls on any of <paramref name="localDays"/> in
    /// the device local time zone, newest first. Consecutive days merge into UTC
    /// ranges, so a week selected as one block costs one query instead of seven.
    /// </summary>
    public async Task<IReadOnlyList<WorkoutSessionLogEntity>> GetSessionsForLocalDaysAsync(
        IReadOnlyCollection<DateOnly> localDays)
    {
        if (localDays.Count == 0)
            return [];

        await _db.EnsureInitializedAsync();
        var args = new List<object>();
        var where = BuildLocalDayWhere(localDays, args);

        return await _db.Database.QueryAsync<WorkoutSessionLogEntity>(
            $"SELECT * FROM WorkoutSessionLogs WHERE {where} ORDER BY StartedAtUtc DESC",
            args.ToArray());
    }

    /// <summary>
    /// Sessions on any of <paramref name="localDays"/> whose plan name or a
    /// logged exercise matches the search text. Runs in SQL so the day-filtered
    /// search does not scan every set log in the database.
    /// </summary>
    public async Task<IReadOnlyList<WorkoutSessionLogEntity>> SearchSessionsForLocalDaysAsync(
        string searchText,
        IReadOnlyCollection<DateOnly> localDays)
    {
        if (localDays.Count == 0 || string.IsNullOrWhiteSpace(searchText))
            return [];

        await _db.EnsureInitializedAsync();
        var args = new List<object>();
        var dayWhere = BuildLocalDayWhere(localDays, args);
        var pattern = $"%{EscapeLikePattern(searchText.Trim())}%";
        args.Add(pattern);
        args.Add(pattern);

        return await _db.Database.QueryAsync<WorkoutSessionLogEntity>(
            $@"SELECT sess.*
               FROM WorkoutSessionLogs sess
               WHERE ({dayWhere})
                 AND (sess.PlanName LIKE ? ESCAPE '\'
                      OR EXISTS (
                          SELECT 1 FROM WorkoutSetLogs s
                          WHERE s.SessionId = sess.Id AND s.ExerciseName LIKE ? ESCAPE '\'))
               ORDER BY sess.StartedAtUtc DESC, sess.Id DESC",
            args.ToArray());
    }

    private static string BuildLocalDayWhere(IReadOnlyCollection<DateOnly> localDays, List<object> args)
    {
        TimeZoneInfo tz = TimeZoneInfo.Local;
        var ranges = new List<(DateTime StartUtc, DateTime EndUtcExclusive)>();
        DateOnly? rangeStart = null;
        DateOnly? rangeEnd = null;
        foreach (DateOnly day in localDays.Distinct().Order())
        {
            if (rangeEnd is { } previous && day == previous.AddDays(1))
            {
                rangeEnd = day;
                continue;
            }

            if (rangeStart is { } start && rangeEnd is { } end)
                ranges.Add(ToUtcRange(tz, start, end));

            rangeStart = day;
            rangeEnd = day;
        }

        if (rangeStart is { } lastStart && rangeEnd is { } lastEnd)
            ranges.Add(ToUtcRange(tz, lastStart, lastEnd));

        foreach (var (startUtc, endUtcExclusive) in ranges)
        {
            args.Add(startUtc);
            args.Add(endUtcExclusive);
        }

        return string.Join(
            " OR ",
            ranges.Select(_ => "(StartedAtUtc >= ? AND StartedAtUtc < ?)"));
    }

    private static (DateTime StartUtc, DateTime EndUtcExclusive) ToUtcRange(
        TimeZoneInfo tz,
        DateOnly firstDay,
        DateOnly lastDay)
    {
        var startLocal = DateTime.SpecifyKind(
            firstDay.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);
        var endExclusiveLocal = DateTime.SpecifyKind(
            lastDay.AddDays(1).ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);
        return (
            TimeZoneInfo.ConvertTimeToUtc(startLocal, tz),
            TimeZoneInfo.ConvertTimeToUtc(endExclusiveLocal, tz));
    }

    /// <summary>
    /// Last <paramref name="maxSessions"/> sessions for the plan that logged <paramref name="exerciseName"/>, newest first.
    /// Volume is reps × weight (both must be logged). Bodyweight-relative
    /// exercises include the bodyweight share of the user's bodyweight when known.
    /// </summary>
    public async Task<IReadOnlyList<ExerciseSessionProgressEntry>> GetExerciseSessionProgressAsync(
        Guid workoutPlanId,
        string exerciseName,
        int maxSessions = 30,
        double? bodyweightKg = null,
        ExerciseLogType logType = ExerciseLogType.WeightAndReps,
        double? bodyweightPercent = null)
    {
        if (string.IsNullOrWhiteSpace(exerciseName)) return [];
        maxSessions = Math.Clamp(maxSessions, 1, 200);
        await _db.EnsureInitializedAsync();

        var useBodyweight = logType == ExerciseLogType.BodyweightReps;
        IReadOnlyList<ExerciseSessionProgressEntry> entries = await QueryProgressEntriesAsync(
            BuildSessionProgressQuery(workoutPlanId.ToString(), exerciseName, maxSessions));
        if (!useBodyweight)
            return entries;

        // The added-load volume is already in the query. Each session adds its
        // own bodyweight share, so editing the profile today does not change the
        // volume of older sessions.
        IReadOnlyList<BodyweightPoint> points = await GetBodyweightLookupAsync();
        var share = (bodyweightPercent ?? 100) / 100.0;
        return [.. entries.Select(entry =>
        {
            var sessionBodyweight = ResolveBodyweight(points, entry.StartedAtUtc, bodyweightKg);
            if (sessionBodyweight is not { } weight || weight <= 0)
                return entry;
            return entry with
            {
                TotalVolumeKg = entry.TotalVolumeKg + (entry.TotalReps * weight * share)
            };
        })];
    }

    /// <summary>
    /// Per-session aggregates for every logged exercise under one plan in a single query,
    /// newest sessions first per exercise. Bodyweight-adjusted volume is not applied.
    /// </summary>
    public async Task<IReadOnlyList<ExerciseProgressRow>> GetExercisesSessionProgressAsync(
        Guid workoutPlanId,
        int maxSessionsPerExercise = 30)
    {
        maxSessionsPerExercise = Math.Clamp(maxSessionsPerExercise, 1, 200);
        await _db.EnsureInitializedAsync();

        var planIdStr = workoutPlanId.ToString();
        List<ExerciseProgressByNameRow> rows = await _db.Database.QueryAsync<ExerciseProgressByNameRow>(
            @"SELECT ExerciseName, SessionId, StartedAtUtc, BestWeightKg, TotalReps, SetCount, TotalVolumeKg
              FROM (
                  SELECT s.ExerciseName AS ExerciseName,
                         sess.Id AS SessionId,
                         sess.StartedAtUtc AS StartedAtUtc,
                         MAX(s.WeightKg) AS BestWeightKg,
                         IFNULL(SUM(s.Reps), 0) AS TotalReps,
                         COUNT(*) AS SetCount,
                         " + VolumeSelect + @" AS TotalVolumeKg,
                         ROW_NUMBER() OVER (PARTITION BY s.ExerciseName ORDER BY sess.StartedAtUtc DESC) AS rn
                  FROM WorkoutSessionLogs sess
                  INNER JOIN WorkoutSetLogs s ON s.SessionId = sess.Id
                  WHERE sess.WorkoutPlanId = ? AND s.IsWarmup = 0
                  GROUP BY sess.Id, s.ExerciseName
              ) ranked
              WHERE rn <= ?
              ORDER BY ExerciseName ASC, StartedAtUtc DESC",
            planIdStr, maxSessionsPerExercise);

        return [.. rows.Select(r => new ExerciseProgressRow(
            r.ExerciseName,
            r.SessionId,
            r.StartedAtUtc,
            r.BestWeightKg,
            r.TotalReps,
            r.SetCount,
            r.TotalVolumeKg))];
    }

    /// <summary>
    /// Per-session aggregates for one exercise name across all plans in a single query
    /// (newest sessions first). Bodyweight-adjusted volume is not applied.
    /// </summary>
    public async Task<IReadOnlyList<ExerciseSessionProgressEntry>> GetExerciseSessionProgressAcrossPlansAsync(
        string exerciseName,
        int maxSessions = 100)
    {
        if (string.IsNullOrWhiteSpace(exerciseName)) return [];
        maxSessions = Math.Clamp(maxSessions, 1, 500);
        await _db.EnsureInitializedAsync();

        return await QueryProgressEntriesAsync(BuildSessionProgressQuery(null, exerciseName, maxSessions));
    }

    /// <summary>Volume without bodyweight: reps × logged added load. Bodyweight work adds its share later.</summary>
    private const string VolumeSelect =
        "IFNULL(SUM(CASE WHEN s.Reps IS NOT NULL THEN s.Reps * IFNULL(s.WeightKg, 0) ELSE 0 END), 0)";

    private static (string Query, object[] Args) BuildSessionProgressQuery(
        string? workoutPlanIdFilter,
        string? exerciseNameFilter,
        int maxSessions)
    {
        var whereClauses = new List<string> { "s.IsWarmup = 0" };
        var args = new List<object>();
        if (!string.IsNullOrEmpty(workoutPlanIdFilter))
        {
            whereClauses.Add("sess.WorkoutPlanId = ?");
            args.Add(workoutPlanIdFilter);
        }
        if (!string.IsNullOrEmpty(exerciseNameFilter))
        {
            whereClauses.Add("s.ExerciseName = ?");
            args.Add(exerciseNameFilter);
        }

        var whereSql = $"WHERE {string.Join(" AND ", whereClauses)}";
        var query = $"""
            SELECT sess.Id AS SessionId, sess.StartedAtUtc AS StartedAtUtc,
                   MAX(s.WeightKg) AS BestWeightKg,
                   IFNULL(SUM(s.Reps), 0) AS TotalReps,
                   COUNT(*) AS SetCount,
                   {VolumeSelect} AS TotalVolumeKg
            FROM WorkoutSessionLogs sess
            INNER JOIN WorkoutSetLogs s ON s.SessionId = sess.Id
            {whereSql}
            GROUP BY sess.Id
            ORDER BY sess.StartedAtUtc DESC
            LIMIT ?
            """;
        args.Add(maxSessions);
        return (query, args.ToArray());
    }

    private static IReadOnlyList<ExerciseSessionProgressEntry> ToProgressEntries(IEnumerable<ExerciseProgressRowBase> rows) =>
        [.. rows.Select(r => new ExerciseSessionProgressEntry(r.SessionId, r.StartedAtUtc, r.BestWeightKg, r.TotalReps, r.SetCount, r.TotalVolumeKg))];

    private async Task<IReadOnlyList<ExerciseSessionProgressEntry>> QueryProgressEntriesAsync((string Query, object[] Args) built)
    {
        List<ExerciseProgressAggRow> rows = await _db.Database.QueryAsync<ExerciseProgressAggRow>(built.Query, built.Args);
        return ToProgressEntries(rows);
    }

    public async Task<int> GetSessionCountAsync()
    {
        await _db.EnsureInitializedAsync();
        return await _db.Database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM WorkoutSessionLogs");
    }

    /// <summary>Most recent start time per plan, counting finished sessions only. Used for the "last done" label on plan cards.</summary>
    public async Task<IReadOnlyDictionary<string, DateTime>> GetLastSessionDateByPlanAsync()
    {
        await _db.EnsureInitializedAsync();
        List<PlanLastSessionRow> rows = await _db.Database.QueryAsync<PlanLastSessionRow>(
            @"SELECT WorkoutPlanId, MAX(StartedAtUtc) AS StartedAtUtc
              FROM WorkoutSessionLogs
              WHERE EndedAtUtc IS NOT NULL
              GROUP BY WorkoutPlanId");
        return rows.ToDictionary(r => r.WorkoutPlanId, r => r.StartedAtUtc, StringComparer.Ordinal);
    }

    /// <summary>Newest finished session, or null when every session is still in progress.</summary>
    public async Task<WorkoutSessionLogEntity?> GetMostRecentlyCompletedSessionAsync()
    {
        await _db.EnsureInitializedAsync();
        return await _db.Database.Table<WorkoutSessionLogEntity>()
            .Where(s => s.EndedAtUtc != null)
            .OrderByDescending(s => s.StartedAtUtc)
            .FirstOrDefaultAsync();
    }

    /// <summary>
    /// Distinct exercise names from logged history, most recently used first
    /// (for autocomplete in the plan editor).
    /// </summary>
    public async Task<IReadOnlyList<string>> GetExerciseNamesAsync(int limit = 100)
    {
        await _db.EnsureInitializedAsync();
        limit = Math.Clamp(limit, 1, 500);
        List<StringValueRow> rows = await _db.Database.QueryAsync<StringValueRow>(
            @"SELECT ExerciseName AS Value
              FROM WorkoutSetLogs
              WHERE ExerciseName IS NOT NULL AND TRIM(ExerciseName) != ''
              GROUP BY ExerciseName
              ORDER BY MAX(CompletedAtUtc) DESC, ExerciseName ASC
              LIMIT ?",
            limit);
        return [.. rows.Select(r => r.Value)];
    }

    /// <summary>
    /// Sessions whose plan name or a logged exercise name matches the text as a
    /// case-insensitive substring, newest first. Paged so history search does not
    /// load and filter every session in memory.
    /// </summary>
    public async Task<IReadOnlyList<WorkoutSessionLogEntity>> SearchSessionsAsync(
        string searchText,
        int limit = 50,
        int offset = 0)
    {
        if (string.IsNullOrWhiteSpace(searchText))
            return [];

        await _db.EnsureInitializedAsync();
        var pattern = $"%{EscapeLikePattern(searchText.Trim())}%";
        return await _db.Database.QueryAsync<WorkoutSessionLogEntity>(
            @"SELECT sess.*
              FROM WorkoutSessionLogs sess
              WHERE sess.PlanName LIKE ? ESCAPE '\'
                 OR EXISTS (
                     SELECT 1 FROM WorkoutSetLogs s
                     WHERE s.SessionId = sess.Id AND s.ExerciseName LIKE ? ESCAPE '\')
              ORDER BY sess.StartedAtUtc DESC, sess.Id DESC
              LIMIT ? OFFSET ?",
            pattern,
            pattern,
            Math.Clamp(limit, 1, 500),
            Math.Max(0, offset));
    }

    private static string EscapeLikePattern(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>Inserts or replaces the bodyweight log for a local calendar day.</summary>
    public async Task UpsertBodyweightLogAsync(DateOnly localDate, double bodyweightKg)
    {
        if (bodyweightKg <= 0)
            throw new ArgumentOutOfRangeException(nameof(bodyweightKg), "Bodyweight must be positive.");

        await _db.EnsureInitializedAsync();
        var key = ToDateKey(localDate);
        BodyweightLogEntity row = await _db.Database.FindAsync<BodyweightLogEntity>(key);
        DateTime nowUtc = _time.GetUtcNow().UtcDateTime;
        if (row == null)
        {
            await _db.Database.InsertAsync(new BodyweightLogEntity
            {
                Date = key,
                BodyweightKg = bodyweightKg,
                UpdatedAtUtc = nowUtc
            });
        }
        else
        {
            row.BodyweightKg = bodyweightKg;
            row.UpdatedAtUtc = nowUtc;
            await _db.Database.UpdateAsync(row);
        }

        await _db.Database.ExecuteAsync(
            "DELETE FROM SyncTombstones WHERE Key = ?",
            SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeBodyweight, key));
        _changeNotifier?.NotifyDataChanged();
    }

    /// <summary>Bodyweight log entries, newest day first (at most <paramref name="limit"/> entries).</summary>
    public async Task<IReadOnlyList<BodyweightLogEntity>> GetBodyweightLogsAsync(int limit = 200)
    {
        await _db.EnsureInitializedAsync();
        return await _db.Database.Table<BodyweightLogEntity>()
            .OrderByDescending(b => b.Date)
            .Take(Math.Clamp(limit, 1, 1000))
            .ToListAsync();
    }

    /// <summary>
    /// Every bodyweight log entry, newest day first. Used by backups and
    /// all-time views, where the 1000-row page cap would drop old entries.
    /// </summary>
    public async Task<IReadOnlyList<BodyweightLogEntity>> GetAllBodyweightLogsAsync()
    {
        await _db.EnsureInitializedAsync();
        return await _db.Database.Table<BodyweightLogEntity>()
            .OrderByDescending(b => b.Date)
            .ToListAsync();
    }

    /// <summary>
    /// Bodyweight logged on <paramref name="localDate"/> or the newest entry on
    /// or before that day. Null when no bodyweight is recorded, so callers can
    /// fall back to the profile value.
    /// </summary>
    public async Task<double?> GetBodyweightKgForLocalDateAsync(DateOnly localDate)
    {
        await _db.EnsureInitializedAsync();
        List<BodyweightLogEntity> rows = await _db.Database.QueryAsync<BodyweightLogEntity>(
            "SELECT * FROM BodyweightLogs WHERE Date <= ? ORDER BY Date DESC LIMIT 1",
            ToDateKey(localDate));
        return rows.FirstOrDefault() is { BodyweightKg: > 0 } row ? row.BodyweightKg : null;
    }

    /// <summary>
    /// Every bodyweight entry ordered oldest first, so a session's bodyweight
    /// can be resolved without one query per row.
    /// </summary>
    private async Task<IReadOnlyList<BodyweightPoint>> GetBodyweightLookupAsync()
    {
        IReadOnlyList<BodyweightLogEntity> logs = await GetAllBodyweightLogsAsync();
        var points = new List<BodyweightPoint>(logs.Count);
        for (var i = logs.Count - 1; i >= 0; i--)
        {
            if (logs[i].GetDateOnlyOrNull() is { } date && logs[i].BodyweightKg > 0)
                points.Add(new BodyweightPoint(date, logs[i].BodyweightKg));
        }

        return points;
    }

    /// <summary>Bodyweight in effect on the local day the session started.</summary>
    private static double? ResolveBodyweight(
        IReadOnlyList<BodyweightPoint> points,
        DateTime sessionStartedAtUtc,
        double? fallback)
    {
        var sessionDay = DateOnly.FromDateTime(sessionStartedAtUtc.ToLocalTime());
        var low = 0;
        var high = points.Count - 1;
        var match = -1;
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            if (points[mid].Date <= sessionDay)
            {
                match = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return match >= 0 ? points[match].BodyweightKg : fallback;
    }

    /// <summary>Removes the bodyweight log entry for a local calendar day.</summary>
    public async Task<bool> DeleteBodyweightLogAsync(DateOnly localDate)
    {
        await _db.EnsureInitializedAsync();
        var key = ToDateKey(localDate);
        BodyweightLogEntity row = await _db.Database.FindAsync<BodyweightLogEntity>(key);
        if (row == null) return false;
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        await _db.Database.RunInTransactionAsync(conn =>
        {
            conn.Delete(row);
            conn.InsertOrReplace(SyncTombstoneEntity.Create(SyncTombstoneEntity.TypeBodyweight, key, nowUtc));
        });
        _changeNotifier?.NotifyDataChanged();
        return true;
    }

    private static string ToDateKey(DateOnly localDate) =>
        localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public async Task<WorkoutHistoryBackup> CreateBackupSnapshotAsync()
    {
        await _db.EnsureInitializedAsync();

        List<BackupJoinRow> rows = await _db.Database.QueryAsync<BackupJoinRow>(
            @"SELECT sess.Id AS SessionId,
                     sess.WorkoutPlanId AS SessionWorkoutPlanId,
                     sess.PlanName AS SessionPlanName,
                     sess.StartedAtUtc AS SessionStartedAtUtc,
                     sess.EndedAtUtc AS SessionEndedAtUtc,
                     sess.PlanSnapshotJson AS SessionPlanSnapshotJson,
                     sess.UpdatedAtUtc AS SessionUpdatedAtUtc,
                     s.Id AS SetId,
                     s.SessionId AS SetSessionId,
                     s.ExerciseIndex AS SetExerciseIndex,
                     s.ExerciseName AS SetExerciseName,
                     s.SetIndex AS SetSetIndex,
                     s.CompletedAtUtc AS SetCompletedAtUtc,
                     s.Reps AS SetReps,
                     s.WeightKg AS SetWeightKg,
                     s.IsWarmup AS SetIsWarmup
              FROM WorkoutSessionLogs sess
              LEFT JOIN WorkoutSetLogs s ON s.SessionId = sess.Id
              ORDER BY sess.StartedAtUtc DESC, s.CompletedAtUtc, s.ExerciseIndex, s.SetIndex");

        var entries = new List<WorkoutHistoryBackupEntry>();
        WorkoutSessionLogEntity? currentSession = null;
        List<WorkoutSetLogEntity>? currentSets = null;

        foreach (BackupJoinRow row in rows)
        {
            if (row.SessionId != currentSession?.Id)
            {
                currentSets = [];
                currentSession = new WorkoutSessionLogEntity
                {
                    Id = row.SessionId,
                    WorkoutPlanId = row.SessionWorkoutPlanId,
                    PlanName = row.SessionPlanName,
                    StartedAtUtc = row.SessionStartedAtUtc,
                    EndedAtUtc = row.SessionEndedAtUtc,
                    PlanSnapshotJson = row.SessionPlanSnapshotJson,
                    UpdatedAtUtc = row.SessionUpdatedAtUtc == default
                        ? (row.SessionEndedAtUtc ?? row.SessionStartedAtUtc)
                        : row.SessionUpdatedAtUtc
                };
                entries.Add(new WorkoutHistoryBackupEntry { Session = currentSession, Sets = currentSets });
            }

            if (row.SetId != null)
            {
                currentSets!.Add(new WorkoutSetLogEntity
                {
                    Id = row.SetId,
                    SessionId = row.SetSessionId ?? "",
                    ExerciseIndex = row.SetExerciseIndex,
                    ExerciseName = row.SetExerciseName ?? "",
                    SetIndex = row.SetSetIndex,
                    CompletedAtUtc = row.SetCompletedAtUtc,
                    Reps = row.SetReps,
                    WeightKg = row.SetWeightKg,
                    IsWarmup = row.SetIsWarmup
                });
            }
        }

        return new WorkoutHistoryBackup
        {
            FormatVersion = 1,
            Sessions = entries,
            BodyweightEntries = [.. await GetAllBodyweightLogsAsync()]
        };
    }

    /// <summary>
    /// Merges backup rows by primary key (insert or replace). Sessions are written first, then sets.
    /// Set rows are tied to <see cref="WorkoutSessionLogEntity.Id"/>, and <see cref="WorkoutSetLogEntity.SessionId"/> is normalized from the session.
    /// </summary>
    public async Task ImportBackupAsync(WorkoutHistoryBackup backup)
    {
        ArgumentNullException.ThrowIfNull(backup);
        await _db.EnsureInitializedAsync();

        await _db.Database.RunInTransactionAsync(conn =>
        {
            if (backup.Sessions == null) return;
            foreach (WorkoutHistoryBackupEntry entry in backup.Sessions)
            {
                ImportBackupEntry(conn, entry);
            }

            if (backup.BodyweightEntries != null)
            {
                foreach (BodyweightLogEntity? entry in backup.BodyweightEntries)
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.Date))
                        continue;
                    conn.InsertOrReplace(entry);
                    conn.Execute(
                        "DELETE FROM SyncTombstones WHERE Key = ?",
                        SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeBodyweight, entry.Date));
                }
            }
        });
    }

    private static void ImportBackupEntry(SQLite.SQLiteConnection conn, WorkoutHistoryBackupEntry entry)
    {
        if (entry is null || entry.Session is null || string.IsNullOrWhiteSpace(entry.Session.Id))
            return;

        conn.InsertOrReplace(entry.Session);
        conn.Execute(
            "DELETE FROM SyncTombstones WHERE Key = ?",
            SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeSession, entry.Session.Id));
        InsertNormalizedSets(conn, entry.Session.Id, entry.Sets);
    }

    private static void InsertNormalizedSets(SQLite.SQLiteConnection conn, string sessionId, IReadOnlyList<WorkoutSetLogEntity>? sets)
    {
        if (sets == null) return;
        foreach (WorkoutSetLogEntity? set in sets)
        {
            if (set is null) continue;
            set.SessionId = sessionId;
            if (string.IsNullOrWhiteSpace(set.Id))
                set.Id = Guid.NewGuid().ToString();
            conn.InsertOrReplace(set);
        }
    }

    public async Task<WorkoutSessionLogEntity?> GetSessionAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        await _db.EnsureInitializedAsync();
        return await _db.Database.FindAsync<WorkoutSessionLogEntity>(sessionId);
    }

    public async Task<IReadOnlyList<WorkoutSetLogEntity>> GetSetsForSessionAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return [];

        await _db.EnsureInitializedAsync();
        return await _db.Database.Table<WorkoutSetLogEntity>()
            .Where(s => s.SessionId == sessionId)
            .OrderBy(s => s.CompletedAtUtc)
            .ThenBy(s => s.ExerciseIndex)
            .ThenBy(s => s.SetIndex)
            .ToListAsync();
    }

    /// <summary>
    /// Sessions and their set rows in two queries, for bulk delete with undo.
    /// Avoids two round-trips per selected session.
    /// </summary>
    public async Task<IReadOnlyList<(WorkoutSessionLogEntity Session, List<WorkoutSetLogEntity> Sets)>> GetSessionsWithSetsAsync(
        IReadOnlyCollection<string> sessionIds)
    {
        var ids = sessionIds?
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray() ?? [];
        if (ids.Length == 0)
            return [];

        await _db.EnsureInitializedAsync();
        var placeholders = string.Join(",", ids.Select(_ => "?"));

        List<WorkoutSessionLogEntity> sessions = await _db.Database.QueryAsync<WorkoutSessionLogEntity>(
            $"SELECT * FROM WorkoutSessionLogs WHERE Id IN ({placeholders})",
            [.. ids.Cast<object>()]);
        List<WorkoutSetLogEntity> sets = await _db.Database.QueryAsync<WorkoutSetLogEntity>(
            $@"SELECT * FROM WorkoutSetLogs WHERE SessionId IN ({placeholders})
               ORDER BY CompletedAtUtc, ExerciseIndex, SetIndex",
            [.. ids.Cast<object>()]);

        var setsBySession = new Dictionary<string, List<WorkoutSetLogEntity>>(ids.Length, StringComparer.Ordinal);
        foreach (WorkoutSetLogEntity set in sets)
        {
            if (!setsBySession.TryGetValue(set.SessionId, out var list))
            {
                list = [];
                setsBySession[set.SessionId] = list;
            }

            list.Add(set);
        }

        return
        [
            .. sessions.Select(session => (
                session,
                setsBySession.GetValueOrDefault(session.Id) ?? []))
        ];
    }

    public async Task<IReadOnlyDictionary<string, LastSetMetrics>> GetLatestSetMetricsByExerciseAsync(Guid workoutPlanId)
    {
        await _db.EnsureInitializedAsync();

        var planIdStr = workoutPlanId.ToString();
        List<LatestMetricsByExerciseRow> rows = await _db.Database.QueryAsync<LatestMetricsByExerciseRow>(
            @"SELECT ExerciseName, Reps, WeightKg
              FROM (
                  SELECT s.ExerciseName AS ExerciseName,
                         s.Reps AS Reps,
                         s.WeightKg AS WeightKg,
                          ROW_NUMBER() OVER (PARTITION BY s.ExerciseName
                                            ORDER BY s.CompletedAtUtc DESC, s.ExerciseIndex DESC, s.SetIndex DESC) AS rn
                  FROM WorkoutSetLogs s
                  INNER JOIN WorkoutSessionLogs sess ON sess.Id = s.SessionId
                  WHERE sess.WorkoutPlanId = ? AND s.IsWarmup = 0
              ) ranked
              WHERE rn = 1",
            planIdStr);

        var map = new Dictionary<string, LastSetMetrics>(rows.Count);
        foreach (LatestMetricsByExerciseRow row in rows)
            map[row.ExerciseName] = new LastSetMetrics(row.Reps, row.WeightKg);
        return map;
    }

    /// <summary>
    /// Reps and weight per set index for each exercise as logged in the most
    /// recent earlier session of the plan (newest session with set logs other
    /// than <paramref name="excludeSessionId"/>), so the next workout can
    /// pre-fill each set with the values of the same set number.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>>> GetLastSessionSetMetricsByExerciseAsync(
        Guid workoutPlanId,
        string? excludeSessionId = null)
    {
        await _db.EnsureInitializedAsync();

        var planIdStr = workoutPlanId.ToString();
        List<LastSessionSetMetricsRow> rows = await _db.Database.QueryAsync<LastSessionSetMetricsRow>(
            @"SELECT s.ExerciseName, s.SetIndex, s.Reps, s.WeightKg
              FROM WorkoutSetLogs s
              WHERE s.SessionId = (
                  SELECT Id FROM WorkoutSessionLogs
                  WHERE WorkoutPlanId = ? AND (? IS NULL OR Id != ?)
                  ORDER BY StartedAtUtc DESC, Id DESC
                  LIMIT 1
              )",
            planIdStr, excludeSessionId, excludeSessionId);

        return BuildSetMetricsByExercise(rows);
    }

    /// <summary>
    /// Returns reps and weight by set index for each exercise in the most
    /// recent fully completed earlier session of <paramref name="plan"/>.
    /// A session counts as fully completed when it ended and logged every
    /// planned set. The method excludes <paramref name="excludeSessionId"/>.
    /// The method returns an empty map when no past session of the routine
    /// was fully completed.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>>> GetLastCompletedSessionSetMetricsByExerciseAsync(
        WorkoutPlan plan,
        string? excludeSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await _db.EnsureInitializedAsync();

        var planIdStr = plan.Id.ToString();
        List<SessionCandidateRow> candidates = await _db.Database.QueryAsync<SessionCandidateRow>(
            @"SELECT Id, PlanSnapshotJson
              FROM WorkoutSessionLogs
              WHERE WorkoutPlanId = ? AND EndedAtUtc IS NOT NULL AND (? IS NULL OR Id != ?)
              ORDER BY StartedAtUtc DESC, Id DESC",
            planIdStr, excludeSessionId, excludeSessionId);

        foreach (SessionCandidateRow candidate in candidates)
        {
            List<LastSessionSetMetricsRow> rows = await _db.Database.QueryAsync<LastSessionSetMetricsRow>(
                @"SELECT ExerciseIndex, ExerciseName, SetIndex, Reps, WeightKg
                  FROM WorkoutSetLogs
                  WHERE SessionId = ?",
                candidate.Id);

            WorkoutPlan expectedPlan = TryParsePlanSnapshot(candidate.PlanSnapshotJson) ?? plan;
            if (IsSessionFullyCompleted(expectedPlan, rows))
                return BuildSetMetricsByExercise(rows);
        }

        return new Dictionary<string, IReadOnlyDictionary<int, LastSetMetrics>>(StringComparer.Ordinal);
    }

    private static bool IsSessionFullyCompleted(WorkoutPlan expectedPlan, IReadOnlyList<LastSessionSetMetricsRow> rows)
    {
        if (expectedPlan.Exercises.Count == 0 || rows.Count == 0)
            return false;

        var logged = new HashSet<(int ExerciseIndex, int SetIndex)>(rows.Count);
        foreach (LastSessionSetMetricsRow row in rows)
            logged.Add((row.ExerciseIndex, row.SetIndex));

        for (var e = 0; e < expectedPlan.Exercises.Count; e++)
        {
            var totalSets = expectedPlan.Exercises[e].TotalSetCount;
            for (var s = 0; s < totalSets; s++)
            {
                if (!logged.Contains((e, s)))
                    return false;
            }
        }

        return true;
    }

    private static Dictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> BuildSetMetricsByExercise(
        List<LastSessionSetMetricsRow> rows)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<int, LastSetMetrics>>(rows.Count, StringComparer.Ordinal);
        foreach (LastSessionSetMetricsRow row in rows)
        {
            if (!result.TryGetValue(row.ExerciseName, out var setDict))
            {
                setDict = new Dictionary<int, LastSetMetrics>();
                result[row.ExerciseName] = setDict;
            }
            ((Dictionary<int, LastSetMetrics>)setDict)[row.SetIndex] = new LastSetMetrics(row.Reps, row.WeightKg);
        }
        return result;
    }

    /// <summary>
    /// Latest logged reps and weight for this exercise name under the same workout plan (any session, including the current one).
    /// </summary>
    public async Task<LastSetMetrics?> GetLatestSetMetricsForExerciseAsync(Guid workoutPlanId, string exerciseName)
    {
        if (string.IsNullOrWhiteSpace(exerciseName)) return null;
        await _db.EnsureInitializedAsync();

        var planIdStr = workoutPlanId.ToString();
        List<LastSetMetricsRow> rows = await _db.Database.QueryAsync<LastSetMetricsRow>(
            @"SELECT s.Reps AS Reps, s.WeightKg AS WeightKg
              FROM WorkoutSetLogs s
              INNER JOIN WorkoutSessionLogs sess ON sess.Id = s.SessionId
              WHERE sess.WorkoutPlanId = ? AND s.ExerciseName = ? AND s.IsWarmup = 0
              ORDER BY s.CompletedAtUtc DESC, s.ExerciseIndex DESC, s.SetIndex DESC
              LIMIT 1",
            planIdStr, exerciseName);

        LastSetMetricsRow? row = rows.FirstOrDefault();
        if (row == null) return null;
        return new LastSetMetrics(row.Reps, row.WeightKg);
    }

    /// <summary>
    /// All set rows logged for one exercise under a plan, oldest first, for
    /// personal-record computation. Same exercise name in different plans is
    /// treated as a separate exercise, matching the progress table. No row cap:
    /// a record is only a record against the full history.
    /// </summary>
    public async Task<IReadOnlyList<ExerciseSetLogRow>> GetExerciseSetLogRowsAsync(
        Guid workoutPlanId,
        string exerciseName)
    {
        if (string.IsNullOrWhiteSpace(exerciseName)) return [];
        await _db.EnsureInitializedAsync();

        var planIdStr = workoutPlanId.ToString();
        List<SetLogRow> rows = await _db.Database.QueryAsync<SetLogRow>(
            @"SELECT s.SessionId AS SessionId,
                     sess.StartedAtUtc AS SessionStartedAtUtc,
                     s.CompletedAtUtc AS CompletedAtUtc,
                     s.Reps AS Reps,
                     s.WeightKg AS WeightKg
              FROM WorkoutSetLogs s
              INNER JOIN WorkoutSessionLogs sess ON sess.Id = s.SessionId
              WHERE sess.WorkoutPlanId = ? AND s.ExerciseName = ? AND s.IsWarmup = 0
              ORDER BY s.CompletedAtUtc, s.ExerciseIndex, s.SetIndex",
            planIdStr, exerciseName);

        IReadOnlyList<BodyweightPoint> bodyweights = await GetBodyweightLookupAsync();
        return [.. rows.Select(r => ToExerciseSetLogRow(r, bodyweights))];
    }

    /// <summary>
    /// Set rows for multiple exercises under a plan in a single query, oldest
    /// first per exercise. Used by workout summary to compute PRs for all
    /// exercises in one round-trip instead of N. There is no row cap, so a busy
    /// exercise cannot push newer sets out of the result.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<ExerciseSetLogRow>>> GetExerciseSetLogRowsBatchAsync(
        Guid workoutPlanId,
        IReadOnlyList<string> exerciseNames)
    {
        if (exerciseNames.Count == 0) return new Dictionary<string, IReadOnlyList<ExerciseSetLogRow>>();
        await _db.EnsureInitializedAsync();

        var planIdStr = workoutPlanId.ToString();
        var placeholders = string.Join(",", exerciseNames.Select(_ => "?"));
        var args = new List<object> { planIdStr };
        args.AddRange(exerciseNames.Cast<object>());

        List<SetLogRow> rows = await _db.Database.QueryAsync<SetLogRow>(
            $@"SELECT s.ExerciseName AS ExerciseName,
                      s.SessionId AS SessionId,
                      sess.StartedAtUtc AS SessionStartedAtUtc,
                      s.CompletedAtUtc AS CompletedAtUtc,
                      s.Reps AS Reps,
                      s.WeightKg AS WeightKg
               FROM WorkoutSetLogs s
               INNER JOIN WorkoutSessionLogs sess ON sess.Id = s.SessionId
               WHERE sess.WorkoutPlanId = ? AND s.ExerciseName IN ({placeholders}) AND s.IsWarmup = 0
               ORDER BY s.ExerciseName, s.CompletedAtUtc, s.ExerciseIndex, s.SetIndex",
            [.. args]);

        IReadOnlyList<BodyweightPoint> bodyweights = await GetBodyweightLookupAsync();
        var result = new Dictionary<string, List<ExerciseSetLogRow>>(exerciseNames.Count, StringComparer.Ordinal);
        foreach (var name in exerciseNames)
            result[name] = [];

        foreach (var row in rows)
        {
            if (result.TryGetValue(row.ExerciseName, out var list))
                list.Add(ToExerciseSetLogRow(row, bodyweights));
        }

        return result.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyList<ExerciseSetLogRow>)kvp.Value,
            StringComparer.Ordinal);
    }

    private static ExerciseSetLogRow ToExerciseSetLogRow(
        SetLogRow row,
        IReadOnlyList<BodyweightPoint> bodyweights) =>
        new(
            row.SessionId,
            row.CompletedAtUtc,
            row.Reps,
            row.WeightKg,
            ResolveBodyweight(bodyweights, row.SessionStartedAtUtc, fallback: null));

    /// <summary>Removes the most recently logged set row for the session (same order as append-only completion).</summary>
    public async Task<bool> TryDeleteLastSetLogAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        await _db.EnsureInitializedAsync();

        WorkoutSetLogEntity last = await _db.Database.Table<WorkoutSetLogEntity>()
            .Where(s => s.SessionId == sessionId)
            .OrderByDescending(s => s.CompletedAtUtc)
            .ThenByDescending(s => s.ExerciseIndex)
            .ThenByDescending(s => s.SetIndex)
            .FirstOrDefaultAsync();

        if (last == null) return false;

        var nowUtc = _time.GetUtcNow().UtcDateTime;
        await _db.Database.RunInTransactionAsync(conn =>
        {
            conn.Delete(last);
            conn.InsertOrReplace(SyncTombstoneEntity.Create(SyncTombstoneEntity.TypeSet, last.Id, nowUtc));
            conn.Execute("UPDATE WorkoutSessionLogs SET UpdatedAtUtc = ? WHERE Id = ?", nowUtc, sessionId);
        });
        _changeNotifier?.NotifyDataChanged();
        return true;
    }

    public async Task DeleteSetLogAsync(string sessionId, int exerciseIndex, int setIndex)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        await _db.EnsureInitializedAsync();

        var matches = await _db.Database.Table<WorkoutSetLogEntity>()
            .Where(s => s.SessionId == sessionId && s.ExerciseIndex == exerciseIndex && s.SetIndex == setIndex)
            .ToListAsync();
        if (matches.Count == 0) return;

        var nowUtc = _time.GetUtcNow().UtcDateTime;
        await _db.Database.RunInTransactionAsync(conn =>
        {
            foreach (var row in matches)
            {
                conn.Delete(row);
                conn.InsertOrReplace(SyncTombstoneEntity.Create(SyncTombstoneEntity.TypeSet, row.Id, nowUtc));
            }
            conn.Execute("UPDATE WorkoutSessionLogs SET UpdatedAtUtc = ? WHERE Id = ?", nowUtc, sessionId);
        });
        _changeNotifier?.NotifyDataChanged();
    }

    /// <summary>Updates reps and weight of an already logged set (tap-to-edit during a workout).</summary>
    public async Task<bool> UpdateSetLogAsync(string sessionId, int exerciseIndex, int setIndex, int? reps, double? weightKg)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;
        await _db.EnsureInitializedAsync();

        WorkoutSetLogEntity? row = await _db.Database.Table<WorkoutSetLogEntity>()
            .Where(s => s.SessionId == sessionId && s.ExerciseIndex == exerciseIndex && s.SetIndex == setIndex)
            .FirstOrDefaultAsync();
        if (row == null) return false;

        var nowUtc = _time.GetUtcNow().UtcDateTime;
        row.Reps = reps;
        row.WeightKg = weightKg;
        row.UpdatedAtUtc = nowUtc;
        await _db.Database.RunInTransactionAsync(conn =>
        {
            conn.Update(row);
            conn.Execute("UPDATE WorkoutSessionLogs SET UpdatedAtUtc = ? WHERE Id = ?", nowUtc, sessionId);
        });
        _changeNotifier?.NotifyDataChanged();
        return true;
    }

    public async Task DeleteSessionAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        await _db.EnsureInitializedAsync();
        var nowUtc = _time.GetUtcNow().UtcDateTime;

        await _db.Database.RunInTransactionAsync(conn =>
        {
            conn.Table<WorkoutSetLogEntity>().Where(s => s.SessionId == sessionId).Delete();
            conn.Table<WorkoutSessionLogEntity>().Where(s => s.Id == sessionId).Delete();
            conn.InsertOrReplace(SyncTombstoneEntity.Create(SyncTombstoneEntity.TypeSession, sessionId, nowUtc));
        }).ConfigureAwait(false);
        _changeNotifier?.NotifyDataChanged();
    }

    public async Task DeleteSessionsAsync(IEnumerable<string> sessionIds)
    {
        var ids = sessionIds?.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        if (ids is null || ids.Count == 0) return;
        await _db.EnsureInitializedAsync();
        var nowUtc = _time.GetUtcNow().UtcDateTime;

        await _db.Database.RunInTransactionAsync(conn =>
        {
            foreach (var sessionId in ids)
            {
                conn.Table<WorkoutSetLogEntity>().Where(s => s.SessionId == sessionId).Delete();
                conn.Table<WorkoutSessionLogEntity>().Where(s => s.Id == sessionId).Delete();
                conn.InsertOrReplace(SyncTombstoneEntity.Create(SyncTombstoneEntity.TypeSession, sessionId, nowUtc));
            }
        }).ConfigureAwait(false);
        _changeNotifier?.NotifyDataChanged();
    }

    /// <summary>Re-inserts a deleted session together with its logged sets (undo support).</summary>
    public async Task RestoreSessionAsync(WorkoutSessionLogEntity session, IReadOnlyList<WorkoutSetLogEntity> sets)
    {
        ArgumentNullException.ThrowIfNull(session);
        await _db.EnsureInitializedAsync();
        session.UpdatedAtUtc = _time.GetUtcNow().UtcDateTime;

        await _db.Database.RunInTransactionAsync(conn =>
        {
            conn.InsertOrReplace(session);
            conn.Execute(
                "DELETE FROM SyncTombstones WHERE Key = ?",
                SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeSession, session.Id));
            InsertNormalizedSets(conn, session.Id, sets);
        });
        _changeNotifier?.NotifyDataChanged();
    }

    /// <summary>Re-inserts deleted set logs of a session (undo support).</summary>
    public async Task RestoreSetLogsAsync(string sessionId, IReadOnlyList<WorkoutSetLogEntity> sets)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sets is null || sets.Count == 0) return;
        await _db.EnsureInitializedAsync();

        var nowUtc = _time.GetUtcNow().UtcDateTime;
        await _db.Database.RunInTransactionAsync(conn =>
        {
            InsertNormalizedSets(conn, sessionId, sets);
            foreach (var set in sets.Where(s => !string.IsNullOrWhiteSpace(s.Id)))
            {
                conn.Execute(
                    "DELETE FROM SyncTombstones WHERE Key = ?",
                    SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypeSet, set.Id));
            }
            conn.Execute("UPDATE WorkoutSessionLogs SET UpdatedAtUtc = ? WHERE Id = ?", nowUtc, sessionId);
        });
        _changeNotifier?.NotifyDataChanged();
    }

    /// <summary>
    /// Rewrites the exercise index of every set log of a session after the
    /// exercise order changed mid-workout (old exercise index to new index).
    /// </summary>
    public async Task RemapSetLogExerciseIndexesAsync(string sessionId, IReadOnlyDictionary<int, int> mapping)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || mapping.Count == 0) return;
        await _db.EnsureInitializedAsync();

        List<WorkoutSetLogEntity> rows = await _db.Database.Table<WorkoutSetLogEntity>()
            .Where(s => s.SessionId == sessionId)
            .ToListAsync();
        if (rows.Count == 0) return;

        await _db.Database.RunInTransactionAsync(conn =>
        {
            foreach (WorkoutSetLogEntity row in rows)
            {
                if (mapping.TryGetValue(row.ExerciseIndex, out var newIndex))
                {
                    row.ExerciseIndex = newIndex;
                    conn.Update(row);
                }
            }
        });
    }

    public static WorkoutPlan? TryParsePlanSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize(json, PhysiquinatorJsonContext.Default.WorkoutPlan);
        }
        catch
        {
            return null;
        }
    }

    public async Task UpdateSessionSnapshotAsync(string sessionId, string planSnapshotJson)
    {
        await _db.EnsureInitializedAsync();
        WorkoutSessionLogEntity row = await _db.Database.FindAsync<WorkoutSessionLogEntity>(sessionId);
        if (row != null)
        {
            row.PlanSnapshotJson = planSnapshotJson;
            await _db.Database.UpdateAsync(row);
        }
    }
}
