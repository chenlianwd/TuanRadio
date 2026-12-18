using Android.App;
using Android.Views;

namespace AIRadio.Android.Platform;

/// <summary>
/// 轻量触觉反馈助手：通过当前前台 Activity 的 DecorView 触发系统标准轻震动，不申请任何额外权限。
/// </summary>
internal static class AndroidHaptics
{
    private static WeakReference<Activity>? _activityRef;

    public static void Attach(Activity activity) => _activityRef = new WeakReference<Activity>(activity);

    public static void Detach(Activity activity)
    {
        if (_activityRef is not null && _activityRef.TryGetTarget(out var current) && ReferenceEquals(current, activity))
            _activityRef = null;
    }

    public static void Tick() => Perform(FeedbackConstants.ClockTick);

    public static void Tap() => Perform(FeedbackConstants.VirtualKey);

    private static void Perform(FeedbackConstants kind)
    {
        if (_activityRef is null || !_activityRef.TryGetTarget(out var activity) || activity.IsFinishing || activity.IsDestroyed)
            return;
        try
        {
            activity.Window?.DecorView?.PerformHapticFeedback(kind);
        }
        catch
        {
        }
    }
}
