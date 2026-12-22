using GeZi.DownloadEngine.Framework.Extensions.Helpers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Planning;
using GeZi.DownloadEngine.Resume;
using GeZi.DownloadEngine.Storage;
using GeZi.DownloadEngine.Validation;
using GeZi.DownloadEngine.Transport;
using GeZi.DownloadEngine.Media;

namespace GeZi.DownloadEngine.Framework;

public class DownloadService : AbstractDownloadService
{
    public DownloadService(DownloadConfiguration options) : base(options) { }
    public DownloadService() : base(null) { }

    /// <summary>
    /// 暂停：除了让 worker 停止从网络读，还要把共写模式的**写盘队列**一起刹住。
    /// <para>
    /// 🚨 2026-10-28 补：原来只调基类的 Pause()，worker 停了但
    /// <c>ConcurrentStream</c> 的 Watcher 线程毫不知情，会继续把队列里积压的
    /// 数据（最多一个 16 MB 写合并窗口）全部写进磁盘。
    /// 用户看到的就是「点了暂停，磁盘还在写、文件还在变大」，体感上等于没暂停。
    /// </para>
    /// <para>
    /// 顺序写模式没有独立写线程（worker 自己同步写），不受影响。
    /// </para>
    /// </summary>
    public override void Pause()
    {
        base.Pause();
        try
        {
            var shared = Package?.Storage as SharedFileStorage;
            shared?.PauseWrites();
        }
        catch
        {
            // 释放→忽略；PauseToken 保底
        }

        // 2026-12-13：停写队列不够，网络须即断：100KB/s 数分钟排空 ⇒ 暂停仍下；在飞片打「强制换连接」，ReadStream 下轮断，Chunk.Position 续传零重下。
        try
        {
            var active = _activeChunks;
            if (active != null)
            {
                foreach (var kv in active)
                {
                    Chunk c = kv.Value;
                    if (c != null && !c.IsDownloadCompleted()) c.RequestForcedReconnect();
                }
            }
        }
        catch
        {
            // 无 active→退回闸门式暂停
        }
    }

    /// <summary>恢复：worker 与写盘队列一起恢复。</summary>
    public override void Resume()
    {
        try
        {
            var shared = Package?.Storage as SharedFileStorage;
            shared?.ResumeWrites();
        }
        catch
        {
            // 释放→不恢复写盘；PauseToken 保底
        }

        base.Resume();
    }

    /// <summary>
    /// 顺序写模式下默认优先下载的「头部窗口」长度（字节）。
    /// <para>
    /// 2026-11-05：用于消除队头阻塞 + 实现边下边看。取 16 MB：
    /// 播放器一般只需要开头几 MB 就能起播，16 MB 既够用又不会把
    /// 后面所有连接都饿死（每轮监控都会重新按 _flushed 推进窗口）。
    /// </para>
    /// </summary>
    private const long SequentialHeadPriorityBytes = 16L * 1024 * 1024;

    // 阶段3：续传+校验
    private string _resumeKey;

    /// <summary>
    /// 上一次成功保存时的「进展签名」（见 <see cref="ProgressSignatureOf"/>）。
    /// 为 0 表示还没存过（或刚清空过续传），下一次必须真存。
    /// </summary>
    private long _lastResumeSignature;

    private string _validatorValue = "";

    /// <summary>
    /// 2026-11-04：源文件指纹（本地算的，不依赖服务端响应头）。
    /// <para>
    /// 格式：<c>总长|网盘类型|源文件Fid</c>。写入 .geziresume 的 <c>sourcekey</c> 行，
    /// 续传加载时与本次任务比对 —— 不一致说明「同一目标路径换成了另一个源文件」，
    /// 必须整份作废重下，否则会拼出「长度对、内容坏」的成品。
    /// </para>
    /// <para>
    /// 空串 = 调用方没提供（老代码路径 / 自检），此时不做这项校验，退回按 TotalBytes 判。
    /// </para>
    /// </summary>
    private string _sourceKeyValue = "";

    // 2026-11-08：md5 不可信缓存（进程级）。夸克 getDownloadUrl md5 不符而内容完好，同一 SourceKey 恒如此。首次抽样一致即记指纹，后续同源跳过。key=SourceKey（空则 ExpectedMd5）。重启失效。
    private static readonly ConcurrentDictionary<string, byte> Md5Untrusted =
        new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

    private CancellationTokenSource _resumeSaveCts;
    private Task _resumeSaveTask;

    // ---- 停滞看门狗（2026-11-22，issue #33）：直链失效→CDN 反复拒末几片，无 4xx、重试无终点 ⇒ 停 99.x% 八分钟，只能杀进程。
    // 判据取产物级（已收字节）：卡 ReadAsync 无请求事件，只看字节涨否。
    // 挂续传心跳：唯一不依赖数据流、每秒醒的循环。
    private const int StallAbortSeconds = 360;
    private long _stallLastBytes = -1;
    private DateTime _stallLastAdvanceUtc = DateTime.UtcNow;
    private bool _stallAbortRequested;

    // ---- 抢切断片：改原片 End、后半段作新 Chunk 入队，但 Package.Chunks 为规划期数组 ⇒ 保存只读它则空洞 ⇒ ResumeState.IsUsable() 判不连续 ⇒ 整份续传丢弃（实测取消后无 .geziresume）。故单独登记、保存时合并。
    private readonly ConcurrentDictionary<string, Chunk> _splitChunks =
        new ConcurrentDictionary<string, Chunk>(StringComparer.Ordinal);

    /// <summary>
    /// 上一次全量汇总 <see cref="_splitChunks"/> 的时刻（Environment.TickCount，毫秒）。
    ///
    /// <para>
    /// 🚨 2026-11-14：尾巴分片的片长从 256KB 降到 64KB 后，末段可以切出上千片，
    /// 而进度回调是**每写 64KB 触发一次**（满速 24 MB/s ≈ 每秒 375 次）。
    /// 每次都全量遍历 <see cref="_splitChunks"/> 是纯浪费 CPU —— 它只影响
    /// <see cref="DownloadPackage.ExtraReceivedBytes"/> 这个显示用的统计值，
    /// 不参与任何下载/完成判定，所以完全可以按时间节流。
    /// </para>
    /// </summary>
    private int _extraRefreshedAtMs;

    /// <summary>尾巴分片汇总之最小间隔（毫秒）。进度显示不需要更高频。</summary>
    private const int ExtraRefreshIntervalMs = 500;

    /// <summary>
    /// 分片表读写的互斥锁（2026-11-01，续传可靠性方案 A）。
    /// <para>
    /// 🚨🚨 为什么必须有它：<c>TrySplitChunk</c> / <c>TrySplitChunkTail</c> 的动作是两步 ——
    /// ① <c>chunk.End = mid</c>（把原片改短）；② <c>_splitChunks[tail.Id] = tail</c>（登记新片）。
    /// 这两步**不是原子的**。若保存快照恰好落在两步之间，快照里就是
    /// 「原片变短了 + 新片不在」→ 分片表出现一个空洞 →
    /// <c>ResumeState.IsUsable()</c> 判不连续 → **整份续传被丢弃 → 从零重下**。
    /// </para>
    /// <para>
    /// 实测证据（用户日志 2026-11-01）：6 次空洞全部**恰好 524288 字节 = 512 KiB**，
    /// 起点全部落在 X.5 MiB，时间点全在下载开始后 1~6 秒 ——
    /// 512KiB 正是 <c>PreemptMinBytes</c> 的默认值，说明就是切分瞬间被快照撞上了。
    /// </para>
    /// <para>
    /// 锁内只做「改 End + 登记新片」这一组极短的操作，不含任何 I/O，
    /// 因此不会影响下载吞吐（实测每任务切分几十次，每次微秒级）。
    /// </para>
    /// </summary>
    private readonly object _chunkTableLock = new object();

    /// <summary>
    /// 保存快照期间**暂停切分**（2026-11-01，续传可靠性方案 E）。
    /// <para>
    /// 锁（方案 A）已经保证了「改 End + 登记新片」的原子性，但保存本身要遍历全表、
    /// 调 <c>FlushAsync</c>、裁剪 Position，耗时可能几十毫秒。
    /// 这段时间里切分线程会一直阻塞在锁上 —— 与其阻塞，不如让它们**直接跳过这一轮**：
    /// 切分本来就是「下次再切也行」的优化，跳过一轮对吞吐没有可感知影响，
    /// 却能让保存更快完成，进一步降低撞进中间态的概率。
    /// </para>
    /// </summary>
    private volatile bool _chunkSplitPaused;

    /// <summary>
    /// 末段补片的串行闸门。
    /// <para>
    /// 队列空时会有**多个 worker 同时**调 <c>TryRefillTail</c>，若不串行，
    /// 两个线程可能拿到同一个 victim 各切一刀 —— 第二次切分基于已被改小的 End，
    /// 区间计算就会错乱。锁内只做 List/Dictionary 遍历与一次入队，不含 I/O。
    /// </para>
    /// </summary>
    private readonly object _tailRefillGate = new object();

    /// <summary>
    /// 「整体限速」判定器（状态机）。
    /// <para>
    /// 抽成独立类型不是为了好看，是为了**能自检**：<see cref="PreemptRound"/> 需要真实分片、
    /// 真实连接、真实计时器才能跑，而判定规则本身是纯逻辑（样本数 / 慢数 / 是否收尾 / 时间）。
    /// 抽出来之后自检可以覆盖「粘滞窗口」「收尾期豁免」「样本不足不判定」这些边界，
    /// 不必起真实下载。
    /// </para>
    /// </summary>
    private readonly OverallSlowGate _overallSlow = new OverallSlowGate();


    /// <summary>
    /// 当前允许的**在飞连接上限**（0 = 尚未接管，等于不限）。
    /// <para>
    /// 🚨 2026-11-08 第二次修正：原来这里是「连接数爬山」的目标值，实测零收益（日志只有 2 条、
    /// 两次都直接等于用户设的上限），已整段关闭。现在改由
    /// <see cref="UpdateEndgameCap"/> 接管：可领片数不够时把上限压下来，
    /// 避免几千个 worker 空转抢 <c>_tailRefillGate</c> 锁拖慢真正在跑的那几十路。
    /// </para>
    /// <para>
    /// 🚨 为什么是「限制在飞数」而不是「改 worker 数」：
    /// worker 池是一次性 <c>Task.Run</c> 开满的（见 <c>workerCount</c>），
    /// 运行中无法增减。所以降连接只能让多余 worker 在取片前排队等待 ——
    /// 效果等价（真正在跑的连接数就是 <see cref="_liveWorkers"/>），
    /// 而且完全不打扰已经在跑的那些连接（不重连、不重排分片、续传零影响）。
    /// </para>
    /// </summary>
    private volatile int _climbCap;
    /// <summary>
    /// 「未下满被回队」观测日志的上一次输出时刻（<see cref="Environment.TickCount"/>）。
    /// 只用于 15 秒节流，不参与任何判定。
    /// </summary>
    private long _lastPartialRequeueLogTicks;

    /// <summary>
    /// 当前在飞分片（由 ParallelDownloadWithPreemption 维护）。暂停时用它立刻断流。
    /// 2026-12-13：闸门式暂停只挡住「下一次读」，而限速期每条在途请求还剩几十 KB，
    /// 512 条加起来几十 MB，在 100 KB/s 的总量下要几分钟才排空 ——
    /// 用户看到的就是「点了暂停，网络和磁盘都还在动」。
    /// </summary>
    private ConcurrentDictionary<string, Chunk> _activeChunks;

    /// <summary>
    /// 收尾期**主动降并发**（2026-11-08 新增，取代已关闭的连接数爬山）。
    ///
    /// <para>
    /// 🚨 为什么必须降：分片表是下载开始前一次性切完的**静态片**，片数固定。于是
    /// <c>在飞连接数 = min(目标并发, 可领片数)</c>，
    /// <c>可领片数 ≈ 总片数 × (1 − 进度)</c>。
    /// 442MB / 128KB 片 = 约 3380 片，设 2048 路时：
    /// 进度超过 1 − 2048×128KB/442MB ≈ 39% 之后片就开始不够分；
    /// 到 99% 只剩 4.4MB = 34 片，其余 2000 多个 worker 全部空转。
    /// </para>
    ///
    /// <para>
    /// 空转不是免费的：每个空转 worker 每轮都要抢 <c>_tailRefillGate</c> 锁、
    /// 遍历 active 找最大片 —— 几千个 worker 每秒数万次无效加锁，
    /// 真正在下载的那几十路反而抢不到 CPU（用户实测「卡 28 秒，暂停再恢复立刻跑完」）。
    /// </para>
    ///
    /// <para>
    /// 所以这里按「当前可领片数」把 <see cref="_climbCap"/> 压下来。它只限制**在飞上限**，
    /// 不重连、不重排分片、不动续传 —— 已经在跑的连接完全不受影响。
    /// 额外留 <see cref="RefillProbeHeadroom"/> 条余量，保证仍有空闲 worker
    /// 能走到 <see cref="TryRefillTail"/> 去切大片（否则降并发会把补片一起锁死）。
    /// </para>
    /// </summary>
    private void UpdateEndgameCap(ChunkQueue queue, ConcurrentDictionary<string, Chunk> active)
    {
        // 同 workerCount：多链并发按链放大，免收尾 512→256 丢优势。
        int linkCount = (Options.AlternateUrls != null && Options.AlternateUrls.Count > 1)
            ? Options.AlternateUrls.Count : 1;
        int target = Options.ParallelCount * linkCount;
        if (target < 1) target = 1;
        if (target > ChunkSplitter.MaxRealConcurrency) target = ChunkSplitter.MaxRealConcurrency;

        // 可领片数=在跑+排队（能喂几路）
        long afford = (long)active.Count + queue.Count;
        long cap = afford + RefillProbeHeadroom;
        if (cap > target) cap = target;
        if (cap < EndgameMinCap) cap = EndgameMinCap;

        int newCap = cap > int.MaxValue ? int.MaxValue : (int)cap;
        if (newCap == _climbCap)
            return;

        int old = _climbCap;
        _climbCap = newCap;

        // 仅真降目标下记一条：开局 cap=目标属常态；收尾只降不涨。
        if (newCap < target && (old == 0 || newCap < old))
        {
            _logger?.LogInfo(string.Format(
                "收尾期降并发：可领片数 {0}（在跑 {1} + 排队 {2}），目标 {3} 路，已把在飞上限压到 {4} 路以免空转抢锁。",
                afford, active.Count, queue.Count, target, newCap));
        }
    }

    /// <summary>
    /// 收尾期降并发的下限：再怎么收尾也不压到 64 路以下。
    /// 🚨 2026-11-08 实测：原来 4 路会把最后 1~2% 压成「只剩个位数片、
    /// 每个片靠 1 条连接下、这条连接被限速后反复重连磨 40 秒」（日志 12:59~13:00 段）。
    /// 抬到 64 保留「少空转抢锁」的好处，但绝不把最后一段逼成孤军奋战——
    /// 64 路足以让 TryRefillTail 把大片尾巴切碎后多路并行冲完。
    /// </summary>
    private const int EndgameMinCap = 64;
    /// <summary>
    /// 收尾守卫最多重开几轮下载（2026-12-10）。
    /// <para>
    /// 「全局没被取消」不等于「已经下完」：换链把全部未完成分片断流、掉队连接换连接
    /// 用尽额度之后，worker 循环会退出，而收尾只检查了取消。实测 90 GB 任务因此
    /// 把只差 262 KB 的分片送进校验，判失败并清掉续传（40.87 GB 作废）。
    /// 正常情况下一轮就补齐；给 3 轮是为了一次性事件（换链全断）留余量。
    /// </para>
    /// </summary>
    private const int VerifyGuardRounds = 3;

    /// <summary>
    /// 降并发时给「补片探针」留的余量：始终允许少量空闲 worker 越过上限去调
    /// <see cref="TryRefillTail"/>，否则降并发会把「切大片救收尾」这条路一起锁死。
    /// </summary>
    private const int RefillProbeHeadroom = 8;

    /// <summary>
    /// 把字节/秒格式化成「12.3 KB/s」这种人类可读形式。
    /// <para>只用于日志，不进界面 —— 界面速度格式化走 <c>Util.FormatSize</c> 那一套。</para>
    /// </summary>
    private static string FmtBps(double bps)
    {
        if (bps < 0) bps = 0;
        if (bps >= 1024 * 1024)
            return (bps / (1024.0 * 1024.0)).ToString("0.0") + " MB";
        if (bps >= 1024)
            return (bps / 1024.0).ToString("0.0") + " KB";
        return bps.ToString("0") + " B";
    }

    protected override async Task<Stream> StartDownload()
    {
        try
        {
            await _singleInstanceSemaphore.WaitAsync();
            _splitChunks.Clear();
            // 抢尾巴字节计数与阶段说明每轮归零，免上轮残留使进度开局 >0%。
            Package.ExtraReceivedBytes = 0;
            Package.Phase = null;
            // 看门狗计数每轮复位：实例复用，残留「已停滞」误报取消中止。
            _stallLastBytes = -1;
            _stallLastAdvanceUtc = DateTime.UtcNow;
            _stallAbortRequested = false;
            // 准备步皆网络往返、无进度，界面停帧似卡死；400ms 后显示，快则不闪。
            SchedulePhase("正在获取文件信息…");
            Package.TotalFileSize = await _requestInstances.First().GetFileSize().ConfigureAwait(false);
            Package.IsSupportDownloadInRange = await _requestInstances.First().IsSupportDownloadInRange().ConfigureAwait(false);
            // 探标识（ETag 优先，回退 Last-Modified）：① 每片 If-Range，变则 200 停手；② 判续传同文件。
            _validatorValue = await ProbeValidatorAsync(_globalCancellationTokenSource.Token).ConfigureAwait(false);
            // 2026-11-04：源指纹本地算；见 ResumeState.SourceKey 兜 Validator 空档。
            _sourceKeyValue = Options.SourceKey ?? "";
            CancelScheduledPhase();
            Package.Phase = null;

            // 续传命中用原分片表覆盖 Planner：否则 Position 错位、产坏文件。
            _resumeKey = Package.InMemoryStream ? null : Package.FileName;
            ResumeState resume = await LoadResumeAsync(Package.TotalFileSize, _validatorValue, _globalCancellationTokenSource.Token).ConfigureAwait(false);

            // 落盘层须在知「有无续传」后建：顺序落盘默认 FileMode.Create 清空目标，续传即删已下数据、分片表仍指旧偏移 ⇒「长度对、内容坏」。续传还须告「可信连续前缀」：ApplyResume 退回重下段为旧数据，若当已刷盘则重下数据被丢、worker 仍推 Position 到片尾。
            long safeOffset = resume != null ? SafeResumeOffset(resume) : -1;
            Package.BuildStorage(Options.ReserveStorageSpaceBeforeStartingDownload, Options.MaximumMemoryBufferBytes,
            _logger, Options.StorageMode, Options.SequentialWindowBytes, resume != null, safeOffset,
            Options.BatchMaxCount, Options.BatchMaxBytes, Options.SequentialFragmentMerge);
            ValidateBeforeChunking(resume);

            // 「moov 优先」：MP4 索引常在尾，先抓下写到正确偏移，下几 MB 即播。仅全新下载做，失败静默降级。须在主下载**前**（串行）、内部**并行分块**：放其后 → 连接吃满 CDN 单 IP 带宽，16 路只得残渣（45 秒仅 26%）；单连接串行 → 夸克 ~51KB/s，5.5MB 要 113 秒。现 16 路 ≈2 秒。
            if (resume == null && Options.StorageMode != StorageMode.Sequential)
            {
                // 2026-11-19：顺序写不参与边下边看。moov 优先是乱序写，机械盘上给顺序写塞远距离寻道；用户已明确顺序写不需边看。
                SchedulePhase("正在准备边下边看…");
                await TryFetchMoovFirstAsync(_globalCancellationTokenSource.Token).ConfigureAwait(false);
                CancelScheduledPhase();
                Package.Phase = null;
            }

            if (resume != null)
            {
                ApplyResume(Package, resume);
                ClampResumeToStoragePrefix(Package);
                _logger?.LogInfo($"续传命中：{resume.Chunks.Length} 片，已有 {resume.ReceivedBytes}/{resume.TotalBytes} 字节");
            }
            else
            {
                _chunkHub.SetFileChunks(Package);
            }

            StartResumeSaver();

            // start event after chunks
            OnDownloadStarted(new DownloadStartedEventArgs(Package.FileName, Package.TotalFileSize));

            if (Options.ParallelDownload)
            {
                await ParallelDownload(_pauseTokenSource.Token).ConfigureAwait(false);
            }
            else
            {
                await SerialDownload(_pauseTokenSource.Token).ConfigureAwait(false);
            }

            // 取消须显式转异常，勿指望 ParallelDownload 抛 OCE：bezzad ChunkDownloader 视「已取消」为单片失败，记 critical+chunk.FailoverCount 后正常返回 ⇒ WhenAll 完成、续走 ClearResumeAsync，续传当成功删（实测无 .geziresume）。
            _globalCancellationTokenSource.Token.ThrowIfCancellationRequested();

            // 2026-12-10 收尾守卫：未取消 ≠ 已下完。90GB 夸克、IP 限 100~200KB/s：换连接用尽、换链断未完成片后 worker 退出，只查取消 ⇒ 差 262KB 的片当完成。现未满再开一轮（最多 VerifyGuardRounds），仍不全抛 LinkStalledException（可续）。四网盘共用。
            for (int guardRound = 0; guardRound < VerifyGuardRounds && !AllChunksDone(); guardRound++)
            {
                _logger?.LogWarning("收尾守卫：仍有分片没有下满，继续下载（第 "
                    + (guardRound + 1) + "/" + VerifyGuardRounds + " 轮）");
                await ParallelDownload(_pauseTokenSource.Token).ConfigureAwait(false);
                _globalCancellationTokenSource.Token.ThrowIfCancellationRequested();
            }
            if (!AllChunksDone())
            {
                var incomplete = new LinkStalledException(
                    "还有分片没有下满（网络阶段提前结束），已保留续传记录，将重新取链接着下。");
                _logger?.LogError(incomplete, "收尾守卫：分片仍未下满，拒绝进入内容校验。");
                throw incomplete;
            }

            // 收尾：停存→终存→校验→清续传
            await StopResumeSaverAsync().ConfigureAwait(false);
            await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);

            // 校验前必排空落盘队列（2026-10-24 真 bug）：共写（SharedFileStorage→ConcurrentStream）由 Watcher 线程 WriteAsync 异步写，「片下完」只入队。不刷即校验=半截哈希⇒「长度对、内容错」，实测 sha 失败率 2/3。顺序写合并未等完校验必失败（长度 -1），先等合并。
            if (Package?.Storage is Storage.FragmentMergeStorage merging)
            {
                await WaitFragmentMergeAsync(merging).ConfigureAwait(false);
            }

            RefreshExtraReceivedBytes(force: true);
            SchedulePhase("正在写入磁盘…");
            var flushClock = System.Diagnostics.Stopwatch.StartNew();
            await (Package?.Storage?.FlushAsync(force: true) ?? Task.FromResult(true)).ConfigureAwait(false);
            flushClock.Stop();
            CancelScheduledPhase();
            _logger?.LogInfo("收尾：刷盘耗时 " + flushClock.ElapsedMilliseconds + " ms");

            // SHA-256 几百 MB 数秒、无网络
            RefreshExtraReceivedBytes(force: true);
            SchedulePhase("正在校验文件完整性…");
            var verifyClock = System.Diagnostics.Stopwatch.StartNew();
            VerifyOutcome verify = await VerifyContentAsync().ConfigureAwait(false);
            verifyClock.Stop();
            CancelScheduledPhase();
            _logger?.LogInfo("收尾：内容校验耗时 " + verifyClock.ElapsedMilliseconds + " ms");
            Package.Phase = null;

            // 哈希不符≠文件坏（2026-10-24 全量比对）：夸克 getDownloadUrl md5 与内容不符，本地=服务器；直接判损坏误杀。先抽样：全一致⇒元数据不可信，有差异⇒真损坏。
            if (verify.HashMismatch)
            {
                // 2026-11-08：同 SourceKey「哈希不符」结论进程级缓存 —— 夸克 md5 不可信是确定性的，首次抽样确认即套用。
                string md5CacheKey = string.IsNullOrEmpty(_sourceKeyValue)
                    ? (Options.ExpectedMd5 ?? "")
                    : _sourceKeyValue;
                bool cachedUntrusted = !string.IsNullOrEmpty(md5CacheKey)
                    && Md5Untrusted.ContainsKey(md5CacheKey);

                int check = CrossCheckMatched;
                if (cachedUntrusted)
                {
                    // 已确认元数据不可信→不抽样
                    _logger?.LogInfo("哈希不符（同一源文件已确认元数据不可信），跳过抽样复核，按文件可用处理。");
                }
                else
                {
                    // 复核是网络活、数秒；给可见阶段
                    SchedulePhase("正在复核文件内容…");
                    check = await CrossCheckAsync(_globalCancellationTokenSource.Token).ConfigureAwait(false);
                    CancelScheduledPhase();
                    Package.Phase = null;
                }

                if (check == CrossCheckDamaged)
                {
                    await ClearResumeAsync().ConfigureAwait(false);
                    throw new InvalidDataException(verify.Message);
                }
                // 2026-11-07：16 段全未取到补长度日志；不改放行（红线：校验不用 Fail 拦长度），只让「长度对内容坏」可读。
                if (check == CrossCheckUnverified)
                {
                    try
                    {
                        long realLen = !string.IsNullOrWhiteSpace(Package.FileName)
                            && System.IO.File.Exists(Package.FileName)
                            ? new System.IO.FileInfo(Package.FileName).Length : -1;
                        _logger?.LogInfo(string.Format(
                            "抽样复核未取到远端样本，本地长度为 {0} 字节，应有 {1} 字节；"
                            + "长度一致仅说明已刷盘，内容仍待用户打开确认。",
                            realLen, Package.TotalFileSize));
                    }
                    catch { /* 纯诊断：只为把本地长度写进上面那条日志，取不到就不写，放行结论不受影响。 */ }
                }
                else if (check == CrossCheckMatched)
                {
                    // 抽样一致⇒元数据不可信，记缓存复用
                    if (!string.IsNullOrEmpty(md5CacheKey))
                        Md5Untrusted.TryAdd(md5CacheKey, 1);
                }

                // 2026-11-14：三种结论分开，不再一律「文件可用」。CrossCheckUnverified 原也写「按元数据问题、可用」—— 未验证、仅长度对；日志「一致 0 段」紧跟「文件可用」，是以无法验证冒充通过。能证明才说可用，证不了明说未校验。
                if (check == CrossCheckMatched)
                {
                    verify = VerifyOutcome.Warn(
                        "内容已按服务器返回完整下载（抽样逐字节复核一致）；"
                        + "网盘接口给的哈希与实际内容不符，属元数据问题，文件可用");
                }
                else if (check == CrossCheckDamaged)
                {
                    // 上面已 throw，此处兜底，勿误写「可用」
                    verify = VerifyOutcome.Fail("抽样复核", "文件内容与服务器不一致（抽样逐字节复核发现差异）。请重新下载。");
                }
                else
                {
                    // 未校验：长度对、无内容证据。用 Skip（Skipped=true）非 Warn，便于上层单标。
                    verify = VerifyOutcome.Skip(
                        "未完成内容校验（抽样复核没能取到远端样本，可能是直链已过期或网络受限）；"
                        + "文件已按服务器声明的长度下完，但内容尚未逐字节确认，建议打开检查后再决定是否保留");
                }
            }

            if (!verify.Ok)
            {
                // 2026-12-10：区分「没下完」与「下错了」。覆盖不全（差几片/不连续/长度不足）数据没问题，**绝不能清续传**，否则 90GB 到 40GB 因差 262KB 整份作废。真损坏仍作废。
                if (verify.Resumable)
                {
                    var incomplete = new LinkStalledException(verify.Message
                        + "（续传记录已保留，重新取链后会接着下）");
                    _logger?.LogError(incomplete, "内容校验未通过但可以续传，保留续传记录。");
                    throw incomplete;
                }
                // 内容不对：续传无意义，必清
                await ClearResumeAsync().ConfigureAwait(false);
                throw new InvalidDataException(verify.Message);
            }

            await ClearResumeAsync().ConfigureAwait(false);
            // 补 Done=Total 终帧：完成帧无 Progress，界面停 99.9%；此时校验已过，Total 真实。
            RaiseCompletedProgress();
            _logger?.LogInfo("内容校验：" + verify.Message);

            await SendDownloadCompletionSignal(DownloadStatus.Completed).ConfigureAwait(false);
        }
        catch (OperationCanceledException exp) // or TaskCanceledException
        {
            // 取消留续传，下次可续；彻底清由上层 ResumeStore.ClearAsync 定。
            await StopResumeSaverAsync().ConfigureAwait(false);

            // 2026-11-07 修「删除并移除后 .geziresume 又回」：取消分支原**无条件写终快照**，与删除竞态 —— 实测删完又冒「已暂停」、续传命中 177 片。用户明确删除则不写、反清一次。
            bool deleteRemove = false;
            try
            {
                var probe = Options.IsDeleteRemoveRequested;
                if (probe != null) deleteRemove = probe();
            }
            catch { deleteRemove = false; }

            if (deleteRemove)
            {
                await ClearResumeAsync().ConfigureAwait(false);
                _logger?.LogInfo("删除并移除：取消流程不再写续传快照，已清除续传记录。");
            }
            else
            {
                // 必补终快照：保存器 3 秒一轮，短任务取消可能没跑过；只停不落盘⇒无续传（实测 24MB/0.3 秒）。
                await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);
            }
            // 2026-11-22：此「取消」乃停滞看门狗发起。报「已取消」界面显示「已暂停」；改报失败+专用异常，FusionDownloader 认得 —— 先换链试一次，再不行明示（进度留）。
            if (_stallAbortRequested)
            {
                var stalled = new LinkStalledException(
                    "连续 " + (StallAbortSeconds / 60) + " 分钟没有任何字节落盘：最后几个分片的请求被服务端反复拒绝，"
                    + "直链多半已经失效。进度已保留，重新取链或点「重试下载」可以接着下。");
                _logger?.LogError(stalled, "本次下载因长期无进展被中止，交由上层重新取链。");
                // 走引擎终态通道：刷盘、释放 Storage、把 Error 送 DownloadFileCompleted；直接抛跳过释放，即 671509b 修的终结器崩溃。
                await SendDownloadCompletionSignal(DownloadStatus.Failed, stalled).ConfigureAwait(false);
                return null;
            }

            await SendDownloadCompletionSignal(DownloadStatus.Stopped, exp).ConfigureAwait(false);
        }
        catch (Exception exp)
        {
            await StopResumeSaverAsync().ConfigureAwait(false);

            // 2026-12-10（用户硬性）：**续传文件永不主动删**，仅完成或界面「删除并移除」可清。原对资源变更/区间不符直接 ClearResumeAsync，一次不符废几十 GB（实测 90GB 差 262KB，40.87GB 被删）。现写终快照保留，由 LoadResumeAsync 判采信。
            if (exp is FatalChunkException || exp is InvalidDataException)
            {
                _logger?.LogWarning("本次失败不清续传（续传文件只能由任务完成或手动删除来清）："
                    + exp.GetType().Name);
                await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);
            }
            else
            {
                await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);
            }

            await SendDownloadCompletionSignal(DownloadStatus.Failed, exp).ConfigureAwait(false);
        }
        finally
        {
            await StopResumeSaverAsync().ConfigureAwait(false);
            _singleInstanceSemaphore.Release();
            await Task.Yield();
        }

        return Package.Storage?.OpenRead();
    }

    private async Task SendDownloadCompletionSignal(DownloadStatus state, Exception error = null)
    {
        var isCancelled = state == DownloadStatus.Stopped;
        Package.IsSaveComplete = state == DownloadStatus.Completed;
        Status = state;
        // 终态必强制刷盘，不因暂停跳过。2026-12-04（T07）：**必吞** FlushTimeoutException —— 取消/失败路径也调此处，不吞则「刷盘超时」盖掉真实原因。
        try
        {
            await (Package?.Storage?.FlushAsync(force: true) ?? Task.FromResult(true)).ConfigureAwait(false);
        }
        catch (FlushTimeoutException flushEx)
        {
            _logger?.LogWarning("终态刷盘超时（已忽略，保留原终态 " + state + "）：" + flushEx.Message);
        }
        await (_logger?.FlushAsync() ?? Task.FromResult(0)).ConfigureAwait(false);
        OnDownloadFileCompleted(new AsyncCompletedEventArgs(error, isCancelled, Package));
    }

    /// <summary>
    /// 运行中热切换直链（2026-11-22）。
    /// <para>
    /// 只把**后续请求**的地址换掉 —— <see cref="Request.Redirect"/> 改的是模板请求，
    /// 每个分片发起下一次 Range 时才读它；已经在飞的那条连接用它自己建好的
    /// <c>HttpWebRequest</c>，把手里的分片下完自然结束。
    /// </para>
    /// <para>
    /// 🚨 为什么需要它：`FusionDownloader` 的降速自愈原来是 `CancelAsync()` 把整个
    /// 服务实例判死再重建 —— 连接池全灭（16 次 TCP+TLS 握手空窗）、速度计从 0 起、
    /// 诊断快照读到活跃连接 0（车道全灰）、5 秒平滑要重新爬。用户实测那段断崖
    /// 「13:38:58 自愈 → 13:39:01 总速度 0 B/s → 13:39:11 才回到 2%」就是这四层叠加。
    /// 走这里换链：统计、连接池、进度适配器全部原地不动，速度曲线是过渡不是断崖。
    /// </para>
    /// <returns>地址合法并已生效返回 true；实例还没准备好或地址非法返回 false。</returns>
    /// </summary>
    public bool HotSwitchLink(string address)
    {
        Request first = _requestInstances != null ? _requestInstances.FirstOrDefault() : null;
        if (first == null) return false;
        return first.Redirect(address);
    }

    /// <summary>
    /// 让所有还没下完的分片在下一轮读取循环开头主动断开、用**新地址**重连（2026-11-22）。
    /// <para>
    /// 🚨 为什么热切换之后必须调它：<see cref="HotSwitchLink"/> 只改「下一次请求用哪个地址」，
    /// 而此刻在飞的那批连接全都还挂在旧链上。实测（14:38:30 那轮）：512 路并发、
    /// 分片 1.45 MB、旧链单连接只有 8.6 KB/s —— 一个分片要 170 秒才下得完，
    /// 也就是说热切换之后要把近三分钟才有第一批新请求用上新链，在这之前速度一点不涨。
    /// </para>
    /// <para>
    /// <see cref="Chunk.RequestExternalReconnect"/> 是「读并清除」语义，由
    /// <c>ChunkDownloader.ReadStream</c> 每轮开头消费，断开后走零退避重连；
    /// 还受 <c>MaxSpeedReconnects</c> 额度约束，不会变成无限重连。
    /// </para>
    /// </summary>
    /// <returns>打上重连标记的分片数。</returns>
    public int RequestReconnectUnfinished()
    {
        int n = 0;
        Chunk[] chunks = Package != null ? Package.Chunks : null;
        bool forced = Options.StorageMode == StorageMode.Sequential;

        // 2026-11-22：顺序写记「已刷盘/待写」一行，换链直见多少悬内存（断流期真实量）。
        if (chunks != null && Options.StorageMode == StorageMode.Sequential)
        {
            try
            {
                long flushed = Package.FlushedBytes;
                long pending = Package.ReceivedBytesSize - flushed;
                if (pending < 0) pending = 0;
                _logger?.LogInfo("换链全断：已刷盘 " + (flushed / 1048576.0).ToString("0.0")
                    + " MB，窗口内待写 " + (pending / 1048576.0).ToString("0.0")
                    + " MB，将让全部未完成分片用新直链重连。");
            }
            catch
            {
                // 失败仅记日志
            }
        }
        if (chunks != null)
        {
            foreach (Chunk c in chunks)
            {
                if (c == null || c.IsDownloadCompleted()) continue;
                // 2026-11-22：必重置换连接额度，否则全断不清 —— ReadStream 消费标记要过 MaxSpeedReconnects，额度尽者丢标记、旧链续挂。
                c.ResetSpeedReconnects();
                // 2026-11-22：仅顺序写需强制绕过限速闸门（落盘前缀须跟上）；共写能下就下，强制全断纯亏（池中常无备链）。
                if (forced) c.RequestForcedReconnect(); else c.RequestExternalReconnect();
                n++;
            }
        }

        // 🚨 抢断后半段在 _splitChunks，不在 Package.Chunks；漏则继续走旧链，「换了链还有一部分没换」。
        foreach (var kv in _splitChunks)
        {
            Chunk extra = kv.Value;
            if (extra == null || extra.IsDownloadCompleted()) continue;
            extra.ResetSpeedReconnects();
            if (forced) extra.RequestForcedReconnect(); else extra.RequestExternalReconnect();
            n++;
        }
        return n;
    }

    /// <summary>
    /// 发一次 <c>Range: bytes=0-0</c> 探测，抓取资源标识（强 ETag / Last-Modified）。
    /// 失败一律返回空串 —— 探测不到就不做 If-Range，不能让探测本身挡住下载。
    /// </summary>
    private async Task<string> ProbeValidatorAsync(CancellationToken cancel)
    {
        IContentValidator validator = Options.Validator;
        if (validator == null)
        {
            return "";
        }

        Request first = _requestInstances.FirstOrDefault();
        if (first == null || first.Address == null)
        {
            return "";
        }

        // 先吃已抓响应头：GetFileSize / IsSupportDownloadInRange 刚发 Range: bytes=0-0，ETag/Last-Modified 已在缓存。重发纯浪费 —— 每次重做 TCP+TLS（OpenSSL 200~600ms），即「点下载等几秒」主因。
        string cached = first.GetCachedValidator();
        if (string.IsNullOrEmpty(cached) == false)
        {
            _logger?.LogDebug("资源标识直接取自响应头缓存：" + cached);
            return cached;
        }

        try
        {
            var request = new ChunkRequest
            {
                Url = first.Address.AbsoluteUri,
                Start = 0,
                End = 0,
                TimeoutMs = Options.RequestConfiguration != null ? Options.RequestConfiguration.Timeout : 30000,
            ConnectionLimit = Options.ParallelCount,
            };

            RequestConfiguration cfg = first.Configuration;
            if (cfg != null)
            {
                request.UserAgent = cfg.UserAgent;
                request.Referer = cfg.Referer;
                if (cfg.Headers != null)
                {
                    request.Cookie = cfg.Headers["Cookie"];
                    request.Origin = cfg.Headers["Origin"];
                }
            }

            using (ChunkResponse response = await Options.Transport.OpenAsync(request, cancel).ConfigureAwait(false))
            {
                return validator.Capture(response);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("探测资源标识失败（将不使用 If-Range）：" + ex.Message);
            return "";
        }
    }

    /// <summary>
    /// 「moov 优先」：把 MP4 的索引表（moov）单独抓下来写到文件的正确偏移。
    ///
    /// <para>
    /// 为什么需要：没做 faststart 的 MP4（ffmpeg 默认输出）结构是
    /// <c>ftyp → free → mdat(全部视频数据) → moov(索引)</c>，索引紧贴文件尾。
    /// 播放器必须先读 moov 才知道怎么解码，所以「只下了前几 MB」的半截文件一律报
    /// 「无法播放」。实测样本 82.mp4：83,395,509 字节，moov 在偏移 83,260,432，仅 132 KB。
    /// 把这一小块提前抓下来，用户下到几 MB 就能开始看。
    /// </para>
    ///
    /// <para>
    /// <b>全程尽力而为</b>：任何一步失败都只记一条日志然后返回，绝不影响主下载流程。
    /// 多发的最坏情况是 2 个 Range 请求（头部 64 KB + 尾部 4 MB）。
    /// </para>
    /// </summary>
    private async Task TryFetchMoovFirstAsync(CancellationToken cancel)
    {
        if (!Options.EnableMoovFirst) { _logger?.LogDebug("moov 优先：EnableMoovFirst=false，跳过"); return; }
        if (Package.TotalFileSize <= 0) { _logger?.LogDebug("moov 优先：总长为 0，跳过"); return; }
        if (!Mp4Moov.LooksLikeMp4(Package.FileName)) { _logger?.LogDebug("moov 优先：不是 MP4（" + Package.FileName + "），跳过"); return; }

        // 2026-11-07：顺序写默认**不做** moov 优先。moov 须 EnsureLength(总长) 预分配才能写索引到尾部，令首秒即 45MB 全零 —— 长度≠进度。「连续增长」与「边看」互斥，选前者；共写照旧（StorageMode.Shared）。MoovFirstOnSequential 默认 false。
        if (Options.StorageMode == StorageMode.Sequential && !Options.MoovFirstOnSequential)
        {
            _logger?.LogInfo("顺序写：跳过 moov 优先以保持文件连续增长（视频下完即可播放）；"
                + "如需边下边看可改用共写模式。");
            return;
        }

        IChunkTransport transport = Options.Transport;
        Request first = _requestInstances.FirstOrDefault();
        if (transport == null || first == null || first.Address == null)
        {
            _logger?.LogDebug("moov 优先：取流通道或请求模板不可用，跳过");
            return;
        }
        _logger?.LogDebug("moov 优先：开始探测（总长 " + Package.TotalFileSize + "，文件 " + Package.FileName + "）");

        // 须有总预算兜底：夸克直链 ~51KB/s，moov 可达 5MB+（573MB 样本 5,795,878 字节）；内部 16 块并行正常数秒。.NET Framework 的 ConnectStream.ReadAsync 不响应 CancellationToken，预算只能断建连 —— 防卡靠并行分块。2026-11-14 修 issue #19：原 8000ms 不够（6,999,329 字节、每块新建 TLS），现 30 秒。
        const int MoovBudgetMs = 30000;
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            budget.CancelAfter(MoovBudgetMs);
            try
            {
                await FetchMoovCoreAsync(transport, first, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (cancel.IsCancellationRequested) throw;   // 用户取消，照常往上抛
                _logger?.LogInfo("moov 优先：超过 " + (MoovBudgetMs / 1000)
                    + " 秒预算，转后台重试一次（不影响下载，只是晚一点才能边下边看）");
                ScheduleMoovRetry(transport, first, cancel);
            }
            catch (Exception ex)
            {
                // 索引丢不影响下载，只多等才能播
                _logger?.LogWarning("moov 优先失败（不影响下载），转后台重试一次：" + ex.Message);
                ScheduleMoovRetry(transport, first, cancel);
            }
        }
    }

    /// <summary>
    /// moov 优先失败后的后台重试（2026-11-14 修 issue #19）。
    /// <para>
    /// 为什么要重试：失败多半是「连不上/太慢/被 CDN 掐」这类瞬时问题，而 moov 抓到之前
    /// 半截 MP4 一律播不了。第一次失败时给更长的预算（60 秒）在后台再试一遍，
    /// 成功就悄悄写好索引，用户下到一半就能播；再失败就算了，只留一条日志。
    /// </para>
    /// <para>不占主下载线程：扔到线程池，任何异常都只记日志，绝不影响下载。</para>
    /// </summary>
    private void ScheduleMoovRetry(IChunkTransport transport, Request first, CancellationToken cancel)
    {
        if (transport == null || first == null || cancel.IsCancellationRequested) return;
        const int RetryBudgetMs = 60000;
        Task.Run(async () =>
        {
            try
            {
                using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    budget.CancelAfter(RetryBudgetMs);
                    await FetchMoovCoreAsync(transport, first, budget.Token).ConfigureAwait(false);
                    _logger?.LogInfo("moov 优先：后台重试成功，索引表已补齐（现在就能边下边看）");
                }
            }
            catch (OperationCanceledException)
            {
                // 取消/再超时→静默放弃
            }
            catch (Exception ex)
            {
                _logger?.LogDebug("moov 优先：后台重试仍失败（不影响下载）：" + ex.Message);
            }
        }, cancel);
    }

    /// <summary>「moov 优先」的主体：探测 mdat 结尾 → 定位 moov → 抓取 → 写入正确偏移。</summary>
    private async Task FetchMoovCoreAsync(IChunkTransport transport, Request first, CancellationToken cancel)
    {
        long total = Package.TotalFileSize;

        // ① 读 64KB 找 mdat 末=moov 起点
        long mdatEnd;
        bool hasTailMoov;
        using (ChunkResponse head = await OpenRangeAsync(transport, first, 0,
                   Math.Min(Mp4Moov.HeadProbeBytes - 1, total - 1), cancel).ConfigureAwait(false))
        {
            byte[] headBuf = await ReadAllAsync(head.Stream, Mp4Moov.HeadProbeBytes, cancel).ConfigureAwait(false);
            hasTailMoov = Mp4Moov.TryFindMdatEnd(headBuf, headBuf.Length, total, out mdatEnd);
        }

        if (!hasTailMoov)
        {
            // 已 faststart 或结构不识，皆不管
            _logger?.LogDebug("moov 优先：头部没找到 mdat 结尾（可能已 faststart 或结构不认识），跳过");
            return;
        }

        // ② 只读 16 字节取 moov box 头（size+type）；573MB 样本 moov 5.5MB，整段读白等 100 秒+。
        Mp4MoovInfo info;
        using (ChunkResponse box = await OpenRangeAsync(transport, first, mdatEnd,
                   Math.Min(mdatEnd + 15, total - 1), cancel).ConfigureAwait(false))
        {
            byte[] boxBuf = await ReadAllAsync(box.Stream, 16, cancel).ConfigureAwait(false);
            if (!Mp4Moov.TryFindMoovInTail(boxBuf, boxBuf.Length, mdatEnd, total, out info))
            {
                _logger?.LogInfo("moov 优先：mdat 之后不是 moov（偏移 " + mdatEnd + "），跳过");
                return;
            }
        }

        if (info == null || info.Size < 8 || info.Offset < 0 || info.Offset + info.Size > total)
        {
            _logger?.LogInfo("moov 优先：moov 区间不合理，跳过");
            return;
        }

        // ③ 并行分块：夸克直链 ~51KB/s 是**每连接**上限，非总带宽（16 路实测 816KB/s≈16×51）。并行度 64：5.5MB ~2 秒；每块即写最终偏移。并发写同段字节、内容一致，ConcurrentStream 的 _streamLock 串行化。
        Package.Storage.EnsureLength(total);

        const int MoovParallel = 64;
        const int MinPieceBytes = 128 * 1024;
        long moovStart = info.Offset;
        long moovSize = info.Size;

        int pieces = MoovParallel;
        while (pieces > 1 && moovSize / pieces < MinPieceBytes) pieces--;
        long pieceBytes = (moovSize + pieces - 1) / pieces;

        var tasks = new Task[pieces];
        var written = new int[pieces];
        for (int i = 0; i < pieces; i++)
        {
            int idx = i;
            long pStart = moovStart + (long)idx * pieceBytes;
            if (pStart >= moovStart + moovSize) { tasks[idx] = Task.FromResult(0); continue; }
            long pEnd = Math.Min(pStart + pieceBytes, moovStart + moovSize) - 1;
            int want = (int)(pEnd - pStart + 1);
            tasks[idx] = Task.Run(async () =>
            {
                try
                {
                    using (ChunkResponse piece = await OpenRangeAsync(transport, first, pStart, pEnd, cancel).ConfigureAwait(false))
                    {
                        byte[] buf = await ReadAllAsync(piece.Stream, want, cancel).ConfigureAwait(false);
                                        if (buf != null && buf.Length == want)
                                        {
                                            Package.Storage.WriteBypass(pStart, buf, buf.Length);
                                            written[idx] = 1;
                                            // 2026-12-20：登记进写入账本，本地播放代理才认这段「可读」
                                            // （代理按账本判可读；不登记的话预写的索引对代理等于不存在）。
                                            var sharedLedger = Package.Storage as SharedFileStorage;
                                            if (sharedLedger != null)
                                                sharedLedger.Ledger.Record(pStart, buf.Length);
                                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger?.LogWarning("moov 优先：第 " + idx + " 块读取失败（不影响下载）：" + ex.Message);
                }
            }, cancel);
        }

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("moov 优先：并行抓取异常（不影响下载）：" + ex.Message);
        }

        int okCount = 0;
        for (int i = 0; i < written.Length; i++) okCount += written[i];

        // 🚨 2026-12-04（T07）：moov 优先是锦上添花，其刷盘超时**绝不能**判死整条下载。
        try
        {
            await Package.Storage.FlushAsync(force: true).ConfigureAwait(false);
        }
        catch (FlushTimeoutException flushEx)
        {
            _logger?.LogWarning("moov 优先：刷盘超时（不影响下载）：" + flushEx.Message);
        }

        if (okCount == pieces)
        {
            _logger?.LogInfo("moov 优先：已提前写入索引 " + moovSize + " 字节 @ " + moovStart
                + "（" + pieces + " 块并行，下到几 MB 即可播放）");
        }
        else
        {
            _logger?.LogWarning("moov 优先：只抓到 " + okCount + "/" + pieces
                + " 块，索引不完整（不影响下载，稍后自然下完即可播放）");
        }
    }

    /// <summary>按区间发一次 Range 请求（moov 优先专用）。</summary>
    private async Task<ChunkResponse> OpenRangeAsync(IChunkTransport transport, Request template,
        long start, long end, CancellationToken cancel)
    {
        var request = new ChunkRequest
        {
            Url = template.Address.AbsoluteUri,
            Start = start,
            End = end,
            TimeoutMs = Options.RequestConfiguration != null ? Options.RequestConfiguration.Timeout : 30000,
            ConnectionLimit = Options.ParallelCount,
        };

        RequestConfiguration cfg = template.Configuration;
        if (cfg != null)
        {
            request.UserAgent = cfg.UserAgent;
            request.Referer = cfg.Referer;
            if (cfg.Headers != null)
            {
                request.Cookie = cfg.Headers["Cookie"];
                request.Origin = cfg.Headers["Origin"];
            }
        }
        ChunkResponse response = await transport.OpenAsync(request, cancel).ConfigureAwait(false);

        // 必校验区间（2026-10-24）：主路径有 ChunkDownloader 的 GuardChunk，moov 路径原**无校验** —— 服务器对某 Range 回 200 时 ReadAllAsync 会把开头写到 moov 偏移，长度对、内容错，抽样易漏尾。
        IContentValidator validator = Options.Validator;
        if (validator != null && response != null)
        {
            ChunkGuardResult guard = validator.GuardChunk(request, response);
            if (guard != ChunkGuardResult.Ok)
            {
                try { response.Dispose(); } catch { /* 抛 FatalChunkException 之前先释放这条已判定不符的响应；释放失败不能盖住真正要报的区间错误。 */ }
                throw new FatalChunkException("moov 优先：区间响应不符（" + guard
                    + "，请求 " + start + "-" + end + "）");
            }
        }
        return response;
    }

    /// <summary>
    /// 哈希不符时的二次确认：抽样与服务器逐字节比对。
    /// <para>
    /// 实测（2026-10-24）：夸克 <c>getDownloadUrl</c> 返回的 <c>md5</c> 与实际内容不符 ——
    /// 432,229,242 字节的文件，本地哈希 == 服务器实际内容哈希（745515ec...），
    /// 但都 != 接口声称的 md5（1c774105...）。所以「哈希不符」必须先排除「元数据不可信」，
    /// 否则会把完好的文件误判成损坏。抽 16 段 x 1 MB：全部逐字节一致 -> 元数据问题；
    /// 任何一段不一致 -> 真损坏。
    /// </para>
    /// </summary>
    /// <summary>抽样复核：发现确实不一致的字节（真损坏）。</summary>
    private const int CrossCheckDamaged = 0;

    /// <summary>抽样复核：取到了样本且逐字节一致（元数据不可信，文件可用）。</summary>
    private const int CrossCheckMatched = 1;

    /// <summary>抽样复核：一段样本都没取到，无法比对（不能据此判损坏）。</summary>
    private const int CrossCheckUnverified = 2;

    private async Task<int> CrossCheckAsync(CancellationToken cancel)
    {
        // 2026-11-08：段数 16→4。16×256KB=4MB，夸克单连接 ~51KB/s，16 段并发也要 20 秒，实测「一致 0 段，未取到 16 段」—— 白跑。2026-11-14 改「头+尾+中间两段」：均匀 4 段覆盖率 0.0045%，头错格式打不开、尾错丢 moov/中央目录。现固定 0 起 1MB、末 1MB、1/3 与 2/3 各 512KB，共 3MB（0.0136%）。
        const int Samples = 4;
        const int HeadTailBytes = 1024 * 1024;
        const int MidBytes = 512 * 1024;

        const int TotalBudgetMs = 12000;

        long total = Package.TotalFileSize;
        string path = Package.FileName;
        if (total <= 0 || string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return CrossCheckUnverified;
        }

        IChunkTransport transport = Options.Transport;
        Request template = _requestInstances != null ? _requestInstances.FirstOrDefault() : null;
        if (transport == null || template == null || template.Address == null)
        {
            return CrossCheckUnverified;
        }

        // 算四区间（头/三分点/三分之二/尾）；文件小按比例缩，免重叠越界。
        long[] starts = new long[Samples];
        long[] ends = new long[Samples];
        {
            long headLen = Math.Min(HeadTailBytes, Math.Max(1L, total / 4));
            long tailLen = headLen;
            long midLen = Math.Min(MidBytes, Math.Max(1L, total / 8));

            starts[0] = 0;
            ends[0] = Math.Min(total - 1, headLen - 1);

            long t1 = total / 3;
            starts[1] = Math.Max(0, t1 - midLen / 2);
            ends[1] = Math.Min(total - 1, starts[1] + midLen - 1);

            long t2 = (total * 2) / 3;
            starts[2] = Math.Max(0, t2 - midLen / 2);
            ends[2] = Math.Min(total - 1, starts[2] + midLen - 1);

            starts[3] = Math.Max(0, total - tailLen);
            ends[3] = total - 1;

            // 去重：重叠区间跳过（另标，不入统计）
            for (int i = 1; i < Samples; i++)
            {
                if (starts[i] <= ends[i - 1])
                {
                    starts[i] = ends[i - 1] + 1;
                    if (starts[i] >= total)
                    {
                        starts[i] = -1;   // 标记为「无区间」
                        ends[i] = -1;
                    }
                }
            }
        }

        // 0=没跑 1=一致 2=不一致 3=没取到
        int[] results = new int[Samples];
        string[] reasons = new string[Samples];

        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            budget.CancelAfter(TotalBudgetMs);
            var tasks = new Task[Samples];
            for (int i = 0; i < Samples; i++)
            {
                int idx = i;
                if (starts[idx] < 0 || starts[idx] >= total)
                {
                    results[idx] = 3;
                    tasks[idx] = Task.FromResult(0);
                    continue;
                }
                long start = starts[idx];
                long end = ends[idx];
                tasks[idx] = Task.Run(() => CompareSampleAsync(
                    transport, template, path, start, end, results, reasons, idx, budget.Token));
            }

            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                // 单段异常已在 CompareSampleAsync 内吞记 3，此处兜底
            }
        }

        int same = 0, diff = 0, missed = 0;
        string firstReason = null;
        for (int i = 0; i < Samples; i++)
        {
            if (results[i] == 1) same++;
            else if (results[i] == 2) diff++;
            else
            {
                missed++;
                if (firstReason == null && !string.IsNullOrEmpty(reasons[i]))
                {
                    firstReason = reasons[i];
                }
            }
        }

        // 按真实区间报（头/尾 1MB、中间 512KB）
        long sampledBytes = 0;
        for (int i = 0; i < Samples; i++)
        {
            if (starts[i] >= 0 && ends[i] >= starts[i]) sampledBytes += ends[i] - starts[i] + 1;
        }

        _logger?.LogInfo("哈希复核：抽样 " + Samples + " 段（头/尾各 1MB + 中间两段各 512KB，共 "
            + (sampledBytes / 1024) + " KB），一致 "
            + same + " 段，不一致 " + diff + " 段，未取到 " + missed + " 段"
            + (string.IsNullOrEmpty(firstReason) ? "" : "（首个失败原因：" + firstReason + "）"));

        if (diff > 0)
        {
            return CrossCheckDamaged;
        }
        if (same > 0)
        {
            return CrossCheckMatched;
        }
        // 零段取到=无法比对：不可当「一致」，也不可当「损坏」。
        return CrossCheckUnverified;
    }

    /// <summary>
    /// 抽样复核的一段：拉取远端同区间，与本地同偏移逐字节比对。
    /// 结果写进 <paramref name="results"/>：1=一致 2=不一致 3=没取到。
    /// </summary>
    private async Task CompareSampleAsync(IChunkTransport transport, Request template, string path,
        long start, long end, int[] results, string[] reasons, int idx, CancellationToken cancel)
    {
        int want = (int)(end - start + 1);
        if (want <= 0)
        {
            results[idx] = 3;
            return;
        }

        ChunkResponse resp = null;
        try
        {
            resp = await OpenRangeAsync(transport, template, start, end, cancel).ConfigureAwait(false);
            if (resp == null)
            {
                reasons[idx] = "没有响应";
                results[idx] = 3;
                return;
            }
            if (resp.StatusCode != 200 && resp.StatusCode != 206)
            {
                reasons[idx] = "HTTP " + resp.StatusCode;
                results[idx] = 3;
                return;
            }

            byte[] remote = await ReadAllAsync(resp.Stream, want, cancel).ConfigureAwait(false);
            if (remote == null || remote.Length != want)
            {
                reasons[idx] = "只读到 " + (remote == null ? 0 : remote.Length) + "/" + want + " 字节";
                results[idx] = 3;
                return;
            }

            byte[] local = new byte[want];
            int read = 0;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(start, SeekOrigin.Begin);
                while (read < want)
                {
                    int n = fs.Read(local, read, want - read);
                    if (n <= 0) break;
                    read += n;
                }
            }
            if (read != want)
            {
                reasons[idx] = "本地只读到 " + read + "/" + want + " 字节";
                results[idx] = 3;
                return;
            }

            for (int k = 0; k < want; k++)
            {
                if (local[k] != remote[k])
                {
                    results[idx] = 2;
                    return;
                }
            }
            results[idx] = 1;
        }
        catch (OperationCanceledException)
        {
            reasons[idx] = "超时或被取消";
            results[idx] = 3;
        }
        catch (Exception ex)
        {
            reasons[idx] = ex.Message;
            results[idx] = 3;
        }
        finally
        {
            if (resp != null) { try { resp.Dispose(); } catch { /* 抽样响应的释放放在 finally：失败已记进 results/reasons，释放异常不能盖住复核结论。 */ } }
        }
    }

    /// <summary>把流读满（或读到 EOF），返回实际读到的字节。</summary>
    private static async Task<byte[]> ReadAllAsync(Stream stream, int maxBytes, CancellationToken cancel)
    {
        if (stream == null) return null;
        int cap = maxBytes > 0 ? maxBytes : 1024 * 1024;
        var buffer = new byte[cap];
        int total = 0;
        while (total < cap)
        {
            int n = await stream.ReadAsync(buffer, total, cap - total, cancel).ConfigureAwait(false);
            if (n <= 0) break;
            total += n;
        }
        if (total == buffer.Length) return buffer;
        var trimmed = new byte[total];
        Buffer.BlockCopy(buffer, 0, trimmed, 0, total);
        return trimmed;
    }

    /// <summary>
    /// 读续传状态。任何不一致（总长变了、资源标识变了、分片表不连续）都当没有续传并清掉旧状态。
    /// </summary>
    private async Task<ResumeState> LoadResumeAsync(long totalBytes, string validatorValue, CancellationToken cancel)    {
        IResumeStore store = Options.ResumeStore;
        if (store == null || string.IsNullOrEmpty(_resumeKey) || totalBytes <= 0)
        {
            return null;
        }

        ResumeState state;
        try
        {
            state = await store.LoadAsync(_resumeKey, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }

        if (state == null)
        {
            return null;
        }

        // 2026-11-01（方案 C）：不再要求严格连续。分片表**完整覆盖**（首 0、末到尾部）即可用，中间洞补为待下片 —— 不再因一处 512KB 空洞丢整份进度。洞由补片下载。
        if (!state.IsUsable())
        {
            if (state.CoversAll())
            {
                int filled = state.FillGapsWithPendingChunks();
                if (filled > 0)
                {
                    _logger?.LogDebug(string.Format(
                        "续传表有 {0} 处空洞，已补成待下分片继续续传（不会从零重下）", filled));
                }
            }
            else
            {
                // 首尾未盖住→整份作废
                return null;
            }
        }

        if (!state.IsUsable() && !state.CoversAll())
        {
            return null;
        }

        if (state.TotalBytes != totalBytes)
        {
            _logger?.LogWarning(string.Format(
                "续传状态的长度（{0}）与本次探测（{1}）不一致 → 这不是同一个文件，丢弃旧续传状态",
                state.TotalBytes, totalBytes));
            await ArchiveResumeAsync("续传表与目标文件对不上").ConfigureAwait(false);
            return null;
        }

        // 2026-11-04 修「同名不同文件串进度」（UC 续传 403）：原判据要两边 validator 非空，本次探测空则跳过、旧状态**无条件采信**。
        // 事故：夸克「示例视频」(15,340,287) 与 UC 同名 (186,678,707) 落同目录，UniquePath 成「(1)」而 .geziresume 按路径 —— 长度恰同则串。规则：本次有⇒必一致；本次无而记录有⇒作废；皆无⇒靠 TotalBytes。
        // 2026-11-22：换链重 new DownloadService 重探，ETag 变是常态，原「标识变即清」删光；现走 ResumeGuard.ValidatorUsable，不同/未探到由**本地源指纹**（总长|网盘|fid）裁决。
        if (!ResumeGuard.ValidatorUsable(state.Validator, validatorValue,
                state.SourceKey, _sourceKeyValue))
        {
            _logger?.LogWarning(string.Format(
                "资源标识与本地指纹都对不上（标识 {0} → {1}，指纹 {2} → {3}）→ 这不是同一个文件，丢弃旧续传状态重下",
                state.Validator, validatorValue, state.SourceKey, _sourceKeyValue));
            await ArchiveResumeAsync("续传表与目标文件对不上").ConfigureAwait(false);
            return null;
        }
        if (!string.IsNullOrEmpty(state.Validator) && !string.IsNullOrEmpty(validatorValue)
            && !string.Equals(state.Validator, validatorValue, StringComparison.Ordinal))
        {
            // 到此=标识变但指纹同文件 —— 不许丢进度，只记一笔。
            _logger?.LogWarning(string.Format(
                "资源标识已变化（{0} → {1}，可能是换链换了 CDN 节点），但本地源文件指纹一致，保留续传进度",
                state.Validator, validatorValue));
        }

        // 2026-11-04 第二道保险：**源文件指纹**（本地算、必有）。ETag 可能探不到；指纹由 UI 以「总长+网盘序号+源文件 Fid」拼成。事故同前：夸克 (15,340,287) 与 UC 同名 (186,678,707) 落同目录，UniquePath 成「(1)」，.geziresume 按路径定位，长度恰同则串。2026-11-22：用 SourceKeyRule.Same 而非整串比（总长段或为「?」）。
        bool sourceKeyKnown = !string.IsNullOrEmpty(_sourceKeyValue)
            && !string.IsNullOrEmpty(state.SourceKey);
        if (sourceKeyKnown && !SourceKeyRule.Same(state.SourceKey, _sourceKeyValue))
        {
            _logger?.LogWarning(string.Format(
                "源文件指纹不一致（旧 {0} / 新 {1}）→ 这不是同一个源文件，丢弃旧续传状态重下",
                state.SourceKey, _sourceKeyValue));
            await ArchiveResumeAsync("续传表与目标文件对不上").ConfigureAwait(false);
            return null;
        }

        // 2026-12-03（T10）：位图可信≠数据还在。删文件而 .geziresume 留盘 ⇒ 分片表全「已完成」，瞬间「成功」、长度核对失败。须与数据文件对齐；对不上整份作废。
        if (!ResumeGuard.DataFileMatchesResume(state, Package.FileName, out long needed, out long actual))
        {
            _logger?.LogWarning(string.Format(
                "续传位图还在，但本地数据文件不存在或不完整（位图需要 {0} 字节，磁盘上 {1} 字节）→ 作废位图，整份重下",
                needed, actual < 0 ? -1 : actual));
            await ArchiveResumeAsync("续传表与目标文件对不上").ConfigureAwait(false);
            return null;
        }

        return state;
    }

    /// <summary>
    /// 用续传状态覆盖分片表。
    ///
    /// 🚨 每片的 <c>Position</c> 要**减去一段安全余量**再向下对齐：进程被强杀的那一瞬间，
    /// 最后一个在飞的写可能「撕裂」（长度涨上去了但尾部是垃圾）。按记录值直接信任，
    /// 合并后就是「长度对、内容坏」，而完成校验只比长度是看不出来的。
    /// 丢掉最多 64KB/片，代价极小，换来的是不会产出坏文件。
    /// </summary>
    /// <summary>
    /// 算「已可信的连续前缀」：从偏移 0 开始，沿续传表往后走，直到第一个还没下完的分片为止。
    ///
    /// 为什么不用文件长度：ApplyResume 会把非完整分片的 Position 退回 64 KB 再对齐 4 KB，
    /// 也就是说「文件里已有的字节」不等于「可以信任的字节」—— 那段要重下覆盖。
    /// 落盘层只有知道真正的可信前缀，才不会把重下的数据当重复数据丢掉。
    /// </summary>
    private static long SafeResumeOffset(ResumeState state)
    {
        if (state == null || state.Chunks == null || state.Chunks.Length == 0)
        {
            return -1;
        }

        long expect = 0;
        foreach (ResumeChunk c in state.Chunks)
        {
            if (c == null)
            {
                return -1;
            }

            if (c.Start != expect)
            {
                // 2026-11-01（方案 C）：有洞**不能**返 -1（-1=不信任何前缀、按文件长度处理，而长度可能含洞中未下字节）。正解返**洞前连续前缀**（expect），落盘层从 expect 往后刷，洞由补片重下。
                return expect;
            }

            if (c.Position < c.Length)
            {
                return c.Start;
            }

            expect = c.End + 1;
        }

        // 全片完成→整文件可信（收尾校验兜底）
        return expect;
    }

    /// <summary>等分片落盘把临时片合并完，并持续上报合并进度。</summary>
    /// <remarks>
    /// 合并速度取决于磁盘（SSD 上 3.5 GB 大约个位数秒，机械盘要几十秒到几分钟），
    /// 这段没有网络流量，不上报阶段的话界面看起来就是「100% 卡住」。
    /// 上限 30 分钟：真卡住也不能把任务永久挂在这里，超时后照常去校验，让校验给出结论。
    /// </remarks>
    private async Task WaitFragmentMergeAsync(Storage.FragmentMergeStorage storage)
    {
        long total = Package != null ? Package.TotalFileSize : 0;
        if (total <= 0) return;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        int lastPercent = -1;
        long lastLogMs = -1;
        long lastMerged = -1;
        long lastChangeMs = 0;

        while (true)
        {
            long merged = storage.Length;
            if (merged >= total) break;

            if (_globalCancellationTokenSource != null
                && _globalCancellationTokenSource.IsCancellationRequested)
                break;

            if (clock.Elapsed.TotalMinutes > 30)
            {
                _logger?.LogWarning("合并超时 30 分钟：已合并 "
                    + (merged / 1048576.0).ToString("0.0") + " / "
                    + (total / 1048576.0).ToString("0.0") + " MB，去做长度校验。");
                break;
            }

            int percent = (int)(merged * 100 / total);
            if (percent != lastPercent)
            {
                lastPercent = percent;
                RaisePhaseProgress("正在合并分片：" + percent + "%（"
                    + FmtSize(merged) + " / " + FmtSize(total) + "）");
            }

            if (merged != lastMerged)
            {
                lastMerged = merged;
                lastChangeMs = clock.ElapsedMilliseconds;
            }
            else if (clock.ElapsedMilliseconds - lastChangeMs >= 60000)
            {
                // 一分钟无推进：打出「谁没到」，勿让用户对 100% 干等。
                _logger?.LogWarning("合并已 60 秒无进展：已合并 "
                    + FmtSize(merged) + " / " + FmtSize(total)
                    + "，未合并 " + FmtSize(storage.UnmergedBytes)
                    + "（通常是某个分片还没下完；真卡死会在 30 分钟上限处放行去校验）。");
                lastChangeMs = clock.ElapsedMilliseconds;
            }

            if (clock.ElapsedMilliseconds - lastLogMs >= 10000)
            {
                lastLogMs = clock.ElapsedMilliseconds;
                _logger?.LogInfo("合并进度 " + percent + "%（" + FmtSize(merged) + " / " + FmtSize(total) + "）");
            }

            await Task.Delay(300).ConfigureAwait(false);
        }

        if (_logger != null)
            _logger.LogInfo("合并完成，耗时 " + clock.ElapsedMilliseconds + " ms。");
        Package.Phase = "正在合并分片：100%";
    }

    /// <summary>把字节数格式化成给用户看的样子（合并进度用）。</summary>
    private static string FmtSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return v.ToString(u == 0 ? "0" : "0.0") + " " + units[u];
    }

    /// <summary>
    /// 把续传恢复出来的分片位置夹到**落盘层敢保证的边界**以内。
    /// </summary>
    /// <remarks>
    /// 2026-11-22：分片落盘（<see cref="Storage.FragmentMergeStorage"/>）在崩溃/重试后会作废
    /// 「写了一半的临时片」，只保留完整片；而 <c>.geziresume</c> 记的位置可能更靠后。
    /// 不回退的话，worker 会从磁盘上并不存在的偏移继续写 —— 那一片永远凑不齐，
    /// 合并永远不启动，表现就是「进度 100%、文件不长、最后长度核对失败」。
    /// </remarks>
    private void ClampResumeToStoragePrefix(DownloadPackage package)
    {
        var frag = package != null ? package.Storage as Storage.FragmentMergeStorage : null;
        if (frag == null) return;

        long trusted = frag.TrustedPrefix;
        Chunk[] chunks = package.Chunks;
        if (chunks == null) return;

        long pulled = 0;
        foreach (Chunk c in chunks)
        {
            if (c == null) continue;
            long allowed = trusted - c.Start;
            if (allowed < 0) allowed = 0;
            if (c.Position > allowed)
            {
                pulled += c.Position - allowed;
                c.Position = allowed;
            }
        }

        if (pulled > 0)
            _logger?.LogInfo("续传位置回退：" + (pulled / 1048576.0).ToString("0.0")
                + " MB 落在「未合并且不可信」的区域，这部分重新下载（可信边界 "
                + (trusted / 1048576.0).ToString("0.0") + " MB）。");
    }

    private void ApplyResume(DownloadPackage package, ResumeState state)
    {
        const long Align = 4L * 1024;

        // 2026-12-03（P3-11）：安全余量不能只退 64KB。.geziresume 记「已入队」字节，崩溃时队列最多还剩一整批（默认 16MB，机械盘 64MB）；只退 64KB 跳过空洞，快速校验看不出。按「有进度的片数」摊（见 ResumeGuard）。
        long batchBytes = Options.BatchMaxBytes > 0 ? Options.BatchMaxBytes : 0;
        int partialChunks = 0;
        foreach (ResumeChunk rc0 in state.Chunks)
        {
            if (rc0 == null) continue;
            long len0 = rc0.End - rc0.Start + 1;
            if (rc0.Position > 0 && rc0.Position < len0) partialChunks++;
        }
        long SafetyMargin = ResumeGuard.ResumeSafetyMargin(batchBytes, partialChunks);

        var chunks = new Chunk[state.Chunks.Length];
        bool firstIncomplete = true;
        for (int i = 0; i < state.Chunks.Length; i++)
        {
            ResumeChunk rc = state.Chunks[i];
            long length = rc.End - rc.Start + 1;

            long position = rc.Position;
            if (position < 0)
            {
                position = 0;
            }

            if (position >= length)
            {
                position = length;
            }
            else if (firstIncomplete)
            {
                // 首个未完成片必整片重下（Position 归 0）：落盘层可信前缀是本片 Start（SafeResumeOffset），要等恰落 Start 的块才开刷；留非零 Position 则 Start..+Position 永无人写，_flushed 推不动 ⇒ 报完成而文件不长。
                position = 0;
                firstIncomplete = false;
            }
            else if (position > 0)
            {
                position -= SafetyMargin;
                if (position < 0)
                {
                    position = 0;
                }

                position -= position % Align;
            }

            Chunk chunk = StaticChunkPlanner.NewChunk(i.ToString("D4"), rc.Start, rc.End, Options);
            chunk.Position = position;
            chunks[i] = chunk;
        }

        package.Chunks = chunks;
        package.Validate();
    }

    private void StartResumeSaver()
    {
        if (string.IsNullOrEmpty(_resumeKey))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _resumeSaveCts = cts;
        CancellationToken token = cts.Token;

        int saveFailures = 0;
        _resumeSaveTask = Task.Run(
            async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(Options.ResumeSaveIntervalMs, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch
                    {
                        return;
                    }

                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    // 2026-12-03（T06）：快照保存异常不能让后台循环退出。原裸调，一次 IOException 即续传点永不更新，用户见「续传了但进度退回」。
                    try
                    {
                        await SaveResumeSnapshotAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        saveFailures++;
                        _logger?.LogWarning("续传快照保存失败（第 " + saveFailures + " 次）：" + ex.Message);
                        if (saveFailures >= 3)
                        {
                            _logger?.LogWarning("续传快照连续失败 3 次，停止保存（下载继续，续传点可能滞后）。");
                            return;
                        }
                    }

                    // 借心跳看「是否一字节不进」；放快照后：此时 Package 必已建存储，读字节数才有意义。
                    CheckStall();
                }
            });
    }

    /// <summary>
    /// 停滞看门狗（2026-11-22）：已收字节数连续 <see cref="StallAbortSeconds"/> 秒不增长，
    /// 就判定本次下载推不动了，主动取消并留下明确原因。
    /// </summary>
    /// <remarks>
    /// 三个豁免，缺一个就会误杀：
    /// <list type="bullet">
    /// <item><description>暂停：暂停本来就不产字节，照判会变成「暂停十分钟被自动取消」。</description></item>
    /// <item><description>阶段非空（合并/写盘/校验）：那几步没有网络字节，而 27G 在机械盘上
    /// 写盘加校验接近十分钟，判进来等于把**已经下完**的文件掐掉。</description></item>
    /// <item><description>总长未知：还没有可比较的基准。</description></item>
    /// </list>
    /// 用 <see cref="DownloadPackage.ReceivedBytesSize"/> 而不是文件长度：
    /// 共写模式会预分配满尺寸文件，长度从第一秒就等于总长，拿它判永远是「满」。
    /// </remarks>
    private void CheckStall()
    {
        try
        {
            if (IsPaused)
            {
                _stallLastBytes = -1;
                return;
            }

            DownloadPackage package = Package;
            if (package == null || package.Chunks == null || package.Chunks.Length == 0)
            {
                return;
            }
            if (!string.IsNullOrEmpty(package.Phase))
            {
                // 合并/写盘/校验：正常干活，无网络字节。
                _stallLastBytes = -1;
                return;
            }
            if (package.TotalFileSize <= 0)
            {
                return;
            }

            long done = package.ReceivedBytesSize;

            // 2026-11-22：顺序写「已收」与「已落盘」差很多 —— 窗口满时 worker 阻塞 WriteAsync，而 Chunk.Position += readSize 在写完后，网络字节冻住、磁盘仍写。只看 ReceivedBytesSize 会把背压误判「链取不动」；共写 Length 恒等总长，不采信。
            try
            {
                long flushed = package.Storage != null ? package.Storage.Length : 0;
                if (flushed > done && flushed < package.TotalFileSize)
                {
                    done = flushed;
                }
            }
            catch
            {
                // 存储读长失败不影响判据：退回只用网络字节
            }

            if (_stallLastBytes < 0 || done > _stallLastBytes)
            {
                _stallLastBytes = done;
                _stallLastAdvanceUtc = DateTime.UtcNow;
                return;
            }

            if ((DateTime.UtcNow - _stallLastAdvanceUtc).TotalSeconds < StallAbortSeconds)
            {
                return;
            }

            _stallAbortRequested = true;
            _logger?.LogError("停滞中止：" + StallAbortSeconds + " 秒没有任何字节落盘（已完成 "
                + done + "/" + package.TotalFileSize + " 字节）。剩下的分片多半已经取不回来 —— "
                + "直链过期，或 CDN 持续拒绝这几个区间。进度全部保留，接下来会重新取一张链再试。");

            // 用取消收干净在途连接：worker 见取消即放手，不留占连接不产数据的 socket。
            try { _globalCancellationTokenSource.Cancel(); } catch { }
        }
        catch
        {
            // 看门狗自身出错不得影响主流程
        }
    }

    /// <summary>
    /// 收尾阶段的「延迟显示」计时器（2026-10-25）。
    ///
    /// <para>
    /// 用户的诉求是「大厂根本没有『正在写入磁盘』这一步，或者快到看不见」。
    /// 正常情况刷盘只要几十毫秒，那么短的时间不该在界面上闪一下文字。
    /// 所以这里不立刻上报，而是等 PhaseShowDelayMs 毫秒后
    /// 如果这一步还没结束，才真正显示出来 —— 快就完全看不见，真卡住才看得见。
    /// </para>
    /// </summary>
    private CancellationTokenSource _phaseDelayCts;

    private const int PhaseShowDelayMs = 400;

    private void SchedulePhase(string phase)
    {
        CancelScheduledPhase();
        var cts = new CancellationTokenSource();
        _phaseDelayCts = cts;
        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PhaseShowDelayMs, cts.Token).ConfigureAwait(false);

                // 竞态（2026-10-25 真 bug）：CancelScheduledPhase() 置空 _phaseDelayCts，但线程池调度有延迟 —— 主流程已至 Package.Phase=null，延迟任务才醒；RaisePhaseProgress 把已清 Phase 写回，再无代码清它。用引用相等：只有自己仍是当前计时器才上报。
                if (!ReferenceEquals(_phaseDelayCts, cts))
                {
                    return;
                }
                RaisePhaseProgress(phase);
            }
            catch (OperationCanceledException)
            {
                // 阶段 400ms 内结束 —— 正常，不显示
            }
            catch
            {
                // 上报失败不影响主流程
            }
        });
    }

    private void CancelScheduledPhase()
    {
        var cts = _phaseDelayCts;
        _phaseDelayCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { /* 阶段延迟 CTS 是内部定时器：已取消 / 已释放时 Cancel 会抛，不影响阶段上报与下载主流程。 */ }
            try { cts.Dispose(); } catch { /* 同上：Dispose 只是回收定时器资源，失败没有第二种处理方式。 */ }
        }
    }

    private async Task StopResumeSaverAsync()
    {
        CancellationTokenSource cts = _resumeSaveCts;
        _resumeSaveCts = null;
        Task task = _resumeSaveTask;
        _resumeSaveTask = null;

        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // 已释放
            }
        }

        if (task != null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // 保存器退出异常不影响结果
            }
        }

        if (cts != null)
        {
            try
            {
                cts.Dispose();
            }
            catch
            {
                // 忽略
            }
        }
    }

    /// <summary>
    /// 把当前分片进度落盘。分片表必须连续覆盖整个文件才保存 —— 动态抢占会把原片切小、
    /// 新片插进中间，所以要先按 Start 排序再校验；不连续就宁可不存，也不能存一份坏表。
    /// </summary>
    private async Task SaveResumeSnapshotAsync(CancellationToken cancel, bool finalSave = false)
    {
        // 🚨 2026-11-07：「删除并移除」后，周期保存/收尾补写皆不得落盘，免与删除线程抢 .geziresume。
        try
        {
            var probe = Options.IsDeleteRemoveRequested;
            if (probe != null && probe()) return;
        }
        catch { /* 回调异常不影响正常下载路径 */ }

        if (string.IsNullOrEmpty(_resumeKey))
        {
            return;
        }

        // 2026-12-04（T10 第二关）：暂停期不周期保存。暂停刹住写盘闸门，FlushAsync 直接返回；而 worker「读到一半」的包仍可能入队并推 Position，记录就多于磁盘 ——「记录说下了、文件没写」。上份快照仍有效，跳过；收尾保存不受影响（CancelAsync 已先 Resume）。
        if (!ResumeSnapshotPolicy.ShouldSave(IsPaused, finalSave))
        {
            _logger?.LogDebug("续传快照：暂停期间跳过周期保存（写盘闸门关闭，记录的位置会比磁盘多）");
            return;
        }

        Chunk[] chunks = Package?.Chunks;
        if (chunks == null || chunks.Length == 0 || Package.TotalFileSize <= 0)
        {
            return;
        }

        // 须把抢断新片算进：原片 End 已改小，后半段只在 _splitChunks，漏则留洞、IsUsable() 判废、整份续传丢。2026-11-01（方案 E）：保存期暂停切分（保存要遍历+FlushAsync+裁剪）；须 try/finally 复位。
        _chunkSplitPaused = true;
        try
        {

        // 2026-11-01（方案 A）：读分片表须与切分互斥，否则读到「原片已改短、新片未登记」的空洞，IsUsable() 判废（实测缺 512KiB）。
        Chunk[] sorted;
        long[] capturedPositions;
        long progressSignature;
        lock (_chunkTableLock)
        {
            var all = new List<Chunk>(chunks.Length + _splitChunks.Count);
            all.AddRange(chunks.Where(c => c != null));
            foreach (var extra in _splitChunks.Values)
            {
                if (extra != null)
                {
                    all.Add(extra);
                }
            }

            sorted = all.OrderBy(c => c.Start).ToArray();

            // 2026-12-04（T10）：位置须在**刷盘前**拍。共写 WriteAsync 只入队即返，Chunk.Position 记「已入队」；先刷后读则推进部分进快照，下次跳过未写区间⇒「长度对、内容坏」。先拍后刷，FlushAsync 必排空。
            capturedPositions = new long[sorted.Length];
            for (int i = 0; i < sorted.Length; i++)
            {
                capturedPositions[i] = Interlocked.Read(ref sorted[i].PositionRaw);
            }

            progressSignature = ProgressSignatureOf(all);
        }
        if (sorted.Length == 0)
        {
            return;
        }

        var state = new ResumeState
        {
            TotalBytes = Package.TotalFileSize,
            Validator = _validatorValue,
            // 2026-11-04：源指纹（本地算，不依赖响应头）。见 ResumeState.SourceKey：识别同路径换源。
            SourceKey = _sourceKeyValue,
            SavedAtUtc = DateTime.UtcNow,
            Chunks = new ResumeChunk[sorted.Length],
        };

        // 顺序写时 Chunk.Position 只是「已收」，盘上仅开头连续一段；按它记续传点 ⇒ 从「仍空」处接 ⇒ 长度对、内容坏。故用落盘层连续刷盘偏移裁剪：先刷掉窗口内能连续写出的部分（FlushAsync 遇洞即返）；capturedPositions 已先拍。
        IChunkStorage storage = Package?.Storage;
        bool flushOk = true;
        if (storage != null)
        {
            try
            {
                // 收尾用 force：先开暂停闸门再排空，让末份快照贴近真实。返回值须当真（2026-12-04）：非 force 刷盘超时只告警、队列未空，Position 混未落盘字节 ⇒ 下次跳过未写区间 ⇒「长度对、内容坏」。
                bool drained = await storage.FlushAsync(finalSave).ConfigureAwait(false);
                if (!drained)
                {
                    _logger?.LogWarning("续传快照：本轮刷盘未确认排空（写队列/窗口还有未落盘的字节），"
                        + "跳过保存，保留上一份快照");
                    return;
                }
            }
            catch
            {
                // 顺序写另有 storage.Length 连续前缀可裁；共写没有 —— 见下。
                flushOk = false;
            }
        }

        // 2026-12-04（优化）：片进度一字节未动 ⇒ 本轮无可记（收尾剩几片、CDN 卡住、已暂停）。原每 3 秒遍历+排序+写盘+fsync，4096 片要几十毫秒、全在下载线程；finalSave 永远真存。
        if (!finalSave && progressSignature != 0 && progressSignature == _lastResumeSignature)
        {
            _logger?.LogDebug("续传快照：分片进度没有变化，跳过本轮保存");
            return;
        }

        long rangeLow = Options.RangeLow;
        long flushed = -1;
        if (storage != null && string.Equals(storage.Name, "sequential", StringComparison.Ordinal))
        {
            flushed = storage.Length;
        }

        // 共写刷盘失败：capturedPositions 是否真落盘无法证明（写线程或已退出、队列仍有包）。宁可不存留上份，也不记未写字节——那直接产坏文件。
        if (!flushOk && flushed < 0)
        {
            _logger?.LogWarning("续传快照：刷盘失败，本轮不保存（避免记录尚未落盘的字节）");
            return;
        }

        // 2026-12-04：顺带累计「本快照记了多少字节」写进 diag 行，报「续传没接上」时一眼见上次存到哪。
        long doneBytes = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            Chunk c = sorted[i];
            long length = c.End - c.Start + 1;
            // 用刷盘前位置：仅含已入队字节，随后 FlushAsync 落盘。
            long position = ResumeSnapshotPolicy.ClampToFlushed(
                capturedPositions[i], c.Start, rangeLow, flushed);

            if (position > length)
            {
                position = length;
            }

            state.Chunks[i] = new ResumeChunk { Start = c.Start, End = c.End, Position = position };
            doneBytes += position;
        }

        // 2026-11-01（方案 B）：先吃小空洞再判可用。原一处洞即整份作废（实测洞恰 512KiB，178MB 续传从零重下），补洞只重下几百 KB。仅 gap >16MB 才整份作废。
        if (!state.IsUsable())
        {
            int filled = state.NormalizeGaps();
            if (filled > 0)
            {
                _logger?.LogDebug(
                    string.Format("续传状态有 {0} 处小空洞，已并入相邻分片（续传时重下这几段，不影响其余进度）",
                        filled));
            }
        }

        if (!state.IsUsable())
        {
            // 2026-11-01（方案 C）：补洞后仍不连续，只要**完整覆盖**照样存 —— 加载侧补成待下片（见 LoadResumeAsync）；只「首尾未盖住」才丢。
            if (state.CoversAll())
            {
                _logger?.LogDebug("续传表带空洞但完整覆盖，已保存（加载时会补成待下分片）");
            }
            else
            {
                // 首尾没盖住⇒存也无用，只让下次白读。此日志关键：无它，「取消后无续传」似保存未被调用。
                long expect = 0;
                string firstGap = "";
                foreach (var rc in state.Chunks)
                {
                    if (rc.Start != expect)
                    {
                        firstGap = string.Format("首处不连续：期望 Start={0}，实际 {1}（End={2}）", expect, rc.Start, rc.End);
                        break;
                    }

                    expect = rc.End + 1;
                }

                if (firstGap.Length == 0)
                {
                    firstGap = string.Format("末片 End 与总长不符：覆盖到 {0}，总长 {1}", expect, state.TotalBytes);
                }

                _logger?.LogWarning("续传状态不可用，已丢弃：" + firstGap);
                return;
            }
        }

        // 现场摘要：只进文件、只给人看（不参与判定），答「上次快照停在哪」。
        state.Diagnostics = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "chunks={0};done={1}MB;total={2}MB;flushed={3};flushOk={4};mode={5}",
            state.Chunks.Length,
            doneBytes >> 20,
            state.TotalBytes >> 20,
            flushed,
            flushOk ? "1" : "0",
            storage != null ? storage.Name : "none");

        try
        {
            await Options.ResumeStore.SaveAsync(_resumeKey, state, cancel).ConfigureAwait(false);
            _lastResumeSignature = progressSignature;
        }
        catch (OperationCanceledException)
        {
            // 收尾传 CancellationToken.None，正常不到此
        }
        catch (Exception ex)
        {
            // 存不下不影响下载，但须留痕，否则「续传丢失」无法归因。
            _logger?.LogWarning("续传快照保存失败（本次进度没能落盘）：" + ex.GetType().Name + " " + ex.Message);
        }
        }
        finally
        {
            // 无论成败/异常必恢复切分，否则引擎永不切。
            _chunkSplitPaused = false;
        }
    }

    /// <summary>
    /// 判据不匹配时的「归档」：把续传文件改名保留，绝不删除（用户硬性条件）。
    /// </summary>
    private async Task ArchiveResumeAsync(string reason)
    {
        _lastResumeSignature = 0;
        if (string.IsNullOrEmpty(_resumeKey)) return;
        try
        {
            await Options.ResumeStore.ArchiveAsync(_resumeKey, reason, CancellationToken.None).ConfigureAwait(false);
            _logger?.LogWarning("续传表已归档保留（不删除）：" + reason);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("续传表归档失败（文件仍在原处）：" + ex.GetType().Name + " " + ex.Message);
        }
    }

    private async Task ClearResumeAsync()
    {
        // 续传清空后签名归零（=未存过），下次保存才真落盘。
        _lastResumeSignature = 0;

        if (string.IsNullOrEmpty(_resumeKey))
        {
            return;
        }

        try
        {
            await Options.ResumeStore.ClearAsync(_resumeKey, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 清不掉仅残留文件，不影响结果
        }
    }

    private async Task<VerifyOutcome> VerifyContentAsync()
    {
        IContentValidator validator = Options.Validator;
        if (validator == null || Package.InMemoryStream || string.IsNullOrEmpty(Package.FileName))
        {
            return VerifyOutcome.Skip("未校验（内存流或没有目标路径）");
        }

        // 2026-11-06「假完成」：45.45MB 实测进度满、哈希只读到 0/262144 仍判可用。
        // 根因：ReceivedBytesSize/VerifyChunkCoverage 只信 Chunk.Position（内存计数），队头阻塞时它满而盘上为 0。
        // 只记日志不改判定：拦截靠 FusionDownloader 的 LinkLengthMismatchException；此处返 Fail 变 InvalidDataException、自愈失效。进度已改 EffectiveReceivedBytes（真实刷盘）。
        try
        {
            if (Package.TotalFileSize > 0 && System.IO.File.Exists(Package.FileName))
            {
                long realLen = new System.IO.FileInfo(Package.FileName).Length;
                if (realLen != Package.TotalFileSize)
                {
                    _logger?.LogWarning(string.Format(
                        "文件实际长度与总长不符（期望 {0} 字节，实际 {1} 字节），数据尚未全部落盘，"
                        + "完成后会由外层长度校验拦下并重新取链。",
                        Package.TotalFileSize, realLen));
                }
            }
        }
        catch { /* 只影响这一条「长度不符」告警的采集：取不到就跳过，真正的判定交给后面的哈希与长度校验。 */ }

        var expect = new HashExpectation
        {
            Sha256 = Options.ExpectedSha256,
            Sha1 = Options.ExpectedSha1,
            Md5 = Options.ExpectedMd5,
        };

        // 快速校验（严格校验关）：四网盘只做「覆盖+长度」，不跑全量哈希（UC/阿里/迅雷原读整文件，机械盘 110~220 秒），不跑网络抽样（夸克原 4 段，5~6 秒）⇒ 毫秒级。自愈在 FusionDownloader 外层。
        if (Options.QuickVerify)
        {
            VerifyOutcome coverage = VerifyChunkCoverage();
            if (!coverage.Ok)
            {
                _logger?.LogWarning("分片覆盖校验未通过：" + coverage.Message);
                return coverage;
            }
            _logger?.LogInfo("快速校验通过（分片覆盖 + 长度完整）：" + coverage.Message);
            return VerifyOutcome.Skip("快速校验：" + coverage.Message);
        }

        // 2026-10-28 兜底（原返 Skip=「没哈希就不查」）：共写**预分配满尺寸**（FusionDownloader 的 ReserveStorageSpaceBeforeStartingDownload=true → ConcurrentStream SetLength(总长)），长度判据失效；四网盘直链多不返 md5，HashExpectation 空 → Skip → 残缺也报完成。故用**分片表**：全片写满且恰覆盖 [0, 总长) 才算真下完 —— Position 是内存真实计数。
        if (expect.Sha256 == null && expect.Sha1 == null && expect.Md5 == null)
        {
            VerifyOutcome coverage = VerifyChunkCoverage();
            if (!coverage.Ok)
            {
                _logger?.LogWarning("分片覆盖校验未通过：" + coverage.Message);
                return coverage;
            }
            _logger?.LogInfo("分片覆盖校验通过：" + coverage.Message);
            // 覆盖校验过后仍交 validator：无哈希只返 Skip，但留「将来网盘返哈希」升级路。
        }
        else if (!Options.TrustExpectedHash)
        {
            // 2026-11-14：哈希不可信时**不跑全量哈希**。仅夸克 md5 与内容不符（2026-10-24 全量逐字节：9.54GB 本地 SHA-256=服务器，皆≠接口 md5）。UC 原因「同协议族」误划入，证据属夸克，已按 AGENTS.md 一·6/一·8 移出（DownloadSizing.TrustsExpectedHash）。全量哈希只产生「不符→抽样→放行」，代价 110~220 秒；改两条**不读全文件**判据：① 覆盖；② 4 段抽样（≤12 秒）。
            VerifyOutcome coverage = VerifyChunkCoverage();
            if (!coverage.Ok)
            {
                _logger?.LogWarning("分片覆盖校验未通过：" + coverage.Message);
                return coverage;
            }

            _logger?.LogInfo(string.Format(
                "跳过全量哈希（该来源的哈希元数据不可信）：{0}；改为抽样复核。", coverage.Message));

            SchedulePhase("正在复核文件内容…");
            int check;
            try
            {
                check = await CrossCheckAsync(_globalCancellationTokenSource.Token).ConfigureAwait(false);
            }
            finally
            {
                CancelScheduledPhase();
                Package.Phase = null;
            }

            if (check == CrossCheckDamaged)
            {
                // 抽样发现本地与服务器不一致 —— **真损坏**，必判失败。
                return VerifyOutcome.Fail("抽样复核",
                    "文件内容与服务器不一致（抽样逐字节复核发现差异）。请重新下载。");
            }

            if (check == CrossCheckMatched && !string.IsNullOrEmpty(_sourceKeyValue))
            {
                Md5Untrusted.TryAdd(_sourceKeyValue, 1);
            }

            // 必须返 Skip 而非 Warn：CrossCheckAsync 已跑完抽样（有差异→已返 Fail）。返 Warn 会让外层 StartDownload 的 if (verify.HashMismatch) **再跑一遍**，再花 12 秒；CrossCheckUnverified 不写 Md5Untrusted，第二次必不被短路。Skip（HashMismatch=false, Skipped=true）=「未做全量哈希，已在函数内判完」。
            return VerifyOutcome.Skip(check == CrossCheckMatched
                ? "跳过全量哈希（该网盘接口给的哈希与实际内容不符，属元数据问题）；"
                  + "已按服务器返回完整下载，抽样逐字节复核一致，文件可用"
                : "跳过全量哈希（该网盘接口给的哈希与实际内容不符，属元数据问题）；"
                  + "已按服务器声明的长度下完，抽样复核未能取到远端样本，无法逐字节比对，文件可用");
        }

        try
        {
            return await validator.VerifyAsync(Package.FileName, expect, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return VerifyOutcome.Fail("", "内容校验执行失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 无哈希时的完整性兜底：分片表必须「片片写满 + 首尾相接 + 总长吻合」。
    /// <para>
    /// 为什么必须把 <see cref="_splitChunks"/> 也算上：抢占会把一个慢分片的剩余区间
    /// 从中间切开，原分片的 <c>End</c> 被改小、后半段作为**新的 Chunk 对象**只存在于
    /// <see cref="_splitChunks"/> 里，<c>Package.Chunks</c> 数组看不见它。
    /// 只遍历数组会漏掉所有尾巴分片，把「还在下」误判成「已完成」。
    /// </para>
    /// </summary>
    private VerifyOutcome VerifyChunkCoverage()
    {
        Chunk[] chunks = Package?.Chunks;
        if (chunks == null || chunks.Length == 0)
            return VerifyOutcome.Skip("未校验（没有分片表）");

        var all = new List<Chunk>(chunks.Length + _splitChunks.Count);
        all.AddRange(chunks);
        foreach (var extra in _splitChunks.Values)
        {
            if (extra != null) all.Add(extra);
        }

        // 先逐片看谁没写满 —— 直接指出「哪片差多少字节」。2026-12-10（R-5）：不只看首片；实测只报「[x,y] 还差 262KB」无法辨「只此片断」还是「换链打断一大批」，故扫全表，写「未满片数+合计缺口+首片详情」。
        int unfinishedChunks = 0;
        long missingBytes = 0;
        Chunk firstUnfinished = null;
        foreach (Chunk c in all)
        {
            if (c == null || c.IsDownloadCompleted()) continue;
            unfinishedChunks++;
            long left = c.Length - Interlocked.Read(ref c.PositionRaw);
            if (left > 0) missingBytes += left;
            if (firstUnfinished == null) firstUnfinished = c;
        }
        if (firstUnfinished != null)
        {
            long firstLeft = firstUnfinished.Length - Interlocked.Read(ref firstUnfinished.PositionRaw);
            return VerifyOutcome.FailResumable("",
                string.Format(
                    "文件没有下载完整：{0} 个分片未下满，合计还差 {1} 字节；首个分片 [{2}, {3}] 还差 {4} 字节（已收 {5}/{6}）。请重新下载或续传。",
                    unfinishedChunks, missingBytes, firstUnfinished.Start, firstUnfinished.End,
                    firstLeft, Interlocked.Read(ref firstUnfinished.PositionRaw), firstUnfinished.Length));
        }

        // 再验「首尾相接+总长吻合」：片片满但重叠/有洞，拼出仍坏。
        Chunk[] sorted = all.ToArray();
        Array.Sort(sorted, (a, b) => a.Start.CompareTo(b.Start));

        long cursor = Options.RangeLow;
        foreach (Chunk c in sorted)
        {
            if (c.Start != cursor)
            {
                return VerifyOutcome.FailResumable("",
                    string.Format("文件内容不连续：期望从偏移 {0} 开始，实际分片从 {1} 开始。请重新下载。",
                        cursor, c.Start));
            }
            cursor = c.End + 1;
        }

        long expectEnd = Options.RangeLow + Package.TotalFileSize;
        if (cursor != expectEnd)
        {
            return VerifyOutcome.FailResumable("",
                string.Format("文件长度不符：分片只覆盖到 {0}，应为 {1}。请重新下载。", cursor, expectEnd));
        }

        return VerifyOutcome.Skip(string.Format(
            "未校验哈希（网盘接口没给），已按 {0} 个分片核对覆盖范围完整（共 {1} 字节）",
            sorted.Length, Package.TotalFileSize));
    }

    private void ValidateBeforeChunking(ResumeState resume)
    {
        CheckSingleChunkDownload();
        CheckSupportDownloadInRange();
        SetRangedSizes();
        CheckSizes(resume);
    }

    private void SetRangedSizes()
    {
        if (Options.RangeDownload)
        {
            if (!Package.IsSupportDownloadInRange)
            {
                throw new NotSupportedException("The server of your desired address does not support download in a specific range");
            }

            if (Options.RangeHigh < Options.RangeLow)
            {
                // 高低写反→交换。原 RangeLow = RangeHigh - 1：要 [100,50]（51 字节）变成 [49,50]（2 字节），静默下 2 字节还报成功。
                long swap = Options.RangeLow;
                Options.RangeLow = Options.RangeHigh;
                Options.RangeHigh = swap;
            }

            if (Options.RangeLow < 0)
            {
                Options.RangeLow = 0;
            }

            if (Options.RangeHigh < 0)
            {
                Options.RangeHigh = Options.RangeLow;
            }

            if (Package.TotalFileSize > 0)
            {
                Options.RangeHigh = Math.Min(Package.TotalFileSize, Options.RangeHigh);
            }

            Package.TotalFileSize = Options.RangeHigh - Options.RangeLow + 1;
        }
        else
        {
            Options.RangeHigh = Options.RangeLow = 0; // reset range options
        }
    }

    private void CheckSizes(ResumeState resume)
    {
        if (Options.CheckDiskSizeBeforeDownload && !Package.InMemoryStream)
        {
            // 2026-12-03（T02）：盘空间按「还需多少」查，非整份大小。共写预分配满尺寸、续传已占已下部分，要求「可用≥全量」等於要双倍空间 —— 25GB 文件在剩 25.5GB 的盘上报 not enough space（4 个诊断包实锤）。
            long already = resume != null && resume.ReceivedBytes > 0 ? resume.ReceivedBytes : 0;
            long remain = Package.TotalFileSize - already;
            if (remain < 0) remain = 0;
            FileHelper.ThrowIfNotEnoughSpace(remain, Package.FileName);
        }
    }

    private void CheckSingleChunkDownload()
    {
        // 只把「未知/负数」归一为 0。原 <= 1 把 1 字节文件当 0 字节 —— 不下、落空文件还报成功。
        if (Package.TotalFileSize < 0)
            Package.TotalFileSize = 0;

        if (Package.TotalFileSize <= Options.MinimumSizeOfChunking)
            SetSingleChunkDownload();
    }

    private void CheckSupportDownloadInRange()
    {
        if (Package.IsSupportDownloadInRange == false)
            SetSingleChunkDownload();
    }

    private void SetSingleChunkDownload()
    {
        Options.ChunkCount = 1;
        Options.ParallelCount = 1;
        _parallelSemaphore = new SemaphoreSlim(1, 1);
    }

    private async Task ParallelDownload(PauseToken pauseToken)
    {
        // 未启用抢占、未开播放优先级 → bezzad 原生路径（chunk=task，SemaphoreSlim），行为不变。播放优先级须走队列：原生路径每 chunk 一 Task、全派发，SetPriorityWindow 静默失效。2026-11-01：去掉「片数<4 走原生」短路 —— 它把**片少**任务排除在队列外，而 TryRefillTail 只在队列路径。
        if ((!Options.EnableSlowChunkPreemption && !Options.EnablePlaybackPriority)
            || Package.Chunks == null || Package.Chunks.Length == 0)
        {
            var tasks0 = GetChunksTasks(pauseToken);
            var result0 = Task.WhenAll(tasks0);
            await result0.ConfigureAwait(false);

            if (result0.IsFaulted)
            {
                throw result0.Exception;
            }
            return;
        }

        await ParallelDownloadWithPreemption(pauseToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 队列 + worker 池 + 慢连接抢占。
    ///
    /// 与原生模型的区别：原生是「每个 chunk 一个 Task，SemaphoreSlim 限并发」，
    /// 分片边界在开始前就固定死了。这里改成「chunk 进队列、worker 循环领取」，
    /// 于是运行期可以把某个慢分片的剩余区间切一半塞回队列，让空闲 worker 抢走。
    ///
    /// 切分的安全性：
    ///  - <see cref="Chunk.End"/> 在 x64 上是对齐的 8 字节字段，读写原子；
    ///  - 原分片把 End 改小后，<c>ReadStream</c> 的循环条件 <c>CanWrite</c>
    ///    （Start + Position &lt; End）自然为 false 并退出，
    ///    <c>EmptyLength</c> 也会把多读的字节夹成 0 丢弃；
    ///  - 新分片的区间是 [切点, 原 End]，与原分片已写的部分**不重叠**，
    ///    写盘位置 <c>Start + Position</c> 各自独立，不会互相覆盖。
    /// </summary>
    private async Task ParallelDownloadWithPreemption(PauseToken pauseToken)
    {
        var queue = new ChunkQueue();
        foreach (var chunk in Package.Chunks)
            queue.Enqueue(chunk);

        // 播放窗口可能下单前已设（点「边下边看」再开始），此处按当前窗口重排，让窗口片进高优先级队列。
        ApplyPriorityWindowToQueue(queue);

        // 活跃片（正在下）：抢占监控看进度
        var active = new ConcurrentDictionary<string, Chunk>();
        _activeChunks = active;

        // 2026-11-01（「末段严重掉速、只用极少线程」直接根因）：原把 worker 数夹到 Package.Chunks.Length，配合**末段补片**成死锁 —— 剩 3 片、worker 也 3，速度恒=3×单连接。正解：worker 按 **Options.ParallelCount** 开满，只受 MaxRealConcurrency 限；片不够则阻塞 queue.TryTake（50ms）；多直链**每链各吃一份并发**（refs/YunX 思路，片按 Chunk.Start % 链数落链）。
        int linkCount = (Options.AlternateUrls != null && Options.AlternateUrls.Count > 1)
            ? Options.AlternateUrls.Count : 1;
        int workerCount = Options.ParallelCount * linkCount;
        if (workerCount < 1) workerCount = 1;
        if (workerCount > ChunkSplitter.MaxRealConcurrency)
            workerCount = ChunkSplitter.MaxRealConcurrency;

        var cancel = _globalCancellationTokenSource.Token;
        var stopMonitor = new CancellationTokenSource();
        Exception firstError = null;
        var errorLock = new object();

        // ---- 抢占监控 ----
        var monitor = Task.Run(async () =>
        {
            var lastPos = new Dictionary<string, long>();
            var lastTick = new Dictionary<string, int>();

            while (!stopMonitor.IsCancellationRequested && !cancel.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(Options.PreemptIntervalMs, stopMonitor.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }

                try
                {
                    // 抢断新片先进普通队列，此处按当前播放窗口再提升。窗口运行期可变（拖进度），每轮看一眼，成本仅一次 List 扫描。
                    ApplyPriorityWindowToQueue(queue);

                    // ---- 2026-11-07：动态慢阈值改 PreemptRound 用**中位数** ----
                    // 原按「总速度÷在飞数」算平均：少数快连接拉高平均 —— 实测「170/254 路低于 12KB/s，平均 33.0KB/s」，判慢线 16.5，170 路全线下→全重连；_liveWorkers 又含空闲者。中位数无此二病。

                    PreemptRound(active, queue, lastPos, lastTick, cancel);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _logger?.LogDebug($"慢片抢占本轮失败：{ex.Message}");
                }
            }
        }, stopMonitor.Token);

        // ---- 慢启动闸门（2026-11-05，对齐 refs/gopeed slowStartController）----
        // worker 池一次开满 → 开局 256 DNS+256 TCP+256 TLS+256 Range；任一抖动令大批连接**同时**失败、退避、重连 ⇒ 吞吐塌陷。分批放行（1→2→4→16→256）变「局部失败」。
        SlowStartGate slowGate = Options.EnableSlowStart ? new SlowStartGate(workerCount) : null;
        // 已领过活的 worker 数（慢启动判据，见驱动器）
        int slowStartStarted = 0;

        // 小文件豁免：片数 ≤8 时慢启动让「本该 8 路并行」退化成「1 路慢慢爬」—— 防握手风暴收益远小于串行损失。
        // 判据用片数非文件大小：规划器对小文件本就切得少，片数才决定「能开几路」。
        if (slowGate != null && Package.Chunks.Length <= 8)
        {
            slowGate.OpenAll();
        }
        var slowStartClock = slowGate != null ? System.Diagnostics.Stopwatch.StartNew() : null;
        Task slowStartDriver = null;
        if (slowGate != null)
        {
            slowStartDriver = Task.Run(async () =>
            {
                try
                {
                    while (!slowGate.Done && !stopMonitor.IsCancellationRequested
                           && !cancel.IsCancellationRequested)
                    {
                        await Task.Delay(150, stopMonitor.Token).ConfigureAwait(false);

                        // 放行下批判据：**已放行车道被 worker 占满**（_liveWorkers ≥ 已放行数），说明真在传；不判快慢。须先判「全部下完」，否则 worker 干等、Task.WhenAll 不返 → stopMonitor 不取消 → 死锁。
                        if (AllChunksDone())
                        {
                            slowGate.OpenAll();
                            break;
                        }

                        // 判据用「已真正领过活的 worker 数」非「此刻在飞数」：在飞数随单片下完归 0，只看它则 1 路放行时下完一片后闸门再无推动，只干等 10 秒硬超时 —— 慢启动变 10 秒卡顿。
                        int started = Volatile.Read(ref slowStartStarted);
                        bool healthy = started >= slowGate.Allowed;
                        // 硬超时兜底：CDN 卡住不返数据不能无限等，否则被慢启动卡死。
                        bool timedOut = slowStartClock.ElapsedMilliseconds >= Options.SlowStartMaxWaitMs;
                        if (healthy || timedOut)
                            slowGate.Advance();
                    }
                }
                catch (OperationCanceledException) { /* stopMonitor 取消时 Delay 抛 OCE 是慢启动驱动器的正常退出信号，finally 里会 OpenAll 放开全部车道。 */ }
                catch (Exception ex) { _logger?.LogDebug("慢启动推进失败: " + ex.Message); }
                finally
                {
                    // 无论怎样退出必放开全部车道，否则推进任务异常时剩余 worker 永卡闸门前。
                    slowGate.OpenAll();
                }
            });
        }

        // ---- worker 池 ----
        // 抢占路径不走信号量，活跃数自数（见 LiveActiveChunks）。
        Volatile.Write(ref _liveWorkers, 0);
        var workers = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            int workerIndex = w;   // 闭包捕获：不能直接捕获循环变量
            workers[w] = Task.Run(async () =>
            {
                // 慢启动：轮到自己前先等（每 30ms 看闸门）。等待须在 while **之外**：只等一次，放行后跑到结束。
                while (slowGate != null && !slowGate.IsAllowed(workerIndex))
                {
                    if (cancel.IsCancellationRequested)
                        return;
                    try { await Task.Delay(30, cancel).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }

                // 2026-11-07：放行后**错峰建连**（对齐 refs/YunX `min(i, 8)×25ms`，见 DownloadManager.kt STAGGER_CAP/STAGGER_MS）。240 worker 同时 TCP+TLS，握手 CPU 密集、期间零下载；家宽 NAT/PPS 也吃不下。仅前 8 个拉开 25ms，总延迟 ≤175ms。上限 8 照抄 YunX 实测。
                {
                    const int staggerCap = 8;
                    const int staggerMs = 25;
                    int slots = workerIndex < staggerCap ? workerIndex : staggerCap - 1;
                    if (slots > 0)
                    {
                        if (cancel.IsCancellationRequested)
                            return;
                        try { await Task.Delay(slots * staggerMs, cancel).ConfigureAwait(false); }
                        catch (OperationCanceledException) { return; }
                    }
                }

                bool tookFirstChunk = false;
                // 连续空转轮数（2026-11-08）：用于空闲 worker 指数退避，见 Task.Delay 分支。
                int idleRounds = 0;

                while (!cancel.IsCancellationRequested)
                {
                    // 2026-11-08：爬坡「刹车」。ConnectionClimber 只许 ≤_climbCap 在飞，超额 worker 等 —— 降并发但**不打断在跑连接**。安全阀：仅「真有 _climbCap 条在飞」才等，否则全断⇒死锁；用 active.Count 而非 _liveWorkers。
                    // 二次修正：按 **worker 序号**放行；旧版 `active.Count >= capNow` 是死代码（cap 恒 >active）。收尾高序号睡死、不再抢 _tailRefillGate，低序号仍能 TryRefillTail。
                    int capNow = _climbCap;
                    if (capNow > 0 && workerIndex >= capNow)
                    {
                        try { await Task.Delay(200, cancel).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }

                    Chunk chunk;
                    if (!queue.TryTake(out chunk))
                    {
                        // 队列空：全下完则收工，否则等（或有抢断新片）
                        if (AllChunksDone())
                            break;

                        // 2026-11-01 新增「末段补片」（refs/YunX 尾部收缩，见 TryRefillTail）：原只傻等 50ms，末段「队列空、剩几个大片」⇒ worker 空转、速度塌到「剩余片数×单连接」。现首个空闲 worker 把大片切碎回队。
                        if (TryRefillTail(queue, active))
                        {
                            idleRounds = 0;
                            continue;
                        }

                        // 2026-11-08：空闲 worker **指数退避**。实测（443MB/4096 路）：收尾剩 1% 时队列最多几十片，4000+ worker 空转、每 50ms 抢 _tailRefillGate 遍历 active —— 每秒 8 万次无效加锁（「3.39→845→414 KB/s」下坡一部分源于此）。做法：空转越多睡越久（50→400，封顶 500ms），领活清零。
                        if (idleRounds < 6)
                            idleRounds++;
                        int idleDelayMs = 50 << Math.Min(idleRounds, 3);   // 50/100/200/400
                        if (idleDelayMs > 500)
                            idleDelayMs = 500;

                        try { await Task.Delay(idleDelayMs, cancel).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }

                    // 慢启动判据：此 worker 首次领活=真跑起来了（见 slowStartDriver），只记第一次。
                    if (!tookFirstChunk)
                    {
                        tookFirstChunk = true;
                        Interlocked.Increment(ref slowStartStarted);
                    }
                    idleRounds = 0;
                    active[chunk.Id] = chunk;
                    Interlocked.Increment(ref _liveWorkers);
                    try
                    {
                        var request = _requestInstances[0];
                        await DownloadChunkNoSemaphore(chunk, request, pauseToken, _globalCancellationTokenSource, workerIndex)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        lock (errorLock)
                        {
                            if (firstError == null) firstError = ex;
                        }
                        _globalCancellationTokenSource.Cancel(false);
                        break;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _liveWorkers);
                        Chunk ignored;
                        active.TryRemove(chunk.Id, out ignored);

                        // 2026-11-14 修「结尾卡 99%」：片未下满必须回队，否则「不在 queue、不在 active、IsDownloadCompleted()==false」⇒ AllChunksDone() 恒 false ⇒ worker 空转死循环。2026-11-22：被熔断「让路」的片到点回队。
                        if (!chunk.IsDownloadCompleted())
                        {
                            // 2026-12-10（R-5）：片被打断「已收未满」必留痕 —— 它是最小证据单位：换链断流、掉队换连接、h2 流 RST 终成此行。只记 Position>0 且 15 秒最多一条。
                            try
                            {
                                long receivedNow = Interlocked.Read(ref chunk.PositionRaw);
                                long nowTicks = Environment.TickCount;
                                long lastTicks = Interlocked.Read(ref _lastPartialRequeueLogTicks);
                                if (receivedNow > 0
                                    && unchecked(nowTicks - lastTicks) > 15000
                                    && Interlocked.CompareExchange(ref _lastPartialRequeueLogTicks, nowTicks, lastTicks) == lastTicks)
                                {
                                    _logger?.LogWarning("分片 " + chunk.Id + " 未下满被回队：已收 "
                                        + receivedNow + "/" + chunk.Length + "，剩余 " + (chunk.Length - receivedNow));
                                }
                            }
                            catch
                            {
                                // 纯观测：统计失败不得影响回队，否则片永久脱队。
                            }
                            long cooldownMs = chunk.CooldownRemainingMs;
                            if (cooldownMs > 0)
                            {
                                _ = Task.Run(async () =>
                                {
                                    try { await Task.Delay((int)cooldownMs).ConfigureAwait(false); }
                                    catch { /* 分片冷却的延时被取消（任务收尾）时也必须走 finally 把分片放回队列，这里只 observe 取消异常。 */ }
                                    finally
                                    {
                                        chunk.ClearCooldown();
                                        queue.Enqueue(chunk);
                                    }
                                });
                            }
                            else
                            {
                                queue.Enqueue(chunk);
                            }
                        }
                    }
                }
            }, cancel);
        }

        try
        {
            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            stopMonitor.Cancel();
            try { await monitor.ConfigureAwait(false); } catch { /* monitor 已被 stopMonitor 取消、内部异常都降级成 Detail；这里只等它退出，真正的错误由 firstError 抛出。 */ }
            if (slowStartDriver != null)
            {
                // 先放全部车道再等退出：驱动器退出也 OpenAll，提前放可避「驱动器卡 Task.Delay、worker 等闸门」窗口。
                slowGate.OpenAll();
                try { await slowStartDriver.ConfigureAwait(false); } catch { /* 慢启动驱动器同理：先 OpenAll 再等它收尾，取消导致的异常不能盖住 firstError。 */ }
            }
            stopMonitor.Dispose();
        }

        if (firstError != null)
            throw firstError;
    }

    // ===== 播放优先级（边下边看） =====

    /// <summary>
    /// 播放窗口起点（字节偏移）。-1 表示未设置，队列不做任何重排。
    /// 用 Interlocked 读写：UI 线程随时可能设置，worker 线程随时可能读取。
    /// </summary>
    private long _priorityStart = -1;

    /// <summary>播放窗口长度（字节）。0 表示未设置。</summary>
    private long _priorityLength;

    /// <summary>
    /// 设置「播放优先级窗口」：告诉下载器从现在开始优先下 [start, start+length) 这段数据。
    ///
    /// 为什么需要它：MP4 的 moov 由 <see cref="TryFetchMoovFirstAsync"/> 单独处理，
    /// 但 mdat 里的视频帧仍按分片顺序下。用户拖动播放进度后，播放器要读的位置
    /// 可能还在队列很后面，于是播几秒就卡住。把窗口内的分片提到高优先级队列，
    /// 就能让「马上要读的数据」先到。
    ///
    /// 线程安全：任意线程可调用；设置后下一次 worker 取任务 / 监控轮询即生效。
    /// 传 <paramref name="length"/> = 0 表示取消优先级（恢复纯 FIFO）。
    /// </summary>
    /// <summary>边下边看「跟随空洞」是否开启（点播放时打开）。</summary>
    private volatile bool _playbackFollow;

        /// <summary>跟随起点（播放位置；0 = 从头播）。一律用 Interlocked 读写 —— 本地代理线程会挪它。</summary>
        private long _playbackFollowAnchor;

        /// <summary>索引区优先（独立于播放锚点）：探测/尾部请求登记的区间。2026-12-20 起播优化。</summary>
        private long _playbackIndexStart = -1;
        private long _playbackIndexEnd = -1;
        private DateTime _playbackIndexUtc = DateTime.MinValue;

        /// <summary>索引区优先最多保留这么久（播放器反复探测不该把队列长期钉在尾部）。</summary>
        private const int PlaybackIndexMaxSeconds = 300;

        /// <summary>救援通道：一次只救一段、预算 15 秒、最小分块 16KB（2026-12-20 起播优化）。</summary>
        private int _rescueRunning;
        private long _rescueLastOffset = -1;
        private DateTime _rescueLastUtc = DateTime.MinValue;
        private const int RescueBudgetMs = 15000;
        private const long RescueMinPieceBytes = 16L * 1024;

        /// <summary>播放相关调试日志的节流（2026-12-20：逐条记录刷屏，改为首条 + 汇总）。</summary>
        private int _nudgeLogCount;
        private long _followLogTicks;
        private long _indexLogTicks;

    /// <summary>「已连续下完的前缀」缓存（秒级），给本地播放代理用。</summary>
    private long _prefixCacheBytes;
    private long _prefixCacheAtTicks;

    /// <summary>
    /// 从偏移 0 开始、已经连续下完的字节数（第一个未完成分片的起点）。
    /// <para>
    /// 🚨 2026-12-13（F 方案）：本地播放代理靠它判断「这一段能不能读」——
    /// 共写模式是预分配 + 随机写，文件长度恒等于总长，光看长度分不清空洞；
    /// 而播放器是顺序读，所以只需要「连续前缀」这一个量就够。
    /// 1 秒缓存：代理每 64KB 查一次，不能每次都扫几千片。
    /// </para>
    /// </summary>
    public long ContiguousDownloadedPrefix()
    {
        long now = Environment.TickCount;
        if (now - Interlocked.Read(ref _prefixCacheAtTicks) < 1000)
            return Interlocked.Read(ref _prefixCacheBytes);

        long prefix = 0;
        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || !c.IsDownloadCompleted())
                    break;
                prefix = c.End + 1;
            }
        }

        Interlocked.Exchange(ref _prefixCacheBytes, prefix);
        Interlocked.Exchange(ref _prefixCacheAtTicks, now);
        return prefix;
    }

    /// <summary>
    /// 边下边看（本地代理）：<c>[from, to]</c> 这段字节现在能不能读。
    ///
    /// <para>
    /// 🚨 2026-12-13：第一版判的是「从 0 开始的连续前缀」。播放器（VLC/mpv）打开 MKV/MP4 时
    /// 一定会跳到文件末尾去读索引（Cues / SeekHead / moov），而末尾永远落在前缀之外 ——
    /// 于是每个请求都要死等 60 秒再被断开，用户看到的就是「一直在加载」。
    /// 按分片判就不会：已经收满的片不管在文件哪个位置都能读，只有真正没下的那一片才等。
    /// </para>
    /// </summary>
    public bool IsRangeDownloaded(long from, long to)
    {
        if (to < from)
            return true;
        if (from < 0)
            from = 0;

        long covered = from;

        // ① 顺序写：文件自 0 连续增长，Storage.Length=已连续刷盘偏移，其前字节必在盘上 —— 不必等整片。
        if (Package != null
            && Package.Storage is SequentialFileStorage
            && to < Package.FlushedBytes)
            return true;

        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || c.End < covered)
                    continue;
                if (c.Start > covered)
                    break;                 // 片表按 Start 升序：出现空洞，后面只会更晚
                if (!c.IsDownloadCompleted())
                    return IsPartiallyDownloaded(covered, to);
                covered = c.End + 1;
                if (covered > to)
                    return true;
            }
        }

        // 抢断子分片不在 Package.Chunks，用它补剩余段。
        if (covered <= to && _splitChunks.Count > 0)
        {
            var pending = new List<Chunk>();
            foreach (var kv in _splitChunks)
            {
                Chunk c = kv.Value;
                if (c != null && c.End >= covered && c.Start <= to)
                    pending.Add(c);
            }
            if (pending.Count > 0)
            {
                pending.Sort((x, y) => x.Start.CompareTo(y.Start));
                for (int i = 0; i < pending.Count; i++)
                {
                    Chunk c = pending[i];
                    if (c.End < covered)
                        continue;
                    if (c.Start > covered)
                        return false;
                    if (!c.IsDownloadCompleted())
                        return IsPartiallyDownloaded(covered, to);
                    covered = c.End + 1;
                    if (covered > to)
                        return true;
                }
            }
        }

        return covered > to;
    }

    // / <summary>
    public long ReadableEndFrom(long from, long limit)
    {
        if (from < 0)
            from = 0;

        // 代理把 from-1 当「零字节」→ 等超时 → 断连
        long total = Package != null ? Package.TotalFileSize : 0;
        if (total <= 0)
            return long.MaxValue;

        long maxEnd = Math.Min(from + Math.Max(limit, 0), total - 1);
        if (maxEnd < from)
            return long.MaxValue;

        long lo = from;
        long hi = maxEnd;
        long best = from - 1;
        while (lo <= hi)
        {
            long mid = lo + ((hi - lo) >> 1);
            bool ok;
            try
            {
                ok = IsRangeDownloaded(from, mid);
            }
            catch
            {
                ok = false;
            }

            if (ok)
            {
                best = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return best;
    }

    /// <summary>
    /// 分片还<b>没收满</b>时的兜底判据：<c>[from, to]</c> 这段字节有没有真的交给过落盘层。
    ///
    /// <para>
    /// 🚨 为什么必须有（2026-12-13 实测的死锁）：按分片判可读之后，分片 0 只要没**收满**
    /// 就连第一个字节都不给；而那条连接可能已经掉队、换链额度也用完了（日志：
    /// 「分片 0 已收 334954/1048576，实际 0 B/s」→ 等 10 秒断开 → 播放器重试 → 还是同一片），
    /// 于是「等多久都无法观看」。共写模式的落盘层有 <see cref="ChunkWriteLedger"/>
    /// （写入区间并集），拿它判断这一段是否真写下去了，播放器就能先读已经写好的头。
    /// </para>
    /// <para>
    /// ⚠️ 账本记的是「已交给落盘层」而不是「已 fsync 到盘」；写合并队列里通常只积压几十毫秒的量，
    /// 加上代理本来就会在等待时调 <see cref="FlushForPlayback"/>，读到零填充的概率很低。
    /// </para>
    /// </summary>
    private bool IsPartiallyDownloaded(long from, long to)
    {
        IChunkStorage storage = Package?.Storage;
        if (storage == null)
            return false;

        SharedFileStorage shared = storage as SharedFileStorage;
        if (shared != null)
            return shared.Ledger.Covers(from, to);

        try
        {
            return to < storage.Length;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>开启跟随的时刻（UTC）。用它做「开播两分钟后降级」的判据。</summary>
    private DateTime _playbackFollowUtc;

    /// <summary>
    /// 播放窗口（字节）。
    /// <para>
    /// 🚨 2026-12-13（D 方案）：第一版给了 64MB 且永不过期，等于把「播放区」变成整个任务的
    /// 调度中心 —— 大量 worker 被吸进小窗口，全局分散并发退化成近似顺序，
    /// 实测速度从 12~16 MB/s 掉到 4~5 MB/s。
    /// 现在窗口只有 24MB（4K 片长 1.75MB 时约 13 片，封顶 16 片），
    /// 并且**只影响窗口内的分片**，窗口外的队列顺序一个字节都不动。
    /// </para>
    /// </summary>
    private const long PlaybackWindowBytes = 24L * 1024 * 1024;

    /// <summary>播放窗口最多占用多少个分片（防止 256KB/64KB 的尾巴片把上百片吸进窗口）。</summary>
    private const int PlaybackWindowMaxChunks = 16;

    /// <summary>
    /// 播放器卡住时的切分下限（64KB）。
    ///
    /// <para>
    /// 正常下载期用 <see cref="DownloadConfiguration.PreemptMinBytes"/>（512KB）是为了少握手、少切碎；
    /// 但 <see cref="TrySplitChunk"/> 要求「切完两半都不小于下限」，于是 1MB 的分片
    /// 剩余 700KB 时**永远切不动** —— 而播放器等的恰恰是「这一片补上」。
    /// 实测（2026-12-13）：分片 0 收了 334954 字节后连接 0 B/s、换链 3/3 用完，
    /// 播放器等多久都不出画面。这里给播放器一条更激进的路。
    /// </para>
    /// </summary>
    private const long PlaybackSplitMinBytes = 64L * 1024;

    /// <summary>
    /// 播放器卡住、且该分片换链额度已用完的偏移（-1 = 没有）。
    /// 由 <see cref="NudgeChunkAt"/> 登记、<see cref="PreemptRound"/> 消费（它手里才有队列）。
    /// </summary>
    private long _playbackSplitOffset = -1;

    /// <summary>播放器卡住时「重置换链额度」的次数（每次开播清零，最多 2 轮）。</summary>
    private int _playbackReconnectResets;

    /// <summary>开播多久后降级成「只保第一个洞」的小窗口（秒）。</summary>
    private const int PlaybackFollowFullSeconds = 120;

    /// <summary>降级后的窗口（字节）：只够播放器再读几秒，几乎不影响全局调度。</summary>
    private const long PlaybackWindowDegradedBytes = 4L * 1024 * 1024;

    /// <summary>
    /// 打开「边下边看跟随」：下载期间持续把**播放位置之后的第一个空洞**提到队列最前，
    /// 空洞补齐后窗口自动往后推进。
    /// <para>
    /// 🚨 2026-12-13：原来点播放只设一次「[已下载字节数, +64MB)」的窗口 ——
    /// 那个起点是总进度，落在文件中间；而播放器是**从头往后顺序读**的，
    /// 它卡在开头第一个没下的区间上，那里永远排不上优先级，于是「只能播几秒」。
    /// 现在改成跟随空洞：补掉第一个洞，播放位置自然往前走，窗口跟着走。
    /// 只影响这一个任务的取片顺序，不动并发、不动换链。
    /// </para>
    /// </summary>
    public void SetPlaybackFollow(long anchor)
    {
        Interlocked.Exchange(ref _playbackReconnectResets, 0);
        Interlocked.Exchange(ref _playbackFollowAnchor, anchor < 0 ? 0 : anchor);
        _playbackFollowUtc = DateTime.UtcNow;
        _playbackFollow = true;
        _logger?.LogDebug("边下边看：开始跟随第一个空洞（起点 " + anchor + "）");
    }

    /// <summary>
    /// 播放器正在读的位置：把这个偏移所在的分片提到队列最前。
    ///
    /// <para>
    /// 本地播放代理发现「这段还没下完」时调用。与 <see cref="SetPlaybackFollow"/> 的区别：
    /// 不重置「开播两分钟」的计时 —— 播放器可能每秒闪一下索引区，重复重置会让窗口
    /// 永远停在大窗口上，白白占住调度。
    /// </para>
    /// </summary>
        public void PointPlaybackAt(long anchor)
        {
            Interlocked.Exchange(ref _playbackFollowAnchor, anchor < 0 ? 0 : anchor);
            if (_playbackFollow)
                return;
            _playbackFollowUtc = DateTime.UtcNow;
            _playbackFollow = true;
        }

        /// <summary>
        /// 边下边看：索引区（尾部/探测）优先登记。**不挪播放锚点** ——
        /// 播放器探测头尾时若把锚点拽过去，跟随窗口会离开数据流，头块与索引互相抢
        /// （2026-12-20 起播优化）。区间在 <see cref="ApplyIndexPriorityToQueue"/> 里单独置顶。
        /// </summary>
        public void PointIndexAt(long from, long to)
        {
            if (from < 0) from = 0;
            if (to < from) return;
            Interlocked.Exchange(ref _playbackIndexEnd, to);
            Interlocked.Exchange(ref _playbackIndexStart, from);
            _playbackIndexUtc = DateTime.UtcNow;
        }

        /// <summary>
        /// 边下边看救援（2026-12-20）：播放器卡在索引/探测的**小区间**时，直接并行抓这一小段
        /// 写到正确偏移并登记可读 —— 不占队列、不动分片账。
        ///
        /// <para>
        /// 为什么需要：真机日志里 7.44GB 文件的最后 82KB（moov）落在一条约 4KB/s 的慢连接上，
        /// 换链 10 次都没提速，而剩余不足 128KB 又触发不了切片，起播白等 22.5 秒。
        /// 主分片之后会照常把同一段再写一遍（内容一致），所以这里只是「提前补齐」，不改变分片边界。
        /// </para>
        /// </summary>
        public void RescueRange(long from, long to)
        {
            if (from < 0) from = 0;
            if (to < from) return;
            long total = Package != null ? Package.TotalFileSize : 0;
            if (total > 0 && to > total - 1) to = total - 1;
            long len = to - from + 1;
            if (len <= 0 || len > GeZi.Core.Support.PlaybackRange.RescueMaxBytes)
                return;
            var shared = Package?.Storage as SharedFileStorage;
            if (shared == null)
                return;                       // 只有共写（预分配随机写）能这样补
            if (shared.Ledger.Covers(from, to))
                return;                       // 已经有了
            // 同一位置 1.5 秒内不重复救；一次只救一段。
            if (_rescueLastOffset == from
                && (DateTime.UtcNow - _rescueLastUtc).TotalMilliseconds < 1500)
                return;
            if (Interlocked.Increment(ref _rescueRunning) > 2)
            {
                Interlocked.Decrement(ref _rescueRunning);
                return;
            }
            IChunkTransport transport = Options.Transport;
            Request first = _requestInstances.FirstOrDefault();
            if (transport == null || first == null || first.Address == null)
            {
                Interlocked.Decrement(ref _rescueRunning);
                return;
            }
            _rescueLastOffset = from;
            _rescueLastUtc = DateTime.UtcNow;
            long f = from, t = to;
            Task.Run(async () =>
            {
                try
                {
                    using (var budget = CancellationTokenSource.CreateLinkedTokenSource(
                        _globalCancellationTokenSource.Token))
                    {
                        budget.CancelAfter(RescueBudgetMs);
                        // 2026-12-21：块大小按网盘分家 —— 夸克/UC 单连接约 51KB/s，块小一点并行更多；
                        // 阿里/迅雷单连接快，块大一点少握手。
                        bool h2Pan = Options.PanKind == (int)GeZi.Core.Api.PanKind.Quark
                                     || Options.PanKind == (int)GeZi.Core.Api.PanKind.Uc;
                        long pieceTarget = h2Pan ? 256L * 1024 : 512L * 1024;
                        int pieces = (int)Math.Min(16, Math.Max(1, len / pieceTarget));
                        long pieceBytes = (len + pieces - 1) / pieces;
                        var tasks = new Task[pieces];
                        for (int i = 0; i < pieces; i++)
                        {
                            int idx = i;
                            long pStart = f + idx * pieceBytes;
                            if (pStart > t) { tasks[idx] = Task.FromResult(0); continue; }
                            long pEnd = Math.Min(pStart + pieceBytes, t + 1) - 1;
                            int want = (int)(pEnd - pStart + 1);
                            tasks[idx] = Task.Run(async () =>
                            {
                                try
                                {
                                    using (ChunkResponse piece = await OpenRangeAsync(transport, first,
                                               pStart, pEnd, budget.Token).ConfigureAwait(false))
                                    {
                                        byte[] buf = await ReadAllAsync(piece.Stream, want, budget.Token)
                                            .ConfigureAwait(false);
                                        if (buf != null && buf.Length == want)
                                        {
                                            Package.Storage.WriteBypass(pStart, buf, buf.Length);
                                            shared.Ledger.Record(pStart, buf.Length);
                                        }
                                    }
                                }
                                catch (OperationCanceledException) { }
                                catch (Exception ex)
                                {
                                    _logger?.LogDebug("边下边看救援：分块失败（不影响下载）：" + ex.Message);
                                }
                            }, budget.Token);
                        }
                        await Task.WhenAll(tasks).ConfigureAwait(false);
                        try { await Package.Storage.FlushAsync(force: true).ConfigureAwait(false); }
                        catch { /* 刷盘失败由代理的等待刷盘兜底 */ }
                        _logger?.LogInfo("边下边看救援：已并行补齐 [" + f + ", " + t + "]（" + pieces + " 块）");
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    _logger?.LogDebug("边下边看救援失败（不影响下载）：" + ex.Message);
                }
                finally
                {
                    Interlocked.Decrement(ref _rescueRunning);
                }
            });
        }

    /// <summary>
    /// 播放器在 <paramref name="offset"/> 等了好久还没数据：给覆盖这里的分片换一条直链。
    ///
    /// <para>
    /// 🚨 2026-12-13：往回拖进度条时，播放器要读的位置往往落在一个「分片已经开下、
    /// 但那条连接很慢」的洞里。1024 路并发时队列里没有待领的片，光靠「提到队首」
    /// 一点用都没有（那片已经在飞）。唯一能立刻改变现状的是换链 —— 用户实测过
    /// 换一条新直链会明显加速。
    /// </para>
    /// <para>
    /// 只对**未完成**的那一片下手，已经下完的片不受影响；不改变分片边界、不丢已收字节。
    /// </para>
    /// </summary>
    public void NudgeChunkAt(long offset)
    {
        Chunk target = null;

        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || c.End < offset)
                    continue;
                if (c.Start > offset)
                    break;
                if (!c.IsDownloadCompleted())
                    target = c;
                break;
            }
        }

        if (target == null && _splitChunks.Count > 0)
        {
            foreach (var kv in _splitChunks)
            {
                Chunk c = kv.Value;
                if (c == null || c.Start > offset || c.End < offset)
                    continue;
                if (!c.IsDownloadCompleted())
                    target = c;
                break;
            }
        }

        if (target == null)
            return;

            target.RequestForcedReconnect();

            // 2026-12-20（起播优化）：播放器主动 Nudge（代理每 2 秒一次）时就登记切片，
            // 不等换链额度用尽 —— 慢链是 CDN 按 Range 限速，早点把剩余区间摊给更多连接。
            // 只登记「剩余还够切」的片，避免把已经很小的片反复切碎。
            long remaining = target.End - Interlocked.Read(ref target.PositionRaw);
            if (remaining > PlaybackSplitMinBytes * 2)
                Interlocked.Exchange(ref _playbackSplitOffset, offset);

            // 换链额度尽（此 Range 被限速，换哪条都慢）：登记「请切片」，让 PreemptRound 以更小下限摊剩余区间。
            if (target.SpeedReconnectCount >= Options.MaxSpeedReconnects)
            {
                // 🚨 2026-12-20：播放器等的是「这一片」，额度用完就干等是错的 ——
                // 慢链是 CDN 按 Range 限速，换到别的节点可能立刻变快。
                // 🚨 2026-12-21：重置不能无上限（用户担心风控，握手本身也耗带宽）：
                // 每次开播最多重置 2 轮，之后只靠救援通道和切片。
                if (Interlocked.Increment(ref _playbackReconnectResets) <= 2)
                    target.SpeedReconnectCount = 0;
                Interlocked.Exchange(ref _playbackSplitOffset, offset);
            }

            // 2026-12-20：换链每 2 秒一次，逐条记会刷屏 —— 首条记信息级，之后每 20 次记一条汇总。
            int nudgeNo = Interlocked.Increment(ref _nudgeLogCount);
            if (nudgeNo == 1)
                _logger?.LogInfo("边下边看：播放器卡住，开始为该分片换链（后续换链不再逐条记录）");
            else if (nudgeNo % 20 == 0)
                _logger?.LogDebug("边下边看：已为卡住的分片换链 " + nudgeNo + " 次");
    }

    /// <summary>
    /// 找出覆盖 <paramref name="offset"/> 且还没下完的分片：活跃表 → 主片表 → 抢占尾巴片。
    /// </summary>
    private Chunk FindChunkCovering(long offset, ConcurrentDictionary<string, Chunk> active)
    {
        if (active != null)
        {
            foreach (var kv in active)
            {
                Chunk c = kv.Value;
                if (c != null && !c.IsDownloadCompleted() && c.Start <= offset && offset <= c.End)
                    return c;
            }
        }

        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || c.End < offset)
                    continue;
                if (c.Start > offset)
                    break;
                if (!c.IsDownloadCompleted())
                    return c;
                break;
            }
        }

        if (_splitChunks.Count > 0)
        {
            foreach (var kv in _splitChunks)
            {
                Chunk c = kv.Value;
                if (c != null && !c.IsDownloadCompleted() && c.Start <= offset && offset <= c.End)
                    return c;
            }
        }

        return null;
    }

    /// <summary>关闭「边下边看跟随」（恢复纯 FIFO / 普通优先级窗口）。</summary>
    public void ClearPlaybackFollow()
    {
        if (!_playbackFollow)
            return;
        _playbackFollow = false;
        _logger?.LogDebug("边下边看：停止跟随空洞");
    }

    /// <summary>
    /// 播放起点之后「第一个没下完的分片」的偏移；播放点之后全下完返回 -1。
    /// 只看 <see cref="Package.Chunks"/> 与抢占切出来的 <see cref="_splitChunks"/>。
    /// </summary>
    private long FirstIncompleteOffset(long anchor)
    {
        Chunk c = FirstIncompleteChunk(anchor);
        return c == null ? -1 : c.Start;
    }

    /// <summary>播放起点之后「第一个没下完的分片」；全下完返回 null。</summary>
    private Chunk FirstIncompleteChunk(long anchor)
    {
        Chunk best = null;
        var chunks = Package?.Chunks;
        if (chunks != null)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                Chunk c = chunks[i];
                if (c == null || c.IsDownloadCompleted())
                    continue;
                if (c.End < anchor)
                    continue;
                if (best == null || c.Start < best.Start)
                    best = c;
            }
        }
        foreach (var kv in _splitChunks)
        {
            Chunk c = kv.Value;
            if (c == null || c.IsDownloadCompleted())
                continue;
            if (c.End < anchor)
                continue;
            if (best == null || c.Start < best.Start)
                best = c;
        }
        return best;
    }

    public void SetPriorityWindow(long start, long length)
    {
        if (start < 0 || length <= 0)
        {
            Interlocked.Exchange(ref _priorityStart, -1L);
            Interlocked.Exchange(ref _priorityLength, 0L);
            return;
        }
        Interlocked.Exchange(ref _priorityLength, length);
        // 先写长度再写起点：读到起点非 -1 时长度必已新。
        Interlocked.Exchange(ref _priorityStart, start);
        _logger?.LogDebug($"已设置播放优先区间：[{start}, {start + length})");
    }

    /// <summary>
    /// 边下边看：把「已入队但还留在内存写缓冲里」的数据刷到盘上。
    ///
    /// <para>
    /// 🚨 2026-12-13：播放器是用**独立只读句柄**读目标文件的，读不到写合并缓冲区里
    /// 还没落盘的那批数据。用户实测症状正是「点播放能看几秒就卡住，重启软件后
    /// （收尾 FlushAsync 之后）同一个文件能连着看很久」。拉起播放器之前刷一次盘，
    /// 让已下载的部分对读端可见；超时只是放弃等待，不影响下载。
    /// </para>
    /// </summary>
    public bool FlushForPlayback(int timeoutMs)
    {
        var storage = Package?.Storage;
        if (storage == null)
            return false;
        try
        {
            var task = storage.FlushAsync(force: true);
            if (task == null)
                return false;
            if (!task.Wait(timeoutMs))
            {
                // 超时：盘慢或等下一位数据，让播放器先开，数据继续刷。
                _logger?.LogDebug("边下边看刷盘超过 " + timeoutMs + " ms，先放行播放");
                return false;
            }
            return task.Result;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug("边下边看刷盘失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>当前播放窗口；未设置时返回 false。</summary>
    public bool TryGetPriorityWindow(out long start, out long end)
    {
        long s0 = Interlocked.Read(ref _priorityStart);
        long l0 = Interlocked.Read(ref _priorityLength);
        if (s0 < 0 || l0 <= 0)
        {
            start = 0;
            end = -1;
            return false;
        }
        start = s0;
        end = s0 + l0 - 1;
        return true;
    }

    /// <summary>
    /// 按当前播放窗口重排队列。窗口未设置时什么都不做。
    ///
    /// ⚠️ 顺序写模式下必须把窗口起点夹到「已连续刷盘位置」之后：
    /// <see cref="Storage.SequentialFileStorage"/> 只在连续前缀上推进，
    /// 如果优先下载了 40% 位置而 0~40% 还有空洞，这些数据只能堆在 32MB 内存窗口里，
    /// 窗口一满就背压，反而把整条流水线堵死。
    /// 所以顺序写时窗口起点 = max(播放位置, 已刷盘偏移)；
    /// 随机写（Shared）没有连续前缀概念，窗口起点原样使用。
    /// </summary>
    private void ApplyPriorityWindowToQueue(ChunkQueue queue)
    {
        bool sequential = Package?.Storage != null
            && Options.StorageMode == Storage.StorageMode.Sequential;

        long start, end;
        bool hasWindow = TryGetPriorityWindow(out start, out end);

        if (sequential)
        {
            // 2026-11-05：顺序写「边下边看」+ 消除队头卡住。顺序写只在连续前缀推进 _flushed：第 0 片未到，后 200 条快连接数据堆内存窗口，满则全员背压 ⇒「下几兆突然卡死」。解法：默认把**紧接已刷盘偏移的头部区间**提到队首，令 _flushed 持续前进；配合 moov 优先（EnsureLength+WriteBypass）也能边看。**仅 Sequential**，共写零改动。
            long flushed = Package.Storage.Length;
            long headEnd = Math.Min(Package.TotalFileSize,
                flushed + SequentialHeadPriorityBytes) - 1;

            if (hasWindow)
            {
                // 用户拖进度：以用户窗口为准，但起点不退到已刷盘前。
                if (start < flushed) start = flushed;
                if (start > end) return;
            }
            else
            {
                start = flushed;
                end = headEnd;
            }

            if (end < start) return;
            int moved = queue.Reorder(start, end);
            if (moved > 0)
                _logger?.LogDebug($"顺序写头部优先 [{start}, {end}]：提前 {moved} 片");
            return;
        }

        // 2026-12-13：边下边看「跟随空洞」（仅共写/预分配）。播放器从头顺序读，卡在首个未下区间；每轮提到最前，补上后窗口推进到下一洞。
        // 优先于普通播放窗口（后者起点是「已下载字节数」，对从头播无意义）。
        if (_playbackFollow)
        {
            Chunk gapChunk = FirstIncompleteChunk(Interlocked.Read(ref _playbackFollowAnchor));
            if (gapChunk == null)
                return;                       // 播放点之后已经全下完了，不用重排

            long gap = gapChunk.Start;

            // 开播两分钟内给完整窗口，之后降级小窗口 —— 缓存已够，占大队列只拖慢整体。
            long windowBytes = (DateTime.UtcNow - _playbackFollowUtc).TotalSeconds < PlaybackFollowFullSeconds
                ? PlaybackWindowBytes
                : PlaybackWindowDegradedBytes;

            // 片数封顶：小片场景（尾片 256KB/64KB）不能吸上百片进窗口。
            if (gapChunk.Length > 0)
            {
                long byCount = gapChunk.Length * PlaybackWindowMaxChunks;
                if (byCount < windowBytes)
                    windowBytes = byCount;
            }

            long followEnd = gap + windowBytes - 1;
            if (Package != null && Package.TotalFileSize > 0 && followEnd > Package.TotalFileSize - 1)
                followEnd = Package.TotalFileSize - 1;

            int movedFollow = queue.Reorder(gap, followEnd);
            if (movedFollow > 0 && ShouldLogPlayback(ref _followLogTicks))
                _logger?.LogDebug("边下边看跟随：补齐 [" + gap + ", " + followEnd + "]，提前 " + movedFollow + " 片");
            ApplyIndexPriorityToQueue(queue);
            return;
        }

        if (!hasWindow)
        {
            ApplyIndexPriorityToQueue(queue);
            return;
        }

        if (Package != null && Package.TotalFileSize > 0 && start >= Package.TotalFileSize)
        {
            // 随机写+预分配：文件长度已总长，按「当前长度」算的起点落在末尾外，窗口无待下片；退化为从头 —— 播放器多从头播，保开头可读。
            start = 0;
        }

        int movedShared = queue.Reorder(start, end);
        if (movedShared > 0)
            _logger?.LogDebug($"播放优先区间 [{start}, {end}]：提前 {movedShared} 片");
        ApplyIndexPriorityToQueue(queue);
    }

    /// <summary>索引区优先：把登记的尾部/探测区间也提到队首（独立于播放锚点，5 分钟后自动失效）。</summary>
    private void ApplyIndexPriorityToQueue(ChunkQueue queue)
    {
        long s = Interlocked.Read(ref _playbackIndexStart);
        long e = Interlocked.Read(ref _playbackIndexEnd);
        if (s < 0 || e < s)
            return;
        if ((DateTime.UtcNow - _playbackIndexUtc).TotalSeconds > PlaybackIndexMaxSeconds)
            return;
        if (Package != null && Package.TotalFileSize > 0)
        {
            if (s > Package.TotalFileSize - 1)
                return;
            if (e > Package.TotalFileSize - 1)
                e = Package.TotalFileSize - 1;
        }
        int moved = queue.Reorder(s, e);
        if (moved > 0 && ShouldLogPlayback(ref _indexLogTicks))
            _logger?.LogDebug("边下边看索引区优先 [" + s + ", " + e + "]：提前 " + moved + " 片");
    }

    /// <summary>播放相关调试日志 5 秒节流（2026-12-20：逐条记录刷屏）。</summary>
    private static bool ShouldLogPlayback(ref long lastTicks)
    {
        long now = Environment.TickCount;
        long last = Interlocked.Read(ref lastTicks);
        if (now >= last && now - last < 5000)
            return false;
        Interlocked.Exchange(ref lastTicks, now);
        return true;
    }

    /// <summary>
    /// <see cref="AllChunksDone"/> 上次扫到的「第一个没下完的分片下标」。
    /// <para>
    /// 🚨 2026-12-04（CPU 优化）：收尾阶段几千片全下完、只剩几片在飞，而
    /// <see cref="AllChunksDone"/> 每次都从头扫 —— 每个空转 worker 每轮白读几千个元素，
    /// 正好压在最慢的收尾段。记住上次的位置、下次从那里开始绕一圈，
    /// 扫描量降到「到最近一个未完片为止」。判定结果与扫描顺序无关
    /// （「有没有未完成」是集合谓词），所以这只是取样顺序的优化；
    /// 多线程同时写它最多让某个线程从头扫一次，不影响正确性。
    /// </para>
    /// </summary>
    private int _allDoneScanHint;

    /// <summary>
    /// 分片表的「进展签名」：和 + 异或 + 片数，几微秒就能算完 4096 片。
    /// <para>
    /// 用途只有一个 —— 判断「这一轮有没有东西要记」，没有就跳过写盘（见 SaveResumeSnapshotAsync）。
    /// 万一两个不同状态撞了签名，代价只是**晚一轮（3 秒）**记录进度，不会有正确性问题；
    /// 反过来（不该跳过却跳过）才是危险的，所以签名里同时混入了 Start/End 与片数，
    /// 切分导致的表结构变化也一定会让它变。
    /// </para>
    /// </summary>
    internal static long ProgressSignatureOf(IList<Chunk> chunks)
    {
        if (chunks == null || chunks.Count == 0)
            return 0;

        long sig = chunks.Count * 1000003L;
        for (int i = 0; i < chunks.Count; i++)
        {
            Chunk c = chunks[i];
            if (c == null) continue;
            long pos = Interlocked.Read(ref c.PositionRaw);
            sig = unchecked(sig * 31 + pos);
            sig ^= unchecked((c.Start << 3) ^ (c.End << 1) ^ (c.Length & 0xFFFF));
        }

        return sig == 0 ? 1 : sig;   // 0 保留给「还没存过」
    }

    /// <summary>是否所有分片都已下完。</summary>
    private bool AllChunksDone()
    {
        int index;
        if (TryFindUnfinishedChunk(Package.Chunks, _allDoneScanHint, out index))
        {
            _allDoneScanHint = index;
            return false;
        }

        // 2026-11-07 修「前快后慢/卡 99% 永等」：抢占与末段补片把片切两半 —— 原片 End 改小、后半段登记 _splitChunks，原片 IsDownloadCompleted() 立变 true；只看 Package.Chunks 则尾片未完就判完成，worker 全退（终被 VerifyChunkCoverage 拦下）。故须算上 _splitChunks。
        foreach (var kv in _splitChunks)
        {
            Chunk extra = kv.Value;
            if (extra != null && !extra.IsDownloadCompleted())
                return false;
        }

        return true;
    }

    /// <summary>
    /// 从 <paramref name="start"/> 开始绕一圈找第一个未完成的分片（见 <see cref="_allDoneScanHint"/>）。
    /// 纯函数，便于自检直接验证「环绕扫描不漏片、结果与顺序无关」。
    /// </summary>
    internal static bool TryFindUnfinishedChunk(Chunk[] chunks, int start, out int index)
    {
        index = -1;
        if (chunks == null || chunks.Length == 0)
            return false;

        if (start < 0 || start >= chunks.Length)
            start = 0;

        for (int step = 0; step < chunks.Length; step++)
        {
            int i = start + step;
            if (i >= chunks.Length)
                i -= chunks.Length;

            Chunk c = chunks[i];
            if (c != null && !c.IsDownloadCompleted())
            {
                index = i;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 一轮抢占：找出进度明显落后的分片，把它剩余区间从中间切开，
    /// 后半段作为新分片塞回队列。
    ///
    /// <para>
    /// 🚨🚨 2026-11-05 新增「整体限速判定」（老引擎 <c>SegmentedDownloader</c> 有，融合引擎迁移时丢了）：
    /// 如果**大多数连接同时低于阈值**，那不是个别慢节点，而是服务端按 IP 的整体配额低。
    /// 此时换连接、切片、重连全都无用 —— 每条新连接照样被压到同一个速度，
    /// 反而把带宽全烧在 TCP 握手和 HTTP 请求头上，吞吐还会周期性塌陷。
    /// </para>
    ///
    /// <para>
    /// 实测依据（用户 2026-11-05 日志）：19 分钟里 151 次慢重连，
    /// 实测速度全部聚集在 10221~12269 B/s（分片 24=10239、52=10234、78=10226），
    /// 而并发 256 × 10KB/s ≈ 2.5 MB/s —— 正好是阿里/UC 的单 IP 配额。
    /// 这种「全员整齐地慢」正是整体限速的典型特征，不是单连接问题。
    /// </para>
    /// </summary>
    /// <summary>
    /// 播放消费账本（2026-12-21）：播放器已经读走的区间。
    /// <para>
    /// 🚨 用户反馈「看了 20 多秒再往回看还会卡」——播放读过的数据是救援临时补的 64KB 块，
    /// 主分片并没有覆盖那一段；回看时那个位置又变成洞，只能重新等 30 秒。
    /// 这里把读过的区间记下来，PreemptRound 每轮挑一段优先补齐，回看就能直接命中。
    /// </para>
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<long[]> _consumedRanges =
        new System.Collections.Concurrent.ConcurrentQueue<long[]>();

    /// <summary>记一段播放器已经读走的数据（线程安全，可从代理线程调用）。</summary>
    public void MarkPlaybackConsumed(long from, long to)
    {
        if (to < from)
            return;
        _consumedRanges.Enqueue(new[] { from, to });
        while (_consumedRanges.Count > 64)
        {
            long[] drop;
            _consumedRanges.TryDequeue(out drop);
        }
    }

    /// <summary>是否处于「服务端限速」自适应模式（降并发 + 暂停退役 + 暂停重连）。</summary>
    private volatile bool _throttleMode;

    /// <summary>总速度连续低于本网盘掉速线的轮数（每轮 2 秒，5 轮 = 10 秒）。</summary>
    private int _slowBelowFloorRounds;

    /// <summary>进入限速模式的时刻（用于「试降 30 秒看效果」和「最长 60 秒升回观察」）。</summary>
    private DateTime _throttleEnteredUtc;

    /// <summary>降并发前的总速度（字节/秒），用来判断「降了之后是变快还是变慢」。</summary>
    private double _throttleBaselineBps;

    /// <summary>这家网盘降并发无效（每连接限速，降了更慢）—— 记住，以后不再降。</summary>
    private bool _throttleIneffective;

    /// <summary>
    /// 进入限速自适应（2026-12-21）。
    ///
    /// <para>
    /// 用户设置的并发要尽量用满，但服务端按 IP 限速时 512 路只会让每路更慢、
    /// 握手更多、连接被退役得更多。这里把「可领活的 worker 上限」压下来
    /// （<see cref="_climbCap"/> 只限制新领活，**不打断已经在跑的连接**），
    /// 同时暂停退役与强制重连，并给用户一条明确提示。
    /// </para>
    /// </summary>
    private void EnterThrottleMode(double baselineBps)
    {
        if (_throttleMode)
            return;
        // 这家网盘已经证明「降并发无效」（每连接限速），不再降，只提示。
        if (_throttleIneffective)
        {
            Notify("限速中（该网盘降并发无效，保持 " + (Options.UserParallelCount > 0 ? Options.UserParallelCount : Options.ParallelCount) + " 并发）");
            return;
        }
        _throttleMode = true;
        _throttleEnteredUtc = DateTime.UtcNow;
        _throttleBaselineBps = baselineBps;
        Options.SuppressRetire = true;
        H2ChunkTransport.AddSuppressRetire(true);

        int user = Options.UserParallelCount > 0 ? Options.UserParallelCount : Options.ParallelCount;
        // 按网盘分家：夸克/UC 是 512 路摊薄，降 1/4；阿里 64 路降 1/2；
        // 迅雷/城通本来就只有 16 路，再降只会更慢，不动。
        int reduced;
        if (Options.PanKind == (int)GeZi.Core.Api.PanKind.Quark
            || Options.PanKind == (int)GeZi.Core.Api.PanKind.Uc)
            reduced = Math.Max(64, user / 4);
        else if (Options.PanKind == (int)GeZi.Core.Api.PanKind.Aliyun)
            reduced = Math.Max(32, user / 2);
        else
            reduced = user;

        if (reduced < user)
        {
            _climbCap = reduced;
            Notify("限速：并发 " + user + "→" + reduced);
        }
    }

    /// <summary>限速缓解：并发升回用户设置值，恢复退役与重连。</summary>
    private void ExitThrottleMode()
    {
        if (!_throttleMode)
            return;
        _throttleMode = false;
        Options.SuppressRetire = false;
        H2ChunkTransport.AddSuppressRetire(false);

        int user = Options.UserParallelCount > 0 ? Options.UserParallelCount : Options.ParallelCount;
        if (_climbCap != 0)
        {
            _climbCap = 0;
            Notify("限速解除：并发 " + user);
        }
    }

    /// <summary>给用户一条提示（日志 + 宿主回调），限速/恢复这类状态变化必须让人看见。</summary>
    private void Notify(string message)
    {
        _logger?.LogInfo(message);
        try
        {
            Action<string> notice = Options.Notice;
            if (notice != null)
                notice(message);
        }
        catch
        {
            // 提示失败不影响下载本身。
        }
    }

    private void PreemptRound(ConcurrentDictionary<string, Chunk> active,
        ChunkQueue queue,
        Dictionary<string, long> lastPos, Dictionary<string, int> lastTick,
        CancellationToken cancel)
    {
        if (active.Count == 0)
            return;

        // 2026-11-08 第三次修正：**关闭「收尾期主动降并发」**（用户实测此乃尾部骤降真凶）。日志：157→165（6.28MB/s）、70→78（712KB/s）、100% 时 98.53KB/s 仍在下。服务端按 IP 限速、总带宽 ≈8MB/s，「可领片数→降并发」把 1024 路压到 78，尾部从 6MB/s 掉到 98KB/s。关闭后 worker 全开，末段补片 TryRefillTail 与空闲退避 idleRounds 互补。回退：取消下面这行注释。
        // UpdateEndgameCap(queue, active);

        int now = Environment.TickCount;

        // 1) 采样：各活跃片本轮速度（字节/秒）
        var speeds = new List<KeyValuePair<string, double>>();
        foreach (var kv in active)
        {
            Chunk c = kv.Value;
            long pos = Interlocked.Read(ref c.PositionRaw);

            long prevPos;
            int prevTick;
            if (lastPos.TryGetValue(kv.Key, out prevPos) && lastTick.TryGetValue(kv.Key, out prevTick))
            {
                int dt = now - prevTick;
                if (dt > 200)
                {
                    double bps = (pos - prevPos) * 1000.0 / dt;
                    if (bps < 0) bps = 0;
                    speeds.Add(new KeyValuePair<string, double>(kv.Key, bps));
                }
            }
            lastPos[kv.Key] = pos;
            lastTick[kv.Key] = now;
        }

        // 2026-11-07 修「前快后慢」最后分叉：原 `if (speeds.Count < 2) return;`，收尾只剩 1 路时整轮抢占返回、无人被换 —— 而收尾恰最需抢占。现非收尾要 ≥2 样本；收尾允许 1 个，改**绝对下限**。
        bool endgameNow = active.Count <= Options.PreemptEndgameInflight;
        // 2026-11-08 第三次修正：关闭「收尾放缓慢重连」。原 EndgameNow 同步给 ChunkDownloader，重连 1000→5000ms；实测尾部靠「快速换连接+多路并行」，放慢反钉死末几片。关闭后 ReconnectCostMs=1000ms，由 ShouldReconnect 自判；endgameNow 仍用于「收尾允许 1 样本抢占」早退。回退：取消下面这行注释。
        // Options.EndgameNow = endgameNow;

        // 2026-11-21：收尾期每片可换连接 3→8。剩余片已切到最小（16KB），每片带宽即其流全部分配；aria2 issue #1950 结论「最后一块由最慢链决定」，解法即断开重连。非收尾保持原值。
        Options.MaxSpeedReconnects = endgameNow ? 8 : 3;

        if (speeds.Count < 2 && !(endgameNow && speeds.Count == 1))
            return;

        // 2) 中位数（每连接）—— **非平均值**。2026-11-07 改：原用平均，被少数快连接拉高后判慢线抬高、大批正常连接被判慢 —— 实测「170/254 路低于 12.0KB/s（平均 33.0KB/s）」，判慢线 16.5，170 路全线下→全重连。中位数代表「典型同伴」，且**不做平滑**（GeZi.Core.Support.SlowWatchdog.Median，有自检）。
        var speedValues = new List<double>(speeds.Count);
        foreach (var s in speeds) speedValues.Add(s.Value);
        double median = GeZi.Core.Support.SlowWatchdog.Median(speedValues);
        if (median <= 0)
            return;

        // 中位数写进动态阈值供 ChunkDownloader 看门狗：判慢线=中位数×DynamicSlowRatio（默认 0.5）—— 全员 13.5KB/s→6.75KB/s 皆不慢，个别 4KB/s 才抓。
        Options.DynamicSlowThresholdBps = GeZi.Core.Support.SlowWatchdog.DynamicFloorFromMedian(
            median, Options.DynamicSlowRatio);

        // 2026-11-21：死亡底线随中位数收缩。固定 4KB/s 假设「单连接最低 40~80KB/s」，但 h2 下 512 流压 8 TCP、单流仅 3KB/s —— 全员近底线、轮番重连（「低于下限 4096 B/s」）。规则：min(4KB/s, max(512B/s, 中位数×0.5))。
        long deathFloor = GeZi.Core.Support.SlowWatchdog.DeathFloorBps;
        long shrunkFloor = (long)(median * 0.5);
        if (shrunkFloor < 512L) shrunkFloor = 512L;
        Options.SlowDeathFloorBps = shrunkFloor < deathFloor ? shrunkFloor : deathFloor;

        // 2026-11-22 已撤销：下面「即时抑制」全模式共用，中位数在 6KB/s 抖动时每隔几秒开关 —— 实测共写 2.3MB/s 一轮开/关四次。共写之慢是服务端限速，抑制重连无效；顺序写改由新落盘层解决。
        /* 旧实现（保留说明，不启用）
        // OverallSlowGate 要连续 30 秒（OverallSlowHoldMs）才抑制；但 IP 限速时中位数 30→4KB/s 在一秒内，任务常十几秒就结束。实测 19 秒样本中位数 4.5KB/s、死亡底线 2279 B/s，几十路同判慢、每秒数十次重连。判据「中位数 <6KB/s」：正常 8~9KB/s 不抑制；真压到 6 以下换连接不可能变快。收尾豁免；只拦「慢→重连」（见 ChunkDownloader 两道闸与 isHeadChunk）。
        */

        // 3) 慢阈值 = max(绝对下限, 中位数×比例)。下限 PreemptMinBps(12KB/s) 必需：收尾剩一两路时中位数即自身，「低于自身×0.34」永不成立、阈值自塌。
        // 2026-11-07：此判据只管「选哪几路去抢」，非看门狗判慢（后者用 DynamicSlowThresholdBps = 中位数×0.5、无下限）。抢占宜保守，看门狗宜宽松。
        double threshold = Math.Max((double)Options.PreemptMinBps, median * Options.PreemptSpeedRatio);

        // 4) 整体限速（见 OverallSlowGate，收尾豁免）
        int slowCount = 0;
        foreach (var s in speeds)
        {
            if (s.Value < threshold) slowCount++;
        }

        // 2026-12-21：按网盘掉速线判定「服务端限速」。
        // h2 路径的判慢阈值只有 2KB/s，限速后 4KB/s 不算慢，_overallSlow 永远不触发；
        // 这里用各家实测上限（PanHealPolicy.FloorBpsFor）做总速线，独立判定。
        double totalBpsNow = 0;
        foreach (var s0 in speeds) totalBpsNow += s0.Value;
        long panFloorBps = (long)GeZi.Core.Support.PanHealPolicy.FloorBpsFor(Options.PanKind);
        if (speeds.Count >= 4 && totalBpsNow < panFloorBps)
        {
            _slowBelowFloorRounds++;
            if (_slowBelowFloorRounds >= 5)
                EnterThrottleMode(totalBpsNow);
        }
        else
        {
            _slowBelowFloorRounds = 0;
            if (_throttleMode && totalBpsNow >= panFloorBps * 1.5)
                ExitThrottleMode();
        }

        // 2026-12-21：降并发之后要能升回去 —— 三种情况都升：
        // ① 总速恢复（≥1.5 倍掉速线，见上面 ExitThrottleMode）；
        // ② 试降失败：降后 30 秒总速反而下降 >20% ⇒ 这家是「每连接限速」，降了更慢，升回并记住不再降；
        // ③ 最长 60 秒到期 ⇒ 升回观察，避免「降了之后总速上不去、永远升不回」的死锁。
        if (_throttleMode)
        {
            double throttleSec = (DateTime.UtcNow - _throttleEnteredUtc).TotalSeconds;
            if (throttleSec >= 30 && totalBpsNow < _throttleBaselineBps * 0.8)
            {
                _throttleIneffective = true;
                ExitThrottleMode();
                Notify("限速：降并发无效，已恢复");
            }
            else if (throttleSec >= 60)
            {
                ExitThrottleMode();
            }
        }

        // 降并发期间把活跃大分片切到 1MB：15MB 的片在限速下要跑 2 小时，
        // 不切小，超额 worker 永远等不到「片完成」那一刻。
        if (_throttleMode)
        {
            int throttleSplits = 0;
            foreach (var kv in active)
            {
                if (throttleSplits >= 8)
                    break;
                Chunk big = kv.Value;
                if (big == null || big.IsDownloadCompleted())
                    continue;
                long bigPos = Interlocked.Read(ref big.PositionRaw);
                long bigRemain = big.End - (big.Start + bigPos) + 1;
                if (bigRemain > 2L * 1024 * 1024 && TrySplitChunkTail(big, queue, 1024 * 1024))
                    throttleSplits++;
            }
        }

        bool newlyLogged;
        bool skip = _overallSlow.Evaluate(
            speeds.Count, slowCount, active.Count,
            Options.PreemptEndgameInflight, Options.OverallSlowMinSamples,
            Options.OverallSlowHoldMs,
            DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond,
            out newlyLogged);

        if (newlyLogged)
        {
            // 2026-11-07：打出「目标并发/当前在飞」（纯日志）—— ① 在飞≈目标但全员慢 ⇒ 服务端 IP 配额低；② 在飞≪目标 ⇒ 客户端没开出来，查慢启动/闸门。
            int targetConn = Options.ParallelCount;
            if (targetConn < 1) targetConn = 1;
            _logger?.LogInfo(string.Format(
                "整体限速中：{0}/{1} 路都低于阈值 {2}/s（本轮实测单连接中位数 {3}/s）；"
                + "目标并发 {4} 路，当前在飞 {5} 路。这属于服务端整体配额低、"
                + "而非个别慢节点，已暂停抢占以免无谓重连。",
                slowCount, speeds.Count, FmtBps(threshold), FmtBps(median),
                targetConn, active.Count));
        }

        if (skip)
        {
            // 抑制期同步标记：ChunkDownloader 据此丢掉绝对下限、只按相对同伴判慢 —— 否则 16KB/s 绝对线把全员判慢（实测 151 次重连皆由此）。
            Options.OverallSlowActive = _overallSlow.Active;
            // 2026-11-21：整体限速时同时抑制「因慢重连」—— 服务端按 IP 限速时换连接只是再握手，换完仍慢，纯自伤。
            Options.SuppressSlowReconnect = _overallSlow.Active;

            // 2026-12-21：整体限速时降并发 + 暂停退役，并提示用户（不让他以为是 bug）。
            if (_overallSlow.Active)
                EnterThrottleMode(totalBpsNow);
            return;
        }

        if (_overallSlow.ClearLogged())
        {
            _logger?.LogInfo("整体限速已缓解，恢复慢连接抢占。");
            ExitThrottleMode();
        }
        Options.OverallSlowActive = false;
        Options.SuppressSlowReconnect = false;

        // 2.5) 播放器卡住的那片：已换链、额度用尽，只剩切片。用 64KB 下限（正常 512KB），否则 1MB 片剩 700KB 切不动。
        long playbackStall = Interlocked.Read(ref _playbackSplitOffset);
        if (playbackStall >= 0)
        {
            Chunk stuck = FindChunkCovering(playbackStall, active);
            if (stuck != null && !stuck.IsDownloadCompleted())
            {
                // R2（2026-12-21）：先强制换链再切片。慢链是 CDN 按 Range 限速，
                // 换到别的节点可能立刻变快；切片则把剩余区间摊给别的连接并行抢。
                stuck.RequestForcedReconnect();

                long minBytes = Options.PreemptMinBytes < PlaybackSplitMinBytes
                    ? Options.PreemptMinBytes
                    : PlaybackSplitMinBytes;
                if (TrySplitChunk(stuck, queue, cancel, minBytes))
                {
                    Interlocked.Exchange(ref _playbackSplitOffset, -1);
                    _logger?.LogInfo("边下边看：播放器卡在 " + playbackStall
                        + "，该分片换链额度已用完，已把剩余区间切给别的连接。");
                }
            }
        }

        // 2.55) 播放消费账本（2026-12-21）：回看时这些区间必须能直接命中。
        // 每轮最多补一段（1MB 上限），避免把带宽全占满。
        if (!_consumedRanges.IsEmpty)
        {
            long[] consumed;
            if (_consumedRanges.TryDequeue(out consumed))
            {
                long rescueTo = consumed[1];
                long cap = consumed[0] + 1024 * 1024 - 1;
                if (rescueTo > cap)
                    rescueTo = cap;
                RescueRange(consumed[0], rescueTo);
            }
        }

        // 2.6) 起播期头部细切（R3，2026-12-21）：播放器从头读，头部洞越小越容易被并行补上。
        // 夸克单连接约 51KB/s，1MB 的头部片要 20 秒；切成 512KB 尾巴后两路并行，
        // 洞也更容易被救援/切片覆盖。只在开播后 90 秒内做，之后恢复正常分片粒度。
        if (_playbackFollow && (DateTime.UtcNow - _playbackFollowUtc).TotalSeconds < 90)
        {
            long headEnd = 32L * 1024 * 1024;
            var headChunks = Package?.Chunks;
            if (headChunks != null)
            {
                int splits = 0;
                for (int i = 0; i < headChunks.Length && splits < 8; i++)
                {
                    Chunk c = headChunks[i];
                    if (c == null || c.IsDownloadCompleted())
                        continue;
                    if (c.Start >= headEnd)
                        break;

                    long pos = Interlocked.Read(ref c.PositionRaw);
                    long remain = c.End - (c.Start + pos) + 1;
                    if (remain > 1024 * 1024 && TrySplitChunkTail(c, queue, 512 * 1024))
                        splits++;
                }
            }
        }

        // 3) 挑最慢分片：**先请求换连接，换不动才切片**。2026-11-05 改（refs/YunX preemptSlowChunks）：原只有切片，本质是**把同一慢连接的工作分给更多连接**，若慢因是「TCP 落在慢节点」治标不治本。顺序反转：① 先换连接（一次 TCP+TLS，200~600ms）；② SpeedReconnectCount 达上限 → 才切片。
        speeds.Sort((a, b) => a.Value.CompareTo(b.Value));
        int done = 0;
        foreach (var s in speeds)
        {
            if (done >= Options.PreemptMaxPerRound)
                break;
            if (s.Value > threshold)
                break;   // 已按速度升序，后面的都不慢

            Chunk c;
            if (!active.TryGetValue(s.Key, out c))
                continue;

            // ① 优先换连接：片有额度就让它自己重连 —— worker 在 ReadStream 每轮开头读标志主动断流；用 >= 而非 >：达上限不再请求。
            if (c.SpeedReconnectCount < Options.MaxSpeedReconnects)
            {
                c.RequestExternalReconnect();
                done++;
                continue;
            }

            // ② 换链额度尽→退化切片（剩余区间摊给别 worker）。保守下限 512KB，免正常期切碎。
            if (!TrySplitChunk(c, queue, cancel, Options.PreemptMinBytes))
                continue;
            done++;
        }
    }

    /// <summary>
    /// 汇总分片进度时，把「抢占切出来的尾巴分片」也计入已下载字节。
    /// </summary>
    /// <remarks>
    /// <see cref="TrySplitChunk"/> 会把原分片的 <c>End</c> 改小、另建一个 tail 分片塞进
    /// <see cref="_splitChunks"/>，而 <c>Package.Chunks</c> 数组里仍是那个被缩短的原对象。
    /// 基类按 <c>Package.Chunks</c> 求和，于是所有尾巴分片的进度**永久漏算** ——
    /// 实测 79.mp4 下完后进度条停在 96.8%（差 2 MB，正好是被切走的部分）。
    /// </remarks>
    protected override void OnChunkDownloadProgressChanged(object sender, DownloadProgressChangedEventArgs e)
    {
        RefreshExtraReceivedBytes();
        base.OnChunkDownloadProgressChanged(sender, e);
    }

    /// <summary>把 <see cref="_splitChunks"/> 里各尾巴分片的已写字节汇总进 <see cref="DownloadPackage.ExtraReceivedBytes"/>。</summary>
    /// <param name="force">
    /// true = 跳过 500ms 节流立刻汇总。收尾刷盘/校验前必须用 true，
    /// 否则最后的尾巴字节可能没算进去，进度少一截。
    /// </param>
    private void RefreshExtraReceivedBytes(bool force = false)
    {
        if (_splitChunks.Count == 0)
        {
            return;
        }

        // 2026-11-14：按 500ms 节流。尾片 64KB 后末段可能上千片，本法由**每次分片进度回调**（每 64KB 一次）触发 ⇒ 每次全量遍历。只写 Package.ExtraReceivedBytes，纯显示、不参与判定，节流等价。
        if (!force)
        {
            int now = Environment.TickCount;
            int last = Volatile.Read(ref _extraRefreshedAtMs);
            if (unchecked(now - last) < ExtraRefreshIntervalMs)
            {
                return;
            }
            Volatile.Write(ref _extraRefreshedAtMs, now);
        }

        long extra = 0;
        foreach (var kv in _splitChunks)
        {
            extra += Interlocked.Read(ref kv.Value.PositionRaw);
        }
        Package.ExtraReceivedBytes = extra;
    }

    /// <summary>
    /// 末段补片：队列已空、但仍有大片没下完时，主动把**最大的剩余分片**再切一刀，
    /// 让空闲 worker 有活可干。返回 true 表示确实切出了新分片。
    ///
    /// <para>
    /// 🚨 为什么必须有它（2026-11-01 实测根因）：
    /// 已有的 <see cref="PreemptRound"/> 只在「某片速度 &lt; 全局平均 × 0.34」时才切分，
    /// 而末段的特征是「**片数少、但速度都正常**」—— 剩下那几片跑得并不慢，
    /// 只是 worker 大量闲置，于是抢占一次都不触发，速度直接塌到
    /// 「剩余片数 × 单连接速度」。再叠加 PreemptMinBytes=512KB（剩余不足 1MB 干脆不切）、
    /// 每轮最多 3 片、2 秒一轮，收尾根本救不回来。
    /// </para>
    /// <para>
    /// 参考 refs/YunX 的 <c>ElasticAllocator</c>（尾部收缩）：
    /// 「剩余字节 ≤ workers × 块大小时，把块压到 remaining / workers，
    /// 让全部连接并行冲完最后一段，彻底消除拖尾塌缩」。
    /// 这里是同一个思路，但**不改原有分片边界**，只做二分切分 ——
    /// 改动面最小，且复用了已经验证过的 <see cref="TrySplitChunk"/> 安全语义
    /// （改小原片 End + 新片入队，写盘区间不重叠）。
    /// </para>
    /// <para>
    /// ⚠️ 并发安全：多个 worker 会同时发现队列空并调到这里，
    /// 所以用 <c>_tailRefillGate</c> 让它们串行，避免同一片被两个线程各切一刀。
    /// </para>
    /// </summary>
    /// <summary>
    /// 2026-11-05 新增：按**实测速度**算末段补片的目标块大小（对齐 refs/YunX 的 ElasticAllocator）。
    ///
    /// <para>
    /// 公式：<c>块 ≈ 单连接 5 秒能下完的量</c>，夹在 [TailRefillMinBytes, 4MB]。
    /// </para>
    ///
    /// <para>
    /// 为什么是 5 秒：YunX 的 <c>TARGET_SECONDS = 5</c> 来自实测 —— 块太小则 Range 请求数爆炸
    /// （每次都要重新建连 + 握手，200~600ms），块太大则「最后一点数据」全压在少数几块上，
    /// 空闲 worker 只能干等。5 秒是「一块刚好能被一条连接连续下完、又不至于拖住收尾」的平衡点。
    /// </para>
    ///
    /// <para>
    /// 返回 0 表示「速度还测不出来」，调用方应保持原值 —— 绝不能把块算成 0 或极小值。
    /// </para>
    /// </summary>
    private long AdaptiveTailSliceBytes()
    {
        try
        {
            // 用「动态慢阈值/比例」反推平均单连接速：DynamicSlowThresholdBps = avgPerConn × DynamicSlowRatio ⇒ avgPerConn = 阈值/比例 —— 不必另维护速度采样，免两处口径漂移。
            double ratio = Options.DynamicSlowRatio;
            long floor = Options.DynamicSlowThresholdBps;
            if (ratio <= 0 || floor <= 0)
                return 0;

            double avgPerConn = floor / ratio;
            if (avgPerConn <= 0)
                return 0;

            // 🚨 2026-11-06：算式抽到 Core 纯计算类，算式与常量逐字不变，只为让自检断言边界，行为零变化。
            return GeZi.Core.Support.DownloadSizing.AdaptiveSliceBytes(avgPerConn, Options.TailRefillMinBytes);
        }
        catch
        {
            return 0;
        }
    }


    private bool TryRefillTail(ChunkQueue queue, ConcurrentDictionary<string, Chunk> active)
    {
        // 队列已有活（别的 worker 刚塞），不必再切
        if (queue.Count > 0)
            return true;

        lock (_tailRefillGate)
        {
            // 二次检查：等锁期别的 worker 或已补片
            if (queue.Count > 0)
                return true;

            // 找剩余最大的活跃片，只切最大一刀，免切太碎
            Chunk victim = null;
            long bestRemain = 0;
            foreach (var kv in active)
            {
                Chunk c = kv.Value;
                if (c == null)
                    continue;
                long pos = Interlocked.Read(ref c.PositionRaw);
                long remain = c.End - (c.Start + pos) + 1;
                if (remain > bestRemain)
                {
                    bestRemain = remain;
                    victim = c;
                }
            }

            if (victim == null)
                return false;

            // 只在真有空闲 worker 时补 —— 否则正常并发每轮都切，片极碎、每片重握手，反更慢（YunX 同坑）。
            int live = Volatile.Read(ref _liveWorkers);
            // 不能拿 Package.Chunks.Length 夹 target（2026-11-01）：原始片数正是「末段片少」那个数，其上缺口恒 0。9.5GB/16 起 128 片、末段剩 3 片，target 夹成 3 → live=3>=3 直接 return、一片不补，即「末段只用极少线程」。
            // 上限只看 MaxRealConcurrency（与 workerCount 一致）。
            int target = Options.ParallelCount;
            if (target < 1) target = 1;
            if (target > ChunkSplitter.MaxRealConcurrency)
                target = ChunkSplitter.MaxRealConcurrency;
            if (live >= target)
                return false;

            // 关键：**按缺口数切**，非每次一刀。逐个切则每 worker 发现空队列都「加锁→找最大→切一刀」，16 路迅雷要 15 刀、每刀重握手。此处一次补满 target-live，从最大片起直到够所有空闲 worker。
            int deficit = target - live;
            if (deficit <= 0)
                return false;

            // 核心：把**所有活跃片剩余总量**按缺口均分，非单片二分。二分末段无效（2026-11-01）：剩 2~3 大片（768KB、448KB），再切 <2×256KB 门槛 ⇒ 只多 1 片，14 worker 无活（539 次补片）。正解（refs/YunX ElasticAllocator「尾部收缩」）：算 remainTotal，均分 deficit 份，≥TailRefillMinBytes 即从最大片按「份」切。**先算总量再决定切否**。
            long remainTotal = 0;
            long maxRemain = 0;
            var candidates = new List<Chunk>(active.Count);
            foreach (var kv in active)
            {
                Chunk c = kv.Value;
                if (c == null)
                    continue;
                long rem = RemainingOf(c);
                if (rem <= 0)
                    continue;
                remainTotal += rem;
                if (rem > maxRemain)
                    maxRemain = rem;
                candidates.Add(c);
            }

            if (remainTotal <= 0 || maxRemain <= 0)
                return false;

            // 按剩余降序：先切最大片，小片留最后。
            candidates.Sort((a, b) => RemainingOf(b).CompareTo(RemainingOf(a)));

            // 每份用 DownloadSizing.TailShrink，基准为**剩余总量**。2026-11-14 修正：原只看 maxRemain —— 66MB 全在一个 2MB 片外算出 256KB、上限 264 片，760 worker 空转。
            // TailShrink：剩余≤workers×baseSlice 才收缩成 remaining/workers（夹 [minBytes,baseSlice]），否则 baseSlice；baseSlice=单连接 5 秒量，测不到则 TailRefillMinBytes。
            // 2026-11-21：最小份 64KB→16KB —— 剩 5MB 时 78 片→312 片。仅剩余 ≤32MB 生效。
            // 2026-12-22（PR #46）：剩余总量 ≤4MB 再降到 8KB —— 最后几十 KB 挂在 1~2 条慢连接时，
            // 64KB/16KB 下限一刀都切不动（剩余 29KB / 204KB 实测卡死）。门槛也改按剩余总量判。
            long effMinBytes = Options.TailRefillMinBytes;
            if (remainTotal <= 32L * 1024 * 1024 && effMinBytes > 16L * 1024)
                effMinBytes = 16L * 1024;
            if (remainTotal <= 4L * 1024 * 1024 && effMinBytes > 8L * 1024)
                effMinBytes = 8L * 1024;
            if (maxRemain < effMinBytes * 2)
                return false;

            long baseSlice = AdaptiveTailSliceBytes();
            if (baseSlice < effMinBytes)
                baseSlice = effMinBytes;

            long sliceBytes = GeZi.Core.Support.DownloadSizing.TailShrink(remainTotal, target, baseSlice, effMinBytes);
            if (sliceBytes <= 0)
                sliceBytes = effMinBytes;

            // 按「份」切：从剩余最大片起，每片切 sliceBytes 塞回队列。2026-11-14 修两问题：① 原每刀重扫 active 找最大（一轮几十万次遍历）—— 改用循环外排序的 candidates；② 原「切不动最大片」即 break（TrySplitChunkTail 失败未必因太小），现只有「剩余真不够」才收工。
            int produced = 0;
            int budget = deficit < target ? deficit : target;
            // 8KB 微片只在 ≤4MB 收尾用，最多 64 片（防一次切太碎）。
            if (remainTotal <= 4L * 1024 * 1024 && budget > 64)
                budget = 64;
            foreach (Chunk c in candidates)
            {
                if (produced >= budget)
                    break;

                // candidates 已按剩余降序：此片不够切，后面更小⇒真收工。
                if (RemainingOf(c) < sliceBytes + effMinBytes)
                    break;

                // 从尾部切 sliceBytes（非切半）。切失败换下一个，不整体退。
                if (TrySplitChunkTail(c, queue, sliceBytes))
                    produced++;
            }

            return produced > 0;
        }
    }

    /// <summary>
    /// 取一个分片「还没下到的字节数」（闭区间，正数才有意义）。
    ///
    /// <para>
    /// 用 <see cref="Interlocked.Read(ref long)"/> 读 <c>PositionRaw</c> 而不是读
    /// <c>Position</c> 属性 —— worker 线程在并发推进它，非原子读会取到撕裂值。
    /// </para>
    /// </summary>
    private static long RemainingOf(Chunk chunk)
    {
        if (chunk == null)
            return 0;
        long pos = Interlocked.Read(ref chunk.PositionRaw);
        long remain = chunk.End - (chunk.Start + pos) + 1;
        return remain > 0 ? remain : 0;
    }

    /// <summary>
    /// 从分片**尾部**切出指定大小的一段，作为新分片入队（末段补片专用）。
    ///
    /// <para>
    /// 与 <see cref="TrySplitChunk"/> 的区别：那个是**二分**（各占一半），
    /// 这个是**按固定份切尾巴** —— 末段需要把剩余数据摊成 N 份给 N 个 worker，
    /// 二分一次只能多出 1 个可领分片，填不满。
    /// </para>
    /// <para>
    /// 安全语义与二分完全一致：先改小原片的 End（让它尽快收尾），再入队尾巴，
    /// 两者写盘区间不重叠（原片 [Start, 新End]，尾巴 [新End+1, 旧End]）。
    /// </para>
    /// </summary>
    /// <param name="chunk">要切的原分片。</param>
    /// <param name="queue">新分片入队处。</param>
    /// <param name="tailBytes">要切出的尾巴大小（字节）。</param>
    private bool TrySplitChunkTail(Chunk chunk, ChunkQueue queue, long tailBytes)
    {
        // 保存快照期间不切分（方案 E）：可下次再切，跳一轮无感。
        if (_chunkSplitPaused) return false;

        // 2026-11-08「进度 100% 却仍在下载」真根因：锁外读 Position/End，worker 在读写间推进 Position → 原片越过新 End 多算、尾片从 0 少算，恰好抵平总长；尾片未满则 AllChunksDone 恒 false。
        // 修法：读全进锁，ChunkSplitAccounting 把越界字节转记尾片，进度与完成同源。
        lock (_chunkTableLock)
        {
            long start = chunk.Start;
            long pos = Interlocked.Read(ref chunk.PositionRaw);
            long curEnd = chunk.End;

            long remain = curEnd - (start + pos) + 1;
            // 切完尾巴后原片剩余也须够跑一小段。
            if (remain <= tailBytes)
                return false;

            long tailStart = curEnd - tailBytes + 1;
            long newEnd = tailStart - 1;

            // 对账：原片已写但越新 End 的字节转记尾片。
            long newPos, carried;
            GeZi.Core.Support.ChunkSplitAccounting.Reconcile(start, pos, newEnd, out newPos, out carried);

            chunk.End = newEnd;
            chunk.Position = newPos;   // 夹回新 Length，避免「Position 越过 End」虚高

            var tail = new Chunk(tailStart, curEnd)
            {
                Id = chunk.Id + "t_" + Guid.NewGuid().ToString("N").Substring(0, 6),
                MaxTryAgainOnFailover = chunk.MaxTryAgainOnFailover,
                Timeout = chunk.Timeout
            };
            tail.Position = carried;   // 尾片继承原片已写进它区间的字节，不多算也不少算

            queue.Enqueue(tail);
            _splitChunks[tail.Id] = tail;
            _logger?.LogDebug($"末段补片：分片 {chunk.Id} 切出尾部 {tail.Id}（{tailBytes} 字节，{tailStart}-{curEnd}，转记 {carried} 字节）");
        }
        return true;
    }

    /// <summary>
    /// 把一个分片的剩余区间切成两半，后半段作为新分片入队。
    /// 返回 false 表示剩余太小或切分失败。
    /// </summary>
    /// <param name="minBytes">
    /// 切分下限（切完每半至少要这么大）。
    /// 慢片抢占传 <see cref="DownloadConfiguration.PreemptMinBytes"/>（512KB，保守），
    /// 末段补片传 <see cref="DownloadConfiguration.TailRefillMinBytes"/>（256KB，可以更细）。
    /// 两者语义不同，**不能共用同一个值** —— 共用会让末段切不动（512KB 下限在收尾时太大），
    /// 或让正常并发期切得过碎（256KB 会让每片都重新握手）。
    /// </param>
    private bool TrySplitChunk(Chunk chunk, ChunkQueue queue, CancellationToken cancel, long minBytes)
    {
        // 保存快照期间不切分（方案 E）。
        if (_chunkSplitPaused) return false;

        // 2026-11-08：同 TrySplitChunkTail 竞态 —— 锁外读 Position、锁内改 End，并发推进会漏算；改锁内读+ChunkSplitAccounting 对账。
        lock (_chunkTableLock)
        {
            long start = chunk.Start;
            long pos = Interlocked.Read(ref chunk.PositionRaw);
            long curEnd = chunk.End;

            long remain = curEnd - (start + pos) + 1;
            if (remain < minBytes * 2)
                return false;   // 切完两半都太小，没意义

            long mid = start + pos + remain / 2 - 1;

            // 对账：原片越新 End 的字节转记尾片。
            long newPos, carried;
            GeZi.Core.Support.ChunkSplitAccounting.Reconcile(start, pos, mid, out newPos, out carried);

            chunk.End = mid;
            chunk.Position = newPos;

            var tail = new Chunk(mid + 1, curEnd)
            {
                Id = chunk.Id + "_" + Guid.NewGuid().ToString("N").Substring(0, 6),
                MaxTryAgainOnFailover = chunk.MaxTryAgainOnFailover,
                Timeout = chunk.Timeout
            };
            tail.Position = carried;

            queue.Enqueue(tail);
            _splitChunks[tail.Id] = tail;
            _logger?.LogDebug($"抢占分片 {chunk.Id}：在 {mid} 处切开，尾部 {tail.Id}（{curEnd - mid} 字节，转记 {carried} 字节）");
        }
        return true;
    }

    /// <summary>
    /// 与 <see cref="DownloadChunk"/> 相同，但**不占** <c>_parallelSemaphore</c> ——
    /// 队列模式下并发数由 worker 数量天然限制，再套信号量会死锁
    /// （worker 都在等信号量，队列里却没人在消费）。
    /// </summary>
    private async Task<Chunk> DownloadChunkNoSemaphore(Chunk chunk, Request request, PauseToken pause,
        CancellationTokenSource cancellationTokenSource, int workerIndex = -1)
    {
        // 2026-12-21：限速降并发时，序号 >= _climbCap 的 worker 读到下一块就退出（片回队）。
        Func<bool> shouldPause = workerIndex >= 0
            ? (Func<bool>)(() =>
            {
                int cap = _climbCap;
                return cap > 0 && workerIndex >= cap;
            })
            : null;
        ChunkDownloader chunkDownloader = new ChunkDownloader(chunk, Options, Package.Storage, _logger,
            Options.Transport, null, "", shouldPause);
        chunkDownloader.DownloadProgressChanged += OnChunkDownloadProgressChanged;

        cancellationTokenSource.Token.ThrowIfCancellationRequested();
        return await chunkDownloader.Download(request, pause, cancellationTokenSource.Token).ConfigureAwait(false);
    }

    private async Task SerialDownload(PauseToken pauseToken)
    {
        var tasks = GetChunksTasks(pauseToken);
        foreach (var task in tasks)
            await task.ConfigureAwait(false);
    }

    private IEnumerable<Task> GetChunksTasks(PauseToken pauseToken)
    {
        for (int i = 0; i < Package.Chunks.Length; i++)
        {
            var request = _requestInstances[i % _requestInstances.Count];
            yield return DownloadChunk(Package.Chunks[i], request, pauseToken, _globalCancellationTokenSource);
        }
    }

    private async Task<Chunk> DownloadChunk(Chunk chunk, Request request, PauseToken pause, CancellationTokenSource cancellationTokenSource)
    {
        ChunkDownloader chunkDownloader = new ChunkDownloader(chunk, Options, Package.Storage, _logger, Options.Transport);
        chunkDownloader.DownloadProgressChanged += OnChunkDownloadProgressChanged;
        await _parallelSemaphore.WaitAsync(cancellationTokenSource.Token).ConfigureAwait(false);
        try
        {
            cancellationTokenSource.Token.ThrowIfCancellationRequested();
            return await chunkDownloader.Download(request, pause, cancellationTokenSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            cancellationTokenSource.Token.ThrowIfCancellationRequested();
            cancellationTokenSource.Cancel(false);
            throw;
        }
        finally
        {
            _parallelSemaphore.Release();
        }
    }
}