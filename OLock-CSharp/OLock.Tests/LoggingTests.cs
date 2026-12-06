using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using OLock;

namespace OLock.Tests
{
    // 日志过期清理的行过滤逻辑测试
    [Collection("GlobalState")]
    public class LoggingTests
    {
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
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            try
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.logFontFactory = () =>
                {
                    capturedFont = new Font("Consolas", 9f);
                    return capturedFont;
                };
                File.WriteAllLines(tempLog, new[]
                {
                    "[2026-12-06 15:41:09] INFO: [App] Hello viewer",
                    "[2026-12-06 15:41:10] ERROR: [App] Sample error"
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
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenRuntimeUnhealthy_SkipsRichTextBoxAndUsesFunctionalTextBoxFallback()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_fallback_{Guid.NewGuid():N}.log");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            int rtbFactoryCalls = 0;
            try
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => false;
                Logging.richTextBoxFactory = () => { rtbFactoryCalls++; return new RichTextBox(); };
                File.WriteAllLines(tempLog, new[]
                {
                    "[2026-12-06 15:41:00] DEBUG: [Monitor] Debug line",
                    "[2026-12-06 15:41:05] INFO: [Monitor] Info line alpha",
                    "[2026-12-06 15:41:09] ERROR: [App] Error line beta"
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
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenRichTextBoxThrows_LatchesUnavailableToPreventSecondClickCrash()
        {
            string tempLog = Path.Combine(Path.GetTempPath(), $"olock_viewer_latch_{Guid.NewGuid():N}.log");
            string? prevLogPath = Logging.SwapLogFilePath(tempLog);
            var prevHealth = Program.sharedRuntimeHealthProbe;
            int rtbFactoryCalls = 0;
            try
            {
                Logging.ResetLogViewerStateForTest();
                Program.sharedRuntimeHealthProbe = () => true;
                Logging.richTextBoxFactory = () =>
                {
                    rtbFactoryCalls++;
                    throw new FileNotFoundException("Could not load file or assembly", "System.Diagnostics.FileVersionInfo");
                };
                File.WriteAllLines(tempLog, new[] { "[2026-12-06 15:41:09] INFO: [App] Latch test" });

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
                try { if (File.Exists(tempLog)) File.Delete(tempLog); } catch { }
            }
        }

        [Fact]
        public void ShowLogViewer_WhenConstructionThrows_DisposesFontAndLeavesNoActiveViewer()
        {
            var prevHealth = Program.sharedRuntimeHealthProbe;
            Font? capturedFont = null;
            try
            {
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
            }
        }
    }
}
