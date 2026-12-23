using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace AIRadio.Android.UI;

/// <summary>
/// 移动端聊天页：轻点输入坞以外的地方就释放输入框的焦点，系统软键盘随之收起
/// （安卓端在输入法客户端被清空时收起键盘，不用自己去碰系统的键盘开关）。
/// 只认轻点——滑动消息列表不算；点在输入坞里（输入框内部、光标、选字）和按钮上也不算，
/// 按钮照常各管各的事。草稿和光标位置不动，再点输入框键盘照常弹出。
/// </summary>
internal static class ChatKeyboardDismiss
{
    /// <summary>挂到聊天页的根上；<paramref name="inputDock"/> 是输入框与发送键所在的区域。</summary>
    public static void Attach(Control page, Control inputDock)
        => page.AddHandler(InputElement.TappedEvent, (_, e) => OnTapped(page, inputDock, e));

    internal static void OnTapped(Control page, Control inputDock, TappedEventArgs e)
    {
        // 焦点不在输入框上，键盘本来就没开着
        if (!inputDock.IsKeyboardFocusWithin)
            return;
        if (e.Source is Visual source && IsWithin(source, inputDock))
            return;
        if (MobileOverlayHost.IsFromButton(e))
            return;
        TopLevel.GetTopLevel(page)?.FocusManager?.ClearFocus();
    }

    private static bool IsWithin(Visual source, Visual boundary)
    {
        for (var current = (Visual?)source; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, boundary))
                return true;
        }
        return false;
    }
}
