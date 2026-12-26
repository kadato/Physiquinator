using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using AndroidX.Activity;
using Physiquinator.Core.Services;
using Physiquinator.Platforms.Android.Services;
using Physiquinator.Services;
using AndroidView = global::Android.Views.View;
using AndroidViewGroup = global::Android.Views.ViewGroup;
using WebView = global::Android.Webkit.WebView;

namespace Physiquinator.Platforms.Android;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
    /// <summary>True while the activity is in the foreground (used by the rest-timer overlay to hide itself over the app UI).</summary>
    public static bool IsInForeground { get; private set; }

    private static volatile bool _isAppReady;
    private static WeakReference<AndroidView>? _splashOverlay;

    public static void MarkAppReady()
    {
        if (_isAppReady)
            return;

        _isAppReady = true;
        global::Android.Util.Log.Info("PhysStartup", "MarkAppReady");
        if (_splashOverlay is not null && _splashOverlay.TryGetTarget(out AndroidView? overlay))
        {
            overlay.Post(() =>
            {
                overlay.Animate()?
                    .Alpha(0f)
                    .SetDuration(120)
                    .WithEndAction(new Java.Lang.Runnable(() =>
                    {
                        if (overlay.Parent is AndroidViewGroup parent)
                            parent.RemoveView(overlay);
                    }))
                    .Start();
            });
        }
    }

    private bool _backGuardPending;
    private WeakReference<WebView>? _cachedWebView;
    private ForegroundTracker? _foregroundTracker;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        _isAppReady = false;
        global::Android.Util.Log.Info("PhysStartup", "OnCreate start");

        // Never freeze on the splash overlay if initialization fails or hangs.
        _ = Task.Run(async () =>
        {
            await Task.Delay(5000).ConfigureAwait(false);
            if (!_isAppReady)
            {
                global::Android.Util.Log.Warn("PhysStartup", "Splash safety timeout fired");
                MarkAppReady();
            }
        });

        base.OnCreate(savedInstanceState);

        // Non-blocking native splash overlay matching @drawable/splash_icon so
        // the WebView underneath measures, draws, and boots Blazor immediately
        // without the blank gap or double-logo flash.
        var overlay = new AndroidView(this);
        overlay.SetBackgroundResource(global::Physiquinator.Resource.Drawable.splash_icon);
        overlay.Clickable = false;
        overlay.Focusable = false;
        AddContentView(
            overlay,
            new AndroidViewGroup.LayoutParams(
                AndroidViewGroup.LayoutParams.MatchParent,
                AndroidViewGroup.LayoutParams.MatchParent));
        _splashOverlay = new WeakReference<AndroidView>(overlay);

        // Pre-warm the Android System WebView Chromium provider in the background
        // so it initializes in parallel with .NET and Blazor startup.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                global::Android.Webkit.WebSettings.GetDefaultUserAgent(ApplicationContext);
            }
            catch
            {
                // Ignore if WebView provider is unavailable or updating.
            }
        });

        // Edge-to-edge for tall screens and camera hole (punch-hole / notch).
        // Must be before the WebView is inflated so the window extends into the cutout.
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(28) && Window != null)
            {
                var attrs = Window.Attributes;
                if (attrs != null)
                {
                    attrs.LayoutInDisplayCutoutMode = LayoutInDisplayCutoutMode.ShortEdges;
                    Window.Attributes = attrs;
                }
            }
            // Android 15+ enforces edge-to-edge; use AndroidX helper when available.
            if (OperatingSystem.IsAndroidVersionAtLeast(35))
            {
                try { AndroidX.Activity.EdgeToEdge.Enable(this); } catch { }
            }
            else if (Window != null)
            {
                try { AndroidX.Core.View.WindowCompat.SetDecorFitsSystemWindows(Window, false); } catch { }
            }
        }
        catch { }

        // Apply the current theme's system bar colors after the window is edge-to-edge.
        try { SystemBarsHelper.ApplyFromCurrentResources(); } catch { }

        // Resize the WebView when the soft keyboard opens so inputs in dialogs
        // and steppers are never hidden behind it (Android).
        Window?.SetSoftInputMode(global::Android.Views.SoftInput.AdjustResize);

        // The callback asks the app back guard in appHelpers.js whether physiquinatorBack.consume handled the
        // press. The workout and plan pages arm a guard. That guard shows a Leave confirm. It navigates on
        // its own. Dialogs and menus close first. Drill pages navigate to their explicit parent.
        // When the guard or the WebView is missing, or the press is not handled, the callback
        // briefly opts out. It passes the press to the MAUI default behavior. It then opts back in
        // so later guards keep working with predictive back.
        OnBackPressedDispatcher.AddCallback(this, new AppBackGuardCallback(this));

        // Tracks foreground state without overriding activity lifecycle
        // methods, which can interfere with MAUI's fragment setup.
        _foregroundTracker = new ForegroundTracker();
        Application?.RegisterActivityLifecycleCallbacks(_foregroundTracker);
    }

    protected override void OnDestroy()
    {
        if (_foregroundTracker != null)
        {
            Application?.UnregisterActivityLifecycleCallbacks(_foregroundTracker);
            _foregroundTracker = null;
        }
        base.OnDestroy();
    }

    /// <summary>
    /// Tells the rest-timer overlay service that the app changed foreground
    /// state so it can show or hide the bubble and start or stop its ticker without
    /// polling. The service runs as a foreground service during an active
    /// workout. If the service is not running or no workout is active, this is a no-op.
    /// </summary>
    private static void NotifyOverlayVisibilityChange(string action)
    {
        if (!RestOverlayService.IsRunning)
            return;

        try
        {
            var session = IPlatformApplication.Current?.Services.GetService(typeof(WorkoutSessionService)) as WorkoutSessionService;
            if (session?.CurrentPlan == null)
                return;

            Context context = global::Android.App.Application.Context;
            context.StartService(new Intent(context, typeof(RestOverlayService))
                .SetAction(action)
                .SetPackage(context.PackageName!));
        }
        catch (Exception)
        {
            // No workout/service running, or background-start restriction.
            // Nothing to show.
        }
    }

    private sealed class AppBackGuardCallback(MainActivity activity) : OnBackPressedCallback(true)
    {
        private readonly MainActivity _activity = activity;

        public override void HandleOnBackPressed()
        {
            if (_activity._backGuardPending)
                return;

            var webView = _activity.FindBlazorWebView();
            if (webView == null)
            {
                DisableAndContinue();
                return;
            }

            _activity._backGuardPending = true;
            try
            {
                webView.EvaluateJavascript(
                    "window.physiquinatorBack && typeof window.physiquinatorBack.consume === 'function' ? window.physiquinatorBack.consume() : 'false'",
                    new WorkoutBackResultCallback(handled =>
                    {
                        _activity._backGuardPending = false;
                        if (!handled)
                            DisableAndContinue();
                    }));
            }
            catch (Exception)
            {
                _activity._backGuardPending = false;
                DisableAndContinue();
            }
        }

        private void DisableAndContinue()
        {
            // Temporarily opt out so the dispatcher falls through to MAUI and the system.
            // After the press passes through, opt back in. The guard then handles the next
            // back press. Predictive back keeps working and a later workout still shows its Leave confirm.
            Enabled = false;
            try
            {
                _activity.OnBackPressedDispatcher.OnBackPressed();
            }
            finally
            {
                Enabled = true;
            }
        }
    }

    private WebView? FindBlazorWebView()
    {
        if (_cachedWebView is not null
            && _cachedWebView.TryGetTarget(out WebView? cached)
            && cached.IsAttachedToWindow)
        {
            return cached;
        }

        WebView? found = FindWebView(Window?.DecorView);
        _cachedWebView = found is not null ? new WeakReference<WebView>(found) : null;
        return found;
    }

    private static WebView? FindWebView(AndroidView? root)
    {
        if (root is WebView webView)
            return webView;

        if (root is AndroidViewGroup group)
        {
            for (var i = 0; i < group.ChildCount; i++)
            {
                var found = FindWebView(group.GetChildAt(i));
                if (found != null)
                    return found;
            }
        }

        return null;
    }

    private sealed class WorkoutBackResultCallback(Action<bool> onResult) : Java.Lang.Object, global::Android.Webkit.IValueCallback
    {
        private readonly Action<bool> _onResult = onResult;

        public void OnReceiveValue(Java.Lang.Object? value)
        {
            var result = (value as Java.Lang.String)?.ToString();
            _onResult(result is "\"true\"" or "true");
        }
    }

    private sealed class ForegroundTracker : Java.Lang.Object, global::Android.App.Application.IActivityLifecycleCallbacks
    {
        public void OnActivityStarted(Activity? activity)
        {
            IsInForeground = true;
            NotifyOverlayVisibilityChange(RestOverlayService.ActionForegrounded);
        }

        public void OnActivityStopped(Activity? activity)
        {
            IsInForeground = false;
            NotifyOverlayVisibilityChange(RestOverlayService.ActionBackgrounded);
        }

        public void OnActivityCreated(Activity? activity, Bundle? savedInstanceState)
        {
        }

        public void OnActivityResumed(Activity? activity)
        {
        }

        public void OnActivityPaused(Activity? activity)
        {
        }

        public void OnActivitySaveInstanceState(Activity? activity, Bundle? outState)
        {
        }

        public void OnActivityDestroyed(Activity? activity)
        {
        }
    }
}
