using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using GeZi.Core.Api;
using GeZi.Core.Support;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

using GeZi.Services;
namespace GeZi
{
    /// <summary>迅雷「网页路线」的验证码取用器。</summary>
    internal static class XunleiCaptchaFetcher
    {
        private const string LoginUrl = "https://pan.xunlei.com/";
        private const int WaitMs = 25000;

        /// <summary>「现在能不能开 WebView2」的判据（由 MainWindow 挂上）。</summary>
        public static Func<bool> IsBlocked { get; set; }

        /// <summary>取到新设备号时的回调（由 MainWindow 挂上，把最新设备号写回配置文件）。</summary>
        public static Action<string> DeviceIdSink { get; set; }

        /// <summary>打开一次隐藏的 WebView2，读出网页当前的 captcha 与设备号。</summary>
        public static async Task<(string captcha, string deviceId, string altDeviceId)> FetchAsync(string clientId)
        {
            var app = Application.Current;
            if (app == null)
                return (null, null, null);

            // 内嵌登录窗口正开着 → 同一个 profile 抢不到，直接放弃。
            // 返回 null 让调用方走「暂时没有 captcha」的降级，而不是去开一个必然失败的窗口。
            try
            {
                var blocked = IsBlocked;
                if (blocked != null && blocked())
                    return (null, null, null);
            }
            catch
            {
                return (null, null, null);
            }

            try
            {
                var op = app.Dispatcher.InvokeAsync(() => FetchOnUiThreadAsync(clientId));
                return await op.Task.Unwrap().ConfigureAwait(false);
            }
            catch
            {
                return (null, null, null);
            }
        }

        private static async Task<(string captcha, string deviceId, string altDeviceId)> FetchOnUiThreadAsync(string clientId)
        {
            Window win = null;
            WebView2 web = null;
            try
            {
                win = new Window
                {
                    Width = 420,
                    Height = 320,
                    // 放到屏幕外 + 不抢焦点：用户点「刷新列表」时不该突然弹一个窗口
                    Left = -4000,
                    Top = -4000,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowActivated = false,
                    Title = "迅雷验证码",
                };

                web = new WebView2();
                win.Content = web;
                win.Show();

                string folder = WebView2Runtime.CreateIsolatedDataFolder(PanKind.Xunlei.ToString());
                var env = await CoreWebView2Environment.CreateAsync(null, folder).ConfigureAwait(true);
                await web.EnsureCoreWebView2Async(env).ConfigureAwait(true);

                try
                {
                    web.CoreWebView2.Settings.UserAgent = XunleiConstants.DesktopUa;
                }
                catch
                {
                    // UA 只决定网页给我们哪套页面；设不上时用 WebView2 默认 UA，网页仍会把 captcha 写进 localStorage
                }

                web.CoreWebView2.Navigate(LoginUrl);

                // 键名候选：先用 token 自己声明的 client_id，再退回网页默认值。
                // aud 不是默认值时键名就不同，写死默认值会取不到对应体系的 captcha。
                string cid = string.IsNullOrEmpty(clientId) ? XunleiConstants.ClientId : clientId.Trim();
                string[] captchaKeys = cid == XunleiConstants.ClientId
                    ? new[] { "captcha_" + cid }
                    : new[] { "captcha_" + cid, "captcha_" + XunleiConstants.ClientId };

                DateTime deadline = DateTime.UtcNow.AddMilliseconds(WaitMs);
                // 第一次发现过期 captcha 时，清掉那个键并让网页重新加载，
                // 逼它重新签发一枚新的（实测网页每次打开都会自己写新的 captcha_xxx）。
                bool askedReload = false;
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(700).ConfigureAwait(true);

                    string cap = null;
                    string capKey = null;
                    foreach (var key in captchaKeys)
                    {
                        cap = await ReadStorageAsync(web, key).ConfigureAwait(true);
                        if (!string.IsNullOrEmpty(cap))
                        {
                            capKey = key;
                            break;
                        }
                    }
                    if (string.IsNullOrEmpty(cap))
                        continue;

                    string token = ExtractCaptchaToken(cap);
                    if (string.IsNullOrEmpty(token) || token.Length < 16)
                        continue;

                    if (IsExpired(cap))
                    {
                        // 🚨 2026-11-15 修：以前这里直接 continue，于是永远拿到这一枚旧的，
                        if (!askedReload)
                        {
                            askedReload = true;
                            await RemoveStorageAsync(web, capKey).ConfigureAwait(true);
                            try { web.CoreWebView2.Reload(); } catch { /* 清掉过期键后让网页重载以重签；Reload 失败时下一轮仍读到空键，超时返回 null 交上层换路线 */ }
                        }
                        continue;
                    }

                    // 设备号两份都取：localStorage 那份原样，Cookie 那份按 refs/YunX 归一。
                    string dev = await ReadStorageAsync(web, "deviceid").ConfigureAwait(true);
                    dev = string.IsNullOrEmpty(dev) ? null : dev.Trim();

                    string cookieDev = NormalizeCookieDeviceId(await ReadCookieDeviceIdAsync(web).ConfigureAwait(true));

                    // 首选 localStorage 那份（我们自己存的 XunleiWebDeviceId 也是它，保持一致），
                    // 备用 Cookie 那份（refs/YunX 的取法）。
                    string primary = !string.IsNullOrEmpty(dev) ? dev : cookieDev;
                    string alt = !string.IsNullOrEmpty(dev) && !string.IsNullOrEmpty(cookieDev) && cookieDev != dev
                        ? cookieDev
                        : null;

                    // 设备号必须跟这枚 captcha 同源：服务端把 captcha 和「签发它的那台设备」绑定，
                    try
                    {
                        var sink = DeviceIdSink;
                        if (sink != null && !string.IsNullOrEmpty(primary))
                            sink(primary);
                    }
                    catch
                    {
                        // 回写设备号失败只影响下次启动的初始设备号；本次仍把 primary 返回给调用方
                    }

                    return (token, primary, alt);
                }

                return (null, null, null);
            }
            catch
            {
                return (null, null, null);
            }
            finally
            {
                try
                {
                    if (web != null)
                    {
                        web.Dispose();
                    }
                }
                catch
                {
                    // 收尾：WebView2 随隐藏窗口关闭，Dispose 失败只是进程回收
                }
                try
                {
                    if (win != null)
                    {
                        win.Close();
                    }
                }
                catch
                {
                    // 收尾：屏幕外的隐藏窗口，关不掉也不可见，进程退出会回收
                }
            }
        }

        private static async Task<string> ReadStorageAsync(WebView2 web, string key)
        {
            try
            {
                if (web == null || web.CoreWebView2 == null)
                    return null;
                string script = "(function(){try{var v=localStorage.getItem('" + key + "');"
                              + "return v===null?'':v;}catch(e){return '';}})()";
                string raw = await web.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
                return Unquote(raw);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>读 Cookie 里的 deviceid（网页另有一份在 localStorage）。</summary>
        private static async Task<string> ReadCookieDeviceIdAsync(WebView2 web)
        {
            try
            {
                if (web == null || web.CoreWebView2 == null)
                    return null;
                string script = "(function(){try{var cs=String(document.cookie||'').split(';');"
                              + "for(var i=0;i<cs.length;i++){var d=cs[i].replace(/^\\s+/,'');"
                              + "if(d.indexOf('deviceid=')===0) return d.substring(9);}return '';}"
                              + "catch(e){return '';}})()";
                string raw = await web.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
                return Unquote(raw);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Cookie 里的设备号归一：div101.&lt;64hex&gt; → 取点号后半段的前 32 位。</summary>
        internal static string NormalizeCookieDeviceId(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return null;
            string d = raw.Trim();
            if (d.Length == 0)
                return null;
            int dot = d.IndexOf('.');
            if (dot > 0 && d.Length > 32)
                d = d.Substring(dot + 1);
            if (d.Length > 32)
                d = d.Substring(0, 32);
            return d.Length == 0 ? null : d;
        }

        /// <summary>从 captcha_&lt;cid&gt; 的 JSON 里取 token。</summary>
        private static string ExtractCaptchaToken(string json)
        {
            if (string.IsNullOrEmpty(json))
                return null;
            var m = Regex.Match(json, "\\x22token\\x22\\s*:\\s*\\x22([^\\x22]+)\\x22");
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>判断 expires_at 是否已过期。</summary>
        /// <para>
        /// 🚨 2026-11-15 修：以前解析不出来就当「没过期」，于是把一枚早就过期的 captcha
        /// 交了上去，服务端回 <c>captcha_invalid / detail="no client info found"</c>。
        /// 现在<b>解析不出来一律当已过期</b> —— 宁可多等一轮，也绝不能拿过期盾去打。
        /// </para>
        /// </summary>
        private static bool IsExpired(string json)
        {
            if (string.IsNullOrEmpty(json))
                return true;
            var m = Regex.Match(json, "\\x22expires_at\\x22\\s*:\\s*\\x22([^\\x22]+)\\x22");
            if (!m.Success)
                return true;
            DateTimeOffset when;
            if (!TryParseExpiresAt(m.Groups[1].Value, out when))
                return true;
            return when <= DateTimeOffset.UtcNow.AddSeconds(-5);
        }

        /// <summary>按网页（JavaScript Date.parse）的语义解析 expires_at。</summary>
        internal static bool TryParseExpiresAt(string raw, out DateTimeOffset when)
        {
            when = DateTimeOffset.MinValue;
            if (string.IsNullOrEmpty(raw))
                return false;
            string s = raw.Trim();

            // 去掉尾部括号里的时区名，例如「(中国标准时间)」
            int paren = s.IndexOf('(');
            if (paren > 0 && s.EndsWith(")"))
                s = s.Substring(0, paren).Trim();

            // GMT+0800 → +08:00；单独的 GMT → +00:00
            s = Regex.Replace(s, "GMT([+-])(\\d{2})(\\d{2})", "$1$2:$3");
            s = Regex.Replace(s, "\\bGMT\\b", "+00:00");

            // 去掉星期前缀（Sun/Mon/... ）
            s = Regex.Replace(s, "^(Sun|Mon|Tue|Wed|Thu|Fri|Sat)[a-z]*,?\\s+", "", RegexOptions.IgnoreCase);

            return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces, out when);
        }

        /// <summary>删掉 localStorage 里的一个键（用来清掉过期 captcha，逼网页重签）。</summary>
        private static async Task RemoveStorageAsync(WebView2 web, string key)
        {
            try
            {
                if (web == null || web.CoreWebView2 == null || string.IsNullOrEmpty(key))
                    return;
                string script = "(function(){try{localStorage.removeItem('" + key + "');return 'ok';}"
                              + "catch(e){return 'err';}})()";
                await web.CoreWebView2.ExecuteScriptAsync(script).ConfigureAwait(true);
            }
            catch
            {
                // 删键失败时循环继续读，过期 captcha 会被 IsExpired 跳过，超时后返回 null 由上层换路线
            }
        }

        /// <summary>ExecuteScriptAsync 的结果是 JSON 编码过的字符串，去掉外层引号。</summary>
        private static string Unquote(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "";
            string s = raw.Trim();
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
            {
                s = s.Substring(1, s.Length - 2);
                s = s.Replace("\\\"", "\"").Replace("\\\\", "\\")
                     .Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t")
                     .Replace("\\/", "/");
            }
            return s;
        }
    }
}
