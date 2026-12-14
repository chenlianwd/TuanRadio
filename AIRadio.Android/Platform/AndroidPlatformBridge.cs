using System.Text;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Provider;
using AndroidX.Core.App;
using AndroidX.Core.Content;

namespace AIRadio.Android.Platform;

/// <summary>
/// Android Activity 级能力桥接：剪贴板读写、分享文本与文件、选择文本或二进制文件、运行时权限申请，
/// 以及后台播放引导要打开的系统设置页。
/// </summary>
public sealed class AndroidPlatformBridge
{
    public const int RequestRecordAudioCode = 4102;
    private const int RequestMusicFolderCode = 4103;
    private const int RequestTextFileCode = 4104;
    private const int RequestFileBytesCode = 4105;
    // 播放列表与 OPML 都是几 KB 到几十 KB 的小文件；超过这个大小的不当文本文件读
    private const int MaxTextFileChars = 5 * 1024 * 1024;

    private readonly object _gate = new();
    private WeakReference<Activity>? _activityRef;
    private TaskCompletionSource<bool>? _pendingMicPermission;
    private TaskCompletionSource<bool>? _pendingMusicFolder;
    private TaskCompletionSource<string?>? _pendingTextFile;
    private TaskCompletionSource<byte[]?>? _pendingFileBytes;
    private int _pendingFileBytesMax;

    public void AttachActivity(Activity activity)
    {
        lock (_gate)
            _activityRef = new WeakReference<Activity>(activity);
    }

    // 只收回麦克风权限的等待：权限弹窗不会让界面停下，离开了就当没问。
    // 文件与文件夹选择器是另一个全屏界面，打开时本界面一定会停下，结果要等回到前台才送到，所以这里不动它们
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

    // 弹出系统文件选择器让用户选一个文本文件（播放列表、OPML），内容在结果回来后读出。
    // 取消、没有可用的界面时返回 null；读不了（打不开、超过大小上限）时抛异常；同一时间只挂一次选择
    public Task<string?> PickTextFileAsync(string[] mimeTypes)
    {
        Activity? activity;
        TaskCompletionSource<string?> pending;
        lock (_gate)
        {
            if (_pendingTextFile is not null)
                return _pendingTextFile.Task;
            activity = _activityRef is not null && _activityRef.TryGetTarget(out var target) ? target : null;
            if (activity is null || activity.IsFinishing || activity.IsDestroyed)
                return Task.FromResult<string?>(null);
            pending = _pendingTextFile = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            using var intent = new Intent(Intent.ActionOpenDocument);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            intent.SetType("*/*");
            intent.PutExtra(Intent.ExtraMimeTypes, mimeTypes);
            activity.StartActivityForResult(intent, RequestTextFileCode);
        }
        catch (Exception ex)
        {
            lock (_gate)
                _pendingTextFile = null;
            pending.TrySetException(ex);
        }
        return pending.Task;
    }

    // 文件选择器的结果。选择器可能比发起它的进程活得久，所以这里不依赖任何界面状态
    public async Task ReadPickedTextFileResultAsync(Context context, int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != RequestTextFileCode)
            return;
        TaskCompletionSource<string?>? pending;
        lock (_gate)
            pending = _pendingTextFile;
        if (pending is null)
            return;

        string? text = null;
        Exception? error = null;
        try
        {
            var uri = data?.Data;
            if (resultCode == Result.Ok && uri is not null)
            {
                var resolver = context.ContentResolver
                    ?? throw new InvalidOperationException("Android content resolver is unavailable.");
                using var stream = resolver.OpenInputStream(uri)
                    ?? throw new IOException("The selected file could not be opened.");
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var buffer = new char[MaxTextFileChars + 1];
                var read = await reader.ReadBlockAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
                if (read > MaxTextFileChars)
                    throw new InvalidDataException("The selected file is too large.");
                text = new string(buffer, 0, read);
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingTextFile, pending))
                    _pendingTextFile = null;
            }
            if (error is not null)
                pending.TrySetException(error);
            else
                pending.TrySetResult(text);
        }
    }

    // 弹出系统文件选择器让用户选一个文件（头像图片、角色卡），按字节读回。
    // 取消、没有可用的界面时返回 null；读不了或超过 maxBytes 时抛异常；同一时间只挂一次选择
    public Task<byte[]?> PickFileBytesAsync(string[] mimeTypes, int maxBytes)
    {
        Activity? activity;
        TaskCompletionSource<byte[]?> pending;
        lock (_gate)
        {
            if (_pendingFileBytes is not null)
                return _pendingFileBytes.Task;
            activity = _activityRef is not null && _activityRef.TryGetTarget(out var target) ? target : null;
            if (activity is null || activity.IsFinishing || activity.IsDestroyed)
                return Task.FromResult<byte[]?>(null);

            _pendingFileBytesMax = maxBytes;
            pending = _pendingFileBytes = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            using var intent = new Intent(Intent.ActionOpenDocument);
            intent.AddFlags(ActivityFlags.GrantReadUriPermission);
            intent.SetType("*/*");
            intent.PutExtra(Intent.ExtraMimeTypes, mimeTypes);
            activity.StartActivityForResult(intent, RequestFileBytesCode);
        }
        catch (Exception ex)
        {
            lock (_gate)
                _pendingFileBytes = null;
            pending.TrySetException(ex);
        }
        return pending.Task;
    }

    // 二进制文件选择器的结果。选择器可能比发起它的进程活得久，所以这里不依赖任何界面状态
    public async Task ReadPickedFileBytesResultAsync(Context context, int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode != RequestFileBytesCode)
            return;
        TaskCompletionSource<byte[]?>? pending;
        int maxBytes;
        lock (_gate)
        {
            pending = _pendingFileBytes;
            maxBytes = _pendingFileBytesMax;
        }
        if (pending is null)
            return;

        byte[]? bytes = null;
        Exception? error = null;
        try
        {
            var uri = data?.Data;
            if (resultCode == Result.Ok && uri is not null)
            {
                var resolver = context.ContentResolver
                    ?? throw new InvalidOperationException("Android content resolver is unavailable.");
                using var stream = resolver.OpenInputStream(uri)
                    ?? throw new IOException("The selected file could not be opened.");
                // 多读一个字节判断超限，不把整份超大文件读进内存
                using var buffer = new MemoryStream();
                var chunk = new byte[64 * 1024];
                int read;
                while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
                {
                    if (buffer.Length + read > maxBytes)
                        throw new InvalidDataException("The selected file is too large.");
                    buffer.Write(chunk, 0, read);
                }
                bytes = buffer.ToArray();
            }
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pendingFileBytes, pending))
                    _pendingFileBytes = null;
            }
            if (error is not null)
                pending.TrySetException(error);
            else
                pending.TrySetResult(bytes);
        }
    }

    // 把应用私有目录里的一个文件经系统分享面板送出去（保存到文件、发到别的应用）。
    // 文件由清单里登记的 FileProvider 对外暴露；没有可用的界面时返回 false
    public bool TryShareFile(Context appContext, string title, string filePath, string mimeType)
    {
        Activity? activity;
        lock (_gate)
            activity = _activityRef is not null && _activityRef.TryGetTarget(out var target) ? target : null;
        if (activity is null || activity.IsFinishing || activity.IsDestroyed || !File.Exists(filePath))
            return false;

        try
        {
            var uri = FileProvider.GetUriForFile(appContext, $"{appContext.PackageName}.fileprovider", new Java.IO.File(filePath));
            using var send = new Intent(Intent.ActionSend);
            send.SetType(mimeType);
            send.PutExtra(Intent.ExtraStream, uri);
            send.AddFlags(ActivityFlags.GrantReadUriPermission);
            using var chooser = Intent.CreateChooser(send, title);
            activity.StartActivity(chooser);
            return true;
        }
        catch
        {
            return false;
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

    // 后台播放引导要打开的系统设置页。有界面在时从界面上开；哪一页都打不开时返回 false
    public bool TryOpenBackgroundPlaybackPage(Context appContext, BackgroundPlaybackPage page)
    {
        Activity? activity;
        lock (_gate)
            activity = _activityRef is not null && _activityRef.TryGetTarget(out var target) ? target : null;
        return AndroidBatteryPages.TryOpen(activity, appContext, page);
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
