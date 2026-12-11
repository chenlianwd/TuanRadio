using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Core.App;
using AndroidX.Core.Content;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android Activity 级能力桥接：剪贴板读写与运行时麦克风权限申请。
/// </summary>
public sealed class AndroidPlatformBridge
{
    public const int RequestRecordAudioCode = 4102;

    private readonly object _gate = new();
    private WeakReference<Activity>? _activityRef;
    private TaskCompletionSource<bool>? _pendingMicPermission;

    public void AttachActivity(Activity activity)
    {
        lock (_gate)
            _activityRef = new WeakReference<Activity>(activity);
    }

    public void DetachActivity(Activity activity)
    {
        TaskCompletionSource<bool>? pending = null;
        lock (_gate)
        {
            if (_activityRef is not null &&
                _activityRef.TryGetTarget(out var current) &&
                ReferenceEquals(current, activity))
            {
                _activityRef = null;
                pending = _pendingMicPermission;
                _pendingMicPermission = null;
            }
        }
        pending?.TrySetResult(false);
    }

    public bool HasRecordAudioPermission(Context context)
        => ContextCompat.CheckSelfPermission(context, Manifest.Permission.RecordAudio) == Permission.Granted;

    public Task<bool> EnsureRecordAudioPermissionAsync(Context appContext)
    {
        if (HasRecordAudioPermission(appContext))
            return Task.FromResult(true);

        Activity? activity;
        TaskCompletionSource<bool> tcs;
        lock (_gate)
        {
            if (_pendingMicPermission != null)
                return _pendingMicPermission.Task;
            activity = _activityRef is not null && _activityRef.TryGetTarget(out var target) ? target : null;
            if (activity is null || activity.IsFinishing || activity.IsDestroyed)
                return Task.FromResult(false);

            tcs = _pendingMicPermission = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        activity.RunOnUiThread(() =>
        {
            try
            {
                ActivityCompat.RequestPermissions(activity, [Manifest.Permission.RecordAudio], RequestRecordAudioCode);
            }
            catch
            {
                CompletePermissionRequest(tcs, granted: false);
            }
        });
        return tcs.Task;
    }

    public void OnRequestPermissionsResult(Activity activity, int requestCode, Permission[] grantResults)
    {
        if (requestCode != RequestRecordAudioCode)
            return;

        TaskCompletionSource<bool>? pending;
        lock (_gate)
        {
            if (_activityRef is null || !_activityRef.TryGetTarget(out var current) || !ReferenceEquals(current, activity))
                return;
            pending = _pendingMicPermission;
        }
        var granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
        if (pending != null)
            CompletePermissionRequest(pending, granted);
    }

    public string? TryReadClipboardText(Context context)
    {
        try
        {
            var clipboard = context.GetSystemService(Context.ClipboardService) as ClipboardManager;
            if (clipboard?.HasPrimaryClip != true)
                return null;
            var item = clipboard.PrimaryClip?.GetItemAt(0);
            return item?.CoerceToText(context)?.Trim();
        }
        catch
        {
            return null;
        }
    }

    public bool TryCopyClipboardText(Context context, string label, string text)
    {
        try
        {
            var clipboard = context.GetSystemService(Context.ClipboardService) as ClipboardManager;
            if (clipboard is null)
                return false;
            using var clip = ClipData.NewPlainText(label, text);
            clipboard.PrimaryClip = clip;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void CompletePermissionRequest(TaskCompletionSource<bool> pending, bool granted)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_pendingMicPermission, pending))
                _pendingMicPermission = null;
        }
        pending.TrySetResult(granted);
    }
}
