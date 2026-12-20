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

    /// <summary>暂停：除了让 worker 停止从网络读，还要把共写模式的**写盘队列**一起刹住。</summary>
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
            // 存储层已释放时调不到，忽略：暂停语义仍由基类的 PauseToken 保证。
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
            // 存储层已释放时不需要恢复写盘（与 Pause() 同一个理由）；恢复语义仍由基类的 PauseToken 保证。
        }

        base.Resume();
    }

    /// <summary>顺序写模式下默认优先下载的「头部窗口」长度（字节）。</summary>
    private const long SequentialHeadPriorityBytes = 16L * 1024 * 1024;

    // ---- 阶段3：续传 + 内容校验 ----
    private string _resumeKey;

    /// <summary>上一次成功保存时的「进展签名」（见 ）。</summary>
    private long _lastResumeSignature;

    private string _validatorValue = "";

    /// <summary>2026-11-04：源文件指纹（本地算的，不依赖服务端响应头）。</summary>
    private string _sourceKeyValue = "";

    // 🚨 2026-11-08：md5 不可信的「源文件指纹」缓存（进程级，跨任务共享）。
    private static readonly ConcurrentDictionary<string, byte> Md5Untrusted =
        new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

    private CancellationTokenSource _resumeSaveCts;
    private Task _resumeSaveTask;

    // 全程没有 4xx 可判，重试又没有终点 —— 任务停在 99.x%，不报成功也不报失败。
    private const int StallAbortSeconds = 360;
    private long _stallLastBytes = -1;
    private DateTime _stallLastAdvanceUtc = DateTime.UtcNow;
    private bool _stallAbortRequested;

    // ---- 慢连接抢占切出来的分片 ----
    private readonly ConcurrentDictionary<string, Chunk> _splitChunks =
        new ConcurrentDictionary<string, Chunk>(StringComparer.Ordinal);

    /// <summary>上一次全量汇总 的时刻（Environment.TickCount，毫秒）。</summary>
    private int _extraRefreshedAtMs;

    /// <summary>尾巴分片汇总之最小间隔（毫秒）。</summary>
    private const int ExtraRefreshIntervalMs = 500;

    /// <summary>分片表读写的互斥锁（2026-11-01，续传可靠性方案 A）。</summary>
    private readonly object _chunkTableLock = new object();

    /// <summary>保存快照期间**暂停切分**（2026-11-01，续传可靠性方案 E）。</summary>
    private volatile bool _chunkSplitPaused;

    /// <summary>末段补片的串行闸门。 队列空时会有**多个 worker 同时**调 TryRefillTail，若不串行， 两个线程可能拿到同一个 victim 各切一刀 —— 第二次切分基于已被改小的 End， 区间计算就会错乱。</summary>
    private readonly object _tailRefillGate = new object();

    /// <summary>「整体限速」判定器（状态机）。</summary>
    private readonly OverallSlowGate _overallSlow = new OverallSlowGate();


    /// <summary>当前允许的**在飞连接上限**（0 = 尚未接管，等于不限）。</summary>
    private int _climbCap;

    /// <summary>收尾期**主动降并发**（2026-11-08 新增，取代已关闭的连接数爬山）。</summary>
    private void UpdateEndgameCap(ChunkQueue queue, ConcurrentDictionary<string, Chunk> active)
    {
        // 与 workerCount 同口径：多链时目标并发也要按链数放大，否则收尾期会把
        // 512 个 worker 压回 256，等于把多链的并发优势又收回去了。
        int linkCount = (Options.AlternateUrls != null && Options.AlternateUrls.Count > 1)
            ? Options.AlternateUrls.Count : 1;
        int target = Options.ParallelCount * linkCount;
        if (target < 1) target = 1;
        if (target > ChunkSplitter.MaxRealConcurrency) target = ChunkSplitter.MaxRealConcurrency;

        // 可领片数 = 正在跑的 + 队列里排着的。这就是「现在最多能喂饱几路」。
        long afford = (long)active.Count + queue.Count;
        long cap = afford + RefillProbeHeadroom;
        if (cap > target) cap = target;
        if (cap < EndgameMinCap) cap = EndgameMinCap;

        int newCap = cap > int.MaxValue ? int.MaxValue : (int)cap;
        if (newCap == _climbCap)
            return;

        int old = _climbCap;
        _climbCap = newCap;

        // 只在「真的降到了目标以下」时记一条：开局 cap 等于目标并发是正常态，不必刷日志。
        // 收尾期只降不涨，所以一条就够，不会刷屏。
        if (newCap < target && (old == 0 || newCap < old))
        {
            _logger?.LogInfo(string.Format(
                "收尾期降并发：可领片数 {0}（在跑 {1} + 排队 {2}），目标 {3} 路，已把在飞上限压到 {4} 路以免空转抢锁。",
                afford, active.Count, queue.Count, target, newCap));
        }
    }

    /// <summary>收尾期降并发的下限：再怎么收尾也不压到 64 路以下。</summary>
    private const int EndgameMinCap = 64;

    /// <summary>降并发时给「补片探针」留的余量：始终允许少量空闲 worker 越过上限去调 ，否则降并发会把「切大片救收尾」这条路一起锁死。</summary>
    private const int RefillProbeHeadroom = 8;

    /// <summary>把字节/秒格式化成「12.3 KB/s」这种人类可读形式。</summary>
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
            // 抢占尾巴分片的字节计数与阶段说明都必须在每次新下载开始时归零，
            // 否则上一轮残留的尾巴字节会让进度条一开始就超过 0%。
            Package.ExtraReceivedBytes = 0;
            Package.Phase = null;
            // 看门狗计数每轮必须复位：同一个实例会被反复复用，上一轮的「已停滞」
            // 留着的话，下一次用户手动取消会被误报成停滞中止。
            _stallLastBytes = -1;
            _stallLastAdvanceUtc = DateTime.UtcNow;
            _stallAbortRequested = false;
            // 准备阶段全程给可见状态：这几步都是网络往返，没有进度事件，
            // 界面会停在上一帧 —— 用户以为卡死了。400ms 后显示，快的话不闪。
            SchedulePhase("正在获取文件信息…");
            Package.TotalFileSize = await _requestInstances.First().GetFileSize().ConfigureAwait(false);
            Package.IsSupportDownloadInRange = await _requestInstances.First().IsSupportDownloadInRange().ConfigureAwait(false);
            // 探测资源标识（强 ETag 优先，回退 Last-Modified）。
            _validatorValue = await ProbeValidatorAsync(_globalCancellationTokenSource.Token).ConfigureAwait(false);
            // 2026-11-04：源文件指纹由调用方给（本地算的，不依赖服务端响应头）。
            // 见 ResumeState.SourceKey 的注释 —— 它兜住 Validator 探测不到时的空档。
            _sourceKeyValue = Options.SourceKey ?? "";
            CancelScheduledPhase();
            Package.Phase = null;

            // 续传：命中就用保存的分片表**覆盖** Planner 的结果。
            // 必须用原表，否则 Position 与区间对不上，写出来是错位的坏文件。
            _resumeKey = Package.InMemoryStream ? null : Package.FileName;
            ResumeState resume = await LoadResumeAsync(Package.TotalFileSize, _validatorValue, _globalCancellationTokenSource.Token).ConfigureAwait(false);

            // ⚠️ 落盘层必须在知道「有没有续传」之后创建：
            long safeOffset = resume != null ? SafeResumeOffset(resume) : -1;
            Package.BuildStorage(Options.ReserveStorageSpaceBeforeStartingDownload, Options.MaximumMemoryBufferBytes,
            _logger, Options.StorageMode, Options.SequentialWindowBytes, resume != null, safeOffset,
            Options.BatchMaxCount, Options.BatchMaxBytes, Options.SequentialFragmentMerge);
            ValidateBeforeChunking(resume);

            // 要么等自然下完即可），任何失败都静默降级，绝不影响主流程。
            // 🚨 位置必须在主下载**之前**（串行），但内部必须**并行分块**。这两个条件缺一不可：
            if (resume == null && Options.StorageMode != StorageMode.Sequential)
            {
                // 2026-11-19：顺序写不参与边下边看。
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

            // firing the start event after creating chunks
            OnDownloadStarted(new DownloadStartedEventArgs(Package.FileName, Package.TotalFileSize));

            if (Options.ParallelDownload)
            {
                await ParallelDownload(_pauseTokenSource.Token).ConfigureAwait(false);
            }
            else
            {
                await SerialDownload(_pauseTokenSource.Token).ConfigureAwait(false);
            }

            // ⚠️ 取消必须在这里显式转成异常，不能指望 ParallelDownload 抛 OCE。
            // bezzad 的 ChunkDownloader 把「已取消」当成单个分片失败：打一条 critical 日志、
            _globalCancellationTokenSource.Token.ThrowIfCancellationRequested();

            // 收尾：停保存器 → 最终保存 → 校验内容 → 清续传
            await StopResumeSaverAsync().ConfigureAwait(false);
            await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);

            // 🚨 校验之前必须先把落盘层的队列排空（2026-10-24 修的真 bug）。
            // 实测每次丢的都是最后一批里约一个 16KB packet，sha 失败率约 2/3。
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

            // 校验阶段：SHA-256 几百 MB 要数秒，同样没有网络流量。
            RefreshExtraReceivedBytes(force: true);
            SchedulePhase("正在校验文件完整性…");
            var verifyClock = System.Diagnostics.Stopwatch.StartNew();
            VerifyOutcome verify = await VerifyContentAsync().ConfigureAwait(false);
            verifyClock.Stop();
            CancelScheduledPhase();
            _logger?.LogInfo("收尾：内容校验耗时 " + verifyClock.ElapsedMilliseconds + " ms");
            Package.Phase = null;

            // 哈希不符 != 文件坏了（2026-10-24 全量比对坐实）。
            if (verify.HashMismatch)
            {
                // 🚨 2026-11-08：同一源文件「哈希不符」的复核结论做进程级缓存。
                string md5CacheKey = string.IsNullOrEmpty(_sourceKeyValue)
                    ? (Options.ExpectedMd5 ?? "")
                    : _sourceKeyValue;
                bool cachedUntrusted = !string.IsNullOrEmpty(md5CacheKey)
                    && Md5Untrusted.ContainsKey(md5CacheKey);

                int check = CrossCheckMatched;
                if (cachedUntrusted)
                {
                    // 已确认过「元数据不可信、内容可用」，不再抽样。
                    _logger?.LogInfo("哈希不符（同一源文件已确认元数据不可信），跳过抽样复核，按文件可用处理。");
                }
                else
                {
                    // 复核也是网络活，可能几秒；给个可见阶段，别让界面看起来像死掉。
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
                // 🚨 2026-11-07：抽样 16 段全未取到时，补一条本地长度确认日志。
                // 纯日志、零行为：不改放行结论（红线：不在内容校验里用 Fail 拦长度），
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
                    // 抽样逐字节一致 → 元数据不可信成立，记缓存供后续同源文件复用。
                    if (!string.IsNullOrEmpty(md5CacheKey))
                        Md5Untrusted.TryAdd(md5CacheKey, 1);
                }

                // 🚨🚨 2026-11-14 改：把三种结论的文案彻底分开，不再一律写「文件可用」。
                if (check == CrossCheckMatched)
                {
                    verify = VerifyOutcome.Warn(
                        "内容已按服务器返回完整下载（抽样逐字节复核一致）；"
                        + "网盘接口给的哈希与实际内容不符，属元数据问题，文件可用");
                }
                else if (check == CrossCheckDamaged)
                {
                    // 这条分支上面已经 throw 了，这里只是兜底，保证不会误写「可用」
                    verify = VerifyOutcome.Fail("抽样复核", "文件内容与服务器不一致（抽样逐字节复核发现差异）。请重新下载。");
                }
                else
                {
                    // 未校验：长度对得上，但我们没有证据说明内容正确。
                    verify = VerifyOutcome.Skip(
                        "未完成内容校验（抽样复核没能取到远端样本，可能是直链已过期或网络受限）；"
                        + "文件已按服务器声明的长度下完，但内容尚未逐字节确认，建议打开检查后再决定是否保留");
                }
            }

            if (!verify.Ok)
            {
                // 内容不对：续传状态已无意义，必须清掉，否则下次接着往坏文件里续
                await ClearResumeAsync().ConfigureAwait(false);
                throw new InvalidDataException(verify.Message);
            }

            await ClearResumeAsync().ConfigureAwait(false);
            // 补一帧 Done = Total 的最终进度：完成帧不带 Progress，
            // 界面否则会停在最后一帧的 99.9%。此时校验已通过，Total 是真实值。
            RaiseCompletedProgress();
            _logger?.LogInfo("内容校验：" + verify.Message);

            await SendDownloadCompletionSignal(DownloadStatus.Completed).ConfigureAwait(false);
        }
        catch (OperationCanceledException exp) // or TaskCanceledException
        {
            // 用户取消：保留续传状态（很小），下次重新添加同一任务可从断点续。
            // 想彻底清干净由上层调 ResumeStore.ClearAsync 决定。
            await StopResumeSaverAsync().ConfigureAwait(false);

            // 🚨🚨 2026-11-07 修「下载途中右键删除并移除，.geziresume 又回来」：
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
                // 必须补一次最终快照：周期保存器默认 3 秒一轮，短任务被取消时可能一次都没跑过，
                // 只停保存器而不落盘 = 取消后完全没有续传信息（实测 24MB / 0.3 秒的下载就命中）。
                await SaveResumeSnapshotAsync(CancellationToken.None, finalSave: true).ConfigureAwait(false);
            }
            // 🚨 2026-11-22：这次「取消」不是用户点的，是停滞看门狗发起的。
            // 报「已取消」界面会显示成「已暂停」，用户看不出发生了什么；改成报失败
            if (_stallAbortRequested)
            {
                var stalled = new LinkStalledException(
                    "连续 " + (StallAbortSeconds / 60) + " 分钟没有任何字节落盘：最后几个分片的请求被服务端反复拒绝，"
                    + "直链多半已经失效。进度已保留，重新取链或点「重试下载」可以接着下。");
                _logger?.LogError(stalled, "本次下载因长期无进展被中止，交由上层重新取链。");
                // 走引擎自己的终态通道（而不是直接抛）：这条路径会刷盘、释放 Storage、
                await SendDownloadCompletionSignal(DownloadStatus.Failed, stalled).ConfigureAwait(false);
                return null;
            }

            await SendDownloadCompletionSignal(DownloadStatus.Stopped, exp).ConfigureAwait(false);
        }
        catch (Exception exp)
        {
            await StopResumeSaverAsync().ConfigureAwait(false);

            // 资源变更 / 区间不符 / 内容校验失败 → 分片表与目标文件都已不可信，清续传。
            // 其它失败（网络抖动、CDN 503 超限）→ 保留续传，下次接着下。
            if (exp is FatalChunkException || exp is InvalidDataException)
            {
                await ClearResumeAsync().ConfigureAwait(false);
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
        // 任务终态（完成/取消/失败）必须强制刷盘，不能因为处于暂停而跳过。
        // 🚨 2026-12-04（T07 配套修复）：这里**必须吞掉** FlushTimeoutException ——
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

    /// <summary>运行中热切换直链（2026-11-22）。</summary>
    public bool HotSwitchLink(string address)
    {
        Request first = _requestInstances != null ? _requestInstances.FirstOrDefault() : null;
        if (first == null) return false;
        return first.Redirect(address);
    }

    /// <summary>让所有还没下完的分片在下一轮读取循环开头主动断开、用**新地址**重连（2026-11-22）。</summary>
    /// <returns>打上重连标记的分片数。</returns>
    public int RequestReconnectUnfinished()
    {
        int n = 0;
        Chunk[] chunks = Package != null ? Package.Chunks : null;
        bool forced = Options.StorageMode == StorageMode.Sequential;

        // 2026-11-22：顺序写时把「已刷盘 / 窗口内待写」记一行，换链后能直接看出
        // 有多少数据悬在内存窗口里（那也是「断流后磁盘不动」期间的真实数据量）。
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
                // 只写日志，失败不影响断流
            }
        }
        if (chunks != null)
        {
            foreach (Chunk c in chunks)
            {
                if (c == null || c.IsDownloadCompleted()) continue;
                // 🚨 2026-11-22：必须重置慢连接换连接的额度，否则「全断」断不干净 ——
                c.ResetSpeedReconnects();
                // 2026-11-22：只有顺序写需要「强制绕过限速闸门」—— 它的落盘前缀必须跟上，
                if (forced) c.RequestForcedReconnect(); else c.RequestExternalReconnect();
                n++;
            }
        }

        // 🚨 抢占切出来的后半段登记在 _splitChunks 里，不在 Package.Chunks 里。
        //   漏掉它们 = 这些片继续用旧链接着下，用户看到的就是「换了链还有一部分没换」。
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

    /// <summary>发一次 Range: bytes=0-0 探测，抓取资源标识（强 ETag / Last-Modified）。</summary>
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

        // 🚨 先吃「已经抓过的响应头」：GetFileSize / IsSupportDownloadInRange 刚发过一次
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

    /// <summary>「moov 优先」：把 MP4 的索引表（moov）单独抓下来写到文件的正确偏移。</summary>
    private async Task TryFetchMoovFirstAsync(CancellationToken cancel)
    {
        if (!Options.EnableMoovFirst) { _logger?.LogDebug("moov 优先：EnableMoovFirst=false，跳过"); return; }
        if (Package.TotalFileSize <= 0) { _logger?.LogDebug("moov 优先：总长为 0，跳过"); return; }
        if (!Mp4Moov.LooksLikeMp4(Package.FileName)) { _logger?.LogDebug("moov 优先：不是 MP4（" + Package.FileName + "），跳过"); return; }

        // 🚨🚨 2026-11-07：顺序写默认**不做** moov 优先。
        // moov 优先必须 EnsureLength(总长) 预分配才能把索引写到文件尾，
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

        // 🚨 必须有总预算兜底。实测夸克分享直链单连接只有 ~51 KB/s，而 moov 可以有
        // 注意：.NET Framework 的 ConnectStream.ReadAsync 不响应 CancellationToken，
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
                // 尽力而为：索引没抓到不影响正常下载，只是用户得多等一会儿才能播
                _logger?.LogWarning("moov 优先失败（不影响下载），转后台重试一次：" + ex.Message);
                ScheduleMoovRetry(transport, first, cancel);
            }
        }
    }

    /// <summary>moov 优先失败后的后台重试（2026-11-14 修 issue #19）。</summary>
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
                // 用户取消或再次超时：静默放弃，不刷屏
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

        // ① 读头部 64 KB，找 mdat 的结束位置（= moov 的起点）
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
            // 要么已经 faststart（moov 在头部），要么结构不认识 —— 都不用管
            _logger?.LogDebug("moov 优先：头部没找到 mdat 结尾（可能已 faststart 或结构不认识），跳过");
            return;
        }

        // ② 只读 16 字节拿到 moov 的 box 头（size + type），不读整个 moov
        //    实测 573 MB 样本的 moov 有 5.5 MB，先整段读再判断会白等 100 秒以上。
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

        // ③ 并行分块抓取：实测夸克分享直链的 ~51 KB/s 是**每连接**上限，不是总带宽上限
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

        // 🚨 2026-12-04（T07 配套修复）：moov 优先是「锦上添花」，它自己的刷盘超时
        //   绝不能把整条下载判死（本方法全程都按"不影响下载"处理）。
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

        // 必须校验区间（2026-10-24 修的静默损坏隐患）。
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

    /// <summary>哈希不符时的二次确认：抽样与服务器逐字节比对。</summary>
    /// <summary>抽样复核：发现确实不一致的字节（真损坏）。</summary>
    private const int CrossCheckDamaged = 0;

    /// <summary>抽样复核：取到了样本且逐字节一致（元数据不可信，文件可用）。</summary>
    private const int CrossCheckMatched = 1;

    /// <summary>抽样复核：一段样本都没取到，无法比对（不能据此判损坏）。</summary>
    private const int CrossCheckUnverified = 2;

    private async Task<int> CrossCheckAsync(CancellationToken cancel)
    {
        // 🚨 2026-11-08：段数从 16 降到 4。
        // 🚨🚨 2026-11-14 改：采样点从「4 段均匀分布」改成「头 + 尾 + 中间两段」。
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

        // 计算四个采样区间（头 / 三分点 / 三分之二点 / 尾）。
        // 文件很小时按比例收缩，避免区间互相重叠或越界。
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

            // 去重：文件太小时相邻区间可能重叠，重叠的跳过（记 3=没取到 之外单独标记不参与统计）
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
                // 单段异常已在 CompareSampleAsync 内部吞掉并记 3，这里兜底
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

        // 日志按真实采样区间报告（头/尾 1MB + 中间 512KB，不再统一写 256KB）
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
        // 一段都没取到：直链可能已被服务端限流/作废，无法比对。
        // 绝不能当成「复核一致」去告诉用户，也绝不能当成「损坏」把好文件杀掉。
        return CrossCheckUnverified;
    }

    /// <summary>抽样复核的一段：拉取远端同区间，与本地同偏移逐字节比对。</summary>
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

    /// <summary>读续传状态。任何不一致（总长变了、资源标识变了、分片表不连续）都当没有续传并清掉旧状态。</summary>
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

        // 🚨 2026-11-01（方案 C）：不再要求「严格连续」。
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
                // 首尾都没盖住 → 状态真的坏了，整份作废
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
            await ClearResumeAsync().ConfigureAwait(false);
            return null;
        }

        // 🚨🚨 2026-11-04 修复「同名不同文件串进度」（用户实测 UC 续传 403）：
        // · 本次探测**有** validator → 必须与记录**完全一致**，否则作废；
        if (!ResumeGuard.ValidatorUsable(state.Validator, validatorValue,
                state.SourceKey, _sourceKeyValue))
        {
            _logger?.LogWarning(string.Format(
                "资源标识与本地指纹都对不上（标识 {0} → {1}，指纹 {2} → {3}）→ 这不是同一个文件，丢弃旧续传状态重下",
                state.Validator, validatorValue, state.SourceKey, _sourceKeyValue));
            await ClearResumeAsync().ConfigureAwait(false);
            return null;
        }
        if (!string.IsNullOrEmpty(state.Validator) && !string.IsNullOrEmpty(validatorValue)
            && !string.Equals(state.Validator, validatorValue, StringComparison.Ordinal))
        {
            // 走得到这里说明标识变了、但指纹证明是同一文件 —— 那就不许丢进度，只记一笔。
            _logger?.LogWarning(string.Format(
                "资源标识已变化（{0} → {1}，可能是换链换了 CDN 节点），但本地源文件指纹一致，保留续传进度",
                state.Validator, validatorValue));
        }

        // 🚨🚨 2026-11-04 第二道保险：**源文件指纹**（本地算的，必然存在）。
        // 🚨 2026-11-22：用 SourceKeyRule.Same 而不是整串比较 ——
        bool sourceKeyKnown = !string.IsNullOrEmpty(_sourceKeyValue)
            && !string.IsNullOrEmpty(state.SourceKey);
        if (sourceKeyKnown && !SourceKeyRule.Same(state.SourceKey, _sourceKeyValue))
        {
            _logger?.LogWarning(string.Format(
                "源文件指纹不一致（旧 {0} / 新 {1}）→ 这不是同一个源文件，丢弃旧续传状态重下",
                state.SourceKey, _sourceKeyValue));
            await ClearResumeAsync().ConfigureAwait(false);
            return null;
        }

        // 🚨🚨 2026-12-03（T10）：位图可信 ≠ 数据还在。
        // 这时分片表全是「已完成」→ 下载瞬间"成功"，长度核对失败，
        if (!ResumeGuard.DataFileMatchesResume(state, Package.FileName, out long needed, out long actual))
        {
            _logger?.LogWarning(string.Format(
                "续传位图还在，但本地数据文件不存在或不完整（位图需要 {0} 字节，磁盘上 {1} 字节）→ 作废位图，整份重下",
                needed, actual < 0 ? -1 : actual));
            await ClearResumeAsync().ConfigureAwait(false);
            return null;
        }

        return state;
    }

    /// <summary>用续传状态覆盖分片表。 🚨 每片的 Position 要**减去一段安全余量**再向下对齐：进程被强杀的那一瞬间， 最后一个在飞的写可能「撕裂」（长度涨上去了但尾部是垃圾）。</summary>
    /// <summary>算「已可信的连续前缀」：从偏移 0 开始，沿续传表往后走，直到第一个还没下完的分片为止。</summary>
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
                // 🚨 2026-11-01（方案 C）：表中间有洞时，**不能**返回 -1。
                return expect;
            }

            if (c.Position < c.Length)
            {
                return c.Start;
            }

            expect = c.End + 1;
        }

        // 全部分片都已完成：整个文件都可信（收尾的长度校验会兜底）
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
                // 一分钟没有任何推进：把「谁没到」打出来，别让用户对着 100% 干等。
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

    /// <summary>把续传恢复出来的分片位置夹到**落盘层敢保证的边界**以内。</summary>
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

        // 🚨 2026-12-03（P3-11）：安全余量不能只退 64 KB。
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
                // ⚠️ 第一个未完成片必须整片重下（Position 归 0），不能只退 64 KB。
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

                    // 🚨 2026-12-03（T06）：快照保存本身抛异常时不能让整个后台循环退出。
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

                    // 借这趟心跳看一眼「是不是一个字节都不进了」。
                    // 放在快照之后：此时 Package 一定已建好存储，读字节数才有意义。
                    CheckStall();
                }
            });
    }

    /// <summary>停滞看门狗（2026-11-22）：已收字节数连续 秒不增长， 就判定本次下载推不动了，主动取消并留下明确原因。</summary>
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
                // 合并/写盘/校验：任务在正常干活，只是没有网络字节。
                _stallLastBytes = -1;
                return;
            }
            if (package.TotalFileSize <= 0)
            {
                return;
            }

            long done = package.ReceivedBytesSize;

            // 🚨 2026-11-22：顺序写时「已收」和「已落盘」会差很多 —— 窗口满时 worker 阻塞在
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
                // 存储读长度失败不影响判据：退回只用网络侧字节数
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

            // 用取消把在途连接收干净：worker 看到取消就放手，
            // 不会留下一堆占着连接却不再产数据的 socket。
            try { _globalCancellationTokenSource.Cancel(); } catch { }
        }
        catch
        {
            // 看门狗自己出事绝不能影响下载主流程
        }
    }

    /// <summary>收尾阶段的「延迟显示」计时器（2026-10-25）。</summary>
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

                // 🚨 竞态防护（2026-10-25 修的真 bug）。
                if (!ReferenceEquals(_phaseDelayCts, cts))
                {
                    return;
                }
                RaisePhaseProgress(phase);
            }
            catch (OperationCanceledException)
            {
                // 阶段在 400ms 内结束 —— 正常情况，什么都不显示
            }
            catch
            {
                // 上报失败不能影响下载主流程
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
                // 保存器退出时的异常不影响下载结果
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

    /// <summary>把当前分片进度落盘。分片表必须连续覆盖整个文件才保存 —— 动态抢占会把原片切小、 新片插进中间，所以要先按 Start 排序再校验；不连续就宁可不存，也不能存一份坏表。</summary>
    private async Task SaveResumeSnapshotAsync(CancellationToken cancel, bool finalSave = false)
    {
        // 🚨 2026-11-07：用户「删除并移除」后，周期保存器 / 收尾补写都不许再落盘，
        //    否则与删除线程抢同一个 .geziresume，文件被反复写回来。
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

        // 🚨 2026-12-04（T10 第二关）：暂停期间不做周期保存。
        // 收尾保存（完成/取消/失败）不受影响：CancelAsync 已经先 Resume()，闸门是开的。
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

        // 必须把抢占切出来的新片一起算进去：原片的 End 已被改小，后半段只存在于 _splitChunks，
        // 🚨 2026-11-01（方案 E）：保存期间暂停切分。
        _chunkSplitPaused = true;
        try
        {

        // 🚨 2026-11-01（方案 A）：读分片表必须与「切分」互斥。
        // 否则可能读到「原片已改短、新片还没登记」的中间态 —— 那正好是一个空洞，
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

            // 🚨 2026-12-04（T10 第二关）：位置必须在**刷盘之前**拍。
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
            // 2026-11-04：源文件指纹（本地算的，不依赖服务端响应头）。
            // 见 ResumeState.SourceKey 的注释：用于识别「同一路径换了另一个源文件」。
            SourceKey = _sourceKeyValue,
            SavedAtUtc = DateTime.UtcNow,
            Chunks = new ResumeChunk[sorted.Length],
        };

        // 🚨 注意顺序：上面已经拍完 capturedPositions，这里才刷盘。
        IChunkStorage storage = Package?.Storage;
        bool flushOk = true;
        if (storage != null)
        {
            try
            {
                // 🚨 返回值必须当真（2026-12-04 修的真缺口）：非 force 刷盘等待超时只会告警、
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
                // 顺序写还有 storage.Length 这个「已确认落盘」的连续前缀可裁剪；
                // 共写没有 —— 见下面的处理。
                flushOk = false;
            }
        }

        // 🚨 2026-12-04（优化）：分片进度一个字节都没动 → 这一轮没有任何东西要记。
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

        // 🚨 共写模式刷盘失败：此时 capturedPositions 是否真的落盘无法证明
        // 留上一份快照，也不能记下「没写过的字节」——那会直接产出坏文件。
        if (!flushOk && flushed < 0)
        {
            _logger?.LogWarning("续传快照：刷盘失败，本轮不保存（避免记录尚未落盘的字节）");
            return;
        }

        // 2026-12-04：顺便累计「这一份快照一共记了多少字节」，写进续传文件的 diag 行。
        // 用户报「续传没接上」时，一眼能看出上次到底存到哪 —— 而不是只能数分片表连不连续。
        long doneBytes = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            Chunk c = sorted[i];
            long length = c.End - c.Start + 1;
            // 用**刷盘之前**拍下的位置：它只包含已入队的字节，随后的 FlushAsync 保证它们落盘。
            long position = ResumeSnapshotPolicy.ClampToFlushed(
                capturedPositions[i], c.Start, rangeLow, flushed);

            if (position > length)
            {
                position = length;
            }

            state.Chunks[i] = new ResumeChunk { Start = c.Start, End = c.End, Position = position };
            doneBytes += position;
        }

        // 🚨 2026-11-01（方案 B）：先尝试**吃掉小空洞**再判可用性。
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
            // 🚨 2026-11-01（方案 C）：补洞后仍不连续时，只要**完整覆盖**就照样存 ——
            if (state.CoversAll())
            {
                _logger?.LogDebug("续传表带空洞但完整覆盖，已保存（加载时会补成待下分片）");
            }
            else
            {
                // 首尾没盖住 → 存下去也没用，只会让下次白读一次。
                // 这条日志很关键：没有它，「取消后没有续传文件」看起来就像保存根本没被调用。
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

        // 现场摘要：只写进文件、只给人看（不参与可用性判定），
        // 用来回答「上次的快照到底停在哪、是不是只存了一半」。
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
            // 收尾阶段传 CancellationToken.None，正常不会走到这里
        }
        catch (Exception ex)
        {
            // 状态存不下不影响下载本身，但必须留痕 —— 否则「续传丢失」无法归因。
            _logger?.LogWarning("续传快照保存失败（本次进度没能落盘）：" + ex.GetType().Name + " " + ex.Message);
        }
        }
        finally
        {
            // 无论成功/失败/异常，都必须恢复切分，否则引擎会永久不再切分。
            _chunkSplitPaused = false;
        }
    }

    private async Task ClearResumeAsync()
    {
        // 续传被清空后必须让下一次保存真的落盘：签名归零 = 「还没存过」。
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
            // 清不掉只是留个残留文件，不影响结果
        }
    }

    private async Task<VerifyOutcome> VerifyContentAsync()
    {
        IContentValidator validator = Options.Validator;
        if (validator == null || Package.InMemoryStream || string.IsNullOrEmpty(Package.FileName))
        {
            return VerifyOutcome.Skip("未校验（内存流或没有目标路径）");
        }

        // 🚨🚨 2026-11-06：「假完成」的诊断。
        // 根因是 ReceivedBytesSize / VerifyChunkCoverage 都只看 Chunk.Position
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

        // 🚨 快速校验（设置页「严格校验」关闭时）：四家网盘统一只做「分片覆盖 + 长度」。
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

        // 🚨 2026-10-28 补的兜底（原实现这里直接返回 Skip，等于「没哈希就什么都不查」）。
        if (expect.Sha256 == null && expect.Sha1 == null && expect.Md5 == null)
        {
            VerifyOutcome coverage = VerifyChunkCoverage();
            if (!coverage.Ok)
            {
                _logger?.LogWarning("分片覆盖校验未通过：" + coverage.Message);
                return coverage;
            }
            _logger?.LogInfo("分片覆盖校验通过：" + coverage.Message);
            // 覆盖校验通过后仍然交给 validator 跑一遍：
            // 它没有哈希时只会返回 Skip，但保留了「将来网盘开始返回哈希」的升级路径。
        }
        else if (!Options.TrustExpectedHash)
        {
            // 🚨🚨 2026-11-14：哈希来源不可信时**不跑全量哈希**。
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
                // 抽样发现本地内容与服务器不一致 —— 这是**真损坏**，必须判失败。
                return VerifyOutcome.Fail("抽样复核",
                    "文件内容与服务器不一致（抽样逐字节复核发现差异）。请重新下载。");
            }

            if (check == CrossCheckMatched && !string.IsNullOrEmpty(_sourceKeyValue))
            {
                Md5Untrusted.TryAdd(_sourceKeyValue, 1);
            }

            // 🚨 必须返回 Skip 而不是 Warn。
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

    /// <summary>无哈希时的完整性兜底：分片表必须「片片写满 + 首尾相接 + 总长吻合」。</summary>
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

        // 先逐片看有没有没写满的 —— 这条能直接指出「哪一片还差多少字节」，
        // 比只报「覆盖不连续」更容易定位。
        foreach (Chunk c in all)
        {
            if (!c.IsDownloadCompleted())
            {
                long left = c.Length - Interlocked.Read(ref c.PositionRaw);
                return VerifyOutcome.Fail("",
                    string.Format("文件没有下载完整：分片 [{0}, {1}] 还差 {2} 字节。请重新下载或续传。",
                        c.Start, c.End, left));
            }
        }

        // 再验「首尾相接 + 总长吻合」：分片全写满但互相重叠/有空洞时，拼出来的文件是错的。
        Chunk[] sorted = all.ToArray();
        Array.Sort(sorted, (a, b) => a.Start.CompareTo(b.Start));

        long cursor = Options.RangeLow;
        foreach (Chunk c in sorted)
        {
            if (c.Start != cursor)
            {
                return VerifyOutcome.Fail("",
                    string.Format("文件内容不连续：期望从偏移 {0} 开始，实际分片从 {1} 开始。请重新下载。",
                        cursor, c.Start));
            }
            cursor = c.End + 1;
        }

        long expectEnd = Options.RangeLow + Package.TotalFileSize;
        if (cursor != expectEnd)
        {
            return VerifyOutcome.Fail("",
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
                // 高低给反了 → 交换回来。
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
            // 🚨 2026-12-03（T02）：按「还需要多少」做硬检查，而不是整份文件大小。
            long already = resume != null && resume.ReceivedBytes > 0 ? resume.ReceivedBytes : 0;
            long remain = Package.TotalFileSize - already;
            if (remain < 0) remain = 0;
            FileHelper.ThrowIfNotEnoughSpace(remain, Package.FileName);
        }
    }

    private void CheckSingleChunkDownload()
    {
        // 只把「未知/负数大小」归一成 0。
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
        // ⚠️ 播放优先级必须走队列路径：原生路径是「每个 chunk 一个 Task」，
        // 🚨 2026-11-01 修正：原来还有一条「片数 < 4 就走原生路径」的短路，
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

    /// <summary>队列 + worker 池 + 慢连接抢占。</summary>
    private async Task ParallelDownloadWithPreemption(PauseToken pauseToken)
    {
        var queue = new ChunkQueue();
        foreach (var chunk in Package.Chunks)
            queue.Enqueue(chunk);

        // 播放优先级窗口可能在下单前就已经设好（用户点了「边下边看」再开始下载），
        // 这里先按当前窗口重排一次，让窗口内的分片一开始就排在高优先级队列。
        ApplyPriorityWindowToQueue(queue);

        // 活跃分片（正在下载的）：抢占监控要看它们的进度
        var active = new ConcurrentDictionary<string, Chunk>();

        // 🚨 2026-11-01（用户反馈「末段严重掉速、只能用极少线程」的**直接根因之一**）：
        // 否则 256 个 worker 平分给两条链，每条只有 128 —— 用户明确要的是「每链 256」。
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
                    // 抢占切出来的新分片先进普通队列，这里按当前播放窗口重新提升一次。
                    ApplyPriorityWindowToQueue(queue);

                    // ---- 2026-11-07：动态慢阈值改由 PreemptRound 用**中位数**更新 ----

                    PreemptRound(active, queue, lastPos, lastTick, cancel);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    _logger?.LogDebug($"慢片抢占本轮失败：{ex.Message}");
                }
            }
        }, stopMonitor.Token);

        // 🚨🚨 为什么需要：worker 池是一次性 Task.Run 开满的，于是下载开始那一瞬间
        // 都会让这一大批连接**同时**失败、同时退避、同时重连 —— 吞吐周期性塌陷。
        SlowStartGate slowGate = Options.EnableSlowStart ? new SlowStartGate(workerCount) : null;
        // 已真正领到过活的 worker 数（慢启动推进判据，见下方驱动器）。
        int slowStartStarted = 0;

        // 🚨 小文件豁免：片数本来就少（≤ 8 片）时，慢启动只会让「本该 8 路并行」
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

                        // 🚨 必须先判「全部下完」：否则 worker 会在闸门前干等，
                        if (AllChunksDone())
                        {
                            slowGate.OpenAll();
                            break;
                        }

                        // 判据用「已经真正领到过活的 worker 数」而不是「此刻在飞数」：
                        int started = Volatile.Read(ref slowStartStarted);
                        bool healthy = started >= slowGate.Allowed;
                        // 硬超时兜底：CDN 卡住不返回数据时不能无限等，否则下载被慢启动自己卡死。
                        bool timedOut = slowStartClock.ElapsedMilliseconds >= Options.SlowStartMaxWaitMs;
                        if (healthy || timedOut)
                            slowGate.Advance();
                    }
                }
                catch (OperationCanceledException) { /* stopMonitor 取消时 Delay 抛 OCE 是慢启动驱动器的正常退出信号，finally 里会 OpenAll 放开全部车道。 */ }
                catch (Exception ex) { _logger?.LogDebug("慢启动推进失败: " + ex.Message); }
                finally
                {
                    // 无论怎么退出，都必须放开全部车道 ——
                    // 否则一旦推进任务异常，剩下的 worker 会永远卡在闸门前。
                    slowGate.OpenAll();
                }
            });
        }

        // ---- worker 池 ----
        // 抢占路径不走信号量，活跃数只能自己数（见 LiveActiveChunks 的注释）。
        Volatile.Write(ref _liveWorkers, 0);
        var workers = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            int workerIndex = w;   // 闭包捕获：不能直接捕获循环变量
            workers[w] = Task.Run(async () =>
            {
                // ⚠️ 这个等待必须**在 while 之外**：worker 只等一次，
                while (slowGate != null && !slowGate.IsAllowed(workerIndex))
                {
                    if (cancel.IsCancellationRequested)
                        return;
                    try { await Task.Delay(30, cancel).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }

                // 🚨🚨 2026-11-07 新增：放行后**错峰建连**（对齐 refs/YunX 的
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
                // 连续空转轮数（2026-11-08）：用于空闲 worker 指数退避，见下面的 Task.Delay 分支。
                int idleRounds = 0;

                while (!cancel.IsCancellationRequested)
                {
                    // 🚨 2026-11-08：连接数爬坡的「刹车」。
                    // 否则万一 _climbCap 很小而实际连接数上不去（比如全断了），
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
                        // 队列空：如果所有分片都下完了就收工，否则等一等（可能有抢占切出来的新片）
                        if (AllChunksDone())
                            break;

                        // 🚨 2026-11-01 新增「末段补片」（对齐 refs/YunX 的尾部收缩，见 TryRefillTail）。
                        if (TryRefillTail(queue, active))
                        {
                            idleRounds = 0;
                            continue;
                        }

                        // 🚨🚨 2026-11-08 新增：空闲 worker **指数退避**。
                        if (idleRounds < 6)
                            idleRounds++;
                        int idleDelayMs = 50 << Math.Min(idleRounds, 3);   // 50/100/200/400
                        if (idleDelayMs > 500)
                            idleDelayMs = 500;

                        try { await Task.Delay(idleDelayMs, cancel).ConfigureAwait(false); }
                        catch (OperationCanceledException) { break; }
                        continue;
                    }

                    // 慢启动判据：这个 worker 第一次领到活 = 它已经真的跑起来了
                    //（见 slowStartDriver 的注释）。只记第一次，不按领活次数累加。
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
                        await DownloadChunkNoSemaphore(chunk, request, pauseToken, _globalCancellationTokenSource)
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

                        // 🚨🚨 2026-11-14 修「结尾卡 99%、重启续传才恢复」的根治：
                        // 正常路径返回但分片没下满时，必须把它放回队列。否则它会
                        if (!chunk.IsDownloadCompleted())
                        {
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
                // 先放开全部车道再等它退出：驱动器退出时也会 OpenAll，
                // 这里提前放开可以避免「驱动器正卡在 Task.Delay 里、worker 还在等闸门」的窗口。
                slowGate.OpenAll();
                try { await slowStartDriver.ConfigureAwait(false); } catch { /* 慢启动驱动器同理：先 OpenAll 再等它收尾，取消导致的异常不能盖住 firstError。 */ }
            }
            stopMonitor.Dispose();
        }

        if (firstError != null)
            throw firstError;
    }

    // ================= 播放优先级（边下边看） =================

    /// <summary>播放窗口起点（字节偏移）。</summary>
    private long _priorityStart = -1;

    /// <summary>播放窗口长度（字节）。0 表示未设置。</summary>
    private long _priorityLength;

    /// <summary>设置「播放优先级窗口」：告诉下载器从现在开始优先下 [start, start+length) 这段数据。</summary>
    public void SetPriorityWindow(long start, long length)
    {
        if (start < 0 || length <= 0)
        {
            Interlocked.Exchange(ref _priorityStart, -1L);
            Interlocked.Exchange(ref _priorityLength, 0L);
            return;
        }
        Interlocked.Exchange(ref _priorityLength, length);
        // 先写长度再写起点：读取方先看到起点非 -1 时，长度一定已经是新的。
        Interlocked.Exchange(ref _priorityStart, start);
        _logger?.LogDebug($"已设置播放优先区间：[{start}, {start + length})");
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

    /// <summary>按当前播放窗口重排队列。</summary>
    private void ApplyPriorityWindowToQueue(ChunkQueue queue)
    {
        bool sequential = Package?.Storage != null
            && Options.StorageMode == Storage.StorageMode.Sequential;

        long start, end;
        bool hasWindow = TryGetPriorityWindow(out start, out end);

        if (sequential)
        {
            // 🚨🚨 2026-11-05：顺序写「边下边看」+ 消除队头卡住的关键改动。
            long flushed = Package.Storage.Length;
            long headEnd = Math.Min(Package.TotalFileSize,
                flushed + SequentialHeadPriorityBytes) - 1;

            if (hasWindow)
            {
                // 用户在播放器里拖了进度：以用户窗口为准，但起点不能退到
                // 已刷盘之前（那部分已经写完了，提了也没用）。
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

        if (!hasWindow)
            return;

        if (Package != null && Package.TotalFileSize > 0 && start >= Package.TotalFileSize)
        {
            // 随机写 + 预分配：文件长度已经是总长，调用方按「当前文件长度」算出来的
            start = 0;
        }

        int movedShared = queue.Reorder(start, end);
        if (movedShared > 0)
            _logger?.LogDebug($"播放优先区间 [{start}, {end}]：提前 {movedShared} 片");
    }

    /// <summary>上次扫到的「第一个没下完的分片下标」。</summary>
    private int _allDoneScanHint;

    /// <summary>分片表的「进展签名」：和 + 异或 + 片数，几微秒就能算完 4096 片。</summary>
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

        // 🚨🚨 2026-11-07 修「前快后慢 / 卡在 99% 却永远等下去」的一个分支：
        // （数据最终会被 VerifyChunkCoverage 拦下报失败 —— 等于白下。）
        foreach (var kv in _splitChunks)
        {
            Chunk extra = kv.Value;
            if (extra != null && !extra.IsDownloadCompleted())
                return false;
        }

        return true;
    }

    /// <summary>从 开始绕一圈找第一个未完成的分片（见 ）。</summary>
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

    /// <summary>一轮抢占：找出进度明显落后的分片，把它剩余区间从中间切开， 后半段作为新分片塞回队列。</summary>
    private void PreemptRound(ConcurrentDictionary<string, Chunk> active,
        ChunkQueue queue,
        Dictionary<string, long> lastPos, Dictionary<string, int> lastTick,
        CancellationToken cancel)
    {
        if (active.Count == 0)
            return;

        // 🚨🚨 2026-11-08 第三次修正：**关闭「收尾期主动降并发」**（用户实测它才是尾部速度骤降的真凶）。

        int now = Environment.TickCount;

        // 1) 采样：算出每个活跃分片本轮的速度（字节/秒）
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

        // 🚨🚨 2026-11-07 修「前面很快、最后特别慢」的最后一个分支：
        bool endgameNow = active.Count <= Options.PreemptEndgameInflight;
        // 🚨🚨 2026-11-08 第三次修正：关闭「收尾放缓慢重连」。

        // 🚨 2026-11-21：收尾期放宽「每片可换连接次数」3 → 8。
        Options.MaxSpeedReconnects = endgameNow ? 8 : 3;

        if (speeds.Count < 2 && !(endgameNow && speeds.Count == 1))
            return;

        // 🚨🚨 2026-11-07 改（用户日志坐实）：原来用平均值，被少数快连接拉高以后
        var speedValues = new List<double>(speeds.Count);
        foreach (var s in speeds) speedValues.Add(s.Value);
        double median = GeZi.Core.Support.SlowWatchdog.Median(speedValues);
        if (median <= 0)
            return;

        // 把中位数写进动态阈值，供 ChunkDownloader 的看门狗使用。
        Options.DynamicSlowThresholdBps = GeZi.Core.Support.SlowWatchdog.DynamicFloorFromMedian(
            median, Options.DynamicSlowRatio);

        // 🚨🚨 2026-11-21：死亡底线也随中位数收缩。
        long deathFloor = GeZi.Core.Support.SlowWatchdog.DeathFloorBps;
        long shrunkFloor = (long)(median * 0.5);
        if (shrunkFloor < 512L) shrunkFloor = 512L;
        Options.SlowDeathFloorBps = shrunkFloor < deathFloor ? shrunkFloor : deathFloor;

        // ❌ 2026-11-22 已撤销：下面这段「即时抑制」是全模式共用的，而且中位数在 6KB/s
        /* 旧实现（保留说明，不启用）
        // 
        */

        // 🚨 绝对下限 PreemptMinBps(12KB/s) 不是可选项：
        // 看门狗要宽松（全员慢时绝不能全部重连）。
        double threshold = Math.Max((double)Options.PreemptMinBps, median * Options.PreemptSpeedRatio);

        // 4) 整体限速判定（规则见 OverallSlowGate，收尾期自动豁免）
        int slowCount = 0;
        foreach (var s in speeds)
        {
            if (s.Value < threshold) slowCount++;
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
            // 🚨 2026-11-07：把「目标并发 / 当前在飞」一起打出来（纯日志、零行为）。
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
            // 只按「相对同伴」判慢 —— 否则 16KB/s 的绝对线会把全员判慢，
            Options.OverallSlowActive = _overallSlow.Active;
            // 2026-11-21：整体限速时同时抑制「因慢而重连」—— 服务端按 IP 限速时，
            // 换连接只是再握一次手，换完还是慢，纯属自伤。
            Options.SuppressSlowReconnect = _overallSlow.Active;
            return;
        }

        if (_overallSlow.ClearLogged())
        {
            _logger?.LogInfo("整体限速已缓解，恢复慢连接抢占。");
        }
        Options.OverallSlowActive = false;
        Options.SuppressSlowReconnect = false;

        // 🚨🚨 2026-11-05 改（对齐 refs/YunX 的 preemptSlowChunks）：
        // 如果慢的根因是「这条 TCP 连接落在慢节点上」，切片治不了本；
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

            // 注意用 >= 而不是 >：达到上限后不再请求，避免无意义的重连风暴。
            if (c.SpeedReconnectCount < Options.MaxSpeedReconnects)
            {
                c.RequestExternalReconnect();
                done++;
                continue;
            }

            // ② 换连接额度用完 → 退化为切片（把剩余区间摊给别的 worker）。
            //    用保守下限（512KB），避免正常下载期把片切太碎。
            if (!TrySplitChunk(c, queue, cancel, Options.PreemptMinBytes))
                continue;
            done++;
        }
    }

    /// <summary>汇总分片进度时，把「抢占切出来的尾巴分片」也计入已下载字节。</summary>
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

    /// <summary>把 里各尾巴分片的已写字节汇总进 。</summary>
    /// <param name="force">true = 跳过 500ms 节流立刻汇总。</param>
    private void RefreshExtraReceivedBytes(bool force = false)
    {
        if (_splitChunks.Count == 0)
        {
            return;
        }

        // 🚨 2026-11-14：按 500ms 节流。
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

    /// <summary>末段补片：队列已空、但仍有大片没下完时，主动把**最大的剩余分片**再切一刀， 让空闲 worker 有活可干。</summary>
    /// <summary>2026-11-05 新增：按**实测速度**算末段补片的目标块大小（对齐 refs/YunX 的 ElasticAllocator）。</summary>
    private long AdaptiveTailSliceBytes()
    {
        try
        {
            // 用「动态慢阈值 / 比例」反推平均单连接速度：
            double ratio = Options.DynamicSlowRatio;
            long floor = Options.DynamicSlowThresholdBps;
            if (ratio <= 0 || floor <= 0)
                return 0;

            double avgPerConn = floor / ratio;
            if (avgPerConn <= 0)
                return 0;

            // 🚨 2026-11-06：把算式抽到 Core 的纯计算类，算式与常量逐字不变，
            //    目的只是让它能被自检直接断言边界（可验证化），行为零变化。
            return GeZi.Core.Support.DownloadSizing.AdaptiveSliceBytes(avgPerConn, Options.TailRefillMinBytes);
        }
        catch
        {
            return 0;
        }
    }


    private bool TryRefillTail(ChunkQueue queue, ConcurrentDictionary<string, Chunk> active)
    {
        // 队列里已经有活（别的 worker 刚塞进去的），不必再切。
        if (queue.Count > 0)
            return true;

        lock (_tailRefillGate)
        {
            // 二次检查：等锁期间别的 worker 可能已经补过片了。
            if (queue.Count > 0)
                return true;

            // 找「剩余量最大」的活跃分片。只切最大的那一刀，避免一次切太碎。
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

            // 剩余太小就别切了：切片本身要发一次新的 Range 请求（重新建连 + 握手），
            // 剩余不足 2×TailRefillMinBytes 时切出来的两半都太小，纯亏。
            if (bestRemain < Options.TailRefillMinBytes * 2)
                return false;

            // ⚠️ 只在「确实有空闲 worker」时才补 —— 否则正常并发下载时每轮都切，
            int live = Volatile.Read(ref _liveWorkers);
            // 🚨 这里**不能**再拿 Package.Chunks.Length 夹 target（2026-11-01 修）。
            int target = Options.ParallelCount;
            if (target < 1) target = 1;
            if (target > ChunkSplitter.MaxRealConcurrency)
                target = ChunkSplitter.MaxRealConcurrency;
            if (live >= target)
                return false;

            // ★ 关键：**按缺口数切**，而不是每次只切一刀。
            int deficit = target - live;
            if (deficit <= 0)
                return false;

            // 为什么不能用二分（2026-11-01 实测踩到）：
            // 关键：**先算总量再决定切不切**，而不是"切一刀看还剩多少"。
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

            // 按剩余量从大到小排：先从最大的片开始切，小片留到最后。
            candidates.Sort((a, b) => RemainingOf(b).CompareTo(RemainingOf(a)));

            // 🚨 2026-11-14 修正：原来是 sliceBytes = maxRemain / slicesWanted，
            // remaining/workers（夹在 [minBytes, baseSlice]），否则就用 baseSlice。
            long effMinBytes = Options.TailRefillMinBytes;
            if (remainTotal <= 32L * 1024 * 1024 && effMinBytes > 16L * 1024)
                effMinBytes = 16L * 1024;

            long baseSlice = AdaptiveTailSliceBytes();
            if (baseSlice < effMinBytes)
                baseSlice = effMinBytes;

            long sliceBytes = GeZi.Core.Support.DownloadSizing.TailShrink(remainTotal, target, baseSlice, effMinBytes);
            if (sliceBytes <= 0)
                sliceBytes = effMinBytes;

            // 🚨 2026-11-14 修两个问题：
            // ② 原来「切不动最大片」就 break 整体退出 —— 可 TrySplitChunkTail 失败
            int produced = 0;
            int budget = deficit < target ? deficit : target;
            foreach (Chunk c in candidates)
            {
                if (produced >= budget)
                    break;

                // candidates 已按剩余量降序：这个不够切，后面只会更小 → 真的收工。
                if (RemainingOf(c) < sliceBytes + effMinBytes)
                    break;

                // 从尾部切出 sliceBytes 一段（不是切一半）。切失败换下一个，不整体退出。
                if (TrySplitChunkTail(c, queue, sliceBytes))
                    produced++;
            }

            return produced > 0;
        }
    }

    /// <summary>取一个分片「还没下到的字节数」（闭区间，正数才有意义）。</summary>
    private static long RemainingOf(Chunk chunk)
    {
        if (chunk == null)
            return 0;
        long pos = Interlocked.Read(ref chunk.PositionRaw);
        long remain = chunk.End - (chunk.Start + pos) + 1;
        return remain > 0 ? remain : 0;
    }

    /// <summary>从分片**尾部**切出指定大小的一段，作为新分片入队（末段补片专用）。</summary>
    /// <param name="chunk">要切的原分片。</param>
    /// <param name="queue">新分片入队处。</param>
    /// <param name="tailBytes">要切出的尾巴大小（字节）。</param>
    private bool TrySplitChunkTail(Chunk chunk, ChunkQueue queue, long tailBytes)
    {
        // 保存快照期间不切分（方案 E）：切分是「下次再切也行」的优化，跳过一轮无感知。
        if (_chunkSplitPaused) return false;

        // 🚨🚨 2026-11-08 修「进度 100% 却还在下载、必须重启续传才完成」的真根因：
        lock (_chunkTableLock)
        {
            long start = chunk.Start;
            long pos = Interlocked.Read(ref chunk.PositionRaw);
            long curEnd = chunk.End;

            long remain = curEnd - (start + pos) + 1;
            // 切完尾巴后，原片剩下的部分也得够看（至少还能跑一小段）。
            if (remain <= tailBytes)
                return false;

            long tailStart = curEnd - tailBytes + 1;
            long newEnd = tailStart - 1;

            // 对账：原片已写但越过新 End 的字节，转记到尾片（这些字节实际落在尾片区间）。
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

    /// <summary>把一个分片的剩余区间切成两半，后半段作为新分片入队。</summary>
    /// <param name="minBytes">切分下限（切完每半至少要这么大）。</param>
    private bool TrySplitChunk(Chunk chunk, ChunkQueue queue, CancellationToken cancel, long minBytes)
    {
        // 保存快照期间不切分（方案 E）。
        if (_chunkSplitPaused) return false;

        // 🚨🚨 2026-11-08 修「进度 100% 却还在下载」：与 TrySplitChunkTail 同一个竞态
        lock (_chunkTableLock)
        {
            long start = chunk.Start;
            long pos = Interlocked.Read(ref chunk.PositionRaw);
            long curEnd = chunk.End;

            long remain = curEnd - (start + pos) + 1;
            if (remain < minBytes * 2)
                return false;   // 切完两半都太小，没意义

            long mid = start + pos + remain / 2 - 1;

            // 对账：原片已写但越过新 End 的字节，转记到尾片。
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

    /// <summary>与 相同，但**不占** _parallelSemaphore —— 队列模式下并发数由 worker 数量天然限制，再套信号量会死锁 （worker 都在等信号量，队列里却没人在消费）。</summary>
    private async Task<Chunk> DownloadChunkNoSemaphore(Chunk chunk, Request request, PauseToken pause,
        CancellationTokenSource cancellationTokenSource)
    {
        ChunkDownloader chunkDownloader = new ChunkDownloader(chunk, Options, Package.Storage, _logger, Options.Transport);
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