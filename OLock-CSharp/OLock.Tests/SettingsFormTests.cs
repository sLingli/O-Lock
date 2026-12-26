using System;
using System.Windows.Forms;
using OLock;

namespace OLock.Tests
{
    // 内置设置窗口的单实例复用、Disposed 生命周期清理与构造到 Show 异常安全测试
    [Collection("GlobalState")]
    [DisableWinFormsAutoInstall]
    public class SettingsFormTests
    {
        [Fact]
        public void ShowSettingsWindow_EnforcesSingleInstanceAndRestoresMinimizedWindow()
        {
            var prevConfig = Program.config;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();

                Form first = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Same(first, SettingsForm.ActiveFormForTest);
                Assert.True(first.IsHandleCreated);

                // 最小化后二次打开必须复用原实例并恢复正常态，不重复创建窗口
                first.WindowState = FormWindowState.Minimized;
                Form second = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Same(first, second);
                Assert.Equal(FormWindowState.Normal, first.WindowState);

                first.Close();
                Assert.True(first.IsDisposed);
                Assert.Null(SettingsForm.ActiveFormForTest);
            }
            finally
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = prevConfig;
            }
        }

        [Fact]
        public void ShowSettingsWindow_DirectDisposeWithoutClose_ClearsActiveFormAndDisposesToolTip()
        {
            var prevConfig = Program.config;
            TrackingToolTip? createdTip = null;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                SettingsForm.toolTipFactory = () =>
                {
                    createdTip = new TrackingToolTip();
                    return createdTip;
                };

                Form first = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Same(first, SettingsForm.ActiveFormForTest);
                Assert.True(SettingsForm.HasDisposeFinallyForTest(first));
                Assert.NotNull(createdTip);
                Assert.Equal(0, createdTip!.DisposeCount);

                // 直接调用 Dispose()（跳过 FormClosed）也必须清空 activeForm、释放 ToolTip 并置空回调引用
                first.Dispose();
                Assert.Null(SettingsForm.ActiveFormForTest);
                Assert.False(SettingsForm.HasDisposeFinallyForTest(first));
                Assert.Equal(1, createdTip.DisposeCount);

                // 重复调用 Dispose() 幂等安全
                first.Dispose();
                Assert.Equal(1, createdTip.DisposeCount);

                // 单实例槽位已释放，再次打开应创建新实例
                using Form reopened = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.NotSame(first, reopened);
                Assert.Same(reopened, SettingsForm.ActiveFormForTest);
            }
            finally
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = prevConfig;
            }
        }

        [Fact]
        public void ShowSettingsWindow_Close_ClearsActiveFormAndDisposesToolTipOnce()
        {
            var prevConfig = Program.config;
            TrackingToolTip? createdTip = null;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                SettingsForm.toolTipFactory = () =>
                {
                    createdTip = new TrackingToolTip();
                    return createdTip;
                };

                Form form = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Same(form, SettingsForm.ActiveFormForTest);
                Assert.True(SettingsForm.HasDisposeFinallyForTest(form));

                form.Close();
                Assert.True(form.IsDisposed);
                Assert.Null(SettingsForm.ActiveFormForTest);
                Assert.False(SettingsForm.HasDisposeFinallyForTest(form));
                Assert.NotNull(createdTip);
                Assert.Equal(1, createdTip!.DisposeCount);
            }
            finally
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = prevConfig;
            }
        }

        [Fact]
        public void ShowSettingsWindow_RealSettingsDialogForm_WhenChildDisposeThrows_AttachDisposeFinallyCleansOwnershipAndNullsCallback()
        {
            var prevConfig = Program.config;
            TrackingToolTip? createdTip = null;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                SettingsForm.toolTipFactory = () =>
                {
                    createdTip = new TrackingToolTip();
                    return createdTip;
                };

                // 使用默认真实 SettingsDialogForm（不替换 settingsFormFactory），确保 AttachDisposeFinally 真实执行
                Form form = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Same(form, SettingsForm.ActiveFormForTest);
                Assert.True(SettingsForm.HasDisposeFinallyForTest(form));
                Assert.NotNull(createdTip);

                bool disposedEventFired = false;
                form.Disposed += (_, _) => disposedEventFired = true;
                var throwingChild = new ThrowingOnDisposeControl(form);
                form.Controls.Add(throwingChild);

                // 子控件 Dispose 抛错会中断 base.Dispose(true)，跳过 Disposed 事件；
                // 必须由 SettingsDialogForm.Dispose 的 finally 兜底清理 activeForm、ToolTip 并释放回调引用，
                // 且 disposeEntered 护栏必须同时阻断重入 Dispose() 与重复 Dispose()（子控件只被尝试释放一次）
                Assert.Throws<InvalidOperationException>(() => form.Dispose());
                Assert.False(disposedEventFired);
                Assert.True(throwingChild.AttemptedReentrantDispose);
                Assert.Equal(1, throwingChild.DisposeAttempts);
                Assert.False(form.IsHandleCreated);
                Assert.Null(SettingsForm.ActiveFormForTest);
                Assert.Equal(1, createdTip!.DisposeCount);
                Assert.False(SettingsForm.HasDisposeFinallyForTest(form));

                // disposeEntered 护栏保证重复 Dispose 安全幂等、不再调用已失败子控件也不重复释放 ToolTip
                Assert.Null(Record.Exception(() => form.Dispose()));
                Assert.Equal(1, throwingChild.DisposeAttempts);
                Assert.Equal(1, createdTip.DisposeCount);

                // 恢复后可正常重开新的设置窗口
                using Form reopened = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.NotSame(form, reopened);
                Assert.Same(reopened, SettingsForm.ActiveFormForTest);
            }
            finally
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = prevConfig;
            }
        }

        [Fact]
        public void ShowSettingsWindow_WhenToolTipFactoryThrows_DisposesFormAndClearsActiveForm()
        {
            var prevConfig = Program.config;
            Form? createdForm = null;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                var defaultFactory = SettingsForm.settingsFormFactory;
                SettingsForm.settingsFormFactory = activate =>
                {
                    createdForm = defaultFactory(activate);
                    return createdForm;
                };
                SettingsForm.toolTipFactory = () => throw new InvalidOperationException("simulated tooltip failure");

                Assert.Throws<InvalidOperationException>(() =>
                    SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0));

                Assert.NotNull(createdForm);
                Assert.True(createdForm!.IsDisposed);
                Assert.Null(SettingsForm.ActiveFormForTest);

                // 异常回滚干净后，恢复默认工厂可正常打开设置窗口
                SettingsForm.ResetSettingsFormStateForTest();
                using Form recovered = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Same(recovered, SettingsForm.ActiveFormForTest);
            }
            finally
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = prevConfig;
            }
        }

        [Fact]
        public void ShowSettingsWindow_WhenMidConstructionThrowsAfterToolTipCreated_DisposesFormAndToolTipAndClearsActiveForm()
        {
            var prevConfig = Program.config;
            Form? createdForm = null;
            TrackingToolTip? createdTip = null;
            bool toolTipCreated = false;
            bool threwAfterToolTip = false;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                var defaultFactory = SettingsForm.settingsFormFactory;
                SettingsForm.settingsFormFactory = activate =>
                {
                    // 在真实 SettingsDialogForm 上按显式 toolTipCreated 标记在 ToolTip 创建后的首次控件添加时抛错，不依赖硬编码控件索引
                    Form realDialog = defaultFactory(activate);
                    createdForm = realDialog;
                    realDialog.ControlAdded += (_, _) =>
                    {
                        if (toolTipCreated && !threwAfterToolTip)
                        {
                            threwAfterToolTip = true;
                            throw new InvalidOperationException("simulated control add failure after ToolTip creation");
                        }
                    };
                    return realDialog;
                };
                SettingsForm.toolTipFactory = () =>
                {
                    createdTip = new TrackingToolTip();
                    toolTipCreated = true;
                    return createdTip;
                };

                Assert.Throws<InvalidOperationException>(() =>
                    SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0));

                Assert.True(toolTipCreated);
                Assert.True(threwAfterToolTip);
                Assert.NotNull(createdForm);
                Assert.True(createdForm!.IsDisposed);
                Assert.NotNull(createdTip);
                Assert.Equal(1, createdTip!.DisposeCount);
                Assert.Null(SettingsForm.ActiveFormForTest);
            }
            finally
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = prevConfig;
            }
        }

        [Fact]
        public void ShowSettingsWindow_WhenShowThrows_ClearsActiveFormAndDisposesFormAndToolTip()
        {
            var prevConfig = Program.config;
            Form? createdForm = null;
            TrackingToolTip? createdTip = null;
            bool attachedBeforeShow = false;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                // 保持默认 settingsFormFactory 不变（真实 SettingsDialogForm），仅注入 showFormAction 模拟 Show 失败
                SettingsForm.showFormAction = form =>
                {
                    createdForm = form;
                    attachedBeforeShow = SettingsForm.HasDisposeFinallyForTest(form);
                    throw new InvalidOperationException("simulated form show failure");
                };
                SettingsForm.toolTipFactory = () =>
                {
                    createdTip = new TrackingToolTip();
                    return createdTip;
                };

                Assert.Throws<InvalidOperationException>(() =>
                    SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0));

                Assert.True(attachedBeforeShow);
                Assert.NotNull(createdForm);
                Assert.True(createdForm!.IsDisposed);
                Assert.False(SettingsForm.HasDisposeFinallyForTest(createdForm));
                Assert.NotNull(createdTip);
                Assert.Equal(1, createdTip!.DisposeCount);
                Assert.Null(SettingsForm.ActiveFormForTest);

                // 二次验证：使用真实 SettingsDialogForm，即使 Show 抛错且兜底 Dispose 期间子控件也抛错（跳过 Disposed 事件），
                // AttachDisposeFinally 仍彻底清理 activeForm、释放 ToolTip 并置空回调引用
                Form? doubleFailForm = null;
                TrackingToolTip? secondTip = null;
                bool doubleFailAttachedBeforeShow = false;
                bool doubleFailDisposedEventFired = false;
                try
                {
                    SettingsForm.showFormAction = form =>
                    {
                        doubleFailForm = form;
                        doubleFailAttachedBeforeShow = SettingsForm.HasDisposeFinallyForTest(form);
                        form.Disposed += (_, _) => doubleFailDisposedEventFired = true;
                        form.Controls.Add(new ThrowingOnDisposeControl());
                        throw new InvalidOperationException("simulated form show failure with failing child dispose");
                    };
                    SettingsForm.toolTipFactory = () =>
                    {
                        secondTip = new TrackingToolTip();
                        return secondTip;
                    };

                    Assert.Throws<InvalidOperationException>(() =>
                        SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0));

                    Assert.True(doubleFailAttachedBeforeShow);
                    Assert.False(doubleFailDisposedEventFired);
                    Assert.NotNull(doubleFailForm);
                    Assert.False(SettingsForm.HasDisposeFinallyForTest(doubleFailForm));
                    Assert.NotNull(secondTip);
                    Assert.Equal(1, secondTip!.DisposeCount);
                    Assert.Null(SettingsForm.ActiveFormForTest);
                }
                finally
                {
                    doubleFailForm?.Dispose();
                }

                // 恢复后可正常打开窗口
                SettingsForm.ResetSettingsFormStateForTest();
                using Form recovered = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Same(recovered, SettingsForm.ActiveFormForTest);
            }
            finally
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = prevConfig;
            }
        }

        [Fact]
        public void ShowSettingsWindow_WhenDisposedDuringShutdownAndChildThrows_SuppressesRethrowAndCleansUp()
        {
            var prevConfig = Program.config;
            TrackingToolTip? createdTip = null;
            try
            {
                Program.ResetLifecycleStateForTest();
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                SettingsForm.toolTipFactory = () =>
                {
                    createdTip = new TrackingToolTip();
                    return createdTip;
                };

                Form form = SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                var throwingChild = new ThrowingOnDisposeControl(form);
                form.Controls.Add(throwingChild);

                Program.ShutdownForExit();
                Assert.True(Program.IsShuttingDown);

                // M2: 退出期间 SettingsDialogForm.Dispose 抑制子控件异常重抛，不打断 Application.Exit()，仍完整清理 ToolTip 与句柄
                Assert.Null(Record.Exception(() => form.Dispose()));
                Assert.True(throwingChild.AttemptedReentrantDispose);
                Assert.Equal(1, throwingChild.DisposeAttempts);
                Assert.False(form.IsHandleCreated);
                Assert.Null(SettingsForm.ActiveFormForTest);
                Assert.Equal(1, createdTip!.DisposeCount);
                Assert.False(SettingsForm.HasDisposeFinallyForTest(form));
            }
            finally
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.ResetLifecycleStateForTest();
                Program.config = prevConfig;
            }
        }

        private sealed class TrackingToolTip : ToolTip
        {
            public int DisposeCount { get; private set; }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    DisposeCount++;
                base.Dispose(disposing);
            }
        }

        private sealed class ThrowingOnDisposeControl : Control
        {
            private readonly Form? reenterTarget;

            public ThrowingOnDisposeControl(Form? reenterTarget = null)
            {
                this.reenterTarget = reenterTarget;
            }

            public int DisposeAttempts { get; private set; }
            public bool AttemptedReentrantDispose { get; private set; }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing)
                {
                    DisposeAttempts++;
                    if (reenterTarget != null && !AttemptedReentrantDispose)
                    {
                        AttemptedReentrantDispose = true;
                        reenterTarget.Dispose();
                    }
                    throw new InvalidOperationException("simulated child control dispose failure");
                }
            }
        }
    }
}
