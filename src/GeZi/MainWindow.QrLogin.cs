// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（2026-10-24）

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;   // ToggleButton（续传列表的真复选框）
using System.Windows.Data;                  // Binding（同上）
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;   // RenderTargetBitmap（主题切换的双快照）
using System.Windows.Threading;
using GeZi.Core.Api;
using GeZi.DownloadEngine;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Services;
using System.Text.RegularExpressions;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using SelectionMode = System.Windows.Controls.SelectionMode;
using MessageBox = System.Windows.MessageBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Run = System.Windows.Documents.Run;
using TextTrimming = System.Windows.TextTrimming;
using DiagClock = System.Diagnostics.Stopwatch;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window
    {

        /// <summary>「识别二维码」——夸克分享有时只给二维码图片、不给链接。</summary>
        private void OnScanQrClick(object sender, RoutedEventArgs e)
        {
            try
            {
                var win = new ScanQrWindow(ApplyScannedText, Log)
                {
                    Owner = this,
                };
                win.ShowDialog();
            }
            catch (Exception ex)
            {
                Log("打开二维码识别窗口失败: " + ex.Message);
            }
        }


        /// <summary>把识别出来的文本落到界面上。</summary>
        private void ApplyScannedText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            text = text.Trim();

            try
            {
                LinkBox.Text = text;
                LinkBox.CaretIndex = text.Length;

                // 找分享链接并提码。
                var info = ShareUrlParser.Parse(text);
                bool looksLikeLink = !string.IsNullOrEmpty(info.PwdId);

                if (!looksLikeLink)
                {
                    // 非分享链接：只填不解析。
                    LogDetail("二维码识别为：" + text);
                    if (info.IsKouling)
                    {
                        AppDialog.Show(this,
                            "识别出的内容是一条夸克口令：\n\n" + text + "\n\n"
                            + "它不是分享链接，本工具无法直接解析。\n"
                            + "请到夸克 App 里打开它，进入分享页后点「分享」→「复制链接」，"
                            + "再把链接粘进来。",
                            "这是夸克口令", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        AppDialog.Show(this,
                            "二维码识别成功，但内容看起来不是分享链接：\n\n" + text + "\n\n" +
                            "已填进链接框，你可以自己确认一下。",
                            "识别结果", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    return;
                }

                // 分享链接→回填提取码。
                if (!string.IsNullOrEmpty(info.Passcode))
                    PassBox.Text = info.Passcode;

                LogDetail("二维码识别出分享链接，开始解析…");
                OnParseClick(null, null);
            }
            catch (Exception ex)
            {
                LogDetail("处理识别结果失败: " + ex.Message);
            }
        }


        /// <summary>给迅雷 provider 挂上「网页取验证码」与「请求层自动续期落盘」的钩子。</summary>
        private IPanProvider AttachXunleiCaptcha(IPanProvider provider)
        {
            var xunlei = provider as XunleiClient;
            if (xunlei != null)
            {
                xunlei.CaptchaRefresher = XunleiCaptchaFetcher.FetchAsync;
                // 2026-12-07：验证码换盾加 Detail 日志（client_id/device_id/拒发，掩码）。
                XunleiClient.Log = msg => FileLog.Write(LogLevel.Detail, msg);
                // 2026-12-20：请求层 401 自动续期成功后立刻落盘 ——
                // refresh_token 单次有效，不存就会作废，下次启动反而要重新登录。
                xunlei.TokenRenewed = (access, refresh, fromWeb) =>
                {
                    try
                    {
                        if (_settings == null)
                            return;
                        _settings.XunleiPanToken = access;
                        if (!string.IsNullOrEmpty(refresh))
                        {
                            if (fromWeb)
                                _settings.XunleiWebRefreshToken = refresh;
                            else
                                _settings.XunleiRefreshToken = refresh;
                        }
                        SettingsStore.Save(_settings);
                        LogDetail("迅雷令牌已在请求中自动续期并保存");
                    }
                    catch (Exception ex)
                    {
                        LogDetail("迅雷自动续期落盘失败：" + ex.Message);
                    }
                };
            }
            return provider;
        }


        // ---- 内嵌登录（WebView2） ----

        /// <summary>UC 内嵌登录：开 WebView2 窗口加载官方登录页，登录成功后自动把 Cookie 填回输入框。</summary>
        /// <summary>「缺少 WebView2 运行时」的统一提示。</summary>
        private void ShowWebView2Missing(string fallbackHint)
        {
            AppDialog.Show(this,
                "缺少 WebView2 运行时，内嵌登录用不了。\n\n"
                + "不影响使用 —— " + fallbackHint + "\n\n"
                + "想用内嵌登录的话，装一下 WebView2 运行时即可（约 2 MB）：\n"
                + WebView2Runtime.ConsumerDownloadUrl,
                "缺少 WebView2 运行时", MessageBoxButton.OK, MessageBoxImage.Information);
        }


        private void OnUcWebLogin(object sender, RoutedEventArgs e)
        {
            if (!WebView2Runtime.IsInstalled)
            {
                ShowWebView2Missing("仍然可以在下方输入框里手动粘贴 Cookie。");
                return;
            }

            try
            {
                var win = new WebLoginWindow(PanKind.Uc,
                    cookie =>
                    {
                        // 复用扫码：校验→保存→保活→建档。
                        if (UcCookieBox != null)
                            UcCookieBox.Text = cookie;
                        _ = ApplyLoginAsync(cookie, PanKind.Uc);
                        Log("UC网盘 内嵌登录成功，凭证已保存。");
                        RefreshUcRuntimeStatus();
                    },
                    // 新账号→先清 Cookie。
                    msg => LogDetail(msg), clearSessionOnStart: true)
                {
                    Owner = this,
                };
                win.ShowDialog();
            }
            catch (Exception ex)
            {
                Log("打开内嵌登录失败: " + ex.Message);
            }
        }


        /// <summary>夸克内嵌登录：与 UC 同一套 WebView2 方案。</summary>
        // ==== 登录菜单/注册（2026-11-02） ====

        /// <summary>统一的「打开内嵌登录窗口登新账号」入口（账号列表等处调用）。</summary>
        private void OpenWebLoginForNewAccount(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark: OnQuarkWebLogin(this, new RoutedEventArgs()); break;
                case PanKind.Uc: OnUcWebLogin(this, new RoutedEventArgs()); break;
                case PanKind.Aliyun: OnAliyunWebLogin(this, new RoutedEventArgs()); break;
                case PanKind.Xunlei: OnXunleiWebLogin(this, new RoutedEventArgs()); break;
                // 2026-12-22：八家统一走内嵌网页登录（城通/PikPak 也支持了内嵌登录）。
                case PanKind.C139: OnC139WebLogin(this, new RoutedEventArgs()); break;
                case PanKind.Tianyi: OnTianyiWebLogin(this, new RoutedEventArgs()); break;
                case PanKind.Ctfile: OnCtfileWebLogin(this, new RoutedEventArgs()); break;
                case PanKind.PikPak: OnPikPakWebLogin(this, new RoutedEventArgs()); break;
            }
        }


        /// <summary>夸克「登录账号」：弹出扫码 / 内嵌两种方式。</summary>
        private void OnQuarkLoginMenu(object sender, RoutedEventArgs e)
        {
            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("扫码登录", (Action)(() => OnQuarkPanScan(sender, e))),
                Tuple.Create("内嵌登录", (Action)(() => OnQuarkWebLogin(sender, e))),
            });
        }

        /// <summary>夸克「注册账号」：软件内注册（完成后自动登录）/ 浏览器打开。</summary>
        private void OnQuarkRegisterMenu(object sender, RoutedEventArgs e)
        {
            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("软件内注册",
                    (Action)(() => OpenWebLoginForRegister(PanKind.Quark))),
                Tuple.Create("浏览器打开",
                    (Action)(() => OpenRegisterInBrowser(PanKind.Quark))),
            });
        }

        /// <summary>UC / 阿里 / 迅雷「注册账号」：两种方式同上。</summary>
        private void OnPanRegisterMenu(object sender, RoutedEventArgs e)
        {
            var fe = sender as FrameworkElement;
            PanKind kind;
            if (fe == null || !Enum.TryParse(fe.Tag as string, true, out kind))
                return;

            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("软件内注册",
                    (Action)(() => OpenWebLoginForRegister(kind))),
                Tuple.Create("浏览器打开",
                    (Action)(() => OpenRegisterInBrowser(kind))),
            });
        }

        /// <summary>在按钮下方弹一个轻量选择菜单（ContextMenu），而不是整块对话框。</summary>
        private void ShowChoiceMenu(object sender, Tuple<string, Action>[] items)
        {
            var fe = sender as FrameworkElement;
            if (fe == null || items == null || items.Length == 0)
                return;

            // 🚨🚨2026-11-03 重做：
            var pop = new System.Windows.Controls.Primitives.Popup
            {
                PlacementTarget = fe,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                StaysOpen = false,
                AllowsTransparency = true,
                VerticalOffset = 6,
                HorizontalOffset = 0,
            };

            var panel = new StackPanel();
            foreach (var it in items)
            {
                var btn = new Button
                {
                    Content = it.Item1,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    // 2026-11-08：改 GhostButton（透明+浅灰圆角）。
                    Style = (Style)TryFindResource("GhostButton"),
                    Padding = new Thickness(14, 8, 14, 8),
                    FontSize = 12.5,
                    Cursor = System.Windows.Input.Cursors.Hand,
                };
                btn.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
                var action = it.Item2;
                btn.Click += (s2, e2) =>
                {
                    try { pop.IsOpen = false; } catch { /* 关菜单失败只是 Popup 留在原地；下一行 action 照常执行，再点一次会重开/关闭。 */ }
                    try { action(); } catch (Exception ex) { Log("操作失败：" + ex.Message); }
                };
                panel.Children.Add(btn);
            }

            var border = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(4),
                Child = panel,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 16,
                    ShadowDepth = 2,
                    Direction = 270,
                    Opacity = 0.10,
                },
            };
            border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "BorderBrushSoft");
            pop.Child = border;
            pop.IsOpen = true;
        }

        /// <summary>打开内嵌窗口做**注册**（不是登录）。</summary>
        private void OpenWebLoginForRegister(PanKind kind)
        {
            if (!WebView2Runtime.IsInstalled)
            {
                ShowWebView2Missing("可以改用「用浏览器打开注册页」。");
                return;
            }
            try
            {
                var win = new WebLoginWindow(kind,
                    captured =>
                    {
                        if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                        {
                            _ = ApplyLoginAsync(captured, kind);
                            Log(PanUrlParser.DisplayNameOf(kind) + " 内嵌注册完成，已自动登录。");
                        }
                        else
                        {
                            // 阿里/迅雷返令牌，走 provider。
                            _ = ApplyProviderLoginAsync(kind, captured, true);
                            Log(PanUrlParser.DisplayNameOf(kind) + " 内嵌注册完成，已自动登录。");
                        }
                    },
                    // 注册=新账号→先清 Cookie。
                    msg => LogDetail(msg), clearSessionOnStart: true,
                    // 🚨2026-11-04：注册开指定分享链接；三处共用 RegisterUrlFor。
                    startUrl: RegisterUrlFor(kind))
                {
                    Owner = this,
                    Title = PanUrlParser.DisplayNameOf(kind) + " 注册",
                };
                win.ShowDialog();
            }
            catch (Exception ex)
            {
                Log("打开注册窗口失败: " + ex.Message);
            }
        }

        /// <summary>用系统默认浏览器打开注册页。</summary>
        private void OpenRegisterInBrowser(PanKind kind)
        {
            string url = RegisterUrlFor(kind);
            if (ShellLaunch.OpenUrl(url))
            {
                Log("已用浏览器打开" + PanUrlParser.DisplayNameOf(kind) + "注册页：" + url);
                AppDialog.Show(this,
                    "已用浏览器打开注册页。\n\n"
                    + "注册并登录后，回到本软件点「登录账号 → 内嵌登录」即可完成绑定。\n"
                    + "（软件不会去读取你浏览器的登录信息。）",
                    "用浏览器注册", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                Log("打不开浏览器，请手动访问：" + url);
                AppDialog.Show(this,
                    "无法启动浏览器。\n\n请手动复制下方地址到浏览器打开：\n\n" + url,
                    "需要手动打开", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>各家网盘的**注册页地址**（2026-11-04 用户提供）。</summary>
        internal static string RegisterUrlFor(PanKind kind)
        {
            switch (kind)
            {
                // 夸克：用户分享链接。
                case PanKind.Quark:
                    return "https://pan.quark.cn/s/234325c983b4";
                // UC：public=1 公开页。
                case PanKind.Uc:
                    return "https://drive.uc.cn/s/0ba8ff14f51a4?public=1";
                // 迅雷：pwd=h279。
                case PanKind.Xunlei:
                    return "https://pan.xunlei.com/s/VP5uYi2KNhi70haf2_c09hZFA1?pwd=h279#";
                // 阿里：官网首页。
                case PanKind.Aliyun:
                    return "https://www.alipan.com/";
                // 139：移动云盘官网。
                case PanKind.C139:
                    return "https://yun.139.com/";
                // 城通：官网首页。
                case PanKind.Ctfile:
                    return "https://www.ctfile.com/";
                // 天翼：天翼云盘官网。
                case PanKind.Tianyi:
                    return "https://cloud.189.cn/";
                // PikPak：官网首页（境外接口需网络可达）。
                case PanKind.PikPak:
                    return "https://mypikpak.com/";
                default:
                    return "https://pan.quark.cn/";
            }
        }


        private void OnQuarkWebLogin(object sender, RoutedEventArgs e)
        {
            if (!WebView2Runtime.IsInstalled)
            {
                ShowWebView2Missing("仍然可以用上面的二维码登录。");
                return;
            }

            try
            {
                var win = new WebLoginWindow(PanKind.Quark,
                    cookie =>
                    {
                        // 复用扫码：校验→保存→保活→存档
                        _ = ApplyLoginAsync(cookie, PanKind.Quark);
                        Log("夸克网盘 内嵌登录成功，凭证已保存。");
                    },
                    // 新账号→先清 Cookie。
                    msg => LogDetail(msg), clearSessionOnStart: true)
                {
                    Owner = this,
                };
                win.ShowDialog();
            }
            catch (Exception ex)
            {
                Log("打开内嵌登录失败: " + ex.Message);
            }
        }


        /// <summary>阿里云盘内嵌登录：登录后自动从 localStorage 取 refresh_token。</summary>
        private void OnAliyunWebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.Aliyun);
        }


        /// <summary>迅雷「登录账号」：弹出短信登录 / 内嵌登录两种方式（2026-12-22 同夸克）。</summary>
        private void OnXunleiLoginMenu(object sender, RoutedEventArgs e)
        {
            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("短信登录", (Action)(() => OnXunleiAccountLogin(sender, e))),
                Tuple.Create("内嵌登录", (Action)(() => OnXunleiWebLogin(sender, e))),
            });
        }


        /// <summary>迅雷云盘短信登录（手机号 + 验证码）：拿长期 refresh_token，比网页登录更耐用。</summary>
        private void OnXunleiAccountLogin(object sender, RoutedEventArgs e)
        {
            try
            {
                var win = new XunleiLoginWindow(_settings.XunleiDeviceId,
                    (result, deviceId) =>
                    {
                        // 设备标识必须存下来复用，否则下次登录会被当成新设备。
                        if (!string.IsNullOrEmpty(deviceId))
                            _settings.XunleiDeviceId = deviceId;
                        _settings.XunleiRefreshToken = result.RefreshToken ?? "";

                        // access_token 就是业务令牌，直接当 pan_token 用。
                        if (XunleiTokenBox != null)
                            XunleiTokenBox.Text = result.AccessToken ?? "";

                        ApplySettings();
                        Log("迅雷账号登录成功，已保存长期令牌（昵称=" + (result.NickName ?? "") + "）。");
                        if (!string.IsNullOrEmpty(result.NickName))
                            _settings.Who = result.NickName;

                        // 立刻设成当前账号
                        _ = ApplyProviderLoginAsync(PanKind.Xunlei, result.AccessToken ?? "");
                    },
                    msg => LogDetail(msg))
                {
                    Owner = this,
                };
                win.ShowDialog();
            }
            catch (Exception ex)
            {
                Log("迅雷账号登录失败: " + ex.Message);
                AppDialog.Show(this, "打开账号登录失败：\n\n" + ex.Message,
                    "迅雷登录", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }


        /// <summary>迅雷云盘内嵌登录：登录后自动从 localStorage 取 pan_token。</summary>
        private void OnXunleiWebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.Xunlei);
        }


        /// <summary>移动 139 内嵌登录：登录后自动抓网页 Cookie（yun.139.com 域）。</summary>
        private void OnC139WebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.C139);
        }


        /// <summary>天翼云盘内嵌登录：登录后自动抓网页 Cookie（cloud.189.cn 域）。</summary>
        private void OnTianyiWebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.Tianyi);
        }


        /// <summary>城通「登录账号」：弹出密码登录 / 内嵌登录两种方式（2026-12-22 同夸克）。</summary>
        private void OnCtfileLoginMenu(object sender, RoutedEventArgs e)
        {
            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("密码登录", (Action)(() => OnCtfilePasswordLogin(sender, e))),
                Tuple.Create("内嵌登录", (Action)(() => OnCtfileWebLogin(sender, e))),
            });
        }


        /// <summary>PikPak「登录账号」：弹出密码登录 / 内嵌登录两种方式（2026-12-22 同夸克）。</summary>
        private void OnPikPakLoginMenu(object sender, RoutedEventArgs e)
        {
            ShowChoiceMenu(sender, new[]
            {
                Tuple.Create("密码登录", (Action)(() => OnPikPakPasswordLogin(sender, e))),
                Tuple.Create("内嵌登录", (Action)(() => OnPikPakWebLogin(sender, e))),
            });
        }


        /// <summary>城通网盘内嵌登录：网页登录 my.ctfile.com 后自动抓 Cookie。</summary>
        private void OnCtfileWebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.Ctfile);
        }


        /// <summary>PikPak 内嵌登录：网页登录 mypikpak.com 后自动从 localStorage 取 refresh_token。</summary>
        private void OnPikPakWebLogin(object sender, RoutedEventArgs e)
        {
            OpenProviderWebLogin(PanKind.PikPak);
        }


        /// <summary>城通网盘账密登录：开 PanPasswordLoginWindow，成功后写 Cookie 字段并设当前账号。</summary>
        private void OnCtfilePasswordLogin(object sender, RoutedEventArgs e)
        {
            OpenPasswordLogin(PanKind.Ctfile);
        }


        /// <summary>PikPak 账密登录：开 PanPasswordLoginWindow，成功后写 refresh_token + 设备指纹。</summary>
        private void OnPikPakPasswordLogin(object sender, RoutedEventArgs e)
        {
            OpenPasswordLogin(PanKind.PikPak);
        }


        /// <summary>城通 / PikPak 共用的账密小窗入口：成功→写字段→保存→刷卡片→校验设当前账号。</summary>
        private void OpenPasswordLogin(PanKind kind)
        {
            try
            {
                var win = new PanPasswordLoginWindow(kind,
                    kind == PanKind.PikPak ? _settings.PikPakDeviceId : null)
                {
                    Owner = this,
                };
                if (win.ShowDialog() != true)
                    return;

                string credential;
                if (kind == PanKind.Ctfile)
                {
                    credential = win.OutCookie ?? "";
                    _settings.CtfileCookie = credential;
                }
                else
                {
                    // PikPak 统一存 pprt: 前缀串；设备指纹登录时生成、永久保存。
                    string rt = win.OutRefreshToken ?? "";
                    credential = rt.StartsWith("pprt:", StringComparison.Ordinal) ? rt : "pprt:" + rt;
                    _settings.PikPakRefreshToken = credential;
                    if (!string.IsNullOrEmpty(win.OutDeviceId))
                        _settings.PikPakDeviceId = win.OutDeviceId;
                }
                SettingsStore.Save(_settings);
                RefreshPanCards();
                Log(PanUrlParser.DisplayNameOf(kind) + " 账密登录成功，凭证已保存。");
                // 即设当前账号（内部会再校验一次并建档）。
                _ = ApplyProviderLoginAsync(kind, credential);
            }
            catch (Exception ex)
            {
                Log("打开账密登录失败: " + ex.Message);
            }
        }


        /// <summary>provider 通道各家共用的内嵌登录入口（2026-12-22 起 PikPak 也支持内嵌网页登录）。</summary>
        private void OpenProviderWebLogin(PanKind kind)
        {
            if (!WebView2Runtime.IsInstalled)
            {
                ShowWebView2Missing("仍然可以在下方输入框里手动粘贴令牌。");
                return;
            }

            try
            {
                var win = new WebLoginWindow(kind,
                    token =>
                    {
                        // 迅雷内嵌返回打包记录（access_token+refresh_token+
                        string shown = kind == PanKind.Xunlei ? ConsumeXunleiRecord(token) : token;
                        // 阿里/迅雷写隐藏凭证框；新 Cookie 三家没有隐藏框，直接写配置字段。
                        switch (kind)
                        {
                            case PanKind.Aliyun:
                                if (AliyunTokenBox != null) AliyunTokenBox.Text = shown;
                                break;
                            case PanKind.Xunlei:
                                if (XunleiTokenBox != null) XunleiTokenBox.Text = shown;
                                break;
                            case PanKind.C139:
                                _settings.C139Cookie = shown;
                                break;
                            case PanKind.Ctfile:
                                _settings.CtfileCookie = shown;
                                break;
                            case PanKind.Tianyi:
                                _settings.TianyiCookie = shown;
                                break;
                            case PanKind.PikPak:
                                // 网页登录从 localStorage 取到的是 refresh_token（无前缀）。
                                _settings.PikPakRefreshToken = shown.StartsWith("pprt:", StringComparison.Ordinal)
                                    ? shown
                                    : "pprt:" + shown;
                                break;
                        }
                        ApplySettings();
                        Log(PanUrlParser.DisplayNameOf(kind) + " 内嵌登录成功，凭证已保存。");
                        // 即设当前账号。
                        _ = ApplyProviderLoginAsync(kind, shown);
                    },
                    // 新账号→先清 Cookie。
                    // 🚨阿里/迅雷：不清会跳已登录首页。
                    msg => LogDetail(msg), clearSessionOnStart: true)
                {
                    Owner = this,
                };
                // 手动登录时自动续期让路：WebView2 user data folder 按网盘固定（profile-aliyun），不可双进程占用。
                _panWebLoginOpen = true;
                try
                {
                    win.ShowDialog();
                }
                finally
                {
                    _panWebLoginOpen = false;
                }
            }
            catch (Exception ex)
            {
                Log("打开内嵌登录失败: " + ex.Message);
            }
        }


        /// <summary>换目录时重置：停掉上一轮、清空待办、重置预算。</summary>
        private void ResetDirSizeScan()
        {
            try { _dirSizeCts?.Cancel(); } catch { /* Cancel 可能撞上已 Dispose 的令牌源；紧接着就 new 一个新的 CTS 并换代，旧一轮靠 _dirSizeGen 序号作废。 */ }
            _dirSizeCts = new CancellationTokenSource();
            _dirSizeQueue.Clear();
            _dirSizeBudget = DirSizeRequestBudget;
            // 旧循环因序号不符作废。
            _dirSizeGen++;
            _dirSizeCtx = null;
            _dirSizeRunning = false;
        }


        /// <summary>把当前「模式 + 账号 + 目录」拍成快照，供后台扫描比对。</summary>
        private DirSizeScanContext CaptureDirSizeContext()
        {
            return new DirSizeScanContext
            {
                Gen = _dirSizeGen,
                ShareMode = ShareMode,
                Kind = _panAccount.ActiveKind,
                PwdId = ShareMode ? (_share.PwdId ?? "") : "",
                Stoken = ShareMode ? (_share.Stoken ?? "") : "",
                AccountTag = ShareMode ? "" : DirCacheAccountTag,
            };
        }


        /// <summary>这一轮扫描的上下文是否仍然有效（模式/账号/分享都没换）。</summary>
        private bool IsDirSizeContextCurrent(DirSizeScanContext ctx)
        {
            if (ctx == null || ctx.Gen != _dirSizeGen) return false;
            if (ctx.ShareMode != ShareMode) return false;
            if (ctx.ShareMode)
            {
                return string.Equals(ctx.PwdId, _share.PwdId ?? "", StringComparison.Ordinal)
                    && string.Equals(ctx.Stoken, _share.Stoken ?? "", StringComparison.Ordinal);
            }
            return ctx.Kind == _panAccount.ActiveKind
                && string.Equals(ctx.AccountTag, DirCacheAccountTag, StringComparison.Ordinal);
        }


        /// <summary>把要算大小的目录**追加**进队列（已在缓存里的直接填上）。</summary>
        private void QueueDirSizeScan(IList<ShareFileItem> dirs)
        {
            if (dirs == null || dirs.Count == 0) return;
            foreach (var d in dirs)
            {
                if (d == null || string.IsNullOrEmpty(d.Fid)) continue;
                long cached;
                if (_dirSizeCache.TryGetValue(DirSizeKey(d.Fid), out cached))
                {
                    d.DirSize = cached;
                    continue;
                }
                if (!_dirSizeQueue.Contains(d)) _dirSizeQueue.Add(d);
            }
            if (_dirSizeRunning) return;
            var cts = _dirSizeCts;
            if (cts == null) return;
            // 分页复用上下文，仅模式变才重拍。
            if (_dirSizeCtx == null || !IsDirSizeContextCurrent(_dirSizeCtx))
                _dirSizeCtx = CaptureDirSizeContext();
            _dirSizeRunning = true;
            // 不 await。
            var ignored = DrainDirSizeQueueAsync(cts.Token, _dirSizeCtx);
        }


        // ---- 扫码登录 ----

        /// <summary>扫码登录窗口。null = 还没开过、或已经被用户关掉。</summary>
        private QrLoginWindow _qrWin;


        /// <summary>取（必要时新建并显示）扫码登录窗口。</summary>
        private QrLoginWindow EnsureQrWindow()
        {
            if (_qrWin != null) return _qrWin;

            var win = new QrLoginWindow { Owner = this };
            // 仅一按钮（GetBtn=RefreshBtn），只挂一次。
            win.RefreshBtn.Click += OnQrLogin;
            win.Closed += (s, e) =>
            {
                if (ReferenceEquals(_qrWin, win)) _qrWin = null;
                var cts = _qrFlowCts;
                _qrFlowCts = null;
                if (cts != null)
                {
                    try { cts.Cancel(); } catch { /* 已释放/已取消，忽略 */ }
                }
            };
            _qrWin = win;
            win.Show();
            return win;
        }


        private async void OnQrLogin(object sender, RoutedEventArgs e)
        {
            var win = EnsureQrWindow();
            if (win == null) return;

            // 🚨先取消上一流程。
            var cts = new CancellationTokenSource();
            var prevFlow = _qrFlowCts;
            _qrFlowCts = cts;
            if (prevFlow != null)
            {
                try { prevFlow.Cancel(); } catch { /* 已释放/已取消，忽略 */ }
            }

            // 仅一按钮（GetBtn），禁一次。
            win.RefreshBtn.IsEnabled = false;
            SetQrStatus("正在获取二维码…", "#333");

            // ⚠️不用 BeginBusy 转圈：
            try
            {
                using (var svc = new LoginQrService())
                {
                    var (ok, token, qrUrl, err) = await svc.GetQrCodeAsync();
                    if (!ok)
                    {
                        SetQrStatus(err, "#C0392B");
                        return;
                    }

                    // 直绘二维码，App 扫码。
                    ShowQrImage(qrUrl);

                    // ✅出码后放开按钮，可刷新换码。
                    win.RefreshBtn.IsEnabled = true;

                    // Progress<T>自动切UI；待扫→待确认→成功/过期。
                    var status = new Progress<QrPollResult>(r =>
                    {
                        switch (r.Stage)
                        {
                            case QrLoginStage.WaitingScan:
                                SetQrStatus("请用夸克 App 扫描二维码（等待扫码…）", "#333");
                                break;
                            case QrLoginStage.ScannedWaitConfirm:
                                SetQrStatus("已扫码，请在手机上点击「确认登录」", "#1B6FB8");
                                break;
                            case QrLoginStage.Expired:
                                SetQrStatus(DescribeExpired(r), "#C0392B");
                                // 焦点给「刷新」。
                                win.RefreshBtn.Focus();
                                break;
                            case QrLoginStage.GotTicket:
                                SetQrStatus("已确认，正在换取登录态…", "#1B6FB8");
                                break;
                        }
                    });

                    // 超时对齐 token 有效期（实测 ~180 秒）。
                    var poll = await svc.PollForTicketWithStatusAsync(token, 180, status, cts.Token);
                    if (poll.Stage == QrLoginStage.Expired)
                    {
                        // 过期：收图，提示刷新。
                        HideQrImage();
                        SetQrStatus(DescribeExpired(poll) + " 点「刷新二维码」可重新获取。", "#C0392B");
                        return;
                    }

                    var (cok, cookie, cerr) = await svc.ExchangeTicketAsync(poll.Ticket);
                    if (!cok)
                    {
                        SetQrStatus(cerr, "#C0392B");
                        return;
                    }
                    // 恒Quark，勿随_panAccount.ActiveKind。
                    await ApplyLoginAsync(cookie, PanKind.Quark);
                    SetQrStatus("登录成功", "#2E7D32");
                    HideQrImage();

                    // 成功自动收弹窗，稍等看清。
                    try
                    {
                        await Task.Delay(900);
                        if (ReferenceEquals(_qrWin, win)) win.Close();
                    }
                    catch { /* 用户已经手动关了，忽略 */ }
                }
            }
            catch (OperationCanceledException)
            {
                // 勿改文字/收码，免盖新码。
            }
            catch (Exception ex)
            {
                SetQrStatus("登录失败: " + ex.Message, "#C0392B");
            }
            finally
            {
                // 仅本流程可恢复按钮。
                if (ReferenceEquals(_qrFlowCts, cts))
                {
                    win.RefreshBtn.IsEnabled = true;
                }
            }
        }


        /// <summary>更新状态提示文本（含颜色与图标），并确保提示框可见。</summary>
        private void SetQrStatus(string text, string colorHex)
        {
            var win = _qrWin;
            if (win == null) return;
            win.QrStatusBox.Visibility = Visibility.Visible;
            win.QrStatusText.Text = text;

            var brush = ResolveStatusBrush(colorHex);
            var icon = PickStatusIcon(text, colorHex, out _);
            win.QrStatusIcon.Data = icon;
            win.QrStatusIcon.Stroke = brush;
            win.QrStatusText.Foreground = brush;
        }


        /// <summary>把二维码 URL 渲染成图像并显示在扫码弹窗里。</summary>
        private void ShowQrImage(string content)
        {
            var win = _qrWin;
            if (win == null) return;
            try
            {
                // 参考分辨率，非屏幕尺寸。
                int side = 264;
                var probe = QrEncoder.Encode(content);
                int modules = probe.GetLength(0) + 8;   // 含静默区
                int scale = Math.Max(1, side / modules);

                int w, h, stride;
                byte[] bgr = QrEncoder.EncodeToBgr(content, scale, 4, out w, out h, out stride);
                var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                var data = bmp.LockBits(
                    new System.Drawing.Rectangle(0, 0, w, h),
                    System.Drawing.Imaging.ImageLockMode.WriteOnly,
                    System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                try
                {
                    for (int y = 0; y < h; y++)
                    {
                        System.Runtime.InteropServices.Marshal.Copy(
                            bgr, y * stride, data.Scan0 + y * data.Stride, w * 3);
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }

                // Bitmap -> BitmapSource
                var ms = new MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                ms.Position = 0;
                var decoder = System.Windows.Media.Imaging.BitmapFrame.Create(
                    ms, System.Windows.Media.Imaging.BitmapCreateOptions.None,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                win.QrImage.Source = decoder;
                win.QrImageBox.Visibility = Visibility.Visible;
                win.QrPlaceholderBox.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                win.QrStatusText.Text = "二维码绘制失败: " + ex.Message;
                win.QrImageBox.Visibility = Visibility.Collapsed;
                win.QrPlaceholderBox.Visibility = Visibility.Visible;
            }
        }


        private void HideQrImage()
        {
            var win = _qrWin;
            if (win == null) return;
            win.QrImage.Source = null;
            win.QrImageBox.Visibility = Visibility.Collapsed;
            // 放回占位框，防高度跳。
            win.QrPlaceholderBox.Visibility = Visibility.Visible;
        }
    }
}
