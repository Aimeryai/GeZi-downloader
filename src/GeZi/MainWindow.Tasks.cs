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

        /// <summary>把所有在跑的任务**汇总成一行**写进日志。</summary>
        private void LogAggregateProgress()
        {
            try
            {
                // 仍把它算进汇总就会出现「删完了日志还在报『下载中：1 个任务（0 个在跑）』」。
                var active = _tasks.Where(t => t.State == JobState.Downloading
                                            || t.State == JobState.Queued
                                            || t.State == JobState.Paused).ToList();
                if (active.Count == 0)
                {
                    _lastProgressLog = null;   // 这一批结束了，下次重新开始
                    return;
                }

                // 🚨 2026-11-07：日志里的总速度也用平滑值，避免 0↔10MB/s 跳动误导判断。
                // 收尾（合并/校验）阶段不算速度：Phase 非空的任务不计入总速度。
                double speed = active.Where(t => string.IsNullOrEmpty(t.Phase)).Sum(t => t.DisplaySpeed);
                long done = active.Sum(t => t.Done);
                long total = active.Sum(t => t.Total);
                int running = active.Count(t => t.State == JobState.Downloading);

                // 🚨 2026-11-08：日志里的总进度用**向下截断**，不是四舍五入。
                string pct = total > 0
                    ? (Math.Floor(done * 1000.0 / total) / 10.0).ToString("F1") + "%"
                    : "—";
                // 分链速度：把所有在跑任务的分链明细按链求和（单任务时就是它自己）。
                double[] linkSum = null;
                foreach (var t in active)
                {
                    double[] ls = t.LinkSpeeds;
                    if (ls == null) continue;
                    if (linkSum == null) linkSum = new double[ls.Length];
                    int n = Math.Min(ls.Length, linkSum.Length);
                    for (int i = 0; i < n; i++) linkSum[i] += ls[i];
                }

                string linkText = "";
                if (linkSum != null)
                {
                    var parts = new List<string>(linkSum.Length);
                    for (int i = 0; i < linkSum.Length; i++)
                    {
                        // 主链（索引 0）永远列出来当锚点；备用链这一轮没流量就不占版面。
                        if (i > 0 && linkSum[i] <= 0) continue;
                        parts.Add("链" + (i + 1) + " " + Util.FormatSize((long)linkSum[i]) + "/s");
                    }
                    if (parts.Count > 1) linkText = string.Join(" / ", parts) + "，";
                }

                string line = string.Format("下载中：{0} 个任务（{1} 个在跑），{4}总速度 {2}/s，总进度 {3}",
                    active.Count, running,
                    Util.FormatSize((long)speed), pct, linkText);

                if (line == _lastProgressLog) return;   // 没变化就不重复打
                _lastProgressLog = line;
                // 每秒进度对日常视图是噪音（任务行已有进度条 + 速度），算专业级
                LogDetail(line);
            }
            catch
            {
                // 这里只拼一行进度汇总写 Detail 日志；拼装或写日志失败不影响下载循环与任务状态，下一次定时刷新会重新生成整行。
            }
        }


        /// <summary>文件列表筛选框变化：只按名称包含关键字过滤，不改动底层集合。</summary>
        private void OnFileFilterChanged(object sender, TextChangedEventArgs e)
        {
            _fileFilter = (FileFilterBox.Text ?? "").Trim();
            try { _filesView?.Refresh(); } catch { /* 筛选词已写入 _fileFilter，Refresh 只负责立即重排视图；失败时下一次集合变化或再次输入会按同一谓词重筛。 */ }
        }


        /// <summary>目录在前、文件在后，同类按名称排序 —— 与 Python Flet 版一致。</summary>
        private static List<ShareFileItem> SortDirEntries(IList<QuarkFileEntry> items)
        {
            return items
                .OrderBy(it => it.IsDir ? 0 : 1)
                .ThenBy(it => it.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(it => new ShareFileItem
                {
                    Fid = it.Fid, Name = it.Name, Size = it.Size,
                    IsDir = it.IsDir, Token = it.Token,
                })
                .ToList();
        }


        /// <summary>「顺次取链 + 顺次下载」的批次上下文。</summary>
        private sealed class ChainRun
        {
            private int _chunksLeft;     // 还没启动的块数
            private int _chunksActive;   // 已启动但还没跑完的块数
            private readonly object _sync = new object();

            public readonly List<DownloadJob> AllJobs = new List<DownloadJob>();
            public readonly int TotalFiles;

            public ChainRun(int totalChunks, int totalFiles)
            {
                _chunksLeft = totalChunks;
                TotalFiles = totalFiles;
            }

            /// <summary>某一块已经启动（开始下载）。</summary>
            public void ChunkStarted()
            {
                lock (_sync)
                {
                    if (_chunksLeft > 0) _chunksLeft--;
                    _chunksActive++;
                }
            }

            /// <summary>这一块没有可取的文件（跳过），只减少待启动计数。</summary>
            public void SkipChunk()
            {
                lock (_sync) { if (_chunksLeft > 0) _chunksLeft--; }
            }

            /// <summary>返回 true 表示所有块都已彻底结束。</summary>
            public bool NotifyChunkDone()
            {
                lock (_sync)
                {
                    if (_chunksActive > 0) _chunksActive--;
                    return _chunksLeft == 0 && _chunksActive == 0;
                }
            }

            /// <summary>取链提前结束（取消/异常）时把没启动的块作废；返回 true 表示可以立刻收尾。</summary>
            public bool AbortRemaining()
            {
                lock (_sync)
                {
                    _chunksLeft = 0;
                    return _chunksActive == 0;
                }
            }
        }


        /// <summary>取某个目录所在盘的可用空间（字节）。</summary>
        private static long FreeSpaceOn(string dir)
        {
            try
            {
                string root = System.IO.Path.GetPathRoot(dir);
                if (string.IsNullOrEmpty(root)) return 0;
                var drive = new System.IO.DriveInfo(root);
                return drive.IsReady ? drive.AvailableFreeSpace : 0;
            }
            catch
            {
                return 0;
            }
        }


        /// <summary>下载前检查目标磁盘剩余空间（2026-11-22）。</summary>
        private bool EnsureDiskSpaceForJobs(List<DownloadJob> jobs)
        {
            try
            {
                if (jobs == null || jobs.Count == 0) return true;

                // 大小来自 PendingInfo（DownloadJob 自己没有 Size 字段）：
                // 入队时把分享/网盘那边拿到的 Size 记进 Pending，这里直接读。
                long needed = 0;
                foreach (DownloadJob j in jobs)
                {
                    if (j == null || j.Pending == null) continue;
                    if (j.Pending.Size <= 0) continue;
                    // 🚨 2026-12-03（T02）：续传时文件已预分配、已下部分已占盘，
                    long done = 0;
                    TaskItem row = _tasks.FirstOrDefault(t => t != null && t.Job == j);
                    if (row != null && row.Done > 0) done = row.Done;
                    long remain = j.Pending.Size - done;
                    if (remain > 0) needed += remain;
                }
                if (needed <= 0) return true;   // 大小未知 → 不拦

                string dir = null;
                foreach (DownloadJob j in jobs)
                {
                    if (j == null || string.IsNullOrEmpty(j.Dest)) continue;
                    dir = System.IO.Path.GetDirectoryName(j.Dest);
                    if (!string.IsNullOrEmpty(dir)) break;
                }
                if (string.IsNullOrEmpty(dir)) return true;

                // 2026-11-22：顺序写已下架，落盘恒为共写（预分配），1 倍空间就够。
                const bool sequential = false;
                long required = DownloadSizing.RequiredDiskBytes(needed, sequential);

                long free = FreeSpaceOn(dir);
                if (free <= 0) return true;     // 查不到（UNC / 未就绪）→ 不拦
                if (free >= required) return true;

                string drive = System.IO.Path.GetPathRoot(dir) ?? dir;
                string needLine = "这批文件需要：" + Util.FormatSize(needed);
                string text =
                    "目标磁盘空间不足，按现在的空间很可能下到一半就失败。" + Environment.NewLine
                    + Environment.NewLine
                    + needLine + Environment.NewLine
                    + "磁盘 " + drive + " 剩余：" + Util.FormatSize(free) + Environment.NewLine
                    + "还差：" + Util.FormatSize(required - free) + Environment.NewLine
                    + Environment.NewLine
                    + "建议先清理磁盘，或把下载目录换到空间更大的盘。" + Environment.NewLine
                    + "仍然开始下载吗？";

                System.Windows.MessageBoxResult r = AppDialog.Show(
                    this, text, "磁盘空间不足",
                    System.Windows.MessageBoxButton.YesNo,
                    System.Windows.MessageBoxImage.Warning,
                    System.Windows.MessageBoxResult.No);

                if (r == System.Windows.MessageBoxResult.Yes)
                {
                    Log("磁盘空间不足（需要 " + Util.FormatSize(required)
                        + "，剩余 " + Util.FormatSize(free) + "），用户选择仍然下载。");
                    return true;
                }

                // 取消：把刚加进列表的行清掉，别留下「排队中」的僵尸。
                foreach (DownloadJob j in jobs)
                {
                    if (j == null) continue;
                    TaskItem item = _tasks.FirstOrDefault(t => t != null && t.Job == j);
                    if (item != null) RemoveTaskRow(item);
                }
                Log("已取消下载：目标磁盘空间不足（需要 " + Util.FormatSize(needed)
                    + "，剩余 " + Util.FormatSize(free) + "）。");
                return false;
            }
            catch
            {
                return true;   // 检查本身出问题绝不能挡住下载
            }
        }


        private async void RunJobs(List<DownloadJob> jobs)
        {
            await RunJobsCoreAsync(jobs, null).ConfigureAwait(true);
        }


        /// <summary>下载一批任务的核心。 为 null = 一次性整批（老路径，跑完即收尾）； 非 null = 「顺次取链 + 顺次下载」里的一个块，收尾要等所有块都跑完。</summary>
        private async Task RunJobsCoreAsync(List<DownloadJob> jobs, ChainRun chain)
        {
            // 🚨 2026-11-22 用户诉求：「下载文件的时候磁盘内存不够你怎么没给弹窗提示」。
            // 只能等下到一半写盘抛 IOException，任务失败，用户事后才知道。
            if (!EnsureDiskSpaceForJobs(jobs))
                return;

            var progress = new Progress<JobUpdate>(OnJobUpdate);
            // 把 scheduler 抓到局部变量再 await。
            var scheduler = _scheduler;
            System.Threading.Interlocked.Increment(ref _batchRunningCount);
            // 新任务已入队 → 合并按钮立刻切成「暂停全部」（不用等第一次进度上报）
            UpdatePauseAllButton(force: true);
            // 立刻开启保活，别等 30 秒的定时器 —— 用户可能点完就去睡觉了
            RefreshSleepGuard();
            try
            {
                await scheduler.RunAllAsync(jobs, progress, CancellationToken.None);
            }
            catch (ObjectDisposedException ex)
            {
                // 兜底：即便将来又有别的路径 Dispose 了 scheduler，也不该让用户
                // 看到"已释放该信号量"这种无信息量的英文异常名。
                LogDetail("下载被中断：下载器被重新初始化（请重新开始该任务，已下载部分会续传）。" + ex.Message);
            }
            catch (Exception ex)
            {
                Log("下载异常: " + ex.Message);
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref _batchRunningCount);
            }
            LogDetail("本块下载结束");

            // 🚨 2026-12-03（T04）：收尾必须在 try 里 —— 它原来在 try/finally 之外，
            try
            {
                if (chain == null)
                    await FinishBatchAsync(jobs).ConfigureAwait(true);
                else if (chain.NotifyChunkDone())
                    await FinishBatchAsync(chain.AllJobs).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Log("收尾异常: " + ex.Message);
            }
        }


        /// <summary>整批收尾：汇总日志 + 清理网盘中转文件。</summary>
        private async Task FinishBatchAsync(List<DownloadJob> jobs)
        {
            // 整批结束时在日志里汇总一次（原托盘气泡通知已随"后台功能"一起移除）。
            try
            {
                // ⚠️ 不在任务列表里的（更新包）**不参与**这批汇总 —— 它有自己的收尾提示；
                //    若把它算进来，会被当成"未完成"，打出一句假的「下载失败」。
                int ok = 0, fail = 0, skipped = 0;
                foreach (var j in jobs)
                {
                    var t = FindTaskRow(j);
                    if (t == null) continue;
                    if (t.State == JobState.Completed) ok++;
                    // 去重跳过不算失败：它根本没开始下载，也没有出错。
                    else if (t.State == JobState.Skipped) skipped++;
                    else fail++;
                }
                string skipNote = skipped > 0
                    ? string.Format("（另有 {0} 个重复任务已跳过）", skipped) : "";
                if (ok + fail + skipped == 0)
                {
                    // 整批都不在任务列表里 → 不打汇总
                }
                else if (ok > 0 && fail == 0)
                    Log(string.Format("全部完成：{0} 个文件已下载完成。", ok) + skipNote);
                else if (ok > 0)
                    Log(string.Format("下载结束：{0} 个完成，{1} 个未完成。", ok, fail) + skipNote);
                else if (fail > 0)
                    Log(string.Format("下载失败：{0} 个文件未能完成，请查看任务列表。", fail) + skipNote);
                else
                    Log(string.Format("已跳过 {0} 个重复任务（同一文件已在下载中）。", skipped));
            }
            catch
            {
                // 批末汇总只是给用户看的日志，统计失败不改变任何任务状态；下面的 CleanupTransferredAsync 仍会继续执行。
            }

            await CleanupTransferredAsync().ConfigureAwait(true);
        }


        /// <summary>往任务列表加一行，并同步 Job→行 的反查索引。</summary>
        private TaskItem AddTaskRow(TaskItem item)
        {
            _tasks.Add(item);
            if (item != null && item.Job != null)
                _taskByJob[item.Job] = item;
            return item;
        }


        /// <summary>批量往任务列表加行。 🚨 为什么不能用 ICollectionView.DeferRefresh() 包住一批 Add（2026-11-01 事故）： DeferRefresh 的语义是「暂停刷新，期间**禁止**修改…</summary>
        private void AddTaskRows(IList<TaskItem> items)
        {
            if (items == null || items.Count == 0) return;

            // 只有一条就没必要挂起副作用
            if (items.Count == 1)
            {
                AddTaskRow(items[0]);
                return;
            }

            bool prev = _suppressTaskSync;
            _suppressTaskSync = true;
            try
            {
                // AddTaskRow 内部同步维护 Job→行 反查索引，不能绕过它。
                for (int i = 0; i < items.Count; i++)
                    AddTaskRow(items[i]);
            }
            finally
            {
                _suppressTaskSync = prev;
            }

            // 外层如果已经在批量里（prev==true），由最外层负责统一同步。
            if (!prev)
                SyncTaskSideEffects();
        }


        /// <summary>任务集合变更后的三项副作用：空态插画、分类 Tab 计数、未完成任务落盘。</summary>
        private void SyncTaskSideEffects()
        {
            try
            {
                UpdateEmptyStates();
                UpdateTaskFilterCounts();
                SyncPending();
            }
            catch
            {
                // 三项副作用都是可从 _tasks 重算的派生状态：空态与 Tab 计数下次任务变化会再算，SyncPending 内部自带 catch 并会自行落盘。
            }
        }


        /// <summary>按 Job 找任务行：先查字典（O(1)），查不到才退回线性兜底。</summary>
        private TaskItem FindTaskRow(DownloadJob job)
        {
            if (job == null) return null;
            TaskItem hit;
            if (_taskByJob.TryGetValue(job, out hit))
                return hit;
            // 兜底：万一有路径没走 AddTaskRow（例如老代码或异常分支），
            // 线性找一次并把索引补上，绝不因为索引缺项而丢掉进度。
            var item = _tasks.FirstOrDefault(t => t.Job == job);
            if (item != null)
                _taskByJob[job] = item;
            return item;
        }


        /// <summary>移除一行任务，并同步索引。</summary>
        private void RemoveTaskRow(TaskItem item)
        {
            if (item == null) return;
            _tasks.Remove(item);
            if (item.Job != null)
                _taskByJob.Remove(item.Job);
        }


        /// <summary>按下标移除一行任务，并同步索引。</summary>
        private void RemoveTaskRowAt(int index)
        {
            if (index < 0 || index >= _tasks.Count) return;
            var item = _tasks[index];
            _tasks.RemoveAt(index);
            if (item != null && item.Job != null)
                _taskByJob.Remove(item.Job);
        }


        private void OnJobUpdate(JobUpdate u)
        {
            var item = FindTaskRow(u.Job);
            if (item == null)
                return;

            // 🚨 2026-11-22：用户点了删除、引擎也已经真正停下 → 这才是「真的删掉了」的时刻。
            // Cancelled = 取消成功；Failed = 取消时顺手报的失败（同样是停了）；
            if (item.DeletePending
                && (u.State == JobState.Cancelled
                    || u.State == JobState.Failed
                    || u.State == JobState.Skipped
                    || u.State == JobState.Completed))
            {
                FinishDelete(item);
                return;
            }

            // ⚠️ 用户已按暂停、但下载器还在收尾时，**忽略核心报来的 Downloading**。
            bool keepPaused = item.PauseRequested && u.State == JobState.Downloading;
            if (!keepPaused)
            {
                // 2026-12-04：进入失败要打时间戳（自动慢速重试用），
                // 一旦离开失败态就清空 —— 否则下次失败会沿用上一次的时间，立刻被重试。
                if (u.State == JobState.Failed && item.State != JobState.Failed)
                {
                    item.FailedAtUtc = DateTime.UtcNow;
                }
                else if (u.State != JobState.Failed)
                {
                    item.FailedAtUtc = DateTime.MinValue;
                }

                item.State = u.State;

                // 2026-12-20：磁盘写满只写日志用户看不到，这里补一次弹窗。
                if (u.State == JobState.Failed && !item.SpaceWarned && !string.IsNullOrEmpty(u.Error)
                    && (u.Error.IndexOf("not enough space", StringComparison.OrdinalIgnoreCase) >= 0
                        || u.Error.IndexOf("disk full", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    item.SpaceWarned = true;
                    AppDialog.Show(this,
                        "磁盘空间不足，写入失败。换一个空间够的下载目录后点「重试下载」即可继续，已下部分不会重下。",
                        "磁盘空间不足",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                // 走到终态/被恢复时清掉暂停标志，避免它一直挂着影响后续状态显示
                if (u.State != JobState.Paused)
                    item.PauseRequested = false;
            }
            // 🚨 界面显示翻译后的人话，日志保留引擎原始错误（2026-10-26 用户要求）。
            string rawError = u.Error ?? "";
            item.Error = rawError.Length == 0 ? "" : ErrorText.DescribeDownloadError(rawError);
            if ((u.State == JobState.Failed || u.State == JobState.Cancelled) && rawError.Length > 0)
            {
                // 2026-12-04：失败时必须把「还能接着下」这句话说出来。
                // 但日志里只写「失败」，用户与后来人都会以为这条任务结束了。
                Log("[" + item.Name + "] " + (u.State == JobState.Failed ? "失败" : "取消") + ": " + rawError
                    + (item.Error != rawError ? "（" + item.Error + "）" : "")
                    + (u.State == JobState.Failed
                        ? "（不是终局：右键「重试下载」会重新取链并从断点继续，已下载部分不会重下）"
                        : ""));
            }
            if (u.Progress != null)
            {
                // 🚨🚨 2026-11-03 修「暂停后进度条和数字还在变」（用户实测确认无效）：
                if (!keepPaused)
                {
                    // 🚨🚨 2026-11-22 修「界面一瞬间归零」（用户诊断包 + 截图实测）：
                    // 而每次 service 重建（失败重试 / 降速自愈换链）之后，新实例
                    if (u.Progress.Total > 0)
                    {
                        item.Percent = u.Progress.Percent;
                        item.Done = u.Progress.Done;
                        item.Total = u.Progress.Total;
                    }
                    item.Speed = u.Progress.Speed;
                    // 🚨 2026-11-07：界面显示用 5 秒平滑速度；调度水位仍读 item.Speed。
                    item.DisplaySpeed = u.Progress.DisplaySpeed;
                    // 分链速度明细：只给日志行用，不参与界面绑定。
                    item.LinkSpeeds = u.Progress.LinkSpeeds;
                    // 风控参谋：维护「本次任务峰值速度」，终态采集时用它当样本值
                    //（收尾那一帧速度趋近 0，没参考价值）。
                    item.TrackPeak(u.Progress.DisplaySpeed);
                }

                // 🚨 2026-11-02：Total 首次拿到正数时，**强制**把 Pending 落一次盘。
                // 续传界面显示「大小未知」（虽然现在已不再禁止续传，但显示仍不准）。
                bool totalBecameKnown = item.Total <= 0 && u.Progress.Total > 0;
                if (!keepPaused)
                    item.Total = u.Progress.Total;
                if (totalBecameKnown)
                    _pendingLightSig = -1;
                // 阶段说明（如「正在合并分片」）。非下载态一律清空，
                // 免得完成/失败后还挂着「正在合并分片」这种残留文案。
                item.Phase = u.State == JobState.Downloading ? u.Progress.Phase : null;
            }

            // 🚨 完成帧（JobState.Completed）不带 Progress（见 DownloadScheduler.Report），
            // 走到这里说明内容校验已通过（失败会抛 InvalidDataException），
            if (u.State == JobState.Completed)
            {
                item.Percent = 100.0;
                if (item.Total > 0) item.Done = item.Total;
            }

            // ---- 历史记录：终态各记一条（只记一次）----
            if (!item.HistoryRecorded
                && (u.State == JobState.Completed || u.State == JobState.Failed
                    || u.State == JobState.Cancelled || u.State == JobState.Skipped))
            {
                item.HistoryRecorded = true;
                string status = u.State == JobState.Completed ? "完成"
                    : u.State == JobState.Failed ? "失败"
                    : u.State == JobState.Skipped ? "已跳过" : "已取消";
                long sizeBytes = item.Total > 0 ? item.Total : item.Done;
                HistoryStore.AddHistory(item.Name, Util.FormatSize(sizeBytes), item.Job.Dest, status);

                // 判据：只有「真正跑起来过」的任务才记 —— 刚点下载就取消/失败、
                RecordAdvisorSample(item, u.State == JobState.Completed);

                // 阿里 / 迅雷分享取链前必须转存一份到自己网盘，下载结束要删掉，
                // 否则用户网盘里会堆满垃圾。**只能等终态删**：下载中途删会让 CDN 回源 503。
                string destForCleanup = item.Job.Dest;
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    await CleanupStoredForDestAsync(destForCleanup);
                }));
            }

            // ---- 未完成任务记录：仅在状态集合发生变化时同步（避免每帧进度都写盘）----
            SyncPending();

            // 合并按钮的文案/图标要跟着任务状态走（有在跑的 → 暂停全部；否则 → 恢复全部）
            UpdatePauseAllButton();

            // 取链水位（2026-10-31）：每来一帧进度就顺手判一次「队列是不是快空了」，
            PumpWatermark();

        }


        // 为什么必须有：此前 C# 只有「全部暂停/恢复/取消」，一个跑得慢的任务

        /// <summary>右键按下时把光标下的任务选中，这样菜单动作能对准用户真正点的那一行。</summary>
        private void OnTaskListRightClick(object sender, MouseButtonEventArgs e)
        {
            var lbi = FindListBoxItem(e.OriginalSource as DependencyObject);
            if (lbi == null) return;

            // 才把它单独选上（否则右键一个没选中的行却对别的行生效，很反直觉）。
            if (lbi.IsSelected) return;
            TaskList.SelectedItems.Clear();
            lbi.IsSelected = true;
        }

        /// <summary>右键菜单弹出前，先确认光标真的落在一个任务行上；点在列表空白处 就 e.Handled = true 拦住，菜单不弹（用户反馈「右键空白位置也出现右键选项」）。</summary>
        private void OnTaskListContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            // 菜单弹哪取决于右击点在哪个 ListBoxItem 上；FindListBoxItem 返回 null 即空白处。
            var lbi = FindListBoxItem(e.OriginalSource as DependencyObject);
            if (lbi == null)
                e.Handled = true;
        }


        // ⚠️ 双击任务行**不再**打开文件（用户 m13541 要求）：


        /// <summary>右键菜单打开时按选中任务的**实际状态**决定显示哪些项、文案是什么。</summary>
        private void OnTaskContextMenuOpened(object sender, RoutedEventArgs e)
        {
            var list = TasksFromMenu(sender);
            if (list.Count == 0) return;

            // 进行中 = 会真正占着 worker 的状态；暂停也算（它随时能恢复）。
            var live = list.Where(x => x.State == JobState.Downloading
                                    || x.State == JobState.Queued
                                    || x.State == JobState.Paused
                                    || x.State == JobState.Cancelling).ToList();
            bool anyLive = live.Count > 0;

            // 「暂停」还是「恢复」：全部已暂停 → 恢复；只要还有一个在跑 → 暂停。
            bool allPaused = live.Count > 0 && live.All(x => x.State == JobState.Paused);
            TaskPauseResumeItem.Header = allPaused ? "恢复" : "暂停";
            TaskPauseResumeIcon.Data = allPaused
                ? (Geometry)FindResource("IconPlay")
                : (Geometry)FindResource("IconPause");

            TaskPauseResumeItem.Visibility = anyLive ? Visibility.Visible : Visibility.Collapsed;
            TaskCancelItem.Visibility = anyLive ? Visibility.Visible : Visibility.Collapsed;

            // 🚨 2026-11-14 新增：「重试下载」只在选中里有失败任务时出现。
            // 失败任务现在可以续传（SyncPending 已把它写进待续传记录），
            bool anyFailed = list.Any(x => x.State == JobState.Failed);
            TaskRetryItem.Visibility = anyFailed ? Visibility.Visible : Visibility.Collapsed;

            // 播放：只要选中里有一个能播就显示（多选时点一下打开第一个能播的）。
            TaskPlayItem.Visibility = list.Any(x => x.CanPlay)
                ? Visibility.Visible : Visibility.Collapsed;

            // 分隔条跟着上下的可见性走，避免出现「连续两条横线」或「末尾一条横线」。
            TaskMenuSep1.Visibility = (TaskPlayItem.Visibility == Visibility.Visible
                                       || TaskCancelItem.Visibility == Visibility.Visible
                                       || TaskRetryItem.Visibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;
        }


        /// <summary>「重试下载」：让失败的任务从断点接着下。</summary>
        private void OnTaskRetry(object sender, RoutedEventArgs e)
        {
            var list = TasksFromMenu(sender);
            if (list.Count == 0) return;
            foreach (var t in list)
            {
                if (t.State != JobState.Failed) continue;
                ResumeTask(t);
            }
        }


        /// <summary>「暂停 / 恢复」合并后的入口：选中里还有在跑的就暂停，全暂停了就恢复。</summary>
        private void OnTaskPauseResume(object sender, RoutedEventArgs e)
        {
            var list = TasksFromMenu(sender);
            if (list.Count == 0) return;
            bool allPaused = list.All(x => x.State == JobState.Paused);
            foreach (var t in list)
            {
                if (allPaused) ResumeTask(t);
                else if (t.State != JobState.Completed && t.State != JobState.Failed
                         && t.State != JobState.Cancelled && t.State != JobState.Skipped) PauseTask(t);
            }
        }


        private void OnTaskPause(object sender, RoutedEventArgs e)
        {
            foreach (var t in TasksFromMenu(sender)) PauseTask(t);
        }


        /// <summary>任务行上那个**图标式播放/暂停切换按钮**（图标会随状态互换）。</summary>
        private void OnTaskTogglePause(object sender, RoutedEventArgs e)
        {
            var t = (sender as System.Windows.Controls.Button)?.Tag as TaskItem;
            if (t == null) return;
            if (t.State == JobState.Paused) ResumeTask(t);
            else PauseTask(t);
        }


        private void OnTaskCancel(object sender, RoutedEventArgs e)
        {
            foreach (var t in TasksFromMenu(sender)) CancelTask(t);
        }


        // ⚠️ 2026-11-01（用户要求）：「仅移除记录」入口已从右键菜单删除，方法一并删除。


        /// <summary>「删除本地文件」：清掉目标文件 + 分片目录 + .qmeta。</summary>
        /// <summary>「删除本地文件」= **不要这个任务了**：先取消下载，再删掉本地文件与分片。</summary>
        private void OnTaskDeleteLocal(object sender, RoutedEventArgs e)
        {
            var list = TasksFromMenu(sender)
                .Where(x => x?.Job != null && !string.IsNullOrEmpty(x.Job.Dest))
                .ToList();
            if (list.Count == 0) return;

            string body = list.Count == 1
                ? list[0].Job.Dest
                : string.Join("\n", list.Take(8).Select(x => "· " + x.Name))
                  + (list.Count > 8 ? "\n…" : "");
            // 2026-12-05（T57 UI 宿主）：确认框走接缝 —— 默认真弹框，无窗口宿主注入恒 true。
            // 不抽出去的话，宿主跑「删除」场景会卡在没人点的模态框上。
            string confirmText = string.Format(
                "确定删除{0}本地文件吗？\n\n{1}\n\n" +
                "（正在下载的会先取消；本地进度与续传信息一并清理，不可撤销）",
                list.Count == 1 ? "以下" : list.Count + " 个任务的", body);
            if (!UiSeams.ConfirmDeleteLocalFiles(this, confirmText))
                return;

            foreach (var t in list)
            {
                string dest = t.Job.Dest;
                string name = t.Name;

                // 🚨🚨 2026-12-03（P0-2）：同一落盘路径上还有**另一条活任务**时，
                // 绝不能按路径删文件 —— 那是把别人正在下载的数据一起删掉，
                if (HasOtherLiveTaskForDest(dest, t, list))
                {
                    t.KeepLocalFiles = true;
                    Log("同一路径还有别的任务在使用，只移除任务行，本地文件与续传信息保留：「" + name + "」");

                    bool live = t.State == JobState.Downloading || t.State == JobState.Queued
                                || t.State == JobState.Paused || t.State == JobState.Cancelling;
                    if (live)
                    {
                        // 仍然要把这条任务取消掉（不然它会在后台继续跑），但收尾不删文件。
                        t.Job.DeleteAndRemoveRequested = true;
                        try { t.Job.CancelJob(); } catch { /* DeleteAndRemoveRequested 已先置位，CancelJob 只是发取消信号；信号没发出去时 ScheduleDeleteWatchdog 会在超时后强制摘行，文件按「只摘行」策略保留。 */ }
                        t.State = JobState.Cancelling;
                        t.DeletePending = true;
                        ScheduleDeleteWatchdog(t);
                    }
                    else
                    {
                        RemoveTaskRow(t);
                    }
                    continue;
                }

                // 🚨 2026-11-07：先标记为「已删除」，必须在 SyncPending 之前。
                //   否则第 ③ 段会把磁盘上那条旧记录捡回来，徽章与 .geziresume 都会复活。
                MarkPendingDeleted(dest);

                // 「还活着」= 下载器手里还攥着这个任务，必须先取消、且**等它真的停下**。
                bool alive = t.State == JobState.Downloading || t.State == JobState.Queued
                             || t.State == JobState.Paused || t.State == JobState.Cancelling;

                if (alive)
                {
                    // 🚨 必须先置位再取消：取消信号会立刻触发下载器的收尾分支，
                    //    晚了就赶不上「不写续传快照」的判定（2026-11-07 实测竞态）。
                    t.Job.DeleteAndRemoveRequested = true;
                    try { t.Job.CancelJob(); } catch { /* DeleteAndRemoveRequested 先于取消置位；取消信号失败由 ScheduleDeleteWatchdog 的 DeleteWaitTimeoutMs 兜底摘行，不会永久卡在「正在删除…」。 */ }
                    t.State = JobState.Cancelling;

                    t.DeletePending = true;
                    ScheduleDeleteWatchdog(t);
                    // 原来要求「行留着直到任务真的停下」（2026-11-22），实测删一个正在下载的任务要等 20 秒，
                    FinishDelete(t);
                    continue;
                }

                // 已经是终态（完成/失败/已取消）：没有东西可等，立刻移除。
                // 不能让用户为一个已经停下的任务多等一个收尾周期。
                RemoveTaskRow(t);
                DeleteLocalFilesAsync(dest, name);
                // 2026-12-05：右键删除任务也要删转存文件（四家都算）。
                string cleanupDestWhenDone = dest;
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    await CleanupStoredForDestAsync(cleanupDestWhenDone);
                }));
            }

            // 🚨 2026-11-06：删完必须**立刻**同步一次 pending 记录。
            SyncPending();
            RefreshPendingEntry();
        }

        /// <summary>删除等待上限（毫秒）。正常取消几百毫秒就结束，等满这个数说明下载器卡死了。</summary>
        private const int DeleteWaitTimeoutMs = 30000;

        /// <summary>删除流程的**真正收尾**：移除任务行 + 后台删本地文件 + 同步 pending 记录。</summary>
        private void FinishDelete(TaskItem item)
        {
            if (item == null || !item.DeletePending) return;

            item.DeletePending = false;
            string dest = item.Job?.Dest;
            string name = item.Name;
            RemoveTaskRow(item);
            // 2026-12-05：活任务被右键删除后，终态帧因为找不到行会提前 return，
            // 所以转存清理必须在这里补一次（只对有 StoredId 的转存任务生效）。
            string cleanupDestWhenStopped = dest;
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await CleanupStoredForDestAsync(cleanupDestWhenStopped);
            }));
            // P0-2：与别的活任务共用同一路径时只摘行，磁盘与续传信息一律不动。
            if (!item.KeepLocalFiles)
                DeleteLocalFilesAsync(dest, name);
            SyncPending();
            RefreshPendingEntry();
        }

        /// <summary>同一落盘路径上是否还有**别的活任务**（下载中/排队/暂停/取消中）。</summary>
        private bool HasOtherLiveTaskForDest(string dest, TaskItem self, List<TaskItem> alsoIgnored)
        {
            if (string.IsNullOrEmpty(dest) || _tasks == null) return false;

            foreach (var t in _tasks)
            {
                if (t == null || ReferenceEquals(t, self)) continue;
                if (alsoIgnored != null && alsoIgnored.Contains(t)) continue;
                if (t.Job == null || string.IsNullOrEmpty(t.Job.Dest)) continue;
                if (!string.Equals(t.Job.Dest, dest, StringComparison.OrdinalIgnoreCase)) continue;

                if (t.State == JobState.Downloading || t.State == JobState.Queued
                    || t.State == JobState.Paused || t.State == JobState.Cancelling)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>后台删本地文件。 为什么不卡 UI：文件可能很大，被外部程序（播放器、资源管理器预览）占用时还要等句柄释放。</summary>
        private void DeleteLocalFilesAsync(string dest, string name)
        {
            if (string.IsNullOrEmpty(dest)) return;

            _ = Task.Run(() =>
            {
                try
                {
                    DeleteLocalFiles(dest, name);
                }
                catch (Exception ex)
                {
                    // 删除失败只记日志：用户要的是"任务没了"，不该因此升级成任务失败
                    try { Dispatcher.BeginInvoke(new Action(() => Log("删除本地文件失败: " + ex.Message))); }
                    catch
                    {
                        // 删文件失败的原因已在上面分支写进日志；这里只是把日志切回 UI 线程，Dispatcher 关闭（退出中）时没地方写日志，不影响已移除的任务行。
                    }
                }

                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { SyncPending(); RefreshPendingEntry(); } catch { /* SyncPending 内部自带 catch 并会刷新「未完成」入口，这里只是后台删完文件后的补刷新；失败时下一次任务变化仍会重算。 */ }
                    }));
                }
                catch
                {
                    // 这里只是把「SyncPending + 刷新入口」投递到 UI 线程；Dispatcher 已关闭（退出中）时投递失败无所谓，删除本身与磁盘记录都已各自处理完。
                }
            });
        }

        /// <summary>删除的兜底看门狗： 内没等到终态，就把行放掉。</summary>
        private void ScheduleDeleteWatchdog(TaskItem item)
        {
            if (item == null) return;

            var captured = item;
            Task.Delay(DeleteWaitTimeoutMs).ContinueWith(_ =>
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!captured.DeletePending) return;   // 正常收尾已经处理过

                        Log("删除超时（" + (DeleteWaitTimeoutMs / 1000) + " 秒没等到下载器停下），"
                            + "任务行已移除，后台收尾与本地清理继续：「" + captured.Name + "」");
                        FinishDelete(captured);
                    }));
                }
                catch
                {
                    // 看门狗到点后要切回 UI 线程摘行；BeginInvoke 抛异常只可能是 Dispatcher 已关闭（程序正在退出），此时窗口与任务行都已不存在。
                }
            });
        }


        /// <summary>分类过滤谓词（供 ICollectionView 调用）。</summary>
        private bool TaskFilterPredicate(object o)
        {
            var t = o as TaskItem;
            if (t == null) return false;
            switch (_taskFilter)
            {
                case "active":
                    return t.State == JobState.Queued || t.State == JobState.Downloading
                        || t.State == JobState.Paused;
                case "failed":
                    return t.State == JobState.Failed || t.State == JobState.Cancelled
                        || t.State == JobState.Skipped;
                case "done":
                    return t.State == JobState.Completed;
                default:
                    return true;
            }
        }


        /// <summary>分类 Tab 切换。只改过滤器 + Refresh， 不重建集合 —— 保证滚动位置、选中项、绑定都不受影响。</summary>
        private void OnTaskFilterChanged(object sender, RoutedEventArgs e)
        {
            try
            {
                if (TaskFilterActive == null) return;   // 初始化期间控件尚未就绪
                if (TaskFilterAll.IsChecked == true) _taskFilter = "all";
                else if (TaskFilterActive.IsChecked == true) _taskFilter = "active";
                else if (TaskFilterFailed.IsChecked == true) _taskFilter = "failed";
                else _taskFilter = "done";
                if (_taskView != null) _taskView.Refresh();
                UpdateTaskFilterCounts();
            }
            catch
            {
                // 纯界面筛选：_taskFilter 只是视图谓词，异常时保持上一次过滤结果，任务集合与下载状态不受影响，用户再点一次 Tab 即可。
            }
        }


        /// <summary>更新分类 Tab 右侧的计数（"共 N 条"），让用户不用切过去就知道有几条。</summary>
        private void UpdateTaskFilterCounts()
        {
            try
            {
                if (TaskFilterCountText == null) return;
                int n = 0;
                foreach (var t in _tasks)
                {
                    if (t == null) continue;
                    bool hit;
                    switch (_taskFilter)
                    {
                        case "active":
                            hit = t.State == JobState.Queued || t.State == JobState.Downloading
                               || t.State == JobState.Paused; break;
                        case "failed":
                            hit = t.State == JobState.Failed || t.State == JobState.Cancelled
                               || t.State == JobState.Skipped; break;
                        case "done":
                            hit = t.State == JobState.Completed; break;
                        default:
                            hit = true; break;
                    }
                    if (hit) n++;
                }
                TaskFilterCountText.Text = n > 0 ? "共 " + n + " 条" : "";
            }
            catch
            {
                // 计数只用于 Tab 右侧「共 N 条」文案，失败时保留上一次文本；过滤本身由 TaskFilterPredicate 独立计算，不读这个计数。
            }
        }


        /// <summary>「当前状态」卡里正在使用那家网盘的昵称与容量（只有当前那行显示容量）。</summary>
        private string _loginNick = "";
        private long _loginUsed;
        private long _loginTotal;


        /// <summary>同步「登录」页里的网盘状态列表（与侧栏账号卡同源，避免两处状态不一致）。</summary>
        /// <param name="kind">这个昵称/容量**属于哪家网盘**。</param>
        private void SyncLoginPageState(string nick, long used, long total, PanKind? kind = null)
        {
            if (PanStateList == null)
                return;
            // ⚠️ 必须挂在这里而不是只挂 LoadSettingsToUi —— 启动时 LoadSettingsToUi 跑在
            RefreshPanCards();
            // 「我的网盘」上方的四家切换条也要跟着账号状态走
            RefreshDrivePanTabs();
            // 🚨 2026-12-04（针对「开启软件后网络卡顿」）：延后 2.5 秒再验。
            if (!_panAccount.PanLiveDone && !_panAccount.PanLiveValidating)
            {
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    // 2026-12-06：2.5 秒 → 300ms。那 2.5 秒是为了错开开机高峰，
                    // 现在四家已经并发验证，高峰不存在了，留着只会让「全部变绿」白等两秒多。
                    try { await Task.Delay(300); } catch { /* Task.Delay 没有取消令牌，正常不会抛；即便被取消，下一行 ValidatePanSessionsAsync 仍会执行，_panAccount.PanLiveValidating 守卫保证不会重复校验。 */ }
                    ValidatePanSessionsAsync();
                }));
            }

            // 上次运行崩溃/强杀时来不及删的临时转存，在登录态就绪后补删一次。
            // 内部自带「只跑一次 + 至少一家已登录」双重闸门，重复调用无副作用。
            if (IsLoggedInAny)
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    await SweepStaleStoredAsync();
                }));
            _loginNick = nick ?? "";
            // 🚨 昵称必须同时记到「这家网盘」自己的槽位里。
            if (!string.IsNullOrEmpty(nick) && IsLoggedInAny)
            {
                // 显式指定网盘；没传才回落到 _panAccount.ActiveKind（兼容老调用点）。
                PanKind slot = kind.HasValue ? kind.Value : _panAccount.ActiveKind;
                _panAccount.PanNick[slot] = nick;
            }
            _loginUsed = used;
            _loginTotal = total;
            RefreshPanStateList();
        }


        /// <summary>重建「当前状态」卡：四家网盘各占一行，各自显示自己的昵称与凭证状态。</summary>
        /// <summary>切换「当前状态」卡右上角的「正在验证登录态…」提示（旋转圈 + 文案）。</summary>
        private void SetPanStateBusy(bool busy)
        {
            if (PanStateBusyHint == null || PanStateBusySpinner == null)
                return;

            try
            {
                if (!busy)
                {
                    PanStateBusyHint.Visibility = Visibility.Collapsed;
                    if (PanStateBusySpin != null)
                        PanStateBusySpin.BeginAnimation(RotateTransform.AngleProperty, null);
                    return;
                }

                PanStateBusyHint.Visibility = Visibility.Visible;
                if (PanStateBusySpin == null)
                    return;

                // 每帧 +30°，1 秒一圈，无限循环。
                var spin = new DoubleAnimation
                {
                    From = 0,
                    To = 360,
                    Duration = new Duration(TimeSpan.FromSeconds(1)),
                    RepeatBehavior = RepeatBehavior.Forever,
                };
                PanStateBusySpin.BeginAnimation(RotateTransform.AngleProperty, spin);
            }
            catch
            {
                // 忙态提示只是告诉用户「正在验证登录态」，动画或可见性设置失败不影响 ValidatePanSessionsAsync，验完还会再调一次 busy=false 收起。
            }
        }

        /// <summary>「当前状态」卡上次重建时刻（用于切换/刷新合并，避免频繁读盘重建）。</summary>
        private DateTime _panStateLastRebuildUtc = DateTime.MinValue;

        /// <summary>「当前状态」四行的账号档案缓存。</summary>
        private readonly Dictionary<PanKind, AccountProfile> _panStateAccountCache
            = new Dictionary<PanKind, AccountProfile>();
        private DateTime _panStateAccountCacheUtc = DateTime.MinValue;

        private void RefreshPanStateList(bool force = false)
        {
            if (PanStateList == null)
                return;
            // 🚨 2026-11-07：切换功能页时 SyncLoginPageState / 续期回调 / 主题刷新
            // 300ms 内的重复调用直接合并掉；force=true 用于登录态确定的关键帧。
            DateTime nowUtc = DateTime.UtcNow;
            if (!force && (nowUtc - _panStateLastRebuildUtc) < TimeSpan.FromMilliseconds(300))
                return;
            _panStateLastRebuildUtc = nowUtc;
            try
            {
                PanStateList.Children.Clear();

                // 每家网盘取最近使用的那份档案（AccountStore.LoadAll 已按最近使用排序）
                var byPan = new Dictionary<PanKind, AccountProfile>();
                bool cacheFresh = !force
                    && _panStateAccountCacheUtc != DateTime.MinValue
                    && (nowUtc - _panStateAccountCacheUtc).TotalSeconds < 5;
                if (cacheFresh)
                {
                    foreach (var kv in _panStateAccountCache)
                        byPan[kv.Key] = kv.Value;
                }
                else
                {
                    try
                    {
                        // 逐家读各自子目录：LoadAll(kind) 只打开那一家的文件，
                        // 绝不会把别家账号算进来。
                        foreach (var k in new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei })
                        {
                            var one = AccountStore.LoadAll(k);
                            if (one.Count > 0)
                                byPan[k] = one[0];
                        }
                    }
                    catch
                    {
                        // 读不到某家档案时 byPan 里就没有它，下面 BuildPanStateRow 用 HasPanCredential(kind) 从配置判凭证，状态卡照样画出来，不会空。
                    }
                    _panStateAccountCache.Clear();
                    foreach (var kv in byPan)
                        _panStateAccountCache[kv.Key] = kv.Value;
                    _panStateAccountCacheUtc = nowUtc;
                }

                var kinds = new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei };
                for (int i = 0; i < kinds.Length; i++)
                {
                    AccountProfile acc;
                    byPan.TryGetValue(kinds[i], out acc);
                    PanStateList.Children.Add(BuildPanStateRow(kinds[i], acc, i == kinds.Length - 1));
                }
            }
            catch
            {
                // 状态卡每轮刷新都会先清空重建，这一轮失败最多只画出一部分；下一次切换网盘或 300ms 后的刷新会重建，不影响账号数据。
            }
        }


        /// <summary>重建「我的网盘」上方的四家网盘切换条。</summary>
        /// <summary>「我的网盘」上方四个页签的引用（首次创建后只更新状态，不再重画）。</summary>
        private sealed class DriveTabEntry
        {
            public PanKind Kind;
            public Button Button;
            public TextBlock Label;
            public bool Active;
        }

        private readonly List<DriveTabEntry> _driveTabs = new List<DriveTabEntry>();

        private void RefreshDrivePanTabs()
        {
            if (DrivePanTabs == null)
                return;
            try
            {
                var kindsFixed = new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei };

                // 🚨 2026-12-06：页签固定四个，**只在第一次创建**；之后只更新选中态与滑块位置。
                if (_driveTabs.Count == kindsFixed.Length)
                {
                    foreach (var entry in _driveTabs)
                    {
                        bool act = IsLoggedInAny && _panAccount.ActiveKind == entry.Kind;
                        bool cred = PanUsable(entry.Kind);
                        entry.Active = act;
                        entry.Label.FontWeight = act ? FontWeights.SemiBold : FontWeights.Normal;
                        entry.Label.SetResourceReference(TextBlock.ForegroundProperty,
                            act ? "TextPrimaryBrush" : "TextSecondaryBrush");
                        entry.Button.Opacity = (!cred && !act) ? 0.45 : 1.0;
                        // 🚨 2026-12-06（用户：「四个网盘都无法使用无法点击，明明全登录了」）：
                        // 旧版靠「切换结束重建按钮」把它冲掉；页签改成复用后这里必须显式复位，
                        entry.Button.IsEnabled = true;
                        entry.Button.ToolTip = (!cred && !act) ? "还没登录这家网盘，点了会引导去登录" : null;
                    }
                    PlaceDrivePanThumb(_panThumbAnimate);
                    _panThumbAnimate = false;
                    return;
                }

                DrivePanTabs.Children.Clear();
                _driveTabs.Clear();
                // 页签专用样式：hover 只提亮字色、不铺底色
                // （GhostButton 的近白底会盖住下方 2px 的 DrivePanThumb 滑块）
                var tabStyle = TryFindResource("DrivePanTabButton") as Style;
                var kinds = new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei };
                for (int i = 0; i < kinds.Length; i++)
                {
                    var kind = kinds[i];
                    bool active = IsLoggedInAny && _panAccount.ActiveKind == kind;
                    // 统一判据（见 PanUsable 的说明）
                    bool hasCred = PanUsable(kind);

                    var stack = new StackPanel { Orientation = Orientation.Vertical };
                    var label = new TextBlock
                    {
                        Text = PanUrlParser.DisplayNameOf(kind),
                        FontSize = 12.5,
                        FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                        HorizontalAlignment = HorizontalAlignment.Center,
                    };
                    label.SetResourceReference(TextBlock.ForegroundProperty,
                        active ? "TextPrimaryBrush" : "TextSecondaryBrush");
                    stack.Children.Add(label);

                    // 选中态的 2px 横条**不再由每个按钮自绘**（2026-10-26）——
                    var underline = new Border
                    {
                        Height = 2,
                        CornerRadius = new CornerRadius(1),
                        Margin = new Thickness(0, 5, 0, 0),
                        Background = Brushes.Transparent,
                    };
                    stack.Children.Add(underline);

                    var btn = new Button
                    {
                        Content = stack,
                        Tag = kind.ToString(),
                        Style = tabStyle,
                        Padding = new Thickness(13, 6, 13, 3),
                        Margin = new Thickness(0, 0, 2, 0),
                    };
                    if (!hasCred && !active)
                    {
                        // 还没登录的那家做淡一点（仍可点 —— 点了会引导去「登录」页）
                        btn.Opacity = 0.45;
                        btn.ToolTip = "还没登录这家网盘，点了会引导去登录";
                    }
                    // 所以在这里挂；绝不铺底色（否则盖住下方滑块）。
                    var entry = new DriveTabEntry { Kind = kind, Button = btn, Label = label, Active = active };
                    _driveTabs.Add(entry);
                    btn.MouseEnter += (s2, e2) =>
                        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                    btn.MouseLeave += (s2, e2) => label.SetResourceReference(TextBlock.ForegroundProperty,
                        entry.Active ? "TextPrimaryBrush" : "TextSecondaryBrush");
                    btn.Click += OnDrivePanTabClick;
                    DrivePanTabs.Children.Add(btn);
                }

                // 按钮刚加进视觉树，这一刻 Width/ActualWidth 还是 0，必须等布局跑完
                // 再量位置。用一次性的 LayoutUpdated 拿到真实坐标后立刻退订。
                EventHandler placeThumb = null;
                placeThumb = (s, ev) =>
                {
                    DrivePanTabs.LayoutUpdated -= placeThumb;
                    // 切换网盘触发的重建走滑动动画；其它情况（面板首次显示、
                    // 登录态变化）直接落位，免得看到滑块从最左边滑过来。
                    PlaceDrivePanThumb(_panThumbAnimate);
                    _panThumbAnimate = false;
                };
                DrivePanTabs.LayoutUpdated += placeThumb;
            }
            catch
            {
                // 切换条每轮重建前都会清空，这一轮失败最多只画出一部分；下一次登录态变化或切页会再调本方法重建，网盘实例与目录不受影响。
            }
        }


        /// <summary>把「我的网盘」切换条底下的滑块挪到当前选中那一家下面。</summary>
        private void PlaceDrivePanThumb(bool animate)
        {
            if (DrivePanThumb == null || DrivePanTabs == null) return;
            Button target = null;
            foreach (var child in DrivePanTabs.Children)
            {
                var b = child as Button;
                if (b == null) continue;
                PanKind k;
                if (!Enum.TryParse(b.Tag as string, true, out k)) continue;
                if (IsLoggedInAny && _panAccount.ActiveKind == k) { target = b; break; }
            }
            if (target == null || target.ActualWidth <= 0)
            {
                DrivePanThumb.Width = 0;
                return;
            }
            // 🚨 2026-10-26 用户二次反馈：滑块必须**覆盖整个按钮**，相邻按钮的滑块首尾相接，
            double x;
            try { x = target.TranslatePoint(new Point(0, 0), DrivePanTabsRoot).X; }
            catch { return; }
            double w = target.ActualWidth;

            DrivePanThumb.Width = w;
            if (!animate)
            {
                DrivePanThumbShift.BeginAnimation(TranslateTransform.XProperty, null);
                DrivePanThumbShift.X = x;
                return;
            }
            var anim = new DoubleAnimation
            {
                To = x,
                Duration = TimeSpan.FromMilliseconds(160),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            DrivePanThumbShift.BeginAnimation(TranslateTransform.XProperty, anim);
        }


        /// <summary>点了「我的网盘」上方的某一家网盘：把当前账号切到那一家。</summary>
        private async void OnDrivePanTabClick(object sender, RoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            PanKind kind;
            if (fe == null || !Enum.TryParse(fe.Tag as string, true, out kind))
                return;

            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
            {
                // 已经在这一家：当成"回到根目录 / 重新载入"
                if (!ShareMode)
                {
                    ResetNav();
                    await LoadDirAsync("0");
                }
                return;
            }

            // 🚨 2026-10-25 修「疯狂切换时提示某某网盘未登录」：
            int seq = ++_panSwitchSeq;

            // 这次重建要让滑块滑过去（见 PlaceDrivePanThumb）。
            _panThumbAnimate = true;

            var btn = sender as Button;
            if (btn != null)
            {
                // ⚠️ 不改 Content：网盘页签的 Content 是一个「文字 + 选中横条」的
                btn.IsEnabled = false;
                btn.Opacity = 0.5;
            }

            // 串行化：同一时刻只允许一个切换在跑，否则两个切换会互相改 _panAccount.ActiveKind。
            try
            {
                await _panSwitchGate.WaitAsync();
            }
            catch (Exception ex)
            {
                LogDetail("切换网盘排队失败：" + ex.Message);
                RefreshDrivePanTabs();
                return;
            }

            bool ok = false;
            try
            {
                // 排队期间用户又点了别家 → 这次请求已经过期，直接放弃。
                if (seq != _panSwitchSeq)
                    return;

                ok = await SwitchToPanAsync(kind);
            }
            catch (Exception ex)
            {
                Log("切换网盘失败：" + ex.Message);
            }
            finally
            {
                _panSwitchGate.Release();
                // 🚨 2026-12-06：**无条件**恢复这一颗按钮的启用态。
                if (btn != null)
                    btn.IsEnabled = true;
                if (seq == _panSwitchSeq)
                    RefreshDrivePanTabs();
            }

            // 被后面那一次点击取代：结果作废，绝不弹「还没登录」。
            if (seq != _panSwitchSeq)
                return;

            if (ok)
            {
                // 🚨 只写 LastBrowsePanKind，**绝不碰** ActivePanKind / Who / AvatarUrl /
                RememberBrowsePan(kind);

                // 🚨 2026-10-25 修「有些网盘不显示容量」：容量原来只在启动验证阶段查一次，
                if (PanTotalOf(kind) <= 0)
                {
                    await FillPanCapacityAsync(kind);
                    if (seq == _panSwitchSeq)
                        RefreshPanStateList();
                }
                return;
            }

            AppDialog.Show(this,
                "还没有登录 " + PanUrlParser.DisplayNameOf(kind) + " 账号。\n\n"
                + "请到「登录」页点该网盘的卡片登录，登录成功后这里就能直接切过来。",
                "还没登录", MessageBoxButton.OK, MessageBoxImage.Information);
        }


        /// <summary>把当前账号切到指定网盘（优先用该网盘最近保存的账号，其次用配置里的凭证）。</summary>
        /// <returns>切换后是否确实是这家网盘在用。</returns>
        private async Task<bool> SwitchToPanAsync(PanKind kind)
        {
            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
                return true;

            // 🚨 2026-10-25 用户反馈「我在我的网盘中切换网盘，在我的账号中又会重新登录，
            if (await ActivateCachedPanAsync(kind))
                return IsLoggedInAny && _panAccount.ActiveKind == kind;

            // 用户连点四家就是二十多秒的"卡死"。校验改成后台跑，失败才提示过期。
            if (await ActivateFromCredentialAsync(kind))
                return IsLoggedInAny && _panAccount.ActiveKind == kind;

            // ① 优先用这家网盘的**主账号**档案
            AccountProfile acc = null;
            try
            {
                var primary = AccountStore.GetPrimary((int)kind);
                if (primary != null && !string.IsNullOrWhiteSpace(primary.Cookie))
                    acc = primary;
            }
            catch
            {
                // 读不到主账号档案时 acc 保持 null，下面 ② 段会用配置里保存的凭证兜底登录，不会因为档案缺失就判定「未登录」。
            }

            if (acc != null)
            {
                if (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                    await ApplyProviderLoginAsync(kind, acc.Cookie);
                else
                    await ApplyLoginAsync(acc.Cookie, kind);
                if (IsLoggedInAny && _panAccount.ActiveKind == kind)
                    return true;
            }

            // ② 没有档案 → 用配置里保存的凭证兜底
            string cred;
            switch (kind)
            {
                case PanKind.Uc:
                    cred = _settings.UcCookie;
                    break;
                case PanKind.Aliyun:
                    cred = !string.IsNullOrWhiteSpace(_settings.AliyunRefreshToken)
                        ? "rt:" + _settings.AliyunRefreshToken
                        : (!string.IsNullOrWhiteSpace(_settings.AliyunAccessToken)
                            ? "at:" + _settings.AliyunAccessToken
                            : "");
                    break;
                case PanKind.Xunlei:
                    cred = _settings.XunleiPanToken;
                    break;
                default:
                    cred = _settings.Cookie;
                    break;
            }
            if (string.IsNullOrWhiteSpace(cred))
                return false;

            if (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                await ApplyProviderLoginAsync(kind, cred);
            else
                await ApplyLoginAsync(cred, kind);
            return IsLoggedInAny && _panAccount.ActiveKind == kind;
        }

        /// <summary>用**已保存的凭证**直接激活一家网盘，不发校验请求。</summary>
        private async Task<bool> ActivateFromCredentialAsync(PanKind kind)
        {
            string cred = PanCredentialFor(kind);
            if (string.IsNullOrWhiteSpace(cred))
                return false;

            try
            {
                if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                {
                    var client = new QuarkClient(cred, kind);
                    ParkCurrentPan();
                    _panAccount.Client = client;
                    _panAccount.OwnProvider = null;
                    _panAccount.ActiveKind = kind;
                    client.LoginExpired -= _cachedLoginExpiredHandler;
                    client.LoginExpired += _cachedLoginExpiredHandler;
                    client.CookieChanged -= _cachedCookieChangedHandler;
                    client.CookieChanged += _cachedCookieChangedHandler;
                    client.StartKeepAlive();
                    _panAccount.LoginExpired = false;
                }
                else
                {
                    IPanProvider provider = CreateProviderFor(kind);
                    if (provider == null || !provider.IsLoggedIn)
                    {
                        try { provider?.Dispose(); } catch { /* 建出来但没有登录态的 provider 直接释放，下面回退到完整登录 */ }
                        return false;
                    }
                    ParkCurrentPan();
                    _panAccount.OwnProvider = provider;
                    _panAccount.Client = null;
                    _panAccount.ActiveKind = kind;
                    _panAccount.LoginExpired = false;
                }

                InvalidateAccountCaches();
                UpdateAccountCard(PanAccountName(kind), 0, 0, kind);
                LogDetail("已切换到 " + PanUrlParser.DisplayNameOf(kind) + "（凭证直接激活，不等校验）");
                RememberBrowsePan(kind);

                if (!ShareMode)
                {
                    ResetNav();
                    await LoadDirAsync("0");
                }

                // 校验丢后台：失败只提示过期，不阻塞切换本身。
                _ = ValidateAfterActivateAsync(kind);
                return true;
            }
            catch (Exception ex)
            {
                LogDetail("按凭证激活 " + PanUrlParser.DisplayNameOf(kind) + " 失败：" + ex.Message);
                return false;
            }
        }

        /// <summary>切换后后台补一次校验（结果只影响「已过期」提示与昵称，不影响已经完成的切换）。</summary>
        private async Task ValidateAfterActivateAsync(PanKind kind)
        {
            try
            {
                var client = _panAccount.Client;
                var provider = _panAccount.OwnProvider;
                bool ok;
                string nick = "";
                if (client != null && _panAccount.ActiveKind == kind)
                {
                    var r = await client.ValidateAsync();
                    ok = r.Item1;
                    nick = r.Item2;
                }
                else if (provider != null && _panAccount.ActiveKind == kind)
                {
                    var r = await provider.ValidateAsync();
                    ok = r.Item1;
                    nick = r.Item2;
                }
                else
                {
                    return;
                }

                if (!ok)
                {
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                        ShowLoginExpired(PanUrlParser.DisplayNameOf(kind) + " 凭证可能已过期")));
                    return;
                }
                if (!string.IsNullOrEmpty(nick))
                {
                    _panAccount.PanNick[kind] = nick;
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try { RefreshPanCards(); } catch { /* 卡片刷新是派生显示，失败不影响校验结论 */ }
                    }));
                }
            }
            catch (Exception ex)
            {
                LogDetail("切换后校验失败：" + ex.Message);
            }
        }


        /// <summary>「当前状态」里的一行：网盘色点 + 名称 + 状态胶囊 + 副标题 + 「切换」。</summary>
        /// <param name="isLast">是否最后一行；非末行留 8px 行距。</param>
        private Border BuildPanStateRow(PanKind kind, AccountProfile acc, bool isLast)
        {
            bool active = IsLoggedInAny && _panAccount.ActiveKind == kind;
            // 实测可用、缓存里有活实例、或当前激活 —— 都算「登录着」。
            bool live = PanSignedIn(kind);
            bool expired = active && _panAccount.LoginExpired;
            // 凭证过期但能自动续（阿里/迅雷）：显示「需续期」+ 右侧「续期」按钮。
            // 用户明确要求「在阿里云盘位置加一个新的状态，叫做需续期，并且在切换的左边增加一个续期按钮」。
            bool needRenew = _panAccount.PanNeedRenew.Contains(kind);
            bool canRenew = kind == PanKind.Aliyun || kind == PanKind.Xunlei;
            // 🚨 昵称必须**按网盘各自取**，不能用全局的 _loginNick。
            string nick = PanLiveNick(kind);
            if (string.IsNullOrEmpty(nick) && acc != null)
                nick = acc.DisplayName;
            if (string.IsNullOrEmpty(nick) && active)
                nick = _loginNick;
            // ⚠️ 不能只看账号档案：阿里/迅雷的凭证存在配置里（AliyunRefreshToken /
            bool hasCred = acc != null || HasPanCredential(kind);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 左侧品牌色标记：8px 圆点。
            var dot = new Border
            {
                Width = 8,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                Background = PanTintBrush(kind),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 12, 0),
            };
            Grid.SetColumn(dot, 0);
            grid.Children.Add(dot);

            // 第一行：网盘名 + 状态胶囊
            var line1 = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            line1.Children.Add(new TextBlock
            {
                Text = PanUrlParser.DisplayNameOf(kind),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)(TryFindResource("TextPrimaryBrush")
                    ?? new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1C))),
                VerticalAlignment = VerticalAlignment.Center,
            });

            string pillText;
            string pillColorKey;
            if (expired)
            {
                pillText = "登录已过期";
                pillColorKey = "DangerBrush";
            }
            else if (needRenew)
            {
                pillText = "需续期";
                pillColorKey = "CapacityMidBrush";
            }
            else if (active)
            {
                // 四家都是「已登录」时，只标绿字分不出谁在生效 —— 当前那家单独标「使用中」（主色）。
                pillText = "使用中";
                pillColorKey = "PrimaryBrush";
            }
            else if (live)
            {
                pillText = "已登录";
                pillColorKey = "SuccessBrush";
            }
            else if (hasCred)
            {
                pillText = "凭证已保存";
                pillColorKey = "CapacityMidBrush";
            }
            else
            {
                pillText = "未登录";
                pillColorKey = "TextTertiaryBrush";
            }
            var pillFg = (Brush)(TryFindResource(pillColorKey)
                ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)));
            line1.Children.Add(new Border
            {
                Background = WithAlpha(pillFg, 0x1F),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 2),
                Margin = new Thickness(7, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = pillText,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = pillFg,
                },
            });

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(line1);

            string sub;
            if (expired)
            {
                sub = "请到上方卡片重新登录";
            }
            else if (needRenew)
            {
                sub = "登录已过期，点右侧「续期」自动重新登录";
            }
            else if (live)
            {
                // ⚠️ 这里**不要**再拼「已登录，可直接解析」：左边那个绿色胶囊已经写着「已登录」，
                sub = nick ?? "";

                // 容量：**四家都显示**（2026-10-25 用户要求）。
                long capUsed = PanUsedOf(kind);
                long capTotal = PanTotalOf(kind);
                if (capTotal <= 0 && active && _loginTotal > 0)
                {
                    capUsed = _loginUsed;
                    capTotal = _loginTotal;
                }
                if (capTotal > 0)
                    sub += (sub.Length > 0 ? "  ·  " : "")
                         + "已用 " + Util.FormatSize(capUsed)
                         + " / 共 " + Util.FormatSize(capTotal);
                // 2026-12-05：当前那家已经在胶囊里写「使用中」，
            }
            else if (hasCred)
            {
                sub = string.IsNullOrEmpty(nick) ? "可直接使用" : nick;
            }
            else
            {
                // 四行结构恒定，右侧「切换」按钮现在永远都在，文案与之一致。
                sub = "还没有登录，点上方卡片登录或右侧「切换」";
            }
            if (!string.IsNullOrEmpty(sub))
            {
                texts.Children.Add(new TextBlock
                {
                    Text = sub,
                    FontSize = 11,
                    Margin = new Thickness(0, 3, 0, 0),
                    Foreground = (Brush)(TryFindResource("TextSecondaryBrush")
                        ?? new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66))),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);

            // 🚨 2026-11-07：四行**永远**画「切换」按钮。
            {
                var actions = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                if (needRenew && canRenew)
                {
                    var renewStyle = TryFindResource("GhostButton") as Style;
                    var renewBtn = new Button
                    {
                        Content = "续期",
                        Padding = new Thickness(10, 3, 10, 3),
                        MinWidth = 48,
                        VerticalAlignment = VerticalAlignment.Center,
                        Tag = kind.ToString(),
                    };
                    if (renewStyle != null)
                        renewBtn.Style = renewStyle;
                    renewBtn.Click += OnPanRenewClick;
                    actions.Children.Add(renewBtn);
                }

                var switchBtn = new Button
                {
                    Content = "切换",
                    Padding = new Thickness(12, 3, 12, 3),
                    MinWidth = 54,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0),
                    Tag = kind.ToString(),
                };
                // 🎨 2026-11-01（用户 m13541 第 4 项「去 AI 味」）：
                var ghostStyle = TryFindResource("GhostButton") as Style;
                if (ghostStyle != null)
                    switchBtn.Style = ghostStyle;
                switchBtn.Click += OnOpenAccounts;
                Grid.SetColumn(switchBtn, 2);
                // ⚠️ 不能删 FocusRing —— 那是键盘无障碍的焦点指示。
                switchBtn.Margin = new Thickness(0, 0, 4, 0);
                actions.Children.Add(switchBtn);
                Grid.SetColumn(actions, 2);
                grid.Children.Add(actions);
            }

            return new Border
            {
                // 🎨 2026-11-01（用户 m13541 第 4 项「去 AI 味、更简约现代」）：
                Background = Brushes.Transparent,
                BorderBrush = (Brush)(TryFindResource("BorderBrushSoft")
                    ?? new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xF0))),
                BorderThickness = new Thickness(0, 0, 0, isLast ? 0 : 1),
                Padding = new Thickness(2, 9, 2, 9),
                Child = grid,
            };
        }


        /// <summary>「当前状态」里那家网盘的「续期」按钮。</summary>
        private void OnPanRenewClick(object sender, RoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            PanKind kind;
            if (fe == null || !Enum.TryParse(fe.Tag as string, true, out kind))
                return;

            LogDetail("用户手动点了「续期」：" + PanUrlParser.DisplayNameOf(kind));
            if (kind == PanKind.Aliyun)
                TryAutoRenewAliyunCredential("用户点了续期");
            else if (kind == PanKind.Xunlei)
                TryAutoRenewXunleiCredential("用户点了续期");
            else
                return;

            // 立刻给一次反馈：续期要开内嵌登录，几十秒里界面没有任何变化会很茫然。
            try { ShowIslandNotice("正在为 " + PanUrlParser.DisplayNameOf(kind) + " 续期，请稍候…"); } catch { }
        }

        /// <summary>把资源画刷换成同色的半透明版本（状态胶囊底色用），主题切换后自动跟随。</summary>
        private static SolidColorBrush WithAlpha(Brush src, byte alpha)
        {
            var scb = src as SolidColorBrush;
            Color c = scb != null ? scb.Color : Color.FromRgb(0x88, 0x88, 0x88);
            return new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        }


        /// <summary>这家网盘在本机有没有可用的凭证（与 RefreshPanCards 的判据保持一致）。</summary>
        /// <summary>取出某家网盘**当前保存在配置里的凭证**（夸克/UC 是 Cookie 串，阿里是 refresh_token， 迅雷是 pan_token）。</summary>
        private string PanCredentialFor(PanKind kind)
        {
            // 账号库优先：库里的主账号凭证就是「实际在用的那个账号」，
            // 不会再出现「配置里是一套、账号列表里是另一套」。
            string fromRepo = AccountMirror.PrimarySecret(kind);
            if (!string.IsNullOrEmpty(fromRepo))
                return fromRepo;

            switch (kind)
            {
                case PanKind.Uc:
                    return _settings.UcCookie ?? "";
                case PanKind.Aliyun:
                    // 阿里档案里存的是 refresh_token；access_token 是短期的，只作兜底。
                    return !string.IsNullOrWhiteSpace(_settings.AliyunRefreshToken)
                        ? _settings.AliyunRefreshToken
                        : (_settings.AliyunAccessToken ?? "");
                case PanKind.Xunlei:
                    return _settings.XunleiPanToken ?? "";
                default:
                    return _panAccount.Client != null && !string.IsNullOrEmpty(_panAccount.Client.CookieStr)
                        ? _panAccount.Client.CookieStr
                        : (_settings.Cookie ?? "");
            }
        }


        /// <summary>给引擎的「最新 Cookie」回调（见 ）。</summary>
        private string LiveCookieFor(PanKind kind, string accountKey)
        {
            try
            {
                if (!string.IsNullOrEmpty(accountKey))
                {
                    string now = ComputeAccountTag((int)kind);
                    // 🚨🚨 2026-12-04（T63）：只有「同类可靠身份」才允许判死。
                    // 这两类天然不相等，必须放过（宁可少判，不许误判——红线 14）。
                    if (!string.IsNullOrEmpty(now)
                        && !string.Equals(now, accountKey, StringComparison.Ordinal)
                        && GeZi.Core.Support.AccountIdentity.Comparable(now, accountKey))
                    {
                        // 🚨 2026-12-04（T67）：账号切走了 ≠ 没有凭据。
                        string saved = TryCookieFromAccountStore(kind, accountKey);
                        if (!string.IsNullOrEmpty(saved))
                            return saved;
                        return null;
                    }
                }

                if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                {
                    // 与 DownloadCookie 的语义对齐：优先用**这家网盘的客户端**里的活会话
                    //（分享时它是 ShareClient，自有网盘时是 _panAccount.Client，两者都按 kind 取得到）
                    var c = ClientForKind(kind);
                    if (c != null && !string.IsNullOrEmpty(c.CookieStr))
                        return c.CookieStr;

                    return kind == PanKind.Uc
                        ? (string.IsNullOrEmpty(_settings.UcCookie) ? null : _settings.UcCookie)
                        : (_settings.Cookie ?? null);
                }

                // 阿里/迅雷的请求不带 Cookie（走 token 签名），别在这里乱给
                return null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>按账号指纹（ 产出的 raw:/pus:/aid: 串） 从账号档案里取该账号自己的 Cookie；找不到返回 null。</summary>
        private string TryCookieFromAccountStore(PanKind kind, string accountTag)
        {
            if (string.IsNullOrEmpty(accountTag)) return null;
            try
            {
                foreach (var p in AccountStore.LoadAll(kind))
                {
                    if (p == null || string.IsNullOrEmpty(p.Cookie)) continue;
                    if (string.Equals(AccountStore.StableCookieFingerprint(p.Cookie), accountTag,
                            StringComparison.Ordinal))
                        return p.Cookie;
                }
            }
            catch (Exception ex)
            {
                LogDetail("按账号档案取 Cookie 失败(" + kind + "): " + ex.Message);
            }
            return null;
        }

        private bool HasPanCredential(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc:
                    return !string.IsNullOrWhiteSpace(_settings.UcCookie);
                case PanKind.Aliyun:
                    return !string.IsNullOrWhiteSpace(_settings.AliyunRefreshToken)
                        || !string.IsNullOrWhiteSpace(_settings.AliyunAccessToken);
                case PanKind.Xunlei:
                    // 迅雷有三种凭证形态（网页登录的 xlrec、网页 refresh、OAuth refresh），
                    // 自动登录选凭据时三种都认，这里必须同样认，否则会出现
                    // 「有凭证→自动登录」但「校正时判成没凭证→不清」的不一致。
                    return !string.IsNullOrWhiteSpace(_settings.XunleiPanToken)
                        || !string.IsNullOrWhiteSpace(_settings.XunleiWebRefreshToken)
                        || !string.IsNullOrWhiteSpace(_settings.XunleiRefreshToken);
                default:
                    return !string.IsNullOrWhiteSpace(_settings.Cookie);
            }
        }


        /// <summary>这家网盘是否已实测可用（当前账号天然算可用）。</summary>
        private bool PanIsLive(PanKind kind)
        {
            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
                return true;
            bool ok;
            return _panAccount.PanLive.TryGetValue(kind, out ok) && ok;
        }


        /// <summary>这家网盘**是不是登录着**（登录页四卡的「已登录」绿字用它）。</summary>
        private bool PanSignedIn(PanKind kind)
        {
            if (PanIsLive(kind)) return true;
            if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
            {
                QuarkClient c;
                return _panAccount.QuarkCache.TryGetValue(kind, out c) && c != null;
            }
            IPanProvider pr;
            return _panAccount.ProviderCache.TryGetValue(kind, out pr) && pr != null;
        }


        /// <summary>这家网盘「能不能用」的**唯一判据**（登录页四卡、网盘切换页签都调它）。</summary>
        private bool PanUsable(PanKind kind)
        {
            return HasPanCredential(kind) || PanIsLive(kind);
        }


        /// <summary>实测通过时拿到的昵称；没有就返回空串。</summary>
        private string PanLiveNick(PanKind kind)
        {
            string n;
            if (_panAccount.PanNick.TryGetValue(kind, out n) && !string.IsNullOrEmpty(n))
            {
                // 🚨 2026-11-02：**以磁盘为准**纠正内存脏数据。
                // 昵称串台的根因是 _panAccount.PanNick 被写进了错误的槽位（见 SyncLoginPageState），
                try
                {
                    var primary = AccountStore.GetPrimary((int)kind);
                    string truth = primary != null ? primary.DisplayName : null;
                    if (!string.IsNullOrEmpty(truth) && !string.Equals(truth, n, StringComparison.Ordinal))
                    {
                        LogDetail(PanUrlParser.DisplayNameOf(kind) + " 昵称与账号档案不一致（缓存 "
                            + n + " / 档案 " + truth + "），已按档案纠正。");
                        _panAccount.PanNick[kind] = truth;
                        return truth;
                    }
                }
                catch
                {
                    // GetPrimary 内部已 catch 并返回 null；这里读不到档案就继续用 _panAccount.PanNick 里的内存昵称，纯显示字段，下次取值还会再与档案比对。
                }
                return n;
            }
            return "";
        }


        /// <summary>这家网盘已用字节数；未知返回 -1。</summary>
        private long PanUsedOf(PanKind kind)
        {
            long v;
            return _panAccount.PanUsed.TryGetValue(kind, out v) ? v : -1L;
        }


        /// <summary>这家网盘总字节数；未知返回 -1。</summary>
        private long PanTotalOf(PanKind kind)
        {
            long v;
            return _panAccount.PanTotal.TryGetValue(kind, out v) ? v : -1L;
        }


        /// <summary>顺手把这一家网盘的容量查回来，填进 _panAccount.PanUsed / _panAccount.PanTotal。</summary>
        private async Task FillPanCapacityAsync(PanKind kind)
        {
            try
            {
                long used;
                long total;

                if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                {
                    QuarkClient c;
                    if (!_panAccount.QuarkCache.TryGetValue(kind, out c) || c == null)
                    {
                        // 🚨 2026-11-14 修「容量二次失败」：切网盘时 ActivateCachedPanAsync
                        // （否则「启动时容量没查到 → 切过去想补查 → 又因缓存 miss 空转」）。
                        c = (IsLoggedInAny && _panAccount.ActiveKind == kind) ? _panAccount.Client : null;
                        if (c == null)
                            return;
                    }
                    var cap = await c.GetCapacityAsync().ConfigureAwait(true);
                    total = cap.total;
                    used = cap.used;
                }
                else
                {
                    IPanProvider p;
                    if (!_panAccount.ProviderCache.TryGetValue(kind, out p) || p == null)
                    {
                        // 同上：当前激活账号的 provider 挂在 _panAccount.OwnProvider 上，缓存已被 Remove。
                        p = (IsLoggedInAny && _panAccount.ActiveKind == kind) ? _panAccount.OwnProvider : null;
                        if (p == null)
                            return;
                    }
                    var sp = await p.GetSpaceAsync().ConfigureAwait(true);
                    if (sp == null)
                        return;
                    total = sp.Total;
                    used = sp.Used;
                }

                if (total > 0)
                {
                    _panAccount.PanUsed[kind] = used;
                    _panAccount.PanTotal[kind] = total;
                }
                else
                {
                    // 🚨 原来这里什么都不说：迅雷 GetSpaceAsync 内部 catch 后返回
                    LogDetail(PanUrlParser.DisplayNameOf(kind)
                        + " 容量查询返回 0（接口没给 limit / 凭证不含容量），这一行暂时不显示容量。");
                }
            }
            catch (OperationCanceledException)
            {
                // 切换/退出导致的取消：不是错误，什么都不做。
            }
            catch (Exception ex)
            {
                // 容量查不到不影响登录结论，但必须留痕（原来这里是空 catch）。
                LogDetail(PanUrlParser.DisplayNameOf(kind) + " 容量查询失败：" + ex.Message);
            }
        }


        /// <summary>启动预热（夸克 / UC）：把刚验证通过的客户端实例直接放进切换缓存。</summary>
        private void PrewarmQuarkClient(PanKind kind, QuarkClient client)
        {
            if (client == null)
                return;
            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
            {
                // 这家已经在用了，手里这份只是临时验证实例，直接扔掉。
                try { client.Dispose(); } catch { }
                return;
            }
            QuarkClient old;
            if (_panAccount.QuarkCache.TryGetValue(kind, out old) && old != null && !ReferenceEquals(old, client))
            {
                try { old.Dispose(); } catch { /* 销毁的是被新实例替换掉的旧预热客户端，Dispose 失败只会留下一个已无人引用的对象，字典随后会被新实例覆盖。 */ }
            }
            _panAccount.QuarkCache[kind] = client;
        }


        /// <summary>启动预热（阿里 / 迅雷）：理由与 完全相同。</summary>
        private void PrewarmProvider(PanKind kind, IPanProvider provider)
        {
            if (provider == null)
                return;
            if (IsLoggedInAny && _panAccount.ActiveKind == kind)
            {
                try { provider.Dispose(); } catch { /* 这家已在用，手里这份临时验证实例必须扔掉；Dispose 失败不影响已经在用的 _panAccount.OwnProvider，临时对象交给 GC 兜底。 */ }
                return;
            }
            IPanProvider old;
            if (_panAccount.ProviderCache.TryGetValue(kind, out old) && old != null && !ReferenceEquals(old, provider))
            {
                try { old.Dispose(); } catch { /* 旧的缓存实例马上被新实例覆盖；Dispose 失败只会晚一点释放连接，_panAccount.ProviderCache 里已经不再引用它。 */ }
            }
            _panAccount.ProviderCache[kind] = provider;
        }


        /// <summary>逐家用**它自己保存的凭证**真发一次校验请求，把「能用」记下来。</summary>
        private async void ValidatePanSessionsAsync()
        {
            await ValidatePanSessionsAsync(null).ConfigureAwait(true);
        }

        /// <summary>只验指定的一家（或全部， 为 null 时）。</summary>
        private async Task ValidatePanSessionsAsync(PanKind? onlyKind)
        {
            // ⚠️ 启动早期 SyncLoginPageState 可能在 LoadSettingsToUi 之前就被调到，
            //    那时 _settings 还是 null —— 这里必须挡一下（实测过 NRE 崩溃）。
            if (_settings == null)
                return;
            if (_panAccount.PanLiveValidating)
                return;
            _panAccount.PanLiveValidating = true;
            // 启动预热：让「当前状态」卡右上角转起来，明确告诉用户"还在验证，别急"。
            SetPanStateBusy(true);
            try
            {
                var kinds = onlyKind.HasValue
                    ? new[] { onlyKind.Value }
                    : new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei };
                // 🚨 2026-12-06：**四家并发验证**。
                var tasks = new List<Task>();
                foreach (var kind in kinds)
                    tasks.Add(ValidateOnePanAsync(kind));
                await Task.WhenAll(tasks);
            }
            finally
            {
                _panAccount.PanLiveValidating = false;
                _panAccount.PanLiveDone = true;
                // 验证结束，收起「正在验证登录态…」。
                SetPanStateBusy(false);
            }
            RefreshPanCards();
            // 四卡实测结束 = 登录态已确定，这一帧必须重建，不能被节流吞掉。
            RefreshPanStateList(force: true);
        }

        /// <summary>验证**一家**网盘的登录态（由 并发调用）。</summary>
        private async Task ValidateOnePanAsync(PanKind kind)
        {
                try
                {
                    if (!HasPanCredential(kind))
                        return;
                    bool ok = false;
                    string nick = "";
                    if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                    {
                        string cookie = kind == PanKind.Quark ? _settings.Cookie : _settings.UcCookie;
                        // 🚨 刻意不用 using：验证通过的实例要留下来做「启动预热」，
                        //    之后切到这家就是零网络激活（见 PrewarmQuarkClient）。
                        var c = new QuarkClient(cookie ?? "", kind);
                        try
                        {
                            var r = await c.ValidateAsync().ConfigureAwait(true);
                            ok = r.Item1;
                            nick = r.Item2;
                        }
                        catch
                        {
                            try { c.Dispose(); } catch { /* 校验抛异常时先释放临时建的 QuarkClient 再原样 rethrow；Dispose 自身失败不能掩盖原始校验异常，该实例也没有进缓存。 */ }
                            throw;
                        }
                        if (ok)
                            PrewarmQuarkClient(kind, c);
                        else
                            try { c.Dispose(); } catch { /* 校验未通过的临时实例不会进预热缓存，必须在这里释放；Dispose 失败最多留下一个无引用客户端，不影响其它三家的结果。 */ }
                    }
                    else
                    {
                        // 同样不用 using —— 理由见上。
                        var p = CreateProviderFor(kind);
                        if (p == null || !p.IsLoggedIn)
                        {
                            // ⚠️ AliyunClient.IsLoggedIn 只判 refresh_token（见其 :187），
                            if (p != null)
                                try { p.Dispose(); } catch { /* provider 为 null 或未登录时本来就不会入缓存，先释放再走自动续期；Dispose 失败不影响续期流程。 */ }
                            if (kind == PanKind.Aliyun)
                                TryAutoRenewAliyunCredential("缺少可续期的令牌");
                            // 迅雷 pan_token 为空但手里有 refresh_token：同样交给自动续期换新，
                            // 而不是直接判"未登录"。
                            else if (kind == PanKind.Xunlei)
                                TryAutoRenewXunleiCredential("缺少可用的令牌");
                            return;
                        }
                        try
                        {
                            var r = await p.ValidateAsync().ConfigureAwait(true);
                            ok = r.Item1;
                            nick = r.Item2;
                        }
                        catch
                        {
                            try { p.Dispose(); } catch { /* provider 校验抛异常时先释放再 rethrow；Dispose 失败不能盖掉真正的网络或解析异常，该 provider 也没有被缓存。 */ }
                            throw;
                        }
                        if (ok)
                            PrewarmProvider(kind, p);
                        else
                            try { p.Dispose(); } catch { /* 校验失败的 provider 不入预热缓存，这里释放；即使 Dispose 抛错，_panAccount.PanLive[kind] 仍会被下面置 false 并记 Detail。 */ }
                    }
                    if (ok)
                    {
                        _panAccount.PanLive[kind] = true;
                        _panAccount.PanNeedRenew.Remove(kind);
                        // 实测通过 ⇒ 登录态是好的，撤掉「已过期」红字（见 ShowLoginExpired）。
                        if (kind == _panAccount.ActiveKind)
                            _panAccount.LoginExpired = false;
                        _panAccount.PanNick[kind] = nick ?? "";
                        // 🚨🚨 夸克**不能**走这条路：account/info 挂在 pan.quark.cn，
                        try
                        {
                            if (kind != PanKind.Quark
                                && !string.IsNullOrEmpty(nick)
                                && !string.Equals(nick, FallbackNick, StringComparison.Ordinal))
                            {
                                string plain = kind == PanKind.Uc ? _settings.UcCookie
                                             : kind == PanKind.Aliyun
                                                ? (!string.IsNullOrEmpty(_settings.AliyunRefreshToken)
                                                    ? _settings.AliyunRefreshToken : _settings.AliyunAccessToken)
                                                : _settings.XunleiPanToken;
                                AccountStore.UpdateNickByCookie((int)kind, plain, nick);
                            }
                        }
                        catch
                        {
                            // UpdateNickByCookie 内部已有 catch（昵称修正失败不影响登录），界面昵称早在上一行写入 _panAccount.PanNick；这里只是冗余防御，档案下次校验还会再写。
                        }
                        // 顺手把这家的容量也查回来 —— 用户要的是四行都显示容量，
                        // 而不是只有当前激活那一家有。
                        await FillPanCapacityAsync(kind).ConfigureAwait(true);
                    }
                    else
                    {
                        // 🚨 2026-10-28：验证失败必须**撤掉在线标记**。
                        _panAccount.PanLive[kind] = false;
                        LogDetail(PanUrlParser.DisplayNameOf(kind)
                            + " 登录态实测未通过（凭证可能已过期，解析时会用保存的凭证现建客户端）。");

                        // 🚨 2026-12-06：**启动阶段不再自动开内嵌登录去续期**。
                        if (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                        {
                            _panAccount.PanNeedRenew.Add(kind);
                            LogDetail(PanUrlParser.DisplayNameOf(kind)
                                + " 凭证失效，已在「当前状态」标为需续期（点右侧「续期」即可）");
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 出错同样不能算「在线」：抛异常说明这次根本没验证成功。
                    _panAccount.PanLive[kind] = false;
                    LogDetail(PanUrlParser.DisplayNameOf(kind)
                        + " 登录态实测出错：" + ex.Message);
                }
        }


        /// <summary>凭证变了（重新登录 / 粘贴新值）→ 之前那次实测结果作废，下次重新验。</summary>
        private void InvalidatePanLive(PanKind? onlyKind = null)
        {
            if (onlyKind.HasValue)
            {
                _panAccount.PanLive.Remove(onlyKind.Value);
                _panAccount.PanNick.Remove(onlyKind.Value);
                _panAccount.PanNeedRenew.Remove(onlyKind.Value);
                // 容量也跟着作废：换了账号，旧账号的容量不能留在界面上。
                _panAccount.PanUsed.Remove(onlyKind.Value);
                _panAccount.PanTotal.Remove(onlyKind.Value);
                // 只作废一家时**不能**把 _panAccount.PanLiveDone 置 false：那等于告诉调用方
                // 「四家都还没验过」，会立刻触发一次全量重验。
                return;
            }
            _panAccount.PanLive.Clear();
            _panAccount.PanNick.Clear();
            _panAccount.PanUsed.Clear();
            _panAccount.PanTotal.Clear();
            _panAccount.PanLiveDone = false;
        }


        /// <summary>四家网盘的品牌色（只用于状态列表左侧小色块）。</summary>
        private Brush PanTintBrush(PanKind kind)
        {
            Color c;
            switch (kind)
            {
                case PanKind.Uc: c = Color.FromRgb(0xF0, 0xA0, 0x20); break;
                case PanKind.Aliyun: c = Color.FromRgb(0xFF, 0x7A, 0x45); break;
                case PanKind.Xunlei: c = Color.FromRgb(0x2B, 0x7F, 0xFF); break;
                default: c = Color.FromRgb(0x4F, 0x6B, 0xED); break;
            }
            return new SolidColorBrush(c);
        }


        /// <summary>色块里的短名（26px 宽塞不下「阿里云盘」）。</summary>
        private string PanShortName(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return "UC";
                case PanKind.Aliyun: return "阿";
                case PanKind.Xunlei: return "迅";
                default: return "夸";
            }
        }


        /// <summary>同步两个列表的「空状态插画」可见性。</summary>
        private void UpdateEmptyStates()
        {
            try
            {
                if (FileEmptyState != null)
                {
                    // 用筛选视图的计数：筛选后一条不剩时也应该显示空状态；
                    int n = string.IsNullOrEmpty(_fileFilter)
                        ? _files.Count
                        : (_filesView != null ? _filesView.Cast<object>().Count() : _files.Count);
                    bool loading = _loadingDir && _files.Count == 0 && string.IsNullOrEmpty(_fileFilter);

                    if (FileLoadingState != null)
                        FileLoadingState.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;

                    FileEmptyState.Visibility = (!loading && n == 0)
                        ? Visibility.Visible : Visibility.Collapsed;

                    // 空状态的文案按模式区分：分享模式该说"粘贴链接"，
                    // 网盘模式该说"这个目录是空的"。一句通用文案两边都不贴切。
                    if (FileEmptyText != null)
                        FileEmptyText.Text = ShareMode ? "还没有内容" : "这个目录是空的";
                }
                if (TaskEmptyState != null)
                    TaskEmptyState.Visibility = _tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch
            {
                // 空态插画是 _files 与 _tasks 的派生显示；这一轮失败最多让显隐短暂不准，下一次集合变化或 RequestUpdateEmptyStates 会重算，不影响真实列表。
            }
        }


        /// <summary>合并版 ：置个标记，攒到本轮 UI 空闲时才算一次。</summary>
        private void RequestUpdateEmptyStates()
        {
            if (_emptyStatePending) return;
            _emptyStatePending = true;
            try
            {
                // 🚨 2026-12-05：同上，原来的重载会把 DispatcherPriority 当参数传给委托，
                //    运行时抛 TargetParameterCountException —— 空状态刷新一次都没跑过。
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        _emptyStatePending = false;
                        UpdateEmptyStates();
                    }));
            }
            catch { _emptyStatePending = false; }
        }


        // ---------------- 风控参谋：任务结束采集 ----------------

        /// <summary>在任务终态帧调用一次，把 的最终观测写进 AdvisorStore。</summary>
        private void RecordAdvisorSample(TaskItem item, bool completed)
        {
            try
            {
                if (item == null || item.Job == null || item.Job.Pending == null) return;
                // 没真正跑起来（没启动 worker、没产生速度）的样本没有参考价值。
                if (item.WorkerCount <= 0 && item.PeakBps <= 0) return;

                var sample = new AdvisorSample
                {
                    PanKind = item.Job.Pending.PanKind,
                    Threads = item.WorkerCount,
                    PeakBps = (long)item.PeakBps,
                    Stalled = item.StalledOnce,
                    Completed = completed,
                    TimeTicks = DateTime.UtcNow.Ticks,
                };
                AdvisorStore.RecordSample(sample);
                // 样本只是落盘，卡片/弹窗在用户点「查看」时才实时取，无需在此刷新。
            }
            catch
            {
                // AdvisorStore.Save 自己 catch 并写 [advisor] 保存失败 Detail 日志，RecordSample 不会抛；样本只用于调参建议，丢一条不影响下载。
            }
        }
    }
}
