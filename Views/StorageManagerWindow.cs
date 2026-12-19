using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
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
using Avalonia.Threading;
using MacExplorer.Copilot;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

/// <summary>
/// 整机存储空间管理窗口：磁盘概览 / 空间可视化（分类条 + 目录树图）/ 可清理目标 / 大文件与目录 Top /
/// AI 清理建议 / 微信与 WPS 备份到 U 盘 / 回收站。
/// 扫描由用户主动触发，结果落盘缓存，下次打开直接回显上次结果；清理只移入废纸篓；云端文件标记且不纳入清理建议。
/// </summary>
public sealed class StorageManagerWindow : Window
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
    private readonly StackPanel _largeDirsPanel = new() { Spacing = 8 };
    private readonly StackPanel _trashPanel = new() { Spacing = 8 };
    private readonly TextBlock _aiText = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Opacity = 0.9, Text = "扫描后点击「生成 AI 清理建议」：已配置模型时由 Copilot 模型分析，未配置时使用内置规则建议。" };
    private Button _aiButton = null!;
    private Button _scanButton = null!;
    private readonly StackPanel _backupSourcesPanel = new() { Spacing = 4 };
    private readonly ComboBox _backupVolumeBox = new() { MinWidth = 320, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _backupDestText = new() { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _backupStatusText = new() { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
    private Button _backupButton = null!;
    private readonly List<(CheckBox Box, string Key, string Display, string SourcePath)> _backupChecks = [];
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

        var title = new TextBlock { Text = "存储空间", FontSize = 24, FontWeight = FontWeight.SemiBold };
        var subtitle = new TextBlock
        {
            Text = "整机磁盘占用 · 空间可视化 · 可清理缓存 · 大文件与目录 Top · AI 建议 · 备份微信/WPS 到 U 盘 · 回收站",
            FontSize = 12,
            Opacity = 0.65,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(title);
        titleStack.Children.Add(subtitle);

        _scanButton = new Button { Content = "开始扫描", VerticalAlignment = VerticalAlignment.Center };
        _scanButton.Click += async (_, _) => await ToggleScanAsync();
        var closeButton = new Button { Content = "关闭", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        closeButton.Click += (_, _) => Close();
        var headerButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        headerButtons.Children.Add(_scanButton);
        headerButtons.Children.Add(closeButton);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(titleStack);
        Grid.SetColumn(headerButtons, 1);
        header.Children.Add(headerButtons);

        var scrollStack = new StackPanel { Spacing = 20 };
        scrollStack.Children.Add(BuildSection("磁盘概览", "所有已挂载卷的容量与可用空间（实时读取）", _volumesPanel));
        scrollStack.Children.Add(BuildSection("存储空间可视化", "文件类型占比 + 目录占用树图（面积 = 占用大小，点击色块在访达中显示）", _visualPanel));
        scrollStack.Children.Add(BuildSection("可清理目标", "带风险标记的常见缓存与残留；清理即移入废纸篓（大小随扫描结果缓存）", _targetsPanel));
        scrollStack.Children.Add(BuildSection("大文件 Top 30", "占用空间最大的文件（≥10 MB）；☁ 标记为 iCloud/云端文件，无需清理", _largeFilesPanel));
        scrollStack.Children.Add(BuildSection("目录占用 Top 20", "整机递归统计的最大目录", _largeDirsPanel));
        scrollStack.Children.Add(BuildSection("AI 清理建议", "结合扫描结果给出安全、可执行的清理顺序建议（只给建议，不会自动删除）", BuildAiBody()));
        scrollStack.Children.Add(BuildSection("备份微信 / WPS 到 U 盘", "把微信聊天文件与 WPS 备份/云缓存复制到外置卷（只读源文件，不删不改）", BuildBackupBody()));
        scrollStack.Children.Add(BuildSection("回收站", "查看与清空废纸篓，或打开应用内废纸篓页面", _trashPanel));

        var scroll = new ScrollViewer
        {
            Content = scrollStack,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(0, 4, 10, 16)
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Margin = new Thickness(22, 18, 22, 0),
            RowSpacing = 12
        };
        root.Children.Add(header);
        Grid.SetRow(_statusText, 1);
        root.Children.Add(_statusText);
        Grid.SetRow(scroll, 2);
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

    private StackPanel BuildAiBody()
    {
        var panel = new StackPanel { Spacing = 10 };
        _aiButton = new Button { Content = "生成 AI 清理建议", HorizontalAlignment = HorizontalAlignment.Left };
        _aiButton.Click += async (_, _) => await GenerateAiSuggestionsAsync();
        panel.Children.Add(_aiButton);
        panel.Children.Add(_aiText);
        return panel;
    }

    private StackPanel BuildBackupBody()
    {
        var panel = new StackPanel { Spacing = 10 };
        var volumeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        volumeRow.Children.Add(new TextBlock { Text = "目标 U 盘 / 外置卷：", VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 });
        volumeRow.Children.Add(_backupVolumeBox);
        var refreshButton = new Button { Content = "刷新", FontSize = 12 };
        refreshButton.Click += (_, _) =>
        {
            RefreshBackupVolumes();
            RefreshBackupSources();
        };
        volumeRow.Children.Add(refreshButton);
        panel.Children.Add(volumeRow);
        _backupVolumeBox.SelectionChanged += (_, _) => UpdateBackupDestText();
        panel.Children.Add(_backupDestText);
        panel.Children.Add(new TextBlock { Text = "选择要备份的内容（保存到 <目标卷>/MacExplorerBackup/<时间戳>/）：", FontSize = 12, Opacity = 0.65 });
        panel.Children.Add(_backupSourcesPanel);
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _backupButton = new Button { Content = "开始备份所选", FontSize = 12 };
        _backupButton.Click += async (_, _) => await ToggleBackupAsync();
        actionRow.Children.Add(_backupButton);
        panel.Children.Add(actionRow);
        panel.Children.Add(_backupStatusText);
        return panel;
    }

    private static Control BuildSection(string title, string hint, Control body)
    {
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold });
        if (!string.IsNullOrEmpty(hint))
            stack.Children.Add(new TextBlock { Text = hint, FontSize = 12, Opacity = 0.6, Margin = new Thickness(0, -4, 0, 2), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(body);
        return new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#26808080")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16, 14),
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
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                var name = drive.Name;
                // 系统数据卷与 / 共享同一 APFS 容器；/dev 是 devfs；Recovery 是只读恢复卷——都不计入整机合计。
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
                line.Children.Add(new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeight.Medium, VerticalAlignment = VerticalAlignment.Center });
                var info = new TextBlock
                {
                    Text = $"已用 {FormatBytes(used)} / {FormatBytes(total)} · 可用 {FormatBytes(free)} · {percent:F1}%",
                    FontSize = 12,
                    Opacity = 0.7,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(info, 1);
                line.Children.Add(info);
                var bar = new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = Math.Clamp(percent, 0, 100),
                    Height = 6,
                    Margin = new Thickness(0, 6, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                var item = new StackPanel { Spacing = 2 };
                item.Children.Add(line);
                item.Children.Add(bar);
                _volumesPanel.Children.Add(item);
            }
        }
        catch { }

        if (count > 0)
        {
            _volumesPanel.Children.Insert(0, new TextBlock
            {
                Text = $"整机合计：已用 {FormatBytes(sumTotal - sumFree)} / 总容量 {FormatBytes(sumTotal)} · 可用 {FormatBytes(sumFree)}（不含 Recovery / devfs 等系统只读卷）",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            _volumesPanel.Children.Add(new TextBlock { Text = "未能读取磁盘信息", Opacity = 0.6 });
        }
    }

    // ── 扫描结果应用与缓存 ────────────────────────────────────

    private void ApplyEmptyState()
    {
        _result = null;
        _scanButton.Content = "开始扫描";
        _statusText.Text = "尚未扫描 · 点击右上角「开始扫描」查看整机空间分布（完整扫描约 1 分钟，只读不改动任何文件）。本次打开不会自动扫描。";
        _visualPanel.Children.Clear();
        _visualPanel.Children.Add(new TextBlock { Text = "扫描后在此显示文件类型占比条与目录占用树图。", FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap });
        FillTargets(null);
        _largeFilesPanel.Children.Clear();
        _largeFilesPanel.Children.Add(new TextBlock { Text = "扫描后显示 ≥10 MB 的大文件。", FontSize = 12, Opacity = 0.6 });
        _largeDirsPanel.Children.Clear();
        _largeDirsPanel.Children.Add(new TextBlock { Text = "扫描后显示占比最大的目录。", FontSize = 12, Opacity = 0.6 });
    }

    private void ApplyScanResult(ScanResult result, bool fromCache)
    {
        _result = result;
        _scanButton.Content = "重新扫描";
        RenderVisualization(result);
        FillTargets(result);
        FillLargeFiles(result.TopFiles);
        FillLargeDirs(result.TopDirs);
        var prefix = fromCache
            ? $"上次扫描：{result.ScannedAt.LocalDateTime:yyyy-MM-dd HH:mm}（本次打开未扫描）"
            : "扫描完成";
        var cloud = result.CloudFiles > 0
            ? $" · ☁ 云端文件 {result.CloudFiles:N0} 个（{FormatBytes(result.CloudBytes)}，无需清理）"
            : " · ☁ 未发现云端文件";
        _statusText.Text = $"{prefix} · 用时 {result.DurationSeconds:F1}s · {result.FileCount:N0} 个文件 · 共 {FormatBytes(result.TotalBytes)} · 权限受限跳过 {result.Skipped} 处{cloud}";
        if (!fromCache) SaveCache(result);
    }

    private void SaveCache(ScanResult result)
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            var sb = new StringBuilder();
            sb.AppendLine("MEStorageScan\tv1");
            sb.AppendLine(string.Join("\t", new[]
            {
                "META", result.ScannedAt.UtcDateTime.Ticks.ToString(CultureInfo.InvariantCulture),
                result.DurationSeconds.ToString(CultureInfo.InvariantCulture),
                result.TotalBytes.ToString(CultureInfo.InvariantCulture),
                result.FileCount.ToString(CultureInfo.InvariantCulture),
                result.Skipped.ToString(CultureInfo.InvariantCulture),
                result.CloudBytes.ToString(CultureInfo.InvariantCulture),
                result.CloudFiles.ToString(CultureInfo.InvariantCulture)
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
            if (lines.Length < 2 || lines[0].Trim() != "MEStorageScan\tv1") return null;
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
            var bar = new Grid { Height = 20, ColumnSpacing = 2 };
            for (var i = 0; i < categories.Count; i++)
            {
                var (name, size) = categories[i];
                bar.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(Math.Max(1, size), GridUnitType.Star)));
                var segment = new Border
                {
                    Background = new SolidColorBrush(Color.Parse(ColorOfCategory(name))),
                    CornerRadius = new CornerRadius(4)
                };
                ToolTip.SetTip(segment, $"{name} · {FormatBytes(size)} · {size * 100.0 / categoryTotal:F1}%");
                Grid.SetColumn(segment, i);
                bar.Children.Add(segment);
            }
            _visualPanel.Children.Add(bar);
            var legend = new WrapPanel();
            foreach (var (name, size) in categories)
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, 14, 0) };
                item.Children.Add(new Border
                {
                    Width = 8,
                    Height = 8,
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(Color.Parse(ColorOfCategory(name))),
                    VerticalAlignment = VerticalAlignment.Center
                });
                item.Children.Add(new TextBlock { Text = $"{name} {FormatBytes(size)} · {size * 100.0 / categoryTotal:F1}%", FontSize = 11.5, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center });
                legend.Children.Add(item);
            }
            _visualPanel.Children.Add(legend);
        }
        else
        {
            _visualPanel.Children.Add(new TextBlock { Text = "暂无文件类型分布数据", FontSize = 12, Opacity = 0.6 });
        }

        if (result.CloudFiles > 0)
        {
            _visualPanel.Children.Add(new TextBlock
            {
                Text = $"☁ iCloud / 云端文件：{result.CloudFiles:N0} 个，共 {FormatBytes(result.CloudBytes)} —— 位于 iCloud 云盘或云端占位目录，无需清理，已从清理建议中排除",
                FontSize = 12,
                Opacity = 0.8,
                TextWrapping = TextWrapping.Wrap
            });
        }

        var dirs = result.TopDirs.OrderByDescending(item => item.Size).Take(16).ToList();
        if (dirs.Count > 0 && dirs.Sum(item => item.Size) > 0)
        {
            const double width = 900, height = 240;
            var rects = Squarify(dirs.Select(item => (double)item.Size).ToList(), width, height);
            var canvas = new Canvas
            {
                Width = width,
                Height = height,
                Background = new SolidColorBrush(Color.Parse("#10808080")),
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
                    Width = Math.Max(1, rect.Width - 2),
                    Height = Math.Max(1, rect.Height - 2),
                    Background = new SolidColorBrush(Color.Parse(TreemapPalette[i % TreemapPalette.Length])),
                    CornerRadius = new CornerRadius(4),
                    ClipToBounds = true
                };
                ToolTip.SetTip(block, $"{(cloud ? "☁ 云端 · " : "")}{ShortPath(path)}\n{FormatBytes(size)} · 点击在访达中显示");
                var captured = path;
                block.PointerPressed += (_, _) => Reveal(captured);
                if (rect.Width > 68 && rect.Height > 28)
                {
                    var label = Path.GetFileName(path.TrimEnd('/'));
                    if (string.IsNullOrEmpty(label)) label = path;
                    var labelStack = new StackPanel { Margin = new Thickness(6, 3, 4, 2), Spacing = 0 };
                    labelStack.Children.Add(new TextBlock
                    {
                        Text = (cloud ? "☁ " : "") + label,
                        FontSize = 11,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Brushes.White,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    if (rect.Height > 48)
                        labelStack.Children.Add(new TextBlock { Text = FormatBytes(size), FontSize = 10, Foreground = Brushes.White, Opacity = 0.85 });
                    block.Child = labelStack;
                }
                Canvas.SetLeft(block, rect.X + 1);
                Canvas.SetTop(block, rect.Y + 1);
                canvas.Children.Add(block);
            }
            _visualPanel.Children.Add(new TextBlock { Text = "目录占用树图（面积 = 占用大小，悬停看完整路径，点击在访达中显示）", FontSize = 11, Opacity = 0.6 });
            _visualPanel.Children.Add(canvas);
        }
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
        _targetsPanel.Children.Clear();
        foreach (var target in CleanTargets)
        {
            var full = Path.Combine(_home, target.RelPath);
            long? cachedSize = result != null && result.TargetSizes.TryGetValue(target.Name, out var value) ? value : null;
            var exists = cachedSize.HasValue ? cachedSize.Value >= 0 : (Directory.Exists(full) || File.Exists(full));
            var known = cachedSize.HasValue;
            var dot = new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.Parse(target.Caution ? "#F59E0B" : "#22C55E")),
                VerticalAlignment = VerticalAlignment.Center
            };
            var name = new TextBlock { Text = target.Name, FontSize = 13, FontWeight = FontWeight.Medium };
            var risk = new TextBlock
            {
                Text = target.Caution ? "需确认" : "可清理",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.Parse(target.Caution ? "#D97706" : "#16A34A")),
                VerticalAlignment = VerticalAlignment.Center
            };
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            titleRow.Children.Add(dot);
            titleRow.Children.Add(name);
            titleRow.Children.Add(risk);
            var explain = new TextBlock
            {
                Text = $"{ShortPath(full)} · {target.Explanation}",
                FontSize = 11,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap
            };
            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(titleRow);
            left.Children.Add(explain);

            string sizeLabel;
            if (!known) sizeLabel = "未扫描";
            else if (cachedSize!.Value < 0) sizeLabel = "不存在";
            else sizeLabel = FormatBytes(cachedSize.Value);
            var sizeText = new TextBlock { Text = sizeLabel, FontSize = 12, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0) };
            var revealButton = new Button { Content = "访达", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, IsEnabled = exists };
            var trashButton = new Button
            {
                Content = "移到废纸篓",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = cachedSize is > 0,
                Margin = new Thickness(6, 0, 0, 0)
            };
            revealButton.Click += (_, _) => Reveal(full);
            trashButton.Click += async (_, _) => await CleanTargetAsync(target, full, sizeText, trashButton);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(revealButton);
            buttons.Children.Add(trashButton);

            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            row.Children.Add(left);
            Grid.SetColumn(sizeText, 1);
            row.Children.Add(sizeText);
            Grid.SetColumn(buttons, 2);
            row.Children.Add(buttons);
            _targetsPanel.Children.Add(row);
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
            if (Directory.Exists(full))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(full).ToArray())
                {
                    if (MoveToTrash(entry)) moved++;
                    else failed++;
                }
            }
            else if (File.Exists(full))
            {
                if (MoveToTrash(full)) moved++;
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
        _trashPanel.Children.Clear();
        _trashPanel.Children.Add(new TextBlock
        {
            Text = count == 0 ? "回收站是空的" : $"回收站：{count} 项，共占用 {FormatBytes(size)}",
            FontSize = 13,
            FontWeight = FontWeight.Medium
        });
        _trashPanel.Children.Add(new TextBlock
        {
            Text = $"位置：{ShortPath(trash)} · 清空前会再次确认；清理缓存也会先移到这里",
            FontSize = 11,
            Opacity = 0.6
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var openButton = new Button { Content = "打开回收站", FontSize = 12 };
        openButton.Click += (_, _) => OpenTrashRequested?.Invoke();
        var revealButton = new Button { Content = "在访达中显示", FontSize = 12 };
        revealButton.Click += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(trash);
                Reveal(trash);
            }
            catch { }
        };
        var emptyButton = new Button { Content = "清空回收站", FontSize = 12, IsEnabled = count > 0 };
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
        _largeFilesPanel.Children.Clear();
        if (files.Count == 0)
        {
            _largeFilesPanel.Children.Add(new TextBlock { Text = "没有发现 10 MB 以上的文件", Opacity = 0.6, FontSize = 12 });
            return;
        }
        foreach (var item in files)
        {
            var path = item.Path;
            var name = Path.GetFileName(path);
            var directory = ShortPath(Path.GetDirectoryName(path) ?? "");
            var cloud = IsCloudPath(path);
            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = cloud ? $"{name}  ·  {FormatBytes(item.Size)}  ·  ☁ iCloud 云端（无需清理）" : $"{name}  ·  {FormatBytes(item.Size)}",
                FontSize = 13,
                FontWeight = FontWeight.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            left.Children.Add(new TextBlock { Text = directory, FontSize = 11, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
            var revealButton = new Button { Content = "访达", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            revealButton.Click += (_, _) => Reveal(path);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(revealButton);
            if (cloud)
            {
                buttons.Children.Add(new TextBlock { Text = "☁ 云端不占本地清理额度", FontSize = 11, Opacity = 0.65, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
            }
            else
            {
                var trashButton = new Button { Content = "移到废纸篓", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
                trashButton.Click += async (_, _) => await TrashRowAsync(path, left, trashButton);
                buttons.Children.Add(trashButton);
            }
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(left);
            Grid.SetColumn(buttons, 1);
            row.Children.Add(buttons);
            _largeFilesPanel.Children.Add(row);
        }
    }

    private void FillLargeDirs(List<(string Path, long Size)> dirs)
    {
        _largeDirsPanel.Children.Clear();
        if (dirs.Count == 0)
        {
            _largeDirsPanel.Children.Add(new TextBlock { Text = "没有可显示的目录数据", Opacity = 0.6, FontSize = 12 });
            return;
        }
        foreach (var item in dirs)
        {
            var path = item.Path;
            var cloud = IsCloudPath(path);
            var left = new TextBlock
            {
                Text = (cloud ? "☁ " : "") + ShortPath(path),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var sizeText = new TextBlock
            {
                Text = FormatBytes(item.Size),
                FontSize = 12.5,
                FontWeight = FontWeight.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0)
            };
            var revealButton = new Button { Content = "访达", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            revealButton.Click += (_, _) => Reveal(path);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
            row.Children.Add(left);
            Grid.SetColumn(sizeText, 1);
            row.Children.Add(sizeText);
            Grid.SetColumn(revealButton, 2);
            row.Children.Add(revealButton);
            _largeDirsPanel.Children.Add(row);
        }
    }

    private async Task TrashRowAsync(string path, Control row, Button button)
    {
        if (!await ConfirmAsync("移到废纸篓", $"将「{ShortPath(path)}」移入废纸篓？"))
            return;
        if (MoveToTrash(path))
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

    // ── AI 清理建议 ───────────────────────────────────────────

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
                _aiText.Text = "【内置规则建议】未检测到可用的 AI 模型配置（可在 设置 → Copilot 填写 API 地址、模型与 API Key 后重新生成，将改为模型分析）\n\n" + BuildRuleAdvice(_result);
                return;
            }
            try
            {
                var advice = await RequestAiAdviceAsync(uri, model, key!, BuildAiPrompt(_result));
                _aiText.Text = $"【AI 建议 · {model}】基于本机扫描摘要生成，仅供参考；删除前请自行确认，清理都会先进入废纸篓。\n\n{advice}";
            }
            catch (Exception ex)
            {
                _aiText.Text = $"AI 建议生成失败：{ex.Message}\n\n已回退为内置规则建议：\n\n{BuildRuleAdvice(_result)}";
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
        sb.AppendLine($"云端文件（iCloud 云盘 / Mobile Documents / CloudStorage）：{result.CloudFiles:N0} 个，{FormatBytes(result.CloudBytes)}。这些是云端/占位文件，无需清理，不要建议删除它们。");
        sb.AppendLine($"文件类型分布：{string.Join("、", result.Categories.OrderByDescending(p => p.Value).Where(p => p.Value > 0).Select(p => $"{p.Key} {FormatBytes(p.Value)}"))}。");
        sb.AppendLine("可清理目标（名称 | 大小 | 风险 | 说明）：");
        foreach (var target in CleanTargets)
        {
            result.TargetSizes.TryGetValue(target.Name, out var size);
            sb.AppendLine($"- {target.Name} | {(size > 0 ? FormatBytes(size) : "不存在")} | {(target.Caution ? "需确认" : "可清理")} | {target.Explanation}");
        }
        sb.AppendLine("大文件 Top（已排除云端路径）：");
        foreach (var item in result.TopFiles.Where(item => !IsCloudPath(item.Path)).Take(12))
            sb.AppendLine($"- {ShortPath(item.Path)} | {FormatBytes(item.Size)}");
        sb.AppendLine("目录占用 Top 8：");
        foreach (var item in result.TopDirs.Take(8))
            sb.AppendLine($"- {ShortPath(item.Path)} | {FormatBytes(item.Size)}");
        return sb.ToString();
    }

    private string BuildRuleAdvice(ScanResult result)
    {
        var sb = new StringBuilder();
        long safeSum = 0, cautionSum = 0;
        var rows = new List<(CleanTarget Target, long Size)>();
        foreach (var target in CleanTargets)
        {
            result.TargetSizes.TryGetValue(target.Name, out var size);
            if (size <= 0) continue;
            rows.Add((target, size));
            if (target.Caution) cautionSum += size; else safeSum += size;
        }
        sb.AppendLine($"预计可释放：🟢 可清理约 {FormatBytes(safeSum)}；🟡 需确认约 {FormatBytes(cautionSum)}（合计 {FormatBytes(safeSum + cautionSum)}）。");
        if (rows.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("1. 先处理可清理缓存：");
            foreach (var (target, size) in rows.Where(r => !r.Target.Caution).OrderByDescending(r => r.Size))
                sb.AppendLine($"   🟢 {target.Name}：{FormatBytes(size)} —— {target.Explanation}");
            if (rows.Any(r => r.Target.Caution))
            {
                sb.AppendLine("2. 再逐项确认这些内容（可能含历史版本/归档，删前确认）：");
                foreach (var (target, size) in rows.Where(r => r.Target.Caution).OrderByDescending(r => r.Size))
                    sb.AppendLine($"   🟡 {target.Name}：{FormatBytes(size)} —— {target.Explanation}");
            }
        }
        var bigFiles = result.TopFiles.Where(item => !IsCloudPath(item.Path) && item.Size >= 512L * 1024 * 1024).Take(4).ToList();
        if (bigFiles.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("3. 值得检查的大文件（≥512 MB）：");
            foreach (var (path, size) in bigFiles)
                sb.AppendLine($"   • {FormatBytes(size)}  {ShortPath(path)}");
        }
        sb.AppendLine();
        sb.AppendLine(result.CloudFiles > 0
            ? $"☁ 云端文件 {result.CloudFiles:N0} 个（{FormatBytes(result.CloudBytes)}）：属于 iCloud / 云端占位，无需清理，已从以上建议排除。"
            : "☁ 未发现云端文件。");
        sb.AppendLine("💾 微信聊天文件、WPS 备份可先用「备份微信 / WPS 到 U 盘」复制到外置卷，再决定是否清理本机副本；清理一律先进入废纸篓，可放回。");
        return sb.ToString();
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
        const string system = "你是谨慎的 macOS 磁盘空间清理顾问。只根据用户提供的本机扫描摘要给中文建议，绝不声称已执行任何操作。"
            + "要求：1) 按安全顺序排序：先🟢可清理缓存，再🟡需确认项；2) 每项写明预估可释放空间与一句理由；"
            + "3) 不要建议删除系统文件、应用程序本体、个人文档原件、照片原件或 iCloud/云端占位文件（云端文件明确说明无需清理）；"
            + "4) 提醒微信/WPS 等重要资料可先备份再清理；5) 控制在 6 条以内，最后给出一句预计可释放范围；"
            + "6) 用简洁纯文本分点回答，不要使用 Markdown 表格。";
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

    // ── 备份微信 / WPS 到 U 盘（参考 ZSpace 备份方案） ─────────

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
                ? $"备份位置：{volume.Root}/MacExplorerBackup/<时间戳>/…（各来源分目录存放，不覆盖旧备份）"
                : $"注意：{volume.Root} 当前不可写入，请检查 U 盘是否已解锁/可用。";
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
        _backupChecks.Clear();

        void Add(string key, string display, string path)
        {
            var check = new CheckBox
            {
                Content = display,
                IsChecked = true,
                FontSize = 12.5,
                Tag = path
            };
            ToolTip.SetTip(check, ShortPath(path));
            _backupChecks.Add((check, key, display, path));
            _backupSourcesPanel.Children.Add(check);
        }

        try
        {
            var weChatRoot = Path.Combine(_home, "Library/Containers/com.tencent.xinWeChat/Data/Documents/xwechat_files");
            if (Directory.Exists(weChatRoot))
            {
                foreach (var account in Directory.EnumerateDirectories(weChatRoot))
                {
                    var wxid = Path.GetFileName(account);
                    var msg = Path.Combine(account, "msg");
                    var file = Path.Combine(msg, "file");
                    var attach = Path.Combine(msg, "attach");
                    var video = Path.Combine(msg, "video");
                    if (Directory.Exists(file)) Add($"WeChat-{wxid}-files", $"微信聊天文件 · {wxid}", file);
                    if (Directory.Exists(attach)) Add($"WeChat-{wxid}-attach", $"微信图片附件 · {wxid}", attach);
                    if (Directory.Exists(video)) Add($"WeChat-{wxid}-video", $"微信视频 · {wxid}", video);
                }
            }
        }
        catch { }

        try
        {
            var wpsRoot = Path.Combine(_home, "Library/Containers/com.kingsoft.wpsoffice.mac/Data");
            var wpsBackup = Path.Combine(wpsRoot, ".kingsoft/office6/data/backup");
            var wpsCache = Path.Combine(wpsRoot, "Library/Application Support/Kingsoft/WPS Cloud Files/userdata/qing/filecache");
            if (Directory.Exists(wpsBackup)) Add("WPS-Backup", "WPS 自动备份（历史版本副本）", wpsBackup);
            if (Directory.Exists(wpsCache)) Add("WPS-CloudCache", "WPS 云文档缓存（本地副本）", wpsCache);
        }
        catch { }

        if (_backupChecks.Count == 0)
            _backupSourcesPanel.Children.Add(new TextBlock { Text = "未发现微信 / WPS 的数据目录（可能未安装、未登录，或路径已变化）。", FontSize = 12, Opacity = 0.6, TextWrapping = TextWrapping.Wrap });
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
        var selected = _backupChecks.Where(item => item.Box.IsChecked == true).ToList();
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

        _backingUp = true;
        _backupButton.Content = "取消备份";
        _backupStatusText.Text = "正在统计要备份的文件…";
        var cts = new CancellationTokenSource();
        _backupCts = cts;
        var session = Path.Combine(volume.Root, "MacExplorerBackup", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        try
        {
            var files = new List<(string Source, string Key, string Relative)>();
            await Task.Run(() =>
            {
                var options = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };
                foreach (var (_, key, _, sourcePath) in selected)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(sourcePath, "*", options))
                        {
                            cts.Token.ThrowIfCancellationRequested();
                            files.Add((file, key, Path.GetRelativePath(sourcePath, file)));
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }, cts.Token);

            Directory.CreateDirectory(session);
            long doneBytes = 0, totalBytes = 0;
            try { foreach (var f in files) totalBytes += new FileInfo(f.Source).Length; } catch { }
            int done = 0, failed = 0;
            var lastReport = Environment.TickCount64;
            foreach (var file in files)
            {
                cts.Token.ThrowIfCancellationRequested();
                var destination = Path.Combine(session, file.Key, file.Relative);
                try
                {
                    var parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.Copy(file.Source, destination, overwrite: false);
                    long length = 0;
                    try { length = new FileInfo(file.Source).Length; } catch { }
                    doneBytes += length;
                    done++;
                }
                catch (OperationCanceledException) { throw; }
                catch { failed++; }

                var now = Environment.TickCount64;
                if (now - lastReport >= 400)
                {
                    lastReport = now;
                    var doneSnapshot = done;
                    var failedSnapshot = failed;
                    var bytesSnapshot = doneBytes;
                    var totalSnapshot = files.Count;
                    var totalBytesSnapshot = totalBytes;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_backingUp)
                            _backupStatusText.Text = $"正在备份：{doneSnapshot + failedSnapshot}/{totalSnapshot} 个文件 · 已复制 {FormatBytes(bytesSnapshot)} / {FormatBytes(totalBytesSnapshot)}";
                    });
                }
            }
            _backupStatusText.Text = failed > 0
                ? $"备份完成：成功 {done} 个文件（{FormatBytes(doneBytes)}），{failed} 个失败（可能正被占用）；位置：{session}"
                : $"备份完成：{done} 个文件 · {FormatBytes(doneBytes)} → {session}";
        }
        catch (OperationCanceledException)
        {
            _backupStatusText.Text = $"已取消备份（已复制的文件保留在 {session}）。";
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
            ShowInTaskbar = false
        };
        var okButton = new Button { Content = "确认", MinWidth = 76 };
        var cancelButton = new Button { Content = "取消", MinWidth = 76, Margin = new Thickness(8, 0, 0, 0) };
        okButton.Click += (_, _) =>
        {
            confirmed = true;
            dialog.Close();
        };
        cancelButton.Click += (_, _) => dialog.Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(okButton);
        var stack = new StackPanel { Spacing = 14, Margin = new Thickness(20) };
        stack.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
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
                        if (IsCloudPath(file.FullName))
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
