using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIRadio.Desktop.Models;

namespace AIRadio.Desktop.Services;

/// <summary>单轮对话设置变更处理结果：按低风险直执回执、中风险待确认提案、温和失败提示三路分流。</summary>
/// <param name="VolumeValueUnrecognized">模型给了音量键但值认不出。这一项先不出提示：调用方可能按听众原话把音量补上，补不上再提示。</param>
public sealed record DjSettingExecutionOutcome(
    ChatSettingActionGroup? AppliedGroup,
    ChatSettingActionGroup? PendingConfirmGroup,
    IReadOnlyList<string> Notices,
    bool VolumeValueUnrecognized = false)
{
    public static readonly DjSettingExecutionOutcome Empty = new(null, null, System.Array.Empty<string>());
}

/// <summary>
/// AI DJ 对话式设置管理控制器：唯一白名单真相源。
/// 负责上下文快照生成、请求校验与归一化、低风险直执、中风险确认执行与原子撤销。
/// </summary>
public interface IDjSettingController
{
    /// <summary>当前生效的默认编排歌单首数（2..10），供 ChatViewModel 多曲编排与 DJService 提示词读取。</summary>
    int CuratedSetSize { get; }

    /// <summary>生成紧凑的当前电台设置快照（约 80–120 tokens），注入 DJ 聊天系统提示词。</summary>
    string BuildContextSummary();

    /// <summary>
    /// 评估并处理模型产出的设置变更列表（单轮至多取前 3 项）：
    /// 低风险合法变更立即执行并产出可撤销回执；中风险合法变更封装为待确认提案（不改真实状态）；
    /// 非法/未注册/敏感项静默忽略；前置校验失败项（如城市不存在）产出温和提示。
    /// </summary>
    Task<DjSettingExecutionOutcome> ProcessRequestsAsync(
        IReadOnlyList<DjSettingChangeRequest> requests,
        CancellationToken cancellationToken = default);

    /// <summary>用户点击确认卡片「确认修改」后执行中风险变更组，成功切为 Applied（可撤销）。</summary>
    Task ConfirmGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default);

    /// <summary>用户点击确认卡片「取消」后将提案组标为 Cancelled（不动任何设置）。</summary>
    void CancelGroup(ChatSettingActionGroup group);

    /// <summary>用户点击回执条「撤销」后将已应用的变更组按旧值原子回滚并切为 Reverted。</summary>
    Task RevertGroupAsync(ChatSettingActionGroup group, CancellationToken cancellationToken = default);
}
