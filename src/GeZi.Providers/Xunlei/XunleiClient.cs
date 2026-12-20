// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Core.Api;
using GeZi.Providers.Shared;

namespace GeZi.Providers.Xunlei
{
    /// <summary>迅雷云盘客户端（免转存取直链）。</summary>
    public sealed class XunleiClient : IPanProvider, IPanLoginStateSource
    {
        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly string _apiBase;
        /// <summary>captcha 盾主机（默认官方地址；自检时指向 mock 服务器）。</summary>
        private readonly string _authBase;

        /// <summary>网页路线取验证码的钩子（由 UI 层注入）。</summary>
        public Func<string, Task<(string captcha, string deviceId, string altDeviceId)>> CaptchaRefresher;

        private readonly string _panToken;
        private string _captchaToken;

        /// <summary>申请 captcha 的互斥闸门。</summary>
        private readonly System.Threading.SemaphoreSlim _captchaGate =
            new System.Threading.SemaphoreSlim(1, 1);

        /// <summary>最近一次申请 captcha 失败的原因（空 = 成功或还没试过）。</summary>
        private string _lastCaptchaError = "";

        private string _accountName = "";
        /// <summary>账号头像 URL（/drive/v1/about 里的头像字段），取不到为空串。</summary>
        private string _avatarUrl = "";
        /// <summary>最近一次校验失败的原因，供界面显示（成功时为空串）。</summary>
        private string _lastError = "";
        private string _deviceId;
        /// <summary>请求里用的 client_id，从 pan_token 的 JWT aud 解析。</summary>
        private string _clientId = "";
        /// <summary>从 access_token(JWT) 解析出的用户 ID，captcha/init 的 meta 需要它。</summary>
        private string _userId = "";
        /// <summary>分享的 pass_code_token（按 share_id 缓存）。</summary>
        private readonly Dictionary<string, string> _sharePassCodeTokens =
            new Dictionary<string, string>();
        private bool _disposed;

        /// <param name="panToken">网页版登录态（Authorization: Bearer &lt;panToken&gt;）。</param>
        /// <param name="captchaToken">极验滑块验证通过后得到的 x-captcha-token，可为空。</param>
        /// <param name="apiBase">API 根地址（默认真实端点）。</param>
        /// <param name="authBase">captcha 盾主机（默认官方地址）。</param>
        public XunleiClient(string panToken = null, string captchaToken = null, string apiBase = null,
            string deviceId = null, string authBase = null)
        {
            _panToken = panToken ?? "";
            _captchaToken = captchaToken ?? "";
            _apiBase = string.IsNullOrEmpty(apiBase) ? XunleiConstants.ApiBase : apiBase.TrimEnd('/');
            _authBase = string.IsNullOrEmpty(authBase) ? XunleiConstants.AuthBase : authBase.TrimEnd('/');
            // 🚨 2026-11-15 修：以前这里用随机 GUID 兜底 —— 那是台「不存在」的设备，
            _deviceId = deviceId ?? "";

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
            get { return PanKind.Xunlei; }
        }

        public string DisplayName
        {
            get { return "迅雷云盘"; }
        }

        public PanCapabilities Capabilities
        {
            get
            {
                return new PanCapabilities
                {
                    TransferFree = true,
                    // captcha_token 现在由客户端自动申请；用户手动粘贴只是兜底
                    NeedsCaptcha = true,
                    NeedsSignature = false,
                    SupportsPasscode = true,
                    SupportsSubFolder = true,
                    RequiresLogin = true,
                    Note = "验证码 token 由客户端自动申请（captcha/init），无需用户操作；" +
                           "风控变动较频繁，失败时可在设置里手动粘贴兜底。",
                };
            }
        }

        public bool IsLoggedIn
        {
            get { return !string.IsNullOrEmpty(_panToken); }
        }

        public string AccountName
        {
            get { return _accountName ?? ""; }
        }

        /// <summary>迅雷的账号 id（OAuth 的 sub）在**凭证串**里，不在客户端实例上 —— 由 AccountIdentity.AccountIdFrom 从 xlrec:at|rt|sub|dev|cap 解析。</summary>
        public string AccountId
        {
            get { return ""; }
        }

        /// <summary>账号头像 URL。迅雷把头像放在 /drive/v1/about 的头像字段里 （实测可能是 icon / avatar / portrait 之一，各家版本不一致）， 取不到就是空串 → 界面回退昵称首字。</summary>
        public string AvatarUrl
        {
            get { return _avatarUrl ?? ""; }
        }

        /// <summary>设置/更新验证码 token。</summary>
        public void SetCaptchaToken(string token)
        {
            _captchaToken = token ?? "";
        }

        public bool HasCaptchaToken
        {
            get { return !string.IsNullOrEmpty(_captchaToken); }
        }

        /// <summary>当前 pan_token（持久化用；调用方负责加密）。</summary>
        public string PanToken
        {
            get { return _panToken ?? ""; }
        }

        // ---------------- 分享列目录 ----------------

        /// <summary>列出分享目录。 迅雷的分享是两个接口，不是一个： 根目录 GET /drive/v1/share：带 share_id + pass_code， 返回文件列表、share_status 与 pass_code_toke…</summary>
        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            if (shareRef == null)
                throw new QuarkApiException("分享引用为空。");

            // 迅雷根目录的 parent_id 是**空串**，不是 "0"（refs/wenxi xunlei.dart:508 rootId: ''）。
            // 上层若把夸克习惯的 "0" 透传进来，这里必须归一成空串。
            string parent = (parentFid == null || parentFid == "0") ? "" : parentFid;
            bool isRoot = string.IsNullOrEmpty(parent);

            var merged = new List<PanFileEntry>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            string pageToken = "";

            for (int page = 0; page < 100; page++)
            {
                var query = new Dictionary<string, string>
                {
                    { "share_id", shareRef.ShareId },
                    { "limit", XunleiConstants.PageSize.ToString() },
                    { "page_token", pageToken ?? "" },
                    // 实测必需：缺 device_id 服务端报 "device_id is empty"
                    { XunleiConstants.DeviceIdParam, _deviceId },
                    { XunleiConstants.ClientIdParam, XunleiConstants.ClientId },
                };

                string url;
                if (isRoot)
                {
                    query["pass_code"] = shareRef.Passcode ?? "";
                    url = _apiBase + XunleiConstants.ShareRootPath;
                }
                else
                {
                    query["parent_id"] = parent;
                    // 子目录必须带 pass_code_token，否则服务端当作「提取码未验证」。
                    string pct;
                    if (!_sharePassCodeTokens.TryGetValue(shareRef.ShareId, out pct))
                        pct = "";
                    if (string.IsNullOrEmpty(pct))
                    {
                        // 没缓存（例如直接跳进子目录）→ 先打一次根目录把 token 取回来。
                        await PrimeSharePassCodeTokenAsync(shareRef, cancel).ConfigureAwait(false);
                        _sharePassCodeTokens.TryGetValue(shareRef.ShareId, out pct);
                    }
                    query["pass_code_token"] = pct ?? "";
                    url = _apiBase + XunleiConstants.ShareDetailPath;
                }

                var res = await GetJsonAsync(url, query, cancel).ConfigureAwait(false);

                // ⚠️ 提取码状态：这三种情况服务端返回 HTTP 200 且 files 为空数组，
                //    不识别就会被误判成「此目录为空」。见 refs/YunX XunleiApi.getShare。
                if (isRoot)
                {
                    string status = PanJson.AsString(PanJson.Get(res, "share_status")) ?? "";
                    if (status == "PASS_CODE_EMPTY")
                        throw new QuarkApiException("该迅雷分享需要提取码，请在链接后面带上提取码（或填在提取码框）。");
                    if (status == "PASS_CODE_NEED")
                        throw new QuarkApiException("该迅雷分享需要提取码。");
                    if (status == "PASS_CODE_ERROR")
                        throw new QuarkApiException("迅雷分享提取码错误。");

                    string pct = PanJson.AsString(PanJson.Get(res, "pass_code_token")) ?? "";
                    if (!string.IsNullOrEmpty(pct))
                        _sharePassCodeTokens[shareRef.ShareId] = pct;
                }

                var files = PanJson.AsArray(PanJson.Get(res, "files"))
                            ?? PanJson.AsArray(PanJson.Get(res, "list"));
                if (files == null)
                {
                    // 分享密码错误或链接失效时，接口会直接返回错误信息
                    string msg = PanJson.AsString(PanJson.Get(res, "error_description"))
                                 ?? PanJson.AsString(PanJson.Get(res, "message"))
                                 ?? PanJson.AsString(PanJson.Get(res, "error")) ?? "未返回文件列表";
                    throw new QuarkApiException("迅雷云盘读取分享失败：" + msg
                        + "（分享可能失效，或提取码错误）。");
                }

                int added = 0;
                foreach (var it in files)
                {
                    var e = NormalizeEntry(it);
                    if (!string.IsNullOrEmpty(e.Fid) && !seenIds.Add(e.Fid))
                        continue;
                    merged.Add(e);
                    added++;
                }

                pageToken = PanJson.AsString(PanJson.Get(res, "next_page_token")) ?? "";
                if (added == 0 || string.IsNullOrEmpty(pageToken))
                    break;
            }

            return merged;
        }


        /// <summary>轻量探测分享是否还有效：**只打一次分享根目录（limit=1）**，不翻页、不取文件列表。</summary>
        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            if (shareRef == null || string.IsNullOrEmpty(shareRef.ShareId))
                return new ShareProbeResult { Status = ShareProbeStatus.Unknown, Reason = "分享 ID 为空" };

            try
            {
                var query = new Dictionary<string, string>
                {
                    { "share_id", shareRef.ShareId },
                    { "pass_code", shareRef.Passcode ?? "" },
                    { "limit", "1" },
                    { "page_token", "" },
                    { XunleiConstants.DeviceIdParam, _deviceId },
                    { XunleiConstants.ClientIdParam, XunleiConstants.ClientId },
                };

                object res = await GetJsonAsync(_apiBase + XunleiConstants.ShareRootPath, query, cancel)
                    .ConfigureAwait(false);

                string status = PanJson.AsString(PanJson.Get(res, "share_status")) ?? "";
                if (status == "PASS_CODE_ERROR")
                {
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Invalid,
                        Reason = "提取码不对",
                    };
                }
                if (status == "PASS_CODE_EMPTY" || status == "PASS_CODE_NEED")
                {
                    // 需要提取码 —— 现在还判断不了，不能说它失效。
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Unknown,
                        Reason = "需要提取码才能判断",
                    };
                }

                // 服务端给了错误描述、又没有文件列表 ⇒ 要么真失效，要么是限流/风控。
                string err = PanJson.AsString(PanJson.Get(res, "error_description"))
                             ?? PanJson.AsString(PanJson.Get(res, "message"))
                             ?? PanJson.AsString(PanJson.Get(res, "error")) ?? "";
                if (!string.IsNullOrEmpty(err)
                    && PanJson.AsArray(PanJson.Get(res, "files")) == null
                    && PanJson.AsArray(PanJson.Get(res, "list")) == null)
                {
                    if (GeZi.Core.Support.ShareProbeClassifier.LooksInvalidByWording(err))
                    {
                        return new ShareProbeResult
                        {
                            Status = ShareProbeStatus.Invalid,
                            Reason = "链接已失效",
                        };
                    }
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Unknown,
                        Reason = "迅雷云盘暂时判断不了，过会儿再试",
                    };
                }

                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (QuarkApiException ex)
            {
                // 2026-12-04：这里原来手写了一套措辞判据 —— 与夸克/UC/阿里同源的问题：
                return GeZi.Core.Support.ShareProbeClassifier.FromApiException(ex, "迅雷云盘");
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

        /// <summary>只打一次分享根目录，把 pass_code_token 取回来缓存。</summary>
        private async Task PrimeSharePassCodeTokenAsync(PanShareRef shareRef,
            CancellationToken cancel)
        {
            try
            {
                var query = new Dictionary<string, string>
                {
                    { "share_id", shareRef.ShareId },
                    { "pass_code", shareRef.Passcode ?? "" },
                    { "limit", "1" },
                    { "page_token", "" },
                    { XunleiConstants.DeviceIdParam, _deviceId },
                    { XunleiConstants.ClientIdParam, XunleiConstants.ClientId },
                };
                var res = await GetJsonAsync(_apiBase + XunleiConstants.ShareRootPath,
                    query, cancel).ConfigureAwait(false);
                string pct = PanJson.AsString(PanJson.Get(res, "pass_code_token")) ?? "";
                if (!string.IsNullOrEmpty(pct))
                    _sharePassCodeTokens[shareRef.ShareId] = pct;
            }
            catch
            {
                // 取不到就让子目录请求自己去报错，别在这里掩盖真实原因。
            }
        }

        // ---------------- 免转存取直链 ----------------

        /// <summary>取分享文件的直链。 🚨 迅雷没有真正的「免转存」：GET /drive/v1/files/{id} 只认自己 网盘里的 file_id，拿分享里的 file_id 直接问会 not_found。</summary>
        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();

            // 不在这里拦「没有 captcha_token」——PostJsonAsync/GetJsonAsync 遇到
            // captcha_required 会自动申请。只有自动申请也失败时才会抛出，并带上服务端原始错误。

            // pass_code_token 是进子目录/转存的门票。正常路径下列根目录时已经拿到；
            // 只有「链接里带子目录 ID 直接进来」才会缺，这里补拿一次。
            string pct;
            if (!_sharePassCodeTokens.TryGetValue(shareRef.ShareId, out pct)
                || string.IsNullOrEmpty(pct))
            {
                await PrimeSharePassCodeTokenAsync(shareRef, cancel).ConfigureAwait(false);
                _sharePassCodeTokens.TryGetValue(shareRef.ShareId, out pct);
            }

            var result = new List<DownloadLink>();

            // 🚨 2026-12-04（免转存）：迅雷分享列表里**部分文件自带直链** ——
            var pending = new List<PanFileEntry>(files.Count);
            foreach (var f in files)
            {
                if (!string.IsNullOrEmpty(f.DirectUrl)
                    && GeZi.Core.Support.LinkQuality.HasAdequateLifetime(f.DirectUrl))
                {
                    result.Add(new DownloadLink
                    {
                        Fid = f.Fid,
                        DownloadUrl = f.DirectUrl,
                        Name = f.Name,
                        Size = f.Size,
                        Md5 = f.Md5,
                        Sha1 = f.Sha1,
                        Sha256 = f.Sha256,
                    });
                }
                else
                {
                    pending.Add(f);
                }
            }
            if (pending.Count == 0)
            {
                // 全部命中分享直链：一次转存都不做，直接返回。
                return result;
            }

            var trash = new List<string>();     // 本次转存出来的文件 id（清理时逐个对账）
            string tempFolderId = null;
            string lastErr = null;
            // 已经通过 DownloadLink.StoredId 交给调用方的 id —— 只有这些该留着给下载用。
            var handedOffIds = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                tempFolderId = await EnsureTempFolderAsync(cancel).ConfigureAwait(false);

                foreach (var f in pending)
                {
                    try
                    {
                        string storedId = await RestoreShareFileAsync(shareRef, pct, f, tempFolderId,
                            cancel).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(storedId))
                        {
                            lastErr = string.Format("「{0}」转存后未返回文件 ID", f.Name);
                            continue;
                        }
                        trash.Add(storedId);

                        var res = await FetchFileDetailAsync(storedId, cancel).ConfigureAwait(false);

                        string url = ExtractDownloadUrl(res);
                        if (string.IsNullOrEmpty(url))
                        {
                            lastErr = string.Format("「{0}」未返回直链", f.Name);
                            continue;
                        }

                        result.Add(new DownloadLink
                        {
                            Fid = f.Fid,
                            DownloadUrl = url,
                            Name = f.Name,
                            Size = f.Size > 0 ? f.Size : PanJson.AsLong(PanJson.Get(res, "size")),
                            Md5 = f.Md5 ?? PanJson.AsString(PanJson.Get(res, "hash")),
                            Sha1 = f.Sha1,
                            Sha256 = f.Sha256,
                            // 这个 id 从此刻起归调用方管：下载结束由它调 CleanupStoredAsync 删。
                            StoredId = storedId,
                        });
                        handedOffIds.Add(storedId);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lastErr = string.Format("「{0}」取直链失败：{1}", f.Name, ex.Message);
                    }
                }
            }
            finally
            {
                // 🚨 2026-12-04 修的真泄漏：原来这里的条件是一轮里「有没有任何一个直链成功」
                // （bool handedOff）。于是「第一个文件拿到链、第二个文件取链失败」时，
                var orphans = new List<string>();
                foreach (string id in trash)
                {
                    if (!handedOffIds.Contains(id))
                        orphans.Add(id);
                }
                if (orphans.Count > 0)
                {
                    try
                    {
                        await BatchDeleteAsync(orphans, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { /* 这些是没人接手的转存副本，删不掉就永久留在用户网盘里；清理失败不该盖住取链结果，但必须留痕。 */ }
                }
            }

            if (result.Count == 0 && !string.IsNullOrEmpty(lastErr))
                throw new QuarkApiException(lastErr);

            return result;
        }

        /// <summary>拿到（必要时创建）转存用的临时文件夹，返回其 id。</summary>
        private async Task<string> EnsureTempFolderAsync(CancellationToken cancel)
        {
            string existing = await FindRootFolderAsync(XunleiConstants.TempFolderName, cancel)
                .ConfigureAwait(false);
            if (!string.IsNullOrEmpty(existing))
                return existing;

            var body = new Dictionary<string, object>
            {
                { "name", XunleiConstants.TempFolderName },
                { "parent_id", "" },
                { "kind", "drive#folder" },
            };

            var res = await PostJsonAsync(XunleiConstants.FilesPath, body, cancel).ConfigureAwait(false);

            // 响应形态两种都见过：{"file":{...}} 或直接文件对象。
            object node = PanJson.Get(res as Dictionary<string, object>, "file") ?? res;
            string id = PanJson.AsString(PanJson.Get(node, "id"));
            if (string.IsNullOrEmpty(id))
                throw new QuarkApiException("迅雷云盘：创建临时转存目录失败（未返回 id）");
            return id;
        }

        /// <summary>在自己网盘根目录按名字找文件夹，找不到返回 null。</summary>
        private async Task<string> FindRootFolderAsync(string name, CancellationToken cancel)
        {
            try
            {
                var query = new Dictionary<string, string>
                {
                    { "parent_id", "" },
                    { "limit", "100" },
                    { "page_token", "" },
                    { XunleiConstants.DeviceIdParam, _deviceId },
                    { XunleiConstants.ClientIdParam, XunleiConstants.ClientId },
                };
                var res = await GetJsonAsync(_apiBase + XunleiConstants.FilesPath, query, cancel)
                    .ConfigureAwait(false);

                foreach (var one in PanJson.AsArray(PanJson.Get(res as Dictionary<string, object>, "files"))
                         ?? new object[0])
                {
                    string n = PanJson.AsString(PanJson.Get(one, "name"));
                    string kind = PanJson.AsString(PanJson.Get(one, "kind")) ?? "";
                    if (string.Equals(n, name, StringComparison.Ordinal)
                        && kind.IndexOf("folder", StringComparison.OrdinalIgnoreCase) >= 0)
                        return PanJson.AsString(PanJson.Get(one, "id"));
                }
            }
            catch
            {
                // 列不出来就当没有，后面会尝试新建（重名时服务端可能报错，属可接受降级）。
            }
            return null;
        }

        /// <summary>把一个分享文件转存到指定文件夹，返回它在自己网盘里的新 file_id。</summary>
        private async Task<string> RestoreShareFileAsync(PanShareRef shareRef, string passCodeToken,
            PanFileEntry file, string parentId, CancellationToken cancel)
        {
            var body = new Dictionary<string, object>
            {
                { "share_id", shareRef.ShareId },
                { "pass_code", shareRef.Passcode ?? "" },
                { "pass_code_token", passCodeToken ?? "" },
                { "parent_id", parentId ?? "" },
                { "ancestor_ids", new object[0] },
                { "file_ids", new object[] { file.Fid } },
                { "specify_parent_id", true },
            };

            var res = await PostJsonAsync(XunleiConstants.ShareRestorePath, body, cancel)
                .ConfigureAwait(false);

            var root = res as Dictionary<string, object>;

            // ① 首选 trace_file_ids：{"旧fid":"新fid"} 的 JSON 字符串
            string trace = PanJson.AsString(PanJson.GetPath(root, "params", "trace_file_ids"));
            if (!string.IsNullOrEmpty(trace))
            {
                try
                {
                    var map = PanJson.AsDict(PanJson.Deserialize(trace));
                    string mapped = PanJson.AsString(PanJson.Get(map, file.Fid));
                    if (!string.IsNullOrEmpty(mapped))
                        return mapped;
                }
                catch { /* trace_file_ids 只是第一种线索：解析失败当作没有，后面还有数组形态与单值兜底。 */ }
            }

            // ② 再试各种数组形态（不同版本/不同接口回得不一样）
            foreach (var key in new[] { "recycle_files", "restore_files", "files" })
            {
                var arr = PanJson.AsArray(PanJson.Get(root, key));
                if (arr != null && arr.Length > 0)
                {
                    string id = PanJson.AsString(PanJson.Get(arr[0], "id"));
                    if (!string.IsNullOrEmpty(id))
                        return id;
                }
            }

            // ③ 最后试单值
            return PanJson.AsString(PanJson.Get(root, "file_id"));
        }

        /// <summary>批量删除自己网盘里的文件（转存后清理用）。</summary>
        private async Task BatchDeleteAsync(IList<string> ids, CancellationToken cancel)
        {
            if (ids == null || ids.Count == 0)
                return;

            var idArray = new object[ids.Count];
            for (int i = 0; i < ids.Count; i++)
                idArray[i] = ids[i];

            var body = new Dictionary<string, object>
            {
                { "ids", idArray },
                { "space", "" },
            };
            await PostJsonAsync(XunleiConstants.BatchDeletePath, body, cancel).ConfigureAwait(false);
        }

        /// <summary>清理「为取直链而转存」的文件（下载任务进入终态后由上层调用）。</summary>
        /// <summary>把文件从用户网盘删除（进回收站）。</summary>
        public async Task DeleteFilesAsync(IList<string> fileIds, CancellationToken cancel = default)
        {
            if (fileIds == null || fileIds.Count == 0)
                return;
            PanLoginGuard.RequireLogin(PanKind.Xunlei, !string.IsNullOrEmpty(_panToken), "删除网盘文件");
            await BatchDeleteAsync(fileIds, cancel).ConfigureAwait(false);
        }


        public async Task CleanupStoredAsync(IList<string> storedIds, CancellationToken cancel = default)
        {
            if (storedIds == null || storedIds.Count == 0)
                return;

            try
            {
                await BatchDeleteAsync(storedIds, cancel).ConfigureAwait(false);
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
        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();

            PanLoginGuard.RequireLogin(PanKind.Xunlei, !string.IsNullOrEmpty(_panToken), "获取自有文件直链");

            // 2026-12-04：串行 → 有限并发（4 路），每个文件独立成败。
            // 迅雷同样只有单文件详情接口（files/{id}），并发化是唯一能做的优化。
            string firstErr = null;
            var links = await LinkFetchFanout.RunAsync(files,
                async f =>
                {
                    var res = await FetchFileDetailAsync(f.Fid, cancel).ConfigureAwait(false);

                    string url = ExtractDownloadUrl(res);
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
                    // ⚠️ 别写 LastError：那是「登录态校验失败原因」，混进取链错误会让
                    // 界面把「某个文件 404」误报成「账号失效」。走诊断通道。
                    if (firstErr == null)
                        firstErr = string.Format("「{0}」取直链失败：{1}", f.Name, ex.Message);
                },
                cancel).ConfigureAwait(false);

            // 部分失败必须留痕：原来串行版是静默 continue，用户看到「只下了一半」却不知道为什么。
            if (links.Count < files.Count && firstErr != null)
                Report("[取链] 迅雷 " + (files.Count - links.Count) + "/" + files.Count + " 个文件没拿到直链：" + firstErr);
            return links;
        }

        /// <summary>从文件详情里挖出直链。迅雷把地址放在两个可能的位置： ① web_content_link（网页直链，最常见）； ② medias[].link.url（多码率视频，取第一条）。</summary>
        private static string ExtractDownloadUrl(object res)
        {
            string direct = PanJson.AsString(PanJson.Get(res, "web_content_link"));
            if (!string.IsNullOrEmpty(direct))
                return direct;

            // 带 _magic/usage/with 参数取详情时，服务端会把「按用途分类」的链接放进 links，
            var links = PanJson.Get(res, "links");
            if (links != null)
            {
                string octet = PanJson.AsString(
                    PanJson.GetPath(links, "application/octet-stream", "url"));
                if (!string.IsNullOrEmpty(octet))
                    return octet;
            }

            var medias = PanJson.AsArray(PanJson.Get(res, "medias"));
            if (medias != null)
            {
                foreach (var m in medias)
                {
                    string u = PanJson.AsString(PanJson.GetPath(m, "link", "url"));
                    if (!string.IsNullOrEmpty(u))
                        return u;
                }
            }

            return PanJson.AsString(PanJson.Get(res, "download_url"));
        }

        // ---------------- 自有网盘浏览 ----------------

        /// <summary>校验登录态并取昵称。 用 /drive/v1/about：带合法 pan_token 时返回账号与空间信息， 失效时返回错误对象。</summary>
        /// <summary>最近一次校验失败的原因（成功时为空串）。</summary>
        public string LastError
        {
            get { return _lastError ?? ""; }
        }

        /// <summary>最近一次校验的统一结论（见 ）。</summary>
        public PanLoginState LoginState { get; private set; } = PanLoginState.Unknown("尚未校验登录态");

        public async Task<(bool ok, string nick)> ValidateAsync(CancellationToken cancel = default)
        {
            if (string.IsNullOrEmpty(_panToken))
            {
                _lastError = "缺少 pan_token（网页里没读到，或粘贴为空）";
                LoginState = PanLoginState.Expired(_lastError);
                return (false, "");
            }
            LoginState = PanLoginState.Unknown("正在校验登录态");
            try
            {
                var res = await GetJsonAsync(_apiBase + "/drive/v1/about",
                    FileQuery(), cancel).ConfigureAwait(false);

                string name = PanJson.AsString(PanJson.Get(res, "name"))
                              ?? PanJson.AsString(PanJson.Get(res, "nick_name"))
                              ?? PanJson.AsString(PanJson.Get(res, "user_name")) ?? "";
                string err = PanJson.AsString(PanJson.Get(res, "error_description"))
                             ?? PanJson.AsString(PanJson.Get(res, "error"));
                if (!string.IsNullOrEmpty(err) && string.IsNullOrEmpty(name))
                {
                    _lastError = err;
                    return (false, "");
                }

                _accountName = name;
                // 头像：about 里可能直接给，也可能嵌在 user 对象里，两处都试一遍。
                var user = PanJson.Get(res, "user");
                string av = PanJson.AsString(PanJson.Get(res, "icon"))
                            ?? PanJson.AsString(PanJson.Get(res, "avatar"))
                            ?? PanJson.AsString(PanJson.Get(res, "avatar_url"))
                            ?? PanJson.AsString(PanJson.Get(res, "portrait"))
                            ?? PanJson.AsString(PanJson.Get(user, "icon"))
                            ?? PanJson.AsString(PanJson.Get(user, "avatar"))
                            ?? PanJson.AsString(PanJson.Get(user, "avatar_url"))
                            ?? PanJson.AsString(PanJson.Get(user, "portrait"));
                _avatarUrl = av ?? "";
                _lastError = "";
                string display = string.IsNullOrEmpty(name) ? "迅雷用户" : name;
                LoginState = PanLoginState.Ok(display);
                return (true, display);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                // ⚠️ 绝不能落进下面那条 catch：那会把"已取消一个任务。"记成
                throw;
            }
            catch (OperationCanceledException)
            {
                // 这是网络问题，不是令牌失效，必须说清楚。
                _lastError = "校验超时（网络慢或连不上 pan.xunlei.com），请稍后重试";
                LoginState = PanLoginState.NetworkUnreachable(_lastError);
                return (false, "");
            }
            catch (Exception ex)
            {
                string msg = ex.Message ?? "";
                LoginState = PanLoginClassifier.FromXunleiException(ex);

                // 🚨 验证码类失败 ≠ 令牌失效（2026-10-25 用户实测确认）。
                // 自动申请新 captcha 后仍失败，于是被当成令牌无效。
                if (msg.IndexOf("captcha", StringComparison.OrdinalIgnoreCase) >= 0
                    || msg.IndexOf("验证码", StringComparison.Ordinal) >= 0)
                {
                    try
                    {
                        await ListOwnDirAsync("", cancel).ConfigureAwait(false);
                        _lastError = "";
                        if (string.IsNullOrEmpty(_accountName))
                            _accountName = "迅雷用户";
                        LoginState = PanLoginState.Ok(_accountName);
                        return (true, _accountName);
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex2)
                    {
                        _lastError = "验证码申请失败，且列目录也不通：" + (ex2.Message ?? "");
                        // 风控/验证码分支明确不判失效：列目录失败也可能是网络问题。
                        LoginState = PanLoginState.Unknown(_lastError);
                        return (false, "");
                    }
                }

                _lastError = msg;
                return (false, "");
            }
        }

        /// <summary>列出自己网盘某个目录下的条目（ 空 = 根目录）。</summary>
        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            if (string.IsNullOrEmpty(_panToken))
                throw new QuarkApiException("迅雷云盘未登录：缺少 pan_token。");

            var result = new List<QuarkFileEntry>();
            long offset = 0;
            string pageToken = "";
            // 上限 200 页，防止服务端异常时死循环。
            for (int page = 0; page < 200; page++)
            {
                var query = FileQuery();
                // 根目录传空串；"0" 也按根处理（与夸克/UC 的约定对齐）
                query["parent_id"] = (string.IsNullOrEmpty(parentId) || parentId == "0")
                    ? "" : parentId;
                query["limit"] = XunleiConstants.PageSize.ToString();
                query["with_audit"] = "true";
                // 🚨🚨 必须带：不带的话服务端会把**回收站里的文件**也返回，
                //   于是"删除了还在列表里、点下载又取不到直链"（2026-11-14 修）。
                query["filters"] = XunleiConstants.NotTrashedFilter;

                // 翻页策略：服务端给了游标就用游标（更稳，目录内容变动时不会漏项/重复），
                // 没给就退回原来的 offset 累加 —— 两种服务端行为都能正常工作。
                if (!string.IsNullOrEmpty(pageToken))
                    query["page_token"] = pageToken;
                else
                    query["offset"] = offset.ToString();

                var res = await GetJsonAsync(_apiBase + "/drive/v1/files",
                    query, cancel).ConfigureAwait(false);

                var files = PanJson.AsArray(PanJson.Get(res, "files"))
                            ?? PanJson.AsArray(PanJson.Get(res, "list"));
                if (files == null)
                {
                    // 第一页就失败 → 说明真的取不到（未登录/风控），要报错而不是静默空列表
                    if (page == 0)
                    {
                        string msg = PanJson.AsString(PanJson.Get(res, "error_description"))
                                     ?? PanJson.AsString(PanJson.Get(res, "message"))
                                     ?? "未返回文件列表";
                        throw new QuarkApiException("迅雷云盘列目录失败：" + msg);
                    }
                    break;
                }

                foreach (var it in files)
                {
                    var e = NormalizeEntry(it);
                    result.Add(new QuarkFileEntry
                    {
                        Fid = e.Fid,
                        Name = e.Name,
                        Size = e.Size,
                        IsDir = e.IsDir,
                        Token = "",
                    });
                }

                string next = PanJson.AsString(PanJson.Get(res, "next_page_token")) ?? "";
                if (!string.IsNullOrEmpty(next))
                {
                    pageToken = next;       // 有游标 → 下一轮按游标取
                    continue;
                }
                if (files.Length < XunleiConstants.PageSize)
                    break;                  // 没有游标且不足一页 → 末页
                pageToken = "";
                offset += files.Length;
            }
            return result;
        }

        /// <summary>查容量用量。 实测 /drive/v1/about 的真实返回（2026-10-24）： {"kind":"drive#about", "quota":{"kind":"drive#quota","limit":"10…</summary>
        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            try
            {
                if (string.IsNullOrEmpty(_panToken))
                    return new PanSpaceInfo();

                var res = await GetJsonAsync(_apiBase + "/drive/v1/about",
                    FileQuery(), cancel).ConfigureAwait(false);

                long total = PanJson.AsLong(PanJson.GetPath(res, "quota", "limit"));
                long used = PanJson.AsLong(PanJson.GetPath(res, "quota", "usage"));

                // 兜底 1：极老的返回把容量平铺在顶层
                if (total <= 0)
                    total = PanJson.AsLong(PanJson.Get(res, "space"));
                if (used <= 0)
                    used = PanJson.AsLong(PanJson.Get(res, "space_used"));

                // 兜底 2：多盘账号把各盘额度放在 quotas 字典里，取第一个有 limit 的
                if (total <= 0)
                {
                    var quotas = PanJson.Get(res, "quotas") as Dictionary<string, object>;
                    if (quotas != null)
                    {
                        foreach (var kv in quotas)
                        {
                            long ql = PanJson.AsLong(PanJson.GetPath(kv.Value, "limit"));
                            if (ql <= 0)
                                continue;
                            total += ql;
                            used += PanJson.AsLong(PanJson.GetPath(kv.Value, "usage"));
                        }
                    }
                }

                return new PanSpaceInfo { Used = used, Total = total };
            }
            catch (Exception ex)
            {
                // 容量拿不到不该让账号卡片变成错误页 —— 返回 0 让界面显示"未知"，
                _lastError = "容量获取失败：" + (ex.Message ?? "");
                return new PanSpaceInfo();
            }
        }

        // ---------------- HTTP ----------------

        /// <summary>取链/文件详情请求的公共查询参数（实测必需 device_id）。</summary>
        private Dictionary<string, string> FileQuery()
        {
            return new Dictionary<string, string>
            {
                { XunleiConstants.DeviceIdParam, _deviceId },
                { XunleiConstants.ClientIdParam, ResolveClientId() },
            };
        }

        /// <summary>取直链（GET /drive/v1/files/{file_id}）专用的查询参数。</summary>
        private Dictionary<string, string> FileDetailQuery()
        {
            var q = FileQuery();
            q["_magic"] = "2021";
            q["usage"] = "PLAY";
            q["thumbnail_size"] = "SIZE_LARGE";
            q["with"] = "[\"hdr10\",\"subtitle_files\",\"task\",\"public_share_tag\"]";
            return q;
        }

        /// <summary>取单个文件的详情（内含直链）。</summary>
        private async Task<object> FetchFileDetailAsync(string fid, CancellationToken cancel)
        {
            string url = _apiBase + "/drive/v1/files/" + Uri.EscapeDataString(fid);

            object res = await GetJsonAsync(url, FileDetailQuery(), cancel).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(ExtractDownloadUrl(res)))
                return res;

            // usage=PLAY 没给出链接 → 退回不带加速参数的老写法
            return await GetJsonAsync(url, FileQuery(), cancel).ConfigureAwait(false);
        }

        private Task<object> GetJsonAsync(string url, Dictionary<string, string> query,
            CancellationToken cancel)
        {
            return SendWithCaptchaAsync(url, query, HttpMethod.Get, null, cancel);
        }

        /// <summary>发 POST（JSON body）。</summary>
        private Task<object> PostJsonAsync(string path, object body, CancellationToken cancel)
        {
            return SendWithCaptchaAsync(_apiBase + path, null, HttpMethod.Post,
                PanJson.Serialize(body), cancel);
        }

        /// <summary>带 captcha 自动重试的请求。</summary>
        private async Task<object> SendWithCaptchaAsync(string url, Dictionary<string, string> query,
            HttpMethod method, string jsonBody, CancellationToken cancel)
        {
            // 🚨 2026-11-15 修：query 里的 device_id 是**构造时拷进去的字符串副本**，
            SyncDeviceIdInQuery(query, _deviceId);

            // 设备号为空 ⇒ 第一发就会撞 "device_id is empty"（那不是 captcha_required，
            // 进不了下面的换盾流程）⇒ 先取一次 captcha，把设备号一起带回来。
            if (string.IsNullOrEmpty(_deviceId) && CaptchaRefresher != null)
            {
                try
                {
                    var got0 = await CaptchaRefresher(ResolveClientId()).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(got0.deviceId))
                        _deviceId = got0.deviceId;
                    if (!string.IsNullOrEmpty(got0.captcha))
                        _captchaToken = got0.captcha;
                }
                catch { /* 预取设备号 / 验证码失败就按空值继续：第一发会以服务端的 device_id 错误失败，进不了换盾流程。 */ }
                SyncDeviceIdInQuery(query, _deviceId);
            }

            string full = BuildUrl(url, query);

            SendOutcome first = await SendOnceAsync(full, method, jsonBody, cancel).ConfigureAwait(false);
            if (!first.NeedsCaptcha)
                return first.Payload;

            // 网页顺手给出它自己的 deviceid（wdi10.<64hex>），必须一起换，
            // 否则服务端判 "device not match"。
            string action = method.Method + ":" + UrlPathOf(url);
            string fresh = null;
            string altDeviceId = null;

            // 🚨 captcha 盾按 client_id 分体系：网页 token 只认网页 captcha，
            // 失败再试另一条 —— 顺序反了就是「登录成功但列不了目录」。
            bool appToken = IsAppToken();

            if (appToken)
                fresh = await InitCaptchaAsync(action, cancel).ConfigureAwait(false);

            if (string.IsNullOrEmpty(fresh) && CaptchaRefresher != null)
            {
                try
                {
                    // 必须传 token 自己声明的 client_id（aud）：网页 localStorage 里的键名
                    // 是 captcha_<clientId>，写死默认值在 aud 不是它的时候读不到对应的 captcha。
                    var got = await CaptchaRefresher(ResolveClientId()).ConfigureAwait(false);
                    if (got.captcha != null && got.captcha.Length > 0)
                    {
                        fresh = got.captcha;
                        if (!string.IsNullOrEmpty(got.deviceId))
                        {
                            _deviceId = got.deviceId;
                            // query 里那份是副本，必须一起换，否则 header 与 query 打架。
                            SyncDeviceIdInQuery(query, _deviceId);
                            full = BuildUrl(url, query);
                        }
                        altDeviceId = string.IsNullOrEmpty(got.altDeviceId) ? null : got.altDeviceId;
                    }
                }
                catch { /* 网页路线刷新验证码失败就继续用旧值：下面 fresh 为空会退回 InitCaptcha 并带出失败原因。 */ }
            }

            // 另一条体系兜底（网页 token 落到这里说明网页 captcha 取不到，死马当活马医）
            if (string.IsNullOrEmpty(fresh) && !appToken)
                fresh = await InitCaptchaAsync(action, cancel).ConfigureAwait(false);

            if (string.IsNullOrEmpty(fresh))
            {
                // 把「为什么申请不到」带出来：以前只报一句「自动申请失败」，
                // 用户根本看不出是没登录、被风控还是网络问题。
                string why = string.IsNullOrEmpty(_lastCaptchaError) ? "" : "（" + _lastCaptchaError + "）";
                throw new QuarkApiException("迅雷云盘要求验证码，但自动申请 captcha_token 失败"
                    + why + "：" + Truncate(first.ErrorText, 200));
            }

            _captchaToken = fresh;
            SendOutcome second = await SendOnceAsync(full, method, jsonBody, cancel).ConfigureAwait(false);
            if (!second.NeedsCaptcha)
                return second.Payload;

            // 🚨 网页把设备号同时写在 localStorage 和 Cookie 里，两份不是同一个值。
            // 所以第一次失败就换另一份设备号再试一次（refs/YunX 用的是 Cookie 那份）。
            if (!string.IsNullOrEmpty(altDeviceId) && altDeviceId != _deviceId)
            {
                _deviceId = altDeviceId;
                SyncDeviceIdInQuery(query, _deviceId);
                full = BuildUrl(url, query);
                SendOutcome third = await SendOnceAsync(full, method, jsonBody, cancel).ConfigureAwait(false);
                if (!third.NeedsCaptcha)
                    return third.Payload;
                second = third;
            }

            throw new QuarkApiException("迅雷云盘验证码刷新后仍失败："
                + Truncate(second.ErrorText, 200));
        }

        /// <summary>一次 GET 的结果：成功则带 ，否则带错误信息。</summary>
        private sealed class SendOutcome
        {
            public object Payload;
            public bool NeedsCaptcha;
            public string ErrorText = "";
        }

        /// <summary>发一次 GET 并判定结果。</summary>
        private Task<SendOutcome> SendOnceAsync(string full, CancellationToken cancel)
        {
            return SendOnceAsync(full, HttpMethod.Get, null, cancel);
        }

        /// <summary>发请求并判定结果：对 429 / 5xx / 网络抖动做有限退避重试。</summary>
        private async Task<SendOutcome> SendOnceAsync(string full, HttpMethod method, string jsonBody,
            CancellationToken cancel)
        {
            const int MaxAttempts = 3;

            for (int attempt = 1; ; attempt++)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    return await SendRawAsync(full, method, jsonBody, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (QuarkApiException ex)
                {
                    int status = ex.HttpStatus ?? 0;
                    if (!GeZi.Core.Support.RetryPolicy.IsRetryableHttpStatus(status) || attempt >= MaxAttempts)
                        throw;

                    Report(string.Format("迅雷接口 HTTP {0}，第 {1}/{2} 次失败，退避后重试", status, attempt, MaxAttempts));
                    await GeZi.Core.Support.RetryPolicy.BackoffAsync(attempt, cancel).ConfigureAwait(false);
                }
                catch (Exception ex) when (GeZi.Core.Support.RetryPolicy.IsTransportIo(ex))
                {
                    if (attempt >= MaxAttempts)
                        throw;

                    Report(string.Format("迅雷接口网络异常（{0}），第 {1}/{2} 次失败，退避后重试",
                        ex.GetType().Name, attempt, MaxAttempts));
                    await GeZi.Core.Support.RetryPolicy.BackoffAsync(attempt, cancel).ConfigureAwait(false);
                }
            }
        }

        /// <summary>真正发一次请求（不含重试）。</summary>
        private async Task<SendOutcome> SendRawAsync(string full, HttpMethod method, string jsonBody,
            CancellationToken cancel)
        {
            using (var req = new HttpRequestMessage(method, full))
            {
                if (jsonBody != null)
                    req.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation("User-Agent", XunleiConstants.ApiUa);
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                req.Headers.TryAddWithoutValidation("Referer", XunleiConstants.Referer);
                req.Headers.TryAddWithoutValidation("Origin", XunleiConstants.Origin);
                req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
                // 必须与签发 token 的那台一致（网页登录时取自 deviceid Cookie）。
                // 注意：实测「加不加 X-Device-Id 都是 401」，它**不是** captcha_required
                if (!string.IsNullOrEmpty(_deviceId))
                    req.Headers.TryAddWithoutValidation("X-Device-Id", _deviceId);
                req.Headers.TryAddWithoutValidation("X-Client-Version", XunleiConstants.ClientVersion);

                if (!string.IsNullOrEmpty(_panToken))
                    req.Headers.TryAddWithoutValidation(
                        XunleiConstants.AuthorizationHeader, "Bearer " + _panToken);
                if (!string.IsNullOrEmpty(_captchaToken))
                    req.Headers.TryAddWithoutValidation(
                        XunleiConstants.CaptchaTokenHeader, _captchaToken);

                using (var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                {
                    string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var outcome = new SendOutcome { ErrorText = text ?? "" };

                    var obj = PanJson.Deserialize(text);
                    string err = obj == null ? "" :
                        (PanJson.AsString(PanJson.Get(obj, "error")) ?? "");
                    if (err == "captcha_required" || err == "captcha_invalid")
                    {
                        outcome.NeedsCaptcha = true;
                        return outcome;
                    }

                    if (!resp.IsSuccessStatusCode)
                    {
                        // 带上 HTTP 状态：401 是"凭据被拒"，5xx/429 只是"稍后重试"，
                        // 上层不能再靠文本猜（T66）。
                        throw new QuarkApiException(string.Format(
                            "迅雷云盘接口返回 HTTP {0}：{1}",
                            (int)resp.StatusCode, Truncate(text, 200)),
                            null, null, (int)resp.StatusCode);
                    }

                    if (obj == null)
                        throw new QuarkApiException("迅雷云盘接口返回无法解析：" + Truncate(text, 200));

                    outcome.Payload = obj;
                    return outcome;
                }
            }
        }

        /// <summary>申请一个新的 captcha_token。</summary>
        private async Task<string> InitCaptchaAsync(string action, CancellationToken cancel)
        {
            // 串行化：并发申请既浪费风控调用，又会互相覆盖 _captchaToken。
            await _captchaGate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                _lastCaptchaError = "";
                string ts = XunleiProtocol.NowTimestamp();
                var body = new Dictionary<string, object>
                {
                    { "client_id", XunleiConstants.AppClientId },
                    { "action", action },
                    { "device_id", _deviceId },
                    { "redirect_uri", "xlaccsdk01://xunlei.com/callback?state=harbor" },
                    { "meta", new Dictionary<string, object>
                        {
                            { "client_version", XunleiConstants.AppVersion },
                            { "package_name", XunleiConstants.AppPackageName },
                            { "timestamp", ts },
                            { "captcha_sign", XunleiProtocol.CaptchaSign(_deviceId, ts) },
                            { "user_id", ResolveUserId() },
                        }
                    },
                    { "captcha_token", _captchaToken ?? "" },
                };

                using (var req = new HttpRequestMessage(HttpMethod.Post,
                    _authBase + "/v1/shield/captcha/init"))
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", XunleiConstants.AppUa);
                    req.Headers.TryAddWithoutValidation("Accept", "application/json;charset=UTF-8");
                    req.Headers.TryAddWithoutValidation("X-Client-Id", XunleiConstants.AppClientId);
                    req.Headers.TryAddWithoutValidation("X-Device-Id", _deviceId);
                    req.Headers.TryAddWithoutValidation("X-Client-Version", XunleiConstants.AppVersion);
                    req.Content = new StringContent(PanJson.Serialize(body),
                        System.Text.Encoding.UTF8, "application/json");

                    using (var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                    {
                        string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode)
                        {
                            // 🚨 以前这里不看状态码，直接把「取不到 captcha_token」压成空串，
                            // 上层只能报「自动申请 captcha_token 失败」——用户完全看不出
                            _lastCaptchaError = "HTTP " + (int)resp.StatusCode + "："
                                                + XunleiSafeReason(text);
                            return "";
                        }
                        var obj = PanJson.Deserialize(text);
                        string token = PanJson.AsString(PanJson.Get(obj, "captcha_token")) ?? "";
                        if (string.IsNullOrEmpty(token))
                            _lastCaptchaError = "服务端没有返回 captcha_token：" + XunleiSafeReason(text);
                        return token;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _lastCaptchaError = "已取消";
                throw;
            }
            catch (Exception ex)
            {
                // 保留原因，别静默返回空串
                _lastCaptchaError = ex.Message ?? "未知错误";
                return "";
            }
            finally
            {
                try { _captchaGate.Release(); } catch { /* 验证码请求的并发闸门：Release 失败不能覆盖本次申请结果（成功或 _lastCaptchaError 已写好）。 */ }
            }
        }

        /// <summary>从失败响应里抽一句安全的原因：只取 JSON 的错误字段，绝不回吐原文 （captcha 响应里可能带 token）。</summary>
        private static string XunleiSafeReason(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "服务端未给出原因";
            try
            {
                var obj = PanJson.Deserialize(text);
                if (obj != null)
                {
                    string msg = PanJson.AsString(PanJson.Get(obj, "error_description"))
                                 ?? PanJson.AsString(PanJson.Get(obj, "errorDesc"))
                                 ?? PanJson.AsString(PanJson.Get(obj, "error"))
                                 ?? PanJson.AsString(PanJson.Get(obj, "message")) ?? "";
                    string detail = PanJson.AsString(PanJson.Get(obj, "detail")) ?? "";
                    if (!string.IsNullOrEmpty(detail))
                        msg = string.IsNullOrEmpty(msg) ? detail : (msg + "（" + detail + "）");
                    if (!string.IsNullOrEmpty(msg))
                        return msg;
                }
            }
            catch
            {
                // 不是 JSON，走兜底
            }
            return "服务端未给出原因";
        }

        /// <summary>从 access_token 的 JWT payload 里取 sub/user_id。</summary>
        private string ResolveUserId()
        {
            if (!string.IsNullOrEmpty(_userId))
                return _userId;
            try
            {
                var obj = DecodeJwtPayload(_panToken);
                _userId = PanJson.AsString(PanJson.Get(obj, "sub"))
                          ?? PanJson.AsString(PanJson.Get(obj, "user_id")) ?? "";
                return _userId;
            }
            catch
            {
                return "";
            }
        }

        /// <summary>当前 pan_token 是否来自 App（手机号账号登录）体系。</summary>
        private bool IsAppToken()
        {
            return string.Equals(ResolveClientId(), XunleiConstants.AppClientId,
                StringComparison.Ordinal);
        }

        /// <summary>从 access_token 的 JWT payload 里取 aud 当 client_id。</summary>
        private string ResolveClientId()
        {
            if (!string.IsNullOrEmpty(_clientId))
                return _clientId;
            try
            {
                var obj = DecodeJwtPayload(_panToken);
                string aud = PanJson.AsString(PanJson.Get(obj, "aud"));
                if (string.IsNullOrEmpty(aud))
                {
                    // aud 偶尔是数组，取第一个
                    var arr = PanJson.AsArray(PanJson.Get(obj, "aud"));
                    if (arr != null && arr.Length > 0)
                        aud = PanJson.AsString(arr[0]);
                }
                _clientId = string.IsNullOrEmpty(aud) ? XunleiConstants.ClientId : aud;
                return _clientId;
            }
            catch
            {
                _clientId = XunleiConstants.ClientId;
                return _clientId;
            }
        }

        /// <summary>解出 JWT 的 payload 对象；不是 JWT 或解析失败返回 null。</summary>
        private static object DecodeJwtPayload(string token)
        {
            string t = token ?? "";
            int d1 = t.IndexOf('.');
            if (d1 < 0) return null;
            int d2 = t.IndexOf('.', d1 + 1);
            if (d2 < 0) return null;

            string payload = t.Substring(d1 + 1, d2 - d1 - 1)
                              .Replace('-', '+').Replace('_', '/');
            int pad = payload.Length % 4;
            if (pad == 2) payload += "==";
            else if (pad == 3) payload += "=";

            string json = System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(payload));
            return PanJson.Deserialize(json);
        }

        /// <summary>把完整 URL 还原成 /drive/v1/about 这种路径（captcha 的 action 要用）。</summary>
        private static string UrlPathOf(string url)
        {
            try
            {
                int i = url.IndexOf("://", StringComparison.Ordinal);
                if (i >= 0)
                {
                    int slash = url.IndexOf('/', i + 3);
                    if (slash < 0) return "/";
                    url = url.Substring(slash);
                }
                int q = url.IndexOf('?');
                if (q >= 0) url = url.Substring(0, q);
                return url;
            }
            catch
            {
                return "/";
            }
        }

        /// <summary>把 query 里那份 device_id 副本同步成当前的 。</summary>
        private static void SyncDeviceIdInQuery(Dictionary<string, string> query, string deviceId)
        {
            if (query == null || string.IsNullOrEmpty(deviceId))
                return;
            if (query.ContainsKey(XunleiConstants.DeviceIdParam))
                query[XunleiConstants.DeviceIdParam] = deviceId;
        }

        private static string BuildUrl(string baseUrl, Dictionary<string, string> query)
        {
            if (query == null || query.Count == 0)
                return baseUrl;

            var sb = new System.Text.StringBuilder(baseUrl);
            char sep = baseUrl.IndexOf('?') >= 0 ? '&' : '?';
            foreach (var kv in query)
            {
                if (string.IsNullOrEmpty(kv.Value))
                    continue;
                sb.Append(sep).Append(Uri.EscapeDataString(kv.Key))
                  .Append('=').Append(Uri.EscapeDataString(kv.Value));
                sep = '&';
            }
            return sb.ToString();
        }

        private static PanFileEntry NormalizeEntry(object it)
        {
            var d = PanJson.AsDict(it);
            if (d == null)
                return new PanFileEntry { Fid = "", Name = "", Size = 0 };

            string kind = PanJson.AsString(PanJson.Get(d, "kind")) ?? "";
            return new PanFileEntry
            {
                Fid = PanJson.AsString(PanJson.Get(d, "id"))
                      ?? PanJson.AsString(PanJson.Get(d, "file_id")) ?? "",
                Name = PanJson.AsString(PanJson.Get(d, "name")) ?? "",
                Size = PanJson.AsLong(PanJson.Get(d, "size")),
                IsDir = string.Equals(kind, "drive#folder", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kind, "folder", StringComparison.OrdinalIgnoreCase),
                Token = PanJson.AsString(PanJson.Get(d, "id")) ?? "",
                Md5 = PanJson.AsString(PanJson.Get(d, "hash")),
                // 2026-12-04（免转存）：分享条目里可能直接带直链。
                // 只认这两个明确是「文件地址」的位置，媒体转码链不认。
                DirectUrl = PanJson.AsString(PanJson.Get(d, "web_content_link"))
                            ?? PanJson.AsString(PanJson.GetPath(d, "link", "url")),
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
            try { _http.Dispose(); } catch { /* Client / Handler 释放失败没有补救动作，Dispose 不应抛。 */ }
            try { _handler.Dispose(); } catch { /* 同上：Handler 释放失败无补救。 */ }
        }
    }
}