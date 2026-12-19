using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Media;

namespace MacExplorer.Views;

public sealed partial class StorageManagerWindow
{
    private readonly object _opsLogLock = new();

    private string OpsLogFile => Path.Combine(CacheDirectory, "ops.jsonl");

    private sealed record OpsLogEntry(string Time, string Action, string Batch, string Original, string Trash, long Size, string Result);

    /// <summary>追加一条操作账本记录（JSON Lines，线程安全；任何异常都吞掉，不影响主流程）。</summary>
    private void AppendOpsLog(string action, string batch, string original, string trash, long size, string result)
    {
        try
        {
            // 手动拼 JSON，仅用 JsonSerializer.Serialize(string) 做字符串转义，避免 NativeAOT 下的反射序列化。
            static string Quote(string? value)
            {
                var text = value ?? string.Empty;
                try
                {
                    return JsonSerializer.Serialize(text);
                }
                catch
                {
                    // 极端情况下（如运行时完全禁用反射序列化）退回无反射的转义实现，结果同样是带引号的 JSON 字符串。
                    return "\"" + JsonEncodedText.Encode(text).ToString() + "\"";
                }
            }

            var entry = new OpsLogEntry(
                DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture),
                action,
                batch,
                original,
                trash,
                size,
                result);

            var line = "{\"Time\":" + Quote(entry.Time)
                + ",\"Action\":" + Quote(entry.Action)
                + ",\"Batch\":" + Quote(entry.Batch)
                + ",\"Original\":" + Quote(entry.Original)
                + ",\"Trash\":" + Quote(entry.Trash)
                + ",\"Size\":" + entry.Size.ToString(CultureInfo.InvariantCulture)
                + ",\"Result\":" + Quote(entry.Result)
                + "}\n";

            lock (_opsLogLock)
            {
                Directory.CreateDirectory(CacheDirectory);
                File.AppendAllText(OpsLogFile, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 账本写入失败不影响清理 / 撤销主流程
        }
    }

    /// <summary>按主文件 MoveToTrash 同样的规则移入废纸篓，并先计算大小；成功后把本次移动写入操作账本。</summary>
    private bool TryMoveToTrashRecorded(string path, string batch, out string destination)
    {
        destination = "";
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
            var dest = Path.Combine(trash, name);
            var suffix = 2;
            while (File.Exists(dest) || Directory.Exists(dest))
            {
                dest = Path.Combine(trash, $"{stem} {suffix}{extension}");
                suffix++;
            }

            var size = Math.Max(0, GetSize(full));
            if (Directory.Exists(full)) Directory.Move(full, dest);
            else if (File.Exists(full)) File.Move(full, dest);
            else return false;

            destination = dest;
            AppendOpsLog("cleanup", batch, full, dest, size, "ok");
            return true;
        }
        catch
        {
            destination = "";
            return false;
        }
    }

    /// <summary>读取操作账本；文件不存在、不可读或遇到坏行时返回可解析的部分，不抛异常。</summary>
    private List<OpsLogEntry> ReadOpsLog()
    {
        var entries = new List<OpsLogEntry>();
        lock (_opsLogLock)
        {
            try
            {
                var file = OpsLogFile;
                if (!File.Exists(file)) return entries;
                foreach (var line in File.ReadLines(file, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object) continue;

                        static string? ReadString(JsonElement element, string name) =>
                            element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
                                ? property.GetString()
                                : null;

                        var time = ReadString(root, "Time");
                        var action = ReadString(root, "Action");
                        var batch = ReadString(root, "Batch");
                        var original = ReadString(root, "Original");
                        var trash = ReadString(root, "Trash");
                        var result = ReadString(root, "Result");
                        if (time == null || action == null || batch == null || original == null || trash == null || result == null)
                            continue;
                        if (!root.TryGetProperty("Size", out var sizeProperty)
                            || sizeProperty.ValueKind != JsonValueKind.Number
                            || !sizeProperty.TryGetInt64(out var size))
                            continue;

                        entries.Add(new OpsLogEntry(time, action, batch, original, trash, size, result));
                    }
                    catch
                    {
                        // 忽略坏行
                    }
                }
            }
            catch
            {
                // 账本不可读时按无记录处理
            }
        }
        return entries;
    }

    /// <summary>找最近一个尚未撤销的成功清理批次；没有则返回 null。</summary>
    private (string Batch, List<OpsLogEntry> Items)? FindLastUndoableBatch()
    {
        var entries = ReadOpsLog();
        var order = new List<string>();
        var batches = new Dictionary<string, List<OpsLogEntry>>(StringComparer.Ordinal);
        var undone = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.Equals(entry.Action, "cleanup", StringComparison.Ordinal)
                && string.Equals(entry.Result, "ok", StringComparison.Ordinal))
            {
                if (!batches.TryGetValue(entry.Batch, out var items))
                {
                    items = new List<OpsLogEntry>();
                    batches[entry.Batch] = items;
                    order.Add(entry.Batch);
                }
                items.Add(entry);
            }
            else if (string.Equals(entry.Action, "undo", StringComparison.Ordinal)
                && string.Equals(entry.Result, "ok", StringComparison.Ordinal))
            {
                undone.Add(entry.Batch);
            }
        }

        for (var i = order.Count - 1; i >= 0; i--)
        {
            var batch = order[i];
            if (undone.Contains(batch)) continue;
            return (batch, batches[batch]);
        }
        return null;
    }

    /// <summary>把最近一次尚未撤销的清理项目从废纸篓逆序移回原位置，并逐项记入操作账本。</summary>
    private async Task UndoLastCleanupAsync()
    {
        if (_cleaning || _evicting) return;
        try
        {
            var found = FindLastUndoableBatch();
            if (found == null || found.Value.Items.Count == 0)
            {
                _aiSummaryText.Text = "没有可撤销的清理记录（清理或撤销后都会记入操作账本 ops.jsonl）。";
                return;
            }

            var batch = found.Value.Batch;
            var items = found.Value.Items;
            var count = items.Count;
            var total = items.Sum(item => Math.Max(0, item.Size));
            var preview = string.Join("\n", items.Take(8).Select(item => $"• {ShortPath(item.Original)}（{FormatBytes(Math.Max(0, item.Size))}）"));
            var message = $"将把上次清理的 {count} 项（约 {FormatBytes(total)}）从废纸篓移回原位置：\n\n{preview}"
                + "\n\n若原位置已有同名文件会自动跳过；是否继续？";
            if (!await ConfirmAsync("撤销上次清理", message)) return;
            if (_cleaning || _evicting) return;

            int ok = 0, fail = 0;
            long restored = 0;
            var reasons = new List<string>();
            _cleaning = true;
            try
            {
                for (var i = items.Count - 1; i >= 0; i--)
                {
                    var item = items[i];
                    var original = item.Original;
                    var trash = item.Trash;
                    try
                    {
                        var trashIsDirectory = Directory.Exists(trash);
                        if (!trashIsDirectory && !File.Exists(trash))
                        {
                            fail++;
                            const string missing = "废纸篓中已不存在";
                            reasons.Add(missing);
                            AppendOpsLog("undo", batch, original, trash, item.Size, "fail:" + missing);
                            continue;
                        }

                        if (Directory.Exists(original) || File.Exists(original))
                        {
                            fail++;
                            const string exists = "目标已存在";
                            reasons.Add(exists);
                            AppendOpsLog("undo", batch, original, trash, item.Size, "fail:" + exists);
                            continue;
                        }

                        var parent = Path.GetDirectoryName(original);
                        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                            Directory.CreateDirectory(parent);

                        if (trashIsDirectory) Directory.Move(trash, original);
                        else File.Move(trash, original);

                        ok++;
                        restored += Math.Max(0, item.Size);
                        AppendOpsLog("undo", batch, original, trash, item.Size, "ok");
                    }
                    catch (Exception ex)
                    {
                        fail++;
                        var raw = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
                        var reason = Truncate(raw.Replace('\n', ' ').Replace('\r', ' '), 60);
                        reasons.Add(reason);
                        AppendOpsLog("undo", batch, original, trash, item.Size, "fail:" + reason);
                    }
                }

                if (_result != null)
                {
                    try
                    {
                        SaveCache(_result);
                        FillTargets(_result);
                        FillLargeFiles(_result.TopFiles);
                        RenderVisualization(_result);
                        RebuildCleanCandidates();
                    }
                    catch
                    {
                        // 刷新缓存 / 界面失败不影响撤销结果
                    }
                }
            }
            finally
            {
                _cleaning = false;
                try { UpdateAiCleanSummary(); } catch { }
            }

            var detail = reasons.Count > 0 ? string.Join("、", reasons.Take(2)) : "未知原因";
            _statusText.Text = fail > 0
                ? $"撤销上次清理：已移回 {ok} 项（约 {FormatBytes(restored)}），{fail} 项未还原（{detail}）"
                : $"已撤销上次清理：{ok} 项已移回原位（约 {FormatBytes(restored)}）";
            _aiSummaryText.Text = ok == 0
                ? $"撤销上次清理未移回任何项目：{fail} 项未还原（{detail}）；相关项目仍保留在废纸篓，可稍后重试。"
                : "已撤销上次清理，相关项目已从废纸篓移回原位置；重新扫描可刷新占用数字。";
        }
        catch (Exception ex)
        {
            _statusText.Text = $"撤销上次清理失败：{ex.Message}";
        }
    }
}
