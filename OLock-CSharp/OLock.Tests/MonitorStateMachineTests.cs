using OLock;

namespace OLock.Tests
{
    // 监控状态机行为测试：覆盖解锁重置、缓冲期倒计时、离线累计、进程退出、锁屏暂停等路径
    public class MonitorStateMachineTests
    {
        private readonly List<string> _logs = new();
        private readonly List<string> _errors = new();

        private MonitorStateMachine Create(int offlineSeconds = 9, int warmupSeconds = 60, Func<long>? clockMs = null)
        {
            var config = AppConfig.CreateDefault();
            config.OfflineSeconds = offlineSeconds;
            config.WarmupSeconds = warmupSeconds;
            return new MonitorStateMachine(config, _logs.Add, _errors.Add, clockMs);
        }

        private static void ConfirmOnlineFromWarmup(MonitorStateMachine m)
        {
            m.Tick(false, appRunning: true, null); // 进入缓冲期
            for (int i = 0; i < MonitorStateMachine.RequiredConfirmTicks; i++)
                m.Tick(false, true, phoneConnected: true);
        }

        [Fact]
        public void Initial_State_IsWaitingForApp()
        {
            var m = Create();
            Assert.True(m.IsWaitingForApp);
            Assert.False(m.IsWarmup);
            Assert.False(m.IsOnline);
        }

        [Fact]
        public void Waiting_AppStarted_EntersWarmup()
        {
            var m = Create();
            m.Tick(screenLocked: false, appRunning: true, phoneConnected: null);
            Assert.True(m.IsWarmup);
            Assert.False(m.IsWaitingForApp);
            Assert.Equal(60, m.WarmupRemaining);
        }

        [Fact]
        public void Waiting_AppNotStarted_StaysWaiting()
        {
            var m = Create();
            m.Tick(screenLocked: false, appRunning: false, phoneConnected: null);
            Assert.True(m.IsWaitingForApp);
        }

        [Fact]
        public void Warmup_NullCheckResult_DoesNotCountDown()
        {
            var m = Create();
            m.Tick(false, appRunning: true, null);           // 进入缓冲期
            m.Tick(false, true, phoneConnected: null);       // 检查在途，本秒跳过
            Assert.Equal(60, m.WarmupRemaining);
        }

        [Fact]
        public void Warmup_CountsDownOnePerSecond()
        {
            var m = Create();
            m.Tick(false, true, null);
            m.Tick(false, true, phoneConnected: false);
            m.Tick(false, true, phoneConnected: false);
            Assert.Equal(58, m.WarmupRemaining);
        }

        [Fact]
        public void Warmup_PhoneConnected_RequiresConsecutiveConfirmTicksBeforeGoingOnline()
        {
            var m = Create(warmupSeconds: 60);
            m.Tick(false, true, null);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.True(m.IsWarmup);
                Assert.False(m.IsOnline);
                Assert.Equal(i, m.ConnectConfirmCount);
                Assert.Equal(60, m.WarmupRemaining); // 确认期间不扣减缓冲期倒计时
            }

            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Equal(0, m.WarmupRemaining);
            Assert.Equal(0, m.OfflineSeconds);
        }

        [Fact]
        public void Warmup_TransientBursts_StayInWarmupAndDoNotFalseLock()
        {
            var m = Create(offlineSeconds: 9, warmupSeconds: 60);
            m.Tick(false, true, null);

            // 模拟唤醒瞬间 1~3 秒的短命 HTTP/mTLS 双连突刺后断连（2026-12-06 15:40:22 误睡眠场景）
            for (int i = 0; i < MonitorStateMachine.RequiredConfirmTicks - 1; i++)
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));

            Assert.True(m.IsWarmup);
            Assert.Equal(60, m.WarmupRemaining);

            // 突刺结束并连续 10 秒未建立持久连接：必须留在缓冲期扣减剩余时间，绝不能按 OfflineSeconds(9s) 提前误睡眠
            for (int i = 1; i <= 10; i++)
            {
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: false));
                Assert.True(m.IsWarmup);
                Assert.False(m.IsOnline);
                Assert.Equal(0, m.ConnectConfirmCount);
                Assert.Equal(0, m.OfflineSeconds);
                Assert.Equal(60 - i, m.WarmupRemaining);
            }

            // 模拟再次短命突刺 1 秒后断开 1 秒，再建立真正持久连接（2026-12-06 15:41:16 变红闪烁场景）：全程保持黄色不闪红
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.True(m.IsWarmup);
            Assert.Equal(1, m.ConnectConfirmCount);

            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: false));
            Assert.True(m.IsWarmup);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Equal(0, m.OfflineSeconds);
            Assert.Equal(49, m.WarmupRemaining);

            for (int i = 0; i < MonitorStateMachine.RequiredConfirmTicks; i++)
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));

            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
        }

        [Fact]
        public void Warmup_NullDuringConfirmation_PreservesConfirmProgressAndBudget()
        {
            var m = Create(warmupSeconds: 60);
            m.Tick(false, true, null);

            m.Tick(false, true, phoneConnected: true);
            Assert.Equal(1, m.ConnectConfirmCount);

            // null（扫描在途）既不累加也不清零确认计数，也不扣减缓冲期
            m.Tick(false, true, phoneConnected: null);
            Assert.True(m.IsWarmup);
            Assert.Equal(1, m.ConnectConfirmCount);
            Assert.Equal(60, m.WarmupRemaining);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
                m.Tick(false, true, phoneConnected: true);

            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
        }

        [Fact]
        public void Warmup_LastSecondConfirmation_DoesNotTimeoutWhileConfirming_ButTimesOutIfBurstDrops()
        {
            // 分支 A：缓冲期仅剩 1 秒时手机连上，确认期间不因倒计时归零误锁
            var mSuccess = Create(warmupSeconds: 30);
            mSuccess.Tick(false, true, null);
            for (int i = 0; i < 29; i++)
                Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: false));
            Assert.Equal(1, mSuccess.WarmupRemaining);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: true));
                Assert.True(mSuccess.IsWarmup);
                Assert.Equal(1, mSuccess.WarmupRemaining);
            }
            Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: true));
            Assert.True(mSuccess.IsOnline);
            Assert.False(mSuccess.IsWarmup);

            // 分支 B：缓冲期仅剩 1 秒时出现短命突刺随后断开，应归零确认计数并立即超时锁屏
            var mFail = Create(warmupSeconds: 30);
            mFail.Tick(false, true, null);
            for (int i = 0; i < 29; i++)
                Assert.Equal(MonitorAction.None, mFail.Tick(false, true, phoneConnected: false));

            Assert.Equal(MonitorAction.None, mFail.Tick(false, true, phoneConnected: true));
            Assert.Equal(1, mFail.ConnectConfirmCount);
            Assert.Equal(1, mFail.WarmupRemaining);

            Assert.Equal(MonitorAction.Lock, mFail.Tick(false, true, phoneConnected: false));
            Assert.True(mFail.IsWaitingForApp);
            Assert.Equal(0, mFail.ConnectConfirmCount);
        }

        [Fact]
        public void Warmup_Timeout_ReturnsLockAndResets()
        {
            var m = Create(warmupSeconds: 60);
            m.Tick(false, true, null);
            MonitorAction action = MonitorAction.None;
            for (int i = 0; i < 59; i++)
                action = m.Tick(false, true, phoneConnected: false);
            Assert.Equal(1, m.WarmupRemaining);
            Assert.Equal(MonitorAction.None, action);

            action = m.Tick(false, true, phoneConnected: false); // 第 60 秒
            Assert.Equal(MonitorAction.Lock, action);
            Assert.True(m.IsWaitingForApp);
            Assert.Contains(_logs, l => l.Contains("Warmup timed out"));
        }

        [Fact]
        public void Warmup_AppExited_GoesWaiting()
        {
            var m = Create();
            m.Tick(false, true, null);
            m.Tick(screenLocked: false, appRunning: false, null);
            Assert.True(m.IsWaitingForApp);
        }

        [Fact]
        public void Monitoring_OfflineAccumulates_LocksAtThreshold()
        {
            var m = Create(offlineSeconds: 9);
            ConfirmOnlineFromWarmup(m);
            MonitorAction action = MonitorAction.None;
            for (int i = 0; i < 8; i++)
                action = m.Tick(false, true, phoneConnected: false);
            Assert.Equal(8, m.OfflineSeconds);
            Assert.False(m.IsOnline);
            Assert.Equal(MonitorAction.None, action);

            action = m.Tick(false, true, phoneConnected: false); // 第 9 秒
            Assert.Equal(MonitorAction.Lock, action);
            Assert.Equal(0, m.OfflineSeconds);   // 计数清零
            Assert.False(m.IsWaitingForApp);     // 仍处于监控阶段，等待锁屏后的解锁事件
            Assert.False(m.IsWarmup);
            Assert.Contains(_logs, l => l.Contains("executing lock"));
        }

        [Fact]
        public void Monitoring_Reconnect_ResetsOfflineSeconds()
        {
            var m = Create(offlineSeconds: 9);
            ConfirmOnlineFromWarmup(m);
            for (int i = 0; i < 8; i++) m.Tick(false, true, phoneConnected: false);
            Assert.Equal(8, m.OfflineSeconds);
            // 正常监控阶段保持单拍即时恢复，无需等待连续确认拍，避免临界秒误锁
            m.Tick(false, true, phoneConnected: true);
            Assert.Equal(0, m.OfflineSeconds);
            Assert.True(m.IsOnline);
        }

        [Fact]
        public void Monitoring_AppExited_GoesWaiting()
        {
            var m = Create();
            ConfirmOnlineFromWarmup(m);
            m.Tick(screenLocked: false, appRunning: false, null);
            Assert.True(m.IsWaitingForApp);
            Assert.False(m.IsOnline);
        }

        [Fact]
        public void Monitoring_NullCheckResult_DoesNotCountOffline()
        {
            var m = Create();
            ConfirmOnlineFromWarmup(m);
            m.Tick(false, true, phoneConnected: null);
            Assert.Equal(0, m.OfflineSeconds);
            Assert.True(m.IsOnline);
        }

        [Fact]
        public void Locked_PausesMonitoring_UnlockResets()
        {
            var m = Create();
            ConfirmOnlineFromWarmup(m);
            Assert.True(m.IsOnline);

            m.Tick(screenLocked: true, appRunning: false, null);
            Assert.True(m.WasLocked);
            Assert.True(m.IsOnline); // 锁屏期间状态冻结

            m.Tick(screenLocked: false, appRunning: false, null); // 解锁
            Assert.False(m.WasLocked);
            Assert.True(m.IsWaitingForApp);
            Assert.False(m.IsOnline);
        }

        [Fact]
        public void Warmup_LockedThenUnlocked_Resets()
        {
            var m = Create();
            m.Tick(false, true, null);
            m.Tick(false, true, phoneConnected: true);
            Assert.Equal(1, m.ConnectConfirmCount);
            m.Tick(screenLocked: true, appRunning: false, null);
            m.Tick(screenLocked: false, appRunning: false, null);
            Assert.True(m.IsWaitingForApp);
            Assert.Equal(0, m.ConnectConfirmCount);
        }

        [Fact]
        public void StaleOnline_IsForcedOffline()
        {
            long nowMs = 10_000;
            var m = Create(offlineSeconds: 9, clockMs: () => nowMs);
            ConfirmOnlineFromWarmup(m);
            nowMs += 28_000; // 超过 9*3=27 秒无检查结果（单调时钟）
            m.Tick(false, true, phoneConnected: null);
            Assert.False(m.IsOnline);
            Assert.Contains(_errors, e => e.Contains("expired"));
        }

        [Fact]
        public void Locked_StaleCheck_DoesNotTriggerExpiredErrorOrMutateIsOnline()
        {
            long nowMs = 10_000;
            var m = Create(offlineSeconds: 9, clockMs: () => nowMs);
            ConfirmOnlineFromWarmup(m);
            Assert.True(m.IsOnline);

            // 锁屏后即使经过远超 OfflineSeconds*3 的时间，也不应误报过期或篡改 IsOnline
            m.Tick(screenLocked: true, appRunning: false, phoneConnected: null);
            nowMs += 120_000;
            m.Tick(screenLocked: true, appRunning: false, phoneConnected: null);

            Assert.True(m.IsOnline);
            Assert.Empty(_errors);

            // 解锁后正常复位回等待态
            m.Tick(screenLocked: false, appRunning: false, phoneConnected: null);
            Assert.True(m.IsWaitingForApp);
            Assert.False(m.IsOnline);
            Assert.Null(m.LastCheckSuccessTickMs);
            Assert.Equal(-1, m.GetSecondsSinceLastCheck());
        }

        [Fact]
        public void ResetToWaiting_ClearsState()
        {
            var m = Create();
            ConfirmOnlineFromWarmup(m);
            m.EnterPostDrillWaitReconnect();
            m.Tick(false, true, phoneConnected: true);
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.Equal(1, m.ConnectConfirmCount);

            m.ResetToWaiting();
            Assert.True(m.IsWaitingForApp);
            Assert.False(m.IsOnline);
            Assert.False(m.IsWarmup);
            Assert.False(m.WaitReconnectAfterDrill);
            Assert.Equal(0, m.OfflineSeconds);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Equal(DateTime.MinValue, m.LastCheckSuccessTime);
        }

        [Fact]
        public void EnterPostDrillWaitReconnect_ScreenUnlock_PreservesWaitReconnectStateAndClearsConfirmCount()
        {
            var m = Create();
            m.EnterPostDrillWaitReconnect();
            Assert.True(m.WaitReconnectAfterDrill);

            // 锁屏前已有部分确认进度
            m.Tick(screenLocked: false, appRunning: true, phoneConnected: true);
            m.Tick(screenLocked: false, appRunning: true, phoneConnected: true);
            Assert.Equal(2, m.ConnectConfirmCount);

            // 模拟锁屏中
            m.Tick(screenLocked: true, appRunning: true, phoneConnected: null);
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.True(m.WasLocked);

            // 模拟解锁瞬间 (WasLocked = true, screenLocked = false)
            var action = m.Tick(screenLocked: false, appRunning: true, phoneConnected: null);
            Assert.Equal(MonitorAction.None, action);
            Assert.False(m.WasLocked);
            // 演练后重连防护状态必须被完整保留，不能被误重置为 IsWaitingForApp，但确认进度必须清零
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.False(m.IsWaitingForApp);
            Assert.Equal(0, m.ConnectConfirmCount);
        }

        [Fact]
        public void ForceOnlineForDrill_FromWarmup_CountsOfflineImmediatelyWhenDisconnected()
        {
            var m = Create(offlineSeconds: 3, warmupSeconds: 60);
            m.Tick(false, appRunning: true, null); // 进入 60 秒缓冲期
            m.Tick(false, true, phoneConnected: true);
            Assert.True(m.IsWarmup);
            Assert.Equal(1, m.ConnectConfirmCount);

            m.ForceOnlineForDrill();
            Assert.False(m.IsWarmup);
            Assert.False(m.IsWaitingForApp);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);

            // 手机断开后应立即按 OfflineSeconds 累加，而不是扣减 WarmupRemaining
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: false));
            Assert.Equal(1, m.OfflineSeconds);
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: false));
            Assert.Equal(2, m.OfflineSeconds);
            Assert.Equal(MonitorAction.Lock, m.Tick(false, true, phoneConnected: false));
        }

        [Fact]
        public void EnterPostDrillWaitReconnect_StaysSafeWhileDisconnected_ResumesAfterConsecutiveConfirmTicks()
        {
            var m = Create(offlineSeconds: 3, warmupSeconds: 30);
            m.EnterPostDrillWaitReconnect();
            Assert.True(m.WaitReconnectAfterDrill);

            // 演练结束后若手机持续未重连，即使超过缓冲期/离线阈值也绝不触发锁屏
            for (int i = 0; i < 100; i++)
            {
                var action = m.Tick(screenLocked: false, appRunning: true, phoneConnected: false);
                Assert.Equal(MonitorAction.None, action);
                Assert.True(m.WaitReconnectAfterDrill);
            }

            // 短命突刺（不足 RequiredConfirmTicks 拍）随后断连，不得退出等待重连态
            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.True(m.WaitReconnectAfterDrill);
                Assert.False(m.IsOnline);
                Assert.Equal(i, m.ConnectConfirmCount);
            }
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: false));
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.Equal(0, m.ConnectConfirmCount);

            // null 保持确认进度不重置
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: null));
            Assert.Equal(1, m.ConnectConfirmCount);

            // 手机连续稳定重连后自动恢复正常在线监控
            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));

            Assert.False(m.WaitReconnectAfterDrill);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);

            // 此后再断开则正常走离线倒计时
            m.Tick(false, true, phoneConnected: false);
            Assert.Equal(1, m.OfflineSeconds);
        }

        [Fact]
        public void EnterPostDrillWaitReconnect_AppExited_ResetsToWaiting()
        {
            var m = Create();
            m.EnterPostDrillWaitReconnect();
            m.Tick(false, true, phoneConnected: true);
            m.Tick(screenLocked: false, appRunning: false, phoneConnected: null);
            Assert.False(m.WaitReconnectAfterDrill);
            Assert.True(m.IsWaitingForApp);
            Assert.Equal(0, m.ConnectConfirmCount);
        }
    }
}
