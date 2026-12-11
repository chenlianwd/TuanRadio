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
        lock (_gate)
        {
            if (_activityRef is not null &&
                _activityRef.TryGetTarget(out var current) &&
                ReferenceEquals(current, activity))
            {
                _activityRef = null;
            }
        }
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
            activity = _activityRef is not null && _activityRef.TryGetTarget(out var target) ? target : null;
            if (activity is null || activity.IsFinishing || activity.IsDestroyed)
                return Task.FromResult(false);

            _pendingMicPermission ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs = _pendingMicPermission;
        }

        activity.RunOnUiThread(() =>
        {
            try
            {
                ActivityCompat.RequestPermissions(activity, [Manifest.Permission.RecordAudio], RequestRecordAudioCode);
            }
            catch
            {
                CompletePermissionRequest(false);
            }
        });
        return tcs.Task;
    }

    public void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        if (requestCode != RequestRecordAudioCode)
            return;

        var granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
        CompletePermissionRequest(granted);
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

    private void CompletePermissionRequest(bool granted)
    {
        TaskCompletionSource<bool>? pending;
        lock (_gate)
        {
            pending = _pendingMicPermission;
            _pendingMicPermission = null;
        }
        pending?.TrySetResult(granted);
    }
}
