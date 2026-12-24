using Microsoft.AspNetCore.Components.WebView;
using Microsoft.Extensions.DependencyInjection;
using Physiquinator.Core.Services;
using Physiquinator.Services;
using Physiquinator.UI.Styles;

namespace Physiquinator;

public partial class MainPage : ContentPage
{
    public MainPage()
    {
        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"MainPage init error: {ex}");
            throw;
        }

        blazorWebView.BlazorWebViewInitializing += (s, e) =>
            System.Diagnostics.Debug.WriteLine("BlazorWebView Initializing");
        blazorWebView.BlazorWebViewInitialized += OnBlazorWebViewInitialized;
        blazorWebView.UrlLoading += (s, e) =>
            System.Diagnostics.Debug.WriteLine($"URL Loading: {e.Url}");
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        SystemBarsHelper.ApplyFromCurrentResources();
    }

    private void OnBlazorWebViewInitialized(object? sender, BlazorWebViewInitializedEventArgs args)
    {
        System.Diagnostics.Debug.WriteLine("BlazorWebView Initialized");
        try
        {
            ApplyWebViewBackground(args.WebView);
            HookNativeSplashDismissal(args.WebView);
            WebViewLogger.AttachConsoleLogging(args.WebView);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"BlazorWebView init error: {ex}");
        }
    }

    private static void HookNativeSplashDismissal(object? webView)
    {
#if ANDROID
        Android.Util.Log.Info("PhysStartup", "BlazorWebViewInitialized");
        if (webView is not Android.Webkit.WebView androidWebView)
        {
            Platforms.Android.MainActivity.MarkAppReady();
            return;
        }

        void OnReady()
        {
            AppInitializationService.AnyReady -= OnReady;
            Android.Util.Log.Info("PhysStartup", "AppInit AnyReady");
            androidWebView.Post(() =>
            {
                if (OperatingSystem.IsAndroidVersionAtLeast(23))
                {
                    androidWebView.PostVisualStateCallback(
                        0,
                        new SplashVisualStateCallback(Platforms.Android.MainActivity.MarkAppReady));
                }
                else
                {
                    androidWebView.PostDelayed(
                        new Java.Lang.Runnable(Platforms.Android.MainActivity.MarkAppReady),
                        80);
                }
            });
        }

        AppInitializationService.AnyReady += OnReady;
#endif
    }

#if ANDROID
    private sealed class SplashVisualStateCallback(Action onComplete) : Android.Webkit.WebView.VisualStateCallback
    {
        public override void OnComplete(long requestId) => onComplete();
    }
#endif

    /// <summary>
    /// Paints the WebView surface with the active theme's paper color before
    /// index.html loads. The WebView defaults to white in light mode and black in
    /// dark mode. That flashed a full-screen frame between the native splash and
    /// the first page paint. Reads the stored preference directly. Resolving
    /// ThemeService here would construct a JS runtime outside the Blazor circuit.
    /// </summary>
    private static void ApplyWebViewBackground(object? webView)
    {
#if ANDROID
        if (webView is not Android.Webkit.WebView androidWebView)
        {
            return;
        }

        IAppPreferences? preferences = IPlatformApplication.Current?.Services
            .GetService<IAppPreferences>();
        if (preferences is null)
        {
            return;
        }

        Guid profileId = PhysiquinatorServiceCollectionExtensions.GetActiveProfileId(preferences);
        string preference = preferences.Get(
            PreferenceKeys.ThemePreference + "_" + profileId,
            ThemePreference.System);

        string theme = preference == ThemePreference.System
            ? (Application.Current?.RequestedTheme == AppTheme.Dark
                ? ThemePreference.TokyoNight
                : ThemePreference.TokyoNightLight)
            : preference;

        androidWebView.SetBackgroundColor(
            Android.Graphics.Color.ParseColor(DesignTokens.Resolve(theme).Paper));
#endif
    }
}
