using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

using static OLock.Localization;
using static OLock.Logging;
using static OLock.Program;

namespace OLock
{
    // 检查更新与程序内一键更新窗口入口（单实例持窗）
    internal static class UpdateForm
    {
        private static UpdateWindow? activeWindow;

        internal static UpdateWindow? ActiveWindowForTest => activeWindow;
        internal static void SetActiveWindowForTest(UpdateWindow? window) => activeWindow = window;
        internal static Func<UpdateCheckResult?, UpdateWindow> windowFactoryForTest =
            prefetched => new UpdateWindow(prefetched);
        internal static Action<UpdateWindow> showWindowActionForTest = window =>
        {
            window.Show();
            window.Activate();
        };

        // 统一以 Program.lifecycleGate 下的 activeApplyCount 作为唯一真相源
        internal static bool IsApplyingUpdate => Program.IsApplyingUpdate;

        internal static void NotifyApplyStateChanged(bool applying)
            => Program.NotifyUpdateApplyStateChanged(applying);

        internal static void BringActiveWindowToFront()
        {
            if (activeWindow == null || activeWindow.IsDisposed)
                return;
            if (activeWindow.WindowState == FormWindowState.Minimized)
                activeWindow.WindowState = FormWindowState.Normal;
            activeWindow.Show();
            activeWindow.Activate();
            activeWindow.BringToFront();
        }

        internal static void ShowUpdateWindow(UpdateCheckResult? prefetched = null)
        {
            if (activeWindow != null && !activeWindow.IsDisposed)
            {
                if (prefetched != null)
                    activeWindow.ApplyPrefetchedIfIdle(prefetched);
                BringActiveWindowToFront();
                return;
            }

            UpdateWindow? window = null;
            try
            {
                window = windowFactoryForTest(prefetched);
                activeWindow = window;

                void ClearIfActive(object? _, EventArgs __)
                {
                    if (ReferenceEquals(activeWindow, window))
                        activeWindow = null;
                }

                window.FormClosed += ClearIfActive;
                window.Disposed += ClearIfActive;
                showWindowActionForTest(window);
            }
            catch
            {
                if (ReferenceEquals(activeWindow, window))
                    activeWindow = null;
                if (window != null)
                {
                    try { window.Dispose(); } catch { }
                }
                throw;
            }
        }
    }

    internal sealed class UpdateWindow : Form
    {
        private static readonly Color ColorSuccess = Color.FromArgb(0, 140, 0);
        private static readonly Color ColorHighlight = Color.FromArgb(0, 102, 204);
        private static readonly Color ColorError = Color.FromArgb(190, 0, 0);

        private const int StatusLabelTop = 66;
        private const int StatusLabelWidth = 488;
        private const int MinStatusLabelHeight = 36;
        private const int MaxStatusLabelHeight = 200;
        private const int BaseNotesHeaderTop = 108;
        private const int BaseNotesBoxTop = 128;
        private const int BaseProgressBarTop = 272;
        private const int BaseProgressLabelTop = 293;
        private const int BaseButtonsTop = 320;
        private const int BaseClientHeight = 362;

        private readonly Label currentVerLabel = new Label();
        private readonly Label latestVerLabel = new Label();
        private readonly Button recheckOrCancelButton = new Button { UseMnemonic = false };
        private readonly Label statusLabel = new Label { UseMnemonic = false };
        private readonly Label notesHeaderLabel = new Label();
        private readonly TextBox notesBox = new TextBox();
        private readonly ProgressBar progressBar = new ProgressBar();
        private readonly Label progressLabel = new Label();
        private readonly Button installButton = new Button { UseMnemonic = false };
        private readonly Button openPageButton = new Button { UseMnemonic = false };
        private readonly Button closeButton = new Button { UseMnemonic = false };

        private UpdateCheckResult? currentResult;
        private CancellationTokenSource? checkCts;
        private CancellationTokenSource? downloadCts;
        private readonly SynchronizationContext? uiContext;
        private readonly object applyGate = new object();
        private readonly bool activateOnShow;
        private bool isCheckingUpdate;
        private bool isDownloading;
        private bool isApplyingUpdate;
        private bool cancelRequested;
        private bool isDisposed;

        protected override bool ShowWithoutActivation => !activateOnShow;

        public UpdateWindow(UpdateCheckResult? prefetched)
            : this(prefetched, activateOnShow: true)
        {
        }

        internal UpdateWindow(UpdateCheckResult? prefetched, bool activateOnShow)
        {
            currentResult = prefetched;
            uiContext = SynchronizationContext.Current;
            this.activateOnShow = activateOnShow;

            Text = $"{Tr("update_title")} - {APP_NAME} {AppVersion}";
            ClientSize = new Size(520, 362);
            StartPosition = FormStartPosition.CenterScreen;
            MinimizeBox = false;
            MaximizeBox = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;

            string variant = UpdateService.GetCurrentPackageVariant();

            currentVerLabel.Location = new Point(16, 16);
            currentVerLabel.Size = new Size(368, 20);
            currentVerLabel.Text = Tr("update_current_version", AppVersion, variant);

            latestVerLabel.Location = new Point(16, 40);
            latestVerLabel.Size = new Size(368, 20);
            latestVerLabel.Text = Tr("update_latest_version", "—");

            recheckOrCancelButton.Location = new Point(394, 14);
            recheckOrCancelButton.Size = new Size(110, 28);
            recheckOrCancelButton.Text = Tr("update_btn_recheck");
            recheckOrCancelButton.Click += (_, _) => OnRecheckOrCancelClicked();

            statusLabel.Location = new Point(16, StatusLabelTop);
            statusLabel.Size = new Size(StatusLabelWidth, MinStatusLabelHeight);
            statusLabel.TextChanged += (_, _) => AdjustLayoutForStatusLabel();
            statusLabel.Text = Tr("update_checking");

            notesHeaderLabel.Location = new Point(16, BaseNotesHeaderTop);
            notesHeaderLabel.Size = new Size(300, 18);
            notesHeaderLabel.Text = Tr("update_notes_label");

            notesBox.Location = new Point(16, BaseNotesBoxTop);
            notesBox.Size = new Size(488, 136);
            notesBox.Multiline = true;
            notesBox.ReadOnly = true;
            notesBox.ScrollBars = ScrollBars.Vertical;
            notesBox.WordWrap = true;
            notesBox.BackColor = SystemColors.Window;

            progressBar.Location = new Point(16, BaseProgressBarTop);
            progressBar.Size = new Size(488, 18);
            progressBar.Minimum = 0;
            progressBar.Maximum = 100;
            progressBar.Visible = false;

            progressLabel.Location = new Point(16, BaseProgressLabelTop);
            progressLabel.Size = new Size(488, 18);
            progressLabel.ForeColor = SystemColors.GrayText;
            progressLabel.Visible = false;

            installButton.Location = new Point(16, BaseButtonsTop);
            installButton.Size = new Size(148, 28);
            installButton.Text = Tr("update_btn_install");
            installButton.Enabled = false;
            installButton.Click += async (_, _) => await StartDownloadAndInstallAsync();

            openPageButton.Location = new Point(292, BaseButtonsTop);
            openPageButton.Size = new Size(106, 28);
            openPageButton.Text = Tr("update_btn_open_page");
            openPageButton.Click += (_, _) => OpenReleasePage();

            closeButton.Location = new Point(406, BaseButtonsTop);
            closeButton.Size = new Size(98, 28);
            closeButton.Text = Tr("update_btn_close");
            closeButton.Click += (_, _) => Close();

            Controls.Add(currentVerLabel);
            Controls.Add(latestVerLabel);
            Controls.Add(recheckOrCancelButton);
            Controls.Add(statusLabel);
            Controls.Add(notesHeaderLabel);
            Controls.Add(notesBox);
            Controls.Add(progressBar);
            Controls.Add(progressLabel);
            Controls.Add(installButton);
            Controls.Add(openPageButton);
            Controls.Add(closeButton);

            AdjustLayoutForStatusLabel();

            Shown += async (_, _) =>
            {
                if (currentResult != null && currentResult.Status == UpdateCheckStatus.UpdateAvailable)
                    RenderCheckResult(currentResult);
                else
                    await RunCheckAsync();
            };
        }

        private void AdjustLayoutForStatusLabel()
        {
            string text = statusLabel.Text ?? string.Empty;
            int measuredHeight = MinStatusLabelHeight;
            if (text.Length > 0)
            {
                Size measured = TextRenderer.MeasureText(
                    text,
                    statusLabel.Font,
                    new Size(StatusLabelWidth, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
                measuredHeight = measured.Height + 6;
            }

            int statusHeight = Math.Clamp(measuredHeight, MinStatusLabelHeight, MaxStatusLabelHeight);
            int extra = statusHeight - MinStatusLabelHeight;

            if (statusLabel.Width != StatusLabelWidth || statusLabel.Height != statusHeight)
                statusLabel.Size = new Size(StatusLabelWidth, statusHeight);

            notesHeaderLabel.Location = new Point(16, BaseNotesHeaderTop + extra);
            notesBox.Location = new Point(16, BaseNotesBoxTop + extra);
            progressBar.Location = new Point(16, BaseProgressBarTop + extra);
            progressLabel.Location = new Point(16, BaseProgressLabelTop + extra);
            installButton.Location = new Point(16, BaseButtonsTop + extra);
            openPageButton.Location = new Point(292, BaseButtonsTop + extra);
            closeButton.Location = new Point(406, BaseButtonsTop + extra);

            int targetClientHeight = BaseClientHeight + extra;
            if (ClientSize.Height != targetClientHeight)
                ClientSize = new Size(520, targetClientHeight);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            CancellationTokenSource? checkToCancel;
            CancellationTokenSource? downloadToCancel;
            lock (applyGate)
            {
                // 进入不可逆替换重启阶段后拦截用户手动关闭 ([X] / Alt+F4)，允许 Application.Exit() 正常收尾
                if (isApplyingUpdate && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    return;
                }
                cancelRequested = true;
                checkToCancel = checkCts;
                downloadToCancel = downloadCts;
            }
            try { checkToCancel?.Cancel(); } catch { }
            try { downloadToCancel?.Cancel(); } catch { }
            base.OnFormClosing(e);
        }

        internal void ApplyPrefetchedIfIdle(UpdateCheckResult result)
        {
            if (isCheckingUpdate || isDownloading)
                return;
            currentResult = result;
            RenderCheckResult(result);
        }

        private void OnRecheckOrCancelClicked()
        {
            if (isDownloading)
            {
                CancellationTokenSource? downloadToCancel;
                lock (applyGate)
                {
                    if (isApplyingUpdate)
                        return;
                    cancelRequested = true;
                    downloadToCancel = downloadCts;
                }
                try { downloadToCancel?.Cancel(); } catch { }
                recheckOrCancelButton.Enabled = false;
                return;
            }
            if (!isCheckingUpdate)
            {
                _ = RunCheckAsync();
            }
        }

        private async Task RunCheckAsync()
        {
            if (isCheckingUpdate || isDownloading)
                return;

            CancellationTokenSource candidateCts = new CancellationTokenSource();
            CancellationTokenSource newCheckCts;
            CancellationTokenSource? oldCheckCts;
            lock (applyGate)
            {
                if (isDisposed)
                {
                    candidateCts.Dispose();
                    return;
                }
                oldCheckCts = checkCts;
                newCheckCts = candidateCts;
                checkCts = newCheckCts;
            }

            try
            {
                try { oldCheckCts?.Dispose(); } catch { }

                isCheckingUpdate = true;
                recheckOrCancelButton.Enabled = false;
                installButton.Enabled = false;
                progressBar.Visible = false;
                progressLabel.Visible = false;
                statusLabel.ForeColor = SystemColors.ControlText;
                statusLabel.Text = Tr("update_checking");

                var checkExecutor = checkExecutorForTest ?? UpdateService.CheckForUpdateAsync;
                var result = await checkExecutor(newCheckCts.Token);
                if (IsDisposed) return;

                currentResult = result;
                TrayUI.SetCachedAvailableUpdate(result);
                RenderCheckResult(result);
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed)
                {
                    if (UpdateService.PendingManualRecovery)
                    {
                        statusLabel.ForeColor = ColorError;
                        statusLabel.Text = Tr("update_manual_recovery_locked");
                    }
                    else
                    {
                        statusLabel.ForeColor = SystemColors.ControlText;
                        statusLabel.Text = Tr("update_failed", "Cancelled.");
                    }
                    installButton.Enabled = false;
                }
            }
            catch (Exception ex)
            {
                LogError("Update", $"Update check failed unexpectedly in UpdateWindow: {Describe(ex)}");
                if (!IsDisposed)
                {
                    statusLabel.ForeColor = ColorError;
                    statusLabel.Text = UpdateService.PendingManualRecovery
                        ? Tr("update_manual_recovery_locked")
                        : Tr("update_failed", ex.Message);
                    installButton.Enabled = false;
                }
                if (ContainsFileNotFoundException(ex))
                {
                    ScheduleRuntimeRefreshRestart($"update check {ex.GetType().Name}", allowDirectFallbackWhenNoUiContext: false);
                }
            }
            finally
            {
                isCheckingUpdate = false;
                if (!IsDisposed)
                {
                    recheckOrCancelButton.Enabled = true;
                }
            }
        }

        private void RenderCheckResult(UpdateCheckResult result)
        {
            latestVerLabel.Text = string.IsNullOrEmpty(result.LatestVersion)
                ? Tr("update_latest_version", "—")
                : Tr("update_latest_version", $"v{result.LatestVersion}");

            string normalizedNotes = string.IsNullOrWhiteSpace(result.ReleaseNotes)
                ? Tr("update_notes_empty")
                : result.ReleaseNotes.Replace("\r\n", "\n").Replace("\n", Environment.NewLine).Trim();
            notesBox.Text = normalizedNotes;
            notesBox.SelectionStart = 0;
            notesBox.SelectionLength = 0;

            // 优先展示手动恢复锁定提示：即使远端检查返回 UpToDate 或 Failed，也不能用绿色"已是最新"掩盖本地 .old 备份待恢复状态
            if (UpdateService.PendingManualRecovery)
            {
                statusLabel.ForeColor = ColorError;
                statusLabel.Text = Tr("update_manual_recovery_locked");
                installButton.Enabled = false;
                return;
            }

            switch (result.Status)
            {
                case UpdateCheckStatus.UpToDate:
                    statusLabel.ForeColor = ColorSuccess;
                    statusLabel.Text = Tr("update_up_to_date");
                    installButton.Enabled = false;
                    break;

                case UpdateCheckStatus.UpdateAvailable:
                    bool canAutoInstall = !string.IsNullOrWhiteSpace(result.DownloadUrl);
                    statusLabel.ForeColor = ColorHighlight;
                    statusLabel.Text = canAutoInstall
                        ? Tr("update_available", result.LatestVersion, result.AssetName ?? result.PackageVariant)
                        : Tr("update_available_no_asset", result.LatestVersion);
                    installButton.Enabled = canAutoInstall;
                    break;

                case UpdateCheckStatus.Failed:
                default:
                    statusLabel.ForeColor = ColorError;
                    statusLabel.Text = Tr("update_failed", result.ErrorMessage ?? "Unknown error");
                    installButton.Enabled = false;
                    break;
            }
        }

        internal bool IsApplyingForTest
        {
            get { lock (applyGate) return isApplyingUpdate; }
        }

        internal bool CancelRequestedForTest
        {
            get { lock (applyGate) return cancelRequested; }
        }

        internal bool InstallButtonEnabledForTest => installButton.Enabled;
        internal bool RecheckOrCancelButtonEnabledForTest => recheckOrCancelButton.Enabled;
        internal bool CloseButtonEnabledForTest => closeButton.Enabled;
        internal bool OpenPageButtonEnabledForTest => openPageButton.Enabled;
        internal bool IsDownloadingForTest => isDownloading;
        internal bool IsCheckingUpdateForTest => isCheckingUpdate;
        internal Label StatusLabelForTest => statusLabel;
        internal string StatusLabelTextForTest => statusLabel.Text;
        internal Color StatusLabelForeColorForTest => statusLabel.ForeColor;
        internal Size StatusLabelSizeForTest => statusLabel.Size;
        internal int StatusLabelBottomForTest => statusLabel.Bottom;
        internal int NotesHeaderTopForTest => notesHeaderLabel.Top;
        internal Func<CancellationToken, Task<UpdateCheckResult>>? checkExecutorForTest;
        internal Func<UpdateCheckResult, IProgress<UpdateDownloadProgress>?, CancellationToken, Func<bool>?, Task>? installExecutorForTest;

        internal bool TryEnterApplyPhaseForTest() => TryEnterApplyPhaseCore();
        internal void ExitApplyPhaseForTest() => SetApplyingState(false);
        internal void SimulateCancelClickForTest() => OnRecheckOrCancelClicked();
        internal void RenderCheckResultForTest(UpdateCheckResult result) => RenderCheckResult(result);
        internal Task RunCheckForTestAsync() => RunCheckAsync();
        internal Task RunInstallForTestAsync() => StartDownloadAndInstallAsync();

        private void SetApplyingState(bool applying)
        {
            // 严格遵守单一锁顺序 applyGate -> Program.lifecycleGate，杜绝跨锁计数乱序导致 IsApplyingUpdate 永久滞留
            lock (applyGate)
            {
                if (applying)
                {
                    if (isDisposed || cancelRequested)
                        return;
                    if (!isApplyingUpdate)
                    {
                        if (!TryEnterUpdateApplyPhase())
                            return;
                        isApplyingUpdate = true;
                    }
                }
                else if (isApplyingUpdate)
                {
                    // 注意：退出应用阶段或销毁窗口时绝不清零 cancelRequested，避免关闭窗口后放行迟到的后台替换线程
                    isApplyingUpdate = false;
                    ExitUpdateApplyPhase();
                }
            }
        }

        private bool TryEnterApplyPhaseCore()
        {
            lock (applyGate)
            {
                if (isDisposed || cancelRequested || (downloadCts != null && downloadCts.IsCancellationRequested))
                    return false;
                if (!isApplyingUpdate)
                {
                    if (!TryEnterUpdateApplyPhase())
                        return false;
                    isApplyingUpdate = true;
                }
            }

            void LockUiForApply()
            {
                bool stillApplying;
                lock (applyGate)
                    stillApplying = isApplyingUpdate && !isDisposed;
                if (IsDisposed || !stillApplying)
                    return;
                recheckOrCancelButton.Enabled = false;
                openPageButton.Enabled = false;
                closeButton.Enabled = false;
                progressBar.Style = ProgressBarStyle.Marquee;
                statusLabel.ForeColor = SystemColors.ControlText;
                statusLabel.Text = Tr("update_applying");
            }

            if (uiContext != null)
            {
                try
                {
                    uiContext.Post(_ => LockUiForApply(), null);
                }
                catch (Exception ex)
                {
                    LogError("Update", $"Failed to dispatch apply UI lock to UI context: {Describe(ex)}");
                }
            }
            else if (IsHandleCreated)
            {
                try
                {
                    BeginInvoke((Action)LockUiForApply);
                }
                catch (Exception ex)
                {
                    LogError("Update", $"Failed to invoke apply UI lock on window handle: {Describe(ex)}");
                }
            }

            return true;
        }

        private async Task StartDownloadAndInstallAsync()
        {
            if (currentResult == null || string.IsNullOrWhiteSpace(currentResult.DownloadUrl) || isDownloading || UpdateService.PendingManualRecovery)
                return;

            CancellationTokenSource candidateCts = new CancellationTokenSource();
            CancellationTokenSource newDownloadCts;
            CancellationTokenSource? oldDownloadCts;
            bool ownsUpdateActivity = false;
            lock (applyGate)
            {
                if (isDisposed || !TryBeginUpdateActivity())
                {
                    candidateCts.Dispose();
                    return;
                }
                ownsUpdateActivity = true;
                // 仅在显式发起新一轮下载时复位 cancelRequested
                cancelRequested = false;
                oldDownloadCts = downloadCts;
                newDownloadCts = candidateCts;
                downloadCts = newDownloadCts;
            }

            void ReleaseUpdateActivityOnce()
            {
                if (!ownsUpdateActivity)
                    return;
                ownsUpdateActivity = false;
                EndUpdateActivity();
            }

            // TryBeginUpdateActivity 成功后立即进入 try/finally，避免任何 UI 属性写入抛错导致 activeUpdateCount 永久泄漏
            try
            {
                try { oldDownloadCts?.Dispose(); } catch { }

                isDownloading = true;
                SetApplyingState(false);

                installButton.Enabled = false;
                closeButton.Enabled = false;
                recheckOrCancelButton.Text = Tr("update_btn_cancel");
                recheckOrCancelButton.Enabled = true;

                progressBar.Style = ProgressBarStyle.Blocks;
                progressBar.Value = 0;
                progressBar.Visible = true;
                progressLabel.Text = "";
                progressLabel.Visible = true;

                statusLabel.ForeColor = SystemColors.ControlText;
                statusLabel.Text = Tr("update_downloading", currentResult.AssetName ?? "update.zip", "0%");

                var progress = new Progress<UpdateDownloadProgress>(OnDownloadProgress);

                var executor = installExecutorForTest ?? UpdateService.DownloadAndApplyUpdateAsync;
                await executor(currentResult, progress, newDownloadCts.Token, TryEnterApplyPhaseCore);
            }
            catch (OperationCanceledException)
            {
                SetApplyingState(false);
                ReleaseUpdateActivityOnce();
                if (!IsDisposed)
                {
                    statusLabel.ForeColor = SystemColors.ControlText;
                    statusLabel.Text = Tr("update_cancelled");
                    ResetButtonsAfterDownload(canRetryInstall: true);
                }
            }
            catch (Exception ex)
            {
                SetApplyingState(false);
                ReleaseUpdateActivityOnce();
                LogError("Update", $"Failed to download/apply update: {Describe(ex)}");
                if (!IsDisposed)
                {
                    statusLabel.ForeColor = ColorError;
                    statusLabel.Text = Tr("update_apply_failed", ex.Message);
                    ResetButtonsAfterDownload(canRetryInstall: !UpdateService.PendingManualRecovery);
                }
                if (ContainsFileNotFoundException(ex))
                {
                    ScheduleRuntimeRefreshRestart($"update {ex.GetType().Name}");
                }
            }
            finally
            {
                SetApplyingState(false);
                ReleaseUpdateActivityOnce();
                isDownloading = false;
            }
        }

        private void OnDownloadProgress(UpdateDownloadProgress p)
        {
            if (IsDisposed || !isDownloading)
                return;

            string assetLabel = currentResult?.AssetName ?? "update.zip";
            if (p.TotalBytes > 0)
            {
                int pct = p.Percentage;
                if (p.BytesReceived >= p.TotalBytes)
                {
                    progressBar.Style = ProgressBarStyle.Marquee;
                    statusLabel.Text = Tr("update_applying");
                    progressLabel.Text = $"{FormatBytes(p.BytesReceived)} / {FormatBytes(p.TotalBytes)} (100%)";
                }
                else
                {
                    if (progressBar.Style != ProgressBarStyle.Blocks)
                        progressBar.Style = ProgressBarStyle.Blocks;
                    progressBar.Value = Math.Clamp(pct, 0, 100);
                    string detail = $"{FormatBytes(p.BytesReceived)} / {FormatBytes(p.TotalBytes)} ({pct}%)";
                    statusLabel.Text = Tr("update_downloading", assetLabel, $"{pct}%");
                    progressLabel.Text = detail;
                }
            }
            else
            {
                if (progressBar.Style != ProgressBarStyle.Marquee)
                    progressBar.Style = ProgressBarStyle.Marquee;
                string detail = FormatBytes(p.BytesReceived);
                statusLabel.Text = Tr("update_downloading", assetLabel, detail);
                progressLabel.Text = detail;
            }
        }

        private void ResetButtonsAfterDownload(bool canRetryInstall)
        {
            isDownloading = false;
            progressBar.Style = ProgressBarStyle.Blocks;
            progressBar.Visible = false;
            progressLabel.Visible = false;
            recheckOrCancelButton.Text = Tr("update_btn_recheck");
            recheckOrCancelButton.Enabled = true;
            openPageButton.Enabled = true;
            closeButton.Enabled = true;
            installButton.Enabled = canRetryInstall && !UpdateService.PendingManualRecovery && !string.IsNullOrWhiteSpace(currentResult?.DownloadUrl);
        }

        private void OpenReleasePage()
        {
            string url = currentResult?.HtmlUrl ?? UpdateService.ReleasesPageUrl;
            if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                url = UpdateService.ReleasesPageUrl;

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                LogError("Update", $"Failed to open release page: {Describe(ex)}");
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024L)
                return $"{bytes / (1024.0 * 1024.0):F2} MB";
            if (bytes >= 1024L)
                return $"{bytes / 1024.0:F1} KB";
            return $"{bytes} B";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                CancellationTokenSource? checkToDispose;
                CancellationTokenSource? downloadToDispose;

                lock (applyGate)
                {
                    isDisposed = true;
                    cancelRequested = true;
                    if (isApplyingUpdate)
                    {
                        isApplyingUpdate = false;
                        ExitUpdateApplyPhase();
                    }
                    checkToDispose = checkCts;
                    checkCts = null;
                    downloadToDispose = downloadCts;
                    downloadCts = null;
                }

                try { checkToDispose?.Cancel(); } catch { }
                try { checkToDispose?.Dispose(); } catch { }
                try { downloadToDispose?.Cancel(); } catch { }
                try { downloadToDispose?.Dispose(); } catch { }
            }
            base.Dispose(disposing);
        }
    }
}
