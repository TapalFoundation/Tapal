using Android.App;
using Android.Content;
using AndroidX.Core.Content;

namespace Tapal.Platform.Android;

[ContentProvider(
    [Authority],
    Exported = false,
    GrantUriPermissions = true)]
[MetaData(
    "android.support.FILE_PROVIDER_PATHS",
    Resource = "@xml/tapal_file_paths")]
public sealed class TapalFileProvider : FileProvider
{
    public const string Authority = "com.tapal.app.files";

    public TapalFileProvider()
        : base(Resource.Xml.tapal_file_paths)
    {
    }
}
