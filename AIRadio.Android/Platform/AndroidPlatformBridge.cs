using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using AndroidX.Core.App;
using AndroidX.Core.Content;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android Activity 级能力桥接：剪贴板读写、分享文本与运行时权限申请。
/// </summary>
public sealed class AndroidPlatformBridge
{
    public const int RequestRecordAudioCode = 4102;
    private const int RequestMusicFolderCode = 4103;

    private readonly object _gate = new();
    private WeakReference<Activity>? _activityRef;
    private TaskCompletionSource<bool>? _pendingMicPermission;
    private TaskCompletionSource<bool>? _pendingMusicFolder;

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

    public Task<bool> PickMusicFolderAsync()
    {
        Activity? activity;
        TaskCompletionSource<bool> pending;
        lock (_gate)
        {
            if (_pendingMusicFolder is not null)
                return _pendingMusicFolder.Task;
            activity = _activityRef is not null && _activityRef.TryGetTarget(out var target) ? target : null;
            if (activity is null || activity.IsFinishing || activity.IsDestroyed)
                return Task.FromResult(false);
            pending = _pendingMusicFolder = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            using var intent = new Intent(Intent.ActionOpenDocumentTree);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
            activity.StartActivityForResult(intent, RequestMusicFolderCode);
        }
        catch (Exception ex)
        {
            lock (_gate)
                _pendingMusicFolder = null;
            pending.TrySetException(ex);
        }
        return pending.Task;
    }

    public async Task ImportMusicFolderResultAsync(
        Context context, int requestCode, Result resultCode, Intent? data, Func<string, Task> importFolder)
    {
        if (requestCode != RequestMusicFolderCode)
            return;
        TaskCompletionSource<bool>? pending;
        lock (_gate)
            pending = _pendingMusicFolder;

        var imported = false;
        Exception? error = null;
        try
        {
            string? folderUri = null;
            using (var folder = data?.Data)
            {
                if (resultCode == Result.Ok && folder is not null && DocumentsContract.IsTreeUri(folder))
                {
                    var resolver = context.ContentResolver
                        ?? throw new InvalidOperationException("Android content resolver is unavailable.");
                    resolver.TakePersistableUriPermission(folder, ActivityFlags.GrantReadUriPermission);
                    folderUri = folder.ToString();
                }
            }

            // The Activity result can outlive the process which launched the picker.
            if (folderUri is not null)
            {
                await importFolder(folderUri).ConfigureAwait(false);
                imported = true;
            }
        }
        catch (Exception ex) when (pending is not null)
        {
            error = ex;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingMusicFolder, pending))
                    _pendingMusicFolder = null;
            }
            if (error is not null)
                pending?.TrySetException(error);
            else
                pending?.TrySetResult(imported);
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

    // 弹出系统分享面板。没有可用的界面，或系统里没有应用能接住时返回 false
    public bool TryShareText(string title, string text)
    {
        Activity? activity;
        lock (_gate)
            activity = _activityRef is not null && _activityRef.TryGetTarget(out var target) ? target : null;
        if (activity is null || activity.IsFinishing || activity.IsDestroyed)
            return false;

        try
        {
            using var send = new Intent(Intent.ActionSend);
            send.SetType("text/plain");
            send.PutExtra(Intent.ExtraText, text);
            using var chooser = Intent.CreateChooser(send, title);
            activity.StartActivity(chooser);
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
