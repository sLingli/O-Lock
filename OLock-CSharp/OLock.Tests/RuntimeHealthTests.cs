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
            Assert.True(Program.ContainsFileNotFoundException(new DllNotFoundException("Unable to load DLL 'System.IO.Compression.Native'")));
            Assert.True(Program.ContainsFileNotFoundException(new FileLoadException("Could not load file or assembly 'System.Text.Json'")));
            Assert.True(Program.ContainsFileNotFoundException(
                new TargetInvocationException(new FileNotFoundException("missing", "System.Text.Encoding.CodePages"))));
            Assert.True(Program.ContainsFileNotFoundException(
                new TargetInvocationException(new DllNotFoundException("missing native dll"))));
            Assert.True(Program.ContainsFileNotFoundException(
                new AggregateException(new InvalidOperationException("a"), new FileNotFoundException("missing"))));
            Assert.True(Program.ContainsFileNotFoundException(
                new AggregateException(new InvalidOperationException("a"), new FileLoadException("bad load"))));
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
                Program.BindCurrentThreadAsMainUiForTest();
                Program.ResetLifecycleStateForTest();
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
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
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
                Program.BindCurrentThreadAsMainUiForTest();
                Program.ResetLifecycleStateForTest();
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
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.processStarter = prevStarter;
                Program.ResetLifecycleStateForTest();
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

                Program.BindCurrentThreadAsMainUiForTest();
                Program.ResetLifecycleStateForTest();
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

                // await 之后延续线程可能切换，重新绑定当前测试线程为主 UI 线程
                Program.BindCurrentThreadAsMainUiForTest();
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };
                Assert.False(Program.TryRestartForRuntimeRefresh("guard-manual-recovery"));
                Assert.Equal(0, starterCalls);

                // 清除所有瞬态护栏后，重试配额尚未被消耗，本次应正常执行自重启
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
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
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
                Program.BindCurrentThreadAsMainUiForTest();
                Program.ResetLifecycleStateForTest();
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

                // 二次尝试：冷却期内被熔断器拦截，绝不重复拉起进程避免循环重启
                Assert.False(Program.TryRestartForRuntimeRefresh("second-attempt"));
                Assert.Equal(1, starterCalls);

                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Contains(lines, l => l.Contains("ERROR:") && l.Contains("[App]") && l.Contains("exited immediately"));
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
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
                Program.BindCurrentThreadAsMainUiForTest();
                Program.ResetLifecycleStateForTest();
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
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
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
            var deferredCtx = new SharedDeferredSyncContext();
            int starterCalls = 0;
            int exitCalls = 0;
            bool menuAliveAfterHandler = false;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                SynchronizationContext.SetSynchronizationContext(deferredCtx);
                Program.SetMainUiContextForTest(deferredCtx);
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
            var deferredCtx = new SharedDeferredSyncContext();
            int starterCalls = 0;
            int exitCalls = 0;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                // 模拟 WM_POWERBROADCAST 在 UI 线程触发（SynchronizationContext.Current == mainUiContext）
                SynchronizationContext.SetSynchronizationContext(deferredCtx);
                Program.SetMainUiContextForTest(deferredCtx);
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
            var deferredCtx = new SharedDeferredSyncContext();
            int starterCalls = 0;
            int exitCalls = 0;
            string? capturedArgs = null;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                SynchronizationContext.SetSynchronizationContext(deferredCtx);
                Program.SetMainUiContextForTest(deferredCtx);
                Program.ResetLifecycleStateForTest();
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
                bool enteredApply = false;
                bool wasApplyingBeforeThrow = false;
                window.installExecutorForTest = (_, _, _, tryEnterApply) =>
                {
                    enteredApply = tryEnterApply != null && tryEnterApply();
                    wasApplyingBeforeThrow = UpdateForm.IsApplyingUpdate;
                    return Task.FromException(new FileNotFoundException(
                        "Could not load file or assembly",
                        "System.IO.Compression.ZipFile, Version=8.0.0.0"));
                };

                Task installTask = window.RunInstallForTestAsync();
                Assert.True(installTask.IsCompletedSuccessfully);
                Assert.True(enteredApply);
                Assert.True(wasApplyingBeforeThrow);

                // StartDownloadAndInstallAsync 的 catch 已清掉 IsApplyingUpdate 并仅投递延迟重启（尚未同步执行）
                Assert.False(UpdateForm.IsApplyingUpdate);
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
                Assert.Equal(0, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.True(deferredCtx.PendingCount >= 1);

                deferredCtx.FlushAll();
                Assert.Equal(1, starterCalls);
                Assert.Equal(1, exitCalls);
                Assert.Equal(Program.RuntimeRestartArg, capturedArgs);
                Assert.True(Program.IsShuttingDown);
                // 迟到的 LockUiForApply 不得覆盖失败状态文案或锁死按钮
                Assert.DoesNotContain(Localization.Tr("update_applying"), window.StatusLabelTextForTest);
                Assert.True(window.CloseButtonEnabledForTest);
                Assert.True(window.RecheckOrCancelButtonEnabledForTest);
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
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
                var deferredCtx = new SharedDeferredSyncContext();
                Program.SetMainUiContextForTest(deferredCtx);
                var resultWithUi = await UpdateService.CheckForUpdateAsync();
                Assert.Equal(UpdateCheckStatus.Failed, resultWithUi.Status);
                Assert.Equal(0, starterCalls);
                Assert.Equal(1, deferredCtx.PendingCount);

                // await 之后模拟主 UI 线程消费投递队列
                Program.BindCurrentThreadAsMainUiForTest(deferredCtx);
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
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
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
                Program.ResetLifecycleStateForTest();
            }
        }

        [Fact]
        public void HandlePostStartupRuntimeHealthCheck_WhenStillUnhealthyAfterRuntimeRestart_PermanentlyTripsBreakerAndLogsError()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_h4_breaker_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_h4_breaker_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            long fakeNow = 10_000;
            int starterCalls = 0;
            int probeCalls = 0;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.runtimeRestartClockMs = () => fakeNow;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => { };
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };

                // 非 --runtime-restart 启动不触发启动复检，也不消耗健康探针
                Program.sharedRuntimeHealthProbe = () => { probeCalls++; return false; };
                Assert.True(Program.HandlePostStartupRuntimeHealthCheck(new Program.StartupLaunchOptions { IsRuntimeRestart = false }));
                Assert.Equal(0, probeCalls);
                Assert.False(Program.IsRuntimeRestartPermanentlyTrippedForTest);

                // --runtime-restart 且运行时健康 -> 返回 true 且不熔断
                Program.sharedRuntimeHealthProbe = () => { probeCalls++; return true; };
                Assert.True(Program.HandlePostStartupRuntimeHealthCheck(new Program.StartupLaunchOptions { IsRuntimeRestart = true }));
                Assert.Equal(1, probeCalls);
                Assert.False(Program.IsRuntimeRestartPermanentlyTrippedForTest);

                // --runtime-restart 但运行时仍缺失 -> 返回 false、记录 [App] ERROR 并永久熔断
                Program.sharedRuntimeHealthProbe = () => { probeCalls++; return false; };
                Assert.False(Program.HandlePostStartupRuntimeHealthCheck(new Program.StartupLaunchOptions { IsRuntimeRestart = true }));
                Assert.True(Program.IsRuntimeRestartPermanentlyTrippedForTest);

                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Contains(lines, l => l.Contains("ERROR:") && l.Contains("[App]") && l.Contains(Program.RuntimeRestartArg));

                // 即使推进时钟数小时，ScheduleRuntimeRefreshRestart 也不得向 UI 投递，TryRestartForRuntimeRefresh 也必须拒绝
                fakeNow += (long)TimeSpan.FromHours(12).TotalMilliseconds;
                var deferredCtx = new SharedDeferredSyncContext();
                Program.BindCurrentThreadAsMainUiForTest(deferredCtx);
                int probesBeforeSchedule = probeCalls;
                Program.ScheduleRuntimeRefreshRestart("S3 Resume after H4 trip");
                Assert.Equal(probesBeforeSchedule, probeCalls);
                Assert.Equal(0, deferredCtx.PendingCount);
                Assert.False(Program.TryRestartForRuntimeRefresh("direct after H4 trip"));
                Assert.Equal(0, starterCalls);
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void RuntimeRestartBreaker_EnforcesCooldownShortCircuitsSchedulingAndCapsMaxRetries()
        {
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_m3_cooldown_{Guid.NewGuid():N}.exe");
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            long fakeNow = 100_000;
            int starterCalls = 0;
            int probeCalls = 0;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                var deferredCtx = new SharedDeferredSyncContext();
                Program.BindCurrentThreadAsMainUiForTest(deferredCtx);
                Program.runtimeRestartClockMs = () => fakeNow;
                Program.sharedRuntimeHealthProbe = () => { probeCalls++; return false; };
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => { };
                Program.processStarter = _ => { starterCalls++; return null; }; // 模拟拉起失败

                // 第 1 次失败：进入冷却期，随后 ScheduleRuntimeRefreshRestart 短路不投递也不探测
                Assert.False(Program.TryRestartForRuntimeRefresh("attempt-1"));
                Assert.Equal(1, starterCalls);

                int probesBeforeCooldown = probeCalls;
                fakeNow += (long)Program.RuntimeRestartCooldown.TotalMilliseconds - 1;
                Program.ScheduleRuntimeRefreshRestart("during-cooldown");
                Assert.Equal(probesBeforeCooldown, probeCalls);
                Assert.Equal(0, deferredCtx.PendingCount);
                Assert.False(Program.TryRestartForRuntimeRefresh("attempt-1-cooldown"));
                Assert.Equal(1, starterCalls);

                // 跨过冷却期后允许第 2 次、第 3 次重试
                fakeNow += 1;
                Program.ScheduleRuntimeRefreshRestart("after-cooldown-2");
                Assert.Equal(1, deferredCtx.PendingCount);
                deferredCtx.FlushAll();
                Assert.Equal(2, starterCalls);

                fakeNow += (long)Program.RuntimeRestartCooldown.TotalMilliseconds;
                Assert.False(Program.TryRestartForRuntimeRefresh("attempt-3"));
                Assert.Equal(3, starterCalls);

                // 达到最大重试上限 (3 次) 后，即便跨过数小时也永久拦截且不投递 UI
                fakeNow += (long)TimeSpan.FromHours(6).TotalMilliseconds;
                int probesAfterCap = probeCalls;
                Program.ScheduleRuntimeRefreshRestart("after-cap");
                Assert.Equal(probesAfterCap, probeCalls);
                Assert.Equal(0, deferredCtx.PendingCount);
                Assert.False(Program.TryRestartForRuntimeRefresh("attempt-4"));
                Assert.Equal(3, starterCalls);
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void TryRestartForRuntimeRefresh_FailClosedWhenUiThreadUnboundOrNonUiThread_WithoutConsumingQuota()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_m3_uithread_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_m3_uithread_{Guid.NewGuid():N}.exe");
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
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };

                // 场景 1: mainUiThreadId == -1（未绑定主 UI 线程）-> fail-closed 拒绝
                Program.SetMainUiContextForTest(null);
                Assert.False(Program.IsOnMainUiThread());
                Assert.False(Program.TryRestartForRuntimeRefresh("unbound-ui-thread"));
                Assert.Equal(0, starterCalls);

                // 场景 2: 已绑定主 UI 线程，但从后台线程直接调用 -> 拒绝并记录日志
                Program.BindCurrentThreadAsMainUiForTest();
                Assert.True(Program.IsOnMainUiThread());
                bool bgResult = RunOnDedicatedBackgroundThread(() => Program.TryRestartForRuntimeRefresh("bg-thread-direct"));
                Assert.False(bgResult);
                Assert.Equal(0, starterCalls);

                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Contains(lines, l => l.Contains("ERROR:") && l.Contains("[App]") && l.Contains("not on the main UI thread"));

                // 以上拒绝均未消耗熔断器配额，切回主 UI 线程仍可正常触发自重启
                Assert.True(Program.TryRestartForRuntimeRefresh("ui-thread-allowed"));
                Assert.Equal(1, starterCalls);
                Assert.Equal(1, exitCalls);
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void ProcessLifecycleGate_MakesUpdateActivityAndRuntimeRestartMutuallyExclusiveAndDoubleChecksBeforeShutdown()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_h1_gate_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_h1_gate_{Guid.NewGuid():N}.exe");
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
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                var deferredCtx = new SharedDeferredSyncContext();
                Program.BindCurrentThreadAsMainUiForTest(deferredCtx);
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };

                // 场景 1: 更新活动进行中（即便 IsApplyingUpdate 仍为 false）-> 运行时重启必须跳过且不投递 UI
                Assert.True(Program.TryBeginUpdateActivity());
                Assert.Equal(Program.ProcessLifecycleState.Updating, Program.LifecycleState);
                Assert.False(UpdateForm.IsApplyingUpdate);
                Program.ScheduleRuntimeRefreshRestart("during-download");
                Assert.Equal(0, deferredCtx.PendingCount);
                Assert.False(Program.TryRestartForRuntimeRefresh("during-download"));
                Assert.Equal(0, starterCalls);
                Program.EndUpdateActivity();
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);

                // 场景 2: 运行时重启探测窗口 (RuntimeRestarting) 内，并发 TryBeginUpdateActivity 必须被拒绝；
                // 且若探测期间外部将 UpdateForm.IsApplyingUpdate 置位，返回后二次校验必须中止关停
                bool updateAllowedDuringProbe = true;
                Program.ProcessLifecycleState? observedStateDuringProbe = null;
                Program.processStarter = _ =>
                {
                    starterCalls++;
                    observedStateDuringProbe = Program.LifecycleState;
                    updateAllowedDuringProbe = Program.TryBeginUpdateActivity();
                    UpdateForm.NotifyApplyStateChanged(true);
                    return Process.GetCurrentProcess();
                };

                try
                {
                    Assert.False(Program.TryRestartForRuntimeRefresh("probe-double-check"));
                }
                finally
                {
                    UpdateForm.NotifyApplyStateChanged(false);
                }

                Assert.Equal(Program.ProcessLifecycleState.RuntimeRestarting, observedStateDuringProbe);
                Assert.False(updateAllowedDuringProbe);
                Assert.Equal(1, starterCalls);
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);

                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Contains(lines, l => l.Contains("ERROR:") && l.Contains("Aborted runtime refresh shutdown"));
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void TryRestartForRuntimeRefresh_WhenAbortedAfterProbe_TerminatesSpawnedChildProcessAndChecksDrill()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_m2_abort_kill_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_m2_abort_kill_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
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
            int? childPid1 = null;
            int? childPid2 = null;
            int exitCalls = 0;

            static bool IsProcessExited(int pid)
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    return p.HasExited;
                }
                catch (ArgumentException)
                {
                    return true;
                }
            }

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.BindCurrentThreadAsMainUiForTest();
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });
                Program.monitorTimer = testTimer;
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 80;
                Program.exitForUpdateAction = () => exitCalls++;

                // 场景 1 (M2): 探测期间外部切入更新替换态 -> 中止关停并立即终止已拉起的真实子进程
                Program.processStarter = _ =>
                {
                    var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = "/D /C ping 127.0.0.1 -n 10 >nul",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    childPid1 = proc?.Id;
                    UpdateForm.NotifyApplyStateChanged(true);
                    return proc;
                };

                try
                {
                    Assert.False(Program.TryRestartForRuntimeRefresh("abort-kill-apply"));
                }
                finally
                {
                    UpdateForm.NotifyApplyStateChanged(false);
                }

                Assert.NotNull(childPid1);
                Assert.True(IsProcessExited(childPid1!.Value), "Aborted runtime-restart child process must be terminated");
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);

                // 场景 2 (M2): 探测期间进入断开演练 (drillActive) -> 二次复检同样中止关停并终止子进程
                Program.processStarter = _ =>
                {
                    var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        Arguments = "/D /C ping 127.0.0.1 -n 10 >nul",
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    childPid2 = proc?.Id;
                    Program.StartDrill();
                    return proc;
                };

                try
                {
                    Assert.False(Program.TryRestartForRuntimeRefresh("abort-kill-drill"));
                }
                finally
                {
                    if (Program.DrillActive)
                        Program.EndDrill(waitReconnect: false);
                }

                Assert.NotNull(childPid2);
                Assert.True(IsProcessExited(childPid2!.Value), "Child process spawned before drill abort must be terminated");
                Assert.Equal(0, exitCalls);
                Assert.False(Program.IsShuttingDown);
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);

                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Contains(lines, l => l.Contains("ERROR:") && l.Contains("Aborted runtime refresh shutdown") && l.Contains("abort-kill-drill"));
            }
            finally
            {
                KillProcessIfAlive(childPid1);
                KillProcessIfAlive(childPid2);
                if (Program.DrillActive)
                    Program.EndDrill(waitReconnect: false);
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                testTimer.Stop();
                Program.monitorTimer = prevTimer;
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Program.lockExecutor = prevExecutor;
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void DescribeMonitorState_FormatsAllStatesIncludingConfirmTicksProgress()
        {
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;

            try
            {
                Program.config = AppConfig.CreateDefault();
                Program.monitor = new MonitorStateMachine(Program.config, _ => { }, _ => { });

                // WaitingForApp
                Program.monitor.ResetToWaiting();
                Assert.Equal("WaitingForApp", Program.DescribeMonitorState());

                // Warmup without confirm & with confirm Y/4
                Program.monitor.StartWarmup();
                Program.monitor.WarmupRemaining = 25;
                Program.monitor.ConnectConfirmCount = 0;
                Assert.Equal("Warmup(25s)", Program.DescribeMonitorState());

                Program.monitor.ConnectConfirmCount = 2;
                Assert.Equal($"Warmup(25s, confirm 2/{MonitorStateMachine.RequiredConfirmTicks})", Program.DescribeMonitorState());

                // WaitReconnectAfterDrill without confirm & with confirm Y/4
                Program.monitor.EnterPostDrillWaitReconnect();
                Assert.Equal("WaitReconnectAfterDrill", Program.DescribeMonitorState());

                Program.monitor.ConnectConfirmCount = 3;
                Assert.Equal($"WaitReconnectAfterDrill(confirm 3/{MonitorStateMachine.RequiredConfirmTicks})", Program.DescribeMonitorState());

                // Online
                Program.monitor.ForceOnlineForDrill();
                Assert.Equal("Online", Program.DescribeMonitorState());

                // Offline
                Program.monitor.IsOnline = false;
                Program.monitor.OfflineSeconds = 5;
                Assert.Equal("Offline(5s)", Program.DescribeMonitorState());
            }
            finally
            {
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
            }
        }

        [Fact]
        public async Task ParseLatestReleaseJson_WhenMissingRuntimeExceptionOccurs_PropagatesToTriggerRuntimeRestart()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_m4_json_fnf_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_m4_json_fnf_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevApiGet = UpdateService.releaseApiGetAsync;
            var prevParser = UpdateService.jsonDocumentParser;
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
                Program.ResetLifecycleStateForTest();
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

                // 1. 直接调用 ParseLatestReleaseJson 遇到 DllNotFoundException 不得静默吞掉
                UpdateService.jsonDocumentParser = _ => throw new DllNotFoundException("Unable to load native runtime dll");
                Assert.Throws<DllNotFoundException>(() =>
                    UpdateService.ParseLatestReleaseJson("{\"tag_name\":\"v1.6.0\"}", "1.5.1", "Lite"));

                // 2. 经 CheckForUpdateAsync 调用时，异常上浮到外层 catch 触发延迟 --runtime-restart 并返回 Failed
                UpdateService.releaseApiGetAsync = (_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"tag_name\":\"v1.6.0\"}")
                });

                var deferredCtx = new SharedDeferredSyncContext();
                Program.SetMainUiContextForTest(deferredCtx);
                var result = await UpdateService.CheckForUpdateAsync();
                Assert.Equal(UpdateCheckStatus.Failed, result.Status);
                Assert.Equal(0, starterCalls);
                Assert.Equal(1, deferredCtx.PendingCount);

                Program.BindCurrentThreadAsMainUiForTest(deferredCtx);
                deferredCtx.FlushAll();
                Assert.Equal(1, starterCalls);
                Assert.Equal(1, exitCalls);
                Assert.Equal(Program.RuntimeRestartArg, capturedArgs);
            }
            finally
            {
                UpdateService.jsonDocumentParser = prevParser;
                UpdateService.releaseApiGetAsync = prevApiGet;
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExitAction;
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void UpdateWindow_DuringDownloadBeforeApply_BlocksRuntimeRefreshRestartAndRuntimeRestartingBlocksApplyPhase()
        {
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_h1_win_{Guid.NewGuid():N}.exe");
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            var prevSyncCtx = SynchronizationContext.Current;
            var deferredCtx = new SharedDeferredSyncContext();
            int starterCalls = 0;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                SynchronizationContext.SetSynchronizationContext(deferredCtx);
                Program.BindCurrentThreadAsMainUiForTest(deferredCtx);
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => { };
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };

                var release = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.2",
                    AssetName = "O-Lock-Lite.zip",
                    DownloadUrl = "https://example.com/O-Lock-Lite.zip"
                };

                // 场景 1: 下载尚未进入 apply 阶段 (IsApplyingUpdate == false)，但进程已处于 Updating，必须阻止运行时热重启
                using (var window = new UpdateWindow(release, activateOnShow: false) { ShowInTaskbar = false, Opacity = 0 })
                {
                    window.Show();
                    window.RenderCheckResultForTest(release);
                    var downloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    window.installExecutorForTest = (_, _, ct, _) =>
                    {
                        ct.Register(() => downloadGate.TrySetCanceled(ct));
                        return downloadGate.Task;
                    };

                    Task installTask = window.RunInstallForTestAsync();
                    Assert.False(UpdateForm.IsApplyingUpdate);
                    Assert.Equal(Program.ProcessLifecycleState.Updating, Program.LifecycleState);

                    Program.ScheduleRuntimeRefreshRestart("S3 Resume during download");
                    Assert.Equal(0, deferredCtx.PendingCount);
                    Assert.False(Program.TryRestartForRuntimeRefresh("direct during download"));
                    Assert.Equal(0, starterCalls);

                    // 取消下载后恢复 Idle
                    window.SimulateCancelClickForTest();
                    deferredCtx.FlushAll();
                    Assert.True(installTask.IsCompleted);
                    Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
                }

                // 场景 2: TryRestartForRuntimeRefresh 正处于探测期 (RuntimeRestarting) -> 后台线程调用 TryEnterApplyPhaseForTest 必须被拒
                using (var window2 = new UpdateWindow(release, activateOnShow: false) { ShowInTaskbar = false, Opacity = 0 })
                {
                    window2.Show();
                    bool applyEnteredDuringProbe = true;
                    Program.processStarter = _ =>
                    {
                        starterCalls++;
                        applyEnteredDuringProbe = window2.TryEnterApplyPhaseForTest();
                        return Process.GetCurrentProcess();
                    };

                    Assert.True(Program.TryRestartForRuntimeRefresh("h1-window-probe"));
                    Assert.False(applyEnteredDuringProbe);
                    Assert.False(UpdateForm.IsApplyingUpdate);
                    Assert.Equal(1, starterCalls);
                }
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
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void UpdateWindow_WhenRunCheckThrowsMissingRuntimeException_RecoversUiAndSchedulesDeferredRestart()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_m4_check_ex_{Guid.NewGuid():N}.log");
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_m4_check_ex_{Guid.NewGuid():N}.exe");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExitAction = Program.exitForUpdateAction;
            var prevSyncCtx = SynchronizationContext.Current;
            string prevLang = Localization.currentLang;
            var deferredCtx = new SharedDeferredSyncContext();
            int starterCalls = 0;
            int exitCalls = 0;

            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Localization.currentLang = "en";
                SynchronizationContext.SetSynchronizationContext(deferredCtx);
                Program.BindCurrentThreadAsMainUiForTest(deferredCtx);
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => exitCalls++;
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };

                var prefetched = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpdateAvailable,
                    CurrentVersion = "1.5.1",
                    LatestVersion = "1.5.2"
                };

                using var window = new UpdateWindow(prefetched, activateOnShow: false)
                {
                    ShowInTaskbar = false,
                    Opacity = 0
                };
                window.Show();
                window.checkExecutorForTest = _ =>
                    Task.FromException<UpdateCheckResult>(new DllNotFoundException("Unable to load DLL 'System.Net.Security.Native'"));

                Task checkTask = window.RunCheckForTestAsync();
                Assert.True(checkTask.IsCompletedSuccessfully);
                Assert.True(window.RecheckOrCancelButtonEnabledForTest);
                Assert.False(window.InstallButtonEnabledForTest);
                Assert.Contains("System.Net.Security.Native", window.StatusLabelTextForTest);
                Assert.NotEqual(Localization.Tr("update_checking"), window.StatusLabelTextForTest);

                // 延迟投递重启，尚未同步执行
                Assert.Equal(0, starterCalls);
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
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                Localization.currentLang = prevLang;
                Logging.SwapLogFilePath(prevLogPath);
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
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

        [Fact]
        public void ExitUpdateApplyPhase_WhenCalledRedundantlyDuringDownload_DoesNotStealActiveUpdateCount()
        {
            string fakeExe = Path.Combine(Path.GetTempPath(), $"olock_m1_redundant_{Guid.NewGuid():N}.exe");
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var prevExeProvider = Program.currentExecutablePathProvider;
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExit = Program.exitForUpdateAction;
            var prevWatchdog = Program.scheduleForcedExitWatchdogAction;
            int starterCalls = 0;
            try
            {
                File.WriteAllText(fakeExe, "placeholder");
                Program.ResetLifecycleStateForTest();
                Program.BindCurrentThreadAsMainUiForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Program.currentExecutablePathProvider = () => fakeExe;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.exitForUpdateAction = () => { };
                Program.scheduleForcedExitWatchdogAction = () => { };
                Program.processStarter = _ => { starterCalls++; return Process.GetCurrentProcess(); };

                // M1: 处于普通下载阶段（activeUpdateCount == 1, activeApplyCount == 0）
                Assert.True(Program.TryBeginUpdateActivity());
                Assert.Equal(Program.ProcessLifecycleState.Updating, Program.LifecycleState);
                Assert.False(Program.IsApplyingUpdate);

                // 重复/误调 ExitUpdateApplyPhase 不得扣减 activeUpdateCount 或把 LifecycleState 提前重置为 Idle
                Program.ExitUpdateApplyPhase();
                Program.ExitUpdateApplyPhase();

                Assert.Equal(Program.ProcessLifecycleState.Updating, Program.LifecycleState);
                Assert.False(Program.TryRestartForRuntimeRefresh("m1-redundant-exit-apply"));
                Assert.Equal(0, starterCalls);

                // 正常成对 Enter/Exit apply 后仍保持 Updating，直到 EndUpdateActivity 才回到 Idle
                Assert.True(Program.TryEnterUpdateApplyPhase());
                Assert.True(Program.IsApplyingUpdate);
                Program.ExitUpdateApplyPhase();
                Assert.False(Program.IsApplyingUpdate);
                Assert.Equal(Program.ProcessLifecycleState.Updating, Program.LifecycleState);

                Program.EndUpdateActivity();
                Assert.Equal(Program.ProcessLifecycleState.Idle, Program.LifecycleState);
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.currentExecutablePathProvider = prevExeProvider;
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExit;
                Program.scheduleForcedExitWatchdogAction = prevWatchdog;
                Program.ResetLifecycleStateForTest();
                try { if (File.Exists(fakeExe)) File.Delete(fakeExe); } catch { }
            }
        }

        [Fact]
        public void ExitForExternalUpdater_WhenExitActionThrows_IsolatesExceptionAndSchedulesWatchdog()
        {
            var prevExit = Program.exitForUpdateAction;
            var prevWatchdog = Program.scheduleForcedExitWatchdogAction;
            int watchdogCalls = 0;
            try
            {
                Program.ResetLifecycleStateForTest();
                Program.scheduleForcedExitWatchdogAction = () => watchdogCalls++;
                Program.exitForUpdateAction = () => throw new InvalidOperationException("Simulated external-updater exit failure");

                // M4: ExitForExternalUpdater 走统一 CompleteIrreversibleTeardown，退场异常不得向外抛出且必须拉起看门狗
                Exception? ex = Record.Exception(Program.ExitForExternalUpdater);
                Assert.Null(ex);
                Assert.True(Program.IsShuttingDown);
                Assert.Equal(1, watchdogCalls);
            }
            finally
            {
                Program.exitForUpdateAction = prevExit;
                Program.scheduleForcedExitWatchdogAction = prevWatchdog;
                Program.ResetLifecycleStateForTest();
            }
        }

        [Fact]
        public async Task ExitWatchdogAndRestartTeardownFailure_AlwaysSchedulesWatchdogWithoutTriggeringRollback()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"olock_m2_teardown_{Guid.NewGuid():N}");
            string staging = Path.Combine(tempDir, "staging");
            string targetExe = Path.Combine(tempDir, "OLock.exe");
            var prevStarter = Program.processStarter;
            var prevProbeMs = Program.updatedProcessStabilityProbeMs;
            var prevExit = Program.exitForUpdateAction;
            var prevWatchdog = Program.scheduleForcedExitWatchdogAction;

            try
            {
                // M2 场景 1: RunExitWithWatchdog 遇到 exitAction 抛错仍必须启动看门狗且不向外抛异常
                int directWatchdogCalls = 0;
                Exception? runEx = Record.Exception(() =>
                    Program.RunExitWithWatchdog(
                        () => throw new InvalidOperationException("Simulated Application.Exit failure"),
                        () => directWatchdogCalls++));
                Assert.Null(runEx);
                Assert.Equal(1, directWatchdogCalls);

                // M2 场景 2: ApplyDownloadedZipAsync 原地替换成功且新版通过探测存活后，旧进程退场抛错不得抛回 UpdateService 误触发回滚
                Directory.CreateDirectory(tempDir);
                byte[] oldBytes = new byte[60 * 1024];
                oldBytes[0] = 0x4D; oldBytes[1] = 0x5A; oldBytes[2] = 0x51;
                byte[] newBytes = new byte[60 * 1024];
                newBytes[0] = 0x4D; newBytes[1] = 0x5A; newBytes[2] = 0x52;
                File.WriteAllBytes(targetExe, oldBytes);
                Directory.CreateDirectory(staging);
                string zipPath = Path.Combine(staging, "O-Lock-Lite.zip");
                using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    var entry = archive.CreateEntry("OLock.exe");
                    using var s = entry.Open();
                    s.Write(newBytes, 0, newBytes.Length);
                }

                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                int restartWatchdogCalls = 0;
                Program.updatedProcessStabilityProbeMs = 0;
                Program.processStarter = _ => Process.GetCurrentProcess();
                Program.scheduleForcedExitWatchdogAction = () => restartWatchdogCalls++;
                Program.exitForUpdateAction = () => throw new InvalidOperationException("Simulated teardown exit exception");

                await UpdateService.ApplyDownloadedZipAsync(zipPath, targetExe, staging, CancellationToken.None);

                Assert.Equal(1, restartWatchdogCalls);
                Assert.False(UpdateService.PendingManualRecovery);
                // 新版 exe 仍稳妥保留在磁盘（未被误回滚为 oldBytes）
                Assert.Equal(0x52, File.ReadAllBytes(targetExe)[2]);
            }
            finally
            {
                Program.processStarter = prevStarter;
                Program.updatedProcessStabilityProbeMs = prevProbeMs;
                Program.exitForUpdateAction = prevExit;
                Program.scheduleForcedExitWatchdogAction = prevWatchdog;
                Program.ResetLifecycleStateForTest();
                UpdateService.ResetRecoveryStateForTest();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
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
