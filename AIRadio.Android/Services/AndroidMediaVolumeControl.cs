using Android.Content;
using AIRadio.Desktop.Services;
using Serilog;

namespace AIRadio.Android.Services;

// 系统媒体音量。系统的音量是一格一格的档位（比如 0..15）：这里按百分比换算到档位上，
// 调的时候在屏幕上弹系统的音量条
internal sealed class AndroidMediaVolumeControl(Context appContext) : IMediaVolumeControl
{
    public int Percent
    {
        get
        {
            try
            {
                if (appContext.GetSystemService(Context.AudioService) is not global::Android.Media.AudioManager am)
                    return 50;
                var max = am.GetStreamMaxVolume(global::Android.Media.Stream.Music);
                if (max <= 0)
                    return 50;
                var cur = am.GetStreamVolume(global::Android.Media.Stream.Music);
                return Math.Clamp((int)Math.Round(cur * 100.0 / max), 0, 100);
            }
            catch
            {
                return 50;
            }
        }
    }

    public bool TrySetPercent(int targetPercent)
    {
        try
        {
            if (appContext.GetSystemService(Context.AudioService) is not global::Android.Media.AudioManager am)
                return false;
            if (am.IsVolumeFixed)
                return false;
            var max = am.GetStreamMaxVolume(global::Android.Media.Stream.Music);
            if (max <= 0)
                return false;
            var cur = am.GetStreamVolume(global::Android.Media.Stream.Music);
            var currentPct = Math.Clamp((int)Math.Round(cur * 100.0 / max), 0, 100);
            var nextIndex = DjSettingValues.ComputeTargetStreamIndex(cur, max, currentPct, targetPercent);
            am.SetStreamVolume(
                global::Android.Media.Stream.Music,
                nextIndex,
                global::Android.Media.VolumeNotificationFlags.ShowUi);
            Log.Information("Volume: {Cur}/{Max} -> {Next}/{Max} (target {Target}%)", cur, max, nextIndex, max, targetPercent);
            return true;
        }
        catch (Exception ex)
        {
            Log.Information("Volume change failed: {Reason}", ex.GetType().Name);
            return false;
        }
    }
}
