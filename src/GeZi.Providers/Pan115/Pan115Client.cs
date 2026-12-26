// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Providers.Shared;

namespace GeZi.Providers.Pan115
{
    /// <summary>115 网盘客户端：网页 Cookie 登录；分享走 share/snap + share/downurl 免转存直链；自有盘走电脑端加密 downurl。</summary>
    public sealed class Pan115Client : IPanProvider, IPanLoginStateSource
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

        private const string ApiBase = "https://webapi.115.com";
        private const string ShareSnapBase = "https://115cdn.com/webapi";
        private const string ProApiBase = "https://proapi.115.com";
        private const string WebUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/127.0.0.0 Safari/537.36";
        private const string ClientUa = "Mozilla/5.0 115Browser/36.0.1";
        private const string Referer = "https://115.com/";

        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly string _cookie;
        private readonly bool _hasSession;
        private string _userId = "";
        private string _nick = "";
        private string _lastError = "";
        private PanLoginState _loginState = PanLoginState.Unknown("尚未校验");
        private readonly Dictionary<string, string> _shareUserIds = new Dictionary<string, string>();
        private bool _disposed;

        public Pan115Client(string cookie)
        {
            _cookie = cookie ?? "";
            _hasSession = _cookie.IndexOf("UID=", StringComparison.OrdinalIgnoreCase) >= 0;
            _userId = ExtractUid(_cookie);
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

        public PanKind Kind { get { return PanKind.Pan115; } }
        public string DisplayName { get { return "115网盘"; } }
        public PanCapabilities Capabilities { get { return PanProviderRegistry.CapabilitiesOf(PanKind.Pan115); } }
        public bool IsLoggedIn { get { return _hasSession; } }
        public string AccountName { get { return string.IsNullOrEmpty(_nick) ? _userId : _nick; } }
        public string AccountId { get { return _userId; } }
        public string AvatarUrl { get { return ""; } }
        public string LastError { get { return _lastError; } }
        public PanLoginState LoginState { get { return _loginState; } }

        private static long AsLongOr(object o, long fallback)
        {
            long v = PanJson.AsLong(o);
            return v != 0 ? v : fallback;
        }

        private static string ExtractUid(string cookie)
        {
            if (string.IsNullOrEmpty(cookie)) return "";
            foreach (var part in cookie.Split(';'))
            {
                var kv = part.Trim();
                int eq = kv.IndexOf('=');
                if (eq <= 0) continue;
                if (!string.Equals(kv.Substring(0, eq).Trim(), "UID", StringComparison.OrdinalIgnoreCase)) continue;
                string v = kv.Substring(eq + 1).Trim();
                int cut = v.IndexOf('_');
                return cut > 0 ? v.Substring(0, cut) : v;
            }
            return "";
        }

        private HttpRequestMessage BuildRequest(HttpMethod method, string url, string body = null, string ua = null)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("User-Agent", ua ?? WebUa);
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            req.Headers.TryAddWithoutValidation("Referer", Referer);
            if (!string.IsNullOrEmpty(_cookie))
                req.Headers.TryAddWithoutValidation("Cookie", _cookie);
            if (body != null)
                req.Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded");
            return req;
        }

        private async Task<object> GetJsonAsync(string url, CancellationToken cancel, string ua = null)
        {
            using (var req = BuildRequest(HttpMethod.Get, url, null, ua))
            using (var res = await _http.SendAsync(req, cancel).ConfigureAwait(false))
            {
                string text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                if ((int)res.StatusCode == 401)
                    throw new QuarkApiException("115 登录已失效，请重新网页登录", "401");
                if (!res.IsSuccessStatusCode)
                    throw new QuarkApiException("115 请求失败（HTTP " + (int)res.StatusCode + "），请稍后重试", ((int)res.StatusCode).ToString());
                object json;
                try { json = PanJson.Deserialize(text); }
                catch { throw new QuarkApiException("115 返回了验证页面，请在网页登录中完成验证后重试", "Verify"); }
                return CheckState(json);
            }
        }

        private async Task<object> PostFormAsync(string url, string form, CancellationToken cancel, string ua = null)
        {
            using (var req = BuildRequest(HttpMethod.Post, url, form, ua))
            using (var res = await _http.SendAsync(req, cancel).ConfigureAwait(false))
            {
                string text = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                if ((int)res.StatusCode == 401)
                    throw new QuarkApiException("115 登录已失效，请重新网页登录", "401");
                if (!res.IsSuccessStatusCode)
                    throw new QuarkApiException("115 请求失败（HTTP " + (int)res.StatusCode + "），请稍后重试", ((int)res.StatusCode).ToString());
                object json;
                try { json = PanJson.Deserialize(text); }
                catch { throw new QuarkApiException("115 返回了验证页面，请在网页登录中完成验证后重试", "Verify"); }
                return CheckState(json);
            }
        }

        private static object CheckState(object json)
        {
            long errno = PanJson.AsLong(PanJson.Get(json, "errno"));
            if (errno == 0) errno = PanJson.AsLong(PanJson.Get(json, "errNo"));
            if (errno == 0) errno = PanJson.AsLong(PanJson.Get(json, "code"));
            string msg = PanJson.AsString(PanJson.Get(json, "error"))
                ?? PanJson.AsString(PanJson.Get(json, "errmsg"))
                ?? PanJson.AsString(PanJson.Get(json, "message")) ?? "";
            bool state = PanJson.AsBool(PanJson.Get(json, "state"));
            if (errno == 99 || errno == 401 || errno == 990001
                || (!state && (msg.IndexOf("未登录", StringComparison.Ordinal) >= 0
                    || msg.IndexOf("登录", StringComparison.Ordinal) >= 0)))
                throw new QuarkApiException("115 登录已失效，请重新网页登录", "990001");
            if (!state)
            {
                if (errno == 4100001 || msg.IndexOf("同意分享协议", StringComparison.Ordinal) >= 0)
                    throw new QuarkApiException("请先在 115 官网同意分享协议，再返回创建分享", "4100001");
                if (msg.IndexOf("提取码", StringComparison.Ordinal) >= 0
                    || msg.IndexOf("访问码", StringComparison.Ordinal) >= 0
                    || msg.IndexOf("密码", StringComparison.Ordinal) >= 0
                    || msg.IndexOf("口令", StringComparison.Ordinal) >= 0)
                    throw new QuarkApiException("115 提取码错误或缺失，请检查后重试", "4100008");
                if (msg.IndexOf("取消", StringComparison.Ordinal) >= 0
                    || msg.IndexOf("过期", StringComparison.Ordinal) >= 0
                    || msg.IndexOf("不存在", StringComparison.Ordinal) >= 0)
                    throw new QuarkApiException("115 文件或分享已失效，请刷新或重新获取分享链接", "4100002");
                if (msg.IndexOf("频繁", StringComparison.Ordinal) >= 0
                    || msg.IndexOf("验证", StringComparison.Ordinal) >= 0
                    || msg.IndexOf("风控", StringComparison.Ordinal) >= 0)
                    throw new QuarkApiException("115 请求受限，请稍后重试或在官方网页完成验证", "Risk");
                throw new QuarkApiException("115 请求未成功（" + errno + "）：" + msg, errno.ToString());
            }
            return json;
        }

        public async Task<(bool ok, string nick)> ValidateAsync(CancellationToken cancel = default)
        {
            if (!_hasSession)
            {
                _loginState = PanLoginState.Expired("没有 UID Cookie");
                _lastError = _loginState.Reason;
                return (false, "");
            }
            try
            {
                object res = await GetJsonAsync(ApiBase + "/user/info?ct=json", cancel).ConfigureAwait(false);
                string data = PanJson.AsString(PanJson.Get(res, "data")) ?? "";
                _nick = data;
                if (string.IsNullOrEmpty(_userId)) _userId = ExtractUid(_cookie);
                _loginState = PanLoginState.Ok(string.IsNullOrEmpty(_nick) ? _userId : _nick);
                _lastError = "";
                return (true, string.IsNullOrEmpty(_nick) ? _userId : _nick);
            }
            catch (Exception ex)
            {
                _loginState = PanLoginClassifier.FromPan115Exception(ex);
                _lastError = _loginState.Reason;
                return (false, "");
            }
        }

        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            string cid = string.IsNullOrEmpty(parentFid) ? "0" : parentFid;
            string url = ShareSnapBase + "/share/snap?share_code=" + Uri.EscapeDataString(shareRef.ShareId ?? "")
                + "&receive_code=" + Uri.EscapeDataString(shareRef.Passcode ?? "")
                + "&offset=0&limit=100&asc=0&cid=" + Uri.EscapeDataString(cid)
                + "&format=json";
            object res = await GetJsonAsync(url, cancel).ConfigureAwait(false);
            object data = PanJson.Get(res, "data");
            string uid = PanJson.AsString(PanJson.GetPath(data, "userinfo", "user_id")) ?? "";
            if (!string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(shareRef.ShareId))
                _shareUserIds[shareRef.ShareId] = uid;
            var list = new List<PanFileEntry>();
            var arr = PanJson.AsArray(PanJson.Get(data, "list"));
            if (arr != null)
            {
                foreach (var it in arr)
                {
                    string fid = PanJson.AsString(PanJson.Get(it, "fid")) ?? "";
                    bool isDir = AsLongOr(PanJson.Get(it, "fc"), fid.Length == 0 ? 0 : 1) == 0;
                    string id = isDir ? (PanJson.AsString(PanJson.Get(it, "cid")) ?? "") : fid;
                    if (string.IsNullOrEmpty(id)) continue;
                    list.Add(new PanFileEntry
                    {
                        Fid = id,
                        Name = PanJson.AsString(PanJson.Get(it, "n")) ?? "",
                        Size = isDir ? 0 : PanJson.AsLong(PanJson.Get(it, "s")),
                        IsDir = isDir,
                        Token = PanJson.AsString(PanJson.Get(it, "pc")) ?? "",
                    });
                }
            }
            return list;
        }

        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            var result = new List<DownloadLink>();
            if (files == null || files.Count == 0) return result;
            string uid;
            if (!_shareUserIds.TryGetValue(shareRef.ShareId ?? "", out uid) || string.IsNullOrEmpty(uid))
            {
                await ListShareAsync(shareRef, "0", cancel).ConfigureAwait(false);
                _shareUserIds.TryGetValue(shareRef.ShareId ?? "", out uid);
            }
            if (string.IsNullOrEmpty(uid))
                throw new QuarkApiException("115 未返回分享者 ID，请刷新分享列表后重试", "NoUser");
            foreach (var f in files)
            {
                if (f == null || f.IsDir) continue;
                string url = ApiBase + "/share/downurl?dl=1&user_id=" + Uri.EscapeDataString(uid)
                    + "&share_code=" + Uri.EscapeDataString(shareRef.ShareId ?? "")
                    + "&file_id=" + Uri.EscapeDataString(f.Fid ?? "");
                if (!string.IsNullOrEmpty(shareRef.Passcode))
                    url += "&receive_code=" + Uri.EscapeDataString(shareRef.Passcode);
                object res = await GetJsonAsync(url, cancel, ClientUa).ConfigureAwait(false);
                object data = PanJson.Get(res, "data");
                string fileUrl = PanJson.AsString(PanJson.Get(data, "file_url_302"))
                    ?? PanJson.AsString(PanJson.Get(data, "file_url"))
                    ?? PanJson.AsString(PanJson.GetPath(data, "url", "url")) ?? "";
                if (string.IsNullOrEmpty(fileUrl))
                    throw new QuarkApiException("115 未返回可用下载地址，请检查官方网页中的下载权限", "NoUrl");
                long size = AsLongOr(PanJson.Get(data, "fs"), f.Size);
                result.Add(new DownloadLink
                {
                    Fid = f.Fid,
                    Name = PanJson.AsString(PanJson.Get(data, "fn")) ?? f.Name,
                    Size = size > 0 ? size : f.Size,
                    DownloadUrl = fileUrl,
                });
            }
            return result;
        }

        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            var result = new List<DownloadLink>();
            if (files == null || files.Count == 0) return result;
            foreach (var f in files)
            {
                if (f == null || f.IsDir) continue;
                string pick = f.Token ?? "";
                if (string.IsNullOrEmpty(pick))
                    throw new QuarkApiException("115 下载标识缺失，请刷新文件列表", "NoPick");
                var key = Pan115Crypto.NewKey();
                string payload = "{\"pickcode\":\"" + pick.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}";
                string data = Pan115Crypto.Encode(payload, key);
                long ts = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                object res = await PostFormAsync(ProApiBase + "/app/chrome/downurl?t=" + ts,
                    "data=" + Uri.EscapeDataString(data), cancel, ClientUa).ConfigureAwait(false);
                string enc = PanJson.AsString(PanJson.Get(res, "data")) ?? "";
                if (string.IsNullOrEmpty(enc))
                    throw new QuarkApiException("115 未返回下载信息", "NoData");
                string plain = Pan115Crypto.Decode(enc, key);
                object decoded = PanJson.Deserialize(plain);
                object info = PanJson.Get(decoded, f.Fid);
                if (info == null)
                {
                    // 响应可能是 { "<fid>": {...} } 或直接 {...}
                    info = decoded;
                }
                string url = PanJson.AsString(PanJson.GetPath(info, "url", "url"));
                if (string.IsNullOrEmpty(url))
                {
                    object u = PanJson.Get(info, "url");
                    url = u is string ? (string)u : (PanJson.AsString(PanJson.Get(u, "url")) ?? "");
                }
                if (string.IsNullOrEmpty(url))
                    throw new QuarkApiException("115 未返回可用下载地址，请检查官方网页中的下载权限", "NoUrl");
                long size = AsLongOr(PanJson.Get(info, "file_size"), f.Size);
                result.Add(new DownloadLink
                {
                    Fid = f.Fid,
                    Name = f.Name,
                    Size = size > 0 ? size : f.Size,
                    DownloadUrl = url,
                });
            }
            return result;
        }

        public Task CleanupStoredAsync(IList<string> storedIds, CancellationToken cancel = default)
        {
            // 115 分享直链免转存，不产生中转副本。
            return Task.FromResult(0);
        }

        public async Task DeleteFilesAsync(IList<string> fileIds, CancellationToken cancel = default)
        {
            if (fileIds == null || fileIds.Count == 0) return;
            var sb = new StringBuilder();
            sb.Append("pid=0&ignore_warn=1");
            for (int i = 0; i < fileIds.Count; i++)
                sb.Append("&fid[").Append(i).Append("]=").Append(Uri.EscapeDataString(fileIds[i] ?? ""));
            await PostFormAsync(ApiBase + "/rb/delete", sb.ToString(), cancel).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            string cid = string.IsNullOrEmpty(parentId) ? "0" : parentId;
            var list = new List<QuarkFileEntry>();
            int offset = 0;
            for (int page = 0; page < 50; page++)
            {
                string url = ApiBase + "/files?aid=1&cid=" + Uri.EscapeDataString(cid)
                    + "&o=user_ptime&asc=0&offset=" + offset + "&show_dir=1&limit=100"
                    + "&snap=0&natsort=1&record_open_time=1&count_folders=1&format=json";
                object res = await GetJsonAsync(url, cancel).ConfigureAwait(false);
                var arr = PanJson.AsArray(PanJson.Get(res, "data"));
                if (arr == null || arr.Length == 0) break;
                foreach (var it in arr)
                {
                    string fid = PanJson.AsString(PanJson.Get(it, "fid")) ?? "";
                    bool isDir = string.IsNullOrEmpty(fid);
                    string id = isDir ? (PanJson.AsString(PanJson.Get(it, "cid")) ?? "") : fid;
                    if (string.IsNullOrEmpty(id)) continue;
                    list.Add(new QuarkFileEntry
                    {
                        Fid = id,
                        Name = PanJson.AsString(PanJson.Get(it, "n")) ?? "",
                        Size = isDir ? 0 : PanJson.AsLong(PanJson.Get(it, "s")),
                        IsDir = isDir,
                        Token = PanJson.AsString(PanJson.Get(it, "pc")) ?? "",
                    });
                }
                long count = PanJson.AsLong(PanJson.Get(res, "count"));
                offset += arr.Length;
                if (arr.Length < 100 || (count > 0 && offset >= count)) break;
            }
            return list;
        }

        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            object res = await GetJsonAsync(ApiBase + "/files/index_info?count_space_nums=1", cancel).ConfigureAwait(false);
            object space = PanJson.GetPath(res, "data", "space_info");
            return new PanSpaceInfo
            {
                Total = PanJson.AsLong(PanJson.GetPath(space, "all_total", "size")),
                Used = PanJson.AsLong(PanJson.GetPath(space, "all_use", "size")),
            };
        }

        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            try
            {
                string url = ShareSnapBase + "/share/snap?share_code=" + Uri.EscapeDataString(shareRef.ShareId ?? "")
                    + "&receive_code=" + Uri.EscapeDataString(shareRef.Passcode ?? "")
                    + "&offset=0&limit=1&asc=0&cid=0&format=json";
                await GetJsonAsync(url, cancel).ConfigureAwait(false);
                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (QuarkApiException ex)
            {
                string code = ex.Code == null ? "" : ex.Code.ToString();
                if (code == "4100008" || code == "4100002" || code == "4100012")
                    return new ShareProbeResult { Status = ShareProbeStatus.Invalid, Reason = ex.Message };
                return new ShareProbeResult { Status = ShareProbeStatus.Unknown, Reason = ex.Message };
            }
            catch (Exception ex)
            {
                return new ShareProbeResult { Status = ShareProbeStatus.Unknown, Reason = ex.Message };
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _http.Dispose(); } catch { }
            try { _handler.Dispose(); } catch { }
        }
    }
}
