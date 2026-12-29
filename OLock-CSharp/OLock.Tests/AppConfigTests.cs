using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using OLock;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace OLock.Tests
{
    // GlobalState 集合共享夹具占位：
    // WindowsFormsSynchronizationContext.AutoInstall 在 .NET 8 中为 [ThreadStatic]，
    // 不可在集合夹具构造/Dispose 中单线程或跨线程写回；该保护现已由程序集级 WinFormsSafeTestFramework
    // 与 DisableWinFormsAutoInstallAttribute 在每条用例及 async 延续线程上逐线程安全接管。
    public sealed class GlobalStateFixture
    {
    }

    // 涉及共享静态状态 (Program.config / Localization / Logging) 的测试类归入同一集合，避免 xUnit 跨类并发互相踩写
    [CollectionDefinition("GlobalState", DisableParallelization = true)]
    public sealed class GlobalStateCollection : ICollectionFixture<GlobalStateFixture> { }

    // 配置默认值、Normalize 钳制与旧版设置迁移的测试
    [Collection("GlobalState")]
    [DisableWinFormsAutoInstall]
    public class AppConfigTests
    {
        [Theory]
        [InlineData(3, 3, 9)]
        [InlineData(20, 3, 60)]
        [InlineData(1, 1, 1)]
        public void MigrateOfflineSeconds_MultipliesThresholdByInterval(int threshold, int interval, int expected)
        {
            Assert.Equal(expected, AppConfig.MigrateOfflineSeconds(threshold, interval));
        }

        [Theory]
        [InlineData(3, 9)]
        [InlineData(4, 12)]
        public void MigrateOfflineSeconds_MissingInterval_UsesDefault3(int threshold, int expected)
        {
            Assert.Equal(expected, AppConfig.MigrateOfflineSeconds(threshold, null));
        }

        [Fact]
        public void CreateDefault_HasExpectedValues()
        {
            var c = AppConfig.CreateDefault();
            Assert.Equal("O+Connect", c.AppProcessName);
            Assert.Equal(9, c.OfflineSeconds);
            Assert.Equal(60, c.WarmupSeconds);
            Assert.Equal(30, c.MinWarmupSeconds);
            Assert.Equal(600, c.MaxWarmupSeconds);
            Assert.Empty(c.AllowedRemoteIpPrefixes);
            Assert.Empty(c.IgnoredRemoteIpPrefixes);
        }

        [Theory]
        [InlineData(0, 9)]     // 非法值回退默认
        [InlineData(-5, 9)]
        [InlineData(5, 5)]     // 合法值保持
        [InlineData(120, 120)] // 上边界
        [InlineData(500, 120)] // 超上界钳制
        public void Normalize_ClampsOfflineSeconds(int input, int expected)
        {
            var c = AppConfig.CreateDefault();
            c.OfflineSeconds = input;
            c.Normalize();
            Assert.Equal(expected, c.OfflineSeconds);
        }

        [Fact]
        public void Normalize_BlankProcessName_FallsBackToDefault()
        {
            var c = AppConfig.CreateDefault();
            c.AppProcessName = "  ";
            c.Normalize();
            Assert.Equal("O+Connect", c.AppProcessName);
        }

        [Fact]
        public void Normalize_EmptyPrefixes_PreservedAsEmptyForPrivateNetworkAutoMatch()
        {
            var c = AppConfig.CreateDefault();
            c.AllowedRemoteIpPrefixes = new[] { "  ", "" };
            c.IgnoredRemoteIpPrefixes = null!;
            c.Normalize();
            Assert.Empty(c.AllowedRemoteIpPrefixes);
            Assert.Empty(c.IgnoredRemoteIpPrefixes);

            // 经 Normalize() 后的默认配置必须能匹配 192.168 / 10 / 172.16 / IPv6 链路本地，且拒绝公网 IP
            Assert.True(TcpConnectionChecker.HasAllowedRemoteIpPrefix("192.168.1.5", c, _ => false));
            Assert.True(TcpConnectionChecker.HasAllowedRemoteIpPrefix("10.0.0.8", c, _ => false));
            Assert.True(TcpConnectionChecker.HasAllowedRemoteIpPrefix("172.16.12.34", c, _ => false));
            Assert.True(TcpConnectionChecker.HasAllowedRemoteIpPrefix("fe80::1234", c, _ => false));
            Assert.False(TcpConnectionChecker.HasAllowedRemoteIpPrefix("8.8.8.8", c, _ => false));
        }

        [Theory]
        [InlineData(0, 60)]     // 非法值回退默认
        [InlineData(10, 30)]    // 低于 MinWarmup → Min
        [InlineData(700, 600)]  // 超过 MaxWarmup → Max
        [InlineData(100, 100)]  // 合法值保持
        public void Normalize_ClampsWarmupSeconds(int warmup, int expected)
        {
            var c = AppConfig.CreateDefault(); // Min=30, Max=600
            c.WarmupSeconds = warmup;
            c.Normalize();
            Assert.Equal(expected, c.WarmupSeconds);
        }

        [Theory]
        [InlineData(0, 7)]     // 非法值回退默认
        [InlineData(-1, 7)]
        [InlineData(1, 1)]
        [InlineData(7, 7)]
        [InlineData(400, 365)] // 超上界钳制
        public void Normalize_ClampsLogRetentionDays(int input, int expected)
        {
            var c = AppConfig.CreateDefault();
            c.LogRetentionDays = input;
            c.Normalize();
            Assert.Equal(expected, c.LogRetentionDays);
        }

        [Fact]
        public void CreateDefault_LogRetentionDays_Is7()
        {
            Assert.Equal(7, AppConfig.CreateDefault().LogRetentionDays);
        }

        [Fact]
        public void CreateDefault_LogVerbose_IsDisabled()
        {
            Assert.False(AppConfig.CreateDefault().LogVerbose);
        }

        [Fact]
        public void CreateDefault_CheckUpdatesOnStartup_IsEnabled()
        {
            Assert.True(AppConfig.CreateDefault().CheckUpdatesOnStartup);
        }

        [Fact]
        public void Normalize_MaxWarmupBelowMin_ClampsUpToMin()
        {
            var c = AppConfig.CreateDefault();
            c.MaxWarmupSeconds = 5; // 小于 MinWarmup(30)
            c.Normalize();
            Assert.Equal(30, c.MaxWarmupSeconds);
            Assert.Equal(30, c.WarmupSeconds); // Clamp(60, 30, 30, 60) → 30
        }

        [Fact]
        public void Normalize_TrimsIpPrefixLists()
        {
            var c = AppConfig.CreateDefault();
            c.AllowedRemoteIpPrefixes = new[] { " 192.168. ", " 10." };
            c.IgnoredRemoteIpPrefixes = new[] { " 172.16. " };
            c.Normalize();
            Assert.Equal(new[] { "192.168.", "10." }, c.AllowedRemoteIpPrefixes);
            Assert.Equal(new[] { "172.16." }, c.IgnoredRemoteIpPrefixes);
        }

        [Fact]
        public void Normalize_TrimsAppProcessName()
        {
            var c = AppConfig.CreateDefault();
            c.AppProcessName = "  O+Connect  ";
            c.Normalize();
            Assert.Equal("O+Connect", c.AppProcessName);
        }

        [Fact]
        public void Storage_SaveAndLoad_RoundTripsAllFields()
        {
            string testKey = $@"Software\OLock_Test_{Guid.NewGuid():N}";
            var prevConfig = Program.config;
            bool prevSleep = Program.autoSleep;
            bool prevScreenOff = Program.autoScreenOff;
            try
            {
                Program.config = new AppConfig
                {
                    AppProcessName = "CustomConnect",
                    OfflineSeconds = 15,
                    WarmupSeconds = 90,
                    MinWarmupSeconds = 20,
                    MaxWarmupSeconds = 300,
                    AllowedRemoteIpPrefixes = new[] { "192.168.50.", "fe80:" },
                    IgnoredRemoteIpPrefixes = new[] { "192.168.50.1" },
                    SleepCommand = "custom-sleep.exe",
                    SleepArguments = "--fast",
                    LogRetentionDays = 14,
                    LogVerbose = true,
                    CheckUpdatesOnStartup = false
                };
                Program.autoSleep = true;
                Program.autoScreenOff = false;

                AppConfigStorage.SaveSettings(testKey);

                // 重置为默认值再读回
                Program.config = AppConfig.CreateDefault();
                Program.autoSleep = false;
                Program.autoScreenOff = true;

                AppConfigStorage.LoadSettings(testKey);
                Program.config.Normalize();

                Assert.Equal("CustomConnect", Program.config.AppProcessName);
                Assert.Equal(15, Program.config.OfflineSeconds);
                Assert.Equal(90, Program.config.WarmupSeconds);
                Assert.Equal(20, Program.config.MinWarmupSeconds);
                Assert.Equal(300, Program.config.MaxWarmupSeconds);
                Assert.Equal(new[] { "192.168.50.", "fe80:" }, Program.config.AllowedRemoteIpPrefixes);
                Assert.Equal(new[] { "192.168.50.1" }, Program.config.IgnoredRemoteIpPrefixes);
                Assert.Equal("custom-sleep.exe", Program.config.SleepCommand);
                Assert.Equal("--fast", Program.config.SleepArguments);
                Assert.Equal(14, Program.config.LogRetentionDays);
                Assert.True(Program.config.LogVerbose);
                Assert.False(Program.config.CheckUpdatesOnStartup);
                Assert.True(Program.autoSleep);
                Assert.False(Program.autoScreenOff);
            }
            finally
            {
                Program.config = prevConfig;
                Program.autoSleep = prevSleep;
                Program.autoScreenOff = prevScreenOff;
                Registry.CurrentUser.DeleteSubKeyTree(testKey, throwOnMissingSubKey: false);
            }
        }

        [Fact]
        public void Storage_LoadSettings_MigratesLegacyOfflineThresholdAndIgnoresSingleCorruptKey()
        {
            string testKey = $@"Software\OLock_Test_{Guid.NewGuid():N}";
            var prevConfig = Program.config;
            bool prevSleep = Program.autoSleep;
            bool prevScreenOff = Program.autoScreenOff;
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(testKey))
                {
                    key.SetValue("OfflineThreshold", 5);
                    key.SetValue("CheckIntervalSeconds", 4);
                    key.SetValue("WarmupSeconds", "corrupted-int");   // 单项损坏不应中断其余项读取
                    key.SetValue("LogRetentionDays", 21);
                    key.SetValue("CheckUpdatesOnStartup", "not-a-bool");
                }

                Program.config = AppConfig.CreateDefault();
                AppConfigStorage.LoadSettings(testKey);
                Program.config.Normalize();

                Assert.Equal(20, Program.config.OfflineSeconds);     // 5 * 4 迁移生效
                Assert.Equal(60, Program.config.WarmupSeconds);      // 损坏项回退默认
                Assert.Equal(21, Program.config.LogRetentionDays);   // 后续有效项正常读取
                Assert.True(Program.config.CheckUpdatesOnStartup);   // 损坏布尔保持默认
            }
            finally
            {
                Program.config = prevConfig;
                Program.autoSleep = prevSleep;
                Program.autoScreenOff = prevScreenOff;
                Registry.CurrentUser.DeleteSubKeyTree(testKey, throwOnMissingSubKey: false);
            }
        }

        [Fact]
        public void SettingsForm_ApplySettingsFromFields_AtomicallySwapsConfigAndSyncsMonitor()
        {
            string testKey = $@"Software\OLock_Test_{Guid.NewGuid():N}";
            var prevConfig = Program.config;
            var prevMonitor = Program.monitor;
            try
            {
                var originalConfig = AppConfig.CreateDefault();
                originalConfig.WarmupSeconds = 60;
                Program.config = originalConfig;
                Program.monitor = new MonitorStateMachine(originalConfig, _ => { }, _ => { });

                // 保存新配置（传入超界的 WarmupSeconds=9999，应先 Normalize 钳制至 600 再原子替换引用）
                var applied = SettingsForm.ApplySettingsFromFields(
                    originalConfig,
                    processName: "  NewConnect  ",
                    offlineSeconds: 12,
                    warmupSeconds: 9999,
                    allowedPrefixesCsv: " 192.168.5. , 10.1. ",
                    ignoredPrefixesCsv: " 192.168.5.1 ",
                    sleepCommand: "rundll32.exe",
                    sleepArguments: "powrprof.dll,SetSuspendState 0,1,0",
                    logRetentionDays: 10,
                    logVerbose: true,
                    checkUpdatesOnStartup: false,
                    registrySubKey: testKey);

                // 旧对象未被原地篡改，全局 config 已切换为规整后的新实例
                Assert.Equal("O+Connect", originalConfig.AppProcessName);
                Assert.Equal(60, originalConfig.WarmupSeconds);
                Assert.Same(applied, Program.config);
                Assert.NotSame(originalConfig, Program.config);
                Assert.Equal("NewConnect", applied.AppProcessName);
                Assert.Equal(600, applied.WarmupSeconds);
                Assert.Equal(new[] { "192.168.5.", "10.1." }, applied.AllowedRemoteIpPrefixes);
                Assert.Equal(new[] { "192.168.5.1" }, applied.IgnoredRemoteIpPrefixes);

                // 状态机已同步拿到新配置：进入缓冲期应使用新的 WarmupSeconds=600
                Program.monitor.StartWarmup();
                Assert.Equal(600, Program.monitor.WarmupRemaining);
            }
            finally
            {
                Program.monitor = prevMonitor;
                Program.config = prevConfig;
                Registry.CurrentUser.DeleteSubKeyTree(testKey, throwOnMissingSubKey: false);
            }
        }

        [Fact]
        public async Task WinFormsAutoInstallGuard_KeepsAutoInstallFalseAcrossAsyncThreadSwitchAndControlCreation()
        {
            Assert.True(WinFormsSafeTestFramework.IsActiveForTest);
            Assert.False(WindowsFormsSynchronizationContext.AutoInstall);
            Assert.False(SynchronizationContext.Current is WindowsFormsSynchronizationContext);

            // 多次经过异步挂起与线程池唤醒，验证 async Task 切换工作线程后的延续仍禁用 AutoInstall
            for (int i = 0; i < 8; i++)
            {
                await Task.Run(() => Thread.Sleep(1));
                Assert.False(WindowsFormsSynchronizationContext.AutoInstall);
                Assert.False(SynchronizationContext.Current is WindowsFormsSynchronizationContext);
            }

            // 在异步切线程后创建真实 WinForms 控件并触发句柄创建，绝不可自动安装无人泵的 WindowsFormsSynchronizationContext
            using (var control = new Control())
            {
                _ = control.Handle;
                Assert.False(SynchronizationContext.Current is WindowsFormsSynchronizationContext);
            }

            // 若上面误装了无人泵的 WindowsFormsSynchronizationContext，此处的 await 会永久死锁
            await Task.Delay(5);
            Assert.False(WindowsFormsSynchronizationContext.AutoInstall);
        }

        [Fact]
        public void DisableWinFormsAutoInstallAttribute_SameThread_RestoresAutoInstallAndClearsStrayContext()
        {
            MethodInfo method = typeof(AppConfigTests).GetMethod(
                nameof(DisableWinFormsAutoInstallAttribute_SameThread_RestoresAutoInstallAndClearsStrayContext))!;
            var attr = new DisableWinFormsAutoInstallAttribute();
            bool originalAutoInstall = WindowsFormsSynchronizationContext.AutoInstall;
            SynchronizationContext? originalCtx = SynchronizationContext.Current;
            try
            {
                // 分支 A：正常上下文下，Before 禁用 AutoInstall，After 恢复 AutoInstall 并清理用例泄漏的 WindowsFormsSynchronizationContext
                var sentinelCtx = new SynchronizationContext();
                WindowsFormsSynchronizationContext.AutoInstall = true;
                SynchronizationContext.SetSynchronizationContext(sentinelCtx);

                attr.Before(method);
                Assert.False(WindowsFormsSynchronizationContext.AutoInstall);
                Assert.Same(sentinelCtx, SynchronizationContext.Current);

                using (var strayCtxA = new WindowsFormsSynchronizationContext())
                {
                    SynchronizationContext.SetSynchronizationContext(strayCtxA);
                    Assert.IsType<WindowsFormsSynchronizationContext>(SynchronizationContext.Current);

                    attr.After(method);
                    Assert.True(WindowsFormsSynchronizationContext.AutoInstall);
                    Assert.Same(sentinelCtx, SynchronizationContext.Current);
                }

                // 分支 B：若进入 Before 前已有残留 WindowsFormsSynchronizationContext，Before 立即清理且 After 不回填脏上下文
                using (var strayCtxB1 = new WindowsFormsSynchronizationContext())
                using (var strayCtxB2 = new WindowsFormsSynchronizationContext())
                {
                    WindowsFormsSynchronizationContext.AutoInstall = true;
                    SynchronizationContext.SetSynchronizationContext(strayCtxB1);

                    attr.Before(method);
                    Assert.False(WindowsFormsSynchronizationContext.AutoInstall);
                    Assert.Null(SynchronizationContext.Current);

                    SynchronizationContext.SetSynchronizationContext(strayCtxB2);
                    attr.After(method);
                    Assert.True(WindowsFormsSynchronizationContext.AutoInstall);
                    Assert.Null(SynchronizationContext.Current);
                }
            }
            finally
            {
                WindowsFormsSynchronizationContext.AutoInstall = originalAutoInstall;
                SynchronizationContext.SetSynchronizationContext(originalCtx);
            }
        }

        [Fact]
        public void DisableWinFormsAutoInstallAttribute_CrossThreadAfter_DoesNotOverwriteOtherThreadAutoInstallAndClearsStrayContext()
        {
            MethodInfo method = typeof(AppConfigTests).GetMethod(
                nameof(DisableWinFormsAutoInstallAttribute_CrossThreadAfter_DoesNotOverwriteOtherThreadAutoInstallAndClearsStrayContext))!;
            var attr = new DisableWinFormsAutoInstallAttribute();
            bool originalAutoInstall = WindowsFormsSynchronizationContext.AutoInstall;
            SynchronizationContext? originalCtx = SynchronizationContext.Current;
            int enterThreadId = Environment.CurrentManagedThreadId;
            try
            {
                WindowsFormsSynchronizationContext.AutoInstall = true;
                attr.Before(method);
                Assert.False(WindowsFormsSynchronizationContext.AutoInstall);

                bool? otherThreadAutoInstallAfter = null;
                SynchronizationContext? otherThreadCtxAfter = null;
                int otherThreadId = -1;
                Exception? threadFailure = null;

                var otherThread = new Thread(() =>
                {
                    using var strayCtx = new WindowsFormsSynchronizationContext();
                    try
                    {
                        otherThreadId = Environment.CurrentManagedThreadId;
                        WindowsFormsSynchronizationContext.AutoInstall = false;
                        SynchronizationContext.SetSynchronizationContext(strayCtx);

                        attr.After(method);

                        otherThreadAutoInstallAfter = WindowsFormsSynchronizationContext.AutoInstall;
                        otherThreadCtxAfter = SynchronizationContext.Current;
                    }
                    catch (Exception ex)
                    {
                        threadFailure = ex;
                    }
                    finally
                    {
                        SynchronizationContext.SetSynchronizationContext(null);
                    }
                });
                otherThread.IsBackground = true;
                otherThread.Start();
                Assert.True(otherThread.Join(TimeSpan.FromSeconds(5)));

                Assert.Null(threadFailure);
                Assert.NotEqual(enterThreadId, otherThreadId);
                // 跨线程 After 不得把进入线程的 prevAutoInstall=true 写回另一条线程
                Assert.False(otherThreadAutoInstallAfter);
                // 但必须清除另一条线程上残留的 WindowsFormsSynchronizationContext
                Assert.Null(otherThreadCtxAfter);
            }
            finally
            {
                WindowsFormsSynchronizationContext.AutoInstall = originalAutoInstall;
                SynchronizationContext.SetSynchronizationContext(originalCtx);
            }
        }

        [Fact]
        public async Task AutoInstallDisablingSyncContext_WithNullInner_ProtectsContinuationsWithoutLeakingEntryThread()
        {
            bool? entryThreadAutoInstallAfterKickoff = null;
            SynchronizationContext? entryThreadCtxAfterKickoff = null;
            bool? autoInstallBeforeAwait = null;
            bool? autoInstallAfterYield = null;
            bool? autoInstallAfterDelay = null;
            bool? autoInstallInsideSend = null;
            bool? autoInstallAfterSend = null;
            bool? strayContextAvoided = null;
            Task? asyncWork = null;
            Exception? entryThreadError = null;

            var entryThread = new Thread(() =>
            {
                bool prevAuto = WindowsFormsSynchronizationContext.AutoInstall;
                SynchronizationContext? prevCtx = SynchronizationContext.Current;
                try
                {
                    WindowsFormsSynchronizationContext.AutoInstall = true;
                    SynchronizationContext.SetSynchronizationContext(null);

                    var nullInnerCtx = new AutoInstallDisablingSyncContext(null);
                    nullInnerCtx.Send(_ =>
                    {
                        autoInstallInsideSend = WindowsFormsSynchronizationContext.AutoInstall;
                    }, null);
                    autoInstallAfterSend = WindowsFormsSynchronizationContext.AutoInstall;

                    async Task RunAsyncBody()
                    {
                        autoInstallBeforeAwait = WindowsFormsSynchronizationContext.AutoInstall;
                        await Task.Yield();
                        autoInstallAfterYield = WindowsFormsSynchronizationContext.AutoInstall;
                        await Task.Delay(1);
                        autoInstallAfterDelay = WindowsFormsSynchronizationContext.AutoInstall;
                        using var control = new Control();
                        _ = control.Handle;
                        strayContextAvoided = SynchronizationContext.Current is not WindowsFormsSynchronizationContext;
                    }

                    // 模拟非 async RunTestCaseAsync 的同步启动边界：
                    // 在 pending Task 返回给调用方之前，进入线程 T1 必须立即恢复 AutoInstall=true 与原同步上下文
                    using (WinFormsAutoInstallScope.Enter())
                    {
                        SynchronizationContext.SetSynchronizationContext(nullInnerCtx);
                        try
                        {
                            asyncWork = RunAsyncBody();
                        }
                        finally
                        {
                            SynchronizationContext.SetSynchronizationContext(null);
                        }
                    }

                    entryThreadAutoInstallAfterKickoff = WindowsFormsSynchronizationContext.AutoInstall;
                    entryThreadCtxAfterKickoff = SynchronizationContext.Current;
                }
                catch (Exception ex)
                {
                    entryThreadError = ex;
                }
                finally
                {
                    WindowsFormsSynchronizationContext.AutoInstall = prevAuto;
                    SynchronizationContext.SetSynchronizationContext(prevCtx);
                }
            })
            {
                IsBackground = true
            };

            entryThread.Start();
            Assert.True(entryThread.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(entryThreadError);
            Assert.NotNull(asyncWork);
            await asyncWork!.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(autoInstallInsideSend);
            Assert.True(autoInstallAfterSend);
            Assert.False(autoInstallBeforeAwait);
            Assert.False(autoInstallAfterYield);
            Assert.False(autoInstallAfterDelay);
            Assert.True(strayContextAvoided);
            Assert.True(entryThreadAutoInstallAfterKickoff);
            Assert.Null(entryThreadCtxAfterKickoff);
        }

        [Fact]
        public void WinFormsSafeTestAssemblyRunner_SetupSyncContextWithNullCurrent_InstallsWrapperAndRestoresOnDispose()
        {
            SynchronizationContext? installed = null;
            SynchronizationContext? innerOfInstalled = null;
            SynchronizationContext? afterDispose = null;
            Exception? threadError = null;

            var t = new Thread(() =>
            {
                SynchronizationContext? prevCtx = SynchronizationContext.Current;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(null);
                    var assemblyInfo = Reflector.Wrap(typeof(AppConfigTests).Assembly);
                    var testAssembly = new TestAssembly(assemblyInfo);
                    using (var runner = new WinFormsSafeTestAssemblyRunner(
                        testAssembly,
                        Array.Empty<IXunitTestCase>(),
                        new NullMessageSink(),
                        new NullMessageSink(),
                        new NullExecutionOptions()))
                    {
                        // maxParallelThreads <= 0 时，base.SetupSyncContext 不安装 MaxConcurrencySyncContext，保持 Current == null
                        runner.InvokeSetupSyncContextForTest(maxParallelThreads: -1);
                        installed = SynchronizationContext.Current;
                        innerOfInstalled = (installed as AutoInstallDisablingSyncContext)?.InnerContextForTest;
                    }
                    afterDispose = SynchronizationContext.Current;
                }
                catch (Exception ex)
                {
                    threadError = ex;
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(prevCtx);
                }
            })
            {
                IsBackground = true
            };

            t.Start();
            Assert.True(t.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(threadError);
            Assert.IsType<AutoInstallDisablingSyncContext>(installed);
            Assert.Null(innerOfInstalled);
            Assert.Null(afterDispose);
        }

        [Fact]
        public async Task WinFormsSafeTestAssemblyRunner_BeforeTestAssemblyFinished_SanitizesDirtyWinFormsCtxAndRespectsSetupThreadAffinity()
        {
            FieldInfo originalSyncCtxField = typeof(XunitTestAssemblyRunner).GetField(
                "originalSyncContext",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.NotNull(originalSyncCtxField);

            // H3 场景 1：经由真实 AfterTestAssemblyStartingAsync + RunTestCollectionsAsync 写入 xUnit 基类 originalSyncContext=dirtyWfCtx，
            // 验证 BeforeTestAssemblyFinishedAsync 先跑基类再净化，绝不把脏 WindowsFormsSynchronizationContext 残留回 T0
            SynchronizationContext? capturedOriginalCtx1 = null;
            SynchronizationContext? t0AfterFinish = null;
            Task? t0StartTask = null;
            Task<RunSummary>? t0CollectionsTask = null;
            Task? t0FinishTask = null;
            Exception? t0Error = null;
            var t0 = new Thread(() =>
            {
                SynchronizationContext? prevCtx = SynchronizationContext.Current;
                using var dirtyWfCtx = new WindowsFormsSynchronizationContext();
                try
                {
                    SynchronizationContext.SetSynchronizationContext(dirtyWfCtx);
                    var assemblyInfo = Reflector.Wrap(typeof(AppConfigTests).Assembly);
                    var testAssembly = new TestAssembly(assemblyInfo);
                    using var bus = new NullMessageBus();
                    using var cts = new CancellationTokenSource();
                    using var runner = new WinFormsSafeTestAssemblyRunner(
                        testAssembly,
                        Array.Empty<IXunitTestCase>(),
                        new NullMessageSink(),
                        new NullMessageSink(),
                        new ParallelExecutionOptions(disableParallelization: false, maxParallelThreads: 2));

                    // 真实 AfterTestAssemblyStartingAsync + RunTestCollectionsAsync 才会初始化并行选项、填充基类 originalSyncContext 并调用 SetupSyncContext
                    t0StartTask = runner.InvokeAfterTestAssemblyStartingForTestAsync();
                    t0CollectionsTask = runner.InvokeRunTestCollectionsForTestAsync(bus, cts);
                    capturedOriginalCtx1 = (SynchronizationContext?)originalSyncCtxField.GetValue(runner);
                    t0FinishTask = runner.InvokeBeforeTestAssemblyFinishedForTestAsync();
                    t0AfterFinish = SynchronizationContext.Current;
                    Assert.Same(dirtyWfCtx, capturedOriginalCtx1);
                }
                catch (Exception ex)
                {
                    t0Error = ex;
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(prevCtx);
                }
            })
            {
                IsBackground = true
            };
            t0.Start();
            Assert.True(t0.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(t0Error);
            Assert.NotNull(t0StartTask);
            await t0StartTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(t0CollectionsTask);
            await t0CollectionsTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(t0FinishTask);
            await t0FinishTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(t0AfterFinish);

            // H3 场景 2：经由真实 AfterTestAssemblyStartingAsync + RunTestCollectionsAsync 写入基类 originalSyncContext=t0CustomCtx，
            // 跨线程在工作线程 T1（分别持有自定义 t1OwnCtx 与包装上下文）结束时，绝不把 T0 的 t0CustomCtx 泄漏写到 T1，且 T0 在 Dispose 时仍能还原
            var t0CustomCtx = new SynchronizationContext();
            var t1OwnCtx = new SynchronizationContext();
            SynchronizationContext? capturedOriginalCtx2 = null;
            SynchronizationContext? t1CustomAfterFinish = null;
            SynchronizationContext? t1WrapperAfterFinish = null;
            SynchronizationContext? t0AfterDispose = null;
            Task? t0AffinityStartTask = null;
            Task<RunSummary>? t0AffinityCollectionsTask = null;
            Task? t1FinishTask1 = null;
            Task? t1FinishTask2 = null;
            Exception? affinityError = null;

            var t0Affinity = new Thread(() =>
            {
                SynchronizationContext? prevCtx = SynchronizationContext.Current;
                try
                {
                    SynchronizationContext.SetSynchronizationContext(t0CustomCtx);
                    var assemblyInfo = Reflector.Wrap(typeof(AppConfigTests).Assembly);
                    var testAssembly = new TestAssembly(assemblyInfo);
                    using var bus = new NullMessageBus();
                    using var cts = new CancellationTokenSource();
                    using (var runner = new WinFormsSafeTestAssemblyRunner(
                        testAssembly,
                        Array.Empty<IXunitTestCase>(),
                        new NullMessageSink(),
                        new NullMessageSink(),
                        new ParallelExecutionOptions(disableParallelization: false, maxParallelThreads: 2)))
                    {
                        t0AffinityStartTask = runner.InvokeAfterTestAssemblyStartingForTestAsync();
                        t0AffinityCollectionsTask = runner.InvokeRunTestCollectionsForTestAsync(bus, cts);
                        capturedOriginalCtx2 = (SynchronizationContext?)originalSyncCtxField.GetValue(runner);

                        Exception? t1Ex = null;
                        var t1 = new Thread(() =>
                        {
                            SynchronizationContext? prevT1 = SynchronizationContext.Current;
                            try
                            {
                                // 子场景 2a：T1 原本持有自身的 t1OwnCtx，不得被基类覆盖成 t0CustomCtx
                                SynchronizationContext.SetSynchronizationContext(t1OwnCtx);
                                t1FinishTask1 = runner.InvokeBeforeTestAssemblyFinishedForTestAsync();
                                t1CustomAfterFinish = SynchronizationContext.Current;

                                // 子场景 2b：T1 原本持有包装上下文，结束后应被净化为 null 而非 t0CustomCtx
                                SynchronizationContext.SetSynchronizationContext(new AutoInstallDisablingSyncContext(null));
                                t1FinishTask2 = runner.InvokeBeforeTestAssemblyFinishedForTestAsync();
                                t1WrapperAfterFinish = SynchronizationContext.Current;
                            }
                            catch (Exception ex)
                            {
                                t1Ex = ex;
                            }
                            finally
                            {
                                SynchronizationContext.SetSynchronizationContext(prevT1);
                            }
                        })
                        {
                            IsBackground = true
                        };
                        t1.Start();
                        Assert.True(t1.Join(TimeSpan.FromSeconds(5)));
                        Assert.Null(t1Ex);
                    }
                    t0AfterDispose = SynchronizationContext.Current;
                }
                catch (Exception ex)
                {
                    affinityError = ex;
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(prevCtx);
                }
            })
            {
                IsBackground = true
            };
            t0Affinity.Start();
            Assert.True(t0Affinity.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(affinityError);
            Assert.NotNull(t0AffinityStartTask);
            await t0AffinityStartTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(t0AffinityCollectionsTask);
            await t0AffinityCollectionsTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(t0CustomCtx, capturedOriginalCtx2);
            Assert.NotNull(t1FinishTask1);
            await t1FinishTask1!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(t1FinishTask2);
            await t1FinishTask2!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(t1OwnCtx, t1CustomAfterFinish);
            Assert.NotSame(t0CustomCtx, t1CustomAfterFinish);
            Assert.Null(t1WrapperAfterFinish);
            Assert.NotSame(t0CustomCtx, t1WrapperAfterFinish);
            Assert.Same(t0CustomCtx, t0AfterDispose);
        }

        [Fact]
        public void DisableWinFormsAutoInstallAttribute_ConcurrentTheoryRows_IsolateScopesPerExecutionFlow()
        {
            MethodInfo method = typeof(AppConfigTests).GetMethod(
                nameof(DisableWinFormsAutoInstallAttribute_ConcurrentTheoryRows_IsolateScopesPerExecutionFlow))!;
            // 同一特性实例模拟 xUnit 2.5.3 对 [Theory] 多条数据行的复用
            var sharedAttr = new DisableWinFormsAutoInstallAttribute();
            using var bothEntered = new Barrier(2);
            using var row1Done = new ManualResetEventSlim(false);

            bool? row1AutoAfter = null;
            bool? row2AutoAfter = null;
            SynchronizationContext? row1CtxAfter = null;
            SynchronizationContext? row2CtxAfter = null;
            var sentinel1 = new SynchronizationContext();
            var sentinel2 = new SynchronizationContext();
            Exception? row1Error = null;
            Exception? row2Error = null;

            var t1 = new Thread(() =>
            {
                bool prevAuto = WindowsFormsSynchronizationContext.AutoInstall;
                SynchronizationContext? prevCtx = SynchronizationContext.Current;
                using var strayWfCtx = new WindowsFormsSynchronizationContext();
                try
                {
                    WindowsFormsSynchronizationContext.AutoInstall = true;
                    SynchronizationContext.SetSynchronizationContext(sentinel1);
                    sharedAttr.Before(method);
                    Assert.False(WindowsFormsSynchronizationContext.AutoInstall);

                    // 等待行 2 也完成 Before，确保两个数据行并发重叠
                    bothEntered.SignalAndWait(TimeSpan.FromSeconds(5));

                    SynchronizationContext.SetSynchronizationContext(strayWfCtx);
                    sharedAttr.After(method);
                    row1AutoAfter = WindowsFormsSynchronizationContext.AutoInstall;
                    row1CtxAfter = SynchronizationContext.Current;
                }
                catch (Exception ex)
                {
                    row1Error = ex;
                }
                finally
                {
                    row1Done.Set();
                    WindowsFormsSynchronizationContext.AutoInstall = prevAuto;
                    SynchronizationContext.SetSynchronizationContext(prevCtx);
                }
            })
            {
                IsBackground = true
            };

            var t2 = new Thread(() =>
            {
                bool prevAuto = WindowsFormsSynchronizationContext.AutoInstall;
                SynchronizationContext? prevCtx = SynchronizationContext.Current;
                using var strayWfCtx = new WindowsFormsSynchronizationContext();
                try
                {
                    WindowsFormsSynchronizationContext.AutoInstall = false;
                    SynchronizationContext.SetSynchronizationContext(sentinel2);
                    sharedAttr.Before(method);
                    Assert.False(WindowsFormsSynchronizationContext.AutoInstall);

                    bothEntered.SignalAndWait(TimeSpan.FromSeconds(5));
                    Assert.True(row1Done.Wait(TimeSpan.FromSeconds(5)));

                    SynchronizationContext.SetSynchronizationContext(strayWfCtx);
                    sharedAttr.After(method);
                    row2AutoAfter = WindowsFormsSynchronizationContext.AutoInstall;
                    row2CtxAfter = SynchronizationContext.Current;
                }
                catch (Exception ex)
                {
                    row2Error = ex;
                }
                finally
                {
                    WindowsFormsSynchronizationContext.AutoInstall = prevAuto;
                    SynchronizationContext.SetSynchronizationContext(prevCtx);
                }
            })
            {
                IsBackground = true
            };

            t1.Start();
            t2.Start();
            Assert.True(t1.Join(TimeSpan.FromSeconds(5)));
            Assert.True(t2.Join(TimeSpan.FromSeconds(5)));

            Assert.Null(row1Error);
            Assert.Null(row2Error);
            Assert.True(row1AutoAfter);
            Assert.Same(sentinel1, row1CtxAfter);
            Assert.False(row2AutoAfter);
            Assert.Same(sentinel2, row2CtxAfter);
        }

        [Fact]
        public void AutoInstallDisablingSyncContext_CreateCopy_PreservesInnerContextWithoutDowngrade()
        {
            var customInner = new NoCreateCopySyncContext();
            var wrapper = new AutoInstallDisablingSyncContext(customInner);

            var copy = Assert.IsType<AutoInstallDisablingSyncContext>(wrapper.CreateCopy());
            Assert.Same(customInner, copy.InnerContextForTest);
            Assert.IsType<NoCreateCopySyncContext>(copy.InnerContextForTest);

            var nullWrapper = new AutoInstallDisablingSyncContext(null);
            var nullCopy = Assert.IsType<AutoInstallDisablingSyncContext>(nullWrapper.CreateCopy());
            Assert.Null(nullCopy.InnerContextForTest);
        }

        [Fact]
        public async Task SharedDeferredSyncContext_HandlesConcurrentPostsAndFlushesAll()
        {
            var deferred = new SharedDeferredSyncContext();
            Assert.Same(deferred, deferred.CreateCopy());

            const int producerCount = 4;
            const int itemsPerProducer = 25;
            int executed = 0;

            Task[] producers = new Task[producerCount];
            for (int p = 0; p < producerCount; p++)
            {
                producers[p] = Task.Run(() =>
                {
                    for (int i = 0; i < itemsPerProducer; i++)
                    {
                        deferred.Post(_ => Interlocked.Increment(ref executed), null);
                    }
                });
            }

            await Task.WhenAll(producers);
            Assert.Equal(producerCount * itemsPerProducer, deferred.PendingCount);
            Assert.Equal(0, Volatile.Read(ref executed));

            deferred.FlushAll();
            Assert.Equal(0, deferred.PendingCount);
            Assert.Equal(producerCount * itemsPerProducer, Volatile.Read(ref executed));
        }

        private sealed class NoCreateCopySyncContext : SynchronizationContext
        {
        }

        private sealed class NullExecutionOptions : ITestFrameworkExecutionOptions
        {
            public TValue GetValue<TValue>(string name) => default!;
            public void SetValue<TValue>(string name, TValue value) { }
        }

        private sealed class ParallelExecutionOptions : ITestFrameworkExecutionOptions
        {
            private readonly bool disableParallelization;
            private readonly int maxParallelThreads;

            public ParallelExecutionOptions(bool disableParallelization, int maxParallelThreads)
            {
                this.disableParallelization = disableParallelization;
                this.maxParallelThreads = maxParallelThreads;
            }

            public TValue GetValue<TValue>(string name)
            {
                if (name == "xunit.execution.DisableParallelization")
                    return (TValue)(object)disableParallelization;
                if (name == "xunit.execution.MaxParallelThreads")
                    return (TValue)(object)maxParallelThreads;
                return default!;
            }

            public void SetValue<TValue>(string name, TValue value) { }
        }

        private sealed class NullMessageBus : IMessageBus
        {
            public bool QueueMessage(IMessageSinkMessage message) => true;
            public void Dispose() { }
        }
    }

    // 验证未显式标注 [DisableWinFormsAutoInstall] 的测试类也受程序集级 WinFormsSafeTestFramework 自动保护
    public class WinFormsSafeTestFrameworkAutomaticGuardTests
    {
        [Fact]
        public async Task UnannotatedTestClass_AutomaticallyDisablesAutoInstallAcrossAsyncAwait()
        {
            Assert.True(WinFormsSafeTestFramework.IsActiveForTest);
            Assert.False(WindowsFormsSynchronizationContext.AutoInstall);
            Assert.False(SynchronizationContext.Current is WindowsFormsSynchronizationContext);

            await Task.Run(() => Thread.Sleep(1));
            Assert.False(WindowsFormsSynchronizationContext.AutoInstall);

            using (var control = new Control())
            {
                _ = control.Handle;
                Assert.False(SynchronizationContext.Current is WindowsFormsSynchronizationContext);
            }

            await Task.Delay(5);
            Assert.False(WindowsFormsSynchronizationContext.AutoInstall);
        }
    }
}
