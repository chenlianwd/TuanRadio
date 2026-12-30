using System.Text.RegularExpressions;
using AIRadio.Android.Platform;
using AIRadio.Desktop.Models;
using AIRadio.Desktop.Services;
using AIRadio.Desktop.Services.Music;

namespace AIRadio.Android.Services;

public sealed partial class AndroidRadioHost
{
    private readonly List<ChatMessage> _chatMessages = new();
    private readonly object _chatGate = new();
    private int _chatBusy;
    public string LastDjLine { get; private set; } = string.Empty;
    public bool IsChatBusy => Volatile.Read(ref _chatBusy) != 0;
    public event Action? ChatUpdated;

    // 没配大模型时各处共用的指引：对话、点歌兜底和歌曲故事说的是同一句话
    private static string AiNotConfiguredHint => AppLanguage.T(
        "尚未配置 AI 大模型。请前往「设置」一键免费领取智谱 GLM，或填写你自己的 API Key。",
        "No AI model is configured yet. Go to Settings to claim a free Zhipu GLM key in one tap, or enter your own API key.");

    public IReadOnlyList<ChatMessage> GetChatMessagesSnapshot()
    {
        lock (_chatGate)
            return _chatMessages.ToArray();
    }

    public void ClearChatMessages()
    {
        lock (_chatGate)
            _chatMessages.Clear();
        ChatUpdated?.Invoke();
    }

    internal void PushDjStationContext()
        => Dj.UpdateStationContext(Audio.CurrentTrack, GetRecentlyPlayedSnapshot());

    private void AddChatMessage(ChatMessage msg)
    {
        lock (_chatGate)
        {
            _chatMessages.Add(msg);
            if (_chatMessages.Count > 60)
                _chatMessages.RemoveAt(0);
        }
        ChatUpdated?.Invoke();
    }

    public async Task<string> SendChatAsync(string userText, CancellationToken cancellationToken = default)
    {
        var trimmed = (userText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || Interlocked.CompareExchange(ref _chatBusy, 1, 0) != 0)
            return string.Empty;

        try
        {
            var selectionVersion = Audio.TrackSelectionVersion;
            AddChatMessage(new ChatMessage
            {
                Role = MessageRole.User,
                Content = trimmed,
                Timestamp = DateTime.Now
            });
            NotifyUpdated();

            await _profileReady.WaitAsync(cancellationToken).ConfigureAwait(false);
            var djId = Dj.DjId;
            var djName = Dj.DjName;
            if (await StationCompanion.ReplyAsync(trimmed, djId, ListeningProfile, Audio, Recommendation.RemainingProgram)
                .ConfigureAwait(false) is { } note)
            {
                AddChatMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant, AuthorName = djName, AuthorId = djId,
                    Content = note, Timestamp = DateTime.Now
                });
                return string.Empty;
            }
            var taste = StationTasteRules.Parse(trimmed);
            if (taste != null || RecommendationService.IsStationFeedback(trimmed))
            {
                var tasteReply = taste is { } preference ? Recommendation.AdjustStation(preference)
                    : Recommendation.StationFeedback(trimmed, Audio.CurrentTrack);
                if (taste.HasValue && Dj is DJService djService)
                    djService.UpdateStationTaste(taste.Value);
                AddChatMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant, AuthorName = Dj.DjName, AuthorId = Dj.DjId,
                    Content = tasteReply, Timestamp = DateTime.Now
                });
                await ReadLocalReplyAsync(tasteReply).ConfigureAwait(false);
                return string.Empty;
            }
            await SourceCredentials.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (ListeningProfile.ChatLearningEnabled)
            {
                ListeningProfile.RecordListenerChat(trimmed);
                _ = RefreshChatImpressionAsync();
            }

            if (!IsAiConfigured)
            {
                var settingsHandled = await TryRunLocalSettingCommandAsync(trimmed, cancellationToken).ConfigureAwait(false);
                if (settingsHandled ||
                    await TryRunLocalCommandAsync(trimmed, selectionVersion, cancellationToken).ConfigureAwait(false))
                    return string.Empty;

                var hint = AiNotConfiguredHint;
                AddChatMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    AuthorName = Dj.DjName,
                    AuthorId = Dj.DjId,
                    Content = hint,
                    Timestamp = DateTime.Now
                });
                return hint;
            }

            // 配了大模型时，整句正好是本地设置口令的（「单曲循环」「定时30分钟」「音量调到30」）直接落实，不等模型发设置块：
            // 免费向导默认的轻量模型常口头答应「已设置」却漏发。规则只认整句口令，认得出点歌的句子本来就认不出，照旧交给模型
            if (await TryRunLocalSettingCommandAsync(trimmed, cancellationToken).ConfigureAwait(false))
                return string.Empty;

            // 整句正好是一句播控说法（「暂停」「下一首」「继续播放」）的也直接执行，不问模型：没网络或模型不稳时照样能控制播放
            if (DjChatIntentRules.TryParsePlaybackControl(trimmed) is not null &&
                await TryRunLocalCommandAsync(trimmed, selectionVersion, cancellationToken).ConfigureAwait(false))
                return string.Empty;

            // 与桌面端对齐：每次对话前同步当前在播曲目与最近播放历史，确保 DJ 能感知「正在放的这首歌」
            PushDjStationContext();
            var rawReply = await Dj.GenerateChatResponseAsync(trimmed, cancellationToken).ConfigureAwait(false);
            if (Dj.LastChatFailure is not null)
            {
                // 调用失败也按本地规则接一手：明确的点歌和几句常用的设置口令照样执行，不把失败提示当成 DJ 的回复
                var settingsHandled = await TryRunLocalSettingCommandAsync(trimmed, cancellationToken).ConfigureAwait(false);
                if (settingsHandled ||
                    await TryRunLocalCommandAsync(trimmed, selectionVersion, cancellationToken).ConfigureAwait(false))
                    return string.Empty;
            }

            var reply = ReadDjReply(rawReply).RespectSongRequest(trimmed);

            // 先落实对话里要改的设置（含轻量模型漏发 set_pref 时的音量兜底），再决定这句回复读不读
            var settings = await ApplyDjSettingChangesAsync(reply, trimmed).ConfigureAwait(false);

            // 只含控制块的回复没有可显示的话（例如只回了一条暂停指令）；带了设置回执或确认卡片时气泡照出
            var hasText = !string.IsNullOrWhiteSpace(reply.DisplayText);
            var speech = Task.CompletedTask;
            if (hasText || settings.AppliedGroup is not null || settings.PendingConfirmGroup is not null)
            {
                AddChatMessage(new ChatMessage
                {
                    Role = MessageRole.Assistant,
                    AuthorName = Dj.DjName,
                    AuthorId = Dj.DjId,
                    Content = reply.DisplayText,
                    Timestamp = DateTime.Now,
                    AppliedSettings = settings.AppliedGroup,
                    PendingSettings = settings.PendingConfirmGroup,
                    SettingNotices = hasText ? settings.Notices : null
                });

                LastDjLine = reply.DisplayText;
                if (hasText && Dj.TtsEnabled)
                    speech = SpeakDjTextAsync(reply.DisplayText, CancellationToken.None);
            }

            // 没改成、或这个版本改不了的设置，DJ 多半已经在上面说了「调好了」，得讲清楚实际没生效
            if (!hasText && settings.Notices.Count > 0)
                AddChatMessage(new ChatMessage
                {
                    Role = MessageRole.System,
                    Content = string.Join("\n", settings.Notices),
                    Timestamp = DateTime.Now
                });

            // DJ 答应了放歌却漏发指令时，从听众原话补出来。调用失败时 DJ 说的是「再说一遍」，不补
            var command = reply.Command;
            if (Dj.LastChatFailure is null)
            {
                var patch = DjChatIntentRules.PatchOmittedCommand(
                    trimmed, reply.DisplayText, command, reply.HasSettingChanges);
                if (patch is not null)
                {
                    command = patch.PreferArtistMatch && patch.Command.Action == DjPlaybackAction.Play
                        ? new DjPlaybackCommand(DjPlaybackAction.PlaySet, patch.Command.Query, Array.Empty<string>(), 1)
                        {
                            FallbackKind = DjSetFallbackKind.Artist,
                        }
                        : patch.Command;
                }
            }

            // 听众明明在拒绝某首歌（"别放晴天了"），模型点的却正是被拒的那一首：不执行，在回复下面说明。
            // DJ 顺势换一首别的歌不受影响。判定规则在核心库，与桌面端共用
            if (DjChatIntentRules.PlaysRefusedSong(trimmed, command, Audio.CurrentTrack?.Title))
            {
                command = null;
                AddChatMessage(new ChatMessage
                {
                    Role = MessageRole.System,
                    Content = AppLanguage.T(
                        "听上去你并不想听这首歌，这次没有点播。",
                        "Sounds like you didn't want that song, so it wasn't queued."),
                    Timestamp = DateTime.Now
                });
            }

            if (command is not null && !cancellationToken.IsCancellationRequested)
            {
                if (command.Action is DjPlaybackAction.Play or DjPlaybackAction.PlaySet or DjPlaybackAction.RecommendMore)
                {
                    // 整条点播只登记一次。在放行下一轮聊天前完成登记，保留模型回复期间的手动选曲。
                    var version = await ReservePlaybackSelectionAsync(selectionVersion, cancellationToken).ConfigureAwait(false);
                    if (version is null)
                        return reply.DisplayText;

                    selectionVersion = version.Value;
                }

                _ = Task.Run(() => ExecuteDjCommandAsync(command, speech, selectionVersion, trimmed), cancellationToken);
            }

            return reply.DisplayText;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return string.Empty;
        }
        catch (Exception ex)
        {
            var detail = FormatLlmError(ex);
            var err = AppLanguage.T($"回复失败：{detail}", $"Reply failed: {detail}");
            AddChatMessage(new ChatMessage
            {
                Role = MessageRole.System,
                Content = err,
                Timestamp = DateTime.Now
            });
            return err;
        }
        finally
        {
            Volatile.Write(ref _chatBusy, 0);
            NotifyUpdated();
        }
    }

    // 取出气泡文本、播放指令和要改的设置。情绪标签、控制块和旧格式指令都不进气泡。
    private DjChatReply ReadDjReply(string rawReply)
    {
        if (string.IsNullOrWhiteSpace(rawReply))
            return new DjChatReply(string.Empty, null, Array.Empty<DjSettingChangeRequest>());

        var parsed = DjChatReplyParser.Parse(rawReply);
        // 情绪标签不进气泡，留给主播头像的表情
        _chatEmotion = parsed.Emotion;

        // 旧格式 [PLAY: …] / [QUEUE: …]：提示词没教过，只为兼容保留，按单首点歌处理
        var command = parsed.Command;
        var legacy = PlayDirectiveRegex().Match(rawReply);
        if (command is null && legacy.Success && !string.IsNullOrWhiteSpace(legacy.Groups[1].Value))
        {
            command = new DjPlaybackCommand(
                DjPlaybackAction.Play, legacy.Groups[1].Value.Trim(), Array.Empty<string>(), 0);
        }

        // 只含指令的回复没有可显示的话：不回退到原文，否则指令会原样露进气泡
        return parsed with
        {
            DisplayText = AnyDirectiveRegex().Replace(parsed.DisplayText, string.Empty).Trim(),
            Command = command
        };
    }

    // 整条点播只登记一次选曲：在放行下一轮聊天前完成登记，保留这期间的手动选曲。
    // 期间用户已经另选过就登记不上（返回 null），这条指令不执行。
    private async Task<long?> ReservePlaybackSelectionAsync(long expectedVersion, CancellationToken cancellationToken)
    {
        await _playbackSessionReady.ConfigureAwait(false);
        long? reserved = null;
        await Dispatcher.InvokeAsync(() =>
        {
            if (!cancellationToken.IsCancellationRequested)
                reserved = Audio.TryBeginTrackSelection(expectedVersion);
        }).ConfigureAwait(false);
        return reserved;
    }

    // 几句常用的设置口令（音量、静音、定时、循环、深浅色）按本地规则改。规则在核心库、与桌面端共用；
    // 没配模型、模型调用失败、配了模型但这句正好是整句口令，三种情况都走这里。
    // 认出来就交给对话改设置的处理流程（校验、回执、撤销），回一句，返回 true
    private async Task<bool> TryRunLocalSettingCommandAsync(string text, CancellationToken cancellationToken)
    {
        var requests = DjLocalSettingRules.Parse(text, MediaVolume.Percent);
        if (requests.Count == 0)
            return false;

        var outcome = await ProcessDjSettingRequestsAsync(requests, cancellationToken).ConfigureAwait(false);
        var line = DjLocalSettingRules.DescribeOutcome(outcome);
        AddChatMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            AuthorName = Dj.DjName,
            AuthorId = Dj.DjId,
            Content = line,
            Timestamp = DateTime.Now,
            AppliedSettings = outcome.AppliedGroup,
            PendingSettings = outcome.PendingConfirmGroup,
            SettingNotices = outcome.Notices.Count > 0 ? outcome.Notices : null
        });
        await ReadLocalReplyAsync(line).ConfigureAwait(false);
        return true;
    }

    private async Task ReadLocalReplyAsync(string line)
    {
        LastDjLine = line;
        if (Dj.TtsEnabled)
        {
            try
            {
                await SpeakDjTextAsync(line, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 朗读失败不影响回执
                AppendLog($"Local reply speech failed: {ex.GetType().Name}");
            }
        }
    }

    // 没有可用的大模型（没配置，或调用失败）时按本地规则点歌。规则在核心库、与桌面端共用：
    // 求推荐、编排一组、点歌依次认，认不出就不点。认出时回一句并交给后台执行，返回 true。
    // 整句是一句播控说法（「暂停」「下一首」「继续播放」）的也从这里走，配了模型时同样直接执行。
    private async Task<bool> TryRunLocalCommandAsync(string text, long selectionVersion, CancellationToken cancellationToken)
    {
        // 播控说法排在点歌规则前面：「继续放」是让接着播，不是去找一首叫「继续」的歌
        var control = DjChatIntentRules.TryParsePlaybackControl(text);
        var command = control is { } action
            ? new DjPlaybackCommand(action, null, Array.Empty<string>(), 0)
            : DjChatIntentRules.BuildLocalPlaybackCommand(text, DjChatReplyParser.DefaultPlaySetSize);
        if (command is null)
            return false;

        // 裸歌名是弱命中：搜不到对得上的歌就不算点歌，免得闲聊里提到的名字把歌切了
        IReadOnlyList<OnlineTrack>? verifiedHits = null;
        if (command.RequiresConfidentMatch)
        {
            List<OnlineTrack> hits;
            try
            {
                hits = await MusicBroker.SearchAsync(command.Query!, 3, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return false;
            }

            verifiedHits = DjChatIntentRules.SelectConfidentCandidates(command.Query!, hits);
            if (verifiedHits.Count == 0)
                return false;
        }

        // 预检期间若听众另选了歌，放弃本次点播，不再说出已经失效的承诺。暂停、继续、下一首不挑曲目，不用登记。
        var reserved = selectionVersion;
        if (control is null)
        {
            var version = await ReservePlaybackSelectionAsync(selectionVersion, cancellationToken).ConfigureAwait(false);
            if (version is not { } selection)
                return true;
            reserved = selection;
        }

        var line = DescribeLocalCommand(command);
        AddChatMessage(new ChatMessage
        {
            Role = MessageRole.Assistant,
            AuthorName = Dj.DjName,
            AuthorId = Dj.DjId,
            Content = line,
            Timestamp = DateTime.Now
        });
        LastDjLine = line;
        var speech = Dj.TtsEnabled ? SpeakDjTextAsync(line, CancellationToken.None) : Task.CompletedTask;
        _ = Task.Run(() => ExecuteDjCommandAsync(command, speech, reserved, text, verifiedHits), cancellationToken);
        return true;
    }

    // 本地规则认出指令后 DJ 回的那一句，措辞与桌面端的本地兜底一致
    private static string DescribeLocalCommand(DjPlaybackCommand command)
    {
        var label = DjChatIntentRules.NormalizeSongQuery(command.Title ?? command.Query);
        return command.Action switch
        {
            DjPlaybackAction.Pause or DjPlaybackAction.Resume or DjPlaybackAction.Next =>
                DjChatIntentRules.DescribePlaybackControl(command.Action),
            DjPlaybackAction.RecommendMore => AppLanguage.T("好，换一首你没听过的。", "Sure, something you haven't heard."),
            DjPlaybackAction.PlaySet when command.FallbackKind == DjSetFallbackKind.Artist && command.Count <= 1
                => AppLanguage.T($"好，我来找{label}的歌。", $"OK, finding songs by {label}."),
            DjPlaybackAction.PlaySet when command.FallbackKind == DjSetFallbackKind.Artist
                => AppLanguage.T(
                    $"好，我来给你编排一组{label}的歌（{command.Count} 首）。",
                    $"OK, queuing a {command.Count}-song set by {label}."),
            DjPlaybackAction.PlaySet => AppLanguage.T(
                $"好，我来给你编排一组「{label}」（{command.Count} 首）。",
                $"OK, queuing a {command.Count}-track set for “{label}”."),
            _ => AppLanguage.T($"好，我来找《{label}》。", $"OK, let me find “{label}”."),
        };
    }

    [GeneratedRegex(@"\[(?:PLAY|QUEUE)\s*:\s*([^\]]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex PlayDirectiveRegex();

    [GeneratedRegex(@"\[[A-Z_]+(?:\s*:[^\]]*)?\]", RegexOptions.IgnoreCase)]
    private static partial Regex AnyDirectiveRegex();
}
