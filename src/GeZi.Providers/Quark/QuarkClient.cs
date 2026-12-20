// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Core.Api;
using GeZi.Providers.Uc;
using GeZi.Providers.Shared;

namespace GeZi.Providers.Quark
{
    /// <summary>夸克网页端公开接口客户端，等价于原 Python 核心里 QuarkClient 类的移植。</summary>
    public partial class QuarkClient : IDisposable
    {
        private readonly QuarkSession _session;
        private string _accountSig;

        // 🚨 2026-12-04（优化）：Random 在 .NET Framework 里**不是线程安全的**。
        [ThreadStatic] private static Random _rng;

        private static Random Rng
        {
            get
            {
                Random r = _rng;
                if (r == null)
                {
                    r = new Random(Guid.NewGuid().GetHashCode());
                    _rng = r;
                }
                return r;
            }
        }

        /// <summary>这个客户端服务的网盘。 夸克与 UC **是同一套 ucpro 后端**（接口路径、返回结构、错误码全部一致）， 差别只有三处：域名、pr 参数、以及 UA/Referer/Origin 请求头。</summary>
        public PanKind Kind { get { return _kind; } }

        private readonly PanKind _kind;

        /// <summary>API 根地址：夸克 drive-pc.quark.cn，UC pc-api.uc.cn。</summary>
        private readonly string _apiBase;

        /// <summary>ucpro 协议的 pr 参数：夸克 ucpro，UC UCBrowser。</summary>
        private readonly string _pr;

        /// <summary>账号信息地址：夸克 pan.quark.cn/account/info，UC drive.uc.cn/account/info。</summary>
        private readonly string _accountUrl;

        public QuarkClient(string cookie)
            : this(cookie, PanKind.Quark)
        {
        }

        public QuarkClient(string cookie, PanKind kind)
        {
            _kind = kind;
            bool uc = kind == PanKind.Uc;
            _apiBase = uc ? UcConstants.ApiBase : QuarkConstants.ApiBase;
            _pr = uc ? UcConstants.Pr : "ucpro";
            _accountUrl = uc ? UcConstants.AccountInfoUrl : QuarkConstants.AccountUrl;
            // 会话层按 Kind 注入对应的 UA / Referer / Origin / Sec-Fetch-Site，
            // 同时保留原有的节流与退避重试（两条网盘共用同一份底座）。
            _session = new QuarkSession(cookie, DecompressionMethods.None, kind);
        }

        // ---------------- Cookie ----------------

        /// <summary>实时汇总的 Cookie 串（含服务端 Set-Cookie 更新后的最新值）。</summary>
        public string CookieStr => _session.BuildCookieString();

        /// <summary>最近一次 / 的统一结论。</summary>
        public PanLoginState LoginState { get; private set; } = PanLoginState.Unknown("尚未校验登录态");

        /// <summary>这个实例是否带着登录态。</summary>
        public bool HasLoginCredential
        {
            get
            {
                var parsed = QuarkSession.ParseCookies(CookieStr);
                string v;
                if (parsed.TryGetValue(UcConstants.CookiePus, out v) && !string.IsNullOrEmpty(v))
                    return true;
                if (parsed.TryGetValue(UcConstants.CookiePuus, out v) && !string.IsNullOrEmpty(v))
                    return true;
                return false;
            }
        }

        /// <summary>转存/列目录/删除前的统一挡板：游客实例直接给出明确错误，不发注定 401 的请求。</summary>
        /// <summary>诊断日志出口（宿主在启动时接到详细日志）。</summary>
        public static Action<string> Diag;

        private void RequireLogin(string operation)
        {
            PanLoginGuard.RequireLogin(_kind, HasLoginCredential, operation);
        }

        /// <summary>取链接口的查询参数：以 里的客户端档案为底 （pr / fr / sys / ve），再叠加本入口的差异化参数（entry / fr 变体 / uc_param_str）。</summary>
        private IDictionary<string, string> DownloadQuery(params string[] extra)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in PanClientProfile.For(_kind).Query)
                d[kv.Key] = kv.Value;
            for (int i = 0; i + 1 < extra.Length; i += 2)
            {
                if (extra[i + 1] == null) d.Remove(extra[i]);
                else d[extra[i]] = extra[i + 1];
            }
            return d;
        }

        // ---------------- 底层请求 ----------------

        private Timer _keepAliveTimer;
        private readonly object _keepAliveLock = new object();

        /// <summary>上次尝试续期 __puus 的时刻（UTC），用于按 90 分钟节流。</summary>
        private DateTime _lastPuusRefreshAt = DateTime.MinValue;

        /// <summary>续期互斥闸门：同一时刻只允许一个 /1/clouddrive/config 在飞。</summary>
        private readonly SemaphoreSlim _puusRefreshGate = new SemaphoreSlim(1, 1);

        /// <summary>最近一次续期是否成功。等闸门的调用方直接复用它，不再单独发请求。</summary>
        private volatile bool _lastPuusRefreshOk;

        /// <summary>对外请求入口：在底层请求之上增加了 401/412 鉴权重试与重新校验。</summary>
        private async Task<object> RequestAsync(HttpMethod method, string url,
            IDictionary<string, string> query = null, object body = null, int timeoutSeconds = 30,
            CancellationToken cancel = default(CancellationToken))
        {
            int authRetry = 0;
            const int maxAuthRetry = 1;
            while (true)
            {
                try
                {
                    return await RequestCoreAsync(method, url, query, body, timeoutSeconds, cancel)
                        .ConfigureAwait(false);
                }
                catch (QuarkApiException ex) when (
                    (ex.HttpStatus == 401 || ex.HttpStatus == 412) && authRetry < maxAuthRetry)
                {
                    authRetry++;
                    // 鉴权退避：2–4 秒，避免紧接重试撞上风控窗口
                    await Task.Delay(2000 + Rng.Next(0, 2000)).ConfigureAwait(false);

                    // 401/412 最常见的真实原因是 __puus 到期（约 3 小时）。
                    await RefreshPuusAsync().ConfigureAwait(false);

                    bool stillValid = await QuickValidateAsync().ConfigureAwait(false);
                    if (!stillValid)
                    {
                        throw new QuarkApiException(
                            ex.HttpStatus == 401
                                ? "登录态已失效(401)，请重新登录"
                                : "请求被拦截(412)，登录态可能已失效，请重新登录",
                            ex.Code, ex.Status) { HttpStatus = ex.HttpStatus };
                    }
                    // Cookie 仍有效，重试原请求
                    continue;
                }
            }
        }

        /// <summary>这条请求是否必须走自建 OpenSSL 通道。</summary>
        /// <remarks>
        /// UC 的 <c>pc-api.uc.cn</c> 前置 ALB 按 TLS ClientHello 指纹过滤：同一份有效 Cookie，
        /// 用 OpenSSL 发 HTTP 200 正常返回，用 .NET 的 SChannel 发则一律被 RST
        /// （表现为「发送请求时出错」）。所以 UC 的 API 全部改走 <see cref="OpenSslTls"/>。
        /// 夸克的 <c>drive-pc.quark.cn</c> 不过滤，保持原生 HttpClient 不动，避免无谓的行为变化。
        /// </remarks>
        private bool NeedsOpenSsl(string url)
        {
            if (_kind != PanKind.Uc || url == null)
                return false;
            // pc-api.uc.cn：全部业务接口；drive.uc.cn：只有 account/info 走这里。
            // 两个域都是同一套前置 ALB，.NET 的 SChannel 握手一律被 RST。
            return url.IndexOf("pc-api.uc.cn", StringComparison.OrdinalIgnoreCase) >= 0
                || url.IndexOf("drive.uc.cn", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>走自建 OpenSSL 通道发一个 API 请求，并把 Set-Cookie 合并回会话。</summary>
        private async Task<object> RequestViaOpenSslAsync(HttpMethod method, string url,
            object body, int timeoutSeconds, CancellationToken cancel)
        {
            Uri uri = new Uri(url);
            var headers = _session.BuildHeadersForKind(url, api: true);
            string json = body != null ? Serialize(body) : null;
            if (json != null)
                headers["Content-Type"] = "application/json;charset=UTF-8";

            OpenSslTls.Response resp;
            try
            {
                // 节流 + 对 5xx/408/429 指数退避，和 HttpClient 通道同一套语义
                resp = await _session.SendWithRetryAsync(
                    ct => Task.Run(() => OpenSslTls.Send(
                        uri.Host, method.Method, uri.PathAndQuery, headers, json,
                        timeoutSeconds * 1000), ct),
                    r => r.StatusCode, 3, cancel).ConfigureAwait(false);
            }
            catch (QuarkApiException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new QuarkApiException("网络请求失败: " + ex.Message);
            }

            // 只合并非空值：UC 在鉴权失败时会下发一串空值 Set-Cookie，
            // 收下它们等于把用户的有效凭证清空（这正是之前 account/info 的老坑）。
            foreach (var c in resp.Cookies)
            {
                if (string.IsNullOrEmpty(c.Key) || string.IsNullOrEmpty(c.Value))
                    continue;
                _session.SetCookie(c.Key, c.Value);
            }

            try
            {
                return Deserialize(resp.Body);
            }
            catch (Exception dex)
            {
                string hint = AuthHint(resp.StatusCode);
                if (hint != null)
                    throw new QuarkApiException(hint, null, null, resp.StatusCode);

                // 🚨🚨 2026-11-01（用户报「UC 网盘无法正常获取文件目录」）：
                // 于是服务端明明返回 200 + code:0（成功），界面却报"加载目录失败"，
                string snippet = resp.Body ?? "";
                if (snippet.Length > 200)
                    snippet = snippet.Substring(0, 200);
                throw new QuarkApiException(
                    "HTTP " + resp.StatusCode + "（响应解析失败: "
                    + dex.GetType().Name + ": " + dex.Message + "）: " + snippet,
                    null, null, resp.StatusCode);
            }
        }

        /// <summary>纯底层请求，不处理鉴权重试。</summary>
        private async Task<object> RequestCoreAsync(HttpMethod method, string url,
            IDictionary<string, string> query = null, object body = null, int timeoutSeconds = 30,
            CancellationToken cancel = default(CancellationToken))
        {
            if (query != null && query.Count > 0)
            {
                var sb = new StringBuilder(url);
                sb.Append(url.IndexOf('?') >= 0 ? '&' : '?');
                bool first = true;
                foreach (var kv in query)
                {
                    if (!first)
                        sb.Append('&');
                    sb.Append(Uri.EscapeDataString(kv.Key)).Append('=')
                      .Append(Uri.EscapeDataString(kv.Value ?? ""));
                    first = false;
                }
                url = sb.ToString();
            }

            // 2026-12-04：调用方的 ct 与内部超时**合流**。
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, cancel))
            {
                var token = linked.Token;
                try
                {
                    // UC 的 API 主机被按 TLS 指纹过滤，只能走 OpenSSL 通道（见 NeedsOpenSsl）
                    if (NeedsOpenSsl(url))
                        return await RequestViaOpenSslAsync(method, url, body, timeoutSeconds,
                            token).ConfigureAwait(false);

                    // 会话层负责：补全标准浏览器请求头、节流、对 5xx/408/429 指数退避重试
                    using (var resp = await _session.SendWithRetryAsync(() =>
                    {
                        var req = new HttpRequestMessage(method, url);
                        // 按 Kind 注入：夸克走原实现（行为完全不变），UC 换 UA/Referer/Origin
                        _session.ApplyHeadersForKind(req, url, api: true);
                        if (body != null)
                        {
                            var json = Serialize(body);
                            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
                        }
                        return req;
                    }, 3, token).ConfigureAwait(false))
                    {
                        string raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        try
                        {
                            return Deserialize(raw);
                        }
                        catch (Exception)
                        {
                            string hint = AuthHint((int)resp.StatusCode);
                            throw new QuarkApiException(
                                hint ?? ("HTTP " + (int)resp.StatusCode + ": " + resp.ReasonPhrase),
                                null, null, (int)resp.StatusCode);
                        }
                    }
                }
                catch (QuarkApiException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    // 🚨 只报路径，不报完整 URL：部分接口把 stoken / pwd_id 放在查询串里，
                    // 否则日志里全是「请求超时(30s)」，看不出其实是上层已经放弃这条。
                    if (cancel.IsCancellationRequested)
                        throw new QuarkApiException("请求已取消（上层超时或终止）: " + SafeUrlPath(url));
                    throw new QuarkApiException("请求超时(" + timeoutSeconds + "s): " + SafeUrlPath(url));
                }
                catch (Exception ex)
                {
                    throw new QuarkApiException("网络请求失败: " + ex.Message);
                }
            }
        }

        /// <summary>只保留 scheme://host/path，丢掉查询串 —— 查询串里可能有 stoken / pwd_id 这类凭据，不能写进日志。</summary>
        private static string SafeUrlPath(string url)
        {
            if (string.IsNullOrEmpty(url))
                return "";
            int q = url.IndexOf('?');
            return q >= 0 ? url.Substring(0, q) : url;
        }

        /// <summary>把鉴权类状态码翻译成用户看得懂的提示，避免笼统报"请求失败"。</summary>
        private static string AuthHint(int code)
        {
            switch (code)
            {
                case 401:
                    return "登录态已失效(401)，请重新登录";
                case 403:
                    return "访问被拒绝(403)，可能是登录态失效或该操作需要更高权限";
                case 412:
                    return "请求被拦截(412)，请稍后重试；若持续出现请重新登录";
                case 429:
                    return "请求过于频繁(429)，已自动退避，请稍后再试";
                default:
                    return null;
            }
        }

        private static object Check(object res, string what = "接口")
        {
            var d = AsDict(res);
            if (d != null)
            {
                if (AsLong(Get(d, "status")) == 200 && AsLong(Get(d, "code")) == 0)
                    return res;
                string msg = AsString(Get(d, "message"));
                if (string.IsNullOrEmpty(msg))
                    msg = Serialize(res);
                if (msg.Length > 200)
                    msg = msg.Substring(0, 200);
                object code = Get(d, "code");
                object status = Get(d, "status");
                // 需要提取码是正常业务分支，不是故障：让上层能提示用户填码，
                // 而不是把它记成「解析失败」让人以为链接坏了。
                if (AsLong(code) == QuarkErrorCode.PasscodeRequired
                    || msg.IndexOf("提取码", StringComparison.Ordinal) >= 0)
                {
                    var data = AsDict(Get(d, "data"));
                    string title = AsString(Get(data, "title"));
                    throw new PasscodeRequiredException(
                        "该分享需要提取码", title, code, status);
                }
                if (msg.Contains("user NOT real name"))
                    throw new QuarkApiException("账号未实名无法分享，请前往夸克官方进行实名", code, status);
                if (IsCapacityMessage(msg) || IsCapacityCode(code))
                    throw new QuarkApiException("网盘容量不足，无法完成转存（请清理网盘空间或减少选择文件）", code, status);
                throw new QuarkApiException("[" + what + "] " + msg, code, status);
            }
            throw new QuarkApiException("[" + what + "] 接口返回异常");
        }

        /// <summary>判断一条接口消息是否为「网盘容量不足」。</summary>
        public static bool IsCapacityMessage(string msg)
        {
            if (string.IsNullOrEmpty(msg))
                return false;
            string m = msg.ToLowerInvariant();
            return msg.Contains("容量")
                || m.Contains("capacity")
                || m.Contains("storage is full")
                || m.Contains("not enough space")
                || m.Contains("space limit");
        }

        /// <summary>夸克转存相关的容量不足业务码。</summary>
        private static bool IsCapacityCode(object code)
        {
            long c = AsLong(code);
            // 一律引用常量类，别在这里写裸数字（见 QuarkErrorCode 的说明）：
            return c == QuarkErrorCode.ShareSaveCapacityInsufficient
                || c == QuarkErrorCode.ShareSaveCapacityInsufficientAlt
                || c == QuarkErrorCode.CapacityInsufficient;
        }

        // ---------------- 账号 ----------------

        /// <summary>账号头像 URL。**探测**出来的（见 ），取不到为 null。</summary>
        public string AvatarUrl { get; private set; }

        /// <summary>外部（OpenSSL 桥）拿到头像地址后回填。</summary>
        /// <remarks>
        /// `account/info` 挂在 `pan.quark.cn`，**.NET 连不上**（WAF 按
        /// ClientHello 指纹过滤），所以 <see cref="ValidateAsync"/> 永远走不到解析分支，
        /// 头像只能由 OpenSSL 桥取回后从外部塞进来。
        /// </remarks>
        public void SetAvatarUrl(string url)
        {
            if (!string.IsNullOrEmpty(url)) AvatarUrl = url;
        }

        /// <summary>从 account/info 的返回里挑头像地址。</summary>
        /// <remarks>
        /// ⚠️ 夸克没有公开这个字段名 —— 实测（用真实账号请求 `account/info`）
        /// 字段叫 **`avatarUri`**，形如 `http://image.quark.cn/o/uop/...`。
        /// 这里仍保留多候选 + 兜底扫描，因为字段名可能随端/版本变化。
        /// 全都拿不到就返回 null —— 界面回退到"昵称首字"头像。
        /// </remarks>
        private static string PickAvatarUrl(Dictionary<string, object> data)
        {
            if (data == null) return null;

            string[] keys =
            {
                // 实测字段名（放第一位，命中就不用再扫）
                "avatarUri", "avatar_uri",
                "avatar", "avatar_url", "avatarUrl", "avatarurl",
                "headimg", "head_img", "headimgurl", "head_url", "headimg_url",
                "pic", "pic_url", "picurl", "icon", "icon_url",
                "user_avatar", "user_icon", "portrait", "photo", "photo_url",
                "figureurl", "figure_url",
            };
            foreach (var k in keys)
            {
                string v = AsString(Get(data, k));
                if (IsHttpUrl(v)) return v;
            }

            // 兜底：字段名可能不在候选表里 —— 扫一遍所有字符串值，
            // 挑"是 http 链接、且路径里带 avatar/head/pic"的那个。
            foreach (var kv in data)
            {
                string v = kv.Value as string;
                if (!IsHttpUrl(v)) continue;
                if (v.IndexOf("avatar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    v.IndexOf("head", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    v.IndexOf("portrait", StringComparison.OrdinalIgnoreCase) >= 0)
                    return v;
            }
            return null;
        }

        private static bool IsHttpUrl(string s)
        {
            return !string.IsNullOrEmpty(s) &&
                   (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    s.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        }

        public async Task<(bool ok, string nick)> ValidateAsync()
        {
            LoginState = PanLoginState.Unknown("正在校验登录态");

            // 第一轮：直接用当前 Cookie 问账号信息
            var first = await TryAccountInfoAsync().ConfigureAwait(false);
            if (first != null)
            {
                LoginState = PanLoginState.Ok(first);
                return (true, first);
            }

            // 第二轮：账号信息失败很可能是 __puus 到期 —— 先尝试静默刷新再问一次。
            if (await RefreshPuusAsync().ConfigureAwait(false))
            {
                var second = await TryAccountInfoAsync().ConfigureAwait(false);
                if (second != null)
                {
                    LoginState = PanLoginState.Ok(second);
                    return (true, second);
                }
            }

            try
            {
                await ListDirAsync("0", 1).ConfigureAwait(false);
                LoginState = PanLoginState.Ok("已登录用户");
                return (true, "已登录用户");
            }
            catch (QuarkApiException ex)
            {
                // 只有这里能拿到结构化证据（HTTP 401 / 业务码）；网络/风控会落到
                // Unknown/NetworkUnreachable，而不是"登录已失效"。
                LoginState = PanLoginClassifier.FromQuarkException(ex);
                return (false, ex.Message);
            }
            catch (Exception ex)
            {
                LoginState = PanLoginClassifier.FromQuarkException(ex);
                throw;
            }
        }

        /// <summary>问一次 account/info，成功返回昵称（可能为 null 表示"已登录但没昵称"）， 失败返回 null。</summary>
        private async Task<string> TryAccountInfoAsync()
        {
            try
            {
                var res = await RequestAsync(HttpMethod.Get, _accountUrl,
                    new Dictionary<string, string> { { "fr", "pc" }, { "platform", "pc" } });
                var data = AsDict(Get(AsDict(res), "data"));
                if (data == null || data.Count == 0)
                    return null;      // UC 未登录时返回 {"data":{}}，不能当成成功
                string nick = AsString(Get(data, "nickname")) ?? "已登录用户";
                string sig = AsStringOrNumber(Get(data, "id"))
                    ?? AsStringOrNumber(Get(data, "account_id"))
                    ?? AsStringOrNumber(Get(data, "uid"))
                    ?? AsStringOrNumber(Get(data, "user_id"))
                    ?? nick;
                if (!string.IsNullOrEmpty(sig))
                    _accountSig = sig;
                var av = PickAvatarUrl(data);
                if (!string.IsNullOrEmpty(av)) AvatarUrl = av;
                return nick;
            }
            catch (QuarkApiException) { return null; }
            catch (Exception) { return null; }
        }

        public string AccountSig => _accountSig ?? "";

        // ---------------- 容量 ----------------

        public async Task<(long total, long used)> GetCapacityAsync()
        {
            try
            {
                RequireLogin("查询网盘容量");
                var res = await RequestAsync(HttpMethod.Get, _apiBase + "/1/clouddrive/member",
                    new Dictionary<string, string> { { "pr", _pr }, { "fr", "pc" } });
                Check(res, "查询网盘容量");
                var data = AsDict(Get(AsDict(res), "data"));
                long total = Pick(data, "total_capacity", "secret_total_capacity", "total");
                long used = Pick(data, "use_capacity", "secret_use_capacity", "used_capacity", "used");
                if (total > 0)
                    return (total, used);
            }
            catch (Exception) { /* 容量只用于界面展示：接口异常 / 字段缺失一律回退成 (0,0)（界面显示「未知」），不影响登录与下载。 */ }
            return (0, 0);
        }

        private static long Pick(Dictionary<string, object> data, params string[] keys)
        {
            if (data == null)
                return 0;
            foreach (var k in keys)
            {
                var n = AsLong(Get(data, k));
                if (n > 0)
                    return n;
            }
            return 0;
        }

        // ---------------- 分享 ----------------

        public async Task<string> GetStokenAsync(string pwdId, string passcode = "",
            CancellationToken cancel = default(CancellationToken))
        {
            var res = await RequestAsync(HttpMethod.Post, _apiBase + "/1/clouddrive/share/sharepage/token",
                new Dictionary<string, string> { { "pr", _pr }, { "fr", "pc" } },
                new { pwd_id = pwdId, passcode = passcode }, cancel: cancel);
            Check(res, "获取分享凭证");
            return AsString(Get(AsDict(Get(AsDict(res), "data")), "stoken")) ?? "";
        }

        public async Task<List<QuarkFileEntry>> ShareDetailAsync(string pwdId, string stoken, string pdirFid,
            CancellationToken cancel = default(CancellationToken))
        {
            var merged = new List<QuarkFileEntry>();
            int page = 1;
            while (page <= 200)
            {
                var query = new Dictionary<string, string>
                {
                    { "pr", _pr }, { "fr", "pc" },
                    { "pwd_id", pwdId }, { "stoken", stoken }, { "pdir_fid", pdirFid },
                    { "force", "0" }, { "_page", page.ToString() }, { "_size", "50" },
                    { "_fetch_banner", "0" }, { "_fetch_share", "0" }, { "_fetch_total", "1" },
                    { "_sort", "file_type:asc,updated_at:desc" },
                    { "ver", "2" }, { "fetch_share_full_path", "0" },
                };
                var res = await RequestAsync(HttpMethod.Get,
                    _apiBase + "/1/clouddrive/share/sharepage/detail", query, cancel: cancel);
                Check(res, "读取分享列表");
                var dataNode = AsDict(Get(AsDict(res), "data"));
                // T21：Provider 侧一直没有「分享者是谁」的字段，只能靠真机响应确认。
                // 这里只把**第一页的键名**写进详细日志（不写值），一次实机分享就能定字段名。
                if (page == 1 && Diag != null && dataNode != null)
                {
                    try
                    {
                        var keys = new List<string>();
                        foreach (var kv in dataNode) keys.Add(kv.Key);
                        Diag("分享详情 data 键: " + string.Join(",", keys.ToArray()));
                        var shareNode = AsDict(Get(dataNode, "share"));
                        if (shareNode != null)
                        {
                            var sk = new List<string>();
                            foreach (var kv in shareNode) sk.Add(kv.Key);
                            Diag("分享详情 data.share 键: " + string.Join(",", sk.ToArray()));
                        }
                    }
                    catch
                    {
                        // 探测失败绝不能影响取列表
                    }
                }
                var list = AsArray(Get(dataNode, "list"));
                int added = 0;
                if (list != null)
                {
                    foreach (var it in list)
                    {
                        merged.Add(Normalize(it, share: true));
                        added++;
                    }
                }
                long total = AsLong(Get(AsDict(Get(AsDict(res), "metadata")), "_total"));
                if (added == 0 || (total > 0 && merged.Count >= total))
                    break;
                page++;
            }
            return merged;
        }

        /// <summary>目录的**一页**：条目 + 接口那边还有没有下一页。</summary>
        public sealed class DirPage
        {
            public readonly List<QuarkFileEntry> Items = new List<QuarkFileEntry>();
            public bool HasMore;
        }

        /// <summary>一次向接口要多少条。与原循环里写死的 50 一致。</summary>
        private const int DirPageSize = 50;

        /// <summary>取分享目录的**一页**（page 从 1 开始）。</summary>
        public async Task<DirPage> ShareDetailPageAsync(string pwdId, string stoken,
            string pdirFid, int page, CancellationToken cancel = default(CancellationToken))
        {
            var query = new Dictionary<string, string>
            {
                { "pr", _pr }, { "fr", "pc" },
                { "pwd_id", pwdId }, { "stoken", stoken }, { "pdir_fid", pdirFid },
                { "force", "0" }, { "_page", page.ToString() }, { "_size", DirPageSize.ToString() },
                { "_fetch_banner", "0" }, { "_fetch_share", "0" }, { "_fetch_total", "1" },
                { "_sort", "file_type:asc,updated_at:desc" },
                { "ver", "2" }, { "fetch_share_full_path", "0" },
            };
            var res = await RequestAsync(HttpMethod.Get,
                _apiBase + "/1/clouddrive/share/sharepage/detail", query, cancel: cancel);
            Check(res, "读取分享列表");
            var one = new DirPage();
            var list = AsArray(Get(AsDict(Get(AsDict(res), "data")), "list"));
            if (list != null)
            {
                foreach (var it in list)
                    one.Items.Add(Normalize(it, share: true));
            }
            one.HasMore = PageHasMore(AsLong(Get(AsDict(Get(AsDict(res), "metadata")), "_total")),
                page, one.Items.Count);
            return one;
        }

        /// <summary>取自己网盘目录的一页（对应 的第 page 页）。</summary>
        public async Task<DirPage> ListDirPageAsync(string pdirFid, int page)
        {
            RequireLogin("读取网盘目录");
            var query = new Dictionary<string, string>
            {
                { "pr", _pr }, { "fr", "pc" }, { "uc_param_str", "" },
                { "pdir_fid", pdirFid }, { "_page", page.ToString() }, { "_size", DirPageSize.ToString() },
                { "_fetch_total", "1" }, { "_fetch_sub_dirs", "0" },
                { "_sort", "file_type:asc,updated_at:desc" },
                { "_fetch_full_path", "0" }, { "fetch_all_file", "1" },
                { "fetch_risk_file_name", "1" },
            };
            var res = await RequestAsync(HttpMethod.Get,
                _apiBase + "/1/clouddrive/file/sort", query);
            Check(res, "读取网盘列表");
            var one = new DirPage();
            var list = AsArray(Get(AsDict(Get(AsDict(res), "data")), "list"));
            if (list != null)
            {
                foreach (var it in list)
                    one.Items.Add(Normalize(it, share: false));
            }
            one.HasMore = PageHasMore(AsLong(Get(AsDict(Get(AsDict(res), "metadata")), "_total")),
                page, one.Items.Count);
            return one;
        }

        /// <summary>这一页之后还有没有：空页肯定没有；接口给了 _total 就按它判 （已取条数 + 本页条数 是否达到总数）；没给 _total 时退化成"整页取满就当还有"。</summary>
        private static bool PageHasMore(long total, int page, int added)
        {
            if (added <= 0) return false;
            if (total > 0) return (long)(page - 1) * DirPageSize + added < total;
            return added >= DirPageSize;
        }

        public async Task<string> SaveShareAsync(IList<string> fidList, IList<string> tokenList,
            string toPdirFid, string pwdId, string stoken)
        {
            RequireLogin("转存分享文件");
            var query = new Dictionary<string, string>
            {
                { "pr", _pr }, { "fr", "pc" }, { "uc_param_str", "" }, { "app", "clouddrive" },
                { "__dt", Rng.Next(60000, 300001).ToString() },
                { "__t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString() },
            };
            var body = new
            {
                fid_list = fidList,
                fid_token_list = tokenList,
                to_pdir_fid = toPdirFid,
                pwd_id = pwdId,
                stoken = stoken,
                pdir_fid = "0",
                scene = "link",
            };
            var res = await RequestAsync(HttpMethod.Post, _apiBase + "/1/clouddrive/share/sharepage/save", query, body);
            Check(res, "转存");
            string taskId = AsString(Get(AsDict(Get(AsDict(res), "data")), "task_id"));
            if (string.IsNullOrEmpty(taskId))
                throw new QuarkApiException("转存接口未返回任务ID");
            return taskId;
        }

        /// <param name="ct">可选取消令牌。转存确认最长要轮询 300 秒，用户点了「终止入队」 应当能立刻停下，而不是干等完 —— 这个 token 由上层（MainWindow 的入队流程）传入。</param>
        public async Task<object> QueryTaskAsync(string taskId, int timeoutSeconds = 300,
            CancellationToken ct = default(CancellationToken))
        {
            RequireLogin("查询转存任务");
            int retry = 0;
            var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var query = new Dictionary<string, string>
                {
                    { "pr", _pr }, { "fr", "pc" }, { "uc_param_str", "" },
                    { "task_id", taskId }, { "retry_index", retry.ToString() },
                    { "__dt", Rng.Next(60000, 300001).ToString() },
                    { "__t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString() },
                };
                var res = await RequestAsync(HttpMethod.Get, _apiBase + "/1/clouddrive/task", query);
                Check(res, "查询转存任务");
                var data = AsDict(Get(AsDict(res), "data"));
                long status = AsLong(Get(data, "status"));

                // 成功：转存完成（status == 2）
                if (status == QuarkErrorCode.TaskStatusSuccess)
                    return data;

                // 终态失败检测。
                // 转存任务可能因「网盘容量不足」(业务码 32003) 等原因以失败收场，
                long failedCode = AsLong(Get(data, "failed_code"));
                if (failedCode != 0 || status < 0)
                {
                    if (failedCode == QuarkErrorCode.CapacityInsufficient
                        || IsCapacityCode(failedCode)
                        || IsCapacityMessage(AsString(Get(data, "message"))))
                    {
                        throw new QuarkApiException(
                            "网盘容量不足，无法完成转存（请清理网盘空间或减少选择文件）",
                            failedCode, status);
                    }
                    throw new QuarkApiException(
                        string.Format("转存任务失败（code={0}, status={1}）", failedCode, status),
                        failedCode, status);
                }

                retry++;
                // 退避：转存小文件常常一轮就完成，原来固定等 600ms 太保守
                int[] backoff = { 0, 150, 250, 400, 600, 900 };
                int waitMs = retry < backoff.Length ? backoff[retry] : 1500;
                await Task.Delay(TimeSpan.FromMilliseconds(waitMs), ct).ConfigureAwait(false);
            }
            throw new QuarkApiException("转存任务超时");
        }

        /// <summary>转存一批分享文件到网盘并等待完成，返回转存后得到的新 fid 列表（顺序与输入一致）。</summary>
        public async Task<List<string>> SaveShareAndGetFidsAsync(IList<string> fidList, IList<string> tokenList,
            string toPdirFid, string pwdId, string stoken, CancellationToken ct = default(CancellationToken))
        {
            string taskId = await SaveShareAsync(fidList, tokenList, toPdirFid, pwdId, stoken).ConfigureAwait(false);
            var data = await QueryTaskAsync(taskId, ct: ct).ConfigureAwait(false);
            var fids = new List<string>();
            var saveAs = AsDict(Get(AsDict(data), "save_as"));
            var arr = AsArray(Get(saveAs, "save_as_top_fids"));
            if (arr != null)
            {
                foreach (var f in arr)
                {
                    if (f is string s && !string.IsNullOrEmpty(s))
                        fids.Add(s);
                }
            }
            return fids;
        }

        // ---------------- 我的网盘 ----------------

        public async Task<List<QuarkFileEntry>> ListDirAsync(string pdirFid, int maxPages = 40)
        {
            RequireLogin("读取网盘目录");
            var merged = new List<QuarkFileEntry>();
            int page = 1;
            while (page <= maxPages)
            {
                var query = new Dictionary<string, string>
                {
                    { "pr", _pr }, { "fr", "pc" }, { "uc_param_str", "" },
                    { "pdir_fid", pdirFid }, { "_page", page.ToString() }, { "_size", "50" },
                    { "_fetch_total", "1" }, { "_fetch_sub_dirs", "0" },
                    { "_sort", "file_type:asc,updated_at:desc" },
                    { "_fetch_full_path", "0" }, { "fetch_all_file", "1" },
                    { "fetch_risk_file_name", "1" },
                };
                var res = await RequestAsync(HttpMethod.Get, _apiBase + "/1/clouddrive/file/sort", query);
                Check(res, "读取网盘列表");
                var list = AsArray(Get(AsDict(Get(AsDict(res), "data")), "list"));
                int added = 0;
                if (list != null)
                {
                    foreach (var it in list)
                    {
                        merged.Add(Normalize(it, share: false));
                        added++;
                    }
                }
                long total = AsLong(Get(AsDict(Get(AsDict(res), "metadata")), "_total"));
                if (added == 0 || (total > 0 && merged.Count >= total))
                    break;
                page++;
            }
            return merged;
        }

        public async Task<string> PathFidAsync(string path)
        {
            RequireLogin("查询网盘目录");
            var res = await RequestAsync(HttpMethod.Post, _apiBase + "/1/clouddrive/file/info/path_list",
                new Dictionary<string, string> { { "pr", _pr }, { "fr", "pc" } },
                new { file_path = new[] { path }, @namespace = "0" });
            Check(res, "查询目录");
            var arr = AsArray(Get(AsDict(res), "data"));
            if (arr != null)
            {
                foreach (var it in arr)
                {
                    var d = AsDict(it);
                    if (d != null && AsString(Get(d, "file_path")) == path)
                        return AsString(Get(d, "fid"));
                }
            }
            return null;
        }

        public async Task<string> MkdirAsync(string path)
        {
            RequireLogin("创建网盘目录");
            var res = await RequestAsync(HttpMethod.Post, _apiBase + "/1/clouddrive/file",
                new Dictionary<string, string> { { "pr", _pr }, { "fr", "pc" }, { "uc_param_str", "" } },
                new { pdir_fid = "0", file_name = "", dir_path = path, dir_init_lock = false });
            Check(res, "创建文件夹");
            string fid = AsString(Get(AsDict(Get(AsDict(res), "data")), "fid"));
            if (string.IsNullOrEmpty(fid))
                throw new QuarkApiException("创建文件夹失败: 未返回目录ID");
            return fid;
        }

        /// <summary>取我的网盘直链。 策略：把所有官方入口都问一遍（而不是"第一个能用就用"）， 再把候选用 打分，挑质量最好的一组返回。</summary>
        /// <summary>取我的网盘直链。</summary>
        /// <param name="fids">文件 fid。</param>
        /// <param name="collectAll">true = 把所有入口的结果合并返回（按 host 去重），用于「多 CDN 节点分摊」。</param>
        public async Task<List<DownloadLink>> GetDownloadAsync(IList<string> fids, bool collectAll = false,
            CancellationToken cancel = default(CancellationToken))
        {
            // T19：未登录/游客直接挡掉 —— 发一个注定失败的请求只会得到 401，
            // 上层还得从 401 反推「其实没登录」，不如在这里就说清楚。
            RequireLogin("获取自有文件直链");
            if (collectAll) return await GetDownloadCollectAllAsync(fids, cancel).ConfigureAwait(false);

            var attempts = new[]
            {
                // 入口 1：PC 客户端入口（常规最优）
                DownloadQuery("uc_param_str", ""),
                // 入口 2：网页端入口（CDN 选择策略可能不同）
                DownloadQuery("uc_param_str", "", "entry", "ft"),
                // 入口 3：移动端入口（部分网络下反而更稳）
                DownloadQuery("uc_param_str", "", "fr", "android"),
            };

            object lastRes = null;
            string lastErr = null;
            List<DownloadLink> best = null;

            for (int ai = 0; ai < attempts.Length; ai++)
            {
                var q = attempts[ai];
                try
                {
                    var res = await RequestAsync(HttpMethod.Post,
                        _apiBase + "/1/clouddrive/file/download", q,
                        new { fids = fids }, 30, cancel).ConfigureAwait(false);
                    Check(res, "获取直链");
                    var list = ParseDownloadData(Get(AsDict(res), "data"));
                    if (IsUsable(list))
                    {
                        lastRes = res;   // 留作兜底
                        if (best == null || TotalScore(list) > TotalScore(best))
                            best = list;

                        // （collectAll 时不能提前收工，否则拿不到其他域名的候选）
                        // 现在只要有一条链剩余有效期不足 10 分钟，就必须再问入口 2/3 拿更耐用的。
                        if (!collectAll && ai == 0 && AvgScore(list) >= FastPathScore && FreshEnough(list))
                            return list;
                    }
                    else
                    {
                        lastRes = res;
                    }
                }
                catch (QuarkApiException ex)
                {
                    lastErr = ex.Message;
                }
            }

            if (best != null)
                return best;
            if (lastRes != null)
                return ParseDownloadData(Get(AsDict(lastRes), "data"));
            throw new QuarkApiException(lastErr ?? "获取直链失败");
        }

        public async Task<List<DownloadLink>> GetDownloadCollectAllAsync(IList<string> fids,
            CancellationToken cancel = default(CancellationToken))
        {
            var all = new List<DownloadLink>();
            var seenHost = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var attempts = new[]
            {
                DownloadQuery("uc_param_str", ""),
                DownloadQuery("uc_param_str", "", "entry", "ft"),
                DownloadQuery("uc_param_str", "", "fr", "android"),
            };
            object lastRes = null;
            string lastErr = null;
            foreach (var q in attempts)
            {
                try
                {
                    var res = await RequestAsync(HttpMethod.Post,
                        _apiBase + "/1/clouddrive/file/download", q,
                        new { fids = fids }, 30, cancel).ConfigureAwait(false);
                    Check(res, "获取直链");
                    lastRes = res;
                    var list = ParseDownloadData(Get(AsDict(res), "data"));
                    if (list == null) continue;
                    foreach (var l in list)
                    {
                        if (string.IsNullOrEmpty(l.DownloadUrl)) continue;
                        string host;
                        try { host = new Uri(l.DownloadUrl).Host; } catch { continue; }
                        if (!seenHost.Add(host)) continue;   // 同域名只留第一个
                        all.Add(l);
                    }
                }
                catch (QuarkApiException ex) { lastErr = ex.Message; }
            }
            if (all.Count > 0) return all;
            if (lastRes != null) return ParseDownloadData(Get(AsDict(lastRes), "data"));
            throw new QuarkApiException(lastErr ?? "获取直链失败");
        }

        public async Task<List<DownloadLink>> GetShareDownloadAsync(IList<string> fids, IList<string> tokens,
            string pwdId, string stoken, CancellationToken cancel = default(CancellationToken))
        {
            var attempts = new[]
            {
                DownloadQuery("entry", "ft"),
                DownloadQuery("uc_param_str", ""),
                DownloadQuery("uc_param_str", "", "fr", "android"),
            };

            object lastRes = null;
            string lastErr = null;
            List<DownloadLink> best = null;

            for (int ai = 0; ai < attempts.Length; ai++)
            {
                var q = attempts[ai];
                try
                {
                    var res = await RequestAsync(HttpMethod.Post,
                        _apiBase + "/1/clouddrive/file/download", q,
                        new { fids = fids, fids_token = tokens, pwd_id = pwdId, stoken = stoken },
                        cancel: cancel).ConfigureAwait(false);
                    Check(res, "获取分享直链");
                    var list = ParseDownloadData(Get(AsDict(res), "data"));
                    if (IsUsable(list))
                    {
                        lastRes = res;
                        if (best == null || TotalScore(list) > TotalScore(best))
                            best = list;

                        // 快速路径：入口 1 质量已达标就收工，不再问其余入口
                        // 2026-12-04（T70）：同上，快过期的链不许触发收工。
                        if (ai == 0 && AvgScore(list) >= FastPathScore && FreshEnough(list))
                            return list;
                    }
                    else
                    {
                        lastRes = res;
                    }
                }
                catch (QuarkApiException ex)
                {
                    lastErr = ex.Message;
                }
            }

            if (best != null)
                return best;
            if (lastRes != null)
                return ParseDownloadData(Get(AsDict(lastRes), "data"));
            throw new QuarkApiException(lastErr ?? "获取分享直链失败");
        }

        /// <summary>入口 1 快速路径的质量门槛：平均分达到它就采用，不再问其余入口。</summary>
        private const int FastPathScore = 130;

        /// <summary>一组直链的平均质量分，用于判断是否已达标（总分在多文件时不可比）。</summary>
        private static double AvgScore(List<DownloadLink> list)
        {
            if (list == null || list.Count == 0)
                return -1;
            return (double)TotalScore(list) / list.Count;
        }

        /// <summary>一组直链的总质量分（各条之和），用于在多个入口结果间择优。</summary>
        private static long TotalScore(List<DownloadLink> list)
        {
            long sum = 0;
            if (list == null)
                return sum;
            foreach (var l in list)
            {
                int s = LinkQuality.Score(l?.DownloadUrl);
                sum += s < 0 ? 0 : s;
            }
            return sum;
        }

        /// <summary>整组直链的有效期是否都够用。</summary>
        private static bool FreshEnough(List<DownloadLink> list)
        {
            if (list == null || list.Count == 0)
                return false;
            foreach (var l in list)
            {
                if (!LinkQuality.HasAdequateLifetime(l != null ? l.DownloadUrl : null))
                    return false;
            }
            return true;
        }

        /// <summary>判断一批直链结果是否"可用"：至少有一条带非空 URL 且长度合理。</summary>
        private static bool IsUsable(List<DownloadLink> list)
        {
            if (list == null || list.Count == 0)
                return false;
            foreach (var l in list)
            {
                if (!string.IsNullOrEmpty(l.DownloadUrl) && l.DownloadUrl.Length > 20)
                    return true;
            }
            return false;
        }

        private static List<DownloadLink> ParseDownloadData(object data)
        {
            var result = new List<DownloadLink>();
            var arr = AsArray(data);
            if (arr != null)
            {
                foreach (var it in arr)
                    result.Add(NormalizeDownload(it));
            }
            else
            {
                var d = AsDict(data);
                if (d != null)
                {
                    var list = AsArray(Get(d, "list"));
                    if (list != null)
                    {
                        foreach (var it in list)
                            result.Add(NormalizeDownload(it));
                    }
                    else
                    {
                        var files = AsArray(Get(d, "files"));
                        if (files != null)
                            foreach (var it in files)
                                result.Add(NormalizeDownload(it));
                        else
                            result.Add(NormalizeDownload(d));
                    }
                }
            }
            return result;
        }

        // ---------------- 删除 / 回收站 / 分享 ----------------

        public async Task DeleteAsync(IList<string> fids)
        {
            RequireLogin("删除网盘文件");
            var res = await RequestAsync(HttpMethod.Post, _apiBase + "/1/clouddrive/file/delete",
                new Dictionary<string, string> { { "pr", _pr }, { "fr", "pc" }, { "uc_param_str", "" } },
                new { action_type = 2, filelist = fids, exclude_fids = new string[0] });
            Check(res, "删除文件");
        }

        public async Task PurgeRecycleAsync(IList<string> fids)
        {
            RequireLogin("清理回收站");
            var fidset = new HashSet<string>(fids);
            var records = new List<string>();
            for (int page = 1; page <= 20; page++)
            {
                var res = await RequestAsync(HttpMethod.Get, _apiBase + "/1/clouddrive/file/recycle/list",
                    new Dictionary<string, string>
                    {
                        { "_page", page.ToString() }, { "_size", "50" },
                        { "pr", _pr }, { "fr", "pc" }, { "uc_param_str", "" },
                    });
                Check(res, "读取回收站");
                var lst = AsArray(Get(AsDict(Get(AsDict(res), "data")), "list"));
                int cnt = 0;
                if (lst != null)
                {
                    foreach (var it in lst)
                    {
                        cnt++;
                        var d = AsDict(it);
                        string fid = d != null ? (AsString(Get(d, "fid")) ?? "") : "";
                        if (fidset.Contains(fid))
                        {
                            string rid = d != null ? AsString(Get(d, "record_id")) : null;
                            if (!string.IsNullOrEmpty(rid))
                                records.Add(rid);
                        }
                    }
                }
                if (cnt < 50)
                    break;
            }
            if (records.Count > 0)
            {
                var res = await RequestAsync(HttpMethod.Post, _apiBase + "/1/clouddrive/file/recycle/remove",
                    new Dictionary<string, string> { { "uc_param_str", "" }, { "fr", "pc" }, { "pr", _pr } },
                    new { select_mode = 2, record_list = records });
                Check(res, "清理回收站");
            }
        }

        // ---------------- 归一化与 JSON 工具 ----------------

        private static QuarkFileEntry Normalize(object itObj, bool share)
        {
            var it = AsDict(itObj) ?? new Dictionary<string, object>();
            return new QuarkFileEntry
            {
                Fid = AsString(Get(it, "fid")) ?? "",
                Name = AsString(Get(it, "file_name")) ?? "",
                Size = AsLong(Get(it, "size")),
                IsDir = AsBool(Get(it, "dir")),
                Token = share ? (AsString(Get(it, "share_fid_token")) ?? "") : "",
            };
        }

        private static DownloadLink NormalizeDownload(object itObj)
        {
            var it = AsDict(itObj);
            if (it == null)
                return new DownloadLink();
            return new DownloadLink
            {
                Fid = AsString(Get(it, "fid")) ?? "",
                DownloadUrl = AsString(Get(it, "download_url")) ?? "",
                Name = AsString(Get(it, "file_name")) ?? "",
                Size = AsLong(Get(it, "size")),
                // 夸克不同接口用过的字段名不完全一致；有就带上，没有就留空。
                Md5 = AsString(Get(it, "md5")) ?? AsString(Get(it, "file_md5")),
                Sha1 = AsString(Get(it, "sha1")) ?? AsString(Get(it, "file_sha1")),
                Sha256 = AsString(Get(it, "sha256")) ?? AsString(Get(it, "file_sha256")),
            };
        }

        private static object Deserialize(string json)
            => new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json);

        private static string Serialize(object o)
            => new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(o);

        private static Dictionary<string, object> AsDict(object o)
            => o as Dictionary<string, object>;

        private static object[] AsArray(object o)
            => o as object[];

        private static object Get(Dictionary<string, object> d, string key)
        {
            if (d != null && d.TryGetValue(key, out var v))
                return v;
            return null;
        }

        private static string AsString(object o)
            => o as string;

        private static string AsStringOrNumber(object o)
        {
            if (o == null)
                return null;
            if (o is string s)
                return s;
            if (o is long || o is int || o is double || o is decimal || o is float)
                return Convert.ToString(o, CultureInfo.InvariantCulture);
            return null;
        }

        private static long AsLong(object o)
        {
            if (o == null)
                return 0;
            if (o is long)
                return (long)o;
            if (o is int)
                return (int)o;
            if (o is double)
                return (long)(double)o;
            if (o is decimal)
                return (long)(decimal)o;
            if (o is float)
                return (long)(float)o;
            if (o is string s)
            {
                long v;
                return long.TryParse(s, out v) ? v : 0;
            }
            return 0;
        }

        private static bool AsBool(object o)
        {
            if (o is bool b)
                return b;
            if (o is string s)
            {
                long v;
                if (long.TryParse(s, out v))
                    return v != 0;
                return string.Equals(s, "true", StringComparison.OrdinalIgnoreCase);
            }
            return AsLong(o) != 0;
        }

        // ---------------- 会话保活 ----------------

        /// <summary>登录态保活：低频访问一个轻量接口，让服务端保持会话活跃， 避免长时间闲置后 Cookie 被回收导致下次操作直接失败。</summary>
        public async Task<bool> KeepAliveAsync()
        {
            try
            {
                await ListDirAsync("0", 1).ConfigureAwait(false);
                // 失败不影响保活结论（真失效会在下一轮请求里暴露）。
                if (DateTime.UtcNow - _lastPuusRefreshAt
                    > TimeSpan.FromMilliseconds(UcConstants.PuusRefreshIntervalMs))
                {
                    await RefreshPuusAsync().ConfigureAwait(false);
                }
                LoginState = PanLoginState.Ok(_accountSig ?? "");
                return true;
            }
            catch (Exception ex)
            {
                // 心跳失败必须分清"服务端说凭据无效"和"网络/风控没打通"：
                // 后者判成过期会让用户白扫一次码（历史上就是这样）。
                LoginState = PanLoginClassifier.FromQuarkException(ex);
                return false;
            }
        }

        /// <summary>快速校验 __puus 是否仍然有效（轻量、短超时）。</summary>
        private async Task<bool> QuickValidateAsync()
        {
            try
            {
                await RequestCoreAsync(HttpMethod.Get, _accountUrl,
                    new Dictionary<string, string> { { "fr", "pc" }, { "platform", "pc" } },
                    null, 10).ConfigureAwait(false);
                return true;
            }
            catch (QuarkApiException ex) when (ex.HttpStatus == 401 || ex.HttpStatus == 412)
            {
                return false;
            }
            catch
            {
                // 网络波动时再用 ListDir 做一次交叉验证，不轻易误判失效
                try
                {
                    await RequestCoreAsync(HttpMethod.Get,
                        _apiBase + "/1/clouddrive/file/sort",
                        new Dictionary<string, string>
                        {
                            { "pr", _pr }, { "fr", "pc" },
                            { "pdir_fid", "0" }, { "_page", "1" }, { "_size", "1" },
                        }, null, 10).ConfigureAwait(false);
                    return true;
                }
                catch (QuarkApiException ex2) when (ex2.HttpStatus == 401 || ex2.HttpStatus == 412)
                {
                    return false;
                }
                catch
                {
                    // 两次都因网络失败，保守视为仍有效，避免网络抖动误杀
                    return true;
                }
            }
        }

        /// <summary>刷新 __puus（会话级短命凭证），**不要求用户重新登录**。</summary>
        /// <returns>成功刷新并写回会话返回 true。</returns>
        public async Task<bool> RefreshPuusAsync()
        {
            // 🚨 2026-10-28 补刷新闸门。
            if (!await _puusRefreshGate.WaitAsync(0).ConfigureAwait(false))
            {
                await _puusRefreshGate.WaitAsync().ConfigureAwait(false);
                bool reused = _lastPuusRefreshOk;
                _puusRefreshGate.Release();
                return reused;
            }

            try
            {
                bool ok = await RefreshPuusCoreAsync().ConfigureAwait(false);
                _lastPuusRefreshOk = ok;
                return ok;
            }
            finally
            {
                _puusRefreshGate.Release();
            }
        }

        /// <summary>的实际实现（不含互斥，调用方必须已持有闸门）。</summary>
        private async Task<bool> RefreshPuusCoreAsync()
        {
            // 无论成败都记一次时间：失败时不要把保活心跳变成"每次都要重试刷新"
            _lastPuusRefreshAt = DateTime.UtcNow;

            string current = CookieStr;
            if (string.IsNullOrEmpty(current))
                return false;

            // 没有 __pus 就没有长效凭证，刷新必然失败（YunX 的 isValidCookie 同样要求它）
            var parsed = QuarkSession.ParseCookies(current);
            string pus;
            if (!parsed.TryGetValue(UcConstants.CookiePus, out pus) || string.IsNullOrEmpty(pus))
                return false;

            // 摘掉 __puus 才是刷新；带着旧值去问，服务端不会重新签发
            string stripped = StripCookie(current, UcConstants.CookiePuus);
            if (string.IsNullOrEmpty(stripped))
                return false;

            string configUrl = _kind == PanKind.Uc ? UcConstants.ConfigUrl : QuarkConstants.ConfigUrl;

            // UC 的 config 也在 pc-api.uc.cn 上，同样被 TLS 指纹拦，必须走 OpenSSL 通道。
            // 这里不能用临时 QuarkSession（那条路是原生 HttpClient），要直接拿 stripped 拼头。
            if (NeedsOpenSsl(configUrl))
            {
                try
                {
                    var uri = new Uri(configUrl);
                    var hdrs = _session.BuildHeadersForKind(configUrl, api: true);
                    // 换成摘掉 __puus 的 Cookie 串，服务端才会重新签发
                    hdrs["Cookie"] = stripped;
                    var resp = await Task.Run(() => OpenSslTls.Send(
                        uri.Host, "GET", uri.PathAndQuery, hdrs, null, 20000)).ConfigureAwait(false);

                    string fresh = null;
                    foreach (var c in resp.Cookies)
                    {
                        if (string.IsNullOrEmpty(c.Key) || string.IsNullOrEmpty(c.Value))
                            continue;
                        if (string.Equals(c.Key, UcConstants.CookiePuus, StringComparison.OrdinalIgnoreCase))
                            fresh = c.Value;
                        else if (string.Equals(c.Key, UcConstants.CookiePus, StringComparison.OrdinalIgnoreCase))
                            _session.SetCookie(UcConstants.CookiePus, c.Value);
                    }
                    if (string.IsNullOrEmpty(fresh))
                        return false;
                    _session.SetCookie(UcConstants.CookiePuus, fresh);
                    RaiseCookieChanged();
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            QuarkSession tmp = null;
            try
            {
                tmp = new QuarkSession(stripped, DecompressionMethods.None, _kind);
                tmp.MinIntervalMs = 0;      // 刷新是一次性请求，不必节流
                using (var resp = await tmp.SendWithRetryAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, configUrl);
                    tmp.ApplyHeadersForKind(req, configUrl, api: true);
                    return req;
                }, 2, CancellationToken.None).ConfigureAwait(false))
                {
                    // 服务端下发的 __puus/__pus 由临时会话的 CookieContainer 自动收下
                    string newPuus = tmp.GetCookieValue(UcConstants.CookiePuus);
                    if (string.IsNullOrEmpty(newPuus))
                        return false;

                    _session.SetCookie(UcConstants.CookiePuus, newPuus);
                    string newPus = tmp.GetCookieValue(UcConstants.CookiePus);
                    if (!string.IsNullOrEmpty(newPus) && !string.Equals(newPus, pus, StringComparison.Ordinal))
                        _session.SetCookie(UcConstants.CookiePus, newPus);
                    RaiseCookieChanged();
                    return true;
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (tmp != null)
                    tmp.Dispose();
            }
        }

        /// <summary>通知订阅方「会话 Cookie 变了」。</summary>
        private void RaiseCookieChanged()
        {
            try { CookieChanged?.Invoke(); } catch { /* 续期已成功、新 Cookie 已在内存；订阅方的落盘异常不能反过来炸掉续期流程（落盘失败应在订阅方留痕）。 */ }
        }

        /// <summary>从 Cookie 串里去掉指定名字的项（对应 YunX 的 withoutPuus）。</summary>
        private static string StripCookie(string cookie, string name)
        {
            if (string.IsNullOrEmpty(cookie) || string.IsNullOrEmpty(name))
                return cookie;
            var parts = new List<string>();
            foreach (var raw in cookie.Split(';'))
            {
                string p = raw.Trim();
                if (p.Length == 0)
                    continue;
                if (p.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                    continue;
                parts.Add(p);
            }
            return string.Join("; ", parts);
        }

        /// <summary>启动后台保活心跳。周期带随机抖动，避免固定节奏被识别。</summary>
        public void StartKeepAlive(int intervalMinutes = 5)
        {
            lock (_keepAliveLock)
            {
                _keepAliveFails = 0;      // 重新开始保活 → 失败计数归零
                StopKeepAliveLocked();
                // 首次触发：interval 的 50%–100% 随机（避免所有实例同时心跳）
                int dueMs = (int)(intervalMinutes * 60 * 1000 * (0.5 + 0.5 * Rng.NextDouble()));
                int periodMs = intervalMinutes * 60 * 1000;
                _keepAliveTimer = new Timer(_ => { var __ = KeepAliveTickAsync(); },
                    null, dueMs, periodMs);
            }
        }

        /// <summary>停止后台保活心跳。</summary>
        public void StopKeepAlive()
        {
            lock (_keepAliveLock)
            {
                _keepAliveFails = 0;      // 重新开始保活 → 失败计数归零
                StopKeepAliveLocked();
            }
        }

        private void StopKeepAliveLocked()
        {
            _keepAliveTimer?.Dispose();
            _keepAliveTimer = null;
        }

        /// <summary>保活心跳**连续失败**到阈值时触发一次 —— 登录态很可能已经失效。</summary>
        public event Action LoginExpired;

        /// <summary>会话 Cookie 被自动续期后触发（__puus 刷新、__pus 轮换）。</summary>
        public event Action CookieChanged;

        /// <summary>连续失败几次才判定登录失效。</summary>
        private const int KeepAliveFailThreshold = 2;

        private int _keepAliveFails;

        private async Task KeepAliveTickAsync()
        {
            try
            {
                bool ok = await KeepAliveAsync().ConfigureAwait(false);
                if (ok)
                {
                    _keepAliveFails = 0;
                    return;
                }

                // ⚠️ 单次失败不算数：网络抖一下也会失败。连续 2 次才判定失效
                // （与 ValidateAsync 里"两次都因网络失败保守视为仍有效"同一个思路）。
                if (!LoginState.NeedsRelogin)
                {
                    _keepAliveFails = 0;
                    return;
                }

                _keepAliveFails++;
                if (_keepAliveFails >= KeepAliveFailThreshold)
                {
                    StopKeepAlive();      // 已经失效了就别再打了
                    try { LoginExpired?.Invoke(); } catch { /* LoginExpired 订阅方在后台线程执行；提示发不出去也不能中断「已判定失效、停掉心跳」的收尾。 */ }
                }
            }
            catch { /* 保活是后台定时器：失败已由 KeepAliveAsync 分类进 LoginState，这里兜最后一道，不能让回调异常终止后续心跳。 */ }
        }

        public void Dispose()
        {
            StopKeepAlive();
            _session?.Dispose();
        }
    }
}
