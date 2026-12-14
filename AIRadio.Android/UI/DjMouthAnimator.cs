namespace AIRadio.Android.UI;

/// <summary>
/// 主播头像的口型包络。桌面端用语音的真实音量驱动口型，手机上的语音输出拿不到音量，
/// 所以按「正在说话」用程序化的包络开合：音节约 170 到 270 毫秒一个，每个音节的峰高不一，
/// 每三到七个音节停顿一下；说完后收回到闭嘴。
/// 包络交给出入的量化函数变成口型档位（与桌面端真实音量走的是同一个函数，档位里的滞回由它负责）。
/// </summary>
public sealed class DjMouthAnimator
{
    public const int FramesPerSecond = 30;

    private readonly Func<float, int, int> _quantize;
    private readonly Random _random;
    private float _smoothed;
    private int _level;
    private int _framesInSyllable;
    private int _syllableFrames;
    private float _peak;
    private int _syllablesUntilPause = 3;
    private bool _pausing;

    /// <param name="quantize">把平滑后的包络（0 到 1）和上一帧的档位变成这一帧的口型档位。</param>
    public DjMouthAnimator(Func<float, int, int> quantize, int seed)
    {
        _quantize = quantize;
        _random = new Random(seed);
    }

    /// <summary>当前口型档位，由量化函数给出。</summary>
    public int Level => _level;

    /// <summary>平滑后的包络，0 到 1。</summary>
    public float Envelope => _smoothed;

    /// <summary>推进一帧（每秒 FramesPerSecond 帧），返回这一帧的口型档位。</summary>
    public int Tick(bool isSpeaking)
    {
        var target = 0f;
        if (isSpeaking)
        {
            if (_syllableFrames == 0)
                StartSyllable();

            if (++_framesInSyllable >= _syllableFrames)
            {
                _framesInSyllable = 0;
                if (_pausing)
                    _pausing = false;
                else if (--_syllablesUntilPause <= 0)
                {
                    _pausing = true;
                    _syllablesUntilPause = _random.Next(3, 8);
                }

                StartSyllable();
            }

            // 音节内先冲到峰值再落回去；停顿期间目标是 0
            if (!_pausing)
            {
                var phase = _framesInSyllable / (float)_syllableFrames;
                target = _peak * (phase < RisePortion ? phase / RisePortion : 1f - (phase - RisePortion) / (1f - RisePortion));
            }
        }
        else
        {
            _framesInSyllable = _syllableFrames = 0;
            _pausing = false;
        }

        // 与桌面端同一个平滑系数：30 帧下张合利落，又不至于一格一跳
        _smoothed += (target - _smoothed) * 0.45f;
        _level = _quantize(_smoothed, _level);
        return _level;
    }

    private const float RisePortion = 0.35f;

    private void StartSyllable()
    {
        _syllableFrames = _random.Next(5, 9);
        _peak = 0.55f + (float)_random.NextDouble() * 0.45f;
    }
}
