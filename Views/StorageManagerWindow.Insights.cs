using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace MacExplorer.Views;

/// <summary>
/// 存储空间管理窗口的洞察扩展：扫描历史（storage-history.tsv）记录与「较上次扫描变化」对比卡片，
/// 以及「预计真实可释放（估算）」卡片。主文件改为 partial 后与本文件合并为同一个类。
/// </summary>
public sealed partial class StorageManagerWindow
{
    private const int InsightHistoryLimit = 12;
    private const int InsightHistoryDirLimit = 20;
    private const int InsightHistoryFileLimit = 30;

    private bool _insightSnapshotProbed;
    private int _insightSnapshotCount;

    /// <summary>扫描历史文件：每行一个 JSON 对象（Time / TotalBytes / CloudBytes / Dirs / Files）。</summary>
    private string ScanHistoryFile => Path.Combine(CacheDirectory, "storage-history.tsv");

    // ── 扫描历史记录 ──────────────────────────────────────────

    /// <summary>把本次扫描快照写入历史（追加到末尾，只保留最近 12 条）。任何异常均吞掉，不影响扫描流程。</summary>
    private void RecordScanSnapshot(ScanResult result)
    {
        if (result == null) return;
        try
        {
            var entries = new List<string>();
            try
            {
                if (File.Exists(ScanHistoryFile))
                {
                    foreach (var raw in File.ReadAllLines(ScanHistoryFile, Encoding.UTF8))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0) continue;
                        if (TryParseSnapshotLine(line, out _, out _, out _, out _, out _))
                            entries.Add(line);
                    }
                }
            }
            catch { }

            // 按大小取前 20 个目录 / 前 30 个文件
            var dirs = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var item in result.TopDirs.OrderByDescending(pair => pair.Size).Take(InsightHistoryDirLimit))
            {
                if (!string.IsNullOrEmpty(item.Path)) dirs[item.Path] = item.Size;
            }
            var files = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var item in result.TopFiles.OrderByDescending(pair => pair.Size).Take(InsightHistoryFileLimit))
            {
                if (!string.IsNullOrEmpty(item.Path)) files[item.Path] = item.Size;
            }

            var time = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
            entries.Add(SerializeSnapshotLine(time, result.TotalBytes, Math.Max(0, result.CloudBytes), dirs, files));
            if (entries.Count > InsightHistoryLimit)
                entries = entries.GetRange(entries.Count - InsightHistoryLimit, InsightHistoryLimit);

            Directory.CreateDirectory(CacheDirectory);
            File.WriteAllText(ScanHistoryFile, string.Join("\n", entries) + "\n", new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>
    /// 读取历史中倒数第二条（即上一次扫描）的快照；只有一条或没有时返回 null。
    /// 需先调用 <see cref="RecordScanSnapshot"/> 再读取，倒数第二条才是上一次扫描。
    /// </summary>
    private (string Time, long TotalBytes, long CloudBytes, Dictionary<string, long> Dirs, Dictionary<string, long> Files)? ReadPreviousSnapshot()
    {
        try
        {
            if (!File.Exists(ScanHistoryFile)) return null;
            var entries = new List<(string Time, long TotalBytes, long CloudBytes, Dictionary<string, long> Dirs, Dictionary<string, long> Files)>();
            foreach (var raw in File.ReadAllLines(ScanHistoryFile, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;
                if (TryParseSnapshotLine(line, out var time, out var totalBytes, out var cloudBytes, out var dirs, out var files))
                    entries.Add((time, totalBytes, cloudBytes, dirs, files));
            }
            if (entries.Count < 2) return null;
            return entries[^2];
        }
        catch
        {
            return null;
        }
    }

    /// <summary>手动拼接一行 JSON（NativeAOT 友好：字符串用 JsonSerializer.Serialize(string) 转义，数字用 InvariantCulture）。</summary>
    private static string SerializeSnapshotLine(string timeIso, long totalBytes, long cloudBytes, Dictionary<string, long> dirs, Dictionary<string, long> files)
    {
        var sb = new StringBuilder(1024);
        sb.Append("{\"Time\":").Append(JsonSerializer.Serialize(timeIso));
        sb.Append(",\"TotalBytes\":").Append(totalBytes.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"CloudBytes\":").Append(cloudBytes.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"Dirs\":{");
        var first = true;
        foreach (var pair in dirs)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(JsonSerializer.Serialize(pair.Key)).Append(':').Append(pair.Value.ToString(CultureInfo.InvariantCulture));
        }
        sb.Append("},\"Files\":{");
        first = true;
        foreach (var pair in files)
        {
            if (!first) sb.Append(',');
            first = false;
            sb.Append(JsonSerializer.Serialize(pair.Key)).Append(':').Append(pair.Value.ToString(CultureInfo.InvariantCulture));
        }
        sb.Append("}}");
        return sb.ToString();
    }

    /// <summary>解析一行历史快照；坏行 / 缺字段返回 false。Time 与 TotalBytes 为必需，CloudBytes / Dirs / Files 缺失时按空处理。</summary>
    private static bool TryParseSnapshotLine(
        string line,
        out string time,
        out long totalBytes,
        out long cloudBytes,
        out Dictionary<string, long> dirs,
        out Dictionary<string, long> files)
    {
        time = string.Empty;
        totalBytes = 0;
        cloudBytes = 0;
        dirs = new Dictionary<string, long>(StringComparer.Ordinal);
        files = new Dictionary<string, long>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(line)) return false;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            if (!root.TryGetProperty("Time", out var timeElement) || timeElement.ValueKind != JsonValueKind.String) return false;
            var timeText = timeElement.GetString();
            if (string.IsNullOrWhiteSpace(timeText)) return false;

            if (!root.TryGetProperty("TotalBytes", out var totalElement) || totalElement.ValueKind != JsonValueKind.Number) return false;
            if (!totalElement.TryGetInt64(out var totalValue)) return false;

            var cloudValue = 0L;
            if (root.TryGetProperty("CloudBytes", out var cloudElement) && cloudElement.ValueKind == JsonValueKind.Number)
                _ = cloudElement.TryGetInt64(out cloudValue);

            if (root.TryGetProperty("Dirs", out var dirsElement) && dirsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in dirsElement.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.Number) continue;
                    if (!property.Value.TryGetInt64(out var size)) continue;
                    if (string.IsNullOrEmpty(property.Name)) continue;
                    dirs[property.Name] = size;
                }
            }
            if (root.TryGetProperty("Files", out var filesElement) && filesElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in filesElement.EnumerateObject())
                {
                    if (property.Value.ValueKind != JsonValueKind.Number) continue;
                    if (!property.Value.TryGetInt64(out var size)) continue;
                    if (string.IsNullOrEmpty(property.Name)) continue;
                    files[property.Name] = size;
                }
            }

            time = timeText!;
            totalBytes = totalValue;
            cloudBytes = cloudValue;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把历史里的 ISO 时间显示为本地时间 MM-dd HH:mm；解析失败时退回原字符串前 16 个字符。</summary>
    private static string FormatSnapshotTime(string time)
    {
        if (!string.IsNullOrWhiteSpace(time)
            && DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return parsed.LocalDateTime.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        }
        var fallback = (time ?? string.Empty).Trim();
        return fallback.Length > 16 ? fallback[..16] : fallback;
    }

    // ── APFS 本地快照只读探测 ──────────────────────────────────

    /// <summary>同步执行 tmutil listlocalsnapshots /，统计含 com.apple.TimeMachine 的行数；超时（5s）或任何异常返回 0。</summary>
    private static int CountLocalSnapshots()
    {
        Process? process = null;
        try
        {
            var startInfo = new ProcessStartInfo("/usr/bin/tmutil")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("listlocalsnapshots");
            startInfo.ArgumentList.Add("/");
            process = new Process { StartInfo = startInfo };
            if (!process.Start()) return 0;

            // 先异步读取 stdout，避免子进程输出写满管道后阻塞；超时后 Kill。
            var outputTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(); } catch { }
                try { process.WaitForExit(1000); } catch { }
                return 0;
            }

            string output;
            try { output = outputTask.GetAwaiter().GetResult(); }
            catch { return 0; }
            if (string.IsNullOrEmpty(output)) return 0;

            var count = 0;
            foreach (var line in output.Split('\n'))
            {
                if (line.Contains("com.apple.TimeMachine", StringComparison.Ordinal)) count++;
            }
            return count;
        }
        catch
        {
            return 0;
        }
        finally
        {
            try { process?.Dispose(); } catch { }
        }
    }

    // ── 洞察卡片 ──────────────────────────────────────────────

    /// <summary>返回洞察卡片容器（StackPanel，Spacing = 10）：卡片一「较上次扫描变化」+ 卡片二「预计真实可释放（估算）」。</summary>
    private Control BuildInsightCards(ScanResult result)
    {
        var cards = new StackPanel { Spacing = 10 };
        if (result == null) return cards;
        cards.Children.Add(BuildInsightDeltaCard(result));
        cards.Children.Add(BuildInsightReclaimCard(result));
        return cards;
    }

    /// <summary>卡片一：本次扫描与上一次快照的对比（总占用变化、目录增减 Top 4、大文件新增/消失 Top 3）。</summary>
    private Border BuildInsightDeltaCard(ScanResult result)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(InsightTitle("较上次扫描变化"));

        var previousSnapshot = ReadPreviousSnapshot();
        if (previousSnapshot == null)
        {
            stack.Children.Add(HintText("已记录本次为基线，下次扫描后在这里显示各目录的增减变化"));
            return InsightCardBorder(stack);
        }

        var previous = previousSnapshot.Value;

        // 总占用变化
        var delta = result.TotalBytes - previous.TotalBytes;
        var deltaColor = delta > 0 ? WarningColor : delta < 0 ? SuccessColor : Text2Color;
        var deltaSign = delta > 0 ? "+" : delta < 0 ? "-" : string.Empty;
        stack.Children.Add(new TextBlock
        {
            Text = $"总占用 {FormatBytes(result.TotalBytes)}，较上次（{FormatSnapshotTime(previous.Time)}）{deltaSign}{FormatBytes(Math.Abs(delta))}",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush(deltaColor),
            TextWrapping = TextWrapping.Wrap
        });

        // 目录增减：本次 TopDirs 与上次 Dirs 取并集，按 delta 排序
        var currentDirs = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in result.TopDirs)
        {
            if (!string.IsNullOrEmpty(item.Path)) currentDirs[item.Path] = item.Size;
        }
        var dirKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in currentDirs.Keys) dirKeys.Add(key);
        foreach (var key in previous.Dirs.Keys) dirKeys.Add(key);

        var dirChanges = new List<(string Path, long Delta)>();
        foreach (var key in dirKeys)
        {
            currentDirs.TryGetValue(key, out var nowSize);
            previous.Dirs.TryGetValue(key, out var beforeSize);
            var change = nowSize - beforeSize;
            if (change != 0) dirChanges.Add((key, change));
        }
        var grew = dirChanges.Where(entry => entry.Delta > 0).OrderByDescending(entry => entry.Delta).Take(4).ToList();
        var shrank = dirChanges.Where(entry => entry.Delta < 0).OrderBy(entry => entry.Delta).Take(4).ToList();

        if (grew.Count == 0 && shrank.Count == 0)
        {
            stack.Children.Add(HintText("各主要目录大小与上次基本一致"));
        }
        else
        {
            foreach (var item in grew)
            {
                var amount = "+" + FormatBytes(item.Delta);
                stack.Children.Add(InsightDeltaRow(amount, Truncate(ShortPath(item.Path), 60), WarningColor));
            }
            foreach (var item in shrank)
            {
                var amount = "-" + FormatBytes(Math.Abs(item.Delta));
                stack.Children.Add(InsightDeltaRow(amount, Truncate(ShortPath(item.Path), 60), SuccessColor));
            }
        }

        // 可选：新增大文件 / 消失的大文件各最多 3 行（对比路径集合）
        var currentFiles = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in result.TopFiles)
        {
            if (!string.IsNullOrEmpty(item.Path)) currentFiles[item.Path] = item.Size;
        }
        if (previous.Files.Count > 0 && currentFiles.Count > 0)
        {
            var addedFiles = currentFiles
                .Where(pair => !previous.Files.ContainsKey(pair.Key))
                .OrderByDescending(pair => pair.Value)
                .Take(3)
                .ToList();
            var removedFiles = previous.Files
                .Where(pair => !currentFiles.ContainsKey(pair.Key))
                .OrderByDescending(pair => pair.Value)
                .Take(3)
                .ToList();
            foreach (var pair in addedFiles)
            {
                stack.Children.Add(InsightDeltaRow($"新增大文件  +{FormatBytes(pair.Value)}", Truncate(ShortPath(pair.Key), 60), WarningColor));
            }
            foreach (var pair in removedFiles)
            {
                stack.Children.Add(InsightDeltaRow($"已消失大文件  -{FormatBytes(pair.Value)}", Truncate(ShortPath(pair.Key), 60), SuccessColor));
            }
        }

        return InsightCardBorder(stack);
    }

    /// <summary>卡片二：废纸篓 + iCloud 本地副本 + 可清理缓存合计的预计可释放空间，附 APFS 快照警示与估算口径说明。</summary>
    private Border BuildInsightReclaimCard(ScanResult result)
    {
        var stack = new StackPanel { Spacing = 6 };
        stack.Children.Add(InsightTitle("预计真实可释放（估算）"));

        var trash = MeasureTrash(Path.Combine(_home, ".Trash"));
        var trashCount = Math.Max(0, trash.Count);
        var trashSize = Math.Max(0, trash.Size);

        var cacheCount = 0;
        var cacheSum = 0L;
        if (result.TargetSizes != null)
        {
            foreach (var pair in result.TargetSizes)
            {
                if (pair.Value <= 0) continue;
                cacheCount++;
                cacheSum += pair.Value;
            }
        }

        var cloudFiles = Math.Max(0, result.CloudFiles);
        var cloudBytes = Math.Max(0, result.CloudBytes);

        stack.Children.Add(InsightReclaimRow(
            $"废纸篓：{trashCount} 项 · {FormatBytes(trashSize)}",
            trashSize > 0 ? TextColor : Text2Color));
        stack.Children.Add(InsightReclaimRow(
            $"iCloud 云盘本地副本：{cloudFiles:N0} 个 · {FormatBytes(cloudBytes)}（可一键移出保留云端）",
            cloudBytes > 0 ? TextColor : Text2Color));
        stack.Children.Add(InsightReclaimRow(
            $"可清理缓存与残留：{cacheCount} 项 · {FormatBytes(cacheSum)}（可在下方勾选后一键清理）",
            cacheSum > 0 ? TextColor : Text2Color));

        var estimate = trashSize + cloudBytes + cacheSum;
        stack.Children.Add(new TextBlock
        {
            Text = $"合计可释放约 {FormatBytes(estimate)}",
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush(AccentColor),
            TextWrapping = TextWrapping.Wrap
        });

        // 本地快照只读探测：每个窗口生命周期只探测一次并缓存结果
        if (!_insightSnapshotProbed)
        {
            _insightSnapshotCount = CountLocalSnapshots();
            _insightSnapshotProbed = true;
        }
        if (_insightSnapshotCount > 0)
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"检测到 {_insightSnapshotCount} 个 APFS 本地快照：删除文件后空间可能不会立即释放，可在「磁盘工具」查看",
                FontSize = 11.5,
                Foreground = Brush(WarningColor),
                TextWrapping = TextWrapping.Wrap
            });
        }

        stack.Children.Add(new TextBlock
        {
            Text = "估算口径：废纸篓 + iCloud 本地副本 + 可清理缓存；未计入系统快照与云盘占位，实际释放以磁盘可用空间变化为准。",
            FontSize = 11.5,
            Foreground = Brush(Text3Color),
            TextWrapping = TextWrapping.Wrap
        });

        return InsightCardBorder(stack);
    }

    // ── 洞察卡片小部件 ────────────────────────────────────────

    private static Border InsightCardBorder(StackPanel content) => new()
    {
        Background = Brush(SurfaceColor),
        BorderBrush = Brush(BorderColor),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(12, 10),
        Child = content
    };

    private static TextBlock InsightTitle(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeight.SemiBold,
        Foreground = Brush(TextColor)
    };

    private static TextBlock InsightReclaimRow(string text, Color color) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = Brush(color),
        TextWrapping = TextWrapping.Wrap
    };

    /// <summary>一行变化明细：左侧半粗体数字（如 +1.2 GB），右侧为路径，颜色统一为增长/减少色。</summary>
    private static Control InsightDeltaRow(string lead, string displayPath, Color color)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8
        };
        row.Children.Add(new TextBlock
        {
            Text = lead,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush(color),
            VerticalAlignment = VerticalAlignment.Top
        });
        var pathText = new TextBlock
        {
            Text = displayPath,
            FontSize = 12,
            Foreground = Brush(color),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetColumn(pathText, 1);
        row.Children.Add(pathText);
        return row;
    }
}
