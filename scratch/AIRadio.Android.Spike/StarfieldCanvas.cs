using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace TuanRadio.AndroidSpike;

/// <summary>
/// Mobile port of desktop StarfieldView's star particle physics and pre-allocated opacity bucket
/// renderer, extended with configurable particle density for S5 performance tier testing.
/// </summary>
internal sealed class StarfieldCanvas : Control
{
    public const int StandardStarCount = 55;
    public const int LowPowerStarCount = 24;
    private const int OpacityBucketCount = 16;

    private readonly StarParticle[] _stars = new StarParticle[StandardStarCount];
    private readonly SolidColorBrush[] _brushes = new SolidColorBrush[OpacityBucketCount];
    private readonly Random _rng = new(20261225);
    private float[] _spectrum = new float[32];
    private int _activeStarCount = StandardStarCount;
    private double _canvasW = 360;
    private double _canvasH = 180;
    private double _elapsedSeconds;
    private bool _initialized;

    public Action? OnFrameRendered { get; set; }

    public StarfieldCanvas()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
        RebuildBrushes(Color.Parse("#D6E4FF"));
    }

    public int ActiveStarCount
    {
        get => _activeStarCount;
        set
        {
            var clamped = Math.Clamp(value, 0, StandardStarCount);
            if (_activeStarCount == clamped)
                return;
            _activeStarCount = clamped;
            InvalidateVisual();
        }
    }

    public void SetBaseColor(Color color)
    {
        RebuildBrushes(color);
        InvalidateVisual();
    }

    public void StepAndInvalidate(double dtSeconds, float[] spectrum)
    {
        _spectrum = spectrum;
        if (Bounds.Width > 1 && Bounds.Height > 1)
        {
            _canvasW = Bounds.Width;
            _canvasH = Bounds.Height;
        }

        if (!_initialized)
            InitStars(_canvasW, _canvasH);

        if (_activeStarCount > 0)
        {
            var frameScale = Math.Clamp(dtSeconds / 0.033, 0.25, 2.5);
            _elapsedSeconds += dtSeconds;
            StepStars(frameScale, _canvasW, _canvasH);
        }

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        if (!_initialized)
            InitStars(Bounds.Width, Bounds.Height);

        for (var i = 0; i < _activeStarCount; i++)
        {
            ref readonly var star = ref _stars[i];
            var r = Math.Max(0.4, star.CurrentSize * 0.5);
            var brush = PickBrush(star.CurrentOpacity);
            if (brush is not null)
                context.DrawEllipse(brush, null, new Point(star.X + r, star.Y + r), r, r);
        }

        OnFrameRendered?.Invoke();
    }

    private void InitStars(double w, double h)
    {
        for (var i = 0; i < _stars.Length; i++)
        {
            _stars[i] = new StarParticle
            {
                X = _rng.NextDouble() * w,
                Y = _rng.NextDouble() * h,
                SpeedX = (_rng.NextDouble() - 0.5) * 0.15,
                SpeedY = -0.08 - _rng.NextDouble() * 0.25,
                BaseSize = 1.0 + _rng.NextDouble() * 2.0,
                BaseOpacity = 0.10 + _rng.NextDouble() * 0.24,
                BandIndex = _rng.Next(32),
                Phase = _rng.NextDouble() * Math.PI * 2,
                CurrentOpacity = 0.18,
                CurrentSize = 1.5,
            };
        }

        _initialized = true;
    }

    private void StepStars(double frameScale, double w, double h)
    {
        var time = _elapsedSeconds;
        for (var i = 0; i < _activeStarCount; i++)
        {
            ref var star = ref _stars[i];
            var bandVal = star.BandIndex < _spectrum.Length ? _spectrum[star.BandIndex] : 0f;
            var pulse = 0.5 + 0.5 * Math.Sin(time * 1.5 + star.Phase);
            var targetOpacity = star.BaseOpacity + bandVal * 0.60 + pulse * 0.05;
            var targetSize = star.BaseSize + bandVal * 3.0;

            star.CurrentOpacity += (targetOpacity - star.CurrentOpacity) * 0.12;
            star.CurrentSize += (targetSize - star.CurrentSize) * 0.10;

            star.X += (star.SpeedX + bandVal * 0.30 * Math.Sin(time + star.Phase)) * frameScale;
            star.Y += star.SpeedY * frameScale;

            if (star.Y < -5)
            {
                star.Y = h + 5;
                star.X = _rng.NextDouble() * w;
            }
            if (star.X < -5) star.X = w + 5;
            if (star.X > w + 5) star.X = -5;
        }
    }

    private void RebuildBrushes(Color baseColor)
    {
        for (var i = 0; i < OpacityBucketCount; i++)
        {
            var alpha = (byte)Math.Clamp((int)Math.Round(((i + 1.0) / OpacityBucketCount) * 235), 10, 255);
            _brushes[i] = new SolidColorBrush(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));
        }
    }

    private SolidColorBrush? PickBrush(double opacity)
    {
        if (opacity <= 0.01)
            return null;
        var index = (int)Math.Clamp(Math.Round(opacity * (OpacityBucketCount - 1)), 0, OpacityBucketCount - 1);
        return _brushes[index];
    }

    private struct StarParticle
    {
        public double X;
        public double Y;
        public double SpeedX;
        public double SpeedY;
        public double BaseSize;
        public double BaseOpacity;
        public int BandIndex;
        public double Phase;
        public double CurrentOpacity;
        public double CurrentSize;
    }
}
