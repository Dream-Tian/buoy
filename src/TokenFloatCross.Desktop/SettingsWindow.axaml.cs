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
using Avalonia.VisualTree;
using Buoy.History;
using Buoy.Live;
using Buoy.NewApi;
using Buoy.Settings;
using Buoy.Usage;

namespace Buoy;

public partial class SettingsWindow : Window
{
    private readonly NewApiClient _client = new();
    private readonly MainWindow? _mainWindow;
    private bool _loading = true;

    public SettingsWindow()
        : this(null)
    {
    }

    public SettingsWindow(MainWindow? mainWindow)
    {
        _mainWindow = mainWindow;
        InitializeComponent();
        NativeMenu.SetMenu(this, App.BuildWindowMenu());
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
        VersionText.Text = version is null ? "Buoy" : $"当前版本 {version.ToString(3)}";
        var settings = App.Settings;
        ShellBorder.CornerRadius = new CornerRadius(settings.NormalizedCornerRadius);
        BaseUrlBox.Text = settings.NewApiBaseUrl;
        TokenBox.Text = settings.NewApiAccessToken;
        UserIdBox.Text = settings.NewApiUserId > 0 ? settings.NewApiUserId.ToString() : string.Empty;
        NewApiBox.IsChecked = settings.NewApiUsageEnabled;
        WorkBuddyBox.IsChecked = settings.WorkBuddyUsageEnabled;
        WorkBuddyCnBox.IsChecked = settings.WorkBuddyCnUsageEnabled;
        BuildLiveSourceRows();
        VisibleOnlyBox.IsChecked = settings.RefreshOnlyWhenVisible;
        KeepOnTopBox.IsChecked = settings.KeepWindowOnTop;
        MiniModeBox.IsChecked = settings.MiniMode;
        LaunchAtLoginBox.IsChecked = StartupLaunch.IsEnabled();
        AutoUpdateBox.IsChecked = settings.AutoUpdateCheck;
        VibrancyBox.IsChecked = settings.VibrancyEnabled;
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
        UpdateStyleLabels();
        UpdateColorSwatches();
        UpdateFilterSummary();
        UpdateThemeButtons(settings.UseDarkTheme);
        Topmost = settings.KeepWindowOnTop;
        RefreshAboutPage();
        _loading = false;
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

    private void TabButton_Click(object? sender, RoutedEventArgs e)
    {
        var tag = sender is Button { Tag: string value } ? value : "Source";
        SourcePage.IsVisible = tag == "Source";
        GeneralPage.IsVisible = tag == "General";
        AppearancePage.IsVisible = tag == "Appearance";
        FilterPage.IsVisible = tag == "Filter";
        AboutPage.IsVisible = tag == "About";
        SetActive(SourceTab, tag == "Source");
        SetActive(GeneralTab, tag == "General");
        SetActive(AppearanceTab, tag == "Appearance");
        SetActive(FilterTab, tag == "Filter");
        SetActive(AboutTab, tag == "About");
        // 各页高度差别大，切页时回到顶部，免得短页沿用上一页的滚动位置。
        PageScroll.Offset = default;
        if (tag == "Filter")
        {
            // 每次进页面都按主窗口当前时段重建，避免时间段切了列表还是旧的。
            BuildFilterList();
        }

        if (tag == "About")
        {
            RefreshAboutPage();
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
        StatusText.Text = tag == "Dark" ? "已切换为深色" : "已切换为浅色";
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
        StatusText.Text = $"窗口圆角：{radius}";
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
        StatusText.Text = $"主窗口不透明度：{percent}%";
    }

    private void ColorBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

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
            StatusText.Text = "颜色格式不对，请用 #RRGGBB；留空表示跟随主题";
            return;
        }

        if (text.Length > 0 && TooLowContrast(background, text))
        {
            StatusText.Text = "文字色和背景色太接近，换一个更清楚的颜色";
            return;
        }

        Save(App.Settings with { BackgroundColor = background, TextColor = text });
        App.ApplyTheme(App.Settings.UseDarkTheme);
        UpdateColorSwatches();
        StatusText.Text = "颜色已应用";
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

    private async void TestButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!TryReadNewApi(out var settings))
        {
            return;
        }

        StatusText.Text = "正在测试…";
        var result = await _client.TestAsync(new NewApiSettings(settings.NewApiBaseUrl, settings.NewApiAccessToken, settings.NewApiUserId));
        StatusText.Text = result.Message;
    }

    private void SaveNewApiButton_Click(object? sender, RoutedEventArgs e)
    {
        if (!TryReadNewApi(out var settings))
        {
            return;
        }

        Save(settings);
        StatusText.Text = "NewAPI 已保存到本机";
    }

    private void NewApiBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = NewApiBox.IsChecked == true;
        Save(App.Settings with { NewApiUsageEnabled = enabled });
        StatusText.Text = enabled
            ? "NewAPI 用量已开启，关闭设置后会刷新"
            : "NewAPI 用量已关闭，关闭设置后会刷新";
    }

    private void WorkBuddyBox_Click(object? sender, RoutedEventArgs e)
    {
        Save(App.Settings with { WorkBuddyUsageEnabled = WorkBuddyBox.IsChecked == true });
        StatusText.Text = WorkBuddyBox.IsChecked == true
            ? "WorkBuddy AI（国际版）用量已开启，关闭设置后会刷新"
            : "WorkBuddy AI（国际版）用量已关闭，关闭设置后会刷新";
    }

    private void WorkBuddyCnBox_Click(object? sender, RoutedEventArgs e)
    {
        Save(App.Settings with { WorkBuddyCnUsageEnabled = WorkBuddyCnBox.IsChecked == true });
        StatusText.Text = WorkBuddyCnBox.IsChecked == true
            ? "WorkBuddy（国内版）用量已开启，关闭设置后会刷新"
            : "WorkBuddy（国内版）用量已关闭，关闭设置后会刷新";
    }

    private readonly Dictionary<string, CheckBox> _liveSourceBoxes = new(StringComparer.Ordinal);

    /// <summary>来源列表按 LiveSources.Catalog 动态生成：新增一个来源只需要改 Core 的目录和解析器。</summary>
    private void BuildLiveSourceRows()
    {
        LiveSourcesPanel.Children.Clear();
        _liveSourceBoxes.Clear();
        var settings = App.Settings;
        for (var index = 0; index < LiveSources.Catalog.Count; index++)
        {
            var source = LiveSources.Catalog[index];
            if (index > 0)
            {
                var rule = new Border();
                rule.Classes.Add("rule");
                LiveSourcesPanel.Children.Add(rule);
            }

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var labels = new StackPanel { Spacing = 1 };
            labels.Children.Add(new TextBlock
            {
                Text = source.DisplayName,
                FontSize = 12,
                Foreground = Brush("AppTextBrush")
            });
            labels.Children.Add(new TextBlock
            {
                Text = source.LocationHint,
                FontSize = 10,
                Foreground = Brush("AppMutedBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            grid.Children.Add(labels);

            var box = new CheckBox
            {
                IsChecked = settings.IsLiveSourceEnabled(source.Id),
                Tag = source.Id,
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            box.Click += LiveSourceBox_Click;
            Grid.SetColumn(box, 1);
            grid.Children.Add(box);
            _liveSourceBoxes[source.Id] = box;
            LiveSourcesPanel.Children.Add(grid);
        }
    }

    private void LiveSourceBox_Click(object? sender, RoutedEventArgs e)
    {
        if (_loading || sender is not CheckBox { Tag: string id } box)
        {
            return;
        }

        var enabled = box.IsChecked == true;
        Save(App.Settings.WithLiveSource(id, enabled));
        StatusText.Text = enabled
            ? $"{LiveSources.DisplayName(id)} 本机会话已开启，实时速度会在「现在」页显示"
            : $"{LiveSources.DisplayName(id)} 本机会话已关闭，实时速度不再统计它";
    }

    private void IntervalBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || IntervalBox.SelectedItem is not ComboBoxItem { Tag: string tag } || !int.TryParse(tag, out var seconds))
        {
            return;
        }

        Save(App.Settings with { RefreshIntervalSeconds = seconds });
        StatusText.Text = $"刷新间隔已设为 {IntervalBox.SelectedItem}";
    }

    private void VisibleOnlyBox_Click(object? sender, RoutedEventArgs e)
    {
        Save(App.Settings with { RefreshOnlyWhenVisible = VisibleOnlyBox.IsChecked == true });
        StatusText.Text = VisibleOnlyBox.IsChecked == true ? "只会在窗口可见时刷新" : "后台也会按间隔刷新";
    }

    private void KeepOnTopBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = KeepOnTopBox.IsChecked == true;
        Save(App.Settings with { KeepWindowOnTop = enabled });
        Topmost = enabled;
        _mainWindow?.RefreshWindowMode();
        StatusText.Text = enabled ? "窗口已置于顶层" : "已取消置于顶层";
    }

    private void CornerBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || CornerBox.SelectedItem is not ComboBoxItem { Tag: string key })
        {
            return;
        }

        Save(App.Settings with { WindowCorner = key });
        _mainWindow?.RefreshWindowPlacement();
        StatusText.Text = key == "none"
            ? "已取消顶角固定，窗口可以自由移动"
            : $"窗口已固定到{CornerLabel(key)}";
    }

    private static string CornerLabel(string key) => key switch
    {
        "top-left" => "左上角",
        "top-right" => "右上角",
        "bottom-left" => "左下角",
        "bottom-right" => "右下角",
        _ => "角落"
    };

    private void FontBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || FontBox.SelectedItem is not ComboBoxItem { Tag: string key })
        {
            return;
        }

        Save(App.Settings with { FontStyle = key });
        App.ApplyFont(key);
        StatusText.Text = $"字体已切换为 {FontBox.SelectedItem}";
    }

    private void WidgetRangeBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || WidgetRangeBox.SelectedItem is not ComboBoxItem { Tag: string key })
        {
            return;
        }

        Save(App.Settings with { WidgetRange = key });
        _mainWindow?.RefreshWidgetRange();
        StatusText.Text = $"系统小组件范围：{WidgetRangeBox.SelectedItem}";
    }

    private void LaunchAtLoginBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = LaunchAtLoginBox.IsChecked == true;
        try
        {
            StartupLaunch.SetEnabled(enabled);
            Save(App.Settings with { LaunchAtLogin = StartupLaunch.IsEnabled() });
            StatusText.Text = enabled ? "已加入登录启动项" : "已取消开机自启";
        }
        catch (Exception exception)
        {
            LaunchAtLoginBox.IsChecked = StartupLaunch.IsEnabled();
            StatusText.Text = $"开机自启设置失败：{exception.Message}";
        }
    }

    private void MiniModeBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = MiniModeBox.IsChecked == true;
        Save(App.Settings with { MiniMode = enabled });
        _mainWindow?.RefreshWindowMode();

        StatusText.Text = enabled
            ? "已进入迷你模式，双击卡片回到标准窗口。"
            : "已切回标准窗口。";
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
        StatusText.Text = days == 0
            ? "历史保留期限：永久，正在更新每日汇总…"
            : $"历史保留期限：最近 {days} 天，正在更新每日汇总…";
        _ = ApplyHistoryRetentionAsync();
    }

    private async Task ApplyHistoryRetentionAsync()
    {
        try
        {
            await App.RefreshUsageHistoryAsync();
            _mainWindow?.ReloadHistoryWindow();
            RefreshAboutPage();
            var current = App.Settings.NormalizedHistoryRetentionDays;
            StatusText.Text = current == 0
                ? "历史保留期限：永久，已更新每日汇总"
                : $"历史保留期限：最近 {current} 天，已更新每日汇总";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"按新的保留期限更新失败：{exception.Message}";
        }
    }

    private async void RefreshHistoryButton_Click(object? sender, RoutedEventArgs e)
    {
        RefreshHistoryButton.IsEnabled = false;
        StatusText.Text = "正在检查会话日志并更新每日汇总…";
        try
        {
            var result = await App.RefreshUsageHistoryAsync();
            StatusText.Text = result.ScannedLogs
                ? $"已更新每日汇总：{result.Rows.Count:N0} 条 · 检查了 {result.FilesScanned:N0} 个日志文件"
                : $"日志没有变化，沿用 {result.Rows.Count:N0} 条每日汇总";
            _mainWindow?.ReloadHistoryWindow();
            RefreshAboutPage();
        }
        catch (Exception exception)
        {
            StatusText.Text = $"更新每日汇总失败：{exception.Message}";
        }
        finally
        {
            RefreshHistoryButton.IsEnabled = true;
        }
    }

    private void ClearHistoryButton_Click(object? sender, RoutedEventArgs e)
    {
        ClearHistoryConfirmPanel.IsVisible = true;
        StatusText.Text = "确认后会清空每日汇总并按现有日志重新回填；源日志不受影响";
    }

    private void ClearHistoryCancel_Click(object? sender, RoutedEventArgs e)
    {
        ClearHistoryConfirmPanel.IsVisible = false;
        StatusText.Text = "已取消清空历史";
    }

    private async void ClearHistoryConfirm_Click(object? sender, RoutedEventArgs e)
    {
        ClearHistoryConfirmPanel.IsVisible = false;
        ClearHistoryButton.IsEnabled = false;
        StatusText.Text = "正在清空每日汇总并按现有日志回填…";
        try
        {
            var result = await App.ClearUsageHistoryAsync();
            StatusText.Text = result.Rows.Count > 0
                ? $"已清空并按现有日志回填 {result.Rows.Count:N0} 条每日汇总"
                : "已清空每日汇总（当前没有可回填的日志）";
            _mainWindow?.ReloadHistoryWindow();
            RefreshAboutPage();
        }
        catch (Exception exception)
        {
            StatusText.Text = $"清空历史失败：{exception.Message}";
        }
        finally
        {
            ClearHistoryButton.IsEnabled = true;
        }
    }

    private void AutoUpdateBox_Click(object? sender, RoutedEventArgs e)
    {
        Save(App.Settings with { AutoUpdateCheck = AutoUpdateBox.IsChecked == true });
        StatusText.Text = AutoUpdateBox.IsChecked == true ? "已开启自动检查" : "已关闭自动检查";
    }

    private void VibrancyBox_Click(object? sender, RoutedEventArgs e)
    {
        var enabled = VibrancyBox.IsChecked == true;
        Save(App.Settings with { VibrancyEnabled = enabled });
        // 画笔和原生材质都要重来一遍：材质关掉时窗口退回纯色。
        App.ApplyTheme(App.Settings.UseDarkTheme);
        _mainWindow?.RefreshStyle();
        ApplyShellStyle();
        UpdateColorSwatches();
        StatusText.Text = enabled ? "已启用系统玻璃材质" : "已切回纯色窗口";
    }

    private void SaveUpdateButton_Click(object? sender, RoutedEventArgs e)
    {
        var url = ManifestBox.Text?.Trim() ?? string.Empty;
        if (url.Length > 0 && !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            StatusText.Text = "更新清单地址需要是完整的网址";
            return;
        }

        Save(App.Settings with { ManifestUrl = url });
        StatusText.Text = "更新清单已保存";
    }

    private async void CheckUpdateButton_Click(object? sender, RoutedEventArgs e)
    {
        var url = ManifestBox.Text?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            StatusText.Text = "请先填写更新清单地址";
            return;
        }

        CheckUpdateButton.IsEnabled = false;
        StatusText.Text = "正在检查更新…";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            var json = await http.GetStringAsync(uri);
            using var document = JsonDocument.Parse(json);
            var remoteText = document.RootElement.TryGetProperty("version", out var versionElement)
                ? versionElement.GetString()
                : null;
            Save(App.Settings with { ManifestUrl = url, UpdateLastCheckedUtc = DateTimeOffset.UtcNow });
            var current = Assembly.GetExecutingAssembly().GetName().Version;
            if (!Version.TryParse(remoteText, out var remote) || current is null)
            {
                StatusText.Text = "清单里没有可用的版本号";
                return;
            }

            StatusText.Text = remote > current
                ? $"发现新版本 {remote}。跨平台安装包还不能自动安装。"
                : $"已是当前清单中的最新版本 {remote}";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"检查失败：{exception.Message}";
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 列表只列主窗口当前时段用过的模型；已勾选但当前时段没用过的也列出来（标注一下），
    /// 否则换个时段就取消不掉了。
    /// </summary>
    private void BuildFilterList()
    {
        FilterModelList.Children.Clear();
        var summaries = _mainWindow?.ModelsForSelectedPeriod() ?? Array.Empty<ModelUsageSummary>();
        var period = _mainWindow?.SelectedPeriodLabel ?? "今日";
        var selected = App.Settings.SelectedModels;
        var selectedSet = new HashSet<string>(selected, StringComparer.Ordinal);

        FilterScopeText.Text = summaries.Count == 0
            ? $"主窗口当前时段（{period}）还没有模型记录，先在主窗口刷新一次。未勾选表示统计全部模型。"
            : $"列表来自主窗口当前时段（{period}）用过的模型，可单选也可多选。未勾选表示统计全部模型。";

        foreach (var item in summaries)
        {
            FilterModelList.Children.Add(CreateFilterRow(
                item.Model,
                $"{FormatTokens(item.TotalTokens)} token",
                selectedSet.Contains(item.Model)));
        }

        foreach (var model in selected.Where(model => !summaries.Any(item => string.Equals(item.Model, model, StringComparison.Ordinal))))
        {
            FilterModelList.Children.Add(CreateFilterRow(model, "当前时段无记录", true));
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
        StatusText.Text = "筛选列表已按主窗口当前时段更新";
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
        UpdateFilterSummary();
        StatusText.Text = models.Length == 0
            ? "已取消筛选，统计全部模型"
            : $"已筛选 {models.Length} 个模型，其余不计入统计";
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

    private bool TryReadNewApi(out CrossAppSettings settings)
    {
        var userIdText = UserIdBox.Text?.Trim() ?? string.Empty;
        var userId = 0;
        if (userIdText.Length > 0 && !int.TryParse(userIdText, out userId))
        {
            StatusText.Text = "用户 ID 需要是数字";
            settings = App.Settings;
            return false;
        }

        settings = App.Settings with
        {
            NewApiBaseUrl = BaseUrlBox.Text?.Trim() ?? string.Empty,
            NewApiAccessToken = TokenBox.Text?.Trim() ?? string.Empty,
            NewApiUserId = Math.Max(0, userId)
        };
        return true;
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
