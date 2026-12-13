using Android.App;
using Android.Content;
using Android.Content.PM;
using Physiquinator.Services;

namespace Physiquinator.Platforms.Android;

/// <summary>
/// Receives the custom-scheme OAuth redirect (<c>dev.karoly.physiquinator:/oauth2redirect</c>)
/// from Chrome Custom Tabs and hands it back to MAUI's <see cref="WebAuthenticator"/>.
/// </summary>
[Activity(NoHistory = true, LaunchMode = LaunchMode.SingleTop, Exported = true)]
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = MauiGoogleAuthProvider.MobileCallbackScheme)]
public sealed class WebAuthCallbackActivity : Microsoft.Maui.Authentication.WebAuthenticatorCallbackActivity
{
}
