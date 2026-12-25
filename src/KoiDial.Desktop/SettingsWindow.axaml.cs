using System.Diagnostics;
using Avalonia;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using KoiDial.History;
using KoiDial.Live;
using KoiDial.Platform;
using KoiDial.Platform.MacOS;
using KoiDial.Platform.Windows;
using KoiDial.Settings;
using KoiDial.Updates;

namespace KoiDial;

public partial class SettingsWindow : Window
{
    private readonly MainWindow? _mainWindow;
    private bool _loading = true;
    private string? _pendingRemoveDeviceId;
    private bool _syncBusy;
    private (string Id, string Name, long Updated, int Rows, string? Age)[] _displayedDevices = [];
    private int _displayedFiles = -1;
    private SyncCondition? _displayedCondition;
    private UpdateManifest? _availableUpdate;
    private bool _updateBusy;

    public SettingsWindow()
        : this(null)
    {
    }

    public SettingsWindow(MainWindow? mainWindow)
    {
        _mainWindow = mainWindow;
        InitializeComponent();
        NativeMenu.SetMenu(this, App.BuildWindowMenu(this));
        MacWindowResize.Attach(this);
        WindowsWindowResize.Attach(this);
        Opened += (_, _) => ApplyShellStyle();

        PointerPressed += (_, eventArgs) =>
        {
            if (eventArgs.Source is Visual source &&
                source.FindAncestorOfType<Button>() is null &&
                source.FindAncestorOfType<TextBox>() is null &&
                source.FindAncestorOfType<CheckBox>() is null &&
                source.FindAncestorOfType<ComboBox>() is null &&
                source.FindAncestorOfType<Slider>() is null &&
                eventArgs.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                BeginMoveDrag(eventArgs);
            }
        };

        var version = Assembly.GetExecutingAssembly().GetName().Version;
        VersionText.Text = version is null ? "KoiDial" : $"当前版本 {version.ToString(3)}";
        App.RefreshLiveSourceDetection();
        var settings = App.Settings;
        ShellBorder.CornerRadius = new CornerRadius(settings.NormalizedCornerRadius);
        BuildLiveSourceRows();
        LiveInputTpmBox.IsChecked = settings.ShowLiveInputTpm;
        LiveOutputSpeedBox.IsChecked = settings.ShowLiveOutputSpeed;
        LiveTodayOutputBox.IsChecked = settings.ShowLiveTodayOutput;
        LiveCacheHitRateBox.IsChecked = settings.ShowLiveCacheHitRate;
        VisibleOnlyBox.IsChecked = settings.RefreshOnlyWhenVisible;
        KeepOnTopBox.IsChecked = settings.KeepWindowOnTop;
        MiniModeBox.IsChecked = settings.MiniMode;
        LaunchAtLoginBox.IsChecked = StartupLaunch.IsEnabled();
        AutoUpdateBox.IsChecked = settings.AutoUpdateCheck;
        VibrancyBox.IsChecked = settings.VibrancyEnabled;
        GlassInteractionRow.IsVisible = OperatingSystem.IsMacOSVersionAtLeast(27);
        GlassInteractionRow.IsEnabled = settings.VibrancyEnabled;
        GlassInteractionBox.IsChecked = settings.GlassInteractionEnabled;
        ManifestBox.Text = settings.ManifestUrl;
        SelectInterval(settings.NormalizedRefreshSeconds);
        SelectFont(settings.FontStyle);
        SelectWidgetRange(CrossSettingsStore.NormalizeRange(settings.WidgetRange));
        SelectWindowCorner(settings.WindowCorner);
        SelectHistoryRetention(settings.NormalizedHistoryRetentionDays);
        RadiusSlider.Value = settings.NormalizedCornerRadius;
        OpacitySlider.Value = Math.Round(settings.NormalizedOpacity * 100);
        BackgroundColorBox.Text = settings.BackgroundColor;
        TextColorBox.Text = settings.TextColor;
        LocalProxyEnabledBox.IsChecked = settings.LocalProxyEnabled;
        LocalProxyBox.Text = settings.LocalProxyAddress;
        ChatGptQuotaEnabledBox.IsChecked = settings.ChatGptQuotaEnabled;
        ChatGptBaseBox.Text = settings.ChatGptBaseUrl;
        ChatGptBaseBox.TextChanged += (_, _) => UpdateQuotaHostApproval();
        UpdateQuotaHostApproval();
        UpdateStyleLabels();
        UpdateColorSwatches();
        UpdateFilterSummary();
        UpdateThemeButtons(settings.UseDarkTheme);
        Topmost = settings.KeepWindowOnTop;
        RefreshAboutPage();
        _loading = false;
        RefreshDevicePage();
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();

    /// <summary>主窗口用双击或拖动改了模式/顶角后，同步设置页里对应的选项。</summary>
    public void SyncFromSettings()
    {
        _loading = true;
        try
        {
            MiniModeBox.IsChecked = App.Settings.MiniMode;
            SelectWindowCorner(App.Settings.WindowCorner);
        }
        finally
        {
            _loading = false;
        }
    }

    private void TabButton_Click(object? sender, RoutedEventArgs e) =>
        ShowTab(sender is Button { Tag: string value } ? value : "Source");

    public void ShowTab(string tag)
    {
        if (tag is not ("Source" or "General" or "Appearance" or "Filter" or "Device" or "About"))
        {
            tag = "Source";
        }

        SourcePage.IsVisible = tag == "Source";
        GeneralPage.IsVisible = tag == "General";
        AppearancePage.IsVisible = tag == "Appearance";
        FilterPage.IsVisible = tag == "Filter";
        DevicePage.IsVisible = tag == "Device";
        AboutPage.IsVisible = tag == "About";
        SetActive(SourceTab, tag == "Source");
        SetActive(GeneralTab, tag == "General");
        SetActive(AppearanceTab, tag == "Appearance");
        SetActive(FilterTab, tag == "Filter");
        SetActive(DeviceTab, tag == "Device");
        SetActive(AboutTab, tag == "About");
        // 各页高度差别大，切页时回到顶部，免得短页沿用上一页的滚动位置。
        PageScroll.Offset = default;
        if (tag == "Filter")
        {
            // 每次进页面都按最新数据重建，避免列表还是旧的。
            BuildFilterList();
        }

        if (tag == "About")
        {
            RefreshAboutPage();
        }

        if (tag == "Device")
        {
            RefreshDevicePage();
            _ = RefreshDevicePageFromDiskAsync();
        }
    }

    private void ThemeButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        Save(App.Settings with { UseDarkTheme = tag == "Dark" });
        App.ApplyTheme(tag == "Dark");
        UpdateThemeButtons(tag == "Dark");
        UpdateColorSwatches();
    }

    private void RadiusSlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        var radius = (int)Math.Round(e.NewValue);
        RadiusValueText.Text = radius.ToString();
        Save(App.Settings with { WindowCornerRadius = radius });
        _mainWindow?.RefreshStyle();
        ApplyShellStyle();
    }

    private void OpacitySlider_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        var percent = (int)Math.Round(e.NewValue);
        OpacityValueText.Text = $"{percent}%";
        Save(App.Settings with { WindowOpacity = percent / 100d });
        _mainWindow?.RefreshStyle();
    }

    private void ColorBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        ColorError.IsVisible = false;
        var background = BackgroundColorBox.Text?.Trim() ?? string.Empty;
        var text = TextColorBox.Text?.Trim() ?? string.Empty;
        if (string.Equals(background, App.Settings.BackgroundColor, StringComparison.Ordinal) &&
            string.Equals(text, App.Settings.TextColor, StringComparison.Ordinal))
        {
            // 初始化时把配置写回输入框也会触发 TextChanged，这里不重复保存。
            UpdateColorSwatches();
            return;
        }

        if (!IsColorOrEmpty(background) || !IsColorOrEmpty(text))
        {
            ColorError.Text = "请使用 #RRGGBB 格式，或留空跟随主题。";
            ColorError.IsVisible = true;
            return;
        }

        if (text.Length > 0 && TooLowContrast(background, text))
        {
            ColorError.Text = "文字色和背景色太接近，请选择对比更明显的颜色。";
            ColorError.IsVisible = true;
            return;
        }

        Save(App.Settings with { BackgroundColor = background, TextColor = text });
        App.ApplyTheme(App.Settings.UseDarkTheme);
        UpdateColorSwatches();
    }

    private void ResetBackgroundColor_Click(object? sender, RoutedEventArgs e) =>
        BackgroundColorBox.Text = string.Empty;

    private void ResetTextColor_Click(object? sender, RoutedEventArgs e) =>
        TextColorBox.Text = string.Empty;

    /// <summary>设置窗口自己的外壳圆角和毛玻璃一起更新，改滑块时能立即看到效果。</summary>
    private void ApplyShellStyle()
    {
        var radius = App.Settings.NormalizedCornerRadius;
        ShellBorder.CornerRadius = new CornerRadius(radius);
        App.ApplyWindowVibrancy(this, radius);
    }

    private void UpdateStyleLabels()
    {
        RadiusValueText.Text = ((int)Math.Round(RadiusSlider.Value)).ToString();
        OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value)}%";
    }

    private void UpdateColorSwatches()
    {
        BackgroundColorSwatch.Background = SwatchBrush(App.Settings.BackgroundColor, "AppBackgroundBrush");
        TextColorSwatch.Background = SwatchBrush(App.Settings.TextColor, "AppTextBrush");
    }

    private IBrush SwatchBrush(string value, string fallbackKey)
    {
        if (!string.IsNullOrWhiteSpace(value) && Color.TryParse(value.Trim(), out var color))
        {
            return new SolidColorBrush(color);
        }

        return (IBrush)this.FindResource(fallbackKey)!;
    }

    private static bool IsColorOrEmpty(string value) =>
        value.Length == 0 || Color.TryParse(value, out _);

    /// <summary>自定义文字色如果和底色太接近，设置页会变得看不清，直接拒绝。</summary>
    private static bool TooLowContrast(string background, string text)
    {
        var backdrop = background.Length > 0
            ? Color.Parse(background)
            : Color.Parse(App.Settings.UseDarkTheme ? "#1C1C1E" : "#FFFFFF");
        return Color.TryParse(text, out var foreground) && ContrastRatio(backdrop, foreground) < 1.8;
    }

    private static double ContrastRatio(Color first, Color second)
    {
        var a = RelativeLuminance(first);
        var b = RelativeLuminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static double RelativeLuminance(Color color)
    {
        static double Channel(byte value)
        {
            var channel = value / 255d;
            return channel <= 0.03928 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private readonly Dictionary<string, CheckBox> _liveSourceBoxes = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Bitmap?> SourceIconCache = new(StringComparer.Ordinal);

    /// <summary>来源列表按 LiveSources.Catalog 动态生成：新增一个来源只需要改 Core 的目录和解析器。</summary>
    private void BuildLiveSourceRows()
    {
        LiveSourcesPanel.Children.Clear();
        _liveSourceBoxes.Clear();
        var settings = App.Settings;
        var detections = App.SettingsStore.LastDetection
            .ToDictionary(item => item.SourceId, StringComparer.Ordinal);
        var ordered = LiveSources.Catalog
            .Select((source, index) => (Source: source, Index: index, Enabled: settings.IsLiveSourceEnabled(source.Id)))
            .OrderByDescending(item => item.Enabled)
            .ThenBy(item => item.Index)
            .ToArray();
        for (var index = 0; index < ordered.Length; index++)
        {
            var source = ordered[index].Source;
            if (index > 0)
            {
                var rule = new Border();
                rule.Classes.Add("rule");
                LiveSourcesPanel.Children.Add(rule);
            }

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            var icon = LoadSourceIcon(source.Id);
            if (icon is not null)
            {
                grid.Children.Add(new Image
                {
                    Source = icon,
                    Width = 20,
                    Height = 20,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                });
            }

            var labels = new StackPanel { Spacing = 1 };
            labels.Children.Add(new TextBlock
            {
                Text = source.DisplayName,
                FontSize = 12,
                Foreground = Brush("AppTextBrush")
            });
            var hint = new TextBlock
            {
                Text = SourceHint(source, detections.GetValueOrDefault(source.Id)),
                FontSize = 10,
                Foreground = Brush("AppMutedBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            if (detections.TryGetValue(source.Id, out var detection))
            {
                ToolTip.SetTip(hint, SourceTooltip(source, detection));
            }

            labels.Children.Add(hint);
            Grid.SetColumn(labels, 1);
            grid.Children.Add(labels);

            var box = new CheckBox
            {
                IsChecked = settings.IsLiveSourceEnabled(source.Id),
                Tag = source.Id,
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            box.Click += LiveSourceBox_Click;
            Grid.SetColumn(box, 2);
            grid.Children.Add(box);
            _liveSourceBoxes[source.Id] = box;
            LiveSourcesPanel.Children.Add(grid);
        }
    }

    private static Bitmap? LoadSourceIcon(string sourceId)
    {
        if (SourceIconCache.TryGetValue(sourceId, out var cached)) return cached;
        Bitmap? icon = null;
        try
        {
            var uri = new Uri($"avares://KoiDial/Assets/SourceIcons/{sourceId}.png");
            if (AssetLoader.Exists(uri))
            {
                using var stream = AssetLoader.Open(uri);
                icon = new Bitmap(stream);
            }
        }
        catch (Exception error) when (error is IOException or ArgumentException
            or InvalidOperationException or NotSupportedException)
        {
            // 未来新增来源暂时没有图标时，仍然正常显示文字行。
        }

        SourceIconCache[sourceId] = icon;
        return icon;
    }

    private static string SourceHint(LiveSourceInfo source, LiveSourceDetection? detection)
    {
        if (detection is null) return source.LocationHint;
        if (!detection.Detected) return $"未检测到 · {source.LocationHint}";
        if (detection.Installed && detection.InstallPath is { } install)
        {
            return $"已安装 · {DisplayPath(install)}";
        }

        if (detection.Used && detection.DataPath is { } data)
        {
            return $"已使用 · {DisplayPath(data)}";
        }

        return source.LocationHint;
    }

    private static string SourceTooltip(LiveSourceInfo source, LiveSourceDetection detection)
    {
        var lines = new List<string> { source.DisplayName };
        if (detection.Installed && detection.InstallPath is { } install)
        {
            lines.Add("安装路径：" + DisplayPath(install));
        }

        if (detection.Used && detection.DataPath is { } data)
        {
            lines.Add("数据路径：" + DisplayPath(data));
        }

        if (!detection.Detected)
        {
            lines.Add("未检测到已安装或使用记录");
            lines.Add("读取位置：" + source.LocationHint);
        }

        return string.Join('\n', lines);
    }

    private static string DisplayPath(string path)
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                var prefix = Path.TrimEndingDirectorySeparator(home) + Path.DirectorySeparatorChar;
                var comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (path.StartsWith(prefix, comparison)) return "~" + Path.DirectorySeparatorChar + path[prefix.Length..];
            }
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
        }

        return path;
    }

    private void LiveColumnBox_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Save(App.Settings with
        {
            ShowLiveInputTpm = LiveInputTpmBox.IsChecked == true,
            ShowLiveOutputSpeed = LiveOutputSpeedBox.IsChecked == true,
            ShowLiveTodayOutput = LiveTodayOutputBox.IsChecked == true,
            ShowLiveCacheHitRate = LiveCacheHitRateBox.IsChecked == true
        });
        _mainWindow?.ApplyLiveColumns();
    }

    private void LiveSourceBox_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading || sender is not CheckBox { Tag: string id } box)
        {
            return;
        }

        var enabled = box.IsChecked == true;
        Save(App.Settings.WithLiveSource(id, enabled));
        BuildLiveSourceRows();
    }

    private void IntervalBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || IntervalBox.SelectedItem is not ComboBoxItem { Tag: string tag } || !int.TryParse(tag, out var seconds))
        {
            return;
        }

        Save(App.Settings with { RefreshIntervalSeconds = seconds });
    }

    private void VisibleOnlyBox_Click(object? sender, RoutedEventArgs e)
    {
        Save(App.Settings with { RefreshOnlyWhenVisible = VisibleOnlyBox.IsChecked == true });
    }

    private void KeepOnTopBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = KeepOnTopBox.IsChecked == true;
        Save(App.Settings with { KeepWindowOnTop = enabled });
        Topmost = enabled;
        _mainWindow?.RefreshWindowMode();
    }

    private void CornerBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || CornerBox.SelectedItem is not ComboBoxItem { Tag: string key })
        {
            return;
        }

        Save(App.Settings with { WindowCorner = key });
        _mainWindow?.RefreshWindowPlacement();
    }

    private void FontBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || FontBox.SelectedItem is not ComboBoxItem { Tag: string key })
        {
            return;
        }

        Save(App.Settings with { FontStyle = key });
        App.ApplyFont(key);
    }

    private void WidgetRangeBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || WidgetRangeBox.SelectedItem is not ComboBoxItem { Tag: string key })
        {
            return;
        }

        Save(App.Settings with { WidgetRange = key });
        App.RefreshWidgetSnapshot(force: true);
    }

    private void LaunchAtLoginBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = LaunchAtLoginBox.IsChecked == true;
        try
        {
            StartupLaunch.SetEnabled(enabled);
            Save(App.Settings with { LaunchAtLogin = StartupLaunch.IsEnabled() });
            LaunchHint.Text = "登录后自动打开 KoiDial";
        }
        catch (Exception exception)
        {
            LaunchAtLoginBox.IsChecked = StartupLaunch.IsEnabled();
            LaunchHint.Text = $"无法更改开机自启。{exception.Message}";
        }
    }

    private void MiniModeBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = MiniModeBox.IsChecked == true;
        Save(App.Settings with { MiniMode = enabled });
        _mainWindow?.RefreshWindowMode();
    }

    private void LocalProxyEnabledBox_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = LocalProxyEnabledBox.IsChecked == true;
        var proxy = App.Settings.LocalProxyAddress;
        if (enabled)
        {
            if (!OutboundNetwork.TryNormalizeProxy(LocalProxyBox.Text, out proxy, out var error) || proxy.Length == 0)
            {
                LocalProxyEnabledBox.IsChecked = false;
                ShowNetworkMessage(proxy.Length == 0 && error.Length == 0
                    ? "开启本地代理前，请先填写代理地址，例如 127.0.0.1:7890。"
                    : error, isError: true);
                return;
            }

            LocalProxyBox.Text = proxy;
        }

        Save(App.Settings with { LocalProxyEnabled = enabled, LocalProxyAddress = proxy });
        ShowNetworkMessage(enabled ? "已开启本地代理，正在重新读取 ChatGPT 配额。" : "已关闭本地代理，联网跟随系统代理。", isError: false);
        _ = _mainWindow?.RefreshAfterSettingsAsync(networkChanged: true);
    }

    private string? _displayedQuotaOrigin;

    private void UpdateQuotaHostApproval()
    {
        var valid = OutboundNetwork.TryNormalizeChatGptBaseUrl(ChatGptBaseBox.Text, out var origin, out _);
        TrustQuotaHostBox.IsVisible = valid && OutboundNetwork.RequiresQuotaHostApproval(origin);
        if (_displayedQuotaOrigin == origin) return;
        _displayedQuotaOrigin = origin;
        TrustQuotaHostText.Text = $"允许 {origin} 接收访问令牌和账号 ID";
        TrustQuotaHostBox.IsChecked = TrustQuotaHostBox.IsVisible && App.Settings.ApprovedChatGptOrigin == origin;
    }

    private void ChatGptQuotaEnabledBox_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var enabled = ChatGptQuotaEnabledBox.IsChecked == true;
        Save(App.Settings with { ChatGptQuotaEnabled = enabled });
        ShowNetworkMessage(enabled ? "已开启配额查询。" : "已停止配额查询和配额明细同步。", isError: false);
        _ = _mainWindow?.RefreshAfterSettingsAsync(networkChanged: true);
    }

    private void SaveNetworkButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (!OutboundNetwork.TryNormalizeProxy(LocalProxyBox.Text, out var proxy, out var proxyError))
        {
            ShowNetworkMessage(proxyError, isError: true);
            return;
        }

        if (!OutboundNetwork.TryNormalizeChatGptBaseUrl(ChatGptBaseBox.Text, out var baseUrl, out var baseError))
        {
            ShowNetworkMessage(baseError, isError: true);
            return;
        }

        var enabled = LocalProxyEnabledBox.IsChecked == true;
        if (enabled && proxy.Length == 0)
        {
            ShowNetworkMessage("开启本地代理前，请先填写代理地址，例如 127.0.0.1:7890。", isError: true);
            return;
        }

        var approved = string.Empty;
        if (OutboundNetwork.RequiresQuotaHostApproval(baseUrl))
        {
            if (_displayedQuotaOrigin != baseUrl || TrustQuotaHostBox.IsChecked != true)
            {
                UpdateQuotaHostApproval();
                ShowNetworkMessage("请先确认信任这个配额站点，或清空地址使用官方接口。", isError: true);
                return;
            }
            approved = baseUrl;
        }

        LocalProxyBox.Text = proxy;
        ChatGptBaseBox.Text = baseUrl;
        Save(App.Settings with
        {
            LocalProxyEnabled = enabled, LocalProxyAddress = proxy,
            ChatGptBaseUrl = baseUrl, ApprovedChatGptOrigin = approved
        });
        ShowNetworkMessage(App.Settings.ChatGptQuotaEnabled
            ? "网络设置已保存，正在重新读取 ChatGPT 配额。" : "网络设置已保存。", isError: false);
        _ = _mainWindow?.RefreshAfterSettingsAsync(networkChanged: true);
    }

    private void ShowNetworkMessage(string text, bool isError)
    {
        NetworkMessage.Text = text;
        NetworkMessage.IsVisible = text.Length > 0;
        NetworkMessage.Foreground = (IBrush)this.FindResource(isError ? "AppRedBrush" : "AppMutedBrush")!;
    }

    private void OpenFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = App.SettingsStore.DataFolder,
            UseShellExecute = true
        });
    }

    private void HistoryRetentionBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || HistoryRetentionBox.SelectedItem is not ComboBoxItem { Tag: string tag }
            || !int.TryParse(tag, out var days))
        {
            return;
        }

        days = DailyUsageRetention.Normalize(days);
        Save(App.Settings with { HistoryRetentionDays = days });
        _ = UpdateHistoryAsync();
    }

    private async void RefreshHistoryButton_Click(object? sender, RoutedEventArgs e) =>
        await UpdateHistoryAsync();

    private void ClearHistoryButton_Click(object? sender, RoutedEventArgs e) =>
        ClearHistoryConfirmPanel.IsVisible = true;

    private void ClearHistoryCancel_Click(object? sender, RoutedEventArgs e) =>
        ClearHistoryConfirmPanel.IsVisible = false;

    private async void ClearHistoryConfirm_Click(object? sender, RoutedEventArgs e) =>
        await UpdateHistoryAsync(clear: true);

    private async Task UpdateHistoryAsync(bool clear = false)
    {
        ClearHistoryConfirmPanel.IsVisible = false;
        HistoryRetentionBox.IsEnabled = RefreshHistoryButton.IsEnabled = ClearHistoryButton.IsEnabled = false;
        HistoryStoreText.Text = clear ? "正在清空并回填…" : "正在更新…";
        try
        {
            var result = clear ? await App.ClearUsageHistoryAsync() : await App.RefreshUsageHistoryAsync();

            RefreshAboutPage();
            if (result.SourceWarning is { } warning) HistoryStoreText.Text += " · " + warning;
        }
        catch (Exception exception)
        {
            HistoryStoreText.Text = clear
                ? $"清空并回填失败。{exception.Message}"
                : $"更新每日汇总失败。{exception.Message}";
        }
        finally
        {
            HistoryRetentionBox.IsEnabled = RefreshHistoryButton.IsEnabled = ClearHistoryButton.IsEnabled = true;
        }
    }

    private void AutoUpdateBox_Click(object? sender, RoutedEventArgs e)
    {
        Save(App.Settings with { AutoUpdateCheck = AutoUpdateBox.IsChecked == true });
    }

    private void VibrancyBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = VibrancyBox.IsChecked == true;
        Save(App.Settings with { VibrancyEnabled = enabled });
        GlassInteractionRow.IsEnabled = enabled;
        // 画笔和原生材质都要重来一遍：材质关掉时窗口退回纯色。
        App.ApplyTheme(App.Settings.UseDarkTheme);
        _mainWindow?.RefreshStyle();
        ApplyShellStyle();
        UpdateColorSwatches();
    }

    private void GlassInteractionBox_Click(object? sender, RoutedEventArgs e)
    {
        Save(App.Settings with { GlassInteractionEnabled = GlassInteractionBox.IsChecked == true });
        _mainWindow?.RefreshVibrancy();
        ApplyShellStyle();
    }

    private void SaveUpdateButton_Click(object? sender, RoutedEventArgs e)
    {
        UpdateResult.IsVisible = true;
        var url = ManifestBox.Text?.Trim() ?? string.Empty;
        if (url.Length > 0 && !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            UpdateResult.Text = "更新清单地址需要是完整的网址";
            return;
        }

        Save(App.Settings with { ManifestUrl = url });
        _availableUpdate = null;
        InstallUpdateButton.IsVisible = false;
        UpdateProgressBar.IsVisible = false;
        UpdateResult.Text = "更新清单已保存";
    }

    private async void CheckUpdateButton_Click(object? sender, RoutedEventArgs e)
    {
        await CheckForUpdatesAsync();
    }

    private async Task CheckForUpdatesAsync()
    {
        if (_updateBusy) return;
        UpdateResult.IsVisible = true;
        var url = ManifestBox.Text?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            UpdateResult.Text = "请先填写更新清单地址";
            return;
        }

        _updateBusy = true;
        CheckUpdateButton.IsEnabled = false;
        InstallUpdateButton.IsEnabled = false;
        UpdateProgressBar.IsVisible = false;
        UpdateResult.Text = "正在检查更新…";
        try
        {
            var result = await UpdateService.CheckAsync(url);
            Save(App.Settings with
            {
                ManifestUrl = url,
                UpdateLastCheckedUtc = DateTimeOffset.UtcNow
            });

            if (result.IsNewer)
            {
                ShowUpdateAvailable(result.Manifest);
            }
            else
            {
                _availableUpdate = null;
                InstallUpdateButton.IsVisible = false;
                UpdateResult.Text = $"当前已是最新版本（{result.CurrentVersion.ToString(3)}）。";
            }
        }
        catch (Exception exception)
        {
            _availableUpdate = null;
            InstallUpdateButton.IsVisible = false;
            UpdateResult.Text = $"检查更新失败：{exception.Message}";
        }
        finally
        {
            _updateBusy = false;
            CheckUpdateButton.IsEnabled = true;
            InstallUpdateButton.IsEnabled = _availableUpdate is not null;
        }
    }

    /// <summary>自动检查发现新版时由 App 调到设置窗口的「关于」页。</summary>
    public void ShowUpdateAvailable(UpdateManifest manifest)
    {
        _availableUpdate = manifest;
        InstallUpdateButton.IsVisible = true;
        InstallUpdateButton.IsEnabled = !_updateBusy;
        UpdateProgressBar.IsVisible = false;
        UpdateProgressBar.Value = 0;
        UpdateResult.IsVisible = true;
        UpdateResult.Text = string.IsNullOrWhiteSpace(manifest.Notes)
            ? $"发现新版本 {manifest.VersionText}。"
            : $"发现新版本 {manifest.VersionText}。\n{manifest.Notes}";
    }

    private async void InstallUpdateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_updateBusy || _availableUpdate is not { } manifest) return;
        _updateBusy = true;
        CheckUpdateButton.IsEnabled = false;
        InstallUpdateButton.IsEnabled = false;
        UpdateProgressBar.IsVisible = true;
        UpdateProgressBar.Value = 0;
        UpdateResult.IsVisible = true;
        UpdateResult.Text = "正在下载更新…";
        try
        {
            var progress = new Progress<UpdateDownloadProgress>(UpdateDownloadProgress);
            var path = await UpdateService.DownloadAsync(manifest, progress);
            UpdateProgressBar.Value = 100;
            UpdateResult.Text = "下载完成，正在安装并重启…";
            App.IsExiting = true;
            if (!UpdateService.StartInstall(path, manifest, out var error))
            {
                App.IsExiting = false;
                UpdateProgressBar.IsVisible = false;
                UpdateResult.Text = $"无法自动安装：{error} 请到发布页手动下载安装。";
                return;
            }

            await Task.Delay(250);
            App.ExitApp();
        }
        catch (Exception exception)
        {
            UpdateProgressBar.IsVisible = false;
            UpdateResult.Text = $"更新失败：{exception.Message}";
        }
        finally
        {
            _updateBusy = false;
            CheckUpdateButton.IsEnabled = true;
            InstallUpdateButton.IsEnabled = _availableUpdate is not null;
        }
    }

    private void UpdateDownloadProgress(UpdateDownloadProgress progress)
    {
        if (progress.Percent is { } percent) UpdateProgressBar.Value = percent;
        var percentText = progress.Percent is { } value ? $"（{value:0}%）" : string.Empty;
        UpdateResult.Text = progress.Total > 0
            ? $"正在下载更新… {FormatSize(progress.Received)} / {FormatSize(progress.Total)}{percentText}"
            : $"正在下载更新… {FormatSize(progress.Received)}{percentText}";
    }

    internal void RefreshVisibleSync()
    {
        if (!IsVisible) return;
        if (FilterPage.IsVisible) BuildFilterList();
        if (DevicePage.IsVisible && !_syncBusy) RefreshDeviceStatus();
    }

    /// <summary>
    /// 列表只列今日用过的模型；已勾选但今天没用过的也列出来（标注一下），
    /// 否则就取消不掉了。
    /// </summary>
    private void BuildFilterList()
    {
        FilterModelList.Children.Clear();
        var summaries = _mainWindow?.ModelsForToday() ?? Array.Empty<DailyUsageModelSummary>();
        var localModels = _mainWindow?.LocalModelsForToday();
        var selected = App.Settings.SelectedModels;
        var selectedSet = new HashSet<string>(selected, StringComparer.Ordinal);

        FilterScopeText.Text = (App.Settings.HasUsageSync
                ? "迷你卡片统计本机和已同步设备，托盘和用量小组件只统计本机。"
                : "筛选适用于迷你卡片、托盘和用量小组件。")
            + "「现在」的今日用量始终显示全部模型。未勾选时统计全部模型。";

        foreach (var item in summaries)
        {
            var origin = localModels?.Contains(item.QualifiedModel) == false ? "仅其他设备 · " : string.Empty;
            FilterModelList.Children.Add(CreateFilterRow(
                item.QualifiedModel,
                $"{origin}{FormatTokens(item.TotalTokens)} token",
                selectedSet.Contains(item.QualifiedModel)));
        }

        foreach (var model in selected.Where(model => !summaries.Any(item =>
                     string.Equals(item.QualifiedModel, model, StringComparison.Ordinal))))
        {
            FilterModelList.Children.Add(CreateFilterRow(model, "今日无记录", true));
        }

        if (FilterModelList.Children.Count == 0)
        {
            FilterModelList.Children.Add(new TextBlock
            {
                Text = "没有可筛选的模型",
                FontSize = 11,
                Foreground = Brush("AppMutedBrush"),
                Margin = new Thickness(0, 10, 0, 8)
            });
        }

        UpdateFilterSummary();
    }

    private Control CreateFilterRow(string model, string detail, bool isChecked)
    {
        // CheckBox 的内容区不会拉伸，所以右侧的数量单独放一列，才能对齐到行尾。
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 1) };
        var box = new CheckBox
        {
            Tag = model,
            IsChecked = isChecked,
            Content = new TextBlock
            {
                Text = model,
                FontSize = 12,
                MaxWidth = 246,
                Margin = new Thickness(6, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Brush("AppTextBrush"),
                VerticalAlignment = VerticalAlignment.Center
            },
            FontSize = 12,
            Height = 26,
            MinHeight = 26,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        box.Click += FilterRow_Click;
        grid.Children.Add(box);

        var detailText = new TextBlock
        {
            Text = detail,
            FontSize = 10,
            Foreground = Brush("AppMutedBrush"),
            Margin = new Thickness(8, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(detailText, 1);
        grid.Children.Add(detailText);
        return grid;
    }

    private void FilterRow_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        SaveFilterSelection();
    }

    private void FilterSelectAll_Click(object? sender, RoutedEventArgs e)
    {
        BuildFilterList();
        foreach (var box in FilterBoxes())
        {
            box.IsChecked = true;
        }

        SaveFilterSelection();
    }

    private void FilterClear_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var box in FilterBoxes())
        {
            box.IsChecked = false;
        }

        SaveFilterSelection();
    }

    private void FilterRefresh_Click(object? sender, RoutedEventArgs e)
    {
        BuildFilterList();
    }

    /// <summary>
    /// 勾选状态就是筛选结果：空集合表示不筛选。改完立刻让主窗口重算，不用等下一次刷新。
    /// </summary>
    private void SaveFilterSelection()
    {
        var models = FilterBoxes()
            .Where(box => box.IsChecked == true && box.Tag is string)
            .Select(box => (string)box.Tag!)
            .ToArray();
        Save(App.Settings with { ModelFilter = models });
        _mainWindow?.ApplyModelFilterAndRender();
        if (_mainWindow is null) App.RefreshWidgetSnapshot(force: true);
        UpdateFilterSummary();
    }

    private IEnumerable<CheckBox> FilterBoxes() => FilterModelList.Children
        .OfType<Grid>()
        .Select(grid => grid.Children.OfType<CheckBox>().FirstOrDefault())
        .OfType<CheckBox>();

    private void UpdateFilterSummary()
    {
        var selected = App.Settings.SelectedModels.Count;
        FilterSummaryText.Text = selected == 0
            ? "未勾选 · 统计全部模型"
            : $"已选 {selected} 个模型 · 其余不计入统计";
    }

    private IBrush Brush(string key) => (IBrush)this.FindResource(key)!;

    private static string FormatTokens(long value) => value switch
    {
        >= 100_000_000 => $"{value / 100_000_000d:0.##}亿",
        >= 10_000 => $"{value / 10_000d:0.##}万",
        _ => value.ToString("N0")
    };

    // ------------------------------------------------------------------
    // 多设备同步
    // ------------------------------------------------------------------

    private void RefreshDevicePage()
    {
        var settings = App.Settings;
        var folder = settings.NormalizedUsageSyncFolder;
        SyncEnabledBox.IsChecked = settings.UsageSyncEnabled;
        DeviceNameBox.Text = App.LocalDeviceName;
        SyncFolderText.Text = string.IsNullOrEmpty(folder) ? "尚未选择同步文件夹" : folder;
        OpenSyncFolderButton.IsEnabled = !string.IsNullOrEmpty(folder);
        _pendingRemoveDeviceId = null;
        RemoveSyncDevicePanel.IsVisible = false;
        RefreshDeviceStatus();
    }

    // 定时刷新只更新状态和设备列表，保留正在输入的名称及尚未确认的移除操作。
    private void RefreshDeviceStatus()
    {
        var settings = App.Settings;
        var state = App.UsageSyncState;
        if (state is not null && !state.Matches(settings)) state = null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var status = SyncStatus.Describe(settings, state, now);
        SyncStatusText.Text = _syncBusy ? "正在检查共享文件夹…" : status.Title;
        SyncNowButton.IsEnabled = settings.HasUsageSync && !_syncBusy;
        SyncNowButton.Content = status.CanRetry ? "立即重试" : "立即同步";
        SyncDot.Classes.Set("sync-ok", !_syncBusy && status.Condition == SyncCondition.Complete);
        SyncDot.Classes.Set("sync-alert", !_syncBusy && status.Condition is SyncCondition.Partial or SyncCondition.Older);
        SyncDot.Classes.Set("sync-error", !_syncBusy && status.Condition == SyncCondition.Failed);
        SyncDetailText.Text = status.Detail;
        SyncAdviceText.Text = status.Advice;
        SyncAdviceText.IsVisible = status.Advice.Length != 0;
        var problems = state?.Warnings ?? [];
        SyncProblemText.IsVisible = problems.Count > 0;
        SyncProblemText.Text = string.Join("\n", problems.Take(3));
        ToolTip.SetTip(SyncProblemText, problems.Count == 0 ? null : new TextBlock
        {
            Text = string.Join("\n", problems.Take(10)), MaxWidth = 380, TextWrapping = TextWrapping.Wrap
        });

        if (_pendingRemoveDeviceId is { } id && state?.Devices.Any(device => device.DeviceId == id) != true)
        {
            _pendingRemoveDeviceId = null;
            RemoveSyncDevicePanel.IsVisible = false;
        }
        if (!settings.HasUsageSync || state is not { Succeeded: true, Devices.Count: > 0 })
        {
            DeviceListGroup.IsVisible = false;
            _displayedCondition = null;
            _displayedDevices = [];
            SyncDeviceList.Children.Clear();
            return;
        }
        DeviceListGroup.IsVisible = true;
        var devices = state.Devices.Select(d => (d.DeviceId, d.DeviceName, d.UpdatedAtMs, d.Rows.Count,
            d.DeviceId == state.LocalDeviceId ? null : SyncStatus.AgeNote(d, now))).ToArray();
        if (_displayedCondition == status.Condition && _displayedFiles == state.ScannedFiles
            && _displayedDevices.SequenceEqual(devices)) return;
        _displayedFiles = state.ScannedFiles;
        _displayedCondition = status.Condition;
        _displayedDevices = devices;
        BuildSyncDeviceList(state, now);
    }

    private void ShowSyncProblem(string message)
    {
        SyncAdviceText.Text = message;
        SyncAdviceText.IsVisible = true;
    }

    private void BuildSyncDeviceList(UsageSyncViewState state, long now)
    {
        SyncDeviceList.Children.Clear();
        var devices = state.OrderedDevices.ToList();
        SyncDeviceHintText.Text = $"共 {devices.Count} 台 · 发现 {state.ScannedFiles} 个文件。下方时间是快照最后写入时间。";

        for (var index = 0; index < devices.Count; index++)
        {
            if (index > 0)
            {
                SyncDeviceList.Children.Add(new Border
                {
                    Height = 1,
                    Background = Brush("AppBorderBrush"),
                    Margin = new Thickness(0, 5)
                });
            }

            var device = devices[index];
            var isLocal = device.DeviceId == App.LocalDeviceId;
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                MinHeight = 36
            };
            var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            var title = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.Children.Add(new TextBlock
            {
                Text = device.DeviceName,
                MaxWidth = 265,
                TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 12,
                Foreground = Brush("AppTextBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (isLocal)
            {
                title.Children.Add(new TextBlock
                {
                    Text = "本机",
                    FontSize = 10,
                    Foreground = Brush("AppAccentBrush"),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            left.Children.Add(title);
            var ageNote = isLocal ? null : SyncStatus.AgeNote(device, now);
            var updated = device.UpdatedAtMs > 0 ? SyncStatus.Time(device.UpdatedAtMs) : "时间未知";
            left.Children.Add(new TextBlock
            {
                Text = $"{device.Rows.Count:N0} 条日汇总 · {updated}" + (ageNote is null ? "" : $" · {ageNote}"),
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brush(ageNote is null ? "AppMutedBrush" : "AppOrangeBrush")
            });
            ToolTip.SetTip(left, device.DeviceName);
            row.Children.Add(left);

            if (!isLocal)
            {
                var remove = new Button
                {
                    Content = "移除",
                    Tag = device.DeviceId,
                    FontSize = 10,
                    MinHeight = 26,
                    Padding = new Thickness(8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                remove.Classes.Add("action");
                ToolTip.SetTip(remove, "从共享文件夹移除这台旧设备的快照");
                remove.Click += RemoveSyncDeviceButton_Click;
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
            }

            SyncDeviceList.Children.Add(row);
        }
    }

    private async void SyncEnabledBox_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Save(App.Settings with { UsageSyncEnabled = SyncEnabledBox.IsChecked == true });
        await SyncAndRefreshDevicePageAsync();
    }

    private async void SaveDeviceName_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var raw = DeviceNameBox.Text?.Trim();
        var name = string.IsNullOrWhiteSpace(raw)
            ? null
            : raw.Length <= 48 ? raw : raw[..48];
        Save(App.Settings with { DeviceName = name });
        DeviceNameBox.Text = App.LocalDeviceName;
        await SyncAndRefreshDevicePageAsync();
    }

    private async void ChooseSyncFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading) return;
        try
        {
            ChooseSyncFolderButton.IsEnabled = false;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择多设备同步文件夹（例如 OneDrive/KoiDialSync）",
                AllowMultiple = false
            });
            if (folders.Count == 0) return;
            var path = folders[0].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path))
            {
                ShowSyncProblem("请选择本机上的文件夹。");
                return;
            }

            Save(App.Settings with { UsageSyncFolder = path, UsageSyncEnabled = true });
            SyncEnabledBox.IsChecked = true;
            await SyncAndRefreshDevicePageAsync();
        }
        catch (Exception exception)
        {
            ShowSyncProblem($"选择同步文件夹失败，{exception.Message}");
        }
        finally
        {
            ChooseSyncFolderButton.IsEnabled = true;
        }
    }

    private void OpenSyncFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        var folder = App.Settings.NormalizedUsageSyncFolder;
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            ShowSyncProblem("同步文件夹不存在，请重新选择。");
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = folder,
            UseShellExecute = true
        });
    }

    private async void SyncNowButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading || !App.Settings.HasUsageSync) return;
        await SyncAndRefreshDevicePageAsync(recheck: true);
    }

    private async Task SyncAndRefreshDevicePageAsync(bool recheck = false)
    {
        if (_syncBusy) return;
        _syncBusy = true;
        SyncEnabledBox.IsEnabled = ChooseSyncFolderButton.IsEnabled = SaveDeviceNameButton.IsEnabled = false;
        var folder = App.Settings.NormalizedUsageSyncFolder;
        SyncFolderText.Text = folder.Length == 0 ? "尚未选择同步文件夹" : folder;
        OpenSyncFolderButton.IsEnabled = folder.Length > 0;
        RefreshDeviceStatus();
        string? error = null;
        try
        {
            if (App.UsageHistory.CurrentSnapshot is null && App.Settings.HasUsageSync)
                await App.RefreshUsageHistoryAsync(reloadWidget: false, recheckSync: recheck);
            else
                await App.RefreshUsageSyncStateAsync(recheck: recheck);
            App.RefreshWidgetSnapshot(force: true);
        }
        catch (Exception exception)
        {
            error = $"检查失败，{exception.Message}";
        }
        finally
        {
            _syncBusy = false;
            SyncEnabledBox.IsEnabled = ChooseSyncFolderButton.IsEnabled = SaveDeviceNameButton.IsEnabled = true;
            RefreshDeviceStatus();
            if (error is not null) ShowSyncProblem(error);
        }
    }

    private Task RefreshDevicePageFromDiskAsync() =>
        App.Settings.HasUsageSync ? SyncAndRefreshDevicePageAsync() : Task.CompletedTask;

    private void RemoveSyncDeviceButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string deviceId }) return;
        var device = App.UsageSyncState?.Devices.FirstOrDefault(item => item.DeviceId == deviceId);
        _pendingRemoveDeviceId = deviceId;
        RemoveSyncDeviceText.Text =
            $"将移除设备「{device?.DeviceName ?? "未知设备"}」在共享文件夹中的全部快照，不影响这台设备的本机数据，也不能撤销。";
        RemoveSyncDevicePanel.IsVisible = true;
    }

    private void RemoveSyncDeviceCancel_Click(object? sender, RoutedEventArgs e)
    {
        _pendingRemoveDeviceId = null;
        RemoveSyncDevicePanel.IsVisible = false;
    }

    private async void RemoveSyncDeviceConfirm_Click(object? sender, RoutedEventArgs e)
    {
        var deviceId = _pendingRemoveDeviceId;
        _pendingRemoveDeviceId = null;
        RemoveSyncDevicePanel.IsVisible = false;
        if (string.IsNullOrWhiteSpace(deviceId)) return;

        SyncStatusText.Text = "正在移除设备快照…";
        try
        {
            await App.ForgetUsageSyncDeviceAsync(deviceId);
            RefreshDeviceStatus();
        }
        catch (Exception exception)
        {
            ShowSyncProblem($"移除设备失败，{exception.Message}");
        }
    }

    private void RefreshAboutPage()
    {
        var folder = App.SettingsStore.DataFolder;
        var settingsFile = Path.Combine(folder, "app-settings.json");
        SettingsSizeText.Text = File.Exists(settingsFile) ? FormatSize(new FileInfo(settingsFile).Length) : "无";
        DataFolderText.Text = folder;
        RefreshDurationText.Text = App.LastRefreshDuration is { } duration
            ? $"{duration.TotalSeconds:0.0} 秒"
            : "尚未刷新";

        var historyFile = App.UsageHistory.StorePath;
        var indexFile = App.UsageHistory.IndexPath;
        var totalSize = new[] { historyFile, indexFile }.Where(File.Exists).Sum(path => new FileInfo(path).Length);
        var snapshot = App.UsageHistory.CurrentSnapshot;
        if (snapshot is { Rows.Count: > 0 })
        {
            var size = $"含索引 {FormatSize(totalSize)}";
            HistoryStoreText.Text = snapshot.UpdatedAtMs > 0
                ? $"{snapshot.Rows.Count:N0} 条 · {size} · 更新于 {FormatHistoryTime(snapshot.UpdatedAtMs)}"
                : $"{snapshot.Rows.Count:N0} 条 · {size}";
        }
        else if (totalSize > 0)
        {
            HistoryStoreText.Text = $"本地用量与索引 · {FormatSize(totalSize)}";
        }
        else
        {
            HistoryStoreText.Text = "尚无每日汇总（打开历史窗口或点「立即更新」回填）";
        }

        ClearHistoryConfirmPanel.IsVisible = false;
    }

    private static string FormatHistoryTime(long unixMs)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime.ToString("yyyy-MM-dd HH:mm");
        }
        catch (ArgumentOutOfRangeException)
        {
            return "—";
        }
    }

    private static void Save(CrossAppSettings settings)
    {
        App.Settings = settings;
        App.SettingsStore.Save(settings);
    }

    private void SelectWidgetRange(string key)
    {
        foreach (var item in WidgetRangeBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string tag && tag == key)
            {
                WidgetRangeBox.SelectedItem = item;
                return;
            }
        }

        WidgetRangeBox.SelectedIndex = 0;
    }

    private void SelectWindowCorner(string key)
    {
        foreach (var item in CornerBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string tag && tag == key)
            {
                CornerBox.SelectedItem = item;
                return;
            }
        }

        CornerBox.SelectedIndex = 0;
    }

    private void SelectFont(string key)
    {
        foreach (var item in FontBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string tag && tag == key)
            {
                FontBox.SelectedItem = item;
                return;
            }
        }

        FontBox.SelectedIndex = 0;
    }

    private void SelectInterval(int seconds)
    {
        foreach (var item in IntervalBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string tag && tag == seconds.ToString())
            {
                IntervalBox.SelectedItem = item;
                return;
            }
        }
    }

    private void SelectHistoryRetention(int days)
    {
        foreach (var item in HistoryRetentionBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string tag && int.TryParse(tag, out var value)
                && DailyUsageRetention.Normalize(value) == days)
            {
                HistoryRetentionBox.SelectedItem = item;
                return;
            }
        }

        if (days > 0)
        {
            // 手工改设置成非档位值（例如 60）时也如实显示，不让 UI 误显示成「永久」。
            var custom = new ComboBoxItem { Content = $"{days} 天", Tag = days.ToString() };
            HistoryRetentionBox.Items.Add(custom);
            HistoryRetentionBox.SelectedItem = custom;
            return;
        }

        HistoryRetentionBox.SelectedIndex = 0;
    }

    private void UpdateThemeButtons(bool dark)
    {
        SetActive(LightButton, !dark);
        SetActive(DarkButton, dark);
    }

    private static void SetActive(Button button, bool active)
    {
        if (active)
        {
            button.Classes.Add("active");
        }
        else
        {
            button.Classes.Remove("active");
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / 1024d / 1024d:0.0} MB",
        >= 1024 => $"{bytes / 1024d:0.0} KB",
        _ => $"{bytes} B"
    };
}
