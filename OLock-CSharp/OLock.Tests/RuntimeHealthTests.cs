using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using OLock;

namespace OLock.Tests
{
    // 共享运行时健康探测、--runtime-restart 启动参数与 S3 唤醒/ThreadException 自重启护栏测试
    [Collection("GlobalState")]
    public class RuntimeHealthTests
    {
        [Fact]
        public void IsSharedRuntimeHealthy_ChecksBothNetCoreAndWindowsDesktopDepsJson()
        {
            string coreDll = @"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\8.0.34\System.Private.CoreLib.dll";
            string desktopDll = @"C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App\8.0.34\System.Windows.Forms.dll";
            string coreDeps = @"C:\Program Files\dotnet\shared\Microsoft.NETCore.App\8.0.34\Microsoft.NETCore.App.deps.json";
            string desktopDeps = @"C:\Program Files\dotnet\shared\Microsoft.WindowsDesktop.App\8.0.34\Microsoft.WindowsDesktop.App.deps.json";

            // 两者均存在 -> 健康
            Assert.True(Program.IsSharedRuntimeHealthy(
                coreDll,
                desktopDll,
                p => string.Equals(p, coreDeps, StringComparison.OrdinalIgnoreCase)
                  || string.Equals(p, desktopDeps, StringComparison.OrdinalIgnoreCase)));

            // 缺失 NETCore.App deps.json -> 不健康
            Assert.False(Program.IsSharedRuntimeHealthy(
                coreDll,
                desktopDll,
                p => string.Equals(p, desktopDeps, StringComparison.OrdinalIgnoreCase)));

            // 缺失 WindowsDesktop.App deps.json -> 不健康
            Assert.False(Program.IsSharedRuntimeHealthy(
                coreDll,
                desktopDll,
                p => string.Equals(p, coreDeps, StringComparison.OrdinalIgnoreCase)));

            // Full 自包含单文件：Assembly.Location 为空 -> 视为健康且不触碰文件系统
            int existsCalls = 0;
            Assert.True(Program.IsSharedRuntimeHealthy(
                string.Empty,
                string.Empty,
                _ => { existsCalls++; return false; }));
            Assert.Equal(0, existsCalls);

            // 混合边界：一侧为空、一侧缺失 -> 仍能捕获缺失侧
            Assert.False(Program.IsSharedRuntimeHealthy(
                string.Empty,
                desktopDll,
                _ => false));

            // 当前真实测试宿主运行时应判定为健康
            Assert.True(Program.IsSharedRuntimeHealthy());
        }

        [Fact]
        public void ParseStartupArgs_ClassifiesRuntimeRestartUpdatedAndTestFlags()
        {
            var runtimeRestart = Program.ParseStartupArgs(new[] { "--RUNTIME-RESTART" });
            Assert.True(runtimeRestart.IsRuntimeRestart);
            Assert.False(runtimeRestart.IsUpdatedRestart);
            Assert.False(runtimeRestart.OpenTestWindow);
            Assert.True(runtimeRestart.ShouldWaitForSingleInstance);
            Assert.True(runtimeRestart.ShouldSkipStartupUpdateCheck);

            var updatedRestart = Program.ParseStartupArgs(new[] { "--updated" });
            Assert.True(updatedRestart.IsUpdatedRestart);
            Assert.False(updatedRestart.IsRuntimeRestart);
            Assert.True(updatedRestart.ShouldWaitForSingleInstance);
            Assert.False(updatedRestart.ShouldSkipStartupUpdateCheck);

            var testLaunch = Program.ParseStartupArgs(new[] { "--test" });
            Assert.True(testLaunch.OpenTestWindow);
            Assert.False(testLaunch.ShouldWaitForSingleInstance);
            Assert.False(testLaunch.ShouldSkipStartupUpdateCheck);

            var empty = Program.ParseStartupArgs(Array.Empty<string>());
            Assert.False(empty.IsUpdatedRestart);
            Assert.False(empty.IsRuntimeRestart);
            Assert.False(empty.OpenTestWindow);
            Assert.False(empty.ShouldWaitForSingleInstance);
            Assert.False(empty.ShouldSkipStartupUpdateCheck);
        }

        [Fact]
        public void ContainsFileNotFoundException_DetectsDirectWrappedAndAggregate()
        {
            Assert.False(Program.ContainsFileNotFoundException(null));
            Assert.False(Program.ContainsFileNotFoundException(new InvalidOperationException("other")));
            Assert.True(Program.ContainsFileNotFoundException(new FileNotFoundException("missing", "System.Diagnostics.FileVersionInfo")));
            Assert.True(Program.ContainsFileNotFoundException(
                new TargetInvocationException(new FileNotFoundException("missing", "System.Text.Encoding.CodePages"))));
            Assert.True(Program.ContainsFileNotFoundException(
                new AggregateException(new InvalidOperationException("a"), new FileNotFoundException("missing"))));
        }

        [Fact]
        public void OnPowerModeChanged_WhenSharedRuntimeMissing_RestartsWithRuntimeRestartArgAndLogsUnderApp()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_runtime_resume_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_fake_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevTimer = Program.monitorTimer;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            using var testTimer = new System.Windows.Forms.Timer();
            int? spawnedPid = null;
            ProcessStartInfo? capturedStartInfo = null;
            int exitCalls = 0;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.monitor.ForceOnlineForDrill();
                Program.monitorTimer = testTimer;
                testTimer.Start();
                TrayUI.InitTrayIcon();

                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 80;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = psi =>
                {
                    capturedStartInfo = psi;
                    var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = "/D /C ping 127.0.0.1 -n 6 >nul",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    spawnedPid = proc?.Id;
                    return proc;
                };

                Program.OnPowerModeChanged(null!, new PowerModeChangedEventArgs(PowerModes.Resume));

                Assert.True(Program.monitor.IsWaitingForApp);
                Assert.NotNull(capturedStartInfo);
                Assert.Equal(fakeExe, capturedStartInfo!.FileName);
                Assert.Equal(Program.RuntimeRestartArg, capturedStartInfo.Arguments);
                Assert.True(Program.IsShuttingDown);
                Assert.Equal(1, exitCalls);
                Assert.Null(TrayUI.TrayIconForTest);

                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Contains(lines, l => l.Contains("[App]") && l.Contains("restarting onto current runtime"));
                Assert.DoesNotContain(lines, l => l.Contains("[Update]"));
            }
            finally
            {
                KillProcessIfAlive(spawnedPid);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                TrayUI.DisposeTrayIcon();
                testTimer.Stop();
                Program.monitorTimer = prevTimer;
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void OnPowerModeChanged_WhenSharedRuntimeHealthy_DoesNotRestart()
        {
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevStarter = Program.processStarter;
            int starterCalls = 0;

            try
            {
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.monitor.ForceOnlineForDrill();
                Program.sharedRuntimeHealthProbe = () => true;
                Program.processStarter = _ => { starterCalls++; return null; };

                Program.OnPowerModeChanged(null!, new PowerModeChangedEventArgs(PowerModes.Resume));

                Assert.True(Program.monitor.IsWaitingForApp);
                Assert.Equal(0, starterCalls);
                Assert.False(Program.IsShuttingDown);
            }
            finally
            {
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.processStarter = prevStarter;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
            }
        }

        [Fact]
        public async Task TryRestartForRuntimeRefresh_RespectsAllGuardsWithoutConsumingOneShotToken()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_rt_guards_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string fakeExe = Path.Combine(tempDir, "OLock.exe");
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevTimer = Program.monitorTimer;
            var prevExecutor = Program.lockExecutor;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            using var testTimer = new System.Windows.Forms.Timer();
            FileStream? avLockStream = null;
            int starterCalls = 0;
            int exitCalls = 0;

            try
            {
                byte[] originalPe = new byte[60 * 1024];
                originalPe[0] = 0x4D;
                originalPe[1] = 0x5A;
                await File.WriteAllBytesAsync(fakeExe, originalPe);

                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.monitorTimer = testTimer;
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };

                // 护栏 1: DrillActive
                Program.StartDrill();
                Assert.False(Program.TryRestartForRuntimeRefresh("guard-drill"));
                Assert.Equal(0, starterCalls);
                Program.EndDrill(waitReconnect: false);

                // 护栏 2: UpdateForm.IsApplyingUpdate
                UpdateForm.NotifyApplyStateChanged(true);
                try
                {
                    Assert.False(Program.TryRestartForRuntimeRefresh("guard-applying"));
                    Assert.Equal(0, starterCalls);
                }
                finally
                {
                    UpdateForm.NotifyApplyStateChanged(false);
                }

                // 护栏 3: IsShuttingDown
                Program.ShutdownForExit();
                Assert.False(Program.TryRestartForRuntimeRefresh("guard-shutting-down"));
                Assert.Equal(0, starterCalls);
                Program.ResetShutdownStateForTest();
                Program.monitorTimer = testTimer;

                // 护栏 4: UpdateService.PendingManualRecovery (经真实回滚失败置位)
                string staging = Path.Combine(tempDir, ".olock_update_guard");
                Directory.CreateDirectory(staging);
                string zipPath = Path.Combine(staging, "O-Lock-Lite.zip");
                using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    var entry = archive.CreateEntry("OLock.exe");
                    using var s = entry.Open();
                    s.Write(originalPe, 0, originalPe.Length);
                }
                Program.processStarter = psi =>
                {
                    avLockStream = new FileStream(psi.FileName, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    throw new System.ComponentModel.Win32Exception("Locked by AV");
                };
                await Assert.ThrowsAsync<IOException>(() =>
                    UpdateService.ApplyDownloadedZipAsync(zipPath, fakeExe, staging));
                Assert.True(UpdateService.PendingManualRecovery);
                avLockStream?.Dispose();
                avLockStream = null;

                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };
                Assert.False(Program.TryRestartForRuntimeRefresh("guard-manual-recovery"));
                Assert.Equal(0, starterCalls);

                // 清除所有瞬态护栏后，单次重试配额尚未被消耗，本次应正常执行自重启
                UpdateService.ResetRecoveryStateForTest();
                Assert.True(Program.TryRestartForRuntimeRefresh("guards-cleared"));
                Assert.Equal(1, starterCalls);
                Assert.Equal(1, exitCalls);
            }
            finally
            {
                avLockStream?.Dispose();
                if (Program.DrillActive) Program.EndDrill(waitReconnect: false);
                UpdateService.ResetRecoveryStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                testTimer.Stop();
                Program.monitorTimer = prevTimer;
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Program.lockExecutor = prevExecutor;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void TryRestartForRuntimeRefresh_WhenChildExitsImmediately_PreservesProcessAndEnforcesOncePerProcessGuard()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_rt_fail_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_rt_fail_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevTimer = Program.monitorTimer;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            using var testTimer = new System.Windows.Forms.Timer();
            int starterCalls = 0;
            int exitCalls = 0;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.monitorTimer = testTimer;
                testTimer.Start();
                TrayUI.InitTrayIcon();

                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 2000;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ =>
                {
                    starterCalls++;
                    return Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = "/D /C exit 1",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                };

                // 首次尝试：子进程探测期内立即退出 -> 返回 false，保留托盘与监控
                Assert.False(Program.TryRestartForRuntimeRefresh("immediate-crash"));
                Assert.Equal(1, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.True(testTimer.Enabled);
                Assert.NotNull(TrayUI.TrayIconForTest);
                Assert.True(TrayUI.TrayIconForTest!.Visible);

                // 二次尝试：受单进程仅尝试一次护栏保护，绝不重复拉起进程避免循环重启
                Assert.False(Program.TryRestartForRuntimeRefresh("second-attempt"));
                Assert.Equal(1, starterCalls);

                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Contains(lines, l => l.Contains("ERROR:") && l.Contains("[App]") && l.Contains("exited immediately"));
            }
            finally
            {
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                TrayUI.DisposeTrayIcon();
                testTimer.Stop();
                Program.monitorTimer = prevTimer;
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void HandleUnhandledUiException_RestartsOnlyWhenFileNotFoundCoincidesWithMissingRuntime()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_ui_ex_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_ui_ex_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            int starterCalls = 0;
            int exitCalls = 0;
            string? capturedArgs = null;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = psi =>
                {
                    starterCalls++;
                    capturedArgs = psi.Arguments;
                    return Process.GetCurrentProcess();
                };

                // 情况 1: 运行时健康 + FileNotFoundException -> 仅写日志不重启
                Program.sharedRuntimeHealthProbe = () => true;
                Program.HandleUnhandledUiException(new FileNotFoundException("ordinary missing file"));
                Assert.Equal(0, starterCalls);
                Assert.False(Program.IsShuttingDown);

                // 情况 2: 运行时缺失 + 非 FileNotFoundException -> 仅写日志不重启
                Program.sharedRuntimeHealthProbe = () => false;
                Program.HandleUnhandledUiException(new InvalidOperationException("unrelated UI error"));
                Assert.Equal(0, starterCalls);
                Assert.False(Program.IsShuttingDown);

                // 情况 3: 运行时缺失 + FileNotFoundException（即便被包装）-> 触发 --runtime-restart
                Program.HandleUnhandledUiException(new TargetInvocationException(
                    new FileNotFoundException("Could not load file or assembly", "System.Diagnostics.FileVersionInfo")));
                Assert.Equal(1, starterCalls);
                Assert.Equal(1, exitCalls);
                Assert.Equal(Program.RuntimeRestartArg, capturedArgs);
                Assert.True(Program.IsShuttingDown);
            }
            finally
            {
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void HandleUnhandledUiException_InsideTrayMenuClick_DefersRestartUntilClickStackUnwinds()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_ui_defer_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_ui_defer_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            var prevSyncCtx = SynchronizationContext.Current;
            var deferredCtx = new DeferredSyncContext();
            int starterCalls = 0;
            int exitCalls = 0;
            bool menuAliveAfterHandler = false;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                SynchronizationContext.SetSynchronizationContext(deferredCtx);
                Program.SetMainUiContextForTest(deferredCtx);
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                TrayUI.InitTrayIcon();

                var menu = TrayUI.TrayIconForTest!.ContextMenuStrip!;
                var syntheticItem = new ToolStripMenuItem("Trigger");
                syntheticItem.Click += (_, _) =>
                {
                    // 模拟 ContextMenuStrip 点击回调中抛出 FileNotFoundException 被 Application.ThreadException 同步接管
                    Program.HandleUnhandledUiException(new FileNotFoundException("missing", "System.Diagnostics.FileVersionInfo"));
                    menuAliveAfterHandler = !menu.IsDisposed;
                };
                menu.Items.Add(syntheticItem);

                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };

                syntheticItem.PerformClick();

                // 点击事件栈退出前，严禁同步销毁正在派发消息的 ContextMenuStrip 或阻塞 400ms
                Assert.True(menuAliveAfterHandler);
                Assert.False(menu.IsDisposed);
                Assert.Equal(0, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.Equal(1, deferredCtx.PendingCount);

                // 消息循环下一拍消费投递回调后，正常执行热重启与资源销毁
                deferredCtx.FlushAll();
                Assert.Equal(1, starterCalls);
                Assert.Equal(1, exitCalls);
                Assert.True(Program.IsShuttingDown);
                Assert.True(menu.IsDisposed);
                Assert.Null(TrayUI.TrayIconForTest);
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                TrayUI.DisposeTrayIcon();
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void OnPowerModeChanged_OnUiThreadWithMainUiContext_ResetsMonitorImmediatelyAndDefersRestart()
        {
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_resume_defer_{Guid.NewGuid():N}.exe");
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            var prevSyncCtx = SynchronizationContext.Current;
            var deferredCtx = new DeferredSyncContext();
            int starterCalls = 0;
            int exitCalls = 0;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                // 模拟 WM_POWERBROADCAST 在 UI 线程触发（SynchronizationContext.Current == mainUiContext）
                SynchronizationContext.SetSynchronizationContext(deferredCtx);
                Program.SetMainUiContextForTest(deferredCtx);
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.monitor.ForceOnlineForDrill();

                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };

                Program.OnPowerModeChanged(null!, new PowerModeChangedEventArgs(PowerModes.Resume));

                // 监控状态必须同步复位，但热重启（含 400ms 探测与 Application.Exit）推迟到下一拍，避免阻塞 WM_POWERBROADCAST
                Assert.True(Program.monitor.IsWaitingForApp);
                Assert.Equal(0, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.Equal(1, deferredCtx.PendingCount);

                deferredCtx.FlushAll();
                Assert.Equal(1, starterCalls);
                Assert.Equal(1, exitCalls);
                Assert.True(Program.IsShuttingDown);
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void UpdateWindow_WhenInstallThrowsZipFileNotFoundOnBrokenRuntime_SchedulesRuntimeRestart()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_upd_zip_fnf_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_upd_zip_fnf_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            var prevSyncCtx = SynchronizationContext.Current;
            var deferredCtx = new DeferredSyncContext();
            int starterCalls = 0;
            int exitCalls = 0;
            string? capturedArgs = null;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                SynchronizationContext.SetSynchronizationContext(deferredCtx);
                Program.SetMainUiContextForTest(deferredCtx);
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = psi =>
                {
                    starterCalls++;
                    capturedArgs = psi.Arguments;
                    return Process.GetCurrentProcess();
                };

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
                window.Show();
                window.RenderCheckResultForTest(release);
                window.installExecutorForTest = (_, _, _, _) =>
                    Task.FromException(new FileNotFoundException(
                        "Could not load file or assembly",
                        "System.IO.Compression.ZipFile, Version=8.0.0.0"));

                Task installTask = window.RunInstallForTestAsync();
                deferredCtx.FlushAll();
                Assert.True(installTask.IsCompletedSuccessfully);

                // StartDownloadAndInstallAsync 的 catch 已清掉 IsApplyingUpdate 并投递 --runtime-restart
                Assert.False(UpdateForm.IsApplyingUpdate);
                Assert.Equal(1, starterCalls);
                Assert.Equal(1, exitCalls);
                Assert.Equal(Program.RuntimeRestartArg, capturedArgs);
                Assert.True(Program.IsShuttingDown);
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                SynchronizationContext.SetSynchronizationContext(prevSyncCtx);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void ScheduleRuntimeRefreshRestart_WhenNoUiContextOrPostThrowsAndDirectFallbackDisabled_DoesNotRestart()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_sched_nofb_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_sched_nofb_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            int starterCalls = 0;
            int exitCalls = 0;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ =>
                {
                    starterCalls++;
                    return Process.GetCurrentProcess();
                };

                // 场景 1：无 UI 上下文且禁止直接同步回退 -> 不得重启
                Program.SetMainUiContextForTest(null);
                Program.ScheduleRuntimeRefreshRestart("bg without ui", allowDirectFallbackWhenNoUiContext: false);
                Assert.Equal(0, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);

                // 场景 2：UI 上下文 Post 抛异常且禁止直接同步回退 -> 吞错记日志且不得重启
                var throwingCtx = new ThrowingSyncContext();
                Program.SetMainUiContextForTest(throwingCtx);
                Program.ScheduleRuntimeRefreshRestart("bg post throw", allowDirectFallbackWhenNoUiContext: false);
                Assert.Equal(1, throwingCtx.PostAttempts);
                Assert.Equal(0, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.Contains("Failed to schedule runtime refresh restart on UI context", File.ReadAllText(tempLog));
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void ScheduleRuntimeRefreshRestart_FromNonUiThread_NeverFallsBackSynchronouslyWhenPostThrowsOrUiContextMissing()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_sched_nonui_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_sched_nonui_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            int starterCalls = 0;
            int exitCalls = 0;
            int uiThreadId = Environment.CurrentManagedThreadId;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ =>
                {
                    starterCalls++;
                    return Process.GetCurrentProcess();
                };

                // 场景 1：非 UI 线程调用且 Post 抛错，即使 allowDirectFallbackWhenNoUiContext=true 也不得在非 UI 线程同步回退
                var throwingCtx = new ThrowingSyncContext();
                Program.SetMainUiContextForTest(throwingCtx, uiThreadId);
                int workerThreadId = RunOnDedicatedBackgroundThread(() =>
                {
                    Program.ScheduleRuntimeRefreshRestart("worker post throw", allowDirectFallbackWhenNoUiContext: true);
                    return Environment.CurrentManagedThreadId;
                });
                Assert.NotEqual(uiThreadId, workerThreadId);
                Assert.Equal(1, throwingCtx.PostAttempts);
                Assert.Equal(0, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);

                // 场景 2：非 UI 线程调用且 mainUiContext==null（已记录主 UI 线程 ID），同样不得跨线程同步执行退出/释放互斥锁
                Program.SetMainUiContextForTest(null, uiThreadId);
                int workerThreadId2 = RunOnDedicatedBackgroundThread(() =>
                {
                    Program.ScheduleRuntimeRefreshRestart("worker null ctx", allowDirectFallbackWhenNoUiContext: true);
                    return Environment.CurrentManagedThreadId;
                });
                Assert.NotEqual(uiThreadId, workerThreadId2);
                Assert.Equal(0, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void OnPowerModeChanged_WhenPostThrowsFromNonUiThread_CatchesAndLogsWithoutCrashing()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_power_post_throw_{Guid.NewGuid():N}.log");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevStarter = Program.processStarter;
            int starterCalls = 0;
            int uiThreadId = Environment.CurrentManagedThreadId;

            try
            {
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.sharedRuntimeHealthProbe = () => false;
                Program.processStarter = _ =>
                {
                    starterCalls++;
                    return Process.GetCurrentProcess();
                };

                var throwingCtx = new ThrowingSyncContext();
                Program.SetMainUiContextForTest(throwingCtx, uiThreadId);

                int workerThreadId = RunOnDedicatedBackgroundThread(() =>
                {
                    Program.OnPowerModeChanged(null!, new PowerModeChangedEventArgs(PowerModes.Resume));
                    return Environment.CurrentManagedThreadId;
                });

                Assert.NotEqual(uiThreadId, workerThreadId);
                Assert.Equal(1, throwingCtx.PostAttempts);
                Assert.Equal(0, starterCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.Contains("Failed to dispatch power resume to UI thread", File.ReadAllText(tempLog));
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.processStarter = prevStarter;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public async Task UpdateService_CheckForUpdateAsync_WhenFileNotFoundOnBrokenRuntime_SchedulesDeferredRestartWithoutDirectFallback()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_upd_check_fnf_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_upd_check_fnf_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevApiGet = UpdateService.releaseApiGetAsync;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            int starterCalls = 0;
            int exitCalls = 0;
            string? capturedArgs = null;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.ResetShutdownStateForTest();
                Program.ResetRuntimeRestartStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = psi =>
                {
                    starterCalls++;
                    capturedArgs = psi.Arguments;
                    return Process.GetCurrentProcess();
                };
                UpdateService.releaseApiGetAsync = (_, _) =>
                    Task.FromException<HttpResponseMessage>(new FileNotFoundException(
                        "Could not load file or assembly",
                        "System.Net.Sockets, Version=8.0.0.0"));

                // 无 UI 上下文时：allowDirectFallbackWhenNoUiContext=false，不得在后台线程直接回退重启
                Program.SetMainUiContextForTest(null);
                var resultWithoutUi = await UpdateService.CheckForUpdateAsync();
                Assert.Equal(UpdateCheckStatus.Failed, resultWithoutUi.Status);
                Assert.Equal(0, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);

                // 有 UI 上下文时：投递到 UI 上下文队列延迟执行 --runtime-restart，不在后台线程直接触发
                var deferredCtx = new DeferredSyncContext();
                Program.SetMainUiContextForTest(deferredCtx);
                var resultWithUi = await UpdateService.CheckForUpdateAsync();
                Assert.Equal(UpdateCheckStatus.Failed, resultWithUi.Status);
                Assert.Equal(0, starterCalls);
                Assert.Equal(1, deferredCtx.PendingCount);

                deferredCtx.FlushAll();
                Assert.Equal(1, starterCalls);
                Assert.Equal(1, exitCalls);
                Assert.Equal(Program.RuntimeRestartArg, capturedArgs);
                Assert.True(Program.IsShuttingDown);
            }
            finally
            {
                UpdateService.releaseApiGetAsync = prevApiGet;
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetRuntimeRestartStateForTest();
                Program.ResetShutdownStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void RestartIntoUpdatedExecutable_WhenExePathHasNoDirectory_FallsBackWorkingDirectoryToBaseDirectory()
        {
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            ProcessStartInfo? capturedPsi = null;
            int exitCalls = 0;

            try
            {
                Program.ResetShutdownStateForTest();
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = psi =>
                {
                    capturedPsi = psi;
                    return Process.GetCurrentProcess();
                };

                const string relativeExeName = "OLock.exe";
                Assert.Equal(string.Empty, Path.GetDirectoryName(relativeExeName));

                Program.RestartIntoUpdatedExecutable(relativeExeName);

                Assert.NotNull(capturedPsi);
                Assert.Equal(relativeExeName, capturedPsi!.FileName);
                Assert.Equal(Program.UpdatedRestartArg, capturedPsi.Arguments);
                Assert.Equal(AppContext.BaseDirectory, capturedPsi.WorkingDirectory);
                Assert.Equal(1, exitCalls);
                Assert.True(Program.IsShuttingDown);
            }
            finally
            {
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetShutdownStateForTest();
            }
        }

        private sealed class DeferredSyncContext : SynchronizationContext
        {
            private readonly Queue<(SendOrPostCallback Callback, object? State)> queue = new();
            public int PendingCount => queue.Count;

            public override void Post(SendOrPostCallback d, object? state)
                => queue.Enqueue((d, state));

            public void FlushAll()
            {
                while (queue.Count > 0)
                {
                    var item = queue.Dequeue();
                    item.Callback(item.State);
                }
            }
        }

        private sealed class ThrowingSyncContext : SynchronizationContext
        {
            private int postAttempts;
            public int PostAttempts => Volatile.Read(ref postAttempts);

            public override void Post(SendOrPostCallback d, object? state)
            {
                Interlocked.Increment(ref postAttempts);
                throw new InvalidOperationException("Simulated UI SynchronizationContext Post failure");
            }
        }

        private static T RunOnDedicatedBackgroundThread<T>(Func<T> action)
        {
            T result = default!;
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    result = action();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            })
            {
                IsBackground = true
            };
            thread.Start();
            thread.Join();
            if (error != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            return result;
        }

        private static void KillProcessIfAlive(int? pid)
        {
            if (!pid.HasValue) return;
            try
            {
                using var proc = Process.GetProcessById(pid.Value);
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }
}
