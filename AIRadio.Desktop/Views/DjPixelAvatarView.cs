using System;
using System.Collections.Generic;
using System.IO;
using AIRadio.Desktop.Services;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;

namespace AIRadio.Desktop.Views;

/// <summary>
/// 复古 16×16 像素风 AI DJ 头像控件（纯 Avalonia DrawingContext 自绘，零 WebView 依赖）。
/// 支持 6 位预设主播差异化像素立绘、自定义主播图片（原图写实 / 24×24 复古像素风开关 / 可选多帧张嘴与眨眼）、
/// 实时 4 档口型（0..3）+ 6 种情绪眉眼 + 自然眨眼 + 开麦耳机红灯，
/// 并随深浅主题自动切换演播室底板色，渲染热路径复用不可变画刷且按行合并同色像素块。
/// </summary>
public sealed class DjPixelAvatarView : Control
{
    public const int GridSize = 16;
    public const int CustomPixelGridSize = 24;
    private const int MaxPixelatedLongEdge = 256;
    private const int MaxCachedBitmaps = 64;

    public static readonly StyledProperty<string?> CharacterIdProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, string?>(nameof(CharacterId), "haru");

    public static readonly StyledProperty<string> EmotionProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, string>(nameof(Emotion), "neutral");

    public static readonly StyledProperty<int> MouthOpenLevelProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, int>(nameof(MouthOpenLevel), 0);

    public static readonly StyledProperty<bool> IsBlinkingProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, bool>(nameof(IsBlinking), false);

    public static readonly StyledProperty<bool> IsSpeakingProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, bool>(nameof(IsSpeaking), false);

    /// <summary>可选：直接指定待机头像路径（用于设置页未保存草稿实时预览）。</summary>
    public static readonly StyledProperty<string?> CustomImagePathProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, string?>(nameof(CustomImagePath));

    /// <summary>可选：直接指定张嘴帧路径（用于设置页草稿预览）。</summary>
    public static readonly StyledProperty<string?> SpeakingImagePathProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, string?>(nameof(SpeakingImagePath));

    /// <summary>可选：直接指定眨眼帧路径（用于设置页草稿预览）。</summary>
    public static readonly StyledProperty<string?> BlinkImagePathProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, string?>(nameof(BlinkImagePath));

    /// <summary>可选：直接指定自定义图片是否启用复古像素化（null 时跟随注册表配置）。</summary>
    public static readonly StyledProperty<bool?> PixelateCustomImageProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, bool?>(nameof(PixelateCustomImage));

    /// <summary>可选：是否叠加冬日圣诞迷你像素帽（null 时自动跟随当前主题特性）。</summary>
    public static readonly StyledProperty<bool?> ShowFestiveHatProperty =
        AvaloniaProperty.Register<DjPixelAvatarView, bool?>(nameof(ShowFestiveHat));

    private sealed class PixelCharacterSpec
    {
        public required string[] BaseRows { get; init; }
        public required IReadOnlyDictionary<char, ImmutableSolidColorBrush> Palette { get; init; }
        public required ImmutableSolidColorBrush LightBackground { get; init; }
        public bool HasGlasses { get; init; }
        public bool IsFallbackMic { get; init; }
    }

    private readonly record struct BitmapCacheKey(string Path, long LastWriteTicksUtc, bool Pixelate);

    private static readonly IReadOnlyDictionary<string, PixelCharacterSpec> Characters = BuildCharacters();
    private static readonly PixelCharacterSpec FallbackSpec = BuildFallbackSpec();
    private static readonly object BitmapCacheGate = new();
    private static readonly Dictionary<BitmapCacheKey, Bitmap?> BitmapCache = new();
    private static readonly Queue<BitmapCacheKey> BitmapCacheOrder = new();

    private static readonly ImmutableSolidColorBrush SantaHatRedBrush = new(Color.Parse("#FFD93848"));
    private static readonly ImmutableSolidColorBrush SantaHatHighlightBrush = new(Color.Parse("#FFFF6B73"));
    private static readonly ImmutableSolidColorBrush SantaHatShadowBrush = new(Color.Parse("#FFA61F2E"));
    private static readonly ImmutableSolidColorBrush SantaHatTrimBrush = new(Color.Parse("#FFFFF9F2"));
    private static readonly ImmutableSolidColorBrush SantaHatTrimShadowBrush = new(Color.Parse("#FFE0D6D0"));

    // 复用实例渲染缓冲，避免 30fps 口型说话期间每帧重复分配 16×16 矩阵
    private readonly char[,] _renderBuffer = new char[GridSize, GridSize];
    private bool _subscribedRegistry;
    private bool _subscribedPalette;

    static DjPixelAvatarView()
    {
        AffectsRender<DjPixelAvatarView>(
            CharacterIdProperty,
            EmotionProperty,
            MouthOpenLevelProperty,
            IsBlinkingProperty,
            IsSpeakingProperty,
            CustomImagePathProperty,
            SpeakingImagePathProperty,
            BlinkImagePathProperty,
            PixelateCustomImageProperty,
            ShowFestiveHatProperty);
    }

    public DjPixelAvatarView()
    {
        ActualThemeVariantChanged += OnThemeVariantChanged;
    }

    public string? CharacterId
    {
        get => GetValue(CharacterIdProperty);
        set => SetValue(CharacterIdProperty, value);
    }

    public string Emotion
    {
        get => GetValue(EmotionProperty);
        set => SetValue(EmotionProperty, value);
    }

    public int MouthOpenLevel
    {
        get => GetValue(MouthOpenLevelProperty);
        set => SetValue(MouthOpenLevelProperty, Math.Clamp(value, 0, 3));
    }

    public bool IsBlinking
    {
        get => GetValue(IsBlinkingProperty);
        set => SetValue(IsBlinkingProperty, value);
    }

    public bool IsSpeaking
    {
        get => GetValue(IsSpeakingProperty);
        set => SetValue(IsSpeakingProperty, value);
    }

    public string? CustomImagePath
    {
        get => GetValue(CustomImagePathProperty);
        set => SetValue(CustomImagePathProperty, value);
    }

    public string? SpeakingImagePath
    {
        get => GetValue(SpeakingImagePathProperty);
        set => SetValue(SpeakingImagePathProperty, value);
    }

    public string? BlinkImagePath
    {
        get => GetValue(BlinkImagePathProperty);
        set => SetValue(BlinkImagePathProperty, value);
    }

    public bool? PixelateCustomImage
    {
        get => GetValue(PixelateCustomImageProperty);
        set => SetValue(PixelateCustomImageProperty, value);
    }

    public bool? ShowFestiveHat
    {
        get => GetValue(ShowFestiveHatProperty);
        set => SetValue(ShowFestiveHatProperty, value);
    }

    internal bool ResolveShowFestiveHat()
        => ShowFestiveHat ?? AccentPalettes.CurrentProfile.HasChristmasDecor;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (!_subscribedRegistry)
        {
            CustomCharacterVisualRegistry.Changed += OnCustomVisualRegistryChanged;
            _subscribedRegistry = true;
        }
        if (!_subscribedPalette)
        {
            AccentPalettes.Changed += OnAccentPaletteChanged;
            _subscribedPalette = true;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_subscribedRegistry)
        {
            CustomCharacterVisualRegistry.Changed -= OnCustomVisualRegistryChanged;
            _subscribedRegistry = false;
        }
        if (_subscribedPalette)
        {
            AccentPalettes.Changed -= OnAccentPaletteChanged;
            _subscribedPalette = false;
        }
    }

    private void OnAccentPaletteChanged(string _) => OnCustomVisualRegistryChanged();

    private void OnCustomVisualRegistryChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            InvalidateVisual();
        else
            Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e) => InvalidateVisual();

    /// <summary>
    /// 按口型档位与眨眼状态选择自定义多帧头像路径（张嘴帧优先于眨眼帧，缺失则回退待机帧）。
    /// </summary>
    internal static string? SelectCustomFramePath(
        string? idlePath,
        string? speakingPath,
        string? blinkPath,
        int mouthOpenLevel,
        bool isBlinking)
    {
        if (mouthOpenLevel >= 1 && !string.IsNullOrWhiteSpace(speakingPath))
            return speakingPath;
        if (isBlinking && !string.IsNullOrWhiteSpace(blinkPath))
            return blinkPath;
        return string.IsNullOrWhiteSpace(idlePath) ? null : idlePath;
    }

    /// <summary>
    /// 计算居中正方形裁切源区域，防止非 1:1 自定义图片拉伸变形。
    /// </summary>
    internal static Rect ComputeCenterSquareSourceRect(double width, double height)
    {
        if (width <= 0 || height <= 0)
            return new Rect(0, 0, 0, 0);
        var side = Math.Min(width, height);
        return new Rect((width - side) / 2.0, (height - side) / 2.0, side, side);
    }

    /// <summary>
    /// 计算保持原图宽高比的像素化降采样尺寸：将短边缩放到 targetShortEdge（默认 24px），
    /// 长边等比缩放并封顶，配合居中正方形裁切确保非 1:1 图片像素化后不拉伸变形。
    /// </summary>
    internal static PixelSize ComputePixelatedSize(int sourceWidth, int sourceHeight, int targetShortEdge = CustomPixelGridSize)
    {
        var w = Math.Max(1, sourceWidth);
        var h = Math.Max(1, sourceHeight);
        var shortEdge = Math.Max(1, targetShortEdge);

        if (w == h)
            return new PixelSize(shortEdge, shortEdge);

        if (w < h)
        {
            var scaledHeight = Math.Clamp((int)Math.Round((double)h * shortEdge / w), shortEdge, MaxPixelatedLongEdge);
            return new PixelSize(shortEdge, scaledHeight);
        }

        var scaledWidth = Math.Clamp((int)Math.Round((double)w * shortEdge / h), shortEdge, MaxPixelatedLongEdge);
        return new PixelSize(scaledWidth, shortEdge);
    }

    internal static void ClearCustomBitmapCache()
    {
        lock (BitmapCacheGate)
        {
            foreach (var bmp in BitmapCache.Values)
            {
                try { bmp?.Dispose(); } catch { }
            }
            BitmapCache.Clear();
            BitmapCacheOrder.Clear();
        }
    }

    /// <summary>
    /// 统一规范情绪与视觉表情名（兼容 DJService 情绪词与 DjVisualCue 表情词）。
    /// </summary>
    public static string NormalizeEmotion(string? emotion)
    {
        if (string.IsNullOrWhiteSpace(emotion))
            return "neutral";

        return emotion.Trim().ToLowerInvariant() switch
        {
            "happy" or "smile" or "excited" or "joy" => "happy",
            "calm" or "relaxed" or "gentle" or "sleep" => "calm",
            "sad" or "melancholy" => "sad",
            "surprised" or "surprise" => "surprised",
            "angry" or "intense" or "fierce" => "angry",
            _ => "neutral"
        };
    }

    /// <summary>
    /// 将平滑后的 TTS 音量包络（0..1）映射为 4 档像素口型（0 闭嘴 / 1 微张 / 2 半开 / 3 大张），
    /// 带轻度滞回阈值防止音量临界抖动引起嘴型高频闪烁。
    /// </summary>
    public static int ComputeMouthLevel(float smoothedLevel, int currentLevel)
    {
        var level = Math.Clamp(smoothedLevel, 0f, 1f);
        var clampedCurrent = Math.Clamp(currentLevel, 0, 3);

        // 滞回区间：上升门槛略高于下降门槛，使口型跳动利落有节奏
        if (level >= (clampedCurrent >= 3 ? 0.50f : 0.56f))
            return 3;
        if (level >= (clampedCurrent >= 2 ? 0.24f : 0.29f))
            return 2;
        if (level >= (clampedCurrent >= 1 ? 0.055f : 0.085f))
            return 1;
        return 0;
    }

    /// <summary>
    /// 解析预设主播 ID（同时兼容直接传 ID 或显示名，未知则回退空字符串触发复古麦克风兜底绘制）。
    /// </summary>
    public static string ResolvePresetId(string? idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName))
            return string.Empty;

        var trimmed = idOrName.Trim();
        if (Characters.ContainsKey(trimmed))
            return trimmed.ToLowerInvariant();

        return trimmed.ToLowerInvariant() switch
        {
            "lumen" => "haru",
            "aster" => "hiyori",
            "noir" => "mao",
            "atlas" => "mark",
            "sonnet" => "natori",
            "vega" => "ren",
            _ => string.Empty
        };
    }

    internal static char[,] BuildPixelGrid(
        string? characterId,
        string? emotion,
        int mouthLevel,
        bool isBlinking,
        bool isSpeaking)
    {
        var grid = new char[GridSize, GridSize];
        FillPixelGrid(grid, ResolveSpec(characterId), emotion, mouthLevel, isBlinking, isSpeaking);
        return grid;
    }

    internal static bool AreAllGridKeysMapped(
        string? characterId,
        string? emotion,
        int mouthLevel,
        bool isBlinking,
        bool isSpeaking)
    {
        var spec = ResolveSpec(characterId);
        if (spec.BaseRows.Length != GridSize)
            return false;
        for (var y = 0; y < GridSize; y++)
        {
            if (spec.BaseRows[y].Length != GridSize)
                return false;
        }
        var grid = new char[GridSize, GridSize];
        FillPixelGrid(grid, spec, emotion, mouthLevel, isBlinking, isSpeaking);
        for (var y = 0; y < GridSize; y++)
        {
            for (var x = 0; x < GridSize; x++)
            {
                if (!spec.Palette.ContainsKey(grid[y, x]))
                    return false;
            }
        }
        return true;
    }

    private static void FillPixelGrid(
        char[,] grid,
        PixelCharacterSpec spec,
        string? emotion,
        int mouthLevel,
        bool isBlinking,
        bool isSpeaking)
    {
        for (var y = 0; y < GridSize; y++)
        {
            var row = spec.BaseRows[y];
            for (var x = 0; x < GridSize; x++)
                grid[y, x] = row[x];
        }

        if (spec.IsFallbackMic)
        {
            if (isSpeaking)
            {
                grid[2, 12] = 'L';
                grid[2, 13] = 'L';
                if (mouthLevel >= 1)
                {
                    grid[5, 3] = 'Q';
                    grid[5, 12] = 'Q';
                }
                if (mouthLevel >= 2)
                {
                    grid[4, 2] = 'P';
                    grid[6, 2] = 'P';
                    grid[4, 13] = 'P';
                    grid[6, 13] = 'P';
                }
            }
            return;
        }

        var normalizedEmotion = NormalizeEmotion(emotion);
        var clampedMouth = Math.Clamp(mouthLevel, 0, 3);

        // 1. 眼睛与眉形（左眼 x=5..6，右眼 x=9..10，y=6..7；眉形在 y=5）
        if (isBlinking)
        {
            grid[7, 5] = 'E';
            grid[7, 6] = 'E';
            grid[7, 9] = 'E';
            grid[7, 10] = 'E';
        }
        else
        {
            switch (normalizedEmotion)
            {
                case "happy":
                    grid[6, 5] = 'E';
                    grid[6, 6] = 'E';
                    grid[6, 9] = 'E';
                    grid[6, 10] = 'E';
                    grid[7, 4] = 'B';
                    grid[7, 11] = 'B';
                    break;
                case "calm":
                    grid[6, 5] = 'N';
                    grid[6, 6] = 'N';
                    grid[7, 5] = 'E';
                    grid[7, 6] = 'E';
                    grid[6, 9] = 'N';
                    grid[6, 10] = 'N';
                    grid[7, 9] = 'E';
                    grid[7, 10] = 'E';
                    break;
                case "sad":
                    grid[5, 5] = 'D';
                    grid[5, 10] = 'D';
                    grid[6, 5] = 'W';
                    grid[6, 6] = 'E';
                    grid[7, 5] = 'E';
                    grid[7, 6] = 'E';
                    grid[6, 9] = 'W';
                    grid[6, 10] = 'E';
                    grid[7, 9] = 'E';
                    grid[7, 10] = 'E';
                    break;
                case "surprised":
                    grid[5, 5] = 'N';
                    grid[5, 6] = 'N';
                    grid[5, 9] = 'N';
                    grid[5, 10] = 'N';
                    grid[6, 5] = 'W';
                    grid[6, 6] = 'E';
                    grid[7, 5] = 'E';
                    grid[7, 6] = 'E';
                    grid[6, 9] = 'W';
                    grid[6, 10] = 'E';
                    grid[7, 9] = 'E';
                    grid[7, 10] = 'E';
                    break;
                case "angry":
                    grid[5, 6] = 'D';
                    grid[5, 9] = 'D';
                    grid[6, 5] = 'W';
                    grid[6, 6] = 'E';
                    grid[7, 5] = 'E';
                    grid[7, 6] = 'E';
                    grid[6, 9] = 'W';
                    grid[6, 10] = 'E';
                    grid[7, 9] = 'E';
                    grid[7, 10] = 'E';
                    break;
                default:
                    grid[6, 5] = 'W';
                    grid[6, 6] = 'E';
                    grid[7, 5] = 'E';
                    grid[7, 6] = 'E';
                    grid[6, 9] = 'W';
                    grid[6, 10] = 'E';
                    grid[7, 9] = 'E';
                    grid[7, 10] = 'E';
                    break;
            }
        }

        // 2. 眼镜叠层（Noir 专属冷系细框眼镜）
        if (spec.HasGlasses)
        {
            grid[6, 4] = 'G';
            grid[7, 4] = 'G';
            grid[6, 7] = 'G';
            grid[6, 8] = 'G';
            grid[6, 11] = 'G';
            grid[7, 11] = 'G';
            grid[8, 5] = 'G';
            grid[8, 6] = 'G';
            grid[8, 9] = 'G';
            grid[8, 10] = 'G';
        }

        // 3. 嘴巴与实时口型（y=9..10，x=6..9，四档完全对称）
        switch (clampedMouth)
        {
            case 0:
                switch (normalizedEmotion)
                {
                    case "happy":
                        grid[9, 6] = 'M';
                        grid[10, 7] = 'M';
                        grid[10, 8] = 'M';
                        grid[9, 9] = 'M';
                        break;
                    case "sad":
                        grid[10, 6] = 'M';
                        grid[9, 7] = 'M';
                        grid[9, 8] = 'M';
                        grid[10, 9] = 'M';
                        break;
                    case "surprised":
                        grid[9, 7] = 'M';
                        grid[9, 8] = 'M';
                        grid[10, 7] = 'T';
                        grid[10, 8] = 'T';
                        break;
                    case "angry":
                        grid[9, 6] = 'M';
                        grid[9, 7] = 'M';
                        grid[9, 8] = 'M';
                        grid[9, 9] = 'M';
                        break;
                    default:
                        grid[9, 7] = 'M';
                        grid[9, 8] = 'M';
                        break;
                }
                break;
            case 1:
                grid[9, 7] = 'M';
                grid[9, 8] = 'M';
                grid[10, 7] = 'N';
                grid[10, 8] = 'N';
                break;
            case 2:
                grid[9, 7] = 'M';
                grid[9, 8] = 'M';
                grid[10, 7] = 'T';
                grid[10, 8] = 'T';
                break;
            case 3:
                grid[9, 6] = 'M';
                grid[9, 7] = 'M';
                grid[9, 8] = 'M';
                grid[9, 9] = 'M';
                grid[10, 6] = 'M';
                grid[10, 7] = 'T';
                grid[10, 8] = 'T';
                grid[10, 9] = 'M';
                break;
        }

        // 4. 开麦状态：两侧监听耳机点亮演播室红灯像素
        if (isSpeaking)
        {
            grid[7, 2] = 'L';
            grid[7, 13] = 'L';
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        if (TryRenderCustomAvatar(context))
            return;

        var spec = ResolveSpec(CharacterId);
        FillPixelGrid(_renderBuffer, spec, Emotion, MouthOpenLevel, IsBlinking, IsSpeaking);
        var grid = _renderBuffer;
        var isLight = ActualThemeVariant == ThemeVariant.Light;

        var size = Math.Min(Bounds.Width, Bounds.Height);
        var offsetX = (Bounds.Width - size) / 2.0;
        var offsetY = (Bounds.Height - size) / 2.0;
        var cell = size / GridSize;

        // 先铺完整底板消除小数缩放下像素格之间可能出现的亚像素缝隙
        var bgBrush = isLight ? spec.LightBackground : spec.Palette['.'];
        context.DrawRectangle(bgBrush, null, new Rect(0, 0, Bounds.Width, Bounds.Height));

        // 按行合并连续同色像素 run 绘制，减少 DrawingContext 调用次数且避免格间白缝
        for (var y = 0; y < GridSize; y++)
        {
            var py = offsetY + y * cell;
            var ph = offsetY + (y + 1) * cell - py;

            var x = 0;
            while (x < GridSize)
            {
                var key = grid[y, x];
                var runStart = x;
                while (x < GridSize && grid[y, x] == key)
                    x++;

                if (key == '.')
                    continue;

                if (!spec.Palette.TryGetValue(key, out var brush))
                    continue;

                var px = offsetX + runStart * cell;
                var pw = offsetX + x * cell - px;
                context.DrawRectangle(brush, null, new Rect(px, py, pw, ph));
            }
        }

        // 冬日圣诞主题迷你像素圣诞帽非破坏式叠绘（不改 6 套基础网格契约，兜底麦克风与自定义头像不戴）
        if (!spec.IsFallbackMic && ResolveShowFestiveHat())
            RenderFestiveHatOverlay(context, offsetX, offsetY, cell, IsSpeaking && MouthOpenLevel >= 2);
    }

    private static void RenderFestiveHatOverlay(
        DrawingContext context,
        double offsetX,
        double offsetY,
        double cell,
        bool bouncePom)
    {
        void DrawRun(int row, int xStart, int xEndExclusive, ImmutableSolidColorBrush brush)
        {
            var px = offsetX + xStart * cell;
            var py = offsetY + row * cell;
            var pw = offsetX + xEndExclusive * cell - px;
            var ph = offsetY + (row + 1) * cell - py;
            context.DrawRectangle(brush, null, new Rect(px, py, pw, ph));
        }

        // 帽顶（y=0）：向右轻歪，留出双侧耳机
        DrawRun(0, 6, 7, SantaHatHighlightBrush);
        DrawRun(0, 7, 10, SantaHatRedBrush);
        DrawRun(0, 10, 11, SantaHatShadowBrush);

        // 帽身（y=1）
        DrawRun(1, 5, 6, SantaHatHighlightBrush);
        DrawRun(1, 6, 10, SantaHatRedBrush);
        DrawRun(1, 10, 11, SantaHatShadowBrush);

        // 白色毛绒帽檐（y=2）
        DrawRun(2, 4, 10, SantaHatTrimBrush);
        DrawRun(2, 10, 11, SantaHatTrimShadowBrush);

        // 右侧垂落毛球：说话张嘴档位 >= 2 时上抬 1 格轻晃
        if (bouncePom)
        {
            DrawRun(0, 11, 13, SantaHatTrimBrush);
            DrawRun(1, 11, 12, SantaHatTrimShadowBrush);
        }
        else
        {
            DrawRun(1, 11, 13, SantaHatTrimBrush);
            DrawRun(2, 11, 12, SantaHatTrimShadowBrush);
        }
    }

    private bool TryRenderCustomAvatar(DrawingContext context)
    {
        string? idlePath = CustomImagePath;
        string? speakingPath = SpeakingImagePath;
        string? blinkPath = BlinkImagePath;
        bool pixelate = PixelateCustomImage ?? false;

        if (string.IsNullOrWhiteSpace(idlePath) &&
            CustomCharacterVisualRegistry.TryGet(CharacterId, out var info))
        {
            idlePath = info.IdleImagePath;
            speakingPath = info.SpeakingImagePath;
            blinkPath = info.BlinkImagePath;
            pixelate = PixelateCustomImage ?? info.Pixelate;
        }

        var selectedPath = SelectCustomFramePath(idlePath, speakingPath, blinkPath, MouthOpenLevel, IsBlinking);
        if (string.IsNullOrWhiteSpace(selectedPath))
            return false;

        var bitmap = LoadCachedBitmap(selectedPath, pixelate);
        if (bitmap == null)
            return false;

        var destRect = new Rect(0, 0, Bounds.Width, Bounds.Height);
        var srcRect = ComputeCenterSquareSourceRect(bitmap.Size.Width, bitmap.Size.Height);
        if (srcRect.Width <= 0 || srcRect.Height <= 0)
            return false;

        var mode = pixelate ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
        using (context.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = mode }))
        {
            context.DrawImage(bitmap, srcRect, destRect);
        }

        return true;
    }

    private static Bitmap? LoadCachedBitmap(string path, bool pixelate)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var ticks = File.GetLastWriteTimeUtc(path).Ticks;
            var key = new BitmapCacheKey(path, ticks, pixelate);

            lock (BitmapCacheGate)
            {
                if (BitmapCache.TryGetValue(key, out var cached))
                    return cached;
            }

            var bytes = File.ReadAllBytes(path);
            Bitmap? decoded;
            using (var ms = new MemoryStream(bytes, writable: false))
            {
                decoded = new Bitmap(ms);
            }

            Bitmap result = decoded;
            if (pixelate)
            {
                try
                {
                    var targetSize = ComputePixelatedSize(decoded.PixelSize.Width, decoded.PixelSize.Height);
                    var pixelated = decoded.CreateScaledBitmap(
                        targetSize,
                        BitmapInterpolationMode.MediumQuality);
                    decoded.Dispose();
                    result = pixelated;
                }
                catch
                {
                    result = decoded;
                }
            }

            lock (BitmapCacheGate)
            {
                if (BitmapCache.TryGetValue(key, out var raceCached))
                {
                    result.Dispose();
                    return raceCached;
                }

                BitmapCache[key] = result;
                BitmapCacheOrder.Enqueue(key);
                while (BitmapCacheOrder.Count > MaxCachedBitmaps)
                {
                    var oldest = BitmapCacheOrder.Dequeue();
                    if (BitmapCache.Remove(oldest, out var evicted))
                    {
                        try { evicted?.Dispose(); } catch { }
                    }
                }
            }

            return result;
        }
        catch
        {
            return null;
        }
    }

    private static PixelCharacterSpec ResolveSpec(string? idOrName)
    {
        var resolved = ResolvePresetId(idOrName);
        return !string.IsNullOrEmpty(resolved) && Characters.TryGetValue(resolved, out var spec)
            ? spec
            : FallbackSpec;
    }

    private static ImmutableSolidColorBrush Brush(string hex) => new(Color.Parse(hex));

    private static IReadOnlyDictionary<string, PixelCharacterSpec> BuildCharacters()
    {
        return new Dictionary<string, PixelCharacterSpec>(StringComparer.OrdinalIgnoreCase)
        {
            // Lumen（晨光金）：温暖蜜糖棕短波波头 + 晨光金监听耳机
            ["haru"] = new PixelCharacterSpec
            {
                LightBackground = Brush("#FFF4E9D6"),
                Palette = new Dictionary<char, ImmutableSolidColorBrush>
                {
                    ['.'] = Brush("#FF1E1912"),
                    ['O'] = Brush("#FF15121A"),
                    ['H'] = Brush("#FFB06E35"),
                    ['I'] = Brush("#FFE6A85C"),
                    ['D'] = Brush("#FF6E3E1B"),
                    ['S'] = Brush("#FFF8D4B4"),
                    ['N'] = Brush("#FFDFB08C"),
                    ['B'] = Brush("#FFF29B8E"),
                    ['P'] = Brush("#FFE8A33D"),
                    ['Q'] = Brush("#FFFFE099"),
                    ['K'] = Brush("#FF5E4424"),
                    ['E'] = Brush("#FF241A18"),
                    ['W'] = Brush("#FFFFFFFF"),
                    ['C'] = Brush("#FFD88C2A"),
                    ['A'] = Brush("#FFFFF3D6"),
                    ['M'] = Brush("#FF6B2E2E"),
                    ['T'] = Brush("#FFE87878"),
                    ['L'] = Brush("#FFFF5A5F")
                },
                BaseRows =
                [
                    "....KKKKKKK.....",
                    "...KHIIIIHHK....",
                    "..KHHIIHHHHHK...",
                    "..KHDDHHHDDHK...",
                    "..QHSSSHSSSHQ...",
                    ".QPHSSSSSSSHPQ..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSBSSSSBSPP..",
                    ".KPDSSSSSSSSPK..",
                    "..DDSSSSSSSSDD..",
                    "...D.NSSSSN.D...",
                    ".....ONSSNO.....",
                    "...OOAASSAAOO...",
                    "..OCCCAAAACCCO..",
                    "..OCCCCCCCCCCO.."
                ]
            },

            // Aster（夜幕紫）：温柔深靛紫长发 + 薰衣草监听耳机
            ["hiyori"] = new PixelCharacterSpec
            {
                LightBackground = Brush("#FFEAE4FA"),
                Palette = new Dictionary<char, ImmutableSolidColorBrush>
                {
                    ['.'] = Brush("#FF181426"),
                    ['O'] = Brush("#FF13101D"),
                    ['H'] = Brush("#FF483B78"),
                    ['I'] = Brush("#FF8270CC"),
                    ['D'] = Brush("#FF2B224D"),
                    ['S'] = Brush("#FFF7D9C4"),
                    ['N'] = Brush("#FFDEC0AE"),
                    ['B'] = Brush("#FFEBA2B8"),
                    ['P'] = Brush("#FF9D7BE8"),
                    ['Q'] = Brush("#FFDDD0FF"),
                    ['K'] = Brush("#FF413366"),
                    ['E'] = Brush("#FF221B36"),
                    ['W'] = Brush("#FFFFFFFF"),
                    ['C'] = Brush("#FF5B4794"),
                    ['A'] = Brush("#FFC8B8F5"),
                    ['M'] = Brush("#FF6B2E3E"),
                    ['T'] = Brush("#FFE67E96"),
                    ['L'] = Brush("#FFFF5A5F")
                },
                BaseRows =
                [
                    "....KKKKKKK.....",
                    "...KHHHHHHHK....",
                    "..KHHIIIIHHHK...",
                    "..KHHHDDHHHHK...",
                    "..QHHSSSSSHHQ...",
                    ".QPHSSSSSSSSPQ..",
                    ".PPHSSSSSSSSPP..",
                    ".PPHSSSSSSSSPP..",
                    ".PPHSBSSSSBHPP..",
                    ".KPHSSSSSSSSPK..",
                    "..DHSSSSSSSSHD..",
                    "..DH.NSSSSN.HD..",
                    "..DH.ONSSNO.HD..",
                    "..DHOAASSAAOHD..",
                    "..DOCCCAACCCOD..",
                    "..DOCCCCCCCCOD.."
                ]
            },

            // Noir（蓝灰钢）：利落斜分冷灰短发 + 标志性细框眼镜 + 钢蓝监听耳机
            ["mao"] = new PixelCharacterSpec
            {
                LightBackground = Brush("#FFE3EBF2"),
                HasGlasses = true,
                Palette = new Dictionary<char, ImmutableSolidColorBrush>
                {
                    ['.'] = Brush("#FF131920"),
                    ['O'] = Brush("#FF10141A"),
                    ['H'] = Brush("#FF364657"),
                    ['I'] = Brush("#FF6B8299"),
                    ['D'] = Brush("#FF1F2A36"),
                    ['S'] = Brush("#FFF0D4C2"),
                    ['N'] = Brush("#FFD2B2A0"),
                    ['B'] = Brush("#FFD9A5A0"),
                    ['P'] = Brush("#FF7F9BB3"),
                    ['Q'] = Brush("#FFC4DCF0"),
                    ['K'] = Brush("#FF2C3B4A"),
                    ['E'] = Brush("#FF18202B"),
                    ['W'] = Brush("#FFFFFFFF"),
                    ['G'] = Brush("#FF8BA6BD"),
                    ['C'] = Brush("#FF26313D"),
                    ['A'] = Brush("#FF7F9BB3"),
                    ['M'] = Brush("#FF5E323A"),
                    ['T'] = Brush("#FFD47A86"),
                    ['L'] = Brush("#FFFF5A5F")
                },
                BaseRows =
                [
                    "....KKKKKKK.....",
                    "...KHHHHHHHK....",
                    "..KHHIIIHHHHK...",
                    "..KHHHHDDHHHK...",
                    "..QHHHSSSSSHQ...",
                    ".QPHHSSSSSSHPQ..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSSSSSSSSPP..",
                    ".KPDSSSSSSSSPK..",
                    "..DDSSSSSSSSDD..",
                    ".....NSSSSN.....",
                    ".....ONSSNO.....",
                    "...OOCCNNCCOO...",
                    "..OCCCAAAACCCO..",
                    "..OCCCCCCCCCCO.."
                ]
            },

            // Atlas（青碧）：蓬松微卷深栗短发 + 青碧监听耳机 + 复古连帽卫衣
            ["mark"] = new PixelCharacterSpec
            {
                LightBackground = Brush("#FFE0F1F4"),
                Palette = new Dictionary<char, ImmutableSolidColorBrush>
                {
                    ['.'] = Brush("#FF111D21"),
                    ['O'] = Brush("#FF0F171A"),
                    ['H'] = Brush("#FF5C3D2E"),
                    ['I'] = Brush("#FF96694E"),
                    ['D'] = Brush("#FF38231A"),
                    ['S'] = Brush("#FFF2C8A2"),
                    ['N'] = Brush("#FFD4A37B"),
                    ['B'] = Brush("#FFE09C82"),
                    ['P'] = Brush("#FF43B8C9"),
                    ['Q'] = Brush("#FF9BEBF5"),
                    ['K'] = Brush("#FF1E5863"),
                    ['E'] = Brush("#FF1F1816"),
                    ['W'] = Brush("#FFFFFFFF"),
                    ['C'] = Brush("#FF2A6E7A"),
                    ['A'] = Brush("#FFE8F8FA"),
                    ['M'] = Brush("#FF693129"),
                    ['T'] = Brush("#FFE07A6E"),
                    ['L'] = Brush("#FFFF5A5F")
                },
                BaseRows =
                [
                    "...KKKKKKKKK....",
                    "..KHIHHIHHIHK...",
                    "..KHHHHHHHHHK...",
                    "..KHDHHDHHDHK...",
                    "..QHSSSSSSSSQ...",
                    ".QPDSSSSSSSSPQ..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSSSSSSSSPP..",
                    ".KPDSSSSSSSSPK..",
                    "...DSSSSSSSSD...",
                    ".....NSSSSN.....",
                    ".....ONSSNO.....",
                    "...OOCCSSCCOO...",
                    "..OCCACCCCACCO..",
                    "..OCCACCCCACCO.."
                ]
            },

            // Sonnet（玫瑰）：成熟偏分酒棕短发 + 玫瑰金监听耳机 + 复古西装翻领
            ["natori"] = new PixelCharacterSpec
            {
                LightBackground = Brush("#FFF6E4EB"),
                Palette = new Dictionary<char, ImmutableSolidColorBrush>
                {
                    ['.'] = Brush("#FF20141B"),
                    ['O'] = Brush("#FF170F14"),
                    ['H'] = Brush("#FF4A2A35"),
                    ['I'] = Brush("#FF8A5266"),
                    ['D'] = Brush("#FF29161C"),
                    ['S'] = Brush("#FFF4CEB3"),
                    ['N'] = Brush("#FFD6AA8D"),
                    ['B'] = Brush("#FFE89CA8"),
                    ['P'] = Brush("#FFE87B9E"),
                    ['Q'] = Brush("#FFFFC4D8"),
                    ['K'] = Brush("#FF6E3247"),
                    ['E'] = Brush("#FF24151B"),
                    ['W'] = Brush("#FFFFFFFF"),
                    ['C'] = Brush("#FF4A2635"),
                    ['A'] = Brush("#FFF5D8E2"),
                    ['M'] = Brush("#FF6B2C38"),
                    ['T'] = Brush("#FFE6788C"),
                    ['L'] = Brush("#FFFF5A5F")
                },
                BaseRows =
                [
                    "....KKKKKKK.....",
                    "...KHHHHHHHK....",
                    "..KHHIIIHHHHK...",
                    "..KHHDHHHHDHK...",
                    "..QHSSSHSSSSQ...",
                    ".QPDSSSSSSSSPQ..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSSSSSSSSPP..",
                    ".KPDSSSSSSSSPK..",
                    "...DSSSSSSSSD...",
                    ".....NSSSSN.....",
                    ".....ONSSNO.....",
                    "...OOCASSACOO...",
                    "..OCCCAPPACCCO..",
                    "..OCCCAAAACCCO.."
                ]
            },

            // Vega（炽红）：飒爽黑红挑染短发 + 炽红监听耳机 + 摇滚夹克领
            ["ren"] = new PixelCharacterSpec
            {
                LightBackground = Brush("#FFF7E5E2"),
                Palette = new Dictionary<char, ImmutableSolidColorBrush>
                {
                    ['.'] = Brush("#FF211413"),
                    ['O'] = Brush("#FF160E0E"),
                    ['H'] = Brush("#FF2B2733"),
                    ['I'] = Brush("#FFE0644F"),
                    ['D'] = Brush("#FF16141C"),
                    ['S'] = Brush("#FFF0C9AD"),
                    ['N'] = Brush("#FFCF9F80"),
                    ['B'] = Brush("#FFE08F82"),
                    ['P'] = Brush("#FFE0644F"),
                    ['Q'] = Brush("#FFFFAA99"),
                    ['K'] = Brush("#FF6E271E"),
                    ['E'] = Brush("#FF1C1418"),
                    ['W'] = Brush("#FFFFFFFF"),
                    ['C'] = Brush("#FF26222B"),
                    ['A'] = Brush("#FFE0644F"),
                    ['M'] = Brush("#FF6B2626"),
                    ['T'] = Brush("#FFED6E6E"),
                    ['L'] = Brush("#FFFF5A5F")
                },
                BaseRows =
                [
                    "...KKKKKKKKK....",
                    "..KHDDHIIHHHK...",
                    "..KHHHIIHHHHK...",
                    "..KHDHIIHDHHK...",
                    "..QHSSIISSSSQ...",
                    ".QPDSSSSSSSSPQ..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSSSSSSSSPP..",
                    ".PPDSSSSSSSSPP..",
                    ".KPDSSSSSSSSPK..",
                    "...DSSSSSSSSD...",
                    ".....NSSSSN.....",
                    ".....ONSSNO.....",
                    "...OOACSSCAOO...",
                    "..OCCACCCCACCO..",
                    "..OCCCCCCCCCCO.."
                ]
            }
        };
    }

    // 兜底复古像素演播室麦克风（未知角色或无署名旧消息时显示）
    private static PixelCharacterSpec BuildFallbackSpec() => new()
    {
        LightBackground = Brush("#FFEAEAF0"),
        IsFallbackMic = true,
        Palette = new Dictionary<char, ImmutableSolidColorBrush>
        {
            ['.'] = Brush("#FF161722"),
            ['O'] = Brush("#FF0E0F18"),
            ['P'] = Brush("#FF56F5C4"),
            ['Q'] = Brush("#FFB9FFE8"),
            ['K'] = Brush("#FF5C6278"),
            ['H'] = Brush("#FF9AA0B8"),
            ['L'] = Brush("#FFFF5A5F")
        },
        BaseRows =
        [
            "................",
            "......OOOO......",
            ".....OHQQHO.....",
            ".....OHKKHO.....",
            ".....OHQQHO.....",
            ".....OHKKHO.....",
            ".....OHQQHO.....",
            "....O.OOOO.O....",
            "....O......O....",
            ".....OOOOOO.....",
            ".......OO.......",
            ".......OO.......",
            ".....OOOOOO.....",
            "....OHHHHHHO....",
            "................",
            "................"
        ]
    };
}
