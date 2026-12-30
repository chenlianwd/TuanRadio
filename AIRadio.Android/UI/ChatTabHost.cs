using AIRadio.Desktop.Models;

namespace AIRadio.Android.UI;

/// <summary>
/// 对话页签读到、调用的那一小片宿主。页签只认这个接口，不认具体的安卓宿主，
/// 这样它能编进桌面的无头界面测试工程（宿主主文件带着安卓 API，编不进去）。
/// </summary>
public interface IChatTabHost
{
    string DjName { get; }
    string CurrentCharacterId { get; }
    string DjEmotion { get; }
    bool IsTtsSpeaking { get; }
    bool IsChatBusy { get; }
    /// <summary>输入框积雪线的动效开关，来自设置里的星空动效。</summary>
    bool StarfieldEnabled { get; }

    IReadOnlyList<CharacterProfile> GetCharacters();
    /// <summary>主播简介，按当前界面语言取。</summary>
    string DescribeCharacter(CharacterProfile? character);
    Task SelectCharacterAsync(string characterId);

    IReadOnlyList<ChatMessage> GetChatMessagesSnapshot();
    void ClearChatMessages();
    Task<string> SendChatAsync(string userText, CancellationToken cancellationToken = default);

    Task ConfirmDjSettingGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default);
    void CancelDjSettingGroup(ChatSettingActionGroup group);
    Task RevertDjSettingGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default);

    bool TryCopyClipboard(string label, string text);
}
