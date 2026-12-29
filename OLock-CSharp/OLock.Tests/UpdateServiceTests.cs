using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OLock;

namespace OLock.Tests
{
    // 版本解析比较、GitHub Release JSON 选包解析与 PE 头校验的单元测试
    [Collection("GlobalState")]
    public class UpdateServiceTests
    {
        [Theory]
        [InlineData("1.4.1", 1, 4, 1, 0)]
        [InlineData("v1.4.1", 1, 4, 1, 0)]
        [InlineData("V1.5.0", 1, 5, 0, 0)]
        [InlineData("1.5", 1, 5, 0, 0)]
        [InlineData("1.4.1+0ec04c8", 1, 4, 1, 0)]
        [InlineData("v2.0.0-beta.1", 2, 0, 0, 0)]
        public void TryParseVersion_NormalizesValidVersions(string raw, int major, int minor, int build, int rev)
        {
            Assert.True(UpdateService.TryParseVersion(raw, out Version v));
            Assert.Equal(new Version(major, minor, build, rev), v);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("not-a-version")]
        [InlineData("v")]
        public void TryParseVersion_RejectsInvalidStrings(string raw)
        {
            Assert.False(UpdateService.TryParseVersion(raw, out _));
        }

        [Theory]
        [InlineData("1.4.1", "v1.4.2", true)]
        [InlineData("1.4.1+abc", "v1.5.0", true)]
        [InlineData("1.4.0", "v1.4", false)]   // 归一化后相等，不算新版本
        [InlineData("1.4.1", "v1.4.1", false)]
        [InlineData("1.5.0", "v1.4.9", false)]
        public void IsNewerVersion_ComparesNormalizedVersions(string current, string latest, bool expected)
        {
            Assert.Equal(expected, UpdateService.IsNewerVersion(current, latest));
        }

        [Fact]
        public void ParseLatestReleaseJson_SelectsMatchingLiteAssetWhenNewer()
        {
            string json = """
            {
              "tag_name": "v1.5.0",
              "html_url": "https://github.com/sLingli/O-Lock/releases/tag/v1.5.0",
              "body": "- feat: check for updates",
              "assets": [
                {
                  "name": "O-Lock-Full.zip",
                  "size": 63000000,
                  "browser_download_url": "https://github.com/sLingli/O-Lock/releases/download/v1.5.0/O-Lock-Full.zip"
                },
                {
                  "name": "O-Lock-Lite.zip",
                  "size": 170000,
                  "browser_download_url": "https://github.com/sLingli/O-Lock/releases/download/v1.5.0/O-Lock-Lite.zip"
                }
              ]
            }
            """;

            var res = UpdateService.ParseLatestReleaseJson(json, "1.4.1", "Lite");

            Assert.Equal("UpdateAvailable", res.Status.ToString());
            Assert.Equal("1.5.0", res.LatestVersion);
            Assert.Equal("O-Lock-Lite.zip", res.AssetName);
            Assert.Equal(170000, res.AssetSize);
            Assert.Contains("O-Lock-Lite.zip", res.DownloadUrl);
            Assert.Contains("check for updates", res.ReleaseNotes);
        }

        [Fact]
        public void ParseLatestReleaseJson_SelectsMatchingFullAsset()
        {
            string json = """
            {
              "tag_name": "v1.5.0",
              "html_url": "https://github.com/sLingli/O-Lock/releases/tag/v1.5.0",
              "body": "notes",
              "assets": [
                {
                  "name": "O-Lock-Lite.zip",
                  "size": 170000,
                  "browser_download_url": "https://github.com/sLingli/O-Lock/releases/download/v1.5.0/O-Lock-Lite.zip"
                },
                {
                  "name": "O-Lock-Full.zip",
                  "size": 63000000,
                  "browser_download_url": "https://github.com/sLingli/O-Lock/releases/download/v1.5.0/O-Lock-Full.zip"
                }
              ]
            }
            """;

            var res = UpdateService.ParseLatestReleaseJson(json, "1.4.1", "Full");

            Assert.Equal("UpdateAvailable", res.Status.ToString());
            Assert.Equal("O-Lock-Full.zip", res.AssetName);
            Assert.Equal(63000000, res.AssetSize);
        }

        [Theory]
        [InlineData("Full", "O-Lock-Lite.zip")]
        [InlineData("Lite", "O-Lock-Full.zip")]
        [InlineData("Full", "Source-code.zip")]
        [InlineData("Lite", "Symbols.zip")]
        public void ParseLatestReleaseJson_DoesNotCrossFallbackToWrongVariantOrUnrelatedZip(string currentVariant, string uploadedZipName)
        {
            string json = $$"""
            {
              "tag_name": "v1.6.0",
              "html_url": "https://github.com/sLingli/O-Lock/releases/tag/v1.6.0",
              "body": "notes",
              "assets": [
                {
                  "name": "{{uploadedZipName}}",
                  "size": 170000,
                  "browser_download_url": "https://github.com/sLingli/O-Lock/releases/download/v1.6.0/{{uploadedZipName}}"
                }
              ]
            }
            """;

            var res = UpdateService.ParseLatestReleaseJson(json, "1.5.0", currentVariant);

            Assert.Equal("UpdateAvailable", res.Status.ToString());
            Assert.Null(res.AssetName);
            Assert.Null(res.DownloadUrl);
            Assert.Equal(0, res.AssetSize);
        }

        [Fact]
        public void ParseLatestReleaseJson_SameOrOlderVersion_ReportsUpToDate()
        {
            string json = """
            {
              "tag_name": "v1.4.1",
              "html_url": "https://github.com/sLingli/O-Lock/releases/tag/v1.4.1",
              "body": "",
              "assets": []
            }
            """;

            var res = UpdateService.ParseLatestReleaseJson(json, "1.4.1", "Lite");

            Assert.Equal("UpToDate", res.Status.ToString());
            Assert.Equal("1.4.1", res.LatestVersion);
        }

        [Fact]
        public void ParseLatestReleaseJson_RejectsNonHttpsAssetUrl()
        {
            string json = """
            {
              "tag_name": "v1.5.0",
              "html_url": "http://insecure.example.com/release",
              "body": "",
              "assets": [
                {
                  "name": "O-Lock-Lite.zip",
                  "size": 170000,
                  "browser_download_url": "http://insecure.example.com/O-Lock-Lite.zip"
                }
              ]
            }
            """;

            var res = UpdateService.ParseLatestReleaseJson(json, "1.4.1", "Lite");

            Assert.Equal("UpdateAvailable", res.Status.ToString());
            Assert.Null(res.DownloadUrl);
            Assert.Equal(UpdateService.ReleasesPageUrl, res.HtmlUrl);
        }

        [Fact]
        public void ParseLatestReleaseJson_InvalidJson_ReportsFailed()
        {
            var res = UpdateService.ParseLatestReleaseJson("{broken", "1.4.1", "Lite");
            Assert.Equal("Failed", res.Status.ToString());
            Assert.False(string.IsNullOrEmpty(res.ErrorMessage));
        }

        [Fact]
        public void IsValidPeExecutable_ChecksSizeAndMzHeader()
        {
            string tempFile = Path.Combine(Path.GetTempPath(), $"olock_pe_test_{Guid.NewGuid():N}.exe");
            try
            {
                // 过小文件应拒绝
                File.WriteAllBytes(tempFile, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
                Assert.False(UpdateService.IsValidPeExecutable(tempFile));

                // 足够大且带 MZ 头应通过
                byte[] validBuf = new byte[60 * 1024];
                validBuf[0] = 0x4D; // 'M'
                validBuf[1] = 0x5A; // 'Z'
                File.WriteAllBytes(tempFile, validBuf);
                Assert.True(UpdateService.IsValidPeExecutable(tempFile));

                // 足够大但非 MZ 头应拒绝
                validBuf[0] = 0x50; // 'P' (例如 ZIP 头 PK)
                validBuf[1] = 0x4B;
                File.WriteAllBytes(tempFile, validBuf);
                Assert.False(UpdateService.IsValidPeExecutable(tempFile));
            }
            finally
            {
                if (File.Exists(tempFile))
                    File.Delete(tempFile);
            }
        }

        [Theory]
        [InlineData("en")]
        [InlineData("zh-Hans")]
        [InlineData("zh-Hant")]
        public void UpdateLocalizationKeys_AreDefinedAndFormattableInAllLanguages(string lang)
        {
            string prev = Localization.currentLang;
            try
            {
                Localization.currentLang = lang;
                string[] plainKeys =
                {
                    "settings_check_updates",
                    "tray_check_update",
                    "update_title",
                    "update_checking",
                    "update_up_to_date",
                    "update_notes_label",
                    "update_notes_empty",
                    "update_applying",
                    "update_cancelled",
                    "update_manual_recovery_locked",
                    "update_btn_install",
                    "update_btn_recheck",
                    "update_btn_cancel",
                    "update_btn_open_page",
                    "update_btn_close"
                };

                foreach (string key in plainKeys)
                {
                    string val = Localization.Tr(key);
                    Assert.NotEqual(key, val);
                    Assert.False(string.IsNullOrWhiteSpace(val));
                }

                Assert.Contains("1.5.0", Localization.Tr("tray_check_update_new", "1.5.0"));
                Assert.Contains("OLock", Localization.Tr("tray_update_balloon_title", "OLock"));
                Assert.Contains("1.5.0", Localization.Tr("tray_update_balloon_text", "1.5.0"));
                Assert.Contains("Lite", Localization.Tr("update_current_version", "1.4.1", "Lite"));
                Assert.Contains("v1.5.0", Localization.Tr("update_latest_version", "v1.5.0"));
                Assert.Contains("1.5.0", Localization.Tr("update_available", "1.5.0", "O-Lock-Lite.zip"));
                Assert.Contains("1.5.0", Localization.Tr("update_available_no_asset", "1.5.0"));
                Assert.Contains("403", Localization.Tr("update_failed", "HTTP 403"));
                Assert.Contains("50%", Localization.Tr("update_downloading", "O-Lock-Lite.zip", "50%"));
                Assert.Contains("disk full", Localization.Tr("update_apply_failed", "disk full"));
            }
            finally
            {
                Localization.currentLang = prev;
            }
        }

        [Fact]
        public void NotifyUpdateAvailable_WhenTrayNotInitializedOrHidden_DoesNotThrow()
        {
            var result = new UpdateCheckResult
            {
                Status = UpdateCheckStatus.UpdateAvailable,
                CurrentVersion = "1.4.1",
                LatestVersion = "1.5.0"
            };

            TrayUI.HideTrayIcon();
            var ex = Record.Exception(() => TrayUI.NotifyUpdateAvailable(result));
            Assert.Null(ex);
        }

        [Fact]
        public async Task CopyStreamWithTimeoutsAsync_WhenStreamStalls_ThrowsTimeoutException()
        {
            using var stalledSource = new StalledReadStream();
            using var dest = new MemoryStream();

            await Assert.ThrowsAsync<TimeoutException>(() =>
                UpdateService.CopyStreamWithTimeoutsAsync(
                    stalledSource,
                    dest,
                    totalBytes: 1024,
                    idleReadTimeout: TimeSpan.FromMilliseconds(60),
                    overallTimeout: TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public async Task CopyStreamWithTimeoutsAsync_WhenCallerCancels_ThrowsOperationCanceledException()
        {
            using var stalledSource = new StalledReadStream();
            using var dest = new MemoryStream();
            using var userCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));

            var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                UpdateService.CopyStreamWithTimeoutsAsync(
                    stalledSource,
                    dest,
                    totalBytes: 1024,
                    idleReadTimeout: TimeSpan.FromSeconds(10),
                    overallTimeout: TimeSpan.FromSeconds(30),
                    cancellationToken: userCts.Token));

            Assert.IsNotType<TimeoutException>(ex);
        }

        [Fact]
        public async Task FallbackUpdaterScript_HandlesSpecialCharsAndUnicodePaths()
        {
            string trickyDir = Path.Combine(Path.GetTempPath(), $"olock_test & (中文) ^100%_{Guid.NewGuid():N}");
            Directory.CreateDirectory(trickyDir);
            string targetPath = Path.Combine(trickyDir, "OLock.exe");
            string pendingPath = targetPath + ".new";
            string? batPath = null;

            try
            {
                await File.WriteAllTextAsync(targetPath, "old-version");
                await File.WriteAllTextAsync(pendingPath, "new-version-1.5.0");

                var psi = UpdateService.CreateFallbackUpdaterStartInfo(pendingPath, targetPath, out batPath);
                Assert.True(File.Exists(batPath));

                // 测试模式下跳过拉起 GUI 进程并缩短等待间隔，真实跑完 cmd.exe 替换与自清理流程
                psi.Environment["OLOCK_SKIP_LAUNCH"] = "1";
                psi.Environment["OLOCK_PING_COUNT"] = "1";

                using var proc = Process.Start(psi);
                Assert.NotNull(proc);
                await proc!.WaitForExitAsync();

                Assert.Equal(0, proc.ExitCode);
                Assert.False(File.Exists(pendingPath));
                Assert.Equal("new-version-1.5.0", await File.ReadAllTextAsync(targetPath));
                Assert.False(File.Exists(batPath));
            }
            finally
            {
                try { if (batPath != null && File.Exists(batPath)) File.Delete(batPath); } catch { }
                try { Directory.Delete(trickyDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task CopyStreamWithTimeoutsAsync_ThrottlesProgressWithClockAndCatchesFinalBytes()
        {
            // 1. 已知总大小：8 块各 64 KB，前 3 块间隔 <100ms 应被节流，第 4 块跨越 120ms 应汇报，第 8 块到达 100% 必汇报
            const int chunkSize = 64 * 1024;
            long[] chunkTimeSteps = { 1000, 1020, 1040, 1130, 1150, 1410, 1430, 1440 };
            int stepIndex = 0;
            long fakeNow = 1000;
            using (var source = new SteppingChunkStream(chunkSize, chunkTimeSteps.Length, () => fakeNow = chunkTimeSteps[stepIndex++]))
            using (var dest = new MemoryStream())
            {
                var reports = new System.Collections.Generic.List<UpdateDownloadProgress>();
                await UpdateService.CopyStreamWithTimeoutsAsync(
                    source,
                    dest,
                    totalBytes: chunkSize * chunkTimeSteps.Length,
                    idleReadTimeout: TimeSpan.FromSeconds(5),
                    overallTimeout: TimeSpan.FromSeconds(10),
                    progress: new SyncProgress<UpdateDownloadProgress>(reports.Add),
                    clockMs: () => fakeNow);

                Assert.Equal(chunkSize * chunkTimeSteps.Length, dest.Length);
                // 预期汇报点：chunk1(首块)、chunk4(>=100ms)、chunk6(>=250ms)、chunk8(终块100%)
                Assert.Equal(4, reports.Count);
                Assert.Equal(100, reports[^1].Percentage);
                Assert.Equal(chunkSize * chunkTimeSteps.Length, reports[^1].BytesReceived);
            }

            // 2. 未知总大小 (totalBytes=0)：最后一块距离上次汇报 <100ms，验证循环外补报分支确保最终字节数送达
            long[] unknownSteps = { 2000, 2020, 2040 };
            int idx2 = 0;
            long now2 = 2000;
            using (var source2 = new SteppingChunkStream(chunkSize, unknownSteps.Length, () => now2 = unknownSteps[idx2++]))
            using (var dest2 = new MemoryStream())
            {
                var reports2 = new System.Collections.Generic.List<UpdateDownloadProgress>();
                await UpdateService.CopyStreamWithTimeoutsAsync(
                    source2,
                    dest2,
                    totalBytes: 0,
                    idleReadTimeout: TimeSpan.FromSeconds(5),
                    overallTimeout: TimeSpan.FromSeconds(10),
                    progress: new SyncProgress<UpdateDownloadProgress>(reports2.Add),
                    clockMs: () => now2);

                Assert.Equal(2, reports2.Count); // 首块汇报 + 循环外终值补报
                Assert.Equal(chunkSize * unknownSteps.Length, reports2[^1].BytesReceived);
            }
        }

        [Fact]
        public async Task CheckForUpdateAsync_WhenCancelledByCaller_LogsDebugWithoutError()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_update_cancel_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            try
            {
                var cfg = AppConfig.CreateDefault();
                cfg.LogVerbose = true; // 开启详细日志以验证真正写入了 DEBUG 而非静默空文件
                Program.config = cfg;

                using var cts = new CancellationTokenSource();
                cts.Cancel();

                var result = await UpdateService.CheckForUpdateAsync(cts.Token);
                Assert.Equal(UpdateCheckStatus.Failed, result.Status);
                Assert.Equal("Cancelled.", result.ErrorMessage);

                string[] logLines = Logging.ReadLogSnapshotLines();
                Assert.Contains(logLines, l => l.Contains("DEBUG:") && l.Contains("cancelled"));
                Assert.DoesNotContain(logLines, l => l.Contains("ERROR:"));
            }
            finally
            {
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void RestartIntoUpdatedExecutable_WhenProcessStartFails_PreservesMonitorAndTryRollbackRestoresExe()
        {
            var prevStarter = Program.processStarter;
            var prevTimer = Program.monitorTimer;
            using var testTimer = new System.Windows.Forms.Timer();
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_rollback_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            string oldExe = targetExe + ".old";
            try
            {
                Program.ResetLifecycleStateForTest();
                Program.monitorTimer = testTimer;
                testTimer.Start();

                Program.processStarter = _ => throw new System.ComponentModel.Win32Exception("Blocked by antivirus");

                Assert.Throws<System.ComponentModel.Win32Exception>(() =>
                    Program.RestartIntoUpdatedExecutable(targetExe));

                // 拉起失败时旧进程托盘/监控/关闭标志绝不能被破坏
                Assert.False(Program.IsShuttingDown);
                Assert.Same(testTimer, Program.monitorTimer);
                Assert.True(testTimer.Enabled);

                // 验证回滚函数可将 .old 原可执行文件安全恢复回原路径
                File.WriteAllText(targetExe, "blocked-new-exe");
                File.WriteAllText(oldExe, "working-old-exe");
                Assert.True(UpdateService.TryRollbackExecutable(targetExe, oldExe));

                Assert.Equal("working-old-exe", File.ReadAllText(targetExe));
                Assert.False(File.Exists(oldExe));
                Assert.False(File.Exists(targetExe + ".failed"));
            }
            finally
            {
                Program.processStarter = prevStarter;
                Program.ResetLifecycleStateForTest();
                testTimer.Stop();
                Program.monitorTimer = prevTimer;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task ApplyDownloadedZipAsync_NullStartAndImmediateCrash_RollsBackAndPreservesTrayAndMonitor()
        {
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            var prevTimer = Program.monitorTimer;
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            using var testTimer = new System.Windows.Forms.Timer();
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_apply_e2e_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            byte[] originalPe = CreateFakePeBytes(0x11);
            byte[] updatedPe = CreateFakePeBytes(0x22);
            try
            {
                UpdateService.ResetRecoveryStateForTest();
                Program.ResetLifecycleStateForTest();
                Program.exitForUpdateAction = () => { }; // 防止极端高负载超时误杀 testhost
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.monitorTimer = testTimer;
                testTimer.Start();
                TrayUI.InitTrayIcon();

                await File.WriteAllBytesAsync(targetExe, originalPe);

                // 场景 1: processStarter 返回 null -> 应抛异常、保持托盘与监控存活并自动回滚回原 PE
                string staging1 = Path.Combine(tempDir, ".olock_update_case1");
                string zip1 = CreateZipWithExe(staging1, updatedPe);
                Program.processStarter = _ => null;

                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zip1, targetExe, staging1));

                Assert.False(Program.IsShuttingDown);
                Assert.True(testTimer.Enabled);
                Assert.NotNull(TrayUI.TrayIconForTest);
                Assert.True(TrayUI.TrayIconForTest!.Visible);
                Assert.Equal(originalPe, await File.ReadAllBytesAsync(targetExe));
                Assert.False(File.Exists(targetExe + ".old"));
                Assert.False(UpdateService.PendingManualRecovery);

                // 场景 2: 新版拉起后在探测期内瞬时崩溃退出 (cmd /c exit 1) -> 应拦截并回滚（2000ms 上限防高负载抖动，正常 ~30ms 即返回）
                string staging2 = Path.Combine(tempDir, ".olock_update_case2");
                string zip2 = CreateZipWithExe(staging2, updatedPe);
                Program.updatedProcessStabilityProbeMs = 2000;
                Program.processStarter = _ => Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/D /C exit 1",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });

                var crashEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zip2, targetExe, staging2));
                Assert.Contains("exited immediately", crashEx.Message);
                Assert.False(Program.IsShuttingDown);
                Assert.True(testTimer.Enabled);
                Assert.NotNull(TrayUI.TrayIconForTest);
                Assert.True(TrayUI.TrayIconForTest!.Visible);
                Assert.Equal(originalPe, await File.ReadAllBytesAsync(targetExe));
                Assert.False(UpdateService.PendingManualRecovery);
            }
            finally
            {
                UpdateService.ResetRecoveryStateForTest();
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
                TrayUI.DisposeTrayIcon();
                testTimer.Stop();
                Program.monitorTimer = prevTimer;
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task ApplyDownloadedZipAsync_WhenRollbackFails_SetsPendingRecoveryAndProtectsOldBackup()
        {
            var prevStarter = Program.processStarter;
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_rollback_lock_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            byte[] originalPe = CreateFakePeBytes(0x33);
            byte[] updatedPe = CreateFakePeBytes(0x44);
            FileStream? avLockStream = null;
            try
            {
                UpdateService.ResetRecoveryStateForTest();
                Program.ResetLifecycleStateForTest();
                await File.WriteAllBytesAsync(targetExe, originalPe);

                string staging1 = Path.Combine(tempDir, ".olock_update_lock1");
                string zip1 = CreateZipWithExe(staging1, updatedPe);

                // 模拟杀软在启动瞬间独占锁死新版 targetExe 导致启动与回滚均失败
                Program.processStarter = psi =>
                {
                    avLockStream = new FileStream(psi.FileName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    throw new System.ComponentModel.Win32Exception("Locked by AV");
                };

                var ioEx = await Assert.ThrowsAsync<IOException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zip1, targetExe, staging1));
                Assert.Contains("automatic rollback failed", ioEx.Message);
                Assert.True(UpdateService.PendingManualRecovery);
                Assert.True(File.Exists(targetExe + ".old"));
                Assert.Equal(originalPe, await File.ReadAllBytesAsync(targetExe + ".old"));

                // 释放锁后再次尝试更新必须被 PendingManualRecovery 拒绝，严禁删除/覆写唯一 .old 备份
                avLockStream?.Dispose();
                avLockStream = null;

                string staging2 = Path.Combine(tempDir, ".olock_update_lock2");
                string zip2 = CreateZipWithExe(staging2, updatedPe);
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zip2, targetExe, staging2));

                Assert.Equal(originalPe, await File.ReadAllBytesAsync(targetExe + ".old"));
            }
            finally
            {
                avLockStream?.Dispose();
                UpdateService.ResetRecoveryStateForTest();
                Program.processStarter = prevStarter;
                Program.ResetLifecycleStateForTest();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void UpdateWindow_DuringApplyPhase_BlocksUserCloseAndCancel()
        {
            var prefetched = new UpdateCheckResult
            {
                Status = UpdateCheckStatus.UpdateAvailable,
                CurrentVersion = "1.4.1",
                LatestVersion = "1.5.0",
                AssetName = "O-Lock-Lite.zip",
                DownloadUrl = "https://example.com/O-Lock-Lite.zip",
                ReleaseNotes = "notes"
            };
            using var window = new UpdateWindow(prefetched, activateOnShow: false)
            {
                ShowInTaskbar = false,
                Opacity = 0
            };
            try
            {
                Program.ResetLifecycleStateForTest();
                window.Show();
                Assert.True(window.IsHandleCreated);
                Assert.False(UpdateForm.IsApplyingUpdate);

                // 进入不可逆应用阶段
                Assert.True(window.TryEnterApplyPhaseForTest());
                Assert.True(window.IsApplyingForTest);
                Assert.True(UpdateForm.IsApplyingUpdate);

                // 用户点击 [X] / Alt+F4 (CloseReason.UserClosing) 必须被拦截
                window.Close();
                Assert.False(window.IsDisposed);
                Assert.True(window.IsApplyingForTest);

                // 应用阶段点击取消不得取消状态
                window.SimulateCancelClickForTest();
                Assert.True(window.IsApplyingForTest);

                // 退出应用阶段后可正常关闭
                window.ExitApplyPhaseForTest();
                Assert.False(UpdateForm.IsApplyingUpdate);
                window.Close();
                Assert.True(window.IsDisposed);
            }
            finally
            {
                if (!window.IsDisposed)
                    window.ExitApplyPhaseForTest();
                Assert.False(UpdateForm.IsApplyingUpdate);
                Program.ResetLifecycleStateForTest();
            }
        }

        [Fact]
        public void TryRollbackExecutable_WhenBackupOldMissing_ReturnsFalseAndLogsError()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_missing_old_{Guid.NewGuid():N}.log");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_missing_old_dir_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                string targetExe = Path.Combine(tempDir, "OLock.exe");
                string missingOld = targetExe + ".old";
                File.WriteAllText(targetExe, "new-broken-exe");

                bool ok = UpdateService.TryRollbackExecutable(targetExe, missingOld);
                Assert.False(ok);

                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Contains(lines, l => l.Contains("ERROR:") && l.Contains("no longer exists"));
            }
            finally
            {
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void UpdateWindow_EndToEndInstallFailureAndRecheck_LocksQuitDuringApplyAndDisablesInstallAfterRecoveryLock()
        {
            var prevStarter = Program.processStarter;
            var prevExitAction = Program.exitForUpdateAction;
            var prevTrayExit = TrayUI.exitApplicationAction;
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevSyncCtx = SynchronizationContext.Current;
            string prevLang = Localization.currentLang;
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_ui_e2e_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            byte[] originalPe = CreateFakePeBytes(0x55);
            byte[] updatedPe = CreateFakePeBytes(0x66);
            FileStream? avLockStream = null;
            int trayExitCalls = 0;
            bool applyingDuringRestart = false;
            bool closeBlockedDuringApply = false;
            bool quitBlockedDuringApply = false;
            using var pumpCtx = new PumpableSyncContext();
            try
            {
                File.WriteAllBytes(targetExe, originalPe);
                string staging = Path.Combine(tempDir, ".olock_update_ui");
                string zipPath = CreateZipWithExe(staging, updatedPe);

                SynchronizationContext.SetSynchronizationContext(pumpCtx);
                Localization.currentLang = "en";
                UpdateService.ResetRecoveryStateForTest();
                Program.ResetLifecycleStateForTest();
                Program.exitForUpdateAction = () => { };
                TrayUI.exitApplicationAction = () => trayExitCalls++;
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                TrayUI.InitTrayIcon();

                var prefetched = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.4.1",
                    LatestVersion = "1.5.0",
                    AssetName = "O-Lock-Lite.zip",
                    DownloadUrl = "https://example.com/O-Lock-Lite.zip",
                    ReleaseNotes = "release notes"
                };

                using var window = new UpdateWindow(prefetched, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                window.Show();
                window.RenderCheckResultForTest(prefetched);
                Assert.True(window.IsHandleCreated);
                Assert.True(window.InstallButtonEnabledForTest);

                // 将 UI 安装入口直连真实的 ApplyDownloadedZipAsync，演练真实回调链路
                window.installExecutorForTest = (_, _, token, tryEnterApply) =>
                    UpdateService.ApplyDownloadedZipAsync(zipPath, targetExe, staging, token, tryEnterApply);

                var quitItem = TrayUI.TrayIconForTest!.ContextMenuStrip!.Items
                    .OfType<ToolStripMenuItem>()
                    .First(i => i.Text == Localization.Tr("tray_quit"));

                Program.processStarter = psi =>
                {
                    // 此刻正处于真实进入应用阶段后的重启调用点（UI 线程）：仅记录状态避免 Assert 被上层 catch 吞掉
                    applyingDuringRestart = UpdateForm.IsApplyingUpdate;
                    window.Close();
                    closeBlockedDuringApply = !window.IsDisposed;

                    quitItem.PerformClick();
                    quitBlockedDuringApply = trayExitCalls == 0 && !Program.IsShuttingDown;

                    // 锁死新版 exe 并抛错，使重启与回滚双失败，触发 PendingManualRecovery
                    avLockStream = new FileStream(psi.FileName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    throw new System.ComponentModel.Win32Exception("Locked by AV");
                };

                // 纯托管单线程消息泵驱动 async 延续回到测试线程，零 WindowsFormsSynchronizationContext 跨线程死锁风险
                Task installTask = window.RunInstallForTestAsync();
                pumpCtx.PumpUntil(() => installTask.IsCompleted, timeoutMs: 5000);
                Assert.True(installTask.IsCompleted, "Install flow did not complete within 5s");
                Assert.Equal(TaskStatus.RanToCompletion, installTask.Status);

                Assert.True(applyingDuringRestart);
                Assert.True(closeBlockedDuringApply);
                Assert.True(quitBlockedDuringApply);
                // H4: PumpUntil 尾排空全部延迟队列后再次确认托盘退出确实被拦截（未执行退出回调、未置 ShuttingDown、托盘仍存活）
                Assert.Equal(0, trayExitCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.NotNull(TrayUI.TrayIconForTest);
                Assert.True(UpdateService.PendingManualRecovery);
                Assert.False(UpdateForm.IsApplyingUpdate);
                Assert.False(window.InstallButtonEnabledForTest);

                // 再次刷新检查结果或重开新窗口：安装按钮必须保持禁用并显示手动恢复锁定提示（前后端一致）
                window.RenderCheckResultForTest(prefetched);
                Assert.False(window.InstallButtonEnabledForTest);
                Assert.Equal(Localization.Tr("update_manual_recovery_locked"), window.StatusLabelTextForTest);

                using var reopened = new UpdateWindow(prefetched, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                reopened.Show();
                reopened.RenderCheckResultForTest(prefetched);
                Assert.False(reopened.InstallButtonEnabledForTest);
                Assert.Equal(Localization.Tr("update_manual_recovery_locked"), reopened.StatusLabelTextForTest);

                // M4: PendingManualRecovery 下即使返回 UpToDate 或 Failed 也必须优先展示红色手动恢复警告，不得显示绿色"已是最新"
                var upToDateResult = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpToDate,
                    CurrentVersion = "1.5.0",
                    LatestVersion = "1.5.0"
                };
                reopened.RenderCheckResultForTest(upToDateResult);
                Assert.False(reopened.InstallButtonEnabledForTest);
                Assert.Equal(Localization.Tr("update_manual_recovery_locked"), reopened.StatusLabelTextForTest);
                Assert.Equal(System.Drawing.Color.FromArgb(190, 0, 0), reopened.StatusLabelForeColorForTest);

                var failedResult = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = "1.4.1",
                    ErrorMessage = "HTTP 500"
                };
                reopened.RenderCheckResultForTest(failedResult);
                Assert.False(reopened.InstallButtonEnabledForTest);
                Assert.Equal(Localization.Tr("update_manual_recovery_locked"), reopened.StatusLabelTextForTest);
                Assert.Equal(System.Drawing.Color.FromArgb(190, 0, 0), reopened.StatusLabelForeColorForTest);
            }
            finally
            {
                avLockStream?.Dispose();
                UpdateService.ResetRecoveryStateForTest();
                Program.processStarter = prevStarter;
                Program.exitForUpdateAction = prevExitAction;
                TrayUI.exitApplicationAction = prevTrayExit;
                TrayUI.DisposeTrayIcon();
                Program.ResetLifecycleStateForTest();
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Localization.currentLang = prevLang;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        private sealed class PumpableSyncContext : SynchronizationContext, IDisposable
        {
            private readonly System.Collections.Concurrent.ConcurrentQueue<(SendOrPostCallback Callback, object? State)> queue = new();
            private readonly AutoResetEvent signal = new(false);

            public override void Post(SendOrPostCallback d, object? state)
            {
                queue.Enqueue((d, state));
                try { signal.Set(); } catch (ObjectDisposedException) { }
            }

            public void PumpUntil(Func<bool> condition, int timeoutMs)
            {
                long deadline = Environment.TickCount64 + timeoutMs;
                while (!condition() && Environment.TickCount64 < deadline)
                {
                    while (queue.TryDequeue(out var item))
                        item.Callback(item.State);

                    if (condition())
                        break;

                    int remain = (int)Math.Clamp(deadline - Environment.TickCount64, 1, 50);
                    signal.WaitOne(remain);
                }

                while (queue.TryDequeue(out var item))
                    item.Callback(item.State);
            }

            public void Dispose() => signal.Dispose();
        }

        [Fact]
        public async Task CleanupUpdateLeftoversCoreAsync_DeletesFailedImmediatelyAndRetriesLockedOldFile()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_cleanup_retry_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string fakeExe = Path.Combine(tempDir, "OLock.exe");
            string oldFile = fakeExe + ".old";
            string newFile = fakeExe + ".new";
            string failedFile = fakeExe + ".failed";
            string stagingDir = Path.Combine(tempDir, ".olock_update_stale");
            FileStream? oldLock = null;
            var allowRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? retryTask = null;
            try
            {
                Directory.CreateDirectory(stagingDir);
                await File.WriteAllTextAsync(fakeExe, "current");
                await File.WriteAllTextAsync(oldFile, "old");
                await File.WriteAllTextAsync(newFile, "new");
                await File.WriteAllTextAsync(failedFile, "failed");

                // 模拟旧进程尚未完全释放 .old 句柄，通过确定性同步屏障控制重试时序，彻底消除时间竞态
                oldLock = new FileStream(oldFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                retryTask = UpdateService.CleanupUpdateLeftoversCoreAsync(
                    fakeExe,
                    delayedRetryMs: 2000,
                    delayAsync: _ =>
                    {
                        retryEntered.TrySetResult();
                        return allowRetry.Task;
                    });

                // .new / .failed / 临时目录应立即被清理；被锁住的 .old 留待延迟重试任务清理
                Assert.False(File.Exists(newFile));
                Assert.False(File.Exists(failedFile));
                Assert.False(Directory.Exists(stagingDir));
                Assert.True(File.Exists(oldFile));

                await retryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // 释放句柄后再放行延迟补清任务
                oldLock.Dispose();
                oldLock = null;
                allowRetry.TrySetResult();

                await retryTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(File.Exists(oldFile));
            }
            finally
            {
                oldLock?.Dispose();
                allowRetry.TrySetResult();
                if (retryTask != null)
                {
                    try { await retryTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task CleanupUpdateLeftoversCoreAsync_WhenTempAccessFails_StillCleansExeDirAndRetriesLockedOldFile()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_cleanup_temp_err_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string fakeExe = Path.Combine(tempDir, "OLock.exe");
            string oldFile = fakeExe + ".old";
            string newFile = fakeExe + ".new";
            string failedFile = fakeExe + ".failed";
            string stagingDir = Path.Combine(tempDir, ".olock_update_isolated");
            FileStream? oldLock = null;
            var allowRetry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? retryTask = null;
            try
            {
                Directory.CreateDirectory(stagingDir);
                await File.WriteAllTextAsync(fakeExe, "current");
                await File.WriteAllTextAsync(oldFile, "old");
                await File.WriteAllTextAsync(newFile, "new");
                await File.WriteAllTextAsync(failedFile, "failed");

                oldLock = new FileStream(oldFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var retryEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                retryTask = UpdateService.CleanupUpdateLeftoversCoreAsync(
                    fakeExe,
                    delayedRetryMs: 2000,
                    delayAsync: _ =>
                    {
                        retryEntered.TrySetResult();
                        return allowRetry.Task;
                    },
                    tempPathProvider: () => throw new UnauthorizedAccessException("Simulated %TEMP% access denied"));

                Assert.False(File.Exists(newFile));
                Assert.False(File.Exists(failedFile));
                Assert.False(Directory.Exists(stagingDir));
                Assert.True(File.Exists(oldFile));

                await retryEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                oldLock.Dispose();
                oldLock = null;
                allowRetry.TrySetResult();

                await retryTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(File.Exists(oldFile));
            }
            finally
            {
                oldLock?.Dispose();
                allowRetry.TrySetResult();
                if (retryTask != null)
                {
                    try { await retryTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task ApplyDownloadedZipAsync_CleansStagingDirOnPreCancelledTokenAndMissingRuntimeExtractError()
        {
            var prevExtractor = UpdateService.zipExtractor;
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_m1_staging_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            byte[] originalPe = CreateFakePeBytes(0x71);
            byte[] updatedPe = CreateFakePeBytes(0x72);

            try
            {
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                await File.WriteAllBytesAsync(targetExe, originalPe);

                // 场景 1: 调用前 CancellationToken 已取消 -> 仍须删除 stagingDir，不得残留 ~62MB 解压/下载包
                string staging1 = Path.Combine(tempDir, ".olock_update_precancel");
                string zip1 = CreateZipWithExe(staging1, updatedPe);
                using var preCancelled = new CancellationTokenSource();
                preCancelled.Cancel();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zip1, targetExe, staging1, preCancelled.Token));

                Assert.False(Directory.Exists(staging1));
                Assert.Equal(originalPe, await File.ReadAllBytesAsync(targetExe));
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);

                // 场景 2: 解压入口抛出运行时缺失 FileNotFoundException / DllNotFoundException -> 必须清理 stagingDir 并释放生命周期状态
                string staging2 = Path.Combine(tempDir, ".olock_update_jitfnf");
                string zip2 = CreateZipWithExe(staging2, updatedPe);
                UpdateService.zipExtractor = (_, _) =>
                    throw new FileNotFoundException("Could not load file or assembly", "System.IO.Compression.ZipFile, Version=8.0.0.0");

                await Assert.ThrowsAsync<FileNotFoundException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zip2, targetExe, staging2));

                Assert.False(Directory.Exists(staging2));
                Assert.Equal(originalPe, await File.ReadAllBytesAsync(targetExe));
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
            }
            finally
            {
                UpdateService.zipExtractor = prevExtractor;
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task ApplyDownloadedZipAsync_WhenRuntimeRestartingInProgress_CancelsWithoutTouchingTargetExe()
        {
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_h1_apply_race_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            byte[] originalPe = CreateFakePeBytes(0x81);
            byte[] updatedPe = CreateFakePeBytes(0x82);
            Task? applyTaskDuringProbe = null;
            var applyCompletedDuringProbe = new ManualResetEventSlim(false);
            bool waitedDuringProbe = false;
            int exitCalls = 0;

            try
            {
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                await File.WriteAllBytesAsync(targetExe, originalPe);

                string staging = Path.Combine(tempDir, ".olock_update_race");
                string zipPath = CreateZipWithExe(staging, updatedPe);

                Program.BindCurrentThreadAsMainUiForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => targetExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ =>
                {
                    // 在 RuntimeRestarting 探测窗内，后台线程尝试执行 ApplyDownloadedZipAsync 必须被拒绝
                    // 不在 processStarter 内做 Assert，避免生产 catch 吞掉 XunitException
                    applyTaskDuringProbe = Task.Run(async () =>
                    {
                        try
                        {
                            await UpdateService.ApplyDownloadedZipAsync(zipPath, targetExe, staging);
                        }
                        finally
                        {
                            applyCompletedDuringProbe.Set();
                        }
                    });
                    waitedDuringProbe = applyCompletedDuringProbe.Wait(TimeSpan.FromSeconds(5));
                    return Process.GetCurrentProcess();
                };

                Assert.True(Program.TryRestartForRuntimeRefresh("h1-race"));
                Assert.True(waitedDuringProbe, "Apply task did not complete within 5s during runtime restart probe");
                Assert.NotNull(applyTaskDuringProbe);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => applyTaskDuringProbe!);

                Assert.Equal(1, exitCalls);
                Assert.False(Directory.Exists(staging));
                Assert.False(File.Exists(targetExe + ".old"));
                Assert.Equal(originalPe, await File.ReadAllBytesAsync(targetExe));
            }
            finally
            {
                if (applyTaskDuringProbe != null)
                {
                    try { await applyTaskDuringProbe.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }
                applyCompletedDuringProbe.Dispose();
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void UpdateWindow_AfterDisposeOrCancel_NeverReopensApplyGateUnlessFreshDownloadStarts()
        {
            var prevSyncCtx = SynchronizationContext.Current;
            try
            {
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();

                var release = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.2",
                    AssetName = "O-Lock-Lite.zip",
                    DownloadUrl = "https://example.com/O-Lock-Lite.zip"
                };

                // 场景 1 (H2): Close/Dispose 后即使后台线程刚刚跨过 ThrowIfCancellationRequested 再调 TryEnterApplyPhase，必须被永久拒绝
                var disposedWindow = new UpdateWindow(release, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                disposedWindow.Show();
                disposedWindow.Close();
                disposedWindow.Dispose();

                Assert.True(disposedWindow.CancelRequestedForTest);
                Assert.False(disposedWindow.TryEnterApplyPhaseForTest());
                Assert.False(UpdateForm.IsApplyingUpdate);
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);

                // 场景 2 (H2/H5): 在构造 activeWindow 之前安装 pumpCtx，确保 LockUiForApply 始终封送到当前测试线程；
                // 取消下载后直接断言 CancelRequestedForTest 保持为 true，杜绝被已取消的 downloadCts 掩盖回归
                using var pumpCtx = new PumpableSyncContext();
                SynchronizationContext.SetSynchronizationContext(pumpCtx);

                using var activeWindow = new UpdateWindow(release, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                activeWindow.Show();
                var cancelGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                activeWindow.installExecutorForTest = (_, _, ct, _) =>
                {
                    ct.Register(() => cancelGate.TrySetCanceled(ct));
                    return cancelGate.Task;
                };

                Task firstDownload = activeWindow.RunInstallForTestAsync();
                activeWindow.SimulateCancelClickForTest();
                pumpCtx.PumpUntil(() => firstDownload.IsCompleted, timeoutMs: 3000);
                Assert.True(firstDownload.IsCompleted);
                Assert.True(activeWindow.CancelRequestedForTest);

                // 取消完成后直接调用 ExitApplyPhaseForTest：cancelRequested 绝不得被清零，TryEnterApplyPhaseForTest 仍必须返回 false
                activeWindow.ExitApplyPhaseForTest();
                Assert.True(activeWindow.CancelRequestedForTest);
                Assert.False(activeWindow.TryEnterApplyPhaseForTest());
                Assert.False(UpdateForm.IsApplyingUpdate);

                // 显式发起新一轮下载后，cancelRequested 被复位，tryEnterApplyPhase 正常放行
                bool secondEnteredApply = false;
                bool cancelFlagClearedInSecondRun = false;
                activeWindow.installExecutorForTest = (_, _, _, tryEnterApply) =>
                {
                    cancelFlagClearedInSecondRun = !activeWindow.CancelRequestedForTest;
                    secondEnteredApply = tryEnterApply != null && tryEnterApply();
                    return Task.CompletedTask;
                };
                Task secondDownload = activeWindow.RunInstallForTestAsync();
                pumpCtx.PumpUntil(() => secondDownload.IsCompleted, timeoutMs: 3000);
                Assert.True(secondDownload.IsCompletedSuccessfully);
                Assert.True(cancelFlagClearedInSecondRun);
                Assert.True(secondEnteredApply);
                Assert.False(UpdateForm.IsApplyingUpdate);
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
            }
        }

        [Fact]
        public void UpdateWindow_LongStatusErrorWithOldPath_ExpandsAndShrinksStatusLabelWithoutClippingOrOverlap()
        {
            string prevLang = Localization.currentLang;
            try
            {
                Localization.currentLang = "en";
                UpdateService.ResetRecoveryStateForTest();

                var prefetched = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.2",
                    AssetName = "O-Lock-Lite.zip",
                    DownloadUrl = "https://example.com/O-Lock-Lite.zip"
                };

                using var window = new UpdateWindow(prefetched, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                window.Show();
                int initialStatusHeight = window.StatusLabelSizeForTest.Height;
                int initialClientHeight = window.ClientSize.Height;
                int initialNotesHeaderTop = window.NotesHeaderTopForTest;

                string longError =
                    @"Updated executable failed to start (Access denied by antivirus) and automatic rollback failed. " +
                    @"Original backup is preserved at 'C:\Users\Administrator\AppData\Local\Programs\O-Lock & Tools\v1.5.1\OLock.exe.old'. " +
                    @"Please restore it manually or download the package from GitHub Releases.";
                window.RenderCheckResultForTest(new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = "1.5.1",
                    ErrorMessage = longError
                });

                Assert.True(window.StatusLabelSizeForTest.Height > initialStatusHeight, $"Expected statusLabel height > {initialStatusHeight}, got {window.StatusLabelSizeForTest.Height}");
                Assert.True(window.NotesHeaderTopForTest > window.StatusLabelBottomForTest, "notesHeaderLabel must not overlap expanded statusLabel");
                Assert.True(window.ClientSize.Height > initialClientHeight, "Form client height should expand with statusLabel");

                // L4: 切回短文案后，statusLabel、下方控件坐标与窗体高度均须收缩回初始尺寸
                window.RenderCheckResultForTest(new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpToDate,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.1"
                });

                Assert.Equal(initialStatusHeight, window.StatusLabelSizeForTest.Height);
                Assert.Equal(initialNotesHeaderTop, window.NotesHeaderTopForTest);
                Assert.Equal(initialClientHeight, window.ClientSize.Height);
            }
            finally
            {
                Localization.currentLang = prevLang;
            }
        }

        [Fact]
        public async Task ApplyDownloadedZipAsync_WhenInPlaceMoveAndRollbackFail_SetsPendingManualRecoveryAndSkipsFallback()
        {
            var prevFileMover = UpdateService.fileMover;
            var prevFallbackLauncher = UpdateService.fallbackUpdaterLauncher;
            var prevExitAction = Program.exitForUpdateAction;
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_h3_rollback_fail_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            string oldExe = targetExe + ".old";
            byte[] originalPe = CreateFakePeBytes(0x91);
            byte[] updatedPe = CreateFakePeBytes(0x92);
            int fallbackCalls = 0;
            int exitCalls = 0;
            FileStream? oldLockStream = null;

            try
            {
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.exitForUpdateAction = () => exitCalls++;
                UpdateService.fallbackUpdaterLauncher = (_, _) => fallbackCalls++;

                // 场景 1 (H3): 原 exe 已移为 .old，移入新 exe 失败且 .old 被杀软锁住导致回滚失败 ->
                // 必须立刻置位 PendingManualRecovery 并抛出含 .old 路径的 IOException，绝不吞掉走 fallback 脚本
                await File.WriteAllBytesAsync(targetExe, originalPe);
                string staging1 = Path.Combine(tempDir, ".olock_update_h3_locked");
                string zip1 = CreateZipWithExe(staging1, updatedPe);

                UpdateService.fileMover = (src, dst) =>
                {
                    if (string.Equals(src, targetExe, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(dst, oldExe, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Move(src, dst);
                        return;
                    }
                    if (string.Equals(dst, targetExe, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(src, oldExe, StringComparison.OrdinalIgnoreCase))
                    {
                        oldLockStream = new FileStream(oldExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                        throw new IOException("Simulated AV blocked moving new exe into place");
                    }
                    File.Move(src, dst);
                };

                var lockedEx = await Assert.ThrowsAsync<IOException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zip1, targetExe, staging1));
                Assert.Contains("automatic rollback failed", lockedEx.Message);
                Assert.Contains(oldExe, lockedEx.Message);
                Assert.True(UpdateService.PendingManualRecovery);
                Assert.Equal(0, fallbackCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.False(Directory.Exists(staging1));
                Assert.False(File.Exists(targetExe));
                Assert.True(File.Exists(oldExe));
                oldLockStream?.Dispose();
                oldLockStream = null;
                Assert.Equal(originalPe, await File.ReadAllBytesAsync(oldExe));

                // 场景 2 (H3): 原 exe 已移为 .old，随后 .old 丢失且移入新 exe 失败 ->
                // 同样必须置位 PendingManualRecovery 并抛出含 .old 路径提示的 IOException，绝不走 fallback
                UpdateService.ResetRecoveryStateForTest();
                Program.ResetLifecycleStateForTest();
                File.Delete(oldExe);
                await File.WriteAllBytesAsync(targetExe, originalPe);
                string staging2 = Path.Combine(tempDir, ".olock_update_h3_missing");
                string zip2 = CreateZipWithExe(staging2, updatedPe);

                UpdateService.fileMover = (src, dst) =>
                {
                    if (string.Equals(src, targetExe, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(dst, oldExe, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Move(src, dst);
                        return;
                    }
                    if (string.Equals(dst, targetExe, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(src, oldExe, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(oldExe);
                        throw new UnauthorizedAccessException("Simulated AV quarantined new exe and backup");
                    }
                    File.Move(src, dst);
                };

                var missingEx = await Assert.ThrowsAsync<IOException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zip2, targetExe, staging2));
                Assert.Contains("automatic rollback failed", missingEx.Message);
                Assert.Contains(oldExe, missingEx.Message);
                Assert.Contains("missing", missingEx.Message);
                Assert.True(UpdateService.PendingManualRecovery);
                Assert.Equal(0, fallbackCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.False(Directory.Exists(staging2));
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
            }
            finally
            {
                oldLockStream?.Dispose();
                UpdateService.fileMover = prevFileMover;
                UpdateService.fallbackUpdaterLauncher = prevFallbackLauncher;
                Program.exitForUpdateAction = prevExitAction;
                UpdateService.ResetRecoveryStateForTest();
                Program.ResetLifecycleStateForTest();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task ApplyDownloadedZipAsync_WhenInPlaceNewMoveFailsButRollbackSucceeds_RestoresOriginalAndUsesFallback()
        {
            var prevFileMover = UpdateService.fileMover;
            var prevFallbackLauncher = UpdateService.fallbackUpdaterLauncher;
            var prevExitAction = Program.exitForUpdateAction;
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_h3_rollback_ok_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            string oldExe = targetExe + ".old";
            byte[] originalPe = CreateFakePeBytes(0x93);
            byte[] updatedPe = CreateFakePeBytes(0x94);
            string? capturedPending = null;
            string? capturedTarget = null;
            int fallbackCalls = 0;
            int exitCalls = 0;

            try
            {
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                await File.WriteAllBytesAsync(targetExe, originalPe);

                string staging = Path.Combine(tempDir, ".olock_update_h3_ok");
                string zipPath = CreateZipWithExe(staging, updatedPe);

                UpdateService.fileMover = (src, dst) =>
                {
                    if (string.Equals(dst, targetExe, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(src, oldExe, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException("Simulated transient block moving new exe");
                    }
                    File.Move(src, dst);
                };
                UpdateService.fallbackUpdaterLauncher = (pending, target) =>
                {
                    fallbackCalls++;
                    capturedPending = pending;
                    capturedTarget = target;
                };
                Program.exitForUpdateAction = () => exitCalls++;

                await UpdateService.ApplyDownloadedZipAsync(zipPath, targetExe, staging);

                Assert.False(UpdateService.PendingManualRecovery);
                Assert.Equal(1, fallbackCalls);
                Assert.Equal(1, exitCalls);
                Assert.Equal(targetExe, capturedTarget);
                Assert.Equal(targetExe + ".new", capturedPending);
                Assert.True(File.Exists(targetExe));
                Assert.Equal(originalPe, await File.ReadAllBytesAsync(targetExe));
                Assert.False(File.Exists(oldExe));
                Assert.True(File.Exists(capturedPending!));
                Assert.Equal(updatedPe, await File.ReadAllBytesAsync(capturedPending!));
                Assert.False(Directory.Exists(staging));
            }
            finally
            {
                UpdateService.fileMover = prevFileMover;
                UpdateService.fallbackUpdaterLauncher = prevFallbackLauncher;
                Program.exitForUpdateAction = prevExitAction;
                UpdateService.ResetRecoveryStateForTest();
                Program.ResetLifecycleStateForTest();
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void UpdateForm_ShowUpdateWindow_HandlesFailuresDisposedCleanupReferenceGuardAndRestore()
        {
            var prevActive = UpdateForm.ActiveWindowForTest;
            var prevFactory = UpdateForm.windowFactoryForTest;
            var prevShowAction = UpdateForm.showWindowActionForTest;
            UpdateWindow? createdForShowFailure = null;
            UpdateWindow? firstWindow = null;
            UpdateWindow? replacementWindow = null;

            try
            {
                UpdateForm.SetActiveWindowForTest(null);

                // 场景 1 (M4): 构造阶段抛异常 -> ActiveWindowForTest 保持为 null
                UpdateForm.windowFactoryForTest = _ => throw new InvalidOperationException("Simulated ctor failure");
                Assert.Throws<InvalidOperationException>(() => UpdateForm.ShowUpdateWindow());
                Assert.Null(UpdateForm.ActiveWindowForTest);

                // 场景 2 (M4): Show/Activate 阶段抛异常 -> 清理 ActiveWindowForTest 并安全 Dispose 新建窗口
                var prefetched = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.2",
                    AssetName = "O-Lock-Lite.zip",
                    DownloadUrl = "https://example.com/O-Lock-Lite.zip"
                };
                UpdateForm.windowFactoryForTest = res =>
                {
                    createdForShowFailure = new UpdateWindow(res, activateOnShow: false)
                    {
                        ShowInTaskbar = false,
                        Opacity = 0
                    };
                    return createdForShowFailure;
                };
                UpdateForm.showWindowActionForTest = w =>
                {
                    w.Show();
                    throw new InvalidOperationException("Simulated Show/Activate failure");
                };
                Assert.Throws<InvalidOperationException>(() => UpdateForm.ShowUpdateWindow(prefetched));
                Assert.Null(UpdateForm.ActiveWindowForTest);
                Assert.NotNull(createdForShowFailure);
                Assert.True(createdForShowFailure!.IsDisposed);

                // 场景 3 (M4): 正常打开后直接 Dispose（不走 Close）-> Disposed 事件清理 ActiveWindowForTest
                UpdateForm.showWindowActionForTest = prevShowAction;
                UpdateForm.windowFactoryForTest = res => new UpdateWindow(res, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                UpdateForm.ShowUpdateWindow(prefetched);
                firstWindow = UpdateForm.ActiveWindowForTest;
                Assert.NotNull(firstWindow);
                Assert.False(firstWindow!.IsDisposed);

                // 场景 4 (M4): 最小化后再次 ShowUpdateWindow -> 复用 BringActiveWindowToFront 恢复并刷新 prefetched
                firstWindow.WindowState = FormWindowState.Minimized;
                var prefetchedNewer = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.3",
                    AssetName = "O-Lock-Lite.zip",
                    DownloadUrl = "https://example.com/O-Lock-Lite-1.5.3.zip"
                };
                UpdateForm.ShowUpdateWindow(prefetchedNewer);
                Assert.Same(firstWindow, UpdateForm.ActiveWindowForTest);
                Assert.Equal(FormWindowState.Normal, firstWindow.WindowState);
                Assert.Contains("1.5.3", firstWindow.StatusLabelTextForTest);

                // 若 activeWindow 已切换为新实例，旧窗口 Disposed 不得误清 newer activeWindow（ReferenceEquals 校验）
                replacementWindow = new UpdateWindow(prefetched, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                UpdateForm.SetActiveWindowForTest(replacementWindow);
                firstWindow.Dispose();
                Assert.Same(replacementWindow, UpdateForm.ActiveWindowForTest);

                // 再正常打开并直接 Dispose，验证 Disposed 事件清空自身引用
                replacementWindow.Dispose();
                UpdateForm.SetActiveWindowForTest(null);
                UpdateForm.ShowUpdateWindow(prefetched);
                var directDisposeWin = UpdateForm.ActiveWindowForTest;
                Assert.NotNull(directDisposeWin);
                directDisposeWin!.Dispose();
                Assert.Null(UpdateForm.ActiveWindowForTest);
            }
            finally
            {
                firstWindow?.Dispose();
                replacementWindow?.Dispose();
                UpdateForm.showWindowActionForTest = prevShowAction;
                UpdateForm.windowFactoryForTest = prevFactory;
                UpdateForm.SetActiveWindowForTest(prevActive);
            }
        }

        [Fact]
        public void ApplyStateCounter_UnderflowProtectedAndResetByLifecycleReset()
        {
            try
            {
                Program.ResetLifecycleStateForTest();
                Assert.False(UpdateForm.IsApplyingUpdate);
                Assert.False(Program.IsApplyingUpdate);

                // 多次零值下溢递减不得产生负债
                UpdateForm.NotifyApplyStateChanged(false);
                UpdateForm.NotifyApplyStateChanged(false);
                UpdateForm.NotifyApplyStateChanged(false);
                Assert.False(UpdateForm.IsApplyingUpdate);

                // 随后 +1 -> true，单次 -1 立即归零
                UpdateForm.NotifyApplyStateChanged(true);
                Assert.True(UpdateForm.IsApplyingUpdate);
                Assert.True(Program.IsApplyingUpdate);
                UpdateForm.NotifyApplyStateChanged(false);
                Assert.False(UpdateForm.IsApplyingUpdate);
                Assert.False(Program.IsApplyingUpdate);

                // 嵌套 +1 / +1 -> 需两次 -1 归零
                UpdateForm.NotifyApplyStateChanged(true);
                UpdateForm.NotifyApplyStateChanged(true);
                UpdateForm.NotifyApplyStateChanged(false);
                Assert.True(UpdateForm.IsApplyingUpdate);
                UpdateForm.NotifyApplyStateChanged(false);
                Assert.False(UpdateForm.IsApplyingUpdate);

                // ResetLifecycleStateForTest 必须清零 activeApplyCount
                UpdateForm.NotifyApplyStateChanged(true);
                Assert.True(UpdateForm.IsApplyingUpdate);
                Program.ResetLifecycleStateForTest();
                Assert.False(UpdateForm.IsApplyingUpdate);
                Assert.False(Program.IsApplyingUpdate);
            }
            finally
            {
                Program.ResetLifecycleStateForTest();
            }
        }

        [Fact]
        public void UpdateWindow_ConcurrentTryEnterApplyPhaseAndDispose_NeverStrandsIsApplyingUpdate()
        {
            var prevSyncCtx = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(null);
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();

                var release = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.2",
                    AssetName = "O-Lock-Lite.zip",
                    DownloadUrl = "https://example.com/O-Lock-Lite.zip"
                };

                // H1/L4/M6: 并发竞速后台 TryEnterApplyPhaseCore 与 UI Dispose，单轮 try/finally 保证先释放窗体并 Join 后台线程再析构 Barrier
                for (int i = 0; i < 40; i++)
                {
                    var window = new UpdateWindow(release, activateOnShow: false)
                    {
                        ShowInTaskbar = false,
                        Opacity = 0
                    };
                    Exception? bgError = null;
                    using var startBarrier = new Barrier(2);
                    var bgThread = new Thread(() =>
                    {
                        bool barrierPassed;
                        try
                        {
                            barrierPassed = startBarrier.SignalAndWait(5000);
                        }
                        catch (BarrierPostPhaseException)
                        {
                            return;
                        }
                        catch (ObjectDisposedException)
                        {
                            return;
                        }

                        if (!barrierPassed)
                            return;

                        // M6: 严禁吞掉生产调用 TryEnterApplyPhaseForTest() 中可能出现的 ObjectDisposedException 回归
                        try
                        {
                            window.TryEnterApplyPhaseForTest();
                        }
                        catch (Exception ex)
                        {
                            bgError = ex;
                        }
                    })
                    {
                        IsBackground = true
                    };
                    bgThread.Start();

                    bool mainEnteredBarrier = false;
                    try
                    {
                        mainEnteredBarrier = startBarrier.SignalAndWait(5000);
                        Assert.True(mainEnteredBarrier);
                        window.Dispose();
                        Assert.True(bgThread.Join(TimeSpan.FromSeconds(5)));
                        Assert.Null(bgError);

                        Assert.False(UpdateForm.IsApplyingUpdate, $"IsApplyingUpdate stranded after race iteration {i}");
                        Assert.False(Program.IsApplyingUpdate, $"Program.IsApplyingUpdate stranded after race iteration {i}");
                        Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
                    }
                    finally
                    {
                        try { window.Dispose(); } catch { }
                        if (!mainEnteredBarrier && bgThread.IsAlive)
                        {
                            try { startBarrier.RemoveParticipant(); } catch { }
                        }
                        if (bgThread.IsAlive)
                            bgThread.Join(TimeSpan.FromSeconds(5));
                    }
                }
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
            }
        }

        [Fact]
        public void UpdateWindow_TryEnterApplyPhase_WhenUiContextPostThrows_StillEntersAndLogsWithoutCorruptingState()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_l1_post_throw_{Guid.NewGuid():N}.log");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevSyncCtx = SynchronizationContext.Current;
            var throwingCtx = new ThrowingPostSyncContext();

            try
            {
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                SynchronizationContext.SetSynchronizationContext(throwingCtx);

                var release = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.2",
                    AssetName = "O-Lock-Lite.zip",
                    DownloadUrl = "https://example.com/O-Lock-Lite.zip"
                };

                using var window = new UpdateWindow(release, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };

                // L1: uiContext.Post 抛异常时不得打断 TryEnterApplyPhaseCore 返回值或损坏应用计数
                Assert.True(window.TryEnterApplyPhaseForTest());
                Assert.Equal(1, throwingCtx.PostCalls);
                Assert.True(UpdateForm.IsApplyingUpdate);
                Assert.Equal(Program.ProcessLifecycleState.Updating, Program.LifecycleState);

                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Contains(lines, l => l.Contains("ERROR:") && l.Contains("Failed to dispatch apply UI lock"));

                window.ExitApplyPhaseForTest();
                Assert.False(UpdateForm.IsApplyingUpdate);
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        private sealed class ThrowingPostSyncContext : SynchronizationContext
        {
            private int postCalls;
            public int PostCalls => Volatile.Read(ref postCalls);

            public override void Post(SendOrPostCallback d, object? state)
            {
                Interlocked.Increment(ref postCalls);
                throw new InvalidOperationException("Simulated SynchronizationContext.Post failure");
            }
        }

        [Fact]
        public void UpdateForm_BringActiveWindowToFront_RestoresMinimizedWindowAndHandlesNullOrDisposed()
        {
            var prevActive = UpdateForm.ActiveWindowForTest;
            try
            {
                // null 与已释放窗口均安全无异常
                UpdateForm.SetActiveWindowForTest(null);
                Assert.Null(Record.Exception(UpdateForm.BringActiveWindowToFront));

                var prefetched = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.2"
                };

                using (var window = new UpdateWindow(prefetched, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                })
                {
                    window.Show();
                    window.WindowState = FormWindowState.Minimized;
                    window.Hide();
                    Assert.False(window.Visible);
                    Assert.Equal(FormWindowState.Minimized, window.WindowState);

                    UpdateForm.SetActiveWindowForTest(window);
                    UpdateForm.BringActiveWindowToFront();

                    Assert.Equal(FormWindowState.Normal, window.WindowState);
                    Assert.True(window.Visible);
                }

                // 窗口释放后调用仍安全无异常
                Assert.Null(Record.Exception(UpdateForm.BringActiveWindowToFront));
            }
            finally
            {
                UpdateForm.SetActiveWindowForTest(prevActive);
            }
        }

        [Fact]
        public async Task ApplyDownloadedZipAsync_WithExternalTryEnterApplyPhase_KeepsLocalApplyRefEvenIfExternalExitsMidMove()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_m3_local_ref_{Guid.NewGuid():N}");
            string staging = Path.Combine(tempDir, "staging");
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            var prevFileMover = UpdateService.fileMover;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExit = Program.exitForUpdateAction;

            try
            {
                Directory.CreateDirectory(tempDir);
                File.WriteAllBytes(targetExe, CreateFakePeBytes(0x11));
                string zipPath = CreateZipWithExe(staging, CreateFakePeBytes(0x22));

                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => { };
                Program.processStarter = _ => Process.GetCurrentProcess();

                bool externalReleased = false;
                bool applyingAfterExternalExit = false;
                bool shutdownBlockedByApplyAfterExternalExit = false;
                bool userShutdownAllowedAfterExternalExit = true;

                UpdateService.fileMover = (src, dst) =>
                {
                    if (!externalReleased)
                    {
                        externalReleased = true;
                        // 模拟窗体在非 UserClosing 路径被提前 Dispose 释放了外层 apply 计数
                        Program.ExitUpdateApplyPhase();
                        applyingAfterExternalExit = Program.IsApplyingUpdate;
                        userShutdownAllowedAfterExternalExit = Program.TryBeginUserShutdown(out shutdownBlockedByApplyAfterExternalExit);
                    }
                    File.Move(src, dst);
                };

                await UpdateService.ApplyDownloadedZipAsync(
                    zipPath,
                    targetExe,
                    staging,
                    CancellationToken.None,
                    tryEnterApplyPhase: () => Program.TryEnterUpdateApplyPhase());

                Assert.True(externalReleased);
                Assert.True(applyingAfterExternalExit);
                Assert.False(userShutdownAllowedAfterExternalExit);
                Assert.True(shutdownBlockedByApplyAfterExternalExit);
                Assert.False(Program.IsApplyingUpdate);
            }
            finally
            {
                UpdateService.fileMover = prevFileMover;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExit;
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task ApplyDownloadedZipAsync_WithoutExternalTryEnterApplyPhase_EnforcesLocalApplyPhaseAndRejectsWhenShuttingDown()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_m7_null_cb_{Guid.NewGuid():N}");
            string staging1 = Path.Combine(tempDir, "staging1");
            string staging2 = Path.Combine(tempDir, "staging2");
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            var prevZipExtractor = UpdateService.zipExtractor;
            var prevFileMover = UpdateService.fileMover;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExit = Program.exitForUpdateAction;

            try
            {
                Directory.CreateDirectory(tempDir);
                File.WriteAllBytes(targetExe, CreateFakePeBytes(0x31));
                string zip1 = CreateZipWithExe(staging1, CreateFakePeBytes(0x32));

                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => { };
                Program.processStarter = _ => Process.GetCurrentProcess();

                // 场景 1: tryEnterApplyPhase == null 时，本地仍获取 activeApplyCount（替换期间为 true，结束后归零）
                bool sawApplyingDuringMove = false;
                UpdateService.fileMover = (src, dst) =>
                {
                    sawApplyingDuringMove |= Program.IsApplyingUpdate;
                    File.Move(src, dst);
                };

                await UpdateService.ApplyDownloadedZipAsync(zip1, targetExe, staging1, CancellationToken.None, tryEnterApplyPhase: null);
                Assert.True(sawApplyingDuringMove);
                Assert.False(Program.IsApplyingUpdate);

                // H4 场景 2: 先放行入口 TryBeginUpdateActivity 进入 Task.Run 解压，在 zipExtractor 完成后置位 ShuttingDown，
                // 确保真正触达 tryEnterApplyPhase == null 下的本地 TryEnterUpdateApplyPhase 闸门并拒绝进入磁盘替换
                Program.ResetLifecycleStateForTest();
                string zip2 = CreateZipWithExe(staging2, CreateFakePeBytes(0x33));
                int extractCalls = 0;
                int moverCalls = 0;
                UpdateService.zipExtractor = (srcZip, dstDir) =>
                {
                    extractCalls++;
                    ZipFile.ExtractToDirectory(srcZip, dstDir, overwriteFiles: true);
                    Program.ShutdownForExit();
                };
                UpdateService.fileMover = (src, dst) => { moverCalls++; File.Move(src, dst); };

                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zip2, targetExe, staging2, CancellationToken.None, tryEnterApplyPhase: null));
                Assert.Equal(1, extractCalls);
                Assert.Equal(0, moverCalls);
                Assert.False(Directory.Exists(staging2));
                Assert.Equal(0x32, File.ReadAllBytes(targetExe)[2]);
            }
            finally
            {
                UpdateService.zipExtractor = prevZipExtractor;
                UpdateService.fileMover = prevFileMover;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExit;
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task ApplyDownloadedZipAsync_WhenMoveNewLeavesPartialTargetAndThrows_MovesPartialToFailedAndRestoresOld()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_m7_partial_rb_{Guid.NewGuid():N}");
            string staging = Path.Combine(tempDir, "staging");
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            var prevFileMover = UpdateService.fileMover;
            var prevFallback = UpdateService.fallbackUpdaterLauncher;
            var prevExit = Program.exitForUpdateAction;

            try
            {
                Directory.CreateDirectory(tempDir);
                byte[] originalBytes = CreateFakePeBytes(0x41);
                File.WriteAllBytes(targetExe, originalBytes);
                string zipPath = CreateZipWithExe(staging, CreateFakePeBytes(0x42));

                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();

                bool sawMoveToFailed = false;
                int fallbackCalls = 0;
                UpdateService.fallbackUpdaterLauncher = (_, _) => fallbackCalls++;
                Program.exitForUpdateAction = () => { };

                bool injectedFailure = false;
                UpdateService.fileMover = (src, dst) =>
                {
                    if (!injectedFailure && string.Equals(dst, targetExe, StringComparison.OrdinalIgnoreCase))
                    {
                        injectedFailure = true;
                        // 模拟移入新版留下残缺/损坏的 targetExe 后再抛 IOException
                        File.WriteAllBytes(targetExe, new byte[] { 0x00, 0x01, 0x02 });
                        throw new IOException("Simulated interrupted move leaving partial target");
                    }
                    if (dst.EndsWith(".failed", StringComparison.OrdinalIgnoreCase))
                        sawMoveToFailed = true;
                    File.Move(src, dst);
                };

                await UpdateService.ApplyDownloadedZipAsync(zipPath, targetExe, staging, CancellationToken.None);

                Assert.True(injectedFailure);
                Assert.True(sawMoveToFailed);
                Assert.Equal(1, fallbackCalls);
                Assert.False(UpdateService.PendingManualRecovery);
                Assert.False(File.Exists(targetExe + ".failed"));
                Assert.True(File.Exists(targetExe));
                Assert.Equal(originalBytes, File.ReadAllBytes(targetExe));
            }
            finally
            {
                UpdateService.fileMover = prevFileMover;
                UpdateService.fallbackUpdaterLauncher = prevFallback;
                Program.exitForUpdateAction = prevExit;
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task UpdateWindow_WhenPreExecutorUiWriteThrows_ReleasesUpdateActivityAndResetsCheckDownloadState()
        {
            var prevSyncCtx = SynchronizationContext.Current;
            try
            {
                SynchronizationContext.SetSynchronizationContext(null);
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();

                var release = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.2",
                    AssetName = "O-Lock-Lite.zip",
                    DownloadUrl = "https://example.com/O-Lock-Lite.zip"
                };

                using var window = new UpdateWindow(release, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                window.RenderCheckResultForTest(release);

                // 场景 1: StartDownloadAndInstallAsync 在 await executor 之前因 statusLabel.Text 写入抛错 -> 必须释放 activeUpdateCount，不泄漏 Updating
                int installExecutorCalls = 0;
                window.installExecutorForTest = (_, _, _, _) =>
                {
                    installExecutorCalls++;
                    return Task.CompletedTask;
                };
                bool throwNextInstallStatus = true;
                EventHandler onInstallStatusChanged = (_, _) =>
                {
                    if (throwNextInstallStatus)
                    {
                        throwNextInstallStatus = false;
                        throw new InvalidOperationException("Simulated pre-executor download UI exception");
                    }
                };
                window.StatusLabelForTest.TextChanged += onInstallStatusChanged;
                try
                {
                    await window.RunInstallForTestAsync();
                }
                finally
                {
                    window.StatusLabelForTest.TextChanged -= onInstallStatusChanged;
                }

                Assert.Equal(0, installExecutorCalls);
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
                Assert.False(Program.IsApplyingUpdate);
                Assert.False(window.IsDownloadingForTest);
                Assert.True(window.RecheckOrCancelButtonEnabledForTest);

                // 场景 2: RunCheckAsync 在 await checkExecutor 之前因 statusLabel.Text 写入抛错 -> 必须复位 isCheckingUpdate 并恢复重检按钮
                int checkExecutorCalls = 0;
                window.checkExecutorForTest = _ =>
                {
                    checkExecutorCalls++;
                    return Task.FromResult(release);
                };
                bool throwNextCheckStatus = true;
                EventHandler onCheckStatusChanged = (_, _) =>
                {
                    if (throwNextCheckStatus)
                    {
                        throwNextCheckStatus = false;
                        throw new InvalidOperationException("Simulated pre-executor check UI exception");
                    }
                };
                window.StatusLabelForTest.TextChanged += onCheckStatusChanged;
                try
                {
                    await window.RunCheckForTestAsync();
                }
                finally
                {
                    window.StatusLabelForTest.TextChanged -= onCheckStatusChanged;
                }

                Assert.Equal(0, checkExecutorCalls);
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
                Assert.False(window.IsCheckingUpdateForTest);
                Assert.True(window.RecheckOrCancelButtonEnabledForTest);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
            }
        }

        private static byte[] CreateFakePeBytes(byte marker)
        {
            byte[] buf = new byte[60 * 1024];
            buf[0] = 0x4D; // 'M'
            buf[1] = 0x5A; // 'Z'
            buf[2] = marker;
            return buf;
        }

        private static string CreateZipWithExe(string stagingDir, byte[] peBytes)
        {
            Directory.CreateDirectory(stagingDir);
            string zipPath = Path.Combine(stagingDir, "O-Lock-Lite.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("OLock.exe");
                using var s = entry.Open();
                s.Write(peBytes, 0, peBytes.Length);
            }
            return zipPath;
        }

        private sealed class SteppingChunkStream : Stream
        {
            private readonly int chunkSize;
            private int remainingChunks;
            private readonly Action onChunkRead;

            public SteppingChunkStream(int chunkSize, int chunkCount, Action onChunkRead)
            {
                this.chunkSize = chunkSize;
                remainingChunks = chunkCount;
                this.onChunkRead = onChunkRead;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (remainingChunks <= 0)
                    return ValueTask.FromResult(0);
                remainingChunks--;
                onChunkRead();
                return ValueTask.FromResult(Math.Min(chunkSize, buffer.Length));
            }
        }

        private sealed class SyncProgress<T> : IProgress<T>
        {
            private readonly Action<T> onReport;
            public SyncProgress(Action<T> onReport) => this.onReport = onReport;
            public void Report(T value) => onReport(value);
        }

        private sealed class StalledReadStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
        }
    }
}
