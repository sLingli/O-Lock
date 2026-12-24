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
                Assert.NotNull(createdTip);
                Assert.Equal(0, createdTip!.DisposeCount);

                // 直接调用 Dispose()（跳过 FormClosed）也必须清空 activeForm 并释放 ToolTip
                first.Dispose();
                Assert.Null(SettingsForm.ActiveFormForTest);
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

                form.Close();
                Assert.True(form.IsDisposed);
                Assert.Null(SettingsForm.ActiveFormForTest);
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
        public void ShowSettingsWindow_WhenToolTipFactoryThrows_DisposesFormAndClearsActiveForm()
        {
            var prevConfig = Program.config;
            SilentTestForm? createdForm = null;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                SettingsForm.settingsFormFactory = _ =>
                {
                    createdForm = new SilentTestForm();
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
            FailingOnLateControlAddForm? createdForm = null;
            TrackingToolTip? createdTip = null;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                SettingsForm.settingsFormFactory = _ =>
                {
                    // 在 ToolTip 创建并绑定 txtAllowed 之后、Disposed 事件挂载之前抛错
                    createdForm = new FailingOnLateControlAddForm(failOnAddIndex: 14);
                    return createdForm;
                };
                SettingsForm.toolTipFactory = () =>
                {
                    createdTip = new TrackingToolTip();
                    return createdTip;
                };

                Assert.Throws<InvalidOperationException>(() =>
                    SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0));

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
            FailingShowForm? createdForm = null;
            TrackingToolTip? createdTip = null;
            try
            {
                SettingsForm.ResetSettingsFormStateForTest();
                Program.config = AppConfig.CreateDefault();
                SettingsForm.settingsFormFactory = _ =>
                {
                    createdForm = new FailingShowForm(throwOnDispose: false);
                    return createdForm;
                };
                SettingsForm.toolTipFactory = () =>
                {
                    createdTip = new TrackingToolTip();
                    return createdTip;
                };

                Assert.Throws<InvalidOperationException>(() =>
                    SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0));

                Assert.NotNull(createdForm);
                Assert.True(createdForm!.IsDisposed);
                Assert.NotNull(createdTip);
                Assert.Equal(1, createdTip!.DisposeCount);
                Assert.Null(SettingsForm.ActiveFormForTest);

                // 二次验证：即使 Show 抛错后的兜底 form.Dispose() 也抛错，activeForm 与 ToolTip 仍被彻底清理
                FailingShowForm? doubleFailForm = null;
                TrackingToolTip? secondTip = null;
                try
                {
                    SettingsForm.settingsFormFactory = _ =>
                    {
                        doubleFailForm = new FailingShowForm(throwOnDispose: true);
                        return doubleFailForm;
                    };
                    SettingsForm.toolTipFactory = () =>
                    {
                        secondTip = new TrackingToolTip();
                        return secondTip;
                    };

                    Assert.Throws<InvalidOperationException>(() =>
                        SettingsForm.ShowSettingsWindowCore(activateOnShow: false, showInTaskbar: false, opacity: 0));

                    Assert.NotNull(doubleFailForm);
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

        private class SilentTestForm : Form
        {
            protected override bool ShowWithoutActivation => true;
        }

        private sealed class FailingOnLateControlAddForm : SilentTestForm
        {
            private readonly int failOnAddIndex;

            public FailingOnLateControlAddForm(int failOnAddIndex)
            {
                this.failOnAddIndex = failOnAddIndex;
            }

            protected override ControlCollection CreateControlsInstance()
                => new ThrowingControlCollection(this, failOnAddIndex);

            private sealed class ThrowingControlCollection : ControlCollection
            {
                private readonly int failOnAddIndex;
                private int addCalls;

                public ThrowingControlCollection(Form owner, int failOnAddIndex)
                    : base(owner)
                {
                    this.failOnAddIndex = failOnAddIndex;
                }

                public override void Add(Control? value)
                {
                    addCalls++;
                    if (addCalls == failOnAddIndex)
                    {
                        value?.Dispose();
                        throw new InvalidOperationException($"simulated control add failure at #{addCalls}");
                    }
                    base.Add(value);
                }
            }
        }

        private sealed class FailingShowForm : SilentTestForm
        {
            private readonly bool throwOnDispose;
            private bool disposeFailedOnce;

            public FailingShowForm(bool throwOnDispose)
            {
                this.throwOnDispose = throwOnDispose;
            }

            protected override void SetVisibleCore(bool value)
            {
                if (value)
                    throw new InvalidOperationException("simulated form show failure");
                base.SetVisibleCore(value);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && throwOnDispose && !disposeFailedOnce)
                {
                    disposeFailedOnce = true;
                    throw new InvalidOperationException("simulated secondary dispose failure");
                }
                base.Dispose(disposing);
            }
        }
    }
}
