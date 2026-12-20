// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（2026-10-24）

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;   // ToggleButton（续传列表的真复选框）
using System.Windows.Data;                  // Binding（同上）
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;   // RenderTargetBitmap（主题切换的双快照）
using System.Windows.Threading;
using GeZi.Core.Api;
using GeZi.DownloadEngine;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.DownloadEngine.Storage;
using GeZi.DownloadEngine.Planning;
using GeZi.Services;
using System.Text.RegularExpressions;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using SelectionMode = System.Windows.Controls.SelectionMode;
using MessageBox = System.Windows.MessageBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Run = System.Windows.Documents.Run;
using TextTrimming = System.Windows.TextTrimming;
using DiagClock = System.Diagnostics.Stopwatch;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window
    {
        /// <summary>🚨 2026-11-07：引擎侧重复日志抑制器。</summary>
        private readonly Dictionary<string, int> _logDupCount = new Dictionary<string, int>();
        private readonly Dictionary<string, DateTime> _logDupSince = new Dictionary<string, DateTime>();

        /// <summary>去重字典的 key 上限（2026-12-04 优化），超过就整体清空一次。</summary>
        private const int MaxDupKeys = 2048;
        private readonly object _logDupGate = new object();
        private static readonly TimeSpan LogDupWindow = TimeSpan.FromSeconds(8);

        /// <summary>把一条日志归一成模板键：抹掉数字、分片 ID、十六进制串，保留中文骨架。</summary>
        private static string LogDupKey(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return "";
            string s = Regex.Replace(msg, @"[0-9a-fA-F]{6,}", "H");
            s = Regex.Replace(s, @"\d+", "N");
            return s.Length > 120 ? s.Substring(0, 120) : s;
        }

        /// <summary>这些是结果性信息，重复也必须每条都显示，不参与抑制。</summary>
        private static bool LogDupExempt(string msg)
        {
            if (string.IsNullOrEmpty(msg)) return true;
            return msg.IndexOf("全部完成", StringComparison.Ordinal) >= 0
                || msg.IndexOf("下载完成", StringComparison.Ordinal) >= 0
                || msg.IndexOf("已成功删除", StringComparison.Ordinal) >= 0
                || msg.IndexOf("删除并移除", StringComparison.Ordinal) >= 0
                || msg.IndexOf("已丢弃", StringComparison.Ordinal) >= 0
                || msg.IndexOf("任务已全部结束", StringComparison.Ordinal) >= 0
                || msg.IndexOf("收尾长度核对", StringComparison.Ordinal) >= 0
                || msg.IndexOf("内容校验", StringComparison.Ordinal) >= 0
                || msg.IndexOf("哈希复核", StringComparison.Ordinal) >= 0
                || msg.IndexOf("连接租约", StringComparison.Ordinal) >= 0;
        }

        /// <summary>日志**入队**，不直接写控件 —— 由 攒批刷入 LogBox。</summary>
        private void Log(string msg)
        {
            // 🚨2026-11-07：仅抑制白名单高频过程日志。
            if (IsDuplicateCandidate(msg))
            {
                string key = "ui:" + LogDupKey(msg);
                bool emit = false;
                string summary = null;
                lock (_logDupGate)
                {
                    // 2026-12-04：去重字典只增不减。
                    if (_logDupSince.Count > MaxDupKeys)
                    {
                        _logDupSince.Clear();
                        _logDupCount.Clear();
                    }

                    DateTime now = DateTime.UtcNow;
                    DateTime since;
                    if (!_logDupSince.TryGetValue(key, out since))
                    {
                        _logDupSince[key] = now;
                        _logDupCount[key] = 0;
                        emit = true;
                    }
                    else if ((now - since) >= TimeSpan.FromSeconds(45))
                    {
                        int n;
                        _logDupCount.TryGetValue(key, out n);
                        _logDupSince[key] = now;
                        _logDupCount[key] = 0;
                        emit = true;
                        if (n > 0) summary = "（同类 " + n + " 条已合并）";
                    }
                    else
                    {
                        int n;
                        _logDupCount.TryGetValue(key, out n);
                        _logDupCount[key] = n + 1;
                    }
                }
                if (summary != null) EnqueueLog(summary, detail: false);
                if (!emit) return;
            }
            EnqueueLog(msg, detail: false);
        }

        /// <summary>**诊断级**：只进诊断包（GeZi.log），「简单」和「详细」两个视图都不显示。</summary>
        private static bool IsDiagnosticOnly(string msg)
        {
            // 2026-12-05：判据归 GeZi.Core.Support.LogClassify。
            return GeZi.Core.Support.LogClassify.IsDiagnosticOnly(msg);
        }


        /// <summary>只有 White-list 之外的内容参与合并 —— 结果性信息（完成/删除/校验）重复也每条都留。</summary>
        private static bool IsDuplicateCandidate(string msg)
        {
            return !string.IsNullOrEmpty(msg) && !LogDupExempt(msg);
        }


        /// <summary>专业级日志：过程细节与内部状态（目录加载/缓存命中、连接分配、转存清理、 内部等待、界面小故障…）。</summary>
        private void LogDetail(string msg)
        {
            EnqueueLog(msg, detail: true);
        }


        /// <summary>这个网盘**当前允许**的并发天花板。</summary>
        private int MaxParallelFor(PanKind kind)
        {
            // 2026-12-05：判据归 DownloadPolicy。
            return UiPolicy.MaxParallelFor();
        }


        /// <summary>2026-11-05：这个网盘**实际**可用的并发连接数。</summary>
        private int ThreadsFor(PanKind kind)
        {
            return UiPolicy.ThreadsFor(kind);
        }

        /// <summary>全场总速上限（字节/秒）。</summary>
        private long TotalSpeedCapBytes
        {
            get { return UiPolicy.TotalSpeedCapBytes; }
        }

        /// <summary>🚨 2026-11-07：这个网盘的**默认**并发连接数（不看 per-pan 覆盖）。</summary>
        private int DefaultThreadsFor(PanKind kind)
        {
            return UiPolicy.DefaultThreadsFor(kind);
        }

        /// <summary>读取某网盘单独配置的 per-pan 覆盖值；0 = 无覆盖（回落默认基准）。</summary>
        private int ThreadsOverrideFor(PanKind kind)
        {
            return UiPolicy.ThreadsOverrideFor(kind);
        }

        /// <summary>每个网盘的「慢连接」绝对下限（字节/秒）。</summary>
        private static long SlowFloorFor(PanKind kind)
        {
            return DownloadPolicy.SlowFloorFor(kind);
        }


        /// <summary>引擎调试日志落盘的每秒上限。</summary>
        private const int DebugLogPerSecond = 200;

        private int _debugLogSecond;
        private int _debugLogCount;
        private int _debugLogDropped;

        /// <summary>把引擎的 [调试] 级日志写进 GeZi.log（不进界面），并做硬限流。</summary>
        private void AppendEngineDebugToDisk(string msg)
        {
            try
            {
                int now = Environment.TickCount / 1000;
                if (Volatile.Read(ref _debugLogSecond) != now)
                {
                    Interlocked.Exchange(ref _debugLogSecond, now);
                    Interlocked.Exchange(ref _debugLogCount, 0);
                    int dropped = Interlocked.Exchange(ref _debugLogDropped, 0);
                    if (dropped > 0)
                    {
                        FileLog.Write(GeZi.Core.Support.LogLevel.Trace,
                            "（上一秒有 " + dropped + " 条引擎调试日志因限流 "
                            + DebugLogPerSecond + " 条/秒被丢弃）");
                    }
                }

                if (Interlocked.Increment(ref _debugLogCount) > DebugLogPerSecond)
                {
                    Interlocked.Increment(ref _debugLogDropped);
                    return;
                }

                FileLog.Write(GeZi.Core.Support.LogLevel.Trace, msg);
            }
            catch
            {
                // 落盘失败不影响下载
            }
        }

        /// <summary>来自下载工作线程的日志。</summary>
        private void LogFromWorker(string msg)
        {
            // 🚨引擎「调试」级不上屏。
            // ⚠️2026-11-06：标签中文化，判据改 [调试]。
            if (msg != null && (msg.StartsWith("[调试]", StringComparison.Ordinal)
                                || msg.StartsWith("[debug]", StringComparison.Ordinal)))
            {
                AppendEngineDebugToDisk(msg);
                return;
            }

            // 🚨2026-11-07：重复抑制仅专业级。
            if (!LogDupExempt(msg))
            {
                string key = LogDupKey(msg);
                bool emit = false;
                string summary = null;
                lock (_logDupGate)
                {
                    DateTime now = DateTime.UtcNow;
                    DateTime since;
                    if (!_logDupSince.TryGetValue(key, out since))
                    {
                        _logDupSince[key] = now;
                        _logDupCount[key] = 0;
                        emit = true;                    // 窗口内第一条，正常显示
                    }
                    else if ((now - since) >= LogDupWindow)
                    {
                        int n;
                        _logDupCount.TryGetValue(key, out n);
                        _logDupSince[key] = now;
                        _logDupCount[key] = 0;
                        emit = true;                    // 新一轮的第一条
                        if (n > 0)
                            summary = "（同类 " + n + " 条已合并）";
                    }
                    else
                    {
                        int n;
                        _logDupCount.TryGetValue(key, out n);
                        _logDupCount[key] = n + 1;       // 抑制，仅计数
                    }
                }
                if (summary != null)
                    EnqueueLog(summary, detail: true);
                if (!emit)
                    return;
            }

            // 内核过程算专业级；日常只看结果（OnTaskUpdate）。
            EnqueueLog(msg, detail: true);
        }


        /// <summary>把攒下的日志一次性刷进 LogBox（由定时器在 UI 线程上调用）。</summary>
        private void FlushLogs()
        {
            // 🚨队列空≠已重建：上轮 dirty 仍留旧内容。
            if (_logQueue.IsEmpty && !_logViewDirty)
                return;

            var sb = new StringBuilder();
            LogLine item;
            int n = 0;
            // 单次 500 条。
            while (n < 500 && _logQueue.TryDequeue(out item))
            {
                _logAll.Add(item);   // 全量历史始终收（切「详细」要能补显）
                // 诊断级不上屏，专业级仅详细。
                if (!item.Trace && (_logVerbose || !item.Detail))
                {
                    sb.Append(item.Text).Append(Environment.NewLine);
                }
                n++;
            }

            // 先内存裁剪（或报重建）
            bool trimmed = TrimLogLines();

            // 🚨2026-11-22：AppendText 致行无限增长，
            if (!_logViewDirty && _logAll.Count - _logRenderedCount >= 200)
                _logViewDirty = true;

            if (!IsLogViewOnScreen())
            {
                // 无人看则不动控件，免 200ms 折行。
                _logViewDirty = true;
                return;
            }

            if (trimmed || _logViewDirty)
            {
                // 整体重建省一个数量级。
                _logViewDirty = false;
                RebuildLogBox();
                return;
            }

            if (sb.Length > 0)
            {
                // 可见时仅增量几百行。
                LogBox.AppendText(sb.ToString());
                LogBox.ScrollToEnd();
            }
        }


        /// <summary>日志框此刻是否**真的在屏幕上被人看着**。</summary>
        private bool IsLogViewOnScreen()
        {
            try
            {
                if (LogBox == null || !LogBox.IsVisible)
                    return false;
                if (WindowState == WindowState.Minimized)
                    return false;
                return IsVisible;
            }
            catch
            {
                return false;
            }
        }


        /// <summary>日志超过 时，从头部砍掉多余的整行。</summary>
        /// <returns>true = 确实砍掉了行（视图需要重建）；false = 没动。</returns>
        private bool TrimLogLines()
        {
            try
            {
                if (_logAll.Count <= LogMaxLines)
                    return false;
                // 一次腾一批。
                int target = LogMaxLines - TrimSweep;
                if (target < TrimSweep) target = TrimSweep;
                int cut = _logAll.Count - target;
                if (cut <= 0)
                    return false;
                _logAll.RemoveRange(0, cut);
                return true;
            }
            catch
            {
                return false;
            }
        }


        /// <summary>按当前模式（）重建 LogBox 文本。</summary>
        private void RebuildLogBox()
        {
            try
            {
                // 🚨🚨2026-11-07「切简要/详细卡」：
                // 🚨🚨2026-11-22「切详细卡两秒」：
                var visible = new List<LogLine>(LogVisibleMaxLines);
                int omitted = 0;
                for (int i = _logAll.Count - 1; i >= 0; i--)
                {
                    var l = _logAll[i];
                    if (l.Trace || (!_logVerbose && l.Detail)) continue;
                    if (visible.Count >= LogVisibleMaxLines) { omitted++; continue; }
                    visible.Add(l);
                }
                visible.Reverse();

                var sb = new StringBuilder();
                if (omitted > 0)
                {
                    sb.Append("…（更早的 ").Append(omitted)
                      .Append(" 行已省略，完整日志见 GeZi.log 与诊断包）").Append(Environment.NewLine);
                }
                for (int i = 0; i < visible.Count; i++)
                {
                    sb.Append(visible[i].Text).Append(Environment.NewLine);
                }
                string text = sb.ToString();
                _logRenderedCount = _logAll.Count;
                // 内容未变不重赋值。
                if (!string.Equals(LogBox.Text, text, StringComparison.Ordinal))
                {
                    LogBox.Text = text;
                    LogBox.ScrollToEnd();
                }
            }
            catch
            {
                // 重画失败停上一版；_logAll 未变，200 行后再 RebuildLogBox。
            }
        }

        /// <summary>启动时把 GeZi.log 的尾部灌回 ，让「上次关掉前的日志」还在。</summary>
        private void RestoreLogFromDisk()
        {
            try
            {
                // 🚨2026-11-03：启动清过期日志（留一天），先清后读。
                try { LogStore.PurgeOldLogs(); } catch { }

                var lines = LogStore.LoadTail(LogMaxLines);
                if (lines == null || lines.Count == 0) return;
                foreach (var raw in lines)
                {
                    if (string.IsNullOrEmpty(raw)) continue;
                    // 🚨2026-11-22：诊断级不回填。
                    if (raw.StartsWith("[诊] ", StringComparison.Ordinal))
                        continue;
                    bool detail = raw.StartsWith("[详] ", StringComparison.Ordinal);
                    _logAll.Add(new LogLine
                    {
                        Text = detail ? raw.Substring(4) : raw,
                        Detail = detail,
                    });
                }
                if (_logAll.Count > LogMaxLines)
                    _logAll.RemoveRange(0, _logAll.Count - LogMaxLines);
                RebuildLogBox();
            }
            catch
            {
                // LogStore.LoadTail/RebuildLogBox均兜底；最坏日志区空，GeZi.log仍在。
            }
        }


        /// <summary>日志档位分段控件（简要 / 详细）切换。</summary>
        private void OnLogLevelChanged(object sender, RoutedEventArgs e)
        {
            // 两 RadioButton 共用，认「详细」。
            bool verbose = LogVerboseRadio != null && LogVerboseRadio.IsChecked == true;
            if (verbose == _logVerbose) return;
            _logVerbose = verbose;
            RebuildLogBox();
        }


        /// <summary>导出诊断包：运行日志 + 环境信息 + 设置摘要（已脱敏）。</summary>
        private void OnExportDiagnosticsPack(object sender, RoutedEventArgs e)
        {
            try
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "导出诊断包",
                    Filter = "ZIP 压缩包|*.zip",
                    FileName = "GeZi-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip",
                    AddExtension = true,
                    OverwritePrompt = true,
                };
                if (dlg.ShowDialog(this) != true)
                    return;

                string logText = null;
                try
                {
                    // 🚨用 _logAll，勿 LogBox.Text（2026-11-01）。
                    var logSb = new StringBuilder();
                    for (int i = 0; i < _logAll.Count; i++)
                    {
                        var l = _logAll[i];
                        if (l == null) continue;
                        if (l.Detail) logSb.Append("[详] ");
                        logSb.Append(l.Text).Append(Environment.NewLine);
                    }
                    logText = logSb.ToString();
                }
                catch { logText = null; }

                // startup-error.log 堆栈入包，界面只显中文。
                try
                {
                    string fatalPath = System.IO.Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory, "startup-error.log");
                    if (System.IO.File.Exists(fatalPath))
                    {
                        var fatalLines = System.IO.File.ReadAllLines(fatalPath);
                        int take = Math.Min(fatalLines.Length, 400);
                        var fatalSb = new StringBuilder();
                        fatalSb.AppendLine();
                        fatalSb.AppendLine("===== startup-error.log（最近 " + take + " 行）=====");
                        for (int i = fatalLines.Length - take; i < fatalLines.Length; i++)
                            fatalSb.AppendLine(fatalLines[i]);
                        logText = (logText ?? "") + fatalSb.ToString();
                    }
                }
                catch
                {
                    // 补 startup-error.log 尾部；读不到少一节。
                }

                string version = "";
                try { version = typeof(MainWindow).Assembly.GetName().Version.ToString(); } catch { /* version 初始化为空串，程序集版本取不到时诊断包只是少一个版本号，其余字段照常写。 */ }

                var info = new List<KeyValuePair<string, string>>
                {
                    // 🚨2026-11-07：改报四家实际连接数，免误导。
                    new KeyValuePair<string, string>("并发连接数（夸克/UC/阿里/迅雷）",
                        string.Format("{0} / {1} / {2} / {3}",
                            ThreadsFor(PanKind.Quark), ThreadsFor(PanKind.Uc),
                            ThreadsFor(PanKind.Aliyun), ThreadsFor(PanKind.Xunlei))),
                    new KeyValuePair<string, string>("同时下载任务数", EffectiveConcurrentTasks().ToString()),
                    // 2026-12-04（T54）：生效值入包。
                    new KeyValuePair<string, string>("全场限速",
                        _settings.MaxTotalSpeedKb > 0 ? (_settings.MaxTotalSpeedKb + " KB/s") : "不限"),
                    new KeyValuePair<string, string>("慢连接下限（夸克/UC/阿里/迅雷）",
                        string.Format("{0} / {1} / {2} / {3}",
                            Util.FormatSize(SlowFloorFor(PanKind.Quark)),
                            Util.FormatSize(SlowFloorFor(PanKind.Uc)),
                            Util.FormatSize(SlowFloorFor(PanKind.Aliyun)),
                            Util.FormatSize(SlowFloorFor(PanKind.Xunlei)))),
                    new KeyValuePair<string, string>("机械盘并发上限", _settings.HddMaxConcurrency.ToString()),
                    new KeyValuePair<string, string>("下载目录", _settings.OutDir ?? ""),
                    // 2026-11-22：介质/落盘入包。
                    new KeyValuePair<string, string>("下载目录磁盘介质", DescribeOutDirMedia()),
                    new KeyValuePair<string, string>("落盘方式", DescribeStorageModeChoice()),
                    // 2026-11-01（B）：根目录框已删，改述历史残留。
                    new KeyValuePair<string, string>("历史分片残留目录",
                        _settings.PartsDirsKnown != null && _settings.PartsDirsKnown.Count > 0
                            ? string.Join("；", _settings.PartsDirsKnown)
                            : "(无)"),
                    new KeyValuePair<string, string>("自动清理", _settings.AutoClean ? "开" : "关"),
                    new KeyValuePair<string, string>("使用系统代理", _settings.UseSystemProxy ? "开" : "关"),
                    new KeyValuePair<string, string>("主题", _settings.Theme.ToString()),
                    new KeyValuePair<string, string>("已登录", string.IsNullOrEmpty(_settings.Who) ? "否" : "是"),
                    new KeyValuePair<string, string>("全局连接预算",
                        ThreadAllocator.DefaultBudget.ToString()),
                };

                // 🚨2026-10-26：原仅「已登录」，单网盘时代。
                info.Add(new KeyValuePair<string, string>("当前网盘",
                    IsLoggedInAny ? PanUrlParser.DisplayNameOf(_panAccount.ActiveKind) : "(未登录)"));
                info.Add(new KeyValuePair<string, string>("当前模式", ShareMode ? "分享链接" : "我的网盘"));
                foreach (var k in new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei })
                {
                    string state;
                    try
                    {
                        bool live = PanIsLive(k);
                        bool cred = HasPanCredential(k);
                        int count = AccountStore.LoadAll(k).Count;
                        state = (live ? "在线" : (cred ? "有凭证" : "未登录"))
                                + " · 账号 " + count + " 个";
                    }
                    catch (Exception ex)
                    {
                        state = "(读取失败: " + ex.Message + ")";
                    }
                    info.Add(new KeyValuePair<string, string>(
                        PanUrlParser.DisplayNameOf(k), state));
                }

                // 2026-12-04：现场快照，补日志所缺状态。
                info.Add(new KeyValuePair<string, string>("资源快照", DiagProbe.DescribeResources()));
                string slow = DiagProbe.DescribeRecentSlowOps();
                info.Add(new KeyValuePair<string, string>("最近慢操作",
                    string.IsNullOrEmpty(slow) ? "(无)" : slow.TrimStart('；')));

                try
                {
                    int index = 0;
                    foreach (var t in _tasks)
                    {
                        if (index >= 30) break;
                        if (t == null) continue;

                        bool interesting =
                            !string.IsNullOrEmpty(t.Error)
                            || (t.State == JobState.Downloading && t.Speed < 1)
                            || t.State == JobState.Paused
                            || t.State == JobState.Cancelling;
                        if (!interesting) continue;

                        index++;
                        info.Add(new KeyValuePair<string, string>(
                            "任务现场 " + index.ToString("00"),
                            string.Format("{0} | {1} | {2} | {3}/{4} | {5}/s | 连接 {6} | {7}",
                                t.Name, t.PanGroup, t.State,
                                Util.FormatSize(t.Done), Util.FormatSize(t.Total),
                                Util.FormatSize((long)t.Speed),
                                t.ActiveConnections,
                                string.IsNullOrEmpty(t.Error) ? "(无错误)" : t.Error)));
                    }
                }
                catch
                {
                    // 现场尽量采集，失败少几条。
                }

                // 🚨2026-12-07：GeZi.log 入包；runtime.log 仅界面文本，验证码/换链细节只在此；脱敏归 DiagnosticsPack。
                string detailLog = null;
                try
                {
                    var tail = LogStore.LoadTail(5000);
                    if (tail != null && tail.Count > 0)
                        detailLog = string.Join(System.Environment.NewLine, tail);
                }
                catch
                {
                    // 读不到少 detail.log。
                }

                string path = DiagnosticsPack.Create(dlg.FileName, "鸽子下载 GeZi", version, logText, info, detailLog);
                LogDetail("诊断包已导出: " + path);
            }
            catch (Exception ex)
            {
                LogDetail("导出诊断包失败: " + ex.Message);
            }
        }


        /// <summary>诊断包用：下载目录的磁盘介质一句话（含 USB 总线判定）。</summary>
        private string DescribeOutDirMedia()
        {
            try
            {
                string dir = _settings?.OutDir;
                if (string.IsNullOrEmpty(dir)) return "(下载目录未设置)";

                var kind = DiskMedia.DetectForPath(dir);
                bool usb = DiskMedia.IsUsbAttached(dir);
                return DiskMedia.Describe(kind) + (usb ? "，走 USB 总线" : "");
            }
            catch (Exception ex)
            {
                return "(探测失败: " + ex.Message + ")";
            }
        }

        /// <summary>诊断包用：落盘方式当前是「自动」还是「用户固定」、以及最终会走哪个。</summary>
        private string DescribeStorageModeChoice()
        {
            try
            {
                // 2026-11-22：顺序写下架，恒共写。
                return "共写（先按大小预分配、分段写入；落盘方式已无其它选项）";
            }
            catch (Exception ex)
            {
                return "(读取失败: " + ex.Message + ")";
            }
        }

        /// <summary>把「会等网络 / 扫磁盘」的按钮统一置灰，避免请求期间被重复触发。</summary>
        /// <remarks>
        /// ⚠️ 会**跳过正在显示加载态的按钮** —— 那些按钮由 <see cref="BeginBusy"/> 自己管，
        /// 它们要保持原色（加载态要看得清），不能被这里按成 0.45 透明度的"禁用"样子。
        /// </remarks>
        private void SetBusy(bool busy)
        {
            foreach (var b in new[] { ParseBtn, DownloadSelBtn, DownloadAllBtn,
                                      DriveRefreshBtn, DriveUpBtn, FetchLinksBtn })
            {
                if (b == null) continue;
                // 可终止态须可点（SetBusy外不影响IsEnabled）。
                if (_busyButtons.Contains(b)) continue;
                b.IsEnabled = !busy;
            }
        }


        /// <summary>进入加载态前的原始 Content，退出时原样还原（含图标等复杂内容）。</summary>
        private readonly Dictionary<Button, object> _busySavedContent = new Dictionary<Button, object>();


        /// <summary>取一个计时基准，配合 用。</summary>
        private static long BusyClock()
        {
            return DiagClock.GetTimestamp();
        }


        /// <summary>把按钮切成「加载中」：内容换成 小转圈 + 短文案，并阻止重复点击。</summary>
        /// <returns>false = 该按钮已在加载中，本次点击应**直接丢弃**。</returns>
        /// <remarks>
        /// ⚠️ 这里**故意不动 IsEnabled**：按钮样式在 IsEnabled=False 时会把底色压到
        /// 0.45 透明度，那样加载态看起来是"被禁用"而不是"在忙"，转圈也会一起变淡。
        /// 所以改用 `IsHitTestVisible=false` 挡鼠标 + `_busyButtons` 挡键盘（焦点在按钮上
        /// 按空格仍会触发 Click，靠集合兜住）。同时 <see cref="SetBusy"/> 会跳过它。
        /// </remarks>
        private bool BeginBusy(Button btn, string busyText)
        {
            return BeginBusy(btn, busyText, cancelable: false);
        }


        /// <summary>把按钮切成「加载中」（可终止版）。</summary>
        /// <param name="cancelable">true = **保持按钮可点**，用于"入队"这类可能长时间卡住的流程 —— 再点一次即触发终止（见 ）。</param>
        private bool BeginBusy(Button btn, string busyText, bool cancelable)
        {
            if (btn == null) return true;                 // 没有按钮就只当普通执行
            if (_busyButtons.Contains(btn)) return false; // 已在加载 → 拒绝重入

            _busyButtons.Add(btn);
            _busySavedContent[btn] = btn.Content;
            // 冻结最小宽度。
            if (btn.ActualWidth > 0)
                btn.MinWidth = Math.Max(btn.MinWidth, btn.ActualWidth);
            btn.Content = UiBusy.BuildContent(busyText, btn);
            // 可终止仍可点；普通态挡重入。
            btn.IsHitTestVisible = cancelable;
            return true;
        }


        /// <summary>退出加载态、还原按钮内容（并保证加载态至少显示了 ）。</summary>
        private async Task EndBusyAsync(Button btn, long startedTicks)
        {
            if (btn == null) return;

            long elapsedMs = (DiagClock.GetTimestamp() - startedTicks) * 1000L / DiagClock.Frequency;
            int remain = MinBusyMs - (int)elapsedMs;
            if (remain > 0)
                await Task.Delay(remain);

            if (_busySavedContent.TryGetValue(btn, out var saved))
                btn.Content = saved;
            _busySavedContent.Remove(btn);
            _busyButtons.Remove(btn);
            // 还原后可点（含临时收回）。
            btn.IsHitTestVisible = true;
        }


        /// <summary>造一个"小转圈"（缺口圆弧 + 无限旋转）。</summary>
        private static ShapePath MakeSpinner()
        {
            return UiBusy.MakeSpinner();
        }


        /// <summary>窗口不可见（藏在托盘）时用托盘气泡报一句；窗口可见时不弹 —— 界面上本来就能看到结果，再弹气泡是重复打扰。</summary>
        private void NotifyIfHidden(string title, string text)
        {
            try
            {
                if (IsVisible) return;
                _tray?.ShowBalloon(title, text);
            }
            catch
            {
                // _tray 空操作且自带 catch；失败少气泡。
            }
        }


        /// <summary>列表底部那行提示：还有没加载完的就说清楚。</summary>
        private void UpdateDirMoreHint()
        {
            // 删「已显示 N 项」提示，分页保留。
            if (FileMoreHint != null) FileMoreHint.Visibility = Visibility.Collapsed;
        }


        /// <summary>把分配结果写进日志（只在"不是所有任务都一样"时打，避免刷屏）。</summary>
        private void LogAllocation(int[] threads)
        {
            if (threads == null || threads.Length <= 1) return;
            bool uniform = true;
            for (int i = 1; i < threads.Length; i++)
                if (threads[i] != threads[0]) { uniform = false; break; }
            if (uniform)
            {
                LogDetail(string.Format("本批 {0} 个文件，每个 {1} 路并发。",
                    threads.Length, threads[0]));
                return;
            }
            var sb = new StringBuilder();
            for (int i = 0; i < threads.Length && i < 12; i++)
            {
                if (i > 0) sb.Append('、');
                sb.Append(threads[i]);
            }
            if (threads.Length > 12) sb.Append("…");
            LogDetail(string.Format(
                "已按文件大小分配连接数（总预算 {0}）：{1} —— 大文件多分、小文件少分，每文件不低于 {2} 路。",
                DownloadConnBudget, sb, MinThreadsPerFile));
        }


        private void OnDiagnostics(DiagnosticsSnapshot snap)
        {
            if (snap == null) return;
            // 须先封送 UI。
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action<DiagnosticsSnapshot>(OnDiagnostics), snap);
                return;
            }
            try
            {
                string key = string.IsNullOrEmpty(snap.Name) ? "(未命名)" : snap.Name;
                _diagLatest[key] = snap;

                // 匹配键用完整路径。
                TaskItem hit = null;
                foreach (var t in _tasks)
                {
                    if (t == null || t.Job == null) continue;
                    if (!string.IsNullOrEmpty(snap.Dest)
                        && string.Equals(t.Job.Dest, snap.Dest, StringComparison.OrdinalIgnoreCase))
                    {
                        hit = t;
                        break;
                    }
                }
                if (hit == null && !string.IsNullOrEmpty(snap.Name))
                {
                    foreach (var t in _tasks)
                    {
                        if (t != null && t.Name == snap.Name) { hit = t; break; }
                    }
                }
                if (hit != null)
                {
                    hit.ActiveConnections = snap.ActiveConnections;
                    hit.WorkerCount = snap.WorkerCount;
                    // 快照停滞即永久记一次。
                    if (snap.Stalled) hit.StalledOnce = true;
                }
            }
            catch
            {
                // ActiveConnections/WorkerCount下次覆盖。
            }
        }


        // 2026-11-02：诊断面板已删。



        // ---- 播放器探测 ----

        /// <summary>刷新设置页的播放器状态文案（同步版，供启动阶段调用）。</summary>
        private void RefreshPlayerStatus()
        {
            ApplyPlayerStatus(PlayerLocator.Find());
            // 2026-12-06：还看下载盘类型。
            RefreshPlayerHddMask();
            AlignSettingsColumns();
        }


        /// <summary>
        /// 2026-12-20（用户）：按**右列实测高度**把播放器卡补到同一高度，不再靠肉眼猜 padding。
        /// 布局完成后再量（DispatcherPriority.Loaded），量到的差直接给 MinHeight。
        /// </summary>
        private void AlignSettingsColumns()
        {
            if (SettingsLeftCol == null || SettingsRightCol == null || PlayerCardBorder == null)
                return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (!SettingsLeftCol.IsVisible) return;

                    double right = SettingsRightCol.ActualHeight;
                    double left = SettingsLeftCol.ActualHeight;
                    if (right <= 0 || left <= 0) return;

                    var host = PlayerCardBorder.Parent as FrameworkElement;
                    double hostH = host != null ? host.ActualHeight : PlayerCardBorder.ActualHeight;
                    if (hostH <= 0) return;

                    double others = left - hostH;
                    double want = right - others;
                    if (want < 80) return;                  // 右列反而更矮：不强行拉
                    if (want <= hostH + 1) return;          // 已经够高

                    PlayerCardBorder.MinHeight = PlayerCardBorder.ActualHeight + (want - hostH);
                }
                catch
                {
                    // 量不到就保持现有高度，不影响页面其余部分。
                }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>下载目录在机械盘上时，把播放器卡整块做「不可用」处理。</summary>
        private void RefreshPlayerHddMask()
        {
            if (PlayerHddVeil == null || PlayerHddHint == null || PlayerCardContent == null) return;
            try
            {
                string dir = (_settings != null ? _settings.OutDir : null ?? "").Trim();
                if (dir.Length == 0) dir = EffectiveOutDir();

                // 原判 Hdd，Unknown 不遮；
                bool hdd = GeZi.DownloadEngine.Storage.DiskMedia.TreatsAsHdd(dir);

                PlayerHddVeil.Visibility = hdd ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                PlayerHddHint.Visibility = hdd ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
                if (hdd)
                {
                    PlayerCardContent.Opacity = 0.35;
                    var blur = PlayerCardContent.Effect as System.Windows.Media.Effects.BlurEffect;
                    if (blur == null)
                    {
                        blur = new System.Windows.Media.Effects.BlurEffect
                        {
                            KernelType = System.Windows.Media.Effects.KernelType.Gaussian,
                            Radius = 6,
                        };
                        PlayerCardContent.Effect = blur;
                    }
                    blur.Radius = 6;
                }
                else
                {
                    PlayerCardContent.Opacity = 1.0;
                    PlayerCardContent.Effect = null;
                }
            }
            catch
            {
                // 显示层：探测失败按可用，勿封播放器。
            }
        }


        /// <summary>把探测结果落到 UI —— 纯 UI 操作，必须在 UI 线程调用。</summary>
        /// <remarks>
        /// 🚨 2026-11-04 播放器卡重做后，状态拆成三个控件：
        ///   · <c>PlayerStatusText</c> —— 一句结论（「VLC 已就绪」/「未检测到 VLC」）；
        ///   · <c>PlayerPathText</c>  —— 路径或补充说明（一行灰字，超长省略号）；
        ///   · <c>PlayerStatusDot</c> —— 状态圆点（绿=可用，橙=降级）。
        /// 旧版把「结论 + 路径 + 长篇解释」全塞进一个 TextBlock，字号一样、读起来是一坨。
        /// </remarks>
        private void ApplyPlayerStatus(PlayerLocator.Player p)
        {
            try
            {
                if (p == null)
                {
                    // 🚨仅提 VLC（2026-10-04）：余者未适配。
                    PlayerStatusText.Text = "未检测到 VLC";
                    if (PlayerPathText != null)
                    {
                        PlayerPathText.Text = "「打开」将回退到系统默认程序，边下边播未必可用"
                            + "（系统自带播放器通常打不开还没下完的文件）。";
                        PlayerPathText.ToolTip = PlayerPathText.Text;
                    }
                    if (PlayerStatusDot != null)
                    {
                        PlayerStatusDot.SetResourceReference(
                            System.Windows.Shapes.Shape.FillProperty, "WarningBrush");
                    }
                    GetVlcBtn.Visibility = System.Windows.Visibility.Visible;
                }
                else
                {
                    PlayerStatusText.Text = "VLC 已就绪";
                    if (PlayerPathText != null)
                    {
                        PlayerPathText.Text = p.ExePath ?? "";
                        PlayerPathText.ToolTip = p.ExePath;
                    }
                    if (PlayerStatusDot != null)
                    {
                        PlayerStatusDot.SetResourceReference(
                            System.Windows.Shapes.Shape.FillProperty, "SuccessBrush");
                    }
                    GetVlcBtn.Visibility = System.Windows.Visibility.Collapsed;
                }
            }
            catch (Exception ex)
            {
                if (PlayerStatusText != null) PlayerStatusText.Text = "检测播放器失败";
                if (PlayerPathText != null)
                {
                    PlayerPathText.Text = ex.Message;
                    PlayerPathText.ToolTip = ex.Message;
                }
                if (PlayerStatusDot != null)
                {
                    PlayerStatusDot.SetResourceReference(
                        System.Windows.Shapes.Shape.FillProperty, "DangerBrush");
                }
            }
        }


        /// <summary>把 传入的色值字符串解析成**跟随主题**的画刷。</summary>
        private System.Windows.Media.Brush ResolveStatusBrush(string colorHex)
        {
            string token = null;
            if (!string.IsNullOrEmpty(colorHex))
            {
                string h = colorHex.TrimStart('#').ToUpperInvariant();
                if (h == "333" || h == "333333" || h == "1F2430") token = "TextSecondaryBrush";
                else if (h == "1B6FB8" || h == "4F6BED") token = "PrimaryBrush";
                else if (h == "C0392B" || h == "EF4444") token = "DangerBrush";
                else if (h == "2E7D32" || h == "10B981") token = "SuccessBrush";
            }

            if (token != null)
            {
                var b = TryFindResource(token) as System.Windows.Media.Brush;
                if (b != null) return b;
            }

            try
            {
                var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter
                    .ConvertFromString(colorHex);
                return new System.Windows.Media.SolidColorBrush(c);
            }
            catch
            {
                // 失败落 TextPrimaryBrush，仍可读。
            }

            return (TryFindResource("TextPrimaryBrush") as System.Windows.Media.Brush)
                   ?? System.Windows.Media.Brushes.Black;
        }


        /// <summary>按文案与颜色推断该用哪个状态图标。</summary>
        private static System.Windows.Media.Geometry PickStatusIcon(
            string text, string colorHex, out System.Windows.Media.Brush brush)
        {
            text = text ?? "";
            bool bad = colorHex != null &&
                       (colorHex.IndexOf("C0392B", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        colorHex.IndexOf("EF4444", StringComparison.OrdinalIgnoreCase) >= 0);
            bool good = colorHex != null &&
                        (colorHex.IndexOf("2E7D32", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         colorHex.IndexOf("10B981", StringComparison.OrdinalIgnoreCase) >= 0);

            bool pending = text.Contains("正在") || text.Contains("等待") ||
                           text.Contains("请用") || text.Contains("获取二维码");

            string key;
            if (good || text.Contains("成功")) { key = "IconCheckCircle"; }
            else if (bad || text.Contains("失败") || text.Contains("失效") || text.Contains("超时"))
            { key = "IconXCircle"; }
            else if (pending) { key = "IconClock"; }
            else if (text.Contains("已扫码") || text.Contains("已确认")) { key = "IconCheck"; }
            else { key = "IconInfo"; }

            brush = (System.Windows.Media.Brush)System.Windows.Application.Current
                .FindResource(good ? "SuccessBrush" : (bad ? "DangerBrush" : "TextSecondaryBrush"));
            return (System.Windows.Media.Geometry)System.Windows.Application.Current.FindResource(key);
        }
    }
}
