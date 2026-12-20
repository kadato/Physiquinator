using Android.Content;
using Android.Content.PM;
using Android.Runtime;
using Physiquinator.Core.Models;

namespace Physiquinator.Platforms.Android.Services;

/// <summary>
/// Receives status callbacks from Android <see cref="PackageInstaller"/> update
/// sessions committed by <see cref="Physiquinator.Services.MauiAppUpdateInstaller"/>.
/// Launches the system confirmation prompt when required (API &lt; 31 or when
/// the app is not yet the installer of record) and cleans up the cached APK on success.
/// Declared in AndroidManifest.xml with <c>android:exported="false"</c>; the OS
/// delivers the result through the explicit mutable <see cref="global::Android.App.PendingIntent"/>.
/// </summary>
[Register("physiquinator.AppUpdateInstallReceiver")]
public sealed class AppUpdateInstallReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
        {
            return;
        }

        try
        {
            var status = (PackageInstallStatus)intent.GetIntExtra(
                PackageInstaller.ExtraStatus,
                (int)PackageInstallStatus.Failure);

            switch (status)
            {
                case PackageInstallStatus.PendingUserAction:
                {
                    var confirmIntent = GetConfirmationIntent(intent);
                    if (confirmIntent is not null)
                    {
                        confirmIntent.AddFlags(ActivityFlags.NewTask);
                        context.StartActivity(confirmIntent);
                    }
                    break;
                }

                case PackageInstallStatus.Success:
                    TryDeleteCachedApk();
                    break;

                case PackageInstallStatus.FailureAborted:
                    System.Diagnostics.Debug.WriteLine("AppUpdateInstallReceiver: user canceled update.");
                    break;

                default:
                {
                    var message = intent.GetStringExtra(PackageInstaller.ExtraStatusMessage);
                    System.Diagnostics.Debug.WriteLine(
                        $"AppUpdateInstallReceiver: install status={status}, message={message}");
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AppUpdateInstallReceiver failed: {ex}");
        }
    }

    private static Intent? GetConfirmationIntent(Intent intent)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            return intent.GetParcelableExtra(
                Intent.ExtraIntent,
                Java.Lang.Class.FromType(typeof(Intent))) as Intent;
        }

#pragma warning disable CA1422 // Legacy overload is only called on API < 33.
        return intent.GetParcelableExtra(Intent.ExtraIntent) as Intent;
#pragma warning restore CA1422
    }

    private static void TryDeleteCachedApk()
    {
        try
        {
            var apkPath = Path.Combine(FileSystem.CacheDirectory, GitHubReleaseAssets.AndroidApk);
            if (File.Exists(apkPath))
            {
                File.Delete(apkPath);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AppUpdateInstallReceiver cleanup failed: {ex}");
        }
    }
}
