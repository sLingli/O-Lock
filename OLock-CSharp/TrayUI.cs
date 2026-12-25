using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

using static OLock.AppConfigStorage;
using static OLock.Localization;
using static OLock.Logging;
using static OLock.Program;
using static OLock.SettingsForm;

namespace OLock
{
    // 托盘图标、右键菜单与状态显示
    internal static class TrayUI
    {
        private static NotifyIcon trayIcon = null!;
        private static string? lastIconState;  // 缓存：上次图标状态，避免无变化时重复创建 Icon

        // 与 shell 强制重新同步的间隔 (秒)。NotifyIcon 只在自身缓存变化时才通知 shell，
        // 所以一次丢失的通知 (例如别的托盘程序崩溃扰动通知区域) 会让托盘永久停在旧状态：
        // 缓存认为"已经是最新的"，于是再也不向 shell 发任何东西。定期无条件重发，
        // 把这种卡死的持续时间限制在这个间隔内。
        private const int ShellResyncSeconds = 30;
        private static int ticksSinceShellSync;

        private static DateTime lastTrayErrorLog = DateTime.MinValue;  // 托盘报错限流
        private static UpdateCheckResult? availableUpdate;
        private static bool pendingMenuRebuild;

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        internal static void InitTrayIcon()
        {
            trayIcon = new NotifyIcon
            {
                Icon = CreateIcon("waiting"),
                Text = Tr("tray_init", APP_NAME),
                Visible = true,
                ContextMenuStrip = CreateContextMenu()
            };
        }

        private static ContextMenuStrip CreateContextMenu()
        {
            var menu = new ContextMenuStrip();
            menu.Closed += OnContextMenuClosed;

            // 版本号 (菜单顶部，不可点击)
            var versionItem = new ToolStripMenuItem($"{APP_NAME} {AppVersion}")
            {
                Enabled = false
            };

            var autostartItem = new ToolStripMenuItem(Tr("tray_autostart"))
            {
                Checked = IsAutostartEnabled()
            };
            autostartItem.Click += (s, e) =>
            {
                ToggleAutostart();
                autostartItem.Checked = IsAutostartEnabled();
                LogInfo("App", $"Autostart: {(autostartItem.Checked ? "enabled" : "disabled")}");
            };

            var autoSleepItem = new ToolStripMenuItem(Tr("tray_autosleep"))
            {
                Checked = autoSleep
            };

            autoSleepItem.Click += (s, e) =>
            {
                autoSleep = !autoSleep;
                if (autoSleep) autoScreenOff = false;
                ScheduleContextMenuRebuild();
                SaveSettings();
                LogInfo("App", $"Auto-sleep: {(autoSleep ? "enabled" : "disabled")}");
            };

            var autoScreenOffItem = new ToolStripMenuItem(Tr("tray_autoscreenoff"))
            {
                Checked = autoScreenOff
            };

            autoScreenOffItem.Click += (s, e) =>
            {
                autoScreenOff = !autoScreenOff;
                if (autoScreenOff) autoSleep = false;
                ScheduleContextMenuRebuild();
                SaveSettings();
                LogInfo("App", $"Auto-screen-off: {(autoScreenOff ? "enabled" : "disabled")}");
            };

            var settingsItem = new ToolStripMenuItem(Tr("tray_settings"));
            settingsItem.Click += (s, e) => ShowSettingsWindow();

            var testItem = new ToolStripMenuItem(Tr("tray_test_connection"));
            testItem.Click += (s, e) => ConnectionTestForm.ShowTestWindow();

            var logItem = new ToolStripMenuItem(Tr("tray_log"));
            logItem.Click += (s, e) => ShowLogViewer();

            string checkUpdateText = availableUpdate != null && availableUpdate.Status == UpdateCheckStatus.UpdateAvailable
                ? Tr("tray_check_update_new", availableUpdate.LatestVersion)
                : Tr("tray_check_update");
            var checkUpdateItem = new ToolStripMenuItem(checkUpdateText);
            checkUpdateItem.Click += (s, e) => UpdateForm.ShowUpdateWindow(availableUpdate);

            var quitItem = new ToolStripMenuItem(Tr("tray_quit"));
            quitItem.Click += (s, e) =>
            {
                if (IsShuttingDown)
                    return;

                if (UpdateForm.IsApplyingUpdate)
                {
                    LogInfo("App", "Quit ignored while update replacement is in progress");
                    UpdateForm.BringActiveWindowToFront();
                    return;
                }

                LogInfo("App", "User quit");

                void ExecuteUserQuit(bool isDeferred)
                {
                    // 原子申请退出：与后台进入不可逆更新替换阶段严格互斥，杜绝 TOCTOU 竞态
                    if (!TryBeginUserShutdown(out bool blockedByUpdateApply))
                    {
                        if (blockedByUpdateApply)
                        {
                            LogInfo("App", isDeferred
                                ? "Deferred quit ignored while update replacement is in progress"
                                : "Quit ignored while update replacement is in progress");
                            UpdateForm.BringActiveWindowToFront();
                        }
                        return;
                    }
                    ShutdownForExit();
                    exitApplicationAction();
                }

                // 延迟到当前菜单 Click 事件栈退出后再销毁托盘菜单与进程资源，避免在回调栈内同步 Dispose 自身
                var ctx = SynchronizationContext.Current;
                if (ctx != null)
                {
                    ctx.Post(_ => ExecuteUserQuit(isDeferred: true), null);
                }
                else
                {
                    ExecuteUserQuit(isDeferred: false);
                }
            };

            menu.Items.Add(versionItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(autostartItem);
            menu.Items.Add(autoSleepItem);
            menu.Items.Add(autoScreenOffItem);
            menu.Items.Add(settingsItem);
            menu.Items.Add(testItem);
            menu.Items.Add(logItem);
            menu.Items.Add(checkUpdateItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(quitItem);

            return menu;
        }

        internal static void HideTrayIcon()
        {
            if (trayIcon != null)
                trayIcon.Visible = false;
        }

        internal static void DisposeTrayIcon()
        {
            pendingMenuRebuild = false;
            if (trayIcon == null) return;
            var iconRef = trayIcon;
            trayIcon = null!;
            lastIconState = null;
            try
            {
                iconRef.Visible = false;
                var oldMenu = iconRef.ContextMenuStrip;
                iconRef.ContextMenuStrip = null;
                oldMenu?.Dispose();
                var oldIcon = iconRef.Icon;
                iconRef.Icon = null;
                oldIcon?.Dispose();
                iconRef.Dispose();
            }
            catch { }
        }

        internal static void SetCachedAvailableUpdate(UpdateCheckResult? result)
        {
            availableUpdate = result != null && result.Status == UpdateCheckStatus.UpdateAvailable
                ? result
                : null;
            UpdateContextMenu();
        }

        internal static void NotifyUpdateAvailable(UpdateCheckResult result)
        {
            if (trayIcon == null || !trayIcon.Visible)
                return;

            SetCachedAvailableUpdate(result);
            trayIcon.BalloonTipClicked -= OnBalloonTipClicked;
            trayIcon.BalloonTipClicked += OnBalloonTipClicked;
            try
            {
                trayIcon.ShowBalloonTip(
                    5000,
                    Tr("tray_update_balloon_title", APP_NAME),
                    Tr("tray_update_balloon_text", result.LatestVersion),
                    ToolTipIcon.Info);
            }
            catch (Exception ex)
            {
                LogError("Tray", $"Failed to show update balloon tip: {Describe(ex)}");
            }
        }

        private static void OnBalloonTipClicked(object? sender, EventArgs e)
        {
            UpdateForm.ShowUpdateWindow(availableUpdate);
        }

        internal static Action exitApplicationAction = Application.Exit;
        internal static NotifyIcon? TrayIconForTest => trayIcon;
        internal static bool HasPendingMenuRebuild => pendingMenuRebuild;

        private static void ScheduleContextMenuRebuild()
        {
            if (trayIcon == null) return;
            var oldMenu = trayIcon.ContextMenuStrip;
            if (oldMenu != null && oldMenu.Visible)
            {
                pendingMenuRebuild = true;
                return;
            }

            pendingMenuRebuild = false;
            var ctx = SynchronizationContext.Current;
            if (ctx != null)
                ctx.Post(_ => UpdateContextMenu(), null);
            else
                UpdateContextMenu();
        }

        private static void OnContextMenuClosed(object? sender, ToolStripDropDownClosedEventArgs e)
        {
            if (!pendingMenuRebuild || trayIcon == null)
                return;

            pendingMenuRebuild = false;
            var ctx = SynchronizationContext.Current;
            if (ctx != null)
                ctx.Post(_ => UpdateContextMenu(), null);
            else
                UpdateContextMenu();
        }

        internal static void UpdateContextMenu()
        {
            if (trayIcon == null) return;
            var oldMenu = trayIcon.ContextMenuStrip;
            // 若用户此时正展开右键菜单，推迟至菜单关闭后再重建，避免在打开瞬间销毁菜单
            if (oldMenu != null && oldMenu.Visible)
            {
                pendingMenuRebuild = true;
                return;
            }
            pendingMenuRebuild = false;
            trayIcon.ContextMenuStrip = CreateContextMenu();
            oldMenu?.Dispose();
        }

        private static Icon CreateIcon(string state)
        {
            Color color;
            switch (state)
            {
                case "online": color = Color.FromArgb(0, 200, 0); break;
                case "warmup": color = Color.FromArgb(255, 200, 0); break;
                case "waiting": color = Color.FromArgb(128, 128, 128); break;
                default: color = Color.FromArgb(200, 0, 0); break;
            }

            using (var bitmap = new Bitmap(16, 16))
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var brush = new SolidBrush(color))
                {
                    g.FillEllipse(brush, 1, 1, 14, 14);
                }
                IntPtr hIcon = bitmap.GetHicon();
                var icon = Icon.FromHandle(hIcon);
                var clonedIcon = (Icon)icon.Clone();
                DestroyIcon(hIcon);
                icon.Dispose();
                return clonedIcon;
            }
        }

        private static string GetIconState()
        {
            if (monitor.IsWaitingForApp || monitor.WaitReconnectAfterDrill) return "waiting";
            if (monitor.IsWarmup) return "warmup";
            if (monitor.IsOnline) return "online";
            return "offline";
        }

        private static string GetStatusText()
        {
            var cfg = config;
            if (monitor.IsWaitingForApp)
                return Tr("tray_waiting", APP_NAME, cfg.AppProcessName);
            if (monitor.WaitReconnectAfterDrill)
                return Tr("tray_wait_reconnect", APP_NAME);
            if (monitor.IsWarmup)
                return Tr("tray_warmup", APP_NAME, monitor.WarmupRemaining);
            if (monitor.IsOnline)
                return Tr("tray_online", APP_NAME);
            return Tr("tray_offline", APP_NAME, monitor.OfflineSeconds, cfg.OfflineSeconds);
        }

        // UpdateIcon 只在 UI 线程上调用 (由 Timer Tick 触发)，不再有跨线程问题
        // 仅在状态变化时重建图标，避免 GDI handle 泄漏
        internal static void UpdateIcon()
        {
            if (trayIcon == null) return;
            try
            {
                string currentState = GetIconState();
                string statusText = GetStatusText();
                if (statusText.Length > 63) statusText = statusText.Substring(0, 63);

                // 兜底：定期无条件重发一次图标与文字，防止某次通知丢失后永久卡死
                if (++ticksSinceShellSync >= ShellResyncSeconds)
                {
                    ticksSinceShellSync = 0;
                    lastIconState = null;                 // 迫使下面重建图标
                    if (trayIcon.Text.Length > 0)
                        trayIcon.Text = string.Empty;     // 迫使文字重新下发
                }

                // 图标只取决于状态。文字变化 (离线倒计时每秒都在变) 不该触发图标重建，
                // 否则等于每秒创建一个 GDI 图标
                if (currentState != lastIconState)
                {
                    var oldIcon = trayIcon.Icon;
                    trayIcon.Icon = CreateIcon(currentState);
                    oldIcon?.Dispose();
                    lastIconState = currentState;
                }

                trayIcon.Text = statusText;
            }
            catch (Exception ex)
            {
                // 绝不静默吞掉 (托盘卡死曾经就是从这里查不出原因)，但失败会每秒重试，
                // 所以限流到每分钟最多一条
                if ((DateTime.Now - lastTrayErrorLog).TotalSeconds >= 60)
                {
                    lastTrayErrorLog = DateTime.Now;
                    LogError("Tray", $"Tray icon update failed: {Describe(ex)}");
                }
            }
        }
    }
}
