// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Providers.Shared;

namespace GeZi.Providers.Ctfile
{
    /// <summary>城通网盘客户端。自有盘走 v4（Cookie ctfile_session 换短期 Bearer）； 分享走游客 webapi（免转存，可能有 wait_seconds 倒计时）。</summary>
    public sealed class CtfileClient : IPanProvider, IPanLoginStateSource
    {
        /// <summary>诊断日志钩子，由主程序挂到落盘日志（Detail 级）。</summary>
        public static Action<string> Log;

        private static void Diag(string msg)
        {
            try
            {
                var h = Log;
                if (h != null) h(msg);
            }
            catch
            {
                // 日志失败勿影响取链
            }
        }

        private const string V4Base = "https://api.ctfile.com/v4";
        private const string WebApiBase = "https://webapi.ctfile.com";
        private const string Ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private static readonly Regex IdPattern = new Regex(@"^[fd][1-9]\d*$", RegexOptions.Compiled);
        private static readonly Regex SubDirCall = new Regex(
            @"load_subdir\(\s*(\d+)\s*,\s*['""]([a-zA-Z0-9]+)['""]\s*\)", RegexOptions.Compiled);
        private static readonly Regex HrefId = new Regex(@"/(?:f|d)/([A-Za-z0-9]+)", RegexOptions.Compiled);
        private static readonly Regex CellText = new Regex(@">([^<>]+)<", RegexOptions.Compiled);

        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly string _cookie;
        private readonly bool _hasSession;
        private string _token = "";
        private string _userId = "";
        private DateTime _tokenExpiresAt = DateTime.MinValue;
        private string _workspaceId = "";
        private string _lastError = "";
        private PanLoginState _loginState = PanLoginState.Unknown("尚未校验");
        private readonly SemaphoreSlim _tokenGate = new SemaphoreSlim(1, 1);
        private bool _disposed;

        public CtfileClient(string cookie)
        {
            _cookie = cookie ?? "";
            _hasSession = _cookie.IndexOf("ctfile_session=", StringComparison.OrdinalIgnoreCase) >= 0;
            _handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                MaxConnectionsPerServer = 16,
            };
            NetworkOptions.ApplyTo(_handler);
            _http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        public PanKind Kind { get { return PanKind.Ctfile; } }
        public string DisplayName { get { return "城通网盘"; } }
        public PanCapabilities Capabilities { get { return PanProviderRegistry.CapabilitiesOf(PanKind.Ctfile); } }
        public bool IsLoggedIn { get { return _hasSession; } }
        public string AccountName { get { return _userId; } }
        public string AccountId { get { return _userId; } }
        public string AvatarUrl { get { return ""; } }
        public string LastError { get { return _lastError; } }
        public PanLoginState LoginState { get { return _loginState; } }

        // ---------------- v4 令牌 ----------------

        private async Task EnsureTokenAsync(CancellationToken cancel)
        {
            if (!string.IsNullOrEmpty(_token) && DateTime.UtcNow < _tokenExpiresAt)
                return;
            await _tokenGate.WaitAsync(cancel);
            try
            {
                if (!string.IsNullOrEmpty(_token) && DateTime.UtcNow < _tokenExpiresAt)
                    return;
                var req = new HttpRequestMessage(HttpMethod.Post, V4Base + "/user/auth/exchange-token");
                req.Content = new StringContent("{\"rotate_token\":false}", Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation("User-Agent", Ua);
                req.Headers.TryAddWithoutValidation("Referer", "https://my.ctfile.com/");
                req.Headers.TryAddWithoutValidation("Cookie", _cookie);
                HttpResponseMessage resp = await _http.SendAsync(req, cancel);
                string text = await resp.Content.ReadAsStringAsync();
                object obj = PanJson.Deserialize(text);
                string code = PanJson.AsString(PanJson.Get(obj, "code"));
                if (!resp.IsSuccessStatusCode || code == "401")
                    throw new QuarkApiException("城通登录态失效", "401", null, (int)resp.StatusCode);
                // v4 响应的 token/userid/expires_in 可能包在 data 里（登录接口实测就是 data.token），两种都认。
                object data = PanJson.Get(obj, "data") ?? obj;
                _token = PanJson.AsString(PanJson.Get(obj, "token"))
                         ?? PanJson.AsString(PanJson.Get(data, "token")) ?? "";
                _userId = PanJson.AsString(PanJson.Get(obj, "userid"))
                          ?? PanJson.AsString(PanJson.Get(data, "userid"))
                          ?? PanJson.AsString(PanJson.GetPath(obj, "user", "userid")) ?? _userId;
                long exp = PanJson.AsLong(PanJson.Get(obj, "expires_in"));
                if (exp <= 0) exp = PanJson.AsLong(PanJson.Get(data, "expires_in"));
                if (exp <= 0) exp = 900;
                _tokenExpiresAt = DateTime.UtcNow.AddSeconds(Math.Max(1, exp - 30));
                if (string.IsNullOrEmpty(_token))
                    throw new QuarkApiException("城通未返回 token", "401");
            }
            finally
            {
                _tokenGate.Release();
            }
        }

        private async Task<object> PostV4Async(string path, Dictionary<string, object> body,
            CancellationToken cancel, bool allowRetry = true)
        {
            await EnsureTokenAsync(cancel);
            var req = new HttpRequestMessage(HttpMethod.Post, V4Base + path);
            req.Content = new StringContent(PanJson.Serialize(body), Encoding.UTF8, "application/json");
            req.Headers.TryAddWithoutValidation("User-Agent", Ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://my.ctfile.com/");
            req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _token);
            HttpResponseMessage resp = await _http.SendAsync(req, cancel);
            string text = await resp.Content.ReadAsStringAsync();
            object obj = PanJson.Deserialize(text);
            string code = PanJson.AsString(PanJson.Get(obj, "code"));
            if ((int)resp.StatusCode == 401 || code == "401")
            {
                if (allowRetry)
                {
                    _token = "";
                    _tokenExpiresAt = DateTime.MinValue;
                    return await PostV4Async(path, body, cancel, false);
                }
                throw new QuarkApiException("城通登录态失效", "401", null, (int)resp.StatusCode);
            }
            if (!resp.IsSuccessStatusCode || code != "200")
                throw new QuarkApiException(
                    PanJson.AsString(PanJson.Get(obj, "message")) ?? ("业务码 " + code),
                    code, null, (int)resp.StatusCode);
            return obj;
        }

        private async Task<string> DefaultWorkspaceAsync(CancellationToken cancel)
        {
            if (!string.IsNullOrEmpty(_workspaceId))
                return _workspaceId;
            object res = await PostV4Async("/workspace/manage/list",
                new Dictionary<string, object> { { "start", 0 }, { "pagesize", 100 } }, cancel);
            foreach (object o in PanJson.AsArray(PanJson.Get(res, "workspaces")) ?? new object[0])
            {
                string owner = PanJson.AsString(PanJson.Get(o, "owner_id"));
                if (!string.IsNullOrEmpty(_userId) && owner != _userId)
                    continue;
                _workspaceId = PanJson.AsString(PanJson.Get(o, "id"));
                if (PanJson.AsBool(PanJson.Get(o, "is_default")))
                    return _workspaceId;
            }
            if (string.IsNullOrEmpty(_workspaceId))
                throw new QuarkApiException("城通未返回可用空间", "empty");
            return _workspaceId;
        }

        // ---------------- 游客分享 webapi ----------------

        private async Task<object> GetWebApiAsync(string url, CancellationToken cancel)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", Ua);
            req.Headers.TryAddWithoutValidation("Referer", "https://www.ctfile.com/");
            HttpResponseMessage resp = await _http.SendAsync(req, cancel);
            string text = await resp.Content.ReadAsStringAsync();
            object obj = PanJson.Deserialize(text);
            string code = PanJson.AsString(PanJson.Get(obj, "code"));
            // 目录分页接口 code 可为 null，只要有 aaData。
            bool ok = code == "200" || (code == null && PanJson.Get(obj, "aaData") != null);
            if (!resp.IsSuccessStatusCode || !ok)
                throw new QuarkApiException(
                    PanJson.AsString(PanJson.Get(obj, "message")) ?? ("业务码 " + code),
                    code, null, (int)resp.StatusCode);
            return obj;
        }

        private static string SharePhp(string kind)
        {
            switch (kind)
            {
                case "d":
                case "dir": return "getdir.php";
                case "s": return "getshare.php";
                default: return "getfile.php";
            }
        }

        private async Task<object> ParseShareFileAsync(PanShareRef shareRef, string kind, string tail,
            CancellationToken cancel)
        {
            string url = WebApiBase + "/" + SharePhp(kind)
                + "?path=" + Uri.EscapeDataString(kind)
                + "&" + Uri.EscapeDataString(kind) + "=" + Uri.EscapeDataString(tail)
                + "&passcode=" + Uri.EscapeDataString(shareRef.Passcode ?? "")
                + "&url=" + Uri.EscapeDataString(shareRef.RawUrl ?? "");
            object obj = await GetWebApiAsync(url, cancel);
            return PanJson.Get(obj, "file") ?? obj;
        }

        // ---------------- IPanProvider ----------------

        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            string[] parts = (shareRef.ShareId ?? "").Split('/');
            string kind = parts.Length > 1 ? parts[0] : "f";
            string tail = parts.Length > 1 ? parts[1] : shareRef.ShareId;

            // 子目录导航：parentFid 形如 "d<id>:<fk>"。
            if (!string.IsNullOrEmpty(parentFid) && parentFid.StartsWith("d", StringComparison.Ordinal))
            {
                string[] nav = parentFid.Split(':');
                string dirId = nav[0].Substring(1);
                string fk = nav.Length > 1 ? nav[1] : "";
                object head = await ParseShareFileAsync(shareRef, "d", dirId, cancel);
                string pageUrl = PanJson.AsString(PanJson.Get(head, "url"));
                if (string.IsNullOrEmpty(pageUrl)
                    || !pageUrl.StartsWith(WebApiBase, StringComparison.OrdinalIgnoreCase))
                    throw new QuarkApiException("城通目录分页地址非法", "badurl");
                var list = new List<PanFileEntry>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                int start = 0;
                for (int page = 0; page < 200; page++)
                {
                    string u = pageUrl + (pageUrl.Contains("?") ? "&" : "?")
                        + "folder_id=" + Uri.EscapeDataString(dirId)
                        + "&fk=" + Uri.EscapeDataString(fk)
                        + "&iDisplayStart=" + start + "&iDisplayLength=100&sEcho=" + (page + 1);
                    object pageObj = await GetWebApiAsync(u, cancel);
                    object[] rows = PanJson.AsArray(PanJson.Get(pageObj, "aaData"))
                                    ?? PanJson.AsArray(PanJson.Get(pageObj, "data")) ?? new object[0];
                    if (rows.Length == 0)
                        break;
                    foreach (object row in rows)
                    {
                        PanFileEntry e = ParseHtmlRow(row);
                        if (e == null || !seen.Add(e.Fid))
                            continue;
                        list.Add(e);
                    }
                    start += rows.Length;
                    long total = PanJson.AsLong(PanJson.Get(pageObj, "iTotalDisplayRecords"));
                    if (total > 0 && start >= total)
                        break;
                }
                return list;
            }

            object file = await ParseShareFileAsync(shareRef, kind, tail, cancel);
            bool isDir = kind == "d" || kind == "dir"
                         || PanJson.AsBool(PanJson.Get(file, "isFolder"));
            string fid = PanJson.AsString(PanJson.Get(file, "file_id"))
                         ?? PanJson.AsString(PanJson.Get(file, "folder_id")) ?? tail;
            var single = new PanFileEntry
            {
                Fid = (isDir ? "d" : "f") + fid,
                Name = PanJson.AsString(PanJson.Get(file, "file_name"))
                       ?? PanJson.AsString(PanJson.Get(file, "name")) ?? tail,
                Size = PanJson.AsLong(PanJson.Get(file, "file_size")),
                IsDir = isDir,
                Token = PanJson.AsString(PanJson.Get(file, "file_chk")) ?? "",
            };
            if (isDir)
            {
                // 目录：立即列第一页子项（带 fk 导航信息）。
                string fk = PanJson.AsString(PanJson.Get(file, "fk")) ?? "";
                single.Token = fk;
                var children = await ListShareAsync(shareRef, "d" + fid + ":" + fk, cancel);
                var all = new List<PanFileEntry> { single };
                all.AddRange(children);
                return all;
            }
            return new List<PanFileEntry> { single };
        }

        /// <summary>目录分页返回的是 HTML 单元格数组：只解析不执行（防 XSS/JS 注入）。</summary>
        private static PanFileEntry ParseHtmlRow(object row)
        {
            object[] cells = PanJson.AsArray(row);
            if (cells == null || cells.Length == 0)
                return null;
            string html = PanJson.AsString(cells[0]) ?? "";
            string name = "";
            foreach (Match tm in CellText.Matches(html))
            {
                string t = tm.Groups[1].Value.Trim();
                if (t.Length > 0)
                {
                    name = t;
                    break;
                }
            }
            Match sub = SubDirCall.Match(html);
            if (sub.Success)
            {
                return new PanFileEntry
                {
                    Fid = "d" + sub.Groups[1].Value + ":" + sub.Groups[2].Value,
                    Name = name,
                    Size = 0,
                    IsDir = true,
                    Token = sub.Groups[2].Value,
                };
            }
            Match href = HrefId.Match(html);
            if (!href.Success)
                return null;
            string id = href.Groups[1].Value;
            bool dir = html.IndexOf("/d/", StringComparison.Ordinal) >= 0;
            long size = 0;
            if (cells.Length > 1)
                size = PanJson.AsLong(PanJson.Get(cells[1], "size"));
            if (size == 0 && cells.Length > 2)
            {
                string sizeText = CellText.Match(PanJson.AsString(cells[2]) ?? "").Groups[1].Value;
                long.TryParse(sizeText.Trim(), out size);
            }
            return new PanFileEntry
            {
                Fid = (dir ? "d" : "f") + id,
                Name = name,
                Size = size,
                IsDir = dir,
                Token = id,
            };
        }

        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            var links = new List<DownloadLink>();
            foreach (var f in files)
            {
                string numeric = f.Fid.TrimStart('f', 'd');
                // 每次下载重新解析：file_chk/start_time 必须新鲜。
                object file = await ParseShareFileAsync(shareRef, "f", numeric, cancel);
                long wait = PanJson.AsLong(PanJson.Get(file, "wait_seconds"));
                if (wait < 0 || wait > 300)
                    throw new QuarkApiException("城通等待倒计时异常（" + wait + "s）", "wait");
                if (wait > 0)
                {
                    Diag("城通分享需等待 " + wait + " 秒（服务端倒计时）…");
                    await Task.Delay(TimeSpan.FromSeconds(wait), cancel);
                }
                string url = WebApiBase + "/get_down_url.php"
                    + "?uid=" + Uri.EscapeDataString(PanJson.AsString(PanJson.Get(file, "userid")) ?? "")
                    + "&fid=" + Uri.EscapeDataString(numeric)
                    + "&file_chk=" + Uri.EscapeDataString(PanJson.AsString(PanJson.Get(file, "file_chk")) ?? "")
                    + "&start_time=" + Uri.EscapeDataString(PanJson.AsString(PanJson.Get(file, "start_time")) ?? "")
                    + "&wait_seconds=" + wait;
                object res = await GetWebApiAsync(url, cancel);
                string dl = PanJson.AsString(PanJson.Get(res, "download_url"))
                            ?? PanJson.AsString(PanJson.Get(res, "downurl"));
                if (string.IsNullOrEmpty(dl))
                    throw new QuarkApiException("城通未返回直链", "empty");
                links.Add(new DownloadLink
                {
                    Fid = f.Fid,
                    DownloadUrl = dl,
                    Name = f.Name,
                    Size = f.Size > 0 ? f.Size : PanJson.AsLong(PanJson.Get(file, "file_size")),
                });
            }
            return links;
        }

        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "取直链");
            string ws = await DefaultWorkspaceAsync(cancel);
            var links = new List<DownloadLink>();
            foreach (var f in files)
            {
                string numeric = f.Fid.TrimStart('f', 'd');
                object res;
                try
                {
                    res = await PostV4Async("/file/browse/fetch-url",
                        new Dictionary<string, object>
                        {
                            { "file_id", numeric }, { "workspace_id", ws },
                        }, cancel);
                }
                catch (QuarkApiException)
                {
                    // v4 接口若要求带 f/d 前缀，回退原值再试一次。
                    res = await PostV4Async("/file/browse/fetch-url",
                        new Dictionary<string, object>
                        {
                            { "file_id", f.Fid }, { "workspace_id", ws },
                        }, cancel);
                }
                string dl = PanJson.AsString(PanJson.Get(res, "download_url"));
                if (string.IsNullOrEmpty(dl))
                    throw new QuarkApiException("城通未返回直链", "empty");
                links.Add(new DownloadLink
                {
                    Fid = f.Fid, DownloadUrl = dl, Name = f.Name, Size = f.Size,
                });
            }
            return links;
        }

        public async Task CleanupStoredAsync(IList<string> storedIds, CancellationToken cancel = default)
        {
            await DeleteFilesAsync(storedIds, cancel);
        }

        public async Task DeleteFilesAsync(IList<string> fileIds, CancellationToken cancel = default)
        {
            if (fileIds == null || fileIds.Count == 0)
                return;
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "删除/清理");
            string ws = await DefaultWorkspaceAsync(cancel);
            object res = await PostV4Async("/file/manage/delete",
                new Dictionary<string, object>
                {
                    { "ids", string.Join(",", fileIds) }, { "workspace_id", ws },
                }, cancel);
            string job = PanJson.AsString(PanJson.Get(res, "job_id"));
            if (string.IsNullOrEmpty(job))
                return;
            for (int i = 0; i < 120; i++)
            {
                object st = await PostV4Async("/file/bulk/status",
                    new Dictionary<string, object> { { "job_id", job } }, cancel);
                string status = PanJson.AsString(PanJson.Get(st, "operation_status"));
                if (status == "completed")
                    return;
                if (status == "failed" || status == "error")
                    throw new QuarkApiException("城通批量删除失败", status);
                await Task.Delay(500, cancel);
            }
        }

        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "浏览我的网盘");
            string ws = await DefaultWorkspaceAsync(cancel);
            var list = new List<QuarkFileEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int start = 0;
            for (int page = 0; page < 1000; page++)
            {
                object res = await PostV4Async("/file/browse/list",
                    new Dictionary<string, object>
                    {
                        { "workspace_id", ws },
                        { "folder_id", string.IsNullOrEmpty(parentId) || parentId == "0" || parentId == "d0" ? "d0" : parentId },
                        { "start", start }, { "pagesize", 100 }, { "orderby", "old" },
                    }, cancel);
                object[] rows = PanJson.AsArray(PanJson.Get(res, "results")) ?? new object[0];
                if (rows.Length == 0)
                    break;
                foreach (object o in rows)
                {
                    string id = PanJson.AsString(PanJson.Get(o, "fid"))
                                ?? PanJson.AsString(PanJson.Get(o, "key")) ?? "";
                    if (!IdPattern.IsMatch(id) || !seen.Add(id))
                        continue;
                    list.Add(new QuarkFileEntry
                    {
                        Fid = id,
                        Name = PanJson.AsString(PanJson.Get(o, "name")) ?? "",
                        Size = PanJson.AsLong(PanJson.Get(o, "size")),
                        IsDir = id.StartsWith("d", StringComparison.Ordinal),
                        Token = id,
                    });
                }
                start += rows.Length;
                long total = PanJson.AsLong(PanJson.Get(res, "totalNum"));
                if (total > 0 && start >= total)
                    break;
            }
            return list;
        }

        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
                return new PanSpaceInfo();
            try
            {
                object res = await PostV4Async("/workspace/manage/list",
                    new Dictionary<string, object> { { "start", 0 }, { "pagesize", 100 } }, cancel);
                long used = 0, total = 0;
                foreach (object o in PanJson.AsArray(PanJson.Get(res, "workspaces")) ?? new object[0])
                {
                    if (!string.IsNullOrEmpty(_userId)
                        && PanJson.AsString(PanJson.Get(o, "owner_id")) != _userId)
                        continue;
                    used += PanJson.AsLong(PanJson.Get(o, "space_used"));
                    total += PanJson.AsLong(PanJson.Get(o, "space_quota"));
                }
                return new PanSpaceInfo { Total = total, Used = used };
            }
            catch (QuarkApiException ex)
            {
                _lastError = ex.Message;
                return new PanSpaceInfo();
            }
        }

        public async Task<(bool ok, string nick)> ValidateAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
            {
                _loginState = PanLoginState.Expired("没有 ctfile_session Cookie");
                _lastError = _loginState.Reason;
                return (false, "");
            }
            try
            {
                object res = await PostV4Async("/user/profile/info",
                    new Dictionary<string, object>(), cancel);
                object data = PanJson.Get(res, "data") ?? res;
                string nick = PanJson.AsString(PanJson.Get(data, "nick_name"))
                              ?? PanJson.AsString(PanJson.Get(data, "display_name"))
                              ?? PanJson.AsString(PanJson.Get(data, "username"))
                              ?? PanJson.AsString(PanJson.Get(res, "nick_name"))
                              ?? PanJson.AsString(PanJson.Get(res, "display_name"))
                              ?? PanJson.AsString(PanJson.Get(res, "username")) ?? _userId;
                _loginState = PanLoginState.Ok(nick);
                _lastError = "";
                return (true, nick);
            }
            catch (Exception ex)
            {
                _loginState = PanLoginClassifier.FromCtfileException(ex);
                _lastError = _loginState.Reason;
                return (false, "");
            }
        }

        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            try
            {
                string[] parts = (shareRef.ShareId ?? "").Split('/');
                string kind = parts.Length > 1 ? parts[0] : "f";
                string tail = parts.Length > 1 ? parts[1] : shareRef.ShareId;
                await ParseShareFileAsync(shareRef, kind, tail, cancel);
                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (QuarkApiException ex)
            {
                string code = PanJson.AsString(ex.Code);
                if (code == "423")
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Unknown,
                        Reason = "需要访问密码或密码不正确，暂时判断不了",
                    };
                return ShareProbeClassifier.FromApiException(ex, DisplayName);
            }
            catch (Exception ex)
            {
                return new ShareProbeResult
                {
                    Status = ShareProbeStatus.Unknown,
                    Reason = "网络没通：" + ex.Message,
                };
            }
        }

        /// <summary>邮箱 + 密码登录（静态，不依赖实例）：POST p8/public/login/login， 收集响应 Set-Cookie 拼成 "k=v; k=v" 返回，供配置 CtfileCookie 字段保存。</summary>
        public static async Task<string> LoginAsync(string email, string password,
            CancellationToken cancel = default)
        {
            var handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            NetworkOptions.ApplyTo(handler);
            using (handler)
            using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) })
            {
                var req = new HttpRequestMessage(HttpMethod.Post,
                    "https://rest.ctfile.com/p8/public/login/login");
                req.Content = new StringContent(PanJson.Serialize(new Dictionary<string, object>
                {
                    { "email", email ?? "" },
                    { "password", password ?? "" },
                    { "ref", "/" },
                    { "country", "CN" },
                }), Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation("User-Agent", Ua);
                req.Headers.TryAddWithoutValidation("Referer", "https://my.ctfile.com/");
                HttpResponseMessage resp = await http.SendAsync(req, cancel);
                string text = await resp.Content.ReadAsStringAsync();
                object obj = PanJson.Deserialize(text);
                string code = PanJson.AsString(PanJson.Get(obj, "code"));
                if (!resp.IsSuccessStatusCode || code != "200")
                    throw new QuarkApiException(
                        PanJson.AsString(PanJson.Get(obj, "message")) ?? ("城通登录失败（业务码 " + code + "）"),
                        code, null, (int)resp.StatusCode);

                // 收集 Set-Cookie：只取每条的第一个 k=v 段（Path/Expires 等属性不要）。
                // 同名键后写覆盖先写，与浏览器行为一致。
                var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                IEnumerable<string> setCookies;
                if (resp.Headers.TryGetValues("Set-Cookie", out setCookies))
                {
                    foreach (string sc in setCookies)
                    {
                        if (string.IsNullOrEmpty(sc))
                            continue;
                        int semi = sc.IndexOf(';');
                        string pair = (semi >= 0 ? sc.Substring(0, semi) : sc).Trim();
                        int eq = pair.IndexOf('=');
                        if (eq <= 0)
                            continue;
                        pairs[pair.Substring(0, eq)] = pair.Substring(eq + 1);
                    }
                }
                if (pairs.Count > 0)
                {
                    var sb = new StringBuilder();
                    foreach (var kv in pairs)
                    {
                        if (sb.Length > 0)
                            sb.Append("; ");
                        sb.Append(kv.Key).Append('=').Append(kv.Value);
                    }
                    return sb.ToString();
                }

                // 有 token 无 Cookie：这条登录路线拿不到 v4 会话，引导走网页导入。
                string token = PanJson.AsString(PanJson.Get(obj, "token"));
                if (!string.IsNullOrEmpty(token))
                    throw new QuarkApiException("城通只返回了 token 没有 Cookie，请改用网页 Cookie 导入", "nocookie");
                throw new QuarkApiException("城通登录未返回 Cookie，请改用网页 Cookie 导入", "nocookie");
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _http.Dispose();
            _handler.Dispose();
            _tokenGate.Dispose();
        }
    }
}