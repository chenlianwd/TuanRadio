namespace AIRadio.Android.UI;

/// <summary>
/// 登记随界面语言重刷的静态文案：界面构建时登记取词委托并立即套用一次，
/// 语言变化时由各页的 ApplyLanguage 整批重跑。
/// </summary>
internal sealed class UiLabels
{
    private readonly List<Action> _apply = new();

    public void Register(Action apply)
    {
        _apply.Add(apply);
        apply();
    }

    public void Apply()
    {
        foreach (var apply in _apply)
            apply();
    }
}
