using GeZi.DownloadEngine.Framework.Extensions.Helpers;
using GeZi.DownloadEngine.Framework.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using GeZi.DownloadEngine.Validation;
using GeZi.DownloadEngine.Transport;
using GeZi.DownloadEngine.Storage;

namespace GeZi.DownloadEngine.Framework;

internal class ChunkDownloader
{
    private readonly ILogger _logger;
    private readonly DownloadConfiguration _configuration;
    private readonly int _timeoutIncrement = 10;
    private ThrottledStream _sourceStream;
    private IChunkStorage _storage;
    internal Chunk Chunk { get; set; }

    public event EventHandler<DownloadProgressChangedEventArgs> DownloadProgressChanged;

    private readonly IChunkTransport _transport;
    private readonly IContentValidator _validator;
    private readonly string _validatorValue;
    /// <summary>本分片当前所属直链序号（0 = 主链），用于分链速度统计。</summary>
    private int _linkIndex;

    public ChunkDownloader(Chunk chunk, DownloadConfiguration config, IChunkStorage storage,
        ILogger logger = null, IChunkTransport transport = null,
        IContentValidator validator = null, string validatorValue = null)
    {
        Chunk = chunk;
        _configuration = config;
        _storage = storage;
        _logger = logger;
        _transport = transport ?? config?.Transport ?? HttpChunkTransport.Instance;
        _validator = validator ?? config?.Validator ?? IfRangeValidator.Instance;
        _validatorValue = validatorValue ?? "";
        _configuration.PropertyChanged += ConfigurationPropertyChanged;
    }

    private void ConfigurationPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        _logger?.LogDebug($"配置项 {e.PropertyName} 已变更");
        if (e.PropertyName == nameof(_configuration.MaximumBytesPerSecond))
        {
            // 全局限速器直接吃总速率，不再按并发均分。
            GlobalRateLimiter.Instance.SetRate(_configuration.MaximumBytesPerSecond);
            if (_sourceStream?.CanRead == true)
                _sourceStream.BandwidthLimit = _configuration.MaximumSpeedPerChunk;
        }
    }

    public async Task<Chunk> Download(Request downloadRequest, PauseToken pause, CancellationToken cancelToken)
    {
        try
        {
            _logger?.LogDebug($"开始下载分片 {Chunk.Id}");
            await DownloadChunk(downloadRequest, pause, cancelToken).ConfigureAwait(false);
            return Chunk;
        }
        catch (FatalChunkException)
        {
            // 资源变更 / 区间不符 —— 重试无意义，直接上抛让任务失败并作废
            _logger?.LogCritical($"分片 {Chunk.Id} 致命错误：源文件已变化或区间不符");
            throw;
        }
        catch (RangeIgnoredException ignored)
        {
            // 🚨🚨 2026-11-07 新增：「服务端这次没按规矩回 206，但还在容忍范围内」。
            // 因为它确实是「一次失败的请求」，不是主动放弃。
            _logger?.LogWarning(
                $"分片 {Chunk.Id} 服务端忽略了 Range（第 {ignored.Occurrence} 次，仍在容忍范围内），"
                + "本次按普通失败重试，不判定下载失败");
            return await ContinueWithDelay(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        catch (LinkRefreshedException refreshed)
        {
            // 这不是失败，只是这条链的签名到期了。下一次 DownloadChunk 会用新地址
            _logger?.LogInfo(
                $"分片 {Chunk.Id} 直链已更新（{refreshed.StatusCode}），原地继续，进度 "
                + Chunk.Position + "/" + Chunk.Length);
            return await Download(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        catch (SlowReconnectException slow)
        {
            // 🚨🚨 2026-11-05 新增：慢连接换连接 —— **零退避、零代价**。
            // 与下面几个 catch 的关键区别（照抄 refs/YunX 的 PreemptedException 语义）：
            int slowDelay = _configuration.SlowReconnectDelayMs;
            _logger?.LogWarning(
                $"分片 {Chunk.Id} 慢连接换连接（" + (slowDelay > 0 ? slowDelay + "ms 退避" : "零退避")
                + "），已下 " + Chunk.Position + "/" + Chunk.Length
                + "，剩余 " + Chunk.EmptyLength + "，实测 " + slow.MeasuredBps.ToString("F0") + " B/s");
            // 🚨 2026-11-22：所有直链在同一主机时，零退避等于对同一台机器反复握手。
            if (slowDelay > 0)
            {
                await Task.Delay(slowDelay, cancelToken).ConfigureAwait(false);
            }
            return await Download(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        // 🚨🚨 2026-11-07 修「主动暂停/删除却刷几十条 [critical] 分片 N 发生致命错误」：
        // 正解：**任何**异常只要取消已请求，就静默重抛（不打日志、不重试、不计失败）。
        catch (Exception) when (cancelToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException error) // when stream reader timeout occurred 
        {
            // 取消和「读超时」抛的是同一种异常，必须分开：
            if (cancelToken.IsCancellationRequested) throw;
            _logger?.LogError(error, $"分片 {Chunk.Id} 读取超时，准备重试");
            return await ContinueWithDelay(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException error) // when stream reader cancel/timeout occurred 
        {
            // 同上：取消时 cancelToken 注册的 stream.Close 也会抛这个。
            if (cancelToken.IsCancellationRequested) throw;
            _logger?.LogError(error, $"分片 {Chunk.Id} 连接被关闭，准备重试");
            return await ContinueWithDelay(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        // 🚨 2026-12-04（T17）：**顺序不能反**。
        catch (Exception error) when (error.IsMomentumError() && Chunk.CanTryAgainOnFailover())
        {
            _logger?.LogError(error, $"分片 {Chunk.Id} 下载出错，准备重试");

            // 🚨🚨 2026-11-14 「失败永不判死」的熔断：连续若干轮一个字节都没下动就收手。
            // 被 CDN 限速到 0 的连接会永远在「失败 → 退避 → 重连 → 再失败」里打转，
            int stallRounds = _configuration.StalledChunkRounds;
            if (stallRounds > 0)
            {
                int rounds = Chunk.MarkNoProgress();
                if (rounds >= stallRounds)
                {
                    int cooldown = _configuration.StalledChunkCooldownSeconds;
                    Chunk.MarkCooldown(cooldown);
                    // 计数当场清零：冷却结束重试时重新给满一整窗机会，
                    // 否则它带着 30 回来，第一次失败就又是 31 → 立刻再熔断，永远循环。
                    Chunk.TouchProgress();
                    _logger?.LogWarning(
                        $"分片 {Chunk.Id} 连续 {rounds} 轮没有任何进展"
                        + $"（已下 {Chunk.Position}/{Chunk.Length}），"
                        + $"让出连接 {cooldown} 秒，其它分片继续；"
                        + "到点自动重试，续传点已保留，不会重下。");
                    return Chunk;
                }
            }

            return await ContinueWithDelay(downloadRequest, pause, cancelToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Can't handle this exception
            _logger?.LogCritical(error, $"分片 {Chunk.Id} 发生致命错误");
            throw;
        }
        finally
        {
            _logger?.LogDebug($"分片 {Chunk.Id} 下载方法退出");

            // 🚨 2026-12-04（优化）：退订配置变更。
            try { _configuration.PropertyChanged -= ConfigurationPropertyChanged; } catch { }

            await Task.Yield();
        }
    }

    private async Task<Chunk> ContinueWithDelay(Request request, PauseToken pause, CancellationToken cancelToken)
    {
        _logger?.LogDebug($"分片 {Chunk.Id} 进入退避重试");
        await request.ThrowIfIsNotSupportDownloadInRange().ConfigureAwait(false);

        // 🚨 重试间隔必须是指数退避，不能直接等 Chunk.Timeout（2026-10-24 实测）。
        // 一旦 CDN 限流（迅雷 32 并发时大面积返回 HTTP 503），每个失败分片都要
        int attempt = Chunk.FailoverCount;
        if (attempt < 0) attempt = 0;
        if (attempt > 10) attempt = 10;

        long delay = _configuration.RetryBaseDelayMs;
        for (int i = 0; i < attempt; i++)
        {
            delay *= 2;
            if (delay >= _configuration.RetryMaxDelayMs)
            {
                delay = _configuration.RetryMaxDelayMs;
                break;
            }
        }
        if (delay > _configuration.RetryMaxDelayMs)
            delay = _configuration.RetryMaxDelayMs;

        // 退避期间仍然响应取消，避免卡在等待里退不出去
        await Task.Delay((int)delay, cancelToken).ConfigureAwait(false);

        // 读超时继续放大，减少「正常但慢」的连接被误判为超时
        Chunk.Timeout += _timeoutIncrement;
        // re-request and continue downloading
        return await Download(request, pause, cancelToken).ConfigureAwait(false);
    }

    private async Task DownloadChunk(Request downloadRequest, PauseToken pauseToken, CancellationToken cancelToken)
    {
        cancelToken.ThrowIfCancellationRequested();
        _logger?.LogDebug($"开始下载分片 {Chunk.Id}");
        if (Chunk.IsDownloadCompleted() == false)
        {
            // 取流走 IChunkTransport：默认 SChannel（HttpWebRequest），
            // UC 换成 OpenSSL —— 它的 CDN 会按 TLS ClientHello 指纹拒绝 SChannel。
            ChunkRequest chunkRequest = BuildChunkRequest(downloadRequest);
            using (ChunkResponse response = await _transport.OpenAsync(chunkRequest, cancelToken).ConfigureAwait(false))
            {
                // 🚨 2026-11-22 用户诉求「换链要无形」：
                // 签名过期时不要让整个任务失败、更不要重建服务实例（那会把速度曲线
                if (response.StatusCode == 401 || response.StatusCode == 403 || response.StatusCode == 412)
                {
                    string fresh = await _configuration.TryRefreshLinkAsync(cancelToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(fresh) && downloadRequest.Redirect(fresh))
                    {
                        throw new LinkRefreshedException(
                            $"分片 {Chunk.Id} 收到 {response.StatusCode}，已换新直链原地重试", response.StatusCode);
                    }
                }

                // 🚨 2026-11-22：502/503/504 也走换链。
                // ⚠️ 与 401/403 的关键差别：这里**记一轮无进展**。
                if (response.StatusCode == 502 || response.StatusCode == 503 || response.StatusCode == 504)
                {
                    string fresh = await _configuration.TryRefreshLinkAsync(cancelToken)
                        .ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(fresh) && downloadRequest.Redirect(fresh))
                    {
                        Chunk.MarkNoProgress();
                        throw new LinkRefreshedException(
                            $"分片 {Chunk.Id} 收到 {response.StatusCode}，已换新直链重试", response.StatusCode);
                    }
                }

                if (response.StatusCode == 200 || response.StatusCode == 206 ||
                    response.StatusCode == 201 || response.StatusCode == 202 ||
                    response.StatusCode == 205)
                {
                    ChunkGuardResult guard = _validator.GuardChunk(chunkRequest, response);
                    if (guard == ChunkGuardResult.ResourceChanged)
                    {
                        // 🚨🚨 2026-11-07 修「大文件下到 90% 因为一次偶发 200 全部作废」：
                        // ClearResumeAsync()，任务失败 + 续传文件一并删除。
                        GeZi.Core.Support.RangeDowngradeGate gate = _configuration.RangeDowngrade;
                        if (gate != null)
                        {
                            bool exceeded = gate.Observe(
                                Environment.TickCount,
                                _configuration.RangeDowngradeTolerance,
                                _configuration.RangeDowngradeWindowMs);
                            if (!exceeded)
                            {
                                throw new RangeIgnoredException(
                                    $"分片 {Chunk.Id} 请求区间但服务端回了 200（第 {gate.Count} 次，在容忍范围内）",
                                    gate.Count);
                            }
                        }

                        throw new FatalChunkException(
                            $"资源在下载期间发生变化（分片 {Chunk.Id} 请求区间，服务端回了 200 而非 206）。" +
                            "为避免产出损坏文件，本次下载作废。");
                    }

                    if (guard == ChunkGuardResult.StartMismatch)
                    {
                        throw new FatalChunkException(
                            $"服务端返回的区间起点不符（分片 {Chunk.Id} 请求 {chunkRequest.Start}，" +
                            $"服务端 {response.ContentRangeStart}）。为避免写错位，本次下载作废。");
                    }

                    _logger?.LogDebug($"分片 {Chunk.Id} 已连接：HTTP {response.StatusCode}，通道 {_transport.Name}");
                    if (response.Stream != null)
                    {
                        // 走全局限速：所有分片共享一个令牌桶，而不是每片均分的固定额度。
                        using (_sourceStream = new ThrottledStream(response.Stream,
                            _configuration.MaximumSpeedPerChunk, GlobalRateLimiter.Instance))
                        {
                            await ReadStream(_sourceStream, pauseToken, cancelToken).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    throw new WebException($"Download response status of the chunk {Chunk.Id} was {response.StatusCode}");
                }
            }
        }
    }

    /// <summary>把 bezzad 的 Request + 当前分片状态翻译成一次取流请求。</summary>
    /// <summary>给这个分片挑一条直链。 按分片起点取模而不是按 Id 哈希：同一条直链拿到的始终是同一批分片， 断点续传时「哪个分片属于哪条链」不会变，重连后行为可复现。</summary>
    private string PickChunkUrl(string primary, out int linkIndex)
    {
        linkIndex = 0;
        IList<string> alts = _configuration.AlternateUrls;
        if (alts == null || alts.Count < 2) return primary;

        int idx = (int)(Chunk.Start % alts.Count);
        if (idx < 0) idx = 0;
        string picked = alts[idx];
        if (string.IsNullOrEmpty(picked)) return primary;
        // 索引与 AlternateUrls 的下标对齐，供分链速度统计区分「这是第几条链」。
        linkIndex = idx;
        return picked;
    }

    private ChunkRequest BuildChunkRequest(Request downloadRequest)
    {
        var chunkRequest = new ChunkRequest();
        int linkIndex;
        chunkRequest.Url = PickChunkUrl(downloadRequest.Address.AbsoluteUri, out linkIndex);
        _linkIndex = linkIndex;
        // 多链时按链分池：同域名也能各走各的 TCP 连接，否则三条链挤一个池等于没分流。
        if (linkIndex > 0)
            chunkRequest.PoolKey = chunkRequest.Host + "#" + (linkIndex + 1);

        var startOffset = Chunk.Start + Chunk.Position;
        chunkRequest.Start = startOffset;

        // 与原 SetRequestRange 一致：只有「多片 / 已读了一部分 / 显式指定区间」才限制上界
        bool limitRange = Chunk.End > 0 &&
            (_configuration.ChunkCount > 1 || Chunk.Position > 0 || _configuration.RangeDownload);
        if (limitRange && startOffset < Chunk.End)
            chunkRequest.End = Chunk.End;
        else
            chunkRequest.End = -1;

        chunkRequest.TimeoutMs = _configuration.RequestConfiguration != null
            ? _configuration.RequestConfiguration.Timeout
            : 30000;

        RequestConfiguration cfg = downloadRequest.Configuration;
        if (cfg != null)
        {
            chunkRequest.UserAgent = cfg.UserAgent;
            chunkRequest.Referer = cfg.Referer;

            if (cfg.Headers != null)
            {
                chunkRequest.Cookie = cfg.Headers["Cookie"];
                chunkRequest.Origin = cfg.Headers["Origin"];
                chunkRequest.IfRange = cfg.Headers["If-Range"];

                var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string key in cfg.Headers.AllKeys)
                {
                    if (string.IsNullOrEmpty(key)) continue;
                    if (string.Equals(key, "Cookie", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "Origin", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "If-Range", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                    extra[key] = cfg.Headers[key];
                }
                if (extra.Count > 0) chunkRequest.ExtraHeaders = extra;
            }
        }

        // 探测阶段捕获的强 ETag / Last-Modified 在这里补上 If-Range；
        // 调用方显式指定过 Headers["If-Range"] 时 Guard 不会覆盖。
        _validator.Guard(chunkRequest, _validatorValue);

        return chunkRequest;
    }

    internal async Task ReadStream(Stream stream, PauseToken pauseToken, CancellationToken cancelToken)
    {
        int readSize = 1;
        CancellationToken? innerToken = null;

        // 🚨🚨 2026-11-05 改：慢阈值 = max(绝对下限, 动态相对阈值)。
        int lowestSpeedSeconds = _configuration.LowestSpeedLimitSeconds;
        bool speedWatchEnabled = _configuration.MaxSpeedReconnects > 0;
        long speedWindowStartTicks = DateTime.UtcNow.Ticks;
        long speedWindowBytes = 0;

        // 2026-12-20：读缓冲提到循环外并走池。原来在 while 里每读一次就 new 一块 64KB，
        // 2048 条连接时每秒几万次大对象分配，GC 是「开高线程就卡」的头号原因。
        byte[] readBuffer = GeZi.Core.Support.ByteArrayPool.Rent(_configuration.BufferBlockSize);

        try
        {
            // close stream on cancellation because, it's not work on .Net Framework
            using var _ = cancelToken.Register(stream.Close);
            while (readSize > 0 && Chunk.CanWrite)
            {
                cancelToken.ThrowIfCancellationRequested();
                await pauseToken.WaitWhilePausedAsync().ConfigureAwait(false);

                // 🚨🚨 2026-11-05 新增：检查「外部请求换连接」。
                // 否则一条被 CDN 稳定限速的连接会无限重连，把带宽全花在握手。
                bool forcedReconnect = Chunk.TakeForcedReconnect();
                if (Chunk.TakeExternalReconnectRequest())
                {
                    // 🚨 2026-11-22：这条路径原来只查「每片重连次数」，没查整体限速与全局限速闸门 ——
                    // 慢检测分支（下面那段）早就有这两道闸，这里口径必须一致。
                    if (Chunk.SpeedReconnectCount < _configuration.MaxSpeedReconnects
                        && (forcedReconnect
                            || (!_configuration.SuppressSlowReconnect && SpeedReconnectGovernor.TryAcquire())))
                    {
                        Chunk.SpeedReconnectCount++;
                        _logger?.LogWarning(
                            $"分片 {Chunk.Id} 被判定为掉队连接，主动换连接（第 {Chunk.SpeedReconnectCount}/"
                            + $"{_configuration.MaxSpeedReconnects} 次），已下 {Chunk.Position}/{Chunk.Length}");
                        stream.Close();
                        throw new SlowReconnectException(
                            $"chunk {Chunk.Id} preempted by external watchdog (peer-relative slow)",
                            0);
                    }
                    // 额度用尽：忽略这次请求，让这条连接继续慢慢啃。
                    // 剩余区间会由 PreemptRound 的**切片**分支摊给别的 worker。
                }
                byte[] buffer = readBuffer;
                using var innerCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
                innerToken = innerCts.Token;
                innerCts.CancelAfter(Chunk.Timeout);
                using (innerToken.Value.Register(stream.Close))
                {
                    // if innerToken timeout occurs, close the stream just during the reading stream
                    readSize = await stream.ReadAsync(buffer, 0, buffer.Length, innerToken.Value).ConfigureAwait(false);
                }

                readSize = (int)Math.Min(Chunk.EmptyLength, readSize);
                if (readSize > 0)
                {
                    await _storage.WriteAsync(Chunk.Start + Chunk.Position - _configuration.RangeLow, buffer, readSize).ConfigureAwait(false);
                    Chunk.Position += readSize;
                    // 分链速度统计：这笔字节记在本分片所属的那条直链上（null = 没开统计）。
                    _configuration.LinkCounter?.Add(_linkIndex, readSize);

                    // 🚨 2026-11-08：分片可能在写期间被抢占/末段补片切分（End 缩小）。
                    long clampLen = Chunk.Length;
                    if (Chunk.Position > clampLen)
                        Chunk.Position = clampLen;

                    // 2026-11-14：这一轮真的读进数据了，把「连续零进展」熔断计数清零
                    Chunk.TouchProgress();

                    // 🚨 2026-11-21：不再每次进度都复制一份字节数组。
                    OnDownloadProgressChanged(new DownloadProgressChangedEventArgs(Chunk.Id) {
                        TotalBytesToReceive = Chunk.Length,
                        ReceivedBytesSize = Chunk.Position,
                        ProgressedByteSize = readSize,
                        ReceivedBytes = null
                    });

                    if (speedWatchEnabled)
                    {
                        speedWindowBytes += readSize;
                        long nowTicks = DateTime.UtcNow.Ticks;
                        long elapsedMs = (nowTicks - speedWindowStartTicks) / TimeSpan.TicksPerMillisecond;
                        if (elapsedMs >= lowestSpeedSeconds * 1000L)
                        {
                            double bps = speedWindowBytes * 1000.0 / elapsedMs;
                            // 🚨🚨 2026-11-07 重做（用户实测日志坐实）：旧逻辑会自伤。
                            long dynamicFloor = _configuration.DynamicSlowThresholdBps;
                            long absoluteFloor = _configuration.LowestSpeedLimit;
                            // 判慢线计算已抽成纯函数（GeZi.Core.Support.SlowWatchdog），
                            long lowestSpeed = GeZi.Core.Support.SlowWatchdog.EffectiveFloor(
                                dynamicFloor, absoluteFloor, _configuration.SlowDeathFloorBps);
                            // 🚨 判据必须按「时间」而不是「字节数」：
                            // 🚨🚨 2026-11-08 修「收尾卡死、必须暂停再恢复才动」：
                            bool worthReconnect = GeZi.Core.Support.SlowWatchdog.ShouldReconnect(
                                bps, Chunk.EmptyLength,
                                _configuration.EndgameNow
                                    ? GeZi.Core.Support.SlowWatchdog.EndgameReconnectCostMs
                                    : GeZi.Core.Support.SlowWatchdog.ReconnectCostMs);
                            // R-4（2026-12-10）：0 B/s 不再「一个窗口就换」。
                            //   限速期实测：唯一下载中的分片被判 0 B/s → 换连接 → 还是 0 B/s → 再换，
                            //   在飞数越换越少。要求连续 2 个窗口（约 6 秒）都没字节才换，
                            //   真正的死连接 6 秒也足够触发；慢启动首包延迟不再被误换。
                            if (bps <= 0)
                            {
                                Chunk.ZeroSpeedWindows++;
                                if (Chunk.ZeroSpeedWindows < 2) worthReconnect = false;
                            }
                            else
                            {
                                Chunk.ZeroSpeedWindows = 0;
                            }
                            // 🚨 2026-11-21：整体限速时**不因慢而重连**。
                            // 🚨 2026-11-22：头片（覆盖当前已刷盘位置的那一片）是顺序写流水线的咽喉。
                            bool isHeadChunk = false;
                            try
                            {
                                long flushed = _storage != null ? _storage.Length : 0;
                                isHeadChunk = flushed >= Chunk.Start && flushed < Chunk.End;
                            }
                            catch
                            {
                                isHeadChunk = false;
                            }

                            if (bps < lowestSpeed && worthReconnect &&
                                Chunk.SpeedReconnectCount < _configuration.MaxSpeedReconnects &&
                                (isHeadChunk || (!_configuration.SuppressSlowReconnect && SpeedReconnectGovernor.TryAcquire())))
                            {
                                Chunk.SpeedReconnectCount++;
                                _logger?.LogWarning(
                                    $"分片 {Chunk.Id} 速度 {bps:F0} B/s 低于下限 {lowestSpeed} B/s，" +
                                    $"主动断开重连（第 {Chunk.SpeedReconnectCount}/{_configuration.MaxSpeedReconnects} 次），" +
                                    $"已下 {Chunk.Position}/{Chunk.Length}，剩余 {Chunk.EmptyLength}");
                                // 🚨🚨 2026-11-05 改：抛**专用异常**，不再抛 TaskCanceledException。
                                stream.Close();
                                throw new SlowReconnectException(
                                    $"分片 {Chunk.Id} 读取速度过慢（{bps:F0} B/s），已重新连接",
                                    bps);
                            }

                            // 无论判不判慢，都开新窗口继续观察
                            speedWindowStartTicks = nowTicks;
                            speedWindowBytes = 0;
                        }
                    }
                }
            }
        }
        catch (ObjectDisposedException exp) // When closing stream manually, ObjectDisposedException will be thrown
        {
            _logger?.LogError(exp, $"分片 {Chunk.Id} 的连接被服务端关闭或强制取消");
            cancelToken.ThrowIfCancellationRequested();
            if (innerToken?.IsCancellationRequested == true)
            {
                _logger?.LogError(exp, $"分片 {Chunk.Id} 读取超时");
                throw new TaskCanceledException($"分片 {Chunk.Id} 读取超时", exp);
            }

            throw; // throw origin stack trace of exception 
        }
        finally
        {
            GeZi.Core.Support.ByteArrayPool.Return(readBuffer);
        }

        // 🚨🚨 2026-11-14 修「结尾卡 99%」兜底：
        // 连接但没抛异常（短读）。必须转成可重试异常让 Download() 重连续传，
        if (!Chunk.IsDownloadCompleted())
            throw new IOException(
                $"连接已关闭（分片 {Chunk.Id} 读到 EOF 但未下满，已下 {Chunk.Position}/{Chunk.Length} 字节）");

        _logger?.LogDebug($"分片 {Chunk.Id} 数据流读取完成");
    }

    private void OnDownloadProgressChanged(DownloadProgressChangedEventArgs e)
    {
        DownloadProgressChanged?.Invoke(this, e);
    }
}
