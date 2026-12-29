using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

using static OLock.Localization;
using static OLock.Program;

namespace OLock
{
    // 日志级别（查看器过滤用）
    internal enum LogLevel
    {
        Debug,
        Info,
        Error,
        Unknown
    }

    // 日志：写文件 + 大小轮转 + 按保留天数自动清理 + 内置查看器
    // 格式: [时间戳] LEVEL: [组件] 消息 (源码位置，仅 ERROR)
    internal static class Logging
    {
        private const int DefaultLogRetentionDays = 7;
        private const int MinLogRetentionDays = 1;
        private const int MaxLogRetentionDays = 365;

        private sealed class ActiveLogViewerRegistration
        {
            public Form Form { get; }
            public int OwnerThreadId { get; }
            private LogViewerRichTextBox? richTextBox;

            public ActiveLogViewerRegistration(Form form, int ownerThreadId, LogViewerRichTextBox? richTextBox)
            {
                Form = form;
                OwnerThreadId = ownerThreadId;
                this.richTextBox = richTextBox;
            }

            public LogViewerRichTextBox? RichTextBox => Volatile.Read(ref richTextBox);

            public void ClearRichTextBox(LogViewerRichTextBox? expected = null)
            {
                if (expected == null)
                    Interlocked.Exchange(ref richTextBox, null);
                else
                    Interlocked.CompareExchange(ref richTextBox, null, expected);
            }
        }

        private static readonly object logLock = new object();
        private static string? logFilePath;
        private static DateTime lastCleanupDate = DateTime.MinValue; // 上次日志清理的日期
        private static ActiveLogViewerRegistration? activeLogViewer;
        private static long shutdownEpoch;
        private static bool richTextBoxUnavailable;

        // 测试注入钩子：默认直连真实 WinForms 控件与字体构造
        internal static Func<bool, Form> logViewerFormFactory = activate => new LogViewerForm(activate);
        internal static Func<Font> logFontFactory = () => new Font("Consolas", 9f);
        internal static Func<RichTextBox> richTextBoxFactory = () => new LogViewerRichTextBox();
        internal static Func<TextBox> plainTextBoxFactory = () => new TextBox();

        internal static Form? ActiveLogViewerForTest => Volatile.Read(ref activeLogViewer)?.Form;
        internal static bool RichTextBoxUnavailableForTest => richTextBoxUnavailable;

        internal static void ResetLogViewerStateForTest()
        {
            var registration = Interlocked.Exchange(ref activeLogViewer, null);
            var activeRtb = registration?.RichTextBox;
            if (activeRtb != null)
            {
                activeRtb.SuppressHandleDestroyRethrow = true;
                activeRtb.SuppressHandleDestroyLog = true;
            }
            var viewer = registration?.Form;
            if (viewer != null && !viewer.IsDisposed)
            {
                if (viewer is LogViewerForm viewerForm)
                    viewerForm.SuppressDisposeRethrowForShutdown();
                SuppressRichTextBoxDestroyRethrow(viewer);
                try { viewer.Dispose(); } catch { }
            }
            richTextBoxUnavailable = false;
            logViewerFormFactory = activate => new LogViewerForm(activate);
            logFontFactory = () => new Font("Consolas", 9f);
            richTextBoxFactory = () => new LogViewerRichTextBox();
            plainTextBoxFactory = () => new TextBox();
        }

        internal static void RegisterActiveLogViewerForTest(Form form, int ownerThreadId, LogViewerRichTextBox? rtb = null)
        {
            Interlocked.Exchange(ref activeLogViewer, new ActiveLogViewerRegistration(form, ownerThreadId, rtb));
        }

        // .NET 8 下 RichTextBox 不重写 Dispose(bool)，缺失 System.Text.Encoding.CodePages 时异常真正抛在
        // DestroyWindow -> WM_DESTROY -> RichTextBox.OnHandleDestroyed (_textRtf = Rtf)。
        // 在 CatchException 模式下，子控件 NativeWindow.Callback 会直接截获该异常并路由到 Application.ThreadException，
        // 绕过父窗体 LogViewerForm.Dispose(true) 的 catch 块。此处在 OnHandleDestroyed 内第一时间锁定降级，
        // 并在静默释放/退出阶段抑制重抛，防止泄漏未处理 UI 异常。
        internal class LogViewerRichTextBox : RichTextBox
        {
            private volatile bool suppressHandleDestroyRethrow;
            private volatile bool suppressHandleDestroyLog;

            internal bool SuppressHandleDestroyRethrow
            {
                get => suppressHandleDestroyRethrow;
                set => suppressHandleDestroyRethrow = value;
            }

            internal bool SuppressHandleDestroyLog
            {
                get => suppressHandleDestroyLog;
                set => suppressHandleDestroyLog = value;
            }

            internal Action<Exception>? OnHandleDestroyedError { get; set; }

            internal virtual string? ReadRtfForProbe() => Rtf;

            protected virtual void InvokeBaseOnHandleDestroyed(EventArgs e)
                => base.OnHandleDestroyed(e);

            protected override void OnHandleDestroyed(EventArgs e)
            {
                try
                {
                    InvokeBaseOnHandleDestroyed(e);
                }
                catch (Exception ex)
                {
                    richTextBoxUnavailable = true;
                    // .NET 8 RichTextBox.OnHandleDestroyed 在 _textRtf = Rtf 抛错时会跳过 SystemEvents.UserPreferenceChanged 退订，
                    // 此处立即清零回调委托，避免其随静态事件被固定至进程退出
                    Action<Exception>? errorCallback = OnHandleDestroyedError;
                    OnHandleDestroyedError = null;
                    try { errorCallback?.Invoke(ex); } catch { }
                    if (!suppressHandleDestroyLog)
                        LogError("Log", $"RichTextBox handle destroy failed, latching plain TextBox fallback: {Describe(ex)}");
                    if (!suppressHandleDestroyRethrow && !Program.IsShuttingDown)
                        throw;
                }
                finally
                {
                    OnHandleDestroyedError = null;
                }
            }
        }

        private static void DisposeRichTextBoxSilently(RichTextBox? rtb)
        {
            if (rtb == null)
                return;
            if (rtb is LogViewerRichTextBox logRtb)
            {
                logRtb.SuppressHandleDestroyRethrow = true;
                logRtb.SuppressHandleDestroyLog = true;
            }
            try { rtb.Dispose(); } catch { }
        }

        private static void SuppressRichTextBoxDestroyRethrow(Control root)
        {
            if (root is LogViewerRichTextBox selfRtb)
                selfRtb.SuppressHandleDestroyRethrow = true;
            if (!root.HasChildren)
                return;
            foreach (Control child in root.Controls)
            {
                if (child is LogViewerRichTextBox rtb)
                    rtb.SuppressHandleDestroyRethrow = true;
                else if (child.HasChildren)
                    SuppressRichTextBoxDestroyRethrow(child);
            }
        }

        // 供退出流程安全关闭活跃日志窗口，防止 Application.Exit() 释放损坏的 RichTextBox 时抛异常中断退出
        internal static void CloseActiveLogViewerForShutdown()
        {
            // 先递增 shutdownEpoch 再摘取注册对象，与 ShowLogViewerCore 的“发布后再复核 shutdownEpoch”配对构成全序屏障，消除发布期漏关窗口
            Interlocked.Increment(ref shutdownEpoch);
            var registration = Interlocked.Exchange(ref activeLogViewer, null);
            if (registration == null)
                return;

            Form viewer = registration.Form;
            int ownerThreadId = registration.OwnerThreadId;
            LogViewerRichTextBox? activeRtb = registration.RichTextBox;
            if (activeRtb != null)
                activeRtb.SuppressHandleDestroyRethrow = true;
            if (viewer.IsDisposed)
                return;

            // 先于异步封送同步置位静默标志，确保即便 Application.Exit() 在 BeginInvoke 落地前先行释放窗口也不会漏出异常
            if (viewer is LogViewerForm viewerForm)
                viewerForm.SuppressDisposeRethrowForShutdown();

            void CloseAndDisposeOnOwnerThread()
            {
                if (viewer.IsDisposed)
                    return;

                SuppressRichTextBoxDestroyRethrow(viewer);

                try
                {
                    viewer.Close();
                }
                catch (Exception ex)
                {
                    LogError("Log", $"Failed to close log viewer during shutdown: {Describe(ex)}");
                }

                if (!viewer.IsDisposed)
                {
                    try
                    {
                        viewer.Dispose();
                    }
                    catch (Exception ex)
                    {
                        LogError("Log", $"Failed to dispose log viewer during shutdown: {Describe(ex)}");
                    }
                }
            }

            // 归属线程唯一判定：若记录了所属线程 ID（含独立 STA 窗体），严格仅该线程为所属线程，绝不把主 UI 线程误判为所属线程；
            // 仅当 ownerThreadId == -1（未记录）时才退回 Program.IsOnMainUiThread()。
            bool onOwnerThread = ownerThreadId != -1
                ? Environment.CurrentManagedThreadId == ownerThreadId
                : Program.IsOnMainUiThread();

            if (onOwnerThread)
            {
                CloseAndDisposeOnOwnerThread();
                return;
            }

            // 非所属线程严禁穿透直调 CloseAndDisposeOnOwnerThread（杜绝 IsHandleCreated -> InvokeRequired TOCTOU 绕过）：
            // 优先通过已创建句柄 BeginInvoke 封送；若无句柄且窗体归属于主 UI 线程则投递 mainUiContext。
            bool invokeRequired = false;
            try
            {
                invokeRequired = viewer.IsHandleCreated && viewer.InvokeRequired;
            }
            catch
            {
                return;
            }

            if (invokeRequired)
            {
                try
                {
                    if (!viewer.IsDisposed && viewer.IsHandleCreated)
                        viewer.BeginInvoke((Action)CloseAndDisposeOnOwnerThread);
                }
                catch (ObjectDisposedException)
                {
                    // 检查 IsHandleCreated 与 BeginInvoke 之间窗体刚被关闭，属正常竞态，不记误导性 ERROR
                }
                catch (InvalidOperationException) when (viewer.IsDisposed || !viewer.IsHandleCreated)
                {
                    // 句柄已在竞态中销毁，忽略
                }
                catch (Exception ex)
                {
                    LogError("Log", $"Failed to marshal log viewer shutdown to UI thread: {Describe(ex)}");
                }
                return;
            }

            if (ownerThreadId == -1 || Program.IsMainUiThread(ownerThreadId))
            {
                if (!Program.TryPostToMainUiContext(CloseAndDisposeOnOwnerThread))
                {
                    LogDebug("Log", "Deferred shutdown of uncreated log viewer because caller is off UI thread and main UI context is unavailable");
                }
            }
            else
            {
                LogDebug("Log", $"Skipped cross-thread shutdown of non-main-UI log viewer (ownerThreadId={ownerThreadId}) without a live handle");
            }
        }

        private sealed class LogViewerForm : Form
        {
            private readonly bool activateOnShow;
            private volatile bool suppressDisposeRethrow;
            private int disposeEntered;
            private Action<Exception>? onChildDisposeError;
            private Action? onDisposeFinally;
            private Action? onSuppressForShutdown;

            protected override bool ShowWithoutActivation => !activateOnShow;

            public LogViewerForm(bool activateOnShow)
            {
                this.activateOnShow = activateOnShow;
            }

            internal void SuppressDisposeRethrowForShutdown()
            {
                suppressDisposeRethrow = true;
                try { onSuppressForShutdown?.Invoke(); } catch { }
            }

            internal void AttachDisposeHooks(
                Action<Exception> onChildDisposeError,
                Action onDisposeFinally,
                Action? onSuppressForShutdown = null)
            {
                this.onChildDisposeError = onChildDisposeError;
                this.onDisposeFinally = onDisposeFinally;
                this.onSuppressForShutdown = onSuppressForShutdown;
            }

            protected override void Dispose(bool disposing)
            {
                if (!disposing)
                {
                    base.Dispose(false);
                    return;
                }

                if (Disposing || IsDisposed || Interlocked.Exchange(ref disposeEntered, 1) != 0)
                    return;

                try
                {
                    base.Dispose(true);
                }
                catch (Exception ex)
                {
                    try { onChildDisposeError?.Invoke(ex); } catch { }
                    // 正常运行时保留重抛以便触发未捕获 UI 异常自重启；退出阶段抑制重抛，避免打断 Application.Exit() 留下无托盘僵尸进程
                    if (!Program.IsShuttingDown && !suppressDisposeRethrow)
                        throw;
                }
                finally
                {
                    // 若子控件（如 RichTextBox）在 base.Dispose(true) 中抛异常，WinForms 会中断释放流程而跳过 DestroyHandle()，
                    // 留下未销毁的顶层原生 HWND（既会导致窗口残留、Application.OpenForms 滞留，也会在无消息泵线程引发跨线程 SendMessage 死锁）；
                    // 仅在拥有句柄的 UI 线程上兜底销毁原生句柄，避免跨线程 HWND 错误。
                    if (IsHandleCreated)
                    {
                        bool canDestroyHandle = false;
                        try { canDestroyHandle = !InvokeRequired; } catch { }
                        if (canDestroyHandle)
                        {
                            try { DestroyHandle(); } catch { }
                        }
                    }
                    try { onDisposeFinally?.Invoke(); } catch { }
                    onChildDisposeError = null;
                    onDisposeFinally = null;
                    onSuppressForShutdown = null;
                }
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        private const int WM_SETREDRAW = 0x000B;

        internal static void InitLogger()
        {
            lock (logLock)
            {
                logFilePath = Path.Combine(AppContext.BaseDirectory, "olock.log");
            }
        }

        // 供单元测试切换临时日志路径并恢复原路径
        internal static string? SwapLogFilePath(string? newPath)
        {
            lock (logLock)
            {
                string? previous = logFilePath;
                logFilePath = newPath;
                lastCleanupDate = DateTime.MinValue;
                return previous;
            }
        }

        internal static string[] ReadLogSnapshotLines()
        {
            lock (logLock)
            {
                if (logFilePath == null || !File.Exists(logFilePath))
                    return Array.Empty<string>();
                return File.ReadAllLines(logFilePath);
            }
        }

        // 写入核心
        private static void Write(string level, string component, string message, string? location)
        {
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {level}: [{component}] {message}";
            if (!string.IsNullOrEmpty(location))
                line += $" ({location})";
            lock (logLock)
            {
                if (logFilePath == null) return;
                try
                {
                    // 跨天后首次写日志时顺带清理一次过期日志
                    CleanupIfNeeded();

                    if (File.Exists(logFilePath) && new FileInfo(logFilePath).Length > 500 * 1024)
                    {
                        var content = File.ReadAllText(logFilePath);
                        int start = Math.Max(0, content.Length - 200 * 1024);
                        int nl = content.IndexOf('\n', start);
                        if (nl >= 0) start = nl + 1;
                        File.WriteAllText(logFilePath, content.Substring(start));
                    }
                    File.AppendAllText(logFilePath, line + Environment.NewLine);
                }
                catch { } // 日志自身的失败保持静默，避免递归
            }
        }

        // 供状态机等经委托调用的路径：不捕获源码位置 (委托调用会拿到错误的捕获点)
        internal static void Log(string component, string level, string message)
            => Write(level, component, message, null);

        internal static void LogInfo(string component, string message)
            => Write("INFO", component, message, null);

        // 详细日志：仅在设置开启"详细日志"后写入
        internal static void LogDebug(string component, string message)
        {
            if (!config.LogVerbose) return;
            Write("DEBUG", component, message, null);
        }

        // ERROR 自动附带源码位置，便于定位问题代码
        internal static void LogError(string component, string message,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            string? location = null;
            if (!string.IsNullOrEmpty(file) && line > 0)
                location = $"{Path.GetFileName(file)}:{line}";
            Write("ERROR", component, message, location);
        }

        // 异常 → 完整文本 (类型 + 消息 + 堆栈)，超长截断
        internal static string Describe(Exception ex)
        {
            var text = ex.ToString();
            return text.Length <= 2000 ? text : text.Substring(0, 2000) + "…(truncated)";
        }

        // 从日志行解析级别，解析不出返回 Unknown（如轮转截断的半行）
        internal static LogLevel ParseLevel(string line)
        {
            if (line.Length < 22 || line[0] != '[')
                return LogLevel.Unknown;
            int close = line.IndexOf("] ", StringComparison.Ordinal);
            if (close < 0)
                return LogLevel.Unknown;
            string rest = line.Substring(close + 2);
            if (rest.StartsWith("ERROR:", StringComparison.Ordinal)) return LogLevel.Error;
            if (rest.StartsWith("INFO:", StringComparison.Ordinal)) return LogLevel.Info;
            if (rest.StartsWith("DEBUG:", StringComparison.Ordinal)) return LogLevel.Debug;
            return LogLevel.Unknown;
        }

        // 删除超过保留期的日志行 (config.LogRetentionDays)。
        // 启动时和保存设置后由外壳调用，此后每天首次写日志时自动再清一次。
        internal static void CleanupExpiredEntries()
        {
            lock (logLock)
            {
                lastCleanupDate = DateTime.Today; // 无论结果如何，当天不再重复清理
                try
                {
                    if (logFilePath == null || !File.Exists(logFilePath))
                        return;

                    int retentionDays = config?.LogRetentionDays ?? DefaultLogRetentionDays;
                    if (retentionDays < MinLogRetentionDays)
                        retentionDays = DefaultLogRetentionDays;
                    else if (retentionDays > MaxLogRetentionDays)
                        retentionDays = MaxLogRetentionDays;
                    var cutoff = DateTime.Now.AddDays(-retentionDays);
                    string[] lines = File.ReadAllLines(logFilePath);
                    List<string> kept = FilterLines(lines, cutoff);
                    if (kept.Count == lines.Length)
                        return;

                    File.WriteAllLines(logFilePath, kept);
                    LogInfo("Log", $"Cleanup completed: deleted {lines.Length - kept.Count} expired entries (retaining last {retentionDays} days)");
                }
                catch (Exception ex)
                {
                    LogError("Log", $"Log cleanup failed: {Describe(ex)}");
                }
            }
        }

        // 日期变化后首次写日志时清理一次（由已持有 logLock 的 Write 调用）
        private static void CleanupIfNeeded()
        {
            var today = DateTime.Today;
            if (lastCleanupDate == today)
                return;
            lastCleanupDate = today;
            CleanupExpiredEntries();
        }

        // 过滤日志行：解析得出时间戳且早于 cutoff 的行被丢弃；
        // 紧随带时间戳条目的续行（如 Describe(ex) 输出的异常堆栈）继承所属条目的保留/丢弃决策；
        // 无前导时间戳条目的残行保守保留。
        internal static List<string> FilterLines(IEnumerable<string> lines, DateTime cutoff)
        {
            var kept = new List<string>();
            bool keepContinuation = true;
            foreach (var line in lines)
            {
                if (TryParseTimestamp(line, out DateTime ts))
                {
                    keepContinuation = ts >= cutoff;
                    if (keepContinuation)
                        kept.Add(line);
                }
                else if (keepContinuation)
                {
                    kept.Add(line);
                }
            }
            return kept;
        }

        // 行格式: "[yyyy-MM-dd HH:mm:ss] LEVEL: message"
        private static bool TryParseTimestamp(string line, out DateTime timestamp)
        {
            timestamp = DateTime.MinValue;
            if (line.Length < 21 || line[0] != '[')
                return false;
            return DateTime.TryParseExact(line.Substring(1, 19), "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp);
        }

        internal static void ShowLogViewer() => ShowLogViewerCore();

        internal static Form ShowLogViewerCore(bool activateOnShow = true, bool showInTaskbar = true, double opacity = 1.0)
        {
            Form? existing = Volatile.Read(ref activeLogViewer)?.Form;
            if (existing != null && !existing.Disposing && !existing.IsDisposed)
            {
                if (existing.WindowState == FormWindowState.Minimized)
                    existing.WindowState = FormWindowState.Normal;
                existing.Show();
                if (activateOnShow)
                    existing.Activate();
                existing.BringToFront();
                return existing;
            }

            int creatorThreadId = Environment.CurrentManagedThreadId;
            long openEpoch = Volatile.Read(ref shutdownEpoch);
            ActiveLogViewerRegistration? registration = null;

            Form? form = null;
            FlowLayoutPanel? createdToolPanel = null;
            Font? createdFont = null;
            bool fontDisposed = false;
            RichTextBox? richLogBox = null;
            TextBoxBase? unownedLogBox = null;

            void DisposeFontOnce()
            {
                if (fontDisposed || createdFont == null)
                    return;
                fontDisposed = true;
                try { createdFont.Dispose(); } catch { }
            }

            try
            {
                form = logViewerFormFactory(activateOnShow);
                Form ownedForm = form;
                form.Text = $"{APP_NAME} Log";
                form.Width = 780;
                form.Height = 560;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.MinimizeBox = false;
                form.MaximizeBox = false;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.ShowInTaskbar = showInTaskbar;
                form.Opacity = opacity;

                // 工具条：搜索 + 级别过滤 + 操作按钮
                var toolPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Top,
                    Height = 36,
                    Padding = new Padding(4),
                    FlowDirection = FlowDirection.LeftToRight
                };
                createdToolPanel = toolPanel;

                var searchBox = new TextBox { Width = 180, PlaceholderText = Tr("tray_log_search") };
                var levelCombo = new ComboBox { Width = 120, DropDownStyle = ComboBoxStyle.DropDownList };
                levelCombo.Items.AddRange(new object[]
                {
                    Tr("tray_log_level_all"), Tr("tray_log_level_info"), Tr("tray_log_level_error")
                });
                levelCombo.SelectedIndex = 0;
                var refreshBtn = new Button { Text = Tr("tray_log_refresh"), Width = 70 };
                var copyBtn = new Button { Text = Tr("tray_log_copy"), Width = 80 };
                var clearBtn = new Button { Text = Tr("tray_log_clear"), Width = 70 };
                toolPanel.Controls.AddRange(new Control[] { searchBox, levelCombo, refreshBtn, copyBtn, clearBtn });

                var logFont = logFontFactory();
                createdFont = logFont;

                TextBox CreatePlainTextBox()
                {
                    TextBox? fallbackBox = null;
                    try
                    {
                        fallbackBox = plainTextBoxFactory();
                        fallbackBox.Dock = DockStyle.Fill;
                        fallbackBox.Multiline = true;
                        fallbackBox.ReadOnly = true;
                        fallbackBox.ScrollBars = ScrollBars.Both;
                        fallbackBox.Font = logFont;
                        fallbackBox.WordWrap = false;
                        fallbackBox.BackColor = Color.White;
                        fallbackBox.MaxLength = 0; // 解除默认 32KB 截断，覆盖 500KB 日志轮转上限
                        return fallbackBox;
                    }
                    catch
                    {
                        try { fallbackBox?.Dispose(); } catch { }
                        throw;
                    }
                }

                TextBoxBase? createdLogBox = null;

                if (!richTextBoxUnavailable && !sharedRuntimeHealthProbe())
                {
                    richTextBoxUnavailable = true;
                    LogInfo("Log", "Shared .NET runtime files missing, using plain TextBox fallback for log viewer");
                }

                if (!richTextBoxUnavailable)
                {
                    RichTextBox? rtb = null;
                    try
                    {
                        rtb = richTextBoxFactory();
                        rtb.Dock = DockStyle.Fill;
                        rtb.ReadOnly = true;
                        rtb.Font = logFont;
                        rtb.WordWrap = false;
                        rtb.BackColor = Color.White;
                        // 提前触发句柄创建、字符格式初始化、文本写入与非 Unicode RTF 流导出（StreamIn + StreamOut(SF.RTF) -> Encoding.CodePages），
                        // 避免延迟到渲染或关窗 WM_DESTROY 时才发现共享运行时缺失而无法降级为 TextBox
                        _ = rtb.Handle;
                        rtb.SelectionColor = Color.Black;
                        rtb.AppendText(" ");
                        _ = rtb is LogViewerRichTextBox logRtb ? logRtb.ReadRtfForProbe() : rtb.Rtf;
                        rtb.Clear();
                        richLogBox = rtb;
                        createdLogBox = rtb;
                    }
                    catch (Exception ex)
                    {
                        // RichTextBox.get_CreateParams 在抛 FileVersionInfo 缺失前可能已缓存 s_moduleHandle，
                        // 若后续再次尝试构造会绕过该检查并在关窗时于 Encoding.CodePages 崩溃，因此本进程内永久锁定降级。
                        richTextBoxUnavailable = true;
                        DisposeRichTextBoxSilently(rtb);
                        LogError("Log", $"RichTextBox initialization failed, falling back to plain TextBox: {Describe(ex)}");
                    }
                }

                if (createdLogBox == null)
                    createdLogBox = CreatePlainTextBox();

                TextBoxBase viewerBox = createdLogBox;
                unownedLogBox = viewerBox;

                string[] cachedLines = Array.Empty<string>();
                string currentFilteredText = string.Empty;
                bool lastRenderFailedOnRichTextBox = false;

                void SetRedraw(TextBoxBase target, bool enable)
                {
                    if (!target.IsDisposed && target.IsHandleCreated)
                        SendMessage(target.Handle, WM_SETREDRAW, enable ? (IntPtr)1 : IntPtr.Zero, IntPtr.Zero);
                }

                bool TrySwapBrokenRichTextBoxInPlace()
                {
                    RichTextBox? brokenRtb = Volatile.Read(ref richLogBox);
                    if (brokenRtb == null || ownedForm.Disposing || ownedForm.IsDisposed || !ownedForm.Controls.Contains(brokenRtb))
                        return false;

                    // 在修改 Controls 集合前即置位静默标志，防止 Remove 触发父子属性变更引发 RecreateHandle/DestroyHandle 漏出异常
                    if (brokenRtb is LogViewerRichTextBox brokenLogRtb)
                    {
                        brokenLogRtb.SuppressHandleDestroyRethrow = true;
                        brokenLogRtb.SuppressHandleDestroyLog = true;
                    }

                    TextBox? newPlainBox = null;
                    bool brokenDetached = false;
                    bool committed = false;
                    try
                    {
                        newPlainBox = CreatePlainTextBox();
                        ownedForm.SuspendLayout();
                        bool innerFailed = false;
                        try
                        {
                            int childIndex = ownedForm.Controls.GetChildIndex(brokenRtb);
                            // 先 Add + SetChildIndex 再 Remove 旧控件：若 Add/SetChildIndex 抛错，旧控件仍在 Controls 中由窗体保有，不泄漏孤儿 HWND
                            ownedForm.Controls.Add(newPlainBox);
                            ownedForm.Controls.SetChildIndex(newPlainBox, childIndex);
                            try
                            {
                                ownedForm.Controls.Remove(brokenRtb);
                            }
                            catch (Exception removeEx) when (!ownedForm.Controls.Contains(brokenRtb))
                            {
                                // Remove 已将 brokenRtb 移出 InnerList 但在 AssignParent(null) 通知期抛错：
                                // newPlainBox 已在位，继续提交状态切换并在 finally 静默释放 brokenRtb，避免窗口变白与孤儿 HWND 泄漏
                                LogError("Log", $"Broken RichTextBox threw during detach notification after removal, continuing swap: {Describe(removeEx)}");
                            }
                            brokenDetached = !ownedForm.Controls.Contains(brokenRtb);
                            Volatile.Write(ref richLogBox, null);
                            if (brokenRtb is LogViewerRichTextBox oldLogRtb)
                                registration?.ClearRichTextBox(oldLogRtb);
                            viewerBox = newPlainBox;
                            newPlainBox = null;
                            committed = true;
                        }
                        catch
                        {
                            innerFailed = true;
                            throw;
                        }
                        finally
                        {
                            try
                            {
                                ownedForm.ResumeLayout(performLayout: true);
                            }
                            catch (Exception layoutEx)
                            {
                                LogError("Log", $"Failed to resume layout after swapping broken RichTextBox: {Describe(layoutEx)}");
                                // 若内层 Add/SetChildIndex 已抛异常，避免 ResumeLayout 的次生异常遮蔽原异常；已提交替换亦保持成功结果
                                if (!committed && !innerFailed)
                                    throw;
                            }
                        }

                        return true;
                    }
                    catch (Exception swapEx)
                    {
                        if (!committed && newPlainBox != null)
                        {
                            try
                            {
                                if (ownedForm.Controls.Contains(newPlainBox))
                                    ownedForm.Controls.Remove(newPlainBox);
                            }
                            catch { }
                            try { newPlainBox.Dispose(); } catch { }
                        }
                        LogError("Log", $"Failed to swap broken RichTextBox to plain TextBox in place: {Describe(swapEx)}");
                        return committed;
                    }
                    finally
                    {
                        // 只要 brokenRtb 已脱离 Controls（含 Remove 半途抛错场景），都无条件静默释放，杜绝原生 RichEdit HWND 泄漏
                        bool shouldDisposeBroken = brokenDetached;
                        if (!shouldDisposeBroken)
                        {
                            try { shouldDisposeBroken = !ownedForm.IsDisposed && !ownedForm.Controls.Contains(brokenRtb); } catch { }
                        }
                        if (shouldDisposeBroken)
                            DisposeRichTextBoxSilently(brokenRtb);
                    }
                }

                void AppendRichLine(RichTextBox rtbTarget, string line, LogLevel level)
                {
                    var color = level switch
                    {
                        LogLevel.Error => Color.Firebrick,
                        LogLevel.Debug => Color.Gray,
                        _ => Color.Black
                    };
                    rtbTarget.SelectionStart = rtbTarget.TextLength;
                    rtbTarget.SelectionLength = 0;
                    rtbTarget.SelectionColor = color;
                    rtbTarget.AppendText(line + Environment.NewLine);
                }

                void RenderFilteredLog()
                {
                    if (ownedForm.Disposing || ownedForm.IsDisposed || viewerBox.IsDisposed)
                        return;

                    lastRenderFailedOnRichTextBox = false;
                    bool swappedToPlainTextBox = false;
                    TextBoxBase renderTarget = viewerBox;
                    SetRedraw(renderTarget, false);
                    try
                    {
                        var sb = new StringBuilder();
                        int levelFilter = levelCombo.SelectedIndex; // 0=全部 1=INFO及以上 2=仅ERROR
                        string needle = searchBox.Text.Trim();

                        string[] sourceLines = cachedLines.Length > 0
                            ? cachedLines
                            : new[] { Tr("tray_log_empty") };

                        if (richLogBox != null)
                            richLogBox.Clear();

                        // 将带时间戳的日志行与其紧随的无时间戳续行（如异常堆栈）视为同一逻辑条目，
                        // 使续行继承父条目的日志级别、着色与关键字匹配，避免在「仅 ERROR」「INFO 及以上」下丢失堆栈。
                        int i = 0;
                        while (i < sourceLines.Length)
                        {
                            string head = sourceLines[i];
                            bool isTimestampedEntry = TryParseTimestamp(head, out _);
                            LogLevel entryLevel = ParseLevel(head);

                            int end = i + 1;
                            if (isTimestampedEntry)
                            {
                                while (end < sourceLines.Length
                                    && !TryParseTimestamp(sourceLines[end], out _)
                                    && ParseLevel(sourceLines[end]) == LogLevel.Unknown)
                                {
                                    end++;
                                }
                            }

                            bool levelMatches = levelFilter switch
                            {
                                2 => entryLevel == LogLevel.Error,
                                1 => entryLevel != LogLevel.Debug,
                                _ => true
                            };

                            if (levelMatches)
                            {
                                bool keywordMatches = needle.Length == 0;
                                if (!keywordMatches)
                                {
                                    for (int j = i; j < end; j++)
                                    {
                                        if (sourceLines[j].Contains(needle, StringComparison.OrdinalIgnoreCase))
                                        {
                                            keywordMatches = true;
                                            break;
                                        }
                                    }
                                }

                                if (keywordMatches)
                                {
                                    for (int j = i; j < end; j++)
                                    {
                                        if (richLogBox != null)
                                            AppendRichLine(richLogBox, sourceLines[j], entryLevel);
                                        sb.AppendLine(sourceLines[j]);
                                    }
                                }
                            }

                            i = end;
                        }
                        currentFilteredText = sb.ToString();
                        if (richLogBox == null)
                        {
                            viewerBox.Text = currentFilteredText;
                            viewerBox.SelectionStart = 0;
                            viewerBox.SelectionLength = 0;
                        }
                    }
                    catch (Exception ex)
                    {
                        if (richLogBox != null)
                        {
                            lastRenderFailedOnRichTextBox = true;
                            richTextBoxUnavailable = true;
                            LogError("Log", $"RichTextBox render failed: {Describe(ex)}");
                            if (TrySwapBrokenRichTextBoxInPlace())
                            {
                                swappedToPlainTextBox = true;
                            }
                        }
                        else
                        {
                            LogError("Log", $"Log viewer render failed: {Describe(ex)}");
                        }

                        if (!swappedToPlainTextBox)
                        {
                            string errLine = $"Error: {ex.Message}";
                            currentFilteredText = errLine;
                            try
                            {
                                if (richLogBox != null)
                                    AppendRichLine(richLogBox, errLine, LogLevel.Error);
                                else
                                    viewerBox.Text = errLine;
                            }
                            catch (Exception renderErr)
                            {
                                LogError("Log", $"Failed to render log viewer error line: {Describe(renderErr)}");
                            }
                        }
                    }
                    finally
                    {
                        if (!renderTarget.IsDisposed)
                        {
                            SetRedraw(renderTarget, true);
                            renderTarget.Invalidate();
                        }
                    }

                    if (swappedToPlainTextBox && !viewerBox.IsDisposed)
                    {
                        RenderFilteredLog();
                    }
                }

                void ReloadFromDisk()
                {
                    if (ownedForm.Disposing || ownedForm.IsDisposed || viewerBox.IsDisposed)
                        return;

                    try
                    {
                        cachedLines = ReadLogSnapshotLines();
                    }
                    catch (Exception ex)
                    {
                        cachedLines = new[] { $"Error: {ex.Message}" };
                    }
                    RenderFilteredLog();
                }

                refreshBtn.Click += (s, e) => ReloadFromDisk();
                levelCombo.SelectedIndexChanged += (s, e) => RenderFilteredLog();
                searchBox.TextChanged += (s, e) => RenderFilteredLog();

                copyBtn.Click += (s, e) =>
                {
                    if (ownedForm.Disposing || ownedForm.IsDisposed)
                        return;
                    if (currentFilteredText.Length > 0)
                    {
                        try
                        {
                            Clipboard.SetText(currentFilteredText);
                        }
                        catch (Exception ex)
                        {
                            LogError("Log", $"Failed to copy log to clipboard: {Describe(ex)}");
                        }
                    }
                };

                clearBtn.Click += (s, e) =>
                {
                    if (ownedForm.Disposing || ownedForm.IsDisposed || viewerBox.IsDisposed)
                        return;
                    try
                    {
                        lock (logLock)
                        {
                            if (logFilePath != null)
                                File.WriteAllText(logFilePath, string.Empty);
                        }
                        ReloadFromDisk();
                    }
                    catch { }
                };

                ReloadFromDisk();
                if (richLogBox != null && (richTextBoxUnavailable || lastRenderFailedOnRichTextBox))
                {
                    richTextBoxUnavailable = true;
                    RichTextBox brokenRtb = richLogBox;
                    Volatile.Write(ref richLogBox, null);
                    unownedLogBox = null;
                    DisposeRichTextBoxSilently(brokenRtb);

                    viewerBox = CreatePlainTextBox();
                    unownedLogBox = viewerBox;
                    RenderFilteredLog();
                }
                form.Controls.Add(viewerBox);
                unownedLogBox = null;
                form.Controls.Add(toolPanel);

                void CleanupViewerOwnership()
                {
                    var currentReg = registration;
                    if (currentReg != null)
                    {
                        Interlocked.CompareExchange(ref activeLogViewer, null, currentReg);
                        currentReg.ClearRichTextBox();
                    }
                    Volatile.Write(ref richLogBox, null);
                    // 即使异常 Dispose 导致 ownedForm.Events 暂时保留事件委托引用，也立即清空日志行与过滤文本缓存以便 GC 回收
                    cachedLines = Array.Empty<string>();
                    currentFilteredText = string.Empty;
                    // 若 Controls[0] (RichTextBox) 在 base.Dispose(true) 中抛异常，WinForms 会中断子控件遍历导致 toolPanel 泄漏，此处兜底释放；
                    // 仅在拥有句柄的 UI 线程上释放 UI 控件，避免跨线程 HWND 错误。
                    if (!toolPanel.IsDisposed)
                    {
                        bool canDisposeToolPanel = false;
                        try { canDisposeToolPanel = !toolPanel.InvokeRequired; } catch { }
                        if (canDisposeToolPanel)
                        {
                            try { toolPanel.Dispose(); } catch { }
                        }
                    }
                    DisposeFontOnce();
                }

                if (ownedForm is LogViewerForm viewerForm)
                {
                    viewerForm.AttachDisposeHooks(
                        ex =>
                        {
                            if (Volatile.Read(ref richLogBox) != null)
                                richTextBoxUnavailable = true;
                            LogError("Log", $"Log viewer dispose failed, latching plain TextBox fallback: {Describe(ex)}");
                        },
                        CleanupViewerOwnership,
                        () =>
                        {
                            if (Volatile.Read(ref richLogBox) is LogViewerRichTextBox logRtb)
                                logRtb.SuppressHandleDestroyRethrow = true;
                        });
                }

                ownedForm.FormClosed += (_, _) =>
                {
                    var currentReg = registration;
                    if (currentReg != null)
                        Interlocked.CompareExchange(ref activeLogViewer, null, currentReg);
                    if (ownedForm is not LogViewerForm)
                        DisposeFontOnce();
                };

                ownedForm.Disposed += (_, _) => CleanupViewerOwnership();

                // 先完成 Show()/Activate() 创建窗体顶层句柄，再通过单一不可变注册对象原子发布，
                // 并以 shutdownEpoch 双检兜底：若 Show() 期间并发触发了关停，直接在当前所属线程静默关闭，避免漏关新窗体
                ownedForm.Show();
                if (activateOnShow)
                    ownedForm.Activate();
                if (!ownedForm.Disposing && !ownedForm.IsDisposed)
                {
                    void CloseAfterConcurrentShutdown()
                    {
                        if (ownedForm is LogViewerForm concurrentViewerForm)
                            concurrentViewerForm.SuppressDisposeRethrowForShutdown();
                        SuppressRichTextBoxDestroyRethrow(ownedForm);
                        try { ownedForm.Close(); } catch { }
                        if (!ownedForm.IsDisposed)
                        {
                            try { ownedForm.Dispose(); } catch { }
                        }
                    }

                    if (Volatile.Read(ref shutdownEpoch) != openEpoch)
                    {
                        CloseAfterConcurrentShutdown();
                    }
                    else
                    {
                        var createdReg = new ActiveLogViewerRegistration(
                            ownedForm,
                            creatorThreadId,
                            Volatile.Read(ref richLogBox) as LogViewerRichTextBox);
                        registration = createdReg;
                        // Interlocked.Exchange 提供全内存屏障，确保与 CloseActiveLogViewerForShutdown 中的 Increment+Exchange 构成严格 Dekker 序
                        Interlocked.Exchange(ref activeLogViewer, createdReg);
                        if (Volatile.Read(ref shutdownEpoch) != openEpoch
                            && ReferenceEquals(Interlocked.CompareExchange(ref activeLogViewer, null, createdReg), createdReg))
                        {
                            CloseAfterConcurrentShutdown();
                        }
                    }
                }
                form = null;
                return ownedForm;
            }
            catch
            {
                if (richLogBox != null)
                {
                    richTextBoxUnavailable = true;
                    if (richLogBox is LogViewerRichTextBox logRtb)
                        logRtb.SuppressHandleDestroyRethrow = true;
                }
                var currentReg = registration;
                if (currentReg != null)
                    Interlocked.CompareExchange(ref activeLogViewer, null, currentReg);
                if (form is LogViewerForm failedViewerForm)
                    failedViewerForm.SuppressDisposeRethrowForShutdown();
                if (unownedLogBox is RichTextBox unownedRtb)
                    DisposeRichTextBoxSilently(unownedRtb);
                else
                    try { unownedLogBox?.Dispose(); } catch { }
                try { form?.Dispose(); } catch { }
                if (createdToolPanel != null && !createdToolPanel.IsDisposed)
                {
                    bool canDisposeToolPanel = false;
                    try { canDisposeToolPanel = !createdToolPanel.InvokeRequired; } catch { }
                    if (canDisposeToolPanel)
                    {
                        try { createdToolPanel.Dispose(); } catch { }
                    }
                }
                DisposeFontOnce();
                throw;
            }
        }
    }
}
