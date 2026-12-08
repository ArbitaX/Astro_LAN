using System.Globalization;
using System.Security.Cryptography;
using Android.Content;
using Android.Content.PM;
using AstroLan.App;
using Uri = Android.Net.Uri;

namespace AstroLan.Android;

/// <summary>
/// Downloads the APK of a GitHub release and hands it to the system installer, which asks the user to confirm.
/// Android installs an update over the app only when both are signed with the same key.
/// </summary>
internal static class AndroidUpdater
{
    private const string FileProviderAuthority = "com.arbitax.astrolan.updates";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    public static async Task<bool> InstallAsync(Context context, IAppHost host, IReadOnlyList<UpdateAsset> assets, Version version)
    {
        UpdateAsset? apk = assets.FirstOrDefault(static asset => asset.Name.EndsWith("-android.apk", StringComparison.OrdinalIgnoreCase));
        if (apk is null)
            return false;
        UpdateAsset? checksum = assets.FirstOrDefault(asset => asset.Name.Equals(apk.Name + ".sha256", StringComparison.OrdinalIgnoreCase));

        // Android 8+: the user allows each app to install apps once, in the system settings.
        if (context.PackageManager?.CanRequestPackageInstalls() != true)
        {
            if (await host.AskAsync(host.L("UpdateTitle"), host.L("UpdateAllowInstall"), host.L("Yes"), host.L("No")))
            {
                var settings = new Intent(global::Android.Provider.Settings.ActionManageUnknownAppSources,
                    Uri.Parse("package:" + context.PackageName));
                settings.AddFlags(ActivityFlags.NewTask);
                context.StartActivity(settings);
            }
            return true;
        }

        try
        {
            host.Log(string.Format(CultureInfo.CurrentCulture, host.L("UpdateDownloading"), version));
            string folder = Path.Combine(context.CacheDir!.AbsolutePath, "updates");
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, "astrolan-update.apk");
            await DownloadAsync(apk.DownloadUrl, file);

            if (checksum is not null)
            {
                string expected = (await Http.GetStringAsync(checksum.DownloadUrl)).Trim().Split(' ')[0];
                await using FileStream stream = File.OpenRead(file);
                string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream));
                if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                {
                    await host.ShowMessageAsync(host.L("UpdateTitle"), host.L("UpdateChecksumFailed"));
                    return true;
                }
            }

            if (!IsSignedLikeInstalledApp(context, file))
            {
                await host.ShowMessageAsync(host.L("UpdateTitle"), host.L("UpdateDifferentKey"));
                return true;
            }

            Uri uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, FileProviderAuthority, new Java.IO.File(file))!;
            var install = new Intent(Intent.ActionView);
            install.SetDataAndType(uri, "application/vnd.android.package-archive");
            install.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
            context.StartActivity(install);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException
                                              or UnauthorizedAccessException or Java.Lang.Exception)
        {
            await host.ShowMessageAsync(host.L("UpdateTitle"),
                string.Format(CultureInfo.CurrentCulture, host.L("UpdateFailed"), exception.Message));
        }
        return true;
    }

    private static async Task DownloadAsync(string url, string file)
    {
        using HttpResponseMessage response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using Stream body = await response.Content.ReadAsStreamAsync();
        await using FileStream output = File.Create(file);
        await body.CopyToAsync(output);
    }

    /// <summary>Whether the downloaded APK has the signing certificate of the installed app (checked on Android 9+).</summary>
    private static bool IsSignedLikeInstalledApp(Context context, string apkFile)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(28) || context.PackageManager is not { } packages)
            return true; // The installer itself refuses a mismatch on older versions.
        Signature[]? installed = packages.GetPackageInfo(context.PackageName!, PackageInfoFlags.SigningCertificates)?
            .SigningInfo?.GetApkContentsSigners();
        Signature[]? downloaded = packages.GetPackageArchiveInfo(apkFile, PackageInfoFlags.SigningCertificates)?
            .SigningInfo?.GetApkContentsSigners();
        if (installed is null || downloaded is null)
            return true;
        return installed.Select(static signature => Convert.ToHexString(signature.ToByteArray() ?? []))
            .Intersect(downloaded.Select(static signature => Convert.ToHexString(signature.ToByteArray() ?? [])))
            .Any();
    }
}
