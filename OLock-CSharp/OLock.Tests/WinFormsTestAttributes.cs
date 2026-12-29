using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("OLock.Tests.WinFormsSafeTestFramework", "OLock.Tests")]

namespace OLock.Tests
{
    // 在当前测试线程作用域内禁用 WindowsFormsSynchronizationContext.AutoInstall，
    // 并在退出时按线程安全恢复原值及清理任何残留的无人泵 WindowsFormsSynchronizationContext。
    internal readonly struct WinFormsAutoInstallScope : IDisposable
    {
        private readonly int enterThreadId;
        private readonly bool prevAutoInstall;
        private readonly SynchronizationContext? prevSyncContext;

        private WinFormsAutoInstallScope(int enterThreadId, bool prevAutoInstall, SynchronizationContext? prevSyncContext)
        {
            this.enterThreadId = enterThreadId;
            this.prevAutoInstall = prevAutoInstall;
            this.prevSyncContext = prevSyncContext;
        }

        public static WinFormsAutoInstallScope Enter()
        {
            bool prevAuto = WindowsFormsSynchronizationContext.AutoInstall;
            SynchronizationContext? prevCtx = SynchronizationContext.Current;
            WindowsFormsSynchronizationContext.AutoInstall = false;
            if (prevCtx is WindowsFormsSynchronizationContext)
                SynchronizationContext.SetSynchronizationContext(null);
            return new WinFormsAutoInstallScope(Environment.CurrentManagedThreadId, prevAuto, prevCtx);
        }

        public void Dispose()
        {
            if (Environment.CurrentManagedThreadId == enterThreadId)
            {
                WindowsFormsSynchronizationContext.AutoInstall = prevAutoInstall;
                if (SynchronizationContext.Current is WindowsFormsSynchronizationContext)
                {
                    SynchronizationContext.SetSynchronizationContext(
                        prevSyncContext is WindowsFormsSynchronizationContext ? null : prevSyncContext);
                }
            }
            else if (SynchronizationContext.Current is WindowsFormsSynchronizationContext)
            {
                // async Task 切线程后不在进入时的原线程：不把原线程的 AutoInstall 写回新线程，
                // 但必须清理新线程上可能残留的 WindowsFormsSynchronizationContext，避免污染后续用例。
                SynchronizationContext.SetSynchronizationContext(null);
            }
        }
    }

    // 针对单个测试方法/测试类禁用 [ThreadStatic] WindowsFormsSynchronizationContext.AutoInstall，
    // 并在测试结束后恢复原值并清理残留的 WindowsFormsSynchronizationContext。
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
    public sealed class DisableWinFormsAutoInstallAttribute : BeforeAfterTestAttribute
    {
        private sealed class ScopeBox
        {
            public WinFormsAutoInstallScope Scope { get; }
            public ScopeBox(WinFormsAutoInstallScope scope) => Scope = scope;
        }

        // xUnit 2.5.3 对同一 [Theory] 的多条数据行会复用同一个特性实例；
        // 使用 AsyncLocal 按逻辑执行流隔离作用域，避免并发数据行互相覆盖。
        private readonly AsyncLocal<ScopeBox?> activeScope = new();

        public override void Before(MethodInfo methodUnderTest)
        {
            activeScope.Value = new ScopeBox(WinFormsAutoInstallScope.Enter());
        }

        public override void After(MethodInfo methodUnderTest)
        {
            var box = activeScope.Value;
            activeScope.Value = null;
            if (box != null)
            {
                box.Scope.Dispose();
            }
            else if (SynchronizationContext.Current is WindowsFormsSynchronizationContext)
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        }
    }

    // 程序集级 xUnit 2.5.3 测试框架扩展：
    // 1. 包装 xUnit 的同步上下文，使 async Task 在工作线程间切换延续时，每个目标工作线程均禁用 AutoInstall；
    // 2. 在每个测试用例的 RunTestCaseAsync 边界包裹 WinFormsAutoInstallScope，确保每条用例的进入/退出线程均安全隔离。
    public sealed class WinFormsSafeTestFramework : XunitTestFramework
    {
        private static int runnerInvocations;

        internal static bool IsActiveForTest => Volatile.Read(ref runnerInvocations) > 0;

        internal static void MarkRunnerActive() => Interlocked.Increment(ref runnerInvocations);

        public WinFormsSafeTestFramework(IMessageSink messageSink)
            : base(messageSink)
        {
        }

        protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName)
            => new WinFormsSafeTestFrameworkExecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);
    }

    internal sealed class WinFormsSafeTestFrameworkExecutor : XunitTestFrameworkExecutor
    {
        public WinFormsSafeTestFrameworkExecutor(
            AssemblyName assemblyName,
            ISourceInformationProvider sourceInformationProvider,
            IMessageSink diagnosticMessageSink)
            : base(assemblyName, sourceInformationProvider, diagnosticMessageSink)
        {
        }

        protected override async void RunTestCases(
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions)
        {
            using var assemblyRunner = new WinFormsSafeTestAssemblyRunner(
                TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
            await assemblyRunner.RunAsync();
        }
    }

    // 包装 xUnit 的同步上下文（或线程池派发），确保 async Task 在任意工作线程上恢复延续时都禁用 AutoInstall，
    // 且回调退出后自动清理残留的 WindowsFormsSynchronizationContext。
    internal sealed class AutoInstallDisablingSyncContext : SynchronizationContext
    {
        private readonly SynchronizationContext? inner;

        public AutoInstallDisablingSyncContext(SynchronizationContext? inner)
        {
            this.inner = inner;
        }

        internal SynchronizationContext? InnerContextForTest => inner;

        public override void Post(SendOrPostCallback d, object? state)
        {
            if (inner != null)
                inner.Post(s => ExecuteWithAutoInstallDisabled(d, s), state);
            else
                ThreadPool.QueueUserWorkItem(s => ExecuteWithAutoInstallDisabled(d, s), state);
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (inner != null)
                inner.Send(s => ExecuteWithAutoInstallDisabled(d, s), state);
            else
                ExecuteWithAutoInstallDisabled(d, state);
        }

        public override void OperationStarted() => inner?.OperationStarted();

        public override void OperationCompleted() => inner?.OperationCompleted();

        // 保留原始 inner 引用，避免调用 inner?.CreateCopy() 将未重写 CreateCopy 的 MaxConcurrencySyncContext 降级为基类 SynchronizationContext
        public override SynchronizationContext CreateCopy()
            => new AutoInstallDisablingSyncContext(inner);

        private void ExecuteWithAutoInstallDisabled(SendOrPostCallback d, object? state)
        {
            var prevCtx = SynchronizationContext.Current;
            using (WinFormsAutoInstallScope.Enter())
            {
                SynchronizationContext.SetSynchronizationContext(this);
                try
                {
                    d(state);
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(
                        prevCtx is WindowsFormsSynchronizationContext ? null : prevCtx);
                }
            }
        }
    }

    // 线程安全的延迟同步上下文：基于 ConcurrentQueue 暂存 Post 回调，供测试在断言时机主动 FlushAll() 消费，
    // 便于在多测试文件间共享，消除后台线程并发 Post 的队列竞态。
    internal sealed class SharedDeferredSyncContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> queue = new();

        public int PendingCount => queue.Count;

        public override void Post(SendOrPostCallback d, object? state)
        {
            ArgumentNullException.ThrowIfNull(d);
            queue.Enqueue((d, state));
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            ArgumentNullException.ThrowIfNull(d);
            d(state);
        }

        public override SynchronizationContext CreateCopy() => this;

        public void FlushAll()
        {
            while (queue.TryDequeue(out var item))
            {
                item.Callback(item.State);
            }
        }
    }

    internal sealed class WinFormsSafeTestAssemblyRunner : XunitTestAssemblyRunner
    {
        private SynchronizationContext? previousSyncContext;
        private int setupThreadId = -1;
        private bool installedSyncContext;
        private bool cleanedSetupThread;

        public WinFormsSafeTestAssemblyRunner(
            ITestAssembly testAssembly,
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink diagnosticMessageSink,
            IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions)
            : base(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions)
        {
        }

        internal void InvokeSetupSyncContextForTest(int maxParallelThreads)
            => SetupSyncContext(maxParallelThreads);

        internal Task InvokeAfterTestAssemblyStartingForTestAsync()
            => AfterTestAssemblyStartingAsync();

        internal Task<RunSummary> InvokeRunTestCollectionsForTestAsync(
            IMessageBus messageBus,
            CancellationTokenSource cancellationTokenSource)
            => RunTestCollectionsAsync(messageBus, cancellationTokenSource);

        internal Task InvokeBeforeTestAssemblyFinishedForTestAsync()
            => BeforeTestAssemblyFinishedAsync();

        protected override void SetupSyncContext(int maxParallelThreads)
        {
            previousSyncContext = SynchronizationContext.Current;
            setupThreadId = Environment.CurrentManagedThreadId;
            cleanedSetupThread = false;
            base.SetupSyncContext(maxParallelThreads);
            var current = SynchronizationContext.Current;
            if (current is not AutoInstallDisablingSyncContext)
            {
                // 即使 current == null（如 maxParallelThreads <= 0），也安装包装上下文以保护全部 async 延续
                SynchronizationContext.SetSynchronizationContext(
                    new AutoInstallDisablingSyncContext(current is WindowsFormsSynchronizationContext ? null : current));
                installedSyncContext = true;
            }
        }

        protected override Task BeforeTestAssemblyFinishedAsync()
        {
            // 必须保持非 async：若标记为 async，AsyncMethodBuilderCore.Start 会在同步返回时回滚 SynchronizationContext.Current。
            // xUnit 2.5.3 基类会无条件把入口线程 T0 的 originalSyncContext 写回当前线程：
            // 因此调用基类前先捕获本线程的 preBaseCtx 与归属判定，返回后若在 T0 则按净化后的 previousSyncContext 恢复，
            // 若在跨线程工作线程 T1 则强制撤销基类写入的 T0 上下文并恢复为净化后的 preBaseCtx，防止 T0 自定义上下文泄漏到 T1。
            SynchronizationContext? preBaseCtx = SynchronizationContext.Current;
            bool onSetupThread = Environment.CurrentManagedThreadId == setupThreadId;
            Task baseTask;
            try
            {
                baseTask = base.BeforeTestAssemblyFinishedAsync();
            }
            catch
            {
                RestoreAfterBaseAssemblyFinished(onSetupThread, preBaseCtx);
                throw;
            }

            if (baseTask.IsCompleted)
            {
                RestoreAfterBaseAssemblyFinished(onSetupThread, preBaseCtx);
                return baseTask;
            }

            return baseTask.ContinueWith(
                completed =>
                {
                    bool contOnSetupThread = Environment.CurrentManagedThreadId == setupThreadId;
                    RestoreAfterBaseAssemblyFinished(contOnSetupThread, contOnSetupThread ? preBaseCtx : null);
                    completed.GetAwaiter().GetResult();
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public override void Dispose()
        {
            try
            {
                base.Dispose();
            }
            finally
            {
                RestoreAssemblySyncContextIfInstalled();
            }
        }

        private void RestoreAfterBaseAssemblyFinished(bool onSetupThread, SynchronizationContext? preBaseCtx)
        {
            if (!installedSyncContext)
                return;

            if (onSetupThread)
            {
                if (cleanedSetupThread)
                    return;
                cleanedSetupThread = true;
                SynchronizationContext? sanitizedPrev = previousSyncContext is WindowsFormsSynchronizationContext
                    ? null
                    : previousSyncContext;
                SynchronizationContext.SetSynchronizationContext(sanitizedPrev);
            }
            else
            {
                // 非入口线程：强制撤销基类写入的 T0 originalSyncContext，还原为净化后的本线程原上下文
                SynchronizationContext? sanitizedThreadCtx = preBaseCtx is AutoInstallDisablingSyncContext or WindowsFormsSynchronizationContext
                    ? null
                    : preBaseCtx;
                SynchronizationContext.SetSynchronizationContext(sanitizedThreadCtx);
            }
        }

        private void RestoreAssemblySyncContextIfInstalled()
        {
            if (!installedSyncContext)
                return;

            bool onSetupThread = Environment.CurrentManagedThreadId == setupThreadId;
            if (onSetupThread)
            {
                if (cleanedSetupThread)
                    return;
                cleanedSetupThread = true;
                if (SynchronizationContext.Current is AutoInstallDisablingSyncContext or WindowsFormsSynchronizationContext)
                {
                    SynchronizationContext.SetSynchronizationContext(
                        previousSyncContext is WindowsFormsSynchronizationContext ? null : previousSyncContext);
                }
            }
            else if (SynchronizationContext.Current is AutoInstallDisablingSyncContext or WindowsFormsSynchronizationContext)
            {
                // 并行运行器跨线程 Dispose 时，绝不把入口线程 T0 的 previousSyncContext 回写到工作线程 T1，仅清理残留上下文
                SynchronizationContext.SetSynchronizationContext(null);
            }
        }

        protected override Task<RunSummary> RunTestCollectionAsync(
            IMessageBus messageBus,
            ITestCollection testCollection,
            IEnumerable<IXunitTestCase> testCases,
            CancellationTokenSource cancellationTokenSource)
            => new WinFormsSafeTestCollectionRunner(
                testCollection,
                testCases,
                DiagnosticMessageSink,
                messageBus,
                TestCaseOrderer,
                new ExceptionAggregator(Aggregator),
                cancellationTokenSource).RunAsync();
    }

    internal sealed class WinFormsSafeTestCollectionRunner : XunitTestCollectionRunner
    {
        public WinFormsSafeTestCollectionRunner(
            ITestCollection testCollection,
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink diagnosticMessageSink,
            IMessageBus messageBus,
            ITestCaseOrderer testCaseOrderer,
            ExceptionAggregator aggregator,
            CancellationTokenSource cancellationTokenSource)
            : base(testCollection, testCases, diagnosticMessageSink, messageBus, testCaseOrderer, aggregator, cancellationTokenSource)
        {
        }

        protected override Task<RunSummary> RunTestClassAsync(
            ITestClass testClass,
            IReflectionTypeInfo @class,
            IEnumerable<IXunitTestCase> testCases)
            => new WinFormsSafeTestClassRunner(
                testClass,
                @class,
                testCases,
                DiagnosticMessageSink,
                MessageBus,
                TestCaseOrderer,
                new ExceptionAggregator(Aggregator),
                CancellationTokenSource,
                CollectionFixtureMappings).RunAsync();
    }

    internal sealed class WinFormsSafeTestClassRunner : XunitTestClassRunner
    {
        public WinFormsSafeTestClassRunner(
            ITestClass testClass,
            IReflectionTypeInfo @class,
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink diagnosticMessageSink,
            IMessageBus messageBus,
            ITestCaseOrderer testCaseOrderer,
            ExceptionAggregator aggregator,
            CancellationTokenSource cancellationTokenSource,
            IDictionary<Type, object> collectionFixtureMappings)
            : base(testClass, @class, testCases, diagnosticMessageSink, messageBus, testCaseOrderer, aggregator, cancellationTokenSource, collectionFixtureMappings)
        {
        }

        protected override Task<RunSummary> RunTestMethodAsync(
            ITestMethod testMethod,
            IReflectionMethodInfo method,
            IEnumerable<IXunitTestCase> testCases,
            object[] constructorArguments)
            => new WinFormsSafeTestMethodRunner(
                testMethod,
                Class,
                method,
                testCases,
                DiagnosticMessageSink,
                MessageBus,
                new ExceptionAggregator(Aggregator),
                CancellationTokenSource,
                constructorArguments).RunAsync();
    }

    internal sealed class WinFormsSafeTestMethodRunner : XunitTestMethodRunner
    {
        public WinFormsSafeTestMethodRunner(
            ITestMethod testMethod,
            IReflectionTypeInfo @class,
            IReflectionMethodInfo method,
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink diagnosticMessageSink,
            IMessageBus messageBus,
            ExceptionAggregator aggregator,
            CancellationTokenSource cancellationTokenSource,
            object[] constructorArguments)
            : base(testMethod, @class, method, testCases, diagnosticMessageSink, messageBus, aggregator, cancellationTokenSource, constructorArguments)
        {
        }

        // 刻意保持非 async：仅包裹同步启动调用，确保进入线程在返回 pending Task 前立即恢复
        // [ThreadStatic] AutoInstall 与原同步上下文，避免非并行模式下切线程导致进入线程永久泄漏 AutoInstall == false；
        // 所有 async 延续由捕获到的 AutoInstallDisablingSyncContext 逐回调隔离。
        protected override Task<RunSummary> RunTestCaseAsync(IXunitTestCase testCase)
        {
            WinFormsSafeTestFramework.MarkRunnerActive();
            SynchronizationContext? prevCtx = SynchronizationContext.Current;
            bool installedSyncContext = prevCtx is not AutoInstallDisablingSyncContext;
            using (WinFormsAutoInstallScope.Enter())
            {
                if (installedSyncContext)
                {
                    SynchronizationContext.SetSynchronizationContext(
                        new AutoInstallDisablingSyncContext(prevCtx is WindowsFormsSynchronizationContext ? null : prevCtx));
                }

                try
                {
                    return base.RunTestCaseAsync(testCase);
                }
                finally
                {
                    if (installedSyncContext)
                    {
                        SynchronizationContext.SetSynchronizationContext(
                            prevCtx is WindowsFormsSynchronizationContext ? null : prevCtx);
                    }
                }
            }
        }
    }
}
