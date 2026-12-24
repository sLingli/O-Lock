using System;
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

        private ScopeBox? activeScope;

        public override void Before(MethodInfo methodUnderTest)
        {
            Interlocked.Exchange(ref activeScope, new ScopeBox(WinFormsAutoInstallScope.Enter()));
        }

        public override void After(MethodInfo methodUnderTest)
        {
            var box = Interlocked.Exchange(ref activeScope, null);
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

        public override SynchronizationContext CreateCopy()
            => new AutoInstallDisablingSyncContext(inner?.CreateCopy());

        private void ExecuteWithAutoInstallDisabled(SendOrPostCallback d, object? state)
        {
            var prevCtx = SynchronizationContext.Current;
            bool prevAutoInstall = WindowsFormsSynchronizationContext.AutoInstall;
            SynchronizationContext.SetSynchronizationContext(this);
            WindowsFormsSynchronizationContext.AutoInstall = false;
            try
            {
                d(state);
            }
            finally
            {
                WindowsFormsSynchronizationContext.AutoInstall = prevAutoInstall;
                SynchronizationContext.SetSynchronizationContext(
                    prevCtx is WindowsFormsSynchronizationContext ? null : prevCtx);
            }
        }
    }

    internal sealed class WinFormsSafeTestAssemblyRunner : XunitTestAssemblyRunner
    {
        public WinFormsSafeTestAssemblyRunner(
            ITestAssembly testAssembly,
            IEnumerable<IXunitTestCase> testCases,
            IMessageSink diagnosticMessageSink,
            IMessageSink executionMessageSink,
            ITestFrameworkExecutionOptions executionOptions)
            : base(testAssembly, testCases, diagnosticMessageSink, executionMessageSink, executionOptions)
        {
        }

        protected override void SetupSyncContext(int maxParallelThreads)
        {
            base.SetupSyncContext(maxParallelThreads);
            var current = SynchronizationContext.Current;
            if (current != null && current is not AutoInstallDisablingSyncContext)
                SynchronizationContext.SetSynchronizationContext(new AutoInstallDisablingSyncContext(current));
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

        protected override async Task<RunSummary> RunTestCaseAsync(IXunitTestCase testCase)
        {
            WinFormsSafeTestFramework.MarkRunnerActive();
            var scope = WinFormsAutoInstallScope.Enter();
            SynchronizationContext? prevCtx = SynchronizationContext.Current;
            bool installedSyncContext = prevCtx is not AutoInstallDisablingSyncContext;
            if (installedSyncContext)
            {
                SynchronizationContext.SetSynchronizationContext(
                    new AutoInstallDisablingSyncContext(prevCtx is WindowsFormsSynchronizationContext ? null : prevCtx));
            }

            try
            {
                return await base.RunTestCaseAsync(testCase);
            }
            finally
            {
                if (installedSyncContext)
                {
                    SynchronizationContext.SetSynchronizationContext(
                        prevCtx is WindowsFormsSynchronizationContext ? null : prevCtx);
                }
                scope.Dispose();
            }
        }
    }
}
