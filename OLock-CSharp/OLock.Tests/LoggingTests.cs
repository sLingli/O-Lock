using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using OLock;

namespace OLock.Tests
{
    // 日志过期清理的行过滤逻辑测试
    [Collection("GlobalState")]
    public class LoggingTests
    {
        private static string RecentStamp(int secondsOffset = 0)
            => DateTime.Now.AddSeconds(secondsOffset).ToString("yyyy-MM-dd HH:mm:ss");

        [Fact]
        public void FilterLines_DropsEntriesOlderThanCutoff()
        {
            string[] lines =
            {
                "[2026-09-01 08:00:00] INFO: Old log",
                "[2026-09-13 10:00:00] INFO: New log",
                "[2026-09-10 00:00:00] ERROR: Exactly on boundary"
            };
            var kept = Logging.FilterLines(lines, new DateTime(2026, 9, 10, 0, 0, 0));

            Assert.Equal(2, kept.Count);
            Assert.DoesNotContain(kept, l => l.Contains("Old log"));
            Assert.Contains(kept, l => l.Contains("New log"));
            Assert.Contains(kept, l => l.Contains("Exactly on boundary")); // 等于 cutoff 不算过期
        }

        [Fact]
        public void FilterLines_KeepsUnparseableLines()
        {
            string[] lines = { "Truncated log fragment from rotation", "[not-a-date] INFO: x" };
            var kept = Logging.FilterLines(lines, DateTime.Now);

            Assert.Equal(2, kept.Count); // 解析不出时间戳的行保守保留
        }

        [Fact]
        public void FilterLines_AllExpired_ReturnsEmpty()
        {
            string[] lines = { "[2020-01-01 00:00:00] INFO: a", "[2020-01-02 00:00:00] INFO: b" };
            var kept = Logging.FilterLines(lines, DateTime.Now);

            Assert.Empty(kept);
        }

        [Fact]
        public void FilterLines_MultiLineStackTraces_FollowParentTimestampDecision()
        {
            string[] lines =
            {
                "Orphan rotation fragment at file head",
                "[2026-09-01 08:00:00] ERROR: [App] Expired boom: System.InvalidOperationException: old",
                "   at OLock.OldClass.OldMethod() in OldClass.cs:42",
                "   at OLock.Program.Main() (Program.cs:10)",
                "[2026-09-13 10:00:00] ERROR: [App] Fresh boom: System.IO.IOException: new",
                "   at OLock.NewClass.NewMethod() in NewClass.cs:99",
                "   at OLock.Program.TickCoreAsync() (Program.cs:420)"
            };

            var kept = Logging.FilterLines(lines, new DateTime(2026, 9, 10, 0, 0, 0));

            Assert.Equal(4, kept.Count);
            Assert.Contains(kept, l => l.Contains("Orphan rotation fragment at file head"));
            Assert.DoesNotContain(kept, l => l.Contains("Expired boom"));
            Assert.DoesNotContain(kept, l => l.Contains("OldMethod"));
            Assert.DoesNotContain(kept, l => l.Contains("Program.Main"));
            Assert.Contains(kept, l => l.Contains("Fresh boom"));
            Assert.Contains(kept, l => l.Contains("NewMethod"));
            Assert.Contains(kept, l => l.Contains("TickCoreAsync"));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-5)]
        public void CleanupExpiredEntries_WithNonPositiveRetentionDays_ClampsToDefaultAndKeepsRecentLogs(int invalidRetentionDays)
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_cleanup_invalid_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevPath = Logging.SwapLogFilePath(tempLog);
            try
            {
                string expiredStamp = DateTime.Now.AddDays(-20).ToString("yyyy-MM-dd HH:mm:ss");
                string twoDaysAgoStamp = DateTime.Now.AddDays(-2).ToString("yyyy-MM-dd HH:mm:ss");
                string freshStamp = RecentStamp(-5);

                File.WriteAllLines(tempLog, new[]
                {
                    $"[{expiredStamp}] INFO: [Test] Expired 20d entry",
                    $"[{twoDaysAgoStamp}] INFO: [Test] Recent 2d entry",
                    $"[{freshStamp}] ERROR: [Test] Fresh entry"
                });

                Program.config = new AppConfig { LogRetentionDays = invalidRetentionDays };
                Logging.CleanupExpiredEntries();

                string[] finalLines = Logging.ReadLogSnapshotLines();
                Assert.DoesNotContain(finalLines, l => l.Contains("Expired 20d entry"));
                Assert.Contains(finalLines, l => l.Contains("Recent 2d entry"));
                Assert.Contains(finalLines, l => l.Contains("Fresh entry"));
            }
            finally
            {
                Logging.SwapLogFilePath(prevPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void CleanupExpiredEntries_WithOversizedRetentionDays_ClampsToMaxWithoutThrowing()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_cleanup_max_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevPath = Logging.SwapLogFilePath(tempLog);
            try
            {
                string veryOldStamp = DateTime.Now.AddDays(-400).ToString("yyyy-MM-dd HH:mm:ss");
                string keptStamp = DateTime.Now.AddDays(-20).ToString("yyyy-MM-dd HH:mm:ss");

                File.WriteAllLines(tempLog, new[]
                {
                    $"[{veryOldStamp}] INFO: [Test] Expired 400d entry",
                    $"[{keptStamp}] INFO: [Test] Retained 20d entry"
                });

                Program.config = new AppConfig { LogRetentionDays = 999999 };
                Logging.CleanupExpiredEntries();

                string[] finalLines = Logging.ReadLogSnapshotLines();
                Assert.DoesNotContain(finalLines, l => l.Contains("Expired 400d entry"));
                Assert.Contains(finalLines, l => l.Contains("Retained 20d entry"));
            }
            finally
            {
                Logging.SwapLogFilePath(prevPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Theory]
        [InlineData("[2026-09-23 11:07:50] INFO: [Monitor] Phone online", "Info")]
        [InlineData("[2026-09-23 11:07:58] ERROR: [Network] Call failed (TcpConnectionChecker.cs:108)", "Error")]
        [InlineData("[2026-09-23 11:07:47] DEBUG: [Network] Check: 87 lines", "Debug")]
        [InlineData("[2026-09-23 11:07:59] WARN: Unknown level", "Unknown")]
        [InlineData("Truncated log fragment from rotation", "Unknown")]
        [InlineData("", "Unknown")]
        public void ParseLevel_ClassifiesLogLines(string line, string expected)
        {
            // 用字符串断言避免 public 测试方法暴露 internal 枚举类型 (CS0051)
            Assert.Equal(expected, Logging.ParseLevel(line).ToString());
        }

        [Fact]
        public async Task ConcurrentWriteCleanupAndSnapshotRead_IsThreadSafe()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_log_concurrency_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevPath = Logging.SwapLogFilePath(tempLog);
            try
            {
                Program.config = AppConfig.CreateDefault();
                File.WriteAllLines(tempLog, new[]
                {
                    "[2020-01-01 00:00:00] INFO: [Test] Expired entry",
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] INFO: [Test] Fresh entry"
                });

                var tasks = new List<Task>
                {
                    Task.Run(() =>
                    {
                        for (int i = 0; i < 40; i++)
                            Logging.LogInfo("Test", $"concurrent-write-{i}");
                    }),
                    Task.Run(() =>
                    {
                        for (int i = 0; i < 15; i++)
                            Logging.CleanupExpiredEntries();
                    }),
                    Task.Run(() =>
                    {
                        for (int i = 0; i < 30; i++)
                            _ = Logging.ReadLogSnapshotLines();
                    })
                };

                await Task.WhenAll(tasks);

                string[] finalLines = Logging.ReadLogSnapshotLines();
                Assert.DoesNotContain(finalLines, l => l.Contains("Expired entry"));
                Assert.Contains(finalLines, l => l.Contains("Fresh entry"));
                Assert.Contains(finalLines, l => l.Contains("concurrent-write-39"));
            }
            finally
            {
                Logging.SwapLogFilePath(prevPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_EnforcesSingleInstanceAndDisposesFontOnDisposed()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_single_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                File.WriteAllLines(tempLog, new[]
                {
                    $"[{RecentStamp(-10)}] INFO: [App] Hello viewer",
                    $"[{RecentStamp(-5)}] ERROR: [App] Sample error"
                });

                Form first = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Same(first, Logging.ActiveLogViewerForTest);
                Assert.NotNull(capturedFont);

                var rtb = first.Controls.OfType<RichTextBox>().SingleOrDefault();
                Assert.NotNull(rtb);
                Assert.Contains("Hello viewer", rtb!.Text);
                Assert.Contains("Sample error", rtb.Text);

                // 二次调用复用同一单实例窗口，且最小化时恢复正常态
                first.WindowState = FormWindowState.Minimized;
                Form second = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Same(first, second);
                Assert.Equal(FormWindowState.Normal, first.WindowState);

                // 直接 Dispose()（不走 FormClosed）也必须释放 logFont 并清空单实例句柄
                first.Dispose();
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenRuntimeUnhealthy_SkipsRichTextBoxAndUsesFunctionalTextBoxFallback()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_fallback_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            int rtbFactoryCalls = 0;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Logging.richTextBoxFactory = () => { rtbFactoryCalls++; return new RichTextBox(); };
                File.WriteAllLines(tempLog, new[]
                {
                    $"[{RecentStamp(-15)}] DEBUG: [Monitor] Debug line",
                    $"[{RecentStamp(-10)}] INFO: [Monitor] Info line alpha",
                    $"[{RecentStamp(-5)}] ERROR: [App] Error line beta"
                });

                using Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);

                // 运行时不健康时根本不得触碰 RichTextBox 构造函数
                Assert.Equal(0, rtbFactoryCalls);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.Empty(viewer.Controls.OfType<RichTextBox>());

                var plainBox = viewer.Controls.OfType<TextBox>().Single();
                Assert.True(plainBox.Multiline);
                Assert.True(plainBox.ReadOnly);
                Assert.False(plainBox.WordWrap);
                Assert.Equal(ScrollBars.Both, plainBox.ScrollBars);
                Assert.Equal(0, plainBox.MaxLength);
                Assert.Contains("Debug line", plainBox.Text);
                Assert.Contains("Info line alpha", plainBox.Text);
                Assert.Contains("Error line beta", plainBox.Text);

                // 验证降级模式下级别过滤与关键字搜索仍正常工作
                var toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                var levelCombo = toolPanel.Controls.OfType<ComboBox>().Single();
                var searchBox = toolPanel.Controls.OfType<TextBox>().Single();

                levelCombo.SelectedIndex = 2; // 仅 ERROR
                Assert.DoesNotContain("Info line alpha", plainBox.Text);
                Assert.Contains("Error line beta", plainBox.Text);

                levelCombo.SelectedIndex = 0; // 全部
                searchBox.Text = "alpha";
                Assert.Contains("Info line alpha", plainBox.Text);
                Assert.DoesNotContain("Error line beta", plainBox.Text);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenRichTextBoxThrows_LatchesUnavailableToPreventSecondClickCrash()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_latch_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            int rtbFactoryCalls = 0;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.richTextBoxFactory = () =>
                {
                    rtbFactoryCalls++;
                    throw new FileNotFoundException("Could not load file or assembly", "System.Diagnostics.FileVersionInfo");
                };
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] Latch test" });

                // 首次点击：RichTextBox 抛 FileNotFoundException -> 降级为 TextBox 并锁定标志
                using (Form first = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0))
                {
                    Assert.Equal(1, rtbFactoryCalls);
                    Assert.True(Logging.RichTextBoxUnavailableForTest);
                    var plainBox = first.Controls.OfType<TextBox>().Single();
                    Assert.Contains("Latch test", plainBox.Text);
                }

                // 关闭后二次点击：必须直走 TextBox，绝不再调用 RichTextBox 构造函数（避免命中 s_moduleHandle 缓存导致关窗崩在 Encoding.CodePages）
                using (Form second = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0))
                {
                    Assert.Equal(1, rtbFactoryCalls);
                    var plainBox = second.Controls.OfType<TextBox>().Single();
                    Assert.Contains("Latch test", plainBox.Text);
                }
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenConstructionThrows_DisposesFontAndLeavesNoActiveViewer()
        {
            var prevConfig = Program.config;
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.plainTextBoxFactory = () => throw new InvalidOperationException("simulated control construction failure");

                Assert.Throws<InvalidOperationException>(() =>
                    Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0));

                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.NotNull(capturedFont);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Program.config = prevConfig;
            }
        }

        [Fact]
        public void ShowLogViewer_PlainTextBoxFallback_HandlesLargeLogAndSearchFilterWithoutTruncation()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_large_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;

                // 构造约 420KB 日志（高于 TextBox 默认 32KB/64KB 上限，低于 Logging.Write 的 500KB 轮转阈值）
                string paddingStamp = RecentStamp(-3600);
                string tailStamp = RecentStamp(-5);
                var lines = new List<string>(3700);
                for (int i = 0; i < 3600; i++)
                    lines.Add($"[{paddingStamp}] INFO: [Monitor] Padding entry #{i:D4} " + new string('A', 64));
                lines.Add($"[{tailStamp}] ERROR: [App] Tail sentinel marker beyond 400KB");
                File.WriteAllLines(tempLog, lines);
                long fileLen = new FileInfo(tempLog).Length;
                Assert.InRange(fileLen, 400 * 1024, 495 * 1024);

                using Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                var plainBox = viewer.Controls.OfType<TextBox>().Single();

                // 超过 400KB 日志不得被默认 32KB/64KB 上限截断，首行与尾部 ERROR 均须完整可见
                Assert.True(plainBox.Text.Length > 400 * 1024);
                Assert.Contains("Padding entry #0000", plainBox.Text);
                Assert.Contains("Tail sentinel marker beyond 400KB", plainBox.Text);

                var toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                var levelCombo = toolPanel.Controls.OfType<ComboBox>().Single();
                var searchBox = toolPanel.Controls.OfType<TextBox>().Single();
                var clearBtn = toolPanel.Controls.OfType<Button>().Last();

                // 模拟快速连续输入搜索与级别切换
                searchBox.Text = "Tail";
                searchBox.Text = "Tail sentinel";
                Assert.Contains("Tail sentinel marker beyond 400KB", plainBox.Text);
                Assert.DoesNotContain("Padding entry #0000", plainBox.Text);

                searchBox.Text = "";
                levelCombo.SelectedIndex = 2; // 仅 ERROR
                Assert.Contains("Tail sentinel marker beyond 400KB", plainBox.Text);
                Assert.DoesNotContain("Padding entry #0000", plainBox.Text);

                // 清空按钮可清空磁盘并刷新显示
                levelCombo.SelectedIndex = 0;
                clearBtn.PerformClick();
                Assert.Equal(0, new FileInfo(tempLog).Length);
                Assert.DoesNotContain("Tail sentinel marker beyond 400KB", plainBox.Text);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenShowAndDisposeThrowOnRichTextBox_StillDisposesFontAndLatchesFallback()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_show_throw_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            int rtbCalls = 0;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.logViewerFormFactory = _ => new FailingShowForm();
                Logging.richTextBoxFactory = () =>
                {
                    rtbCalls++;
                    return new FailingDisposeRichTextBox();
                };
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] Show-throw recovery" });

                // 首次打开：构造成功但在 Show() 显示及后续 Dispose() 时均抛 FileNotFoundException
                Assert.Throws<FileNotFoundException>(() =>
                    Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0));

                // 即使 form.Dispose() 中途抛错导致 Disposed 事件未触发，logFont 也必须被释放，activeLogViewer 清零，且降级标志已锁定
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.NotNull(capturedFont);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);

                // 恢复默认窗口工厂后再次打开：跳过 RichTextBox，直接以普通 TextBox 成功显示日志
                Logging.logViewerFormFactory = activate => new Form { ShowInTaskbar = false, Opacity = 0 };
                using Form recovered = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Equal(1, rtbCalls);
                var plainBox = recovered.Controls.OfType<TextBox>().Single();
                Assert.Contains("Show-throw recovery", plainBox.Text);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenNormalCloseThrowsInRichTextBoxDispose_DisposesFontClearsActiveAndLatchesFallback()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_close_throw_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            int rtbCalls = 0;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.richTextBoxFactory = () =>
                {
                    rtbCalls++;
                    return new FailingDisposeRichTextBox();
                };
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] Close-throw recovery" });

                // 在创建窗口句柄之前先挂载 Application.ThreadException，避免附加调试器时 WinForms 选走 DebuggableCallback 绕过 ThreadException；
                // 同时兼容调试器强制直抛路径，保证测试在普通运行与调试器下均稳定通过。
                Exception? capturedCloseException = null;
                ThreadExceptionEventHandler onThreadException = (_, e) => capturedCloseException ??= e.Exception;
                Application.ThreadException += onThreadException;
                Form viewer;
                try
                {
                    // 使用生产默认的 LogViewerForm 正常打开日志窗口
                    viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    Assert.Same(viewer, Logging.ActiveLogViewerForTest);
                    Assert.False(Logging.RichTextBoxUnavailableForTest);
                    Assert.Equal(1, rtbCalls);
                    Assert.Null(capturedCloseException);

                    // 用户正常关闭窗口期间 RichTextBox.Dispose 抛出 Encoding.CodePages 缺失异常：
                    // Form.Close() 经 WM_CLOSE 进入 WndProc，WinForms 会将未捕获异常派发至 Application.ThreadException
                    // （生产中由 HandleUnhandledUiException 接管触发运行时自重启），同时字体、活跃引用与降级锁全部落地。
                    try
                    {
                        viewer.Close();
                    }
                    catch (Exception ex)
                    {
                        capturedCloseException ??= ex;
                    }
                }
                finally
                {
                    Application.ThreadException -= onThreadException;
                }

                Assert.IsType<FileNotFoundException>(capturedCloseException);
                Assert.True(viewer.IsDisposed);
                Assert.False(viewer.IsHandleCreated);
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.NotNull(capturedFont);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);

                // 再次打开日志窗口：必须跳过 RichTextBox，直走普通 TextBox 正常展示日志
                using Form recovered = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Equal(1, rtbCalls);
                var plainBox = recovered.Controls.OfType<TextBox>().Single();
                Assert.Contains("Close-throw recovery", plainBox.Text);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenDirectDisposeThrowsInRichTextBox_DisposesFontClearsActiveAndLatchesFallback()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_dispose_throw_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.richTextBoxFactory = () => new FailingDisposeRichTextBox();
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] Direct-dispose recovery" });

                Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Throws<FileNotFoundException>(() => viewer.Dispose());
                Assert.False(viewer.IsHandleCreated);
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.NotNull(capturedFont);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenRichTextBoxHandleCreationThrows_FallsBackToPlainTextBoxImmediately()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_handle_throw_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            int rtbCalls = 0;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.richTextBoxFactory = () =>
                {
                    rtbCalls++;
                    return new DelayedHandleFailingRichTextBox();
                };
                File.WriteAllLines(tempLog, new[]
                {
                    $"[{RecentStamp(-10)}] INFO: [App] Handle-fallback line",
                    $"[{RecentStamp(-5)}] ERROR: [App] Handle-fallback error"
                });

                // 构造期不抛错、仅在句柄创建阶段 CreateParams 抛 FileNotFoundException：
                // 必须在 RichTextBox 初始化块内被提前捕获并立即降级为普通 TextBox，而不是在 ReloadFromDisk 内被吞掉
                using Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Equal(1, rtbCalls);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.Empty(viewer.Controls.OfType<RichTextBox>());
                var plainBox = viewer.Controls.OfType<TextBox>().Single();
                Assert.Contains("Handle-fallback line", plainBox.Text);
                Assert.Contains("Handle-fallback error", plainBox.Text);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenDisposedDuringShutdownAndRichTextBoxThrows_SuppressesRethrowAndCleansUpAllResources()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_shutdown_dispose_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            var prevTimer = Program.monitorTimer;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            try
            {
                Program.ResetShutdownStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.richTextBoxFactory = () => new FailingDisposeRichTextBox();
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] Shutdown dispose test" });

                // 先进入程序退出态（置位 Program.IsShuttingDown），再打开窗体后直接调用 viewer.Dispose()：
                // 这样即使后续合并在 ShutdownForExit() 中接入 CloseActiveLogViewerForShutdown()，本用例仍独立验证
                // LogViewerForm.Dispose(bool) 仅凭 Program.IsShuttingDown（suppressDisposeRethrow == false）即可抑制重抛。
                Program.ShutdownForExit();
                Assert.True(Program.IsShuttingDown);

                Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.False(viewer.IsDisposed);
                Assert.Same(viewer, Logging.ActiveLogViewerForTest);
                Assert.False(Logging.RichTextBoxUnavailableForTest);
                var toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                var toolChildren = toolPanel.Controls.Cast<Control>().ToArray();
                Assert.NotEmpty(toolChildren);

                // 退出期间即使 RichTextBox.Dispose() 抛出 FileNotFoundException，也不得向外重抛打断 Application.Exit()
                Exception? disposeException = Record.Exception(() => viewer.Dispose());
                Assert.Null(disposeException);
                Assert.True(viewer.IsDisposed);
                Assert.False(viewer.IsHandleCreated);
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.NotNull(capturedFont);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);
                Assert.True(toolPanel.IsDisposed);
                Assert.All(toolChildren, child => Assert.True(child.IsDisposed));
            }
            finally
            {
                Program.ResetShutdownStateForTest();
                Program.monitorTimer = prevTimer;
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void CloseActiveLogViewerForShutdown_WhenRichTextBoxDisposeThrows_SafelyClosesAndCleansUp()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_close_shutdown_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            try
            {
                Program.ResetShutdownStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.richTextBoxFactory = () => new FailingDisposeRichTextBox();
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] CloseActiveLogViewerForShutdown test" });

                Exception? capturedThreadException = null;
                ThreadExceptionEventHandler onThreadException = (_, e) => capturedThreadException ??= e.Exception;
                Application.ThreadException += onThreadException;
                Form viewer;
                FlowLayoutPanel toolPanel;
                Control[] toolChildren;
                try
                {
                    viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                    toolChildren = toolPanel.Controls.Cast<Control>().ToArray();

                    // 即使尚未显式置位 Program.IsShuttingDown，CloseActiveLogViewerForShutdown 也必须安全关闭且不触发 ThreadException
                    Exception? closeException = Record.Exception(Logging.CloseActiveLogViewerForShutdown);
                    Assert.Null(closeException);
                }
                finally
                {
                    Application.ThreadException -= onThreadException;
                }

                Assert.Null(capturedThreadException);
                Assert.True(viewer.IsDisposed);
                Assert.False(viewer.IsHandleCreated);
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.NotNull(capturedFont);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);
                Assert.True(toolPanel.IsDisposed);
                Assert.All(toolChildren, child => Assert.True(child.IsDisposed));

                // 幂等验证：无活跃窗口时再次调用安全无操作
                Assert.Null(Record.Exception(Logging.CloseActiveLogViewerForShutdown));
            }
            finally
            {
                Program.ResetShutdownStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShutdownForExit_WhenActiveLogViewerRichTextBoxDisposeThrows_ClosesAndCleansUpWithoutThrowing()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_shutdown_h3_e2e_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            var prevTimer = Program.monitorTimer;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            try
            {
                Program.ResetLifecycleStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.richTextBoxFactory = () => new FailingDisposeRichTextBox();
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] H3 ShutdownForExit integration test" });

                Exception? capturedThreadException = null;
                ThreadExceptionEventHandler onThreadException = (_, e) => capturedThreadException ??= e.Exception;
                Application.ThreadException += onThreadException;
                Form viewer;
                FlowLayoutPanel toolPanel;
                Control[] toolChildren;
                Exception? shutdownException;
                try
                {
                    viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    Assert.False(viewer.IsDisposed);
                    Assert.Same(viewer, Logging.ActiveLogViewerForTest);
                    Assert.False(Logging.RichTextBoxUnavailableForTest);
                    toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                    toolChildren = toolPanel.Controls.Cast<Control>().ToArray();
                    Assert.NotEmpty(toolChildren);

                    // 端到端 H3：活跃日志窗口内损坏 RichTextBox 在退出期抛 FileNotFoundException 时，
                    // ShutdownForExit 必须安全关闭并释放窗体/字体/工具条，不向外抛异常且不触发 ThreadException。
                    shutdownException = Record.Exception(Program.ShutdownForExit);
                }
                finally
                {
                    Application.ThreadException -= onThreadException;
                }

                Assert.Null(shutdownException);
                Assert.Null(capturedThreadException);
                Assert.True(Program.IsShuttingDown);
                Assert.Equal(Program.ProcessLifecycleState.ShuttingDown, Program.LifecycleState);
                Assert.True(viewer.IsDisposed);
                Assert.False(viewer.IsHandleCreated);
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.NotNull(capturedFont);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);
                Assert.True(toolPanel.IsDisposed);
                Assert.All(toolChildren, child => Assert.True(child.IsDisposed));
            }
            finally
            {
                Program.ResetLifecycleStateForTest();
                Program.monitorTimer = prevTimer;
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenRichTextBoxDisposeThrowsOnNormalCloseOrDispose_StillDisposesToolPanelAndChildren()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_toolpanel_cleanup_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            try
            {
                Program.ResetShutdownStateForTest();
                Program.config = AppConfig.CreateDefault();
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] ToolPanel cleanup test" });

                // 场景 1：正常 Close() 期间 RichTextBox.Dispose() 抛异常，toolPanel 及其 5 个子控件仍必须被释放
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.richTextBoxFactory = () => new FailingDisposeRichTextBox();

                Exception? capturedCloseException = null;
                ThreadExceptionEventHandler onThreadException = (_, e) => capturedCloseException ??= e.Exception;
                Application.ThreadException += onThreadException;
                FlowLayoutPanel closeToolPanel;
                Control[] closeToolChildren;
                try
                {
                    Form closeViewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    closeToolPanel = closeViewer.Controls.OfType<FlowLayoutPanel>().Single();
                    closeToolChildren = closeToolPanel.Controls.Cast<Control>().ToArray();
                    Assert.Equal(5, closeToolChildren.Length);

                    try
                    {
                        closeViewer.Close();
                    }
                    catch (Exception ex)
                    {
                        capturedCloseException ??= ex;
                    }
                }
                finally
                {
                    Application.ThreadException -= onThreadException;
                }

                Assert.IsType<FileNotFoundException>(capturedCloseException);
                Assert.True(closeToolPanel.IsDisposed);
                Assert.All(closeToolChildren, child => Assert.True(child.IsDisposed));

                // 场景 2：直接 Dispose() 期间 RichTextBox.Dispose() 抛异常，toolPanel 及其 5 个子控件同样必须被释放
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.richTextBoxFactory = () => new FailingDisposeRichTextBox();

                Form disposeViewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                var disposeToolPanel = disposeViewer.Controls.OfType<FlowLayoutPanel>().Single();
                var disposeToolChildren = disposeToolPanel.Controls.Cast<Control>().ToArray();
                Assert.Equal(5, disposeToolChildren.Length);

                Assert.Throws<FileNotFoundException>(() => disposeViewer.Dispose());
                Assert.True(disposeToolPanel.IsDisposed);
                Assert.All(disposeToolChildren, child => Assert.True(child.IsDisposed));
            }
            finally
            {
                Program.ResetShutdownStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenRichTextBoxThrowsDuringInitialRender_FallsBackToPlainTextBoxImmediately()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_render_throw_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            int rtbCalls = 0;
            FailingRenderRichTextBox? createdRtb = null;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.richTextBoxFactory = () =>
                {
                    rtbCalls++;
                    createdRtb = new FailingRenderRichTextBox();
                    return createdRtb;
                };
                File.WriteAllLines(tempLog, new[]
                {
                    $"[{RecentStamp(-10)}] INFO: [App] Render-fallback info",
                    $"[{RecentStamp(-5)}] ERROR: [App] Render-fallback error"
                });

                // 初始化探针（Handle / SelectionColor / AppendText(" ") / Rtf / Clear）成功，但首次 RenderFilteredLog 写入实际日志行抛 FileNotFoundException：
                // 必须在挂载到窗体前立即释放损坏的 RichTextBox、锁定降级并切换为完整渲染的普通 TextBox
                using Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Equal(1, rtbCalls);
                Assert.NotNull(createdRtb);
                Assert.True(createdRtb!.RenderWriteAttempts >= 1);
                Assert.True(createdRtb.IsDisposed);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.Empty(viewer.Controls.OfType<RichTextBox>());

                var plainBox = viewer.Controls.OfType<TextBox>().Single();
                Assert.Contains("Render-fallback info", plainBox.Text);
                Assert.Contains("Render-fallback error", plainBox.Text);

                // 切换后的普通 TextBox 仍响应工具栏级别过滤
                var toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                var levelCombo = toolPanel.Controls.OfType<ComboBox>().Single();
                levelCombo.SelectedIndex = 2; // 仅 ERROR
                Assert.DoesNotContain("Render-fallback info", plainBox.Text);
                Assert.Contains("Render-fallback error", plainBox.Text);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ShowLogViewer_MultiLineExceptionStackTraces_FollowParentLevelInFiltersAndSearch(bool useRichTextBox)
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_multiline_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            try
            {
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => useRichTextBox;

                File.WriteAllLines(tempLog, new[]
                {
                    $"[{RecentStamp(-20)}] DEBUG: [Net] Verbose dump header",
                    "   debug continuation payload",
                    $"[{RecentStamp(-15)}] INFO: [Monitor] Normal info header",
                    "   info continuation payload",
                    $"[{RecentStamp(-5)}] ERROR: [App] Unhandled boom: System.IO.FileNotFoundException: missing dll",
                    "   at System.Windows.Forms.RichTextBox.get_CreateParams()",
                    "   at OLock.Logging.ShowLogViewerCore() (Logging.cs:360)"
                });

                using Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                TextBoxBase logBox = useRichTextBox
                    ? viewer.Controls.OfType<RichTextBox>().Single()
                    : viewer.Controls.OfType<TextBox>().Single();

                var toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                var levelCombo = toolPanel.Controls.OfType<ComboBox>().Single();
                var searchBox = toolPanel.Controls.OfType<TextBox>().Single();

                // 级别 0 (全部)：所有条目及续行均可见
                Assert.Contains("debug continuation payload", logBox.Text);
                Assert.Contains("info continuation payload", logBox.Text);
                Assert.Contains("get_CreateParams", logBox.Text);

                // 级别 1 (INFO 及以上)：DEBUG 及其续行一起隐藏，INFO/ERROR 及其续行保留
                levelCombo.SelectedIndex = 1;
                Assert.DoesNotContain("Verbose dump header", logBox.Text);
                Assert.DoesNotContain("debug continuation payload", logBox.Text);
                Assert.Contains("Normal info header", logBox.Text);
                Assert.Contains("info continuation payload", logBox.Text);
                Assert.Contains("Unhandled boom", logBox.Text);
                Assert.Contains("get_CreateParams", logBox.Text);
                Assert.Contains("ShowLogViewerCore", logBox.Text);

                // 级别 2 (仅 ERROR)：ERROR 头与完整堆栈续行均保留，INFO/DEBUG 及续行隐藏
                levelCombo.SelectedIndex = 2;
                Assert.DoesNotContain("Normal info header", logBox.Text);
                Assert.DoesNotContain("info continuation payload", logBox.Text);
                Assert.Contains("Unhandled boom", logBox.Text);
                Assert.Contains("get_CreateParams", logBox.Text);
                Assert.Contains("ShowLogViewerCore", logBox.Text);

                // RichTextBox 下验证堆栈续行继承了 ERROR 的 Firebrick 着色
                if (logBox is RichTextBox rtb)
                {
                    int stackIdx = rtb.Text.IndexOf("get_CreateParams", StringComparison.Ordinal);
                    Assert.True(stackIdx >= 0);
                    rtb.Select(stackIdx, 1);
                    Assert.Equal(Color.Firebrick.ToArgb(), rtb.SelectionColor.ToArgb());
                }

                // 关键字命中堆栈帧时，整条 ERROR（含首行时间戳与消息）一起展示
                searchBox.Text = "get_CreateParams";
                Assert.Contains("Unhandled boom", logBox.Text);
                Assert.Contains("get_CreateParams", logBox.Text);
                Assert.Contains("ShowLogViewerCore", logBox.Text);

                // 关键字命中 ERROR 首行时，后续堆栈帧也随父条目一并展示
                searchBox.Text = "Unhandled boom";
                Assert.Contains("Unhandled boom", logBox.Text);
                Assert.Contains("get_CreateParams", logBox.Text);
                Assert.Contains("ShowLogViewerCore", logBox.Text);
            }
            finally
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenOnHandleDestroyedThrowsOnNormalClose_LatchesFallbackAndNotifiesThreadException()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_wm_destroy_close_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            int rtbCalls = 0;
            FailingHandleDestroyRichTextBox? createdRtb = null;
            Exception? hookCapturedEx = null;
            bool latchedWhenHookInvoked = false;
            try
            {
                Program.ResetShutdownStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.richTextBoxFactory = () =>
                {
                    rtbCalls++;
                    createdRtb = new FailingHandleDestroyRichTextBox
                    {
                        OnHandleDestroyedError = ex =>
                        {
                            hookCapturedEx = ex;
                            latchedWhenHookInvoked = Logging.RichTextBoxUnavailableForTest;
                        }
                    };
                    return createdRtb;
                };
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] WM_DESTROY close recovery" });

                Exception? capturedCloseException = null;
                bool latchedWhenThreadExceptionFired = false;
                ThreadExceptionEventHandler onThreadException = (_, e) =>
                {
                    capturedCloseException ??= e.Exception;
                    latchedWhenThreadExceptionFired = Logging.RichTextBoxUnavailableForTest;
                };
                Application.ThreadException += onThreadException;
                Form viewer;
                FlowLayoutPanel toolPanel;
                Control[] toolChildren;
                try
                {
                    viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    Assert.Same(viewer, Logging.ActiveLogViewerForTest);
                    Assert.False(Logging.RichTextBoxUnavailableForTest);
                    Assert.NotNull(createdRtb);
                    Assert.True(createdRtb!.IsHandleCreated);
                    toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                    toolChildren = toolPanel.Controls.Cast<Control>().ToArray();
                    Assert.Equal(5, toolChildren.Length);

                    // 真实关闭窗口触发 DestroyWindow -> WM_DESTROY -> LogViewerRichTextBox.OnHandleDestroyed：
                    // 即使异常被子控件 NativeWindow.Callback 截获而绕过 LogViewerForm.Dispose catch，
                    // 也必须在 OnHandleDestroyed 内第一时间锁定降级并仍向 ThreadException 上报以触发运行时自重启。
                    try
                    {
                        viewer.Close();
                    }
                    catch (Exception ex)
                    {
                        capturedCloseException ??= ex;
                        latchedWhenThreadExceptionFired = Logging.RichTextBoxUnavailableForTest;
                    }
                }
                finally
                {
                    Application.ThreadException -= onThreadException;
                }

                Assert.Equal(1, createdRtb!.HandleDestroyAttempts);
                Assert.True(latchedWhenHookInvoked);
                Assert.True(latchedWhenThreadExceptionFired);
                var hookFnf = Assert.IsType<FileNotFoundException>(hookCapturedEx);
                Assert.Equal("System.Text.Encoding.CodePages", hookFnf.FileName);
                var closeFnf = Assert.IsType<FileNotFoundException>(capturedCloseException);
                Assert.Equal("System.Text.Encoding.CodePages", closeFnf.FileName);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.True(viewer.IsDisposed);
                Assert.False(viewer.IsHandleCreated);
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.NotNull(capturedFont);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);
                Assert.True(toolPanel.IsDisposed);
                Assert.All(toolChildren, child => Assert.True(child.IsDisposed));

                // 再次打开日志窗口必须跳过 RichTextBox，直走普通 TextBox
                using Form recovered = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.Equal(1, rtbCalls);
                var plainBox = recovered.Controls.OfType<TextBox>().Single();
                Assert.Contains("WM_DESTROY close recovery", plainBox.Text);
            }
            finally
            {
                Program.ResetShutdownStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenOnHandleDestroyedThrowsDuringShutdown_LatchesFallbackWithoutLeakingThreadException()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_wm_destroy_shutdown_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            var prevTimer = Program.monitorTimer;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            try
            {
                Program.config = AppConfig.CreateDefault();
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] WM_DESTROY shutdown test" });

                // 路径 A：Program.IsShuttingDown == true 时直接 Close()，OnHandleDestroyed 捕获并抑制重抛，不泄漏 ThreadException
                Program.ResetShutdownStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Font? fontA = null;
                FailingHandleDestroyRichTextBox? rtbA = null;
                Logging.logFontFactory = () =>
                {
                    fontA = new Font("Consolas", 9f);
                    return fontA;
                };
                Logging.richTextBoxFactory = () =>
                {
                    rtbA = new FailingHandleDestroyRichTextBox();
                    return rtbA;
                };

                Exception? threadExA = null;
                ThreadExceptionEventHandler onThreadExA = (_, e) => threadExA ??= e.Exception;
                Application.ThreadException += onThreadExA;
                Form viewerA;
                FlowLayoutPanel toolPanelA;
                Control[] toolChildrenA;
                Exception? closeExA;
                try
                {
                    Program.ShutdownForExit();
                    Assert.True(Program.IsShuttingDown);

                    viewerA = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    toolPanelA = viewerA.Controls.OfType<FlowLayoutPanel>().Single();
                    toolChildrenA = toolPanelA.Controls.Cast<Control>().ToArray();
                    closeExA = Record.Exception(() => viewerA.Close());
                }
                finally
                {
                    Application.ThreadException -= onThreadExA;
                }

                Assert.Null(closeExA);
                Assert.Null(threadExA);
                Assert.Equal(1, rtbA!.HandleDestroyAttempts);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.True(viewerA.IsDisposed);
                Assert.False(viewerA.IsHandleCreated);
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.Throws<ArgumentException>(() => _ = fontA!.Height);
                Assert.True(toolPanelA.IsDisposed);
                Assert.All(toolChildrenA, child => Assert.True(child.IsDisposed));

                // 路径 B：IsShuttingDown == false 时调用 CloseActiveLogViewerForShutdown()，通过 SuppressHandleDestroyRethrow 抑制重抛
                Program.ResetShutdownStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Font? fontB = null;
                FailingHandleDestroyRichTextBox? rtbB = null;
                Logging.logFontFactory = () =>
                {
                    fontB = new Font("Consolas", 9f);
                    return fontB;
                };
                Logging.richTextBoxFactory = () =>
                {
                    rtbB = new FailingHandleDestroyRichTextBox();
                    return rtbB;
                };

                Exception? threadExB = null;
                ThreadExceptionEventHandler onThreadExB = (_, e) => threadExB ??= e.Exception;
                Application.ThreadException += onThreadExB;
                Form viewerB;
                FlowLayoutPanel toolPanelB;
                Control[] toolChildrenB;
                Exception? closeExB;
                try
                {
                    viewerB = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    toolPanelB = viewerB.Controls.OfType<FlowLayoutPanel>().Single();
                    toolChildrenB = toolPanelB.Controls.Cast<Control>().ToArray();
                    closeExB = Record.Exception(Logging.CloseActiveLogViewerForShutdown);
                }
                finally
                {
                    Application.ThreadException -= onThreadExB;
                }

                Assert.Null(closeExB);
                Assert.Null(threadExB);
                Assert.True(rtbB!.SuppressHandleDestroyRethrow);
                Assert.Equal(1, rtbB.HandleDestroyAttempts);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.True(viewerB.IsDisposed);
                Assert.False(viewerB.IsHandleCreated);
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.Throws<ArgumentException>(() => _ = fontB!.Height);
                Assert.True(toolPanelB.IsDisposed);
                Assert.All(toolChildrenB, child => Assert.True(child.IsDisposed));
            }
            finally
            {
                Program.ResetShutdownStateForTest();
                Program.monitorTimer = prevTimer;
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenInitRtfProbeThrows_SilentlyDisposesRichTextBoxWithoutLeakingThreadException()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_rtf_probe_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            int rtbCalls = 0;
            FailingRtfProbeAndHandleDestroyRichTextBox? createdRtb = null;
            try
            {
                Program.ResetShutdownStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.richTextBoxFactory = () =>
                {
                    rtbCalls++;
                    createdRtb = new FailingRtfProbeAndHandleDestroyRichTextBox();
                    return createdRtb;
                };
                File.WriteAllLines(tempLog, new[]
                {
                    $"[{RecentStamp(-10)}] INFO: [App] RTF probe fallback info",
                    $"[{RecentStamp(-5)}] ERROR: [App] RTF probe fallback error"
                });

                Exception? capturedThreadException = null;
                ThreadExceptionEventHandler onThreadException = (_, e) => capturedThreadException ??= e.Exception;
                Application.ThreadException += onThreadException;
                try
                {
                    // 初始化探针先 AppendText(" ") 再读取 Rtf（触发 StreamOut(SF.RTF) -> Encoding.CodePages），
                    // 随后静默 Dispose() 销毁已创建句柄并再次触发 OnHandleDestroyed 抛 FileNotFoundException：
                    // 必须安全回退为普通 TextBox 且零 ThreadException 泄漏。
                    using Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    Assert.Equal(1, rtbCalls);
                    Assert.NotNull(createdRtb);
                    Assert.Equal(1, createdRtb!.RtfProbeAttempts);
                    Assert.True(createdRtb.SawProbeSpace);
                    Assert.Equal(1, createdRtb.HandleDestroyAttempts);
                    Assert.True(createdRtb.SuppressHandleDestroyRethrow);
                    Assert.True(createdRtb.IsDisposed);
                    Assert.False(createdRtb.IsHandleCreated);
                    Assert.True(Logging.RichTextBoxUnavailableForTest);
                    Assert.Empty(viewer.Controls.OfType<RichTextBox>());

                    var plainBox = viewer.Controls.OfType<TextBox>().Single();
                    Assert.Contains("RTF probe fallback info", plainBox.Text);
                    Assert.Contains("RTF probe fallback error", plainBox.Text);
                }
                finally
                {
                    Application.ThreadException -= onThreadException;
                }

                Assert.Null(capturedThreadException);
            }
            finally
            {
                Program.ResetShutdownStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenDirectDisposeFails_RepeatedAndReentrantDisposeAreIdempotent()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_double_dispose_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            AlwaysFailingDisposeRichTextBox? createdRtb = null;
            try
            {
                Program.ResetShutdownStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.richTextBoxFactory = () =>
                {
                    createdRtb = new AlwaysFailingDisposeRichTextBox();
                    return createdRtb;
                };
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] Double dispose guard test" });

                Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                var toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                var toolChildren = toolPanel.Controls.Cast<Control>().ToArray();
                createdRtb!.ReentrantParentForm = viewer;

                // 首次 Dispose：子控件内部先尝试重入 viewer.Dispose()（必须被 Disposing/disposeEntered 拦截）再抛 FileNotFoundException
                Assert.Throws<FileNotFoundException>(() => viewer.Dispose());
                Assert.Equal(1, createdRtb.DisposeAttempts);
                Assert.True(createdRtb.AttemptedReentrantDispose);
                Assert.False(viewer.IsHandleCreated);
                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.True(Logging.RichTextBoxUnavailableForTest);
                Assert.NotNull(capturedFont);
                Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);
                Assert.True(toolPanel.IsDisposed);
                Assert.All(toolChildren, child => Assert.True(child.IsDisposed));

                // 再次/多次 Dispose 必须完全幂等：不再重入 base.Dispose(true)，不再触碰损坏子控件，也不再二次抛异常
                Assert.Null(Record.Exception(() => viewer.Dispose()));
                Assert.Null(Record.Exception(() => viewer.Dispose()));
                Assert.Equal(1, createdRtb.DisposeAttempts);
            }
            finally
            {
                Program.ResetShutdownStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void CloseActiveLogViewerForShutdown_WhenCalledOffUiThread_MarshalsCloseCleanlyWithoutCrossThreadError()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_xthread_shutdown_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            FailingHandleDestroyRichTextBox? createdRtb = null;
            Form? viewer = null;
            FlowLayoutPanel? toolPanel = null;
            Control[]? toolChildren = null;
            ApplicationContext? appCtx = null;
            Exception? uiThreadException = null;
            Exception? uiSetupException = null;
            using var viewerReady = new ManualResetEventSlim(false);
            using var viewerClosed = new ManualResetEventSlim(false);
            try
            {
                Program.ResetShutdownStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                Logging.richTextBoxFactory = () =>
                {
                    createdRtb = new FailingHandleDestroyRichTextBox();
                    return createdRtb;
                };
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] Cross-thread shutdown test" });

                var uiThread = new Thread(() =>
                {
                    ThreadExceptionEventHandler onThreadEx = (_, e) => uiThreadException ??= e.Exception;
                    Application.ThreadException += onThreadEx;
                    try
                    {
                        appCtx = new ApplicationContext();
                        viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                        toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                        toolChildren = toolPanel.Controls.Cast<Control>().ToArray();
                        viewer.Disposed += (_, _) =>
                        {
                            try { viewerClosed.Set(); } catch (ObjectDisposedException) { }
                            appCtx.ExitThread();
                        };
                        // 待 Application.Run 真正进入消息循环后再放行非 UI 线程，消除极低概率的启动竞态
                        viewer.BeginInvoke((Action)(() =>
                        {
                            try { viewerReady.Set(); } catch (ObjectDisposedException) { }
                        }));
                        Application.Run(appCtx);
                    }
                    catch (Exception ex)
                    {
                        uiSetupException = ex;
                        try { viewerReady.Set(); } catch (ObjectDisposedException) { }
                    }
                    finally
                    {
                        Application.ThreadException -= onThreadEx;
                        appCtx?.Dispose();
                    }
                });
                uiThread.SetApartmentState(ApartmentState.STA);
                uiThread.IsBackground = true;
                uiThread.Start();

                try
                {
                    Assert.True(viewerReady.Wait(TimeSpan.FromSeconds(5)), "UI thread failed to open log viewer in time");
                    Assert.Null(uiSetupException);
                    Assert.NotNull(viewer);
                    Assert.True(viewer!.IsHandleCreated);
                    Assert.True(viewer.InvokeRequired);

                    // 从非 UI 线程调用 CloseActiveLogViewerForShutdown：必须通过 BeginInvoke 封送到 UI 线程关闭，不抛跨线程异常
                    Exception? shutdownCallEx = Record.Exception(Logging.CloseActiveLogViewerForShutdown);
                    Assert.Null(shutdownCallEx);
                    Assert.Null(Logging.ActiveLogViewerForTest);

                    bool closedInTime = viewerClosed.Wait(TimeSpan.FromSeconds(5));
                    Assert.True(closedInTime, "Marshaled shutdown did not close log viewer on UI thread in time");
                    Assert.True(uiThread.Join(TimeSpan.FromSeconds(5)), "UI thread did not exit cleanly");

                    Assert.Null(uiSetupException);
                    Assert.Null(uiThreadException);
                    Assert.True(viewer.IsDisposed);
                    Assert.False(viewer.IsHandleCreated);
                    Assert.NotNull(createdRtb);
                    Assert.True(createdRtb!.SuppressHandleDestroyRethrow);
                    Assert.Equal(1, createdRtb.HandleDestroyAttempts);
                    Assert.True(Logging.RichTextBoxUnavailableForTest);
                    Assert.NotNull(capturedFont);
                    Assert.Throws<ArgumentException>(() => _ = capturedFont!.Height);
                    Assert.True(toolPanel!.IsDisposed);
                    Assert.All(toolChildren!, child => Assert.True(child.IsDisposed));
                }
                finally
                {
                    // 无论中间断言是否提前失败，必须先结束并 Join STA 线程，再退出 using 释放 viewerReady/viewerClosed
                    if (uiThread.IsAlive)
                    {
                        try
                        {
                            if (viewer != null && viewer.IsHandleCreated && !viewer.IsDisposed)
                                viewer.BeginInvoke((Action)(() => appCtx?.ExitThread()));
                            else
                                appCtx?.ExitThread();
                        }
                        catch { }
                        uiThread.Join(TimeSpan.FromSeconds(5));
                    }
                }
            }
            finally
            {
                Program.ResetLifecycleStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenInteractiveRefreshOrSearchFailsOnRichTextBox_SwapsToPlainTextBoxInPlacePreservingZOrder()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_interactive_swap_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            try
            {
                Program.ResetShutdownStateForTest();
                Program.config = AppConfig.CreateDefault();

                // 场景 A：Show() 后点击刷新按钮时 RichTextBox 渲染抛错 -> 原地替换为 TextBox，保持 Dock Z-order 与最新完整日志
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                DelayedInteractiveFailingRichTextBox? rtbA = null;
                Logging.richTextBoxFactory = () =>
                {
                    rtbA = new DelayedInteractiveFailingRichTextBox();
                    return rtbA;
                };
                File.WriteAllLines(tempLog, new[]
                {
                    $"[{RecentStamp(-10)}] INFO: [App] Initial line before refresh"
                });

                Exception? threadExA = null;
                ThreadExceptionEventHandler onThreadExA = (_, e) => threadExA ??= e.Exception;
                Application.ThreadException += onThreadExA;
                try
                {
                    using Form viewerA = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    Assert.NotNull(rtbA);
                    Assert.Contains("Initial line before refresh", rtbA!.Text);
                    Assert.False(Logging.RichTextBoxUnavailableForTest);

                    var toolPanelA = viewerA.Controls.OfType<FlowLayoutPanel>().Single();
                    var refreshBtnA = toolPanelA.Controls.OfType<Button>().First();
                    var levelComboA = toolPanelA.Controls.OfType<ComboBox>().Single();
                    int originalRtbIndex = viewerA.Controls.GetChildIndex(rtbA);
                    int originalToolPanelIndex = viewerA.Controls.GetChildIndex(toolPanelA);
                    Assert.True(originalRtbIndex < originalToolPanelIndex);

                    File.AppendAllLines(tempLog, new[]
                    {
                        $"[{RecentStamp(-5)}] ERROR: [App] Refreshed error line after runtime break"
                    });
                    rtbA.FailRender = true;
                    refreshBtnA.PerformClick();

                    Assert.True(Logging.RichTextBoxUnavailableForTest);
                    Assert.True(rtbA.IsDisposed);
                    Assert.False(rtbA.IsHandleCreated);
                    Assert.True(rtbA.SuppressHandleDestroyRethrow);
                    Assert.Equal(1, rtbA.HandleDestroyAttempts);
                    Assert.Empty(viewerA.Controls.OfType<RichTextBox>());

                    var plainBoxA = viewerA.Controls.OfType<TextBox>().Single();
                    Assert.Equal(originalRtbIndex, viewerA.Controls.GetChildIndex(plainBoxA));
                    Assert.Equal(originalToolPanelIndex, viewerA.Controls.GetChildIndex(toolPanelA));
                    Assert.Equal(DockStyle.Fill, plainBoxA.Dock);
                    Assert.True(plainBoxA.Top >= toolPanelA.Bottom,
                        $"Expected plain TextBox below toolPanel (Top={plainBoxA.Top}, ToolPanel.Bottom={toolPanelA.Bottom})");
                    Assert.Contains("Initial line before refresh", plainBoxA.Text);
                    Assert.Contains("Refreshed error line after runtime break", plainBoxA.Text);

                    // 替换后的 TextBox 继续响应级别过滤
                    levelComboA.SelectedIndex = 2; // 仅 ERROR
                    Assert.DoesNotContain("Initial line before refresh", plainBoxA.Text);
                    Assert.Contains("Refreshed error line after runtime break", plainBoxA.Text);
                }
                finally
                {
                    Application.ThreadException -= onThreadExA;
                }
                Assert.Null(threadExA);

                // 场景 B：Show() 后修改搜索关键字时 RichTextBox 渲染抛错 -> 原地替换为 TextBox 并按当前搜索条件重新渲染
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                DelayedInteractiveFailingRichTextBox? rtbB = null;
                Logging.richTextBoxFactory = () =>
                {
                    rtbB = new DelayedInteractiveFailingRichTextBox();
                    return rtbB;
                };
                File.WriteAllLines(tempLog, new[]
                {
                    $"[{RecentStamp(-10)}] INFO: [App] TargetAlpha interactive line",
                    $"[{RecentStamp(-5)}] INFO: [App] OtherBeta hidden line"
                });

                Exception? threadExB = null;
                ThreadExceptionEventHandler onThreadExB = (_, e) => threadExB ??= e.Exception;
                Application.ThreadException += onThreadExB;
                try
                {
                    using Form viewerB = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                    Assert.NotNull(rtbB);
                    var toolPanelB = viewerB.Controls.OfType<FlowLayoutPanel>().Single();
                    var searchBoxB = toolPanelB.Controls.OfType<TextBox>().Single();
                    int originalRtbIndexB = viewerB.Controls.GetChildIndex(rtbB!);
                    int originalToolPanelIndexB = viewerB.Controls.GetChildIndex(toolPanelB);

                    rtbB!.FailRender = true;
                    searchBoxB.Text = "TargetAlpha";

                    Assert.True(Logging.RichTextBoxUnavailableForTest);
                    Assert.True(rtbB.IsDisposed);
                    Assert.Empty(viewerB.Controls.OfType<RichTextBox>());

                    var plainBoxB = viewerB.Controls.OfType<TextBox>().Single();
                    Assert.Equal(originalRtbIndexB, viewerB.Controls.GetChildIndex(plainBoxB));
                    Assert.Equal(originalToolPanelIndexB, viewerB.Controls.GetChildIndex(toolPanelB));
                    Assert.True(plainBoxB.Top >= toolPanelB.Bottom,
                        $"Expected plain TextBox below toolPanel (Top={plainBoxB.Top}, ToolPanel.Bottom={toolPanelB.Bottom})");
                    Assert.Contains("TargetAlpha interactive line", plainBoxB.Text);
                    Assert.DoesNotContain("OtherBeta hidden line", plainBoxB.Text);
                }
                finally
                {
                    Application.ThreadException -= onThreadExB;
                }
                Assert.Null(threadExB);
            }
            finally
            {
                Program.ResetShutdownStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        private sealed class FailingShowForm : Form
        {
            protected override bool ShowWithoutActivation => true;

            protected override void SetVisibleCore(bool value)
            {
                if (value)
                    throw new FileNotFoundException("Simulated show missing assembly", "System.Diagnostics.FileVersionInfo");
                base.SetVisibleCore(value);
            }

            protected override void Dispose(bool disposing)
            {
                try
                {
                    base.Dispose(disposing);
                }
                finally
                {
                    if (disposing && IsHandleCreated)
                    {
                        try { DestroyHandle(); } catch { }
                    }
                }
            }
        }

        private sealed class FailingDisposeRichTextBox : RichTextBox
        {
            private bool failNextDispose = true;

            protected override void Dispose(bool disposing)
            {
                if (disposing && failNextDispose)
                {
                    failNextDispose = false;
                    throw new FileNotFoundException("Simulated close missing assembly", "System.Text.Encoding.CodePages");
                }
                base.Dispose(disposing);
            }
        }

        private sealed class DelayedHandleFailingRichTextBox : RichTextBox
        {
            private readonly bool constructed;

            public DelayedHandleFailingRichTextBox()
            {
                constructed = true;
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    if (constructed)
                        throw new FileNotFoundException("Simulated handle creation missing assembly", "System.Diagnostics.FileVersionInfo");
                    return base.CreateParams;
                }
            }
        }

        private sealed class FailingRenderRichTextBox : Logging.LogViewerRichTextBox
        {
            public int RenderWriteAttempts { get; private set; }

            [System.Diagnostics.CodeAnalysis.AllowNull]
            public override string SelectedText
            {
                get => base.SelectedText;
                set
                {
                    // 放行初始化探针写入的单个空格，仅在首次 RenderFilteredLog 写入实际日志行时抛异常
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        RenderWriteAttempts++;
                        throw new FileNotFoundException("Simulated render missing assembly", "System.Text.Encoding.CodePages");
                    }
                    base.SelectedText = value ?? string.Empty;
                }
            }
        }

        private class FailingHandleDestroyRichTextBox : Logging.LogViewerRichTextBox
        {
            public int HandleDestroyAttempts { get; private set; }

            protected override void InvokeBaseOnHandleDestroyed(EventArgs e)
            {
                HandleDestroyAttempts++;
                throw new FileNotFoundException("Simulated WM_DESTROY missing assembly", "System.Text.Encoding.CodePages");
            }
        }

        private sealed class FailingRtfProbeAndHandleDestroyRichTextBox : FailingHandleDestroyRichTextBox
        {
            public int RtfProbeAttempts { get; private set; }
            public bool SawProbeSpace { get; private set; }

            internal override string? ReadRtfForProbe()
            {
                RtfProbeAttempts++;
                SawProbeSpace = Text == " ";
                throw new FileNotFoundException("Simulated RTF probe missing assembly", "System.Text.Encoding.CodePages");
            }
        }

        private sealed class AlwaysFailingDisposeRichTextBox : RichTextBox
        {
            public int DisposeAttempts { get; private set; }
            public bool AttemptedReentrantDispose { get; private set; }
            public Form? ReentrantParentForm { get; set; }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    DisposeAttempts++;
                    if (ReentrantParentForm != null && !AttemptedReentrantDispose)
                    {
                        AttemptedReentrantDispose = true;
                        ReentrantParentForm.Dispose();
                    }
                    throw new FileNotFoundException("Simulated repeated dispose missing assembly", "System.Text.Encoding.CodePages");
                }
                base.Dispose(disposing);
            }
        }

        [Fact]
        public void CloseActiveLogViewerForShutdown_WhenHandleNotCreatedAndOffUiThread_DispatchesViaMainUiContextWithoutCrossThreadDispose()
        {
            var prevHealth = Program.sharedRuntimeHealthProbe;
            var deferredCtx = new SharedDeferredSyncContext();
            int uiThreadId = Environment.CurrentManagedThreadId;
            Exception? threadEx = null;
            ThreadExceptionEventHandler onThreadEx = (_, e) => threadEx ??= e.Exception;
            Application.ThreadException += onThreadEx;
            try
            {
                Logging.ResetLogViewerStateForTest();
                Program.ResetLifecycleStateForTest();
                Program.SetMainUiContextForTest(deferredCtx, uiThreadId);

                // 模拟句柄尚未创建的活跃窗体，但其子控件 RichTextBox 已在 UI 线程创建了原生句柄
                using var unshownForm = new Form { ShowInTaskbar = false, Opacity = 0 };
                var childRtb = new FailingHandleDestroyRichTextBox();
                _ = childRtb.Handle;
                unshownForm.Controls.Add(childRtb);
                Assert.False(unshownForm.IsHandleCreated);
                Assert.True(childRtb.IsHandleCreated);

                Logging.RegisterActiveLogViewerForTest(unshownForm, uiThreadId, childRtb);

                // 从非 UI 线程触发关停：不得直接在后台线程销毁子控件，而应同步置位静默标志并投递到主 UI 上下文
                Exception? bgEx = null;
                var bgThread = new Thread(() =>
                {
                    try { Logging.CloseActiveLogViewerForShutdown(); }
                    catch (Exception ex) { bgEx = ex; }
                }) { IsBackground = true };
                bgThread.Start();
                Assert.True(bgThread.Join(TimeSpan.FromSeconds(5)));
                Assert.Null(bgEx);

                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.True(childRtb.SuppressHandleDestroyRethrow);
                Assert.False(unshownForm.IsDisposed);
                Assert.Equal(1, deferredCtx.PendingCount);

                // 在 UI 线程排空队列后安全销毁，零 ThreadException
                deferredCtx.FlushAll();
                Assert.True(unshownForm.IsDisposed);
                Assert.True(childRtb.IsDisposed);
                Assert.Null(threadEx);
            }
            finally
            {
                Application.ThreadException -= onThreadEx;
                Program.SetMainUiContextForTest(null);
                Program.ResetLifecycleStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
            }
        }

        [Fact]
        public void TrySwapBrokenRichTextBoxInPlace_WhenAddOrResumeLayoutFails_PreservesOwnershipAndDisposesRemovedRtb()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_swap_edge_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Exception? threadEx = null;
            ThreadExceptionEventHandler onThreadEx = (_, e) => threadEx ??= e.Exception;
            Application.ThreadException += onThreadEx;
            try
            {
                Program.ResetLifecycleStateForTest();
                Program.config = AppConfig.CreateDefault();
                File.WriteAllLines(tempLog, new[]
                {
                    $"[{RecentStamp(-10)}] INFO: [App] Swap edge line one",
                    $"[{RecentStamp(-5)}] ERROR: [App] Swap edge line two"
                });

                // 场景 A：Controls.Add(newPlainBox) 抛错 -> 旧 RichTextBox 仍留在 Controls 中由窗体保有（无孤儿泄漏）且静默标记已置位
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                DelayedInteractiveFailingRichTextBox? rtbA = null;
                Logging.richTextBoxFactory = () =>
                {
                    rtbA = new DelayedInteractiveFailingRichTextBox();
                    return rtbA;
                };
                Logging.logViewerFormFactory = _ => new FailingAddPlainTextBoxForm();

                using (Form viewerA = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0))
                {
                    Assert.NotNull(rtbA);
                    var toolPanelA = viewerA.Controls.OfType<FlowLayoutPanel>().Single();
                    var refreshBtnA = toolPanelA.Controls.OfType<Button>().First();
                    rtbA!.FailRender = true;

                    refreshBtnA.PerformClick();

                    Assert.True(Logging.RichTextBoxUnavailableForTest);
                    Assert.True(rtbA.SuppressHandleDestroyRethrow);
                    Assert.True(viewerA.Controls.Contains(rtbA));
                    Assert.False(rtbA.IsDisposed);
                    Assert.Empty(viewerA.Controls.OfType<TextBox>());
                }
                Assert.True(rtbA!.IsDisposed);
                Assert.Null(threadEx);

                // 场景 B：已提交替换后 ResumeLayout(true) 抛错 -> 旧 RichTextBox 仍被无条件释放，新 TextBox 保留完整日志内容而非 "Error: ..."
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                DelayedInteractiveFailingRichTextBox? rtbB = null;
                Logging.richTextBoxFactory = () =>
                {
                    rtbB = new DelayedInteractiveFailingRichTextBox();
                    return rtbB;
                };
                Logging.logViewerFormFactory = _ => new FailingResumeLayoutAfterSwapForm();

                using (Form viewerB = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0))
                {
                    Assert.NotNull(rtbB);
                    var toolPanelB = viewerB.Controls.OfType<FlowLayoutPanel>().Single();
                    var refreshBtnB = toolPanelB.Controls.OfType<Button>().First();
                    rtbB!.FailRender = true;

                    refreshBtnB.PerformClick();

                    Assert.True(rtbB.IsDisposed);
                    Assert.Empty(viewerB.Controls.OfType<RichTextBox>());
                    var plainB = viewerB.Controls.OfType<TextBox>().Single();
                    Assert.Contains("Swap edge line one", plainB.Text);
                    Assert.Contains("Swap edge line two", plainB.Text);
                    Assert.DoesNotContain("Error: Simulated", plainB.Text);
                }
                Assert.Null(threadEx);
            }
            finally
            {
                Application.ThreadException -= onThreadEx;
                Program.ResetLifecycleStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_SilentDisposeOnProbeFailure_AvoidsDuplicateErrorLogAndClearsErrorCallback()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_silent_log_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Exception? threadEx = null;
            ThreadExceptionEventHandler onThreadEx = (_, e) => threadEx ??= e.Exception;
            Application.ThreadException += onThreadEx;
            try
            {
                Program.ResetLifecycleStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;

                FailingRtfProbeAndHandleDestroyRichTextBox? brokenRtb = null;
                int callbackHits = 0;
                Logging.richTextBoxFactory = () =>
                {
                    brokenRtb = new FailingRtfProbeAndHandleDestroyRichTextBox
                    {
                        OnHandleDestroyedError = _ => callbackHits++
                    };
                    return brokenRtb;
                };
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] Silent log dedup line" });

                using Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                Assert.NotNull(brokenRtb);
                Assert.Null(threadEx);
                Assert.Equal(1, callbackHits);
                Assert.Null(brokenRtb!.OnHandleDestroyedError);

                // 初始化失败日志只记一次，DisposeRichTextBoxSilently 不得再重复写入第二条 handle destroy 堆栈
                string[] lines = Logging.ReadLogSnapshotLines();
                Assert.Single(lines, l => l.Contains("RichTextBox initialization failed", StringComparison.Ordinal));
                Assert.DoesNotContain(lines, l => l.Contains("RichTextBox handle destroy failed", StringComparison.Ordinal));
            }
            finally
            {
                Application.ThreadException -= onThreadEx;
                Program.ResetLifecycleStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_EventsAfterDispose_AreIgnoredWithoutReloadingOrLatchingFallback()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_post_dispose_ev_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            try
            {
                Program.ResetLifecycleStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;

                string seed = $"[{RecentStamp(-5)}] INFO: [App] Seed content should survive post-dispose click";
                File.WriteAllLines(tempLog, new[] { seed });

                Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                var toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                var refreshBtn = toolPanel.Controls.OfType<Button>().First();
                var searchBox = toolPanel.Controls.OfType<TextBox>().Single();
                var clearBtn = toolPanel.Controls.OfType<Button>().Last();
                viewer.Dispose();

                Assert.False(Logging.RichTextBoxUnavailableForTest);
                // M7: 窗体释放后同时触发刷新/搜索/清空事件，守卫必须直接短路，不得重载磁盘、不得写 ERROR 日志、不得清空磁盘或误锁降级
                refreshBtn.PerformClick();
                searchBox.Text = "trigger-after-dispose";
                clearBtn.PerformClick();

                Assert.False(Logging.RichTextBoxUnavailableForTest);
                Assert.Equal(new[] { seed }, Logging.ReadLogSnapshotLines());
            }
            finally
            {
                Program.ResetLifecycleStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void CloseActiveLogViewerForShutdown_NonMainUiOwnerWithoutHandle_NeitherDestroysCrossThreadNorMispostsToMainUi()
        {
            var deferredCtx = new SharedDeferredSyncContext();
            int mainUiTid = Environment.CurrentManagedThreadId;
            try
            {
                Logging.ResetLogViewerStateForTest();
                Program.ResetLifecycleStateForTest();
                Program.SetMainUiContextForTest(deferredCtx, mainUiTid);

                // H2: 模拟归属于独立 STA 线程（非主 UI 线程）且尚未创建句柄的日志窗
                int foreignOwnerTid = mainUiTid + 99999;
                using var foreignForm = new Form { ShowInTaskbar = false, Opacity = 0 };
                var childRtb = new FailingHandleDestroyRichTextBox();
                foreignForm.Controls.Add(childRtb);
                Logging.RegisterActiveLogViewerForTest(foreignForm, foreignOwnerTid, childRtb);

                // 从主 UI 线程调用 CloseActiveLogViewerForShutdown：
                // 即使当前在主 UI 线程，因 ownerThreadId 明确属于另一线程，也不得误判为所属线程直接销毁，也不得误投递至 mainUiContext
                Logging.CloseActiveLogViewerForShutdown();

                Assert.Null(Logging.ActiveLogViewerForTest);
                Assert.True(childRtb.SuppressHandleDestroyRethrow);
                Assert.False(foreignForm.IsDisposed);
                Assert.Equal(0, deferredCtx.PendingCount);
            }
            finally
            {
                Program.SetMainUiContextForTest(null);
                Program.ResetLifecycleStateForTest();
                Logging.ResetLogViewerStateForTest();
            }
        }

        [Fact]
        public void TrySwapBrokenRichTextBoxInPlace_WhenRemoveThrowsAfterDetach_KeepsNewTextBoxAndDisposesOrphanRtb()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_remove_detach_{Guid.NewGuid():N}.log");
            var prevConfig = Program.config;
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Exception? threadEx = null;
            ThreadExceptionEventHandler onThreadEx = (_, e) => threadEx ??= e.Exception;
            Application.ThreadException += onThreadEx;
            try
            {
                Program.ResetLifecycleStateForTest();
                Program.config = AppConfig.CreateDefault();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;

                DelayedInteractiveFailingRichTextBox? brokenRtb = null;
                Logging.richTextBoxFactory = () =>
                {
                    brokenRtb = new DelayedInteractiveFailingRichTextBox();
                    return brokenRtb;
                };
                Logging.logViewerFormFactory = _ => new ThrowAfterRemoveRichTextBoxForm();
                File.WriteAllLines(tempLog, new[] { $"[{RecentStamp(-5)}] INFO: [App] Survives partial Remove throw" });

                using Form viewer = Logging.ShowLogViewerCore(activateOnShow: false, showInTaskbar: false, opacity: 0);
                var toolPanel = viewer.Controls.OfType<FlowLayoutPanel>().Single();
                var refreshBtn = toolPanel.Controls.OfType<Button>().First();
                brokenRtb!.FailRender = true;

                // M3: Controls.Remove(brokenRtb) 在实际移出集合后抛出通知异常 -> 新 TextBox 须保持在位且渲染完整日志，brokenRtb 须被释放防孤儿 HWND
                refreshBtn.PerformClick();

                Assert.Null(threadEx);
                Assert.True(brokenRtb.IsDisposed);
                Assert.Empty(viewer.Controls.OfType<RichTextBox>());
                var plainBox = viewer.Controls.OfType<TextBox>().Single();
                Assert.Contains("Survives partial Remove throw", plainBox.Text);
                Assert.DoesNotContain("Error: Simulated", plainBox.Text);
            }
            finally
            {
                Application.ThreadException -= onThreadEx;
                Program.ResetLifecycleStateForTest();
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = prevHealth;
                Logging.SwapLogFilePath(prevLogPath);
                Program.config = prevConfig;
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        private sealed class ThrowAfterRemoveRichTextBoxForm : Form
        {
            protected override bool ShowWithoutActivation => true;

            protected override ControlCollection CreateControlsInstance()
                => new ThrowAfterRemoveControlCollection(this);

            private sealed class ThrowAfterRemoveControlCollection : ControlCollection
            {
                public ThrowAfterRemoveControlCollection(Form owner) : base(owner) { }

                public override void Remove(Control? value)
                {
                    base.Remove(value);
                    if (value is RichTextBox)
                        throw new InvalidOperationException("Simulated AssignParent(null) notification failure after detach");
                }
            }
        }

        private sealed class FailingAddPlainTextBoxForm : Form
        {
            protected override bool ShowWithoutActivation => true;

            protected override ControlCollection CreateControlsInstance()
                => new RejectPlainTextBoxControlCollection(this);

            private sealed class RejectPlainTextBoxControlCollection : ControlCollection
            {
                public RejectPlainTextBoxControlCollection(Form owner) : base(owner) { }

                public override void Add(Control? value)
                {
                    if (value is TextBox)
                        throw new InvalidOperationException("Simulated Controls.Add failure for fallback TextBox");
                    base.Add(value);
                }
            }
        }

        private sealed class FailingResumeLayoutAfterSwapForm : Form
        {
            private bool threwAfterSwap;
            protected override bool ShowWithoutActivation => true;

            protected override void OnLayout(LayoutEventArgs levent)
            {
                base.OnLayout(levent);
                if (!threwAfterSwap && Controls.OfType<TextBox>().Any() && !Controls.OfType<RichTextBox>().Any())
                {
                    threwAfterSwap = true;
                    throw new InvalidOperationException("Simulated ResumeLayout failure after committed swap");
                }
            }
        }

        private sealed class DelayedInteractiveFailingRichTextBox : FailingHandleDestroyRichTextBox
        {
            public bool FailRender { get; set; }

            [System.Diagnostics.CodeAnalysis.AllowNull]
            public override string SelectedText
            {
                get => base.SelectedText;
                set
                {
                    if (FailRender && !string.IsNullOrEmpty(value))
                        throw new FileNotFoundException("Simulated interactive render missing assembly", "System.Text.Encoding.CodePages");
                    base.SelectedText = value ?? string.Empty;
                }
            }
        }
    }
}
