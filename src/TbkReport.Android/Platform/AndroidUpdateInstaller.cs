using Android.App;
using Android.Content;
using Android.Runtime;
using System;
using System.IO;
using TbkReport.Services;

// Installing a downloaded update asks the system package installer to take the APK.
[assembly: UsesPermission("android.permission.REQUEST_INSTALL_PACKAGES")]

namespace TbkReport.Mobile;

/// <summary>
/// Hands the downloaded «TBK-Report-v…-Android.apk» to the system package installer. Android asks the user to confirm
/// the update (and, the first time, to allow installing apps from this application). The APK is signed with the same
/// key as the installed application, so the update keeps all data.
/// </summary>
public sealed class AndroidUpdateInstaller(Context context) : IUpdateInstaller
{
    public const string Authority = "com.tbkreport.android.updates";

    /// <summary>The folder shared through <see cref="UpdateFileProvider"/> (Resources/xml/update_paths.xml).</summary>
    public static string DownloadDirectory(Context context) =>
        Path.Combine(context.CacheDir?.AbsolutePath ?? throw new InvalidOperationException("Android не предоставил папку кэша."), "updates");

    public string AssetSuffix => "-Android.apk";

    public string? Install(string filePath)
    {
        var uri = AndroidX.Core.Content.FileProvider.GetUriForFile(context, Authority, new Java.IO.File(filePath));
        var intent = new Intent(Intent.ActionView);
        intent.SetDataAndType(uri, "application/vnd.android.package-archive");
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
        context.StartActivity(intent);
        return null;
    }
}

/// <summary>Gives the package installer read access to the downloaded update only.</summary>
[ContentProvider(new[] { AndroidUpdateInstaller.Authority }, Exported = false, GrantUriPermissions = true)]
[MetaData("android.support.FILE_PROVIDER_PATHS", Resource = "@xml/update_paths")]
public sealed class UpdateFileProvider : AndroidX.Core.Content.FileProvider
{
    public UpdateFileProvider() { }
    public UpdateFileProvider(IntPtr handle, JniHandleOwnership ownership) : base(handle, ownership) { }
}
