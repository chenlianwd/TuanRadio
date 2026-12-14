using AIRadio.Desktop.Views;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AIRadio.Android.UI;

/// <summary>
/// 主播的像素头像：画法与桌面共用同一份控件，这里只管让它动起来。
/// 口型按「正在说话」用程序化的包络开合，表情取宿主给的 DJ 情绪，空闲时隔几秒眨一次眼。
/// 计时器只在挂到界面上、应用在前台时走；说话时每秒 30 帧，其余时候放慢到只管眨眼。
/// </summary>
public sealed class DjAvatarView : Border
{
    private static readonly TimeSpan SpeakingFrame = TimeSpan.FromMilliseconds(1000 / DjMouthAnimator.FramesPerSecond);
    private static readonly TimeSpan IdleFrame = TimeSpan.FromMilliseconds(150);

    private readonly DjPixelAvatarView _avatar = new();
    private readonly DjMouthAnimator _mouth = new(DjPixelAvatarView.ComputeMouthLevel, Environment.TickCount);
    private readonly Random _random = new();
    private readonly DispatcherTimer _timer = new() { Interval = IdleFrame };
    private bool _isSpeaking;
    private bool _isAttached;
    private bool _isForeground = true;
    private int _idleTicksUntilBlink = 20;
    private bool _blinking;

    public DjAvatarView()
    {
        Child = _avatar;
        ClipToBounds = true;
        _timer.Tick += (_, _) => OnTick();
        AttachedToVisualTree += (_, _) => { _isAttached = true; SyncTimer(); };
        DetachedFromVisualTree += (_, _) => { _isAttached = false; SyncTimer(); };
    }

    public string? CharacterId
    {
        get => _avatar.CharacterId;
        set => _avatar.CharacterId = value;
    }

    public string Emotion
    {
        get => _avatar.Emotion;
        set => _avatar.Emotion = value;
    }

    public bool IsSpeaking
    {
        get => _isSpeaking;
        set
        {
            if (_isSpeaking == value)
                return;
            _isSpeaking = value;
            _avatar.IsSpeaking = value;
            SyncTimer();
        }
    }

    /// <summary>设置页的编辑器预览还没保存的头像：直接给三帧的路径。传全空的路径回到按主播编号取。</summary>
    public void SetPreviewFrames(string? idlePath, string? speakingPath, string? blinkPath, bool pixelate)
    {
        _avatar.CustomImagePath = idlePath;
        _avatar.SpeakingImagePath = speakingPath;
        _avatar.BlinkImagePath = blinkPath;
        _avatar.PixelateCustomImage = pixelate;
    }

    // 应用退到后台、或这一页不在前台时停掉计时器
    public void SetForegroundActive(bool active)
    {
        if (_isForeground == active)
            return;
        _isForeground = active;
        SyncTimer();
    }

    // 换了一帧、路径却没变时（同一槽位又选了一张同格式的图）属性不会通知：让头像重画，重新读文件
    internal void RefreshFrames() => _avatar.InvalidateVisual();

    private void SyncTimer()
    {
        // 说话中、或者话音刚落口型还没收回时按每秒 30 帧走，其余时候放慢
        _timer.Interval = _isSpeaking || _mouth.Level != 0 ? SpeakingFrame : IdleFrame;
        if (_isAttached && _isForeground)
        {
            if (!_timer.IsEnabled)
                _timer.Start();
        }
        else if (_timer.IsEnabled)
            _timer.Stop();
    }

    private void OnTick()
    {
        if (_isSpeaking || _mouth.Level != 0)
            _avatar.MouthOpenLevel = _mouth.Tick(_isSpeaking);
        else
            StepBlink();
        SyncTimer();
    }

    private void StepBlink()
    {
        if (_blinking)
        {
            _blinking = false;
            _avatar.IsBlinking = false;
            return;
        }

        if (--_idleTicksUntilBlink <= 0)
        {
            _blinking = true;
            _avatar.IsBlinking = true;
            _idleTicksUntilBlink = _random.Next(20, 41);
        }
    }
}
