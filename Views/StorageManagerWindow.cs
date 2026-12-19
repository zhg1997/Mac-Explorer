using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System;

namespace MacExplorer.Views;

/// <summary>
/// 整机存储空间管理窗口：磁盘概览 / 可清理目标 / 文件类型分布 / 大文件 Top / 目录占用 Top / 回收站。
/// 借鉴 ZSpace（看清空间再动手）与 GrandPerspective / Mole 的磁盘分析思路；所有清理操作先移入废纸篓。
/// </summary>
public sealed class StorageManagerWindow : Window
{
    private sealed record CleanTarget(string Name, string RelPath, bool Caution, string Explanation);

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

    private readonly string _home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly TextBlock _statusText = new() { FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap, Text = "准备就绪" };
    private readonly StackPanel _volumesPanel = new() { Spacing = 10 };
    private readonly StackPanel _targetsPanel = new() { Spacing = 10 };
    private readonly TextBlock _categoriesText = new() { FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap, Text = "扫描完成后显示" };
    private readonly StackPanel _largeFilesPanel = new() { Spacing = 8 };
    private readonly StackPanel _largeDirsPanel = new() { Spacing = 8 };
    private readonly StackPanel _trashPanel = new() { Spacing = 8 };
    private Button _scanButton = null!;
    private CancellationTokenSource? _scanCts;
    private bool _scanning;

    /// <summary>请求主窗口打开应用内废纸篓页面。</summary>
    public event Action? OpenTrashRequested;

    public StorageManagerWindow()
    {
        Title = "存储空间管理";
        Width = 1040;
        Height = 780;
        MinWidth = 780;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var title = new TextBlock { Text = "存储空间", FontSize = 24, FontWeight = FontWeight.SemiBold };
        var subtitle = new TextBlock
        {
            Text = "整机磁盘占用 · 可清理缓存 · 大文件与目录 Top · 回收站（扫描只读，清理只移入废纸篓）",
            FontSize = 12,
            Opacity = 0.65,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(title);
        titleStack.Children.Add(subtitle);

        _scanButton = new Button { Content = "重新扫描", VerticalAlignment = VerticalAlignment.Center };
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
        scrollStack.Children.Add(BuildSection("磁盘概览", "所有已挂载卷的容量与可用空间", _volumesPanel));
        scrollStack.Children.Add(BuildSection("可清理目标", "带风险标记的常见缓存与残留；清理即移入废纸篓", _targetsPanel));

        var categoryBody = new StackPanel { Spacing = 8 };
        categoryBody.Children.Add(_categoriesText);
        scrollStack.Children.Add(BuildSection("文件类型分布", "整机扫描后按扩展名统计的占用", categoryBody));

        scrollStack.Children.Add(BuildSection("大文件 Top 30", "占用空间最大的文件（≥10 MB），可直接移入废纸篓", _largeFilesPanel));
        scrollStack.Children.Add(BuildSection("目录占用 Top 20", "整机递归统计的最大目录", _largeDirsPanel));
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

        Opened += async (_, _) =>
        {
            RefreshVolumes();
            await RefreshTrashAsync();
            BeginCleanTargetScan();
            await StartScanAsync();
        };
        Closed += (_, _) =>
        {
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
        };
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
                // APFS 数据卷与系统卷共享同一容器，避免重复统计。
                if (name.StartsWith("/System/Volumes", StringComparison.Ordinal)) continue;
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
                Text = $"整机合计：已用 {FormatBytes(sumTotal - sumFree)} / 总容量 {FormatBytes(sumTotal)} · 可用 {FormatBytes(sumFree)}",
                FontSize = 13,
                FontWeight = FontWeight.SemiBold
            });
        }
        else
        {
            _volumesPanel.Children.Add(new TextBlock { Text = "未能读取磁盘信息", Opacity = 0.6 });
        }
    }

    // ── 可清理目标 ────────────────────────────────────────────

    private void BeginCleanTargetScan()
    {
        _targetsPanel.Children.Clear();
        var rows = new List<(CleanTarget Target, TextBlock SizeText, Button TrashButton, string Full)>();
        foreach (var target in CleanTargets)
        {
            var full = Path.Combine(_home, target.RelPath);
            var exists = Directory.Exists(full) || File.Exists(full);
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
                Text = exists ? $"{ShortPath(full)} · {target.Explanation}" : $"{ShortPath(full)}（本机不存在）",
                FontSize = 11,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap
            };
            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(titleRow);
            left.Children.Add(explain);

            var sizeText = new TextBlock
            {
                Text = exists ? "计算中…" : "—",
                FontSize = 12,
                Opacity = 0.8,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0)
            };
            var revealButton = new Button { Content = "访达", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, IsEnabled = exists };
            var trashButton = new Button { Content = "移到废纸篓", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, IsEnabled = false, Margin = new Thickness(6, 0, 0, 0) };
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
            rows.Add((target, sizeText, trashButton, full));
        }

        _ = Task.Run(async () =>
        {
            foreach (var row in rows)
            {
                if (!Directory.Exists(row.Full) && !File.Exists(row.Full)) continue;
                var size = GetSize(row.Full);
                Dispatcher.UIThread.Post(() =>
                {
                    row.SizeText.Text = size < 0 ? "无权限" : FormatBytes(size);
                    row.TrashButton.IsEnabled = size > 0;
                });
                await Task.Yield();
            }
        });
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

    // ── 整机扫描 ──────────────────────────────────────────────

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
        _statusText.Text = "正在扫描整机磁盘…";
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
            result = await Task.Run(() => state.Run(), cts.Token);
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
            _scanButton.Content = "重新扫描";
        }

        if (result == null)
        {
            _statusText.Text = error ?? "扫描未完成";
            _largeFilesPanel.Children.Clear();
            _largeDirsPanel.Children.Clear();
            _largeFilesPanel.Children.Add(new TextBlock { Text = error ?? "扫描未完成", Opacity = 0.6, FontSize = 12 });
            _largeDirsPanel.Children.Add(new TextBlock { Text = "点击「重新扫描」重试", Opacity = 0.6, FontSize = 12 });
            return;
        }

        _statusText.Text = $"扫描完成 · 用时 {sw.Elapsed.TotalSeconds:F1}s · {result.FileCount:N0} 个文件 · 共 {FormatBytes(result.TotalBytes)} · 权限受限跳过 {result.Skipped} 处";
        _categoriesText.Text = result.CategorySummary();
        FillLargeFiles(result.TopFiles);
        FillLargeDirs(result.TopDirs);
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
            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = $"{name}  ·  {FormatBytes(item.Size)}",
                FontSize = 13,
                FontWeight = FontWeight.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            left.Children.Add(new TextBlock { Text = directory, FontSize = 11, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
            var revealButton = new Button { Content = "访达", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            revealButton.Click += (_, _) => Reveal(path);
            var trashButton = new Button { Content = "移到废纸篓", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            trashButton.Click += async (_, _) => await TrashRowAsync(path, left, trashButton);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(revealButton);
            buttons.Children.Add(trashButton);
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
            var left = new TextBlock
            {
                Text = ShortPath(path),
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
        public long TotalBytes;
        public long FileCount;
        public int Skipped;
        public List<(string Path, long Size)> TopFiles = [];
        public List<(string Path, long Size)> TopDirs = [];
        public Dictionary<string, long> Categories = [];

        public string CategorySummary()
        {
            if (Categories.Count == 0) return "没有可统计的文件";
            return string.Join("  ·  ", Categories
                .OrderByDescending(pair => pair.Value)
                .Where(pair => pair.Value > 0)
                .Select(pair => $"{pair.Key} {FormatBytes(pair.Value)}"));
        }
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
