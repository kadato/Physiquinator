using Physiquinator.Core.Models;

namespace Physiquinator.Core.Services;

/// <summary>
/// Describes a completed-set mutation. <see cref="Source"/> is the caller that
/// made the change. A page can then ignore its own writes and refresh state that
/// arrived from another surface, such as a notification quick action.
/// </summary>
public sealed class CompletedSetsChangedEventArgs(object? source) : EventArgs
{
    public object? Source { get; } = source;
}

/// <summary>
/// Manages workout session state. Rest countdown uses wall-clock end time
/// (<see cref="RestEndsAtUtc"/>) while ticking is still driven by the UI/JS bridge
/// (<see cref="TickRest"/>) to avoid background threads in the WebView.
/// </summary>
public sealed class WorkoutSessionService(TimeProvider time) : IDisposable
{
    private readonly TimeProvider _time = time;
    private readonly Lock _restLock = new();
    private System.Threading.Timer? _internalTimer;
    private long _restTimerGeneration;

    private DateTime? _restEndsAtUtc;
    private DateTime? _restCompletedAtUtc;
    private int _baseRestDurationSeconds;
    private int _activeRestDurationSeconds;
    private bool _isResting;
    private bool _isRestPaused;
    private int _pausedRemainingSeconds;

    // Last rest state broadcast through RestStateChanged, so repeated no-op
    // mutations stay silent while the countdown and state stay unchanged.
    private DateTime? _lastEmittedRestEndsAtUtc;
    private bool _lastEmittedIsResting;

    private readonly List<SetCompletion> _completedSets = [];
    private readonly HashSet<SetCompletion> _completedSetLookup = [];

    private int? _nextExerciseOverride;

    public WorkoutPlan? CurrentPlan { get; private set; }

    /// <summary>
    /// User-picked "up next" exercise (plan index), chosen mid-rest from the
    /// workout page. Background surfaces (overlay bubble, notification,
    /// rest-complete alert) and quick actions honor it while it still has
    /// uncompleted sets, so every surface names the same next exercise.
    /// Null when the natural order applies.
    /// </summary>
    public int? NextExerciseOverride => _nextExerciseOverride;

    /// <summary>
    /// Points the "up next" pick at an exercise, or clears it with null.
    /// Fires <see cref="WorkoutStateChanged"/> so platform surfaces re-sync
    /// even when the rest countdown itself did not change.
    /// </summary>
    public void SetNextExerciseOverride(int? exerciseIndex)
    {
        if (_nextExerciseOverride == exerciseIndex)
            return;
        _nextExerciseOverride = exerciseIndex;
        WorkoutStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The exercise the user should do next: the up-next pick while it still
    /// has uncompleted sets, otherwise the first uncompleted exercise.
    /// Returns -1 when the whole workout is complete.
    /// </summary>
    public int GetUpNextExerciseIndex()
    {
        if (_nextExerciseOverride.HasValue && CurrentPlan != null)
        {
            var ov = _nextExerciseOverride.Value;
            if (ov >= 0 && ov < CurrentPlan.Exercises.Count && !IsExerciseDone(ov))
                return ov;
        }
        return GetFirstUncompletedExerciseIndex();
    }

    /// <summary>Completed sets in chronological (append) order.</summary>
    public IReadOnlyList<SetCompletion> CompletedSets => _completedSets;

    /// <summary>UTC instant when the current rest period ends, if running on wall clock.</summary>
    public DateTime? RestEndsAtUtc
    {
        get
        {
            lock (_restLock)
                return _isResting ? _restEndsAtUtc : null;
        }
    }

    public int RestSecondsRemaining
    {
        get
        {
            lock (_restLock)
            {
                if (!_isResting) return 0;
                if (_isRestPaused) return Math.Max(0, _pausedRemainingSeconds);
                if (_restEndsAtUtc.HasValue)
                    return Math.Max(0, (int)Math.Ceiling((_restEndsAtUtc.Value - UtcNow).TotalSeconds));
                return 0;
            }
        }
    }

    /// <summary>True when the active rest countdown is paused.</summary>
    public bool IsRestPaused
    {
        get
        {
            lock (_restLock)
                return _isResting && _isRestPaused;
        }
    }

    /// <summary>Seconds elapsed since the last rest countdown hit zero (0 while running or cleared).</summary>
    public int RestOvertimeSeconds
    {
        get
        {
            lock (_restLock)
            {
                if (_isResting || !_restCompletedAtUtc.HasValue) return 0;
                return Math.Max(0, (int)Math.Floor((UtcNow - _restCompletedAtUtc.Value).TotalSeconds));
            }
        }
    }

    public bool IsResting
    {
        get
        {
            lock (_restLock)
                return _isResting;
        }
    }

    /// <summary>Duration in seconds of the active rest period (0 when not resting).</summary>
    public int ActiveRestDurationSeconds
    {
        get
        {
            lock (_restLock)
                return _isResting ? _activeRestDurationSeconds : 0;
        }
    }

    /// <summary>Fired when rest expires while the app was not driving JS ticks, for example after resume from background.</summary>
    public event EventHandler? RestCompletedWhileBackground;

    /// <summary>
    /// Fired on material rest state changes (start, reset, add, skip, cancel,
    /// restore, expiry) so platform surfaces such as the ongoing
    /// notification, floating overlay and exact alarm can stay in sync.
    /// Not fired by no-op mutations. The UI countdown is driven by the JS
    /// bridge instead.
    /// </summary>
    public event EventHandler? RestStateChanged;

    /// <summary>
    /// Fired after a workout is started, resumed or ended so the floating
    /// overlay and ongoing notification follow the whole workout lifecycle,
    /// not just the rest countdown.
    /// </summary>
    public event EventHandler? WorkoutStateChanged;

    /// <summary>
    /// Fired when completed sets change outside the workout page, for example
    /// from a notification quick action, overlay, or undo. An open page uses it
    /// to refresh its cached set values and active set index.
    /// </summary>
    public event EventHandler<CompletedSetsChangedEventArgs>? CompletedSetsChanged;

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Raises <see cref="RestStateChanged"/> only when the rest state actually
    /// changed since the last emission (rest started, stopped, reset, extended, or
    /// restored). No-op mutations stay silent, so subscribers such as
    /// <see cref="RestTimerCoordinator"/> do not re-run platform work (snapshot
    /// persist, exact-alarm re-arm, overlay restart) when nothing changed. The UI
    /// countdown is driven by the JS bridge instead.
    /// </summary>
    private bool RaiseRestStateChangedIfChangedLocked()
    {
        DateTime? end = _isResting ? _restEndsAtUtc : null;
        if (_lastEmittedIsResting == _isResting && _lastEmittedRestEndsAtUtc == end)
            return false;

        _lastEmittedIsResting = _isResting;
        _lastEmittedRestEndsAtUtc = end;
        return true;
    }

    public void StartWorkout(WorkoutPlan plan)
    {
        CurrentPlan = plan;
        ClearCompletedSets();
        _nextExerciseOverride = null;
        lock (_restLock)
            ResetRestSilentlyLocked();
        WorkoutStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Restores in-memory workout state from persisted set logs.</summary>
    public void ResumeWorkout(WorkoutPlan plan, IEnumerable<SetCompletion> completedSets)
    {
        CurrentPlan = plan;
        ClearCompletedSets();
        _nextExerciseOverride = null;
        _completedSets.AddRange(completedSets.Where(_completedSetLookup.Add));
        lock (_restLock)
            ResetRestSilentlyLocked();
        WorkoutStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void EndWorkout()
    {
        CurrentPlan = null;
        ClearCompletedSets();
        _nextExerciseOverride = null;
        StopRest();
        WorkoutStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsSetCompleted(int exerciseIndex, int setIndex) =>
        _completedSetLookup.Contains(new SetCompletion(exerciseIndex, setIndex));

    /// <summary>First uncompleted set index for an exercise, or -1 when the exercise is fully completed.</summary>
    public int GetFirstUncompletedSetIndex(int exerciseIndex)
    {
        if (CurrentPlan == null || exerciseIndex < 0 || exerciseIndex >= CurrentPlan.Exercises.Count)
            return -1;

        ExercisePlan exercise = CurrentPlan.Exercises[exerciseIndex];
        for (var s = 0; s < exercise.TotalSetCount; s++)
        {
            if (!IsSetCompleted(exerciseIndex, s))
                return s;
        }

        return -1;
    }

    /// <summary>True when every set of the exercise has been completed.</summary>
    public bool IsExerciseDone(int exerciseIndex) => GetFirstUncompletedSetIndex(exerciseIndex) == -1;

    /// <summary>First exercise with at least one uncompleted set, or -1 when the whole workout is complete.</summary>
    public int GetFirstUncompletedExerciseIndex()
    {
        if (CurrentPlan == null) return -1;

        for (var e = 0; e < CurrentPlan.Exercises.Count; e++)
        {
            if (!IsExerciseDone(e))
                return e;
        }

        return -1;
    }

    /// <summary>
    /// Checks if completing the specified set would complete the entire workout.
    /// </summary>
    public bool WouldCompleteWorkout(int exerciseIndex, int setIndex)
    {
        if (CurrentPlan == null) return false;

        for (var ei = 0; ei < CurrentPlan.Exercises.Count; ei++)
        {
            ExercisePlan ex = CurrentPlan.Exercises[ei];
            for (var si = 0; si < ex.TotalSetCount; si++)
            {
                if (ei == exerciseIndex && si == setIndex)
                    continue;

                if (!IsSetCompleted(ei, si))
                    return false;
            }
        }

        return true;
    }

    public void CompleteSet(int exerciseIndex, int setIndex, object? source = null)
    {
        if (CurrentPlan == null) return;
        if (exerciseIndex < 0 || exerciseIndex >= CurrentPlan.Exercises.Count) return;
        ExercisePlan ex = CurrentPlan.Exercises[exerciseIndex];
        if (setIndex < 0 || setIndex >= ex.TotalSetCount) return;

        var completion = new SetCompletion(exerciseIndex, setIndex);
        if (!_completedSetLookup.Add(completion))
            return;

        _completedSets.Add(completion);
        CompletedSetsChanged?.Invoke(this, new CompletedSetsChangedEventArgs(source));
    }

    /// <summary>
    /// Re-indexes every completed set after the plan's exercise order changed
    /// mid-session (old exercise index to new index). Used by mid-workout
    /// reordering so completion state stays attached to the right exercise.
    /// </summary>
    public void RemapExerciseIndexes(IReadOnlyDictionary<int, int> mapping, object? source = null)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        if (mapping.Count == 0) return;

        _completedSetLookup.Clear();
        for (var i = 0; i < _completedSets.Count; i++)
        {
            var completion = _completedSets[i];
            if (mapping.TryGetValue(completion.ExerciseIndex, out var newIndex)
                && newIndex != completion.ExerciseIndex)
            {
                completion = new SetCompletion(newIndex, completion.SetIndex);
                _completedSets[i] = completion;
            }
            _completedSetLookup.Add(completion);
        }

        if (_nextExerciseOverride.HasValue && mapping.TryGetValue(_nextExerciseOverride.Value, out var remappedOverride))
            _nextExerciseOverride = remappedOverride;

        CompletedSetsChanged?.Invoke(this, new CompletedSetsChangedEventArgs(source));
    }

    /// <summary>Removes the last completed set (chronological append order). Returns false when none.</summary>
    public bool TryUndoLastSet(out SetCompletion removed, object? source = null)
    {
        removed = default!;
        if (_completedSets.Count == 0) return false;
        var i = _completedSets.Count - 1;
        removed = _completedSets[i];
        _completedSets.RemoveAt(i);
        _completedSetLookup.Remove(removed);
        CompletedSetsChanged?.Invoke(this, new CompletedSetsChangedEventArgs(source));
        return true;
    }

    public void StartRest(int restIntervalSeconds)
    {
        if (CurrentPlan == null) return;

        var restStateChanged = false;
        var restCompleted = false;
        lock (_restLock)
        {
            _baseRestDurationSeconds = Math.Max(0, restIntervalSeconds);
            _activeRestDurationSeconds = _baseRestDurationSeconds;
            _restCompletedAtUtc = null;
            _isRestPaused = false;
            _pausedRemainingSeconds = 0;

            if (_activeRestDurationSeconds == 0)
            {
                ResetRestSilentlyLocked();
                restStateChanged = RaiseRestStateChangedIfChangedLocked();
            }
            else
            {
                _restEndsAtUtc = UtcNow.AddSeconds(_activeRestDurationSeconds);
                _isResting = true;
                restCompleted = ArmInternalTimerLocked();
                restStateChanged = RaiseRestStateChangedIfChangedLocked();
            }
        }

        if (restStateChanged)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
        if (restCompleted)
            RestCompletedWhileBackground?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Returns <c>true</c> when the rest period just finished.
    /// Must be called only from the UI timer loop (single thread).
    /// </summary>
    public bool TickRest()
    {
        var expired = false;
        var restStateChanged = false;
        lock (_restLock)
        {
            if (!_isResting || _isRestPaused || !_restEndsAtUtc.HasValue) return false;

            if (UtcNow >= _restEndsAtUtc.Value)
            {
                var endedAt = _restEndsAtUtc.Value;
                ResetRestSilentlyLocked();
                _restCompletedAtUtc = endedAt;
                restStateChanged = RaiseRestStateChangedIfChangedLocked();
                expired = true;
            }
        }

        if (restStateChanged)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
        return expired;
    }

    /// <summary>Raised when the app window becomes active again.</summary>
    public event EventHandler? AppActivated;

    /// <summary>Called when the app window becomes active. Completes rest if wall-clock end passed.</summary>
    public void NotifyAppActivated()
    {
        TryCompleteRestIfExpired();
        AppActivated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Used by tests and <see cref="NotifyAppActivated"/>.</summary>
    public bool TryCompleteRestIfExpired()
    {
        var restStateChanged = false;
        lock (_restLock)
        {
            if (!_isResting || !_restEndsAtUtc.HasValue) return false;
            if (UtcNow < _restEndsAtUtc.Value) return false;

            ResetRestSilentlyLocked();
            restStateChanged = RaiseRestStateChangedIfChangedLocked();
        }

        if (restStateChanged)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
        // Same completion signal the internal timer and JS tick paths raise, so
        // the workout page latches the checkmark instead of unmounting the
        // panel when the exact-alarm path finishes the rest.
        RestCompletedWhileBackground?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void ResetRest()
    {
        var restStateChanged = false;
        var restCompleted = false;
        lock (_restLock)
        {
            var duration = _baseRestDurationSeconds > 0 ? _baseRestDurationSeconds : _activeRestDurationSeconds;
            if (duration <= 0) return;

            _activeRestDurationSeconds = duration;
            _restEndsAtUtc = UtcNow.AddSeconds(_activeRestDurationSeconds);
            _isResting = true;
            restCompleted = ArmInternalTimerLocked();
            restStateChanged = RaiseRestStateChangedIfChangedLocked();
        }

        if (restStateChanged)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
        if (restCompleted)
            RestCompletedWhileBackground?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Extends the current rest countdown by the given seconds. No-op when
    /// not resting.
    /// </summary>
    public void AddRestSeconds(int seconds)
    {
        var restStateChanged = false;
        var restCompleted = false;
        lock (_restLock)
        {
            if (!_isResting || seconds <= 0) return;

            if (_restEndsAtUtc.HasValue)
            {
                _activeRestDurationSeconds += seconds;
                _restEndsAtUtc = _restEndsAtUtc.Value.AddSeconds(seconds);
                restCompleted = ArmInternalTimerLocked();
                restStateChanged = RaiseRestStateChangedIfChangedLocked();
            }
        }

        if (restStateChanged)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
        if (restCompleted)
            RestCompletedWhileBackground?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Pauses the active rest countdown, preserving remaining seconds.</summary>
    public void PauseRest()
    {
        var changed = false;
        lock (_restLock)
        {
            if (!_isResting || _isRestPaused || !_restEndsAtUtc.HasValue)
                return;

            _pausedRemainingSeconds = Math.Max(0, (int)Math.Ceiling((_restEndsAtUtc.Value - UtcNow).TotalSeconds));
            _isRestPaused = true;
            _restEndsAtUtc = null;
            StopInternalTimerLocked();
            changed = true;
        }

        if (changed)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Resumes a paused rest countdown from the saved remaining seconds.</summary>
    public void ResumeRest()
    {
        var changed = false;
        lock (_restLock)
        {
            if (!_isResting || !_isRestPaused)
                return;

            _isRestPaused = false;
            var remaining = Math.Max(1, _pausedRemainingSeconds);
            _pausedRemainingSeconds = 0;
            _restEndsAtUtc = UtcNow.AddSeconds(remaining);
            ArmInternalTimerLocked();
            changed = true;
        }

        if (changed)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SkipRest() => StopRest();

    /// <summary>
    /// Restores a running rest countdown from a persisted snapshot (process
    /// restart). Returns false when the snapshot is no longer usable.
    /// </summary>
    public bool RestoreRestState(DateTime restEndsAtUtc, int activeRestDurationSeconds)
    {
        var restStateChanged = false;
        var restCompleted = false;
        lock (_restLock)
        {
            if (restEndsAtUtc <= UtcNow || activeRestDurationSeconds <= 0)
                return false;

            _baseRestDurationSeconds = activeRestDurationSeconds;
            _activeRestDurationSeconds = activeRestDurationSeconds;
            _restEndsAtUtc = restEndsAtUtc;
            _isResting = true;
            restCompleted = ArmInternalTimerLocked();
            restStateChanged = RaiseRestStateChangedIfChangedLocked();
        }

        if (restStateChanged)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
        if (restCompleted)
            RestCompletedWhileBackground?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void ClearCompletedSets()
    {
        _completedSets.Clear();
        _completedSetLookup.Clear();
    }

    /// <summary>
    /// Resets rest state without firing <see cref="RestStateChanged"/>. Used by
    /// workout load (StartWorkout and ResumeWorkout) so a rest countdown that
    /// survived process death is not torn down before the page restores it.
    /// </summary>
    private void ResetRestSilentlyLocked()
    {
        _isResting = false;
        _isRestPaused = false;
        _pausedRemainingSeconds = 0;
        _restEndsAtUtc = null;
        _restCompletedAtUtc = null;
        _baseRestDurationSeconds = 0;
        _activeRestDurationSeconds = 0;
        StopInternalTimerLocked();
    }

    private void StopRest()
    {
        var restStateChanged = false;
        lock (_restLock)
        {
            ResetRestSilentlyLocked();
            restStateChanged = RaiseRestStateChangedIfChangedLocked();
        }

        if (restStateChanged)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool ArmInternalTimerLocked()
    {
        if (!_isResting || !_restEndsAtUtc.HasValue)
        {
            StopInternalTimerLocked();
            return false;
        }

        var delay = _restEndsAtUtc.Value - UtcNow;
        if (delay <= TimeSpan.Zero)
        {
            ResetRestSilentlyLocked();
            return true;
        }

        // Schedule directly for the remaining duration instead of polling every second.
        // This avoids repeated thread-pool wakeups while resting in the background.
        var previous = _internalTimer;
        var generation = ++_restTimerGeneration;
        _internalTimer = new System.Threading.Timer(OnInternalTimerTick, generation, delay, Timeout.InfiniteTimeSpan);
        previous?.Dispose();
        return false;
    }

    private void StopInternalTimerLocked()
    {
        _restTimerGeneration++;
        var timer = _internalTimer;
        _internalTimer = null;
        timer?.Dispose();
    }

    private void OnInternalTimerTick(object? state)
    {
        var restStateChanged = false;
        var restCompleted = false;
        lock (_restLock)
        {
            if (state is not long generation || generation != _restTimerGeneration)
                return;

            if (!_isResting || !_restEndsAtUtc.HasValue)
            {
                StopInternalTimerLocked();
                return;
            }

            var remaining = _restEndsAtUtc.Value - UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                ResetRestSilentlyLocked();
                restStateChanged = RaiseRestStateChangedIfChangedLocked();
                restCompleted = true;
            }
            else
            {
                // If the timer fires early because of operating system clock granularity, rearm for the remaining time.
                var previous = _internalTimer;
                var nextGeneration = ++_restTimerGeneration;
                _internalTimer = new System.Threading.Timer(OnInternalTimerTick, nextGeneration, remaining, Timeout.InfiniteTimeSpan);
                previous?.Dispose();
            }
        }

        if (restStateChanged)
            RestStateChanged?.Invoke(this, EventArgs.Empty);
        if (restCompleted)
            RestCompletedWhileBackground?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Calculates the time-weighted workout progress percentage (0-100), accounting for each
    /// exercise's estimated execution duration and configured rest intervals.
    /// </summary>
    public int CalculateProgressPercentage()
    {
        if (CurrentPlan == null || CurrentPlan.Exercises.Count == 0)
            return 0;

        double totalDurationSeconds = 0;
        double completedDurationSeconds = 0;
        var totalSets = 0;
        var completedSetsCount = 0;

        for (var ei = 0; ei < CurrentPlan.Exercises.Count; ei++)
        {
            ExercisePlan ex = CurrentPlan.Exercises[ei];
            var workDuration = GetEstimatedWorkDurationSeconds(ex);
            var restDuration = Math.Max(0, ex.RestIntervalSeconds);
            var setDuration = workDuration + restDuration;

            totalSets += ex.TotalSetCount;
            totalDurationSeconds += ex.TotalSetCount * setDuration;

            for (var si = 0; si < ex.TotalSetCount; si++)
            {
                if (IsSetCompleted(ei, si))
                {
                    completedSetsCount++;
                    completedDurationSeconds += setDuration;
                }
            }
        }

        if (totalSets == 0 || totalDurationSeconds <= 0)
            return 0;

        if (completedSetsCount == totalSets)
            return 100;

        bool resting;
        int activeRestDuration;
        lock (_restLock)
        {
            resting = _isResting;
            activeRestDuration = _activeRestDurationSeconds;
        }

        // If currently resting, credit the elapsed portion of the active rest interval
        if (resting && activeRestDuration > 0)
        {
            var remainingRest = RestSecondsRemaining;
            if (remainingRest > 0)
            {
                var unelapsed = Math.Min(remainingRest, activeRestDuration);
                completedDurationSeconds = Math.Max(0, completedDurationSeconds - unelapsed);
            }
        }

        var pct = (int)Math.Round((completedDurationSeconds / totalDurationSeconds) * 100.0);
        return Math.Clamp(pct, 0, 99);
    }

    private static double GetEstimatedWorkDurationSeconds(ExercisePlan ex)
    {
        if (ex.LogType == ExerciseLogType.Duration)
            return Math.Max(15, ex.DefaultReps ?? 45);

        if (ex.DefaultReps.HasValue && ex.DefaultReps.Value > 0)
            return Math.Clamp(ex.DefaultReps.Value * 3.5, 20, 60);

        return 40;
    }

    public void Dispose()
    {
        lock (_restLock)
            StopInternalTimerLocked();
    }
}
