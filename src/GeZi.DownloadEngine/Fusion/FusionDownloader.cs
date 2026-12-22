// GeZi 鸽子下载器 — 多网盘下载器
// Copyright (C) 2026  GeZi contributors
//
// 本程序是自由软件：你可以再分发和/或修改它，依据 GNU Affero 通用公共许可证
// 第 3 版（或更新版本）的条款，由自由软件基金会发布。
// 本程序基于「希望它有用」的目的分发，但不提供任何担保。
// 详见 <https://www.gnu.org/licenses/>。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Planning;
using GeZi.DownloadEngine.Resume;
using GeZi.DownloadEngine.Storage;
using GeZi.DownloadEngine.Transport;
using GeZi.DownloadEngine.Validation;

namespace GeZi.DownloadEngine
{
    /// <summary>
    /// 融合引擎入口 —— 用 bezzad 的调度框架 + 我们自己的四个零件跑一个下载任务。
    ///
    /// <para>
    /// 为什么要有这个类：主窗口原本直接实例化自研引擎，调度与写盘揉在一个类里。
    /// 融合引擎（<see cref="Framework.DownloadService"/>）复用 bezzad 的框架层，
    /// 但把分片规划、传输通道、落盘策略、内容校验全部换成我们自己的实现：
    /// </para>
    /// <list type="bullet">
    /// <item><see cref="AdaptiveChunkPlanner"/> —— 我们的 4096 片 + 头部变长分片算法</item>
    /// <item><see cref="OpenSslChunkTransport"/> —— UC 的 CDN 按 TLS 指纹拦 SChannel，必须走 OpenSSL 桥</item>
    /// <item><see cref="SequentialFileStorage"/> / <see cref="SharedFileStorage"/> —— 可切换落盘</item>
    /// <item><see cref="IfRangeValidator"/> —— If-Range + Content-Range + 哈希三级校验</item>
    /// </list>
    /// </summary>
    public static class FusionDownloader
    {
        /// <summary>
        /// h2 通道下的慢速绝对下限（字节/秒）。
        /// <para>
        /// 为什么 h2 不能用 h1 的 12KB/s：
        /// h1 的一条 TCP 只承载一个分片，所以「单流速率」就等于「连接吞吐」，
        /// 12KB/s 是一条连接好坏的合理分界线；
        /// h2 的一条 TCP 承载几十条流，单流速率 = 连接吞吐 ÷ 流数。
        /// 512 路分片摊在 8 条连接上、总速 5MB/s 时，单流只有 10KB/s ——
        /// 这恰恰说明连接跑得很满，但 12KB/s 的尺子会把它判成「慢」。
        /// </para>
        /// <para>
        /// 实测（2026-11-21，用户 3.74GB 文件 4088 分片）：
        /// 日志「分片慢速：488/512 · 阈值 12.0 KB/s」——512 个分片里 488 个被判慢，
        /// 于是不停抢占重发，瞬时流数冲破服务端每连接 128 条的上限，
        /// 服务端 GOAWAY 关连接，整条连接上的分片同时失败。
        /// </para>
        /// <para>
        /// 降到 2KB/s 后，判慢由「同时在飞分片速率中位数 × DynamicSlowRatio」主导：
        /// 全员 10KB/s → 阈值 5KB/s → 全员合格；真掉队的（远低于同伴）照样被抓。
        /// </para>
        /// </summary>
        private const long H2SlowFloorBps = 2L * 1024;

        /// <summary>未指定线程数时的默认并发。迅雷 CDN 单 IP 超过 16 并发会大量 503（实测）。</summary>
        public const int DefaultThreads = 16;

        /// <summary>
        /// 跑一个下载任务。由 <see cref="Scheduling.DownloadScheduler"/> 调用。
        /// </summary>
        /// <param name="job">任务描述（URL / 目标路径 / Cookie / UA / Referer / Origin / 哈希）。</param>
        /// <param name="threads">并发数；0 表示用 <see cref="DefaultThreads"/>。</param>
        /// <param name="progress">进度回调。</param>
        /// <param name="cancel">取消令牌。</param>
        /// <param name="pause">暂停令牌。</param>
        /// <param name="storageMode">落盘策略。</param>
        /// <param name="sequentialWindowBytes">顺序落盘的重排窗口；0 = 默认 32 MB。</param>
        /// <param name="expectedMd5">期望 MD5（取链接口有就给）。</param>
        /// <param name="expectedSha1">期望 SHA-1。</param>
        /// <param name="expectedSha256">期望 SHA-256。</param>
        /// <param name="log">诊断日志（可为 null）。</param>
        /// <param name="onServiceReady">
        /// 服务实例创建后回调一次，调用方可借它调用 <see cref="DownloadService.SetPriorityWindow"/>
        /// 实现「边下边看」的播放优先级。回调在下载开始前、同一线程上同步执行。
        /// </param>
        /// <param name="diagnostics">
        /// 结构化诊断快照（约每 2 秒一次），驱动任务行的「连接车道」。
        /// <para>这里没有独立诊断线程主动上报；
        /// 融合引擎没有，所以这里借 bezzad 的进度事件节流上报 ——
        /// <c>ActiveChunks</c>（= <c>ParallelCount - 信号量剩余</c>）就是活跃连接数，
        /// 正好是车道要的那个值。不传则完全不上报，行为与之前一致。</para>
        /// </param>
        public static async Task<DownloadResult> DownloadAsync(
            DownloadJob job,
            int threads,
            IProgress<DownloadProgress> progress,
            CancellationToken cancel,
            PauseToken pause,
            StorageMode storageMode = StorageMode.Shared,
            long sequentialWindowBytes = 0,
            string expectedMd5 = null,
            string expectedSha1 = null,
            string expectedSha256 = null,
            Action<string> log = null,
            Action<DownloadService> onServiceReady = null,
            Action<DiagnosticsSnapshot> diagnostics = null)
        {
            if (job == null)
            {
                return new DownloadResult { Ok = false, Message = "任务为空" };
            }

            if (string.IsNullOrWhiteSpace(job.Url))
            {
                return new DownloadResult { Ok = false, Message = "下载地址为空" };
            }

            if (string.IsNullOrWhiteSpace(job.Dest))
            {
                return new DownloadResult { Ok = false, Message = "目标路径为空" };
            }

            // 2026-12-03：开跑查链龄，久排换新链免 401/403；须前置 PreflightProbe
            string agedUrl = await RefreshAgedLinkAsync(job, cancel, log).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(agedUrl))
            {
                job.Url = agedUrl;
            }

            // 预检 DNS：256 连接同步，抖动 1 秒全灭、异常上界面⇒改多等几百毫秒（PreflightProbe）
            string preflight = await PreflightProbe
                .CheckAsync(job.Url, cancel, log)
                .ConfigureAwait(false);
            if (preflight != null)
            {
                if (log != null)
                {
                    log("下载前预检失败：" + preflight);
                }
                return new DownloadResult { Ok = false, Message = preflight };
            }

            int eff = threads > 0 ? threads : DefaultThreads;
            if (eff > ChunkSplitter.MaxRealConcurrency)
            {
                eff = ChunkSplitter.MaxRealConcurrency;
            }
            if (eff < 1)
            {
                eff = 1;
            }

            // 直链自愈（2026-10-28）：签名直链，夸克/UC TTL 300 秒；9.5GB 26MB/s 必过期
            // 老引擎有（SegmentedDownloader.Download.cs:97-123），融合缺⇒下到一半「直链失效」。
            // 法：401/403/412→LinkRefresher 重取；FileResumeStore.cs:49-52 续传（LoadResumeAsync）；上限 ComputeMaxLinkRefreshes。
            int maxRefreshes = MaxLinkRefreshes;
            bool maxRefreshesSized = false;
            int refreshes = 0;
            int quickFailStreak = 0;
            // 停滞换链单列：一次 6 分钟，不与 4xx 共用 400 次，免干等小时。
            bool stallRefreshUsed = false;
            string currentUrl = job.Url;
            long expectedTotal = 0;
            Exception finalFailure = null;
            bool wasCancelled = false;
            var sw = Stopwatch.StartNew();

            // ---- 降速自愈 ----
            // 2026-11-21：开局 10 秒 18~19 MB/s，后落 4~8；降速回 206，不走 401/403/412。
            // 法：低于峰值半且 30 秒无起色⇒断当轮、重取续传；限流三重：冷却 5 分钟、3 次、只降速。
            int selfHealCount = 0;
            int selfHealNeeded = 0;
            // 跨轮全局峰值只增不减，判本轮有无希望。
            // 原 5 分钟冷却太钝；改看：①开局仍近全局峰值 ②现速<本轮峰值 40% 且续 6 秒。
            double globalPeakBps = 0;

            // ---- 直链池（轮换）：2026-11-21 实测新链突发窗口 20~40 秒（40.55 MB/s 20 秒落 4.15）；夸克 23018 按取链频率风控⇒取链/换链解耦：取 N 条入池轮换，取链降 1/N。
            // 2026-11-22 单向消费（三条轮用、用完重取）。15:27~15:31 七次换链皆池内复用，均速 7.2/4.1/4.3/3.7/4.6 未过 5 MB/s；同日新链 16.11⇒快的是新签发链。
            // 同时只跑一链：三链峰值 16.7<单链 20.95。
            var linkPool = new System.Collections.Generic.List<string>();
            int linkPoolCursor = 0;
            // 取链与重建同动这两字段⇒加锁互斥。
            var linkPoolGate = new object();
            if (job.AlternateUrls != null)
            {
                foreach (string u in job.AlternateUrls)
                {
                    if (!string.IsNullOrEmpty(u)) linkPool.Add(u);
                }
            }
            if (linkPool.Count > 0)
            {
                currentUrl = linkPool[0];
                linkPoolCursor = 1;
                // 清多链：轮换只跑一链，否则分片按模摊 N 链、同耗一窗。
                job.AlternateUrls = null;
            }

            /// <summary>池里还剩几条没消费（日志用）。</summary>
            int PoolLeft()
            {
                lock (linkPoolGate) return Math.Max(0, linkPool.Count - linkPoolCursor);
            }

            // 换链后采样窗口：跳前 5 秒（重连初速冲高，计入平均则永判有效，15:13 连环换链之因）。
            string sampleUrl = currentUrl;
            long sampleStartTicks = Environment.TickCount;
            double sampleSumBps = 0;
            int sampleCount = 0;
            const long SampleSkipMs = 5000;

            // 取下一条链：池内轮换，池空才打接口。
            async System.Threading.Tasks.Task<(string Url, bool FromPool)> ResolveNextLinkAsync()
            {
                lock (linkPoolGate)
                {
                    while (linkPoolCursor < linkPool.Count)
                    {
                        string pooled = linkPool[linkPoolCursor];
                        linkPoolCursor++;
                        if (!string.IsNullOrEmpty(pooled)
                            && !string.Equals(pooled, currentUrl, StringComparison.Ordinal))
                        {
                            return (pooled, true);
                        }
                    }
                }

                // 池空再取 N 条（降 1/N）。
                if (job.AlternateUrlsRefresher != null)
                {
                    try
                    {
                        System.Collections.Generic.IList<string> fresh =
                            await job.AlternateUrlsRefresher(cancel).ConfigureAwait(false);
                        if (fresh != null && fresh.Count > 0)
                        {
                            lock (linkPoolGate)
                            {
                                linkPool.Clear();
                                foreach (string u in fresh)
                                {
                                    if (!string.IsNullOrEmpty(u)) linkPool.Add(u);
                                }
                                linkPoolCursor = 0;
                                while (linkPoolCursor < linkPool.Count)
                                {
                                    string pooled = linkPool[linkPoolCursor];
                                    linkPoolCursor++;
                                    if (!string.IsNullOrEmpty(pooled)
                                        && !string.Equals(pooled, currentUrl, StringComparison.Ordinal))
                                    {
                                        return (pooled, true);
                                    }
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { log?.Invoke("降速自愈重取多链失败：" + ex.Message); }
                }

                if (job.LinkRefresher != null)
                {
                    try
                    {
                        string one = await job.LinkRefresher(cancel).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(one))
                        {
                            lock (linkPoolGate) linkPool.Add(one);
                            return (one, false);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { log?.Invoke("降速自愈重新取链失败：" + ex.Message); }
                }

                return (null, false);
            }

            // 分链速度：计数跨轮存活，每 2 秒差分随进度报 UI。
            int linkSlots = 0;
            if (job.AlternateUrls != null && job.AlternateUrls.Count > 1)
                linkSlots = job.AlternateUrls.Count;
            var linkCounter = linkSlots > 0 ? new LinkByteCounter() : null;
            var linkPrevBytes = new long[LinkByteCounter.MaxLinks];
            var linkSpeeds = new double[LinkByteCounter.MaxLinks];
            long linkPrevTicks = 0;

            // 取链连败数：多则拉窗免空转。
            int healFailStreak = 0;
            // 连续「换链后仍不到 9 MB/s」次数：拉窗，免死配额无限重连。
            int healFutileStreak = 0;
            // 2026-11-22：限速期 5 分钟一试、无提速再 5 分钟；冷却内只记，到点真换一次。
            DateTime nextHealAllowedUtc = DateTime.MinValue;

            // 上轮包释放。2026-11-22：Service.Dispose() 不清 Storage（AbstractDownloadService.Clear）攥着 FileStream；
            // 掉线重试各留句柄，FileStream.Finalize→FlushWrite 抛「卷被外部更改」⇒直杀
            DownloadPackage pendingPackage = null;

            while (true)
            {
                DisposePackageQuietly(pendingPackage);
                pendingPackage = null;

                Exception failure = null;
                bool cancelled = false;

                // 存活时长，辨 TTL 到期/一刷即挂
                var attemptSw = Stopwatch.StartNew();

                DownloadConfiguration options = BuildOptions(
                    job, eff, storageMode, sequentialWindowBytes, expectedMd5, expectedSha1, expectedSha256,
                    linkCounter);

                // 每轮重算峰值：比上轮必误判
                double peakBps = 0;
                // 平滑峰值单记：换链渐爬，爬升期平滑≪瞬时，以瞬时作证必误判。
                double peakSmoothBps = 0;
                int lowStreak = 0;
                long lastEvalTicks = 0;
                long roundStartTicks = Environment.TickCount;

                // 2026-11-22：夸克多链同 CDN、UC/阿里按 IP 限速⇒换链空转（30→4.4）；唯迅雷跨节点
                // 2026-12-13：关「链接池换链加速」则自愈同关（DownloadJob.EnableSpeedHeal）。
                GeZi.Core.Support.SlowHealAction healAction =
                    GeZi.Core.Support.PanHealPolicy.ActionFor(job.PanKind, job.EnableSpeedHeal);

                var service = new DownloadService(options);
                if (onServiceReady != null)
                {
                    // 交实例⇒UI 调播放优先级。
                    try { onServiceReady(service); }
                    catch { /* 回调异常不能影响下载本身 */ }
                }
                if (log != null)
                {
                    // 框架分级日志接回调：续传/校验/抢占等静默分支靠它可查。
                    service.AddLogger(new ActionLogger(log));

                    // h2 在途上限升降同报，否则 4MB/s 不回升
                    if (job.UseH2) H2ChunkTransport.Log = log;
                }

                service.DownloadFileCompleted += (sender, e) =>
                {
                    if (e == null)
                    {
                        return;
                    }
                    if (e.Error != null)
                    {
                        failure = e.Error;
                    }
                    if (e.Cancelled)
                    {
                        cancelled = true;
                    }
                };

            if (progress != null || diagnostics != null)
            {
                // 节流：分片完成即报（256 并发），车道需 2 秒粒度。
                var diagClock = Stopwatch.StartNew();
                int workerCount = options.ParallelCount;
                // 上次上报 ms，初值大负⇒首事件即报；数十毫秒小文件，等 2 秒快照 0
                long lastDiagMs = long.MinValue / 2;
                service.DownloadProgressChanged += (sender, e) =>
                {
                    if (e == null)
                    {
                        return;
                    }
                    // 采样 10 秒一评，连 3 次低于峰值半才动。
                    try
                    {
                        double bpsNow = e.BytesPerSecondSpeed;
                        // 判定用平滑（日志同）：瞬时判则「日志 11.9 MB/s 却换链」。
                        double smoothNow = e.DisplaySpeed > 0 ? e.DisplaySpeed : bpsNow;
                        if (bpsNow > peakBps) peakBps = bpsNow;
                        if (smoothNow > peakSmoothBps) peakSmoothBps = smoothNow;
                        if (bpsNow > globalPeakBps) globalPeakBps = bpsNow;

                        // 2 秒×3=6 秒确认
                        long nowTicks = Environment.TickCount;
                        if (nowTicks - lastEvalTicks >= 2000)
                        {
                            lastEvalTicks = nowTicks;

                            // 分链 2 秒差分
                            if (linkCounter != null)
                            {
                                if (linkPrevTicks > 0)
                                {
                                    double secs = (nowTicks - linkPrevTicks) / 1000.0;
                                    if (secs >= 0.25)
                                    {
                                        var snap = new long[LinkByteCounter.MaxLinks];
                                        linkCounter.Sample(snap);
                                        for (int i = 0; i < linkSpeeds.Length; i++)
                                            linkSpeeds[i] = Math.Max(0.0, (snap[i] - linkPrevBytes[i]) / secs);
                                        Array.Copy(snap, linkPrevBytes, snap.Length);
                                        linkPrevTicks = nowTicks;
                                    }
                                }
                                else
                                {
                                    linkCounter.Sample(linkPrevBytes);
                                    linkPrevTicks = nowTicks;
                                }
                            }

                            // 跳前 5 秒，累平滑速，换链结均值
                            if (!string.IsNullOrEmpty(sampleUrl)
                                && nowTicks - sampleStartTicks > SampleSkipMs)
                            {
                                sampleSumBps += smoothNow;
                                sampleCount++;
                            }

                            // 判据一：平滑速跌破 5 MB/s。2026-11-21 由 9 降 5：高速 12~18，完蛋 2~4，4~9 半速仍跑；换链代价（归零 3~5 秒，14 次空转吃 8% 时长）⇒半速不触发。
                            // 仅本轮平滑峰值摸到 5 兆后启用（换链从 0 爬，判则无限换链卡死）；2026-11-22 分线：迅雷 16 路 0.6~1.5、阿里 2.5，5 永不触发。
                            double AbsoluteFloorBps = GeZi.Core.Support.PanHealPolicy.FloorBpsFor(job.PanKind);
                            // 2026-11-22 三：资格用全局峰值——本轮峰值每换链清零，未爬过线即永不判、卡死；全局存活，不自锁。
                            bool absArmed = globalPeakBps >= AbsoluteFloorBps;
                            bool lowAbs = absArmed && smoothNow < AbsoluteFloorBps;

                            // 判据二：瞬时<本轮峰值 30%。2026-11-21 由 40% 降 30%：峰值 16.6 时 40%=6.64>5，抢先触发；30% 线 4.98 与 5 一致；峰值 27 时 8.1。
                            bool lowRel = peakBps > 0 && bpsNow < peakBps * 0.3;

                            // 爬升豁免：换链后 12 秒不判（连接新建、分片排队）。
                            bool inRampUp = (nowTicks - roundStartTicks) < 12000;

                            bool low = !inRampUp && (lowAbs || lowRel);
                            lowStreak = low ? lowStreak + 1 : 0;

                            // 有无希望：平滑峰值须摸过 9 兆（曾瞬时 14/平滑 8）；不比全局峰值（历史 40→0.6 门槛），要本轮掉速即换。
                            bool worthHealing = globalPeakBps >= AbsoluteFloorBps;

                            // 换链不限次（2026-11-21）；连败或连续不到 9 兆则拉窗。
                            int neededStreak = 3;
                            if (healFailStreak >= 3 || healFutileStreak >= 3) neededStreak = 15;
                            else if (healFutileStreak >= 1) neededStreak = 8;

                            bool healCooledDown = DateTime.UtcNow >= nextHealAllowedUtc;
                            if (lowStreak >= neededStreak
                                && worthHealing
                                && healCooledDown
                                && Interlocked.CompareExchange(ref selfHealNeeded, 1, 0) == 0)
                            {
                                if (healAction == GeZi.Core.Support.SlowHealAction.None)
                                {
                                    // 无效：只记不动，等配额自回；[诊断]进 GeZi.log。
                                    log?.Invoke("[诊断] 降速观察：" + string.Format(
                                        "平滑 {0:0.0} MB/s（本轮峰值 {1:0.0}）持续 {2:0} 秒，{3}，"
                                        + "不做换链，继续等待服务端配额。",
                                        smoothNow / 1048576.0, peakSmoothBps / 1048576.0, neededStreak * 2,
                                        GeZi.Core.Support.PanHealPolicy.ReasonFor(job.PanKind)));
                                    lowStreak = 0;
                                    Interlocked.Exchange(ref selfHealNeeded, 0);
                                }
                                else
                                {
                                log?.Invoke(string.Format(
                                    "降速自愈：{0}，平滑 {1:0.0} MB/s（本轮峰值 {2:0.0}，全局 {3:0.0}），"
                                    + "持续 {4:0} 秒，热切换直链（第 {5} 次，不限次数）…",
                                    lowAbs
                                        ? ("跌破 " + (AbsoluteFloorBps / 1048576.0).ToString("0.0") + " MB/s")
                                        : "跌破本轮峰值 40%",
                                    smoothNow / 1048576.0, peakBps / 1048576.0, globalPeakBps / 1048576.0,
                                    neededStreak * 2, selfHealCount + 1));

                                // 2026-11-22 换链不再断本轮。原 CancelAsync 判死 DownloadService、外层 new，四层代价并发：
                                // 16 路同断、速度计归 0、活跃连接 0、roundStartTicks 重置（12 秒豁免全废）；日志「13:38:58→0 B/s→13:39:11 回 2%」即断崖。
                                // 现异步取链：HotSwitchLink 只改后续请求（Request.Redirect）。
                                var healService = service;
                                int healAttempt = selfHealCount + 1;
                                _ = System.Threading.Tasks.Task.Run(async () =>
                                {
                                    try
                                    {
                                        var picked = await ResolveNextLinkAsync().ConfigureAwait(false);
                                        string healed = picked.Url;
                                        bool fromPool = picked.FromPool;

                                        // 同主机只记不拦：再叠跳过滤则冷却到点亦被吞，永不真换。
                                        string newHost = HostOf(healed);
                                        bool sameHost = !string.IsNullOrEmpty(newHost)
                                            && string.Equals(newHost, HostOf(currentUrl), StringComparison.OrdinalIgnoreCase);

                                        if (!string.IsNullOrEmpty(healed) && healService.HotSwitchLink(healed))
                                        {
                                            // 2026-11-22 四：结算上条链用平均非峰值（初速冲高 12.18/16.11，峰值恒判有效⇒6 秒连环换，15:13 连换 7 次）。
                                            double linkAvgBps = sampleCount > 0 ? sampleSumBps / sampleCount : 0;

                                            currentUrl = healed;
                                            sampleUrl = healed;
                                            sampleStartTicks = Environment.TickCount;
                                            sampleSumBps = 0;
                                            sampleCount = 0;
                                            Interlocked.Increment(ref selfHealCount);

                                            // 2026-11-22 修「热切换后永卡低速」：原清零 peakSmoothBps，而自愈前提 worthHealing = peakSmoothBps >= 掉速线⇒新速仅 4.4 MB/s、永不自愈。
                                            // 热切换不重建、旧峰值仍可比⇒不清零。2026-11-22 三：「连接全换新」——分批 8×8=64 秒>6 秒连击判定，速 3.7~5.2，
                                            // 而 512 新连接 11 秒达 28.10 MB/s⇒改回一次性全断（分片断流；低谷由 TaskItem 平滑）。
                                            int reconnect = healService.RequestReconnectUnfinished();

                                            roundStartTicks = Environment.TickCount;
                                            // 峰值清零：新链从 0 算，peakBeforeReset 判有效；门槛改 globalPeakBps。
                                            peakBps = 0;
                                            peakSmoothBps = 0;
                                            lowStreak = 0;
                                            lastEvalTicks = 0;
                                            if (linkAvgBps >= AbsoluteFloorBps)
                                            {
                                                // 有效：隔 60 秒再议，否则清零后 6 秒再触（三分钟 12 次）。
                                                healFutileStreak = 0;
                                                nextHealAllowedUtc = DateTime.UtcNow.AddSeconds(MinHealIntervalSeconds);
                                            }
                                            else
                                            {
                                                healFutileStreak++;
                                                // 5 分钟一试；2026-12-10 退避 300→600→1200→1800。
                                                int backoff = LimitCooldownSeconds;
                                                int steps = healFutileStreak - 1;
                                                if (steps > 2) steps = 2;
                                                for (int i = 0; i < steps; i++) backoff *= 2;
                                                if (backoff > MaxLimitCooldownSeconds) backoff = MaxLimitCooldownSeconds;
                                                nextHealAllowedUtc = DateTime.UtcNow.AddSeconds(backoff);
                                                log?.Invoke("[诊断] 确认限速期：上一条均速 "
                                                    + (linkAvgBps / 1048576.0).ToString("0.0")
                                                    + " MB/s 没回到 " + (AbsoluteFloorBps / 1048576.0).ToString("0.0")
                                                    + " MB/s，" + (LimitCooldownSeconds / 60) + " 分钟后再试一次换链"
                                                    + (sameHost ? "（新链与当前链同一主机）" : "") + "。");
                                            }
                                            healFailStreak = 0;
                                            Interlocked.Exchange(ref selfHealNeeded, 0);

                                            log?.Invoke(string.Format(
                                                "降速自愈：{0}，{1} 个分片同时断流、用新链重连"
                                                + "（第 {2} 次；上一条均速 {3:0.0} MB/s；池内 {4} 条）",
                                                fromPool ? "已切池内下一条直链" : "已换新直链",
                                                reconnect, healAttempt, linkAvgBps / 1048576.0,
                                                PoolLeft()));
                                            if (sameHost)
                                            {
                                                log?.Invoke("[诊断] 新链与当前链同一主机（" + newHost
                                                    + "），服务端按 IP 限的总量换签名绕不过去。");
                                            }
                                        }
                                        else
                                        {
                                            // 无链⇒整轮重建（有退避）。
                                            log?.Invoke("降速自愈：没拿到新直链，退回重建本轮。");
                                            try { healService.CancelAsync(); } catch { /* 取不到新链就退回整轮重建：取消辅助服务时的回调异常不能改变这个决定。 */ }
                                        }
                                    }
                                    catch
                                    {
                                        try { healService.CancelAsync(); } catch { /* 降速自愈本身失败时同样退回重建，取消辅助服务再抛一次只会盖住原错误。 */ }
                                    }
                                });
                                }
                            }
                        }
                    }
                    catch
                    {
                        // 采样无碍
                    }

                    if (progress != null)
                    {
                        try
                        {
                            progress.Report(new DownloadProgress
                            {
                                Done = e.ReceivedBytesSize,
                                Total = e.TotalBytesToReceive,
                                Speed = e.BytesPerSecondSpeed,
                                // 2026-11-07 显示平滑，调度 Speed
                                DisplaySpeed = e.DisplaySpeed > 0 ? e.DisplaySpeed : e.BytesPerSecondSpeed,
                                // 校验期无流量⇒速度 0；带 Phase 显「正在校验…」。
                                Phase = e.Phase,
                                // 分链明细（单链 null）
                                LinkSpeeds = linkCounter != null ? (double[])linkSpeeds.Clone() : null,
                                LinkCount = linkSlots,
                            });
                        }
                        catch
                        {
                            // 异常勿碍下载
                        }
                    }
                    if (diagnostics != null)
                    {
                        long nowMs = diagClock.ElapsedMilliseconds;
                        if (nowMs - lastDiagMs < 2000)
                        {
                            return;
                        }
                        lastDiagMs = nowMs;
                        try
                        {
                            diagnostics(new DiagnosticsSnapshot
                            {
                                Name = Path.GetFileName(job.Dest),
                                Dest = job.Dest,
                                Speed = e.BytesPerSecondSpeed,
                                ActiveConnections = e.ActiveChunks,
                                WorkerCount = workerCount,
                                DoneBytes = e.ReceivedBytesSize,
                                TotalBytes = e.TotalBytesToReceive,
                                MergeMode = false,
                                Timestamp = DateTime.Now,
                            });
                        }
                        catch
                        {
                            // 上报无碍
                        }
                    }
                };
            }

            // 取消→CancelAsync；Dispose，否则 DownloadService 被令牌长持
            CancellationTokenRegistration cancelReg = default(CancellationTokenRegistration);
            if (cancel.CanBeCanceled)
            {
                cancelReg = cancel.Register(() =>
                {
                    try
                    {
                        service.CancelAsync();
                    }
                    catch
                    {
                        // 已结束时 CancelAsync 可能抛，忽略。
                    }
                });
            }

            // 暂停→轮询 PauseToken 映射 Pause/Resume（无事件，100ms 可忽略）。
            var pauseWatchCts = new CancellationTokenSource();
            Task pauseWatch = WatchPauseAsync(service, pause, pauseWatchCts.Token);

                var package = new DownloadPackage { FileName = job.Dest };
                pendingPackage = package;
                try
                {
                    await service.DownloadFileTaskAsync(package, currentUrl, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    if (failure == null)
                    {
                        failure = ex;
                    }
                }
                finally
                {
                    try
                    {
                        pauseWatchCts.Cancel();
                    }
                    catch
                    {
                        // 略
                    }
                    try
                    {
                        await pauseWatch.ConfigureAwait(false);
                    }
                    catch
                    {
                        // 属正常
                    }
                    cancelReg.Dispose();
                    try
                    {
                        service.Dispose();
                    }
                    catch
                    {
                        // 略
                    }
                    pauseWatchCts.Dispose();
                }

                if (cancel.IsCancellationRequested)
                {
                    wasCancelled = true;
                    break;
                }

                // 自愈中断：非用户取消，续跑。
                if (Interlocked.Exchange(ref selfHealNeeded, 0) == 1)
                {
                    selfHealCount++;

                    // 2026-11-22：与热切换同套取链。
                    var pickedOuter = await ResolveNextLinkAsync().ConfigureAwait(false);
                    string healed = pickedOuter.Url;
                    bool fromPool = pickedOuter.FromPool;

                    if (!string.IsNullOrEmpty(healed))
                    {
                        currentUrl = healed;
                        // 轮换恒单链：清多链，免按模摊 N 链烧一窗。
                        job.AlternateUrls = null;
                        cancelled = false;
                        healFailStreak = 0;
                        // 换链前平滑峰值摸过 5 兆⇒有效清零，否则退避。
                        // ⚠️5 须同 AbsoluteFloorBps：用 9 判则误判、neededStreak 8/15。
                        if (peakSmoothBps >= 5.0 * 1024 * 1024) healFutileStreak = 0;
                        else healFutileStreak++;
                        log?.Invoke(string.Format(
                            "降速自愈：{0}，继续续传（第 {1} 次，不限次数；池内 {2} 条）",
                            fromPool ? "已切池内下一条直链" : "已换新直链",
                            selfHealCount,
                            PoolLeft()));
                        continue;
                    }

                    // 无链 3 次⇒窗 6→30 秒
                    healFailStreak++;
                    log?.Invoke("降速自愈：没拿到新直链，保持原链继续。");
                    cancelled = false;
                }

                if (cancelled)
                {
                    wasCancelled = true;
                    break;
                }

                if (failure == null)
                {
                    // 「200+错误页」：过期链回 200 加几十字节，框架当正常下完、唯长度可辨⇒必重取链。
                    // 2026-12-22（issue #56）：瞬时读不到长度（句柄未释放/杀软扫描）重试几次，
                    // 不能把一次 -1 当成「文件不存在」触发整份重下。
                    long actualLen = TryFileLengthStable(job.Dest);
                    // 2026-11-06（S0）：收尾记应有/实长，纯日志零行为，判定未动。
                    if (log != null && package.TotalFileSize > 0)
                    {
                        log(string.Format(
                            "收尾长度核对：应有 {0} 字节，实际 {1} 字节{2}",
                            package.TotalFileSize, actualLen,
                            actualLen < 0 ? "（读不到长度）"
                            : actualLen == package.TotalFileSize ? "（一致）" : "（不一致，走长度硬校验）"));
                    }
                    // 2026-12-04（T45）：共写无合并、预分配令长度首秒即总长⇒长度核对失明（漏写仍相等）
                    // 加写入区间并集审计，只记不判：账本证「接受」非「落盘」，误判即无限重下
                    if (log != null && package.TotalFileSize > 0)
                    {
                        try
                        {
                            CompletionAuditResult audit = null;
                            var sharedStorage = package.Storage as SharedFileStorage;
                            if (sharedStorage != null)
                            {
                                audit = sharedStorage.BuildCompletionAudit(package.TotalFileSize);
                            }
                            else
                            {
                                var seqStorage = package.Storage as SequentialFileStorage;
                                if (seqStorage != null)
                                {
                                    audit = seqStorage.BuildCompletionAudit(package.TotalFileSize);
                                }
                            }
                            if (audit != null && !audit.IsComplete)
                            {
                                log("落盘覆盖审计（不判失败）：" + audit.Reason);
                            }
                        }
                        catch (Exception ex)
                        {
                            log("落盘覆盖审计失败（不影响结果）：" + ex.Message);
                        }
                    }
                    // 2026-12-03 -1=不存在（TryFileLength）；`actualLen >= 0` 把 -1 当成功
                    if (package.TotalFileSize > 0 && actualLen < 0)
                    {
                        failure = new LinkLengthMismatchException(
                            "下载完成但目标文件不存在（可能被移动/删除，或磁盘已离线）。");
                    }
                    else if (package.TotalFileSize > 0 && actualLen != package.TotalFileSize)
                    {
                        failure = new LinkLengthMismatchException(string.Format(
                            "下载完成但长度不符（期望 {0} 字节，实际 {1} 字节），疑似直链已过期返回了错误页。",
                            package.TotalFileSize, actualLen));
                    }
                    // 2026-12-22（issue #44）：直链长度明显小于网盘列表大小 → 多半是预览流/截断内容，
                    // 不能静默当「100% 完成」。
                    else if (job.ExpectedSize > 0 && package.TotalFileSize > 0
                        && package.TotalFileSize < job.ExpectedSize
                        && job.ExpectedSize - package.TotalFileSize > 1024 * 1024)
                    {
                        failure = new LinkLengthMismatchException(string.Format(
                            "直链长度 {0} 字节小于网盘列表大小 {1} 字节，疑似返回了预览流或截断内容。",
                            package.TotalFileSize, job.ExpectedSize));
                    }
                    else
                    {
                        // 成功：记总长，跳出重试。
                        expectedTotal = package.TotalFileSize;
                        break;
                    }
                }

                // ──自愈判定：仅签名/授权过期可重取，DNS/写盘/校验错无用；首败方知总长（DownloadJob 无字段），估上限
                if (!maxRefreshesSized)
                {
                    maxRefreshesSized = true;
                    maxRefreshes = ComputeMaxLinkRefreshes(package.TotalFileSize, 0);
                }
                else
                {
                    // 2026-10-30 按实测速重算：固定 2 MB/s 令大文件耗尽刷新
                    double elapsedSecs = sw.Elapsed.TotalSeconds;
                    long doneBytes = TryFileLength(job.Dest);
                    if (elapsedSecs > 5.0 && doneBytes > 0)
                    {
                        maxRefreshes = ComputeMaxLinkRefreshes(
                            package.TotalFileSize, doneBytes / elapsedSecs);
                    }
                }

                // 几秒又挂=非 TTL 到期
                if (attemptSw.Elapsed.TotalSeconds < QuickFailWindowSeconds)
                {
                    quickFailStreak++;
                }
                else
                {
                    quickFailStreak = 0;
                }

                LinkRefreshReason reason = ClassifyLinkError(failure);

                // 停滞仅一次换链（6 分钟）；二次即失败出口，文案「进度已保留，点重试接着下」。
                bool stallFailure = failure is LinkStalledException;
                bool stallExhausted = stallFailure && stallRefreshUsed;

                if (reason != LinkRefreshReason.None
                    && job.LinkRefresher != null
                    && quickFailStreak < MaxQuickFailStreak
                    && refreshes < maxRefreshes
                    && !stallExhausted)
                {
                    refreshes++;
                    if (stallFailure)
                    {
                        stallRefreshUsed = true;
                    }
                    if (log != null)
                    {
                        log(string.Format(
                            "直链{0}，正在重新取链（第 {1}/{2} 次）…",
                            DescribeRefreshReason(reason), refreshes, maxRefreshes));
                    }

                    string fresh = null;
                    try
                    {
                        fresh = await job.LinkRefresher(cancel).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        wasCancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (log != null)
                        {
                            log("重新取链失败：" + ex.Message);
                        }
                    }

                    if (!string.IsNullOrEmpty(fresh))
                    {
                        currentUrl = fresh;
                        // 签名错⇒整批过期，清池免下轮切到失效链。
                        lock (linkPoolGate)
                        {
                            linkPool.Clear();
                            linkPoolCursor = 0;
                        }
                        // 不清 package，进度在 .geziresume
                        continue;
                    }

                    if (log != null)
                    {
                        log("重新取链没有拿到新地址，放弃自愈。");
                    }
                }

                finalFailure = failure;
                break;
            }

            // 末轮包兜底：Storage 已由 OnDownloadFileCompleted 释放
            DisposePackageQuietly(pendingPackage);
            pendingPackage = null;

            sw.Stop();

            if (wasCancelled)
            {
                return new DownloadResult { Ok = false, Message = "已取消" };
            }

            if (finalFailure != null)
            {
                log?.Invoke("融合引擎失败：" + finalFailure.Message);
                return new DownloadResult { Ok = false, Message = DescribeFailure(finalFailure) };
            }

            // 收尾硬校验：哈希 IfRangeValidator 已做（无则 Skip），长度须再核——verify1017：片长涨、目标长不对看不出
            long expect = expectedTotal;
            long actual = -1;
            try
            {
                var fi = new FileInfo(job.Dest);
                if (fi.Exists)
                {
                    actual = fi.Length;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("融合引擎长度校验读文件失败：" + ex.Message);
            }

            if (expect > 0 && actual != expect)
            {
                log?.Invoke(string.Format("融合引擎长度不符：期望 {0}，实际 {1}", expect, actual));
                return new DownloadResult
                {
                    Ok = false,
                    Message = string.Format(
                        "下载完成但文件长度不符（期望 {0} 字节，实际 {1} 字节），已保留续传信息，请重试。",
                        expect, actual < 0 ? 0 : actual),
                };
            }

            double secs = sw.Elapsed.TotalSeconds;
            // 2026-11-01：不带「完成」。Message→DownloadScheduler.Report(…, JobState.Completed)→JobUpdate.Error→TaskItem.Error。
            // DetailText 完成分支 = StatusText + " · " + Error⇒「完成 · 完成，平均 1.66 MB/s」。
            // 今只返平均速度⇒「完成 · 平均 1.66 MB/s」。
            string speedText = secs > 0.1 && actual > 0
                ? string.Format("平均 {0:0.00} MB/s", actual / 1048576.0 / secs)
                : "";
            return new DownloadResult { Ok = true, Message = speedText };
        }

        /// <summary>把 <see cref="DownloadJob"/> 翻译成 bezzad 的配置对象。</summary>
        private static DownloadConfiguration BuildOptions(
            DownloadJob job,
            int eff,
            StorageMode storageMode,
            long sequentialWindowBytes,
            string expectedMd5,
            string expectedSha1,
            string expectedSha256,
            LinkByteCounter linkCounter)
        {
            // 限速按总速率设，共享一令牌桶；原每片一份会浪费额度。
            GlobalRateLimiter.Instance.SetRate(job.MaxTotalSpeedBytes);

            // 设限速才开 AIMD（目标即设定值），否则勿用闭环。
            H2ChunkTransport.EnableAimd(job.UseH2 && job.MaxTotalSpeedBytes > 0);

            // 2026-11-21：并发档告 h2 定连接数（吞吐=连接数×窗口÷RTT，连接数=并发÷96）；不传则池定 8，1024 档封 768 路。
            // T34：传 eff（实租），勿传 MaxParallelCount（上限≠实得，白开连接白付握手）。
            if (job.UseH2)
            {
                H2ChunkTransport.SetTargetStreams(eff);
            }

            var request = new RequestConfiguration();
            if (!string.IsNullOrEmpty(job.UserAgent))
            {
                request.UserAgent = job.UserAgent;
            }
            if (!string.IsNullOrEmpty(job.Referer))
            {
                request.Referer = job.Referer;
            }
            // Cookie/Origin 入 Headers：BuildChunkRequest 读，CookieContainer 按域匹配
            // 2026-11-22 向宿主取最新 Cookie（__puus）；null=账号已换⇒用快照。
            string cookie = job.Cookie;
            if (job.CookieProvider != null)
            {
                try
                {
                    string fresh = job.CookieProvider();
                    if (!string.IsNullOrEmpty(fresh))
                        cookie = fresh;
                }
                catch
                {
                    // 异常用快照续
                }
            }
            if (!string.IsNullOrEmpty(cookie))
            {
                request.Headers["Cookie"] = cookie;
            }
            if (!string.IsNullOrEmpty(job.Origin))
            {
                request.Headers["Origin"] = job.Origin;
            }
            // Accept 系 WebHeaderCollection 受限头，须强类型属性，直赋抛。
            request.Accept = "*/*";

            // 2026-11-05：网盘额外头经 ExtraHeaders 原样发出（原仅 UA/Referer/Origin/Cookie）。
            if (job.ExtraHeaders != null)
            {
                foreach (var kv in job.ExtraHeaders)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (string.Equals(kv.Key, "Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "User-Agent", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Referer", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Origin", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Accept", StringComparison.OrdinalIgnoreCase)) continue;
                    request.Headers[kv.Key] = kv.Value;
                }
            }
            request.Timeout = 15000;

            // 2026-11-05：顺序写重排窗口随并发自适应——32 MB 在 256/512 路过小（两轮塞满、头片慢则背压），放大到 ≥并发×512 KB（上限 128 MB）。
            // ⚠️仅顺序写且未显式指定（0）；共写不走 SequentialWindowBytes。
            long effWindow = sequentialWindowBytes;
            if (storageMode == StorageMode.Sequential && effWindow <= 0)
            {
                // 2026-11-22 DownloadSizing
                effWindow = GeZi.Core.Support.DownloadSizing.SequentialWindowBytes(eff);
                // 上限按并发分档（128/256/384 MB），公式在同名纯函数。
            }

            // 机械盘须放大写合并批（2026-10-24）：上限 64 时每批仅 64 孤立包、每 4 MB 寻道 64 次（HDD 10 ms）⇒约 6 MB/s
            // 512 个/64 MB 可拼 1 MB 段，寻道降一数量级；固态默认 64/16 MB
            // 2026-11-21：改用 TreatsAsHdd（探测失败亦大批次）
            bool hdd = DiskMedia.TreatsAsHdd(job.Dest);

            // 2026-11-14 写缓冲设上限背压。原 MaximumMemoryBufferBytes=0⇒ConcurrentPacketBuffer.BufferSize=long.MaxValue⇒StopAddingIfLimitationExceeded 不触发：
            // 写盘跟不上队列无限涨、内存几 GB；24 盘 6⇒18 MB/s。
            // 队满⇒TryAdd 等腾位⇒降到盘速
            long memBufferBytes = GeZi.Core.Support.DownloadSizing.MemoryBufferBytes(hdd);

            return new DownloadConfiguration
            {
                ParallelDownload = true,
                ChunkCount = eff,
                ParallelCount = eff,
                // 2026-12-21：限速自适应按网盘分家 + 用户并发值（恢复用）+ UI 提示回调。
                PanKind = job.PanKind,
                UserParallelCount = eff,
                Notice = job.Notice,
                MaximumMemoryBufferBytes = memBufferBytes,
                // 0=不限（setter 归 long.MaxValue）；全局限速压出口
                MaximumBytesPerSecond = job.MaxTotalSpeedBytes,
                // 64 KB 读缓冲：实测各档无差，取中减小包。
                BufferBlockSize = 64 * 1024,
                // 必设：bezzad 1000ms
                Timeout = 15000,
                RequestConfiguration = request,
                Planner = AdaptiveChunkPlanner.Instance,
                // UC 按 ClientHello 拦 SChannel⇒OpenSSL 桥；余者原生 HttpWebRequest
                Transport = job.UseH2
                    ? (IChunkTransport)H2ChunkTransport.Instance
                    : job.UseOpenSsl
                        ? (IChunkTransport)OpenSslChunkTransport.Instance
                        : HttpChunkTransport.Instance,
                StorageMode = storageMode,
                SequentialWindowBytes = effWindow,
                // 必须预分配（2026-10-24 真 bug）：不预分配则长度=已写最大偏移，读不到末尾 moov 索引，
                // 30% 点播即报「无法播放」；预分配后首秒即完整，代价磁盘立占满
                ReserveStorageSpaceBeforeStartingDownload = true,
                EnableSlowChunkPreemption = true,
                // 走队列（EnablePlaybackPriority）
                EnablePlaybackPriority = true,
                // ★末段补片粒度（2026-11-01，解「收尾掉速、只用极少线程」）：与 PreemptMinBytes 分开，尾块须更细才填满 worker
                // 2026-11-14：原写 256KB 覆盖上游修复——DownloadConfiguration._tailRefillMinBytes 已于 2026-11-08 降 64KB，
                // 2026-10-29 重构（6f0299b）老值压回 256KB⇒修复未生效：片长 128KB，TryRefillTail `maxRemain / 256KB` 算 0 份，
                // 切不出、卡 99.x%⇒须同默认 64KB（refs/YunX ElasticAllocator）
                TailRefillMinBytes = 64L * 1024,
                // 慢连接看门狗：<16 KB/s 续 10 秒断重连。实测：关 126.6 秒 vs 开 22.5 秒（5.6 倍）；LowestSpeedLimit=0 即关。
                // 2026-11-05：下限按网盘分档——阿里/UC 单 IP 配额，256 路摊下每路 10 KB/s，16 会判全慢（151 次重连）；job.SlowFloorBps=0 退回 16。
                // h2 用 H2SlowFloorBps：一连接扛数十流，512 路摊 8 连接单流仅 10 KB/s⇒12 判 95% 慢、重连风暴打爆连接。
                LowestSpeedLimit = job.UseH2
                    ? H2SlowFloorBps
                    : (job.SlowFloorBps > 0 ? job.SlowFloorBps : 16L * 1024),
                LowestSpeedLimitSeconds = 10,
                // 2026-12-21：h2（夸克/UC）三条直链同主机，换连接只是重新握手，额度降到 2。
                MaxSpeedReconnects = job.UseH2 ? 2 : 3,
                // 2026-11-22 撤销「同主机 1500ms 退避」：512 路成片出现（350 条），空等 1.5 秒，
                // 每 10 秒一轮⇒15% 退避（MaxSpeedReconnects 限次）。
                SlowReconnectDelayMs = 0,
                // 整体限速：多数同低⇒IP 配额低，抢占无用。
                OverallSlowMinSamples = 4,
                OverallSlowHoldMs = 30_000,
                PreemptEndgameInflight = 3,
                // 同上：抢占下限亦换尺子。日志「488/512·12.0 KB/s」——中位数 10，恒取 12。
                // 降 2KB/s 后 PreemptSpeedRatio 主导：全员 10⇒阈值 5
                // 2026-12-21：非 h2 的判慢下限也按网盘分家（FloorBpsFor / 并发），
                // 阿里 1MB/64≈16KB、迅雷 0.5MB/16≈32KB，不再统一 12KB。
                PreemptMinBps = job.UseH2
                    ? H2SlowFloorBps
                    : Math.Max(2L * 1024,
                        (long)(GeZi.Core.Support.PanHealPolicy.FloorBpsFor(job.PanKind) / Math.Max(1, eff))),
                // 2026-11-21：h2 下慢判据压到地板，实停抢占——h2 512 分片只压 8 条 TCP，AcquireAsync 换的总是这 8 条。
                // 代价：取消发 RST_STREAM⇒RST 砸同台 Tengine⇒GOAWAY、连接流全败，HttpRequestException 带走整轮（ExceptionHelper）。
                // 相对判据 0.01：中位数 24 时阈值=max(2KB/s,240B)。
                PreemptSpeedRatio = job.UseH2 ? 0.01 : 0.34,
                // 2026-11-21：h2 停用相对动态阈值，只留 4KB/s 死亡地板。原「中位数×DynamicSlowRatio(0.5)」512 路 16.25。
                // 单流 8KB/s 是带宽分配非流坏，杀流仍这 8 条，空转发 RST_STREAM。
                // 设 0 后 EffectiveFloor=max(absoluteFloor, DeathFloor)=4KB/s；烂连接由 H2ChunkTransport 识别。
                DynamicSlowRatio = job.UseH2 ? 0 : 0.5,
                ResumeStore = FileResumeStore.Instance,
                Validator = IfRangeValidator.Instance,
                // 2026-11-04：指纹写 .geziresume 的 sourcekey 行，续传比对：不一致即换源整份重下；空串⇒按 TotalBytes。
                // 2026-11-14：仅夸克 md5 与真实不符（2026-10-24 坐实）。全量 SHA-256 恒「不符→不可信→放行」，代价 22GB=110~220 秒。
                // ⇒夸克 TrustExpectedHash=false，改「分片覆盖+4 段抽样」。UC 曾因同协议族并划入，实据在夸克⇒移出；阿里/迅雷 true。
                // PanKind 为 int，0=Quark；判据在 Core 的 DownloadSizing.TrustsExpectedHash。
                TrustExpectedHash = GeZi.Core.Support.DownloadSizing.TrustsExpectedHash(job.PanKind),
                // 快速校验：QuickVerify=true⇒仅「分片覆盖+长度」；false⇒UC/阿里/迅雷全量。
                QuickVerify = !job.StrictVerify,
                SourceKey = job.SourceKey ?? "",
                ExpectedMd5 = expectedMd5 ?? job.Md5,
                ExpectedSha1 = expectedSha1 ?? job.Sha1,
                ExpectedSha256 = expectedSha256 ?? job.Sha256,
                // 机械盘 512 包/64 MB；固态 0=64/16 MB。2026-11-07 改读 Core 常量，自检钉死。
                BatchMaxCount = hdd ? GeZi.Core.Support.DownloadSizing.HddBatchMaxCount : 0,
                BatchMaxBytes = hdd ? GeZi.Core.Support.DownloadSizing.HddBatchMaxBytes : 0,
                // 2026-11-07 注入「删除并移除」意图，取消分支不写快照；默认 false。
                IsDeleteRemoveRequested = () => job.DeleteAndRemoveRequested,
                // 2026-11-07：每任务一闸门，不跨任务；RangeDowngradeGate：≤3 次重试，超则致命。
                RangeDowngrade = new GeZi.Core.Support.RangeDowngradeGate(),
                // 多链分流：起点取模分链。
                AlternateUrls = job.AlternateUrls,
                // 分链统计：窗差分。
                LinkCounter = linkCounter,
                // 2026-11-22：宿主取链回调交引擎——撞 401/403/412 就地换链，不整轮重建。
                LinkRefresher = job.LinkRefresher,
            };
        }

        /// <summary>把 bezzad 的 PauseToken 状态映射到服务的 Pause()/Resume()。</summary>
        private static async Task WatchPauseAsync(
            DownloadService service, PauseToken pause, CancellationToken stop)
        {
            if (pause == null)
            {
                return;
            }

            bool applied = false;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    bool wantPause = pause.IsPaused;
                    if (wantPause != applied)
                    {
                        try
                        {
                            if (wantPause)
                            {
                                service.Pause();
                            }
                            else
                            {
                                service.Resume();
                            }
                            applied = wantPause;
                        }
                        catch
                        {
                            // 已结束时 Pause/Resume 可能抛，忽略。
                        }
                    }
                    // 2026-10-28：轮询 100→25ms，解「点暂停没反应」三段之一：①最多等一周期；
                    // ②service.Pause() 后须等 64KB 读完才到 ReadStream 顶部 WaitWhilePausedAsync；③队列缓冲仍落盘。
                    // 25ms 令首段几不可感。
                    await Task.Delay(25, stop).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常退出
            }
        }

        /// <summary>直链失效原因分类。只有「签名/授权类」才值得重新取链。</summary>
        private enum LinkRefreshReason
        {
            None = 0,
            /// <summary>401 未授权。</summary>
            Unauthorized,
            /// <summary>403 签名过期 / 防盗链。</summary>
            Forbidden,
            /// <summary>410 已失效：服务端判定该链作废（过期链常见返回）。</summary>
            Gone,
            /// <summary>412 前置条件失败（夸克常用它表示签名校验不过）。</summary>
            PreconditionFailed,
            /// <summary>HTTP 200 但内容不对：服务端返回了错误页，表现为长度与源大小不符。</summary>
            LengthMismatch,
            /// <summary>产物级停滞：一个字节都不进来了，全程没有任何状态码可判。</summary>
            Stalled,
        }

        /// <summary>
        /// 「HTTP 200 但内容不是文件」。
        /// <para>
        /// 过期直链最常见的表现并不是 403 —— 有些 CDN 直接回 200 + 一个几十字节的错误页，
        /// 框架会把它当成正常下完，只有「目标文件长度 ≠ 源大小」能看出来。
        /// 单独建类型是为了让 <see cref="ClassifyLinkError"/> 能识别它并触发重新取链，
        /// 否则用户看到的是「下载完成」但文件根本打不开。
        /// </para>
        /// </summary>
        private sealed class LinkLengthMismatchException : Exception
        {
            public LinkLengthMismatchException(string message) : base(message) { }
        }

        /// <summary>
        /// 从异常里判出「是不是签名过期」。
        /// <para>
        /// 🚨 优先看 <see cref="System.Net.WebException.Response"/> 的状态码（最可靠），
        /// 拿不到再退回解析消息里的 <c>HTTP 4xx</c>。
        /// 绝不能只做字符串包含判断 —— 那会把「文件不存在(404)」也当成可自愈。
        /// </para>
        /// </summary>
        private static LinkRefreshReason ClassifyLinkError(Exception ex)
        {
            if (ex == null)
            {
                return LinkRefreshReason.None;
            }

            // 「200+错误页」无状态码，直接认
            if (ex is LinkLengthMismatchException)
            {
                return LinkRefreshReason.LengthMismatch;
            }

            // 停滞看门狗：无状态码，等价「这条链取不动」⇒归可重取链。
            if (ex is LinkStalledException)
            {
                return LinkRefreshReason.Stalled;
            }

            int code = 0;
            var we = ex as System.Net.WebException;
            if (we != null && we.Response != null)
            {
                var resp = we.Response as System.Net.HttpWebResponse;
                if (resp != null)
                {
                    code = (int)resp.StatusCode;
                }
            }

            if (code == 0)
            {
                // 框架偶把状态码拼进消息，退回解析。
                var m = Regex.Match(ex.Message ?? "", @"HTTP\s+(\d{3})");
                if (m.Success)
                {
                    int.TryParse(m.Groups[1].Value, out code);
                }
            }

            switch (code)
            {
                case 401: return LinkRefreshReason.Unauthorized;
                case 403: return LinkRefreshReason.Forbidden;
                case 410: return LinkRefreshReason.Gone;
                case 412: return LinkRefreshReason.PreconditionFailed;
                default: return LinkRefreshReason.None;
            }
        }

        private static string DescribeRefreshReason(LinkRefreshReason reason)
        {
            switch (reason)
            {
                case LinkRefreshReason.Unauthorized: return "HTTP 401 未授权";
                case LinkRefreshReason.Forbidden: return "HTTP 403 签名过期/防盗链";
                case LinkRefreshReason.Gone: return "HTTP 410 直链已失效";
                case LinkRefreshReason.PreconditionFailed: return "HTTP 412 前置条件失败";
                case LinkRefreshReason.LengthMismatch: return "返回内容不是文件（疑似错误页）";
                case LinkRefreshReason.Stalled: return "长时间没有任何数据（直链疑似已失效）";
                default: return "非签名类错误";
            }
        }

        /// <summary>取主机名（解析失败给空串）。</summary>
        private static string HostOf(string url)
        {
            if (string.IsNullOrEmpty(url))
            {
                return "";
            }
            try
            {
                return new Uri(url).Host ?? "";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>
        /// 本次任务的所有直链是否都在同一个主机上。
        /// </summary>
        /// <remarks>
        /// 🚨 2026-11-22：夸克一次取 3 条链，日志里全是「分布在 1 个主机
        /// （dl-pc-zb.drive.quark.cn）」—— 分片按起点取模分流是名义上的，
        /// 服务端按 IP 限的总量一条都绕不过去。这个事实用在两处：
        /// 慢连接重连要退避、降速自愈换链要跳过。
        /// </remarks>
        private static bool AllLinksOneHost(DownloadJob job)
        {
            if (job == null)
            {
                return false;
            }
            string host = HostOf(job.Url);
            if (string.IsNullOrEmpty(host))
            {
                return false;
            }
            if (job.AlternateUrls != null)
            {
                foreach (string u in job.AlternateUrls)
                {
                    string h = HostOf(u);
                    if (!string.IsNullOrEmpty(h) && h != host)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        /// <summary>重新取链次数的默认值（小文件）。</summary>
        private const int MaxLinkRefreshes = 5;

        /// <summary>
        /// 确认进入限速期后，隔多久允许再试一次换链（秒）。
        /// </summary>
        /// <remarks>
        /// 🚨 2026-11-22 用户定的节奏：5 分钟后再试一次，没提速就再等 5 分钟。
        /// 换链每次都要「未完成分片同时断流、用新链重连」，实测一轮 3 分钟换来 12 次、
        /// 速度从没回升 —— 5 分钟一次既保留「配额回来了能抓住」的机会，又不再自伤。
        /// </remarks>
        private const int LimitCooldownSeconds = 300;

        /// <summary>
        /// 限速期冷却的封顶（秒）。
        /// <para>
        /// 2026-12-10：原来每次无效换链都固定等 300 秒，日志里就是 5:00、5:03、5:00 一秒不差 ——
        /// 已经确认「换签名绕不过 IP 限速」之后还按同一个节奏自伤（每次断掉全部在飞分片、
        /// 重建几百条连接）。现在改成指数退避：300 → 600 → 1200，封顶 1800。
        /// 一次换链只要真提速就立刻回到 300；始终不提速就越来越不打扰。
        /// 换链机制本身一行没动，只改「无效时等多久」。
        /// </para>
        /// </summary>
        private const int MaxLimitCooldownSeconds = 1800;

        /// <summary>换链有效之后，距离下一次允许换链的最小间隔（秒）。</summary>
        private const int MinHealIntervalSeconds = 60;

        /// <summary>
        /// 重新取链次数的硬上限（防死循环）。
        /// <para>
        /// 🚨 2026-10-30 从 60 提到 400：上限必须能覆盖「低速大文件」的最坏情况。
        /// 实测 200 KB/s 下 9.5 GB 需要约 156 次刷新，原来的 60 次必然中途失败。
        /// 真正的死循环由 <see cref="MaxQuickFailStreak"/> 兜住，不靠这个数字。
        /// </para>
        /// </summary>
        private const int MaxLinkRefreshesCap = 400;

        /// <summary>直链 TTL（秒）。取自 <see cref="GeZi.Core.Support.LinkLifetime.ServerSeconds"/>，全局唯一来源。</summary>
        private const int LinkTtlSeconds = GeZi.Core.Support.LinkLifetime.ServerSeconds;

        /// <summary>
        /// 链龄是否已到「该先换一张」的程度（纯判据，便于自检）。
        /// <para>
        /// 门槛取有效期的 75%：留出 25% 的余量给取链 + 排队 + 开跑，
        /// 太晚换链等于没换（换完还没连上就过期了）。
        /// </para>
        /// </summary>
        /// <param name="issuedUtc">取到这条直链的时刻（UTC）；<c>default</c> 表示未知 → 不换。</param>
        /// <param name="nowUtc">当前时刻（UTC）。</param>
        /// <param name="ttlSeconds">直链有效期；0 表示用全局默认值。</param>
        /// <param name="urlExpiresUnix">
        /// 直链 URL 里声明的过期时刻（Unix 秒）；有值时按**真实剩余**判断，忽略 <paramref name="ttlSeconds"/>。
        /// <para>
        /// 🚨 2026-12-04（T71）：四家寿命不同（夸克/UC 300 秒、阿里 4 小时、迅雷随分享方），
        /// 用一个固定 TTL 必然冤枉其中三家。阿里原来每 225 秒白换一次链就是这条路径造成的。
        /// </para>
        /// </param>
        public static bool NeedsLinkRefresh(
            DateTime issuedUtc, DateTime nowUtc, int ttlSeconds = 0, long? urlExpiresUnix = null)
        {
            if (issuedUtc == default(DateTime)) return false;

            double age = (nowUtc - issuedUtc).TotalSeconds;
            if (age <= 0) return false;    // 时钟回拨/未来时间：不擅自换链

            if (urlExpiresUnix.HasValue)
            {
                long nowSec = new DateTimeOffset(nowUtc, TimeSpan.Zero).ToUnixTimeSeconds();
                long issuedSec = new DateTimeOffset(issuedUtc, TimeSpan.Zero).ToUnixTimeSeconds();
                long remaining = urlExpiresUnix.Value - nowSec;
                if (remaining <= 60) return true;                       // 只剩 1 分钟：必换
                long total = urlExpiresUnix.Value - issuedSec;
                if (total > 120 && remaining < total * 0.25) return true;   // 剩余不足总寿命的 1/4
                return false;
            }

            if (ttlSeconds <= 0) ttlSeconds = GeZi.Core.Support.LinkLifetime.ServerSeconds;
            return age > ttlSeconds * 0.75;
        }

        /// <summary>
        /// 开跑前按链龄预换（2026-12-03，P1-5）。
        /// <para>
        /// 批量取链 + 低并发排队时，排在后面的任务可能等十几分钟才轮到，
        /// 而夸克/UC 的直链 TTL 只有 300 秒 —— 开跑那一刻链已经死了，
        /// 只能先吃一次 401/403 再自愈。用户看到的就是「刚开始就失败了一下」。
        /// </para>
        /// <para>
        /// 链龄超过有效期的 75% 就先换一张再启动；没有取链回调、或调用方没给
        /// <see cref="DownloadJob.UrlIssuedUtc"/>（默认值）时完全跳过，行为与原来一致。
        /// 多链模式必须整批换，否则备用链留着旧签名会更糟（见 <c>AlternateUrlsRefresher</c> 的注释）。
        /// </para>
        /// </summary>
        /// <returns>换到的新主链；null 表示不用换 / 换不到（继续用原链）。</returns>
        private static async Task<string> RefreshAgedLinkAsync(
            DownloadJob job, CancellationToken cancel, Action<string> log)
        {
            if (job == null || cancel.IsCancellationRequested) return null;

            DateTime now = DateTime.UtcNow;
            if (!NeedsLinkRefresh(job.UrlIssuedUtc, now, LinkTtlSeconds, job.UrlExpiresUnix)) return null;

            double age = (now - job.UrlIssuedUtc).TotalSeconds;
            string reason;
            if (job.UrlExpiresUnix.HasValue)
            {
                long remaining = job.UrlExpiresUnix.Value - new DateTimeOffset(now, TimeSpan.Zero).ToUnixTimeSeconds();
                reason = string.Format(
                    "链龄 {0} 秒，直链只剩 {1} 秒有效期，开跑前先换链", (int)age, remaining);
            }
            else
            {
                reason = string.Format(
                    "链龄 {0} 秒已超过直链有效期（{1} 秒）的 75%，开跑前先换链",
                    (int)age, LinkTtlSeconds);
            }

            var batch = job.AlternateUrlsRefresher;
            if (batch != null)
            {
                try
                {
                    IList<string> all = await batch(cancel).ConfigureAwait(false);
                    if (all != null && all.Count > 0 && !string.IsNullOrWhiteSpace(all[0]))
                    {
                        job.AlternateUrls = all;
                        log?.Invoke(reason + "（整批 " + all.Count + " 条）");
                        return all[0];
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke("链龄超限，整批换链失败：" + ex.Message);
                }
            }

            var single = job.LinkRefresher;
            if (single == null) return null;

            try
            {
                string fresh = await single(cancel).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(fresh))
                {
                    log?.Invoke(reason);
                    return fresh;
                }
                log?.Invoke("链龄超限，但重新取链没拿到新地址，继续用原链");
            }
            catch (Exception ex)
            {
                log?.Invoke("链龄超限，换链失败：" + ex.Message + "，继续用原链");
            }

            return null;
        }

        /// <summary>拿不到实测速度时的保守假设（字节/秒）。</summary>
        private const double AssumedBytesPerSecond = 2.0 * 1024 * 1024;

        /// <summary>
        /// 连续多少次「刷新后很快又失败」就放弃。
        /// <para>
        /// 刷新后几秒内就再次失败，说明问题不在 TTL 到期（比如文件被删、权限不足、CDN 屏蔽），
        /// 这时再刷新多少次都没用，必须尽快失败把原因告诉用户。
        /// </para>
        /// </summary>
        private const int MaxQuickFailStreak = 3;

        /// <summary>低于这个时长就失败 = 「快速失败」，不算 TTL 到期。</summary>
        private const double QuickFailWindowSeconds = 30.0;

        /// <summary>
        /// 按文件大小与实测速度估算需要多少次重取链。
        /// <para>
        /// 🚨 2026-10-30 改为按**实测速度**算。原实现固定按 2 MB/s 估「一次能撑 600 MB」，
        /// 与「直链 TTL 约 300 秒」对不上：2 MB/s × 300 s 只有 600 MB 是巧合，
        /// 一旦实测只有 200 KB/s，一次刷新只能撑 60 MB，9.5 GB 要 156 次，
        /// 而按固定 600 MB 算出来只要 17 次 → 下到一半必然报「直链失效」。
        /// </para>
        /// <para>
        /// <paramref name="bytesPerSecond"/> 传 0 表示还没有实测数据，用保守假设值。
        /// </para>
        /// </summary>
        private static int ComputeMaxLinkRefreshes(long totalBytes, double bytesPerSecond)
        {
            if (totalBytes <= 0)
            {
                return MaxLinkRefreshes;
            }

            // 刷新按 TTL 75%，留 25% 余量
            double speed = bytesPerSecond > 0 ? bytesPerSecond : AssumedBytesPerSecond;
            double bytesPerRefresh = speed * (LinkTtlSeconds * 0.75);
            if (bytesPerRefresh < 1.0)
            {
                bytesPerRefresh = 1.0;
            }

            long need = (long)(totalBytes / bytesPerRefresh) + 1;
            if (need < MaxLinkRefreshes)
            {
                need = MaxLinkRefreshes;
            }
            if (need > MaxLinkRefreshesCap)
            {
                need = MaxLinkRefreshesCap;
            }
            return (int)need;
        }

        /// <summary>读目标文件当前长度；读不到返回 -1。</summary>
        private static long TryFileLength(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                return fi.Exists ? fi.Length : -1;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>收尾读文件长度：读不到时短暂重试（句柄未释放/杀软扫描），避免瞬时 -1 触发整份重下。</summary>
        private static long TryFileLengthStable(string path)
        {
            long len = TryFileLength(path);
            for (int i = 0; i < 3 && len < 0; i++)
            {
                System.Threading.Thread.Sleep(120);
                len = TryFileLength(path);
            }
            return len;
        }

        /// <summary>
        /// 释放一次尝试留下的下载包，异常一律吞掉。
        /// <para>
        /// 走到这里时这一轮已经要放弃了（失败 / 取消 / 换链重来），释放再往上报
        /// 只会把「盘没了」升级成「进程崩了」。而漏掉释放更糟：Storage 里的 FileStream
        /// 会在 GC 终结时去刷盘，盘不在就抛在终结器线程上 —— 那是无法捕获的进程终止。
        /// </para>
        /// </summary>
        private static void DisposePackageQuietly(DownloadPackage package)
        {
            if (package == null)
            {
                return;
            }

            try
            {
                package.Dispose();
            }
            catch
            {
                // 不改定局
            }
        }

        /// <summary>
        /// 判断一个 <see cref="IOException"/> 是不是「网络传输层断开」而不是「磁盘写坏了」。
        /// <para>
        /// 🚨 2026-11-14 修 issue #18：.NET Framework 的 ConnectStream 读响应体时抛的是
        /// <c>IOException("无法从传输连接中读取数据: 连接已关闭。")</c> —— 本质是网络断开，
        /// 却被原来的 <c>if (ex is IOException)</c> 一律说成「写盘失败」。用户会去查磁盘空间、
        /// 换硬盘，白折腾。这里只认传输层特征，磁盘类错误（磁盘已满/被占用/无权限）不会命中。
        /// </para>
        /// </summary>
        /// <summary>
        /// 异常是不是「传输层断开」而不是磁盘问题。
        /// <para>
        /// 🚨 2026-11-14：判据已统一到 <see cref="GeZi.Core.Support.RetryPolicy.IsTransportIo"/>，
        /// 自检可以直接断言，也避免这里与调度器各留一份慢慢漂移。
        /// </para>
        /// </summary>
        private static bool IsTransportIoError(Exception ex)
        {
            return GeZi.Core.Support.RetryPolicy.IsTransportIo(ex);
        }

        /// <summary>把异常翻译成用户看得懂的一句话（避免把英文堆栈丢到界面上）。</summary>
        private static string DescribeFailure(Exception ex)
        {            var we = ex as System.Net.WebException;
            if (we != null)
            {
                if (we.Response != null)
                {
                    var resp = we.Response as System.Net.HttpWebResponse;
                    if (resp != null)
                    {
                        int code = (int)resp.StatusCode;
                        if (code == 401 || code == 403)
                        {
                            return string.Format("HTTP {0}：直链已失效或没有权限，请重新取链。", code);
                        }
                        if (code == 404 || code == 410)
                        {
                            return string.Format("HTTP {0}：文件在服务器上已不存在。", code);
                        }
                        return string.Format("HTTP {0}：{1}", code, resp.StatusDescription);
                    }
                }

                // 无 HTTP 响应=未连上（DNS/TCP/TLS/超时）。原漏此分支，落 ex.Message
                // WebException 继承 InvalidOperationException（非 IOException）不入「写盘失败」
                switch (we.Status)
                {
                    case System.Net.WebExceptionStatus.NameResolutionFailure:
                    case System.Net.WebExceptionStatus.ProxyNameResolutionFailure:
                        return "域名解析失败，请检查网络或代理设置。";
                    case System.Net.WebExceptionStatus.ConnectFailure:
                        return "无法连接下载服务器，请检查网络或代理设置。";
                    case System.Net.WebExceptionStatus.Timeout:
                        return "连接下载服务器超时，请稍后重试。";
                    case System.Net.WebExceptionStatus.TrustFailure:
                        return "HTTPS 证书校验失败，网络可能被劫持。";
                    case System.Net.WebExceptionStatus.SecureChannelFailure:
                        return "TLS 握手失败，请检查系统时间或代理设置。";
                }

                if (we.InnerException != null && !string.IsNullOrEmpty(we.InnerException.Message))
                {
                    return "下载失败：" + we.InnerException.Message;
                }
                return "下载失败：" + (string.IsNullOrEmpty(we.Message) ? "网络错误" : we.Message);
            }

            if (ex is InvalidDataException)
            {
                return "内容校验失败：" + ex.Message;
            }

            // 2026-11-21：程序集加载失败须先判——缺 DLL 抛 FileNotFoundException/FileLoadException，继承 IOException、贴「写盘失败」，
            // 报「写盘失败：未能加载…」；真因是安装包不完整。
            // 重试无用，须说清重解压。
            if (ex is FileNotFoundException || ex is FileLoadException
                || ex is BadImageFormatException || ex is TypeLoadException)
            {
                return "缺少运行库文件：" + ex.Message + "（安装包可能不完整，请重新解压后重试）";
            }

            if (ex is IOException)
            {
                // 2026-11-14 修 issue #18：原无条件写「写盘失败：」，但 ConnectStream 读响应体抛的亦 IOException，
                // 那是断网；现仅真磁盘错说写盘失败。
                if (IsTransportIoError(ex))
                {
                    return "下载中断：网络连接被服务端或中间设备断开（" + ex.Message
                        + "）。已下载部分会保留，可直接重试续传。";
                }
                return "写盘失败：" + ex.Message;
            }

            string msg = ex.Message;
            if (string.IsNullOrEmpty(msg))
            {
                return "下载失败（无错误信息）";
            }
            return msg;
        }
    }
}
