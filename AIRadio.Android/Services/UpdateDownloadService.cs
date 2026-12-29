using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AIRadio.Desktop.Services;
using Serilog;

namespace AIRadio.Android.Services;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class UpdateDownloadService : Service
{
    private const string Channel = "app_updates";
    private const int NotificationId = 4107;
    private static readonly object Gate = new();
    private static bool _active, _started;
    private static int _percent;

    internal static void Report(Context context, int percent)
    {
        lock (Gate)
        {
            try
            {
                _percent = percent;
                if (percent < 0)
                {
                    _active = true;
                    using var intent = new Intent(context, typeof(UpdateDownloadService));
                    context.StartForegroundService(intent);
                }
                else if (_started && _active)
                {
                    using var notification = Build(context);
                    NotificationManager.FromContext(context)?.Notify(NotificationId, notification);
                }
            }
            catch (Exception ex) { Log.Debug(ex, "Update progress notification unavailable"); }
        }
    }

    internal static void Finish(Context context)
    {
        lock (Gate)
        {
            _active = false;
            if (!_started) return; // A pending start must still enter foreground before stopping.
            _started = false;
            try
            {
                using var intent = new Intent(context, typeof(UpdateDownloadService));
                context.StopService(intent);
            }
            catch (Exception ex) { Log.Debug(ex, "Update notification could not stop"); }
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        lock (Gate)
        {
            try
            {
                using var channel = new NotificationChannel(Channel, AppLanguage.T("应用更新", "App updates"),
                    NotificationImportance.Low);
                NotificationManager.FromContext(this)?.CreateNotificationChannel(channel);
                using var notification = Build(this);
                StartForeground(NotificationId, notification);
                _started = _active;
                if (!_active) StopSelf(startId);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Cannot start update foreground service");
                _started = false;
                StopSelf(startId);
            }
        }
        return StartCommandResult.NotSticky;
    }

    public override void OnTimeout(int startId, ForegroundService type) => StopSelf(startId);

    private static Notification Build(Context context)
    {
        using var intent = new Intent(context, typeof(MainActivity));
        intent.AddFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        using var action = PendingIntent.GetActivity(context, NotificationId, intent, PendingIntentFlags.Immutable);
        using var builder = new Notification.Builder(context, Channel);
        return builder.SetSmallIcon(global::Android.Resource.Drawable.StatSysDownload)
            .SetContentTitle(AppLanguage.T("正在下载电台更新", "Downloading TuanRadio update"))
            .SetContentText(_percent < 0 ? AppLanguage.T("正在连接…", "Connecting…") : $"{_percent}%")
            .SetProgress(100, Math.Max(0, _percent), _percent < 0)
            .SetOngoing(true).SetOnlyAlertOnce(true).SetContentIntent(action).Build();
    }

    public override IBinder? OnBind(Intent? intent) => null;
}
