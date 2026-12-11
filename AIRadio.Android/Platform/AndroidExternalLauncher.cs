using Android.Content;
using AIRadio.Desktop.Services;

namespace AIRadio.Android.Platform;

/// <summary>Android 外部链接打开实现（经系统 Intent 唤起浏览器）。</summary>
public sealed class AndroidExternalLauncher : IExternalLauncher
{
    private readonly Context _context;

    public AndroidExternalLauncher(Context context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context.ApplicationContext ?? context;
    }

    public bool TryOpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp))
        {
            return false;
        }

        try
        {
            using var uri = global::Android.Net.Uri.Parse(url);
            using var intent = new Intent(Intent.ActionView, uri);
            intent.AddFlags(ActivityFlags.NewTask);
            _context.StartActivity(intent);
            return true;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("TuanRadioAndroid", $"Failed to open external URL: {ex.GetType().Name}");
            return false;
        }
    }
}
