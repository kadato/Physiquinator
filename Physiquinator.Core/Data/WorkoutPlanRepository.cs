using Physiquinator.Core.Models;
using Physiquinator.Core.Services;

namespace Physiquinator.Core.Data;

public sealed class WorkoutPlanRepository(
    AppDatabase database,
    TimeProvider? timeProvider = null,
    SyncChangeNotifier? changeNotifier = null)
{
    private readonly AppDatabase _database = database;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SyncChangeNotifier? _changeNotifier = changeNotifier;

    private static WorkoutPlan ToModel(WorkoutPlanEntity planEntity, List<ExercisePlanEntity> exercises) => new()
    {
        Id = Guid.Parse(planEntity.Id),
        Name = planEntity.Name,
        RestIntervalSeconds = planEntity.RestIntervalSeconds,
        DefaultSetCount = planEntity.DefaultSetCount,
        CreatedAt = planEntity.CreatedAt,
        UpdatedAtUtc = planEntity.UpdatedAtUtc == default ? planEntity.CreatedAt : planEntity.UpdatedAtUtc,
        SortOrder = planEntity.SortOrder,
        Exercises = [.. exercises.Select(ToModel)]
    };

    private static ExercisePlan ToModel(ExercisePlanEntity e) => new()
    {
        Id = Guid.Parse(e.Id),
        Name = e.Name,
        SetCount = e.SetCount,
        WarmupSetCount = e.WarmupSetCount,
        SupersetGroupId = e.SupersetGroupId,
        Order = e.Order,
        RestIntervalSeconds = e.RestIntervalSeconds,
        DefaultReps = e.DefaultReps,
        DefaultWeightKg = e.DefaultWeightKg,
        BodyweightPercent = e.BodyweightPercent,
        LogType = (ExerciseLogType)e.LogType
    };

    private static WorkoutPlanEntity ToEntity(WorkoutPlan plan, DateTime updatedAtUtc) => new()
    {
        Id = plan.Id.ToString(),
        Name = plan.Name,
        RestIntervalSeconds = plan.RestIntervalSeconds,
        DefaultSetCount = plan.DefaultSetCount,
        CreatedAt = plan.CreatedAt,
        UpdatedAtUtc = updatedAtUtc,
        SortOrder = plan.SortOrder
    };

    private static ExercisePlanEntity ToEntity(ExercisePlan exercise, string planIdString) => new()
    {
        Id = exercise.Id.ToString(),
        WorkoutPlanId = planIdString,
        Name = exercise.Name,
        SetCount = exercise.SetCount,
        WarmupSetCount = exercise.WarmupSetCount,
        SupersetGroupId = exercise.SupersetGroupId,
        Order = exercise.Order,
        RestIntervalSeconds = exercise.RestIntervalSeconds,
        DefaultReps = exercise.DefaultReps,
        DefaultWeightKg = exercise.DefaultWeightKg,
        BodyweightPercent = exercise.BodyweightPercent,
        LogType = (int)exercise.LogType
    };

    public async Task<List<WorkoutPlan>> GetAllPlansAsync()
    {
        await _database.EnsureInitializedAsync().ConfigureAwait(false);

        List<WorkoutPlanEntity> planEntities = await _database.Database.Table<WorkoutPlanEntity>().ToListAsync().ConfigureAwait(false);
        if (planEntities.Count == 0)
            return [];

        List<ExercisePlanEntity> allExercises = await _database.Database.Table<ExercisePlanEntity>().ToListAsync().ConfigureAwait(false);

        var exercisesGrouped = allExercises.GroupBy(e => e.WorkoutPlanId)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Order).ToList(), StringComparer.Ordinal);

        var plans = new List<WorkoutPlan>(planEntities.Count);

        foreach (WorkoutPlanEntity planEntity in planEntities)
        {
            exercisesGrouped.TryGetValue(planEntity.Id, out List<ExercisePlanEntity>? exercises);
            plans.Add(ToModel(planEntity, exercises ?? []));
        }

        return [.. plans.OrderBy(p => p.SortOrder).ThenByDescending(p => p.CreatedAt)];
    }

    public async Task<WorkoutPlan?> GetPlanAsync(Guid id)
    {
        await _database.EnsureInitializedAsync().ConfigureAwait(false);
        var idString = id.ToString();
        WorkoutPlanEntity planEntity = await _database.Database.Table<WorkoutPlanEntity>()
            .Where(p => p.Id == idString)
            .FirstOrDefaultAsync().ConfigureAwait(false);

        if (planEntity == null)
            return null;

        List<ExercisePlanEntity> exercises = await _database.Database.Table<ExercisePlanEntity>()
            .Where(e => e.WorkoutPlanId == planEntity.Id)
            .OrderBy(e => e.Order)
            .ToListAsync().ConfigureAwait(false);

        return ToModel(planEntity, exercises);
    }

    public async Task SavePlanAsync(WorkoutPlan plan)
    {
        await _database.EnsureInitializedAsync().ConfigureAwait(false);
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        plan.UpdatedAtUtc = nowUtc;
        WorkoutPlanEntity planEntity = ToEntity(plan, nowUtc);

        var planIdString = plan.Id.ToString();
        var tombstoneKey = SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypePlan, planIdString);

        await _database.Database.RunInTransactionAsync(conn =>
        {
            conn.InsertOrReplace(planEntity);
            conn.Execute("DELETE FROM SyncTombstones WHERE Key = ?", tombstoneKey);

            conn.Execute("DELETE FROM ExercisePlans WHERE WorkoutPlanId = ?", planIdString);

            foreach (ExercisePlan exercise in plan.Exercises)
            {
                conn.Insert(ToEntity(exercise, planIdString));
            }
        }).ConfigureAwait(false);

        _changeNotifier?.NotifyDataChanged();
    }

    /// <summary>Persists all plans and their exercises in a single transaction.</summary>
    public async Task SavePlansAsync(IReadOnlyList<WorkoutPlan> plans, bool preserveTimestamps = false)
    {
        ArgumentNullException.ThrowIfNull(plans);
        await _database.EnsureInitializedAsync().ConfigureAwait(false);
        var nowUtc = _time.GetUtcNow().UtcDateTime;

        await _database.Database.RunInTransactionAsync(conn =>
        {
            foreach (WorkoutPlan plan in plans)
            {
                var planIdString = plan.Id.ToString();
                var updatedAt = preserveTimestamps && plan.UpdatedAtUtc != default
                    ? plan.UpdatedAtUtc
                    : nowUtc;
                plan.UpdatedAtUtc = updatedAt;

                conn.InsertOrReplace(ToEntity(plan, updatedAt));
                conn.Execute(
                    "DELETE FROM SyncTombstones WHERE Key = ?",
                    SyncTombstoneEntity.MakeKey(SyncTombstoneEntity.TypePlan, planIdString));

                conn.Execute("DELETE FROM ExercisePlans WHERE WorkoutPlanId = ?", planIdString);

                foreach (ExercisePlan exercise in plan.Exercises)
                {
                    conn.Insert(ToEntity(exercise, planIdString));
                }
            }
        }).ConfigureAwait(false);

        if (!preserveTimestamps)
            _changeNotifier?.NotifyDataChanged();
    }

    public async Task DeletePlanAsync(Guid id)
    {
        await _database.EnsureInitializedAsync().ConfigureAwait(false);
        var idString = id.ToString();
        var nowUtc = _time.GetUtcNow().UtcDateTime;

        await _database.Database.RunInTransactionAsync(conn =>
        {
            conn.Execute("DELETE FROM ExercisePlans WHERE WorkoutPlanId = ?", idString);
            conn.Execute("DELETE FROM WorkoutPlans WHERE Id = ?", idString);
            conn.InsertOrReplace(SyncTombstoneEntity.Create(SyncTombstoneEntity.TypePlan, idString, nowUtc));
        }).ConfigureAwait(false);

        _changeNotifier?.NotifyDataChanged();
    }

    /// <summary>Persists a new relative ordering for the given plans in a single transaction.</summary>
    public async Task ReorderPlansAsync(IReadOnlyList<(Guid Id, int SortOrder)> orderedPlans)
    {
        ArgumentNullException.ThrowIfNull(orderedPlans);
        await _database.EnsureInitializedAsync().ConfigureAwait(false);
        var nowUtc = _time.GetUtcNow().UtcDateTime;

        await _database.Database.RunInTransactionAsync(conn =>
        {
            foreach ((Guid id, var sortOrder) in orderedPlans)
            {
                conn.Execute(
                    "UPDATE WorkoutPlans SET SortOrder = ?, UpdatedAtUtc = ? WHERE Id = ?",
                    sortOrder,
                    nowUtc,
                    id.ToString());
            }
        }).ConfigureAwait(false);

        _changeNotifier?.NotifyDataChanged();
    }
}
