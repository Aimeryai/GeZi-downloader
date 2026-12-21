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
                // 仍计入会出现「删完日志仍报下载中」。
                var active = _tasks.Where(t => t.State == JobState.Downloading
                                            || t.State == JobState.Queued
                                            || t.State == JobState.Paused).ToList();
                if (active.Count == 0)
                {
                    _lastProgressLog = null;   // 这一批结束了，下次重新开始
                    return;
                }

                // 🚨2026-11-07：总速度用平滑；Phase 非空不计。
                double speed = active.Where(t => string.IsNullOrEmpty(t.Phase)).Sum(t => t.DisplaySpeed);
                long done = active.Sum(t => t.Done);
                long total = active.Sum(t => t.Total);
                int running = active.Count(t => t.State == JobState.Downloading);

                // 🚨2026-11-08：总进度向下截断。
                string pct = total > 0
                    ? (Math.Floor(done * 1000.0 / total) / 10.0).ToString("F1") + "%"
                    : "—";
                // 分链速度按链求和。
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
                        // 主链（索引0）恒列；备用链无流量不占版面。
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
                // 每秒进度属噪音，算专业级。
                LogDetail(line);
            }
            catch
            {
                // 仅拼一行写 Detail；失败不影响下载，下次刷新重生成。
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

                // 大小由 PendingInfo 记入，此处直读。
                long needed = 0;
                foreach (DownloadJob j in jobs)
                {
                    if (j == null || j.Pending == null) continue;
                    if (j.Pending.Size <= 0) continue;
                    // 🚨2026-12-03（T02）：文件已预分配。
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

                // 2026-11-22：恒共写，1 倍空间。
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

                // 取消：清掉新加行，免留僵尸。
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
            // 🚨2026-11-22：磁盘不足原只在下半程 IOException 才失败。
            if (!EnsureDiskSpaceForJobs(jobs))
                return;

            var progress = new Progress<JobUpdate>(OnJobUpdate);
            // scheduler 存局部。
            var scheduler = _scheduler;
            System.Threading.Interlocked.Increment(ref _batchRunningCount);
            // 入队→按钮即「暂停全」。
            UpdatePauseAllButton(force: true);
            // 即保活，勿等 30 秒定时器。
            RefreshSleepGuard();
            try
            {
                await scheduler.RunAllAsync(jobs, progress, CancellationToken.None);
            }
            catch (ObjectDisposedException ex)
            {
                // 兜底：勿让用户看到「已释放该信号量」英文异常。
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

            // 🚨2026-12-03（T04）：收尾须在 try 内。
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
            // 整批结束汇总一次（原托盘通知已移除）。
            try
            {
                // ⚠️不在任务列表的（更新包）不参与汇总，否则误报「下载失败」。
                int ok = 0, fail = 0, skipped = 0;
                foreach (var j in jobs)
                {
                    var t = FindTaskRow(j);
                    if (t == null) continue;
                    if (t.State == JobState.Completed) ok++;
                    // 去重跳过非失败。
                    else if (t.State == JobState.Skipped) skipped++;
                    else fail++;
                }
                string skipNote = skipped > 0
                    ? string.Format("（另有 {0} 个重复任务已跳过）", skipped) : "";
                if (ok + fail + skipped == 0)
                {
                    // 全不在列表→不汇总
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
                // 批末汇总仅日志；清理仍执行。
            }

            // 2026-12-20：有**失败/暂停**的任务就保留中转副本（续传要复用）。
            // 主动取消不在保留之列 —— 用户明确要求取消时把转存删掉。
            bool keepForResume = false;
            foreach (var j in jobs)
            {
                var t = FindTaskRow(j);
                if (t == null) continue;
                if (t.State == JobState.Failed || t.State == JobState.Paused)
                {
                    keepForResume = true;
                    break;
                }
            }
            if (keepForResume)
            {
                LogDetail("有未完成任务，保留网盘中转副本以便续传（下完或删除任务时再清）。");
                return;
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

            // 单条不挂副作用
            if (items.Count == 1)
            {
                AddTaskRow(items[0]);
                return;
            }

            bool prev = _suppressTaskSync;
            _suppressTaskSync = true;
            try
            {
                // AddTaskRow 维护 Job→行索引。
                for (int i = 0; i < items.Count; i++)
                    AddTaskRow(items[i]);
            }
            finally
            {
                _suppressTaskSync = prev;
            }

            // 外层批量则由最外层同步。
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
                // 三项皆 _tasks 派生；SyncPending 自带 catch 并落盘。
            }
        }


        /// <summary>按 Job 找任务行：先查字典（O(1)），查不到才退回线性兜底。</summary>
        private TaskItem FindTaskRow(DownloadJob job)
        {
            if (job == null) return null;
            TaskItem hit;
            if (_taskByJob.TryGetValue(job, out hit))
                return hit;
            // 兜底：漏走 AddTaskRow 时线性补索引，免丢进度。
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

            // 🚨用户删+引擎停=真删；Cancelled/Failed 已停。
            if (item.DeletePending
                && (u.State == JobState.Cancelled
                    || u.State == JobState.Failed
                    || u.State == JobState.Skipped
                    || u.State == JobState.Completed))
            {
                FinishDelete(item);
                return;
            }

            // ⚠️用户暂停、收尾中：忽略 Downloading。
            bool keepPaused = item.PauseRequested && u.State == JobState.Downloading;
            if (!keepPaused)
            {
                // 2026-12-04：失败打时间戳；离开即清，免沿用旧时间。
                if (u.State == JobState.Failed && item.State != JobState.Failed)
                {
                    item.FailedAtUtc = DateTime.UtcNow;
                }
                else if (u.State != JobState.Failed)
                {
                    item.FailedAtUtc = DateTime.MinValue;
                }

                item.State = u.State;

                // 2026-12-20：磁盘写满补弹窗。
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

                // 终态/恢复时清暂停标志。
                if (u.State != JobState.Paused)
                    item.PauseRequested = false;
            }
            // 🚨界面人话，日志原文。
            string rawError = u.Error ?? "";
            item.Error = rawError.Length == 0 ? "" : ErrorText.DescribeDownloadError(rawError);
            if ((u.State == JobState.Failed || u.State == JobState.Cancelled) && rawError.Length > 0)
            {
                // 2026-12-04：须说明「还能接着下」。
                Log("[" + item.Name + "] " + (u.State == JobState.Failed ? "失败" : "取消") + ": " + rawError
                    + (item.Error != rawError ? "（" + item.Error + "）" : "")
                    + (u.State == JobState.Failed
                        ? "（不是终局：右键「重试下载」会重新取链并从断点继续，已下载部分不会重下）"
                        : ""));
            }
            if (u.Progress != null)
            {
                // 🚨🚨2026-11-03 修「暂停后进度仍变」：
                if (!keepPaused)
                {
                    // 🚨🚨2026-11-22「界面瞬间归零」：service 重建后新实例
                    if (u.Progress.Total > 0)
                    {
                        item.Percent = u.Progress.Percent;
                        item.Done = u.Progress.Done;
                        item.Total = u.Progress.Total;
                    }
                    item.Speed = u.Progress.Speed;
                    // 🚨界面平滑，水位读 item.Speed。
                    item.DisplaySpeed = u.Progress.DisplaySpeed;
                    // 分链明细仅供日志。
                    item.LinkSpeeds = u.Progress.LinkSpeeds;
                    // 风控参谋：记本次峰值速度，终态采样用（收尾帧近 0）。
                    item.TrackPeak(u.Progress.DisplaySpeed);
                }

                // 🚨2026-11-02：Total 首正即落 Pending。
                bool totalBecameKnown = item.Total <= 0 && u.Progress.Total > 0;
                if (!keepPaused)
                    item.Total = u.Progress.Total;
                if (totalBecameKnown)
                    _pendingLightSig = -1;
                // 阶段说明（如「正在合并分片」）；非下载态清空。
                item.Phase = u.State == JobState.Downloading ? u.Progress.Phase : null;
            }

            // Completed不带Progress；校验通过（失败InvalidDataException）。
            if (u.State == JobState.Completed)
            {
                item.Percent = 100.0;
                if (item.Total > 0) item.Done = item.Total;
            }

            // ---- 历史：终态一条 ----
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

                // 仅「真正跑起来过」才记——刚点即取消/失败，
                RecordAdvisorSample(item, u.State == JobState.Completed);

                // provider 通道（阿里/迅雷/天翼/PikPak 等）取链前须转存。什么时候删：
                // · 下完了 → 删；
                // · 用户**主动取消** → 删（他明确要求：取消就是不下了，副本没用了）；
                // · 失败 → **保留**，用户续传时直接复用（原来连失败也删，续传才被迫重新转存）。
                if (u.State == JobState.Completed || u.State == JobState.Cancelled)
                {
                    string destForCleanup = item.Job.Dest;
                    // 🚨2026-12-20：续传任务不经过 StartDownloadFromItems，没有 dest→item 登记，
                    // 只靠 CleanupStoredForDestAsync 会「找不到条目」静默不删 ——
                    // 用户看到的就是「下载完成了，网盘里的转存还在」。这里按任务里记的 SavedFid 补一刀。
                    var pend = item.Job.Pending;
                    string savedFid = pend == null ? null : pend.SavedFid;
                    PanKind savedKind = pend == null ? PanKind.Quark : (PanKind)pend.PanKind;
                    // 只对「分享下载」补删：自有网盘任务里的 SavedFid 可能是历史残留，
                    // 照删会误删用户自己网盘里的文件。
                    bool savedProvider = pend != null && pend.FromShare
                        && LinkRoutePolicy.IsProviderKind(savedKind);
                    Dispatcher.BeginInvoke(new Action(async () =>
                    {
                        await CleanupStoredForDestAsync(destForCleanup);
                        if (savedProvider && !string.IsNullOrEmpty(savedFid))
                            await CleanupStoredByKindAsync(savedKind, new[] { savedFid });
                    }));
                }
            }

            // ---- 未完成记录：仅状态变化时同步 ----
            SyncPending();

            // 合并按钮随任务状态：有在跑→暂停全。
            UpdatePauseAllButton();

            // 水位（2026-10-31）：每帧判队列将空。
            PumpWatermark();

        }


        // 原因：原仅全暂停/恢复/取消，慢任务

        /// <summary>右键按下时把光标下的任务选中，这样菜单动作能对准用户真正点的那一行。</summary>
        private void OnTaskListRightClick(object sender, MouseButtonEventArgs e)
        {
            var lbi = FindListBoxItem(e.OriginalSource as DependencyObject);
            if (lbi == null) return;

            // 先单选中该行，免右键未选中却影响别行。
            if (lbi.IsSelected) return;
            TaskList.SelectedItems.Clear();
            lbi.IsSelected = true;
        }

        /// <summary>右键菜单弹出前，先确认光标真的落在一个任务行上；点在列表空白处 就 e.Handled = true 拦住，菜单不弹（用户反馈「右键空白位置也出现右键选项」）。</summary>
        private void OnTaskListContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            // 菜单由右击ListBoxItem定；null即空白。
            var lbi = FindListBoxItem(e.OriginalSource as DependencyObject);
            if (lbi == null)
                e.Handled = true;
        }


        // ⚠️双击不再打开文件。


        /// <summary>右键菜单打开时按选中任务的**实际状态**决定显示哪些项、文案是什么。</summary>
        private void OnTaskContextMenuOpened(object sender, RoutedEventArgs e)
        {
            var list = TasksFromMenu(sender);
            if (list.Count == 0) return;

            // 中=占 worker；暂停亦算（可恢复）。
            var live = list.Where(x => x.State == JobState.Downloading
                                    || x.State == JobState.Queued
                                    || x.State == JobState.Paused
                                    || x.State == JobState.Cancelling).ToList();
            bool anyLive = live.Count > 0;

            // 全暂停→恢复；有在跑→暂停。
            bool allPaused = live.Count > 0 && live.All(x => x.State == JobState.Paused);
            TaskPauseResumeItem.Header = allPaused ? "恢复" : "暂停";
            TaskPauseResumeIcon.Data = allPaused
                ? (Geometry)FindResource("IconPlay")
                : (Geometry)FindResource("IconPause");

            TaskPauseResumeItem.Visibility = anyLive ? Visibility.Visible : Visibility.Collapsed;
            TaskCancelItem.Visibility = anyLive ? Visibility.Visible : Visibility.Collapsed;

            // 🚨重试仅含失败时现（SyncPending）。
            bool anyFailed = list.Any(x => x.State == JobState.Failed);
            TaskRetryItem.Visibility = anyFailed ? Visibility.Visible : Visibility.Collapsed;

            // 播放：选中有一能播即显示。
            TaskPlayItem.Visibility = list.Any(x => x.CanPlay)
                ? Visibility.Visible : Visibility.Collapsed;

            // 分隔条随可见性，免双横线/末尾横线。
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


        // ⚠️「仅移除记录」已删。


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
            // 2026-12-05（T57）：确认框走接缝；无宿主恒 true，免卡模态。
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

                // 🚨🚨2026-12-03（P0-2）：同路径另有活任务时勿删文件。
                if (HasOtherLiveTaskForDest(dest, t, list))
                {
                    t.KeepLocalFiles = true;
                    Log("同一路径还有别的任务在使用，只移除任务行，本地文件与续传信息保留：「" + name + "」");

                    bool live = t.State == JobState.Downloading || t.State == JobState.Queued
                                || t.State == JobState.Paused || t.State == JobState.Cancelling;
                    if (live)
                    {
                        // 仍取消本任务，但收尾不删文件。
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

                // 🚨2026-11-07：先标已删除，须在 SyncPending 前。
                MarkPendingDeleted(dest);

                // 「还活着」=下载器仍攥着，须取消并等停。
                bool alive = t.State == JobState.Downloading || t.State == JobState.Queued
                             || t.State == JobState.Paused || t.State == JobState.Cancelling;

                if (alive)
                {
                    // 🚨先置位再取消：收尾抢「不写快照」判定（2026-11-07）。
                    t.Job.DeleteAndRemoveRequested = true;
                    try { t.Job.CancelJob(); } catch { /* DeleteAndRemoveRequested 先于取消置位；取消信号失败由 ScheduleDeleteWatchdog 的 DeleteWaitTimeoutMs 兜底摘行，不会永久卡在「正在删除…」。 */ }
                    t.State = JobState.Cancelling;

                    t.DeletePending = true;
                    ScheduleDeleteWatchdog(t);
                    // 原等任务真停，实测删活任务等 20 秒。
                    FinishDelete(t);
                    continue;
                }

                // 终态（完成/失败/取消）：无物可等，立删，免多等一周期。
                RemoveTaskRow(t);
                DeleteLocalFilesAsync(dest, name);
                // 右键删任务亦删转存。
                string cleanupDestWhenDone = dest;
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    await CleanupStoredForDestAsync(cleanupDestWhenDone);
                }));
            }

            // 删完即同步 pending。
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
            // 活任务被删后终态帧提前 return，故转存清理在此补（仅 StoredId）。
            string cleanupDestWhenStopped = dest;
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                await CleanupStoredForDestAsync(cleanupDestWhenStopped);
            }));
            // 同路径则只摘行。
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
                    // 删除失败仅记日志，不升级任务失败。
                    try { Dispatcher.BeginInvoke(new Action(() => Log("删除本地文件失败: " + ex.Message))); }
                    catch
                    {
                        // 失败已入日志；此处切回 UI；Dispatcher 关则免。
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
                    // 仅投递 SyncPending+刷新；Dispatcher 关则无所谓。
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
                    // 看门狗切回 UI 摘行；BeginInvoke 抛=退出中，窗口已无。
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
                // 纯筛选：失败保留上次结果，任务/状态不变。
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
                // 计数仅 Tab「共 N 条」；失败保留旧文本。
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
            // ⚠️须挂此处，非仅 LoadSettingsToUi。
            RefreshPanCards();
            // 四家切换条随账号状态。
            RefreshDrivePanTabs();
            // 🚨延后 2.5 秒再验。
            if (!_panAccount.PanLiveDone && !_panAccount.PanLiveValidating)
            {
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    // 2026-12-06：2.5 秒→300ms；四家并发后高峰已无。
                    try { await Task.Delay(300); } catch { /* Task.Delay 没有取消令牌，正常不会抛；即便被取消，下一行 ValidatePanSessionsAsync 仍会执行，_panAccount.PanLiveValidating 守卫保证不会重复校验。 */ }
                    ValidatePanSessionsAsync();
                }));
            }

            // 上次崩溃残留临时转存，登录就绪后补删；自带双闸门，重复无碍。
            if (IsLoggedInAny)
                Dispatcher.BeginInvoke(new Action(async () =>
                {
                    // 2026-12-20：有未完成任务就**不清扫**。
                    // 中转副本正是续传要复用的那份，清掉等于逼下次续传重新转存。
                    bool hasPending;
                    try
                    {
                        var pend = HistoryStore.GetPending();
                        hasPending = pend != null && pend.Count > 0;
                    }
                    catch
                    {
                        // 读不出就按「有」处理：宁可不清理，也不要删掉可能还在用的副本。
                        hasPending = true;
                    }
                    if (hasPending)
                    {
                        LogDetail("存在未完成任务，跳过启动清扫（保留网盘中转副本以便续传复用）");
                        return;
                    }
                    await SweepStaleStoredAsync();
                    // 迅雷中转文件夹：旧版重复转存留下的 (1)(2)(3) 在这里一次清掉（无活任务才清）。
                    await SweepXunleiTempFolderAsync();
                }));
            _loginNick = nick ?? "";
            // 🚨昵称须记到本家槽位。
            if (!string.IsNullOrEmpty(nick) && IsLoggedInAny)
            {
                // 显式网盘；缺省 ActiveKind。
                PanKind slot = kind.HasValue ? kind.Value : _panAccount.ActiveKind;
                _panAccount.PanNick[slot] = nick;
            }
            _loginUsed = used;
            _loginTotal = total;
            // 🚨2026-12-20：登录/登出/删号后必须**立刻**变状态。
            // 这里原来不带 force，300ms 节流会把关键帧吞掉 ——
            // 用户看到的就是「刚登录完还写凭证已保存」「删完账号还写已登录」。
            RefreshPanStateList(force: true);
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

                // 30°/帧。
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
                // 忙态仅提示；失败不影响 ValidatePanSessionsAsync。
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
            // 🚨2026-11-07：切页三处刷新300ms合并；force=true用于关键帧（SyncLoginPageState）。
            DateTime nowUtc = DateTime.UtcNow;
            if (!force && (nowUtc - _panStateLastRebuildUtc) < TimeSpan.FromMilliseconds(300))
                return;
            _panStateLastRebuildUtc = nowUtc;
            try
            {
                PanStateList.Children.Clear();

                // 取本家最近档案（LoadAll 已排序）。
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
                        // LoadAll(kind) 只开本家。
                        foreach (var k in new[]
                        {
                            PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                            PanKind.C139, PanKind.Ctfile, PanKind.Tianyi, PanKind.PikPak,
                        })
                        {
                            var one = AccountStore.LoadAll(k);
                            if (one.Count > 0)
                                byPan[k] = one[0];
                        }
                    }
                    catch
                    {
                        // 读不到则byPan无它；BuildPanStateRow用HasPanCredential兜底。
                    }
                    _panStateAccountCache.Clear();
                    foreach (var kv in byPan)
                        _panStateAccountCache[kv.Key] = kv.Value;
                    _panStateAccountCacheUtc = nowUtc;
                }

                var kinds = new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Ctfile, PanKind.Tianyi, PanKind.PikPak,
                };
                // 2026-12-21 bento：未登录的网盘不占「当前状态」行（登录卡自己显示引导），
                // 只列已登录/有凭证的；一家都没有时给一行空态。
                var shownKinds = new List<PanKind>();
                var shownAccs = new List<AccountProfile>();
                for (int i = 0; i < kinds.Length; i++)
                {
                    AccountProfile acc;
                    byPan.TryGetValue(kinds[i], out acc);
                    if (acc == null && !PanSignedIn(kinds[i]) && !HasPanCredential(kinds[i]))
                        continue;
                    shownKinds.Add(kinds[i]);
                    shownAccs.Add(acc);
                }
                for (int i = 0; i < shownKinds.Count; i++)
                    PanStateList.Children.Add(BuildPanStateRow(shownKinds[i], shownAccs[i], i == shownKinds.Count - 1));
                if (shownKinds.Count == 0)
                {
                    var empty = new TextBlock
                    {
                        Text = "登录任意网盘后，这里显示各盘账号状态",
                        FontSize = 12,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 6, 0, 2),
                    };
                    empty.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
                    PanStateList.Children.Add(empty);
                }
            }
            catch
            {
                // 状态卡每轮清空重建；失败最多部分；下次刷新重建。
            }
        }


        /// <summary>重建「我的网盘」上方的八家网盘切换条。</summary>
        /// <summary>「我的网盘」上方八个页签的引用（首次创建后只更新状态，不再重画）。</summary>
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
                var kindsFixed = new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Ctfile, PanKind.Tianyi, PanKind.PikPak,
                };

                // 🚨2026-12-06：八页签只建一次。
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
                        // 🚨2026-12-06「四家无法点」：页签复用后须显式复位，
                        entry.Button.IsEnabled = true;
                        entry.Button.ToolTip = (!cred && !act) ? "还没登录这家网盘，点了会引导去登录" : null;
                    }
                    PlaceDrivePanThumb(_panThumbAnimate);
                    _panThumbAnimate = false;
                    return;
                }

                DrivePanTabs.Children.Clear();
                _driveTabs.Clear();
                // hover 仅提亮字色。
                var tabStyle = TryFindResource("DrivePanTabButton") as Style;
                var kinds = new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Ctfile, PanKind.Tianyi, PanKind.PikPak,
                };
                for (int i = 0; i < kinds.Length; i++)
                {
                    var kind = kinds[i];
                    bool active = IsLoggedInAny && _panAccount.ActiveKind == kind;
                    // 见 PanUsable。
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

                    // 选中横条不自绘。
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
                        // 未登录家淡化（仍可点→登录页）。
                        btn.Opacity = 0.45;
                        btn.ToolTip = "还没登录这家网盘，点了会引导去登录";
                    }
                    // 故挂此处；绝不铺底色。
                    var entry = new DriveTabEntry { Kind = kind, Button = btn, Label = label, Active = active };
                    _driveTabs.Add(entry);
                    btn.MouseEnter += (s2, e2) =>
                        label.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                    btn.MouseLeave += (s2, e2) => label.SetResourceReference(TextBlock.ForegroundProperty,
                        entry.Active ? "TextPrimaryBrush" : "TextSecondaryBrush");
                    btn.Click += OnDrivePanTabClick;
                    DrivePanTabs.Children.Add(btn);
                }

                // 入视觉树时 Width=0，须等布局；一次性 LayoutUpdated 后退订。
                EventHandler placeThumb = null;
                placeThumb = (s, ev) =>
                {
                    DrivePanTabs.LayoutUpdated -= placeThumb;
                    // 切网盘走滑动；首次显示/登录变化直接落位。
                    PlaceDrivePanThumb(_panThumbAnimate);
                    _panThumbAnimate = false;
                };
                DrivePanTabs.LayoutUpdated += placeThumb;
            }
            catch
            {
                // 每轮重建前清空；失败最多部分，下次登录变化或切页重建。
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
            // 🚨滑块须覆全按钮，相邻相接。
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
                // 已在本家：视为回根/重载。
                if (!ShareMode)
                {
                    ResetNav();
                    await LoadDirAsync("0");
                }
                return;
            }

            // 🚨2026-10-25「疯狂切误报未登录」：
            int seq = ++_panSwitchSeq;

            // 此次重建滑块须滑过去（PlaceDrivePanThumb）。
            _panThumbAnimate = true;

            var btn = sender as Button;
            if (btn != null)
            {
                // ⚠️勿改 Content。
                btn.IsEnabled = false;
                btn.Opacity = 0.5;
            }

            // 串行化：并仅一切换，免互改 ActiveKind。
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
                // 排队中又点别家→本次过期，放弃。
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
                // 🚨2026-12-06：无条件恢复本按钮。
                if (btn != null)
                    btn.IsEnabled = true;
                if (seq == _panSwitchSeq)
                    RefreshDrivePanTabs();
            }

            // 被后续点击取代：作废，勿弹未登录。
            if (seq != _panSwitchSeq)
                return;

            if (ok)
            {
                // 🚨只写LastBrowsePanKind，勿碰ActivePanKind/Who/AvatarUrl。
                RememberBrowsePan(kind);

                // 🚨2026-10-25：容量仅启动查一次。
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

            // 🚨2026-10-25「切网盘又重登
            if (await ActivateCachedPanAsync(kind))
                return IsLoggedInAny && _panAccount.ActiveKind == kind;

            // 校验改后台，失败才提示。
            if (await ActivateFromCredentialAsync(kind))
                return IsLoggedInAny && _panAccount.ActiveKind == kind;

            // ① 优先本家主账号档案
            AccountProfile acc = null;
            try
            {
                var primary = AccountStore.GetPrimary((int)kind);
                if (primary != null && !string.IsNullOrWhiteSpace(primary.Cookie))
                    acc = primary;
            }
            catch
            {
                // acc=null 则由配置兜底。
            }

            if (acc != null)
            {
                if (LinkRoutePolicy.IsProviderKind(kind))
                    await ApplyProviderLoginAsync(kind, acc.Cookie);
                else
                    await ApplyLoginAsync(acc.Cookie, kind);
                if (IsLoggedInAny && _panAccount.ActiveKind == kind)
                    return true;
            }

            // ② 无档案→配置凭证兜底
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
                case PanKind.C139:
                    cred = _settings.C139Cookie;
                    break;
                case PanKind.Ctfile:
                    cred = _settings.CtfileCookie;
                    break;
                case PanKind.Tianyi:
                    cred = _settings.TianyiCookie;
                    break;
                case PanKind.PikPak:
                    cred = _settings.PikPakRefreshToken;
                    break;
                default:
                    cred = _settings.Cookie;
                    break;
            }
            if (string.IsNullOrWhiteSpace(cred))
                return false;

            if (LinkRoutePolicy.IsProviderKind(kind))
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
                    // 阿里/迅雷走 CreateProviderFor（带极验验证码等旧逻辑）；
                    // 新四家凭证在 Settings 新字段里，用注册表直接建。
                    IPanProvider provider = (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                        ? CreateProviderFor(kind)
                        : CreateExtendedPanProvider(kind);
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

                // 校验后台：失败仅提示，不阻塞。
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


        /// <summary>更新八张登录卡的容量行：已登录且容量数字齐全才显示，其余收起。</summary>
        private void SetPanUsageText()
        {
            var pairs = new[]
            {
                new KeyValuePair<PanKind, TextBlock>(PanKind.Quark, PanUsageQuark),
                new KeyValuePair<PanKind, TextBlock>(PanKind.Uc, PanUsageUc),
                new KeyValuePair<PanKind, TextBlock>(PanKind.Aliyun, PanUsageAliyun),
                new KeyValuePair<PanKind, TextBlock>(PanKind.Xunlei, PanUsageXunlei),
                new KeyValuePair<PanKind, TextBlock>(PanKind.C139, PanUsageC139),
                new KeyValuePair<PanKind, TextBlock>(PanKind.Ctfile, PanUsageCtfile),
                new KeyValuePair<PanKind, TextBlock>(PanKind.Tianyi, PanUsageTianyi),
                new KeyValuePair<PanKind, TextBlock>(PanKind.PikPak, PanUsagePikPak),
            };
            foreach (var pair in pairs)
            {
                var tb = pair.Value;
                if (tb == null) continue;
                long used = PanUsedOf(pair.Key);
                long total = PanTotalOf(pair.Key);
                if (!PanSignedIn(pair.Key) || used < 0 || total <= 0)
                {
                    tb.Visibility = Visibility.Collapsed;
                    continue;
                }
                // 🚨统一 Util.FormatSize（2026-11-04 红线：仅一份字节格式化）。
                tb.Text = "已用 " + Util.FormatSize(used) + " / " + Util.FormatSize(total);
                tb.Visibility = Visibility.Visible;
            }
        }

        /// <summary>按网盘取登录卡 Border（bento 重排用；找不到返回 null）。</summary>
        private Border PanCardOf(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark: return PanCardQuark;
                case PanKind.Uc: return PanCardUc;
                case PanKind.Aliyun: return PanCardAliyun;
                case PanKind.Xunlei: return PanCardXunlei;
                case PanKind.C139: return PanCardC139;
                case PanKind.Ctfile: return PanCardCtfile;
                case PanKind.Tianyi: return PanCardTianyi;
                case PanKind.PikPak: return PanCardPikPak;
                default: return null;
            }
        }

        /// <summary>「当前状态」里的一行：网盘色点 + 名称 + 状态胶囊 + 副标题 + 「切换」。</summary>
        /// <param name="isLast">是否最后一行；非末行留 8px 行距。</param>
        private Border BuildPanStateRow(PanKind kind, AccountProfile acc, bool isLast)
        {
            bool active = IsLoggedInAny && _panAccount.ActiveKind == kind;
            // 可用/缓存活实例/当前激活=已登录。
            bool live = PanSignedIn(kind);
            bool expired = active && _panAccount.LoginExpired;
            // 凭证过期可续（令牌型：阿里/迅雷/PikPak）→「需续期」+右侧「续期」按钮（用户要求）。
            bool needRenew = _panAccount.PanNeedRenew.Contains(kind);
            bool canRenew = GeZi.Core.Accounts.CredentialPolicies.IsTokenKind(kind);
            // 🚨昵称按网盘各取，勿用 _loginNick。
            string nick = PanLiveNick(kind);
            if (string.IsNullOrEmpty(nick) && acc != null)
                nick = acc.DisplayName;
            if (string.IsNullOrEmpty(nick) && active)
                nick = _loginNick;
            // ⚠️勿只看档案：凭证在配置。
            bool hasCred = acc != null || HasPanCredential(kind);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 品牌色 8px 圆点。
            // 2026-12-20 用户要求：「当前状态」卡不要头像，头像只留在「账号列表」弹窗里。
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

            // 首行：网盘名+状态胶囊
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
                // 当前家另标「使用中」。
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
                // ⚠️勿再拼「已登录」。
                sub = nick ?? "";

                // 容量八家皆显。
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
                // 当前家胶囊已写「使用中」，
            }
            else if (hasCred)
            {
                sub = string.IsNullOrEmpty(nick) ? "可直接使用" : nick;
            }
            else
            {
                // 八行恒定，右侧「切换」恒在。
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

            // 🚨八行恒画「切换」。
            {
                var actions = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                // 2026-12-20：切换左边加一个「清理中转文件」图标，点开先确认再清。
                {
                    var cleanBtn = new Button
                    {
                        Width = 26,
                        Height = 24,
                        Padding = new Thickness(0),
                        Margin = new Thickness(0, 0, 6, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Tag = kind.ToString(),
                        ToolTip = "清理这家网盘里由本程序转存的中转文件（不动你自己的文件）",
                    };
                    var cleanStyle = TryFindResource("GhostButton") as Style;
                    if (cleanStyle != null)
                        cleanBtn.Style = cleanStyle;
                    var trashIcon = TryFindResource("IconTrash") as Geometry;
                    if (trashIcon != null)
                    {
                        cleanBtn.Content = new System.Windows.Shapes.Path
                        {
                            Data = trashIcon,
                            Stretch = Stretch.Uniform,
                            Width = 12,
                            Height = 12,
                            Stroke = (Brush)(TryFindResource("TextSecondaryBrush")
                                ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
                            StrokeThickness = 1.4,
                            Fill = Brushes.Transparent,
                        };
                    }
                    else
                    {
                        cleanBtn.Content = "清";
                    }
                    cleanBtn.Click += OnPanCleanupClick;
                    actions.Children.Add(cleanBtn);
                }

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
                // 🎨2026-11-01（去 AI 味）：
                var ghostStyle = TryFindResource("GhostButton") as Style;
                if (ghostStyle != null)
                    switchBtn.Style = ghostStyle;
                switchBtn.Click += OnOpenAccounts;
                Grid.SetColumn(switchBtn, 2);
                // ⚠️勿删 FocusRing（键盘焦点）。
                switchBtn.Margin = new Thickness(0, 0, 4, 0);
                actions.Children.Add(switchBtn);
                Grid.SetColumn(actions, 2);
                grid.Children.Add(actions);
            }

            return new Border
            {
                // 🎨2026-11-01（更简约）：
                Background = Brushes.Transparent,
                BorderBrush = (Brush)(TryFindResource("BorderBrushSoft")
                    ?? new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xF0))),
                BorderThickness = new Thickness(0, 0, 0, isLast ? 0 : 1),
                Padding = new Thickness(2, 9, 2, 9),
                Child = grid,
            };
        }


        /// <summary>「当前状态」里那家网盘的「续期」按钮。</summary>
        /// <summary>「当前状态」行左侧的清理图标：确认后清掉这家网盘里由本程序转存的中转文件。</summary>
        private async void OnPanCleanupClick(object sender, RoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            PanKind kind;
            if (fe == null || !Enum.TryParse(fe.Tag as string, true, out kind))
                return;

            string name = PanUrlParser.DisplayNameOf(kind);
            if (HasLiveTaskRows())
            {
                AppDialog.Show(this,
                    "还有任务在下载，先暂停或等它下完再清理。\n\n"
                    + "中转文件正在被下载使用，现在删会让在途分片全部回源失败。",
                    "清理" + name + "中转文件", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var r = AppDialog.Show(this,
                "确定清理「" + name + "」里由鸽子下载产生的中转文件吗？\n\n"
                + "只删本程序为取直链而转存的副本，不会动你自己网盘里的文件。",
                "清理中转文件", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (r != MessageBoxResult.OK)
                return;

            try
            {
                if (kind == PanKind.Xunlei)
                {
                    var x = ResolveProviderForCleanup(kind) as GeZi.Providers.Xunlei.XunleiClient;
                    if (x == null)
                    {
                        Log(name + " 没有可用的登录态，无法清理中转文件。");
                        return;
                    }
                    int n = await x.PurgeTempFolderAsync().ConfigureAwait(true);
                    Log(n > 0
                        ? "已清理 " + name + " 的 " + n + " 个中转文件。"
                        : name + " 没有需要清理的中转文件。");
                }
                else
                {
                    // 夸克/UC/阿里没有固定的「中转文件夹」：副本由任务终态按 id 精确删除，
                    // 这里不乱猜，避免把用户自己的文件扫进去。
                    Log(name + " 的中转副本随任务结束自动删除，没有可一键清空的固定文件夹。");
                }
            }
            catch (Exception ex)
            {
                Log("清理 " + name + " 中转文件失败：" + ex.Message);
            }
        }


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
            else if (GeZi.Core.Accounts.CredentialPolicies.IsTokenKind(kind))
            {
                // 其余令牌型（PikPak）：provider 内部会自动 refresh，
                // 没有独立的外部续期入口 —— 重跑一次本家校验即完成续期。
                _ = ValidatePanSessionsAsync(kind);
            }
            else
                return;

            // 即反馈：续期开内嵌登录，几十秒无变化会茫然。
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
        /// <summary>取出某家网盘**当前保存在配置里的凭证**（夸克/UC/移动/城通/天翼是 Cookie 串， 阿里是 refresh_token，迅雷是 pan_token，PikPak 是 refresh_token）。</summary>
        private string PanCredentialFor(PanKind kind)
        {
            // 账号库优先：主账号凭证即实际在用，免两套不一致。
            string fromRepo = AccountMirror.PrimarySecret(kind);
            if (!string.IsNullOrEmpty(fromRepo))
                return fromRepo;

            switch (kind)
            {
                case PanKind.Uc:
                    return _settings.UcCookie ?? "";
                case PanKind.Aliyun:
                    // 阿里存 refresh_token，access_token 兜底。
                    return !string.IsNullOrWhiteSpace(_settings.AliyunRefreshToken)
                        ? _settings.AliyunRefreshToken
                        : (_settings.AliyunAccessToken ?? "");
                case PanKind.Xunlei:
                    return _settings.XunleiPanToken ?? "";
                case PanKind.C139:
                    return _settings.C139Cookie ?? "";
                case PanKind.Ctfile:
                    return _settings.CtfileCookie ?? "";
                case PanKind.Tianyi:
                    return _settings.TianyiCookie ?? "";
                case PanKind.PikPak:
                    return _settings.PikPakRefreshToken ?? "";
                default:
                    return _panAccount.Client != null && !string.IsNullOrEmpty(_panAccount.Client.CookieStr)
                        ? _panAccount.Client.CookieStr
                        : (_settings.Cookie ?? "");
            }
        }


        /// <summary>为新四家（移动/城通/天翼/PikPak）建 provider：凭证取 PanCredentialFor
        /// （账号库主账号优先，其次 Settings 新字段），PikPak 另带设备指纹。
        /// 阿里/迅雷仍走 CreateProviderFor（要附极验验证码等旧逻辑），不经过这里。</summary>
        private IPanProvider CreateExtendedPanProvider(PanKind kind)
        {
            string secret = PanCredentialFor(kind) ?? "";
            var cred = new PanCredential();
            switch (kind)
            {
                case PanKind.C139:
                    cred.C139Cookie = secret;
                    break;
                case PanKind.Ctfile:
                    cred.CtfileCookie = secret;
                    break;
                case PanKind.Tianyi:
                    cred.TianyiCookie = secret;
                    break;
                case PanKind.PikPak:
                    cred.PikPakRefreshToken = secret;
                    cred.PikPakDeviceId = _settings.PikPakDeviceId ?? "";
                    break;
                default:
                    return null;
            }
            return PanProviderRegistry.Create(kind, cred);
        }


        /// <summary>给引擎的「最新 Cookie」回调（见 ）。</summary>
        private string LiveCookieFor(PanKind kind, string accountKey)
        {
            try
            {
                if (!string.IsNullOrEmpty(accountKey))
                {
                    string now = ComputeAccountTag((int)kind);
                    // 🚨🚨2026-12-04（T63）：仅同类身份判死（红线14）。
                    if (!string.IsNullOrEmpty(now)
                        && !string.Equals(now, accountKey, StringComparison.Ordinal)
                        && GeZi.Core.Support.AccountIdentity.Comparable(now, accountKey))
                    {
                        // 🚨账号切走≠无凭证（T67）。
                        string saved = TryCookieFromAccountStore(kind, accountKey);
                        if (!string.IsNullOrEmpty(saved))
                            return saved;
                        return null;
                    }
                }

                if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                {
                    // 优先本家活会话（分享=ShareClient，自有=_panAccount.Client）。
                    var c = ClientForKind(kind);
                    if (c != null && !string.IsNullOrEmpty(c.CookieStr))
                        return c.CookieStr;

                    return kind == PanKind.Uc
                        ? (string.IsNullOrEmpty(_settings.UcCookie) ? null : _settings.UcCookie)
                        : (_settings.Cookie ?? null);
                }

                // 阿里/迅雷走 token，勿给 Cookie。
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
                    // 迅雷三凭证（xlrec/网页 refresh/OAuth refresh）此处皆认，免判无凭证。
                    return !string.IsNullOrWhiteSpace(_settings.XunleiPanToken)
                        || !string.IsNullOrWhiteSpace(_settings.XunleiWebRefreshToken)
                        || !string.IsNullOrWhiteSpace(_settings.XunleiRefreshToken);
                case PanKind.C139:
                    return !string.IsNullOrWhiteSpace(_settings.C139Cookie);
                case PanKind.Ctfile:
                    return !string.IsNullOrWhiteSpace(_settings.CtfileCookie);
                case PanKind.Tianyi:
                    return !string.IsNullOrWhiteSpace(_settings.TianyiCookie);
                case PanKind.PikPak:
                    return !string.IsNullOrWhiteSpace(_settings.PikPakRefreshToken);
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
                // 🚨2026-11-02：磁盘纠正内存；PanNick 串台。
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
                    // GetPrimary 已 catch；读不到沿用内存 PanNick。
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
                        // 🚨2026-11-14：ActivateCachedPanAsync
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
                        // provider 在 OwnProvider。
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
                    // 🚨GetSpaceAsync 内部 catch。
                    LogDetail(PanUrlParser.DisplayNameOf(kind)
                        + " 容量查询返回 0（接口没给 limit / 凭证不含容量），这一行暂时不显示容量。");
                }
            }
            catch (OperationCanceledException)
            {
                // 切换/退出取消：非错误。
            }
            catch (Exception ex)
            {
                // 容量失败不影响登录，但须留痕（原空 catch）。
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
                // 本家已用，此实例仅验证，直接扔。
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
            // ⚠️SyncLoginPageState 或早于 _settings 初始化（实测 NRE）。
            if (_settings == null)
                return;
            if (_panAccount.PanLiveValidating)
                return;
            _panAccount.PanLiveValidating = true;
            // 启动预热：状态卡转圈，告知还在验证。
            SetPanStateBusy(true);
            try
            {
                var kinds = onlyKind.HasValue
                    ? new[] { onlyKind.Value }
                    : new[]
                    {
                        PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                        PanKind.C139, PanKind.Ctfile, PanKind.Tianyi, PanKind.PikPak,
                    };
                // 🚨2026-12-06：八家并发验证。
                var tasks = new List<Task>();
                foreach (var kind in kinds)
                    tasks.Add(ValidateOnePanAsync(kind));
                await Task.WhenAll(tasks);
            }
            finally
            {
                _panAccount.PanLiveValidating = false;
                _panAccount.PanLiveDone = true;
                // 验证毕，收起提示。
                SetPanStateBusy(false);
            }
            RefreshPanCards();
            // 八卡验毕=登录态定，此帧须重建，勿被节流。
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
                        // 🚨勿using：实例留作预热（PrewarmQuarkClient）。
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
                        // 同上，勿 using。阿里/迅雷走 CreateProviderFor；
                        // 新四家（移动/城通/天翼/PikPak）凭证在 Settings 新字段，用注册表直接建。
                        var p = (kind == PanKind.Aliyun || kind == PanKind.Xunlei)
                            ? CreateProviderFor(kind)
                            : CreateExtendedPanProvider(kind);
                        if (p == null || !p.IsLoggedIn)
                        {
                            // ⚠️AliyunClient.IsLoggedIn只判refresh_token。
                            if (p != null)
                                try { p.Dispose(); } catch { /* provider 为 null 或未登录时本来就不会入缓存，先释放再走自动续期；Dispose 失败不影响续期流程。 */ }
                            if (kind == PanKind.Aliyun)
                                TryAutoRenewAliyunCredential("缺少可续期的令牌");
                            // pan_token 空但有 refresh_token：交续期。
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
                        // 通过⇒撤「已过期」红字（ShowLoginExpired）。
                        if (kind == _panAccount.ActiveKind)
                            _panAccount.LoginExpired = false;
                        _panAccount.PanNick[kind] = nick ?? "";
                        // 🚨夸克勿走：account/info 在 pan.quark.cn。
                        try
                        {
                            if (kind != PanKind.Quark
                                && !string.IsNullOrEmpty(nick)
                                && !string.Equals(nick, FallbackNick, StringComparison.Ordinal))
                            {
                                // 按家取「明文凭证」写回昵称；新四家读 Settings 新字段。
                                string plain;
                                switch (kind)
                                {
                                    case PanKind.Uc:
                                        plain = _settings.UcCookie;
                                        break;
                                    case PanKind.Aliyun:
                                        plain = !string.IsNullOrEmpty(_settings.AliyunRefreshToken)
                                            ? _settings.AliyunRefreshToken : _settings.AliyunAccessToken;
                                        break;
                                    case PanKind.Xunlei:
                                        plain = _settings.XunleiPanToken;
                                        break;
                                    case PanKind.C139:
                                        plain = _settings.C139Cookie;
                                        break;
                                    case PanKind.Ctfile:
                                        plain = _settings.CtfileCookie;
                                        break;
                                    case PanKind.Tianyi:
                                        plain = _settings.TianyiCookie;
                                        break;
                                    default:
                                        plain = _settings.PikPakRefreshToken;
                                        break;
                                }
                                AccountStore.UpdateNickByCookie((int)kind, plain, nick);
                            }
                        }
                        catch
                        {
                            // UpdateNickByCookie 已 catch；昵称上一行已写 PanNick，此处冗余。
                        }
                        // 顺手查本家容量，八行皆显。
                        await FillPanCapacityAsync(kind).ConfigureAwait(true);
                    }
                    else
                    {
                        // 🚨验证失败须撤在线标记。
                        _panAccount.PanLive[kind] = false;
                        LogDetail(PanUrlParser.DisplayNameOf(kind)
                            + " 登录态实测未通过（凭证可能已过期，解析时会用保存的凭证现建客户端）。");

                        // 🚨2026-12-06：启动不再自动开内嵌续期。
                        // 2026-12-20 改回：先走**纯 HTTP** 自动续期（换 token，不开网页、不新增登录设备）。
                        // 有防重入 + 30 秒去重 + 10 分钟失败冷却；失败仍保持「需续期」等用户点。
                        // 令牌型（阿里/迅雷/PikPak）统一标「需续期」；PikPak 的 provider 内部自动 refresh。
                        if (GeZi.Core.Accounts.CredentialPolicies.IsTokenKind(kind))
                        {
                            _panAccount.PanNeedRenew.Add(kind);
                            LogDetail(PanUrlParser.DisplayNameOf(kind)
                                + " 凭证失效，已在「当前状态」标为需续期（点右侧「续期」即可）");
                            try
                            {
                                if (kind == PanKind.Xunlei)
                                    TryAutoRenewXunleiCredential("启动校验未通过");
                                else if (kind == PanKind.Aliyun)
                                    TryAutoRenewAliyunCredential("启动校验未通过");
                                // 其余令牌型（PikPak）：provider 内部自动 refresh，无外部续期入口。
                            }
                            catch (Exception renewEx)
                            {
                                LogDetail("启动自动续期触发失败（仍可手动点续期）：" + renewEx.Message);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 异常亦非在线。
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
                // 容量同废：换号不留旧值。
                _panAccount.PanUsed.Remove(onlyKind.Value);
                _panAccount.PanTotal.Remove(onlyKind.Value);
                // 仅废一家时勿置 PanLiveDone=false，否则触发全量重验。
                return;
            }
            _panAccount.PanLive.Clear();
            _panAccount.PanNick.Clear();
            _panAccount.PanUsed.Clear();
            _panAccount.PanTotal.Clear();
            _panAccount.PanLiveDone = false;
        }


        /// <summary>八家网盘的品牌色（只用于状态列表左侧小色块）。</summary>
        private Brush PanTintBrush(PanKind kind)
        {
            Color c;
            switch (kind)
            {
                case PanKind.Uc: c = Color.FromRgb(0xF0, 0xA0, 0x20); break;
                case PanKind.Aliyun: c = Color.FromRgb(0xFF, 0x7A, 0x45); break;
                case PanKind.Xunlei: c = Color.FromRgb(0x2B, 0x7F, 0xFF); break;
                case PanKind.C139: c = Color.FromRgb(0x34, 0xC7, 0x59); break;
                case PanKind.Ctfile: c = Color.FromRgb(0xAF, 0x52, 0xDE); break;
                case PanKind.Tianyi: c = Color.FromRgb(0x0A, 0x84, 0xFF); break;
                case PanKind.PikPak: c = Color.FromRgb(0xFF, 0x9F, 0x0A); break;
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
                case PanKind.C139: return "移";
                case PanKind.Ctfile: return "城";
                case PanKind.Tianyi: return "天";
                case PanKind.PikPak: return "P";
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
                    // 用筛选计数：筛后空也显空态；
                    int n = string.IsNullOrEmpty(_fileFilter)
                        ? _files.Count
                        : (_filesView != null ? _filesView.Cast<object>().Count() : _files.Count);
                    bool loading = _loadingDir && _files.Count == 0 && string.IsNullOrEmpty(_fileFilter);

                    if (FileLoadingState != null)
                        FileLoadingState.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;

                    FileEmptyState.Visibility = (!loading && n == 0)
                        ? Visibility.Visible : Visibility.Collapsed;

                    // 空态文案按模式：分享「粘贴链接」，网盘「目录空」。
                    if (FileEmptyText != null)
                        FileEmptyText.Text = ShareMode ? "还没有内容" : "这个目录是空的";
                }
                if (TaskEmptyState != null)
                    TaskEmptyState.Visibility = _tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch
            {
                // 空态插画为 _files/_tasks 派生；失败仅短暂不准，下次重算。
            }
        }


        /// <summary>合并版 ：置个标记，攒到本轮 UI 空闲时才算一次。</summary>
        private void RequestUpdateEmptyStates()
        {
            if (_emptyStatePending) return;
            _emptyStatePending = true;
            try
            {
                // 🚨2026-12-05：BeginInvoke误传参数，抛TargetParameterCountException；空态从未刷新。
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        _emptyStatePending = false;
                        UpdateEmptyStates();
                    }));
            }
            catch { _emptyStatePending = false; }
        }


        // ---- 风控参谋：结束采集 ----

        /// <summary>在任务终态帧调用一次，把 的最终观测写进 AdvisorStore。</summary>
        private void RecordAdvisorSample(TaskItem item, bool completed)
        {
            try
            {
                if (item == null || item.Job == null || item.Job.Pending == null) return;
                // 未跑起来的样本无价值。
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
                // 样本仅落盘；卡片/弹窗查看时再取。
            }
            catch
            {
                // AdvisorStore.Save 自 catch；RecordSample 不抛。
            }
        }
    }
}
