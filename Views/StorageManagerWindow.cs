using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using MacExplorer.Copilot;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

/// <summary>
/// 整机存储空间管理窗口：磁盘概览 / 空间可视化（分类条 + 目录树图）/ 可清理目标 / 大文件与目录 Top /
/// AI 清理建议 / 微信与 WPS 备份到 U 盘 / 回收站。
/// 扫描由用户主动触发，结果落盘缓存，下次打开直接回显上次结果；清理只移入废纸篓；云端文件标记且不纳入清理建议。
/// </summary>
public sealed partial class StorageManagerWindow : Window
{
    private sealed record CleanTarget(string Name, string RelPath, bool Caution, string Explanation);

    private sealed record BackupVolume(string Root, string Label, long FreeBytes)
    {
        public override string ToString() => $"{Label} · 可用 {FormatBytes(FreeBytes)}";
    }

    private static readonly CleanTarget[] CleanTargets =
    [
        new("用户应用缓存", "Library/Caches", false, "应用运行产生的缓存，删除后按需自动重建"),
        new("应用日志", "Library/Logs", false, "诊断与崩溃日志，可安全删除"),
        new("Xcode 构建缓存 (DerivedData)", "Library/Developer/Xcode/DerivedData", false, "Xcode 中间构建产物，下次编译自动重建"),
        new("Xcode 设备支持文件", "Library/Developer/Xcode/iOS DeviceSupport", true, "旧 iOS 版本的调试符号，连接设备时可能重新生成"),
        new("Xcode 归档 (Archives)", "Library/Developer/Xcode/Archives", true, "历史构建归档，可能包含已发布版本，删前请确认"),
        new("npm 缓存", ".npm/_cacache", false, "npm 下载缓存，安装依赖时按需重新下载"),
        new("Gradle 缓存", ".gradle/caches", true, "Gradle 依赖缓存，重新构建时需要联网下载"),
        new("pip 缓存", "Library/Caches/pip", false, "Python pip 下载缓存，安装依赖时按需重新下载"),
        new("Homebrew 缓存", "Library/Caches/Homebrew", false, "Homebrew 下载的安装包缓存，可安全删除"),
        new("pnpm 存储缓存", "Library/pnpm/store", true, "pnpm 内容寻址存储，删除后安装依赖需重新下载"),
        new("Yarn 缓存", "Library/Caches/Yarn", false, "Yarn 包缓存，可安全删除"),
        new("CocoaPods 缓存", "Library/Caches/CocoaPods", false, "CocoaPods 下载缓存，可安全删除"),
        new("CoreSimulator 模拟器缓存", "Library/Developer/CoreSimulator/Caches", true, "iOS 模拟器运行时缓存，启动模拟器时会重新生成"),
        new("iPhone / iPad 备份", "Library/Application Support/MobileSync/Backup", true, "本机 iPhone 备份，可能包含重要数据，删前请确认已另行备份"),
        new("Safari 浏览器缓存", "Library/Caches/com.apple.Safari", false, "Safari 网页缓存，可安全删除"),
        new("Chrome 浏览器缓存", "Library/Caches/Google/Chrome", true, "Chrome 网页缓存，删除后首次打开网页稍慢"),
        new("Docker 桌面数据", "Library/Containers/com.docker.docker/Data", true, "Docker 容器与镜像数据，删除会丢失本地镜像/容器，慎用"),
    ];

    private static readonly Dictionary<string, string> CategoryColors = new()
    {
        ["视频"] = "#6366F1",
        ["图片"] = "#EC4899",
        ["音频"] = "#F59E0B",
        ["文档"] = "#3B82F6",
        ["压缩包与镜像"] = "#8B5CF6",
        ["应用程序"] = "#10B981",
        ["代码与配置"] = "#14B8A6",
        ["其他"] = "#94A3B8",
    };

    private static readonly string[] TreemapPalette =
        ["#6366F1", "#3B82F6", "#14B8A6", "#10B981", "#F59E0B", "#F97316", "#EF4444", "#EC4899", "#8B5CF6", "#0EA5E9", "#84CC16", "#64748B"];

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(90) };

    private readonly string _home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly TextBlock _statusText = new() { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Text = "准备就绪" };
    private readonly StackPanel _volumesPanel = new() { Spacing = 10 };
    private readonly StackPanel _visualPanel = new() { Spacing = 10 };
    private readonly StackPanel _targetsPanel = new() { Spacing = 10 };
    private readonly StackPanel _largeFilesPanel = new() { Spacing = 8 };
    private List<(string Path, long Size)> _largeFilesAll = [];
    private int _largeFilesFilter;
    private double _lastVisualWidth;
    private readonly StackPanel _largeDirsPanel = new() { Spacing = 8 };
    private readonly StackPanel _trashPanel = new() { Spacing = 8 };
    private readonly TextBlock _aiText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Opacity = 0.92, Text = "扫描后点击「生成 AI 清理建议」：已配置模型时由 Copilot 模型分析，未配置时使用内置规则建议；随后可在下方勾选项目一键清理。可先点「测试模型连接」确认配置，清理后可用「撤销上次清理」移回原位置。" };
    private Button _aiButton = null!;
    private Button _aiCleanButton = null!;
    private Button _evictButton = null!;
    private bool _evicting;
    private readonly StackPanel _aiCandidatesPanel = new() { Spacing = 6 };
    private readonly TextBlock _aiSummaryText = new() { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
    private readonly List<CleanCandidate> _candidates = [];
    private bool _cleaning;
    private Button _scanButton = null!;
    private readonly ProgressBar _scanProgress = new() { IsIndeterminate = true, IsVisible = false, Height = 3, MinHeight = 3 };
    private readonly StackPanel _backupSourcesPanel = new() { Spacing = 8 };
    private readonly ComboBox _backupVolumeBox = new() { MinWidth = 320, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _backupDestText = new() { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _backupDetectText = new() { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _backupPlanText = new() { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _backupStatusText = new() { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
    private Button _backupButton = null!;
    private Button _backupRevealButton = null!;
    private readonly List<BackupRow> _backupRows = [];
    private readonly List<string> _manualBackupPaths = [];
    private readonly Dictionary<string, (long Size, int Files)> _sourceStats = new(StringComparer.Ordinal);
    private string? _lastBackupRoot;
    private CancellationTokenSource? _scanCts;
    private CancellationTokenSource? _backupCts;
    private bool _scanning;
    private bool _backingUp;
    private bool _aiBusy;
    private ScanResult? _result;

    /// <summary>请求主窗口打开应用内废纸篓页面。</summary>
    public event Action? OpenTrashRequested;

    private string CacheDirectory => Path.Combine(_home, "Library", "Application Support", "MacExplorer");
    private string CacheFile => Path.Combine(CacheDirectory, "storage-scan.txt");

    public StorageManagerWindow()
    {
        Title = "存储空间管理";
        Width = 1040;
        Height = 800;
        MinWidth = 800;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ApplyThemePalette();
        _visualPanel.SizeChanged += OnVisualPanelSizeChanged;

        Background = Brush(BgColor);
        var title = new TextBlock { Text = "存储空间", FontSize = 24, FontWeight = FontWeight.Bold, Foreground = Brush(TextColor) };
        var subtitle = new TextBlock
        {
            Text = "整机磁盘占用 · 空间可视化 · 可清理缓存 · 大文件与目录 Top · AI 建议 · 备份微信/WPS 到 U 盘 · 回收站",
            FontSize = 12.5,
            Foreground = Brush(Text2Color),
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        var titleStack = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(title);
        titleStack.Children.Add(subtitle);

        _scanButton = PillButton("开始扫描", AccentColor, Colors.White, 12.5);
        _scanButton.Height = 32;
        _scanButton.Padding = new Thickness(16, 0, 16, 0);
        _scanButton.FontWeight = FontWeight.Medium;
        _scanButton.Click += async (_, _) => await ToggleScanAsync();
        var closeButton = PillButton("关闭", AltColor, Text2Color, 12.5);
        closeButton.Height = 32;
        closeButton.Padding = new Thickness(14, 0, 14, 0);
        closeButton.Click += (_, _) => Close();
        var headerButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        headerButtons.Children.Add(_scanButton);
        headerButtons.Children.Add(closeButton);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(titleStack);
        Grid.SetColumn(headerButtons, 1);
        header.Children.Add(headerButtons);

        _statusText.Foreground = Brush(Text2Color);
        _statusText.FontSize = 12;
        _statusText.Opacity = 1;
        _statusText.Margin = new Thickness(0);
        var statusBar = new Border
        {
            Background = Brush(SurfaceColor),
            BorderBrush = Brush(BorderColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8),
            Child = _statusText
        };
        _scanProgress.Foreground = Brush(AccentColor);
        _scanProgress.Background = Brush(BorderColor);

        var scrollStack = new StackPanel { Spacing = 14 };
        scrollStack.Children.Add(BuildSection("磁盘概览", "所有已挂载卷的容量与可用空间（实时读取）", _volumesPanel));
        scrollStack.Children.Add(BuildSection("存储空间可视化", "文件类型占比与目录占用树图（面积 = 占用大小，点击色块在访达中显示）", _visualPanel));
        scrollStack.Children.Add(BuildSection("大文件 Top 30", "占用空间最大的文件（≥10 MB）；iCloud 云盘本地副本单独标记，不提供一键删除，可一键移出本地副本保留云端", _largeFilesPanel));
        scrollStack.Children.Add(BuildSection("可清理目标", "带风险标记的常见缓存与残留；清理即移入废纸篓（大小随扫描结果缓存）", _targetsPanel));
        scrollStack.Children.Add(BuildSection("目录占用 Top 20", "整机递归统计的最大目录", _largeDirsPanel));
        scrollStack.Children.Add(BuildSection("AI 清理建议", "生成清理建议，并勾选项目一键清理（先移入废纸篓）；支持 Copilot 模型或内置规则", BuildAiBody()));
        scrollStack.Children.Add(BuildSection("备份微信 / WPS 到 U 盘", "增量备份微信附件与 WPS 备份/云缓存到外置卷（只读源文件，不删不改）", BuildBackupBody()));
        scrollStack.Children.Add(BuildSection("回收站", "查看与清空废纸篓，或打开应用内废纸篓页面", _trashPanel));

        var scroll = new ScrollViewer
        {
            Content = scrollStack,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(0, 0, 8, 20)
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"),
            Margin = new Thickness(24, 18, 24, 0),
            RowSpacing = 12
        };
        root.Children.Add(header);
        Grid.SetRow(statusBar, 1);
        root.Children.Add(statusBar);
        Grid.SetRow(_scanProgress, 2);
        root.Children.Add(_scanProgress);
        Grid.SetRow(scroll, 3);
        root.Children.Add(scroll);
        Content = root;

        Opened += (_, _) =>
        {
            RefreshVolumes();
            RefreshBackupVolumes();
            RefreshBackupSources();
            _ = RefreshTrashAsync();
            var cached = TryLoadCache();
            if (cached != null) ApplyScanResult(cached, fromCache: true);
            else ApplyEmptyState();
        };
        Closed += (_, _) =>
        {
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
            _backupCts?.Cancel();
            _backupCts?.Dispose();
            _backupCts = null;
        };
    }

    // ── 视觉设计系统（现代卡片风格） ─────────────────────────────

    private static Color BgColor = Color.Parse("#F5F5F7");
    private static Color SurfaceColor = Color.Parse("#FFFFFF");
    private static Color AltColor = Color.Parse("#F3F4F6");
    private static Color BorderColor = Color.Parse("#E5E7EB");
    private static Color DividerColor = Color.Parse("#F0F1F3");
    private static Color TextColor = Color.Parse("#111827");
    private static Color Text2Color = Color.Parse("#6B7280");
    private static Color Text3Color = Color.Parse("#9CA3AF");
    private static Color AccentColor = Color.Parse("#2563EB");
    private static Color SuccessColor = Color.Parse("#16A34A");
    private static Color WarningColor = Color.Parse("#B45309");
    private static Color DangerColor = Color.Parse("#DC2626");
    private static Color HoverColor = Color.Parse("#F6F7F9");

    /// <summary>按系统亮/暗外观切换本窗口调色板（在构建界面之前调用）。</summary>
    private static void ApplyThemePalette()
    {
        var dark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        if (dark)
        {
            BgColor = Color.Parse("#1C1C1E");
            SurfaceColor = Color.Parse("#2C2C2E");
            AltColor = Color.Parse("#3A3A3C");
            BorderColor = Color.Parse("#48484A");
            DividerColor = Color.Parse("#3A3A3C");
            TextColor = Color.Parse("#F5F5F7");
            Text2Color = Color.Parse("#A1A1AA");
            Text3Color = Color.Parse("#8E8E93");
            AccentColor = Color.Parse("#60A5FA");
            SuccessColor = Color.Parse("#4ADE80");
            WarningColor = Color.Parse("#FBBF24");
            DangerColor = Color.Parse("#F87171");
            HoverColor = Color.Parse("#3A3A3C");
        }
        else
        {
            BgColor = Color.Parse("#F5F5F7");
            SurfaceColor = Color.Parse("#FFFFFF");
            AltColor = Color.Parse("#F3F4F6");
            BorderColor = Color.Parse("#E5E7EB");
            DividerColor = Color.Parse("#F0F1F3");
            TextColor = Color.Parse("#111827");
            Text2Color = Color.Parse("#6B7280");
            Text3Color = Color.Parse("#9CA3AF");
            AccentColor = Color.Parse("#2563EB");
            SuccessColor = Color.Parse("#16A34A");
            WarningColor = Color.Parse("#B45309");
            DangerColor = Color.Parse("#DC2626");
            HoverColor = Color.Parse("#F6F7F9");
        }
    }

    private static SolidColorBrush Brush(Color color) => new(color);
    private static SolidColorBrush Tint(Color color, byte alpha) => new(Color.FromArgb(alpha, color.R, color.G, color.B));
    private static Color TintColor(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    private static Button PillButton(string text, Color? background = null, Color? foreground = null, double fontSize = 12)
    {
        return new Button
        {
            Content = text,
            FontSize = fontSize,
            Height = 28,
            MinHeight = 0,
            Padding = new Thickness(11, 0, 11, 0),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(0),
            Background = Brush(background ?? AltColor),
            Foreground = Brush(foreground ?? TextColor),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
    }

    private static Border Badge(string text, Color fg, Color? bg = null, double fontSize = 10.5)
    {
        return new Border
        {
            Background = Brush(bg ?? Color.FromArgb(28, fg.R, fg.G, fg.B)),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(7, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = FontWeight.Medium,
                Foreground = Brush(fg),
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private static Border HoverRow(Control child, double top = 7, double bottom = 7)
    {
        var row = new Border
        {
            Background = null,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, top, 8, bottom),
            Child = child
        };
        row.PointerEntered += (_, _) => row.Background = Brush(HoverColor);
        row.PointerExited += (_, _) => row.Background = null;
        return row;
    }

    private static void AddRowWithDivider(StackPanel panel, Control row)
    {
        if (panel.Children.Count > 0)
            panel.Children.Add(new Border { Height = 1, Background = Brush(DividerColor), Margin = new Thickness(10, 0, 10, 0) });
        panel.Children.Add(row);
    }

    private static TextBlock HintText(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = Brush(Text2Color),
        TextWrapping = TextWrapping.Wrap
    };

    private sealed class CleanCandidate
    {
        public CheckBox Box = null!;
        public CleanTarget? Target;
        public string Path = "";
        public string Name = "";
        public long Size;
        public bool Caution;
    }

    private sealed class BackupRow
    {
        public CheckBox Box = null!;
        public string Key = "";
        public string Label = "";
        public string Path = "";
        public TextBlock SizeText = null!;
        public bool Manual;
    }

    private sealed record BackupFile(string Source, string Key, string Relative, long Length, long MtimeTicks);

    private StackPanel BuildAiBody()
    {
        var panel = new StackPanel { Spacing = 12 };
        var actions = new WrapPanel();
        _aiButton = PillButton("生成 AI 清理建议", AccentColor, Colors.White);
        _aiButton.Click += async (_, _) => await GenerateAiSuggestionsAsync();
        var selectSafe = PillButton("全选可清理缓存", AltColor, TextColor);
        selectSafe.Click += (_, _) => SelectCandidates(safeOnly: true);
        var clearAll = PillButton("全部取消", AltColor, TextColor);
        clearAll.Click += (_, _) => SelectCandidates(safeOnly: false);
        _aiCleanButton = PillButton("一键清理所选", TintColor(AccentColor, 26), AccentColor);
        _aiCleanButton.Click += async (_, _) => await ExecuteSelectedCleanupAsync();
        _evictButton = PillButton("一键移出 iCloud 本地副本", TintColor(AccentColor, 26), AccentColor);
        _evictButton.IsEnabled = false;
        _evictButton.Click += async (_, _) => await EvictCloudCopiesAsync();
        ToolTip.SetTip(_evictButton, "把已下载到本机的 iCloud 云盘文件移出本地、只保留云端副本：不删除云端文件，需要时会自动重新下载");
        var testAiButton = PillButton("测试模型连接", AltColor, TextColor);
        testAiButton.Click += async (_, _) => await TestAiConnectionAsync();
        ToolTip.SetTip(testAiButton, "用当前 Copilot 配置发一个最小请求，验证 API 地址、模型名与 Key 是否可用");
        var undoButton = PillButton("撤销上次清理", AltColor, TextColor);
        undoButton.Click += async (_, _) => await UndoLastCleanupAsync();
        ToolTip.SetTip(undoButton, "把上一次清理移入废纸篓的项目移回原位置（记录在 ops.jsonl 操作账本）");
        foreach (var button in new[] { _aiButton, testAiButton, selectSafe, clearAll, _aiCleanButton, _evictButton, undoButton })
        {
            button.Margin = new Thickness(0, 0, 8, 6);
            actions.Children.Add(button);
        }
        panel.Children.Add(actions);

        _aiText.Foreground = Brush(TextColor);
        _aiText.FontSize = 12.5;
        _aiText.Opacity = 1;
        _aiText.LineHeight = 20;
        panel.Children.Add(new Border
        {
            Background = Tint(AccentColor, 14),
            BorderBrush = Tint(AccentColor, 44),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12),
            Child = _aiText
        });
        panel.Children.Add(new TextBlock
        {
            Text = "选择要清理的项目（扫描后列出可清理目标与用户目录大文件；勾选后点「一键清理所选」，全部先移入废纸篓）：",
            FontSize = 12,
            Foreground = Brush(Text2Color),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });
        panel.Children.Add(_aiCandidatesPanel);
        _aiSummaryText.Foreground = Brush(Text2Color);
        _aiSummaryText.Opacity = 1;
        panel.Children.Add(_aiSummaryText);
        return panel;
    }

    private StackPanel BuildBackupBody()
    {
        var panel = new StackPanel { Spacing = 10 };
        var volumeRow = new WrapPanel();
        volumeRow.Children.Add(new TextBlock { Text = "目标 U 盘 / 外置卷：", VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, Foreground = Brush(TextColor), Margin = new Thickness(0, 0, 6, 6) });
        _backupVolumeBox.Margin = new Thickness(0, 0, 8, 6);
        volumeRow.Children.Add(_backupVolumeBox);
        var refreshButton = PillButton("刷新");
        refreshButton.Margin = new Thickness(0, 0, 8, 6);
        refreshButton.Click += (_, _) =>
        {
            RefreshBackupVolumes();
            RefreshBackupSources();
        };
        volumeRow.Children.Add(refreshButton);
        var addFolderButton = PillButton("添加文件夹…");
        addFolderButton.Margin = new Thickness(0, 0, 8, 6);
        addFolderButton.Click += async (_, _) => await AddManualFolderAsync();
        volumeRow.Children.Add(addFolderButton);
        panel.Children.Add(volumeRow);
        _backupVolumeBox.SelectionChanged += (_, _) =>
        {
            UpdateBackupDestText();
            UpdateBackupPlanText();
        };
        _backupDestText.Foreground = Brush(Text2Color);
        _backupDetectText.Foreground = Brush(Text2Color);
        _backupPlanText.Foreground = Brush(Text2Color);
        _backupStatusText.Foreground = Brush(Text2Color);
        panel.Children.Add(_backupDestText);
        panel.Children.Add(_backupDetectText);
        panel.Children.Add(_backupSourcesPanel);
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _backupButton = PillButton("开始备份所选", AccentColor, Colors.White);
        _backupButton.Click += async (_, _) => await ToggleBackupAsync();
        _backupRevealButton = PillButton("在访达中显示备份位置", AltColor, Text2Color);
        _backupRevealButton.IsEnabled = false;
        _backupRevealButton.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(_lastBackupRoot)) Reveal(_lastBackupRoot);
        };
        actionRow.Children.Add(_backupButton);
        var verifyButton = PillButton("校验备份", AltColor, TextColor);
        verifyButton.Click += async (_, _) => await VerifyBackupAsync();
        actionRow.Children.Add(verifyButton);
        actionRow.Children.Add(_backupRevealButton);
        panel.Children.Add(actionRow);
        panel.Children.Add(_backupPlanText);
        panel.Children.Add(_backupStatusText);
        panel.Children.Add(new TextBlock
        {
            Text = "增量备份到 <目标卷>/MacExplorerBackup/<来源>/…：同路径且大小/修改时间一致的已备份文件自动跳过；只读源文件、不改不删；仅备份附件/文件，不备份微信聊天数据库 db_storage（.dat 为微信加密原样归档）。",
            FontSize = 11.5,
            Foreground = Brush(Text3Color),
            TextWrapping = TextWrapping.Wrap
        });
        return panel;
    }

    private static Control BuildSection(string title, string hint, Control body)
    {
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brush(TextColor) });
        if (!string.IsNullOrEmpty(hint))
            stack.Children.Add(new TextBlock { Text = hint, FontSize = 12, Foreground = Brush(Text2Color), Margin = new Thickness(0, -6, 0, 2), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(body);
        return new Border
        {
            Background = Brush(SurfaceColor),
            BorderBrush = Brush(BorderColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(18, 16, 18, 18),
            Child = stack
        };
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }
        if (index == 0) return $"{bytes} B";
        var format = value >= 100 ? "{0:F0} {1}" : value >= 10 ? "{0:F1} {1}" : "{0:F2} {1}";
        return string.Format(CultureInfo.InvariantCulture, format, value, units[index]);
    }

    private string ShortPath(string path) =>
        path.StartsWith(_home + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? "~" + path[_home.Length..]
            : path;

    private static bool IsCloudPath(string path) =>
        path.Contains("/Library/Mobile Documents/", StringComparison.Ordinal)
        || path.Contains("/Library/CloudStorage/", StringComparison.Ordinal);

    private static string SanitizeField(string value) =>
        value.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');

    private static void Reveal(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList = { "-R", path } });
            }
            else
            {
                var parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    Process.Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList = { parent } });
            }
        }
        catch { }
    }

    // ── 磁盘概览 ──────────────────────────────────────────────

    private void RefreshVolumes()
    {
        _volumesPanel.Children.Clear();
        long sumTotal = 0, sumFree = 0;
        var count = 0;
        var items = new List<Control>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                var name = drive.Name;
                if (name == "/dev" || name.StartsWith("/System/Volumes", StringComparison.Ordinal)
                    || name.StartsWith("/Volumes/Recovery", StringComparison.Ordinal))
                    continue;
                long total, free;
                try
                {
                    total = drive.TotalSize;
                    free = drive.AvailableFreeSpace;
                }
                catch { continue; }
                if (total <= 0) continue;
                sumTotal += total;
                sumFree += free;
                count++;

                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? name : $"{drive.VolumeLabel}（{name}）";
                var used = total - free;
                var percent = Math.Round(used * 100d / total, 1);
                var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                line.Children.Add(new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeight.Medium, Foreground = Brush(TextColor), VerticalAlignment = VerticalAlignment.Center });
                var info = new TextBlock
                {
                    Text = $"已用 {FormatBytes(used)} / {FormatBytes(total)} · 可用 {FormatBytes(free)} · {percent:F1}%",
                    FontSize = 12,
                    Foreground = Brush(Text2Color),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(info, 1);
                line.Children.Add(info);

                var fillColor = percent >= 90 ? DangerColor : percent >= 75 ? WarningColor : AccentColor;
                var usedPart = Math.Clamp(percent, 0.01, 99.99);
                var bar = new Grid { Height = 7, ColumnDefinitions = new ColumnDefinitions($"{usedPart.ToString(CultureInfo.InvariantCulture)}*,{(100 - usedPart).ToString(CultureInfo.InvariantCulture)}*") };
                bar.Children.Add(new Border { Background = Brush(fillColor), CornerRadius = new CornerRadius(3.5) });

                var item = new StackPanel { Spacing = 7 };
                item.Children.Add(line);
                item.Children.Add(bar);
                items.Add(item);
            }
        }
        catch { }

        if (count > 0)
        {
            var summary = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            summary.Children.Add(new TextBlock
            {
                Text = "整机合计",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush(TextColor)
            });
            var summaryInfo = new TextBlock
            {
                Text = $"已用 {FormatBytes(sumTotal - sumFree)} / 总容量 {FormatBytes(sumTotal)} · 可用 {FormatBytes(sumFree)}",
                FontSize = 12.5,
                Foreground = Brush(Text2Color)
            };
            Grid.SetColumn(summaryInfo, 1);
            summary.Children.Add(summaryInfo);
            _volumesPanel.Children.Add(summary);
            _volumesPanel.Children.Add(new Border { Height = 1, Background = Brush(DividerColor) });
            foreach (var item in items) _volumesPanel.Children.Add(item);
            _volumesPanel.Children.Add(new TextBlock
            {
                Text = "不含 Recovery / devfs 等系统只读卷",
                FontSize = 11,
                Foreground = Brush(Text3Color)
            });
        }
        else
        {
            _volumesPanel.Children.Add(new TextBlock { Text = "未能读取磁盘信息", Foreground = Brush(Text3Color) });
        }
    }

    // ── 扫描结果应用与缓存 ────────────────────────────────────

    private void ApplyEmptyState()
    {
        _result = null;
        _scanButton.Content = "开始扫描";
        if (_evictButton != null) _evictButton.IsEnabled = false;
        _statusText.Text = "尚未扫描 · 点击右上角「开始扫描」查看整机空间分布（完整扫描约 1 分钟，只读不改动任何文件）。本次打开不会自动扫描。";
        _visualPanel.Children.Clear();
        _visualPanel.Children.Add(new TextBlock { Text = "扫描后在此显示文件类型占比条与目录占用树图。", FontSize = 12, Foreground = Brush(Text3Color), TextWrapping = TextWrapping.Wrap });
        FillTargets(null);
        _largeFilesPanel.Children.Clear();
        _largeFilesPanel.Children.Add(new TextBlock { Text = "扫描后显示 ≥10 MB 的大文件。", FontSize = 12, Foreground = Brush(Text3Color) });
        _largeDirsPanel.Children.Clear();
        _largeDirsPanel.Children.Add(new TextBlock { Text = "扫描后显示占比最大的目录。", FontSize = 12, Foreground = Brush(Text3Color) });
        RebuildCleanCandidates();
    }

    private void ApplyScanResult(ScanResult result, bool fromCache)
    {
        _result = result;
        _scanButton.Content = "重新扫描";
        UpdateEvictButtons();
        if (!fromCache) RecordScanSnapshot(result);
        RenderVisualization(result);
        FillTargets(result);
        FillLargeFiles(result.TopFiles);
        FillLargeDirs(result.TopDirs);
        RebuildCleanCandidates();
        var prefix = fromCache
            ? $"上次扫描：{result.ScannedAt.LocalDateTime:yyyy-MM-dd HH:mm}（本次打开未扫描）"
            : "扫描完成";
        var cloudParts = new List<string>();
        if (result.CloudFiles > 0)
            cloudParts.Add($"iCloud 云盘本地副本 {result.CloudFiles:N0} 个（{FormatBytes(result.CloudBytes)}）");
        if (result.CloudPlaceholderFiles > 0)
            cloudParts.Add($"纯云端占位 {result.CloudPlaceholderFiles:N0} 个（几乎不占本地空间）");
        var cloudText = cloudParts.Count > 0 ? " · " + string.Join(" · ", cloudParts) : " · 未发现 iCloud 云盘文件";
        _statusText.Text = $"{prefix} · 用时 {result.DurationSeconds:F1}s · {result.FileCount:N0} 个文件 · 共 {FormatBytes(result.TotalBytes)} · 权限受限跳过 {result.Skipped} 处{cloudText}";
        if (!fromCache) SaveCache(result);
    }

    private void SaveCache(ScanResult result)
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            var sb = new StringBuilder();
            sb.AppendLine("MEStorageScan\tv2");
            sb.AppendLine(string.Join("\t", new[]
            {
                "META", result.ScannedAt.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture),
                result.DurationSeconds.ToString(CultureInfo.InvariantCulture),
                result.TotalBytes.ToString(CultureInfo.InvariantCulture),
                result.FileCount.ToString(CultureInfo.InvariantCulture),
                result.Skipped.ToString(CultureInfo.InvariantCulture),
                result.CloudBytes.ToString(CultureInfo.InvariantCulture),
                result.CloudFiles.ToString(CultureInfo.InvariantCulture),
                result.CloudPlaceholderBytes.ToString(CultureInfo.InvariantCulture),
                result.CloudPlaceholderFiles.ToString(CultureInfo.InvariantCulture)
            }));
            foreach (var pair in result.Categories)
                sb.AppendLine($"C\t{SanitizeField(pair.Key)}\t{pair.Value.ToString(CultureInfo.InvariantCulture)}");
            foreach (var item in result.TopDirs)
                sb.AppendLine($"D\t{item.Size.ToString(CultureInfo.InvariantCulture)}\t{SanitizeField(item.Path)}");
            foreach (var item in result.TopFiles)
                sb.AppendLine($"F\t{item.Size.ToString(CultureInfo.InvariantCulture)}\t{SanitizeField(item.Path)}");
            foreach (var pair in result.TargetSizes)
                sb.AppendLine($"T\t{SanitizeField(pair.Key)}\t{pair.Value.ToString(CultureInfo.InvariantCulture)}");
            File.WriteAllText(CacheFile, sb.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }

    private ScanResult? TryLoadCache()
    {
        try
        {
            if (!File.Exists(CacheFile)) return null;
            var lines = File.ReadAllLines(CacheFile, Encoding.UTF8);
            if (lines.Length < 2) return null;
            var header = lines[0].Trim();
            if (header != "MEStorageScan\tv1" && header != "MEStorageScan\tv2") return null;
            var result = new ScanResult();
            foreach (var line in lines.Skip(1))
            {
                if (string.IsNullOrEmpty(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 2) continue;
                switch (parts[0])
                {
                    case "META" when parts.Length >= 8:
                        if (long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
                            result.ScannedAt = new DateTimeOffset(new DateTime(ticks, DateTimeKind.Utc));
                        _ = double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out result.DurationSeconds);
                        _ = long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out result.TotalBytes);
                        _ = long.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out result.FileCount);
                        _ = int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out result.Skipped);
                        _ = long.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out result.CloudBytes);
                        _ = long.TryParse(parts[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out result.CloudFiles);
                        if (parts.Length >= 10)
                        {
                            _ = long.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out result.CloudPlaceholderBytes);
                            _ = long.TryParse(parts[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out result.CloudPlaceholderFiles);
                        }
                        break;
                    case "C" when parts.Length >= 3:
                        if (long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var csize))
                            result.Categories[parts[1]] = csize;
                        break;
                    case "D" when parts.Length >= 3:
                        if (long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var dsize))
                            result.TopDirs.Add((string.Join('\t', parts.Skip(2)), dsize));
                        break;
                    case "F" when parts.Length >= 3:
                        if (long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var fsize))
                            result.TopFiles.Add((string.Join('\t', parts.Skip(2)), fsize));
                        break;
                    case "T" when parts.Length >= 3:
                        if (long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tsize))
                            result.TargetSizes[parts[1]] = tsize;
                        break;
                }
            }
            return result.ScannedAt != default || result.Categories.Count > 0 || result.FileCount > 0 ? result : null;
        }
        catch
        {
            return null;
        }
    }

    // ── 可视化：分类占比条 + 目录树图 ──────────────────────────

    private static string ColorOfCategory(string category) =>
        CategoryColors.TryGetValue(category, out var color) ? color : "#94A3B8";

    private void RenderVisualization(ScanResult result)
    {
        _visualPanel.Children.Clear();
        var categories = result.Categories.Where(pair => pair.Value > 0).OrderByDescending(pair => pair.Value).ToList();
        long categoryTotal = categories.Sum(pair => pair.Value);
        if (categoryTotal > 0)
        {
            var bar = new Grid { Height = 14, ColumnSpacing = 3 };
            for (var i = 0; i < categories.Count; i++)
            {
                var (name, size) = categories[i];
                bar.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(Math.Max(1, size), GridUnitType.Star)));
                var segment = new Border
                {
                    Background = Brush(Color.Parse(ColorOfCategory(name))),
                    CornerRadius = new CornerRadius(7)
                };
                ToolTip.SetTip(segment, $"{name} · {FormatBytes(size)} · {size * 100.0 / categoryTotal:F1}%");
                Grid.SetColumn(segment, i);
                bar.Children.Add(segment);
            }
            _visualPanel.Children.Add(bar);
            var legend = new WrapPanel();
            foreach (var (name, size) in categories)
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(0, 0, 16, 4) };
                item.Children.Add(new Border
                {
                    Width = 8,
                    Height = 8,
                    CornerRadius = new CornerRadius(4),
                    Background = Brush(Color.Parse(ColorOfCategory(name))),
                    VerticalAlignment = VerticalAlignment.Center
                });
                item.Children.Add(new TextBlock
                {
                    Text = $"{name}  {FormatBytes(size)} · {size * 100.0 / categoryTotal:F1}%",
                    FontSize = 11.5,
                    Foreground = Brush(Text2Color),
                    VerticalAlignment = VerticalAlignment.Center
                });
                legend.Children.Add(item);
            }
            _visualPanel.Children.Add(legend);
        }
        else
        {
            _visualPanel.Children.Add(new TextBlock { Text = "暂无文件类型分布数据", FontSize = 12, Foreground = Brush(Text3Color) });
        }

        if (result.CloudFiles > 0 || result.CloudPlaceholderFiles > 0)
        {
            var cloudStack = new StackPanel { Spacing = 4 };
            if (result.CloudFiles > 0)
                cloudStack.Children.Add(new TextBlock
                {
                    Text = $"iCloud / 云盘本地副本：{result.CloudFiles:N0} 个 · {FormatBytes(result.CloudBytes)} —— 占用本地空间；不要直接删除（会同步到其他设备），可点下方按钮一键移出本地副本、只保留云端",
                    FontSize = 12,
                    Foreground = Brush(TextColor),
                    TextWrapping = TextWrapping.Wrap
                });
            if (result.CloudPlaceholderFiles > 0)
                cloudStack.Children.Add(new TextBlock
                {
                    Text = $"纯云端占位（未下载到本地）：{result.CloudPlaceholderFiles:N0} 个 · {FormatBytes(result.CloudPlaceholderBytes)} —— 几乎不占本地空间，无需清理",
                    FontSize = 12,
                    Foreground = Brush(Text2Color),
                    TextWrapping = TextWrapping.Wrap
                });
            if (result.CloudFiles > 0)
            {
                var evictButton = PillButton(_evicting ? "正在移出本地副本…" : "一键移出本地副本（保留云端）", SurfaceColor, AccentColor);
                evictButton.HorizontalAlignment = HorizontalAlignment.Left;
                evictButton.Margin = new Thickness(0, 6, 0, 0);
                evictButton.IsEnabled = !_evicting;
                evictButton.Click += async (_, _) => await EvictCloudCopiesAsync();
                cloudStack.Children.Add(evictButton);
            }
            _visualPanel.Children.Add(new Border
            {
                Background = Tint(AccentColor, 14),
                BorderBrush = Tint(AccentColor, 44),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10),
                Child = cloudStack
            });
        }

        var dirs = result.TopDirs.OrderByDescending(item => item.Size).Take(16).ToList();
        if (dirs.Count > 0 && dirs.Sum(item => item.Size) > 0)
        {
            var boundsWidth = _visualPanel.Bounds.Width;
            var width = boundsWidth >= 360 ? Math.Min(boundsWidth - 8, 1400) : 900;
            const double height = 240;
            if (boundsWidth > 0) _lastVisualWidth = boundsWidth;
            var rects = Squarify(dirs.Select(item => (double)item.Size).ToList(), width, height);
            var canvas = new Canvas
            {
                Width = width,
                Height = height,
                Background = Brush(AltColor),
                ClipToBounds = true
            };
            for (var i = 0; i < Math.Min(rects.Count, dirs.Count); i++)
            {
                var rect = rects[i];
                if (rect.Width < 1 || rect.Height < 1) continue;
                var (path, size) = dirs[i];
                var cloud = IsCloudPath(path);
                var block = new Border
                {
                    Width = Math.Max(1, rect.Width - 3),
                    Height = Math.Max(1, rect.Height - 3),
                    Background = Brush(Color.Parse(TreemapPalette[i % TreemapPalette.Length])),
                    CornerRadius = new CornerRadius(7),
                    ClipToBounds = true
                };
                ToolTip.SetTip(block, $"{(cloud ? "[iCloud 本地] " : "")}{ShortPath(path)}\n{FormatBytes(size)} · 点击在访达中显示");
                var captured = path;
                block.PointerPressed += (_, _) => Reveal(captured);
                if (rect.Width > 72 && rect.Height > 30)
                {
                    var label = Path.GetFileName(path.TrimEnd('/'));
                    if (string.IsNullOrEmpty(label)) label = path;
                    var labelStack = new StackPanel { Margin = new Thickness(8, 5, 6, 3), Spacing = 1 };
                    labelStack.Children.Add(new TextBlock
                    {
                        Text = (cloud ? "[iCloud] " : "") + label,
                        FontSize = 11,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Brushes.White,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    if (rect.Height > 50)
                        labelStack.Children.Add(new TextBlock { Text = FormatBytes(size), FontSize = 10, Foreground = Brushes.White, Opacity = 0.88 });
                    block.Child = labelStack;
                }
                Canvas.SetLeft(block, rect.X + 1.5);
                Canvas.SetTop(block, rect.Y + 1.5);
                canvas.Children.Add(block);
            }
            _visualPanel.Children.Add(new TextBlock
            {
                Text = "目录占用树图（面积 = 占用大小，悬停看完整路径，点击色块在访达中显示）",
                FontSize = 11.5,
                Foreground = Brush(Text3Color)
            });
            _visualPanel.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true,
                Child = canvas
            });
        }

        var insightCards = BuildInsightCards(result);
        if (insightCards != null) _visualPanel.Children.Add(insightCards);
    }

    private void OnVisualPanelSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_result == null) return;
        var width = e.NewSize.Width;
        if (width <= 0 || Math.Abs(width - _lastVisualWidth) < 48) return;
        _lastVisualWidth = width;
        Dispatcher.UIThread.Post(() =>
        {
            if (_result != null) RenderVisualization(_result);
        });
    }

    private static List<Rect> Squarify(List<double> values, double width, double height)
    {
        var rects = new List<Rect>();
        var total = values.Sum();
        if (total <= 0 || width <= 0 || height <= 0) return rects;
        var areas = values.Select(value => Math.Max(0, value) / total * width * height).ToList();
        double x = 0, y = 0, w = width, h = height;
        var row = new List<double>();
        var index = 0;
        while (index < areas.Count)
        {
            var side = Math.Min(w, h);
            if (side <= 0) break;
            row.Add(areas[index]);
            if (Worst(row, side) > Worst(row.Take(row.Count - 1).ToList(), side) && row.Count > 1)
            {
                row.RemoveAt(row.Count - 1);
                LayoutRow(row, ref x, ref y, ref w, ref h, rects);
                row.Clear();
                continue;
            }
            index++;
        }
        if (row.Count > 0) LayoutRow(row, ref x, ref y, ref w, ref h, rects);
        return rects;
    }

    private static double Worst(List<double> row, double side)
    {
        if (row.Count == 0) return double.MaxValue;
        var sum = row.Sum();
        if (sum <= 0) return double.MaxValue;
        var max = row.Max();
        var min = row.Min();
        if (min <= 0) return double.MaxValue;
        return Math.Max(side * side * max / (sum * sum), sum * sum / (side * side * min));
    }

    private static void LayoutRow(List<double> row, ref double x, ref double y, ref double w, ref double h, List<Rect> rects)
    {
        var sum = row.Sum();
        if (sum <= 0 || w <= 0 || h <= 0) return;
        if (w >= h)
        {
            var rowWidth = sum / h;
            var cursor = y;
            foreach (var area in row)
            {
                var itemHeight = rowWidth > 0 ? area / rowWidth : 0;
                rects.Add(new Rect(x, cursor, rowWidth, itemHeight));
                cursor += itemHeight;
            }
            x += rowWidth;
            w -= rowWidth;
        }
        else
        {
            var rowHeight = sum / w;
            var cursor = x;
            foreach (var area in row)
            {
                var itemWidth = rowHeight > 0 ? area / rowHeight : 0;
                rects.Add(new Rect(cursor, y, itemWidth, rowHeight));
                cursor += itemWidth;
            }
            y += rowHeight;
            h -= rowHeight;
        }
    }

    // ── 可清理目标 ────────────────────────────────────────────

    private void FillTargets(ScanResult? result)
    {
        _targetsPanel.Spacing = 0;
        _targetsPanel.Children.Clear();
        foreach (var target in CleanTargets.OrderByDescending(item =>
                     result != null && result.TargetSizes.TryGetValue(item.Name, out var knownSize) ? knownSize : long.MinValue))
        {
            var full = Path.Combine(_home, target.RelPath);
            long? cachedSize = result != null && result.TargetSizes.TryGetValue(target.Name, out var value) ? value : null;
            var exists = cachedSize.HasValue ? cachedSize.Value >= 0 : (Directory.Exists(full) || File.Exists(full));
            var known = cachedSize.HasValue;

            string sizeLabel;
            if (!known) sizeLabel = "未扫描";
            else if (cachedSize!.Value < 0) sizeLabel = "不存在";
            else sizeLabel = FormatBytes(cachedSize.Value);
            var sizeText = new TextBlock { Text = sizeLabel, FontSize = 10.5, FontWeight = FontWeight.Medium, Foreground = Brush(Text2Color) };
            var sizeBadge = new Border { Background = Brush(AltColor), CornerRadius = new CornerRadius(9), Padding = new Thickness(7, 2), Child = sizeText, VerticalAlignment = VerticalAlignment.Center };

            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            titleLine.Children.Add(new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(4),
                Background = Brush(target.Caution ? WarningColor : SuccessColor),
                VerticalAlignment = VerticalAlignment.Center
            });
            titleLine.Children.Add(new TextBlock { Text = target.Name, FontSize = 13, FontWeight = FontWeight.Medium, Foreground = Brush(TextColor), VerticalAlignment = VerticalAlignment.Center });
            titleLine.Children.Add(Badge(target.Caution ? "需确认" : "可清理", target.Caution ? WarningColor : SuccessColor));
            titleLine.Children.Add(sizeBadge);

            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(titleLine);
            left.Children.Add(new TextBlock
            {
                Text = $"{ShortPath(full)} · {target.Explanation}",
                FontSize = 11.5,
                Foreground = Brush(Text2Color),
                TextWrapping = TextWrapping.Wrap
            });

            var revealButton = PillButton("访达", AltColor, TextColor);
            revealButton.IsEnabled = exists;
            var trashButton = PillButton("移到废纸篓", TintColor(DangerColor, 24), DangerColor);
            trashButton.IsEnabled = cachedSize is > 0;
            revealButton.Click += (_, _) => Reveal(full);
            trashButton.Click += async (_, _) => await CleanTargetAsync(target, full, sizeText, trashButton);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Width = 166, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(revealButton);
            buttons.Children.Add(trashButton);

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            row.Children.Add(left);
            Grid.SetColumn(buttons, 1);
            row.Children.Add(buttons);
            AddRowWithDivider(_targetsPanel, HoverRow(row));
        }
    }

    private async Task CleanTargetAsync(CleanTarget target, string full, TextBlock sizeText, Button trashButton)
    {
        if (!await ConfirmAsync($"清理「{target.Name}」", $"将「{ShortPath(full)}」中的全部内容移入废纸篓。\n{target.Explanation}"))
            return;
        trashButton.IsEnabled = false;
        try
        {
            int moved = 0, failed = 0;
            var batch = Guid.NewGuid().ToString("N");
            if (Directory.Exists(full))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(full).ToArray())
                {
                    if (TryMoveToTrashRecorded(entry, batch, out _)) moved++;
                    else failed++;
                }
            }
            else if (File.Exists(full))
            {
                if (TryMoveToTrashRecorded(full, batch, out _)) moved++;
                else failed++;
            }
            sizeText.Text = "已清理";
            if (_result != null)
            {
                _result.TargetSizes[target.Name] = 0;
                SaveCache(_result);
            }
            _statusText.Text = failed > 0
                ? $"「{target.Name}」：已移入废纸篓 {moved} 项，{failed} 项失败"
                : $"「{target.Name}」：已移入废纸篓 {moved} 项";
            await RefreshTrashAsync();
        }
        catch (Exception ex)
        {
            sizeText.Text = FormatBytes(GetSize(full));
            trashButton.IsEnabled = true;
            _statusText.Text = $"清理失败：{ex.Message}";
        }
    }

    // ── 回收站 ────────────────────────────────────────────────

    private async Task RefreshTrashAsync()
    {
        var trash = Path.Combine(_home, ".Trash");
        var (count, size) = await Task.Run(() => MeasureTrash(trash));
        _trashPanel.Spacing = 8;
        _trashPanel.Children.Clear();
        _trashPanel.Children.Add(new TextBlock
        {
            Text = count == 0 ? "回收站是空的" : $"回收站：{count} 项，共占用 {FormatBytes(size)}",
            FontSize = 13,
            FontWeight = FontWeight.Medium,
            Foreground = Brush(TextColor)
        });
        _trashPanel.Children.Add(new TextBlock
        {
            Text = $"位置：{ShortPath(trash)} · 清空前会再次确认；清理缓存也会先移到这里",
            FontSize = 11.5,
            Foreground = Brush(Text3Color)
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var openButton = PillButton("打开回收站", AccentColor, Colors.White);
        openButton.Click += (_, _) => OpenTrashRequested?.Invoke();
        var revealButton = PillButton("在访达中显示");
        revealButton.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(trash);
                Reveal(trash);
            }
            catch { }
        };
        var emptyButton = PillButton("清空回收站", TintColor(DangerColor, 24), DangerColor);
        emptyButton.IsEnabled = count > 0;
        emptyButton.Click += async (_, _) => await EmptyTrashAsync(emptyButton);
        buttons.Children.Add(openButton);
        buttons.Children.Add(revealButton);
        buttons.Children.Add(emptyButton);
        _trashPanel.Children.Add(buttons);
    }

    private static (int Count, long Size) MeasureTrash(string trash)
    {
        if (!Directory.Exists(trash)) return (0, 0);
        int count = 0;
        long size = 0;
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(trash))
            {
                count++;
                size += Math.Max(0, GetSize(entry));
            }
        }
        catch { }
        return (count, size);
    }

    private async Task EmptyTrashAsync(Button button)
    {
        var trash = Path.Combine(_home, ".Trash");
        if (!await ConfirmAsync("清空回收站", "将永久删除回收站中的所有项目，且无法恢复。是否继续？"))
            return;
        button.IsEnabled = false;
        var (removed, failed) = await Task.Run(() =>
        {
            int ok = 0, bad = 0;
            try
            {
                if (Directory.Exists(trash))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(trash).ToArray())
                    {
                        try
                        {
                            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                            else File.Delete(entry);
                            ok++;
                        }
                        catch { bad++; }
                    }
                }
            }
            catch { }
            return (ok, bad);
        });
        _statusText.Text = failed > 0
            ? $"已清空 {removed} 项，{failed} 项未能删除（可能正在使用）"
            : $"回收站已清空（{removed} 项）";
        await RefreshTrashAsync();
    }

    // ── 整机扫描（仅用户主动触发） ────────────────────────────

    private async Task ToggleScanAsync()
    {
        if (_scanning)
        {
            _scanCts?.Cancel();
            return;
        }
        await StartScanAsync();
    }

    private async Task StartScanAsync()
    {
        if (_scanning) return;
        _scanCts?.Cancel();
        _scanCts?.Dispose();
        var cts = new CancellationTokenSource();
        _scanCts = cts;
        _scanning = true;
        _scanButton.Content = "取消扫描";
        _scanButton.Background = Brush(TintColor(DangerColor, 40));
        _scanButton.Foreground = Brush(DangerColor);
        _scanProgress.IsVisible = true;
        _statusText.Text = "正在扫描整机磁盘（只读）…";
        _largeFilesPanel.Children.Clear();
        _largeDirsPanel.Children.Clear();
        _largeFilesPanel.Children.Add(new TextBlock { Text = "扫描中…", Opacity = 0.6, FontSize = 12 });
        _largeDirsPanel.Children.Add(new TextBlock { Text = "扫描中…", Opacity = 0.6, FontSize = 12 });

        var sw = Stopwatch.StartNew();
        var state = new ScanState(cts.Token, text => Dispatcher.UIThread.Post(() =>
        {
            if (_scanning) _statusText.Text = text;
        }));
        ScanResult? result = null;
        string? error = null;
        try
        {
            result = await Task.Run(() =>
            {
                var scanned = state.Run();
                scanned.TargetSizes = MeasureTargets();
                return scanned;
            }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            error = "已取消扫描";
        }
        catch (Exception ex)
        {
            error = $"扫描失败：{ex.Message}";
        }
        finally
        {
            _scanning = false;
            _scanProgress.IsVisible = false;
            _scanButton.Background = Brush(AccentColor);
            _scanButton.Foreground = Brushes.White;
        }

        if (result == null)
        {
            _scanButton.Content = _result == null ? "开始扫描" : "重新扫描";
            _statusText.Text = error ?? "扫描未完成";
            if (_result == null)
            {
                _largeFilesPanel.Children.Clear();
                _largeDirsPanel.Children.Clear();
                _largeFilesPanel.Children.Add(new TextBlock { Text = error ?? "扫描未完成", Opacity = 0.6, FontSize = 12 });
                _largeDirsPanel.Children.Add(new TextBlock { Text = "点击「开始扫描」重试", Opacity = 0.6, FontSize = 12 });
            }
            return;
        }

        result.ScannedAt = DateTimeOffset.Now;
        result.DurationSeconds = sw.Elapsed.TotalSeconds;
        ApplyScanResult(result, fromCache: false);
    }

    private Dictionary<string, long> MeasureTargets()
    {
        var map = new Dictionary<string, long>();
        foreach (var target in CleanTargets)
        {
            var full = Path.Combine(_home, target.RelPath);
            map[target.Name] = Directory.Exists(full) || File.Exists(full) ? GetSize(full) : -1;
        }
        return map;
    }

    private void FillLargeFiles(List<(string Path, long Size)> files)
    {
        _largeFilesAll = files;
        _largeFilesPanel.Spacing = 0;
        _largeFilesPanel.Children.Clear();
        if (files.Count == 0)
        {
            _largeFilesPanel.Children.Add(new TextBlock { Text = "没有发现 10 MB 以上的文件", FontSize = 12, Foreground = Brush(Text3Color), Margin = new Thickness(10, 6) });
            return;
        }
        _largeFilesPanel.Children.Add(BuildLargeFilesFilterBar(files.Count));
        var shown = files.Where(MatchesLargeFilesFilter).ToList();
        if (shown.Count == 0)
        {
            _largeFilesPanel.Children.Add(new TextBlock
            {
                Text = _largeFilesFilter switch { 1 => "没有 ≥ 1 GB 的文件", 2 => "没有 90 天未打开的大文件", _ => "没有符合条件的文件" },
                FontSize = 12,
                Foreground = Brush(Text3Color),
                Margin = new Thickness(10, 6)
            });
            return;
        }
        foreach (var item in shown)
        {
            var path = item.Path;
            var name = Path.GetFileName(path);
            var directory = ShortPath(Path.GetDirectoryName(path) ?? "");
            var cloud = IsCloudPath(path);

            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            titleLine.Children.Add(new TextBlock
            {
                Text = name,
                FontSize = 13,
                FontWeight = FontWeight.Medium,
                Foreground = Brush(TextColor),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });
            titleLine.Children.Add(Badge(FormatBytes(item.Size), Text2Color, AltColor, 11));
            if (cloud)
                titleLine.Children.Add(Badge("iCloud 本地副本", AccentColor));
            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(titleLine);
            left.Children.Add(new TextBlock { Text = directory, FontSize = 11.5, Foreground = Brush(Text2Color), TextTrimming = TextTrimming.CharacterEllipsis });

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Width = 166, HorizontalAlignment = HorizontalAlignment.Right };
            var revealButton = PillButton("访达", AltColor, TextColor);
            revealButton.Click += (_, _) => Reveal(path);
            actions.Children.Add(revealButton);
            Button? trashButton = null;
            if (cloud)
            {
                var cloudBadge = Badge("保留云端", AccentColor);
                ToolTip.SetTip(cloudBadge, "可点「一键移出 iCloud 本地副本」或访达「移除下载」保留云端，不建议直接删除（会同步到其他设备）");
                actions.Children.Add(cloudBadge);
            }
            else
            {
                trashButton = PillButton("移到废纸篓", TintColor(DangerColor, 24), DangerColor);
                actions.Children.Add(trashButton);
            }

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            row.Children.Add(left);
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);
            var rowBorder = HoverRow(row);
            if (trashButton != null)
            {
                var capturedButton = trashButton;
                capturedButton.Click += async (_, _) => await TrashRowAsync(path, rowBorder, capturedButton);
            }
            AddRowWithDivider(_largeFilesPanel, rowBorder);
        }
    }

    private Control BuildLargeFilesFilterBar(int totalCount)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 2, 0, 6) };
        string[] options = ["全部", "≥ 1 GB", "90 天未打开"];
        for (var i = 0; i < options.Length; i++)
        {
            var index = i;
            var active = _largeFilesFilter == index;
            var button = PillButton(options[i], active ? AccentColor : AltColor, active ? Colors.White : TextColor, 11.5);
            button.Click += (_, _) =>
            {
                _largeFilesFilter = index;
                FillLargeFiles(_largeFilesAll);
            };
            bar.Children.Add(button);
        }
        bar.Children.Add(new TextBlock
        {
            Text = $"共 {totalCount} 个 ≥10 MB 的文件",
            FontSize = 11.5,
            Foreground = Brush(Text3Color),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        });
        return bar;
    }

    private bool MatchesLargeFilesFilter((string Path, long Size) item)
    {
        return _largeFilesFilter switch
        {
            1 => item.Size >= 1024L * 1024 * 1024,
            2 => IsStaleFile(item.Path),
            _ => true
        };
    }

    private static bool IsStaleFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            return DateTime.Now - File.GetLastAccessTime(path) > TimeSpan.FromDays(90);
        }
        catch { return false; }
    }

    private void FillLargeDirs(List<(string Path, long Size)> dirs)
    {
        _largeDirsPanel.Spacing = 0;
        _largeDirsPanel.Children.Clear();
        if (dirs.Count == 0)
        {
            _largeDirsPanel.Children.Add(new TextBlock { Text = "没有可显示的目录数据", FontSize = 12, Foreground = Brush(Text3Color), Margin = new Thickness(10, 6) });
            return;
        }
        foreach (var item in dirs)
        {
            var path = item.Path;
            var cloud = IsCloudPath(path);
            var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            titleLine.Children.Add(new TextBlock
            {
                Text = ShortPath(path),
                FontSize = 12.5,
                Foreground = Brush(TextColor),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (cloud) titleLine.Children.Add(Badge("iCloud 本地", AccentColor));
            var revealButton = PillButton("访达", AltColor, TextColor);
            revealButton.Click += (_, _) => Reveal(path);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Width = 166, HorizontalAlignment = HorizontalAlignment.Right };
            actions.Children.Add(Badge(FormatBytes(item.Size), Text2Color, AltColor, 11));
            actions.Children.Add(revealButton);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
            row.Children.Add(titleLine);
            Grid.SetColumn(actions, 1);
            row.Children.Add(actions);
            AddRowWithDivider(_largeDirsPanel, HoverRow(row, 6, 6));
        }
    }

    private async Task TrashRowAsync(string path, Control row, Button button)
    {
        if (!await ConfirmAsync("移到废纸篓", $"将「{ShortPath(path)}」移入废纸篓？"))
            return;
        if (TryMoveToTrashRecorded(path, Guid.NewGuid().ToString("N"), out _))
        {
            row.IsVisible = false;
            _statusText.Text = $"已移入废纸篓：{ShortPath(path)}";
            await RefreshTrashAsync();
        }
        else
        {
            button.IsEnabled = false;
            _statusText.Text = "移入废纸篓失败（文件可能正在使用或没有权限）";
        }
    }

    // ── AI 清理建议 + 勾选项目一键清理 ─────────────────────────

    private bool IsUserCleanablePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (IsCloudPath(path)) return false;
        if (!path.StartsWith(_home + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
        var relative = path[(_home.Length + 1)..];
        if (relative.StartsWith("Library/Keychains", StringComparison.Ordinal)
            || relative.StartsWith("Library/Mail", StringComparison.Ordinal)
            || relative.StartsWith("Library/Containers/com.apple", StringComparison.Ordinal)
            || relative.StartsWith("Library/Group Containers/group.com.apple", StringComparison.Ordinal))
            return false;
        return true;
    }

    private void RebuildCleanCandidates()
    {
        _candidates.Clear();
        _aiCandidatesPanel.Children.Clear();
        if (_result == null)
        {
            _aiCandidatesPanel.Children.Add(new TextBlock { Text = "还没有扫描结果：先点右上角「开始扫描」后，这里会列出可勾选的清理项目。", FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap });
            UpdateAiCleanSummary();
            return;
        }
        foreach (var target in CleanTargets)
        {
            _result.TargetSizes.TryGetValue(target.Name, out var size);
            if (size <= 0) continue;
            var full = Path.Combine(_home, target.RelPath);
            AddCleanCandidate(new CleanCandidate
            {
                Target = target,
                Name = target.Name,
                Path = full,
                Size = size,
                Caution = target.Caution
            }, $"{target.Name} · {FormatBytes(size)}  [{(target.Caution ? "需确认" : "可放心清理")}]");
        }
        foreach (var item in _result.TopFiles)
        {
            if (!IsUserCleanablePath(item.Path)) continue;
            AddCleanCandidate(new CleanCandidate
            {
                Name = Path.GetFileName(item.Path),
                Path = item.Path,
                Size = item.Size,
                Caution = true
            }, $"大文件：{Path.GetFileName(item.Path)} · {FormatBytes(item.Size)} · {ShortPath(Path.GetDirectoryName(item.Path) ?? "")}  [需确认]");
        }
        if (_candidates.Count == 0)
            _aiCandidatesPanel.Children.Add(new TextBlock { Text = "没有发现可清理的缓存或用户目录大文件。", FontSize = 12, Opacity = 0.6 });
        UpdateAiCleanSummary();
    }

    private void AddCleanCandidate(CleanCandidate candidate, string label)
    {
        var box = new CheckBox { Content = label, IsChecked = false, FontSize = 12.5, Foreground = Brush(TextColor) };
        ToolTip.SetTip(box, candidate.Path);
        box.IsCheckedChanged += (_, _) => UpdateAiCleanSummary();
        candidate.Box = box;
        _candidates.Add(candidate);
        _aiCandidatesPanel.Children.Add(new Border
        {
            Background = Brush(AltColor),
            BorderBrush = Brush(DividerColor),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 6, 10, 6),
            Child = box
        });
    }

    private void SelectCandidates(bool safeOnly)
    {
        foreach (var candidate in _candidates)
        {
            if (candidate.Box == null) continue;
            candidate.Box.IsChecked = safeOnly && candidate.Target != null && !candidate.Caution;
        }
        UpdateAiCleanSummary();
    }

    private void UpdateAiCleanSummary()
    {
        var chosen = _candidates.Where(item => item.Box.IsChecked == true).ToList();
        var total = chosen.Sum(item => item.Size);
        _aiCleanButton.IsEnabled = !_cleaning && chosen.Count > 0;
        _aiCleanButton.Content = chosen.Count > 0
            ? $"一键清理所选（{chosen.Count} 项 · {FormatBytes(total)}）"
            : "一键清理所选";
        _aiSummaryText.Text = chosen.Count > 0
            ? $"已选 {chosen.Count} 项，预计释放 {FormatBytes(total)}；点「一键清理所选」后还会再确认一次，全部先移入废纸篓，可随时放回。"
            : "未选择任何项目。默认不勾选；确认不再需要的缓存或大文件再勾选，清理全部进入废纸篓。";
    }

    private async Task ExecuteSelectedCleanupAsync()
    {
        if (_cleaning || _result == null) return;
        var chosen = _candidates.Where(item => item.Box.IsChecked == true).ToList();
        if (chosen.Count == 0) return;
        var total = chosen.Sum(item => item.Size);
        var cautionCount = chosen.Count(item => item.Caution);
        var preview = string.Join("\n", chosen.Take(12).Select(item => $"• {item.Name}（{FormatBytes(item.Size)}）{(item.Caution ? " [需确认]" : "")}"));
        var message = $"将把选中的 {chosen.Count} 项（共约 {FormatBytes(total)}）移入废纸篓：\n\n{preview}"
            + (chosen.Count > 12 ? $"\n… 其余 {chosen.Count - 12} 项" : "")
            + $"\n\n{(cautionCount > 0 ? $"其中 {cautionCount} 项为「需确认」内容，请确认已备份或不再需要。\n" : "")}不会永久删除，可在回收站放回。是否继续？";
        if (!await ConfirmAsync("一键清理所选", message)) return;

        _cleaning = true;
        UpdateAiCleanSummary();
        int ok = 0, fail = 0;
        long freed = 0;
        var failures = new List<string>();
        var removedFiles = new HashSet<string>(StringComparer.Ordinal);
        var cleanupBatch = Guid.NewGuid().ToString("N");
        try
        {
            foreach (var candidate in chosen)
            {
                if (candidate.Target is { } target)
                {
                    var full = Path.Combine(_home, target.RelPath);
                    int moved = 0, bad = 0;
                    try
                    {
                        if (Directory.Exists(full))
                        {
                            foreach (var entry in Directory.EnumerateFileSystemEntries(full).ToArray())
                            {
                                if (TryMoveToTrashRecorded(entry, cleanupBatch, out _)) moved++;
                                else bad++;
                            }
                        }
                        else if (File.Exists(full))
                        {
                            if (TryMoveToTrashRecorded(full, cleanupBatch, out _)) moved++;
                            else bad++;
                        }
                    }
                    catch { bad++; }
                    if (moved > 0)
                    {
                        ok++;
                        freed += candidate.Size;
                    }
                    if (bad > 0)
                    {
                        fail++;
                        failures.Add($"{candidate.Name}：{bad} 个子项未移动");
                        var leftBytes = GetSize(full);
                        _result.TargetSizes[target.Name] = leftBytes > 0 ? leftBytes : 0;
                    }
                    else
                    {
                        _result.TargetSizes[target.Name] = 0;
                    }
                }
                else
                {
                    if (TryMoveToTrashRecorded(candidate.Path, cleanupBatch, out _))
                    {
                        ok++;
                        freed += candidate.Size;
                        removedFiles.Add(candidate.Path);
                    }
                    else
                    {
                        fail++;
                        failures.Add(candidate.Name);
                    }
                }
            }
            if (removedFiles.Count > 0)
                _result.TopFiles.RemoveAll(item => removedFiles.Contains(item.Path));
            SaveCache(_result);
            FillTargets(_result);
            FillLargeFiles(_result.TopFiles);
            FillLargeDirs(_result.TopDirs);
            RenderVisualization(_result);
            RebuildCleanCandidates();
            _statusText.Text = fail > 0
                ? $"一键清理：成功 {ok} 项（约 {FormatBytes(freed)}），{fail} 项部分失败" + (failures.Count > 0 ? $"（{string.Join("；", failures.Take(3))}）" : "")
                : $"一键清理完成：{ok} 项已移入废纸篓，约 {FormatBytes(freed)}";
            await RefreshTrashAsync();
        }
        finally
        {
            _cleaning = false;
            UpdateAiCleanSummary();
        }
    }

    private async Task GenerateAiSuggestionsAsync()
    {
        if (_aiBusy) return;
        if (_result == null)
        {
            _aiText.Text = "还没有扫描结果：请先点击右上角「开始扫描」，或等待载入上次扫描记录。";
            return;
        }
        _aiBusy = true;
        _aiButton.IsEnabled = false;
        _aiButton.Content = "正在生成…";
        _aiText.Text = "正在生成清理建议…";
        try
        {
            var (endpoint, model, key) = ReadAiConfig();
            Uri? uri = null;
            var configured = !string.IsNullOrWhiteSpace(key)
                && Uri.TryCreate(endpoint, UriKind.Absolute, out uri)
                && uri != null
                && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));
            if (!configured || uri == null)
            {
                _aiText.Text = "内置规则建议（未配置 AI 模型：可在 设置 → Copilot 填写 API 地址、模型与 Key 后重新生成模型建议）\n\n" + BuildRuleAdvice(_result);
                return;
            }
            try
            {
                var advice = await RequestAiAdviceAsync(uri, model, key!, BuildAiPrompt(_result));
                _aiText.Text = $"AI 建议 · {model}\n\n{advice}\n\n以上为模型建议，仅供参考；请在下方勾选要清理的项目后点「一键清理所选」，清理都会先进入废纸篓。";
            }
            catch (Exception ex)
            {
                _aiText.Text = $"模型建议请求失败：{ex.Message}\n（模型 {model} · 地址 {endpoint}；可点「测试模型连接」定位配置问题）\n\n已改用内置规则建议：\n\n{BuildRuleAdvice(_result)}";
            }
        }
        finally
        {
            _aiBusy = false;
            _aiButton.IsEnabled = true;
            _aiButton.Content = "生成 AI 清理建议";
        }
    }

    private static (string Endpoint, string Model, string? Key) ReadAiConfig()
    {
        try
        {
            var settings = App.Services.GetRequiredService<CopilotSettings>();
            var key = App.Services.GetRequiredService<CopilotCredentialStore>().Read();
            return (settings.Endpoint, settings.Model, key);
        }
        catch
        {
            return ("", "", null);
        }
    }

    private string BuildAiPrompt(ScanResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"扫描范围：整机 /（跳过 /System、/Volumes、/dev 等系统只读卷）；扫描时间 {result.ScannedAt.LocalDateTime:yyyy-MM-dd HH:mm}。");
        sb.AppendLine($"共 {result.FileCount:N0} 个文件，合计 {FormatBytes(result.TotalBytes)}，无权限跳过 {result.Skipped} 处。");
        sb.AppendLine($"iCloud / 云盘本地副本：{result.CloudFiles:N0} 个，{FormatBytes(result.CloudBytes)}（占用本地空间；不要建议直接删除，如需释放可建议使用应用内「一键移出 iCloud 本地副本」或访达「移除下载」保留云端）。纯云端占位（未下载本地）：{result.CloudPlaceholderFiles:N0} 个，{FormatBytes(result.CloudPlaceholderBytes)}（几乎不占本地空间，无需清理）。");
        sb.AppendLine($"文件类型分布：{string.Join("、", result.Categories.OrderByDescending(p => p.Value).Where(p => p.Value > 0).Select(p => $"{p.Key} {FormatBytes(p.Value)}"))}。");
        sb.AppendLine("可清理目标（名称 | 大小 | 风险 | 说明）：");
        foreach (var target in CleanTargets)
        {
            result.TargetSizes.TryGetValue(target.Name, out var size);
            sb.AppendLine($"- {target.Name} | {(size > 0 ? FormatBytes(size) : "不存在")} | {(target.Caution ? "需确认" : "可放心清理")} | {target.Explanation}");
        }
        sb.AppendLine("用户目录大文件 Top（已排除 iCloud 云盘与系统目录）：");
        foreach (var item in result.TopFiles.Where(item => IsUserCleanablePath(item.Path)).Take(12))
            sb.AppendLine($"- {ShortPath(item.Path)} | {FormatBytes(item.Size)}");
        sb.AppendLine("目录占用 Top 8：");
        foreach (var item in result.TopDirs.Take(8))
            sb.AppendLine($"- {ShortPath(item.Path)} | {FormatBytes(item.Size)}");
        return sb.ToString();
    }

    private string BuildRuleAdvice(ScanResult result)
    {
        var lines = new List<string>();
        long safeSum = 0, cautionSum = 0;
        var rows = new List<(CleanTarget Target, long Size)>();
        foreach (var target in CleanTargets)
        {
            result.TargetSizes.TryGetValue(target.Name, out var size);
            if (size <= 0) continue;
            rows.Add((target, size));
            if (target.Caution) cautionSum += size; else safeSum += size;
        }
        lines.Add($"预计可释放：可放心清理约 {FormatBytes(safeSum)}，需确认项目约 {FormatBytes(cautionSum)}（合计 {FormatBytes(safeSum + cautionSum)}）。");
        var step = 1;
        if (rows.Any(r => !r.Target.Caution))
        {
            lines.Add($"{step++}. 先清理可自动重建的缓存（风险低）：");
            foreach (var (target, size) in rows.Where(r => !r.Target.Caution).OrderByDescending(r => r.Size))
                lines.Add($"   • {target.Name}：{FormatBytes(size)} —— {target.Explanation}");
        }
        if (rows.Any(r => r.Target.Caution))
        {
            lines.Add($"{step++}. 逐项确认后再清理（可能含历史版本/归档/需重新下载）：");
            foreach (var (target, size) in rows.Where(r => r.Target.Caution).OrderByDescending(r => r.Size))
                lines.Add($"   • {target.Name}：{FormatBytes(size)} —— {target.Explanation}");
        }
        var bigFiles = result.TopFiles.Where(item => IsUserCleanablePath(item.Path) && item.Size >= 512L * 1024 * 1024).Take(4).ToList();
        if (bigFiles.Count > 0)
        {
            lines.Add($"{step++}. 值得检查的用户目录大文件（≥512 MB，系统/虚拟机镜像已排除）：");
            foreach (var (path, size) in bigFiles)
                lines.Add($"   • {FormatBytes(size)}  {ShortPath(path)}");
        }
        if (result.CloudFiles > 0 || result.CloudPlaceholderFiles > 0)
        {
            lines.Add($"{step++}. iCloud 云盘说明：");
            if (result.CloudFiles > 0)
                lines.Add($"   • 云盘本地副本 {result.CloudFiles:N0} 个（{FormatBytes(result.CloudBytes)}）占用本地空间；直接删除会同步到其他设备，不建议。如需腾空间，可点「一键移出 iCloud 本地副本」批量移出（或访达「移除下载」），只保留云端。");
            if (result.CloudPlaceholderFiles > 0)
                lines.Add($"   • 纯云端占位 {result.CloudPlaceholderFiles:N0} 个（{FormatBytes(result.CloudPlaceholderBytes)}）尚未下载本地，几乎不占空间，无需清理。");
        }
        if (step == 1)
            lines.Add("没有发现明显可清理的缓存或用户目录大文件。");
        lines.Add("备份提醒：微信附件、WPS 备份可先用下方「备份微信 / WPS 到 U 盘」增量复制到外置卷，再决定是否清理本机副本；清理一律先进入废纸篓，可放回。");
        return string.Join("\n", lines);
    }

    private static string EscapeJson(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    private static async Task<string> RequestAiAdviceAsync(Uri endpoint, string model, string key, string prompt)
    {
        var url = endpoint.ToString().TrimEnd('/') + "/chat/completions";
        const string system = "你是谨慎的 macOS 磁盘空间清理顾问。只根据用户提供的本机扫描摘要给中文建议，绝不声称已执行任何操作。要求："
            + "1) 先列可放心清理的缓存（可重建），再列需确认项；2) 每项写明预估可释放空间与一句理由；"
            + "3) 不要建议删除系统文件、应用程序本体、个人文档原件、照片原件；iCloud 云盘本地副本不要建议直接删除（可建议使用应用内「一键移出 iCloud 本地副本」或访达「移除下载」保留云端）；纯云端占位几乎不占空间无需清理；"
            + "4) 微信/WPS 等重要资料提示先用 U 盘备份功能备份再清理；5) 最多 6 条，最后给一句预计可释放范围；"
            + "6) 用简洁纯文本分条（1. 2. 或 • 开头），不要 Markdown 标记（不要星号、反引号、井号），不要表情符号。";
        var payload = "{\"model\":" + EscapeJson(model) + ",\"temperature\":0.2,\"messages\":[{\"role\":\"system\",\"content\":"
            + EscapeJson(system) + "},{\"role\":\"user\",\"content\":" + EscapeJson(prompt) + "}]}";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await Http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode}：{Truncate(body.Replace('\n', ' ').Replace('\r', ' '), 140)}");
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("模型响应缺少 choices");
        var content = choices[0].GetProperty("message").GetProperty("content").GetString();
        if (string.IsNullOrWhiteSpace(content)) throw new InvalidOperationException("模型未返回内容");
        return content.Trim();
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    // ── 备份微信 / WPS 到 U 盘（参考 ZSpace 备份方案，增量 + 权限可见） ──

    private string ManualSourcesFile => Path.Combine(CacheDirectory, "backup-manual-sources.txt");
    private string LastVolumeFile => Path.Combine(CacheDirectory, "backup-last-volume.txt");

    private void LoadManualSources()
    {
        try
        {
            if (!File.Exists(ManualSourcesFile)) return;
            foreach (var line in File.ReadAllLines(ManualSourcesFile, Encoding.UTF8))
            {
                var path = line.Trim();
                if (path.Length > 0 && !_manualBackupPaths.Contains(path)) _manualBackupPaths.Add(path);
            }
        }
        catch { }
    }

    private void SaveManualSources()
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            File.WriteAllLines(ManualSourcesFile, _manualBackupPaths.Select(SanitizeField).ToArray(), new UTF8Encoding(false));
        }
        catch { }
    }

    private static string SanitizeKey(string value)
    {
        var sb = new StringBuilder();
        foreach (var ch in value)
            sb.Append(char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_');
        var text = sb.ToString().Trim('_');
        if (text.Length == 0) text = "item";
        return text.Length > 28 ? text[..28] : text;
    }

    private async Task AddManualFolderAsync()
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择要备份的文件夹",
                AllowMultiple = true
            });
            var added = 0;
            foreach (var folder in folders)
            {
                var path = folder.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(path)) continue;
                path = path.TrimEnd(Path.DirectorySeparatorChar);
                if (path.Length == 0) continue;
                if (!_manualBackupPaths.Contains(path))
                {
                    _manualBackupPaths.Add(path);
                    added++;
                }
            }
            if (added > 0)
            {
                SaveManualSources();
                RefreshBackupSources();
            }
        }
        catch (Exception ex)
        {
            _backupDetectText.Text = $"选择文件夹失败：{ex.Message}";
        }
    }

    private static (long Size, int Files) MeasureBackupSource(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                return (info.Length, 1);
            }
            if (!Directory.Exists(path)) return (-1, 0);
            long size = 0;
            int count = 0;
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                try
                {
                    var info = new FileInfo(file);
                    size += info.Length;
                    count++;
                }
                catch { }
            }
            return (size, count);
        }
        catch
        {
            return (-1, 0);
        }
    }

    private void RefreshBackupVolumes()
    {
        var volumes = new List<BackupVolume>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                var name = drive.Name;
                if (!name.StartsWith("/Volumes/", StringComparison.Ordinal)) continue;
                if (name.StartsWith("/Volumes/Recovery", StringComparison.Ordinal)) continue;
                long free = 0;
                try { free = drive.AvailableFreeSpace; } catch { }
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? name : $"{drive.VolumeLabel}（{name}）";
                volumes.Add(new BackupVolume(name, label, free));
            }
        }
        catch { }
        var previous = (_backupVolumeBox.SelectedItem as BackupVolume)?.Root;
        if (string.IsNullOrEmpty(previous))
        {
            try { if (File.Exists(LastVolumeFile)) previous = File.ReadAllText(LastVolumeFile).Trim(); }
            catch { }
        }
        _backupVolumeBox.ItemsSource = volumes;
        var selected = volumes.FirstOrDefault(v => v.Root == previous) ?? volumes.FirstOrDefault();
        _backupVolumeBox.SelectedItem = selected;
        UpdateBackupDestText();
    }

    private void UpdateBackupDestText()
    {
        if (_backupVolumeBox.SelectedItem is BackupVolume volume)
        {
            var writable = CheckWritable(volume.Root);
            _backupDestText.Text = writable
                ? $"备份位置：{volume.Root}/MacExplorerBackup/<来源>/…（固定目录增量更新；首次写入校验文件后开始复制）"
                : $"注意：{volume.Root} 当前不可写入，请检查 U 盘是否已解锁/可用。";
            if (writable)
            {
                try
                {
                    Directory.CreateDirectory(CacheDirectory);
                    File.WriteAllText(LastVolumeFile, volume.Root, new UTF8Encoding(false));
                }
                catch { }
            }
        }
        else
        {
            _backupDestText.Text = "未检测到外置卷 / U 盘：请插入 U 盘（挂载到 /Volumes）后点「刷新」。";
        }
    }

    private static bool CheckWritable(string root)
    {
        try
        {
            var probe = Path.Combine(root, ".macexplorer-write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RefreshBackupSources()
    {
        _backupSourcesPanel.Children.Clear();
        _backupRows.Clear();
        _sourceStats.Clear();
        var issues = new List<string>();
        LoadManualSources();

        void Add(string key, string label, string path, bool manual = false)
        {
            if (_backupRows.Any(r => string.Equals(r.Path, path, StringComparison.Ordinal))) return;
            var check = new CheckBox { Content = label, IsChecked = true, FontSize = 12.5, Foreground = Brush(TextColor) };
            var pathText = new TextBlock
            {
                Text = ShortPath(path),
                FontSize = 11,
                Foreground = Brush(Text3Color),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(24, 0, 0, 0)
            };
            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(check);
            left.Children.Add(pathText);
            var sizeText = new TextBlock { Text = "统计中…", FontSize = 12, Foreground = Brush(Text2Color), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0) };
            var reveal = PillButton("访达", AltColor, TextColor, 11.5);
            reveal.Click += (_, _) => Reveal(path);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            buttons.Children.Add(reveal);
            if (manual)
            {
                var remove = PillButton("移除", TintColor(DangerColor, 24), DangerColor, 11.5);
                remove.Click += (_, _) =>
                {
                    _manualBackupPaths.Remove(path);
                    SaveManualSources();
                    RefreshBackupSources();
                };
                buttons.Children.Add(remove);
            }
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            row.Children.Add(left);
            Grid.SetColumn(sizeText, 1);
            row.Children.Add(sizeText);
            Grid.SetColumn(buttons, 2);
            row.Children.Add(buttons);
            _backupSourcesPanel.Children.Add(row);
            var item = new BackupRow { Box = check, Key = key, Label = label, Path = path, SizeText = sizeText, Manual = manual };
            _backupRows.Add(item);
            check.IsCheckedChanged += (_, _) => UpdateBackupPlanText();
        }

        // 微信 4.x：~/Library/Containers/com.tencent.xinWeChat/Data/Documents/xwechat_files/<账号>/msg/{attach,video,file}
        var weChatRoot = Path.Combine(_home, "Library/Containers/com.tencent.xinWeChat/Data/Documents/xwechat_files");
        if (Directory.Exists(weChatRoot))
        {
            try
            {
                var found = 0;
                foreach (var account in Directory.EnumerateDirectories(weChatRoot))
                {
                    var accountName = Path.GetFileName(account);
                    if (accountName.Equals("Backup", StringComparison.OrdinalIgnoreCase) || accountName.Equals("all_users", StringComparison.OrdinalIgnoreCase)) continue;
                    var msg = Path.Combine(account, "msg");
                    var attach = Path.Combine(msg, "attach");
                    var video = Path.Combine(msg, "video");
                    var file = Path.Combine(msg, "file");
                    if (Directory.Exists(attach)) { Add($"WeChat-{accountName}-attach", $"微信图片与附件 · {accountName}", attach); found++; }
                    if (Directory.Exists(video)) { Add($"WeChat-{accountName}-video", $"微信视频 · {accountName}", video); found++; }
                    if (Directory.Exists(file)) { Add($"WeChat-{accountName}-files", $"微信聊天文件 · {accountName}", file); found++; }
                }
                if (found == 0)
                    issues.Add("已找到微信数据目录，但未发现 attach / video / file 子目录（可能账号尚未接收过附件或文件）。");
            }
            catch (Exception ex)
            {
                issues.Add($"微信数据目录读取失败：{ex.GetType().Name} — {ex.Message}。若已安装微信，请到 系统设置 → 隐私与安全性 → 完全磁盘访问 中允许 Mac Explorer 后点「刷新」重新检测。");
            }
        }
        else
        {
            issues.Add("未找到微信 4.x 数据目录（xwechat_files）。若已安装并登录微信，通常是 macOS 隐私权限拦截：请到 系统设置 → 隐私与安全性 → 完全磁盘访问 中允许 Mac Explorer 后点「刷新」，或点「添加文件夹…」手动选择。");
        }

        // 微信 3.x 旧布局（尽力发现，没有则忽略）
        try
        {
            var oldBase = Path.Combine(_home, "Library/Containers/com.tencent.xinWeChat/Data/Library/Application Support/com.tencent.xinWeChat");
            if (Directory.Exists(oldBase))
            {
                foreach (var version in Directory.EnumerateDirectories(oldBase).Take(10))
                {
                    foreach (var hash in Directory.EnumerateDirectories(version).Take(10))
                    {
                        var message = Path.Combine(hash, "Message");
                        if (Directory.Exists(message)) Add($"WeChatLegacy-{SanitizeKey(Path.GetFileName(hash))}", "微信旧版聊天文件", message);
                        var temp = Path.Combine(hash, "MessageTemp");
                        if (Directory.Exists(temp)) Add($"WeChatLegacyTemp-{SanitizeKey(Path.GetFileName(hash))}", "微信旧版缓存附件", temp);
                    }
                }
            }
        }
        catch { }

        // WPS
        try
        {
            var wpsRoot = Path.Combine(_home, "Library/Containers/com.kingsoft.wpsoffice.mac/Data");
            var wpsBackup = Path.Combine(wpsRoot, ".kingsoft/office6/data/backup");
            var wpsCache = Path.Combine(wpsRoot, "Library/Application Support/Kingsoft/WPS Cloud Files/userdata/qing/filecache");
            if (Directory.Exists(wpsBackup)) Add("WPS-Backup", "WPS 自动备份（历史版本副本）", wpsBackup);
            if (Directory.Exists(wpsCache)) Add("WPS-CloudCache", "WPS 云文档缓存（本地副本）", wpsCache);
        }
        catch (Exception ex)
        {
            issues.Add($"WPS 目录读取失败：{ex.Message}");
        }

        // 手动添加的文件夹
        foreach (var manualPath in _manualBackupPaths.ToArray())
        {
            if (!Directory.Exists(manualPath) && !File.Exists(manualPath))
            {
                issues.Add($"手动添加的文件夹已不存在：{ShortPath(manualPath)}");
                continue;
            }
            var leaf = Path.GetFileName(manualPath.TrimEnd(Path.DirectorySeparatorChar));
            if (string.IsNullOrEmpty(leaf)) leaf = manualPath;
            Add($"Manual-{SanitizeKey(leaf)}-{Math.Abs(manualPath.GetHashCode() % 100000)}", $"手动文件夹 · {leaf}", manualPath, manual: true);
        }

        _backupDetectText.Text = issues.Count == 0
            ? $"已发现 {_backupRows.Count} 个可备份来源（微信仅备份附件/文件，不含聊天数据库 db_storage）。"
            : $"已发现 {_backupRows.Count} 个来源；需要注意：\n• " + string.Join("\n• ", issues);
        if (_backupRows.Count == 0)
            _backupSourcesPanel.Children.Add(new TextBlock { Text = "没有可备份的来源，可点「添加文件夹…」手动选择。", FontSize = 12, Foreground = Brush(Text3Color), TextWrapping = TextWrapping.Wrap });

        UpdateBackupPlanText();
        if (_backupRows.Count == 0) return;
        var snapshot = _backupRows.ToList();
        _ = Task.Run(() =>
        {
            foreach (var row in snapshot)
            {
                var (size, files) = MeasureBackupSource(row.Path);
                Dispatcher.UIThread.Post(() =>
                {
                    _sourceStats[row.Key] = (size, files);
                    if (row.SizeText != null)
                        row.SizeText.Text = size < 0 ? "不可读取" : $"{FormatBytes(size)} · {files:N0} 个文件";
                    UpdateBackupPlanText();
                });
            }
        });
    }

    private void UpdateBackupPlanText()
    {
        if (_backupPlanText == null || _backupRows == null) return;
        var volume = _backupVolumeBox.SelectedItem as BackupVolume;
        var selected = _backupRows.Where(row => row.Box.IsChecked == true).ToList();
        long known = 0;
        var unknown = 0;
        foreach (var row in selected)
        {
            if (_sourceStats.TryGetValue(row.Key, out var stat)) known += stat.Size;
            else unknown++;
        }
        if (volume == null)
        {
            _backupPlanText.Text = $"已选 {selected.Count} 个来源 · 预计 {FormatBytes(known)}{(unknown > 0 ? $"（另有 {unknown} 个统计中）" : "")} · 等待选择 U 盘";
            _backupButton.IsEnabled = false;
            return;
        }
        var insufficient = unknown == 0 && known > volume.FreeBytes;
        _backupPlanText.Text = $"已选 {selected.Count} 个来源 · 预计 {FormatBytes(known)}{(unknown > 0 ? $"（另有 {unknown} 个统计中）" : "")} · U 盘可用 {FormatBytes(volume.FreeBytes)}"
            + (insufficient ? " —— 空间不足，请更换更大的 U 盘或取消部分来源" : "");
        _backupButton.IsEnabled = selected.Count > 0 && !insufficient;
    }

    private async Task ToggleBackupAsync()
    {
        if (_backingUp)
        {
            _backupCts?.Cancel();
            return;
        }
        if (_backupVolumeBox.SelectedItem is not BackupVolume volume)
        {
            _backupStatusText.Text = "请先插入 U 盘并选择目标卷（挂载到 /Volumes）。";
            return;
        }
        var selected = _backupRows.Where(row => row.Box.IsChecked == true).ToList();
        if (selected.Count == 0)
        {
            _backupStatusText.Text = "请至少勾选一个要备份的来源。";
            return;
        }
        if (!CheckWritable(volume.Root))
        {
            _backupStatusText.Text = $"{volume.Root} 不可写入，备份已取消。";
            return;
        }

        var destRoot = Path.Combine(volume.Root, "MacExplorerBackup");
        _backingUp = true;
        _backupButton.Content = "取消备份";
        _backupStatusText.Text = "正在枚举要备份的文件…";
        var cts = new CancellationTokenSource();
        _backupCts = cts;
        try
        {
            var files = new List<BackupFile>();
            await Task.Run(() =>
            {
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                foreach (var row in selected)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (File.Exists(row.Path))
                        {
                            var info = new FileInfo(row.Path);
                            files.Add(new BackupFile(row.Path, row.Key, Path.GetFileName(row.Path), info.Length, info.LastWriteTimeUtc.Ticks));
                        }
                        else
                        {
                            foreach (var file in Directory.EnumerateFiles(row.Path, "*", options))
                            {
                                cts.Token.ThrowIfCancellationRequested();
                                long length = 0, mtime = 0;
                                try
                                {
                                    var info = new FileInfo(file);
                                    length = info.Length;
                                    mtime = info.LastWriteTimeUtc.Ticks;
                                }
                                catch { }
                                files.Add(new BackupFile(file, row.Key, Path.GetRelativePath(row.Path, file), length, mtime));
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        var message = $"{row.Label} 枚举失败：{ex.Message}";
                        Dispatcher.UIThread.Post(() => _backupStatusText.Text = message);
                    }
                }
            }, cts.Token);

            Directory.CreateDirectory(destRoot);
            var copied = 0;
            var skipped = 0;
            var failed = 0;
            long copiedBytes = 0, skippedBytes = 0, totalBytes = 0;
            foreach (var file in files) totalBytes += Math.Max(0, file.Length);
            var errors = new List<string>();
            var lastReport = Environment.TickCount64;
            foreach (var file in files)
            {
                cts.Token.ThrowIfCancellationRequested();
                var destination = Path.Combine(destRoot, SanitizeKey(file.Key), file.Relative);
                try
                {
                    var destInfo = new FileInfo(destination);
                    if (destInfo.Exists && destInfo.Length == file.Length
                        && Math.Abs(destInfo.LastWriteTimeUtc.Ticks - file.MtimeTicks) <= TimeSpan.TicksPerSecond * 2)
                    {
                        skipped++;
                        skippedBytes += file.Length;
                    }
                    else
                    {
                        var parent = Path.GetDirectoryName(destination);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        File.Copy(file.Source, destination, overwrite: true);
                        try { File.SetLastWriteTimeUtc(destination, new DateTime(file.MtimeTicks, DateTimeKind.Utc)); } catch { }
                        copied++;
                        copiedBytes += file.Length;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed++;
                    if (errors.Count < 20) errors.Add($"{file.Relative}: {ex.Message}");
                }

                var now = Environment.TickCount64;
                if (now - lastReport >= 400)
                {
                    lastReport = now;
                    var copiedSnapshot = copied;
                    var skippedSnapshot = skipped;
                    var failedSnapshot = failed;
                    var totalSnapshot = files.Count;
                    var copiedBytesSnapshot = copiedBytes;
                    var totalBytesSnapshot = totalBytes;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_backingUp)
                            _backupStatusText.Text = $"正在增量备份：{copiedSnapshot + skippedSnapshot + failedSnapshot}/{totalSnapshot} 个文件 · 新复制 {FormatBytes(copiedBytesSnapshot)} · 跳过 {skippedSnapshot} · 失败 {failedSnapshot}（共 {FormatBytes(totalBytesSnapshot)}）";
                    });
                }
            }

            // 写 manifest 与说明，便于校验与还原
            try
            {
                var manifest = new StringBuilder();
                manifest.Append("{\n");
                manifest.Append($"  \"lastBackupAt\": \"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\",\n");
                manifest.Append($"  \"targetRoot\": {EscapeJson(destRoot)},\n");
                manifest.Append($"  \"copied\": {copied},\n  \"skipped\": {skipped},\n  \"failed\": {failed},\n  \"bytesCopied\": {copiedBytes},\n  \"totalSelectedFiles\": {files.Count},\n");
                manifest.Append("  \"sources\": [");
                manifest.Append(string.Join(", ", selected.Select(row => $"{{\"key\": {EscapeJson(SanitizeKey(row.Key))}, \"source\": {EscapeJson(ShortPath(row.Path))}}}")));
                manifest.Append("],\n  \"errors\": [");
                manifest.Append(string.Join(", ", errors.Take(10).Select(EscapeJson)));
                manifest.Append("]\n}\n");
                File.WriteAllText(Path.Combine(destRoot, "manifest.json"), manifest.ToString(), new UTF8Encoding(false));
            }
            catch { }
            try
            {
                var readme = Path.Combine(destRoot, "README.txt");
                if (!File.Exists(readme))
                    File.WriteAllText(readme,
                        "Mac Explorer 备份目录（增量备份）\r\n"
                        + "====================================\r\n\r\n"
                        + "按来源分目录保存，例如 WeChat-<账号>-attach\\、WPS-Backup\\ 等；目录内保持原始相对路径和修改时间。\r\n"
                        + "再次备份会跳过大小和修改时间一致的文件，只复制新增或变化的内容。\r\n"
                        + "还原：退出对应应用（微信/WPS），将各来源目录里的内容拷回原来的源路径覆盖即可；建议先另存。\r\n"
                        + "说明：不包含微信聊天数据库 db_storage；微信附件中的 .dat 为微信加密原样保存，需要由微信客户端自身读取。\r\n"
                        + "manifest.json 记录最近一次备份的时间、复制/跳过/失败数量和错误摘要。\r\n",
                        new UTF8Encoding(false));
            }
            catch { }

            _lastBackupRoot = destRoot;
            _backupRevealButton.IsEnabled = true;
            _backupStatusText.Text = failed > 0
                ? $"备份完成：新复制 {copied} 个（{FormatBytes(copiedBytes)}），跳过已是最新 {skipped} 个，{failed} 个失败（可能被占用）；位置：{destRoot}"
                : $"备份完成：新复制 {copied} 个（{FormatBytes(copiedBytes)}），跳过已是最新 {skipped} 个；位置：{destRoot}";
        }
        catch (OperationCanceledException)
        {
            _backupStatusText.Text = $"已取消备份（已复制的内容保留在 {destRoot}，未写入本次 manifest）。";
        }
        catch (Exception ex)
        {
            _backupStatusText.Text = $"备份失败：{ex.Message}";
        }
        finally
        {
            _backingUp = false;
            _backupButton.Content = "开始备份所选";
            _backupCts = null;
            cts.Dispose();
            UpdateBackupPlanText();
        }
    }

    // ── 文件操作与对话框 ──────────────────────────────────────

    private bool MoveToTrash(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var full = Path.GetFullPath(path);
            if (full == "/" || full == _home) return false;
            var trash = Path.Combine(_home, ".Trash");
            if (full.StartsWith(trash + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return false;
            Directory.CreateDirectory(trash);
            var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar));
            if (string.IsNullOrEmpty(name)) return false;
            var extension = Path.GetExtension(name);
            var stem = Path.GetFileNameWithoutExtension(name);
            var destination = Path.Combine(trash, name);
            var suffix = 2;
            while (File.Exists(destination) || Directory.Exists(destination))
            {
                destination = Path.Combine(trash, $"{stem} {suffix}{extension}");
                suffix++;
            }
            if (Directory.Exists(full)) Directory.Move(full, destination);
            else if (File.Exists(full)) File.Move(full, destination);
            else return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var confirmed = false;
        var dialog = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = Brush(SurfaceColor)
        };
        var okButton = PillButton("确认", DangerColor, Colors.White, 12.5);
        okButton.Padding = new Thickness(18, 0, 18, 0);
        var cancelButton = PillButton("取消", AltColor, TextColor, 12.5);
        cancelButton.Padding = new Thickness(18, 0, 18, 0);
        cancelButton.Margin = new Thickness(8, 0, 0, 0);
        okButton.Click += (_, _) =>
        {
            confirmed = true;
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(okButton);
        var stack = new StackPanel { Spacing = 16, Margin = new Thickness(22) };
        stack.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13, LineHeight = 20, Foreground = Brush(TextColor) });
        stack.Children.Add(buttons);
        dialog.Content = stack;
        await dialog.ShowDialog(this);
        return confirmed;
    }

    private static long GetSize(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path).Length;
            if (!Directory.Exists(path)) return -1;
            long total = 0;
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in Directory.EnumerateFiles(path, "*", options))
            {
                try { total += new FileInfo(file).Length; }
                catch { }
            }
            return total;
        }
        catch
        {
            return -1;
        }
    }

    // ── iCloud 本地副本移出（保留云端） ──────────────────────

    private const long MinEvictBytes = 1024L * 1024;

    private void UpdateEvictButtons()
    {
        if (_evictButton == null) return;
        var count = _result?.CloudFiles ?? 0;
        var bytes = _result?.CloudBytes ?? 0;
        _evictButton.IsEnabled = !_evicting && count > 0;
        _evictButton.Content = _evicting
            ? "正在移出本地副本…"
            : count > 0 ? $"一键移出 iCloud 本地副本（{count:N0} 个 · {FormatBytes(bytes)}）" : "一键移出 iCloud 本地副本";
    }

    private List<string> CloudEvictRoots()
    {
        var roots = new List<string>();
        var mobile = Path.Combine(_home, "Library", "Mobile Documents");
        if (Directory.Exists(mobile)) roots.Add(mobile);
        var cloudStorage = Path.Combine(_home, "Library", "CloudStorage");
        if (Directory.Exists(cloudStorage))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(cloudStorage))
                {
                    var name = Path.GetFileName(dir);
                    if (name.StartsWith("iCloudDrive-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("iCloud云盘-", StringComparison.OrdinalIgnoreCase))
                        roots.Add(dir);
                }
            }
            catch { }
        }
        return roots;
    }

    private List<string> ThirdPartyCloudRoots()
    {
        var roots = new List<string>();
        var cloudStorage = Path.Combine(_home, "Library", "CloudStorage");
        if (!Directory.Exists(cloudStorage)) return roots;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(cloudStorage))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith("iCloudDrive-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("iCloud云盘-", StringComparison.OrdinalIgnoreCase)) continue;
                roots.Add(dir);
            }
        }
        catch { }
        return roots;
    }

    private static (List<(string Path, long Size)> Files, long Bytes, int Placeholders) CollectLocalCloudFiles(IEnumerable<string> roots, long minBytes)
    {
        var files = new List<(string Path, long Size)>();
        long bytes = 0;
        var placeholders = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false
        };
        var stack = new Stack<DirectoryInfo>();
        foreach (var root in roots)
        {
            try { if (Directory.Exists(root)) stack.Push(new DirectoryInfo(root)); } catch { }
        }
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<FileSystemInfo> entries;
            try { entries = dir.EnumerateFileSystemInfos("*", options); }
            catch { continue; }
            try
            {
                foreach (var entry in entries)
                {
                    if (entry is DirectoryInfo sub)
                    {
                        stack.Push(sub);
                        continue;
                    }
                    if (entry is not FileInfo file) continue;
                    long length = 0;
                    try { length = file.Length; } catch { continue; }
                    if (file.Name.EndsWith(".icloud", StringComparison.OrdinalIgnoreCase))
                    {
                        placeholders++;
                        continue;
                    }
                    if (length < minBytes) continue;
                    if (!seen.Add(file.FullName)) continue;
                    files.Add((file.FullName, length));
                    bytes += length;
                }
            }
            catch { }
        }
        return (files, bytes, placeholders);
    }

    private async Task EvictCloudCopiesAsync()
    {
        if (_evicting) return;
        if (!OperatingSystem.IsMacOS())
        {
            _statusText.Text = "一键移出本地副本目前仅支持 macOS。";
            return;
        }
        var roots = CloudEvictRoots();
        if (roots.Count == 0)
        {
            _statusText.Text = "未找到 iCloud 云盘目录（~/Library/Mobile Documents），无法移出本地副本。";
            return;
        }
        _evicting = true;
        UpdateEvictButtons();
        try
        {
            _aiSummaryText.Text = "正在统计 iCloud 云盘已下载到本机的文件…";
            _statusText.Text = "正在统计 iCloud 本地副本…";
            var collected = await Task.Run(() =>
            {
                var icloud = CollectLocalCloudFiles(roots, MinEvictBytes);
                var third = CollectLocalCloudFiles(ThirdPartyCloudRoots(), MinEvictBytes);
                return (Files: icloud.Files, Bytes: icloud.Bytes, ThirdCount: third.Files.Count, ThirdBytes: third.Bytes);
            });
            var files = collected.Files;
            if (files.Count == 0)
            {
                _aiSummaryText.Text = "iCloud 云盘中没有 ≥ 1 MB 的本地副本可移出（纯云端占位无需处理）。";
                _statusText.Text = "没有可移出的 iCloud 本地副本。";
                return;
            }
            var message = $"将把 {files.Count:N0} 个已下载到本机的 iCloud 云盘文件（共 {FormatBytes(collected.Bytes)}）移出本地，只保留云端副本：\n\n"
                + "• 不会删除云端文件，也不会影响其他设备；\n"
                + "• 移出后文件仍显示在访达中，首次打开时会自动重新下载；\n"
                + "• 仅移出 ≥ 1 MB 的本地副本，更小的文件保留本地；\n"
                + "• 尚未上传到 iCloud 的文件会自动跳过，不会丢失数据。"
                + (collected.ThirdCount > 0 ? $"\n\n另有第三方云盘本地文件 {collected.ThirdCount:N0} 个（{FormatBytes(collected.ThirdBytes)}），不支持程序化移出，需在访达中右键对应云盘选择「释放空间 / 移除本地副本」。" : "")
                + "\n\n是否继续？";
            if (!await ConfirmAsync("一键移出 iCloud 本地副本", message)) return;

            int ok = 0, fail = 0;
            long freed = 0;
            var errors = new Dictionary<string, int>(StringComparer.Ordinal);
            var done = 0;
            await Task.Run(() =>
            {
                foreach (var (path, size) in files)
                {
                    if (ICloudEvictor.TryEvict(path, out var error))
                    {
                        ok++;
                        freed += size;
                    }
                    else
                    {
                        fail++;
                        var key = string.IsNullOrWhiteSpace(error) ? "未知原因" : error;
                        errors[key] = errors.TryGetValue(key, out var n) ? n + 1 : 1;
                    }
                    done++;
                    if (done % 200 == 0)
                    {
                        var snapshot = (done, ok, freed, total: files.Count);
                        Dispatcher.UIThread.Post(() =>
                        {
                            _statusText.Text = $"正在移出 iCloud 本地副本… 已处理 {snapshot.done:N0}/{snapshot.total:N0}（已移出 {snapshot.ok:N0} 个 · 约 {FormatBytes(snapshot.freed)}）";
                        });
                    }
                }
            });
            if (_result != null)
            {
                _result.CloudFiles = Math.Max(0, _result.CloudFiles - ok);
                _result.CloudBytes = Math.Max(0, _result.CloudBytes - freed);
                SaveCache(_result);
                RenderVisualization(_result);
            }
            var topError = errors.OrderByDescending(pair => pair.Value).Select(pair => pair.Key).FirstOrDefault();
            var detail = fail > 0 ? $"；{fail:N0} 个未移出（{Truncate(topError ?? "未知原因", 60)}）" : "";
            _statusText.Text = $"已移出 {ok:N0} 个 iCloud 本地副本，约释放 {FormatBytes(freed)}{detail}。建议重新扫描刷新整机数据。";
            UpdateAiCleanSummary();
            _aiSummaryText.Text = fail > 0
                ? $"一键移出完成：已移出 {ok:N0} 个本地副本（约 {FormatBytes(freed)}），{fail:N0} 个未能移出（多为尚未上传完成或已不在本地，云端数据不受影响）。重新扫描可刷新占用数字。"
                : $"一键移出完成：已移出 {ok:N0} 个本地副本（约 {FormatBytes(freed)}），云端文件均未删除。重新扫描可刷新占用数字。";
        }
        finally
        {
            _evicting = false;
            UpdateEvictButtons();
        }
    }

    /// <summary>通过 Objective-C 运行时调用 NSFileManager 的 evictUbiquitousItemAtURL:error:，把 iCloud 文件移出本地、保留云端副本。</summary>
    private static class ICloudEvictor
    {
        private const string ObjCLibrary = "/usr/lib/libobjc.A.dylib";

        [DllImport(ObjCLibrary, EntryPoint = "objc_getClass")] private static extern IntPtr ObjcGetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(ObjCLibrary, EntryPoint = "sel_registerName")] private static extern IntPtr SelRegisterName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
        [DllImport(ObjCLibrary, EntryPoint = "objc_autoreleasePoolPush")] private static extern IntPtr AutoreleasePoolPush();
        [DllImport(ObjCLibrary, EntryPoint = "objc_autoreleasePoolPop")] private static extern void AutoreleasePoolPop(IntPtr pool);
        [DllImport(ObjCLibrary, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgSend(IntPtr receiver, IntPtr selector);
        [DllImport(ObjCLibrary, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgSendPtr(IntPtr receiver, IntPtr selector, IntPtr arg);
        [DllImport(ObjCLibrary, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgSendCStr(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string arg);
        [DllImport(ObjCLibrary, EntryPoint = "objc_msgSend")] [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool MsgSendBool(IntPtr receiver, IntPtr selector, IntPtr arg1, ref IntPtr arg2);

        private static readonly IntPtr NSStringClass = ObjcGetClass("NSString");
        private static readonly IntPtr NSURLClass = ObjcGetClass("NSURL");
        private static readonly IntPtr FileManager = MsgSend(ObjcGetClass("NSFileManager"), SelRegisterName("defaultManager"));
        private static readonly IntPtr SelStringWithUTF8 = SelRegisterName("stringWithUTF8String:");
        private static readonly IntPtr SelFileURLWithPath = SelRegisterName("fileURLWithPath:");
        private static readonly IntPtr SelEvict = SelRegisterName("evictUbiquitousItemAtURL:error:");
        private static readonly IntPtr SelLocalizedDescription = SelRegisterName("localizedDescription");
        private static readonly IntPtr SelUTF8String = SelRegisterName("UTF8String");

        public static bool TryEvict(string path, out string error)
        {
            error = string.Empty;
            var pool = AutoreleasePoolPush();
            try
            {
                var nsPath = MsgSendCStr(NSStringClass, SelStringWithUTF8, path);
                if (nsPath == IntPtr.Zero) { error = "无法创建路径对象"; return false; }
                var url = MsgSendPtr(NSURLClass, SelFileURLWithPath, nsPath);
                if (url == IntPtr.Zero) { error = "无法创建文件 URL"; return false; }
                IntPtr err = IntPtr.Zero;
                if (MsgSendBool(FileManager, SelEvict, url, ref err)) return true;
                if (err != IntPtr.Zero)
                {
                    var desc = MsgSend(err, SelLocalizedDescription);
                    if (desc != IntPtr.Zero)
                    {
                        var utf8 = MsgSend(desc, SelUTF8String);
                        if (utf8 != IntPtr.Zero) error = Marshal.PtrToStringUTF8(utf8) ?? string.Empty;
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                AutoreleasePoolPop(pool);
            }
        }
    }

    // ── 扫描状态 ──────────────────────────────────────────────

    private sealed class ScanResult
    {
        public DateTimeOffset ScannedAt;
        public double DurationSeconds;
        public long TotalBytes;
        public long FileCount;
        public int Skipped;
        public long CloudBytes;
        public long CloudFiles;
        public long CloudPlaceholderBytes;
        public long CloudPlaceholderFiles;
        public List<(string Path, long Size)> TopFiles = [];
        public List<(string Path, long Size)> TopDirs = [];
        public Dictionary<string, long> Categories = [];
        public Dictionary<string, long> TargetSizes = [];
    }

    private sealed class ScanState
    {
        private const int MaxFiles = 30;
        private const int MaxDirs = 20;
        private static readonly string[] SkipTop = ["/System", "/Volumes", "/dev", "/net", "/home", "/cores"];

        private readonly CancellationToken _ct;
        private readonly Action<string> _progress;
        private readonly ScanResult _result = new();
        private readonly List<(string Path, long Size)> _files = [];
        private readonly List<(string Path, long Size)> _dirs = [];
        private long _minFileSize;
        private long _minDirSize;
        private long _filesSeen;
        private long _lastReportTick;

        public ScanState(CancellationToken ct, Action<string> progress)
        {
            _ct = ct;
            _progress = progress;
        }

        public ScanResult Run()
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false
            };
            long total = Walk(new DirectoryInfo("/"), 0, options);
            _result.TotalBytes = total;
            _result.FileCount = _filesSeen;
            _result.TopFiles.AddRange(_files.OrderByDescending(item => item.Size).Take(MaxFiles));
            _result.TopDirs.AddRange(_dirs.OrderByDescending(item => item.Size).Take(MaxDirs));
            return _result;
        }

        private long Walk(DirectoryInfo dir, int depth, EnumerationOptions options)
        {
            _ct.ThrowIfCancellationRequested();
            long total = 0;
            try
            {
                foreach (var entry in dir.EnumerateFileSystemInfos("*", options))
                {
                    _ct.ThrowIfCancellationRequested();
                    if (depth == 0 && SkipTop.Contains(entry.FullName)) continue;
                    if (entry is DirectoryInfo sub)
                    {
                        if (sub.Name == ".Trash" && depth <= 2) continue;
                        if (sub.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                            || sub.Name.EndsWith(".photoslibrary", StringComparison.OrdinalIgnoreCase)
                            || sub.Name.EndsWith(".photolibrary", StringComparison.OrdinalIgnoreCase))
                        {
                            var bundleSize = QuickSize(sub.FullName);
                            total += bundleSize;
                            AddCategory("应用程序", bundleSize);
                            TrackDir(sub.FullName, bundleSize);
                            continue;
                        }
                        var size = Walk(sub, depth + 1, options);
                        total += size;
                        if (size > 0) TrackDir(sub.FullName, size);
                    }
                    else if (entry is FileInfo file)
                    {
                        long length = 0;
                        try { length = file.Length; }
                        catch { }
                        total += length;
                        _filesSeen++;
                        if (file.Name.EndsWith(".icloud", StringComparison.OrdinalIgnoreCase))
                        {
                            _result.CloudPlaceholderBytes += length;
                            _result.CloudPlaceholderFiles++;
                        }
                        else if (IsCloudPath(file.FullName))
                        {
                            _result.CloudBytes += length;
                            _result.CloudFiles++;
                        }
                        AddCategory(CategoryOf(file.Extension), length);
                        TrackFile(file.FullName, length);
                        ReportProgress();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                _result.Skipped++;
            }
            return total;
        }

        private static long QuickSize(string path)
        {
            long total = 0;
            try
            {
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                foreach (var file in Directory.EnumerateFiles(path, "*", options))
                {
                    try { total += new FileInfo(file).Length; }
                    catch { }
                }
            }
            catch { }
            return total;
        }

        private void AddCategory(string category, long bytes)
        {
            _result.Categories[category] = _result.Categories.GetValueOrDefault(category) + bytes;
        }

        private void TrackFile(string path, long size)
        {
            if (size < 10L * 1024 * 1024) return;
            if (_files.Count < MaxFiles)
            {
                _files.Add((path, size));
                if (_files.Count == MaxFiles)
                    _minFileSize = _files.Min(item => item.Size);
                return;
            }
            if (size <= _minFileSize) return;
            _files.Add((path, size));
            _files.Sort((a, b) => b.Size.CompareTo(a.Size));
            _files.RemoveAt(_files.Count - 1);
            _minFileSize = _files[^1].Size;
        }

        private void TrackDir(string path, long size)
        {
            if (size < 5L * 1024 * 1024) return;
            if (_dirs.Count < MaxDirs)
            {
                _dirs.Add((path, size));
                if (_dirs.Count == MaxDirs)
                    _minDirSize = _dirs.Min(item => item.Size);
                return;
            }
            if (size <= _minDirSize) return;
            _dirs.Add((path, size));
            _dirs.Sort((a, b) => b.Size.CompareTo(a.Size));
            _dirs.RemoveAt(_dirs.Count - 1);
            _minDirSize = _dirs[^1].Size;
        }

        private void ReportProgress()
        {
            var now = Environment.TickCount64;
            if (now - _lastReportTick < 300) return;
            _lastReportTick = now;
            _progress($"正在扫描整机：已发现 {_filesSeen:N0} 个文件 · 跳过 {_result.Skipped} 处无权限目录…");
        }

        private static string CategoryOf(string extension) => extension.ToLowerInvariant() switch
        {
            ".mp4" or ".mov" or ".mkv" or ".avi" or ".m4v" or ".wmv" or ".flv" or ".webm" or ".ts" or ".mts" => "视频",
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".heic" or ".heif" or ".webp" or ".tiff" or ".tif" or ".bmp" or ".psd" or ".raw" or ".cr2" or ".cr3" or ".nef" or ".dng" or ".arw" or ".svg" or ".ico" => "图片",
            ".mp3" or ".m4a" or ".flac" or ".wav" or ".aac" or ".ogg" or ".aiff" or ".ape" => "音频",
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" or ".md" or ".rtf" or ".pages" or ".numbers" or ".key" or ".epub" or ".csv" => "文档",
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz" or ".dmg" or ".iso" or ".pkg" or ".tgz" => "压缩包与镜像",
            ".swift" or ".cs" or ".js" or ".ts" or ".py" or ".java" or ".go" or ".rs" or ".c" or ".cpp" or ".h" or ".json" or ".xml" or ".yaml" or ".yml" or ".html" or ".css" => "代码与配置",
            _ => "其他"
        };
    }
}
