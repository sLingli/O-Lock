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

        private static void ConfirmOnlineFromWarmup(MonitorStateMachine m, Action? advanceTick = null)
        {
            advanceTick?.Invoke();
            m.Tick(false, appRunning: true, null); // 进入缓冲期
            for (int i = 0; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                advanceTick?.Invoke();
                m.Tick(false, true, phoneConnected: true);
            }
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
            long nowMs = 10_000;
            var m = Create(warmupSeconds: 60, clockMs: () => nowMs);
            m.Tick(false, true, null);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.True(m.IsWarmup);
                Assert.False(m.IsOnline);
                Assert.Equal(i, m.ConnectConfirmCount);
                Assert.Equal(60 - i, m.WarmupRemaining); // 确认期间仍扣减倒计时（下限 1s），防止短命突刺无限拉长缓冲期
            }

            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
            Assert.Equal(0, m.WarmupRemaining);
            Assert.Equal(0, m.OfflineSeconds);
        }

        [Fact]
        public void Warmup_TransientBursts_StayInWarmupAndDoNotFalseLock()
        {
            long nowMs = 10_000;
            var m = Create(offlineSeconds: 9, warmupSeconds: 60, clockMs: () => nowMs);
            m.Tick(false, true, null);

            // 模拟唤醒瞬间 1~3 秒的短命 HTTP/mTLS 双连突刺后断连（2026-12-06 15:40:22 误睡眠场景）
            int burstTicks = MonitorStateMachine.RequiredConfirmTicks - 1;
            for (int i = 0; i < burstTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            }

            Assert.True(m.IsWarmup);
            int remainingAfterBurst = 60 - burstTicks;
            Assert.Equal(remainingAfterBurst, m.WarmupRemaining);

            // 突刺结束并连续 10 秒未建立持久连接：必须留在缓冲期扣减剩余时间，绝不能按 OfflineSeconds(9s) 提前误睡眠
            for (int i = 1; i <= 10; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: false));
                Assert.True(m.IsWarmup);
                Assert.False(m.IsOnline);
                Assert.Equal(0, m.ConnectConfirmCount);
                Assert.Null(m.LastConfirmTickMs);
                Assert.Equal(0, m.OfflineSeconds);
                Assert.Equal(remainingAfterBurst - i, m.WarmupRemaining);
            }

            // 模拟再次短命突刺 1 秒后断开 1 秒，再建立真正持久连接（2026-12-06 15:41:16 变红闪烁场景）：全程保持黄色不闪红
            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.True(m.IsWarmup);
            Assert.Equal(1, m.ConnectConfirmCount);

            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: false));
            Assert.True(m.IsWarmup);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Equal(0, m.OfflineSeconds);
            Assert.Equal(remainingAfterBurst - 12, m.WarmupRemaining);

            for (int i = 0; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            }

            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
        }

        [Fact]
        public void Warmup_NullDuringConfirmation_PreservesConfirmProgressAndBudget()
        {
            long nowMs = 10_000;
            var m = Create(warmupSeconds: 60, clockMs: () => nowMs);
            m.Tick(false, true, null);

            nowMs += 1_000;
            m.Tick(false, true, phoneConnected: true);
            Assert.Equal(1, m.ConnectConfirmCount);
            Assert.Equal(59, m.WarmupRemaining);

            // null（扫描在途）既不累加也不清零确认计数，也不扣减缓冲期
            nowMs += 1_000;
            m.Tick(false, true, phoneConnected: null);
            Assert.True(m.IsWarmup);
            Assert.Equal(1, m.ConnectConfirmCount);
            Assert.Equal(59, m.WarmupRemaining);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                m.Tick(false, true, phoneConnected: true);
            }

            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
        }

        [Fact]
        public void Warmup_LastSecondConfirmation_DoesNotTimeoutWhileConfirming_ButTimesOutIfBurstDrops()
        {
            // 分支 A：缓冲期仅剩 1 秒时手机连上，确认期间不因倒计时归零误锁
            long nowSuccess = 10_000;
            var mSuccess = Create(warmupSeconds: 30, clockMs: () => nowSuccess);
            mSuccess.Tick(false, true, null);
            for (int i = 0; i < 29; i++)
            {
                nowSuccess += 1_000;
                Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: false));
            }
            Assert.Equal(1, mSuccess.WarmupRemaining);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowSuccess += 1_000;
                Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: true));
                Assert.True(mSuccess.IsWarmup);
                Assert.Equal(1, mSuccess.WarmupRemaining);
            }
            nowSuccess += 1_000;
            Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: true));
            Assert.True(mSuccess.IsOnline);
            Assert.False(mSuccess.IsWarmup);

            // 分支 B：缓冲期仅剩 1 秒时出现短命突刺随后断开，应归零确认计数并立即超时锁屏
            long nowFail = 10_000;
            var mFail = Create(warmupSeconds: 30, clockMs: () => nowFail);
            mFail.Tick(false, true, null);
            for (int i = 0; i < 29; i++)
            {
                nowFail += 1_000;
                Assert.Equal(MonitorAction.None, mFail.Tick(false, true, phoneConnected: false));
            }

            nowFail += 1_000;
            Assert.Equal(MonitorAction.None, mFail.Tick(false, true, phoneConnected: true));
            Assert.Equal(1, mFail.ConnectConfirmCount);
            Assert.Equal(1, mFail.WarmupRemaining);

            nowFail += 1_000;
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
            long nowMs = 10_000;
            var m = Create(offlineSeconds: 9, clockMs: () => nowMs);
            ConfirmOnlineFromWarmup(m, () => nowMs += 1_000);
            MonitorAction action = MonitorAction.None;
            for (int i = 0; i < 8; i++)
            {
                nowMs += 1_000;
                action = m.Tick(false, true, phoneConnected: false);
            }
            Assert.Equal(8, m.OfflineSeconds);
            Assert.False(m.IsOnline);
            Assert.Equal(MonitorAction.None, action);

            nowMs += 1_000;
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
            long nowMs = 10_000;
            var m = Create(offlineSeconds: 9, clockMs: () => nowMs);
            ConfirmOnlineFromWarmup(m, () => nowMs += 1_000);
            for (int i = 0; i < 8; i++)
            {
                nowMs += 1_000;
                m.Tick(false, true, phoneConnected: false);
            }
            Assert.Equal(8, m.OfflineSeconds);
            // 正常监控阶段保持单拍即时恢复，无需等待连续确认拍，避免临界秒误锁
            nowMs += 1_000;
            m.Tick(false, true, phoneConnected: true);
            Assert.Equal(0, m.OfflineSeconds);
            Assert.True(m.IsOnline);
        }

        [Fact]
        public void Monitoring_AppExited_GoesWaiting()
        {
            long nowMs = 10_000;
            var m = Create(clockMs: () => nowMs);
            ConfirmOnlineFromWarmup(m, () => nowMs += 1_000);
            nowMs += 1_000;
            m.Tick(screenLocked: false, appRunning: false, null);
            Assert.True(m.IsWaitingForApp);
            Assert.False(m.IsOnline);
        }

        [Fact]
        public void Monitoring_NullCheckResult_DoesNotCountOffline()
        {
            long nowMs = 10_000;
            var m = Create(clockMs: () => nowMs);
            ConfirmOnlineFromWarmup(m, () => nowMs += 1_000);
            nowMs += 1_000;
            m.Tick(false, true, phoneConnected: null);
            Assert.Equal(0, m.OfflineSeconds);
            Assert.True(m.IsOnline);
        }

        [Fact]
        public void Locked_PausesMonitoring_UnlockResets()
        {
            long nowMs = 10_000;
            var m = Create(clockMs: () => nowMs);
            ConfirmOnlineFromWarmup(m, () => nowMs += 1_000);
            Assert.True(m.IsOnline);

            nowMs += 1_000;
            m.Tick(screenLocked: true, appRunning: false, null);
            Assert.True(m.WasLocked);
            Assert.True(m.IsOnline); // 锁屏期间状态冻结

            nowMs += 1_000;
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
            ConfirmOnlineFromWarmup(m, () => nowMs += 1_000);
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
            ConfirmOnlineFromWarmup(m, () => nowMs += 1_000);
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
            long nowMs = 10_000;
            var m = Create(clockMs: () => nowMs);
            ConfirmOnlineFromWarmup(m, () => nowMs += 1_000);
            m.EnterPostDrillWaitReconnect();
            nowMs += 1_000;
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
            Assert.Null(m.LastConfirmTickMs);
            Assert.Equal(DateTime.MinValue, m.LastCheckSuccessTime);
        }

        [Fact]
        public void EnterPostDrillWaitReconnect_ScreenUnlock_PreservesWaitReconnectStateAndClearsConfirmCount()
        {
            long nowMs = 10_000;
            var m = Create(clockMs: () => nowMs);
            m.EnterPostDrillWaitReconnect();
            Assert.True(m.WaitReconnectAfterDrill);

            // 锁屏前已有部分确认进度
            nowMs += 1_000;
            m.Tick(screenLocked: false, appRunning: true, phoneConnected: true);
            nowMs += 1_000;
            m.Tick(screenLocked: false, appRunning: true, phoneConnected: true);
            Assert.Equal(2, m.ConnectConfirmCount);

            // 模拟锁屏中
            nowMs += 1_000;
            m.Tick(screenLocked: true, appRunning: true, phoneConnected: null);
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.True(m.WasLocked);

            // 模拟解锁瞬间 (WasLocked = true, screenLocked = false)
            nowMs += 1_000;
            var action = m.Tick(screenLocked: false, appRunning: true, phoneConnected: null);
            Assert.Equal(MonitorAction.None, action);
            Assert.False(m.WasLocked);
            // 演练后重连防护状态必须被完整保留，不能被误重置为 IsWaitingForApp，但确认进度必须清零
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.False(m.IsWaitingForApp);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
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
            long nowMs = 10_000;
            var m = Create(offlineSeconds: 3, warmupSeconds: 30, clockMs: () => nowMs);
            m.EnterPostDrillWaitReconnect();
            Assert.True(m.WaitReconnectAfterDrill);

            // 演练结束后若手机持续未重连，即使超过缓冲期/离线阈值也绝不触发锁屏
            for (int i = 0; i < 100; i++)
            {
                nowMs += 1_000;
                var action = m.Tick(screenLocked: false, appRunning: true, phoneConnected: false);
                Assert.Equal(MonitorAction.None, action);
                Assert.True(m.WaitReconnectAfterDrill);
            }

            // 短命突刺（不足 RequiredConfirmTicks 拍）随后断连，不得退出等待重连态
            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.True(m.WaitReconnectAfterDrill);
                Assert.False(m.IsOnline);
                Assert.Equal(i, m.ConnectConfirmCount);
            }
            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: false));
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.Equal(0, m.ConnectConfirmCount);

            // null 保持确认进度不重置
            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: null));
            Assert.Equal(1, m.ConnectConfirmCount);

            // 手机连续稳定重连后自动恢复正常在线监控
            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            }

            Assert.False(m.WaitReconnectAfterDrill);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);

            // 此后再断开则正常走离线倒计时
            nowMs += 1_000;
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
            Assert.Null(m.LastConfirmTickMs);
        }

        [Fact]
        public void Warmup_StaleConfirmCount_ExpiresAfterMaxGap()
        {
            long nowMs = 10_000;
            var m = Create(warmupSeconds: 60, clockMs: () => nowMs);
            m.Tick(false, true, null);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
            }
            Assert.True(m.IsWarmup);
            Assert.False(m.IsOnline);

            // 模拟慢扫描卡顿或 S0ix 暂停超过 ConfirmTickMaxGapMs（10s > 5s）
            nowMs += 10_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.True(m.IsWarmup);
            Assert.False(m.IsOnline);
            Assert.Equal(1, m.ConnectConfirmCount); // 旧的 3 拍已过期清零，本拍重新计为第 1 拍

            // 再连续 3 拍正常间隔连接后才正式切入在线监控
            for (int i = 2; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
                Assert.True(m.IsWarmup);
            }
            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
        }

        [Fact]
        public void Warmup_ConfirmGapAtExactMaxGap_PreservesConfirmProgress()
        {
            long nowMs = 10_000;
            var m = Create(warmupSeconds: 60, clockMs: () => nowMs);
            m.Tick(false, true, null);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                m.Tick(false, true, phoneConnected: true);
            }
            Assert.Equal(MonitorStateMachine.RequiredConfirmTicks - 1, m.ConnectConfirmCount);

            // 恰好等于 ConfirmTickMaxGapMs 时不视为过期，第 4 拍可顺利确认在线
            nowMs += MonitorStateMachine.ConfirmTickMaxGapMs;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
        }

        [Fact]
        public void WaitReconnectAfterDrill_StaleConfirmCount_ExpiresAfterMaxGap()
        {
            long nowMs = 20_000;
            var m = Create(clockMs: () => nowMs);
            m.EnterPostDrillWaitReconnect();

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
                Assert.True(m.WaitReconnectAfterDrill);
            }

            // 演练后等待重连态同样受最大确认间隔约束，超过阈值后不得把旧的 3 拍与新突刺拼接
            nowMs += 10_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.False(m.IsOnline);
            Assert.Equal(1, m.ConnectConfirmCount);

            for (int i = 2; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
                Assert.True(m.WaitReconnectAfterDrill);
            }
            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.False(m.WaitReconnectAfterDrill);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
        }

        [Fact]
        public void Warmup_RepeatedTransientBlipCycles_StillCountsDownAndClampsFloorAtOne()
        {
            // 分支 A：反复“3 秒短连 + 1 秒断连”仍按真实节奏扣减 WarmupRemaining，
            // 且到达下限 1 秒后第 4 个连续在线拍仍可正常切入在线监控
            long nowSuccess = 10_000;
            var mSuccess = Create(warmupSeconds: 30, clockMs: () => nowSuccess);
            mSuccess.Tick(false, true, null);
            Assert.Equal(30, mSuccess.WarmupRemaining);

            // 7 轮 × (3s 连 + 1s 断) = 28 秒 -> WarmupRemaining 应严格扣减至 2，绝不会停在 23 或 30
            for (int cycle = 0; cycle < 7; cycle++)
            {
                for (int t = 0; t < 3; t++)
                {
                    nowSuccess += 1_000;
                    Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: true));
                    Assert.True(mSuccess.IsWarmup);
                }
                nowSuccess += 1_000;
                Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: false));
                Assert.True(mSuccess.IsWarmup);
                Assert.Equal(0, mSuccess.ConnectConfirmCount);
            }
            Assert.Equal(2, mSuccess.WarmupRemaining);

            // 第 8 轮进入 1s 下限钳制：前 3 个连续在线拍把倒计时从 2 降到 1 并钳制在 1
            nowSuccess += 1_000;
            Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: true));
            Assert.Equal(1, mSuccess.WarmupRemaining);
            Assert.Equal(1, mSuccess.ConnectConfirmCount);

            nowSuccess += 1_000;
            Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: true));
            Assert.Equal(1, mSuccess.WarmupRemaining);
            Assert.Equal(2, mSuccess.ConnectConfirmCount);

            nowSuccess += 1_000;
            Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: true));
            Assert.Equal(1, mSuccess.WarmupRemaining);
            Assert.Equal(3, mSuccess.ConnectConfirmCount);
            Assert.True(mSuccess.IsWarmup);

            // 第 4 个连续在线拍成功切入 Online
            nowSuccess += 1_000;
            Assert.Equal(MonitorAction.None, mSuccess.Tick(false, true, phoneConnected: true));
            Assert.True(mSuccess.IsOnline);
            Assert.False(mSuccess.IsWarmup);
            Assert.Equal(0, mSuccess.WarmupRemaining);

            // 分支 B：同样的 7 轮短连 + 3 拍在线钳制在 1s 后若再次断开，立即超时锁屏（不会被拉长到 4 倍缓冲期）
            long nowFail = 10_000;
            var mFail = Create(warmupSeconds: 30, clockMs: () => nowFail);
            mFail.Tick(false, true, null);
            for (int cycle = 0; cycle < 7; cycle++)
            {
                for (int t = 0; t < 3; t++)
                {
                    nowFail += 1_000;
                    Assert.Equal(MonitorAction.None, mFail.Tick(false, true, phoneConnected: true));
                }
                nowFail += 1_000;
                Assert.Equal(MonitorAction.None, mFail.Tick(false, true, phoneConnected: false));
            }
            for (int t = 0; t < 3; t++)
            {
                nowFail += 1_000;
                Assert.Equal(MonitorAction.None, mFail.Tick(false, true, phoneConnected: true));
                Assert.Equal(1, mFail.WarmupRemaining);
            }

            nowFail += 1_000;
            Assert.Equal(MonitorAction.Lock, mFail.Tick(false, true, phoneConnected: false));
            Assert.True(mFail.IsWaitingForApp);
            Assert.Equal(0, mFail.ConnectConfirmCount);
            Assert.Null(mFail.LastConfirmTickMs);
        }

        [Fact]
        public void Warmup_ConfirmGapAtMaxGapPlusOne_ResetsConfirmCount()
        {
            long nowMs = 10_000;
            var m = Create(warmupSeconds: 60, clockMs: () => nowMs);
            m.Tick(false, true, null);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
            }

            // 严格边界：ConfirmTickMaxGapMs + 1 (5001ms) 必须清零旧确认进度并重新计为第 1 拍
            nowMs += MonitorStateMachine.ConfirmTickMaxGapMs + 1;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.True(m.IsWarmup);
            Assert.False(m.IsOnline);
            Assert.Equal(1, m.ConnectConfirmCount);
            Assert.Equal(nowMs, m.LastConfirmTickMs);

            // 再连续 3 拍正常推进后才切入在线
            for (int i = 2; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
                Assert.True(m.IsWarmup);
            }

            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
        }

        [Fact]
        public void Warmup_ConfirmGapNegativeClockJump_ResetsConfirmCount()
        {
            long nowMs = 20_000;
            var m = Create(warmupSeconds: 60, clockMs: () => nowMs);
            m.Tick(false, true, null);

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
            }

            // 时钟倒退 1ms (gapMs = -1 < 0)：清零既有确认进度，以当前时间戳重新计为第 1 拍
            nowMs -= 1;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.True(m.IsWarmup);
            Assert.False(m.IsOnline);
            Assert.Equal(1, m.ConnectConfirmCount);
            Assert.Equal(nowMs, m.LastConfirmTickMs);

            // 再次大幅倒退 5000ms (gapMs < 0)：同样清零重计，绝不拼接旧进度
            nowMs -= 5_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.True(m.IsWarmup);
            Assert.False(m.IsOnline);
            Assert.Equal(1, m.ConnectConfirmCount);
            Assert.Equal(nowMs, m.LastConfirmTickMs);

            // 恢复正向 1000ms 节拍连续确认剩余拍数后正常上线
            for (int i = 2; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
                Assert.True(m.IsWarmup);
            }

            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.False(m.IsWarmup);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
        }

        [Fact]
        public void WaitReconnectAfterDrill_ConfirmGapAtMaxGapPlusOneAndNegativeJump_ResetsConfirmCount()
        {
            long nowMs = 30_000;
            var m = Create(clockMs: () => nowMs);
            m.EnterPostDrillWaitReconnect();

            for (int i = 1; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
                Assert.True(m.WaitReconnectAfterDrill);
            }

            // 边界 1：ConfirmTickMaxGapMs + 1 (5001ms) 重置计数
            nowMs += MonitorStateMachine.ConfirmTickMaxGapMs + 1;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.False(m.IsOnline);
            Assert.Equal(1, m.ConnectConfirmCount);
            Assert.Equal(nowMs, m.LastConfirmTickMs);

            // 累积到第 2 拍后模拟时钟倒退 (gapMs = -1 < 0)
            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.Equal(2, m.ConnectConfirmCount);

            nowMs -= 1;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.True(m.WaitReconnectAfterDrill);
            Assert.False(m.IsOnline);
            Assert.Equal(1, m.ConnectConfirmCount);
            Assert.Equal(nowMs, m.LastConfirmTickMs);

            // 恢复正向连续确认后切入在线
            for (int i = 2; i < MonitorStateMachine.RequiredConfirmTicks; i++)
            {
                nowMs += 1_000;
                Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
                Assert.Equal(i, m.ConnectConfirmCount);
                Assert.True(m.WaitReconnectAfterDrill);
            }

            nowMs += 1_000;
            Assert.Equal(MonitorAction.None, m.Tick(false, true, phoneConnected: true));
            Assert.False(m.WaitReconnectAfterDrill);
            Assert.True(m.IsOnline);
            Assert.Equal(0, m.ConnectConfirmCount);
            Assert.Null(m.LastConfirmTickMs);
        }
    }
}
