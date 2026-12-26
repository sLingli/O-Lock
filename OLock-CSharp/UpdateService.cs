using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using static OLock.Logging;
using static OLock.Program;

namespace OLock
{
    internal enum UpdateCheckStatus
    {
        UpToDate,
        UpdateAvailable,
        Failed
    }

    internal sealed class UpdateCheckResult
    {
        public UpdateCheckStatus Status { get; init; }
        public string CurrentVersion { get; init; } = "";
        public string LatestVersion { get; init; } = "";
        public string TagName { get; init; } = "";
        public string PackageVariant { get; init; } = "Lite";
        public string? AssetName { get; init; }
        public string? DownloadUrl { get; init; }
        public long AssetSize { get; init; }
        public string HtmlUrl { get; init; } = UpdateService.ReleasesPageUrl;
        public string ReleaseNotes { get; init; } = "";
        public string? ErrorMessage { get; init; }
    }

    internal readonly struct UpdateDownloadProgress
    {
        public long BytesReceived { get; }
        public long TotalBytes { get; }
        public int Percentage => TotalBytes > 0
            ? (int)Math.Clamp(BytesReceived * 100L / TotalBytes, 0L, 100L)
            : -1;

        public UpdateDownloadProgress(long bytesReceived, long totalBytes)
        {
            BytesReceived = bytesReceived;
            TotalBytes = totalBytes;
        }
    }

    // 版本检查、包体识别、压缩包流式下载校验与原路径自替换逻辑
    internal static class UpdateService
    {
        internal const string LatestReleaseApiUrl = "https://api.github.com/repos/sLingli/O-Lock/releases/latest";
        internal const string ReleasesPageUrl = "https://github.com/sLingli/O-Lock/releases";

        // 若某次更新替换后拉起新版失败且回滚也失败，锁定后续重试以保护磁盘上唯一可用的 .old 备份
        private static volatile bool pendingManualRecovery;
        internal static bool PendingManualRecovery => pendingManualRecovery;
        internal static void ResetRecoveryStateForTest() => pendingManualRecovery = false;

        private static readonly TimeSpan DownloadOverallTimeout = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan DownloadIdleReadTimeout = TimeSpan.FromSeconds(30);

        // API 与二进制下载使用隔离的 HttpClient：
        // - apiHttpClient 开启压缩与 GitHub JSON Accept 头；
        // - downloadHttpClient 关闭自动解压与 JSON 头，避免代理对 zip 附加编码导致 Content-Length 与已读字节不一致。
        private static readonly HttpClient apiHttpClient = CreateHttpClient(forGitHubApi: true);
        private static readonly HttpClient downloadHttpClient = CreateHttpClient(forGitHubApi: false);

        // 测试注入钩子：默认直连 apiHttpClient / JsonDocument.Parse / ZipFile.ExtractToDirectory / File.Move
        internal static Func<string, CancellationToken, Task<HttpResponseMessage>> releaseApiGetAsync =
            (url, ct) => apiHttpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
        internal static Func<string, JsonDocument> jsonDocumentParser = json => JsonDocument.Parse(json);
        internal static Action<string, string> zipExtractor = ExtractZipToDirectory;
        internal static Action<string, string> fileMover = File.Move;
        internal static Action<string, string> fallbackUpdaterLauncher = LaunchFallbackUpdaterScript;

        private static void ExtractZipToDirectory(string zipPath, string extractDir)
            => ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

        private static ProductInfoHeaderValue CreateUserAgentHeader()
        {
            string uaVersion = string.IsNullOrWhiteSpace(AppVersion) ? "1.0" : AppVersion.Trim();
            try
            {
                return new ProductInfoHeaderValue(APP_NAME, uaVersion);
            }
            catch
            {
                return new ProductInfoHeaderValue(APP_NAME, "1.0");
            }
        }

        private static HttpClient CreateHttpClient(bool forGitHubApi)
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = forGitHubApi ? DecompressionMethods.All : DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(2)
            };
            var client = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan // 具体超时由各请求的 CancellationToken 控制
            };
            client.DefaultRequestHeaders.UserAgent.Add(CreateUserAgentHeader());
            if (forGitHubApi)
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        }

        // 识别当前运行的是 Lite (框架依赖) 还是 Full (独立单文件)
        internal static string GetCurrentPackageVariant()
        {
            try
            {
                var meta = typeof(Program).Assembly
                    .GetCustomAttributes<AssemblyMetadataAttribute>()
                    .FirstOrDefault(a => string.Equals(a.Key, "PackageVariant", StringComparison.OrdinalIgnoreCase));
                if (meta != null && string.Equals(meta.Value, "Full", StringComparison.OrdinalIgnoreCase))
                    return "Full";
                if (meta != null && string.Equals(meta.Value, "Lite", StringComparison.OrdinalIgnoreCase))
                    return "Lite";
            }
            catch { }

            try
            {
                string? exePath = GetCurrentExecutablePath();
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath) && new FileInfo(exePath).Length > 10L * 1024 * 1024)
                    return "Full";
            }
            catch { }

            return "Lite";
        }

        internal static string? GetCurrentExecutablePath()
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
                return Environment.ProcessPath;
            try
            {
                using var proc = Process.GetCurrentProcess();
                return proc.MainModule?.FileName;
            }
            catch
            {
                return null;
            }
        }

        // 解析版本号字符串（兼容 "v1.4.1"、"1.4.1+sha"、"1.5" 等），统一归一化为 4 段式以便比较
        internal static bool TryParseVersion(string? raw, out Version version)
        {
            version = new Version(0, 0, 0, 0);
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string cleaned = raw.Trim();
            if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                cleaned = cleaned.Substring(1).Trim();

            int plusIdx = cleaned.IndexOf('+');
            if (plusIdx >= 0)
                cleaned = cleaned.Substring(0, plusIdx);

            int dashIdx = cleaned.IndexOf('-');
            if (dashIdx >= 0)
                cleaned = cleaned.Substring(0, dashIdx);

            if (!Version.TryParse(cleaned, out Version? parsed) || parsed == null)
                return false;

            version = new Version(
                parsed.Major,
                parsed.Minor,
                parsed.Build < 0 ? 0 : parsed.Build,
                parsed.Revision < 0 ? 0 : parsed.Revision);
            return true;
        }

        internal static bool IsNewerVersion(string currentVersion, string latestTag)
        {
            if (!TryParseVersion(currentVersion, out Version current))
                return false;
            if (!TryParseVersion(latestTag, out Version latest))
                return false;
            return latest > current;
        }

        // 纯函数：解析 GitHub Releases latest JSON 并匹配对应包体 (Lite / Full)
        internal static UpdateCheckResult ParseLatestReleaseJson(string json, string currentVersion, string preferredVariant)
        {
            string variant = string.Equals(preferredVariant, "Full", StringComparison.OrdinalIgnoreCase) ? "Full" : "Lite";

            if (string.IsNullOrWhiteSpace(json))
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = currentVersion,
                    PackageVariant = variant,
                    ErrorMessage = "Empty response from update server."
                };
            }

            try
            {
                using var doc = jsonDocumentParser(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return new UpdateCheckResult
                    {
                        Status = UpdateCheckStatus.Failed,
                        CurrentVersion = currentVersion,
                        PackageVariant = variant,
                        ErrorMessage = "Unexpected JSON structure."
                    };
                }

                string tagName = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                    ? tagProp.GetString() ?? ""
                    : "";

                if (!TryParseVersion(tagName, out Version latestVer))
                {
                    return new UpdateCheckResult
                    {
                        Status = UpdateCheckStatus.Failed,
                        CurrentVersion = currentVersion,
                        PackageVariant = variant,
                        ErrorMessage = $"Invalid release tag: '{tagName}'."
                    };
                }

                string latestDisplay = $"{latestVer.Major}.{latestVer.Minor}.{latestVer.Build}" +
                    (latestVer.Revision > 0 ? $".{latestVer.Revision}" : "");

                string htmlUrl = root.TryGetProperty("html_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
                    ? (urlProp.GetString() ?? ReleasesPageUrl)
                    : ReleasesPageUrl;
                if (!htmlUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    htmlUrl = ReleasesPageUrl;

                string body = root.TryGetProperty("body", out var bodyProp) && bodyProp.ValueKind == JsonValueKind.String
                    ? (bodyProp.GetString() ?? "")
                    : "";

                string? matchedName = null;
                string? matchedUrl = null;
                long matchedSize = 0;

                if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
                {
                    string exactTarget = $"O-Lock-{variant}.zip";
                    string oppositeVariant = string.Equals(variant, "Full", StringComparison.OrdinalIgnoreCase) ? "Lite" : "Full";

                    foreach (var asset in assetsProp.EnumerateArray())
                    {
                        if (asset.ValueKind != JsonValueKind.Object) continue;
                        string name = asset.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? (n.GetString() ?? "") : "";
                        string dlUrl = asset.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? (u.GetString() ?? "") : "";
                        long size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz) ? sz : 0;

                        if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                            !dlUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (string.Equals(name, exactTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedName = name;
                            matchedUrl = dlUrl;
                            matchedSize = size;
                            break;
                        }

                        if (matchedUrl == null &&
                            name.Contains(variant, StringComparison.OrdinalIgnoreCase) &&
                            !name.Contains(oppositeVariant, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedName = name;
                            matchedUrl = dlUrl;
                            matchedSize = size;
                        }
                    }
                }

                bool hasUpdate = IsNewerVersion(currentVersion, tagName);
                return new UpdateCheckResult
                {
                    Status = hasUpdate ? UpdateCheckStatus.UpdateAvailable : UpdateCheckStatus.UpToDate,
                    CurrentVersion = currentVersion,
                    LatestVersion = latestDisplay,
                    TagName = tagName,
                    PackageVariant = variant,
                    AssetName = matchedName,
                    DownloadUrl = matchedUrl,
                    AssetSize = matchedSize,
                    HtmlUrl = htmlUrl,
                    ReleaseNotes = body
                };
            }
            catch (Exception ex) when (!ContainsFileNotFoundException(ex))
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = currentVersion,
                    PackageVariant = variant,
                    ErrorMessage = ex.Message
                };
            }
        }

        // 请求 GitHub Releases API 检测是否有新版本
        internal static async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken = default)
        {
            string variant = GetCurrentPackageVariant();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            try
            {
                using var response = await releaseApiGetAsync(LatestReleaseApiUrl, timeoutCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    string err = $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})";
                    LogError("Update", $"Update check HTTP error: {err}");
                    return new UpdateCheckResult
                    {
                        Status = UpdateCheckStatus.Failed,
                        CurrentVersion = AppVersion,
                        PackageVariant = variant,
                        ErrorMessage = err
                    };
                }

                string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                var result = ParseLatestReleaseJson(json, AppVersion, variant);
                if (result.Status == UpdateCheckStatus.Failed)
                    LogError("Update", $"Update check parse failed: {result.ErrorMessage}");
                else
                    LogInfo("Update", $"Update check result: {result.Status} (current={result.CurrentVersion}, latest={result.LatestVersion}, variant={variant})");

                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                LogDebug("Update", "Update check cancelled by caller");
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = AppVersion,
                    PackageVariant = variant,
                    ErrorMessage = "Cancelled."
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                LogError("Update", "Update check timed out");
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = AppVersion,
                    PackageVariant = variant,
                    ErrorMessage = "Request timed out."
                };
            }
            catch (Exception ex)
            {
                LogError("Update", $"Update check exception: {Describe(ex)}");
                if (ContainsFileNotFoundException(ex))
                    ScheduleRuntimeRefreshRestart($"update check {ex.GetType().Name}", allowDirectFallbackWhenNoUiContext: false);
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = AppVersion,
                    PackageVariant = variant,
                    ErrorMessage = ex.Message
                };
            }
        }

        // 校验提取出的 exe 是否为合法的非空 PE 可执行文件 (MZ 头)
        internal static bool IsValidPeExecutable(string filePath)
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists || info.Length < 50 * 1024)
                    return false;

                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                int b0 = fs.ReadByte();
                int b1 = fs.ReadByte();
                return b0 == 0x4D && b1 == 0x5A; // "MZ"
            }
            catch
            {
                return false;
            }
        }

        // 启动时静默清理上次自更新遗留的 .old / .new / .failed 与临时目录
        internal static void CleanupUpdateLeftovers()
        {
            string? exePath = GetCurrentExecutablePath();
            if (string.IsNullOrEmpty(exePath)) return;
            _ = CleanupUpdateLeftoversCoreAsync(exePath, delayedRetryMs: 2000);
        }

        internal static Task CleanupUpdateLeftoversCoreAsync(
            string exePath,
            int delayedRetryMs = 2000,
            Func<int, Task>? delayAsync = null,
            Func<string>? tempPathProvider = null)
        {
            string? exeDir;
            try
            {
                exeDir = Path.GetDirectoryName(exePath);
                if (string.IsNullOrEmpty(exeDir) || !Directory.Exists(exeDir))
                    return Task.CompletedTask;
            }
            catch
            {
                return Task.CompletedTask;
            }

            string oldFile = exePath + ".old";
            string failedFile = exePath + ".failed";
            TryDeleteFile(oldFile);
            TryDeleteFile(exePath + ".new");
            TryDeleteFile(failedFile);

            try
            {
                foreach (string dir in Directory.GetDirectories(exeDir, ".olock_update_*"))
                {
                    TryDeleteDirectory(dir);
                }
            }
            catch { }

            // %TEMP% 枚举与清理独立隔离，避免权限异常或目录不可访问中断程序目录清理及延迟补清
            try
            {
                string tempDir = (tempPathProvider ?? Path.GetTempPath)();
                if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir))
                {
                    foreach (string bat in Directory.GetFiles(tempDir, "olock_updater_*.bat"))
                    {
                        try
                        {
                            if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(bat)).TotalMinutes >= 10)
                                File.Delete(bat);
                        }
                        catch { }
                    }
                }
            }
            catch { }

            try
            {
                // 快速原地重启时旧进程可能尚未完全释放 .old / .failed 句柄，延迟补清一次
                if (File.Exists(oldFile) || File.Exists(failedFile))
                {
                    return Task.Run(async () =>
                    {
                        try
                        {
                            if (delayAsync != null)
                                await delayAsync(delayedRetryMs).ConfigureAwait(false);
                            else if (delayedRetryMs > 0)
                                await Task.Delay(delayedRetryMs).ConfigureAwait(false);
                            TryDeleteFile(oldFile);
                            TryDeleteFile(failedFile);
                        }
                        catch { }
                    });
                }
            }
            catch { }

            return Task.CompletedTask;
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private static void TryDeleteDirectory(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch { }
        }

        private static void EnsureDirectoryWritable(string directory)
        {
            string probePath = Path.Combine(directory, $".olock_write_probe_{Guid.NewGuid():N}");
            using (File.Create(probePath, 1, FileOptions.DeleteOnClose))
            {
            }
        }

        // 带单次读取空闲超时与总传输时长上限的流式拷贝：网络假死抛 TimeoutException，用户主动取消保留 OperationCanceledException
        internal static async Task CopyStreamWithTimeoutsAsync(
            Stream source,
            Stream destination,
            long totalBytes,
            TimeSpan idleReadTimeout,
            TimeSpan overallTimeout,
            IProgress<UpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default,
            Func<long>? clockMs = null)
        {
            var getNowMs = clockMs ?? (() => Environment.TickCount64);
            using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            overallCts.CancelAfter(overallTimeout);

            using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);

            byte[] buffer = new byte[65536];
            long received = 0;
            bool hasReported = false;
            long lastReportTick = 0;
            long lastReportedBytes = -1;
            int lastReportedPct = -1;

            try
            {
                while (true)
                {
                    idleCts.CancelAfter(idleReadTimeout);
                    int read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), idleCts.Token).ConfigureAwait(false);
                    if (read <= 0)
                        break;

                    idleCts.CancelAfter(idleReadTimeout);
                    await destination.WriteAsync(buffer.AsMemory(0, read), idleCts.Token).ConfigureAwait(false);
                    received += read;

                    if (progress != null)
                    {
                        var current = new UpdateDownloadProgress(received, totalBytes);
                        long nowTick = getNowMs();
                        bool isFinal = totalBytes > 0 && received >= totalBytes;
                        bool shouldReport = isFinal
                            || !hasReported
                            || (nowTick - lastReportTick >= 100 && (totalBytes <= 0 || current.Percentage != lastReportedPct || nowTick - lastReportTick >= 250));
                        if (shouldReport)
                        {
                            progress.Report(current);
                            hasReported = true;
                            lastReportTick = nowTick;
                            lastReportedBytes = received;
                            lastReportedPct = current.Percentage;
                        }
                    }
                }
                idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (overallCts.IsCancellationRequested)
                    throw new TimeoutException($"Download exceeded maximum transfer time ({Math.Max(1, (int)overallTimeout.TotalSeconds)}s).");
                throw new TimeoutException($"Download stalled (no data received for {Math.Max(1, (int)idleReadTimeout.TotalSeconds)}s).");
            }

            if (progress != null && received > 0 && lastReportedBytes != received)
                progress.Report(new UpdateDownloadProgress(received, totalBytes));

            if (totalBytes > 0 && received != totalBytes)
                throw new IOException($"Incomplete download ({received} / {totalBytes} bytes).");
        }

        // 流式下载对应压缩包、解压校验，并在原路径原子替换后切回 UI 线程重启新实例
        // 下载、解压与磁盘替换均在后台线程 (Task.Run + ConfigureAwait(false)) 执行，绝不阻塞 UI 消息泵
        internal static async Task DownloadAndApplyUpdateAsync(
            UpdateCheckResult release,
            IProgress<UpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default,
            Func<bool>? tryEnterApplyPhase = null)
        {
            bool acquiredUpdateActivity = false;
            string? stagingDir = null;

            try
            {
                if (string.IsNullOrWhiteSpace(release.DownloadUrl) ||
                    !release.DownloadUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("No valid HTTPS download asset found for this release.");
                }

                if (PendingManualRecovery)
                    throw new InvalidOperationException("Previous update rollback did not complete; original backup (.old) is preserved. Please restore it or download manually from the release page.");

                cancellationToken.ThrowIfCancellationRequested();
                if (!TryBeginUpdateActivity())
                    throw new OperationCanceledException(cancellationToken);
                acquiredUpdateActivity = true;

                string? currentExePath = GetCurrentExecutablePath();
                if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
                    throw new InvalidOperationException("Cannot determine current executable path.");

                string exeDir = Path.GetDirectoryName(currentExePath)
                    ?? throw new InvalidOperationException("Cannot determine executable directory.");

                // 下载阶段脱离 UI 线程，避免大包传输阻塞界面或拖拽窗口导致误超时
                stagingDir = Path.Combine(exeDir, $".olock_update_{Guid.NewGuid():N}");
                string localStagingDir = stagingDir;
                string zipPath = await Task.Run(async () =>
                {
                    // 下载前先验证目录可写，避免无权限目录下白下载几十 MB
                    EnsureDirectoryWritable(exeDir);
                    Directory.CreateDirectory(localStagingDir);

                    string downloadedZip = Path.Combine(localStagingDir, release.AssetName ?? "update.zip");
                    LogInfo("Update", $"Downloading update from {release.DownloadUrl} to {downloadedZip}");

                    using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    headerCts.CancelAfter(DownloadIdleReadTimeout);

                    HttpResponseMessage response;
                    try
                    {
                        response = await downloadHttpClient.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, headerCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException($"Timed out waiting for download server response ({(int)DownloadIdleReadTimeout.TotalSeconds}s).");
                    }

                    using (response)
                    {
                        response.EnsureSuccessStatusCode();
                        long totalBytes = response.Content.Headers.ContentLength ?? release.AssetSize;

                        Stream netStream;
                        try
                        {
                            netStream = await response.Content.ReadAsStreamAsync(headerCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            throw new TimeoutException($"Timed out opening download stream ({(int)DownloadIdleReadTimeout.TotalSeconds}s).");
                        }

                        await using (netStream)
                        await using (var fileStream = new FileStream(downloadedZip, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                        {
                            await CopyStreamWithTimeoutsAsync(
                                netStream,
                                fileStream,
                                totalBytes,
                                DownloadIdleReadTimeout,
                                DownloadOverallTimeout,
                                progress,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }

                    return downloadedZip;
                }, cancellationToken);

                await ApplyDownloadedZipAsync(zipPath, currentExePath, localStagingDir, cancellationToken, tryEnterApplyPhase);
            }
            finally
            {
                // ApplyDownloadedZipAsync 已 await 完成或提前中止，此处幂等兜底清理暂存目录，杜绝残留
                TryDeleteDirectory(stagingDir);
                if (acquiredUpdateActivity)
                    EndUpdateActivity();
            }
        }

        // 解压校验已下载的更新包、原路径替换并拉起新版（失败时自动回滚并保护 .old 备份）
        internal static async Task ApplyDownloadedZipAsync(
            string zipPath,
            string currentExePath,
            string stagingDir,
            CancellationToken cancellationToken = default,
            Func<bool>? tryEnterApplyPhase = null)
        {
            bool acquiredUpdateActivity = false;
            int acquiredLocalApplyPhase = 0;
            bool stagingCleaned = false;

            try
            {
                if (PendingManualRecovery)
                    throw new InvalidOperationException($"Previous update rollback did not complete; backup '{currentExePath}.old' is preserved. Please restore it or download manually from the release page.");

                cancellationToken.ThrowIfCancellationRequested();
                if (!TryBeginUpdateActivity())
                    throw new OperationCanceledException(cancellationToken);
                acquiredUpdateActivity = true;

                (bool swappedInPlace, string oldExePath) = await Task.Run(() =>
                {
                    // 解压前再次检查取消，避免下载刚完成时用户已关窗/取消仍继续操作磁盘
                    cancellationToken.ThrowIfCancellationRequested();

                    string extractDir = Path.Combine(stagingDir, "extracted");
                    zipExtractor(zipPath, extractDir);

                    string targetFileName = Path.GetFileName(currentExePath);
                    string[] candidates = Directory.GetFiles(extractDir, "*.exe", SearchOption.AllDirectories);
                    string? newExePath = candidates.FirstOrDefault(p => string.Equals(Path.GetFileName(p), targetFileName, StringComparison.OrdinalIgnoreCase))
                        ?? candidates.FirstOrDefault(p => string.Equals(Path.GetFileName(p), "OLock.exe", StringComparison.OrdinalIgnoreCase))
                        ?? candidates.FirstOrDefault();

                    if (string.IsNullOrEmpty(newExePath) || !IsValidPeExecutable(newExePath))
                        throw new InvalidDataException("Extracted package does not contain a valid OLock executable.");

                    // 进入不可逆替换阶段前最后一次原子检查取消/关窗闸门与进程生命周期状态
                    cancellationToken.ThrowIfCancellationRequested();
                    if (tryEnterApplyPhase != null && !tryEnterApplyPhase())
                        throw new OperationCanceledException(cancellationToken);

                    // 无论外部是否传入 tryEnterApplyPhase，都由替换操作本身成对持有一次 activeApplyCount，
                    // 防止窗体在非 UserClosing 路径被提前 Dispose 后引用计数归零导致并发 TryBeginUserShutdown 放行退出
                    if (!TryEnterUpdateApplyPhase())
                        throw new OperationCanceledException(cancellationToken);
                    Volatile.Write(ref acquiredLocalApplyPhase, 1);

                    if (LifecycleState != ProcessLifecycleState.Updating || IsShuttingDown)
                        throw new OperationCanceledException(cancellationToken);

                    // 优先采用 Windows NTFS 原地重命名替换（无需外部脚本，保留原路径与托盘配置）
                    string oldPath = currentExePath + ".old";
                    TryDeleteFile(oldPath);

                    bool inPlace = false;
                    bool movedOriginalToOld = false;
                    bool rollbackFailed = false;
                    try
                    {
                        fileMover(currentExePath, oldPath);
                        movedOriginalToOld = true;
                        try
                        {
                            fileMover(newExePath, currentExePath);
                            inPlace = true;
                        }
                        catch (Exception moveNewEx)
                        {
                            // 移入新文件失败时立即回滚原可执行文件，保证目录始终可启动
                            Exception? rollbackEx = null;
                            bool restoredOriginal = false;
                            if (File.Exists(oldPath))
                            {
                                try
                                {
                                    if (File.Exists(currentExePath))
                                    {
                                        string failedPath = currentExePath + ".failed";
                                        TryDeleteFile(failedPath);
                                        fileMover(currentExePath, failedPath);
                                        fileMover(oldPath, currentExePath);
                                        TryDeleteFile(failedPath);
                                    }
                                    else
                                    {
                                        fileMover(oldPath, currentExePath);
                                    }
                                    restoredOriginal = File.Exists(currentExePath);
                                }
                                catch (Exception ex)
                                {
                                    rollbackEx = ex;
                                    LogError("Update", $"Failed to rollback original executable from '{oldPath}' to '{currentExePath}': {Describe(ex)}");
                                }
                            }
                            else
                            {
                                LogError("Update", $"Rollback failed during in-place replace: expected backup '{oldPath}' no longer exists");
                            }

                            if (movedOriginalToOld && (rollbackEx != null || !restoredOriginal || !File.Exists(currentExePath)))
                            {
                                pendingManualRecovery = true;
                                rollbackFailed = true;
                                string backupHint = File.Exists(oldPath)
                                    ? $"Original backup is preserved at '{oldPath}'."
                                    : $"Expected backup '{oldPath}' was missing.";
                                throw new IOException(
                                    $"In-place executable replacement failed ({moveNewEx.Message}) and automatic rollback failed. {backupHint}",
                                    rollbackEx ?? moveNewEx);
                            }

                            throw;
                        }
                    }
                    catch (Exception ex) when (!rollbackFailed && (ex is IOException || ex is UnauthorizedAccessException))
                    {
                        LogInfo("Update", $"In-place rename blocked ({ex.Message}), falling back to helper script");
                    }

                    if (inPlace)
                    {
                        TryDeleteDirectory(stagingDir);
                        return (true, oldPath);
                    }

                    // 兜底路径：若运行中重命名被安全软件拦截，暂存为 .new 并拉起隐藏 cmd 等待当前进程退出后覆盖
                    string pendingExePath = currentExePath + ".new";
                    File.Copy(newExePath, pendingExePath, overwrite: true);
                    TryDeleteDirectory(stagingDir);

                    fallbackUpdaterLauncher(pendingExePath, currentExePath);
                    return (false, oldPath);
                }, cancellationToken);
                stagingCleaned = true;

                // 回到调用方（UI）线程执行退出与重启，保证 Mutex 释放与 WinForms 生命周期线程亲和
                if (swappedInPlace)
                {
                    try
                    {
                        RestartIntoUpdatedExecutable(currentExePath);
                    }
                    catch (Exception restartEx)
                    {
                        if (!TryRollbackExecutable(currentExePath, oldExePath))
                        {
                            pendingManualRecovery = true;
                            string backupHint = File.Exists(oldExePath)
                                ? $"Original backup is preserved at '{oldExePath}'."
                                : $"Expected backup '{oldExePath}' was missing.";
                            throw new IOException(
                                $"Updated executable failed to start ({restartEx.Message}) and automatic rollback failed. {backupHint}",
                                restartEx);
                        }
                        throw;
                    }
                    return;
                }

                ExitForExternalUpdater();
            }
            finally
            {
                if (!stagingCleaned)
                    TryDeleteDirectory(stagingDir);
                if (Interlocked.Exchange(ref acquiredLocalApplyPhase, 0) == 1)
                    ExitUpdateApplyPhase();
                if (acquiredUpdateActivity)
                    EndUpdateActivity();
            }
        }

        // 仅在已完成原地替换后调用：若 .old 备份意外缺失，必须返回 false 以防调用方误判为回滚成功
        internal static bool TryRollbackExecutable(string targetExePath, string backupOldPath)
        {
            try
            {
                if (!File.Exists(backupOldPath))
                {
                    LogError("Update", $"Rollback failed: expected backup '{backupOldPath}' no longer exists");
                    return false;
                }

                string failedPath = targetExePath + ".failed";
                TryDeleteFile(failedPath);
                if (File.Exists(targetExePath))
                    File.Move(targetExePath, failedPath);
                File.Move(backupOldPath, targetExePath);
                TryDeleteFile(failedPath);
                LogInfo("Update", $"Rolled back original executable to {targetExePath} after restart failure");
                return true;
            }
            catch (Exception ex)
            {
                LogError("Update", $"Failed to rollback executable after restart failure: {Describe(ex)}");
                return false;
            }
        }

        internal static ProcessStartInfo CreateFallbackUpdaterStartInfo(
            string pendingExePath,
            string targetExePath,
            out string batFilePath)
        {
            string workDir = Path.GetDirectoryName(targetExePath) ?? AppContext.BaseDirectory;
            string tempDir = Path.GetTempPath();
            batFilePath = Path.Combine(tempDir, $"olock_updater_{Guid.NewGuid():N}.bat");

            // 纯 ASCII 临时批处理 + 进程环境变量传参：彻底规避中文路径编码错乱及 & ^ ( ) % 等特殊字符转义风险
            const string scriptContent =
                "@echo off\r\n" +
                "set /a tries=0\r\n" +
                ":retry\r\n" +
                "set /a tries+=1\r\n" +
                "ping 127.0.0.1 -n %OLOCK_PING_COUNT% >nul\r\n" +
                "move /Y \"%OLOCK_PENDING_EXE%\" \"%OLOCK_TARGET_EXE%\" >nul 2>nul\r\n" +
                "if not errorlevel 1 goto launch\r\n" +
                "if %tries% LSS 30 goto retry\r\n" +
                "del /F /Q \"%~f0\" >nul 2>nul & exit 1\r\n" +
                ":launch\r\n" +
                "if not \"%OLOCK_SKIP_LAUNCH%\"==\"1\" start \"\" /D \"%OLOCK_WORK_DIR%\" \"%OLOCK_TARGET_EXE%\" --updated\r\n" +
                "del /F /Q \"%~f0\" >nul 2>nul & exit 0\r\n";

            File.WriteAllText(batFilePath, scriptContent, System.Text.Encoding.ASCII);

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/D /S /C \"\"{batFilePath}\"\"",
                WorkingDirectory = tempDir,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                UseShellExecute = false
            };
            psi.Environment["OLOCK_PENDING_EXE"] = pendingExePath;
            psi.Environment["OLOCK_TARGET_EXE"] = targetExePath;
            psi.Environment["OLOCK_WORK_DIR"] = workDir;
            psi.Environment["OLOCK_PING_COUNT"] = "2";
            return psi;
        }

        private static void LaunchFallbackUpdaterScript(string pendingExePath, string targetExePath)
        {
            var psi = CreateFallbackUpdaterStartInfo(pendingExePath, targetExePath, out string batFilePath);
            try
            {
                using var proc = Process.Start(psi);
                if (proc == null)
                    throw new InvalidOperationException("Failed to start fallback updater script.");
            }
            catch
            {
                TryDeleteFile(batFilePath);
                TryDeleteFile(pendingExePath);
                throw;
            }
        }
    }
}
