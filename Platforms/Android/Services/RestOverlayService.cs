using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Runtime;
using Android.Text;
using Android.Util;
using Android.Views;
using Android.Widget;
using Physiquinator.Core.Data;
using Physiquinator.Core.Formatting;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.UI.Styles;
using AndroidButton = Android.Widget.ImageButton;
using AndroidColor = Android.Graphics.Color;
using AndroidLinearLayout = Android.Widget.LinearLayout;
using AndroidTextButton = Android.Widget.Button;
using AndroidTextView = Android.Widget.TextView;
using AndroidView = Android.Views.View;

namespace Physiquinator.Platforms.Android.Services;

/// <summary>
/// Foreground service that hosts the floating workout overlay, a draggable
/// theme-matched plate. The overlay supports expanded and compact modes.
/// The user hides and restores it through the ongoing workout notification.
/// The service reads live state from <see cref="WorkoutSessionService"/> on
/// a one-second ticker only while the overlay is visible in the background.
/// Foreground workouts incur zero wakeups.
/// </summary>
[Register("physiquinator.RestOverlayService")]
public sealed class RestOverlayService : Service
{
    public const string ExtraEndUtcTicks = "endUtcTicks";
    public const string ExtraRemainingSeconds = "remainingSeconds";
    public const string ExtraTitle = "title";
    public const string ExtraNextExerciseName = "nextExerciseName";
    public const string ExtraNextExerciseIndex = "nextExerciseIndex";
    public const string ExtraNextSetNumber = "nextSetNumber";
    public const string ExtraNextSetKindTotal = "nextSetKindTotal";
    public const string ExtraNextSetIsWarmup = "nextSetIsWarmup";

    private const long TickerIntervalMs = 1000;
    private const string ExpandedPrefKey = "physiquinator_rest_overlay_expanded";

    /// <summary>True while the overlay service is actively running as a foreground service for a workout.</summary>
    public static bool IsRunning { get; private set; }

    /// <summary>True when the user explicitly hid the floating overlay until restored or reopened.</summary>
    public static bool IsOverlayHidden { get; private set; }

    /// <summary>MainActivity pings the service when the app lifecycle changes.
    /// The overlay can show or hide without a polling ticker running in the foreground.</summary>
    public const string ActionForegrounded = "physiquinator.overlay.foregrounded";
    public const string ActionBackgrounded = "physiquinator.overlay.backgrounded";
    public const string ActionShowOverlay = "physiquinator.overlay.show";

    private IWindowManager? _windowManager;
    private AndroidView? _overlayView;
    private WindowManagerLayoutParams? _layoutParams;
    private Handler? _handler;
    private System.Action? _tickAction;
    private bool _tickerRunning;
    private bool _dismissed;
    private bool _wasForeground = true;
    private bool _stopping;
    private ScreenStateReceiver? _screenReceiver;
    private bool _isScreenInteractive = true;

    private bool _isExpanded = true;
    private bool _snappedRight = true;
    private int _savedY = -1;
    private string? _builtThemeId;
    private bool _builtExpanded;

    // References for the shared header and the expanded layout
    private AndroidView? _statusDot;
    private AndroidTextView? _kickerText;
    private AndroidView? _restingSection;
    private AndroidTextView? _timerText;
    private AndroidView? _edgeTrack;
    private AndroidView? _edgeFill;
    private AndroidTextView? _upNextBadge;
    private AndroidTextView? _upNextSetBadge;
    private AndroidTextView? _upNextExerciseText;
    private AndroidTextView? _upNextPreviewText;
    private AndroidTextView? _upNextRestText;
    private AndroidView? _upNextMetaSpacer;
    private AndroidView? _betweenSetsSection;
    private AndroidTextView? _readySetBadge;
    private AndroidTextView? _readyRestHintText;
    private AndroidTextView? _readyExerciseText;
    private AndroidTextView? _durationTargetChip;
    private AndroidView? _stepperRow;
    private AndroidTextView? _weightHeaderLabel;
    private AndroidTextView? _weightValue;
    private AndroidTextView? _repsValue;
    private AndroidView? _completeSection;
    private AndroidView? _restingActionsRow;
    private AndroidView? _readyActionsRow;
    private AndroidTextButton? _restAddTimeButton;
    private AndroidTextButton? _readyAddTimeButton;

    // Compact UI references
    private AndroidTextView? _compactPrimaryText;
    private AndroidTextView? _compactSubText;
    private AndroidButton? _compactQuickActionBtn;
    private AndroidView? _compactEdgeTrack;
    private AndroidView? _compactEdgeFill;
    private bool _compactQuickIsLog;

    // Current weight, stored in kg, and the reps being edited in the overlay
    private double _currentWeightKg;
    private int _currentReps = 10;
    private int _trackedExerciseIndex = -1;
    private int _trackedSetIndex = -1;
    private ExerciseLogType _currentLogType = ExerciseLogType.WeightAndReps;
    private bool _userEditedCurrentSet;

    private Typeface? _departureMono;

    private sealed record OverlayTheme(
        string ThemeId,
        bool IsDark,
        AndroidColor Paper,
        AndroidColor Chip,
        AndroidColor ChipWell,
        AndroidColor Ink,
        AndroidColor Stone,
        AndroidColor Hairline,
        AndroidColor HairlineStrong,
        AndroidColor Border,
        AndroidColor Shadow,
        AndroidColor Bevel,
        AndroidColor VoltFill,
        AndroidColor VoltFg,
        AndroidColor TimerNormal,
        AndroidColor Yellow,
        AndroidColor Cyan,
        AndroidColor Purple,
        AndroidColor Success,
        AndroidColor Magenta,
        AndroidColor Error,
        AndroidColor FillBlue,
        AndroidColor FillCyan,
        AndroidColor FillPurple,
        AndroidColor FillGreen,
        AndroidColor FillAmber,
        AndroidColor OnFill);

    public override void OnCreate()
    {
        base.OnCreate();

        _isExpanded = ReadExpandedPreference();

        try { _departureMono = Typeface.CreateFromAsset(Assets, "fonts/DepartureMono-Regular.ttf"); }
        catch { try { _departureMono = Typeface.CreateFromAsset(Assets, "fonts/outfit-latin.woff2"); } catch { _departureMono = Typeface.Monospace; } }

        _handler = new Handler(Looper.MainLooper!);
        System.Action tick = null!;
        tick = () =>
        {
            try
            {
                UpdateTicker();
            }
            catch (Exception ex)
            {
                // A single bad tick must not kill the reschedule, or the
                // countdown freezes for the rest of the workout.
                System.Diagnostics.Debug.WriteLine($"RestOverlayService ticker failed: {ex}");
            }
            if (_tickerRunning && _isScreenInteractive)
                _handler?.PostDelayed(tick, TickerIntervalMs);
        };
        _tickAction = tick;

        try
        {
            var powerManager = GetSystemService(PowerService) as PowerManager;
            _isScreenInteractive = powerManager?.IsInteractive ?? true;
            _screenReceiver = new ScreenStateReceiver(this);
            var filter = new IntentFilter();
            filter.AddAction(Intent.ActionScreenOff);
            filter.AddAction(Intent.ActionScreenOn);
            RegisterReceiver(_screenReceiver, filter);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RestOverlayService screen receiver registration failed: {ex}");
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action is ActionForegrounded or ActionBackgrounded or ActionShowOverlay)
        {
            WorkoutSessionService? session = ResolveSession();
            if (intent.Action == ActionShowOverlay)
            {
                if (session?.CurrentPlan == null)
                {
                    StopForegroundAndSelf();
                    return StartCommandResult.NotSticky;
                }

                EnsureForegroundStarted(ReadSessionState());
                IsRunning = true;
                _dismissed = false;
                IsOverlayHidden = false;
                _wasForeground = MainActivity.IsInForeground;
                RefreshOngoingNotification();
                UpdateOverlayVisibility();
                return StartCommandResult.NotSticky;
            }

            if (!IsRunning || session?.CurrentPlan == null)
            {
                RemoveOverlayView();
                IsRunning = false;
                IsOverlayHidden = false;
                StopSelf();
                return StartCommandResult.NotSticky;
            }

            UpdateOverlayVisibility();
            return StartCommandResult.NotSticky;
        }

        WorkoutTimerState state = intent != null ? ReadState(intent) : ReadSessionState();

        WorkoutSessionService? workoutSession = ResolveSession();
        if (workoutSession?.CurrentPlan == null && string.IsNullOrEmpty(state.PlanName))
        {
            IsRunning = false;
            IsOverlayHidden = false;
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        EnsureForegroundStarted(state);
        IsRunning = true;
        UpdateOverlayVisibility();

        return StartCommandResult.NotSticky;
    }

    private void EnsureForegroundStarted(WorkoutTimerState state)
    {
        var addSeconds = ResolveSettings()?.AddTimeSeconds ?? RestAlertSettingsService.DefaultAddTimeSeconds;
        Notification notification = AndroidRestNotificationService.BuildWorkoutNotification(this, state, addSeconds);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake)
            StartForeground(AndroidRestNotificationService.OngoingRestNotificationId, notification, ForegroundService.TypeSpecialUse);
        else
            StartForeground(AndroidRestNotificationService.OngoingRestNotificationId, notification);
    }

    private void StopForegroundAndSelf()
    {
        RemoveOverlayView();
        IsRunning = false;
        IsOverlayHidden = false;
        StopSelf();
    }

    public override void OnDestroy()
    {
        _stopping = true;
        IsRunning = false;
        IsOverlayHidden = false;
        StopTicker();
        _handler = null;

        if (_screenReceiver != null)
        {
            try { UnregisterReceiver(_screenReceiver); } catch { }
            _screenReceiver = null;
        }

        RemoveOverlayView();

        base.OnDestroy();
    }

    public override IBinder? OnBind(Intent? intent) => null;

    private void StartTicker()
    {
        if (_tickerRunning || _stopping || !_isScreenInteractive)
            return;

        _tickerRunning = true;
        _handler?.Post(_tickAction!);
    }

    private void StopTicker()
    {
        if (!_tickerRunning)
            return;

        _tickerRunning = false;
        _handler?.RemoveCallbacks(_tickAction!);
    }

    private void OnScreenOff()
    {
        _isScreenInteractive = false;
        StopTicker();
    }

    private void OnScreenOn()
    {
        _isScreenInteractive = true;
        if (_overlayView != null && !_dismissed && !MainActivity.IsInForeground)
        {
            try { UpdateTicker(); } catch { }
            StartTicker();
        }
    }

    private sealed class ScreenStateReceiver(RestOverlayService service) : BroadcastReceiver
    {
        private readonly WeakReference<RestOverlayService> _serviceRef = new(service);

        public override void OnReceive(Context? context, Intent? intent)
        {
            if (!_serviceRef.TryGetTarget(out var service) || service._stopping)
                return;

            if (intent?.Action == Intent.ActionScreenOff)
                service.OnScreenOff();
            else if (intent?.Action == Intent.ActionScreenOn)
                service.OnScreenOn();
        }
    }

    /// <summary>Shows the overlay only while the app is in the background and not hidden by the user.</summary>
    private void UpdateOverlayVisibility()
    {
        if (_stopping)
            return;

        WorkoutSessionService? session = ResolveSession();
        if (session?.CurrentPlan == null)
        {
            StopForegroundAndSelf();
            return;
        }

        var foreground = MainActivity.IsInForeground;
        if (foreground)
        {
            if (!_wasForeground && _dismissed)
            {
                _dismissed = false;
                IsOverlayHidden = false;
                RefreshOngoingNotification();
            }

            _wasForeground = true;
            RemoveOverlayView();
        }
        else
        {
            _wasForeground = false;
            if (_dismissed)
                return;

            if (_overlayView != null)
            {
                var currentTheme = ResolveEffectiveThemeId(this);
                if (!string.Equals(_builtThemeId, currentTheme, StringComparison.Ordinal))
                    RebuildOverlay();
                return;
            }

            if (Settings.CanDrawOverlays(this))
                ShowOverlay();
        }
    }

    private void RemoveOverlayView()
    {
        StopTicker();

        if (_overlayView == null)
            return;

        if (_layoutParams != null)
            _savedY = _layoutParams.Y;

        try
        {
            _windowManager?.RemoveView(_overlayView);
        }
        catch (Exception)
        {
            // View may already be detached
        }

        _overlayView = null;
        ClearViewReferences();
    }

    private void ClearViewReferences()
    {
        _statusDot = null;
        _kickerText = null;
        _restingSection = null;
        _timerText = null;
        _edgeTrack = null;
        _edgeFill = null;
        _upNextBadge = null;
        _upNextSetBadge = null;
        _upNextExerciseText = null;
        _upNextPreviewText = null;
        _upNextRestText = null;
        _upNextMetaSpacer = null;
        _betweenSetsSection = null;
        _readySetBadge = null;
        _readyRestHintText = null;
        _readyExerciseText = null;
        _durationTargetChip = null;
        _stepperRow = null;
        _weightHeaderLabel = null;
        _weightValue = null;
        _repsValue = null;
        _completeSection = null;
        _restingActionsRow = null;
        _readyActionsRow = null;
        _restAddTimeButton = null;
        _readyAddTimeButton = null;

        _compactPrimaryText = null;
        _compactSubText = null;
        _compactQuickActionBtn = null;
        _compactEdgeTrack = null;
        _compactEdgeFill = null;
    }

    private Typeface MonoFont() => _departureMono ?? Typeface.Monospace!;

    private void RebuildOverlay()
    {
        if (_stopping || _dismissed || MainActivity.IsInForeground)
            return;

        RemoveOverlayView();
        if (Settings.CanDrawOverlays(this))
            ShowOverlay();
    }

    private void ShowOverlay()
    {
        if (_overlayView != null)
            return;

        WorkoutSessionService? session = ResolveSession();
        if (session?.CurrentPlan == null)
        {
            StopForegroundAndSelf();
            return;
        }

        try
        {
            _windowManager = GetSystemService(Context.WindowService)?.JavaCast<IWindowManager>();
            OverlayTheme theme = ResolveTheme(this);
            var addSeconds = ResolveSettings()?.AddTimeSeconds ?? RestAlertSettingsService.DefaultAddTimeSeconds;

            _builtThemeId = theme.ThemeId;
            _builtExpanded = _isExpanded;

            AndroidView rootContainer = _isExpanded
                ? BuildExpandedView(theme, addSeconds)
                : BuildCompactView(theme);

            rootContainer.SetOnTouchListener(new OverlayDragListener(this));

            var screenW = ScreenWidth;
            var margin = Dp(12);
            int layoutWidth;
            int initialX;

            if (_isExpanded)
            {
                layoutWidth = Math.Min(screenW - Dp(24), Dp(364));
                initialX = Math.Max(0, (screenW - layoutWidth) / 2);
            }
            else
            {
                layoutWidth = WindowManagerLayoutParams.WrapContent;
                rootContainer.Measure(
                    AndroidView.MeasureSpec.MakeMeasureSpec(screenW - Dp(24), MeasureSpecMode.AtMost),
                    AndroidView.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));
                var measuredW = rootContainer.MeasuredWidth;
                initialX = _snappedRight
                    ? Math.Max(margin, screenW - measuredW - margin)
                    : margin;
            }

            var initialY = _savedY >= 0 ? _savedY : StatusBarHeight + Dp(8);
            var measuredH = MeasureViewHeight(
                rootContainer,
                _isExpanded ? layoutWidth : screenW - Dp(24),
                _isExpanded ? MeasureSpecMode.Exactly : MeasureSpecMode.AtMost);
            initialY = ClampY(initialY, measuredH);

            _layoutParams = new WindowManagerLayoutParams(
                layoutWidth,
                WindowManagerLayoutParams.WrapContent,
                WindowManagerTypes.ApplicationOverlay,
                WindowManagerFlags.NotFocusable | WindowManagerFlags.LayoutInScreen,
                Format.Translucent)
            {
                Gravity = GravityFlags.Top | GravityFlags.Start,
                X = initialX,
                Y = initialY
            };

            _windowManager?.AddView(rootContainer, _layoutParams);
            _overlayView = rootContainer;

            try { UpdateTicker(); } catch { }

            StartTicker();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RestOverlayService overlay failed: {ex}");
            IsRunning = false;
            StopSelf();
        }
    }

    private AndroidView BuildExpandedView(OverlayTheme theme, int addSeconds)
    {
        var shadowOffset = Dp(5);
        var shadowContainer = new FrameLayout(this)
        {
            Background = CreatePlateBackground(theme.Chip, theme.Border, theme.Shadow, borderDp: 2, shadowDp: 5, bevel: theme.Bevel)
        };
        shadowContainer.SetPadding(Dp(2), Dp(2), shadowOffset + Dp(2), shadowOffset + Dp(2));

        var card = new AndroidLinearLayout(this) { Orientation = Orientation.Vertical };

        // Header bar: solid FillBlue title band matching dialogs, with square status dot, kicker, and machined icon buttons.
        var headerBar = new AndroidLinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            Background = CreateHeaderBarBackground(theme)
        };
        headerBar.SetGravity(GravityFlags.CenterVertical);
        headerBar.SetPadding(Dp(10), Dp(7), Dp(8), Dp(8));

        _statusDot = new AndroidView(this)
        {
            Background = CreateSquareDotBackground(theme.VoltFill, theme.Border)
        };
        headerBar.AddView(_statusDot, new LinearLayout.LayoutParams(Dp(10), Dp(10))
        {
            RightMargin = Dp(8),
            Gravity = GravityFlags.CenterVertical
        });

        _kickerText = CreateMonoText(11, TypefaceStyle.Bold, theme.OnFill, letterSpacing: 0.10f);
        _kickerText.SetAllCaps(true);
        _kickerText.SetMaxLines(1);
        _kickerText.Ellipsize = TextUtils.TruncateAt.End;
        headerBar.AddView(_kickerText, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1f));

        AndroidButton openBtn = CreateHeaderIconButton(Resource.Drawable.ic_overlay_open, "Open Physiquinator", theme, OnOpenAppClicked);
        AndroidButton collapseBtn = CreateHeaderIconButton(Resource.Drawable.ic_overlay_collapse, "Collapse overlay", theme, OnToggleExpandClicked);
        AndroidButton hideBtn = CreateHeaderIconButton(Resource.Drawable.ic_overlay_hide, "Hide overlay", theme, OnHideClicked);

        headerBar.AddView(openBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { LeftMargin = Dp(6) });
        headerBar.AddView(collapseBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { LeftMargin = Dp(6) });
        headerBar.AddView(hideBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { LeftMargin = Dp(6) });

        card.AddView(headerBar, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        // Body
        var body = new AndroidLinearLayout(this) { Orientation = Orientation.Vertical };
        body.SetPadding(Dp(12), Dp(10), Dp(12), Dp(12));

        // 1) Resting section: Hero timer + Edge progress track + Up Next recessed plate + Action grid
        var resting = new AndroidLinearLayout(this) { Orientation = Orientation.Vertical };
        _restingSection = resting;

        _timerText = CreateMonoText(42, TypefaceStyle.Bold, theme.TimerNormal, letterSpacing: 0.02f);
        _timerText.Gravity = GravityFlags.Center;
        _timerText.Text = "0:00";
        resting.AddView(_timerText, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(6)
        });

        var trackContainer = new FrameLayout(this)
        {
            Background = CreateFlatBoxBackground(theme.ChipWell, theme.Border, strokeDp: 1)
        };
        _edgeTrack = trackContainer;
        _edgeFill = new AndroidView(this) { Background = new ColorDrawable(theme.VoltFill) };
        trackContainer.AddView(_edgeFill, new FrameLayout.LayoutParams(0, FrameLayout.LayoutParams.MatchParent));
        resting.AddView(trackContainer, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, Dp(6))
        {
            BottomMargin = Dp(10)
        });

        // Up Next sub-plate
        var upNextCard = new AndroidLinearLayout(this)
        {
            Orientation = Orientation.Vertical,
            Background = CreateFlatBoxBackground(theme.ChipWell, theme.Border, strokeDp: 2)
        };
        upNextCard.SetPadding(Dp(10), Dp(8), Dp(10), Dp(10));

        var upNextTopRow = new AndroidLinearLayout(this) { Orientation = Orientation.Horizontal };
        upNextTopRow.SetGravity(GravityFlags.CenterVertical);

        _upNextBadge = CreateBadgeText("NEXT", theme.VoltFill, theme.VoltFg, theme.Border, shadowColor: theme.Shadow);
        var upNextSpacer = new AndroidView(this) { LayoutParameters = new LinearLayout.LayoutParams(0, 1, 1f) };
        _upNextSetBadge = CreateBadgeText(
            "SET 1/1",
            theme.FillCyan,
            theme.OnFill,
            theme.Border,
            shadowColor: theme.Shadow);

        upNextTopRow.AddView(_upNextBadge);
        upNextTopRow.AddView(upNextSpacer);
        upNextTopRow.AddView(_upNextSetBadge);
        upNextCard.AddView(upNextTopRow, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        _upNextExerciseText = CreateMonoText(15, TypefaceStyle.Bold, theme.Ink, letterSpacing: 0.01f);
        _upNextExerciseText.SetAllCaps(true);
        _upNextExerciseText.Gravity = GravityFlags.Center;
        _upNextExerciseText.SetMaxLines(2);
        _upNextExerciseText.Ellipsize = TextUtils.TruncateAt.End;
        upNextCard.AddView(_upNextExerciseText, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent)
        {
            TopMargin = Dp(6)
        });

        // Meta row mirrors the in-app Up Next: preview pill paired with the
        // next exercise's rest interval pill.
        var upNextMetaRow = new AndroidLinearLayout(this) { Orientation = Orientation.Horizontal };
        upNextMetaRow.SetGravity(GravityFlags.CenterHorizontal | GravityFlags.CenterVertical);

        _upNextPreviewText = CreateBadgeText(
            string.Empty,
            theme.FillPurple,
            theme.OnFill,
            theme.Border,
            shadowColor: theme.Shadow,
            fontSizeSp: 11);
        _upNextPreviewText.SetPadding(Dp(10), Dp(4), Dp(10), Dp(4));
        upNextMetaRow.AddView(_upNextPreviewText, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));

        _upNextMetaSpacer = new AndroidView(this) { LayoutParameters = new LinearLayout.LayoutParams(Dp(8), 1) };
        upNextMetaRow.AddView(_upNextMetaSpacer);

        _upNextRestText = CreateBadgeText(
            "REST 120S",
            theme.ChipWell,
            theme.Ink,
            theme.HairlineStrong,
            shadowColor: theme.Shadow,
            fontSizeSp: 11);
        _upNextRestText.SetPadding(Dp(10), Dp(4), Dp(10), Dp(4));
        upNextMetaRow.AddView(_upNextRestText, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));

        upNextCard.AddView(upNextMetaRow, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent)
        {
            TopMargin = Dp(6)
        });

        resting.AddView(upNextCard, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(10)
        });

        // 3-column rest action bar with +Ns, Reset, and Skip buttons.
        var restActions = new AndroidLinearLayout(this) { Orientation = Orientation.Horizontal };
        _restingActionsRow = restActions;

        _restAddTimeButton = CreateTintedTextAction(
            FormatAddLabel(addSeconds),
            $"Add {addSeconds} seconds to rest",
            Blend(theme.Cyan, theme.ChipWell, theme.IsDark ? 0.16f : 0.14f),
            Blend(theme.Cyan, theme.Border, 0.65f),
            theme.Cyan,
            theme.Shadow,
            OnAddClicked);

        AndroidButton restResetBtn = CreateTintedIconAction(
            Resource.Drawable.ic_timer_reset,
            "Reset rest timer",
            Blend(theme.Yellow, theme.ChipWell, theme.IsDark ? 0.16f : 0.14f),
            Blend(theme.Yellow, theme.Border, 0.65f),
            theme.Yellow,
            theme.Shadow,
            OnResetClicked);

        AndroidButton restSkipBtn = CreateTintedIconAction(
            Resource.Drawable.ic_timer_skip,
            "Skip rest timer",
            Blend(theme.Success, theme.ChipWell, theme.IsDark ? 0.16f : 0.14f),
            Blend(theme.Success, theme.Border, 0.65f),
            theme.Success,
            theme.Shadow,
            OnSkipClicked);

        restActions.AddView(_restAddTimeButton, new LinearLayout.LayoutParams(0, Dp(44), 1f) { RightMargin = Dp(8) });
        restActions.AddView(restResetBtn, new LinearLayout.LayoutParams(0, Dp(44), 1f) { RightMargin = Dp(8) });
        restActions.AddView(restSkipBtn, new LinearLayout.LayoutParams(0, Dp(44), 1f));
        resting.AddView(restActions, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        body.AddView(resting, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        // 2) Between-sets section: Set badge + Rest hint + Exercise name + Steppers / Duration chip + Action bar
        var ready = new AndroidLinearLayout(this) { Orientation = Orientation.Vertical };
        _betweenSetsSection = ready;

        var readyMetaRow = new AndroidLinearLayout(this) { Orientation = Orientation.Horizontal };
        readyMetaRow.SetGravity(GravityFlags.CenterVertical);

        _readySetBadge = CreateBadgeText(
            "SET 1/1",
            theme.FillCyan,
            theme.OnFill,
            theme.Border,
            shadowColor: theme.Shadow);
        var readySpacer = new AndroidView(this) { LayoutParameters = new LinearLayout.LayoutParams(0, 1, 1f) };
        _readyRestHintText = CreateMonoText(10, TypefaceStyle.Bold, theme.Stone, letterSpacing: 0.10f);
        _readyRestHintText.SetAllCaps(true);

        readyMetaRow.AddView(_readySetBadge);
        readyMetaRow.AddView(readySpacer);
        readyMetaRow.AddView(_readyRestHintText);
        ready.AddView(readyMetaRow, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        _readyExerciseText = CreateMonoText(16, TypefaceStyle.Bold, theme.Ink, letterSpacing: 0.01f);
        _readyExerciseText.SetAllCaps(true);
        _readyExerciseText.SetMaxLines(2);
        _readyExerciseText.Ellipsize = TextUtils.TruncateAt.End;
        ready.AddView(_readyExerciseText, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent)
        {
            TopMargin = Dp(6),
            BottomMargin = Dp(8)
        });

        _durationTargetChip = CreateBadgeText(
            string.Empty,
            theme.FillPurple,
            theme.OnFill,
            theme.Border,
            shadowColor: theme.Shadow,
            fontSizeSp: 12);
        _durationTargetChip.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        ready.AddView(_durationTargetChip, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(10)
        });

        _stepperRow = CreateStepperRow(theme);
        ready.AddView(_stepperRow, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(10)
        });

        var readyActions = new AndroidLinearLayout(this) { Orientation = Orientation.Horizontal };
        _readyActionsRow = readyActions;

        _readyAddTimeButton = CreateTintedTextAction(
            FormatAddLabel(addSeconds),
            $"Start {addSeconds}s rest",
            Blend(theme.Cyan, theme.ChipWell, theme.IsDark ? 0.16f : 0.14f),
            Blend(theme.Cyan, theme.Border, 0.65f),
            theme.Cyan,
            theme.Shadow,
            OnAddClicked);

        AndroidButton readyResetBtn = CreateTintedIconAction(
            Resource.Drawable.ic_timer_reset,
            "Restart exercise rest timer",
            Blend(theme.Yellow, theme.ChipWell, theme.IsDark ? 0.16f : 0.14f),
            Blend(theme.Yellow, theme.Border, 0.65f),
            theme.Yellow,
            theme.Shadow,
            OnResetClicked);

        AndroidLinearLayout logSetBtn = CreatePrimaryLogSetButton(theme);

        readyActions.AddView(_readyAddTimeButton, new LinearLayout.LayoutParams(Dp(68), Dp(44)) { RightMargin = Dp(8) });
        readyActions.AddView(readyResetBtn, new LinearLayout.LayoutParams(Dp(46), Dp(44)) { RightMargin = Dp(8) });
        readyActions.AddView(logSetBtn, new LinearLayout.LayoutParams(0, Dp(44), 1f));
        ready.AddView(readyActions, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        body.AddView(ready, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        // 3) Workout complete section
        var complete = new AndroidLinearLayout(this) { Orientation = Orientation.Vertical };
        _completeSection = complete;

        AndroidTextView completeBadge = CreateBadgeText(
            "ALL DONE",
            theme.FillGreen,
            theme.OnFill,
            theme.Border,
            shadowColor: theme.Shadow,
            fontSizeSp: 11);
        completeBadge.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        complete.AddView(completeBadge, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent)
        {
            Gravity = GravityFlags.CenterHorizontal,
            BottomMargin = Dp(10)
        });

        AndroidTextButton openSummaryBtn = CreateTintedTextAction(
            "SUMMARY",
            "Open Physiquinator to finish workout",
            theme.VoltFill,
            theme.Border,
            theme.VoltFg,
            theme.Shadow,
            (_, _) => OpenApp());
        complete.AddView(openSummaryBtn, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, Dp(44)));

        body.AddView(complete, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        card.AddView(body, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));
        shadowContainer.AddView(card, new FrameLayout.LayoutParams(FrameLayout.LayoutParams.MatchParent, FrameLayout.LayoutParams.WrapContent));

        return shadowContainer;
    }

    private AndroidView BuildCompactView(OverlayTheme theme)
    {
        var shadowOffset = Dp(4);
        var shadowContainer = new FrameLayout(this)
        {
            Background = CreatePlateBackground(theme.Chip, theme.Border, theme.Shadow, borderDp: 2, shadowDp: 4, bevel: theme.Bevel)
        };
        shadowContainer.SetPadding(Dp(2), Dp(2), shadowOffset + Dp(2), shadowOffset + Dp(2));

        var outer = new AndroidLinearLayout(this) { Orientation = Orientation.Vertical };

        var row = new AndroidLinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(Dp(10), Dp(7), Dp(8), Dp(7));

        _statusDot = new AndroidView(this)
        {
            Background = CreateSquareDotBackground(theme.VoltFill, theme.Ink)
        };
        row.AddView(_statusDot, new LinearLayout.LayoutParams(Dp(9), Dp(9))
        {
            RightMargin = Dp(8),
            Gravity = GravityFlags.CenterVertical
        });

        var textCol = new AndroidLinearLayout(this) { Orientation = Orientation.Vertical };
        textCol.SetGravity(GravityFlags.CenterVertical);

        _compactPrimaryText = CreateMonoText(18, TypefaceStyle.Bold, theme.TimerNormal, letterSpacing: 0.01f);
        _compactPrimaryText.SetMaxLines(1);
        _compactPrimaryText.Ellipsize = TextUtils.TruncateAt.End;
        textCol.AddView(_compactPrimaryText);

        _compactSubText = CreateMonoText(10, TypefaceStyle.Bold, theme.Stone, letterSpacing: 0.08f);
        _compactSubText.SetAllCaps(true);
        _compactSubText.SetMaxLines(1);
        _compactSubText.Ellipsize = TextUtils.TruncateAt.End;
        _compactSubText.SetMaxWidth(Dp(156));
        textCol.AddView(_compactSubText);

        row.AddView(textCol, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent)
        {
            RightMargin = Dp(10)
        });

        _compactQuickActionBtn = new AndroidButton(this);
        _compactQuickActionBtn.SetScaleType(ImageView.ScaleType.FitCenter);
        _compactQuickActionBtn.SetPadding(Dp(8), Dp(8), Dp(8), Dp(8));
        _compactQuickActionBtn.Click += (s, e) =>
        {
            try
            {
                if (_compactQuickIsLog)
                    OnLogSetClicked(s, e);
                else
                    OnSkipClicked(s, e);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"RestOverlayService compact action failed: {ex}"); }
        };
        ApplyCompactQuickStyle(theme, isLog: false);
        row.AddView(_compactQuickActionBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { RightMargin = Dp(6) });

        AndroidButton expandBtn = CreateHeaderIconButton(Resource.Drawable.ic_overlay_expand, "Expand overlay", theme, OnToggleExpandClicked);
        AndroidButton hideBtn = CreateHeaderIconButton(Resource.Drawable.ic_overlay_hide, "Hide overlay", theme, OnHideClicked);
        row.AddView(expandBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)) { RightMargin = Dp(6) });
        row.AddView(hideBtn, new LinearLayout.LayoutParams(Dp(34), Dp(34)));

        outer.AddView(row, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent));

        var trackContainer = new FrameLayout(this)
        {
            Background = new ColorDrawable(theme.ChipWell)
        };
        _compactEdgeTrack = trackContainer;
        _compactEdgeFill = new AndroidView(this) { Background = new ColorDrawable(theme.VoltFill) };
        trackContainer.AddView(_compactEdgeFill, new FrameLayout.LayoutParams(0, FrameLayout.LayoutParams.MatchParent));
        outer.AddView(trackContainer, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, Dp(4)));

        shadowContainer.AddView(outer, new FrameLayout.LayoutParams(FrameLayout.LayoutParams.WrapContent, FrameLayout.LayoutParams.WrapContent));
        return shadowContainer;
    }

    private void ApplyCompactQuickStyle(OverlayTheme theme, bool isLog)
    {
        if (_compactQuickActionBtn == null)
            return;

        _compactQuickIsLog = isLog;
        if (isLog)
        {
            _compactQuickActionBtn.SetImageResource(Resource.Drawable.ic_timer_check);
            _compactQuickActionBtn.ContentDescription = "Log set";
            _compactQuickActionBtn.SetColorFilter(theme.VoltFg);
            _compactQuickActionBtn.Background = CreatePlateBackground(theme.VoltFill, theme.Border, theme.Shadow, borderDp: 1, shadowDp: 2);
        }
        else
        {
            _compactQuickActionBtn.SetImageResource(Resource.Drawable.ic_timer_skip);
            _compactQuickActionBtn.ContentDescription = "Skip rest timer";
            _compactQuickActionBtn.SetColorFilter(theme.Success);
            _compactQuickActionBtn.Background = CreatePlateBackground(
                Blend(theme.Success, theme.ChipWell, theme.IsDark ? 0.16f : 0.14f),
                Blend(theme.Success, theme.Border, 0.65f),
                theme.Shadow,
                borderDp: 1,
                shadowDp: 2);
        }
        _compactQuickActionBtn.SetPadding(Dp(7), Dp(7), Dp(7) + Dp(2), Dp(7) + Dp(2));
    }

    private AndroidLinearLayout CreateStepperRow(OverlayTheme theme)
    {
        var row = new AndroidLinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);

        // Weight column
        var weightCol = new AndroidLinearLayout(this) { Orientation = Orientation.Vertical };
        _weightHeaderLabel = CreateMonoText(10, TypefaceStyle.Bold, theme.Stone, letterSpacing: 0.10f);
        _weightHeaderLabel.SetAllCaps(true);
        _weightHeaderLabel.Text = GetUnitSuffix();
        weightCol.AddView(_weightHeaderLabel, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(4)
        });

        var weightGroup = new AndroidLinearLayout(this) { Orientation = Orientation.Horizontal };
        weightGroup.SetGravity(GravityFlags.CenterVertical);
        AndroidTextButton weightMinus = CreateStepperBtn("−", theme, OnWeightMinus);
        _weightValue = CreateStepperValueView(theme);
        AndroidTextButton weightPlus = CreateStepperBtn("+", theme, OnWeightPlus);

        weightGroup.AddView(weightMinus, new LinearLayout.LayoutParams(Dp(38), Dp(38)) { RightMargin = Dp(3) });
        weightGroup.AddView(_weightValue, new LinearLayout.LayoutParams(0, Dp(38), 1f) { RightMargin = Dp(3) });
        weightGroup.AddView(weightPlus, new LinearLayout.LayoutParams(Dp(38), Dp(38)));
        weightCol.AddView(weightGroup, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        // Reps column
        var repsCol = new AndroidLinearLayout(this) { Orientation = Orientation.Vertical };
        AndroidTextView repsHeader = CreateMonoText(10, TypefaceStyle.Bold, theme.Stone, letterSpacing: 0.10f);
        repsHeader.SetAllCaps(true);
        repsHeader.Text = "REPS";
        repsCol.AddView(repsHeader, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.WrapContent, LinearLayout.LayoutParams.WrapContent)
        {
            BottomMargin = Dp(4)
        });

        var repsGroup = new AndroidLinearLayout(this) { Orientation = Orientation.Horizontal };
        repsGroup.SetGravity(GravityFlags.CenterVertical);
        AndroidTextButton repsMinus = CreateStepperBtn("−", theme, OnRepsMinus);
        _repsValue = CreateStepperValueView(theme);
        AndroidTextButton repsPlus = CreateStepperBtn("+", theme, OnRepsPlus);

        repsGroup.AddView(repsMinus, new LinearLayout.LayoutParams(Dp(38), Dp(38)) { RightMargin = Dp(3) });
        repsGroup.AddView(_repsValue, new LinearLayout.LayoutParams(0, Dp(38), 1f) { RightMargin = Dp(3) });
        repsGroup.AddView(repsPlus, new LinearLayout.LayoutParams(Dp(38), Dp(38)));
        repsCol.AddView(repsGroup, new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MatchParent, LinearLayout.LayoutParams.WrapContent));

        row.AddView(weightCol, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 1.15f) { RightMargin = Dp(10) });
        row.AddView(repsCol, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WrapContent, 0.95f));

        return row;
    }

    private AndroidTextView CreateStepperValueView(OverlayTheme theme)
    {
        var tv = CreateMonoText(14, TypefaceStyle.Bold, theme.Ink, letterSpacing: 0.02f);
        tv.Gravity = GravityFlags.Center;
        tv.SetMaxLines(1);
        tv.Background = CreateFlatBoxBackground(theme.ChipWell, theme.Border, strokeDp: 1);
        tv.SetPadding(Dp(4), Dp(2), Dp(4), Dp(2));
        return tv;
    }

    private AndroidTextButton CreateStepperBtn(string text, OverlayTheme theme, Action onClick)
    {
        var btn = new AndroidTextButton(this) { Text = text };
        btn.SetTextColor(theme.Ink);
        btn.SetTypeface(MonoFont(), TypefaceStyle.Bold);
        btn.SetTextSize(ComplexUnitType.Sp, 17);
        btn.SetAllCaps(false);
        btn.SetPadding(0, 0, Dp(2), Dp(2));
        btn.SetMinWidth(0);
        btn.SetMinHeight(0);
        btn.SetMinimumWidth(0);
        btn.SetMinimumHeight(0);
        btn.Gravity = GravityFlags.Center;
        btn.Background = CreatePlateBackground(theme.ChipWell, theme.Border, theme.Shadow, borderDp: 1, shadowDp: 2);

        btn.Click += (_, _) =>
        {
            try { onClick(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"RestOverlayService stepper failed: {ex}"); }
        };
        return btn;
    }

    private AndroidButton CreateHeaderIconButton(int iconRes, string description, OverlayTheme theme, Action<object?, EventArgs> click)
    {
        var button = new AndroidButton(this)
        {
            ContentDescription = description
        };
        button.SetImageResource(iconRes);
        button.SetScaleType(ImageView.ScaleType.FitCenter);
        button.SetAdjustViewBounds(true);
        button.SetPadding(Dp(7), Dp(7), Dp(7) + Dp(2), Dp(7) + Dp(2));
        button.SetColorFilter(theme.Ink);
        button.Background = CreatePlateBackground(theme.Chip, theme.Border, theme.Shadow, borderDp: 1, shadowDp: 2);

        button.Click += (s, e) =>
        {
            try { click(s, e); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"RestOverlayService header button failed: {ex}"); }
        };
        return button;
    }

    private AndroidButton CreateTintedIconAction(
        int iconRes,
        string description,
        AndroidColor bgColor,
        AndroidColor borderColor,
        AndroidColor iconColor,
        AndroidColor shadowColor,
        Action<object?, EventArgs> click)
    {
        var button = new AndroidButton(this)
        {
            ContentDescription = description
        };
        button.SetImageResource(iconRes);
        button.SetScaleType(ImageView.ScaleType.FitCenter);
        button.SetAdjustViewBounds(true);
        button.SetPadding(Dp(10), Dp(10), Dp(10) + Dp(2), Dp(10) + Dp(2));
        button.SetColorFilter(iconColor);
        button.Background = CreatePlateBackground(bgColor, borderColor, shadowColor, borderDp: 2, shadowDp: 2);

        button.Click += (s, e) =>
        {
            try { click(s, e); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"RestOverlayService action failed: {ex}"); }
        };
        return button;
    }

    private AndroidTextButton CreateTintedTextAction(
        string text,
        string description,
        AndroidColor bgColor,
        AndroidColor borderColor,
        AndroidColor textColor,
        AndroidColor shadowColor,
        Action<object?, EventArgs> click)
    {
        var button = new AndroidTextButton(this)
        {
            Text = text,
            ContentDescription = description
        };
        button.SetTextColor(textColor);
        button.SetTypeface(MonoFont(), TypefaceStyle.Bold);
        button.SetTextSize(ComplexUnitType.Sp, 12);
        button.LetterSpacing = 0.08f;
        button.SetAllCaps(true);
        button.SetSingleLine(true);
        button.SetMaxLines(1);
        button.SetMinWidth(0);
        button.SetMinimumWidth(0);
        button.SetMinHeight(0);
        button.SetMinimumHeight(0);
        button.Gravity = GravityFlags.Center;
        button.SetPadding(Dp(8), Dp(4), Dp(8) + Dp(2), Dp(4) + Dp(2));
        button.Background = CreatePlateBackground(bgColor, borderColor, shadowColor, borderDp: 2, shadowDp: 2);

        button.Click += (s, e) =>
        {
            try { click(s, e); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"RestOverlayService action failed: {ex}"); }
        };
        return button;
    }

    private AndroidLinearLayout CreatePrimaryLogSetButton(OverlayTheme theme)
    {
        var container = new AndroidLinearLayout(this)
        {
            Orientation = Orientation.Horizontal,
            ContentDescription = "Log set",
            Clickable = true,
            Focusable = true,
            Background = CreatePlateBackground(theme.VoltFill, theme.Border, theme.Shadow, borderDp: 2, shadowDp: 3, bevel: theme.Bevel)
        };
        container.SetGravity(GravityFlags.Center);
        container.SetPadding(Dp(10), Dp(4), Dp(10) + Dp(3), Dp(4) + Dp(3));

        var icon = new ImageView(this);
        icon.SetImageResource(Resource.Drawable.ic_timer_check);
        icon.SetColorFilter(theme.VoltFg);
        container.AddView(icon, new LinearLayout.LayoutParams(Dp(18), Dp(18)) { RightMargin = Dp(6) });

        AndroidTextView label = CreateMonoText(12, TypefaceStyle.Bold, theme.VoltFg, letterSpacing: 0.08f);
        label.Text = "LOG";
        label.SetAllCaps(true);
        container.AddView(label);

        container.Click += (s, e) =>
        {
            try { OnLogSetClicked(s, e); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"RestOverlayService log set failed: {ex}"); }
        };
        return container;
    }

    private AndroidTextView CreateMonoText(float sp, TypefaceStyle style, AndroidColor color, float letterSpacing = 0f)
    {
        var tv = new AndroidTextView(this);
        tv.SetTextColor(color);
        tv.SetTypeface(MonoFont(), style);
        tv.SetTextSize(ComplexUnitType.Sp, sp);
        tv.LetterSpacing = letterSpacing;
        return tv;
    }

    private AndroidTextView CreateBadgeText(
        string text,
        AndroidColor bgColor,
        AndroidColor textColor,
        AndroidColor borderColor,
        AndroidColor shadowColor,
        float fontSizeSp = 10)
    {
        var tv = CreateMonoText(fontSizeSp, TypefaceStyle.Bold, textColor, letterSpacing: 0.10f);
        tv.Text = text;
        tv.SetAllCaps(true);
        tv.SetMaxLines(1);
        tv.Gravity = GravityFlags.Center;
        tv.SetPadding(Dp(8), Dp(3), Dp(8) + Dp(2), Dp(3) + Dp(2));
        tv.Background = CreatePlateBackground(bgColor, borderColor, shadowColor, borderDp: 1, shadowDp: 2);
        return tv;
    }

    private void OnWeightMinus()
    {
        _userEditedCurrentSet = true;
        WeightUnit unit = GetWeightUnit();
        var step = unit == WeightUnit.Pounds ? 5.0 : 2.5;
        var display = ExerciseWeightFormatter.ToDisplay(_currentWeightKg, unit);
        var minDisplay = _currentLogType == ExerciseLogType.BodyweightReps
            ? (unit == WeightUnit.Pounds ? -440.0 : -200.0)
            : 0.0;
        var nextDisplay = Math.Max(minDisplay, Math.Round((display - step) / step) * step);
        _currentWeightKg = ExerciseWeightFormatter.ToKg(nextDisplay, unit);
        UpdateStepperDisplay();
    }

    private void OnWeightPlus()
    {
        _userEditedCurrentSet = true;
        WeightUnit unit = GetWeightUnit();
        var step = unit == WeightUnit.Pounds ? 5.0 : 2.5;
        var display = ExerciseWeightFormatter.ToDisplay(_currentWeightKg, unit);
        var nextDisplay = Math.Round((display + step) / step) * step;
        _currentWeightKg = ExerciseWeightFormatter.ToKg(nextDisplay, unit);
        UpdateStepperDisplay();
    }

    private void OnRepsMinus()
    {
        _userEditedCurrentSet = true;
        _currentReps = Math.Max(1, _currentReps - 1);
        UpdateStepperDisplay();
    }

    private void OnRepsPlus()
    {
        _userEditedCurrentSet = true;
        _currentReps++;
        UpdateStepperDisplay();
    }

    private void UpdateStepperDisplay()
    {
        WeightUnit unit = GetWeightUnit();
        var unitSuffix = GetUnitSuffix(unit);
        _weightHeaderLabel?.Text = _currentLogType == ExerciseLogType.BodyweightReps && IsBodyweightOnly(_currentWeightKg)
            ? "BW"
            : unitSuffix;

        if (_currentLogType == ExerciseLogType.BodyweightReps)
        {
            if (IsBodyweightOnly(_currentWeightKg))
            {
                _weightValue?.Text = "BW";
            }
            else
            {
                var abs = Math.Abs(_currentWeightKg);
                var formatted = ExerciseWeightFormatter.FormatWeight(abs, unit);
                _weightValue?.Text = _currentWeightKg > 0 ? $"+{formatted}" : $"-{formatted}";
            }
        }
        else
        {
            _weightValue?.Text = ExerciseWeightFormatter.FormatWeight(_currentWeightKg, unit);
        }

        _repsValue?.Text = $"{_currentReps}";
    }

    private static bool IsBodyweightOnly(double weightKg) =>
        ExerciseWeightFormatter.IsBodyweightOnly(weightKg);

    private void OnToggleExpandClicked(object? sender, EventArgs e)
    {
        _isExpanded = !_isExpanded;
        SaveExpandedPreference(_isExpanded);
        RebuildOverlay();
    }

    private void OnOpenAppClicked(object? sender, EventArgs e) => OpenApp();

    private void OnHideClicked(object? sender, EventArgs e)
    {
        _dismissed = true;
        IsOverlayHidden = true;
        RemoveOverlayView();
        RefreshOngoingNotification();
    }

    private static void OnAddClicked(object? sender, EventArgs e)
    {
        WorkoutSessionService? session = ResolveSession();
        if (session == null)
            return;

        var addSeconds = ResolveSettings()?.AddTimeSeconds ?? RestAlertSettingsService.DefaultAddTimeSeconds;

        if (session.IsResting)
        {
            session.AddRestSeconds(addSeconds);
        }
        else if (addSeconds > 0)
        {
            session.StartRest(addSeconds);
        }
    }

    private void OnLogSetClicked(object? sender, EventArgs e)
    {
        WorkoutQuickActionService? quickAction = ResolveQuickAction();
        if (quickAction == null)
            return;

        double? weight = _currentWeightKg;
        int? reps = _currentLogType != ExerciseLogType.Duration ? _currentReps : null;
        _ = LogSetAsync(quickAction, weight, reps);
    }

    private static async Task LogSetAsync(WorkoutQuickActionService quickAction, double? weightKg, int? reps)
    {
        try
        {
            QuickActionResult result = weightKg != null || reps != null
                ? await quickAction.LogNextSetAsync(weightKg, reps)
                : await quickAction.LogNextSetAsync();

            if (result.Status == QuickActionStatus.NothingToLog)
                return;

            if (result.Status == QuickActionStatus.WorkoutCompleted)
            {
                var vibration = IPlatformApplication.Current?.Services.GetService(typeof(IVibrationService)) as IVibrationService;
                vibration?.Vibrate(TimeSpan.FromMilliseconds(800));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RestOverlayService log set failed: {ex}");
        }
    }

    private static void OnSkipClicked(object? sender, EventArgs e)
    {
        WorkoutSessionService? session = ResolveSession();
        session?.SkipRest();
    }

    private static void OnResetClicked(object? sender, EventArgs e)
    {
        WorkoutSessionService? session = ResolveSession();
        if (session == null)
            return;

        var baseRest = GetExerciseRestSeconds(session);
        if (baseRest > 0)
            session.StartRest(baseRest);
    }

    private static int GetExerciseRestSeconds(WorkoutSessionService session)
    {
        WorkoutPlan? plan = session.CurrentPlan;
        if (plan == null) return 0;
        var idx = session.GetUpNextExerciseIndex();
        if (idx < 0 || idx >= plan.Exercises.Count) return 0;
        return plan.Exercises[idx].RestIntervalSeconds;
    }

    private void RefreshOngoingNotification()
    {
        try
        {
            WorkoutSessionService? session = ResolveSession();
            if (session?.CurrentPlan == null)
                return;

            var nm = GetSystemService(NotificationService) as NotificationManager;
            if (nm == null)
                return;

            var addSeconds = ResolveSettings()?.AddTimeSeconds ?? RestAlertSettingsService.DefaultAddTimeSeconds;
            Notification notification = AndroidRestNotificationService.BuildWorkoutNotification(this, ReadSessionState(), addSeconds);
            nm.Notify(AndroidRestNotificationService.OngoingRestNotificationId, notification);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RestOverlayService notification refresh failed: {ex}");
        }
    }

    private void OpenApp()
    {
        try
        {
            Intent? launch = PackageManager!.GetLaunchIntentForPackage(PackageName!);
            if (launch == null)
                return;

            launch.AddFlags(ActivityFlags.SingleTop);
            StartActivity(launch);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RestOverlayService open app failed: {ex}");
        }
    }

    private void UpdateTicker()
    {
        if (_stopping)
            return;

        WorkoutSessionService? session = ResolveSession();
        if (session == null || session.CurrentPlan == null)
        {
            StopForegroundAndSelf();
            return;
        }

        if (_overlayView == null)
            return;

        var currentThemeId = ResolveEffectiveThemeId(this);
        if (!string.Equals(_builtThemeId, currentThemeId, StringComparison.Ordinal) || _builtExpanded != _isExpanded)
        {
            RebuildOverlay();
            return;
        }

        WorkoutPlan plan = session.CurrentPlan;
        var exerciseIndex = session.GetUpNextExerciseIndex();
        string? nextExerciseName = null;
        int? nextSetIndex = null;
        int? nextSetTotal = null;
        int warmupCount = 0;
        int restIntervalSeconds = 0;
        ExerciseLogType logType = ExerciseLogType.WeightAndReps;

        if (exerciseIndex >= 0 && exerciseIndex < plan.Exercises.Count)
        {
            ExercisePlan exercise = plan.Exercises[exerciseIndex];
            nextExerciseName = exercise.Name;
            nextSetTotal = exercise.TotalSetCount;
            warmupCount = exercise.WarmupSetCount;
            restIntervalSeconds = exercise.RestIntervalSeconds;
            logType = exercise.LogType;
            var defaultWeight = exercise.DefaultWeightKg ?? 0;
            var defaultReps = exercise.DefaultReps ?? 10;
            var setIndex = session.GetFirstUncompletedSetIndex(exerciseIndex);
            nextSetIndex = setIndex >= 0 ? setIndex + 1 : null;

            if (exerciseIndex != _trackedExerciseIndex || setIndex != _trackedSetIndex)
            {
                _trackedExerciseIndex = exerciseIndex;
                _trackedSetIndex = setIndex;
                _userEditedCurrentSet = false;
                _currentWeightKg = defaultWeight;
                _currentReps = defaultReps;
                _currentLogType = logType;
                UpdateStepperDisplay();
                _ = SeedFromHistoryAsync(plan, exercise, exerciseIndex, setIndex);
            }
        }
        else
        {
            _trackedExerciseIndex = -1;
            _trackedSetIndex = -1;
            _userEditedCurrentSet = false;
        }

        OverlayTheme theme = ResolveTheme(this);
        if (_isExpanded)
            UpdateExpandedUi(session, theme, nextExerciseName, nextSetIndex, nextSetTotal, warmupCount, restIntervalSeconds, logType);
        else
            UpdateCompactUi(session, theme, nextExerciseName, nextSetIndex, nextSetTotal, warmupCount);
    }

    private async Task SeedFromHistoryAsync(WorkoutPlan plan, ExercisePlan exercise, int exerciseIndex, int setIndex)
    {
        if (setIndex < 0)
            return;

        try
        {
            if (IPlatformApplication.Current?.Services.GetService(typeof(WorkoutHistoryRepository)) is not WorkoutHistoryRepository history)
                return;

            WorkoutSessionLogEntity? open = await history.GetInProgressSessionForPlanAsync(plan.Id);
            double? seededWeight = null;
            int? seededReps = null;

            IReadOnlyDictionary<string, IReadOnlyDictionary<int, LastSetMetrics>> lastCompleted =
                await history.GetLastCompletedSessionSetMetricsByExerciseAsync(plan, open?.Id);
            if (lastCompleted.TryGetValue(exercise.Name, out IReadOnlyDictionary<int, LastSetMetrics>? bySet)
                && bySet.TryGetValue(setIndex, out LastSetMetrics? historyMetrics))
            {
                seededWeight = historyMetrics.WeightKg;
                seededReps = historyMetrics.Reps;
            }
            else if (open != null)
            {
                IReadOnlyList<WorkoutSetLogEntity> openSets = await history.GetSetsForSessionAsync(open.Id);
                WorkoutSetLogEntity? lastSameExercise = openSets.LastOrDefault(s => s.ExerciseIndex == exerciseIndex);
                if (lastSameExercise != null)
                {
                    seededWeight = lastSameExercise.WeightKg;
                    seededReps = lastSameExercise.Reps;
                }
            }

            if (seededWeight == null && seededReps == null)
                return;

            _handler?.Post(() =>
            {
                if (_stopping || _userEditedCurrentSet || _trackedExerciseIndex != exerciseIndex || _trackedSetIndex != setIndex)
                    return;

                if (seededWeight.HasValue)
                    _currentWeightKg = seededWeight.Value;
                if (seededReps.HasValue)
                    _currentReps = Math.Max(1, seededReps.Value);

                UpdateStepperDisplay();
                try { UpdateTicker(); } catch { }
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"RestOverlayService history seed failed: {ex}");
        }
    }

    private void UpdateExpandedUi(
        WorkoutSessionService session,
        OverlayTheme theme,
        string? nextExerciseName,
        int? nextSetIndex,
        int? nextSetTotal,
        int warmupCount,
        int restIntervalSeconds,
        ExerciseLogType logType)
    {
        var isWarmup = nextSetIndex.HasValue && nextSetIndex.Value <= warmupCount;
        var setNumber = nextSetIndex.HasValue ? (isWarmup ? nextSetIndex.Value : nextSetIndex.Value - warmupCount) : 0;
        var setKindTotal = nextSetTotal.HasValue ? (isWarmup ? warmupCount : nextSetTotal.Value - warmupCount) : 0;
        var setLabel = nextSetIndex.HasValue && nextSetTotal.HasValue
            ? (isWarmup ? $"WARM-UP {setNumber}/{setKindTotal}" : $"SET {setNumber}/{setKindTotal}")
            : string.Empty;

        if (session.IsResting)
        {
            var remaining = session.RestSecondsRemaining;
            AndroidColor timerColor = GetTimerColor(theme, remaining);

            _statusDot?.Background = CreateSquareDotBackground(remaining <= 10 ? timerColor : theme.VoltFill, theme.Border);
            _kickerText?.Text = "REST";

            SetVisible(_restingSection, true);
            SetVisible(_betweenSetsSection, false);
            SetVisible(_completeSection, false);

            if (_timerText != null)
            {
                _timerText.Text = FormatTimer(remaining);
                _timerText.SetTextColor(timerColor);
            }

            UpdateEdgeTrack(_edgeTrack, _edgeFill, session, remaining, theme);

            if (_upNextBadge != null)
            {
                _upNextBadge.Text = isWarmup ? "WARM-UP" : "NEXT";
                _upNextBadge.SetTextColor(isWarmup ? theme.OnFill : theme.VoltFg);
                _upNextBadge.Background = isWarmup
                    ? CreatePlateBackground(theme.FillAmber, theme.Border, theme.Shadow, borderDp: 2, shadowDp: 2)
                    : CreatePlateBackground(theme.VoltFill, theme.Border, theme.Shadow, borderDp: 2, shadowDp: 2);
            }

            if (_upNextSetBadge != null)
            {
                _upNextSetBadge.Text = setLabel;
                SetVisible(_upNextSetBadge, !string.IsNullOrEmpty(setLabel));
            }

            _upNextExerciseText?.Text = (nextExerciseName ?? "DONE").ToUpperInvariant();

            var preview = nextExerciseName != null ? BuildUpcomingPreview(logType) : string.Empty;
            var showPreview = !string.IsNullOrEmpty(preview);
            var showRest = nextExerciseName != null;

            if (_upNextPreviewText != null)
            {
                _upNextPreviewText.Text = preview;
                SetVisible(_upNextPreviewText, showPreview);
            }

            if (_upNextRestText != null)
            {
                _upNextRestText.Text = restIntervalSeconds > 0 ? $"REST {restIntervalSeconds}S" : "NO REST";
                SetVisible(_upNextRestText, showRest);
            }

            SetVisible(_upNextMetaSpacer, showPreview && showRest);
        }
        else if (nextExerciseName != null)
        {
            _statusDot?.Background = CreateSquareDotBackground(isWarmup ? theme.FillAmber : theme.VoltFill, theme.Border);
            _kickerText?.Text = isWarmup ? "WARM-UP" : "NEXT SET";

            SetVisible(_restingSection, false);
            SetVisible(_betweenSetsSection, true);
            SetVisible(_completeSection, false);

            if (_readySetBadge != null)
            {
                _readySetBadge.Text = setLabel;
                SetVisible(_readySetBadge, !string.IsNullOrEmpty(setLabel));
                AndroidColor badgeFill = isWarmup ? theme.FillAmber : theme.FillCyan;
                _readySetBadge.SetTextColor(theme.OnFill);
                _readySetBadge.Background = CreatePlateBackground(
                    badgeFill,
                    theme.Border,
                    theme.Shadow,
                    borderDp: 2,
                    shadowDp: 2);
            }

            _readyRestHintText?.Text = restIntervalSeconds > 0 ? $"REST {restIntervalSeconds}S" : "NO REST";

            _readyExerciseText?.Text = nextExerciseName.ToUpperInvariant();

            var showSteppers = logType != ExerciseLogType.Duration;
            SetVisible(_stepperRow, showSteppers);
            if (!showSteppers && _durationTargetChip != null)
            {
                _durationTargetChip.Text = BuildUpcomingPreview(logType);
                SetVisible(_durationTargetChip, true);
            }
            else
            {
                SetVisible(_durationTargetChip, false);
            }

            if (showSteppers)
                UpdateStepperDisplay();
        }
        else
        {
            _statusDot?.Background = CreateSquareDotBackground(theme.FillGreen, theme.Border);
            _kickerText?.Text = "DONE";
            SetVisible(_restingSection, false);
            SetVisible(_betweenSetsSection, false);
            SetVisible(_completeSection, true);
        }
    }

    private void UpdateCompactUi(
        WorkoutSessionService session,
        OverlayTheme theme,
        string? nextExerciseName,
        int? nextSetIndex,
        int? nextSetTotal,
        int warmupCount)
    {
        var isWarmup = nextSetIndex.HasValue && nextSetIndex.Value <= warmupCount;
        var setNumber = nextSetIndex.HasValue ? (isWarmup ? nextSetIndex.Value : nextSetIndex.Value - warmupCount) : 0;
        var setKindTotal = nextSetTotal.HasValue ? (isWarmup ? warmupCount : nextSetTotal.Value - warmupCount) : 0;

        if (session.IsResting)
        {
            var remaining = session.RestSecondsRemaining;
            AndroidColor timerColor = GetTimerColor(theme, remaining);

            _statusDot?.Background = CreateSquareDotBackground(remaining <= 10 ? timerColor : theme.VoltFill, theme.Ink);

            if (_compactPrimaryText != null)
            {
                _compactPrimaryText.Text = FormatTimer(remaining);
                _compactPrimaryText.SetTextSize(ComplexUnitType.Sp, 21);
                _compactPrimaryText.SetTextColor(timerColor);
            }

            if (_compactSubText != null)
            {
                var setPart = nextSetIndex.HasValue && nextSetTotal.HasValue
                    ? (isWarmup ? $"W{setNumber}/{setKindTotal}" : $"{setNumber}/{setKindTotal}")
                    : string.Empty;
                var namePart = (nextExerciseName ?? string.Empty).ToUpperInvariant();
                _compactSubText.Text = string.IsNullOrEmpty(namePart)
                    ? "RESTING"
                    : (string.IsNullOrEmpty(setPart) ? namePart : $"{setPart} · {namePart}");
                SetVisible(_compactSubText, true);
            }

            SetVisible(_compactQuickActionBtn, true);
            if (_compactQuickIsLog)
                ApplyCompactQuickStyle(theme, isLog: false);

            SetVisible(_compactEdgeTrack, true);
            UpdateEdgeTrack(_compactEdgeTrack, _compactEdgeFill, session, remaining, theme);
        }
        else if (nextExerciseName != null)
        {
            _statusDot?.Background = CreateSquareDotBackground(isWarmup ? theme.Yellow : theme.VoltFill, theme.Ink);

            if (_compactPrimaryText != null)
            {
                _compactPrimaryText.Text = nextSetIndex.HasValue && nextSetTotal.HasValue
                    ? (isWarmup ? $"W{setNumber}/{setKindTotal}" : $"SET {setNumber}/{setKindTotal}")
                    : "READY";
                _compactPrimaryText.SetTextSize(ComplexUnitType.Sp, 14);
                _compactPrimaryText.SetTextColor(theme.Ink);
            }

            if (_compactSubText != null)
            {
                _compactSubText.Text = nextExerciseName.ToUpperInvariant();
                SetVisible(_compactSubText, true);
            }

            SetVisible(_compactQuickActionBtn, true);
            if (!_compactQuickIsLog)
                ApplyCompactQuickStyle(theme, isLog: true);

            SetVisible(_compactEdgeTrack, false);
        }
        else
        {
            _statusDot?.Background = CreateSquareDotBackground(theme.Success, theme.Ink);

            if (_compactPrimaryText != null)
            {
                _compactPrimaryText.Text = "DONE";
                _compactPrimaryText.SetTextSize(ComplexUnitType.Sp, 15);
                _compactPrimaryText.SetTextColor(theme.Success);
            }

            if (_compactSubText != null)
            {
                _compactSubText.Text = "ALL DONE";
                SetVisible(_compactSubText, true);
            }

            SetVisible(_compactQuickActionBtn, false);
            SetVisible(_compactEdgeTrack, false);
        }
    }

    private string BuildUpcomingPreview(ExerciseLogType logType)
    {
        WeightUnit unit = GetWeightUnit();
        var unitSuffix = GetUnitSuffix(unit);

        if (logType == ExerciseLogType.Duration)
        {
            var timePart = $"{_currentReps}S";
            if (IsBodyweightOnly(_currentWeightKg))
                return timePart;

            var formatted = ExerciseWeightFormatter.FormatWeight(Math.Abs(_currentWeightKg), unit);
            return _currentWeightKg > 0 ? $"+{formatted} {unitSuffix} · {timePart}" : $"-{formatted} {unitSuffix} · {timePart}";
        }

        if (logType == ExerciseLogType.BodyweightReps)
        {
            if (IsBodyweightOnly(_currentWeightKg))
                return $"BW × {_currentReps}";

            var formatted = ExerciseWeightFormatter.FormatWeight(Math.Abs(_currentWeightKg), unit);
            return _currentWeightKg > 0 ? $"BW +{formatted} {unitSuffix} × {_currentReps}" : $"BW -{formatted} {unitSuffix} × {_currentReps}";
        }

        return $"{ExerciseWeightFormatter.FormatWeight(_currentWeightKg, unit)} {unitSuffix} × {_currentReps}";
    }

    private static AndroidColor GetTimerColor(OverlayTheme theme, int remaining)
    {
        if (remaining <= 5) return theme.Error;
        if (remaining <= 10) return theme.Magenta;
        return theme.TimerNormal;
    }

    private void UpdateEdgeTrack(AndroidView? track, AndroidView? fillView, WorkoutSessionService session, int remaining, OverlayTheme theme)
    {
        if (track == null || fillView == null)
            return;

        var total = session.ActiveRestDurationSeconds;
        if (total <= 0) total = GetExerciseRestSeconds(session);
        if (total <= 0) total = Math.Max(remaining, 60);

        var fraction = Math.Clamp((float)remaining / total, 0f, 1f);

        AndroidColor fillColor = theme.IsDark ? theme.Yellow : theme.VoltFill;
        if (remaining <= 5) fillColor = theme.Error;
        else if (remaining <= 10) fillColor = theme.Magenta;
        fillView.Background = new ColorDrawable(fillColor);

        track.Post(() =>
        {
            var w = track.Width;
            if (w <= 0) return;
            var fillW = (int)(w * fraction);
            if (fillView.LayoutParameters is FrameLayout.LayoutParams lp)
            {
                lp.Width = remaining > 0 ? Math.Max(Dp(2), fillW) : 0;
                fillView.LayoutParameters = lp;
            }
        });
    }

    private static void SetVisible(AndroidView? view, bool visible)
    {
        if (view == null)
            return;

        view.Visibility = visible ? ViewStates.Visible : ViewStates.Gone;
    }

    private static string FormatTimer(int totalSeconds)
    {
        if (totalSeconds >= 60)
        {
            var m = totalSeconds / 60;
            var s = totalSeconds % 60;
            return $"{m}:{s:D2}";
        }
        return $"{totalSeconds}";
    }

    private static string FormatAddLabel(int addSeconds)
    {
        if (addSeconds < 60)
            return $"+{addSeconds}S";

        var m = addSeconds / 60;
        var s = addSeconds % 60;
        return $"+{m}:{s:D2}";
    }

    private static WeightUnit GetWeightUnit()
    {
        try
        {
            if (IPlatformApplication.Current?.Services.GetService(typeof(WeightUnitService)) is WeightUnitService unitService)
                return unitService.Current;
        }
        catch { }
        return WeightUnit.Kilograms;
    }

    private static string GetUnitSuffix(WeightUnit? unit = null) =>
        (unit ?? GetWeightUnit()) == WeightUnit.Pounds ? "LB" : "KG";

    private static WorkoutSessionService? ResolveSession() =>
        IPlatformApplication.Current?.Services.GetService(typeof(WorkoutSessionService)) as WorkoutSessionService;

    private static WorkoutQuickActionService? ResolveQuickAction() =>
        IPlatformApplication.Current?.Services.GetService(typeof(WorkoutQuickActionService)) as WorkoutQuickActionService;

    private static RestAlertSettingsService? ResolveSettings() =>
        IPlatformApplication.Current?.Services.GetService(typeof(RestAlertSettingsService)) as RestAlertSettingsService;

    private static bool ReadExpandedPreference()
    {
        try
        {
            if (IPlatformApplication.Current?.Services.GetService(typeof(IAppPreferences)) is IAppPreferences prefs)
                return prefs.Get(ExpandedPrefKey, true);
        }
        catch { }
        return true;
    }

    private static void SaveExpandedPreference(bool expanded)
    {
        try
        {
            if (IPlatformApplication.Current?.Services.GetService(typeof(IAppPreferences)) is IAppPreferences prefs)
                prefs.Set(ExpandedPrefKey, expanded);
        }
        catch { }
    }

    private static WorkoutTimerState ReadState(Intent intent)
    {
        var endTicks = intent.GetLongExtra(ExtraEndUtcTicks, 0);
        var remaining = intent.GetIntExtra(ExtraRemainingSeconds, 0);
        var title = intent.GetStringExtra(ExtraTitle) ?? "Physiquinator";
        var nextExercise = intent.GetStringExtra(ExtraNextExerciseName) ?? string.Empty;
        var nextExerciseIndex = intent.GetIntExtra(ExtraNextExerciseIndex, -1);
        var nextSetNumber = intent.GetIntExtra(ExtraNextSetNumber, -1);
        var nextSetKindTotal = intent.GetIntExtra(ExtraNextSetKindTotal, -1);
        var nextSetIsWarmup = intent.GetBooleanExtra(ExtraNextSetIsWarmup, false);

        return new WorkoutTimerState(
            title,
            endTicks > 0 ? new DateTime(endTicks, DateTimeKind.Utc) : null,
            remaining,
            string.IsNullOrEmpty(nextExercise) ? null : nextExercise,
            nextExerciseIndex >= 0 ? nextExerciseIndex : null,
            nextSetNumber >= 0 ? nextSetNumber : null,
            nextSetKindTotal >= 0 ? nextSetKindTotal : null,
            nextSetIsWarmup);
    }

    private static WorkoutTimerState ReadSessionState()
    {
        WorkoutSessionService? session = ResolveSession();
        if (session == null || session.CurrentPlan == null)
            return new WorkoutTimerState(null, null, 0, null, null, null, null);

        WorkoutPlan plan = session.CurrentPlan;
        var exerciseIndex = session.GetUpNextExerciseIndex();
        string? nextExercise = null;
        int? nextSetNumber = null;
        int? nextSetKindTotal = null;
        bool nextSetIsWarmup = false;
        if (exerciseIndex >= 0 && exerciseIndex < plan.Exercises.Count)
        {
            ExercisePlan exercise = plan.Exercises[exerciseIndex];
            nextExercise = exercise.Name;
            var setIndex = session.GetFirstUncompletedSetIndex(exerciseIndex);
            if (setIndex >= 0)
            {
                nextSetNumber = exercise.GetSetNumber(setIndex);
                nextSetKindTotal = exercise.GetSetKindTotal(setIndex);
                nextSetIsWarmup = exercise.IsWarmupSet(setIndex);
            }
        }

        return new WorkoutTimerState(
            plan.Name,
            session.RestEndsAtUtc,
            session.RestSecondsRemaining,
            nextExercise,
            exerciseIndex >= 0 ? exerciseIndex : null,
            nextSetNumber,
            nextSetKindTotal,
            nextSetIsWarmup);
    }

    internal int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    private int StatusBarHeight
    {
        get
        {
            var id = Resources!.GetIdentifier("status_bar_height", "dimen", "android");
            return id > 0 ? Resources!.GetDimensionPixelSize(id) : 0;
        }
    }

    private int ScreenWidth
    {
        get
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.R && _windowManager != null)
                return _windowManager.CurrentWindowMetrics.Bounds.Width();

            using DisplayMetrics metrics = Resources!.DisplayMetrics!;
            return metrics.WidthPixels;
        }
    }

    private int ScreenHeight
    {
        get
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.R && _windowManager != null)
                return _windowManager.CurrentWindowMetrics.Bounds.Height();

            using DisplayMetrics metrics = Resources!.DisplayMetrics!;
            return metrics.HeightPixels;
        }
    }

    private int MeasureViewHeight(AndroidView view, int widthPx, MeasureSpecMode widthMode)
    {
        view.Measure(
            AndroidView.MeasureSpec.MakeMeasureSpec(Math.Max(1, widthPx), widthMode),
            AndroidView.MeasureSpec.MakeMeasureSpec(0, MeasureSpecMode.Unspecified));
        return view.MeasuredHeight;
    }

    private int ClampY(int y, int viewHeight)
    {
        var minY = StatusBarHeight + Dp(4);
        var maxY = Math.Max(minY, ScreenHeight - Math.Max(Dp(48), viewHeight) - Dp(24));
        return Math.Clamp(y, minY, maxY);
    }

    /// <summary>
    /// Resolves the effective theme ID from <see cref="IAppPreferences"/>.
    /// The result matches <see cref="ThemeService"/> and
    /// <see cref="DesignTokens"/> across all 15 themes.
    /// </summary>
    internal static string ResolveEffectiveThemeId(Context context)
    {
        try
        {
            if (IPlatformApplication.Current?.Services.GetService(typeof(IAppPreferences)) is IAppPreferences preferences)
            {
                var profileSuffix = IPlatformApplication.Current?.Services.GetService(typeof(UserProfileService)) is UserProfileService profileService
                    ? $"_{profileService.GetActiveProfile().Id}"
                    : string.Empty;

                var key = $"{PreferenceKeys.ThemePreference}{profileSuffix}";
                var preference = preferences.Get(key, string.Empty);

                if (string.IsNullOrEmpty(preference))
                    preference = preferences.Get(PreferenceKeys.ThemePreference, string.Empty);

                if (ThemePreference.IsValidPreference(preference) && preference != ThemePreference.System)
                    return preference;
            }

            AppTheme? requested = Microsoft.Maui.Controls.Application.Current?.RequestedTheme;
            if (requested == AppTheme.Light)
                return ThemePreference.TokyoNightLight;
            if (requested == AppTheme.Dark)
                return ThemePreference.TokyoNight;

            global::Android.Content.Res.UiMode uiMode = context.Resources?.Configuration?.UiMode ?? global::Android.Content.Res.UiMode.NightUndefined;
            if ((uiMode & global::Android.Content.Res.UiMode.NightMask) == global::Android.Content.Res.UiMode.NightNo)
                return ThemePreference.TokyoNightLight;
        }
        catch
        {
            // Default below
        }

        return ThemePreference.TokyoNight;
    }

    private static OverlayTheme ResolveTheme(Context context)
    {
        var themeId = ResolveEffectiveThemeId(context);
        DesignTokens.ThemePalette p = DesignTokens.Resolve(themeId);
        var isDark = ThemePreference.IsDarkTheme(themeId);

        AndroidColor paper = AndroidColor.ParseColor(p.Paper);
        AndroidColor chip = AndroidColor.ParseColor(p.Chip);
        AndroidColor ink = AndroidColor.ParseColor(p.Ink);
        AndroidColor hairlineStrong = AndroidColor.ParseColor(p.HairlineStrong);
        AndroidColor yellow = AndroidColor.ParseColor(p.Yellow);
        AndroidColor cyan = AndroidColor.ParseColor(p.Cyan);
        AndroidColor purple = AndroidColor.ParseColor(p.Purple);
        AndroidColor success = AndroidColor.ParseColor(p.Success);
        AndroidColor voltFill = AndroidColor.ParseColor(p.VoltFill);

        // Role-based solid color fills matching tokens.css (--pl-fill-* and --pl-on-fill).
        AndroidColor fillBlue;
        AndroidColor fillCyan;
        AndroidColor fillPurple;
        AndroidColor fillGreen;
        AndroidColor fillAmber;
        AndroidColor onFill;

        if (themeId == ThemePreference.TokyoNight)
        {
            fillBlue = AndroidColor.ParseColor("#7AA2F7");
            fillCyan = AndroidColor.ParseColor("#7DCFFF");
            fillPurple = AndroidColor.ParseColor("#BB9AF7");
            fillGreen = AndroidColor.ParseColor("#9ECE6A");
            fillAmber = AndroidColor.ParseColor("#E0AF68");
            onFill = AndroidColor.ParseColor("#15161E");
        }
        else if (themeId == ThemePreference.TokyoNightLight)
        {
            fillBlue = AndroidColor.ParseColor("#2A5FC9");
            fillCyan = AndroidColor.ParseColor("#00789E");
            fillPurple = AndroidColor.ParseColor("#8940E0");
            fillGreen = AndroidColor.ParseColor("#4A7A24");
            fillAmber = AndroidColor.ParseColor("#946400");
            onFill = AndroidColor.White;
        }
        else
        {
            fillBlue = isDark ? cyan : voltFill;
            fillCyan = cyan;
            fillPurple = purple;
            fillGreen = success;
            fillAmber = yellow;
            onFill = paper;
        }

        AndroidColor edge = isDark ? Blend(ink, chip, 0.36f) : ink;
        AndroidColor shadow = isDark
            ? Blend(fillBlue, AndroidColor.ParseColor("#05060B"), 0.52f)
            : Blend(ink, fillBlue, 0.90f);
        AndroidColor bevel = isDark
            ? AndroidColor.Argb(46, ink.R, ink.G, ink.B)
            : AndroidColor.Argb(242, 255, 255, 255);

        return new OverlayTheme(
            ThemeId: themeId,
            IsDark: isDark,
            Paper: paper,
            Chip: chip,
            ChipWell: AndroidColor.ParseColor(p.Chip2),
            Ink: ink,
            Stone: AndroidColor.ParseColor(p.Stone),
            Hairline: AndroidColor.ParseColor(p.Hairline),
            HairlineStrong: hairlineStrong,
            Border: edge,
            Shadow: shadow,
            Bevel: bevel,
            VoltFill: voltFill,
            VoltFg: AndroidColor.ParseColor(p.VoltFg),
            TimerNormal: isDark ? yellow : ink,
            Yellow: yellow,
            Cyan: cyan,
            Purple: purple,
            Success: success,
            Magenta: AndroidColor.ParseColor(p.Magenta),
            Error: AndroidColor.ParseColor(p.Error),
            FillBlue: fillBlue,
            FillCyan: fillCyan,
            FillPurple: fillPurple,
            FillGreen: fillGreen,
            FillAmber: fillAmber,
            OnFill: onFill);
    }

    private static AndroidColor Blend(AndroidColor fg, AndroidColor bg, float fgWeight)
    {
        var t = Math.Clamp(fgWeight, 0f, 1f);
        var r = (int)Math.Round((fg.R * t) + (bg.R * (1f - t)));
        var g = (int)Math.Round((fg.G * t) + (bg.G * (1f - t)));
        var b = (int)Math.Round((fg.B * t) + (bg.B * (1f - t)));
        return AndroidColor.Rgb(r, g, b);
    }

    private Drawable CreatePlateBackground(AndroidColor fill, AndroidColor border, AndroidColor shadow, int borderDp, int shadowDp, AndroidColor? bevel = null)
    {
        var plate = new GradientDrawable();
        plate.SetColor(fill);
        plate.SetStroke(Dp(borderDp), border);
        plate.SetCornerRadius(0);

        var shadowDrawable = new ColorDrawable(shadow);
        var sPx = Dp(shadowDp);

        if (bevel.HasValue)
        {
            var bevelStrip = new ColorDrawable(bevel.Value);
            var ld = new LayerDrawable([shadowDrawable, plate, bevelStrip]);
            var bPx = Dp(borderDp);
            ld.SetLayerInset(0, sPx, sPx, 0, 0);
            ld.SetLayerInset(1, 0, 0, sPx, sPx);
            ld.SetLayerInset(2, bPx, bPx, sPx + bPx, sPx + bPx);
            ld.SetLayerHeight(2, Dp(2));
            ld.SetLayerGravity(2, GravityFlags.Top);
            return ld;
        }

        var simple = new LayerDrawable([shadowDrawable, plate]);
        simple.SetLayerInset(0, sPx, sPx, 0, 0);
        simple.SetLayerInset(1, 0, 0, sPx, sPx);
        return simple;
    }

    private Drawable CreateFlatBoxBackground(AndroidColor fill, AndroidColor border, int strokeDp)
    {
        var box = new GradientDrawable();
        box.SetColor(fill);
        box.SetStroke(Dp(strokeDp), border);
        box.SetCornerRadius(0);
        return box;
    }

    private Drawable CreateHeaderBarBackground(OverlayTheme theme)
    {
        var borderStrip = new ColorDrawable(theme.Border);
        var fill = new ColorDrawable(theme.FillBlue);
        var ld = new LayerDrawable([borderStrip, fill]);
        ld.SetLayerInset(1, 0, 0, 0, Dp(2));
        return ld;
    }

    private Drawable CreateSquareDotBackground(AndroidColor fill, AndroidColor border)
    {
        var dot = new GradientDrawable();
        dot.SetColor(fill);
        dot.SetStroke(Dp(1), border);
        dot.SetCornerRadius(0);
        return dot;
    }

    private sealed class OverlayDragListener(RestOverlayService service) : Java.Lang.Object, AndroidView.IOnTouchListener
    {
        private readonly RestOverlayService _service = service;
        private float _downRawX;
        private float _downRawY;
        private int _downLpX;
        private int _downLpY;
        private bool _moved;

        public bool OnTouch(AndroidView? v, MotionEvent? e)
        {
            if (v == null || e == null || _service._layoutParams == null || _service._windowManager == null)
                return false;

            switch (e.Action)
            {
                case MotionEventActions.Down:
                    _downRawX = e.RawX;
                    _downRawY = e.RawY;
                    _downLpX = _service._layoutParams.X;
                    _downLpY = _service._layoutParams.Y;
                    _moved = false;
                    return true;

                case MotionEventActions.Move:
                    var dx = e.RawX - _downRawX;
                    var dy = e.RawY - _downRawY;
                    if (!_moved && Math.Abs(dx) < 10 && Math.Abs(dy) < 10)
                        return true;

                    _moved = true;
                    WindowManagerLayoutParams lp = _service._layoutParams;
                    var margin = _service.Dp(12);
                    var viewWidth = v.Width > 0 ? v.Width : _service.Dp(200);
                    var maxX = Math.Max(margin, _service.ScreenWidth - viewWidth - margin);
                    lp.X = Math.Clamp(_downLpX + (int)dx, margin, maxX);
                    lp.Y = _service.ClampY(_downLpY + (int)dy, v.Height);
                    _service._windowManager.UpdateViewLayout(v, lp);
                    return true;

                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    if (_moved && e.Action == MotionEventActions.Up)
                    {
                        WindowManagerLayoutParams lpSnap = _service._layoutParams;
                        var screenWidth = _service.ScreenWidth;
                        var bubbleWidth = v.Width > 0 ? v.Width : lpSnap.Width;
                        var currentCenterX = lpSnap.X + (bubbleWidth / 2);
                        var marginSnap = _service.Dp(12);

                        if (currentCenterX < screenWidth / 2)
                        {
                            _service._snappedRight = false;
                            lpSnap.X = marginSnap;
                        }
                        else
                        {
                            _service._snappedRight = true;
                            lpSnap.X = Math.Max(marginSnap, screenWidth - bubbleWidth - marginSnap);
                        }
                        lpSnap.Y = _service.ClampY(lpSnap.Y, v.Height);
                        _service._savedY = lpSnap.Y;
                        _service._windowManager.UpdateViewLayout(v, lpSnap);
                    }
                    else if (!_moved && e.Action == MotionEventActions.Up)
                    {
                        if (_service._isExpanded)
                        {
                            _service.OpenApp();
                        }
                        else
                        {
                            _service._isExpanded = true;
                            SaveExpandedPreference(true);
                            _service.RebuildOverlay();
                        }
                    }
                    return true;

                default:
                    return false;
            }
        }
    }
}
