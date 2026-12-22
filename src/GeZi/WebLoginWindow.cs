// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using GeZi.Core.Api;
using GeZi.Core.Accounts;
using GeZi.Core.Support;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.C139;
using GeZi.Providers.Ctfile;
using GeZi.Providers.Tianyi;
using GeZi.Providers.PikPak;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

using GeZi.Services;
namespace GeZi
{
    /// <summary>网盘内嵌登录窗口：加载官方登录页，用户登录后自动把 Cookie 抓回来。</summary>
    internal sealed class WebLoginWindow : Window
    {
        /// <summary>轮询间隔：读 Cookie 很便宜，1.5 秒足够灵敏。</summary>
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1.5);

        /// <summary>真实网络校验的最小间隔（登录过程会先出现中间态 Cookie）。</summary>
        private static readonly TimeSpan ValidateThrottle = TimeSpan.FromSeconds(5);

        private readonly PanKind _kind;
        private readonly Action<string> _onCaptured;     // 拿到有效 Cookie 后回调（UI 线程）
        private readonly Action<string> _log;

        private WebView2 _web;
        private TextBlock _status;

        /// <summary>状态圆点（2026-11-03 新增）：颜色随状态变，替代原来的一长串技术说明。</summary>
        private System.Windows.Shapes.Ellipse _statusDot;

        /// <summary>打开时是否先清掉内嵌浏览器的登录状态（见构造函数的参数说明）。</summary>
        private readonly bool _clearSessionOnStart;

        /// <summary>2026-11-04：打开时导航到的**自定义地址**。</summary>
        private readonly string _startUrl;

        private Button _manualBtn;
        // 🚨 2026-11-03：「换账号」按钮已从界面删除（用户要求），

        private System.Windows.Threading.DispatcherTimer _poll;
        private DateTime _lastValidateAt = DateTime.MinValue;
        private string _lastFailedCookie = "";
        /// <summary>localStorage 键名诊断是否已经记过（只记一次，避免刷日志）。</summary>
        private bool _diagLogged;

        /// <summary>状态栏上一次写过的文本。</summary>
        private string _lastStatusText = "";
        private bool _finished;
        private bool _validating;
        private string _dataFolder;

        /// <param name="kind">要登录的网盘。</param>
        /// <param name="onCaptured">拿到并验证通过的 Cookie（原始整串）。</param>
        /// <param name="log">日志回调（可为 null）。</param>
        /// <param name="clearSessionOnStart">打开时是否先清掉内嵌浏览器记住的登录状态。</param>
        /// <param name="startUrl">2026-11-04 新增：打开时导航到的自定义地址；null = 用默认登录页。</param>
        public WebLoginWindow(PanKind kind, Action<string> onCaptured, Action<string> log,
            bool clearSessionOnStart = false, string startUrl = null)
        {
            _kind = kind;
            _onCaptured = onCaptured;
            _log = log;
            _clearSessionOnStart = clearSessionOnStart;
            _startUrl = startUrl;

            Title = PanUrlParser.DisplayNameOf(kind) + " 登录";
            // 与其它弹窗统一：自绘标题栏 + 主题背景 + 主题字体。
            // ⚠️ 这里**不再**自己设 Width/Height/Background —— StyleWindow 会把高度补上标题栏那一截。
            DialogChrome.StyleWindow(this, 960, 760);

            BuildLayout();
            Loaded += OnLoaded;
            Closed += OnClosed;
        }

        private void BuildLayout()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // ---------- 顶部说明 ----------
            var top = new Border
            {
                Padding = new Thickness(20, 14, 20, 14),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            top.SetResourceReference(Border.BackgroundProperty, "AppBgBrush");
            top.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");

            // 🚨 2026-11-03 重做顶部（用户报「怎么这么多奇怪的字，普通用户根本不懂」）：
            var topPanel = new StackPanel();
            var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            var titleText = new TextBlock
            {
                Text = PanUrlParser.DisplayNameOf(_kind) + " 登录",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            titleRow.Children.Add(titleText);
            topPanel.Children.Add(titleRow);

            // 状态行：圆点 + 一句话（圆点颜色随状态变，比长句更直观）
            var statusRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 8, 0, 0),
            };
            _statusDot = new System.Windows.Shapes.Ellipse
            {
                Width = 7,
                Height = 7,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
            };
            _statusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextTertiaryBrush");
            statusRow.Children.Add(_statusDot);

            _status = new TextBlock
            {
                Text = "正在加载…",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            };
            _status.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            statusRow.Children.Add(_status);
            topPanel.Children.Add(statusRow);
            top.Child = topPanel;
            Grid.SetRow(top, 0);
            root.Children.Add(top);

            // WebView2 容器
            _web = new WebView2 { Visibility = Visibility.Hidden };
            Grid.SetRow(_web, 1);
            root.Children.Add(_web);

            // ---------- 底部按钮 ----------
            var bottom = new Border
            {
                Padding = new Thickness(20, 12, 20, 14),
                BorderThickness = new Thickness(0, 1, 0, 0),
            };
            bottom.SetResourceReference(Border.BackgroundProperty, "AppBgBrush");
            bottom.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");

            _manualBtn = DialogChrome.SecondaryButton("导入 Cookie");
            _manualBtn.ToolTip = "自动检测没反应时，从浏览器 DevTools 复制整串 Cookie 粘贴进来";
            _manualBtn.Click += (s, e) => ShowManualInput();

            // 🚨 2026-10-26 用户反馈：「点了内嵌登录之后，窗口一出现就自动登录回之前的账号，
            // 根因：内嵌浏览器用的是**按网盘固定的 profile 目录**（profile-aliyun / -quark …），

            var closeBtn = DialogChrome.SecondaryButton("取消");
            closeBtn.IsCancel = true;
            closeBtn.Click += (s, e) => Close();

            var btnRow = DialogChrome.ButtonRow(_manualBtn, closeBtn);
            btnRow.HorizontalAlignment = HorizontalAlignment.Right;
            bottom.Child = btnRow;
            Grid.SetRow(bottom, 2);
            root.Children.Add(bottom);

            Content = root;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            try
            {
                // 独立的用户数据目录：不污染本机 Edge 的配置与会话。
                _dataFolder = WebView2Runtime.CreateIsolatedDataFolder(_kind.ToString());

                var env = await CoreWebView2Environment.CreateAsync(
                    browserExecutableFolder: null,
                    userDataFolder: _dataFolder);

                await _web.EnsureCoreWebView2Async(env);

                var s = _web.CoreWebView2.Settings;
                s.AreDevToolsEnabled = false;
                s.AreDefaultContextMenusEnabled = false;
                s.IsStatusBarEnabled = false;
                s.IsPasswordAutosaveEnabled = false;
                s.IsGeneralAutofillEnabled = false;
                // 保留脚本/存储/第三方 Cookie —— 登录页是 SPA，全靠这些
                s.IsScriptEnabled = true;
                s.AreHostObjectsAllowed = false;

                // 桌面 UA：不伪装会拿到移动版布局，UC 登录页在窄视口下几乎没法操作
                _web.CoreWebView2.Settings.UserAgent =
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
                    + "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

                _web.CoreWebView2.NavigationCompleted += (s2, e2) =>
                {
                    _status.Text = e2.IsSuccess
                        ? "请在页面中完成登录。登录成功后本窗口会自动关闭。"
                        : "页面加载失败（" + e2.WebErrorStatus + "），可点「导入 Cookie」。";
                };

                // 🚨🚨 2026-11-03：登新账号时必须先清掉内嵌浏览器记住的登录状态。
                // 否则阿里/迅雷的页面会**瞬间跳进已登录首页**（用户报「点登录账号
                if (_clearSessionOnStart)
                {
                    SetStatus("正在准备登录…");
                    try
                    {
                        await ClearBrowsingDataAsync(_web.CoreWebView2);
                        _log?.Invoke("[登录] 已清除内嵌浏览器的登录状态（新账号模式）");
                    }
                    catch (Exception ex)
                    {
                        // 清不掉不阻塞：最坏情况是用户看到已登录页，还能点「导入 Cookie」。
                        _log?.Invoke("[登录] 清除登录状态失败（继续打开）：" + ex.Message);
                    }
                }

                _web.Visibility = Visibility.Visible;
                // 2026-11-04：有自定义地址就用它（注册流程），否则用默认登录页。
                string startUrl = string.IsNullOrEmpty(_startUrl) ? LoginUrlFor(_kind) : _startUrl;
                _web.CoreWebView2.Navigate(startUrl);

                StartPolling();
            }
            catch (Exception ex)
            {
                // 运行时缺失 / 创建失败：明确告知，并引导手动通道
                _status.Text = "内嵌登录无法启动：" + ex.Message
                    + "。可点下方「导入 Cookie」继续。";
                _log?.Invoke("[登录] WebView2 启动失败: " + ex.Message);
            }
        }

        /// <summary>「换账号」：清掉内嵌浏览器记住的登录状态，回到干净的登录页。</summary>
        /// <summary>清掉内嵌浏览器记住的登录状态（Cookie / localStorage / IndexedDB）。</summary>
        private static async Task ClearBrowsingDataAsync(CoreWebView2 core)
        {
            if (core == null) return;

            // 🚨 2026-10-28 的教训（保留说明）：原来的做法是两半：
            // 只清登录态相关的几类，保留 Cache —— 否则重新加载登录页会慢一大截。
            await core.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.Cookies
                | CoreWebView2BrowsingDataKinds.LocalStorage
                | CoreWebView2BrowsingDataKinds.IndexedDb);

            // 再补一发页面内清理：有些 SPA 把状态挂在内存 store 里，
            // 光清存储不清内存，页面自己还以为登着。这发只作为兜底。
            try
            {
                const string wipe =
                    "try{localStorage.clear();}catch(e){}"
                    + "try{sessionStorage.clear();}catch(e){}";
                await core.ExecuteScriptAsync(wipe);
            }
            catch
            {
                // 主清理已由 Profile.ClearBrowsingDataAsync 按存储类型覆盖所有 origin，这段页面内脚本只是补刀
            }

            // 给 Cookie 管理器一点落盘时间
            await Task.Delay(300);
        }


        private async Task SwitchAccountAsync()
        {
            var core = _web != null ? _web.CoreWebView2 : null;
            if (core == null) return;

            _status.Text = "正在清除内嵌浏览器记住的登录状态…";
            try
            {
                // 清理逻辑已抽到 ClearBrowsingDataAsync（打开时与换账号共用同一份）
                await ClearBrowsingDataAsync(core);

                // 重新打开登录页（加时间戳绕开缓存）
                string url = LoginUrlFor(_kind);
                core.Navigate(url + (url.Contains("?") ? "&" : "?") + "_r="
                    + DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture));

                _status.Text = "已清除上次的登录状态，请用另一个账号登录。已保存的账号不受影响。";
                _log?.Invoke("[登录] 已清除内嵌浏览器的登录状态（换账号）");
            }
            catch (Exception ex)
            {
                _status.Text = "清除登录状态失败：" + ex.Message + "，可直接点「导入 Cookie」。";
                _log?.Invoke("[登录] 清除内嵌登录状态失败: " + ex.Message);
            }
            finally
            {
            }
        }

        private static string LoginUrlFor(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return UcConstants.LoginUrl;
                // 阿里：必须用 alipan.com 域。2024 年起官网主体迁到这里，
                case PanKind.Aliyun: return "https://www.alipan.com/drive";
                case PanKind.Xunlei: return "https://pan.xunlei.com/";
                // 139：网页版入口（登录后 Cookie 落在 yun.139.com 域）。
                case PanKind.C139: return "https://yun.139.com/w/";
                // 城通：个人网盘后台（ctfile_session 在此域下发）。
                case PanKind.Ctfile: return "https://my.ctfile.com/";
                // 天翼：网页版入口（COOKIE_LOGIN_USER 在 cloud.189.cn 域）。
                case PanKind.Tianyi: return "https://cloud.189.cn/web/";
                // PikPak：网页版入口（登录后 refresh_token 在 localStorage 的 credentials_* 里）。
                case PanKind.PikPak: return "https://mypikpak.com/";
                default: return "https://pan.quark.cn/";
            }
        }

        private void StartPolling()
        {
            _poll = new System.Windows.Threading.DispatcherTimer { Interval = PollInterval };
            _poll.Tick += async (s, e) => await PollOnceAsync();
            _poll.Start();
        }

        /// <summary>阿里 / 迅雷是不是"令牌型"网盘 —— 它们的登录态**不在 Cookie 里**， 而是网页登录后写进 localStorage 的一个令牌（阿里是 OAuth 的 refresh_token，迅雷是 pan_to…</summary>
        private bool IsTokenKind
        {
            // 令牌型统一判据（阿里/迅雷/PikPak）；PikPak 实际走账密小窗，不会开本窗。
            get { return CredentialPolicies.IsTokenKind(_kind); }
        }

        private async Task PollOnceAsync()
        {
            if (_finished || _validating || _web.CoreWebView2 == null)
                return;

            if (IsTokenKind)
            {
                await PollTokenOnceAsync();
                return;
            }

            string cookie;
            try
            {
                cookie = await ReadCookieStringAsync();
            }
            catch
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(cookie))
                return;

            // ① 廉价预检：关键字段不齐就是登录中间态，别浪费一次网络请求。
            // 但要**把当前拿到了什么显示出来** —— 否则用户只能看到"一直在等"，
            if (!LooksPlausible(cookie))
            {
                // 🚨 2026-11-03：界面只留一句人话，技术细节进日志。
                // AGENTS.md 二十·文案规范明确禁止它们出现在界面上。
                SetStatus("等待登录…");
                _log?.Invoke("[登录] 已读到 " + CountCookies(cookie) + " 个 Cookie，尚未出现 "
                    + RequiredFieldsHint() + "（技术细节，仅日志）");
                return;
            }

            // ② 同一份凭证刚校验失败过，等它变化（或超时）再试
            if (cookie == _lastFailedCookie)
                return;

            // ③ 节流：校验走真实网络
            if (DateTime.UtcNow - _lastValidateAt < ValidateThrottle)
                return;

            _lastValidateAt = DateTime.UtcNow;
            _validating = true;
            try
            {
                SetStatus("正在验证…", "TextPrimaryBrush");

                var (ok, nick, error) = await ValidateAsync(cookie);
                if (ok)
                {
                    _finished = true;
                    try { _poll?.Stop(); } catch { /* 登录已判定成功；轮询计时器停不下来也会在窗口关闭时再停一次 */ }

                    SetStatus("登录成功：" + nick, "SuccessBrush");
                    _log?.Invoke("[登录] " + PanUrlParser.DisplayNameOf(_kind) + " 登录成功: " + nick);

                    _onCaptured?.Invoke(cookie);
                    Close();
                    return;
                }

                // 校验失败视为中间态，记下来继续等
                _lastFailedCookie = cookie;
                SetStatus("等待登录…");
            }
            finally
            {
                _validating = false;
            }
        }

        /// <summary>阿里 / 迅雷的轮询：从 localStorage 取令牌 → 真实校验 → 回调。</summary>
        private async Task PollTokenOnceAsync()
        {
            string token;
            try
            {
                token = await ReadTokenAsync();
            }
            catch
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                // 把存储结构直接摆到状态栏上：用户截一张图就能定位
                string diag = await DescribeStorageAsync();
                string text = string.IsNullOrEmpty(diag)
                    ? "等待登录完成…（尚未在网页里发现令牌）"
                    : "等待登录完成…（未发现令牌｜" + diag + "）";
                if (text != _lastStatusText)
                {
                    _lastStatusText = text;
                    _status.Text = text;
                }
                await DumpStorageKeysOnceAsync();
                return;
            }

            if (token == _lastFailedCookie)
                return;

            if (DateTime.UtcNow - _lastValidateAt < ValidateThrottle)
                return;

            _lastValidateAt = DateTime.UtcNow;
            _validating = true;
            try
            {
                SetStatus("正在验证…", "TextPrimaryBrush");

                var (ok, nick, error) = await ValidateTokenAsync(token);
                if (ok)
                {
                    _finished = true;
                    try { _poll?.Stop(); } catch { /* 令牌登录已成功并即将关窗；OnClosed 还会再停一次轮询，这里失败不影响结果 */ }

                    SetStatus("登录成功：" + nick, "SuccessBrush");
                    _log?.Invoke("[登录] " + PanUrlParser.DisplayNameOf(_kind) + " 登录成功: " + nick);

                    _onCaptured?.Invoke(token);
                    Close();
                    return;
                }

                _lastFailedCookie = token;
                SetStatus("等待登录…");
            }
            finally
            {
                _validating = false;
            }
        }

        /// <summary>从网页的 localStorage 里读登录令牌。</summary>
        private async Task<string> ReadTokenAsync()
        {
            if (_web?.CoreWebView2 == null)
                return "";

            string script = _kind == PanKind.Aliyun ? AliyunTokenScript
                : _kind == PanKind.PikPak ? PikPakTokenScript
                : XunleiTokenScript;

            string raw = await _web.CoreWebView2.ExecuteScriptAsync(script);
            return UnquoteJsString(raw);
        }

        /// <summary>读一次 sessionStorage / localStorage 的「键名 = 值结构」，拼成一行短文本。</summary>
        private async Task<string> DescribeStorageAsync()
        {
            if (_web?.CoreWebView2 == null)
                return "";
            try
            {
                // 输出「键名=值结构」而不是键名列表：只看键名无法区分
                string js = "(function(){try{"
                          + "function shape(v){"
                          + "  if(!v) return 'empty';"
                          + "  try{"
                          + "    var o=JSON.parse(v);"
                          + "    if(Array.isArray(o)) return 'array['+o.length+']';"
                          + "    if(o&&typeof o==='object') return 'obj{'+Object.keys(o).join('|')+'}';"
                          + "    return typeof o;"
                          + "  }catch(e){ return 'raw'+v.length; }"
                          + "}"
                          + "function dump(store,label){"
                          + "  var out=[];"
                          + "  try{"
                          + "    for(var i=0;i<store.length;i++){"
                          + "      var k=store.key(i)||'';"
                          + "      out.push(k+'='+shape(store.getItem(k)||''));"
                          + "    }"
                          + "  }catch(e){ out.push('<'+e.message+'>'); }"
                          + "  return out.length? label+'{'+out.join('; ')+'}' : label+'{}';"
                          + "}"
                          + "return dump(sessionStorage,'S')+' '+dump(localStorage,'L');"
                          + "}catch(e){return '';}})()";
                string raw = await _web.CoreWebView2.ExecuteScriptAsync(js);
                string keys = UnquoteJsString(raw);
                if (string.IsNullOrWhiteSpace(keys))
                    return "";
                keys = keys.Replace("\n", " ").Replace("\r", " ");
                // 状态栏高度有限，超长就截断：键名通常够定位，值结构后半段可省。
                return keys.Length > 200 ? keys.Substring(0, 200) + "…" : keys;
            }
            catch
            {
                // 诊断失败不影响主流程
                return "";
            }
        }

        /// <summary>读不到令牌时把存储结构记一次日志（只记一次：轮询每两秒一次，否则刷屏）。</summary>
        private async Task DumpStorageKeysOnceAsync()
        {
            if (_diagLogged)
                return;
            _diagLogged = true;
            try
            {
                // 🚨 2026-11-07：原来把整串 storage Cookie 结构拼进日志（142 次、每行数百字符），
                _log?.Invoke("[登录] " + PanUrlParser.DisplayNameOf(_kind)
                    + " 未找到令牌，请点「登录账号」重新登录。");
            }
            catch
            {
                // 诊断失败不影响主流程
            }
        }

        /// <summary>阿里云盘：令牌是 token 这个键里的一个 JSON 对象， 含 access_token，**可能**含 refresh_token。</summary>
        private const string AliyunTokenScript =
            @"(function(){
                try{
                  function store(name){
                    try{ return window[name]; }catch(e){ return null; }
                  }
                  function get(name, key){
                    var s=store(name);
                    if(!s) return null;
                    try{ return s.getItem(key); }catch(e){ return null; }
                  }
                  function keysOf(name){
                    var out=[];
                    var s=store(name);
                    if(!s) return out;
                    try{ for(var i=0;i<s.length;i++) out.push(s.key(i)); }catch(e){}
                    return out;
                  }
                  function parse(v){
                    if(!v) return null;
                    try{ return JSON.parse(v); }catch(e){ return null; }
                  }
                  // 递归找含 access_token / refresh_token 的那一层。
                  // 阿里把令牌包在对象里，有时还套一层字符串，所以要看穿几层。
                  function fields(o, depth){
                    if(!o || depth>4) return null;
                    if(typeof o==='string'){ return fields(parse(o), depth+1); }
                    if(Array.isArray(o)){
                      for(var i=0;i<o.length;i++){ var r=fields(o[i],depth+1); if(r) return r; }
                      return null;
                    }
                    if(typeof o!=='object') return null;
                    var a=o.access_token||o.accessToken||'';
                    var r=o.refresh_token||o.refreshToken||'';
                    if(typeof a==='string' && typeof r==='string' && (a||r)) return {a:a,r:r};
                    var nest=o.credentials||o.token||o.data||o.tokenInfo;
                    if(nest) return fields(nest, depth+1);
                    return null;
                  }
                  function good(t, min){
                    if(!t||typeof t!=='string') return '';
                    t=t.trim();
                    if(t.length<min) return '';
                    if(t==='null'||t==='undefined') return '';
                    return t;
                  }
                  var STORES=['sessionStorage','localStorage'];
                  var KEYS=['token','aliyundrive_token','aliyun_token','token_v2','openToken'];
                  var bestAccess='';
                  // 第一轮：已知键名，两个 storage 都看
                  for(var si=0; si<STORES.length; si++){
                    for(var ki=0; ki<KEYS.length; ki++){
                      var f=fields(parse(get(STORES[si],KEYS[ki])),0);
                      if(!f) continue;
                      var r=good(f.r,60);
                      if(r) return 'rt:'+r;                 // 有 refresh_token 立刻收工
                      var a=good(f.a,60);
                      if(a && !bestAccess) bestAccess=a;    // 先记下，继续找 refresh_token
                    }
                  }
                  // 第二轮：键名里带 token 的都扫一遍
                  for(var sj=0; sj<STORES.length; sj++){
                    var ks=keysOf(STORES[sj]);
                    for(var j=0;j<ks.length;j++){
                      var k=ks[j]||'';
                      if(k.toLowerCase().indexOf('token')<0) continue;
                      var f2=fields(parse(get(STORES[sj],k)),0);
                      if(!f2) continue;
                      var r2=good(f2.r,60);
                      if(r2) return 'rt:'+r2;
                      var a2=good(f2.a,60);
                      if(a2 && !bestAccess) bestAccess=a2;
                    }
                  }
                  return bestAccess ? ('at:'+bestAccess) : '';
                }catch(e){ return ''; }
              })()";
        /// <summary>迅雷云盘：令牌在 localStorage["credentials_Xqp0kJBXWhwaTpB6"] （多账号时带 @&lt;sub&gt; 后缀，sub 存在 current_sub 里），值是 JSON，含 …</summary>
        private const string XunleiTokenScript =
            @"(function(){
                try{
                  var CID='Xqp0kJBXWhwaTpB6';
                  function get(store,key){
                    try{ return store.getItem(key); }catch(e){ return null; }
                  }
                  // 迅雷把登录态写在 localStorage；sessionStorage 只在个别
                  // 版本里出现，所以 local 优先、session 兜底。
                  function raw(k){
                    var v=get(localStorage,k);
                    if(v) return v;
                    return get(sessionStorage,k)||null;
                  }
                  function allKeys(){
                    var out=[];
                    try{ for(var i=0;i<localStorage.length;i++) out.push(localStorage.key(i)); }catch(x){}
                    try{ for(var j=0;j<sessionStorage.length;j++) out.push(sessionStorage.key(j)); }catch(x){}
                    return out;
                  }
                  function parseObj(v){
                    if(!v||typeof v!=='string') return null;
                    try{
                      var o=JSON.parse(v);
                      return (o&&typeof o==='object')?o:null;
                    }catch(e){ return null; }
                  }
                  function hasToken(o){
                    return !!(o&&typeof o==='object'
                      &&(o.access_token||o.accessToken||o.token));
                  }
                  // 值可能被包成字符串 / 数组 / 对象若干层，逐层解到有令牌的那层。
                  function deep(o,d){
                    if(!o||d>4) return null;
                    if(typeof o==='string'){
                      var p=parseObj(o);
                      return p?deep(p,d+1):null;
                    }
                    if(Array.isArray(o)){
                      for(var i=0;i<o.length;i++){
                        var r=deep(o[i],d+1);
                        if(hasToken(r)) return r;
                      }
                      return null;
                    }
                    if(typeof o!=='object') return null;
                    if(hasToken(o)) return o;
                    var names=['credentials','token','data','auth','value'];
                    for(var k=0;k<names.length;k++){
                      if(o[names[k]]){
                        var r2=deep(o[names[k]],d+1);
                        if(hasToken(r2)) return r2;
                      }
                    }
                    return null;
                  }
                  function str(o,names){
                    for(var i=0;i<names.length;i++){
                      var v=o[names[i]];
                      if(typeof v==='string'&&v.trim()) return v.trim();
                    }
                    return '';
                  }
                  function good(t){
                    if(!t||typeof t!=='string') return '';
                    t=t.trim();
                    if(t.length<16) return '';
                    if(t==='null'||t==='undefined') return '';
                    return t;
                  }
                  var sub=raw('current_sub')||'';
                  var cands=[];
                  if(sub) cands.push('credentials_'+CID+'@'+sub);
                  cands.push('credentials_'+CID);
                  var o=null;
                  for(var i=0;i<cands.length;i++){
                    var p=deep(parseObj(raw(cands[i])),0);
                    if(hasToken(p)){ o=p; break; }
                  }
                  if(!o){
                    var ks=allKeys();
                    for(var j=0;j<ks.length;j++){
                      var k=(''+ks[j]).toLowerCase();
                      if(k.indexOf('credential')<0&&k.indexOf('xunlei')<0) continue;
                      var p2=deep(parseObj(raw(ks[j])),0);
                      if(hasToken(p2)){ o=p2; break; }
                    }
                  }
                  if(!o) return '';
                  var at=good(str(o,['access_token','accessToken','token']));
                  if(!at) return '';
                  var rt=good(str(o,['refresh_token','refreshToken']));
                  var sb=str(o,['sub'])||sub;
                  // captcha_<CID> 里存的是 pan 接口要的 X-Captcha-Token，
                  // 过期了就不能再带上，否则反而被判无效。
                  var cap='';
                  try{
                    // 2026-11-15: CID 不能写死 —— 迅雷网页不同入口签发的 aud 不同，
                    var ckeys=[];
                    ckeys.push('captcha_'+CID);
                    var allks=allKeys();
                    for(var q=0;q<allks.length;q++){
                      var qk=(''+allks[q]);
                      if(qk.lastIndexOf('captcha_',0)===0) ckeys.push(qk);
                    }
                    for(var r=0;r<ckeys.length && !cap;r++){
                      var c=parseObj(raw(ckeys[r]));
                      if(c&&c.token){
                        var exp=c.expires_at?Date.parse(c.expires_at):0;
                        if(!exp||exp>Date.now()) cap=good(''+c.token);
                      }
                    }
                  }catch(e){}
                  // deviceid 必须用网页自己那份：网页把它存在
                  var dev='';
                  try{
                    var dv=raw('deviceid');
                    if(dv) dev=good(''+dv);
                  }catch(e){}
                  if(!dev){
                    try{
                      var cs=(''+document.cookie).split(';');
                      for(var m=0;m<cs.length;m++){
                        var d=cs[m].replace(/^\s+/,'');
                        if(d.indexOf('deviceid=')===0){ dev=good(d.substring(9)); break; }
                      }
                    }catch(e){}
                  }
                  return 'xlrec:'+[at,rt,sb,dev,cap].join('|');
                }catch(e){ return ''; }
              })()";
        /// <summary>PikPak：令牌在 localStorage 的 credentials_&lt;clientId&gt;（多账号带 @&lt;sub&gt;），值是 JSON，含 refresh_token。</summary>
        private const string PikPakTokenScript =
            @"(function(){
                try{
                  var best='';
                  for(var i=0;i<localStorage.length;i++){
                    var k=localStorage.key(i)||'';
                    if(k.indexOf('credentials')!==0) continue;
                    try{
                      var o=JSON.parse(localStorage.getItem(k)||'null');
                      if(o&&typeof o.refresh_token==='string'&&o.refresh_token.length>20) best=o.refresh_token;
                    }catch(e){}
                  }
                  return best;
                }catch(e){ return ''; }
              })()";
        /// <summary>ExecuteScriptAsync 返回的是**JSON 编码过的**脚本结果 （字符串结果会带一层引号并转义），这里去掉那层壳。</summary>
        private static string UnquoteJsString(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return "";
            string s = raw.Trim();
            if (s.Length < 2 || s[0] != '"' || s[s.Length - 1] != '"')
                return s;

            // 去掉首尾引号后按 JSON 转义规则还原
            var sb = new StringBuilder(s.Length);
            int end = s.Length - 1;
            for (int i = 1; i < end; i++)
            {
                char c = s[i];
                if (c != '\\' || i + 1 >= end)
                {
                    sb.Append(c);
                    continue;
                }

                char n = s[++i];
                switch (n)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        // \uXXXX —— 4 位十六进制
                        if (i + 4 < end)
                        {
                            int code;
                            if (int.TryParse(s.Substring(i + 1, 4),
                                    System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture,
                                    out code))
                            {
                                sb.Append((char)code);
                                i += 4;
                                break;
                            }
                        }
                        sb.Append('u');
                        break;
                    default:
                        // 未知转义：原样保留，别吞字符
                        sb.Append('\\').Append(n);
                        break;
                }
            }
            return sb.ToString();
        }

        /// <summary>校验阿里 / 迅雷的令牌（真实网络请求）。</summary>
        private async Task<(bool ok, string nick, string error)> ValidateTokenAsync(string token)
        {
            try
            {
                if (_kind == PanKind.Aliyun)
                {
                    // 脚本会带回 rt: / at: 前缀：前者是能续期的 refresh_token，
                    // 后者是网页只给了短期 access_token（阿里新版常见）。
                    bool shortLived = token.StartsWith("at:", StringComparison.Ordinal);
                    string value = shortLived || token.StartsWith("rt:", StringComparison.Ordinal)
                        ? token.Substring(3)
                        : token;   // 手动粘贴等旧路径没有前缀，按 refresh_token 处理
                    using (var a = shortLived
                        ? new AliyunClient(null, null, null, value)
                        : new AliyunClient(value))
                    {
                        var (ok, nick) = await a.ValidateAsync().ConfigureAwait(true);
                        return (ok, ok ? nick : "",
                            ok ? "" : (shortLived ? "access_token 无效或已过期" : "refresh_token 无效或已过期"));
                    }
                }

                if (_kind == PanKind.PikPak)
                {
                    string value = token.StartsWith("pprt:", StringComparison.Ordinal)
                        ? token.Substring(5) : token;
                    using (var p = new PikPakClient(value, null))
                    {
                        var (ok, nick) = await p.ValidateAsync().ConfigureAwait(true);
                        return (ok, ok ? nick : "", ok ? "" : "refresh_token 无效或已过期");
                    }
                }

                // 网页登录返回的是打包记录（xlrec:at|rt|sub|dev|cap），
                string at = token;
                string cap = null;
                string rt, sb, dev;
                if (XunleiProtocol.TryParseRecord(token, out at, out rt, out sb, out dev, out cap))
                {
                    // 但 device_id 必须现在就传给客户端 —— 迅雷把设备标识和登录态绑定，
                }
                using (var x = new XunleiClient(at, string.IsNullOrEmpty(cap) ? null : cap,
                           null, string.IsNullOrEmpty(dev) ? null : dev))
                {
                    var (ok, nick) = await x.ValidateAsync().ConfigureAwait(true);
                    if (ok)
                        return (true, nick, "");
                    string why = string.IsNullOrEmpty(x.LastError)
                        ? "pan_token 无效或已过期"
                        : "pan_token 无效：" + x.LastError;
                    return (false, "", why);
                }
            }
            catch (Exception ex)
            {
                return (false, "", ex.Message);
            }
        }

        /// <summary>从当前 WebView 实例读 Cookie（原生 API，不走外部浏览器、不碰加密数据库）。</summary>
        private async Task<string> ReadCookieStringAsync()
        {
            // 登录态可能分散在这几个域下，逐个读再合并（参考同类项目 wenxi 的做法）
            string[] urls = CookieUrlsFor(_kind);

            var merged = new List<KeyValuePair<string, string>>();
            var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var url in urls)
            {
                IReadOnlyList<CoreWebView2Cookie> list = null;
                try
                {
                    list = await _web.CoreWebView2.CookieManager.GetCookiesAsync(url);
                }
                catch
                {
                    continue;
                }
                if (list == null)
                    continue;

                foreach (var c in list)
                {
                    if (c == null || string.IsNullOrEmpty(c.Name))
                        continue;
                    string value = c.Value ?? "";
                    // 后读到的覆盖先读到的（同域名优先级更高，按 urls 顺序由泛到具体）
                    int pos;
                    if (index.TryGetValue(c.Name, out pos))
                        merged[pos] = new KeyValuePair<string, string>(c.Name, value);
                    else
                    {
                        index[c.Name] = merged.Count;
                        merged.Add(new KeyValuePair<string, string>(c.Name, value));
                    }
                }
            }

            // 兜底：万一上面按域名一个都没读到，再试一次"取全部"
            if (merged.Count == 0)
            {
                try
                {
                    var all = await _web.CoreWebView2.CookieManager.GetCookiesAsync("");
                    if (all != null)
                    {
                        foreach (var c in all)
                        {
                            if (c == null || string.IsNullOrEmpty(c.Name))
                                continue;
                            if (index.ContainsKey(c.Name))
                                continue;
                            index[c.Name] = merged.Count;
                            merged.Add(new KeyValuePair<string, string>(c.Name, c.Value ?? ""));
                        }
                    }
                }
                catch
                {
                    // 按域名没读到 Cookie 才走这里，再失败就返回空串，界面继续轮询等登录
                }
            }

            if (merged.Count == 0)
                return "";

            var sb = new StringBuilder();
            foreach (var kv in merged)
            {
                if (sb.Length > 0)
                    sb.Append("; ");
                sb.Append(kv.Key).Append('=').Append(kv.Value);
            }
            return sb.ToString();
        }

        /// <summary>该网盘的 Cookie 所属域名（由泛到具体，后面的覆盖前面的）。</summary>
        private static string[] CookieUrlsFor(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc:
                    return new[]
                    {
                        "https://uc.cn",
                        "https://drive.uc.cn",
                        "https://pc-api.uc.cn",
                        "https://fast.uc.cn",
                    };
                case PanKind.Aliyun:
                    return new[]
                    {
                        "https://aliyundrive.com",
                        "https://www.aliyundrive.com",
                        "https://alipan.com",
                        "https://www.alipan.com",
                        "https://api.aliyundrive.com",
                    };
                case PanKind.Xunlei:
                    return new[]
                    {
                        "https://xunlei.com",
                        "https://pan.xunlei.com",
                        "https://api-pan.xunlei.com",
                    };
                case PanKind.C139:
                    // 139 登录态分散在移动云盘/彩云/和通行证三个域。
                    return new[]
                    {
                        "https://mail.10086.cn",
                        "https://caiyun.139.com",
                        "https://yun.139.com",
                    };
                case PanKind.Ctfile:
                    // 城通：.ctfile.com 全域（ctfile_session 由登录接口下发）。
                    return new[]
                    {
                        "https://ctfile.com",
                        "https://www.ctfile.com",
                        "https://my.ctfile.com",
                    };
                case PanKind.Tianyi:
                    // 天翼：.189.cn 全域（COOKIE_LOGIN_USER 在 cloud.189.cn）。
                    return new[]
                    {
                        "https://189.cn",
                        "https://cloud.189.cn",
                    };
                default:
                    return new[] { "https://pan.quark.cn" };
            }
        }

        private bool LooksPlausible(string cookie)
        {
            switch (_kind)
            {
                case PanKind.Uc:
                    // 与 wenxi 一致：__pus 与 __puus 都存在即可（不做网络校验）
                    return UcDriveClient.LooksLikeCompleteUcCookie(cookie);
                case PanKind.Quark:
                    // 少了 __puus 就只是游客态，真实校验必然失败 —— 先在这里挡掉，
                    return cookie.IndexOf(UcConstants.CookiePus, StringComparison.Ordinal) >= 0
                        && cookie.IndexOf(QuarkConstants.LoginCookieKey, StringComparison.Ordinal) >= 0;
                case PanKind.C139:
                    // 139：authorization 或 auth_token 任一出现即算登录中间态完成。
                    return cookie.IndexOf("authorization", StringComparison.OrdinalIgnoreCase) >= 0
                        || cookie.IndexOf("auth_token", StringComparison.OrdinalIgnoreCase) >= 0;
                case PanKind.Ctfile:
                    // 城通：ctfile_session 是唯一的登录会话键。
                    return cookie.IndexOf("ctfile_session", StringComparison.OrdinalIgnoreCase) >= 0;
                case PanKind.Tianyi:
                    // 天翼：COOKIE_LOGIN_USER / LOGIN_USER 任一出现即已登录。
                    return cookie.IndexOf("COOKIE_LOGIN_USER", StringComparison.OrdinalIgnoreCase) >= 0
                        || cookie.IndexOf("LOGIN_USER", StringComparison.OrdinalIgnoreCase) >= 0;
                default:
                    // 其它网盘暂时只要求非空，交给真实校验判定
                    return cookie.Length > 20;
            }
        }

        /// <summary>统计 Cookie 串里有几个键值对（只用于状态提示）。</summary>
        private static int CountCookies(string cookie)
        {
            if (string.IsNullOrEmpty(cookie))
                return 0;
            int n = 0;
            foreach (var part in cookie.Split(';'))
            {
                if (part.IndexOf('=') > 0)
                    n++;
            }
            return n;
        }

        /// <summary>提示当前网盘需要哪几个关键 Cookie。</summary>
        /// <summary>统一设置状态：文字 + 圆点颜色。</summary>
        /// <param name="text">给人看的一句话。</param>
        /// <param name="brushKey">圆点颜色的资源键；null = 默认三级色。</param>
        private void SetStatus(string text, string brushKey = null)
        {
            try
            {
                if (_status != null) _status.Text = text ?? "";
                if (_statusDot != null)
                {
                    _statusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
                        string.IsNullOrEmpty(brushKey) ? "TextTertiaryBrush" : brushKey);
                }
            }
            catch
            {
                // 窗口可能已关闭或控件已释放；状态文字只影响提示，登录结论由 Cookie 回调决定
            }
        }


        private string RequiredFieldsHint()
        {
            switch (_kind)
            {
                case PanKind.Uc:
                    return UcConstants.CookiePus + " / " + UcConstants.CookiePuus;
                case PanKind.Quark:
                    return UcConstants.CookiePus + " / " + QuarkConstants.LoginCookieKey;
                case PanKind.C139:
                    return "authorization / auth_token";
                case PanKind.Ctfile:
                    return "ctfile_session";
                case PanKind.Tianyi:
                    return "COOKIE_LOGIN_USER / LOGIN_USER";
                default:
                    return "登录凭证";
            }
        }

        private async Task<(bool ok, string nick, string error)> ValidateAsync(string cookie)
        {
            switch (_kind)
            {
                case PanKind.Uc:
                    using (var uc = new UcDriveClient(cookie))
                        return await uc.ValidateCookieAsync(cookie).ConfigureAwait(true);
                case PanKind.Quark:
                    // pan.quark.cn，会被 TLS 指纹 RST），失败后自动回退到 ListDirAsync，
                    using (var q = new QuarkClient(cookie))
                    {
                        var (qok, qnick) = await q.ValidateAsync().ConfigureAwait(true);
                        return (qok, qok ? qnick : "", qok ? "" : "Cookie 校验未通过（可能未登录或已过期）");
                    }
                case PanKind.C139:
                    using (var c139 = new C139Client(cookie))
                    {
                        var (ok139, nick139) = await c139.ValidateAsync().ConfigureAwait(true);
                        return (ok139, ok139 ? nick139 : "",
                            ok139 ? "" : (string.IsNullOrEmpty(c139.LastError) ? "Cookie 无效或已过期" : c139.LastError));
                    }
                case PanKind.Ctfile:
                    using (var ct = new CtfileClient(cookie))
                    {
                        var (okct, nickct) = await ct.ValidateAsync().ConfigureAwait(true);
                        return (okct, okct ? nickct : "",
                            okct ? "" : (string.IsNullOrEmpty(ct.LastError) ? "Cookie 无效或已过期" : ct.LastError));
                    }
                case PanKind.Tianyi:
                    using (var ty = new TianyiClient(cookie))
                    {
                        var (okty, nickty) = await ty.ValidateAsync().ConfigureAwait(true);
                        return (okty, okty ? nickty : "",
                            okty ? "" : (string.IsNullOrEmpty(ty.LastError) ? "Cookie 无效或已过期" : ty.LastError));
                    }
                default:
                    // 其它网盘：先按"拿到 Cookie"接受（阿里/迅雷用的是 token 不是 Cookie，
                    // 后续单独实现），这里保持行为明确而不是假装成功。
                    return (false, "", "该网盘的内嵌登录尚未实现，请用手动粘贴。");
            }
        }

        private void ShowManualInput()
        {
            var dlg = new ManualCookieDialog(this, _kind);
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Cookie))
            {
                _finished = true;
                try { _poll?.Stop(); } catch { /* 手动粘贴成功后即将关窗，OnClosed 会再停一次轮询 */ }
                _onCaptured?.Invoke(dlg.Cookie.Trim());
                Close();
            }
        }

        private void OnClosed(object sender, EventArgs e)
        {
            try { _poll?.Stop(); } catch { /* 关窗收尾：轮询可能已停过，重复 Stop 无害 */ }

            try
            {
                if (_web != null)
                {
                    _web.Dispose();
                    _web = null;
                }
            }
            catch
            {
                // WebView2 已随窗口关闭，Dispose 失败也只是进程退出时回收
            }

            // 不删数据目录：这里是按网盘固定的 profile，删掉就等于把登录态一起扔了。
            // 目录本身在 %LOCALAPPDATA%\GeZi\webview2 下，属于用户配置，应当保留。
            _dataFolder = null;
        }
    }

    /// <summary>手动粘贴 Cookie 的兜底对话框。</summary>
    internal sealed class ManualCookieDialog : Window
    {
        public string Cookie { get; private set; }

        public ManualCookieDialog(Window owner, PanKind kind)
        {
            Owner = owner;
            Title = "导入 " + PanUrlParser.DisplayNameOf(kind) + " Cookie";
            // 与其它弹窗统一外壳（自绘标题栏 + 主题背景 + 主题字体）
            DialogChrome.StyleWindow(this, 640, 340);

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // ⚠️ 这里**不再**画 <c>PageTitle</c>：标题栏（BuildCaption）已经把

            string hint = kind == PanKind.Uc
                ? "需要同时包含 __pus 与 __puus。获取方式：登录 drive.uc.cn → F12 → Application → Cookies → 复制整串。"
                : kind == PanKind.Quark
                    ? "需要同时包含 __pus 与 __puus。获取方式：登录 pan.quark.cn → F12 → Application → Cookies → 复制整串。"
                    : kind == PanKind.C139
                        ? "需要包含 authorization 或 auth_token。获取方式：登录 yun.139.com → F12 → Application → Cookies → 复制整串。"
                        : kind == PanKind.Ctfile
                            ? "需要包含 ctfile_session。获取方式：登录 my.ctfile.com → F12 → Application → Cookies → 复制整串。"
                            : kind == PanKind.Tianyi
                                ? "需要包含 COOKIE_LOGIN_USER 或 LOGIN_USER。获取方式：登录 cloud.189.cn → F12 → Application → Cookies → 复制整串。"
                                : kind == PanKind.PikPak
                                    ? "需要 refresh_token。获取方式：网页登录 mypikpak.com → F12 → Application → Local Storage → credentials_* → 复制 refresh_token。"
                                    : "请粘贴完整的凭证串。";

            var body = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var tip = DialogChrome.Hint(hint, 0, 8);
            Grid.SetRow(tip, 0);
            body.Children.Add(tip);

            // 🚨 2026-10-26 用户反馈（附截图）：「这个输入框太丑太僵硬」。
            // 根因：这个 TextBox 原来**没有套任何样式**，走的是 WPF 默认外观 ——
            var box = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas, monospace"),
                FontSize = 12,
                Padding = new Thickness(12, 10, 12, 10),
                VerticalContentAlignment = VerticalAlignment.Top,
            };
            var tbStyle = TryFindResource("AppTextBox") as Style;
            if (tbStyle != null) box.Style = tbStyle;
            // 样式里的单行约定（Disabled）在样式应用之后覆盖，顺序不能反。
            box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            box.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Grid.SetRow(box, 1);
            body.Children.Add(box);
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            var ok = DialogChrome.PrimaryButton("确定");
            ok.IsDefault = true;
            ok.MinWidth = 84;
            ok.Click += (s, e) =>
            {
                Cookie = box.Text;
                DialogResult = true;
            };
            var cancel = DialogChrome.SecondaryButton("取消");
            cancel.IsCancel = true;
            cancel.MinWidth = 84;

            var row = DialogChrome.ButtonRow(ok, cancel);
            row.HorizontalAlignment = HorizontalAlignment.Right;
            row.Margin = new Thickness(0, 12, 0, 0);
            Grid.SetRow(row, 2);
            root.Children.Add(row);

            Content = root;
        }
    }
}