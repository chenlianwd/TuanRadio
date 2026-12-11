using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Button = Avalonia.Controls.Button;
using CheckBox = Avalonia.Controls.CheckBox;

namespace TuanRadio.AndroidSpike;

internal sealed record SampleTrackRow(int Index, string Title, string Artist, string Source, string Duration)
{
    public string DisplayLine => $"{Index:0000}. {Title}";
    public string DetailLine => $"{Artist} · {Source} · {Duration}";
    public override string ToString() => $"{Index}. {Title} - {Artist}";
}

/// <summary>
/// S7 prototype page: verifies Chinese IME input (chat box + API key paste box + clipboard),
/// virtualized long playlist scrolling, runtime dark/light theme switching, and TalkBack accessibility
/// (including selection/toggle state reading targeted by Avalonia.Android's IL2075 trim warning).
/// </summary>
internal sealed class InputAndListStagePanel : UserControl
{
    public const string LogTag = "TuanRadioS7";

    private static readonly string[] SampleTitles =
    [
        "夜曲", "晴天", "七里香", "稻香", "告白气球", "兰亭序", "青花瓷", "一路向北",
        "富士山下", "十年", "浮夸", "红玫瑰", "匆匆那年", "平凡之路", "成都", "理想三旬",
        "蓝莲花", "曾经的你", "海阔天空", "光辉岁月", "突然的自我", "挪威的森林", "起风了", "漠河舞厅",
        "Midnight City", "Clair de Lune", "Fly Me to the Moon", "Autumn Leaves", "Blue in Green", "Nuvole Bianche",
    ];

    private static readonly string[] SampleArtists =
    [
        "周杰伦", "陈奕迅", "王菲", "朴树", "赵雷", "陈鸿宇", "许巍", "Beyond",
        "伍佰", "买辣椒也用券", "柳爽", "林俊杰", "邓紫棋", "毛不易", "Miles Davis", "Debussy",
    ];

    private static readonly string[] SampleSources = ["网易", "酷狗", "酷我", "咪咕", "本地", "Audius"];

    private readonly List<SampleTrackRow> _allTracks = [];
    private List<SampleTrackRow> _filteredTracks = [];
    private readonly TextBox _chatInput;
    private readonly TextBlock _chatStatus;
    private readonly TextBox _apiKeyInput;
    private readonly TextBlock _apiKeyStatus;
    private readonly TextBox _filterInput;
    private readonly ListBox _trackList;
    private readonly TextBlock _listStatus;
    private readonly Button _themeButton;
    private readonly Button _sizeButton;
    private readonly Button _collapseInputsButton;
    private readonly ScrollViewer _inputsScroll;
    private readonly ToggleSwitch _a11yToggle;
    private readonly CheckBox _a11yCheck;
    private readonly TextBlock _a11yStateText;

    private int _themeModeIndex; // 0 = Follow System, 1 = Dark, 2 = Light
    private int _datasetSize = 800;
    private int _chatSentCount;
    private bool _maskKey = true;
    private bool _inputsCollapsed;
    private bool _isReadingClipboard;

    public InputAndListStagePanel()
    {
        _themeButton = new Button { Content = "主题：跟随系统", Margin = new Thickness(0, 0, 8, 6) };
        AutomationProperties.SetName(_themeButton, "切换深浅色主题");
        _themeButton.Click += (_, _) => CycleThemeVariant();

        _sizeButton = new Button { Content = "曲目数：800", Margin = new Thickness(0, 0, 8, 6) };
        AutomationProperties.SetName(_sizeButton, "切换长列表曲目数量");
        _sizeButton.Click += (_, _) => CycleDatasetSize();

        _collapseInputsButton = new Button { Content = "收起输入区", Margin = new Thickness(0, 0, 8, 6) };
        AutomationProperties.SetName(_collapseInputsButton, "收起或展开上方输入测试区");
        _collapseInputsButton.Click += (_, _) => ToggleInputsCollapsed();

        _a11yToggle = new ToggleSwitch
        {
            OnContent = "串场开",
            OffContent = "串场关",
            IsChecked = true,
            Margin = new Thickness(0, 0, 12, 4),
        };
        AutomationProperties.SetName(_a11yToggle, "电台串场开关");
        _a11yToggle.IsCheckedChanged += (_, _) => UpdateA11yStatus("ToggleSwitch");

        _a11yCheck = new CheckBox
        {
            Content = "仅走 Wi-Fi 缓存",
            IsChecked = false,
            Margin = new Thickness(0, 0, 8, 4),
        };
        AutomationProperties.SetName(_a11yCheck, "仅走无线网络缓存复选框");
        _a11yCheck.IsCheckedChanged += (_, _) => UpdateA11yStatus("CheckBox");

        _a11yStateText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };

        _chatInput = new TextBox
        {
            Watermark = "中文聊天输入框：试打拼音、候选词、退格与标点",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 84,
        };
        AutomationProperties.SetName(_chatInput, "电台聊天输入框");
        _chatInput.TextChanged += (_, _) => UpdateChatPreview();

        var sendChatButton = new Button { Content = "发送" };
        AutomationProperties.SetName(sendChatButton, "发送聊天消息");
        sendChatButton.Click += (_, _) => SendChatMessage();

        var clearChatButton = new Button { Content = "清空" };
        AutomationProperties.SetName(clearChatButton, "清空聊天输入框");
        clearChatButton.Click += (_, _) =>
        {
            _chatInput.Text = string.Empty;
            UpdateChatPreview();
        };

        _chatStatus = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = "聊天输入就绪：请切换中文输入法连续输入测试。",
        };

        _apiKeyInput = new TextBox
        {
            Watermark = "设置 API Key 粘贴框（支持掩码切换与剪贴板粘贴）",
            PasswordChar = '•',
        };
        AutomationProperties.SetName(_apiKeyInput, "模型密钥粘贴框");
        _apiKeyInput.TextChanged += (_, _) => UpdateApiKeyStatus();

        var pasteKeyButton = new Button { Content = "粘贴剪贴板" };
        AutomationProperties.SetName(pasteKeyButton, "从系统剪贴板粘贴密钥");
        pasteKeyButton.Click += async (_, _) => await PasteKeyFromClipboardAsync();

        var toggleMaskButton = new Button { Content = "显隐" };
        AutomationProperties.SetName(toggleMaskButton, "切换密钥明文或掩码显示");
        toggleMaskButton.Click += (_, _) =>
        {
            _maskKey = !_maskKey;
            _apiKeyInput.PasswordChar = _maskKey ? '•' : '\0';
            UpdateApiKeyStatus();
        };

        _apiKeyStatus = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Text = "Key 框就绪：可测试系统粘贴菜单或点击「粘贴剪贴板」。",
        };

        _filterInput = new TextBox
        {
            Watermark = "中文过滤长歌单（按歌名 / 歌手 / 音源）",
        };
        AutomationProperties.SetName(_filterInput, "歌单搜索过滤框");
        _filterInput.TextChanged += (_, _) => ApplyFilter();

        _listStatus = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };

        _trackList = new ListBox
        {
            ItemsSource = _filteredTracks,
            SelectionMode = SelectionMode.Single,
            ItemTemplate = new FuncDataTemplate<SampleTrackRow>((row, _) =>
            {
                if (row is null)
                    return new TextBlock();

                var title = new TextBlock
                {
                    Text = row.DisplayLine,
                    FontSize = 14,
                    FontWeight = FontWeight.Medium,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                var detail = new TextBlock
                {
                    Text = row.DetailLine,
                    FontSize = 12,
                    Opacity = 0.72,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                var panel = new StackPanel
                {
                    Spacing = 2,
                    Margin = new Thickness(4, 6),
                    Children = { title, detail },
                };
                AutomationProperties.SetName(panel, $"{row.DisplayLine}，{row.DetailLine}");
                return panel;
            }),
        };
        AutomationProperties.SetName(_trackList, "虚拟化测试长歌单");
        _trackList.SelectionChanged += (_, _) => UpdateListSelectionStatus();

        var topToolbar = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new WrapPanel { Children = { _themeButton, _sizeButton, _collapseInputsButton } },
            },
        };

        var inputsContent = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new WrapPanel { Children = { _a11yToggle, _a11yCheck } },
                _a11yStateText,
                new TextBlock { Text = "1. 中文聊天输入法验证", FontWeight = FontWeight.SemiBold },
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                    ColumnSpacing = 8,
                    Children =
                    {
                        PlaceInColumn(_chatInput, 0),
                        PlaceInColumn(sendChatButton, 1),
                        PlaceInColumn(clearChatButton, 2),
                    },
                },
                _chatStatus,
                new TextBlock { Text = "2. Key 粘贴框与剪贴板验证", FontWeight = FontWeight.SemiBold },
                new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                    ColumnSpacing = 8,
                    Children =
                    {
                        PlaceInColumn(_apiKeyInput, 0),
                        PlaceInColumn(pasteKeyButton, 1),
                        PlaceInColumn(toggleMaskButton, 2),
                    },
                },
                _apiKeyStatus,
            },
        };

        // Bounded ScrollViewer keeps IME inputs accessible under AdjustResize soft keyboards
        // while keeping the virtualized ListBox in its own star row (never nested in a ScrollViewer).
        _inputsScroll = new ScrollViewer
        {
            MaxHeight = 280,
            Content = inputsContent,
        };

        var listHeader = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "3. 虚拟化长歌单滚动验证", FontWeight = FontWeight.SemiBold },
                _filterInput,
                _listStatus,
            },
        };

        var rootGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"),
            RowSpacing = 8,
            Margin = new Thickness(16, 8, 16, 16),
        };
        Grid.SetRow(topToolbar, 0);
        Grid.SetRow(_inputsScroll, 1);
        Grid.SetRow(listHeader, 2);
        Grid.SetRow(_trackList, 3);
        rootGrid.Children.Add(topToolbar);
        rootGrid.Children.Add(_inputsScroll);
        rootGrid.Children.Add(listHeader);
        rootGrid.Children.Add(_trackList);

        Content = rootGrid;

        RebuildDataset(_datasetSize);
        UpdateA11yStatus("init");
    }

    private void CycleThemeVariant()
    {
        _themeModeIndex = (_themeModeIndex + 1) % 3;
        var app = Avalonia.Application.Current;
        if (app is not null)
        {
            app.RequestedThemeVariant = _themeModeIndex switch
            {
                1 => ThemeVariant.Dark,
                2 => ThemeVariant.Light,
                _ => ThemeVariant.Default,
            };
        }

        var label = _themeModeIndex switch
        {
            1 => "深色",
            2 => "浅色",
            _ => "跟随系统",
        };
        _themeButton.Content = $"主题：{label}";
        Android.Util.Log.Info(LogTag, $"theme={label}");
    }

    private void ToggleInputsCollapsed()
    {
        _inputsCollapsed = !_inputsCollapsed;
        _inputsScroll.IsVisible = !_inputsCollapsed;
        _collapseInputsButton.Content = _inputsCollapsed ? "展开输入区" : "收起输入区";
    }

    private void CycleDatasetSize()
    {
        _datasetSize = _datasetSize switch
        {
            800 => 1500,
            1500 => 300,
            _ => 800,
        };
        _sizeButton.Content = $"曲目数：{_datasetSize}";
        RebuildDataset(_datasetSize);
    }

    private void RebuildDataset(int count)
    {
        _allTracks.Clear();
        _allTracks.Capacity = Math.Max(_allTracks.Capacity, count);
        for (var i = 1; i <= count; i++)
        {
            var titleBase = SampleTitles[(i - 1) % SampleTitles.Length];
            var artist = SampleArtists[(i * 3) % SampleArtists.Length];
            var source = SampleSources[(i * 5) % SampleSources.Length];
            var totalSec = 170 + (i * 19) % 140;
            var duration = string.Create(CultureInfo.InvariantCulture, $"{totalSec / 60}:{totalSec % 60:00}");
            _allTracks.Add(new SampleTrackRow(i, $"{titleBase} (Live #{i})", artist, source, duration));
        }

        ApplyFilter();
        Android.Util.Log.Info(LogTag, $"dataset={count} visible={_filteredTracks.Count}");
    }

    private void ApplyFilter()
    {
        var query = (_filterInput.Text ?? string.Empty).Trim();
        var next = new List<SampleTrackRow>(_allTracks.Count);
        foreach (var row in _allTracks)
        {
            if (query.Length == 0 ||
                row.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.Artist.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.Source.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                next.Add(row);
            }
        }

        _filteredTracks = next;
        _trackList.ItemsSource = _filteredTracks;
        UpdateListSelectionStatus();
    }

    private void UpdateListSelectionStatus()
    {
        var selected = _trackList.SelectedItem as SampleTrackRow;
        _listStatus.Text = selected is null
            ? $"显示 {_filteredTracks.Count}/{_allTracks.Count} 首 · 点击任意曲目验证选中态与 TalkBack 朗读"
            : $"显示 {_filteredTracks.Count}/{_allTracks.Count} 首 · 已选中 #{selected.Index} {selected.Title}";
        if (selected is not null)
            Android.Util.Log.Info(LogTag, $"selectedIndex={selected.Index}");
    }

    private void UpdateChatPreview()
    {
        var text = _chatInput.Text ?? string.Empty;
        _chatStatus.Text = $"当前 {text.Length} 字（光标 {_chatInput.CaretIndex}） · 已发送 {_chatSentCount} 条";
    }

    private void SendChatMessage()
    {
        var text = (_chatInput.Text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            _chatStatus.Text = "请输入内容后再发送。";
            return;
        }

        _chatSentCount++;
        var preview = text.Length > 28 ? text[..28] + "…" : text;
        _chatInput.Text = string.Empty;
        _chatStatus.Text = $"已发送 #{_chatSentCount}（{text.Length} 字）：{preview}";
        Android.Util.Log.Info(LogTag, $"chatSent count={_chatSentCount} len={text.Length}");
    }

    private async Task PasteKeyFromClipboardAsync()
    {
        if (_isReadingClipboard)
            return;

        _isReadingClipboard = true;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                _apiKeyStatus.Text = "无法获取剪贴板服务。";
                return;
            }

            var text = await clipboard.TryGetTextAsync();
            if (TopLevel.GetTopLevel(this) is null)
                return;

            if (string.IsNullOrWhiteSpace(text))
            {
                _apiKeyStatus.Text = "剪贴板为空或无可读文本。";
                return;
            }

            _apiKeyInput.Text = text.Trim();
            UpdateApiKeyStatus();
            Android.Util.Log.Info(LogTag, $"clipboardPaste len={_apiKeyInput.Text.Length}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _apiKeyStatus.Text = $"读取剪贴板失败（{ex.GetType().Name}）";
        }
        finally
        {
            _isReadingClipboard = false;
        }
    }

    private void UpdateApiKeyStatus()
    {
        var text = (_apiKeyInput.Text ?? string.Empty).Trim();
        var looksLikeKey = text.Length >= 16 && text.Contains('.', StringComparison.Ordinal) && !text.Any(char.IsWhiteSpace);
        var mode = _maskKey ? "掩码" : "明文";
        _apiKeyStatus.Text = text.Length == 0
            ? $"Key 框为空（{mode}模式）"
            : $"长度 {text.Length}（{mode}模式） · {(looksLikeKey ? "符合 Key 形态" : "普通文本")}";
    }

    private void UpdateA11yStatus(string source)
    {
        var toggleState = _a11yToggle.IsChecked == true ? "开" : "关";
        var checkState = _a11yCheck.IsChecked == true ? "已勾选" : "未勾选";
        _a11yStateText.Text = $"TalkBack 选中态校验：串场={toggleState} · Wi-Fi 缓存={checkState}";
        if (source != "init")
            Android.Util.Log.Info(LogTag, $"a11y source={source} toggle={toggleState} check={checkState}");
    }

    private static Control PlaceInColumn(Control control, int column)
    {
        Grid.SetColumn(control, column);
        return control;
    }
}
