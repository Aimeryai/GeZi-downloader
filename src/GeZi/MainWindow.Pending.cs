// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// ---- 本文件是 MainWindow 的 partial 之一（代码规范化拆分，2026-10-24） ----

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
using GeZi.DownloadEngine.Planning;
using GeZi.Core.Models;
using GeZi.Core.Support;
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
        /// <summary>🚨🚨 2026-11-07 修「下载途中右键删除并移除，未完成记录还在、续传文件没删掉」： 删除时任务行被 RemoveTaskRow 从 _tasks 移除，SyncPending 的第 ③ 段 「保留磁盘上有、但这…</summary>
        private static readonly Dictionary<string, DateTime> _deletedPendingDests =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        /// <summary>标记某条记录的 Dest 已被用户删除并移除，SyncPending 不再保留它。</summary>
        private static void MarkPendingDeleted(string dest)
        {
            if (string.IsNullOrEmpty(dest)) return;
            lock (_deletedPendingDests)
            {
                // 顺手清掉过期项，集合不会随使用时长无限增长。
                var now = DateTime.UtcNow;
                var expired = _deletedPendingDests
                    .Where(kv => (now - kv.Value).TotalSeconds > 60)
                    .Select(kv => kv.Key).ToList();
                foreach (var k in expired) _deletedPendingDests.Remove(k);
                _deletedPendingDests[dest] = now;
            }
        }

        /// <summary>判断某条磁盘记录是否属于「已被删除并移除」的任务。</summary>
        private static bool WasPendingDeleted(string dest)
        {
            if (string.IsNullOrEmpty(dest)) return false;
            lock (_deletedPendingDests)
            {
                DateTime at;
                if (!_deletedPendingDests.TryGetValue(dest, out at)) return false;
                // 超期后不再拦截：用户可能重新下载同一个路径，那是一条全新任务。
                return (DateTime.UtcNow - at).TotalSeconds <= 60;
            }
        }

        /// <summary>把当前"未完成"的任务（排队/下载/暂停）写进持久化记录， 已完成的从记录里移除。</summary>
        /// <remarks>
        /// 🚨 2026-10-28：这里**必须合并，不能整体覆盖**。
        /// <para>
        /// 原来只遍历 <c>_tasks</c> 就 <c>SetPending(list)</c>，而 <c>_tasks</c> 里**没有**
        /// 那些「启动时弹续传框、用户点了稍后再说」的任务 —— 它们只存在于磁盘记录里。
        /// 于是只要列表发生任何一次增删（<c>_tasks.CollectionChanged</c> 直接挂在这里），
        /// 整份记录就被只含当前可见任务的列表覆盖掉：未完成任务入口消失、
        /// 分片全部变成永远没人回收的孤儿。
        /// </para>
        /// <para>
        /// 现在的语义是「**以 _tasks 为准做增量**」：
        /// ① <c>_tasks</c> 里非终态的任务 → 写入/更新；
        /// ② <c>_tasks</c> 里已经到终态的任务 → 不再写入（等于从记录里删掉）；
        /// ③ 记录里存在、但 <c>_tasks</c> 里**根本没有对应行**的 → 原样保留。
        /// </para>
        /// <para>
        /// ③ 是这次修复的关键：没有对应行不代表任务没了，只代表它这一轮没被载入。
        /// 用 <c>Dest</c> 做键（下载路径由 <c>UniquePath</c> 保证唯一），
        /// 不用 Name —— 同名不同路径的任务是合法的。
        /// </para>
        /// <para>
        /// ⚠️ <c>Cancelling</c> 必须算「非终态」：用户点取消后引擎正在
        /// <c>ClearPartial</c> 清分片，此时强杀进程 → 记录被丢掉、分片却没清完 →
        /// 那几 GB 分片和半截目标文件从此没有任何入口能看到、也永远不会被回收。
        /// </para>
        /// </remarks>
        private void SyncPending()
        {
            // 2026-12-04：包一层计时。它是 UI 线程上最重的一段（遍历任务 + 读写 state.json），
            // 超过 150ms 会记 [慢操作]，卡顿时看门狗会把它带进 [卡顿] 那一行里。
            DiagProbe.Measure("SyncPending", SyncPendingCore);
        }

        private void SyncPendingCore()
        {
            try
            {
                // 🚨 先算「状态分布」轻量指纹，没变就直接返回。
                int nQueued = 0, nDown = 0, nPaused = 0, nCancel = 0;
                foreach (var t in _tasks)
                {
                    switch (t.State)
                    {
                        case JobState.Queued: nQueued++; break;
                        case JobState.Downloading: nDown++; break;
                        case JobState.Paused: nPaused++; break;
                        case JobState.Cancelling: nCancel++; break;
                    }
                }
                // 🚨 Queued 与 Downloading 合并计数：pending 记录里两者的**内容完全相同**
                int light = _tasks.Count * 100000 + (nQueued + nDown) * 1000 + nPaused * 10 + nCancel;
                if (light == _pendingLightSig)
                    return;
                _pendingLightSig = light;

                // 🚨 顺次取链期间：每块 30 个入队都会让 _tasks.Count 变一次 →
                if (_pendingSuppress > 0 && ++_pendingSkipped < _pendingSkipLimit)
                    return;
                _pendingSkipped = 0;

                var sb = new StringBuilder();
                var list = new List<PendingTask>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // ⚠️ 必须在重建列表**之前**读：SyncPending 每轮都会 new PendingTask，
                List<PendingTask> existing = null;
                try { existing = HistoryStore.GetPending(); }
                catch
                {
                    // HistoryStore.GetPending 读失败会隔离坏文件并返回空表、不会抛；existing 为 null 时创建时间回退为「本次会话新建」，账号指纹由本轮扫描补。
                }
                var createdAtOf = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                // 同一 Dest 已记录的账号指纹（任务归属一经确定就不再变）
                var accountTagOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (existing != null)
                {
                    foreach (var old in existing)
                    {
                        if (old == null || string.IsNullOrEmpty(old.Dest)) continue;
                        if (old.CreatedAtTicks > 0 && !createdAtOf.ContainsKey(old.Dest))
                            createdAtOf[old.Dest] = old.CreatedAtTicks;
                        if (!string.IsNullOrEmpty(old.AccountTag) && !accountTagOf.ContainsKey(old.Dest))
                            accountTagOf[old.Dest] = old.AccountTag;
                    }
                }
                long nowTicks = DateTime.Now.Ticks;

                foreach (var t in _tasks)
                {
                    // 更新包下载不持久化：跨重启续传没有意义，且避免 Pending 信息残缺
                    if (t.Job.SkipPersist)
                        continue;
                    // 🚨🚨 2026-11-14 改：把 Failed 也纳入持久化。
                    // 原来只存 Queued/Downloading/Paused/Cancelling，失败任务**完全不入库**，
                    if (t.State == JobState.Queued || t.State == JobState.Downloading
                        || t.State == JobState.Paused || t.State == JobState.Cancelling
                        || t.State == JobState.Failed)
                    {
                        // 签名里带 Dest：原来只有 Name|State，导致同一任务换了落盘路径
                        sb.Append(t.Name).Append('|').Append(t.State)
                          .Append('|').Append(t.Job.Dest).Append(';');
                        var pi = t.Job.Pending;
                        list.Add(new PendingTask
                        {
                            Name = t.Name,
                            Dest = t.Job.Dest,
                            Url = t.Job.Url,
                            Fid = pi?.Fid,
                            Token = pi?.Token,
                            FromShare = pi?.FromShare ?? false,
                            // 🚨🚨 2026-11-02 修「重启后续传只有 4 条线程」的**真正根因**。
                            // 否则回落到 PendingInfo.Size（取链时拿到的真实大小）。
                            Size = t.Total > 0 ? t.Total : (pi != null ? pi.Size : 0),
                            StreamPlay = true,      // 共写模式已删除，恒可边下边播
                            StreamPlayMode = true,
                            Status = t.StatusText,
                            // 🚨 2026-11-22：失败原因也要落盘。
                            // 原来只写「失败」两个字，用户重开软件只能看到「这条不能续传」，
                            ResumeHint = t.State == JobState.Failed ? (t.Error ?? "") : "",
                            // 直链 + 请求头（加密）：断网/取链失败时的兜底，见 LinkSnapshot 的注释。
                            LinkSnapshot = GeZi.Core.Support.LinkSnapshot.Pack(
                                t.Job.Url, t.Job.Cookie, t.Job.Referer,
                                t.Job.UserAgent, t.Job.Origin),
                            // ---- 续传所需（重启后重取链）----
                            PwdId = pi?.PwdId,
                            Stoken = pi?.Stoken,
                            Passcode = pi?.Passcode,
                            RelDir = pi?.RelDir,
                            // 自动重解析分享的上下文（stoken 过期自愈用）
                            StartFid = pi?.StartFid,
                            ShareRelDir = pi?.ShareRelDir,
                            Md5 = pi?.Md5,
                            Sha1 = pi?.Sha1,
                            Sha256 = pi?.Sha256,
                            // 来源网盘：0=夸克。续传时据此选客户端，不能丢。
                            PanKindValue = pi?.PanKind ?? 0,
                            // ==================== 2026-11-03：续传信息补全 ====================
                            Source = (int)ResolvePendingSource(pi),
                            ShareUrl = pi?.ShareUrl,
                            SavedFid = pi?.SavedFid,
                            // 2026-11-05：沿用磁盘上的原始创建时刻，只有全新任务才用现在。
                            // ⚠️ 不能用内联 out 声明（老语言版本不支持），先查再取。
                            CreatedAtTicks = CreatedAtFor(createdAtOf, t.Job.Dest, nowTicks),
                            // 同一个 Dest 已有旧记录时**沿用旧 Tag** —— 任务中途换账号不能改归属，
                            // 否则续传点还在、却已经认不出是谁的下载了。
                            AccountTag = AccountTagFor(accountTagOf, t.Job.Dest, pi),
                        });
                        if (!string.IsNullOrEmpty(t.Job.Dest))
                            seen.Add(t.Job.Dest);
                    }
                }

                // 🚨🚨 2026-11-06 修「全部下完了，右上角还挂着未完成 1」：
                // **Failed 绝不能排除**（2026-11-14 改）：失败任务现在会进 list 持久化，
                var terminalDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in _tasks)
                {
                    if (t?.Job == null || string.IsNullOrEmpty(t.Job.Dest)) continue;
                    if (t.State == JobState.Completed || t.State == JobState.Cancelled)
                        terminalDests.Add(t.Job.Dest);
                }

                // ③ 保留磁盘上有、但这一轮没进 _tasks 的记录。
                if (existing != null)
                {
                    foreach (var old in existing)
                    {
                        if (old == null) continue;
                        if (string.IsNullOrEmpty(old.Dest)) continue;
                        if (seen.Contains(old.Dest)) continue;
                        // 用户明确「删除并移除」过 → 无论磁盘记录状态如何，一律不再捡回来。
                        // （2026-11-07 实测：删完又冒出「已暂停」，state.json 残留一条）
                        if (WasPendingDeleted(old.Dest)) continue;
                        // 对应任务已经终态 → 这条待续记录已无意义，丢弃。
                        if (terminalDests.Contains(old.Dest)) continue;
                        // 同一份记录里也不能出现两条相同 Dest（历史脏数据兜底）
                        if (!seen.Add(old.Dest)) continue;
                        list.Add(old);
                    }
                }

                string sig = sb.ToString();
                // 记录条数也要进签名：③ 那部分变化不会体现在 sb 里，
                // 不带上就会「保留了新记录但签名没变 → 不写盘」。
                if (existing != null && existing.Count != list.Count)
                    sig += "#" + list.Count;
                // 🚨 2026-11-06：有任务刚进入终态时，必须强制写一次盘。
                // 否则「本轮清空了非终态任务、但磁盘旧记录被 ③ 排除掉」这种变化
                if (terminalDests.Count > 0)
                    sig += "#T" + terminalDests.Count;
                if (sig == _pendingSig)
                    return;
                _pendingSig = sig;
                HistoryStore.SetPending(list);
                // 2026-11-04：静音机制已整体废弃（见 Settings.PendingReminderMuted 的注释），
                // 这里不再需要「指纹比对 → 清静音」那段逻辑，直接刷新入口即可。
                RefreshPendingEntry();
            }
            catch
            {
                // 不能静默（写盘失败已有 [state] Detail，但 _pendingSig 在写盘前就更新，同指纹会被早退吞掉、不再重试）：应让 SetPending 返回 bool 并仅在成功后更新 _pendingSig。
            }
        }


        /// <summary>查这条任务的原始创建时刻；磁盘上没有（= 本次会话新建）才用当前时间。</summary>
        private static long CreatedAtFor(Dictionary<string, long> map, string dest, long nowTicks)
        {
            long born;
            if (!string.IsNullOrEmpty(dest) && map.TryGetValue(dest, out born) && born > 0)
                return born;
            return nowTicks;
        }

        /// <summary>算出这条任务应当记录的「账号指纹」。</summary>
        private string AccountTagFor(Dictionary<string, string> oldTags, string dest, PendingInfo pi)
        {
            string tag;
            if (!string.IsNullOrEmpty(dest) && oldTags.TryGetValue(dest, out tag) && !string.IsNullOrEmpty(tag))
                return tag;
            if (pi != null && !string.IsNullOrEmpty(pi.AccountTag))
                return pi.AccountTag;
            try
            {
                // 这条任务来自哪家网盘就用哪家的凭证算指纹（不能一律用夸克 Cookie）。
                // 🚨 走 ComputeAccountTag 而不是直接 StableCookieFingerprint：
                PanKind kind = pi != null ? (PanKind)pi.PanKind : _panAccount.ActiveKind;
                return ComputeAccountTag((int)kind);
            }
            catch { return ""; }
        }


        // ---------------- 任务管理 ----------------

        /// <summary>工具栏那个合并后的「暂停全部 / 恢复全部」按钮 —— 按当前任务状态决定做什么。</summary>
        /// <remarks>
        /// 用户反馈「暂停全部和恢复全部可以弄成一个按钮」。原来两个独立按钮
        /// 在任何时刻都只有一个是"有意义"的（没在下载时点「暂停全部」什么也不会发生），
        /// 合并成一个会自己换文案/图标的按钮更省地方也更清楚。
        /// </remarks>
        private void OnPauseAllOrResume(object sender, RoutedEventArgs e)
        {
            bool anyRunning = _tasks.Any(t => t.State == JobState.Downloading || t.State == JobState.Queued);
            if (anyRunning)
            {
                foreach (var t in _tasks)
                {
                    if (t.State == JobState.Downloading || t.State == JobState.Queued)
                    {
                        t.Job.PauseJob();
                        // 与单个暂停同理：先置标志再改状态，否则进度上报会把 Paused 覆盖掉
                        t.PauseRequested = true;
                        t.State = JobState.Paused;
                    }
                }
            }
            else
            {
                foreach (var t in _tasks)
                {
                    if (t.State == JobState.Paused)
                    {
                        t.PauseRequested = false;
                        t.Job.ResumeJob();
                        t.State = JobState.Downloading;
                    }
                }
            }
            UpdatePauseAllButton(force: true);
        }


        private void OnTaskResume(object sender, RoutedEventArgs e)
        {
            foreach (var t in TasksFromMenu(sender)) ResumeTask(t);
        }


        /// <summary>恢复单个任务（右键菜单与行内按钮共用）。</summary>
        private void ResumeTask(TaskItem t)
        {
            if (t == null) return;
            if (t.State == JobState.Paused)
            {
                t.PauseRequested = false;   // 先清标志，否则会继续忽略核心的 Downloading
                t.Job.ResumeJob();
                t.State = JobState.Downloading;
                Log("已恢复: " + t.Name);
            }
            else if (t.State == JobState.Failed)
            {
                // 🚨🚨 2026-11-14 新增：失败任务也能直接重试（用户硬要求
                // 「任何文件都不可以轻易说失败，必须有其他路径继续下载」）。
                RetryFailedTask(t);
            }
            else
            {
                Log("该任务当前状态不可恢复（" + t.StatusText + "）");
            }
        }


        /// <summary>把一条失败任务重新排队，从断点接着下。</summary>
        private void RetryFailedTask(TaskItem t)
        {
            if (t?.Job == null) return;

            // 手动重试 = 用户亲自在盯这条任务，自动重试的轮数从头算
            // （否则「手动试过一次」会把自动重试的额度吃掉）。
            t.FailedAtUtc = DateTime.MinValue;
            if (t.Job.Dest != null)
                _autoRetryRoundsByDest.Remove(t.Job.Dest);
            string dest = t.Job.Dest;
            string name = t.Name;

            // 先从界面上摘掉旧的失败行：等一会儿新行会以「排队中」重新出现。
            // ⚠️ 必须在异步之前摘，否则用户会看到「失败」和「排队中」两行并存。
            RemoveTaskRow(t);

            List<PendingTask> all = null;
            try { all = HistoryStore.GetPending(); }
            catch
            {
                // GetPending 内部已降级为空表不会抛；target 为 null 时走 ResumeTaskByUrl，明确提示用户回浏览页重新点下载，不会静默不动。
            }
            PendingTask target = null;
            if (all != null && !string.IsNullOrEmpty(dest))
            {
                foreach (var p in all)
                {
                    if (p == null || string.IsNullOrEmpty(p.Dest)) continue;
                    if (string.Equals(p.Dest, dest, StringComparison.OrdinalIgnoreCase))
                    {
                        target = p;
                        break;
                    }
                }
            }

            if (target == null)
            {
                // 没有待续传记录 → 只能从头来。仍然给用户一个明确出路。
                Log("该任务没有可续传的进度记录，将重新下载：" + name);
                ResumeTaskByUrl(t);
                return;
            }

            Log("重试下载：" + name + "（从已下载的部分继续，不会重下）");
            // 走与「未完成」入口完全相同的续传链路。
            // ⚠️ 不 await：它内部有大量异步 I/O，UI 线程不能等；它自己会回主线程更新界面。
            _ = ResumePendingBatchAsync(new List<PendingTask> { target });
        }


        /// <summary>没有待续传记录时的兜底：明确告诉用户下一步怎么做。</summary>
        private void ResumeTaskByUrl(TaskItem t)
        {
            string name = t?.Name ?? "";
            Log("该任务没有可续传的进度记录，无法自动重试：" + name);
            AppDialog.Show(this,
                "这条任务没有留下可续传的进度记录（可能是旧版本创建的失败任务）。\n\n"
                + "请回到浏览页重新点一次「下载」，会从头开始。",
                "无法重试",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }



        /// <summary>清理**孤儿续传记录**（T24，2026-12-04）：目标文件对应的任务已经不存在、 且 30 天没有动过的 `.geziresume`。</summary>
        private void SweepOrphanResumeFiles()
        {
            string outDir;
            try { outDir = EffectiveOutDir(); }
            catch { return; }
            if (string.IsNullOrWhiteSpace(outDir)) return;

            // UI 线程先把「已知任务」快照下来，后台线程只读这份快照。
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var t in _tasks)
                {
                    string d = t?.Job?.Dest;
                    if (!string.IsNullOrEmpty(d)) known.Add(d);
                }
                var pending = HistoryStore.GetPending();
                if (pending != null)
                {
                    foreach (var p in pending)
                    {
                        if (p != null && !string.IsNullOrEmpty(p.Dest)) known.Add(p.Dest);
                    }
                }
            }
            catch
            {
                // 这里的快照构建不会因读盘失败抛（GetPending 内部降级为空表）；即便异常，清理还有「30 天未动 + 只扫顶层 + 移入回收站可还原」三重闸门。
            }

            var th = new Thread(() =>
            {
                try
                {
                    if (!Directory.Exists(outDir)) return;

                    var orphans = new List<string>();
                    foreach (string f in Directory.GetFiles(outDir, "*.geziresume"))
                    {
                        string dest = f.Substring(0, f.Length - ".geziresume".Length);
                        if (known.Contains(dest)) continue;

                        DateTime mtime;
                        try { mtime = File.GetLastWriteTimeUtc(f); } catch { continue; }
                        if ((DateTime.UtcNow - mtime).TotalDays < 30) continue;   // 30 天以内不碰

                        orphans.Add(f);
                    }

                    if (orphans.Count == 0) return;

                    LogFromWorker(string.Format(
                        "发现 {0} 个超过 30 天、且没有对应任务的续传记录，将移入回收站（可在回收站还原）：",
                        orphans.Count));
                    foreach (string f in orphans)
                        LogFromWorker("  - " + Path.GetFileName(f));

                    int moved = 0, failed = 0;
                    foreach (string f in orphans)
                    {
                        if (GeZi.Core.Support.RecycleBin.TryDelete(f)) moved++;
                        else failed++;
                    }

                    LogFromWorker(string.Format(
                        "续传记录清理完成：移入回收站 {0} 个{1}。",
                        moved,
                        failed > 0 ? "，失败 " + failed + " 个（被占用或权限不足，下次启动再试）" : ""));
                }
                catch (Exception ex)
                {
                    LogFromWorker("清理孤儿续传记录时出错：" + ex.Message);
                }
            });
            th.IsBackground = true;
            th.Name = "gezi-orphan-resume-sweep";
            th.Start();
        }


        private void ShowPendingOnStartup()
        {
            List<PendingTask> all;
            try { all = HistoryStore.GetPending(); }
            catch { return; }
            if (all == null || all.Count == 0)
                return;

            foreach (var p in all)
            {
                LogDetail("  - " + p.Name + "  [" + (p.Status ?? "") + "]"
                    + (string.IsNullOrEmpty(p.ResumeHint) ? "" : "  " + p.ResumeHint));
            }

            var resumable = all.Where(p => p != null && p.CanResume).ToList();
            var notResumable = all.Where(p => p == null || !p.CanResume).ToList();

            var dlg = new Window
            {
                Owner = this,
                Title = "未完成的任务",
                // 2026-12-06（用户要求彻底重构）：固定尺寸，高度按内容算。
                ResizeMode = ResizeMode.NoResize,
            };
            DialogChrome.StyleWindow(dlg, 520, 420);

            var root = DialogChrome.DialogRoot();
            // 四行：说明 / 统计条 / 列表(自适应，封顶可滚动) / 按钮区
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // 标题已画在自绘标题栏里（2026-10-26），内容区不再重复。

            // 统计条：把「共几个 / 可续传几个 / 已勾选几个」集中成一行小字。
            // 原来这些数字散落在说明文字里，用户勾选时看不出"我到底选了几个"。
            var statText = new TextBlock
            {
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            statText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");

            // 全选改成无边框文字按钮：它是辅助操作，不该和主按钮抢重量，
            // 也不该在一个已经很紧的统计行里多一个描边盒子。
            var selAllTop = new Button
            {
                Content = "全选",
                FontSize = 11.5,
                Padding = new Thickness(8, 2, 8, 2),
                ToolTip = "勾上所有可续传的任务",
            };
            var ghostStyle = TryFindResource("GhostButton") as Style;
            if (ghostStyle != null) selAllTop.Style = ghostStyle;
            DockPanel.SetDock(selAllTop, Dock.Right);

            var statRow = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            statRow.Children.Add(selAllTop);
            statRow.Children.Add(statText);
            Grid.SetRow(statRow, 1);
            root.Children.Add(statRow);

            // 「续传界面的文件前面有个对勾太误导人了，
            var wrappers = new List<PendingRow>();
            foreach (var p in all) wrappers.Add(new PendingRow(p));

            // 2026-11-05：按「今天 / 昨天 / 更早」分组。
            var sorted = wrappers
                .OrderBy(w => w.DateGroupOrder)
                .ThenByDescending(w => w.CreatedAtTicks)
                .ToList();
            // 只按「DateGroup」一层分组；组间顺序由 sorted 的顺序决定
            // （ListCollectionView 按首次出现的分组键排组，sorted 已按 DateGroupOrder 排好）。
            var groupedView = new ListCollectionView(sorted);
            groupedView.GroupDescriptions.Add(new PropertyGroupDescription("DateGroup"));

            // 「全选」已在统计条右侧（selAllTop），这里不再重复造一个。
            var selAll = selAllTop;
            var resumeBtn = DialogChrome.PrimaryButton("继续下载");
            var discardBtn = DialogChrome.SecondaryButton("丢弃这些任务");
            var closeBtn = DialogChrome.SecondaryButton("稍后再说");
            // 主按钮加宽、加重 —— 用户来这个窗口的唯一目的就是「继续下载」，
            // 它必须是视觉上最突出的那个（原来四个按钮等宽等重，主次全无）。
            resumeBtn.MinWidth = 120;
            resumeBtn.FontWeight = FontWeights.SemiBold;
            discardBtn.Foreground = TryFindResource("DangerBrush") as Brush;

            // 用 ListBox + 复选（ItemsSource 为包装对象，便于双向绑定 IsChecked）
            var box = new ListBox
            {
                SelectionMode = SelectionMode.Single,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(4),
            };
            var plainStyle = TryFindResource("PlainListBox") as Style;
            if (plainStyle != null) box.Style = plainStyle;
            // 行容器换成卡片样式（圆角 + 悬停 + 选中主色淡底），
            // 不再用 WPF 默认的系统蓝矩形选中框。
            var rowStyle = TryFindResource("PendingListItem") as Style;
            if (rowStyle != null) box.ItemContainerStyle = rowStyle;
            box.Padding = new Thickness(2);
            box.Background = Brushes.Transparent;
            // 2026-12-06：列表高度封顶（约 6 行），超出自己滚动；
            // 配合窗口按内容取高，一条任务就是一个小弹窗，十条也不会撑成全屏。
            box.MaxHeight = 320;
            // ⚠️ **必须**给 ItemTemplate：ListBox 的项没有模板时会调 ToString()，
            box.ItemTemplate = BuildPendingRowTemplate();
            // ⚠️ 一旦设了 ItemsSource 就不能再往 box.Items 里 Add（会抛
            // 「使用 ItemsSource 时操作无效」），所以这里必须整体替换。
            box.ItemsSource = groupedView;

            // 分组标题样式：一行小字 + 细分隔线，不抢文件行的视觉重量。
            // GroupStyle 的 HeaderTemplate 里 Name 就是分组键（DateGroup）。
            var groupStyle = new GroupStyle();
            var headerTemplate = new DataTemplate();
            var nameFactory = new FrameworkElementFactory(typeof(TextBlock));
            nameFactory.SetBinding(TextBlock.TextProperty, new Binding("Name"));
            nameFactory.SetValue(TextBlock.FontSizeProperty, 11.5);
            nameFactory.SetValue(TextBlock.MarginProperty, new Thickness(8, 10, 8, 4));
            nameFactory.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            headerTemplate.VisualTree = nameFactory;
            groupStyle.HeaderTemplate = headerTemplate;
            box.GroupStyle.Add(groupStyle);

            // 2026-11-02 用户反馈「双击不能选中文件」：
            // 必须判 e.OriginalSource：点中复选框本身时不要重复翻转（会翻两次等于没翻）。
            box.PreviewMouseLeftButtonDown += (s2, e2) =>
            {
                try
                {
                    if (FindAncestorCheckBox(e2.OriginalSource as DependencyObject) != null)
                        return;

                    var row = ResolvePendingRow(box, e2.OriginalSource as DependencyObject);
                    if (row == null || !row.CanResume) return;

                    row.IsChecked = !row.IsChecked;
                    e2.Handled = true;
                }
                catch
                {
                    // 整行点击只是翻转内存里的 IsChecked；异常时保持原勾选，用户仍可点复选框本身，「继续下载」按钮会按当前勾选重新收集。
                }
            };

            // 2026-12-05 用户要求：不要「灰壳套白卡」，按下载历史那套来——
            // 整窗一色，列表直接铺在弹窗底色上，行自带圆角底与悬停/选中反馈。
            Grid.SetRow(box, 2);
            root.Children.Add(box);

            // 🚨 2026-11-01：「全选可续传」已经在统计条右侧（selAllTop），
            // **绝不能**再塞进按钮行 —— 同一个 WPF 元素不能有两个父容器，
            var btns = new Grid();
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(discardBtn, 0);
            btns.Children.Add(discardBtn);

            closeBtn.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(closeBtn, 2);
            btns.Children.Add(closeBtn);

            Grid.SetColumn(resumeBtn, 3);
            btns.Children.Add(resumeBtn);

            var footer = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
            var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 14) };
            divider.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
            footer.Children.Add(divider);
            footer.Children.Add(btns);
            Grid.SetRow(footer, 3);
            root.Children.Add(footer);

            dlg.Content = root;

            // 2026-12-06：窗口高度按内容算（一条任务就是一个小弹窗）。
            DialogChrome.FitToContent(dlg, root, 520);

            // 「没勾任何文件时『继续下载』是灰的，用不了」。
            Action syncResumeBtn = () =>
            {
                int picked = wrappers.Count(w => w.IsChecked && w.CanResume);
                resumeBtn.IsEnabled = picked > 0;
                // 按钮文案带上数量，用户一眼知道"我这一下会续几个"
                resumeBtn.Content = picked > 0 ? "继续下载 (" + picked + ")" : "继续下载";
                // 统计条：共 / 可续传 / 已勾选
                // 🚨 2026-11-03：不可续传的数量也点出来，用户一眼知道「有几条需要处理」。
                int total = wrappers.Count;
                int okCnt = wrappers.Count(w => w.CanResume);
                int badCnt = total - okCnt;
                statText.Text = badCnt > 0
                    ? string.Format("共 {0} 个任务 · 可续传 {1} 个 · 需处理 {2} 个 · 已勾选 {3} 个",
                        total, okCnt, badCnt, picked)
                    : string.Format("共 {0} 个任务 · 可续传 {1} 个 · 已勾选 {2} 个",
                        total, okCnt, picked);
            };
            foreach (var w in wrappers)
            {
                w.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(PendingRow.IsChecked)) syncResumeBtn();
                };
            }
            syncResumeBtn();

            bool doResume = false;
            bool doDiscard = false;

            selAll.Click += (s, e) =>
            {
                foreach (var w in wrappers)
                    if (w.CanResume) w.IsChecked = true;
            };
            resumeBtn.Click += (s, e) => { doResume = true; dlg.DialogResult = true; };
            discardBtn.Click += (s, e) => { doDiscard = true; dlg.DialogResult = true; };
            closeBtn.Click += (s, e) => { dlg.DialogResult = false; };

            // 默认**一个都不勾**（原来是"全部设 false"，效果一样，但写在这里容易被
            // 误读成"有默认勾选"）。勾选完全交给用户，按钮状态跟着走。
            syncResumeBtn();

            dlg.ShowDialog();

            // 弹窗关掉后立刻刷新「未完成」入口：用户选了续传/丢弃，计数要跟着变；
            // 点了「稍后再说」则入口继续留着，随时能再打开（见 OnOpenPendingEntry）。
            RefreshPendingEntry();

            if (doDiscard)
            {
                // 于是"删失败"和"删成功"在日志里长得一模一样 —— 用户报的正是
                // "删没删不知道"。现在分开统计成功/失败，并把失败情况写进日志。
                int n = 0, failed = 0;
                long freed = 0;
                var roots = AllPartsRoots();
                foreach (var p in all)
                {
                    if (p == null) continue;
                    bool anyFail = false;
                    try
                    {
                        // 🚨 2026-10-28：先看有没有分片残留，再决定要不要动目标文件。
                        bool hasParts = false;
                        var partials = new List<string>();
                        foreach (string path in PartsPaths.EnumeratePartialPaths(p.Dest, roots))
                        {
                            if (!Directory.Exists(path) && !File.Exists(path)) continue;
                            hasParts = true;
                            partials.Add(path);
                        }

                        foreach (string path in partials)
                        {
                            freed += PathSizeSafe(path);
                            TryDeletePath(path);
                            if (Directory.Exists(path) || File.Exists(path)) anyFail = true;
                        }

                        // 目标文件本身（仅当确认为半成品时才删）
                        if (!string.IsNullOrEmpty(p.Dest) && File.Exists(p.Dest))
                        {
                            if (hasParts)
                            {
                                freed += PathSizeSafe(p.Dest);
                                try { File.Delete(p.Dest); } catch { /* 删除失败由紧随其后的 File.Exists 复核计入 anyFail，最终汇总提示用户哪些没删掉，这里不重复处理。 */ }
                                if (File.Exists(p.Dest)) anyFail = true;
                            }
                            else
                            {
                                LogDetail("[" + (p.Name ?? "?") + "] 没有未完成的下载记录，目标文件可能是已下完的成品，保留不动："
                                    + p.Dest);
                            }
                        }
                    }
                    catch { anyFail = true; }

                    if (anyFail) failed++;
                    else n++;
                }
                HistoryStore.ClearPending();
                _pendingSig = null;
                _pendingLightSig = -1;   // 同时作废轻量指纹，否则下次 SyncPending 会误判「没变化」
                Log(failed == 0
                    ? string.Format("已丢弃 {0} 个未完成任务，本地残留已清理（释放 {1}），网盘文件保留。",
                        n, Util.FormatSize(freed))
                    : string.Format("已丢弃 {0} 个未完成任务（释放 {1}）；其中 {2} 个有文件正被占用未能删除，"
                        + "下次启动的自动清扫会兜底回收。网盘文件保留。",
                        n + failed, Util.FormatSize(freed), failed));
                // 🚨🚨 2026-11-04 修「点了丢弃，未完成图标还在」：
                // ⇒ 清空记录之后必须**立刻再刷一次**。
                RefreshPendingEntry();
                return;
            }

            if (!doResume)
            {
                // 2026-11-04（用户明确要求）：用户选了「稍后再说」/右上角 × ——
                Log("未完成的任务已保留，随时可点右上角「未完成」继续（进度记录在，会自然续传）。");
                RefreshPendingEntry();
                return;
            }

            var chosen = wrappers.Where(w => w.IsChecked && w.CanResume)
                                 .Select(w => w.Task).ToList();
            if (chosen.Count == 0)
            {
                Log("没有勾选任何可续传的任务。");
                return;
            }

            if (chosen.Count > ConfirmThreshold)
            {
                var ans = AppDialog.Show(this,
                    string.Format("将续传 {0} 个任务，会一次性发出相应数量的取链请求。\n\n确认继续吗？",
                        chosen.Count),
                    "确认续传", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                if (ans != MessageBoxResult.Yes)
                {
                    Log("已取消批量续传。");
                    return;
                }
            }

            Log(string.Format("开始续传 {0} 个任务…", chosen.Count));
            Tabs.SelectedIndex = 1;
            _ = ResumePendingBatchAsync(chosen);
        }


        /// <summary>刷新任务页右上角的「未完成 N」入口。</summary>
        private void RefreshPendingEntry()
        {
            if (PendingEntryBtn == null)
                return;
            // SyncPending 也可能从后台线程进来，UI 更新统一回主线程。
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(RefreshPendingEntry));
                return;
            }

            int count = 0;
            try
            {
                var all = HistoryStore.GetPending();
                if (all != null) count = all.Count;
            }
            catch { count = 0; }

            // 🚨🚨 2026-11-04（用户第二次报同一问题后彻底改正）：
            // ⇒ 正确语义：**「稍后再说」只是这次先不续，入口必须留着**，随时能点回去。
            if (count <= 0)
            {
                PendingEntryBtn.Visibility = Visibility.Collapsed;
                // 红点角标一起收起 —— 没任务时不该还挂着一个红点。
                if (PendingBadge != null) PendingBadge.Visibility = Visibility.Collapsed;
                return;
            }

            // 2026-11-01：文案固定「未完成」，数量进右上角红点角标（更醒目、更紧凑）。
            // PendingEntryText 保留（XAML 里已改成固定文字），这里不再拼数字。
            PendingEntryBtn.Visibility = Visibility.Visible;

            if (PendingBadge != null)
            {
                PendingBadge.Visibility = Visibility.Visible;
                if (PendingBadgeText != null)
                    PendingBadgeText.Text = count > 99 ? "99+" : count.ToString();
            }
        }

        /// <summary>点「未完成 N」重新打开续传界面（与启动时那个弹窗是同一个）。</summary>
        private void OnOpenPendingEntry(object sender, RoutedEventArgs e)
        {
            ShowPendingOnStartup();
        }


        /// <summary>续传列表的行模板：**真正的复选框** + 文件名（+ 大小 / 不可续传的说明）。</summary>
        private DataTemplate BuildPendingRowTemplate()
        {
            // 2026-11-01 重做续传界面（用户：「非常丑，请彻底重做」）。

            var root = new FrameworkElementFactory(typeof(Grid));
            root.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 1, 0, 1));

            // 2026-12-06（重构）：横向 StackPanel → DockPanel。
            root = new FrameworkElementFactory(typeof(DockPanel));
            root.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 2, 0, 2));

            // ① 复选框（自绘圆角方框 + 主色勾）
            var cb = new FrameworkElementFactory(typeof(CheckBox));
            var st = TryFindResource("PendingCheckBox") as Style;
            if (st != null) cb.SetValue(FrameworkElement.StyleProperty, st);
            else
            {
                var fallback = TryFindResource("AppCheckBox") as Style;
                if (fallback != null) cb.SetValue(FrameworkElement.StyleProperty, fallback);
            }
            cb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            cb.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 12, 0));
            cb.SetBinding(UIElement.IsEnabledProperty,
                new Binding("CanResume") { Mode = BindingMode.OneWay });
            cb.SetBinding(ToggleButton.IsCheckedProperty,
                new Binding("IsChecked")
                {
                    Mode = BindingMode.TwoWay,
                    UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
                });
            cb.SetValue(DockPanel.DockProperty, Dock.Left);
            root.AppendChild(cb);

            // ② 文件大小（右侧，二年级信息）
            var sizeTb = new FrameworkElementFactory(typeof(TextBlock));
            sizeTb.SetValue(TextBlock.FontSizeProperty, 11.5);
            sizeTb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            sizeTb.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 0, 0));
            sizeTb.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
            sizeTb.SetBinding(TextBlock.TextProperty, new Binding("SizeText"));
            sizeTb.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");

            sizeTb.SetValue(DockPanel.DockProperty, Dock.Right);
            root.AppendChild(sizeTb);

            // ③ 状态徽章（不可续传时才显示文字）
            var badge = new FrameworkElementFactory(typeof(TextBlock));
            badge.SetValue(TextBlock.FontSizeProperty, 11.0);
            badge.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            badge.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 0, 0));
            badge.SetBinding(TextBlock.TextProperty, new Binding("BadgeText"));
            badge.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
            badge.SetValue(DockPanel.DockProperty, Dock.Right);
            root.AppendChild(badge);

            // ④ 文件名（填充剩余空间，超长省略）
            var nameTb = new FrameworkElementFactory(typeof(TextBlock));
            nameTb.SetValue(TextBlock.FontSizeProperty, 13.0);
            nameTb.SetValue(TextBlock.FontWeightProperty, FontWeights.Medium);
            nameTb.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            nameTb.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
            nameTb.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            nameTb.SetBinding(TextBlock.TextProperty, new Binding("FileName"));
            nameTb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            root.AppendChild(nameTb);

            // 整行挂 ToolTip：完整原因 + 下一步（行内放不下长文案）
            root.SetBinding(FrameworkElement.ToolTipProperty, new Binding("TipText"));

            return new DataTemplate { VisualTree = root };
        }


        /// <summary>批量续传：为每个任务重新取链并入队下载。</summary>
        /// <summary>等「启动时那次自动登录」跑完再弹续传框。</summary>
        private async Task WaitStartupLoginBeforePendingAsync()
        {
            var t = _panAccount.StartupLoginTask;
            if (t == null || t.IsCompleted)
                return;

            LogDetail("正在等登录态就绪，随后再询问未完成的任务…");
            try
            {
                // Task.WhenAny 而不是 await t：给一个硬上限，避免登录卡死时永远不弹框。
                // 用 ConfigureAwait(true)（默认）保证回到 UI 线程 —— 下面要弹模态框。
                var done = await Task.WhenAny(t, Task.Delay(StartupLoginWaitMs))
                                     .ConfigureAwait(true);
                if (ReferenceEquals(done, t))
                {
                    // 让登录里的异常不往上冒（登录自己已经记过日志了）。
                    try { await t.ConfigureAwait(true); } catch { }
                }
                else
                {
                    LogDetail("登录态校验超过 " + (StartupLoginWaitMs / 1000)
                        + " 秒仍未完成，先询问未完成的任务（稍后可在任务页重试续传）。");
                }
            }
            catch
            {
                // 登录任务自身的异常已在上面 await t 处单独吞掉；Task.Delay 无取消令牌不会抛，这里失败也不阻止调用方继续弹续传框。
            }
        }


        /// <summary>弹续传框前最多等登录多久（毫秒）。</summary>
        private const int StartupLoginWaitMs = 20000;


        /// <summary>续传前确保拿到一个可用的客户端。</summary>
        private async Task<QuarkClient> EnsureClientForResumeAsync()
        {
            // 分享用的是独立客户端（_share.Client）：当前账号不是夸克时 _panAccount.Client 可能是 null
            // 或者是 UC 的客户端，拿它去刷夸克分享的 stoken 会失败。
            if (_share.Client != null) return _share.Client;
            if (_panAccount.Client != null) return _panAccount.Client;

            LogDetail("续传需要登录态，正在等待自动登录完成…");
            var t = _panAccount.StartupLoginTask;
            if (t != null && !t.IsCompleted)
            {
                // 🚨 2026-11-01：原来这里是 WhenAny(t, Delay(15000)) —— 15 秒一到
                // 就**当作登录失败**往下走。可登录慢的时候（夸克要走 WAF 兜底、
                try { await t.ConfigureAwait(true); } catch { }
            }
            if (_panAccount.Client != null)
            {
                LogDetail("自动登录已完成，开始续传。");
                return _panAccount.Client;
            }

            // 兜底前先看一眼四家实例缓存：里面可能是 keepalive 过的**活**实例，
            // 比配置快照新得多（__puus 约 3 小时轮换，快照早晚过期 → 403）。
            var cachedLive = TryGetLiveQuarkClient(_panAccount.ActiveKind);
            if (cachedLive != null)
            {
                LogDetail("自动登录尚未完成，已复用缓存里的活客户端开始续传。");
                return cachedLive;
            }

            // 🚨 2026-11-02：兜底也走**探活版**，别直接拿配置快照。
            if (OwnIsQuarkLike)
            {
                var fresh = await EnsureLiveQuarkClientAsync(_panAccount.ActiveKind, CancellationToken.None)
                    .ConfigureAwait(true);
                if (fresh != null)
                {
                    LogDetail("自动登录尚未完成，已按保存的登录态探活后开始续传。");
                    return fresh;
                }
            }

            // 硬拿它建夸克客户端只会制造一个必然失败的请求。
            if (!string.IsNullOrEmpty(_settings.Cookie) && OwnIsQuarkLike)
            {
                try
                {
                    LogDetail("自动登录尚未完成，已直接用保存的登录态开始续传。");
                    return new QuarkClient(_settings.Cookie, _panAccount.ActiveKind);
                }
                catch (Exception ex)
                {
                    LogDetail("用保存的登录态续传失败: " + ex.Message);
                }
            }
            return null;
        }


        /// <summary>用**设置里保存的**夸克/UC 登录态现建一个客户端（续传兜底用）。</summary>
        /// <summary>按**指定网盘**建一个夸克系客户端（续传用）。</summary>
        private QuarkClient TryBuildQuarkClientFor(PanKind kind)
        {
            // 🚨🚨 2026-11-02 修「UC 续传必 403」的核心：
            // ⚠️ 调用方拿到的可能是**借来的**活实例，绝不能 Dispose
            var live = TryGetLiveQuarkClient(kind);
            if (live != null) return live;

            try
            {
                if (kind == PanKind.Uc && !string.IsNullOrEmpty(_settings.UcCookie))
                    return new QuarkClient(_settings.UcCookie, PanKind.Uc);
                if (kind == PanKind.Quark && !string.IsNullOrEmpty(_settings.Cookie))
                    return new QuarkClient(_settings.Cookie, PanKind.Quark);
            }
            catch (Exception ex)
            {
                LogDetail("按网盘建客户端失败(" + kind + "): " + ex.Message);
            }
            return null;
        }


        /// <summary>取「这一家网盘的**活**夸克系客户端」—— 全局的或四家实例缓存里的。</summary>
        private QuarkClient TryGetLiveQuarkClient(PanKind kind)
        {
            if (kind != PanKind.Quark && kind != PanKind.Uc) return null;
            try
            {
                if (_panAccount.Client != null && _panAccount.Client.Kind == kind) return _panAccount.Client;
                if (_share.Client != null && _share.Client.Kind == kind) return _share.Client;
                QuarkClient cached;
                if (_panAccount.QuarkCache.TryGetValue(kind, out cached) && cached != null)
                    return cached;
            }
            catch (Exception ex)
            {
                LogDetail("取活客户端失败(" + kind + "): " + ex.Message);
            }
            return null;
        }


        /// <summary>续传前确保「这一家」有一个**能用的活客户端**；没有就现场建一个并塞进缓存。</summary>
        /// <summary>任务属于**另一个账号**时，用该账号档案里的 Cookie 建一个临时客户端。</summary>
        private QuarkClient TryBuildClientForAccount(PanKind kind, string accountTag)
        {
            if (string.IsNullOrEmpty(accountTag)) return null;
            if (kind != PanKind.Quark && kind != PanKind.Uc) return null;

            string now = ComputeAccountTag((int)kind);
            if (string.IsNullOrEmpty(now)) return null;
            if (string.Equals(now, accountTag, StringComparison.Ordinal)) return null;
            if (!GeZi.Core.Support.AccountIdentity.Comparable(now, accountTag)) return null;

            string cookie = TryCookieFromAccountStore(kind, accountTag);
            if (string.IsNullOrEmpty(cookie)) return null;

            try
            {
                LogDetail("续传取链：任务属于另一个 " + PanUrlParser.DisplayNameOf(kind)
                    + " 账号，改用该账号自己的凭据建临时客户端");
                return new QuarkClient(cookie, kind);
            }
            catch (Exception ex)
            {
                LogDetail("续传取链：按账号建临时客户端失败：" + ex.Message);
                return null;
            }
        }

        private async Task<QuarkClient> EnsureLiveQuarkClientAsync(PanKind kind, CancellationToken ct)
        {
            var live = TryGetLiveQuarkClient(kind);
            if (live != null) return live;

            string cookie = kind == PanKind.Uc ? _settings.UcCookie : _settings.Cookie;
            if (string.IsNullOrWhiteSpace(cookie))
                return null;

            QuarkClient made = null;
            try
            {
                made = new QuarkClient(cookie, kind);
                // 探活：ValidateAsync 内部会在 401/412 时先 RefreshPuusAsync，
                // 这一趟正好把快照里过期的 __puus 换成服务端新签发的。
                try
                {
                    var r = await made.ValidateAsync().ConfigureAwait(false);
                    LogDetail("续传前探活 " + PanUrlParser.DisplayNameOf(kind)
                        + "：" + (r.Item1 ? "登录态有效" : "校验未通过（仍继续尝试取链）"));
                }
                catch (Exception ex)
                {
                    LogDetail("续传前探活 " + PanUrlParser.DisplayNameOf(kind)
                        + " 出错（仍继续尝试取链）：" + ex.Message);
                }
                // 放进缓存，同一批续传里的其它任务直接复用，不必每条都新建。
                if (!_panAccount.QuarkCache.ContainsKey(kind))
                    _panAccount.QuarkCache[kind] = made;
                return made;
            }
            catch (Exception ex)
            {
                LogDetail("按网盘建客户端失败(" + kind + "): " + ex.Message);
                if (made != null) { try { made.Dispose(); } catch { /* 建客户端中途失败时释放已建好的临时实例；Dispose 失败不影响返回 null，调用方会提示需要登录。 */ } }
                return null;
            }
        }




        /// <summary>这个夸克系客户端是不是「借来的」（全局/缓存里的活实例）。</summary>
        private bool IsBorrowedQuarkClient(QuarkClient c)
        {
            if (c == null) return false;
            if (ReferenceEquals(c, _panAccount.Client)) return true;
            if (ReferenceEquals(c, _share.Client)) return true;
            foreach (var kv in _panAccount.QuarkCache)
                if (ReferenceEquals(kv.Value, c)) return true;
            return false;
        }


        private QuarkClient TryBuildQuarkClientFromSettings()
        {
            try
            {
                // 优先当前账号那家（夸克/UC 各存各的 Cookie，不能混用）。
                if (_panAccount.ActiveKind == PanKind.Uc && !string.IsNullOrEmpty(_settings.UcCookie))
                    return new QuarkClient(_settings.UcCookie, PanKind.Uc);
                if (!string.IsNullOrEmpty(_settings.Cookie))
                    return new QuarkClient(_settings.Cookie, PanKind.Quark);
                if (!string.IsNullOrEmpty(_settings.UcCookie))
                    return new QuarkClient(_settings.UcCookie, PanKind.Uc);
            }
            catch (Exception ex)
            {
                LogDetail("用保存的登录态建客户端失败: " + ex.Message);
            }
            return null;
        }


        /// <summary>从 推导出「来源类型」（写进续传记录用）。</summary>
        private static PendingSource ResolvePendingSource(PendingInfo pi)
        {
            if (pi == null)
                return PendingSource.OwnDrive;

            return PendingSourceRules.From(pi.FromShare, pi.PanKind, pi.SavedFid);
        }


        // 2026-11-04：PendingSignature 已随「静音机制」一起删除。


        private async Task ResumePendingBatchAsync(List<PendingTask> tasks)
        {
            // 2026-12-05：整批用同一版策略（入口取一次）。续传要在后台跑几十秒，
            // 中途用户改设置时不能出现「这条按新值、下一条按旧值」。
            DownloadPolicy policy = UiPolicy;
            // 注意用的是**局部** client：自动登录完成时会换掉全局客户端，
            var clients = new ResumeClientRef(await EnsureClientForResumeAsync());
            // 🚨🚨 2026-11-04 补充说明（UC 续传 403 的现场）：
            // 所以 clients.Value 拿错不会直接导致失败 —— 但 `PendingDownloadCookie(kind, clients.Value)`
            if (clients.Value == null && !IsLoggedInAny)
            {
                NoticeNeedLogin("续传需要先登录，进度记录都在，登录后继续即可");
                return;
            }

            SetBusy(true);
            var jobs = new List<DownloadJob>();
            // 🚨 2026-10-28：取链失败/超时/未登录这几种情况原来都是裸 `continue`，
            var skipped = new List<SkippedResume>();
            // 🚨🚨 2026-11-02 修「阿里云盘续传 2 个任务永远失败」：
            // 于是重启后必然取链失败，日志是一句没头没尾的「续传失败」。
            var needReparse = new List<string>();
            // 续传也必须走同一套“按大小分总预算”的分配，不能每个任务直接开满
            // 这只是**预估**：按"全部待续传任务"分配，但取链阶段会有一部分失败被跳过
            var alloc = AllocateThreadsByPan(
                tasks.Select(p => p.Size).ToList(),
                tasks.Select(p => (PanKind)p.PanKindValue).ToList());
            int allocIdx = 0;

            // 2026-11-02：取链时会拿到真实大小（DownloadLink.Size），记在这里，
            // 取链结束后用它**重新分配线程** —— 否则 Size=0 的记录永远只有 4 路。
            var knownSizes = new Dictionary<PendingTask, long>();
            try
            {
                foreach (var p in tasks)
                {
                    int myAlloc = allocIdx < alloc.Length ? alloc[allocIdx] : ThreadsFor((PanKind)p.PanKindValue);
                    allocIdx++;
                    // 这条任务这次取链失败时的**真实**原因（别再把一切都写成"需要登录"）。
                    string failWhy = null;
                    bool failLogin = false;
                    // 账号疑似不同（只作提示用，见 CheckAccountMismatch）。
                    // 单独存：取链失败的真实原因更重要，不能被这句话覆盖掉。
                    string accHint = null;
                    try
                    {
                        // 🚨🚨 2026-11-14 先校验账号：换账号续传会拿错凭证取链
                        //   （取不到 / 取到别的账号里的同名文件）。老任务没有 AccountTag，放行。
                        string accMismatch = CheckAccountMismatch(p);
                        if (!string.IsNullOrEmpty(accMismatch))
                        {
                            // 真换了账号时取链必然失败，那时再拿这句话归因才准确。
                            Log("[" + (p.Name ?? "?") + "] 提示：" + accMismatch);
                            accHint = accMismatch;
                        }
                        // 🚨 2026-10-26：取链**必须有超时**。
                        // 45 秒对正常取链绰绰有余（实测 <2s），超时只当这一条失败、继续下一条。
                        using (var linkCts = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
                        {
                        PanKind kind = (PanKind)p.PanKindValue;
                        // 四路取链整体在 FetchResumeUrlAsync 里（Step 4b）；这里只处理三种结局。
                        var fet = await FetchResumeUrlAsync(p, clients, knownSizes, linkCts.Token);
                        if (fet.Skip != null)
                        {
                            skipped.Add(fet.Skip);
                            continue;
                        }
                        if (fet.NeedsReparse)
                        {
                            needReparse.Add(fet.Name ?? "?");
                            continue;
                        }
                        string url = fet.Url;
                        failWhy = fet.FailWhy;
                        failLogin = fet.FailLogin;

                        // 快照兜底 + 建 job 全在 BuildResumeJob 里（同步、无 await，线程落点不变）。
                        // 返回 null 的唯一语义：直链和存量快照都为空 —— 这时才算这条失败。
                        DownloadJob job = BuildResumeJob(p, url, myAlloc, policy, clients.Value, kind, knownSizes);
                        if (job == null)
                        {
                            Log("[" + p.Name + "] 续传取链失败（可能分享已失效或需要重新解析）。");
                            skipped.Add(new SkippedResume
                            {
                                Name = p.Name ?? "?",
                                Reason = ResumeBatchRules.SkipReasonForFetchFailure(failWhy, accHint),
                                NeedLogin = failLogin,
                            });
                            continue;
                        }
                        jobs.Add(job);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        Log("[" + (p.Name ?? "?") + "] 续传取链超时（45 秒无响应），已跳过这条。"
                            + "可稍后重试，进度记录都在，不会重下。");
                        skipped.Add(new SkippedResume
                        {
                            Name = p.Name ?? "?",
                            Reason = "取链超时（45 秒无响应）",
                        });
                    }
                    catch (Exception ex)
                    {
                        Log("[" + (p.Name ?? "?") + "] 续传失败: " + ex.Message);
                        skipped.Add(new SkippedResume
                        {
                            Name = p.Name ?? "?",
                            Reason = ex.Message,
                        });
                    }
                }

                ReportResumeSkips(skipped, needReparse);
                if (jobs.Count == 0)
                {
                    ReportNothingResumed(skipped);
                    return;
                }
                ReallocateResumeThreads(jobs, knownSizes, tasks.Count);
                CommitResumedJobs(jobs, alloc);
            }
            finally
            {
                // 🚨🚨 2026-11-01 修复「续传后必须刷新界面才看到任务 / 等很久没速度 / 部分任务续传失败」。
                // 根因（startup-error.log 实锤，21:10 / 21:25 / 22:00 三次）：
                RunOnUi(() => SetBusy(false));
            }
        }

        /// <summary>给一条续传任务建 DownloadJob。</summary>
        private DownloadJob BuildResumeJob(PendingTask p, string url, int myAlloc,
            DownloadPolicy policy, QuarkClient client, PanKind kind,
            IDictionary<PendingTask, long> knownSizes)
        {
            string cachedUrl = null, cachedCookie = null, cachedRef = null,
                cachedUa = null, cachedOrigin = null;
            if (string.IsNullOrEmpty(url))
            {
                string cu, cc, cr, cua, co;
                if (GeZi.Core.Support.LinkSnapshot.TryUnpack(p.LinkSnapshot,
                        out cu, out cc, out cr, out cua, out co)
                    && !string.IsNullOrEmpty(cu))
                {
                    cachedUrl = cu;
                    cachedCookie = cc;
                    cachedRef = cr;
                    cachedUa = cua;
                    cachedOrigin = co;
                    url = cu;
                    Log("[" + (p.Name ?? "?") + "] 取链失败，改用上次保存的直链继续"
                        + "（可能已过期，不行会如实报错）。");
                }
            }

            if (string.IsNullOrEmpty(url))
                return null;

            string dest = p.Dest;
            try { Directory.CreateDirectory(Path.GetDirectoryName(dest)); } catch { /* 建目录失败不阻止任务入队：下载引擎启动时还会 Directory.CreateDirectory，真建不出会以任务失败显示原因，不会静默丢任务。 */ }

            var job = new DownloadJob
            {
                Name = p.Name ?? Path.GetFileName(dest),
                Url = url,
                // 2026-12-22（issue #44）：续传任务也带上列表大小，收尾交叉比对。
                ExpectedSize = knownSizes.ContainsKey(p) && knownSizes[p] > 0 ? knownSizes[p] : p.Size,
                // 2026-12-21：限速/恢复提示走灵动岛。
                Notice = msg => RunOnUi(() => ShowIslandNotice(msg)),
                // 链龄起点：续传取链后可能还要排队，同样交给引擎判断是否先换链。
                UrlIssuedUtc = DateTime.UtcNow,
                // T71：续传同样按链自身剩余有效期判断，别拿固定 TTL 冤枉长寿命的链。
                UrlExpiresUnix = LinkQuality.ExpiresUnix(url),
                Dest = dest,
                // 降速自愈跟随「链接池换链加速下载」：关掉后只有直链失效才换链。
                EnableSpeedHeal = _settings.AltLinks > 1,
                // 🚨 续传也必须按「这条任务来自哪家网盘」带全套下载头。
                // + UC 还必须走 OpenSSL 桥（否则 TLS 指纹被拒）。
                Cookie = cachedCookie ?? PendingDownloadCookie(kind, client),
                // 🚨 2026-11-22：续传任务同样要能跟着会话续期换 Cookie，
                // 否则长任务续传上去之后一样会卡在 401。
                CookieProvider = () => LiveCookieFor(kind, p.AccountTag),
                Referer = cachedRef ?? DownloadRefererFor(kind),
                UserAgent = cachedUa ?? DownloadUserAgentFor(kind),
                Origin = cachedOrigin ?? DownloadOriginFor(kind),
                UseOpenSsl = DownloadUseOpenSslFor(kind),
                UseH2 = GeZi.DownloadEngine.Models.H2Switch.Enabled,
                MaxParallelCount = ThreadsFor((PanKind)p.PanKindValue),
                SlowFloorBps = SlowFloorFor((PanKind)p.PanKindValue),
                // 全场总速上限（0 = 不限）：续传也要跟随设置，否则「限速」只对新任务生效。
                MaxTotalSpeedBytes = TotalSpeedCapBytes,
                // 2026-11-05：续传也补齐客户端头（与新建任务同一份档案）。
                PanKind = p.PanKindValue,
                ExtraHeaders = DownloadExtraHeadersFor((PanKind)p.PanKindValue),
                Threads = myAlloc,
                Md5 = p.Md5, Sha1 = p.Sha1, Sha256 = p.Sha256,
                // 2026-11-04：续传也必须带源文件指纹，且要用**刚取链拿到的真实大小**
                // （p.Size 可能是旧值或 0）。与新建任务用同一个方法拼，保证口径一致。
                SourceKey = BuildSourceKey(
                    knownSizes.ContainsKey(p) && knownSizes[p] > 0 ? knownSizes[p] : p.Size,
                    p.PanKindValue, p.Fid),
                PartsRoot = string.IsNullOrWhiteSpace(policy.PartsRoot) ? null : policy.PartsRoot,
                Pending = new PendingInfo
                {
                    PwdId = p.PwdId, Stoken = p.Stoken, Passcode = p.Passcode,
                    Fid = p.Fid, Token = p.Token, FromShare = p.FromShare,
                    RelDir = p.RelDir ?? "", Dest = dest, Size = p.Size,
                    Md5 = p.Md5, Sha1 = p.Sha1, Sha256 = p.Sha256,
                    // 自动重解析分享的上下文（stoken 过期自愈用）。
                    // 上面取链若触发过重解析，p.Stoken/p.Token 已是新值。
                    StartFid = p.StartFid, ShareRelDir = p.ShareRelDir,
                    // 保留来源网盘：否则续传一次就退化成"夸克任务"
                    PanKind = p.PanKindValue,
                    // 一并把账号指纹带进运行期任务：再次 SyncPending 时不会丢。
                    AccountTag = p.AccountTag,
                    // 2026-12-20：已转存的副本 id 必须跟着任务走 ——
                    // 否则续传后换链又当成新任务重新转存，网盘里多出一份 (1)。
                    SavedFid = p.SavedFid,
                },
            };
            var captured = job;
            job.LinkRefresher = ct => RefreshLinkAsyncForPending(captured, ct);
            // 免转存任务续传取不到新链（stoken 过期）→ 失败文案要说"需重新解析分享"
            job.ResumeCannotRefresh = p.FromShare && p.PanKindValue == 0;
            return job;
        }


        /// <summary>给一条续传任务取直链（四路分支：provider 分享 / provider 自有 / 夸克分享 / 夸克自有）。</summary>
        private async Task<ResumeFetchOutcome> FetchResumeUrlAsync(
            PendingTask p, ResumeClientRef clients,
            IDictionary<PendingTask, long> knownSizes, CancellationToken ct)
        {
            string failWhy = null;
            bool failLogin = false;
            PanKind kind = (PanKind)p.PanKindValue;

            string url = null;
            // 这条续传任务来自哪家网盘（记录里存的，不是当前登录账号）。

            // 🚨 2026-11-03：改用**明确的来源枚举**分流，不再靠 FromShare 猜。
            PendingSource src = p.ResolveSource();
            // 2026-12-05：分派判据收敛成纯函数（ResumeRoutePolicy，有断言）。
            // 原来是三层嵌套 if + 魔术条件，四个分支各自对应过一次真机事故。
            ResumeRoute route = ResumeRoutePolicy.Decide(src, p.PanKindValue);

            if (route == ResumeRoute.ProviderShare)
            {
                // 🚨🚨 2026-11-02 修「阿里/迅雷续传永远失败：分享 ID 为空」：
                if (string.IsNullOrEmpty(p.PwdId))
                {
                    string recovered = TryRecoverShareIdForPending(p);
                    if (!string.IsNullOrEmpty(recovered))
                    {
                        p.PwdId = recovered;
                        LogDetail("[" + (p.Name ?? "?") + "] 记录里缺分享 ID，已从分享历史恢复。");
                    }
                }
                // 🚨 2026-11-03：缺分享 ID 时**先试原始链接兜底**。
                if (string.IsNullOrEmpty(p.PwdId) && !string.IsNullOrEmpty(p.ShareUrl))
                {
                    LogDetail("[" + (p.Name ?? "?") + "] 记录里缺分享 ID，正用原始分享链接重新解析…");
                    try
                    {
                        var info = ShareUrlParser.Parse(p.ShareUrl);
                        if (info != null && !string.IsNullOrEmpty(info.PwdId))
                        {
                            p.PwdId = info.PwdId;
                            if (string.IsNullOrEmpty(p.Passcode))
                                p.Passcode = info.Passcode;
                            if (string.IsNullOrEmpty(p.StartFid))
                                p.StartFid = info.StartFid;
                            LogDetail("[" + (p.Name ?? "?") + "] 已从原始链接重新解析出分享 ID。");
                        }
                    }
                    catch (Exception ex)
                    {
                        LogDetail("[" + (p.Name ?? "?") + "] 重新解析分享链接失败: " + ex.Message);
                    }
                }

                if (string.IsNullOrEmpty(p.PwdId))
                {
                    // 链接也没有 → 这条确实没法自动恢复，如实告知并说清怎么办。
                    p.ResumeHint = "缺分享 ID 与原始分享链接，无法自动重取直链";
                    LogDetail("[" + (p.Name ?? "?") + "] 这条记录既没有分享 ID、也没有原始分享链接，"
                        + "无法自动恢复。回「下载」页重新解析这个分享即可接着下（不会重下）。");
                    return new ResumeFetchOutcome
                    { NeedsReparse = true, Name = p.Name };
                }
                // 2026-12-20：续传优先用**上次转存好的副本**取新直链。
                // 原来每次都走 GetShareDownloadLinksAsync（阿里/迅雷必须转存），
                // 续传一次就多一份，用户实测一个任务能堆五份。
                string urlFromSaved = null;
                if (!string.IsNullOrEmpty(p.SavedFid))
                {
                    try
                    {
                        var own = await OwnLinksForKindAsync(kind, new List<PanFileEntry>
                        {
                            new PanFileEntry { Fid = p.SavedFid, Token = "" },
                        }).ConfigureAwait(false);
                        var hitOwn = LinkPick.FirstUsable(own == null ? null : own.ToList());
                        if (hitOwn != null && !string.IsNullOrEmpty(hitOwn.DownloadUrl))
                        {
                            urlFromSaved = hitOwn.DownloadUrl;
                            LogDetail("[" + (p.Name ?? "?") + "] 续传复用上次的转存副本（未重复转存）");
                        }
                    }
                    catch (Exception ownEx)
                    {
                        LogDetail("[" + (p.Name ?? "?") + "] 用已转存副本续传失败，改走重新转存："
                            + ownEx.Message);
                    }
                }

                if (!string.IsNullOrEmpty(urlFromSaved))
                {
                    url = urlFromSaved;
                }
                else
                {
                    var shr = await FetchShareLinkForPendingAsync((PanKind)p.PanKindValue,
                        p.PwdId, p.Passcode, p.StartFid, p.Fid, p.Token, ct, p.Name, p.Size)
                        .ConfigureAwait(false);
                    url = shr == null ? null : shr.Url;
                    if (string.IsNullOrEmpty(url) && shr != null)
                    {
                        failWhy = shr.Error;
                        failLogin = shr.NeedLogin;
                    }
                    // 同 RefreshedLink 注释：把真实大小带回来，否则这条永远只有 4 路。
                    if (shr != null && shr.Size > 0)
                    {
                        if (p.Size <= 0) p.Size = shr.Size;
                        knownSizes[p] = shr.Size;
                    }
                }
            }
            else if (route == ResumeRoute.ProviderOwn)
            {
                // 🚨🚨 2026-11-01 修复「续传总提示无法获取链接」（用户实测日志）：
                // → 必然失败（UC 41006「分享不存在」/ 迅雷 share_id can not be empty）。
                var own = await FetchOwnLinkForPendingAsync(
                    (PanKind)p.PanKindValue, p.Fid, p.Token, ct)
                    .ConfigureAwait(false);
                url = own == null ? null : own.Url;
                if (string.IsNullOrEmpty(url) && own != null)
                {
                    failWhy = own.Error;
                    failLogin = own.NeedLogin;
                }
                if (own != null && own.Size > 0)
                {
                    if (p.Size <= 0) p.Size = own.Size;
                    knownSizes[p] = own.Size;
                }
            }
            else if (route == ResumeRoute.QuarkShare)
            {
                // 分享续传必须要夸克登录态（换 stoken / 取直链都靠它）。
                // 全局客户端可能是 null（登录失败、或当前登录的是阿里/迅雷），
                if (clients.Value == null)
                    clients.Value = TryBuildQuarkClientFromSettings();
                if (clients.Value == null)
                {
                    Log("[" + p.Name + "] 这条是夸克分享，需要夸克登录态才能续传，已跳过。");
                    NoticeNeedLogin("这条是夸克分享，需要夸克登录态才能续传", false);
                    return new ResumeFetchOutcome
                    {
                        Skip = new SkippedResume
                        {
                            Name = p.Name ?? "?",
                            Reason = "需要夸克登录态",
                            NeedLogin = true,
                        },
                    };
                }
                // stoken 一般几小时~几天就过期，过期后这一路必失败。
                // 交给 GetShareLinkWithReResolveAsync：旧凭证失败就自动重解析分享
                url = await GetShareLinkWithReResolveAsync(
                    clients.Value, p.Fid, p.Token, p.PwdId, p.Stoken, p.Passcode,
                    p.StartFid, p.ShareRelDir,
                    (freshStoken, freshToken) =>
                    {
                        // 只在真正发生重解析时才打（旧 stoken 还有效时不会进这里）
                        Log("[" + p.Name + "] 分享凭证已过期，已自动重新解析分享。");
                        // 写回记录：下面构造 job.Pending 时 Stoken = p.Stoken 用的就是新值
                        p.Stoken = freshStoken;
                        p.Token = freshToken;
                    }, ct).ConfigureAwait(false);
            }
            else
            {
                // 拿错客户端请求会 401/403，症状同样是"取链失败"。
                if (clients.Value == null || clients.Value.Kind != kind)
                {
                    // 🚨 2026-11-02：这里必须用**异步探活版**。
                    // 🚨 2026-12-04（T67）：先看这条任务是不是属于**另一个账号**。
                    var byKind = TryBuildClientForAccount(kind, p.AccountTag)
                                 ?? await EnsureLiveQuarkClientAsync(kind, ct)
                                     .ConfigureAwait(false);
                    if (byKind != null)
                    {
                        // **绝不能** Dispose 全局 _panAccount.Client / _share.Client / 四家缓存 ——
                        // 所以判据必须是 IsBorrowedQuarkClient 而不是逐个 ReferenceEquals
                        var oldClient = clients.Value;
                        clients.Value = byKind;
                        if (oldClient != null && !IsBorrowedQuarkClient(oldClient))
                        {
                            try { oldClient.Dispose(); } catch { /* 换到按账号建的客户端后释放旧临时实例；Dispose 失败不影响 clients.Value 已指向 byKind，借来的实例另有 IsBorrowedQuarkClient 保护。 */ }
                        }
                    }
                }
                if (clients.Value == null)
                {
                    Log("[" + p.Name + "] 需要 " + PanUrlParser.DisplayNameOf(kind)
                        + " 登录态才能续传，已跳过。");
                    NoticeNeedLogin("需要 " + PanUrlParser.DisplayNameOf(kind) + " 登录态才能续传", false);
                    return new ResumeFetchOutcome
                    {
                        Skip = new SkippedResume
                        {
                            Name = p.Name ?? "?",
                            Reason = "需要 " + PanUrlParser.DisplayNameOf(kind) + " 登录态",
                            NeedLogin = true,
                        },
                    };
                }
                // 2026-12-04：把 45 秒预算真正传进去（以前没有 ct 参数，夸克会话
                // 又是无限超时，这条预算形同虚设 —— 单条任务最坏要等几分钟）。
                var ownTarget = new List<LinkTarget>
                {
                    new LinkTarget { Fid = p.Fid, Token = p.Token ?? "", Name = p.Name },
                };
                // ⚠️ 这里**不写** ConfigureAwait(false)：本方法后面还要读 _settings、
                //    写 p.Size、打界面日志，续体必须回到 UI 线程（与改造前一致）。
                var links = await LinkFetchGateway
                    .FetchQuarkOwnAsync(clients.Value, ownTarget, ct);
                var hit = LinkPick.FirstUsable(links);
                url = hit == null ? null : hit.DownloadUrl;

                // 🚨🚨 2026-11-02 修「Size=0 的任务永远只有 4 条线程」：
                // 根因：PendingTask.Size 是**下载时**从进度回调拿的，
                if (hit != null && hit.Size > 0)
                {
                    if (p.Size <= 0)
                    {
                        p.Size = hit.Size;
                        LogDetail("[" + (p.Name ?? "?") + "] 取链时拿到真实大小 "
                            + Util.FormatSize(hit.Size) + "，已补进记录。");
                    }
                    // 记到局部字典，供后面「按真实大小重新分配」使用
                    knownSizes[p] = hit.Size;
                }
            }
            return new ResumeFetchOutcome
            {
                Url = url,
                FailWhy = failWhy,
                FailLogin = failLogin,
            };
        }

        /// <summary>续传「取链」这一步的三种结局（URL / 跳过 / 需重新解析分享）。</summary>
        private sealed class ResumeFetchOutcome
        {
            public string Url;
            public string FailWhy;
            public bool FailLogin;

            /// <summary>非空 = 这条要跳过（文案与 NeedLogin 已在里面）。</summary>
            public SkippedResume Skip;

            /// <summary>true = 缺分享信息，记进 needReparse 让用户回「下载」页重新解析。</summary>
            public bool NeedsReparse;

            public string Name;
        }


        /// <summary>续传批次收尾：把「跳过几条 / 哪些需要重新解析」说清楚（一条日志 + 一条通知条）。</summary>
        private void ReportResumeSkips(List<SkippedResume> skipped, List<string> needReparse)
        {
            // 统一汇总：跳过几条、分别叫什么，一条日志说清，别让用户猜。
            if (skipped.Count > 0)
            {
                Log(string.Format("有 {0} 个任务这次没能开始续传：{1}",
                    skipped.Count, string.Join("、", skipped.Select(s => s.Name).ToArray())));
            }
            // 🚨 2026-11-02：阿里/迅雷「缺分享信息」这一类**不是网络问题**，
            // 必须在界面上说清楚「怎么办」，而不是只留一句「续传失败」。
            if (needReparse.Count > 0)
            {
                Log(string.Format("有 {0} 个阿里/迅雷任务缺分享信息，需要重新解析：{1}",
                    needReparse.Count, string.Join("、", needReparse.ToArray())));
                int rn = needReparse.Count;
                // 用**非模态**通知条而不是模态弹窗：
                RunOnUi(() => NotifyToast.Show("需要重新解析分享",
                    string.Format("{0} 个旧任务缺分享信息，回「下载」页重新解析该链接即可接着下（不会重下）", rn),
                    null));
            }
        }

        /// <summary>续传一条都没成功时的收尾：说清原因、给出下一步（记录与进度都还在）。</summary>
        private void ReportNothingResumed(List<SkippedResume> skipped)
        {
            Log("没有任务成功取到直链。");
            // 有跳过项时说明记录还在，用户可以从「未完成 N」入口再试一次。
            if (skipped.Count > 0)
            {
                int n = skipped.Count;
                // 用户明明登着，被告知去登录，重登一遍当然还是失败。
                bool anyLogin = skipped.Any(s => s.NeedLogin);
                string why = ResumeBatchRules.JoinDistinctReasons(
                    skipped.Select(s => s.Reason), 3);
                if (anyLogin)
                {
                    NoticeNeedLogin(string.Format(
                        "这 {0} 个任务需要登录对应网盘才能续传，记录和进度都在，登录后可再试一次", n));
                }
                else
                {
                    Log("重新取直链失败的原因：" + why);
                    RunOnUi(() => NotifyToast.Show("这次没能续传",
                        string.Format("这 {0} 个任务这次没重新取到直链：{1}。"
                            + "进度和记录都在，稍后再点「继续下载」就行；一直不行就回「下载」页"
                            + "重新解析这个分享，已下载的部分不会重下", n, why),
                        null));
                }
            }
            return;
    }

        /// <summary>用**实际成功的那批**重排线程：预分配是按全部任务算的，失败几条后会只剩 4 路； Size=0 的任务也要用取链时拿到的真实大小重算（否则永远 4 路）。</summary>
        private void ReallocateResumeThreads(List<DownloadJob> jobs,
            IDictionary<PendingTask, long> knownSizes, int taskCount)
        {
            // 根因是 alloc 在**取链之前**就按全部任务算好了。用户这次续传 4 个任务，
            // 其中 3 个阿里分享因缺分享 ID 失败被跳过，只剩 1 个夸克任务；
            if (ResumeBatchRules.ShouldReallocateThreads(jobs.Count, taskCount, knownSizes.Count))
            {
                // 用「取链拿到的真实大小」优先，没有就退回记录里的大小。
                var realSizes = new List<long>(jobs.Count);
                foreach (var j in jobs)
                {
                    long sz = 0;
                    if (j.Pending != null)
                    {
                        sz = j.Pending.Size;
                        // 若这条任务在 knownSizes 里有更准的值，用它
                        foreach (var kv in knownSizes)
                        {
                            if (kv.Key.Fid == j.Pending.Fid && kv.Value > 0)
                            {
                                sz = kv.Value;
                                break;
                            }
                        }
                    }
                    realSizes.Add(sz);
                }
                // 🚨 2026-11-07：续传批可能混合网盘，重分配也必须**按网盘分桶**
                //    （见 AllocateThreadsByPan）。整批用一个 cap 会把迅雷撑爆或把夸克饿死。
                var realAlloc = AllocateThreadsByPan(
                    realSizes,
                    jobs.Select(j => (PanKind)j.PanKind).ToList());
                for (int i = 0; i < jobs.Count; i++)
                {
                    if (i < realAlloc.Length && realAlloc[i] > 0)
                        jobs[i].Threads = realAlloc[i];
                }
                LogDetail(string.Format(
                    "按实际成功续传的 {0} 个任务重新分配连接数：{1}（原预估值是按 {2} 个算的，含已失败的）",
                    jobs.Count,
                    string.Join(" / ", realAlloc.Select(x => x.ToString()).ToArray()),
                    taskCount));
            }
        }

        /// <summary>续传批次提交：打印预分配、建行、一次性切回 UI 线程把任务加进去并启动。</summary>
        private void CommitResumedJobs(List<DownloadJob> jobs, int[] alloc)
        {
            LogAllocation(alloc);

            // 🚨 2026-11-01：这三步**全是 UI 操作**（改 _tasks 集合、刷日志框、
            // 「任务加进来了但一直排队、没速度」。必须整体切回主线程。
            RunOnUi(() =>
            {
                // 2026-12-22（PR #25 第 3 项）：同 Dest 已有活跃任务/本批重复 → 跳过，避免点一次继续任务翻倍。
                var liveDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var t in _tasks)
                {
                    if (t == null || t.Job == null || string.IsNullOrEmpty(t.Job.Dest)) continue;
                    if (t.State == JobState.Completed || t.State == JobState.Failed || t.State == JobState.Cancelled) continue;
                    liveDests.Add(t.Job.Dest);
                }

                // 一次性加：续传可能一次恢复几十上百条，逐条加会让分组视图反复重排
                var resumedRows = new List<TaskItem>(jobs.Count);
                var accepted = new List<DownloadJob>(jobs.Count);
                foreach (var job in jobs)
                {
                    if (!string.IsNullOrEmpty(job.Dest) && !liveDests.Add(job.Dest))
                    {
                        Log("已跳过同名任务：" + job.Name + "（该路径已有任务在跑，不会再起第二条）");
                        continue;
                    }
                    accepted.Add(job);
                    resumedRows.Add(new TaskItem(job, job.Name));
                }
                if (accepted.Count == 0) return;

                AddTaskRows(resumedRows);
                Log("已续传 " + accepted.Count + " 个任务。");
                RunJobs(accepted);
            });
        }


        /// <summary>把一段 UI 操作切回主线程执行（已在主线程则直接执行）。</summary>
        /// <summary>从点击源往上找最近的 CheckBox（判断这次点击是不是点在复选框上）。</summary>
        private static System.Windows.Controls.CheckBox FindAncestorCheckBox(DependencyObject node)
        {
            while (node != null)
            {
                var cb = node as System.Windows.Controls.CheckBox;
                if (cb != null) return cb;
                node = System.Windows.Media.VisualTreeHelper.GetParent(node);
            }
            return null;
        }


        /// <summary>从点击源解析出它所在的那一行（PendingRow）。</summary>
        private static PendingRow ResolvePendingRow(ListBox box, DependencyObject src)
        {
            if (box == null || src == null) return null;

            // ① 先看点击源自己的 DataContext（最常见的路径：点到 TextBlock / Border）
            var fe = src as FrameworkElement;
            if (fe != null && fe.DataContext is PendingRow)
                return fe.DataContext as PendingRow;

            // ② 再往上找 ListBoxItem 容器
            try
            {
                var item = ItemsControl.ContainerFromElement(box, src) as ListBoxItem;
                if (item != null) return item.DataContext as PendingRow;
            }
            catch
            {
                // ContainerFromElement 拿不到容器时，下面 ③ 还会沿可视树逐层找 DataContext；三条路径都不命中才返回 null，行点击不会因此误判。
            }

            // ③ 最后沿可视树向上逐层试 DataContext
            var node = src;
            while (node != null)
            {
                var el = node as FrameworkElement;
                if (el != null && el.DataContext is PendingRow)
                    return el.DataContext as PendingRow;
                node = System.Windows.Media.VisualTreeHelper.GetParent(node);
            }
            return null;
        }


        private void RunOnUi(Action action)
        {
            if (action == null) return;
            try
            {
                if (Dispatcher.CheckAccess())
                {
                    action();
                }
                else
                {
                    Dispatcher.Invoke(action);
                }
            }
            catch
            {
                // UI 更新失败不能反过来打断续传主流程
            }
        }


        /// <summary>给"续传任务"用的重新取链回调（基于 Job 上的 Pending 上下文）。</summary>
        private async Task<string> RefreshLinkAsyncForPending(DownloadJob job, CancellationToken ct)
        {
            var p = job.Pending;
            if (p == null || string.IsNullOrEmpty(p.Fid))
                return null;
            try
            {
                // 🚨🚨 2026-11-02 修「UC 续传 HTTP 403」：
                // 请求 CDN 必然 403（日志：直链HTTP 403 签名过期/防盗链，重试 2 次后失败）。
                var route = LinkRoutePolicy.DecideRefresh(p.FromShare, p.PanKind);

                if (route == LinkRefreshRoute.ProviderOwn)
                {
                    return await RefreshOwnLinkForPendingAsync(
                        (PanKind)p.PanKind, p.Fid, p.Token, ct).ConfigureAwait(false);
                }

                if (route == LinkRefreshRoute.PanProviderShare)
                {
                    // 去请求别的网盘，必然失败。
                    return await RefreshOtherPanLinkForPendingAsync(p, ct).ConfigureAwait(false);
                }

                if (route == LinkRefreshRoute.QuarkShare)
                {
                    // 与续传入队同理：旧 stoken 过期就自动重解析分享换新凭证。
                    return await GetShareLinkWithReResolveAsync(
                        ShareClient, p.Fid, p.Token, p.PwdId, p.Stoken, p.Passcode,
                        p.StartFid, p.ShareRelDir,
                        (freshStoken, freshToken) =>
                        {
                            p.Stoken = freshStoken;
                            p.Token = freshToken;
                        }, ct).ConfigureAwait(false);
                }

                var ownFiles = new List<PanFileEntry>
                {
                    new PanFileEntry { Fid = p.Fid, Token = p.Token ?? "" },
                };

                // 🚨 2026-11-02：夸克/UC 的自有网盘任务，必须用**网盘类型匹配**的客户端取链。
                // 🚨🚨 2026-11-02 修「手动下载能成、续传 403」的真正根因：
                if (route == LinkRefreshRoute.QuarkOwn)
                {
                    var kind2 = (PanKind)p.PanKind;

                    // ① 优先复用全局客户端（令牌是活的，和手动下载同一条路）
                    var live = _panAccount.Client;
                    if (live != null && live.Kind == kind2)
                    {
                        try
                        {
                            var oneTarget = new List<LinkTarget>
                            {
                                new LinkTarget { Fid = p.Fid, Token = p.Token ?? "" },
                            };
                            var one = await LinkFetchGateway
                                .FetchQuarkOwnAsync(live, oneTarget)
                                .ConfigureAwait(false);
                            var pickedLive = LinkPick.FirstUsable(one);
                            var u = pickedLive == null ? null : pickedLive.DownloadUrl;
                            if (!string.IsNullOrEmpty(u))
                                return u;
                        }
                        catch (Exception ex)
                        {
                            LogDetail("[续传] 用当前客户端取链失败(" + PanUrlParser.DisplayNameOf(kind2) + "): " + ex.Message);
                        }
                    }

                    // ② 全局客户端网盘对不上（或取链失败）→ 用**按网盘探活后**的客户端。
                    // 🚨🚨🚨 2026-11-02 修两个叠加的严重问题：
                    var byKind = await EnsureLiveQuarkClientAsync(kind2, ct).ConfigureAwait(false);
                    if (byKind != null)
                    {
                        bool borrowed = IsBorrowedQuarkClient(byKind);
                        try
                        {
                            var oneTarget2 = new List<LinkTarget>
                            {
                                new LinkTarget { Fid = p.Fid, Token = p.Token ?? "" },
                            };
                            var one = await LinkFetchGateway
                                .FetchQuarkOwnAsync(byKind, oneTarget2)
                                .ConfigureAwait(false);
                            var picked = LinkPick.FirstUsable(one);
                            return picked == null ? null : picked.DownloadUrl;
                        }
                        finally
                        {
                            // 借来的（全局/缓存里的）**绝不能** Dispose。
                            if (!borrowed)
                            {
                                try { byKind.Dispose(); } catch { /* 借来的客户端不 Dispose；自己建的临时实例用完即弃，Dispose 失败只留下无引用对象，直链已经取到。 */ }
                            }
                        }
                    }
                }

                var ownLinksResult = await OwnLinksAsync(ownFiles).ConfigureAwait(false);
                var ownPicked = LinkPick.FirstUsable(ownLinksResult);
                return ownPicked == null ? null : ownPicked.DownloadUrl;
            }
            catch { return null; }
        }


        /// <summary>续传时给非夸克网盘的任务重新取直链。</summary>
        /// <summary>续传取链的统一结果：**直链 + 文件真实大小**。</summary>
        private sealed class RefreshedLink
        {
            public string Url;
            public long Size;
            /// <summary>失败时的**真实**原因（人话，直接能显示给用户）；成功时为空。</summary>
            public string Error;
            /// <summary>失败是不是因为「这家网盘没登录」。</summary>
            public bool NeedLogin;
        }


        /// <summary>这次没能开始续传的一条，连同「为什么」与「是不是真的缺登录态」。</summary>
        /// <summary>续传批次持有的客户端引用：允许被换成「按网盘探活后的临时实例」， 并保留「借来的实例（全局/缓存里的）绝不 Dispose」这条规则 —— 它对应过「续传把全局会话弄死、用户必须重新登录」的事故。</summary>
        private sealed class ResumeClientRef
        {
            public QuarkClient Value;

            public ResumeClientRef(QuarkClient value)
            {
                Value = value;
            }
        }


        private sealed class SkippedResume
        {
            public string Name;
            public string Reason;
            public bool NeedLogin;
        }


        private async Task<string> RefreshOtherPanLinkForPendingAsync(PanKind kind, string shareId,
            string passcode, string startFid, string fid, string token, CancellationToken ct)
        {
            var r = await FetchShareLinkForPendingAsync(kind, shareId, passcode, startFid, fid, token, ct)
                .ConfigureAwait(false);
            return r == null ? null : r.Url;
        }


        private async Task<RefreshedLink> FetchShareLinkForPendingAsync(PanKind kind, string shareId,
            string passcode, string startFid, string fid, string token, CancellationToken ct,
            string name = null, long size = 0)
        {
            IPanProvider provider = null;
            try
            {
                // 阿里/迅雷走 CreateProviderFor；新四家凭证在 Settings 新字段，用注册表直接建。
                provider = (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                    ? CreateProviderFor(kind)
                    : CreateExtendedPanProvider(kind);
                if (provider == null || !provider.IsLoggedIn)
                {
                    LogDetail(PanUrlParser.DisplayNameOf(kind)
                        + " 未配置凭证，无法为续传任务重新取链。请到设置里补上。");
                    return new RefreshedLink
                    {
                        NeedLogin = true,
                        Error = PanUrlParser.DisplayNameOf(kind) + " 没有登录态",
                    };
                }

                var shareRef = new PanShareRef
                {
                    Kind = kind,
                    ShareId = shareId ?? "",
                    Passcode = passcode ?? "",
                    StartFid = string.IsNullOrEmpty(startFid) ? "0" : startFid,
                };

                var one = new List<PanFileEntry>
                {
                    // 名字/大小要带上：迅雷转存前会按「同名同大小」复用中转文件夹里的旧副本，
                    // 不带就只能再转存一份（旧续传记录没有 SavedFid 时尤其明显）。
                    new PanFileEntry { Fid = fid, Token = token ?? "", Name = name ?? "", Size = size },
                };

                var links = await provider.GetShareDownloadLinksAsync(shareRef, one, ct)
                    .ConfigureAwait(false);

                var hit = links == null
                    ? null
                    : links.FirstOrDefault(l => !string.IsNullOrEmpty(l.DownloadUrl));
                if (hit == null)
                {
                    return new RefreshedLink
                    {
                        Error = string.IsNullOrEmpty(provider.LastError)
                            ? "服务端没返回直链"
                            : provider.LastError,
                    };
                }
                // 🚨 把 Size 一起带回去 —— 见 RefreshedLink 的注释。
                return new RefreshedLink { Url = hit.DownloadUrl, Size = hit.Size };
            }
            catch (Exception ex)
            {
                LogDetail("续传取链失败（" + PanUrlParser.DisplayNameOf(kind) + "）: " + ex.Message);
                return new RefreshedLink { Error = ex.Message };
            }
            finally
            {
                if (provider != null)
                {
                    try { provider.Dispose(); } catch { /* 取链用的临时 provider 在 finally 里释放；Dispose 失败不影响已返回的 RefreshedLink（成功直链或错误原因）。 */ }
                }
            }
        }


        /// <summary>续传任务该带的下载 Cookie（按「这条任务来自哪家网盘」，不是当前登录账号）。</summary>
        private string PendingDownloadCookie(PanKind kind, QuarkClient quarkClient)
        {
            // provider 通道（阿里/迅雷/移动/城通/天翼/PikPak）：预签名直链不需要 Cookie，带了反而可能被判非法。
            if (LinkRoutePolicy.IsProviderKind(kind))
                return "";

            // 夸克 / UC：优先用**同一家**活客户端的新鲜 Cookie。
            if (quarkClient != null
                && quarkClient.Kind == kind
                && !string.IsNullOrEmpty(quarkClient.CookieStr))
            {
                return quarkClient.CookieStr;
            }

            // 兜底：配置快照（可能已过期，但总比空着强）。
            if (_settings == null) return "";
            return kind == PanKind.Uc ? (_settings.UcCookie ?? "") : (_settings.Cookie ?? "");
        }


        /// <summary>算出「现在这一家网盘、当前登录的这个账号」的指纹。</summary>
        private string ComputeAccountTag(int panKind)
        {
            try
            {
                var kind = (PanKind)panKind;

                // 🚨 2026-11-22：令牌型（阿里/迅雷/PikPak）改用**真正的账号 id**（阿里 user_id / 迅雷 sub），
                // 不能因为算不出身份就把任务判死（红线 14）。
                if (GeZi.Core.Accounts.CredentialPolicies.IsTokenKind(kind))
                {
                    string aid = kind == PanKind.Aliyun
                        ? (_settings.AliyunUserId ?? "")
                        : kind == PanKind.Xunlei
                            ? (_settings.XunleiWebSub ?? "")
                            : "";   // PikPak 暂无可靠账号 id 字段：算不出就不判死
                    return string.IsNullOrEmpty(aid) ? "" : "aid:" + aid;
                }

                // 🚨 2026-11-22：必须取**这家网盘自己的**客户端（ClientForKind）。
                var ownClient = ClientForKind(kind);
                string cred = ownClient != null && !string.IsNullOrEmpty(ownClient.CookieStr)
                    ? ownClient.CookieStr
                    : PanCredentialFor(kind);
                return AccountStore.StableCookieFingerprint(cred);
            }
            catch { return ""; }
        }


        /// <summary>续传前校验账号是否匹配。</summary>
        private string CheckAccountMismatch(PendingTask p)
        {
            if (p == null) return "";
            // 老任务没有这个字段 → 不校验（不能把历史任务判死，这是兼容底线）
            if (string.IsNullOrEmpty(p.AccountTag)) return "";
            string now = ComputeAccountTag(p.PanKindValue);
            // 现在算不出指纹（没凭证/凭证残缺）→ 也不拦，交给后面的取链去报真实原因
            if (string.IsNullOrEmpty(now)) return "";
            if (string.Equals(now, p.AccountTag, StringComparison.Ordinal)) return "";
            // 🚨 2026-11-22：只有**同一类可靠身份**才比较。
            // 宁愿不说，也不许误判（红线 14）。
            if (!GeZi.Core.Support.AccountIdentity.Comparable(now, p.AccountTag)) return "";

            // 2026-12-06：原来只说「另一个账号」，可很多情况其实是同一个账号重新登录/换了设备，
            // 用户看到这句话只会觉得软件认错了。把两种可能都说清楚，并说明进度不会丢。
            string panName = PanUrlParser.DisplayNameOf((PanKind)p.PanKindValue);
            return "这条任务是「" + panName + "」的另一个登录状态下载的：可能是换了账号，"
                + "也可能是同一账号重新登录/换了设备。"
                + Environment.NewLine + Environment.NewLine
                + "进度记录都还在，不会从头下。换回原来的账号再试，或直接重新下载都会接着续。";
        }


        /// <summary>续传时给阿里/迅雷的**自有网盘**任务重新取直链。</summary>
        private async Task<string> RefreshOwnLinkForPendingAsync(PanKind kind, string fid,
            string token, CancellationToken ct)
        {
            var r = await FetchOwnLinkForPendingAsync(kind, fid, token, ct).ConfigureAwait(false);
            return r == null ? null : r.Url;
        }


        /// <summary>自有网盘取链的**带大小版本**（续传入队用）。</summary>
        private async Task<RefreshedLink> FetchOwnLinkForPendingAsync(PanKind kind, string fid,
            string token, CancellationToken ct)
        {
            IPanProvider provider = null;
            try
            {
                // 阿里/迅雷走 CreateProviderFor；新四家凭证在 Settings 新字段，用注册表直接建。
                provider = (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                    ? CreateProviderFor(kind)
                    : CreateExtendedPanProvider(kind);
                if (provider == null || !provider.IsLoggedIn)
                {
                    LogDetail(PanUrlParser.DisplayNameOf(kind)
                        + " 未配置凭证，无法为续传任务重新取链。请到设置里补上。");
                    return new RefreshedLink
                    {
                        NeedLogin = true,
                        Error = PanUrlParser.DisplayNameOf(kind) + " 没有登录态",
                    };
                }

                var one = new List<PanFileEntry>
                {
                    new PanFileEntry { Fid = fid, Token = token ?? "" },
                };

                var links = await provider.GetOwnDownloadLinksAsync(one, ct).ConfigureAwait(false);
                var hit = links == null
                    ? null
                    : links.FirstOrDefault(l => !string.IsNullOrEmpty(l.DownloadUrl));
                if (hit == null)
                {
                    return new RefreshedLink
                    {
                        Error = string.IsNullOrEmpty(provider.LastError)
                            ? "服务端没返回直链"
                            : provider.LastError,
                    };
                }
                return new RefreshedLink { Url = hit.DownloadUrl, Size = hit.Size };
            }
            catch (Exception ex)
            {
                LogDetail("续传取链失败（" + PanUrlParser.DisplayNameOf(kind) + "）: " + ex.Message);
                return new RefreshedLink { Error = ex.Message };
            }
            finally
            {
                if (provider != null)
                {
                    try { provider.Dispose(); } catch { /* 自有网盘的 provider 同样在 finally 释放；Dispose 失败不影响返回的直链或错误信息。 */ }
                }
            }
        }


        /// <summary>PendingInfo 版本（下载中换链用）。</summary>
        private Task<string> RefreshOtherPanLinkForPendingAsync(PendingInfo p, CancellationToken ct)
        {
            return RefreshOtherPanLinkForPendingAsync((PanKind)p.PanKind, p.PwdId, p.Passcode,
                p.StartFid, p.Fid, p.Token, ct);
        }


        /// <summary>PendingTask 版本（重启后续传用）。</summary>
        /// <summary>为一条「缺分享 ID」的续传记录找回它所属的分享 ID。</summary>
        private string TryRecoverShareIdForPending(PendingTask p)
        {
            // 🚨🚨 2026-11-02 撤销上一轮的错误实现。
            // 猜错的代价（去请求一个别人的分享）比直接失败更糟。
            return null;
        }


        private Task<string> RefreshOtherPanLinkForPendingAsync(PendingTask p, CancellationToken ct)
        {
            return RefreshOtherPanLinkForPendingAsync((PanKind)p.PanKindValue, p.PwdId, p.Passcode,
                p.StartFid, p.Fid, p.Token, ct);
        }
    }
}
