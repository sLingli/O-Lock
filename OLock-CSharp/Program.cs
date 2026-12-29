// OLock - Phone offline auto-lock tool (C# Edition)
// 手机离线自动锁屏工具 - 通过检测 OPPO 互联软件的网络连接状态判断手机是否在线

using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

using static OLock.AppConfigStorage;
using static OLock.LockActions;
using static OLock.Localization;
using static OLock.Logging;
using static OLock.TcpConnectionChecker;
using static OLock.TrayUI;

namespace OLock
{
    // 程序外壳：负责初始化、每秒收集事实 (屏幕锁定/进程存活/手机连接) 并执行监控决策的动作
    internal static class Program
    {
        // ================== 配置项 ==================
        internal const string APP_NAME = "OLock";
        internal const string CONFIG_FILE_NAME = "olock.config.json";
        internal static volatile AppConfig config = AppConfig.CreateDefault();
        // ============================================

        // 应用版本号 (来自 csproj 的 <Version>)，如 "1.2.0"；完整版本含提交哈希，见 Application.ProductVersion
        internal static string AppVersion { get; } = Application.ProductVersion.Split('+')[0];

        // 用户偏好
        internal static bool autoSleep = false;
        internal static bool autoScreenOff = false;

        // 监控状态机（纯逻辑，见 MonitorState.cs）
        internal static MonitorStateMachine monitor = null!;

        // 锁屏/睡眠执行器：使用环境 = RealLockExecutor，测试环境（断开演练）= DryRunLockExecutor
        internal static ILockExecutor lockExecutor = new RealLockExecutor();

        private static readonly ILockExecutor realExecutor = new RealLockExecutor();

        // ==================== 断开测试（由连接测试窗口驱动） ====================

        // 进程级统一生命周期状态：保证自更新、运行时自重启与退出流程互斥
        internal enum ProcessLifecycleState
        {
            Idle = 0,
            Updating = 1,
            RuntimeRestarting = 2,
            ShuttingDown = 3
        }

        private static readonly object lifecycleGate = new object();
        private static ProcessLifecycleState lifecycleState = ProcessLifecycleState.Idle;
        private static int activeUpdateCount;
        private static int activeApplyCount;

        // 断开测试进行中标志；DrillReported 在模拟执行器被调用时触发（UI 线程），供测试窗口展示报告
        private static volatile bool drillActive;
        private static volatile bool isShuttingDown;
        internal static bool DrillActive => drillActive;
        internal static bool IsShuttingDown => isShuttingDown;
        internal static event Action<string>? DrillReported;

        internal static ProcessLifecycleState LifecycleState
        {
            get { lock (lifecycleGate) return lifecycleState; }
        }

        internal static bool IsUpdateActive
        {
            get { lock (lifecycleGate) return activeUpdateCount > 0 || activeApplyCount > 0 || lifecycleState == ProcessLifecycleState.Updating; }
        }

        internal static bool IsApplyingUpdate
        {
            get { lock (lifecycleGate) return activeApplyCount > 0; }
        }

        internal static bool IsRuntimeRestartPermanentlyTrippedForTest
        {
            get { lock (lifecycleGate) return runtimeRestartPermanentlyTripped; }
        }

        internal static bool TryBeginUpdateActivity()
        {
            lock (lifecycleGate)
            {
                if (isShuttingDown
                    || lifecycleState == ProcessLifecycleState.RuntimeRestarting
                    || lifecycleState == ProcessLifecycleState.ShuttingDown)
                {
                    return false;
                }
                lifecycleState = ProcessLifecycleState.Updating;
                activeUpdateCount++;
                return true;
            }
        }

        internal static void EndUpdateActivity()
        {
            lock (lifecycleGate)
            {
                if (activeUpdateCount > 0)
                    activeUpdateCount--;
                if (activeUpdateCount == 0 && activeApplyCount == 0 && lifecycleState == ProcessLifecycleState.Updating)
                    lifecycleState = ProcessLifecycleState.Idle;
            }
        }

        // 原子进入不可逆更新替换阶段：受 lifecycleGate 保护，与关停及运行时自重启严格互斥
        // 与 activeUpdateCount 彻底解耦，仅维护 activeApplyCount，避免重复/误调 ExitUpdateApplyPhase 窃取下载活动计数
        internal static bool TryEnterUpdateApplyPhase()
        {
            lock (lifecycleGate)
            {
                if (isShuttingDown
                    || lifecycleState == ProcessLifecycleState.RuntimeRestarting
                    || lifecycleState == ProcessLifecycleState.ShuttingDown)
                {
                    return false;
                }
                lifecycleState = ProcessLifecycleState.Updating;
                activeApplyCount++;
                return true;
            }
        }

        internal static void ExitUpdateApplyPhase()
        {
            lock (lifecycleGate)
            {
                if (activeApplyCount > 0)
                    activeApplyCount--;
                if (activeUpdateCount == 0 && activeApplyCount == 0 && lifecycleState == ProcessLifecycleState.Updating)
                    lifecycleState = ProcessLifecycleState.Idle;
            }
        }

        // 兼容外部/测试直接切换应用阶段标记，统一归口 lifecycleGate 并带下溢保护
        internal static void NotifyUpdateApplyStateChanged(bool applying)
        {
            lock (lifecycleGate)
            {
                if (applying)
                {
                    activeApplyCount++;
                }
                else
                {
                    if (activeApplyCount > 0)
                        activeApplyCount--;
                    if (activeUpdateCount == 0 && activeApplyCount == 0 && lifecycleState == ProcessLifecycleState.Updating)
                        lifecycleState = ProcessLifecycleState.Idle;
                }
            }
        }

        // 原子申请用户主动退出：若已处于关停或存在不可逆更新替换，拒绝退出；否则原子置为 ShuttingDown
        internal static bool TryBeginUserShutdown() => TryBeginUserShutdown(out _);

        internal static bool TryBeginUserShutdown(out bool blockedByUpdateApply)
        {
            lock (lifecycleGate)
            {
                if (isShuttingDown || lifecycleState == ProcessLifecycleState.ShuttingDown)
                {
                    blockedByUpdateApply = false;
                    return false;
                }
                if (activeApplyCount > 0)
                {
                    blockedByUpdateApply = true;
                    return false;
                }
                blockedByUpdateApply = false;
                isShuttingDown = true;
                lifecycleState = ProcessLifecycleState.ShuttingDown;
                return true;
            }
        }

        internal static void ResetShutdownStateForTest()
        {
            lock (lifecycleGate)
            {
                isShuttingDown = false;
                if (lifecycleState == ProcessLifecycleState.ShuttingDown)
                    lifecycleState = (activeUpdateCount > 0 || activeApplyCount > 0)
                        ? ProcessLifecycleState.Updating
                        : ProcessLifecycleState.Idle;
            }
        }

        internal static void ResetLifecycleStateForTest()
        {
            lock (lifecycleGate)
            {
                lifecycleState = ProcessLifecycleState.Idle;
                activeUpdateCount = 0;
                activeApplyCount = 0;
                isShuttingDown = false;
                runtimeRestartPermanentlyTripped = false;
                runtimeRestartAttemptCount = 0;
                lastRuntimeRestartAttemptTickMs = null;
            }
            runtimeRestartClockMs = () => Environment.TickCount64;
        }

        // 开始断开测试：暂停自动监控，锁屏/睡眠切换为模拟执行，并将状态机强制对齐为在线监控态。
        // 测试期间由测试窗口的定时器作为唯一驱动源 await TickCoreAsync()，杜绝双重 Tick。
        internal static void StartDrill()
        {
            if (drillActive) return;
            drillActive = true;
            monitorTimer?.Stop();
            monitorGeneration++;
            lockExecutor = new DryRunLockExecutor(msg =>
            {
                LogInfo("Drill", msg);
                DrillReported?.Invoke(msg);
            });
            monitor.ForceOnlineForDrill();
            UpdateIcon();
            LogInfo("Drill", "Disconnect drill started (auto-monitoring paused, lock/sleep simulated)");
        }

        // 结束断开测试：恢复真实执行器与自动监控。幂等，任意时刻可安全调用。
        // 若因离线触发模拟锁屏而结束，进入等待手机重连的安全态，防止测完后未重连被真睡眠/真锁屏。
        internal static void EndDrill(bool waitReconnect = true)
        {
            if (!drillActive) return;
            drillActive = false;
            monitorGeneration++;
            lockExecutor = realExecutor;
            if (!monitor.IsOnline)
            {
                if (waitReconnect)
                    monitor.EnterPostDrillWaitReconnect();
                else
                    monitor.ResetToWaiting();
            }
            if (!IsShuttingDown)
            {
                UpdateIcon();
                monitorTimer?.Start();
            }
            LogInfo("Drill", "Disconnect drill ended (monitoring resumed)");
        }

        // 定时器 (替代后台线程)
        internal static System.Windows.Forms.Timer monitorTimer = null!;
        internal static bool isChecking = false;    // 当前是否处于后台连接检测中（供心跳诊断）
        private static int heartbeatTicks = 0;      // 详细模式心跳计数
        private static bool inFlightHeartbeatCounted = false; // 慢扫描跨秒时防止在途跳与完成跳重复计次
        private static Task<(bool AppRunning, bool? PhoneConnected)>? inFlightFactTask;
        private static int monitorGeneration = 0;   // 模式切换代次，丢弃状态变化前的在途检查结果
        private static volatile SynchronizationContext? mainUiContext;
        private static int mainUiThreadId = -1;
        private static Mutex? singleInstanceMutex;
        private static bool ownsSingleInstanceMutex;
        private static readonly CancellationTokenSource startupUpdateCts = new CancellationTokenSource();

        internal const string RuntimeRestartArg = "--runtime-restart";
        internal const string UpdatedRestartArg = "--updated";

        internal readonly struct StartupLaunchOptions
        {
            public bool IsUpdatedRestart { get; init; }
            public bool IsRuntimeRestart { get; init; }
            public bool OpenTestWindow { get; init; }
            public bool ShouldWaitForSingleInstance => IsUpdatedRestart || IsRuntimeRestart;
            public bool ShouldSkipStartupUpdateCheck => IsRuntimeRestart;
        }

        internal static StartupLaunchOptions ParseStartupArgs(string[]? args)
        {
            if (args == null || args.Length == 0)
                return default;

            return new StartupLaunchOptions
            {
                IsUpdatedRestart = Array.Exists(args, a => string.Equals(a, UpdatedRestartArg, StringComparison.OrdinalIgnoreCase)),
                IsRuntimeRestart = Array.Exists(args, a => string.Equals(a, RuntimeRestartArg, StringComparison.OrdinalIgnoreCase)),
                OpenTestWindow = Array.Exists(args, a => string.Equals(a, "--test", StringComparison.OrdinalIgnoreCase))
            };
        }

        // 可注入测试钩子（默认直连真实系统查询）
        internal static Func<bool, Task<(bool AppRunning, bool? PhoneConnected)>> monitorFactsProvider = CheckMonitorFactsAsync;
        internal static Func<bool> screenLockedProvider = IsScreenLocked;
        internal static Func<bool> sharedRuntimeHealthProbe = IsSharedRuntimeHealthy;
        internal static Func<string?> currentExecutablePathProvider = UpdateService.GetCurrentExecutablePath;

        // 运行时自重启熔断器：失败后进入冷却期且单进程最多重试 3 次；若 --runtime-restart 启动后仍不健康则永久熔断
        internal const int MaxRuntimeRestartAttempts = 3;
        internal static readonly TimeSpan RuntimeRestartCooldown = TimeSpan.FromMinutes(5);
        internal static Func<long> runtimeRestartClockMs = () => Environment.TickCount64;
        private static bool runtimeRestartPermanentlyTripped;
        private static int runtimeRestartAttemptCount;
        private static long? lastRuntimeRestartAttemptTickMs;

        internal static void ResetRuntimeRestartStateForTest()
        {
            lock (lifecycleGate)
            {
                runtimeRestartPermanentlyTripped = false;
                runtimeRestartAttemptCount = 0;
                lastRuntimeRestartAttemptTickMs = null;
                if (lifecycleState == ProcessLifecycleState.RuntimeRestarting)
                    lifecycleState = (activeUpdateCount > 0 || activeApplyCount > 0)
                        ? ProcessLifecycleState.Updating
                        : ProcessLifecycleState.Idle;
            }
            runtimeRestartClockMs = () => Environment.TickCount64;
        }

        internal static void SetMainUiContextForTest(SynchronizationContext? ctx, int? uiThreadId = null)
        {
            Volatile.Write(
                ref mainUiThreadId,
                uiThreadId ?? (ctx != null ? Environment.CurrentManagedThreadId : -1));
            mainUiContext = ctx;
        }

        internal static void BindCurrentThreadAsMainUiForTest(SynchronizationContext? ctx = null)
            => SetMainUiContextForTest(ctx, Environment.CurrentManagedThreadId);

        internal static bool IsMainUiThread(int threadId)
        {
            int uiThreadId = Volatile.Read(ref mainUiThreadId);
            return uiThreadId != -1 && threadId == uiThreadId;
        }

        internal static bool IsOnMainUiThread()
            => IsMainUiThread(Environment.CurrentManagedThreadId);

        internal static bool TryPostToMainUiContext(Action callback)
        {
            var uiCtx = mainUiContext;
            if (uiCtx == null)
                return false;
            try
            {
                uiCtx.Post(_ => callback(), null);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static void ResetTickStateForTest()
        {
            inFlightFactTask = null;
            inFlightHeartbeatCounted = false;
            isChecking = false;
            heartbeatTicks = 0;
        }

        // 状态机当前状态的英文描述 (心跳日志用)
        internal static string DescribeMonitorState()
        {
            if (monitor.IsWaitingForApp) return "WaitingForApp";
            if (monitor.WaitReconnectAfterDrill)
                return monitor.ConnectConfirmCount > 0
                    ? $"WaitReconnectAfterDrill(confirm {monitor.ConnectConfirmCount}/{MonitorStateMachine.RequiredConfirmTicks})"
                    : "WaitReconnectAfterDrill";
            if (monitor.IsWarmup)
                return monitor.ConnectConfirmCount > 0
                    ? $"Warmup({monitor.WarmupRemaining}s, confirm {monitor.ConnectConfirmCount}/{MonitorStateMachine.RequiredConfirmTicks})"
                    : $"Warmup({monitor.WarmupRemaining}s)";
            if (monitor.IsOnline) return "Online";
            return $"Offline({monitor.OfflineSeconds}s)";
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [STAThread]
        private static void Main(string[] args)
        {
            // 启动第一时间记录主 UI 线程 ID，使 IsOnMainUiThread() 始终 fail-closed 且主线程自身在消息循环前也可识别
            Volatile.Write(ref mainUiThreadId, Environment.CurrentManagedThreadId);

            InitLogger();

            // 全局异常兜底：任何未捕获异常都写入日志，避免静默崩溃无迹可查
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => HandleUnhandledUiException(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                LogError("App", $"Unhandled exception: {Describe(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()))}");

            Application.EnableVisualStyles();

            // 检测系统语言 (供多语言提示使用)
            currentLang = GetUILanguage();

            // 单实例保护：已有实例在运行则发信号唤起其「连接测试」窗口并退出
            using EventWaitHandle showTestEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OLock_ShowTestWindow");
            StartupLaunchOptions launchOptions = ParseStartupArgs(args);
            using Mutex singleInstance = new Mutex(false, @"Local\OLock_SingleInstance");
            singleInstanceMutex = singleInstance;
            try
            {
                ownsSingleInstanceMutex = singleInstance.WaitOne(launchOptions.ShouldWaitForSingleInstance ? TimeSpan.FromSeconds(10) : TimeSpan.Zero);
            }
            catch (AbandonedMutexException)
            {
                ownsSingleInstanceMutex = true;
            }
            if (!ownsSingleInstanceMutex)
            {
                if (!launchOptions.ShouldWaitForSingleInstance) showTestEvent.Set();
                return;
            }

            config = AppConfig.CreateDefault();

            // 隐藏控制台窗口
            var handle = GetConsoleWindow();
            if (handle != IntPtr.Zero)
                ShowWindow(handle, 0); // SW_HIDE = 0

            // 旧版 olock.config.json 已不再生效，存在时提示一次
            LogIfLegacyConfigPresent();

            // 注册表是唯一配置源；Normalize 无条件执行，不因读取异常被跳过
            LoadSettings();
            config.Normalize();

            // 清理超过保留期的日志
            CleanupExpiredEntries();
            UpdateService.CleanupUpdateLeftovers();
            if (launchOptions.IsUpdatedRestart)
                LogInfo("Update", $"Restarted into updated version v{AppVersion}");
            else if (launchOptions.IsRuntimeRestart)
            {
                LogInfo("App", $"Restarted onto refreshed .NET runtime ({Environment.Version})");
                HandlePostStartupRuntimeHealthCheck(launchOptions);
            }

            LogInfo("App", $"{APP_NAME} v{Application.ProductVersion} started, process: {config.AppProcessName}, language: {currentLang}");
            LogInfo("App", $"Settings loaded - AutoSleep: {autoSleep}, AutoScreenOff: {autoScreenOff}");

            // 初始化监控状态机
            monitor = new MonitorStateMachine(config, msg => LogInfo("Monitor", msg), msg => Log("Monitor", "ERROR", msg));

            // 初始化托盘图标
            InitTrayIcon();

            // 启动监控定时器 (UI 线程，1秒一跳)
            monitorTimer = new System.Windows.Forms.Timer();
            monitorTimer.Interval = 1000;
            monitorTimer.Tick += MonitorTick;
            StartWaitingForApp();

            // 监听系统电源事件与二次启动信号前，先确立主 UI 上下文及线程亲和身份，避免后台事件早于上下文初始化触发
            var uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(uiContext);
            Volatile.Write(ref mainUiThreadId, Environment.CurrentManagedThreadId);
            mainUiContext = uiContext;

            // 监听系统电源事件 (S3唤醒)
            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            // 监听二次启动信号：当托盘被 Win11 隐藏在溢出区时，再次双击 OLock.exe 即可直接唤起连接测试窗口
            RegisteredWaitHandle waitHandle = ThreadPool.RegisterWaitForSingleObject(
                showTestEvent,
                (_, timedOut) =>
                {
                    if (!timedOut)
                    {
                        uiContext.Post(_ =>
                        {
                            LogInfo("App", "Received secondary launch signal, opening connection test window");
                            ConnectionTestForm.ShowTestWindow();
                        }, null);
                    }
                },
                null,
                -1,
                executeOnlyOnce: false);

            if (launchOptions.OpenTestWindow)
            {
                uiContext.Post(_ => ConnectionTestForm.ShowTestWindow(), null);
            }

            if (config.CheckUpdatesOnStartup && !launchOptions.ShouldSkipStartupUpdateCheck)
            {
                _ = CheckUpdatesOnStartupAsync(uiContext);
            }

            // 运行消息循环
            try
            {
                Application.Run();
            }
            finally
            {
                waitHandle.Unregister(null);
                ReleaseSingleInstanceMutex();
            }
        }

        internal static void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend)
            {
                LogInfo("Power", "System entering suspend");
            }
            else if (e.Mode == PowerModes.Resume)
            {
                LogInfo("Power", "System resumed (S3 Resume) -> resetting monitor");
                var uiCtx = mainUiContext;
                if (uiCtx != null && SynchronizationContext.Current != uiCtx)
                {
                    try
                    {
                        uiCtx.Post(_ => HandlePowerResume(), null);
                    }
                    catch (Exception ex)
                    {
                        LogError("Power", $"Failed to dispatch power resume to UI thread: {Describe(ex)}");
                    }
                }
                else if (IsOnMainUiThread())
                {
                    HandlePowerResume();
                }
                else
                {
                    LogError("Power", "Skipped power resume handling because UI context is unavailable on non-UI thread");
                }
            }
        }

        private static void HandlePowerResume()
        {
            if (IsShuttingDown)
                return;
            StartWaitingForApp();
            ScheduleRuntimeRefreshRestart("S3 Resume");
        }

        // 共享框架健康探测：Lite (框架依赖) 长驻期间若 Windows 更新把已绑定的 .NET 8 补丁目录卸载，
        // 已加载到内存的程序集仍可运行，但延迟加载的 FileVersionInfo / Encoding.CodePages / ZipFile 等会抛 FileNotFoundException。
        // Full (自包含单文件) 的 Assembly.Location 为空字符串，不受共享框架升级影响，视为健康。
        internal static bool IsSharedRuntimeHealthy()
        {
#pragma warning disable IL3000 // 自包含单文件下 Assembly.Location 为空正是区分 Full 与共享框架 Lite 的依据
            return IsSharedRuntimeHealthy(typeof(object).Assembly.Location, typeof(Form).Assembly.Location);
#pragma warning restore IL3000
        }

        internal static bool IsSharedRuntimeHealthy(
            string? coreAssemblyLocation,
            string? desktopAssemblyLocation,
            Func<string, bool>? fileExists = null)
        {
            var exists = fileExists ?? File.Exists;
            return IsFrameworkDepsPresent(coreAssemblyLocation, "Microsoft.NETCore.App.deps.json", exists)
                && IsFrameworkDepsPresent(desktopAssemblyLocation, "Microsoft.WindowsDesktop.App.deps.json", exists);
        }

        private static bool IsFrameworkDepsPresent(string? assemblyLocation, string depsFileName, Func<string, bool> fileExists)
        {
            if (string.IsNullOrWhiteSpace(assemblyLocation))
                return true;

            string? dir = Path.GetDirectoryName(assemblyLocation);
            if (string.IsNullOrWhiteSpace(dir))
                return true;

            try
            {
                return fileExists(Path.Combine(dir, depsFileName));
            }
            catch
            {
                return true;
            }
        }

        // 启动后健康复检：若由 --runtime-restart 拉起的新进程仍检测到共享运行时缺失（如 .deps.json 权限不可读），
        // 立即永久熔断本进程内的自动运行时重启，杜绝跨进程无限重启循环。
        internal static bool HandlePostStartupRuntimeHealthCheck(StartupLaunchOptions launchOptions)
        {
            if (!launchOptions.IsRuntimeRestart)
                return true;

            if (sharedRuntimeHealthProbe())
                return true;

            lock (lifecycleGate)
            {
                runtimeRestartPermanentlyTripped = true;
            }

            LogError("App", $"Shared .NET runtime is still unhealthy immediately after {RuntimeRestartArg} ({Environment.Version}); disabling further automatic runtime restarts in this process to prevent a restart loop");
            return false;
        }

        private static bool IsRuntimeRestartBlockedLocked(long nowMs)
        {
            if (runtimeRestartPermanentlyTripped)
                return true;
            if (runtimeRestartAttemptCount >= MaxRuntimeRestartAttempts)
                return true;
            if (lastRuntimeRestartAttemptTickMs.HasValue &&
                nowMs - lastRuntimeRestartAttemptTickMs.Value < (long)RuntimeRestartCooldown.TotalMilliseconds)
            {
                return true;
            }
            return false;
        }

        private static bool CanScheduleRuntimeRestart()
        {
            if (isShuttingDown || drillActive || IsApplyingUpdate || UpdateService.PendingManualRecovery)
                return false;

            long nowMs = runtimeRestartClockMs();
            lock (lifecycleGate)
            {
                if (isShuttingDown
                    || lifecycleState != ProcessLifecycleState.Idle
                    || activeUpdateCount > 0
                    || activeApplyCount > 0)
                {
                    return false;
                }
                if (IsRuntimeRestartBlockedLocked(nowMs))
                    return false;
            }
            return true;
        }

        internal static bool ContainsFileNotFoundException(Exception? ex)
        {
            if (ex == null)
                return false;

            var pending = new Queue<Exception>();
            pending.Enqueue(ex);
            int visited = 0;
            while (pending.Count > 0 && visited++ < 32)
            {
                var current = pending.Dequeue();
                if (current is FileNotFoundException or DllNotFoundException or FileLoadException)
                    return true;

                if (current is AggregateException agg)
                {
                    foreach (var inner in agg.InnerExceptions)
                    {
                        if (inner != null)
                            pending.Enqueue(inner);
                    }
                }
                else if (current.InnerException != null)
                {
                    pending.Enqueue(current.InnerException);
                }
            }
            return false;
        }

        internal static void ScheduleRuntimeRefreshRestart(string reason, bool allowDirectFallbackWhenNoUiContext = true)
        {
            if (!CanScheduleRuntimeRestart())
                return;

            if (sharedRuntimeHealthProbe())
                return;

            bool canDirectFallback = allowDirectFallbackWhenNoUiContext && IsOnMainUiThread();
            var uiCtx = mainUiContext;
            if (uiCtx != null)
            {
                try
                {
                    uiCtx.Post(_ => TryRestartForRuntimeRefresh(reason), null);
                    return;
                }
                catch (Exception ex)
                {
                    LogError("App", $"Failed to schedule runtime refresh restart on UI context ({reason}): {Describe(ex)}");
                    if (!canDirectFallback)
                        return;
                }
            }

            if (canDirectFallback)
                TryRestartForRuntimeRefresh(reason);
        }

        internal static void HandleUnhandledUiException(Exception ex)
        {
            LogError("App", $"Unhandled UI exception: {Describe(ex)}");
            if (ContainsFileNotFoundException(ex))
            {
                ScheduleRuntimeRefreshRestart($"unhandled UI {ex.GetType().Name}");
            }
        }

        static void StartWaitingForApp()
        {
            monitorGeneration++;
            monitor.ResetToWaiting();
            UpdateIcon();

            // 演练期间由测试窗口的 drillTimer 独占驱动（测试窗口下一拍检测到 WaitingForApp 会自行结束演练并恢复 monitorTimer）
            if (!DrillActive && monitorTimer != null && !monitorTimer.Enabled)
                monitorTimer.Start();
        }

        // ==================== 核心：定时器驱动的监控外壳 ====================

        // MonitorTick 在 UI 线程上由 Forms.Timer 触发 (每 1 秒)，是断开演练之外唯一的驱动源。
        static async void MonitorTick(object? sender, EventArgs e) => await TickCoreAsync();

        private static void AdvanceMonitorAndHeartbeat(bool screenLocked, bool appRunning, bool? phoneConnected, bool countHeartbeat = true)
        {
            var action = monitor.Tick(screenLocked, appRunning, phoneConnected);
            if (action == MonitorAction.Lock)
            {
                if (autoSleep)
                    lockExecutor.ExecuteSleep();
                else
                    lockExecutor.ExecuteLock();
            }
            UpdateIcon();

            // 详细模式心跳：每 30 秒一条状态摘要，用于判断"卡住没有、卡在哪一步"
            if (countHeartbeat && config.LogVerbose && !screenLocked && ++heartbeatTicks >= 30)
            {
                heartbeatTicks = 0;
                int staleSeconds = monitor.GetSecondsSinceLastCheck();
                LogDebug("Monitor", $"Heartbeat: {DescribeMonitorState()}, last success check: {staleSeconds}s ago, checking: {isChecking}");
            }
        }

        // TickCoreAsync 是监控内核：收集事实 (屏幕锁定/进程存活/手机连接) → 交给状态机决策 → 经执行器执行动作 → 刷新图标。
        // 返回 Task 供测试窗口 await，保证每次 Tick 完整走完后再读取最新状态。
        // 上一轮检测未结束（含已完成但 UI 延续尚在排队）时不重叠发起新扫描，但仍以 phoneConnected=null 推进状态机以保障过期保护与 30s 心跳诊断。
        internal static async Task TickCoreAsync()
        {
            if (IsShuttingDown)
                return;

            try
            {
                bool screenLocked = screenLockedProvider();
                if (screenLocked)
                {
                    if (!monitor.WasLocked)
                        monitorGeneration++;
                    AdvanceMonitorAndHeartbeat(screenLocked: true, appRunning: false, phoneConnected: null, countHeartbeat: false);
                    return;
                }

                // 解锁首拍：状态机将直接复位回等待态，无需做一次注定被丢弃的后台扫描
                if (monitor.WasLocked)
                {
                    monitorGeneration++;
                    AdvanceMonitorAndHeartbeat(screenLocked: false, appRunning: false, phoneConnected: null, countHeartbeat: false);
                    return;
                }

                // 上一轮任务尚未完成或 UI 延续尚未收尾：绝不重叠启动第二轮扫描，同时继续驱动过期保护与 30s 心跳
                if (inFlightFactTask != null)
                {
                    inFlightHeartbeatCounted = true;
                    AdvanceMonitorAndHeartbeat(screenLocked: false, appRunning: !monitor.IsWaitingForApp, phoneConnected: null, countHeartbeat: true);
                    return;
                }

                int tickGen = monitorGeneration;
                bool needConnectionCheck = !monitor.IsWaitingForApp;
                Task<(bool AppRunning, bool? PhoneConnected)>? factTask = null;
                bool appRunning;
                bool? phoneConnected;
                try
                {
                    isChecking = needConnectionCheck;
                    inFlightHeartbeatCounted = false;
                    factTask = monitorFactsProvider(needConnectionCheck);
                    inFlightFactTask = factTask;
                    (appRunning, phoneConnected) = await factTask;
                }
                finally
                {
                    if (factTask == null || ReferenceEquals(inFlightFactTask, factTask))
                    {
                        inFlightFactTask = null;
                        isChecking = false;
                    }
                }

                // 后台检测期间若发生了锁屏、演练启停、休眠唤醒或程序退出，丢弃已过时的在途结果
                if (tickGen != monitorGeneration || IsShuttingDown)
                    return;

                AdvanceMonitorAndHeartbeat(screenLocked: false, appRunning, phoneConnected, countHeartbeat: !inFlightHeartbeatCounted);
            }
            catch (Exception ex)
            {
                LogError("Monitor", $"MonitorTick exception: {Describe(ex)}");
            }
        }

        // 旧版 olock.config.json 自 v1.3.2 起不再生效。存在时提示一次，
        // 免得用户以为设置是从那个文件读的（这正是旧版「改了设置不生效」的症结）。
        internal static void LogIfLegacyConfigPresent()
        {
            try
            {
                if (File.Exists(Path.Combine(AppContext.BaseDirectory, CONFIG_FILE_NAME)) ||
                    File.Exists(Path.Combine(Environment.CurrentDirectory, CONFIG_FILE_NAME)))
                {
                    LogInfo("Config", $"Legacy config file {CONFIG_FILE_NAME} detected and ignored (settings are stored in HKCU\\Software\\OLock)");
                }
            }
            catch (Exception ex)
            {
                LogError("Config", $"Failed to probe legacy config file: {Describe(ex)}");
            }
        }

        private static async Task CheckUpdatesOnStartupAsync(SynchronizationContext uiContext)
        {
            try
            {
                CancellationToken token = startupUpdateCts.Token;
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                var result = await UpdateService.CheckForUpdateAsync(token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && result.Status == UpdateCheckStatus.UpdateAvailable)
                {
                    uiContext.Post(_ => NotifyUpdateAvailable(result), null);
                }
            }
            catch (OperationCanceledException) when (startupUpdateCts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                LogError("Update", $"Startup update check failed unexpectedly: {Describe(ex)}");
            }
        }

        internal static void CancelStartupUpdateCheck()
        {
            try
            {
                startupUpdateCts.Cancel();
            }
            catch
            {
            }
        }

        internal static void ShutdownForExit()
        {
            lock (lifecycleGate)
            {
                isShuttingDown = true;
                lifecycleState = ProcessLifecycleState.ShuttingDown;
            }
            monitorGeneration++;
            CancelStartupUpdateCheck();
            if (DrillActive)
            {
                try
                {
                    EndDrill(waitReconnect: false);
                }
                catch (Exception ex)
                {
                    LogError("App", $"Failed to end drill during shutdown: {Describe(ex)}");
                }
            }
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
            var timer = monitorTimer;
            monitorTimer = null!;
            if (timer != null)
            {
                try { timer.Stop(); } catch { }
                try { timer.Dispose(); } catch { }
            }
            try { Logging.CloseActiveLogViewerForShutdown(); } catch { }
            try { DisposeTrayIcon(); } catch { }
        }

        private static void ReleaseSingleInstanceMutex()
        {
            if (!ownsSingleInstanceMutex || singleInstanceMutex == null)
                return;
            ownsSingleInstanceMutex = false;
            try
            {
                singleInstanceMutex.ReleaseMutex();
            }
            catch
            {
            }
        }

        private static void ScheduleForcedExitWatchdog(int delayMs = 2000)
        {
            var watchdog = new Thread(() =>
            {
                Thread.Sleep(delayMs);
                Environment.Exit(0);
            })
            {
                IsBackground = true,
                Name = "OLockUpdateExitWatchdog"
            };
            watchdog.Start();
        }

        internal static Func<ProcessStartInfo, Process?> processStarter = Process.Start;
        // 400ms 稳定探测窗：覆盖 Full 自包含单文件解包、CLR 初始化与安全软件冷扫导致的早退，同时远低于新进程 10s 等锁上限
        internal static int updatedProcessStabilityProbeMs = 400;
        internal static Action scheduleForcedExitWatchdogAction = () => ScheduleForcedExitWatchdog();
        internal static Action exitForUpdateAction = () => RunExitWithWatchdog(Application.Exit, () => scheduleForcedExitWatchdogAction());

        internal static void RunExitWithWatchdog(Action exitAction, Action scheduleWatchdog)
        {
            try
            {
                exitAction();
            }
            catch (Exception ex)
            {
                LogError("App", $"Application.Exit threw during update/runtime teardown, relying on forced exit watchdog: {Describe(ex)}");
            }
            finally
            {
                try { scheduleWatchdog(); } catch { }
            }
        }

        private static Process LaunchAndProbeReplacementProcess(string exePath, string arguments, string processLabel)
        {
            // 先拉起新进程（--updated / --runtime-restart 最多等待 10s 接管单实例锁），短时探测 400ms 排除缺运行时/单文件解包失败/被杀软强杀导致的早退，
            // 确认稳定存活后再销毁旧进程托盘与监控，避免新实例启动失败时旧进程变成无托盘孤儿
            string? workingDir = Path.GetDirectoryName(exePath);
            if (string.IsNullOrWhiteSpace(workingDir))
                workingDir = AppContext.BaseDirectory;
            Process? started = processStarter(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = workingDir,
                UseShellExecute = false
            });
            if (started == null)
                throw new InvalidOperationException($"Failed to start {processLabel}: {exePath}");

            try
            {
                if (updatedProcessStabilityProbeMs > 0 && started.WaitForExit(updatedProcessStabilityProbeMs))
                    throw new InvalidOperationException($"{processLabel} exited immediately with exit code {started.ExitCode}.");
                return started;
            }
            catch
            {
                try { started.Dispose(); } catch { }
                throw;
            }
        }

        private static void TryTerminateAbortedReplacementProcess(Process started, string reason)
        {
            try
            {
                if (started.Id != Environment.ProcessId && !started.HasExited)
                {
                    started.Kill(entireProcessTree: true);
                    started.WaitForExit(2000);
                }
            }
            catch (Exception ex)
            {
                LogError("App", $"Failed to terminate aborted runtime-restart child process ({reason}): {Describe(ex)}");
            }
        }

        // 统一不可逆退场收尾：按步隔离 ShutdownForExit、互斥锁释放与退出动作，
        // 确保任一步异常都不会跳过互斥锁释放或强制退出看门狗，也不再向上抛回误触发回滚
        private static void CompleteIrreversibleTeardown(string logCategory, string contextMessage)
        {
            bool exitActionCompleted = false;
            try
            {
                ShutdownForExit();
            }
            catch (Exception ex)
            {
                LogError(logCategory, $"{contextMessage} (ShutdownForExit): {Describe(ex)}");
            }

            try
            {
                ReleaseSingleInstanceMutex();
            }
            catch (Exception ex)
            {
                LogError(logCategory, $"{contextMessage} (ReleaseSingleInstanceMutex): {Describe(ex)}");
            }

            try
            {
                exitForUpdateAction();
                exitActionCompleted = true;
            }
            catch (Exception ex)
            {
                LogError(logCategory, $"{contextMessage} (exitForUpdateAction): {Describe(ex)}");
            }

            if (!exitActionCompleted)
            {
                try { scheduleForcedExitWatchdogAction(); } catch { }
            }
        }

        internal static void RestartIntoUpdatedExecutable(string exePath)
        {
            LogInfo("Update", $"Restarting into updated executable: {exePath}");
            using (LaunchAndProbeReplacementProcess(exePath, UpdatedRestartArg, "Updated executable"))
            {
            }
            // 新版已通过 400ms 存活探测并稳定运行；此后进入不可逆退场阶段，
            // 隔离旧进程关窗/退场异常，避免抛回 UpdateService 误触发 TryRollbackExecutable 去挪移正在运行的新版
            CompleteIrreversibleTeardown("Update", "Updated executable is running, but old process teardown failed");
        }

        internal static bool TryRestartForRuntimeRefresh(string reason)
        {
            if (isShuttingDown || drillActive || IsApplyingUpdate || UpdateService.PendingManualRecovery)
                return false;

            if (!IsOnMainUiThread())
            {
                LogError("App", $"Skipped runtime refresh restart ({reason}) because caller is not on the main UI thread");
                return false;
            }

            if (sharedRuntimeHealthProbe())
                return false;

            long attemptStartMs = runtimeRestartClockMs();
            lock (lifecycleGate)
            {
                if (isShuttingDown
                    || drillActive
                    || activeApplyCount > 0
                    || UpdateService.PendingManualRecovery
                    || lifecycleState != ProcessLifecycleState.Idle
                    || activeUpdateCount > 0
                    || IsRuntimeRestartBlockedLocked(attemptStartMs))
                {
                    return false;
                }
                lifecycleState = ProcessLifecycleState.RuntimeRestarting;
            }

            bool committedToShutdown = false;
            try
            {
                string? exePath = currentExecutablePathProvider();
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    LogError("App", $"Shared .NET runtime files missing ({reason}), but current executable path is unavailable for self-restart");
                    RecordRuntimeRestartFailure();
                    return false;
                }

                LogInfo("App", $"Shared .NET runtime files missing ({reason}), restarting onto current runtime: {exePath}");
                using Process started = LaunchAndProbeReplacementProcess(exePath, RuntimeRestartArg, "Runtime-refreshed executable");

                // 400ms 探测返回后再次原子校验生命周期、演练与自更新状态，锁内严禁日志 I/O 或进程操作
                bool abortedAfterProbe = false;
                lock (lifecycleGate)
                {
                    if (lifecycleState != ProcessLifecycleState.RuntimeRestarting
                        || isShuttingDown
                        || drillActive
                        || activeUpdateCount > 0
                        || activeApplyCount > 0
                        || UpdateService.PendingManualRecovery)
                    {
                        abortedAfterProbe = true;
                        if (lifecycleState == ProcessLifecycleState.RuntimeRestarting)
                            lifecycleState = (activeUpdateCount > 0 || activeApplyCount > 0)
                                ? ProcessLifecycleState.Updating
                                : ProcessLifecycleState.Idle;
                    }
                    else
                    {
                        lifecycleState = ProcessLifecycleState.ShuttingDown;
                        isShuttingDown = true;
                        committedToShutdown = true;
                    }
                }

                if (abortedAfterProbe)
                {
                    TryTerminateAbortedReplacementProcess(started, reason);
                    LogError("App", $"Aborted runtime refresh shutdown ({reason}) because lifecycle, drill, or update state changed during startup probe");
                    return false;
                }

                CompleteIrreversibleTeardown("App", $"Runtime-refreshed executable is running, but old process teardown failed ({reason})");
                return true;
            }
            catch (Exception ex)
            {
                LogError("App", $"Failed to self-restart for runtime refresh ({reason}): {Describe(ex)}");
                if (!committedToShutdown)
                    RecordRuntimeRestartFailure();
                return false;
            }
        }

        private static void RecordRuntimeRestartFailure()
        {
            long nowMs = runtimeRestartClockMs();
            lock (lifecycleGate)
            {
                runtimeRestartAttemptCount++;
                lastRuntimeRestartAttemptTickMs = nowMs;
                if (lifecycleState == ProcessLifecycleState.RuntimeRestarting)
                    lifecycleState = (activeUpdateCount > 0 || activeApplyCount > 0)
                        ? ProcessLifecycleState.Updating
                        : ProcessLifecycleState.Idle;
            }
        }

        internal static void ExitForExternalUpdater()
        {
            LogInfo("Update", "Exiting current process for external update script");
            CompleteIrreversibleTeardown("Update", "External updater script launched, but current process teardown failed");
        }

        internal static bool IsAutostartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    return key?.GetValue(APP_NAME) != null;
                }
            }
            catch (Exception ex)
            {
                LogError("App", $"Failed to read autostart status: {Describe(ex)}");
                return false;
            }
        }

        internal static void ToggleAutostart()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;

                    if (IsAutostartEnabled())
                    {
                        key.DeleteValue(APP_NAME, false);
                    }
                    else
                    {
                        string? exePath = UpdateService.GetCurrentExecutablePath();
                        if (!string.IsNullOrWhiteSpace(exePath))
                            key.SetValue(APP_NAME, $"\"{exePath}\"");
                    }
                }
            }
            catch (Exception ex)
            {
                LogError("App", $"Failed to toggle autostart: {Describe(ex)}");
            }
        }
    }
}
