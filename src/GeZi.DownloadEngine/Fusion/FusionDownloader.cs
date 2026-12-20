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

            // 🚨 2026-12-03（P1-5）：开跑前先看链龄 —— 排队太久的任务换一张新链再启动，
            //   别先吃一次 401/403 再自愈。预检也要用新链，所以这段必须放在 PreflightProbe 之前。
            string agedUrl = await RefreshAgedLinkAsync(job, cancel, log).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(agedUrl))
            {
                job.Url = agedUrl;
            }

            // 下载前连通性预检（DNS+TCP，带退避重试）：融合引擎一次开满 256 条连接同时做同步 DNS，抖动一下 1 秒内全灭并把英文原始异常抛上界面；预检把它变成「多等几百毫秒」（原因见 PreflightProbe 注释）。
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

            // 直链自愈（2026-10-28）：四网盘直链都是带签名的临时地址，夸克/UC TTL 仅 300 秒；9.5 GB 按 26 MB/s 也要 6 分钟以上，必然中途过期。
            // 老引擎一直有这条路径（Legacy/SegmentedDownloader.Download.cs:97-123），融合引擎没有 ⇒ 「下到一半突然失败：直链已失效或没有权限，请重新取链」。
            // 修法：签名类错误（401/403/412）→ job.LinkRefresher 重取链 → 新链重试；进度不丢（FileResumeStore 快照按**目标文件路径**存，FileResumeStore.cs:49-52，与 URL 无关，重试自动 LoadResumeAsync 接续，DownloadService.cs:796）；上限按文件大小算（与老引擎同一套 ComputeMaxLinkRefreshes，防死循环）。
            int maxRefreshes = MaxLinkRefreshes;
            bool maxRefreshesSized = false;
            int refreshes = 0;
            int quickFailStreak = 0;
            // 停滞换链单独一张配额：停滞一次要等 6 分钟，绝不能和 4xx 共用那 400 次上限，
            // 否则一条给不动数据、换链也救不回来的线路会让用户干等几个小时。
            bool stallRefreshUsed = false;
            string currentUrl = job.Url;
            long expectedTotal = 0;
            Exception finalFailure = null;
            bool wasCancelled = false;
            var sw = Stopwatch.StartNew();

            // ---------------- 降速自愈 ----------------
            // 现象（2026-11-21 实测）：每轮开局十秒能到 18~19 MB/s，之后回落到 4~8；服务端降速回的是正常 206，永远走不到 401/403/412 的换链路径，降速本身不触发任何恢复。
            // 做法：速度跌到本轮峰值一半以下且连续 30 秒没起色，就中断当轮、重取直链续传（取链零点几秒，服务端把「新签名+新连接」当新会话，重开突发窗口）；三重限流：冷却 5 分钟（直链 300 秒有效，更勤只白取）、全程最多 3 次、只降速才动。
            int selfHealCount = 0;
            int selfHealNeeded = 0;
            // 跨轮全局峰值只增不减，用来判断「这一轮还有没有希望」。
            // 原来 5 分钟时间冷却太钝（用户一轮测试跑不满 5 分钟，只换一次就再无动作）；改按速度后只看两件事：① 本轮开局是否仍接近全局峰值（否则服务端整体变慢，换了白换）② 当前速度是否已跌到本轮峰值的 40% 以下且持续 6 秒。
            double globalPeakBps = 0;

            // ---------------- 直链池（轮换）：2026-11-21 实测新直链突发窗口只有 20~40 秒（13:40 那轮 40.55 MB/s 20 秒内掉到 4.15），之后回落到 shaping，换链确实提速（用户实测每次换链速度都回升）；但夸克 23018 风控按取链频率触发，越勤越被判异常、配额越低 ⇒ 取链/换链解耦：一次取 N 条进池、换链轮换下一条、池空才重取，换链频率不变、取链次数降 1/N。
            // 2026-11-22 定稿**单向消费**（三条轮流、用完立刻重取三条新的，取链频率仍由一次取 N 条摊薄，换链勤、接口调用少）；带冷却的轮换已被实测否定：15:27~15:31 七次换链全是池内复用，均速 7.2/4.1/4.3/3.7/4.6，一次都没过 5 MB/s 掉速线，同日新链单次 16.11、新任务 28.10 ⇒ **快的是新签发的链，不是哪条链**，复用旧链全断重连也还是低配额。
            // 同时间只用一条链：并行分流本来就没收益（同 IP 共用配额，三链峰值 16.7 低于单链 20.95），还要多付几个连接池的握手成本，故退回单链。
            var linkPool = new System.Collections.Generic.List<string>();
            int linkPoolCursor = 0;
            // 热切换换链会在任务线程里取链，而外层重建路径也在动这两个字段 —— 用一把锁互斥开。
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
                // 清掉多链配置：轮换模式下同一时间只跑一条链，
                // 否则引擎会把分片按取模摊到 N 条链上，等于并行消耗同一批突发窗口。
                job.AlternateUrls = null;
            }

            /// <summary>池里还剩几条没消费（日志用）。</summary>
            int PoolLeft()
            {
                lock (linkPoolGate) return Math.Max(0, linkPool.Count - linkPoolCursor);
            }

            // ---- 换链后的采样窗口（结算「这条链到底行不行」用）----
            // 跳过前 5 秒：全断重连后新连接初始速率必然冲高，把冲高算进平均就会永远判「换链有效」（15:13 那轮连环换链就是这么来的）。
            string sampleUrl = currentUrl;
            long sampleStartTicks = Environment.TickCount;
            double sampleSumBps = 0;
            int sampleCount = 0;
            const long SampleSkipMs = 5000;

            // ---- 取下一条链：池里轮换（单向消费），池用完才打取链接口重新取 ----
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

                // 池空：重新取一批（多链取链器一次给 N 条，取链次数因此降到 1/N）。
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

            // 分链速度：计数器跨轮存活（自愈重连不该把「哪条链下了多少」清零），
            // 每 2 秒做一次差分，结果随进度一起报给 UI。
            int linkSlots = 0;
            if (job.AlternateUrls != null && job.AlternateUrls.Count > 1)
                linkSlots = job.AlternateUrls.Count;
            var linkCounter = linkSlots > 0 ? new LinkByteCounter() : null;
            var linkPrevBytes = new long[LinkByteCounter.MaxLinks];
            var linkSpeeds = new double[LinkByteCounter.MaxLinks];
            long linkPrevTicks = 0;

            // 连续取链失败次数：失败多了就拉长判定窗口，避免网络故障时疯狂空转打接口。
            int healFailStreak = 0;
            // 连续「换链后仍然爬不到 9 MB/s」的次数：换链救不回来时逐步拉长判定间隔，
            // 免得在一份给不动的配额上无限重建连接（那会把进度彻底卡死）。
            int healFutileStreak = 0;
            // 2026-11-22：确认限速期后既不永久停手也不几秒一换，用户定的节奏是「5 分钟后再试一次，没提速就再等 5 分钟」。
            // 冷却期内掉速只记录；到点允许真换一次（不再看主机是否相同）。
            DateTime nextHealAllowedUtc = DateTime.MinValue;

            // 上一轮留下的下载包必须在下一轮开始前显式释放。2026-11-22 实测崩溃根因之一：Service.Dispose() 只清服务状态、**不清 Storage**（见 AbstractDownloadService.Clear），
            // 而 Storage 攥着目标文件的 FileStream：E: 盘掉线后三次重试各留一个无人释放的写句柄，GC 终结时 FileStream.Finalize → FlushWrite 再抛「卷被外部更改」，
            // 终结器里抛异常无法 catch → 进程直接终止（00:00:40 那条 [异常]）。
            DownloadPackage pendingPackage = null;

            while (true)
            {
                DisposePackageQuietly(pendingPackage);
                pendingPackage = null;

                Exception failure = null;
                bool cancelled = false;

                // 本次尝试活了多久 —— 用来区分「TTL 到期」和「一刷新就挂」。
                var attemptSw = Stopwatch.StartNew();

                DownloadConfiguration options = BuildOptions(
                    job, eff, storageMode, sequentialWindowBytes, expectedMd5, expectedSha1, expectedSha256,
                    linkCounter);

                // 每轮重新起算峰值 —— 重连之后速度曲线是新的，拿上一轮的峰值比会立刻误判。
                double peakBps = 0;
                // 平滑峰值单独记：换链后速度是**慢慢爬**上去的，爬升期平滑值远低于瞬时值。
                // 拿瞬时峰值当「这轮能跑多快」的证据，会让爬升期被误判成降速。
                double peakSmoothBps = 0;
                int lowStreak = 0;
                long lastEvalTicks = 0;
                long roundStartTicks = Environment.TickCount;

                // 2026-11-22 降速自愈按网盘分流（用户原话「不同的网盘有不同策略」）：夸克多链在同一台 CDN 主机、UC/阿里按 IP 限速，换链对这三家纯空转（实测夸克 30 MB/s 掉到 4.4，换链后一动不动），只有迅雷多链可能跨节点。
                // 2026-12-13：用户关掉「链接池换链加速下载」时降速自愈一并关掉，之后只有直链失效才换链（见 DownloadJob.EnableSpeedHeal 注释）。
                GeZi.Core.Support.SlowHealAction healAction =
                    GeZi.Core.Support.PanHealPolicy.ActionFor(job.PanKind, job.EnableSpeedHeal);

                var service = new DownloadService(options);
                if (onServiceReady != null)
                {
                    // 先把实例交出去，UI 才能在整个下载期间随时调整播放优先级窗口。
                    try { onServiceReady(service); }
                    catch { /* 回调异常不能影响下载本身 */ }
                }
                if (log != null)
                {
                    // 把框架内部的分级日志接到调用方的回调：续传命中/丢弃、内容校验结果、
                    // 抢占切分这些「静默分支」全靠它才看得出为什么。
                    service.AddLogger(new ActionLogger(log));

                    // h2 通道的档位变化（在途上限升降）也走这条线 ——
                    // 否则「速度为什么稳在 4MB/s 不回升」只能靠猜。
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
                // 诊断节流：进度事件每个分片完成都会触发（256 并发时非常密），
                // 而车道只需要 2 秒粒度 —— 不节流会把 UI 线程打满。
                var diagClock = Stopwatch.StartNew();
                int workerCount = options.ParallelCount;
                // 上一次上报时刻（毫秒）。初值取很大的负数，保证**第一个进度事件就立即上报** —— 小文件几十毫秒下完，等满 2 秒则快照数永远 0、车道永远空着。
                long lastDiagMs = long.MinValue / 2;
                service.DownloadProgressChanged += (sender, e) =>
                {
                    if (e == null)
                    {
                        return;
                    }
                    // ---- 降速自愈采样：每 10 秒评估一次，连续 3 次（30 秒）低于峰值一半才动手 ----
                    try
                    {
                        double bpsNow = e.BytesPerSecondSpeed;
                        // 判定要用**平滑速度**：日志行显示的也是它。拿瞬时值判定会出现
                        // 「日志写着 11.9 MB/s 却已经触发换链」的错位（瞬时早就掉坑了）。
                        double smoothNow = e.DisplaySpeed > 0 ? e.DisplaySpeed : bpsNow;
                        if (bpsNow > peakBps) peakBps = bpsNow;
                        if (smoothNow > peakSmoothBps) peakSmoothBps = smoothNow;
                        if (bpsNow > globalPeakBps) globalPeakBps = bpsNow;

                        // 2 秒一次、连续 3 次 = 6 秒确认，满足「降速后尽快反应」。
                        long nowTicks = Environment.TickCount;
                        if (nowTicks - lastEvalTicks >= 2000)
                        {
                            lastEvalTicks = nowTicks;

                            // 分链速度差分：只在开了多链时算，2 秒窗口。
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

                            // 采样：跳过前 5 秒的冲高期，之后的平滑速度累加，换链时结算平均。
                            if (!string.IsNullOrEmpty(sampleUrl)
                                && nowTicks - sampleStartTicks > SampleSkipMs)
                            {
                                sampleSumBps += smoothNow;
                                sampleCount++;
                            }

                            // 判据一：平滑速度跌破 5 MB/s。2026-11-21 从 9 降到 5：20:10-20:25 实测高速期 12~18 MB/s，真正完蛋是掉到 2~4，4~9 是「半速但仍在跑」；
                            // 换链代价实打实（每次中断在途连接、速度归零 3~5 秒再爬升，14 次换链空转吃掉 8% 时长；QuarkAutoDownloader 同类策略是「低于 10 MB/s 且短时间下不完才换，最多 2 次」），降到 5 让半速期不再触发、换链次数砍一半。
                            // 只在「本轮平滑峰值摸到 5 兆」后启用（换链后从 0 慢慢爬，爬升期必低于 5，判了就是无限换链、进度卡死；也不拿全局峰值比，历史峰值 40 会让每轮判「不值得」，用户要的是「这一轮掉速就换」）；2026-11-22 掉速线按网盘分开：迅雷 16 路峰值实测 0.6~1.5 MB/s、阿里单 IP 2.5 MB/s 硬限，拿 5 当线永远触发不了。
                            double AbsoluteFloorBps = GeZi.Core.Support.PanHealPolicy.FloorBpsFor(job.PanKind);
                            // 2026-11-22 第三轮：「够不够格判掉速」用**全局峰值**，不用本轮峰值（本轮峰值每次换链后清零，拿它当门槛则换完链没爬过掉速线就永远不再判掉速 → 卡死低速）。
                            // 全局峰值跨轮存活、永不清零，既能判「该不该换」又不会自锁。
                            bool absArmed = globalPeakBps >= AbsoluteFloorBps;
                            bool lowAbs = absArmed && smoothNow < AbsoluteFloorBps;

                            // 判据二（兜底）：瞬时跌破本轮峰值的 30%。2026-11-21 从 40% 放到 30%：20:35-20:37 那轮两次自愈第一次是这条相对判据触发的，
                            // 峰值 16.6 时 40% 算出 6.64，比新定的 5 MB/s 绝对线还高，永远抢先触发、绝对阈值降到 5 等于白改。
                            // 放到 30% 后同峰值下判据线变 4.98，两者才一致；峰值 27 时线是 8.1，介于 5 和旧值之间，不漏真掉速。
                            bool lowRel = peakBps > 0 && bpsNow < peakBps * 0.3;

                            // 爬升期豁免：换链后的头 12 秒不算降速。这段时间连接刚重建、
                            // 分片还在排队，速度天然很低，判了只会连环换链。
                            bool inRampUp = (nowTicks - roundStartTicks) < 12000;

                            bool low = !inRampUp && (lowAbs || lowRel);
                            lowStreak = low ? lowStreak + 1 : 0;

                            // 这一轮还有没有希望：本轮平滑峰值必须真的摸到过 9 兆，且用平滑值而非瞬时值（瞬时在爬升期虚高，曾冲到 14 而平滑只有 8，拿它当证据会让「换链救不回来」的轮次反复触发）。
                            // 也不拿全局峰值比：历史峰值 40 时那个 0.6 门槛会让每轮都判「不值得」，用户要的是「这一轮掉速就换」，不是和历史最好成绩比。
                            bool worthHealing = globalPeakBps >= AbsoluteFloorBps;

                            // 换链**不限次数**（用户 2026-11-21 要求：大文件可能降速很多次）。
                            // 但连续取链失败、或连续换链后仍爬不到 9 兆时，逐步拉长窗口。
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
                                    // 这家换链无效：只记录，不动作。下载照常跑，等配额自己回来。
                                    // 走 [诊断] 前缀 → 只进 GeZi.log，不刷界面。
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

                                // 2026-11-22 换链不再中断本轮（用户实测「换链时速度根本不是平稳过渡」）。原来一句 service.CancelAsync() 判死整个 DownloadService、外层 new 实例，四层代价同时发生：
                                // 连接层 16 路一起断（16 次 TCP+TLS 握手、期间零字节）、统计层速度计从 0 起（5 秒平滑重新积累）、显示层活跃连接 0（车道全灰）、判定层 roundStartTicks 重置（12 秒爬升豁免什么都不算）；
                                // 用户日志「13:38:58 自愈 → 13:39:01 总速度 0 B/s → 13:39:11 才回 2%」就是这四层叠出的十几秒断崖。现在异步取新链，HotSwitchLink 只改**后续请求**地址，在传连接继续用旧链下完手里分片（Request.Redirect 语义），连接池/速度计/进度适配器原地不动、曲线是过渡不是断崖；取不到链才退回 CancelAsync 重建，兜底还在。
                                var healService = service;
                                int healAttempt = selfHealCount + 1;
                                _ = System.Threading.Tasks.Task.Run(async () =>
                                {
                                    try
                                    {
                                        var picked = await ResolveNextLinkAsync().ConfigureAwait(false);
                                        string healed = picked.Url;
                                        bool fromPool = picked.FromPool;

                                        // 同一主机只记录、不拦：冷却制已把换链压到 5 分钟一次，再叠一层「同主机跳过」会让冷却到点那次也被吞掉，永远不真换。
                                        string newHost = HostOf(healed);
                                        bool sameHost = !string.IsNullOrEmpty(newHost)
                                            && string.Equals(newHost, HostOf(currentUrl), StringComparison.OrdinalIgnoreCase);

                                        if (!string.IsNullOrEmpty(healed) && healService.HotSwitchLink(healed))
                                        {
                                            // 2026-11-22 第四轮：结算「上一条链到底行不行」用**平均**速度、不用峰值 —— 全断重连后初始速率必然冲高（日志里 12.18、16.11 都是这么来的），拿峰值判永远得到「有效」、节流清零，
                                            // 于是 6 秒一次连环换链（15:13 那轮连换 7 次）；采样刻意跳过换链后前 5 秒冲高期。
                                            double linkAvgBps = sampleCount > 0 ? sampleSumBps / sampleCount : 0;

                                            currentUrl = healed;
                                            sampleUrl = healed;
                                            sampleStartTicks = Environment.TickCount;
                                            sampleSumBps = 0;
                                            sampleCount = 0;
                                            Interlocked.Increment(ref selfHealCount);

                                            // 2026-11-22 修「热切换后永远卡在低速」（用户实测 14:38 那轮）：原来这里把 peakSmoothBps 清零，而自愈前提是 `worthHealing = peakSmoothBps >= 掉速线` —— 清零后新速度只有 4.4 MB/s、峰值永远够不到线，**再也不会自愈**；
                                            // 清零本是为「重建一轮、从 0 爬回峰值」设计的，热切换不重建、速度连续下降，旧峰值仍可比，所以不清零。2026-11-22 第三轮（用户实测纠正）：真正起作用的是「把连接全部换新」——
                                            // 分批重建窗口（8 批 × 8 秒 = 64 秒）比换链判定周期（6 秒连击、16 秒一轮）还长，三批叠着跑、全程「正在重建」，速度在 3.7~5.2 晃、一次没回 20 兆（15:04 实测），而新任务一次建 512 条全新连接 11 秒就到 28.10 MB/s ⇒ 改回**一次性全断**（全部未完成分片立刻断流、512 条同时用新直链重建，速度一次到位；那几秒真实低谷由界面层 TaskItem 平滑掉，引擎不为「好看」牺牲重建速度）。
                                            int reconnect = healService.RequestReconnectUnfinished();

                                            roundStartTicks = Environment.TickCount;
                                            // 本轮峰值清零：新链从 0 算，「换链到底有没有用」才能用 peakBeforeReset 判（爬不到掉速线算一次无效、节流拉长窗口）。
                                            // 允许换链的门槛已改用 globalPeakBps，清零不会再导致自锁。
                                            peakBps = 0;
                                            peakSmoothBps = 0;
                                            lowStreak = 0;
                                            lastEvalTicks = 0;
                                            if (linkAvgBps >= AbsoluteFloorBps)
                                            {
                                                // 换链有效：回到正常节奏，但至少隔 60 秒再考虑下一次 ——
                                                // 否则计数清零后会被 6 秒掉速立刻再次触发（三分钟 12 次就是这么来的）。
                                                healFutileStreak = 0;
                                                nextHealAllowedUtc = DateTime.UtcNow.AddSeconds(MinHealIntervalSeconds);
                                            }
                                            else
                                            {
                                                healFutileStreak++;
                                                // 确认处于限速期：5 分钟后再试一次，没提速就再等 5 分钟。
                                                // 2026-12-10：无效换链按次数指数退避（300 → 600 → 1200，封顶 1800）。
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
                                            // 取不到链：退回原来的整轮重建（那里有完整的失败文案与退避）。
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
                        // 采样失败绝不能影响下载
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
                                // 🚨 2026-11-07：界面显示用 5 秒平滑值，调度仍用 Speed。
                                DisplaySpeed = e.DisplaySpeed > 0 ? e.DisplaySpeed : e.BytesPerSecondSpeed,
                                // 收尾/校验阶段没有网络流量，速度必然是 0；
                                // 带上 Phase 让界面显示「正在校验文件完整性…」而不是卡在「下载中」。
                                Phase = e.Phase,
                                // 分链速度明细（未开多链时为 null，UI 退回单链格式）。
                                LinkSpeeds = linkCounter != null ? (double[])linkSpeeds.Clone() : null,
                                LinkCount = linkSlots,
                            });
                        }
                        catch
                        {
                            // 进度回调抛异常不能影响下载本身。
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
                            // 诊断上报失败绝不能影响下载。
                        }
                    }
                };
            }

            // 取消 → bezzad 的 CancelAsync。注册完记得 Dispose，否则 DownloadService 会被令牌长期持有。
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
                        // 已经结束的情况下 CancelAsync 可能抛，忽略。
                    }
                });
            }

            // 暂停 → 轮询我们的 PauseToken 并映射到 bezzad 的 Pause/Resume。
            // 为什么用轮询而不是事件：PauseToken 没有变更事件，而 100ms 的轮询开销可以忽略。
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
                        // ignore
                    }
                    try
                    {
                        await pauseWatch.ConfigureAwait(false);
                    }
                    catch
                    {
                        // 监控任务被取消是正常路径
                    }
                    cancelReg.Dispose();
                    try
                    {
                        service.Dispose();
                    }
                    catch
                    {
                        // ignore
                    }
                    pauseWatchCts.Dispose();
                }

                if (cancel.IsCancellationRequested)
                {
                    wasCancelled = true;
                    break;
                }

                // 自愈中断：不是用户取消，重新取链后用新直链继续（已下部分全部保留）。
                if (Interlocked.Exchange(ref selfHealNeeded, 0) == 1)
                {
                    selfHealCount++;

                    // 2026-11-22：与热切换路径共用同一套取链逻辑（池轮换优先、池里都在冷却才打接口）。
                    var pickedOuter = await ResolveNextLinkAsync().ConfigureAwait(false);
                    string healed = pickedOuter.Url;
                    bool fromPool = pickedOuter.FromPool;

                    if (!string.IsNullOrEmpty(healed))
                    {
                        currentUrl = healed;
                        // 轮换模式下始终单链：清掉多链配置，避免分片被取模摊到 N 条链上，
                        // 那等于并行消耗同一批突发窗口。
                        job.AlternateUrls = null;
                        cancelled = false;
                        healFailStreak = 0;
                        // 本轮换链前平滑峰值摸到过 5 兆 → 换链有效，清零；否则说明这条线路给不到 5 兆、救不回来，累计退避。
                        // ⚠️ 5 必须与上面 AbsoluteFloorBps 一致：那边降到 5 后，峰值 5~9 的轮次其实「有救」，再用 9 当判据会误判「换链无效」，neededStreak 被拉到 8/15、窗口越拖越长。
                        if (peakSmoothBps >= 5.0 * 1024 * 1024) healFutileStreak = 0;
                        else healFutileStreak++;
                        log?.Invoke(string.Format(
                            "降速自愈：{0}，继续续传（第 {1} 次，不限次数；池内 {2} 条）",
                            fromPool ? "已切池内下一条直链" : "已换新直链",
                            selfHealCount,
                            PoolLeft()));
                        continue;
                    }

                    // 没拿到链：记一笔，连续 3 次后把确认窗口从 6 秒拉到 30 秒。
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
                    // 「200 + 错误页」：过期直链不一定回 4xx，有些 CDN 直接回 200 加几十字节错误页，框架当正常下完、只有长度能看出来；必须走重新取链，否则用户看到「完成」但文件打不开。
                    long actualLen = TryFileLength(job.Dest);
                    // 2026-11-06（S0 观测）：收尾时把「应有长度 / 磁盘实际长度」一起记下，纯日志、零行为变化，让「假完成 / 进度与磁盘背离」现场可读，判定逻辑一行未动。
                    if (log != null && package.TotalFileSize > 0)
                    {
                        log(string.Format(
                            "收尾长度核对：应有 {0} 字节，实际 {1} 字节{2}",
                            package.TotalFileSize, actualLen,
                            actualLen < 0 ? "（读不到长度）"
                            : actualLen == package.TotalFileSize ? "（一致）" : "（不一致，走长度硬校验）"));
                    }
                    // 2026-12-04（T45）：共写模式没有合并阶段，预分配又让文件长度从第一秒就等于总长 —— 长度核对在共写下是「瞎的」，漏写一段也照样相等。
                    // 这里额外做「写入区间并集」审计，**只记日志、不判失败**：账本记的是「落盘层接受了」而非「已落盘」，刷盘超时可能丢包，直接判坏会把正常文件判坏、触发无限重下；等真机数据证明零误报再升级成判据。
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
                    // 🚨 2026-12-03（T08）：-1 = 文件不存在（TryFileLength 用 FileInfo，不打开文件）。
                    //    原来的 `actualLen >= 0 &&` 会把「文件没了」当成「下载成功」直接放行。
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
                    else
                    {
                        // 本次尝试成功，记住总长（后面做长度硬校验）并跳出重试循环。
                        expectedTotal = package.TotalFileSize;
                        break;
                    }
                }

                // ── 直链自愈判定：只有「签名/授权过期」类错误重取链才有意义，DNS 失败 / 磁盘写失败 / 校验不符重取一万次也没用。
                // 首次失败才知道真实总长（DownloadJob 无大小字段），先按保守假设算一次上限，之后每次失败按实测速度重算。
                if (!maxRefreshesSized)
                {
                    maxRefreshesSized = true;
                    maxRefreshes = ComputeMaxLinkRefreshes(package.TotalFileSize, 0);
                }
                else
                {
                    // 🚨 按实测速度重算上限（2026-10-30）。固定按 2 MB/s 估会让低速大文件
                    //    在中途耗尽刷新次数，表现成「下到一半就说直链失效」。
                    double elapsedSecs = sw.Elapsed.TotalSeconds;
                    long doneBytes = TryFileLength(job.Dest);
                    if (elapsedSecs > 5.0 && doneBytes > 0)
                    {
                        maxRefreshes = ComputeMaxLinkRefreshes(
                            package.TotalFileSize, doneBytes / elapsedSecs);
                    }
                }

                // 刷新后几秒内又挂 = 不是 TTL 到期，别再浪费刷新次数。
                if (attemptSw.Elapsed.TotalSeconds < QuickFailWindowSeconds)
                {
                    quickFailStreak++;
                }
                else
                {
                    quickFailStreak = 0;
                }

                LinkRefreshReason reason = ClassifyLinkError(failure);

                // 停滞只给一次换链机会：等一次就是 6 分钟，救不回来的线路反复重试等于让用户干等几小时；第二次直接走失败出口，文案写清「进度已保留，点重试接着下」，决定权交回用户。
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
                        // 签名错误说明这一批直链真的过期了，池子里剩下的同批链也不可信，清空池子免得下一轮自愈切到同样失效的链上。
                        lock (linkPoolGate)
                        {
                            linkPool.Clear();
                            linkPoolCursor = 0;
                        }
                        // 不清空 package：进度在 .geziresume 里，下一次尝试会自动接续。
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

            // 循环退出后把最后一轮的包也放掉（成功路径下 Storage 已被 OnDownloadFileCompleted 释放，
            // 这里是幂等的兜底；失败/取消路径下就靠这一句收尾）。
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

            // 收尾硬校验：内容哈希由 IfRangeValidator 在框架内部做过（没给哈希则 Skip），但「长度是否等于源大小」必须再确认 —— 历史教训（verify1017）：分片长度涨上去了、目标文件长度却对不上，只比内容不比长度看不出来。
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
            // 2026-11-01（用户要求）：这里**不能**再带「完成」二字。Message 会一路传到 DownloadScheduler.Report(…, JobState.Completed, res.Message) → JobUpdate.Error → TaskItem.Error，
            // 而 TaskItem.DetailText 完成分支是 StatusText + " · " + Error、StatusText 已是「完成」⇒ 界面成了「完成 · 完成，平均 1.66 MB/s」，同一个词出现两次。
            // 现在只返回**附加信息**（平均速度），拼接交给 DetailText，最终显示「完成 · 平均 1.66 MB/s」。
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
            // 全局限速器按总速率设置，所有分片共享一个令牌桶。
            // 原来是「总速率 ÷ 并发数」每片各一份，跑不满的分片会把额度浪费掉。
            GlobalRateLimiter.Instance.SetRate(job.MaxTotalSpeedBytes);

            // 设了限速才开 AIMD：目标就是用户设的那个速度。
            // 没设限速说明用户"能吃多快吃多快"，那就别用闭环压着。
            H2ChunkTransport.EnableAimd(job.UseH2 && job.MaxTotalSpeedBytes > 0);

            // 2026-11-21：把本次任务并发档位告诉 h2 通道，它据此决定开几条连接。h2 吞吐 = 连接数 × 连接窗口 ÷ RTT，连接数由「并发 ÷ 96」填满；
            // 不传则池固定 8 条，1024 档会被硬封在 768 路（8 × 96）排队。
            // T34：传 eff（调度器真正租到的并发），不要传 MaxParallelCount（**设置上限**，可能远大于实得：按它建池会白开连接、白付 TCP+TLS 握手、让服务端误判并发意图）；eff 已经过网盘租约 + 全局预算两层夹取，「池参数从预算推导」也顺带成立。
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
            // Cookie 与 Origin 走 Headers：ChunkDownloader.BuildChunkRequest 从这里读，而 CookieContainer 还要按域匹配（夸克/UC/阿里/迅雷四个域各不相同，容易漏）。
            // 2026-11-22：优先向宿主要「最新 Cookie」（会话续期后 __puus 会换）；宿主返回 null 表示「当前账号已不是创建任务时的那个，别给新的」，
            // 这时退回任务快照 —— 宁可继续用旧账号的凭证，也不能拿别人的。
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
                    // 回调异常绝不能影响下载：用快照继续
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
            // Accept 是 WebHeaderCollection 的受限头，只能走强类型属性，
            // 直接 Headers["Accept"] = ... 会抛「必须使用适当的属性或方法修改"Accept"标头」。
            request.Accept = "*/*";

            // 2026-11-05：把该网盘的客户端额外头透传到数据面 —— 原来下载层只有 UA/Referer/Origin/Cookie 四个头、取链层却带完整浏览器头，身份自相矛盾。
            // 这些头经 ChunkDownloader.BuildChunkRequest 的 ExtraHeaders 原样发出，无需改动下载引擎。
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

            // 2026-11-05：顺序写重排窗口按并发数自适应 —— 默认 32 MB 在 256/512 路下太小（每连接 64 KB 缓冲，256 路两轮塞满；头部某片慢就全员背压，用户看到「下了几兆突然卡着不动」），
            // 窗口放大到至少「并发 × 512 KB」（上限 128 MB），给慢片留等待余量；⚠️ 只在**顺序写**且调用方没显式指定（0）时生效，共写不走 SequentialWindowBytes，不受影响。
            // ⚠️ 这是内存上限而非预分配：顺序写本来就永不预分配文件长度，放大窗口不占磁盘，只在乱序数据堆积时多用内存。
            long effWindow = sequentialWindowBytes;
            if (storageMode == StorageMode.Sequential && effWindow <= 0)
            {
                // 2026-11-22：公式抽到 DownloadSizing，分片规划要用同一份（片长 ≤ 窗口/并发）。
                effWindow = GeZi.Core.Support.DownloadSizing.SequentialWindowBytes(eff);
                // 上限按并发分档（128 / 256 / 384 MB），公式在同名纯函数里。
                // 窗口太小会背压（「冲到一半卡住不动」），太大则纯属白占内存。
            }

            // 机械盘必须放大写合并批次（2026-10-24 补的缺口）：批次上限 64 时 512 条连接每批只凑到 64 个不同位置的孤立包、排序后仍 64 段 —— 每 4 MB 就要 64 次寻道（HDD 约 10 ms/次），理论上限约 6 MB/s，并发越高越糟；
            // 放大到 512 个 / 64 MB 后同连接连续读出的多个 64 KB 能在批内拼成 1 MB 级长段，寻道次数降一个数量级。固态盘没有寻道代价，保持默认 64 / 16 MB 即可（省内存）。
            // 2026-11-21：改用 TreatsAsHdd —— 探测失败也按机械盘走大批次，拿不准时给保守的机械盘参数比给固态安全（见 DiskMedia.TreatsAsHdd）。
            bool hdd = DiskMedia.TreatsAsHdd(job.Dest);

            // 2026-11-14：给内存写缓冲**设上限**，超了就背压生产端（以前永不背压）。原实现 MaximumMemoryBufferBytes 保持 0 ⇒ ConcurrentPacketBuffer.BufferSize 取 long.MaxValue ⇒ StopAddingIfLimitationExceeded 永不触发：
            // 写盘跟不上（机械盘 6 MB/s）时队列无限增长、内存涨到几 GB（「卡顿 / 内存暴涨」，严重时 OOM）；网络 24 MB/s 而盘只写 6 MB/s 时差额 18 MB/s 全堆内存，100 秒就是 1.8 GB —— 用户实测「越下越卡」的直接来源。
            // 设限后：队列满 → 生产端（worker 的 TryAdd）等写盘腾空间 → 下载速度自动降到磁盘速度，不卡、不 OOM、速度不假高（进度与磁盘真实写入一致）。
            long memBufferBytes = GeZi.Core.Support.DownloadSizing.MemoryBufferBytes(hdd);

            return new DownloadConfiguration
            {
                ParallelDownload = true,
                ChunkCount = eff,
                ParallelCount = eff,
                MaximumMemoryBufferBytes = memBufferBytes,
                // 0 = 不限速（setter 会把 <=0 归成 long.MaxValue）。
                // 用户开了「全局限速」时由这里压住出口带宽，家里其他设备才不被拖死。
                MaximumBytesPerSecond = job.MaxTotalSpeedBytes,
                // 64 KB 读缓冲：实测 64 KB / 256 KB / 1 MB 三者速度无差别，取中间值减少小包。
                BufferBlockSize = 64 * 1024,
                // 必须显式设：bezzad 默认 1000ms，慢一点的连接会被判超时反复重试。
                Timeout = 15000,
                RequestConfiguration = request,
                Planner = AdaptiveChunkPlanner.Instance,
                // UC 的 CDN 按 TLS ClientHello 指纹拦 SChannel，必须走 OpenSSL 桥；
                // 其余网盘的 CDN 不查指纹，走原生 HttpWebRequest 更快。
                Transport = job.UseH2
                    ? (IChunkTransport)H2ChunkTransport.Instance
                    : job.UseOpenSsl
                        ? (IChunkTransport)OpenSslChunkTransport.Instance
                        : HttpChunkTransport.Instance,
                StorageMode = storageMode,
                SequentialWindowBytes = effWindow,
                // 必须预分配（2026-10-24 修的真 bug，直接决定「边下边看」能不能用）：不预分配时目标文件长度 = 已写入最大偏移 —— 播放器看到的是一截不完整文件、读不到末尾 moov 索引，
                // 下到 30% 点播放仍报「无法播放此文件」。预分配后文件从第一秒就是完整尺寸，moov 优先写进去就能立刻播；代价是磁盘立刻占用完整大小（大厂下载器全都这么做）。
                ReserveStorageSpaceBeforeStartingDownload = true,
                EnableSlowChunkPreemption = true,
                // 播放优先级（边下边看）必须走队列路径，见 EnablePlaybackPriority 的注释。
                EnablePlaybackPriority = true,
                // ★ 末段补片粒度（2026-11-01 新增，解决「最后阶段严重掉速、只用极少线程」）：与 PreemptMinBytes（512KB 慢片抢占）刻意分开，收尾剩下的大片要能切得比 512KB 更细才能填满空闲 worker；依据 refs/YunX 的 ElasticAllocator（尾部压到 remaining/workers，下限 MIN_TAIL_BLOCK = 64KB）。
                // 2026-11-14：**这行原来写 256KB，是把上游修复整个覆盖掉的 bug** —— DownloadConfiguration._tailRefillMinBytes 已在 2026-11-08（提交 9846055）从 256KB 降到 64KB 并写明「修回归不是调参」，
                // 但本行是 2026-10-29 五层重构（提交 6f0299b）留下的老值，一路覆盖回 256KB ⇒ 那次修复线上从未生效：2026-11-07 分片公式改造后常规片长 128KB，TryRefillTail 门槛 `maxRemain / 256KB < 2 → return false`，128KB 片算出 0 份 ⇒ 收尾一刀切不出、末段退化成「剩余片数 × 单连接速度」、界面卡 99.x% 磨很久。⇒ 必须与 DownloadConfiguration 默认一致（64KB，也是 refs/YunX MIN_TAIL_BLOCK 实测值）。
                TailRefillMinBytes = 64L * 1024,
                // 慢连接看门狗：低于 16 KB/s 持续 10 秒就断开重连（换新 TCP）。实测（8MB/8 线程，首连接 8 KB/s、其余 60 KB/s）：关闭 126.6 秒 vs 开启 22.5 秒（快 5.6 倍）；全部正常时（60 KB/s 均速）17.5s vs 17.4s 无误伤；LowestSpeedLimit = 0 即完全关闭。
                // 2026-11-05：绝对下限**按网盘分档**，不再写死 16KB/s —— 阿里/UC 是「单 IP 总配额」限流，256 路摊下来每路只有 10 KB/s，用 16KB/s 会把全部连接判慢、151 次重连全打在同一件事上（用户实测日志）；job.SlowFloorBps = 0（自检/老路径）时退回引擎默认 16 KB/s。
                // h2 必须用另一把尺子（见文件顶部 H2SlowFloorBps）：h1 下一条连接 = 一个分片，12KB/s 就是连接吞吐；h2 下一条连接扛几十条流，单流 = 连接吞吐 ÷ 流数，512 路摊在 8 条连接上单流本来就只有 10KB/s 上下 ⇒ 用 12KB/s 会把 95% 分片判慢，重连/抢占风暴反而打爆连接。
                LowestSpeedLimit = job.UseH2
                    ? H2SlowFloorBps
                    : (job.SlowFloorBps > 0 ? job.SlowFloorBps : 16L * 1024),
                LowestSpeedLimitSeconds = 10,
                MaxSpeedReconnects = 3,
                // 2026-11-22 已撤销「同主机 1500ms 退避」：用户实测共写 512 路时「慢连接换连接（1500ms 退避）」成片出现（同类 163 / 350 条已合并），每次换完空等 1.5 秒 —— 512 路每 10 秒换一轮 = 15% 并发时间在退避，纯拖慢。
                // 重连次数交给 MaxSpeedReconnects（每片 3 次）与全局限速闸门约束。
                SlowReconnectDelayMs = 0,
                // 整体限速判定（2026-11-05 恢复老引擎的机制）：
                // 大多数连接同时低于阈值 → 是服务端按 IP 的整体配额低，抢占无用。
                OverallSlowMinSamples = 4,
                OverallSlowHoldMs = 30_000,
                PreemptEndgameInflight = 3,
                // 同上：抢占用的绝对下限也换尺子。实测日志「分片慢速：488/512 · 阈值 12.0 KB/s」就是这行顶出来的 —— max(12KB/s, 中位数×0.5) 里中位数只有 10KB/s，永远取到 12KB/s。
                // 降到 2KB/s 后判据由「中位数 × PreemptSpeedRatio」主导：全员 10KB/s → 阈值 5KB/s → 全员合格，真掉队的照抓。
                PreemptMinBps = job.UseH2 ? H2SlowFloorBps : 12L * 1024,
                // 2026-11-21：h2 下把「慢」的相对判据压到地板，实质停掉抢占。理由：抢占收益建立在「换一条 TCP 可能落到更快边缘节点」（h1 模型，一条连接一个分片）；
                // h2 下 512 个分片只压 8 条 TCP，AcquireAsync 换到的永远是这 8 条之一，取消一个流再开一个流、物理链路半点没变，慢是连接当前带宽分配决定的，重连不可能变快。
                // 而每次都有实打实代价：取消 h2 流要发 RST_STREAM，512 路下十几二十个流同时被抢 = 一串 RST 砸向同一台 Tengine，服务端判客户端异常回 GOAWAY、整条连接剩余流一起失败，HttpRequestException 又把整轮任务带走（见 ExceptionHelper）。相对判据取 0.01：中位数 24KB/s 时阈值 = max(2KB/s, 240B) = 2KB/s，只回收真卡死的流、不误伤正常波动；h1 保持 0.34 不变。
                PreemptSpeedRatio = job.UseH2 ? 0.01 : 0.34,
                // 2026-11-21：h2 下停用「相对动态阈值」，只保留 4KB/s 死亡地板。看门狗原来是「中位数 × DynamicSlowRatio(0.5)」，512 路时中位数约 32.5KB/s 算出 16.25KB/s —— 日志「分片 9 速度 8354 B/s 低于下限 16253 B/s」就是它；
                // 而 h2 下一条 TCP 扛六十多条流，单流 8KB/s 是这条连接当轮带宽分配的结果，不是流坏了；杀掉重连换的还是这 8 条之一，纯属空转，还向服务端发 RST_STREAM、正是把连接搞崩的起点。
                // 设为 0 后 EffectiveFloor 退回 absoluteFloor（2KB/s）与 DeathFloor（4KB/s）取大 = 4KB/s，只有真正低于 4KB/s 的流才叫死；「连接整体烂了」由 H2ChunkTransport 的连接级看门狗识别，那才是有效换连接。
                DynamicSlowRatio = job.UseH2 ? 0 : 0.5,
                ResumeStore = FileResumeStore.Instance,
                Validator = IfRangeValidator.Instance,
                // 2026-11-04：源文件指纹写入 .geziresume 的 sourcekey 行，续传加载时比对 —— 不一致说明同一路径换了源文件，必须整份作废重下（否则拼出「长度对、内容坏」）；空串 = 调用方没提供 → 不校验，退回按 TotalBytes 判；哈希元数据是否可信决定收尾跑不跑全量哈希。
                // 2026-11-14：目前**只有夸克**的 md5 与真实内容不符（2026-10-24 全量逐字节比对坐实：本地与服务器一致，但都不等于接口声称的 md5）。对它跑全量 SHA-256 唯一结果是「算出不符 → 抽样 → 判元数据不可信 → 放行」、结论恒可用，代价 22GB 顺序读（托管 SHA-256 100~200 MB/s）= 110~220 秒、用户见「卡在 99%」⇒ 夸克 TrustExpectedHash = false，改走「分片覆盖校验 + 4 段抽样逐字节复核」，判得更严且不读全文件。
                // ⚠️ UC 曾被一并划入，理由只是「和夸克同协议族」—— 复查发现实测证据其实是夸克的、UC 从未同等比对，且 UC 日志出现过「内容校验：MD5 校验通过」；按 AGENTS.md 一·6 / 一·8 不许把推断当事实，UC 已移出（恢复全量哈希）。阿里/迅雷哈希准保持 true；PanKind 是 int（引擎不认识具体网盘），0 = Quark；判据抽到 Core 的 DownloadSizing.TrustsExpectedHash，自检可直接断言、运行期与自检不会漂移。
                TrustExpectedHash = GeZi.Core.Support.DownloadSizing.TrustsExpectedHash(job.PanKind),
                // 快速校验（设置页「严格校验」默认关）：QuickVerify=true → 下载完成后只做「分片覆盖 + 长度」（毫秒），跳过全量哈希与网络抽样；
                // false → 恢复旧行为（夸克抽样、UC/阿里/迅雷全量哈希）。
                QuickVerify = !job.StrictVerify,
                SourceKey = job.SourceKey ?? "",
                ExpectedMd5 = expectedMd5 ?? job.Md5,
                ExpectedSha1 = expectedSha1 ?? job.Sha1,
                ExpectedSha256 = expectedSha256 ?? job.Sha256,
                // 机械盘：512 个包 / 64 MB 一批（见上面 hdd 的说明）；固态盘用默认 0 = 64 / 16 MB。
                // 2026-11-07：取值改从 Core 的纯计算常量读，数值逐字不变，只为让这批参数被自检钉死（防未来改坏共写实测达标的主路径）。
                BatchMaxCount = hdd ? GeZi.Core.Support.DownloadSizing.HddBatchMaxCount : 0,
                BatchMaxBytes = hdd ? GeZi.Core.Support.DownloadSizing.HddBatchMaxBytes : 0,
                // 🚨 2026-11-07：注入「删除并移除」意图查询，取消分支据此不再写续传快照。
                //    默认 false，普通暂停/取消行为逐字不变。
                IsDeleteRemoveRequested = () => job.DeleteAndRemoveRequested,
                // 2026-11-07：每个**任务**一个容忍闸门，绝不跨任务共享 —— 共享会让 A 任务的偶发 200 累加到 B 任务上、把好好的任务作废。
                // 语义见 RangeDowngradeGate：窗口内 ≤3 次只重试，超过才判致命。
                RangeDowngrade = new GeZi.Core.Support.RangeDowngradeGate(),
                // 多直链分流：分片按起点取模分给不同直链，各吃各的额度。
                AlternateUrls = job.AlternateUrls,
                // 分链速度统计：引擎每读一块就记在对应链上，这里做窗口差分。
                LinkCounter = linkCounter,
                // 2026-11-22：把宿主取链回调交给引擎 —— 分片撞到 401/403/412 时就地换条链继续，而不是整轮失败、外层重建服务实例（那样速度曲线与连接车道会被打回 0，用户看得出「又重来了」）。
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
                            // 服务已结束时调用 Pause/Resume 可能抛，忽略。
                        }
                    }
                    // 2026-10-28：轮询间隔 100ms → 25ms，这是「点了暂停没反应」三段延迟的第一段：① 这里发现「该暂停」最多等一个轮询周期；
                    // ② service.Pause() 后 worker 要等当前 64KB 读完才走到 ChunkDownloader.ReadStream 顶部的 WaitWhilePausedAsync；③ 写队列已缓冲数据还会继续落盘（ConcurrentStream 没有暂停概念）。
                    // 25ms 让第一段基本不可感知（100ms 叠上后两段就是用户说的「慢半拍」）；开销几乎 0（25ms 定时循环，Pause 只在状态变化时才真正调用）。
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

            // 「200 + 错误页」是我们自己造出来的伪异常，没有状态码可看，直接认它。
            if (ex is LinkLengthMismatchException)
            {
                return LinkRefreshReason.LengthMismatch;
            }

            // 停滞看门狗：同样没有状态码，但现象等价于「这条链已经取不动数据了」。
            // 换一张链是唯一可能自救的动作，所以归进可重新取链这一类。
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
                // 框架内部有时把状态码拼进消息（例如「HTTP 403 ...」），退回解析。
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

            // 每次刷新实际能撑的时长按 TTL 的 75% 算，留 25% 余量避免贴着过期边界失败。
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
                // 释放失败不影响已经决定的结局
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

                // 没有 HTTP 响应 = 根本没连上（DNS / TCP / TLS / 超时）。这条分支以前是漏的：直接落到最下面的 return ex.Message，界面上出现「未能解析此远程名称: 'dl-pc-sz-cf.pds.uc.cn'」这类英文原文。
                // 注意 WebException 继承 InvalidOperationException（不是 IOException），不会掉进下面的「写盘失败」分支 —— 必须在 WebException 分支内处理干净。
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

            // 2026-11-21：程序集加载失败必须先于 IOException 判断。安装包缺 DLL 时抛 FileNotFoundException / FileLoadException，二者都继承 IOException、会被贴上「写盘失败」前缀 ——
            // 用户一点下载就报「写盘失败：未能加载文件或程序集 System.Net.Http.WinHttpHandler」，然后去查磁盘、查权限，而真正原因是**安装包不完整**；这与 issue #18 同病根：归类太粗，把一个层的问题说成另一个层的问题。
            // 这类错误重试一万次也不会好，必须说清楚让人重新解压。
            if (ex is FileNotFoundException || ex is FileLoadException
                || ex is BadImageFormatException || ex is TypeLoadException)
            {
                return "缺少运行库文件：" + ex.Message + "（安装包可能不完整，请重新解压后重试）";
            }

            if (ex is IOException)
            {
                // 2026-11-14 修 issue #18：原来这里无条件写「写盘失败：」，但 .NET Framework 的 ConnectStream 读响应体时抛的也是 IOException「无法从传输连接中读取数据: 连接已关闭。」——
                // 那是**网络断开**、与磁盘无关，套「写盘失败」会让人去查磁盘空间、换盘白折腾；现在只有真·磁盘错误才说「写盘失败」，传输层断开照实说网络问题。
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
