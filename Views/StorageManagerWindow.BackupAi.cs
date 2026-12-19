using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace MacExplorer.Views;

/// <summary>
/// StorageManagerWindow 的「AI 连接测试」与「备份校验」扩展（partial 分片）：
/// 1) TestAiConnectionAsync：按 设置 → Copilot 的配置向 {endpoint}/chat/completions 发一个最小请求，只测连通性，不动 _aiBusy；
/// 2) VerifyBackupAsync：统计最近一次备份（_lastBackupRoot）下的实际文件数与总字节，并与 manifest.json 记录核对；
/// 3) MeasureDirectory：递归统计目录文件数与总字节（跳过 manifest.json / README.txt 等元数据与符号链接）。
/// </summary>
public sealed partial class StorageManagerWindow
{
    /// <summary>AI 连接测试防重入（独立于 _aiBusy，不影响「生成 AI 清理建议」流程）。</summary>
    private bool _aiTesting;

    /// <summary>备份校验防重入。</summary>
    private bool _backupVerifying;

    // ── AI 模型连接测试 ──────────────────────────────────────

    /// <summary>
    /// 用当前 Copilot 配置向 {endpoint}/chat/completions 发送最小 ping 请求，把结果写入 _aiText。
    /// 不抛出异常，不修改 _aiBusy。
    /// </summary>
    private async Task TestAiConnectionAsync()
    {
        if (_aiTesting) return;
        _aiTesting = true;
        try
        {
            var (endpoint, model, key) = ReadAiConfig();
            var shownEndpoint = (endpoint ?? "").Trim();
            var modelName = (model ?? "").Trim();
            Uri? uri = null;
            var configured = !string.IsNullOrWhiteSpace(key)
                && shownEndpoint.Length > 0
                && Uri.TryCreate(shownEndpoint, UriKind.Absolute, out uri)
                && uri != null
                && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));
            if (!configured || uri == null)
            {
                _aiText.Text = "尚未配置 AI 模型：请在 设置 → Copilot 填写 API 地址（通常以 /v1 结尾）、模型名与 Key 后再测试。";
                return;
            }

            const string tips = "排查建议：1) API 地址通常为 https://<域名>/v1（不要再拼 /chat/completions）；2) 核对模型名大小写与是否在该账号下可用；3) 核对 Key 是否有效/有余额。";
            var url = shownEndpoint.TrimEnd('/') + "/chat/completions";
            var payload = "{\"model\":" + EscapeJson(modelName)
                + ",\"messages\":[{\"role\":\"user\",\"content\":\"ping\"}],\"max_tokens\":8,\"temperature\":0}";
            var sw = Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, url);
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await Http.SendAsync(request);
                var status = (int)response.StatusCode;
                var body = await response.Content.ReadAsStringAsync();
                sw.Stop();
                if (response.IsSuccessStatusCode)
                {
                    _aiText.Text = $"模型连接正常 · 模型 {modelName} · 地址 {shownEndpoint}（HTTP {status}，耗时 {sw.ElapsedMilliseconds} ms）\n\n可继续点击「生成 AI 清理建议」。";
                }
                else
                {
                    var detail = Truncate(body.Replace('\n', ' ').Replace('\r', ' ').Trim(), 180);
                    if (detail.Length == 0) detail = "（响应体为空）";
                    _aiText.Text = $"模型连接失败（HTTP {status}）· 模型 {modelName} · 地址 {shownEndpoint}\n返回：{detail}\n\n{tips}";
                }
            }
            catch (OperationCanceledException ex)
            {
                sw.Stop();
                _aiText.Text = $"模型连接失败（请求超时或被取消，已等待 {sw.ElapsedMilliseconds} ms）· 模型 {modelName} · 地址 {shownEndpoint}\n{ex.Message}\n\n{tips}";
            }
            catch (Exception ex)
            {
                sw.Stop();
                _aiText.Text = $"模型连接失败（网络异常：{ex.GetType().Name}）· 模型 {modelName} · 地址 {shownEndpoint}\n{ex.Message}\n\n{tips}";
            }
        }
        catch (Exception ex)
        {
            _aiText.Text = $"模型连接测试出错：{ex.Message}";
        }
        finally
        {
            _aiTesting = false;
        }
    }

    // ── 备份校验 ────────────────────────────────────────────

    /// <summary>
    /// 校验最近一次备份（_lastBackupRoot 指向 &lt;U盘&gt;/MacExplorerBackup）：
    /// 统计实际文件数与总字节，并与 manifest.json 中 totalSelectedFiles / failed / copied / skipped / bytesCopied 等记录核对；
    /// 若 manifest 额外带逐文件清单（files 数组）则逐项检查存在性与大小。结果写入 _backupStatusText，不抛出异常。
    /// </summary>
    private async Task VerifyBackupAsync()
    {
        if (_backupVerifying) return;
        if (_backingUp)
        {
            _backupStatusText.Text = "正在备份中：请等待本次备份完成后再点「校验备份」。";
            return;
        }
        var root = _lastBackupRoot;
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            _backupStatusText.Text = "还没有备份记录：请先选择 U 盘并执行一次「开始备份所选」，再点「校验备份」。";
            return;
        }

        _backupVerifying = true;
        _backupStatusText.Text = $"正在校验备份：{root} …";
        try
        {
            // 实际统计（在后台线程枚举，排除 manifest.json 与 README.txt）
            var (actualBytes, actualFiles) = await Task.Run(() => MeasureDirectory(root));

            // ── 读取 manifest.json（结构见 ToggleBackupAsync：
            //    lastBackupAt / targetRoot / copied / skipped / failed / bytesCopied / totalSelectedFiles / sources / errors）──
            var manifestPath = Path.Combine(root, "manifest.json");
            var manifestExists = File.Exists(manifestPath);
            var manifestOk = false;
            var manifestProblem = "";
            var lastBackupAt = "";
            long mTotalFiles = 0, mCopied = 0, mSkipped = 0, mFailed = 0, mBytesCopied = 0;
            long mTotalBytes = -1; // 仅当 manifest 额外记录 totalBytes 时用于总字节核对
            var mErrors = new List<string>();
            var mSourceKeys = new List<string>();
            var mFileChecks = new List<(string Path, long Size)>(); // 仅当 manifest 额外带逐文件清单（files 数组）时非空；Size < 0 表示未记录大小

            if (!manifestExists)
            {
                manifestProblem = "备份目录中没有 manifest.json";
            }
            else
            {
                try
                {
                    var manifestText = await File.ReadAllTextAsync(manifestPath, Encoding.UTF8);
                    using var doc = JsonDocument.Parse(manifestText);
                    var rootEl = doc.RootElement;
                    if (rootEl.ValueKind != JsonValueKind.Object) throw new InvalidDataException("顶层不是 JSON 对象");

                    lastBackupAt = BackupJsonString(rootEl, "lastBackupAt");
                    mCopied = BackupJsonLong(rootEl, "copied");
                    mSkipped = BackupJsonLong(rootEl, "skipped");
                    mFailed = BackupJsonLong(rootEl, "failed");
                    mBytesCopied = BackupJsonLong(rootEl, "bytesCopied");
                    mTotalFiles = BackupJsonLong(rootEl, "totalSelectedFiles");
                    // 兼容旧 manifest 未写 totalSelectedFiles 的情况：本次处理文件数 = copied + skipped + failed
                    if (mTotalFiles <= 0 && mCopied + mSkipped + mFailed > 0) mTotalFiles = mCopied + mSkipped + mFailed;
                    if (rootEl.TryGetProperty("totalBytes", out var totalBytesEl)
                        && totalBytesEl.ValueKind == JsonValueKind.Number
                        && totalBytesEl.TryGetInt64(out var totalBytesValue)
                        && totalBytesValue >= 0)
                        mTotalBytes = totalBytesValue;

                    if (rootEl.TryGetProperty("errors", out var errorsEl) && errorsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in errorsEl.EnumerateArray())
                        {
                            if (mErrors.Count >= 10) break;
                            if (item.ValueKind != JsonValueKind.String) continue;
                            var msg = item.GetString();
                            if (!string.IsNullOrWhiteSpace(msg)) mErrors.Add(msg!);
                        }
                    }
                    if (rootEl.TryGetProperty("sources", out var sourcesEl) && sourcesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in sourcesEl.EnumerateArray())
                        {
                            var sourceKey = BackupJsonString(item, "key");
                            if (sourceKey.Length > 0) mSourceKeys.Add(sourceKey);
                        }
                    }
                    if (rootEl.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in filesEl.EnumerateArray())
                        {
                            if (mFileChecks.Count >= 20000) break; // 防御异常大的清单拖垮校验
                            if (item.ValueKind != JsonValueKind.Object) continue;
                            var rel = BackupJsonString(item, "path");
                            if (rel.Length == 0) rel = BackupJsonString(item, "relative");
                            if (rel.Length == 0) continue;
                            long size = -1;
                            if (item.TryGetProperty("size", out var sizeEl)
                                && sizeEl.ValueKind == JsonValueKind.Number
                                && sizeEl.TryGetInt64(out var sizeValue)
                                && sizeValue >= 0)
                                size = sizeValue;
                            mFileChecks.Add((rel, size));
                        }
                    }
                    manifestOk = true;
                }
                catch (Exception ex)
                {
                    manifestProblem = $"manifest.json 不可读（{Truncate(ex.Message.Replace('\n', ' ').Replace('\r', ' ').Trim(), 60)}）";
                    mErrors.Clear();
                    mSourceKeys.Clear();
                    mFileChecks.Clear();
                    lastBackupAt = "";
                    mTotalFiles = mCopied = mSkipped = mFailed = mBytesCopied = 0;
                    mTotalBytes = -1;
                }
            }

            var displayTime = lastBackupAt.Trim();
            if (displayTime.Length == 0) displayTime = SafeLastWrite(manifestPath);
            if (displayTime.Length == 0) displayTime = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            if (!manifestOk)
            {
                _backupStatusText.Text = $"备份校验：{manifestProblem}，无法与备份记录比对，仅报告实际统计。实际：{actualFiles:N0} 个文件 · {FormatBytes(actualBytes)}（{root}）。可重新执行一次备份（增量，只补缺失/变化文件），或检查 manifest.json 是否被手动移走/改动。";
                return;
            }

            // ── 逐文件核对（仅当 manifest 带 files 清单时）──
            var fileProblems = new List<string>();
            var mismatchCount = 0;
            var fileListBytes = 0L;
            var fileListBytesKnown = mFileChecks.Count > 0;
            foreach (var (rel, size) in mFileChecks)
            {
                if (size < 0) fileListBytesKnown = false;
                else fileListBytes += size;
                try
                {
                    if (Path.IsPathRooted(rel))
                    {
                        mismatchCount++;
                        if (fileProblems.Count < 3) fileProblems.Add($"清单路径异常 {Truncate(rel, 56)}");
                        continue;
                    }
                    var full = Path.Combine(root, rel);
                    var info = new FileInfo(full);
                    if (!info.Exists)
                    {
                        mismatchCount++;
                        if (fileProblems.Count < 3) fileProblems.Add($"缺失 {Truncate(rel, 56)}");
                    }
                    else if (size >= 0 && info.Length != size)
                    {
                        mismatchCount++;
                        if (fileProblems.Count < 3) fileProblems.Add($"大小不一致 {Truncate(rel, 48)}（记录 {FormatBytes(size)}，实际 {FormatBytes(info.Length)}）");
                    }
                }
                catch
                {
                    mismatchCount++;
                    if (fileProblems.Count < 3) fileProblems.Add($"无法读取 {Truncate(rel, 56)}");
                }
            }

            // ── 记录期望值：有逐文件清单时以清单为准，否则用 totalSelectedFiles / failed ──
            long expectedFiles, minExpected, maxExpected;
            if (mFileChecks.Count > 0)
            {
                expectedFiles = mFileChecks.Count;
                minExpected = expectedFiles;
                maxExpected = expectedFiles;
            }
            else
            {
                expectedFiles = mTotalFiles;
                minExpected = mTotalFiles - Math.Clamp(mFailed, 0, mTotalFiles);
                maxExpected = mTotalFiles;
            }
            var missing = Math.Max(0, minExpected - actualFiles);
            var extra = Math.Max(0, actualFiles - maxExpected);

            var expectedBytes = -1L;
            if (mFileChecks.Count > 0)
            {
                if (fileListBytesKnown) expectedBytes = fileListBytes;
            }
            else if (mTotalBytes >= 0)
            {
                expectedBytes = mTotalBytes;
            }
            var hasByteExpectation = expectedBytes >= 0;
            var bytesDiff = hasByteExpectation ? Math.Abs(actualBytes - expectedBytes) : 0;

            // ── sources 中列出但目录已不存在的来源（可能为空来源或已被移走）──
            var missingSources = new List<string>();
            foreach (var sourceKey in mSourceKeys)
            {
                try
                {
                    if (!Directory.Exists(Path.Combine(root, sourceKey))) missingSources.Add(sourceKey);
                }
                catch
                {
                    // 非法 key 按缺失来源记一次，不影响主流程
                    missingSources.Add(sourceKey);
                }
            }

            var consistent = missing == 0
                && extra == 0
                && bytesDiff == 0
                && mFailed == 0
                && mismatchCount == 0;

            if (consistent)
            {
                var note = hasByteExpectation
                    ? ""
                    : "（注：manifest 未记录备份总字节，仅含本次新复制字节数，已按文件数核对）";
                _backupStatusText.Text = $"备份校验通过：{actualFiles:N0} 个文件 · {FormatBytes(actualBytes)}，与 manifest 记录一致（{displayTime}）{note}";
                return;
            }

            // ── 不一致：拼最多 3 个示例 ──
            var examples = new List<string>();
            foreach (var problem in fileProblems)
            {
                if (examples.Count >= 3) break;
                examples.Add(problem);
            }
            if (examples.Count < 3 && missing > 0)
                examples.Add($"按记录应有 {minExpected:N0} 个文件，实际少 {missing:N0} 个");
            if (examples.Count < 3 && mFailed > 0)
            {
                examples.Add($"上次备份有 {mFailed:N0} 个文件未成功复制");
                foreach (var msg in mErrors)
                {
                    if (examples.Count >= 3) break;
                    examples.Add(Truncate(msg.Replace('\n', ' ').Replace('\r', ' ').Trim(), 72));
                }
            }
            if (examples.Count < 3 && extra > 0)
                examples.Add($"比记录多 {extra:N0} 个文件（可能来自更早备份或手动放入，增量备份不会自动删除）");
            if (examples.Count < 3 && hasByteExpectation && bytesDiff > 0 && missing == 0 && extra == 0)
                examples.Add($"总字节与记录相差 {FormatBytes(bytesDiff)}");
            if (examples.Count < 3 && missingSources.Count > 0)
                examples.Add($"{missingSources.Count} 个来源目录不存在（{Truncate(string.Join("、", missingSources), 48)}；可能该来源为空或已被移走）");
            if (examples.Count == 0)
                examples.Add("文件数或总字节与记录不符");

            string recordText;
            if (hasByteExpectation)
                recordText = $"{expectedFiles:N0} 个 / {FormatBytes(expectedBytes)}";
            else if (mFileChecks.Count == 0 && mFailed > 0)
                recordText = $"{expectedFiles:N0} 个（其中上次失败 {mFailed:N0} 个）/ 总字节未记录（上次新复制 {FormatBytes(mBytesCopied)}）";
            else
                recordText = $"{expectedFiles:N0} 个 / 总字节未记录（上次新复制 {FormatBytes(mBytesCopied)}）";
            var exampleText = string.Join("；", examples.Take(3));
            _backupStatusText.Text = $"备份校验发现差异：实际 {actualFiles:N0} 个 / {FormatBytes(actualBytes)}，manifest 记录 {recordText}；缺失或不一致示例：{exampleText}。可重新执行一次备份（增量，只补缺失/变化文件）。";
        }
        catch (Exception ex)
        {
            _backupStatusText.Text = $"备份校验失败：{ex.Message}";
        }
        finally
        {
            _backupVerifying = false;
        }
    }

    // ── 辅助 ────────────────────────────────────────────────

    /// <summary>
    /// 递归统计目录下（备份数据）文件数与总字节：忽略无权限目录、跳过符号链接/重解析点，
    /// 并排除备份根目录顶层的 manifest.json 与 README.txt（备份元数据）。
    /// 单个目录或文件出错时跳过，不抛出。
    /// </summary>
    private static (long Bytes, int Files) MeasureDirectory(string root)
    {
        if (string.IsNullOrEmpty(root)) return (0, 0);
        long bytes = 0;
        var files = 0;
        try
        {
            if (!Directory.Exists(root)) return (0, 0);
        }
        catch
        {
            return (0, 0);
        }

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            var isRoot = string.Equals(dir, root, StringComparison.Ordinal);
            var subDirs = new List<string>();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir, "*", options))
                {
                    FileAttributes attrs;
                    try { attrs = File.GetAttributes(entry); }
                    catch { continue; }
                    if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        subDirs.Add(entry);
                        continue;
                    }
                    var name = Path.GetFileName(entry);
                    if (isRoot
                        && (string.Equals(name, "manifest.json", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(name, "README.txt", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    long length;
                    try { length = new FileInfo(entry).Length; }
                    catch { continue; }
                    if (length < 0) continue;
                    files++;
                    bytes += length;
                }
            }
            catch
            {
                // 该目录不可枚举：跳过它，继续统计其余目录
            }
            foreach (var sub in subDirs) pending.Push(sub);
        }
        return (bytes, files);
    }

    private static long BackupJsonLong(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String
            && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return 0;
    }

    private static string BackupJsonString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var value)) return "";
        if (value.ValueKind == JsonValueKind.String) return value.GetString() ?? "";
        return "";
    }

    private static string SafeLastWrite(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            return File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch
        {
            return "";
        }
    }
}
