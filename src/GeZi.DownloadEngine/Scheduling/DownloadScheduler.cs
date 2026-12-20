// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Storage;

namespace GeZi.DownloadEngine
{
    public enum JobState
    {
        Queued,
        Downloading,
        Paused,
        Completed,
        Failed,
        Cancelled,

        /// <summary>
        /// 任务被**主动跳过**，不是失败。
        ///
        /// 目前只有一种情况：同一落盘路径已经有任务在跑（去重命中）。
        /// 原来这里报的是 <see cref="Failed"/>，于是任务卡显示「失败」、
        /// 「重试下载」菜单亮起、历史记录记一条失败 —— 用户以为下载出错了，
        /// 其实只是同一个文件被点了两次。跳过不是错误，也不该占用失败统计。
        /// </summary>
        Skipped,

        /// <summary>
        /// 「已请求取消，但下载器还没真正退出」的中间态。
        ///
        /// 为什么需要它：<see cref="DownloadJob.CancelJob"/> 只是发一个取消信号，
        /// 而 worker 可能正卡在 ReadAsync 里等数据，要等那次读返回才检查取消标志 ——
        /// 所以状态**不能立即**变成 Cancelled。
        /// 在这个窗口期里，任务看起来还是"下载中"，用户点「清空已完成」清不掉它，
        /// 会以为按钮坏了。
        ///
        /// 由 **UI 层**在调用 CancelJob 之后立即置位；下载器真正退出后，
        /// Core 会回一个 Cancelled 把它覆盖掉。Core 自身不会产生这个状态。
        /// </summary>
        Cancelling,
    }

    /// <summary>任务状态/进度更新事件。</summary>
    public class JobUpdate
    {
        public DownloadJob Job { get; set; }
        public JobState State { get; set; }
        public DownloadProgress Progress { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// 批量下载调度器：限制并发任务数，每个任务内部再用融合引擎分片下载。
    /// 进度通过 IProgress&lt;JobUpdate&gt; 上报（Progress&lt;T&gt; 自动切回 UI 线程）。
    /// </summary>
    public class DownloadScheduler : IDisposable
    {
        private readonly SemaphoreSlim _sem;

        /// <summary>同时下载任务数上限（构造时固定）。用于把连接预算按任务数摊开。</summary>
        private readonly int _maxConcurrent;

        /// <summary>
        /// 全局连接预算租约。UI 的「按文件大小分配」只是每个任务的**期望值**，
        /// 这里才是**硬上限**：多个批次（续传批次 + 新下载批次）、甚至多个
        /// <see cref="DownloadScheduler"/> 实例同时存在时，所有在飞任务的连接额度
        /// 合计也不会超过各自的网盘预算。
        /// 刻意做成静态：目标是账号/IP 级总连接数，不是某个调度器实例的局部预算。
        ///
        /// <para>
        /// 🚨🚨 2026-11-07 改造：原来是**一个** <c>SemaphoreSlim(512)</c>，四家网盘共用。
        /// 但四家的服务端配额是各自独立结算的（夸克按账号、UC/阿里/迅雷按单 IP），
        /// 共用一份预算只会让它们互相侵占 —— 典型症状：
        /// 「夸克设 512 + 迅雷设 16 同时下载」时迅雷先占住额度，
        /// 夸克再被「不超过平均份额 2 倍」夹一道，**永远拿不到 512**。
        /// 现在拆成四个独立信号量，各拿各的上限，互不影响。
        /// </para>
        /// <para>
        /// 各家的数字与 UI 层 <c>MainWindow.MaxParallelFor</c> 逐字一致
        /// （见 <see cref="GeZi.Core.Support.PanConnBudget"/>）：夸克 512 / UC 256 / 阿里 64 / 迅雷 16。
        /// </para>
        /// </summary>
        private static readonly SemaphoreSlim[] PanConnLease = new SemaphoreSlim[]
        {
            new SemaphoreSlim(GeZi.Core.Support.PanConnBudget.Quark, GeZi.Core.Support.PanConnBudget.Quark),
            new SemaphoreSlim(GeZi.Core.Support.PanConnBudget.Uc, GeZi.Core.Support.PanConnBudget.Uc),
            new SemaphoreSlim(GeZi.Core.Support.PanConnBudget.Aliyun, GeZi.Core.Support.PanConnBudget.Aliyun),
            new SemaphoreSlim(GeZi.Core.Support.PanConnBudget.Xunlei, GeZi.Core.Support.PanConnBudget.Xunlei),
        };

        /// <summary>
        /// 每个网盘当前**正在跑**的任务数（用于算单任务平均份额与阻塞下限）。
        /// 只统计真正进了 <see cref="RunOneAsync"/> 主体、已经拿到并发槽的任务。
        /// </summary>
        private static readonly int[] PanRunning = new int[GeZi.Core.Support.PanConnBudget.PanCount];

        /// <summary>
        /// 每个**磁盘**当前正在跑的任务数（用于机械盘并发按盘聚合）。
        ///
        /// <para>
        /// 🚨🚨 2026-11-07 新增：原来机械盘限制是**逐任务**判定的
        /// （<c>DiskMedia.DetectForPath(job.Dest) == Hdd</c> 就把自己要的并发夹到 128），
        /// 谁也不知道别人也在同一块盘上。于是 3 个任务写同一块 HDD = 3×128 = 384 路
        /// 随机写同一颗磁头，比单任务 512 路还糟（三个任务各有各的写合并窗口，
        /// 磁头要在三套偏移之间来回跳）。机械盘是寻道物理限制，加连接只会更慢。
        /// </para>
        /// <para>
        /// 现在按盘符聚合：同一块盘上 N 个任务时，单任务软上限 =
        /// min(盘配额 ÷ N × 2, 盘配额)。N=1 时结果与改造前**逐字等价**。
        /// </para>
        /// <para>
        /// 键用 <see cref="GeZi.Core.Support.DiskConnBudget.DriveKey"/>（大写盘符 / UNC 共享名）。
        /// 用 <see cref="StringComparer.OrdinalIgnoreCase"/> 避免大小写重复计数。
        /// </para>
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> DiskRunning =
            new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>登记一个任务进入某块盘（返回进入后的在跑数）。</summary>
        private static int EnterDisk(string path)
        {
            string key = GeZi.Core.Support.DiskConnBudget.DriveKey(path);
            return DiskRunning.AddOrUpdate(key, 1, (k, v) => v + 1);
        }

        /// <summary>撤销登记（<c>&lt; 0</c> 时归零，绝不出现负数导致份额算错）。</summary>
        private static void LeaveDisk(string path)
        {
            string key = GeZi.Core.Support.DiskConnBudget.DriveKey(path);
            try
            {
                DiskRunning.AddOrUpdate(key, 0, (k, v) => v > 1 ? v - 1 : 0);
            }
            catch
            {
                // 计数器异常绝不拖垮下载
            }
        }

        /// <summary>该盘上当前在跑的任务数（&lt; 1 时返回 1，避免除零）。</summary>
        private static int RunningOnDisk(string path)
        {
            string key = GeZi.Core.Support.DiskConnBudget.DriveKey(path);
            int n;
            if (DiskRunning.TryGetValue(key, out n) && n > 0) return n;
            return 1;
        }

        /// <summary>取该网盘的租约信号量（越界按夸克）。</summary>
        private static SemaphoreSlim LeaseOf(int panKind)
        {
            return PanConnLease[GeZi.Core.Support.PanConnBudget.NormalizePanKind(panKind)];
        }

        /// <summary>用户显式并发档位（0 = 自动，按机器资源推导）；由宿主在策略重建时注入。</summary>
        public static int ExplicitTier { get; set; }

        /// <summary>同时下载任务数（由宿主注入，用来算全局池容量）。</summary>
        public static int PlannedTasks { get; set; } = 3;

        private static readonly object GlobalLeaseLock = new object();
        private static SemaphoreSlim _globalLease;
        private static int _globalLeaseSize;

        /// <summary>当前全局池容量（0 表示还没建）。</summary>
        private static int GlobalLeaseSize()
        {
            lock (GlobalLeaseLock) return _globalLeaseSize;
        }

        /// <summary>
        /// 取全局在飞池。容量变了就换一个新池：旧池里还挂着的任务照旧归还到旧池，
        /// 新任务用新池 —— 切换窗口内可能短暂超出新上限，但绝不会永久泄漏。
        /// </summary>
        private static SemaphoreSlim GlobalLease()
        {
            // 显式档位：容量 = 档位 × 计划任务数 —— 单任务永远能拿满档位，
            // 不再被自动推导的 256 夹成 256（2026-12-05 真机反馈后修正）。
            int budget = GeZi.Core.Support.ConcurrencyBudget.ForExplicit(ExplicitTier, PlannedTasks);
            if (budget <= 0)
            {
                budget = GeZi.Core.Support.ConcurrencyBudget.GlobalFor(
                    GeZi.Core.Support.ConcurrencyBudget.AvailableMemoryBytes(),
                    GeZi.Core.Support.ConcurrencyBudget.CpuCount(),
                    0);
            }
            if (budget < 1) budget = 1;

            lock (GlobalLeaseLock)
            {
                if (_globalLease == null || _globalLeaseSize != budget)
                {
                    _globalLease = new SemaphoreSlim(budget, budget);
                    _globalLeaseSize = budget;
                }
                return _globalLease;
            }
        }

        /// <summary>登记一个任务进入本网盘（返回进入后的在跑数，供算份额）。</summary>
        private static int EnterPan(int panKind)
        {
            int idx = GeZi.Core.Support.PanConnBudget.NormalizePanKind(panKind);
            return System.Threading.Interlocked.Increment(ref PanRunning[idx]);
        }

        /// <summary>登记一个任务离开本网盘。</summary>
        private static void LeavePan(int panKind)
        {
            int idx = GeZi.Core.Support.PanConnBudget.NormalizePanKind(panKind);
            int v = System.Threading.Interlocked.Decrement(ref PanRunning[idx]);
            if (v < 0) System.Threading.Interlocked.Exchange(ref PanRunning[idx], 0);
        }

        /// <summary>本网盘当前在跑几个任务（至少 1）。</summary>
        private static int RunningInPan(int panKind)
        {
            int idx = GeZi.Core.Support.PanConnBudget.NormalizePanKind(panKind);
            int v = Volatile.Read(ref PanRunning[idx]);
            return v < 1 ? 1 : v;
        }

        /// <summary>诊断日志出口（转给融合引擎）。</summary>
        public Action<string> Log { get; set; }

        /// <summary>
        /// 结构化诊断出口。由 UI 层的诊断面板挂上，转发自融合引擎的进度事件。
        /// </summary>
        public Action<DiagnosticsSnapshot> Diagnostics { get; set; }

        /// <summary>
        /// 融合引擎的落盘策略。
        /// <para><c>null</c> = <b>自动</b>（默认）：按目标磁盘介质挑 ——
        /// 固态盘用随机写（无合并阶段，写完即完），机械盘用顺序写（全程顺序 I/O）。</para>
        /// <para>设成具体值 = 用户在设置页手动覆盖，强制使用该策略。</para>
        /// </summary>
        public GeZi.DownloadEngine.Storage.StorageMode? FusionStorageMode { get; set; }

        /// <summary>融合引擎顺序落盘的重排窗口；0 = 默认 32 MB。</summary>
        public long FusionSequentialWindowBytes { get; set; }

        /// <summary>
        /// 目标在机械盘时的并发上限。
        ///
        /// <para>
        /// HDD 上「并发越低越快」，与固态盘完全相反：写合并只能把「每 64 KB 跳一次」
        /// 变成「每 2 MB 跳一次」，跳的次数仍与并发数同阶。512 条连接时每 4 MB
        /// 要 64 次寻道（约 10 ms/次），上限约 6 MB/s；降到 32 条后每 32 MB
        /// 才 32 次寻道，上限约 60 MB/s。
        /// </para>
        /// <para>
        /// 默认 <b>128</b>：介于「磁头被打散」与「吃不满宽带」之间。
        /// 设置页把它做成了 32 / 64 / 96 / 128 / 192 / 256 六档
        /// （<c>HddThreadPresets</c>，默认第 4 档 128），用户可按自己的盘调。
        /// 越往 32 走寻道越少、上限越高但单连接带宽吃不满；
        /// 越往 256 走越接近固态盘行为，机械盘上会明显掉速。
        /// </para>
        /// </summary>
        public int HddMaxConcurrency { get; set; } = 128;

        // ==================== 同路径互斥 ====================
        private static readonly ConcurrentDictionary<string, DownloadJob> _activeDests =
            new ConcurrentDictionary<string, DownloadJob>(StringComparer.OrdinalIgnoreCase);

        /// <summary>把目标路径规范成互斥用的 key（取绝对路径，失败则退回原串）。</summary>
        private static string DestKey(string dest)
        {
            try { return Path.GetFullPath(dest); }
            catch { return dest; }
        }

        public DownloadScheduler(int maxConcurrent = 3, int connBudget = ThreadAllocator.DefaultBudget)
        {
            _maxConcurrent = Math.Max(1, maxConcurrent);
            _sem = new SemaphoreSlim(_maxConcurrent);
            NetworkConfig.Apply(connBudget);
        }

        /// <summary>全局连接预算上限。仅供诊断/日志。</summary>
        public int ConnectionBudget => ThreadAllocator.DefaultBudget;

        /// <summary>
        /// 当前已被在飞任务占用的连接额度（跨实例、四网盘合计）。仅供诊断/日志。
        /// <para>2026-11-07：由「单个全局预算」改为四网盘分别统计后求和。</para>
        /// </summary>
        public int LeasedConnections
        {
            get
            {
                int sum = 0;
                for (int i = 0; i < PanConnLease.Length; i++)
                {
                    int cap = GeZi.Core.Support.PanConnBudget.BudgetFor(i);
                    sum += cap - PanConnLease[i].CurrentCount;
                }
                return sum;
            }
        }

        public async Task RunAllAsync(IReadOnlyList<DownloadJob> jobs, IProgress<JobUpdate> progress, CancellationToken globalCancel)
        {
            // 份额分母用**批次规模**：sem.CurrentCount 会被先到的任务读成初始值，三个任务各算 256/256/170 合计超预算。
            // 2026-11-07：单文件批次分母按 1（否则 share=512/3≈170，用户填 512 也吃不满，实测在飞 163~177）；≥2 任务仍按原均分。
            int planned = GeZi.Core.Support.DownloadSizing.PlannedConcurrency(jobs.Count, _maxConcurrent);
            var tasks = jobs.Select(job => RunOneAsync(job, _sem, planned, progress, globalCancel)).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        public void Dispose() => _sem.Dispose();

        /// <summary>
        /// 决定这次任务用哪种落盘策略。
        /// <para><b>2026-10-24 起统一为一种：共写 + 写合并窗口</b>（大厂形态）。
        /// 预分配整个文件、多连接各写最终偏移、16 MB 批量按偏移排序后刷盘，
        /// 因此<b>没有合并阶段</b>；配合 moov 优先即可边下边看。</para>
        /// <para>机械盘的寻道代价由 <c>ConcurrentStream</c> 的 16 MB 写合并窗口
        /// 压到每批 2~4 段，不再需要按磁盘类型退回顺序写。
        /// <see cref="SequentialFileStorage"/> 实现保留作兜底，但不再自动选用。</para>
        /// <para>磁盘类型仍然探测，但只用于日志（让用户知道探测到了什么）。</para>
        /// <para>2026-11-22：顺序写已下架，恒走共写（见 <see cref="DiskMedia.StorageModeForPath"/>）。</para>
        /// </summary>
        private StorageMode ResolveStorageMode(DownloadJob job)
        {
            DiskMediaKind kind = DiskMedia.DetectForPath(job.Dest);
            // 探测仍然做，只用于日志与并发上限（HddMaxConcurrency）。
            bool usb = DiskMedia.IsUsbAttached(job.Dest);

            // 2026-11-22 顺序写已下架（用户拍板），恒走共写；恢复时改 DiskMedia.StorageModeForPath + 这里加回 FusionStorageMode 分支。
            StorageMode mode = DiskMedia.StorageModeForPath(job.Dest);

            // 给 UI 用（TaskItem.CanPlay）。顺序写已下架 → 恒为 1（共写），播放不受限。
            job.ResolvedStorageMode = (int)mode;

            char drive;
            if (DiskMedia.TryConsumeFirstProbeForPath(job.Dest, out drive))
            {
                Log?.Invoke("[落盘] " + drive + ": 判定为 " + DiskMedia.Describe(kind)
                    + (usb ? "，走 USB 总线" : "")
                    + "，本次走共写（预分配 + 写合并，可边下边看）");
            }
            return mode;
        }

        /// <summary>
        /// 正在下载的融合引擎服务实例，按目标路径索引。
        ///
        /// 用途：UI 点「边下边看」时要知道**哪个** DownloadService 在写这个文件，
        /// 才能调它的 SetPriorityWindow 把播放位置附近的分片提前。
        /// 表里只有融合引擎的实例。
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DownloadService> _activeServices =
            new System.Collections.Concurrent.ConcurrentDictionary<string, DownloadService>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 还没开始下载就点了「边下边看」的文件：记下播放位置，等服务创建后补设窗口。
        /// key = 目标路径，value = 播放偏移。
        /// </summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _playbackHints =
            new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 设置某个文件的播放优先级窗口（边下边看）。
        ///
        /// 返回 false 表示该文件当前没有在下载（或走的是老引擎），调用方忽略即可。
        /// 线程安全，可从 UI 线程直接调用。
        /// </summary>
        public bool SetPlaybackPriority(string destPath, long offset, long length)
        {
            if (string.IsNullOrEmpty(destPath))
                return false;

            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
            {
                // 还没开始下载：先记下位置，等服务实例一创建就补设。
                _playbackHints[destPath] = offset;
                return false;
            }

            svc.SetPriorityWindow(offset, length);
            return true;
        }

        /// <summary>
        /// 这个文件「从 0 开始已经连续下完」多少字节；不在下载中返回 false。
        /// 本地播放代理用它判断某段能不能读（F 方案）。
        /// </summary>
        public bool TryGetContiguousPrefix(string destPath, out long prefix)
        {
            prefix = 0;
            if (string.IsNullOrEmpty(destPath))
                return false;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return false;
            prefix = svc.ContiguousDownloadedPrefix();
            return true;
        }

    /// <summary>
    /// 边下边看（本地代理）：<c>[from, to]</c> 能不能读。
    /// 返回 false 有两种含义（任务不在下载 / 这段确实没下完），调用方先用
    /// <see cref="TryGetContiguousPrefix"/> 区分「在不在下载」。
    /// </summary>
    public bool IsRangeDownloaded(string destPath, long from, long to)
    {
        if (string.IsNullOrEmpty(destPath))
            return false;
        DownloadService svc;
        if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
            return false;
        return svc.IsRangeDownloaded(from, to);
    }

    // / <summary>
    public long ReadableEndFrom(string destPath, long from, long limit)
    {
        // 任务已经不在下载（完成/取消/还没建服务）= 文件是完整可读的，返回 MaxValue 放行。
        // 返回 from-1 会被代理当成「一个字节都没有」，反而把能播的文件挡掉。
        if (string.IsNullOrEmpty(destPath))
            return long.MaxValue;
        DownloadService svc;
        if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
            return long.MaxValue;
        return svc.ReadableEndFrom(from, limit);
    }

    /// <summary>边下边看：播放器正在读 <paramref name="offset"/>，把那一片提到队首。</summary>
    public void PointPlaybackAt(string destPath, long offset)
    {
        if (string.IsNullOrEmpty(destPath))
            return;
        DownloadService svc;
        if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
            return;
        svc.PointPlaybackAt(offset);
    }

    /// <summary>边下边看：播放器卡在 <paramref name="offset"/>，给那一片换一条直链。</summary>
    public void NudgeChunkAt(string destPath, long offset)
    {
        if (string.IsNullOrEmpty(destPath))
            return;
        DownloadService svc;
        if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
            return;
        svc.NudgeChunkAt(offset);
    }

        /// <summary>
        /// 边下边看：让正在写这个文件的服务把内存里的数据刷到盘上，播放器才读得到。
        /// 返回 false 表示该文件没在下载（或刷盘超时），调用方忽略即可。
        /// </summary>
        public bool FlushForPlayback(string destPath, int timeoutMs)
        {
            if (string.IsNullOrEmpty(destPath))
                return false;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return false;
            return svc.FlushForPlayback(timeoutMs);
        }

        /// <summary>
        /// 边下边看：打开「跟随第一个空洞」模式（点播放时调用）。
        /// 返回 false 表示这个文件当前没在下载（或走的是老引擎），调用方忽略即可。
        /// </summary>
        public bool SetPlaybackFollow(string destPath, long anchor)
        {
            if (string.IsNullOrEmpty(destPath))
                return false;
            DownloadService svc;
            if (!_activeServices.TryGetValue(destPath, out svc) || svc == null)
                return false;
            svc.SetPlaybackFollow(anchor);
            return true;
        }

        /// <summary>取消某个文件的播放优先级（恢复纯 FIFO）。</summary>
        public void ClearPlaybackPriority(string destPath)
        {
            DownloadService svc;
            if (!string.IsNullOrEmpty(destPath) && _activeServices.TryGetValue(destPath, out svc) && svc != null)
            {
                svc.SetPriorityWindow(-1, 0);
                svc.ClearPlaybackFollow();
            }
        }

        private async Task RunOneAsync(DownloadJob job, SemaphoreSlim sem, int plannedConcurrency, IProgress<JobUpdate> progress, CancellationToken globalCancel)
        {
            // 2026-11-22 排队等槽也必须能被单任务取消打断，否则删第 5 位任务要等前 4 个跑完（「正在删除…」挂几分钟）。
            Task waitSlot = sem.WaitAsync(globalCancel);
            bool cancelledWhileQueued = false;
            using (var slotWatch = CancellationTokenSource.CreateLinkedTokenSource(job.Cancel.Token))
            {
                Task cancelSignal = Task.Delay(Timeout.Infinite, slotWatch.Token);
                cancelledWhileQueued = await Task.WhenAny(waitSlot, cancelSignal).ConfigureAwait(false) != waitSlot;

                // 拆掉那个无限等待的定时器，并把它抛出的 TaskCanceledException 观察掉
                slotWatch.Cancel();
                try { await cancelSignal.ConfigureAwait(false); } catch { /* 这是我们自己取消的无限等待定时器，TaskCanceledException 是预期结果，只需 observe 掉避免未观察异常。 */ }
            }

            if (cancelledWhileQueued)
            {
                // 槽位如果后来还是给了，必须还回去 —— 否则并发槽永久泄漏，
                // 后面的任务会一直排在这一格后面（表现为「明明没任务在跑却排不进」）。
                _ = waitSlot.ContinueWith(
                    t => { if (t.Status == TaskStatus.RanToCompletion) sem.Release(); },
                    TaskScheduler.Default);
                Report(progress, job, JobState.Cancelled, "已取消（尚未开始下载）");
                return;
            }

            await waitSlot.ConfigureAwait(false);

            // 同路径互斥，抢不到就跳过。只有**自己登记成功**（owned）才能在 finally 移除，否则会删掉别人的锁、互斥失效。
            string destKey = DestKey(job.Dest);
            bool owned = false;
            int leased = 0;
            // 全局在飞额度（T09）：与网盘租约分开记，finally 里逐份归还。
            SemaphoreSlim glease = null;
            int leasedGlobal = 0;
            // 本网盘在跑数进出必须成对（try/finally，路径互斥失败也要减），否则份额越摊越小、假死在跑数。
            bool panEntered = false;
            // 磁盘「在跑任务数」的成对登记标记（与 panEntered 同理，
            // 只在自己登记成功后才能在 finally 里减，否则会把别人的计数减掉）。
            bool diskEntered = false;
            try
            {
                if (!_activeDests.TryAdd(destKey, job))
                {
                    // 用户已经删了文件、又点了重新下载，这里必须放行，不能报「同一文件正在下载中」。
                    DownloadJob holder;
                    bool stale = _activeDests.TryGetValue(destKey, out holder)
                                 && holder != null && holder.DeleteAndRemoveRequested;
                    if (!stale || !_activeDests.TryUpdate(destKey, job, holder))
                    {
                        Report(progress, job, JobState.Skipped, "同一文件正在下载中");
                        return;
                    }
                    Log("[互斥] 旧任务已被删除（收尾中），新任务接手同一目标路径：「" + job.Dest + "」");
                }
                owned = true;

                // 登记本网盘「在跑任务数」：必须在自己算份额**之前**登记，
                // 这样 share 里算的就是真实同网盘并发数（含自己）。
                EnterPan(job.PanKind);
                panEntered = true;

                // 本盘在跑数必须在自己算磁盘软上限**之前**登记，否则 3 任务同盘会各按「只有我一个」拿满 128 路。
                EnterDisk(job.Dest);
                diskEntered = true;

                // 本网盘连接预算租约：额度不足就等别人释放，不让三个任务各开 256 路顶穿账号连接数。
                int want = job.Threads > 0 ? job.Threads : QuarkConstants.DownloadThreads;
                // 先夹到本网盘天花板（夸克 512/UC 256/阿里 64/迅雷 16），否则「迅雷要 100」会走到 MaxParallelCount 才被夹、日志出现假申请值。
                int panCap = GeZi.Core.Support.PanConnBudget.BudgetFor(job.PanKind);
                if (want > panCap) want = panCap;
                if (want > ThreadAllocator.DefaultBudget) want = ThreadAllocator.DefaultBudget;

                // 机械盘按**盘**聚合限并发：HDD 随机写受寻道限制（512 并发约 6 MB/s、32 并发约 60 MB/s），并发越低越快。
                // 单任务软上限 = min(盘配额 ÷ 本盘任务数 × 2, 盘配额)；本盘只有 1 个任务时等于盘配额（与逐任务版等价）。
                // 2026-11-07 前是逐任务判定，3 任务同盘 = 384 路，比单任务 512 路还糟。
                if (DiskMedia.TreatsAsHdd(job.Dest))
                {
                    int diskCap = GeZi.Core.Support.DiskConnBudget.DiskCapFor(true, HddMaxConcurrency);
                    int diskRunning = RunningOnDisk(job.Dest);
                    int diskSoft = GeZi.Core.Support.DiskConnBudget.SoftCap(diskCap, diskRunning);
                    int before = want;
                    want = GeZi.Core.Support.DiskConnBudget.Apply(want, diskSoft);
                    if (want < before)
                    {
                        Log("[落盘] 目标在机械盘，本盘同时 " + diskRunning + " 个任务共享 "
                            + diskCap + " 条连接，本任务并发从 " + before + " 降到 " + want
                            + "（HDD 随机写受寻道限制，并发越低越快）");
                    }
                }

                // 按网盘封顶（2026-10-25）：迅雷单 IP 约 16 路（137 片全开时 CDN 大面积 503、退避后只剩 1 MB/s，16 路实测 12.98 MB/s）；
                // 阿里单 IP 约 2.5 MB/s，64 路已够；夸克/UC 不限，256 路能跑满。
                if (job.MaxParallelCount > 0 && want > job.MaxParallelCount)
                {
                    Log("[并发] 该网盘上限 " + job.MaxParallelCount + " 条连接，本任务 "
                        + want + " -> " + job.MaxParallelCount
                        + "（服务端按单 IP 限流，并发过高会被 503 拒绝、反而更慢）");
                    want = job.MaxParallelCount;
                }

                // 预算按**网盘**独立结算（2026-11-07）：四家服务端配额各算各的，共用一份 512 只会互相侵占（夸克设 512 + 迅雷设 16 同跑，夸克永远拿不到 512）。
                // budget = 本网盘预算（512/256/64/16），running = 本网盘在跑任务数；16 是保底。
                // 更早的坑：全局 512 下 3 个任务各要 256 → 第 3 个永远阻塞在 WaitAsync（界面「排队中 / 0 B/s」）；
                // 以及 `RecommendedMaxThreads = 256` 把设置页的 512 永久压回 256。
                int panBudget = GeZi.Core.Support.PanConnBudget.BudgetFor(job.PanKind);
                int running = RunningInPan(job.PanKind);

                // 2026-10-25：不能把 want 硬压到 share。实测 20GB+5GB+100MB 三任务：Allocate 得 256/249/6=511（用满预算），
                // 硬压后 170/170/6=346，闲置 166 条（32%）。改成**软上限**（最多 2× 平均份额，防一个大文件吃光整批），硬上限仍是本网盘固定租约。
                int softCap = GeZi.Core.Support.PanConnBudget.SoftCap(panBudget, running);
                if (want > softCap)
                {
                    Log("[并发] 本网盘 " + running + " 个任务共享 " + panBudget + " 条连接，本任务 "
                        + want + " -> " + softCap);
                    want = softCap;
                }

                // 记录「申请值/实际拿到值」纯日志：leased≈want 说明客户端开满、慢在服务端配额；leased≪want 说明被预算或分母卡住。
                // 保底若干条阻塞拿（否则第 3 个任务永远轮不到），超出只拿空闲额度；
                // blockingFloor = 本网盘预算 ÷ 本网盘在跑数：迅雷预算 16，两个任务都阻塞要 16 会互相等死。
                int blockingFloor = GeZi.Core.Support.PanConnBudget.BlockingMinimum(panBudget, running);
                SemaphoreSlim lease = LeaseOf(job.PanKind);
                int wantedLease = want;
                for (int i = 0; i < want; i++)
                {
                    if (i < blockingFloor)
                    {
                        await lease.WaitAsync(globalCancel).ConfigureAwait(false);
                        leased++;
                        continue;
                    }
                    if (!await lease.WaitAsync(0, globalCancel).ConfigureAwait(false))
                        break;
                    leased++;
                }

                // 全局在飞额度（T09）：网盘租约只管一家，四家各 4096 仍会挂满整机。至少拿 1 条，其余尽量，拿不满立刻把网盘租约还回去。
                glease = GlobalLease();
                for (int i = 0; i < leased; i++)
                {
                    if (i == 0)
                    {
                        await glease.WaitAsync(globalCancel).ConfigureAwait(false);
                        leasedGlobal++;
                        continue;
                    }
                    if (!await glease.WaitAsync(0, globalCancel).ConfigureAwait(false))
                        break;
                    leasedGlobal++;
                }
                if (leasedGlobal < leased)
                {
                    if (Log != null)
                        Log("[并发] 全局预算只给得出 " + leasedGlobal + " 条，本任务 " + leased
                        + " -> " + leasedGlobal + "（全局上限 " + GlobalLeaseSize() + "）");
                    lease.Release(leased - leasedGlobal);
                    leased = leasedGlobal;
                }

                if (Log != null)
                    Log("[并发] 连接租约：申请 " + wantedLease + "，实得 " + leased
                        + "（本网盘预算 " + panBudget + "，本网盘在跑 " + running
                        + " 个任务，同批计划 " + plannedConcurrency + " 个任务）");

                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(globalCancel, job.Cancel.Token))
                {
                    Report(progress, job, JobState.Downloading);

                    var perFile = new JobProgressAdapter(job, progress);
                    DownloadResult res;

                    // 融合引擎：bezzad 调度框架 + 我们的分片/传输/落盘/校验零件。
                    // 它自己管分片并发，所以不走 using 块。
                    StorageMode resolvedMode = ResolveStorageMode(job);
                    string nameForLog = job.Name;

                    // 2026-11-14 任务级自动重试（用户要求「任何文件都不可以轻易说失败」）：网络抖动不该判死。
                    // 失败自动重试 3 次（间隔 3s/8s），只有 IsRetryableFailure 判为无意义才立刻收手；每次从 .geziresume 断点续传、不重下。
                    const int MaxAttempts = 3;
                    for (int attempt = 1; ; attempt++)
                    {
                        res = await FusionDownloader.DownloadAsync(
                            job, leased, perFile, linked.Token, job.Pause,
                            resolvedMode, FusionSequentialWindowBytes,
                            job.Md5, job.Sha1, job.Sha256, Log,
                            svc =>
                            {
                                // 登记到表里：UI 才能在下载过程中随时调整优先级。
                                _activeServices[destKey] = svc;
                                // 下单前就设过窗口的（用户先点播放再开始下载），这里补一次。
                                long ps, pl;
                                if (_playbackHints.TryGetValue(destKey, out ps))
                                {
                                    _playbackHints.TryRemove(destKey, out pl);
                                    svc.SetPriorityWindow(ps, 64L * 1024 * 1024);
                                }
                            },
                            Diagnostics).ConfigureAwait(false);

                        if (res.Ok)
                            break;
                        // 用户取消 / 暂停到取消：立刻收手，绝不重试。
                        if (linked.IsCancellationRequested)
                            break;
                        // 已经试满 3 次。
                        if (attempt >= MaxAttempts)
                            break;
                        // 这类失败重试也没用（内容校验不符 / 磁盘满 / 没权限 / 文件不存在）。
                        if (!IsRetryableFailure(res.Message))
                            break;

                        int delayMs = attempt == 1 ? 3000 : 8000;
                        if (Log != null)
                            Log("[重试] " + nameForLog + " 第 " + attempt + "/" + MaxAttempts
                                + " 次失败（" + res.Message + "），"
                                + (delayMs / 1000) + " 秒后自动重试，已下载部分会接着用，不会重下。");
                        try
                        {
                            await Task.Delay(delayMs, linked.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }

                    if (res.Ok)
                        // 把校验结果带到 UI：完成不等于“已验证”，用户要能一眼看到
                        // “内容校验通过”还是“未校验（接口没给哈希）”。
                        Report(progress, job, JobState.Completed, res.Message);
                    else if (linked.IsCancellationRequested)
                        Report(progress, job, JobState.Cancelled, res.Message);
                    else
                        Report(progress, job, JobState.Failed, res.Message);
                }
            }
            finally
            {
                // 先还连接额度，再放并发槽：下一个任务一进来就能拿到刚释放的额度。
                // 全局额度也必须还 —— 漏一份就是永久泄漏，后面的任务会慢慢排死。
                if (leasedGlobal > 0 && glease != null)
                    glease.Release(leasedGlobal);
                if (leased > 0)
                    LeaseOf(job.PanKind).Release(leased);
                // 本网盘在跑数要在额度归还之后再减，否则新任务按「少一个」算份额、拿到过大的 want 却抢不到额度（日志对不上）。
                if (panEntered)
                    LeavePan(job.PanKind);
                // 退出本盘的「在跑任务数」。同样放在额度归还之后。
                if (diskEntered)
                    LeaveDisk(job.Dest);
                // 下载结束（含成功/失败/取消/异常）必然走到这里，
                // 立即释放目标路径，供"删除后重下"继续。
                if (owned)
                {
                    // 只移除**自己那份**：占位可能已被「删除后重下」的新任务接手，
                    // 无脑按 key 删会把新任务的锁删掉，互斥随即失效。
                    DownloadJob held;
                    if (_activeDests.TryGetValue(destKey, out held) && ReferenceEquals(held, job))
                    {
                        DownloadJob _;
                        _activeDests.TryRemove(destKey, out _);
                    }
                }
                // 服务实例必须摘掉，否则续传/重下时 UI 会拿到已完成的旧实例
                {
                    DownloadService dead;
                    _activeServices.TryRemove(destKey, out dead);
                }
                sem.Release();
            }
        }

        /// <summary>
        /// 判断这次失败值不值得自动重试。
        /// <para>
        /// 判据基于引擎给的人话 Message（<c>FusionDownloader.DescribeFailure</c> 的产物）。
        /// 只有「换条连接/换个时机就可能好」的失败才重试：网络类、直链类、超时类。
        /// 内容校验不符、磁盘满、没权限、文件在服务器上已不存在 —— 重试纯粹浪费用户时间。
        /// </para>
        /// <para>
        /// 这是**兜底**，不是主路径：真正的韧性在引擎内部（连接断开已纳入重试判据、
        /// 停滞分片熔断转暂停）。这里只处理「整个任务级失败」的最后一道网。
        /// </para>
        /// </summary>
        /// <summary>
        /// 这次失败值不值得自动重试。
        /// <para>
        /// 🚨 2026-11-14：判据已统一到 <see cref="GeZi.Core.Support.RetryPolicy.IsRetryableFailure"/>，
        /// 自检可以直接断言，也避免与 Fusion 那边各留一份慢慢漂移。
        /// </para>
        /// </summary>
        private static bool IsRetryableFailure(string message)
        {
            return GeZi.Core.Support.RetryPolicy.IsRetryableFailure(message);
        }


        private static void Report(IProgress<JobUpdate> progress, DownloadJob job, JobState state, string error = "")
        {
            progress?.Report(new JobUpdate { Job = job, State = state, Error = error });
        }

        private sealed class JobProgressAdapter : IProgress<DownloadProgress>
        {
            /// <summary>进度帧的合并窗口（毫秒）。10 帧/秒对界面已经完全够用。</summary>
            /// <remarks>
            /// 🚨 2026-11-22：引擎每读一个 64KB 就抛一次进度，25 MB/s 下是每秒 400 帧、
            /// 多任务叠加轻松破千。原来这里原样转给 <see cref="IProgress{T}"/>，
            /// 而这个 <c>Progress&lt;JobUpdate&gt;</c> 会逐帧 Dispatcher 投递到 UI 线程，
            /// 每一帧还要走 <c>FindTaskRow</c> + 十几次属性变更 —— 用户实测
            /// 「下载时整个窗口点不动、CPU 80%」（issue #31/#32）就是这个原因。
            /// 同文件里 diagnostics 那条路反而有 2 秒节流，UI 这条当初漏了。
            /// </remarks>
            private const int ReportIntervalMs = 100;

            private readonly DownloadJob _job;
            private readonly IProgress<JobUpdate> _outer;

            private long _lastReportTicks;
            private string _lastPhase;
            private long _lastTotal;

            public JobProgressAdapter(DownloadJob job, IProgress<JobUpdate> outer)
            {
                _job = job;
                _outer = outer;
            }

            public void Report(DownloadProgress value)
            {
                if (value == null)
                {
                    return;
                }

                // 这两类帧必须原样透传，合并会毁掉既有修复：① 阶段变化（「正在合并分片」是保活唯一兜底信号，吞掉会在合并期间释放保活、电脑睡过去）；
                // ② 总长从 0 变正（OnJobUpdate 靠这一刻落盘 Size，吞掉就是「重启后大小未知」）。已下字节不必单独透传：合并窗口 10 帧/秒，Done 会被带出去。
                bool mustPass = !string.Equals(value.Phase ?? "", _lastPhase ?? "", StringComparison.Ordinal)
                    || (_lastTotal <= 0 && value.Total > 0);

                long now = Environment.TickCount;
                if (!mustPass && now - _lastReportTicks < ReportIntervalMs)
                {
                    return;
                }

                _lastPhase = value.Phase;
                _lastTotal = value.Total;
                _lastReportTicks = now;

                _outer?.Report(new JobUpdate { Job = _job, State = JobState.Downloading, Progress = value });
            }
        }
    }
}
