// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Core.Api;
using GeZi.Providers.Shared;

namespace GeZi.Providers.Aliyun
{
    /// <summary>阿里云盘客户端（含免转存取直链）。</summary>
    public sealed class AliyunClient : IPanProvider, IPanLoginStateSource
    {
        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly string _apiBase;

        /// <summary>阿里的区域标识（user/get 的 domain_id，如 bj29）。</summary>
        private string _domainId;
        private readonly string _authBase;

        private string _refreshToken;
        private string _accessToken;
        private string _driveId;

        /// <summary>资源盘 id —— 用户网页版「全部文件」真正的所在盘。</summary>
        private string _resourceDriveId;

        /// <summary>资源盘相关的非致命提示（取不到时记一笔，界面可提示）。</summary>
        private string _driveNote = "";
        private string _accountName = "";
        /// <summary>账号头像 URL（/v2/user/get 的 avatar），取不到为空串。</summary>
        private string _avatarUrl = "";
        private DateTime _accessTokenExpiresAt = DateTime.MinValue;

        /// <summary>换 access_token 的互斥闸门。</summary>
        private readonly System.Threading.SemaphoreSlim _tokenGate =
            new System.Threading.SemaphoreSlim(1, 1);

        /// <summary>网页直接给出的短期 access_token。</summary>
        private readonly string _webAccessToken;

        /// <summary>最近一次校验失败的原因，供界面显示（成功时为空串）。</summary>
        private string _lastError = "";

        /// <summary>最近一次「转存到自有网盘」失败的真实原因。</summary>
        private string _lastSaveError = "";

        /// <summary>GeZi 中转根目录的 file_id 缓存（2026-12-04）。</summary>
        private string _rootFolderCacheName = "";

        private string _rootFolderCacheId = "";

        private void InvalidateRootFolderCache()
        {
            _rootFolderCacheName = "";
            _rootFolderCacheId = "";
        }

        /// <summary>最近一次转存失败的原因（空 = 没有失败记录）。</summary>
        public string LastSaveError
        {
            get { return _lastSaveError ?? ""; }
        }

        // DeviceSessionSignatureInvalid —— 这正是「能登录、我的网盘却空白」的根因。

        /// <summary>设备 ID（32 位十六进制）。</summary>
        private string _deviceId = "";

        /// <summary>设备私钥（64 位十六进制 secp256k1）。</summary>
        private string _devicePrivateKey = "";

        /// <summary>设备会话签名（130 hex），建会话成功后复用，不必每请求重签。</summary>
        private string _deviceSignature = "";

        /// <summary>设备会话到期时间（服务端约 25 分钟）。</summary>
        private DateTime _deviceSessionExpiresAt = DateTime.MinValue;

        /// <summary>当前账号 user_id —— 设备签名摘要里要用，来自 /v2/user/get。</summary>
        private string _userId = "";

        private readonly Dictionary<string, string> _shareTokens =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private bool _disposed;

        /// <param name="refreshToken">OAuth refresh_token。</param>
        /// <param name="apiBase">业务 API 根地址（默认真实端点）。</param>
        /// <param name="authBase">OAuth 根地址（默认真实端点，同上可覆盖）。</param>
        /// <param name="accessToken">网页登录直接给出的短期 access_token。</param>
        public AliyunClient(string refreshToken = null, string apiBase = null,
                            string authBase = null, string accessToken = null,
                            string deviceId = null, string devicePrivateKey = null)
        {
            _refreshToken = refreshToken ?? "";
            _webAccessToken = accessToken ?? "";
            _deviceId = deviceId ?? "";
            _devicePrivateKey = devicePrivateKey ?? "";
            if (!string.IsNullOrEmpty(_webAccessToken))
            {
                _accessToken = _webAccessToken;
                // 网页的 access_token 官方有效期约 2 小时；这里保守按 90 分钟，
                // 宁可提前失效去提示重新登录，也不要拿着快过期的令牌硬跑。
                _accessTokenExpiresAt = DateTime.UtcNow.AddMinutes(90);
            }
            _apiBase = string.IsNullOrEmpty(apiBase) ? AliyunConstants.ApiBase : apiBase.TrimEnd('/');
            _authBase = string.IsNullOrEmpty(authBase) ? AliyunConstants.AuthBase : authBase.TrimEnd('/');

            _handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                MaxConnectionsPerServer = 32,
            };
            NetworkOptions.ApplyTo(_handler);
            _http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        public PanKind Kind
        {
            get { return PanKind.Aliyun; }
        }

        public string DisplayName
        {
            get { return "阿里云盘"; }
        }

        public PanCapabilities Capabilities
        {
            get
            {
                return new PanCapabilities
                {
                    TransferFree = true,
                    NeedsCaptcha = false,
                    // 阿里对部分接口有 x-signature 风控；分享下载链路目前不需要，
                    // 但服务端随时可能加严 —— 如实标注，别让用户以为永远稳。
                    NeedsSignature = false,
                    SupportsPasscode = true,
                    SupportsSubFolder = true,
                    RequiresLogin = true,
                    Note = "用 refresh_token 鉴权；免转存走 get_share_link_download_url。" +
                           "受账号等级与分享者设置限制，部分分享可能取不到直链。",
                };
            }
        }

        public bool IsLoggedIn
        {
            // 表现为解析分享直接失败。
            get
            {
                return !string.IsNullOrEmpty(_refreshToken)
                    || !string.IsNullOrEmpty(_webAccessToken);
            }
        }

        /// <summary>转存/列目录/删除前的统一挡板用的判据：比 多算上 短命 access_token（它也在时先去换/续，不该被本地挡掉）。</summary>
        private bool HasLoginCredential
        {
            get
            {
                return !string.IsNullOrEmpty(_refreshToken)
                    || !string.IsNullOrEmpty(_webAccessToken)
                    || !string.IsNullOrEmpty(_accessToken);
            }
        }

        public string AccountName
        {
            get { return _accountName ?? ""; }
        }

        /// <summary>账号的稳定 id（/v2/user/get 的 user_id）。</summary>
        public string AccountId
        {
            get { return _userId ?? ""; }
        }

        /// <summary>账号头像 URL。/v2/user/get 的 avatar 字段（形如 https://cdn.aliyundrive.net/…），该账号没设头像时为空串。</summary>
        public string AvatarUrl
        {
            get { return _avatarUrl ?? ""; }
        }

        /// <summary>
        /// 设备身份（device_id + 私钥）**首次生成**时的回调。
        /// <para>
        /// 2026-12-20：宿主用它把设备号立刻落盘。原来只在登录流程里写回，
        /// 而那时会话还没建、设备号还是空串，等于永远存不下来 ——
        /// 每次启动都当新设备登录，阿里「登录设备」页就越堆越多（一个账号只有 10 台）。
        /// </para>
        /// </summary>
        public static Action<string, string> DeviceIdentityCreated { get; set; }

        /// <summary>当前 refresh_token（用于持久化；调用方负责加密）。</summary>
        /// <summary>当前短期 access_token（供界面/持久化读取，可能为空）。</summary>
        public string AccessToken
        {
            get { return _accessToken ?? ""; }
        }

        /// <summary>是否只持有短期令牌（没有 refresh_token，无法自动续期）。</summary>
        public bool IsShortLivedOnly
        {
            get { return string.IsNullOrEmpty(_refreshToken) && !string.IsNullOrEmpty(_webAccessToken); }
        }

        /// <summary>最近一次校验失败的原因（成功时为空串）。</summary>
        public string LastError
        {
            get { return _lastError ?? ""; }
        }

        /// <summary>最近一次校验的统一结论（见 ）。</summary>
        public PanLoginState LoginState { get; private set; } = PanLoginState.Unknown("尚未校验登录态");

        public string RefreshToken
        {
            get { return _refreshToken ?? ""; }
        }

        /// <summary>设备 ID（32 hex）。</summary>
        public string DeviceId
        {
            get { return _deviceId ?? ""; }
        }

        /// <summary>设备私钥（64 hex）。</summary>
        public string DevicePrivateKey
        {
            get { return _devicePrivateKey ?? ""; }
        }

        /// <summary>最近一次登录校验时设备会话的建立结果。</summary>
        public string DeviceSessionNote { get; private set; } = "";

        /// <summary>当前账号 user_id（设备签名摘要需要；校验成功后才有值）。</summary>
        public string UserId
        {
            get { return _userId ?? ""; }
        }

        /// <summary>当前 drive_id（列自有网盘必需；校验成功后才有值）。</summary>
        public string DriveId
        {
            get { return _driveId ?? ""; }
        }

        /// <summary>资源盘 id（用户「全部文件」所在盘）；空表示未取到。</summary>
        public string ResourceDriveId
        {
            get { return _resourceDriveId ?? ""; }
        }

        /// <summary>资源盘相关提示（空 = 正常）。</summary>
        public string DriveNote
        {
            get { return _driveNote ?? ""; }
            set { _driveNote = value ?? ""; }
        }

        /// <summary>列目录 / 取直链应当使用的 drive_id：资源盘优先，取不到才回退备份盘。</summary>
        private string OwnDriveId
        {
            get
            {
                if (!string.IsNullOrEmpty(_resourceDriveId))
                    return _resourceDriveId;
                return _driveId ?? "";
            }
        }

        /// <summary>取 ，但**空值时直接抛中文异常**。</summary>
        private string RequireOwnDriveId()
        {
            string id = OwnDriveId;
            if (string.IsNullOrEmpty(id))
                throw new QuarkApiException(
                    "阿里云盘没有取到盘 id（资源盘和备份盘都为空），无法继续。"
                    + "请点「验证登录态」；仍失败请重新登录。");
            return id;
        }

        // ---------------- 鉴权 ----------------

        /// <summary>用 refresh_token 换 access_token。</summary>
        /// <summary>
        /// 用 refresh_token 静默换一次 access_token（纯 HTTP，不开网页、不新增阿里后台的网页设备记录）。
        /// 成功返回 true；没有 refresh_token 或换取失败返回 false。
        /// </summary>
        public async Task<bool> TrySilentRefreshAsync(CancellationToken cancel = default)
        {
            if (string.IsNullOrEmpty(_refreshToken))
                return false;
            try
            {
                await EnsureAccessTokenAsync(cancel).ConfigureAwait(false);
                return !string.IsNullOrEmpty(_accessToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 换不到只代表 refresh_token 也失效了，交给调用方决定是否重新登录。
                return false;
            }
        }

        public async Task EnsureAccessTokenAsync(CancellationToken cancel = default)
        {
            if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _accessTokenExpiresAt)
                return;            if (string.IsNullOrEmpty(_refreshToken))
            {
                // 只有短期 access_token 且已过期：没有续期凭据，只能请用户重登。
                if (!string.IsNullOrEmpty(_webAccessToken))
                    throw new QuarkApiException(
                        "阿里云盘登录已过期：网页只提供了短期令牌（无 refresh_token），请重新登录。");
                throw new QuarkApiException("阿里云盘未登录：缺少 refresh_token。");
            }

            // 并发换 token 会互相踩（refresh_token 单次有效），必须串行化。
            await _tokenGate.WaitAsync(cancel).ConfigureAwait(false);
            bool entered = true;

            try
            {
                // 双重检查：等闸门期间可能已经有别的调用换好了。
                if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _accessTokenExpiresAt)
                    return;

                object res = null;
                string lastError = null;

                // 1) 新版 OAuth 端点（官方页面当前使用）
                try
                {
                    var oauthBody = new Dictionary<string, object>
                    {
                        { "client_id", AliyunConstants.WebClientId },
                        { "grant_type", "refresh_token" },
                        { "refresh_token", _refreshToken },
                    };
                    res = await PostJsonAsync(AliyunConstants.OpenAuthBase + "/oauth/access_token",
                        oauthBody, null, cancel, allowTokenRefresh: false).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(PanJson.AsString(PanJson.Get(res, "access_token"))))
                        res = null;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    res = null;
                }

                // 2) 旧端点回退
                if (res == null)
                {
                    try
                    {
                        var body = new Dictionary<string, object>
                        {
                            { "refresh_token", _refreshToken },
                            { "grant_type", "refresh_token" },
                        };
                        res = await PostJsonAsync(_authBase + "/v2/account/token",
                            body, null, cancel, allowTokenRefresh: false).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(PanJson.AsString(PanJson.Get(res, "access_token"))))
                            res = null;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex.Message;
                        res = null;
                    }
                }

                string newAccess = res == null ? null : PanJson.AsString(PanJson.Get(res, "access_token"));
                if (string.IsNullOrEmpty(newAccess))
                {
                    string msg = res == null
                        ? (lastError ?? "换 token 请求失败")
                        : (PanJson.AsString(PanJson.Get(res, "message"))
                           ?? PanJson.AsString(PanJson.Get(res, "error_description")) ?? "未知错误");
                    string errCode = res == null ? null
                        : (PanJson.AsString(PanJson.Get(res, "code"))
                           ?? PanJson.AsString(PanJson.Get(res, "error")));
                    // 带上 OAuth 错误码（invalid_grant 等）：上层据此判定"必须重登"，
                    // 而不是把一次网络失败也当成令牌过期。
                    throw new QuarkApiException("阿里云盘刷新登录态失败：" + msg
                        + "（refresh_token 可能已过期，需重新登录）。", errCode);
                }

                _accessToken = newAccess;

                // 服务端可能下发新的 refresh_token，必须接住
                string rotated = PanJson.AsString(PanJson.Get(res, "refresh_token"));
                if (!string.IsNullOrEmpty(rotated))
                    _refreshToken = rotated;

                string driveId = PanJson.AsString(PanJson.Get(res, "default_drive_id"));
                if (!string.IsNullOrEmpty(driveId))
                    _driveId = driveId;

                long expiresIn = PanJson.AsLong(PanJson.Get(res, "expires_in"));
                // 提前 5 分钟过期，避免边界上拿到刚失效的 token
                _accessTokenExpiresAt = expiresIn > 300
                    ? DateTime.UtcNow.AddSeconds(expiresIn - 300)
                    : DateTime.UtcNow.AddSeconds(60);
            }
            finally
            {
                if (entered)
                {
                    try { _tokenGate.Release(); } catch { /* 取 token 的并发闸门：Release 失败（已满 / 已释放）不能覆盖 token 已刷新成功的结果。 */ }
                }
            }
        }

        /// <summary>校验登录态并取昵称。</summary>
        public async Task<(bool ok, string nick)> ValidateAsync(CancellationToken cancel = default)
        {
            LoginState = PanLoginState.Unknown("正在校验登录态");
            try
            {
                await EnsureAccessTokenAsync(cancel).ConfigureAwait(false);
                _driveNote = "";
                var res = await PostJsonAsync(_apiBase + "/v2/user/get",
                    new Dictionary<string, object>(), _accessToken, cancel).ConfigureAwait(false);

                string nick = PanJson.AsString(PanJson.Get(res, "nick_name"))
                              ?? PanJson.AsString(PanJson.Get(res, "name")) ?? "";
                _accountName = nick;
                // 头像：实测字段叫 avatar（绝对 URL）；顺带兼容几个别名，
                // 万一官方改名也不用再改一次。取不到就留空 → 界面回退首字头像。
                string av = PanJson.AsString(PanJson.Get(res, "avatar"))
                            ?? PanJson.AsString(PanJson.Get(res, "avatar_url"))
                            ?? PanJson.AsString(PanJson.Get(res, "avatarUrl"))
                            ?? PanJson.AsString(PanJson.Get(res, "icon"));
                _avatarUrl = av ?? "";

                // 设备签名要用 user_id，列自有网盘要用 default_drive_id ——
                // 两者都藏在这个响应里，漏取会让后续所有签名/列目录请求失败。
                string uid = PanJson.AsString(PanJson.Get(res, "user_id")) ?? "";
                if (!string.IsNullOrEmpty(uid))
                    _userId = uid;

                string did = PanJson.AsString(PanJson.Get(res, "default_drive_id")) ?? "";
                if (!string.IsNullOrEmpty(did))
                    _driveId = did;

                // 2026-12-05：取链韠 PDS 域名需要区域标识（如 bj29）
                string dom = PanJson.AsString(PanJson.Get(res, "domain_id")) ?? "";
                if (!string.IsNullOrEmpty(dom))
                    _domainId = dom;

                // 阿里改版后 default_drive_id 指向「备份盘」，用户「全部文件」在「资源盘」。
                string rid = PanJson.AsString(PanJson.Get(res, "resource_drive_id")) ?? "";
                if (string.IsNullOrEmpty(rid))
                {
                    try
                    {
                        var mig = await PostJsonAsync(
                            AliyunConstants.UserBase + AliyunConstants.DriveMigratePath,
                            new Dictionary<string, object>(), _accessToken, cancel).ConfigureAwait(false);
                        rid = PanJson.AsString(PanJson.Get(mig, "resource_drive_id")) ?? "";
                        string bak = PanJson.AsString(PanJson.Get(mig, "backup_drive_id")) ?? "";
                        if (!string.IsNullOrEmpty(bak))
                            _driveId = bak;
                    }
                    catch (Exception ex)
                    {
                        _driveNote = "资源盘 id 未取到：" + (ex.Message ?? "");
                    }
                }
                if (!string.IsNullOrEmpty(rid))
                    _resourceDriveId = rid;

                // 成功就省掉进网盘时的等待，失败也只记一笔不阻断登录
                // （分享下载不需要设备签名，不该因为签名失败就登不进来）。
                DeviceSessionNote = "";
                try
                {
                    await EnsureDeviceSessionAsync(cancel).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // 资源盘提示更关键，别被设备会话的错误盖掉
                    if (string.IsNullOrEmpty(_driveNote))
                        DeviceSessionNote = ex.Message ?? "";
                }

                _lastError = "";
                LoginState = PanLoginState.Ok(nick);
                return (true, nick);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                // 调用方主动取消（切账号/关窗口）—— 不是登录态问题，原样抛给上层。
                throw;
            }
            catch (OperationCanceledException)
            {
                // 不是我们取消的 → HttpClient 超时（.NET Framework 里超时也抛
                _lastError = "校验超时（网络慢或连不上阿里云盘接口），请稍后重试";
                LoginState = PanLoginState.NetworkUnreachable(_lastError);
                return (false, "");
            }
            catch (Exception ex)
            {
                // 不再静默：失败原因留给界面显示（此前 catch {} 吞掉一切，
                // 用户点「验证登录态」只会看到界面毫无反应）。
                _lastError = ex.Message ?? "";
                LoginState = PanLoginClassifier.FromAliyunException(ex);
                return (false, "");
            }
        }

        // ---------------- 设备会话 ----------------

        /// <summary>确保设备会话有效（必要时 create_session 重签）。</summary>
        private async Task EnsureDeviceSessionAsync(CancellationToken cancel)
        {
            if (!string.IsNullOrEmpty(_deviceSignature)
                && DateTime.UtcNow < _deviceSessionExpiresAt.AddSeconds(-60))
                return;

            await EnsureAccessTokenAsync(cancel).ConfigureAwait(false);

            bool identityCreated = false;
            if (string.IsNullOrEmpty(_devicePrivateKey))
            {
                _devicePrivateKey = AliyunSignature.NewPrivateKeyHex();
                identityCreated = true;
            }
            if (string.IsNullOrEmpty(_deviceId))
            {
                _deviceId = NewHexId();
                identityCreated = true;
            }

            // 新生成的设备身份立刻交给宿主落盘：下次启动必须复用同一台设备，
            // 否则每次登录都会在阿里后台新增一台（上限 10 台）。
            var created = DeviceIdentityCreated;
            if (identityCreated && created != null)
            {
                try { created(_deviceId, _devicePrivateKey); }
                catch
                {
                    // 落盘失败只影响下次能否复用设备，不该阻断本次登录。
                }
            }

            // user_id 是签名摘要的一部分，必须先拿到
            if (string.IsNullOrEmpty(_userId))
            {
                var me = await PostJsonAsync(_apiBase + "/v2/user/get",
                    new Dictionary<string, object>(), _accessToken, cancel).ConfigureAwait(false);
                string uid = PanJson.AsString(PanJson.Get(me, "user_id")) ?? "";
                if (string.IsNullOrEmpty(uid))
                    throw new QuarkApiException(
                        "阿里云盘未返回账号标识（user_id），无法建立设备会话，请重新登录。");
                _userId = uid;

                string did = PanJson.AsString(PanJson.Get(me, "default_drive_id")) ?? "";
                if (!string.IsNullOrEmpty(did))
                    _driveId = did;
            }

            AliyunSignatureResult signed;
            try
            {
                signed = AliyunSignature.Sign(_devicePrivateKey, _deviceId, _userId, 0);
            }
            catch (Exception ex)
            {
                throw new QuarkApiException("阿里云盘设备签名失败：" + ex.Message);
            }

            var body = new Dictionary<string, object>
            {
                { "deviceName", AliyunConstants.DeviceName },
                { "modelName", AliyunConstants.DeviceModel },
                { "pubKey", signed.PublicKey },
            };

            // create_session 本身也要带签名头（先用刚算出来的这一份）
            var res = await PostJsonAsync(_apiBase + AliyunConstants.DeviceSessionPath,
                body, _accessToken, cancel, null, _deviceId, signed.Signature).ConfigureAwait(false);

            if (!PanJson.AsBool(PanJson.Get(res, "result")))
            {
                string msg = PanJson.AsString(PanJson.Get(res, "message")) ?? "";
                throw new QuarkApiException("阿里云盘设备会话创建失败"
                    + (string.IsNullOrEmpty(msg) ? "（服务端未返回 result=true）" : "：" + msg)
                    + "。请到官网「登录设备」里清理后重新登录。");
            }

            _deviceSignature = signed.Signature;
            _deviceSessionExpiresAt = DateTime.UtcNow.AddMinutes(AliyunConstants.DeviceSessionMinutes);
        }

        /// <summary>生成 32 位十六进制随机 ID（设备 ID / 请求 ID）。</summary>
        private static string NewHexId()
        {
            var buf = new byte[16];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
                rng.GetBytes(buf);
            var sb = new StringBuilder(32);
            for (int i = 0; i < buf.Length; i++)
                sb.Append(buf[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>取分享的 share_token（带提取码）。</summary>
        public async Task<string> GetShareTokenAsync(string shareId, string passcode,
            CancellationToken cancel = default)
        {
            if (string.IsNullOrEmpty(shareId))
                throw new QuarkApiException("阿里云盘分享 ID 为空。");

            string cached;
            if (_shareTokens.TryGetValue(shareId, out cached) && !string.IsNullOrEmpty(cached))
                return cached;

            var body = new Dictionary<string, object>
            {
                { "share_id", shareId },
                { "share_pwd", passcode ?? "" },
            };

            var res = await PostJsonAsync(_apiBase + "/v2/share_link/get_share_token",
                body, null, cancel).ConfigureAwait(false);

            string token = PanJson.AsString(PanJson.Get(res, "share_token"));
            if (string.IsNullOrEmpty(token))
            {
                string msg = PanJson.AsString(PanJson.Get(res, "message")) ?? "未返回 share_token";
                string code = PanJson.AsString(PanJson.Get(res, "code")) ?? "";
                string hint = null;
                if (code.IndexOf("NotFound.ShareLink", StringComparison.OrdinalIgnoreCase) >= 0)
                    hint = "分享链接已失效、被取消，或 share_id 抄错了。";
                else if (msg.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0
                         || msg.IndexOf("密码", StringComparison.Ordinal) >= 0)
                    hint = "提取码不正确。";

                throw new QuarkApiException("阿里云盘获取分享凭证失败：" + msg
                    + (string.IsNullOrEmpty(hint) ? "" : "（" + hint + "）"));
            }

            _shareTokens[shareId] = token;
            return token;
        }

        // ---------------- 分享列目录 ----------------

        /// <summary>把上层传来的父目录 ID 归一成阿里云盘认的值。</summary>
        private static string NormalizeShareParent(string parentFid)
        {
            if (string.IsNullOrEmpty(parentFid))
                return "root";
            if (parentFid == "0")
                return "root";
            return parentFid;
        }


        /// <summary>列出分享目录（免转存第一步）。</summary>
        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            if (shareRef == null)
                throw new QuarkApiException("分享引用为空。");

            string shareToken = await GetShareTokenAsync(shareRef.ShareId, shareRef.Passcode, cancel)
                .ConfigureAwait(false);

            var merged = new List<PanFileEntry>();
            string marker = "";

            // 上层（MainWindow）对夸克/UC 习惯用 "0"，若原样透传进来这里必须兜底，
            // 否则 parent_file_id="0" 会让第一层目录直接报错（"文件不存在"）。
            string parent = NormalizeShareParent(parentFid);

            for (int page = 0; page < 100; page++)
            {
                var body = new Dictionary<string, object>
                {
                    { "share_id", shareRef.ShareId },
                    { "parent_file_id", parent },
                    { "limit", AliyunConstants.PageSize },
                    { "marker", marker ?? "" },
                    { "all", false },
                    { "fields", "*" },
                    { "url_expire_sec", 14400 },
                    { "order_by", "name" },
                    { "order_direction", "ASC" },
                    { "image_thumbnail_process", "image/resize,w_160/format,jpeg" },
                    { "image_url_process", "image/resize,w_1920/format,jpeg" },
                    { "video_thumbnail_process", "video/snapshot,t_1000,f_jpg,ar_auto,w_300" },
                };

                var res = await PostJsonAsync(
                    // 分享列目录的专用路径是 /adrive/v2/file/list_by_share。
                    _apiBase + "/adrive/v2/file/list_by_share",
                    body, null, cancel, shareToken).ConfigureAwait(false);

                var items = PanJson.AsArray(PanJson.Get(res, "items"));
                if (items == null || items.Length == 0)
                    break;

                foreach (var it in items)
                    merged.Add(NormalizeEntry(it));

                marker = PanJson.AsString(PanJson.Get(res, "next_marker")) ?? "";
                if (string.IsNullOrEmpty(marker))
                    break;
            }

            return merged;
        }

        /// <summary>轻量探测分享是否还有效：**只换 share_token**，不列目录。</summary>
        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            if (shareRef == null || string.IsNullOrEmpty(shareRef.ShareId))
                return new ShareProbeResult { Status = ShareProbeStatus.Unknown, Reason = "分享 ID 为空" };

            try
            {
                string token = await GetShareTokenAsync(shareRef.ShareId, shareRef.Passcode ?? "", cancel)
                    .ConfigureAwait(false);
                if (string.IsNullOrEmpty(token))
                {
                    // 2026-12-04：换不到凭证**不能**直接判「链接已失效」——
                    // 限流/风控/服务端抖动都可能返回空。错标失效会让用户白重找一遍链接。
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Unknown,
                        Reason = "阿里云盘暂时判断不了（换不到分享凭证），过会儿再试",
                    };
                }
                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (QuarkApiException ex)
            {
                // 2026-12-04：原来这里**任何** QuarkApiException 都判「已失效」——
                return GeZi.Core.Support.ShareProbeClassifier.FromApiException(ex, "阿里云盘");
            }
            catch (Exception)
            {
                return new ShareProbeResult
                {
                    Status = ShareProbeStatus.Unknown,
                    Reason = "网络没通，暂时判断不了",
                };
            }
        }

        /// <summary>把阿里的报错翻成一句人话。</summary>
        private static string DescribeProbeError(QuarkApiException ex)
        {
            string msg = ex != null && ex.Message != null ? ex.Message : "";
            if (msg.IndexOf("提取码", StringComparison.Ordinal) >= 0
                || msg.IndexOf("密码", StringComparison.Ordinal) >= 0
                || msg.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
                return "提取码不对";
            if (msg.IndexOf("失效", StringComparison.Ordinal) >= 0
                || msg.IndexOf("取消", StringComparison.Ordinal) >= 0
                || msg.IndexOf("不存在", StringComparison.Ordinal) >= 0)
                return "链接已失效";
            return "链接已失效或提取码不对";
        }

        // ---------------- 免转存取直链 ----------------

        /// <summary>免转存取直链：get_share_link_download_url，不保存到自己网盘。</summary>
        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            if (shareRef == null)
                throw new QuarkApiException("分享引用为空。");
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();

            string shareToken = await GetShareTokenAsync(shareRef.ShareId, shareRef.Passcode, cancel)
                .ConfigureAwait(false);

            var result = new List<DownloadLink>();
            string lastErr = null;

            foreach (var f in files)
            {
                // 转存出来的目录 id（本文件私有）。声明在 try 之外，catch 里才能清掉
                // 「转存成功、但后面抛异常」留下的副本（2026-12-04，与迅雷那处同一类泄漏）。
                string storedFolder = null;
                try
                {
                    // 🚨 顺序（2026-10-25 用户实测后调整）：**先转存，再免转存**。
                    // 旧顺序是「先试 get_share_link_download_url（免转存），失败才转存」，
                    string url = null;
                    // 免转存分支的原始响应，后面拼错误文案 / 兜底字段还要用（作用域要覆盖整个 try）。
                    object res = null;

                    var saved = await SaveShareFileAsync(shareRef, f, shareToken, cancel)
                        .ConfigureAwait(false);
                    url = saved.url;
                    storedFolder = saved.folderId;

                    if (string.IsNullOrEmpty(url))
                    {
                        // 兜底一：免转存直链（分享方允许时可用，但不写网盘）。
                        var body = new Dictionary<string, object>
                        {
                            { "share_id", shareRef.ShareId },
                            { "file_id", f.Fid },
                            { "expire_sec", AliyunConstants.DownloadUrlExpireSec },
                        };

                        // 410/404 时 PostJsonAsync 会抛，这里接住，交给下面的兜底路径。
                        try
                        {
                            res = await PostJsonAsync(
                                _apiBase + "/v2/file/get_share_link_download_url",
                                body, null, cancel, shareToken).ConfigureAwait(false);
                        }
                        catch (QuarkApiException)
                        {
                            res = null;
                        }

                        url = res == null
                            ? null
                            : (PanJson.AsString(PanJson.Get(res, "url"))
                               ?? PanJson.AsString(PanJson.Get(res, "download_url")));
                    }

                    if (string.IsNullOrEmpty(url))
                    {
                        // 最后一档：文件可能本来就在自己网盘里（用户手动转过）。
                        url = await TryOwnDriveDownloadUrlAsync(f.Fid, cancel).ConfigureAwait(false);
                    }

                    if (string.IsNullOrEmpty(url))
                    {
                        // 转存成功但最终没拿到直链 → 没有任何东西要下载，
                        // 临时目录必须**立刻**清掉，否则就永久留在用户网盘里了。
                        if (!string.IsNullOrEmpty(storedFolder))
                        {
                            try
                            {
                                await CleanupStoredAsync(new List<string> { storedFolder }, cancel)
                                    .ConfigureAwait(false);
                            }
                            catch { /* 转存副本的清理失败不改变本条「没拿到直链」的结论，但临时目录会留在用户网盘；线索只在 _lastError，下次登录校验就会清空它。 */ }
                        }

                        string msg = PanJson.AsString(PanJson.Get(res, "message")) ?? "未返回下载地址";
                        // 🚨 把转存阶段的真实原因拼进去。原先这里只写「未返回下载地址」，
                        if (!string.IsNullOrEmpty(_lastSaveError))
                            msg = _lastSaveError + "；免转存也失败：" + msg;
                        lastErr = string.Format("「{0}」取直链失败：{1}", f.Name, msg);
                        continue;
                    }

                    result.Add(new DownloadLink
                    {
                        Fid = f.Fid,
                        DownloadUrl = url,
                        Name = string.IsNullOrEmpty(f.Name)
                            ? (PanJson.AsString(PanJson.Get(res, "name")) ?? f.Fid)
                            : f.Name,
                        Size = f.Size > 0 ? f.Size : PanJson.AsLong(PanJson.Get(res, "size")),
                        // 🚨🚨 2026-11-14 修：这里原来是
                        Md5 = f.Md5,
                        Sha1 = !string.IsNullOrEmpty(f.Sha1)
                            ? f.Sha1
                            : PanJson.AsString(PanJson.Get(res, "content_hash")),
                        Sha256 = f.Sha256,
                        // 走了转存兜底才有值；下载结束由上层调 CleanupStoredAsync 删这个目录。
                        StoredId = storedFolder,
                    });
                }
                catch (Exception ex)
                {
                    // 而这份副本恰恰是取消时最该清的（否则永久留在用户网盘里）。
                    if (!string.IsNullOrEmpty(storedFolder))
                    {
                        try
                        {
                            await CleanupStoredAsync(new List<string> { storedFolder },
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        catch { /* 同上：用 None 取消标记清理，失败只让副本留在用户网盘；本条文件的失败文案里看不到「清理也失败了」。 */ }
                    }
                    lastErr = string.Format("「{0}」取直链失败：{1}", f.Name, ex.Message);
                }
            }

            if (result.Count == 0 && !string.IsNullOrEmpty(lastErr))
                throw new QuarkApiException(lastErr);

            return result;
        }

        /// <summary>兜底：用 access_token 调 get_download_url（需要已登录、且文件在自己网盘里）。</summary>
        private async Task<string> TryOwnDriveDownloadUrlAsync(string fileId, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(_refreshToken))
                return null;
            try
            {
                await EnsureAccessTokenAsync(cancel).ConfigureAwait(false);
                var body = new Dictionary<string, object>
                {
                    { "drive_id", RequireOwnDriveId() },
                    { "file_id", fileId },
                    { "expire_sec", AliyunConstants.DownloadUrlExpireSec },
                };
                var res = await PostJsonAsync(_apiBase + "/v2/file/get_download_url",
                    body, _accessToken, cancel).ConfigureAwait(false);
                return PanJson.AsString(PanJson.Get(res, "url"));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>把分享里的一个文件**真正转存**到自己网盘，再取它在自己网盘里的直链。</summary>
        /// <summary>确保网盘根目录下存在名为 的文件夹，返回它的 file_id。</summary>
        private async Task<string> EnsureRootFolderAsync(string name, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(name)) return null;

            if (string.Equals(name, _rootFolderCacheName, StringComparison.Ordinal)
                && !string.IsNullOrEmpty(_rootFolderCacheId))
            {
                return _rootFolderCacheId;
            }

            try
            {
                string found = await FindRootFolderAsync(name, cancel).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(found))
                {
                    _rootFolderCacheName = name;
                    _rootFolderCacheId = found;
                    return found;
                }

                var mkBody = new Dictionary<string, object>
                {
                    { "drive_id", RequireOwnDriveId() },
                    { "parent_file_id", "root" },
                    { "name", name },
                    { "type", "folder" },
                    { "check_name_mode", "refuse" },
                };
                var mkRes = await PostJsonAsync(_apiBase + AliyunConstants.FileCreatePath, mkBody,
                    _accessToken, cancel, null, _deviceId, _deviceSignature).ConfigureAwait(false);
                string fid = PanJson.AsString(PanJson.Get(mkRes, "file_id"));
                if (!string.IsNullOrEmpty(fid))
                {
                    _rootFolderCacheName = name;
                    _rootFolderCacheId = fid;
                    return fid;
                }

                // 创建失败可能是「同名已存在」（并发）→ 再找一次。
                string again = await FindRootFolderAsync(name, cancel).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(again))
                {
                    _rootFolderCacheName = name;
                    _rootFolderCacheId = again;
                }
                return again;
            }
            catch (Exception ex)
            {
                _lastSaveError = "阿里创建中转文件夹失败：" + ex.Message;
                return null;
            }
        }

        /// <summary>在网盘根目录按名字找文件夹，找不到返回 null。</summary>
        private async Task<string> FindRootFolderAsync(string name, CancellationToken cancel)
        {
            try
            {
                var body = new Dictionary<string, object>
                {
                    { "drive_id", RequireOwnDriveId() },
                    { "parent_file_id", "root" },
                    { "limit", 100 },
                    { "order_by", "name" },
                    { "order_direction", "ASC" },
                };
                var res = await PostJsonAsync(_apiBase + "/adrive/v3/file/list", body,
                    _accessToken, cancel, null, _deviceId, _deviceSignature).ConfigureAwait(false);
                var items = PanJson.AsArray(PanJson.Get(res, "items"));
                if (items == null) return null;
                foreach (var it in items)
                {
                    string n = PanJson.AsString(PanJson.Get(it, "name"));
                    string t = PanJson.AsString(PanJson.Get(it, "type"));
                    if (string.Equals(n, name, StringComparison.Ordinal)
                        && string.Equals(t, "folder", StringComparison.OrdinalIgnoreCase))
                    {
                        return PanJson.AsString(PanJson.Get(it, "file_id"));
                    }
                }
            }
            catch
            {
                // 找不到就当没有，交给创建逻辑
            }
            return null;
        }

        /// <returns>失败返回 (null, null) 或 (null, folderId)，不抛异常 —— 它只是兜底路径。</returns>
        /// <summary>自适应轮询的下一档等待：120 → 240 → 480 → 960 → 1000（封顶）。</summary>
        internal static int NextPollDelayMs(int current)
        {
            if (current <= 0) return 120;
            return current < 1000 ? Math.Min(current * 2, 1000) : 1000;
        }

        private async Task<(string url, string folderId)> SaveShareFileAsync(
            PanShareRef shareRef, PanFileEntry file, string shareToken, CancellationToken cancel)
        {
            string folderId = null;
            _lastSaveError = "";
            try
            {
                await EnsureAccessTokenAsync(cancel).ConfigureAwait(false);

                // 🚨🚨 盘 id 只在 ValidateAsync() 里取（/v2/user/get + driveMigrate），
                // 转存直接失败并报「阿里没有取到 drive_id」，用户看到就像"没登录"。
                if (string.IsNullOrEmpty(OwnDriveId))
                {
                    try { await ValidateAsync(cancel).ConfigureAwait(false); }
                    catch { /* 补取 drive_id 只是尽力：失败（含已取消）不抛，由下面的空值判断给出确定结论；原因留在 LoginState / LastError。 */ }
                }

                if (string.IsNullOrEmpty(OwnDriveId))
                {
                    _lastSaveError = "阿里没有取到 drive_id（资源盘/备份盘都为空），无法转存。";
                    return (null, null);
                }

                // 🚨 2026-11-03 改成分两层（用户要求「转存文件夹名统一为 GeZi」）：
                // 好处是并发不冲突，坏处是**清理一旦失败就在根目录堆垃圾**，
                string parentFid = await EnsureRootFolderAsync(AliyunConstants.TransitFolderName, cancel)
                    .ConfigureAwait(false);
                if (string.IsNullOrEmpty(parentFid))
                {
                    _lastSaveError = "阿里无法创建 GeZi 中转文件夹（根目录无写权限？）";
                    return (null, null);
                }

                string folderName = "t_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                var mkBody = new Dictionary<string, object>
                {
                    { "drive_id", RequireOwnDriveId() },
                    { "parent_file_id", parentFid },
                    { "name", folderName },
                    { "type", "folder" },
                    { "check_name_mode", "refuse" },
                };
                var mkRes = await PostJsonAsync(_apiBase + AliyunConstants.FileCreatePath, mkBody,
                    _accessToken, cancel, null, _deviceId, _deviceSignature).ConfigureAwait(false);
                folderId = PanJson.AsString(PanJson.Get(mkRes, "file_id"));
                if (string.IsNullOrEmpty(folderId))
                {
                    // 🚨 不能静默返回 —— 建不出目录就没有任何东西可下，原因必须留痕。
                    _lastSaveError = "阿里建临时目录失败：" + DescribeError(mkRes);
                    return (null, null);
                }

                // 🚨 必须走批量网关 /adrive/v4/batch（内层 url = "/file/copy"）。
                var cpBody = new Dictionary<string, object>
                {
                    { "share_id", shareRef.ShareId },
                    { "file_id", file.Fid },
                    { "to_drive_id", RequireOwnDriveId() },
                    { "to_parent_file_id", folderId },
                    { "auto_rename", true },
                };
                // 于是「没转存却拿不相干的 file_id 去取链」，报出来还是「转存成功但取直链失败」。
                var beforeIds = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    var before = await ListOwnDirAsync(folderId, cancel).ConfigureAwait(false);
                    foreach (var e in before)
                        if (!e.IsDir) beforeIds.Add(e.Fid);
                }
                catch
                {
                    // 快照失败不影响主流程：下面的判据退化成名字匹配
                }

                var cpRes = await PostBatchAsync(AliyunConstants.FileCopyPath, cpBody, shareToken, cancel)
                    .ConfigureAwait(false);
                string savedId = PanJson.AsString(PanJson.Get(cpRes, "file_id"));

                // 🚨 2026-12-04（优化，四网盘等价）：原来固定 1 秒一次、最多 15 次 ——
                string finalId = null;
                int pollDelayMs = 120;
                bool firstPoll = true;
                var pollClock = System.Diagnostics.Stopwatch.StartNew();
                while (string.IsNullOrEmpty(finalId) && pollClock.ElapsedMilliseconds < 15000)
                {
                    if (!firstPoll)
                        await Task.Delay(pollDelayMs, cancel).ConfigureAwait(false);
                    firstPoll = false;

                    var entries = await ListOwnDirAsync(folderId, cancel).ConfigureAwait(false);
                    foreach (var e in entries)
                    {
                        if (e.IsDir) continue;
                        // 新增的才算本次转存的成果（快照拿不到时 beforeIds 为空，等于旧行为）
                        if (beforeIds.Count > 0 && beforeIds.Contains(e.Fid)) continue;
                        if (!string.IsNullOrEmpty(savedId)
                            && string.Equals(e.Fid, savedId, StringComparison.Ordinal))
                        {
                            finalId = e.Fid;
                            break;
                        }
                        if (string.Equals(e.Name, file.Name, StringComparison.Ordinal))
                        {
                            finalId = e.Fid;
                            break;
                        }
                    }

                    pollDelayMs = NextPollDelayMs(pollDelayMs);
                }

                // 报出来还是「转存成功但取直链失败」，把用户往错的方向带（2026-12-05 用户查证）。
                if (string.IsNullOrEmpty(finalId))
                {
                    var entries = await ListOwnDirAsync(folderId, cancel).ConfigureAwait(false);
                    string freshId = null;
                    string freshName = null;
                    int freshCount = 0;
                    foreach (var e in entries)
                    {
                        if (e.IsDir) continue;
                        if (beforeIds.Count > 0 && beforeIds.Contains(e.Fid)) continue;
                        freshId = e.Fid;
                        freshName = e.Name;
                        freshCount++;
                    }

                    // 拿它去取链又拿不到，最后报「转存成功但取直链失败」—— 这句话误导了用户三次。
                    if (freshCount >= 1 && string.Equals(freshName, file.Name, StringComparison.Ordinal))
                        finalId = freshId;
                    else
                    {
                        _lastSaveError = "阿里转存没成功：中转目录里没有出现与源文件同名的新文件"
                            + "（share_id " + shareRef.ShareId + "，源 file_id " + file.Fid
                            + "，目录里新增 " + freshCount + " 个）";
                        return (null, folderId);
                    }
                }

                if (string.IsNullOrEmpty(finalId))
                    return (null, folderId);   // 目录已建出来，交给上层按终态清理

                // ④ 取自有盘直链（三代接口依次尝试，见 FetchOwnDownloadUrlAsync）
                string url = await FetchOwnDownloadUrlAsync(finalId, cancel).ConfigureAwait(false);
                return (url, folderId);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 🚨 但异常文本**必须留痕**，否则界面只会显示一句误导性的
                _lastSaveError = "阿里转存异常：" + ex.Message;
                // 缓存的 GeZi 目录 id 可能已经失效（被用户删掉/换了账号）：
                // 清掉，让下一个文件重新解析，而不是拿死 id 继续失败。
                InvalidateRootFolderCache();
                return (null, folderId);
            }
        }


        /// <summary>走阿里批量网关 /adrive/v4/batch 执行一次文件操作，返回内层响应的 body。</summary>
        private async Task<object> PostBatchAsync(string innerPath, object innerBody,
            string shareToken, CancellationToken cancel)
        {
            var request = new Dictionary<string, object>
            {
                { "id", "0" },
                { "method", "POST" },
                { "url", innerPath },
                { "headers", new Dictionary<string, object> { { "Content-Type", "application/json" } } },
                { "body", innerBody },
            };
            var batchBody = new Dictionary<string, object>
            {
                { "resource", "file" },
                { "requests", new List<object> { request } },
            };

            var batchRes = await PostJsonAsync(_apiBase + AliyunConstants.BatchPath, batchBody,
                _accessToken, cancel, shareToken, _deviceId, _deviceSignature).ConfigureAwait(false);

            var replies = PanJson.AsArray(PanJson.Get(batchRes, "responses"));
            if (replies == null || replies.Length == 0)
                throw new QuarkApiException("阿里批量接口没有返回 responses：" + DescribeError(batchRes));

            var reply = replies[0];
            int status = PanJson.AsInt(PanJson.Get(reply, "status"));
            object body = PanJson.Get(reply, "body");
            if (status < 200 || status >= 300)
            {
                throw new QuarkApiException(string.Format("阿里批量操作失败（HTTP {0}）：{1}",
                    status, DescribeError(body)));
            }

            await WaitAsyncTaskAsync(body, cancel).ConfigureAwait(false);
            return body;
        }


        /// <summary>若响应体带 async_task_id，轮询 /v2/async_task/get 直到 succeed。</summary>
        private async Task WaitAsyncTaskAsync(object body, CancellationToken cancel)
        {
            string taskId = PanJson.AsString(PanJson.Get(body, "async_task_id"));
            if (string.IsNullOrEmpty(taskId))
                return;

            for (int attempt = 0; attempt < 80; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                if (attempt > 0)
                    await Task.Delay(500, cancel).ConfigureAwait(false);

                var res = await PostJsonAsync(_apiBase + AliyunConstants.AsyncTaskGetPath,
                    new Dictionary<string, object> { { "async_task_id", taskId } },
                    _accessToken, cancel, null, _deviceId, _deviceSignature).ConfigureAwait(false);

                string state = (PanJson.AsString(PanJson.Get(res, "state")) ?? "").ToLowerInvariant();
                if (state == "succeed" || state == "success")
                    return;
                if (state == "failed" || state == "fail" || state == "cancelled")
                {
                    throw new QuarkApiException("阿里异步任务失败："
                        + (PanJson.AsString(PanJson.Get(res, "message")) ?? state));
                }
            }
            throw new QuarkApiException("阿里转存任务长时间未完成（异步任务超时）。");
        }


        /// <summary>把服务端错误响应压成一句人话（message / code / 原文兜底）。</summary>
        private static string DescribeError(object res)
        {
            if (res == null) return "无响应";
            string msg = PanJson.AsString(PanJson.Get(res, "message"));
            string code = PanJson.AsString(PanJson.Get(res, "code"));
            if (!string.IsNullOrEmpty(msg) && !string.IsNullOrEmpty(code))
                return msg + "（" + code + "）";
            if (!string.IsNullOrEmpty(msg)) return msg;
            if (!string.IsNullOrEmpty(code)) return code;
            try
            {
                string raw = PanJson.Serialize(res);
                if (raw != null && raw.Length > 300) raw = raw.Substring(0, 300);
                return raw ?? "无响应";
            }
            catch { return "无响应"; }
        }
        /// <summary>诊断出口（取链部分失败等），由上层挂到日志（只进 GeZi.log 与诊断包）。</summary>
        public static Action<string> DiagSink { get; set; }

        private static void Report(string msg)
        {
            try
            {
                Action<string> sink = DiagSink;
                if (sink != null)
                    sink(msg);
            }
            catch
            {
                // 诊断通道坏了不能影响取链
            }
        }


        /// <summary>取自己网盘内文件的直链。</summary>
        /// <summary>从 get_download_url 的响应里取直链。</summary>
        private static string PickDownloadUrl(object res)
        {
            // 2026-12-05（参考 aliyunpan / alist）：PDS 与 OpenAPI 返回的是 `cdn_url`，
            // 老接口只有 `url`/`internal_url`。三个字段都认，避免"有链但当成空"。
            string url = PanJson.AsString(PanJson.Get(res, "cdn_url"));
            if (!string.IsNullOrEmpty(url)) return url;
            url = PanJson.AsString(PanJson.Get(res, "url"));
            if (!string.IsNullOrEmpty(url)) return url;
            return PanJson.AsString(PanJson.Get(res, "internal_url"));
        }


        /// <summary>取自有盘文件的直链，按三代接口依次尝试。</summary>
        private async Task<string> FetchOwnDownloadUrlAsync(string fileId, CancellationToken cancel)
        {
            var body = new Dictionary<string, object>
            {
                { "drive_id", RequireOwnDriveId() },
                { "file_id", fileId },
                { "expire_sec", AliyunConstants.DownloadUrlExpireSec },
            };

            string lastErr = null;

            // ① 老接口（小文件一直可用）
            try
            {
                var res = await PostJsonAsync(_apiBase + AliyunConstants.OwnDownloadUrlPath, body,
                    _accessToken, cancel, null, _deviceId, _deviceSignature).ConfigureAwait(false);
                string url = PickDownloadUrl(res);
                if (!string.IsNullOrEmpty(url)) return url;
                lastErr = DescribeError(res);
            }
            catch (Exception ex) { lastErr = ex.Message; }

            // ② PDS 域名（domain_id 从 user/get 取；拿不到就跳过）
            try
            {
                if (!string.IsNullOrEmpty(_domainId))
                {
                    string pds = "https://" + _domainId + ".api.aliyunpds.com/v2/file/get_download_url";
                    var res = await PostJsonAsync(pds, body, _accessToken, cancel, null,
                        _deviceId, _deviceSignature).ConfigureAwait(false);
                    string url = PickDownloadUrl(res);
                    if (!string.IsNullOrEmpty(url)) return url;
                    lastErr = lastErr ?? DescribeError(res);
                }
            }
            catch (Exception ex) { lastErr = lastErr ?? ex.Message; }

            // ③ OpenAPI（需要 openapi 权限的 token；拿不到时不影响前两条的结果）
            try
            {
                var res = await PostJsonAsync(_apiBase + "/adrive/v1.0/openFile/getDownloadUrl", body,
                    _accessToken, cancel, null, _deviceId, _deviceSignature).ConfigureAwait(false);
                string url = PickDownloadUrl(res);
                if (!string.IsNullOrEmpty(url)) return url;
                lastErr = lastErr ?? DescribeError(res);
            }
            catch (Exception ex) { lastErr = lastErr ?? ex.Message; }

            _lastSaveError = "阿里三种取链接口都没返回直链"
                + "（老接口/阿里 PDS/OpenAPI 均失败；文件 file_id " + fileId
                + "）：" + (lastErr ?? "空响应");
            return null;
        }


        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();

            PanLoginGuard.RequireLogin(PanKind.Aliyun, HasLoginCredential, "获取自有文件直链");
            await EnsureAccessTokenAsync(cancel).ConfigureAwait(false);

            // 2026-12-04：串行 → 有限并发（4 路），并让每个文件独立成败。
            // 阿里只能一个 file_id 一发（没有批量取直链的接口），见 LinkFetchFanout 的说明。
            string lastErr = null;
            var links = await LinkFetchFanout.RunAsync(files,
                async f =>
                {
                    string url = await FetchOwnDownloadUrlAsync(f.Fid, cancel).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(url))
                        return null;

                    return new DownloadLink
                    {
                        Fid = f.Fid,
                        DownloadUrl = url,
                        Name = f.Name,
                        Size = f.Size,
                        Md5 = f.Md5,
                        Sha1 = f.Sha1,
                        Sha256 = f.Sha256,
                    };
                },
                (f, ex) =>
                {
                    // 只留第一条：失败原因通常完全相同（风控/过期），全拼上去界面放不下
                    if (lastErr == null)
                        lastErr = string.Format("「{0}」取直链失败：{1}", f.Name, ex.Message);
                },
                cancel).ConfigureAwait(false);

            // 部分失败必须留痕：原来串行版是静默 continue，用户看到「只下了一半」却不知道为什么。
            if (links.Count < files.Count && lastErr != null)
                Report("[取链] 阿里 " + (files.Count - links.Count) + "/" + files.Count + " 个文件没拿到直链：" + lastErr);
            return links;
        }

        /// <summary>清理「为取直链而转存」的临时文件/目录（下载任务进入终态后由上层调用）。</summary>
        /// <summary>把文件从用户网盘删除（进回收站）。</summary>
        public async Task DeleteFilesAsync(IList<string> fileIds, CancellationToken cancel = default)
        {
            if (fileIds == null || fileIds.Count == 0)
                return;

            PanLoginGuard.RequireLogin(PanKind.Aliyun, HasLoginCredential, "删除网盘文件");
            await EnsureAccessTokenAsync(cancel).ConfigureAwait(false);

            // 先删一遍；失败的收集起来，最后统一抛 —— 不能删一半就静默返回。
            var failed = new List<string>();
            string firstError = null;
            foreach (string id in fileIds)
            {
                if (string.IsNullOrEmpty(id) || id == "root")
                    continue;
                try
                {
                    var body = new Dictionary<string, object>
                    {
                        { "drive_id", RequireOwnDriveId() },
                        { "file_id", id },
                    };
                    await PostJsonAsync(_apiBase + AliyunConstants.RecyclebinTrashPath, body,
                        _accessToken, cancel, null, _deviceId, _deviceSignature).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed.Add(id);
                    if (firstError == null) firstError = ex.Message;
                }
            }

            if (failed.Count > 0)
            {
                throw new QuarkApiException("删除失败 " + failed.Count + "/" + fileIds.Count
                    + " 项：" + (firstError ?? "未知原因"));
            }
        }


        public async Task CleanupStoredAsync(IList<string> storedIds, CancellationToken cancel = default)
        {
            if (storedIds == null || storedIds.Count == 0)
                return;

            try
            {
                await EnsureAccessTokenAsync(cancel).ConfigureAwait(false);

                foreach (string id in storedIds)
                {
                    // 根目录绝不能删。
                    if (string.IsNullOrEmpty(id) || id == "root")
                        continue;

                    var body = new Dictionary<string, object>
                    {
                        { "drive_id", RequireOwnDriveId() },
                        { "file_id", id },
                    };
                    await PostJsonAsync(_apiBase + AliyunConstants.RecyclebinTrashPath, body,
                        _accessToken, cancel, null, _deviceId, _deviceSignature).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _lastError = "清理转存临时文件失败：" + ex.Message;
            }
        }

        // ---------------- 自有网盘浏览 ----------------

        /// <summary>列出自己网盘某个目录下的条目（ 空/"0" = 根目录）。</summary>
        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(PanKind.Aliyun, HasLoginCredential, "读取网盘目录");
            await EnsureDeviceSessionAsync(cancel).ConfigureAwait(false);

            if (string.IsNullOrEmpty(OwnDriveId))
                throw new QuarkApiException(
                    "阿里云盘未取到 drive_id，无法列目录。请点「验证登录态」后重试；仍失败请重新登录。");

            var result = new List<QuarkFileEntry>();
            string marker = "";
            // 上限 200 页 × 200 条，防止服务端异常时死循环（正常目录远达不到）。
            for (int page = 0; page < 200; page++)
            {
                var body = new Dictionary<string, object>
                {
                    { "drive_id", RequireOwnDriveId() },
                    { "parent_file_id", string.IsNullOrEmpty(parentId) || parentId == "0" ? "root" : parentId },
                    { "limit", AliyunConstants.OwnPageSize },
                    { "all", false },
                    { "fields", "*" },
                    { "url_expire_sec", AliyunConstants.DownloadUrlExpireSec },
                    { "order_by", "name" },
                    { "order_direction", "ASC" },
                };
                if (!string.IsNullOrEmpty(marker))
                    body["marker"] = marker;

                var res = await PostJsonAsync(_apiBase + AliyunConstants.OwnFileListPath, body,
                    _accessToken, cancel, null, _deviceId, _deviceSignature).ConfigureAwait(false);

                var items = PanJson.Get(res, "items") as IList<object>;
                if (items != null)
                {
                    foreach (var it in items)
                    {
                        string type = PanJson.AsString(PanJson.Get(it, "type")) ?? "";
                        result.Add(new QuarkFileEntry
                        {
                            Fid = PanJson.AsString(PanJson.Get(it, "file_id")) ?? "",
                            Name = PanJson.AsString(PanJson.Get(it, "name")) ?? "",
                            Size = PanJson.AsLong(PanJson.Get(it, "size")),
                            IsDir = string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase),
                            // 自有文件不需要 share_fid_token；留空让下载器走 GetOwnDownloadLinksAsync
                            Token = "",
                        });
                    }
                }

                marker = PanJson.AsString(PanJson.Get(res, "next_marker")) ?? "";
                if (string.IsNullOrEmpty(marker))
                    break;
            }
            return result;
        }

        /// <summary>查容量用量：/v2/databox/get_personal_info（**必须带设备签名**）。</summary>
        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            try
            {
                await EnsureDeviceSessionAsync(cancel).ConfigureAwait(false);

                var res = await PostJsonAsync(_apiBase + AliyunConstants.SpaceInfoPath,
                    new Dictionary<string, object>(), _accessToken, cancel,
                    null, _deviceId, _deviceSignature).ConfigureAwait(false);

                var space = PanJson.Get(res, "personal_space_info") ?? res;
                var info = new PanSpaceInfo
                {
                    Used = PanJson.AsLong(PanJson.Get(space, "used_size")),
                    Total = PanJson.AsLong(PanJson.Get(space, "total_size")),
                };
                if (info.Total > 0)
                    _lastError = "";
                else
                    _lastError = "阿里云盘容量接口未返回数据（可能需重新登录）";
                return info;
            }
            catch (Exception ex)
            {
                // 容量拿不到不该让账号卡片变成错误页 —— 返回 0 让界面显示"未知"，
                // 但把原因记进 _lastError，便于用户点「验证登录态」时看到线索。
                _lastError = "容量获取失败：" + (ex.Message ?? "");
                return new PanSpaceInfo();
            }
        }

        // ---------------- HTTP ----------------

        /// <summary>POST JSON 到阿里接口，失败抛 。</summary>
        private async Task<object> PostJsonAsync(string url, object body, string accessToken,
            CancellationToken cancel, string shareToken = null,
            string deviceId = null, string signature = null,
            bool allowTokenRefresh = true)
        {
            const int maxAttempts = 4;
            string payload = PanJson.Serialize(body);
            // 401 后最多换一次令牌再重试，避免反复换导致死循环（refresh_token 单次有效，换多了更糟）。
            bool refreshedOnce = false;

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                {
                    req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                    req.Headers.TryAddWithoutValidation("User-Agent", AliyunConstants.ApiUa);
                    req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                    req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                    req.Headers.TryAddWithoutValidation("Referer", AliyunConstants.Referer);
                    req.Headers.TryAddWithoutValidation("Origin", AliyunConstants.Origin);
                    req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
                    req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
                    req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
                    req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");

                    if (!string.IsNullOrEmpty(accessToken))
                        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
                    if (!string.IsNullOrEmpty(shareToken))
                        req.Headers.TryAddWithoutValidation(AliyunConstants.ShareTokenHeader, shareToken);

                    // 设备签名头：阿里新版按它校验「网页版客户端 + 已登记设备」。
                    // 缺了它，列目录/容量接口会直接回 DeviceSessionSignatureInvalid。
                    if (!string.IsNullOrEmpty(deviceId))
                    {
                        req.Headers.TryAddWithoutValidation("X-Device-Id", deviceId);
                        req.Headers.TryAddWithoutValidation("X-Canary", AliyunConstants.Canary);
                        req.Headers.TryAddWithoutValidation("X-Request-Id", NewHexId());
                    if (!string.IsNullOrEmpty(signature))
                        req.Headers.TryAddWithoutValidation("X-Signature", signature);
                }

                    using (var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                    {
                        string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                        if (!resp.IsSuccessStatusCode)
                        {
                            // 把服务端的 code/message 抽出来，别把整段 JSON 糊到用户脸上
                            var err = PanJson.Deserialize(text);
                            string emsg = PanJson.AsString(PanJson.Get(err, "message"));
                            string ecode = PanJson.AsString(PanJson.Get(err, "code")) ?? "";

                            // 🚨 401（以及明确说令牌有问题的 403）：服务端已经判本地令牌失效。
                            // 我们最长会拿着死令牌硬撞到推算的过期时间（近 2 小时），期间所有操作全失败。
                            bool tokenRejected = (int)resp.StatusCode == 401
                                || ((int)resp.StatusCode == 403
                                    && ecode.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0);
                            if (tokenRejected && !refreshedOnce && allowTokenRefresh
                                && !string.IsNullOrEmpty(accessToken))
                            {
                                refreshedOnce = true;
                                _accessToken = null;
                                _accessTokenExpiresAt = DateTime.MinValue;
                                try
                                {
                                    await EnsureAccessTokenAsync(cancel).ConfigureAwait(false);
                                    accessToken = _accessToken;
                                    continue;
                                }
                                catch (QuarkApiException)
                                {
                                    // 换不到就按下面的原始错误报出去，别再重试
                                }
                            }

                            // 限流 / 服务端临时故障 → 退避重试，不要立刻判死刑
                            bool retriable = (int)resp.StatusCode == 429
                                             || (int)resp.StatusCode >= 500
                                             || ecode.IndexOf("BlockException", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (retriable && attempt < maxAttempts)
                            {
                                await Task.Delay(1000 * (1 << (attempt - 1)), cancel).ConfigureAwait(false);
                                continue;
                            }

                            // 把 HTTP 状态与业务码一并带上：上层要据此区分
                            if (retriable)
                            {
                                throw new QuarkApiException(string.Format(
                                    "阿里云盘限流（{0}）：{1}。稍等一会儿再试，或减少同时进行的操作。",
                                    ecode, string.IsNullOrEmpty(emsg) ? "请求过于频繁" : emsg),
                                    ecode, null, (int)resp.StatusCode);
                            }

                            if (!string.IsNullOrEmpty(emsg))
                            {
                                throw new QuarkApiException(string.Format(
                                    "阿里云盘返回错误（{0}）：{1}", ecode, emsg),
                                    ecode, null, (int)resp.StatusCode);
                            }
                            throw new QuarkApiException(string.Format(
                                "阿里云盘接口返回 HTTP {0}：{1}",
                                (int)resp.StatusCode, Truncate(text, 200)),
                                ecode, null, (int)resp.StatusCode);
                        }

                        var obj = PanJson.Deserialize(text);
                        if (obj == null)
                            throw new QuarkApiException("阿里云盘接口返回无法解析：" + Truncate(text, 200));
                        return obj;
                    }
                }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (QuarkApiException)
                {
                    throw;
                }
                catch (Exception ex) when (GeZi.Core.Support.RetryPolicy.IsTransportIo(ex))
                {
                    // 连接层抖动（DNS、连接被重置、TLS 失败）直接抛给用户 ——
                    if (attempt >= maxAttempts)
                        throw;

                    Report(string.Format("阿里接口网络异常（{0}），第 {1}/{2} 次失败，退避后重试",
                        ex.GetType().Name, attempt, maxAttempts));
                    await GeZi.Core.Support.RetryPolicy.BackoffAsync(attempt, cancel).ConfigureAwait(false);
                }
            }
        }

        private static PanFileEntry NormalizeEntry(object it)
        {
            var d = PanJson.AsDict(it);
            if (d == null)
                return new PanFileEntry { Fid = "", Name = "", Size = 0 };

            string type = PanJson.AsString(PanJson.Get(d, "type")) ?? "";
            return new PanFileEntry
            {
                Fid = PanJson.AsString(PanJson.Get(d, "file_id")) ?? "",
                Name = PanJson.AsString(PanJson.Get(d, "name")) ?? "",
                Size = PanJson.AsLong(PanJson.Get(d, "size")),
                IsDir = string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase),
                Token = PanJson.AsString(PanJson.Get(d, "file_id")) ?? "",
                // 阿里的 content_hash 通常是 sha1，这里按 sha1 存；下载完成后按它校验
                Sha1 = PanJson.AsString(PanJson.Get(d, "content_hash")),
            };
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _http.Dispose(); } catch { /* Client / Handler 释放失败没有补救动作，且连接已不再使用，Dispose 不应抛。 */ }
            try { _handler.Dispose(); } catch { /* 同上：Handler 释放失败无补救。 */ }
        }
    }
}