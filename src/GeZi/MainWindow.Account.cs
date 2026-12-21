// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

// MainWindow partial（2026-10-24）：同一声明域。
// 职责：四网盘登录态、头像、容量。

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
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
using GeZi.Core.Accounts;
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
using GeZi.Providers.PikPak;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window
    {

        /// <summary>
        /// 登录入口按钮的**显示名**（四个网盘卡上统一用这个）。
        /// <para>
        /// 🚨 2026-11-03：按钮文案从「内嵌登录」改成「登录账号」之后，
        /// 代码里有 5 处提示还写着「请点『内嵌登录』」，用户找不到那个按钮。
        /// 抽成常量后，以后再改名只改这一处，不会再有漏网的文案。
        /// </para>
        /// </summary>
        private const string LoginEntryName = "登录账号";

        /// <summary>
        /// 把 provider **当前**的令牌写回配置（只在真的变了时才写盘）。
        /// <para>
        /// 为什么需要它：阿里会**轮换** refresh_token —— 每次换 access_token 都可能下发
        /// 新的 refresh_token，旧的那个随即失效。如果只把登录那一刻的值存起来，
        /// 下次启动就用一个已作废的令牌去登录，表现为「明明昨天还好好的，今天就登录失效」。
        /// 迅雷的 pan_token 目前不轮换，但同一份代码顺手覆盖，成本为零。
        /// </para>
        /// </summary>
        private void PersistProviderToken()
        {
            if (_panAccount.OwnProvider == null)
                return;
            // 令牌型统一判据（阿里/迅雷/PikPak）；Cookie 型各家不走这里。
            if (!CredentialPolicies.IsTokenKind(_panAccount.ActiveKind))
                return;
            try
            {
                if (_panAccount.ActiveKind == PanKind.Aliyun)
                {
                    var a = _panAccount.OwnProvider as AliyunClient;
                    if (a == null)
                        return;
                    string cur = a.RefreshToken ?? "";
                    bool changed = false;
                    if (!string.IsNullOrEmpty(cur) && cur != _settings.AliyunRefreshToken)
                    {
                        _settings.AliyunRefreshToken = cur;
                        _settings.AliyunAccessToken = "";   // 有了可续期凭证就不再留短期令牌
                        changed = true;
                        LogDetail("阿里 refresh_token 已轮换，已更新保存。");
                    }
                    // 短期令牌：access_token落盘，否则旧值。
                    string shortLived = a.IsShortLivedOnly ? (a.AccessToken ?? "") : "";
                    if (a.IsShortLivedOnly && !string.IsNullOrEmpty(shortLived)
                        && shortLived != _settings.AliyunAccessToken)
                    {
                        _settings.AliyunAccessToken = shortLived;
                        changed = true;
                    }
                    if (changed)
                        SettingsStore.Save(_settings);
                }
                else if (_panAccount.ActiveKind == PanKind.Xunlei)
                {
                    var x = _panAccount.OwnProvider as XunleiClient;
                    if (x == null)
                        return;
                    string cur = x.PanToken ?? "";
                    if (!string.IsNullOrEmpty(cur) && cur != _settings.XunleiPanToken)
                    {
                        _settings.XunleiPanToken = cur;
                        SettingsStore.Save(_settings);
                        LogDetail("迅雷 pan_token 已更新，已保存。");
                    }
                }
                else if (_panAccount.ActiveKind == PanKind.PikPak)
                {
                    // PikPak 设备指纹须与登录时一致；refresh_token 续期可能轮换，两者变了就落盘。
                    var p = _panAccount.OwnProvider as PikPakClient;
                    if (p == null)
                        return;
                    string dev = p.DeviceId ?? "";
                    string rt = p.CurrentRefreshToken ?? "";
                    bool devChanged = !string.IsNullOrEmpty(dev) && dev != _settings.PikPakDeviceId;
                    bool rtChanged = !string.IsNullOrEmpty(rt) && rt != _settings.PikPakRefreshToken;
                    if (devChanged || rtChanged)
                    {
                        if (devChanged) _settings.PikPakDeviceId = dev;
                        if (rtChanged) _settings.PikPakRefreshToken = rt;
                        SettingsStore.Save(_settings);
                        LogDetail("PikPak 凭证已更新（设备指纹/refresh_token），已保存。");
                    }
                }
            }
            catch
            {
                // refresh_token/pan_token轮换仅此落盘；Save吞异常只记LastError⇒重启旧令牌。
            }
        }


        /// <summary>
        /// 当前阿里/迅雷账号的**凭证原文**（阿里是 refresh_token，迅雷是 pan_token）。
        /// 夸克系没有这个 —— 它们用的是 Cookie，直接取 <c>_panAccount.Client</c>.CookieStr。
        /// 用于「导出凭证」和账号卡片展示，不参与任何网络请求。
        /// </summary>
        private string OwnProviderToken()
        {
            // 令牌型统一判据；Cookie 型各家没有「令牌原文」。
            if (!CredentialPolicies.IsTokenKind(_panAccount.ActiveKind))
                return "";
            try
            {
                if (_panAccount.ActiveKind == PanKind.Aliyun)
                {
                    var a = _panAccount.OwnProvider as AliyunClient;
                    return a == null ? "" : (a.RefreshToken ?? "");
                }
                if (_panAccount.ActiveKind == PanKind.Xunlei)
                {
                    var x = _panAccount.OwnProvider as XunleiClient;
                    return x == null ? "" : (x.PanToken ?? "");
                }
                if (_panAccount.ActiveKind == PanKind.PikPak)
                {
                    // PikPak 客户端未暴露运行中的 refresh_token，导出用配置里保存的那份。
                    return _settings.PikPakRefreshToken ?? "";
                }
            }
            catch
            {
                // 令牌原文仅影响导出/卡片；空串=无令牌，登录态归_panAccount.OwnProvider。
            }
            return "";
        }


        /// <summary>
        /// 换账号（登录成功 / 登出）时把**"网盘侧"的缓存与快照作废**。
        /// </summary>
        /// <remarks>
        /// 用户反馈：「登录了新账号，但从下载页切回我的网盘，
        /// 显示的还是旧账号的网盘内容」。
        /// 根因是换账号时只清了直链缓存（<see cref="LinkCache"/>），没清这两样：
        ///   ① 目录缓存 <c>_dirCache</c> / <c>_dirSizeCache</c> —— fid 是**账号内的编号**，
        ///      换账号后同一个 fid 指向的文件完全不同，留着必然张冠李戴；
        ///   ② 网盘导航快照 <c>_driveNav</c> —— 最要命：<see cref="OnModeChanged"/>
        ///      见到快照非空会**直接把旧列表铺开、连请求都不发**
        ///      （那是为"切回来不丢状态"特意做的），于是旧账号的文件原样重现。
        /// ⚠️ **刻意不动分享侧状态**（<c>_shareNav</c> / <c>_share.PwdId</c> / <c>_share.Stoken</c>）：
        /// 分享（pwd_id + stoken + 每条的 fid_token）是**账号无关**的，匿名也能列目录/取链，
        /// 其 stoken 与 token 又是成组存放的、切换账号后依旧自洽。
        /// 若一并清掉，当用户正停在「分享」模式时（<c>_files</c> 还显示着分享内容），
        /// 再点下载会因 <c>_share.PwdId</c>/<c>_share.Stoken</c> 变成 null 而失效 —— 那是自造的回归。
        /// </remarks>
        private void InvalidateAccountCaches()
        {
            _linkCache.Clear();
            // 目录键含"s:"/"d:"+指纹，整体清（分享侧仅重取，网盘必清）。
            _dirCache.Clear();
            _dirSizeCache.Clear();

            // 账号变⇒重算指纹。
            _dirCacheAccountTag = null;

            // 快照重置；ShareFileItem整体换新。
            _driveNav.Files = new List<ShareFileItem>();
            _driveNav.CurFid = "0";
            _driveNav.FidStack = new List<string>();
            _driveNav.PathList = new List<string>();
            _driveNav.PwdId = null;
            _driveNav.Stoken = null;
        }


        /// <summary>按网盘种类用设置里的凭证建客户端。</summary>
        private IPanProvider CreateProviderFor(PanKind kind)
        {
            // 夸克/UC同用Cookie但域异，混用错登录态⇒按kind分发。
            return AttachXunleiCaptcha(PanProviderRegistry.Create(kind, BuildCredential(kind)));
        }


        /// <summary>
        /// 从配置组装八家通用的凭证集合（本文件私有，勿跨文件调用 Tasks.cs 的同构逻辑）。
        /// 新四家：C139/城通/天翼走网页 Cookie，PikPak 走 pprt: refresh_token + 设备指纹。
        /// </summary>
        private PanCredential BuildCredential(PanKind kind)
        {
            return new PanCredential
            {
                QuarkCookie = _settings.Cookie ?? "",
                UcCookie = _settings.UcCookie ?? "",
                RefreshToken = _settings.AliyunRefreshToken ?? "",
                // 🚨阿里网页登录仅access_token（~2h）；缺refresh_token必败。
                AccessToken = _settings.AliyunAccessToken ?? "",
                AliyunDeviceId = _settings.AliyunDeviceId ?? "",
                AliyunDevicePrivateKey = _settings.AliyunDevicePrivateKey ?? "",
                PanToken = _settings.XunleiPanToken ?? "",
                CaptchaToken = _settings.XunleiCaptchaToken ?? "",
                // deviceid优先网页，次选账号登录。
                DeviceId = !string.IsNullOrEmpty(_settings.XunleiWebDeviceId)
                    ? _settings.XunleiWebDeviceId
                    : (_settings.XunleiDeviceId ?? ""),
                C139Cookie = _settings.C139Cookie ?? "",
                CtfileCookie = _settings.CtfileCookie ?? "",
                TianyiCookie = _settings.TianyiCookie ?? "",
                PikPakRefreshToken = _settings.PikPakRefreshToken ?? "",
                PikPakDeviceId = _settings.PikPakDeviceId ?? "",
            };
        }


        /// <summary>验证当前输入框里的 UC Cookie 是否真的有效（调 account/info）。</summary>
        /// <summary>
        /// 把 <c>UcDriveClient.ValidateCookieAsync</c> 返回的技术原因翻译成人话。
        /// 它原文是「Cookie 不完整：需要同时包含非空的 __pus 与 __puus。」——
        /// 用户不知道这两个词是什么，也不知道怎么补（2026-10-26 用户要求）。
        /// </summary>
        private static string UcCookieReason(string error)
        {
            if (string.IsNullOrEmpty(error)) return "登录态无效，请重新登录。";

            // 缺/残令牌
            if (error.IndexOf("不完整", StringComparison.Ordinal) >= 0
                || error.IndexOf("__pus", StringComparison.Ordinal) >= 0
                || error.IndexOf("__puus", StringComparison.Ordinal) >= 0)
                return "缺少登录令牌。请在网页版登录后，用浏览器扩展重新导出整条 Cookie 再粘贴。";

            if (error.IndexOf("为空", StringComparison.Ordinal) >= 0)
                return "没有填写 Cookie。";

            if (error.IndexOf("过期", StringComparison.Ordinal) >= 0
                || error.IndexOf("失效", StringComparison.Ordinal) >= 0
                || error.IndexOf("未登录", StringComparison.Ordinal) >= 0)
                return "登录已过期。请重新登录后再导出 Cookie。";

            // 余下或为网络原文⇒统一归因
            return "请重新登录后再试。";
        }


        private async void OnUcVerifyLogin(object sender, RoutedEventArgs e)
        {
            string cookie = UcCookieBox == null ? "" : (UcCookieBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(cookie))
            {
                AppDialog.Show(this, "请先填入 UC Cookie，或点「" + LoginEntryName + "」获取。",
                    "没有凭证", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            long t0 = BusyClock();
            try
            {
                if (!BeginBusy(UcVerifyBtn, "验证中")) return;
                using (var uc = new UcDriveClient(cookie))
                {
                    var (ok, nick, error) = await uc.ValidateCookieAsync(cookie);
                    if (ok)
                    {
                        if (UcCookieBox != null)
                            UcCookieBox.Text = cookie;
                        ApplySettings();
                        Log("UC网盘 登录态有效：" + nick);

                        // ⚠️旧版只弹框、卡片仍走夸克⇒空白。现校验即设当前账号，ApplyLoginAsync换客户端、存UC凭证、拉容量/根。
                        await ApplyLoginAsync(cookie, PanKind.Uc);
                        AppDialog.Show(this,
                            "UC网盘 登录态有效，已切换为当前账号。\n\n账号：" + nick,
                            "验证通过", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        Log("UC网盘 登录态无效: " + error);
                        AppDialog.Show(this,
                            "这串 Cookie 不能用来登录 UC网盘：" + UcCookieReason(error),
                            "验证未通过", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
            catch (Exception ex)
            {
                Log("验证 UC 登录态失败: " + ex.Message);
            }
            finally
            {
                await EndBusyAsync(UcVerifyBtn, t0);
            }
        }


        /// <summary>
        /// 迅雷账号登录（手机号 + 短信验证码）。
        /// <para>
        /// 与内嵌登录的区别：这条路拿到的是 <c>refresh_token</c>，能长期续期；
        /// 内嵌登录只有约两小时就过期的 <c>pan_token</c>。
        /// 这是迅雷"一直显示 pan_token 无效"的根本解法。
        /// </para>
        /// </summary>
        private async void OnAliyunVerifyLogin(object sender, RoutedEventArgs e)
        {
            await VerifyProviderLoginAsync(PanKind.Aliyun);
        }


        private async void OnXunleiVerifyLogin(object sender, RoutedEventArgs e)
        {
            await VerifyProviderLoginAsync(PanKind.Xunlei);
        }


        /// <summary>令牌型网盘共用的"验证登录态"：校验输入框里的令牌并设为当前账号。</summary>
        private async Task VerifyProviderLoginAsync(PanKind kind)
        {
            // 隐藏凭证框只有阿里/迅雷两家；PikPak 走账密小窗，没有粘贴框。
            TextBox box;
            Button btn;
            switch (kind)
            {
                case PanKind.Aliyun: box = AliyunTokenBox; btn = AliyunVerifyBtn; break;
                case PanKind.Xunlei: box = XunleiTokenBox; btn = XunleiVerifyBtn; break;
                default: box = null; btn = null; break;
            }
            string panName = PanUrlParser.DisplayNameOf(kind);
            if (box == null)
            {
                AppDialog.Show(this, panName + " 请点「" + LoginEntryName + "」登录，不支持手动粘贴令牌。",
                    "没有凭证", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string token = (box.Text ?? "").Trim();

            if (string.IsNullOrEmpty(token))
            {
                AppDialog.Show(this, "请先填入 " + panName + " 令牌，或点「" + LoginEntryName + "」获取。",
                    "没有凭证", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            long t0 = BusyClock();
            try
            {
                if (!BeginBusy(btn, "验证中")) return;
                // notifyFailure:true⇒主动点击须见结果。
                await ApplyProviderLoginAsync(kind, token, true);
            }
            finally
            {
                await EndBusyAsync(btn, t0);
            }
        }


        /// <summary>
        /// 刷新"运行时是否可用"的界面状态。
        /// 缺失时只置灰内嵌登录按钮 + 一行说明，不弹窗、不阻塞 —— 这是第二层降级。
        /// </summary>
        private void RefreshUcRuntimeStatus()
        {
            try
            {
                bool installed = WebView2Runtime.IsInstalled;

                if (UcWebLoginBtn != null)
                {
                    UcWebLoginBtn.IsEnabled = installed;
                    UcWebLoginBtn.ToolTip = installed
                        ? "打开官方登录页，登录成功后自动填入 Cookie"
                        : "需要 WebView2 运行时（Windows 11 预装；Win10 多数已有）。缺失时请用手动粘贴。";
                }

                if (UcRuntimeStatusText != null)
                {
                    // 🎨2026-11-01：旧版恒显WebView2已就绪(156.0.4314.58)=噪音，改仅缺失显示。
                    bool runtimeOk = WebView2Runtime.IsInstalled;
                    UcRuntimeStatusText.Text = runtimeOk ? "" : WebView2Runtime.DescribeStatus();
                    UcRuntimeStatusText.Visibility = runtimeOk
                        ? Visibility.Collapsed
                        : Visibility.Visible;
                }

                // 缺运行时仅置灰，粘贴可用。
                string tip = installed
                    ? "打开官方登录页，登录成功后自动填入令牌"
                    : "需要 WebView2 运行时（Windows 11 预装；Win10 多数已有）。缺失时请手动粘贴。";
                if (AliyunWebLoginBtn != null)
                {
                    AliyunWebLoginBtn.IsEnabled = installed;
                    AliyunWebLoginBtn.ToolTip = tip;
                }
                if (XunleiWebLoginBtn != null)
                {
                    XunleiWebLoginBtn.IsEnabled = installed;
                    XunleiWebLoginBtn.ToolTip = tip;
                }
            }
            catch
            {
                // 探测失败按钮仍启用；内嵌仅便利入口，手动粘贴始终可用。
            }
        }


        // ----多网盘账号卡片（登录页）----

        /// <summary>
        /// 刷新登录页八张网盘卡的状态（夸克 / UC / 阿里 / 迅雷 / 139 / 城通 / 天翼 / PikPak）。
        ///
        /// 三级语义（用户拍板）：
        ///   已登录     = 该网盘的客户端真实存在且是当前激活账号 → 绿
        ///   凭证已保存 = 有凭证但当前没激活 → 琥珀
        ///   未登录     = 没有任何凭证 → 灰
        ///
        /// ⚠️ 刻意**不引入额外标志字段**，直接用 IsLoggedInAny + _panAccount.ActiveKind 判定。
        ///    这样"已登录"永远等于真实运行态，不会出现卡上写已登录、实际却用不了的情况。
        /// ⚠️ 验证失败时 _panAccount.Client / _panAccount.OwnProvider 会被置 null（见 ApplyProviderLoginAsync），
        ///    这里自然降级回"凭证已保存"，不需要额外的失败回调。
        /// </summary>
        private void RefreshPanCards()
        {
            try
            {
                // ⚠️2026-11-01：删「自动续期」等技术后缀⇒loggedHint传空、savedHint改操作指引。
                // 🚨2026-11-03：按钮统一「登录账号」，提示必用LoginEntryName，否则指向不存在的「内嵌登录」。
                const string SavedTip = "点「" + LoginEntryName + "」刷新";

                ApplyPanCard(PanKind.Quark, QuarkPanStatusText, QuarkPanHintText,
                    !string.IsNullOrWhiteSpace(_settings.Cookie), PanSignedIn(PanKind.Quark),
                    PanAccountName(PanKind.Quark),
                    "", SavedTip, "扫码或" + LoginEntryName,
                    PanAccountsQuark);

                ApplyPanCard(PanKind.Uc, UcPanStatusText, UcPanHintText,
                    !string.IsNullOrWhiteSpace(_settings.UcCookie), PanSignedIn(PanKind.Uc),
                    PanAccountName(PanKind.Uc),
                    "", SavedTip, LoginEntryName + "或粘贴 Cookie",
                    PanAccountsUc);

                ApplyPanCard(PanKind.Aliyun, AliyunPanStatusText, AliyunPanHintText,
                    !string.IsNullOrWhiteSpace(_settings.AliyunRefreshToken)
                        || !string.IsNullOrWhiteSpace(_settings.AliyunAccessToken),
                    PanSignedIn(PanKind.Aliyun),
                    PanAccountName(PanKind.Aliyun),
                    "", SavedTip, LoginEntryName + "或粘贴令牌",
                    PanAccountsAliyun);

                // 迅雷「短信登录」已删，空态勿提。
                ApplyPanCard(PanKind.Xunlei, XunleiPanStatusText, XunleiPanHintText,
                    !string.IsNullOrWhiteSpace(_settings.XunleiPanToken), PanSignedIn(PanKind.Xunlei),
                    PanAccountName(PanKind.Xunlei),
                    "", SavedTip, LoginEntryName + "或粘贴令牌",
                    PanAccountsXunlei);

                // 新四家：C139/城通/天翼为网页 Cookie，PikPak 为账密换 refresh_token。
                ApplyPanCard(PanKind.C139, C139PanStatusText, C139PanHintText,
                    !string.IsNullOrWhiteSpace(_settings.C139Cookie), PanSignedIn(PanKind.C139),
                    PanAccountName(PanKind.C139),
                    "", SavedTip, "网页登录 · Cookie 自动保存",
                    PanAccountsC139);

                ApplyPanCard(PanKind.Ctfile, CtfilePanStatusText, CtfilePanHintText,
                    !string.IsNullOrWhiteSpace(_settings.CtfileCookie), PanSignedIn(PanKind.Ctfile),
                    PanAccountName(PanKind.Ctfile),
                    "", SavedTip, "账号密码登录",
                    PanAccountsCtfile);

                ApplyPanCard(PanKind.Tianyi, TianyiPanStatusText, TianyiPanHintText,
                    !string.IsNullOrWhiteSpace(_settings.TianyiCookie), PanSignedIn(PanKind.Tianyi),
                    PanAccountName(PanKind.Tianyi),
                    "", SavedTip, "网页登录 · Cookie 自动保存",
                    PanAccountsTianyi);

                ApplyPanCard(PanKind.PikPak, PikPakPanStatusText, PikPakPanHintText,
                    !string.IsNullOrWhiteSpace(_settings.PikPakRefreshToken), PanSignedIn(PanKind.PikPak),
                    PanAccountName(PanKind.PikPak),
                    "", SavedTip, "账号密码登录",
                    PanAccountsPikPak);

                // 容量行跟卡一起刷新（数字来自 _panAccount.PanUsed/PanTotal）。
                SetPanUsageText();
            }
            catch
            {
                // 各卡派生自登录态；失败由RefreshPanStateList重画。
            }

            // 2026-12-21 状态驱动 bento 重排：已登录/有凭证 → 大卡区（PanCardsPrimary），
            // 未登录 → 小卡区（PanCardsSecondary）。冷启动全未登录 = 两行小卡；
            // 登录谁谁进大卡区，任意组合都成立（用户提醒：不要假设恒有四家已登录）。
            try
            {
                var kindsOrder = new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Ctfile, PanKind.Tianyi, PanKind.PikPak,
                };
                var promote = new[]
                {
                    !string.IsNullOrWhiteSpace(_settings.Cookie) || PanSignedIn(PanKind.Quark),
                    !string.IsNullOrWhiteSpace(_settings.UcCookie) || PanSignedIn(PanKind.Uc),
                    !string.IsNullOrWhiteSpace(_settings.AliyunRefreshToken)
                        || !string.IsNullOrWhiteSpace(_settings.AliyunAccessToken)
                        || PanSignedIn(PanKind.Aliyun),
                    !string.IsNullOrWhiteSpace(_settings.XunleiPanToken) || PanSignedIn(PanKind.Xunlei),
                    !string.IsNullOrWhiteSpace(_settings.C139Cookie) || PanSignedIn(PanKind.C139),
                    !string.IsNullOrWhiteSpace(_settings.CtfileCookie) || PanSignedIn(PanKind.Ctfile),
                    !string.IsNullOrWhiteSpace(_settings.TianyiCookie) || PanSignedIn(PanKind.Tianyi),
                    !string.IsNullOrWhiteSpace(_settings.PikPakRefreshToken) || PanSignedIn(PanKind.PikPak),
                };

                PanCardsPrimary.Children.Clear();
                PanCardsSecondary.Children.Clear();
                int pri = 0, sec = 0;
                for (int i = 0; i < kindsOrder.Length; i++)
                {
                    var card = PanCardOf(kindsOrder[i]);
                    var target = promote[i] ? PanCardsPrimary : PanCardsSecondary;
                    int idx = promote[i] ? pri++ : sec++;
                    var style = TryFindResource(idx == 0 ? "PanCard" : "PanCardDivider") as Style;
                    if (style != null)
                        card.Style = style;
                    target.Children.Add(card);
                }
                PanCardsSecondary.Visibility = sec == 0 ? Visibility.Collapsed : Visibility.Visible;
                PanCardsPrimary.Visibility = pri == 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            catch
            {
                // 重排失败退回静态两行四列，不影响登录状态本身的显示。
            }
        }

        /// <summary>
        /// 这张网盘卡该显示哪个账号名。
        /// <para>
        /// 优先用运行态实测昵称（<see cref="PanLiveNick"/>），它来自真实接口、最可信；
        /// 软件刚启动、还没验证过时回退到档案里记的主账号（有备注用备注）。
        /// 都取不到就返回空串，卡片退回只显示技术说明，不留空白。
        /// </para>
        /// </summary>
        private string PanAccountName(PanKind kind)
        {
            string nick = PanLiveNick(kind);
            if (!string.IsNullOrWhiteSpace(nick))
                return nick.Trim();
            try
            {
                var p = AccountStore.GetPrimary((int)kind);
                if (p != null)
                {
                    string cap = p.Caption;
                    if (!string.IsNullOrWhiteSpace(cap))
                        return cap.Trim();
                }
            }
            catch
            {
                // 档案读不到⇒空串，卡片退「凭证已保存/未登录」。
            }
            return "";
        }

        /// <summary>单张网盘卡的状态渲染（RefreshPanCards 的辅助方法）。</summary>
        private void ApplyPanCard(PanKind kind, TextBlock status, TextBlock hint,
            bool hasCredential, bool live, string accountName,
            string loggedHint, string savedHint, string emptyHint,
            Button accountsBtn = null)
        {
            if (status == null) return;

            // 2026-12-21 状态驱动 bento：未登录时「账号列表」无意义，隐藏（登录后显示）。
            if (accountsBtn != null)
                accountsBtn.Visibility = (live || hasCredential)
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            if (live)
            {
                status.Text = "已登录";
                status.Foreground = (Brush)FindResource("CapacityLowBrush");
                if (hint != null)
                {
                    // 2026-11-01：loggedHint可空。
                    // 2026-12-05：四家俱「已登录」，激活家标「使用中」。
                    string tail = (IsLoggedInAny && _panAccount.ActiveKind == kind) ? "使用中" : null;
                    if (string.IsNullOrEmpty(loggedHint))
                        loggedHint = tail;
                    else if (tail != null)
                        loggedHint = tail + "  ·  " + loggedHint;
                    if (string.IsNullOrEmpty(loggedHint))
                        hint.Text = accountName ?? "";
                    else
                        hint.Text = string.IsNullOrEmpty(accountName)
                            ? loggedHint
                            : accountName + "  ·  " + loggedHint;
                }
                return;
            }

            if (hasCredential)
            {
                status.Text = "凭证已保存";
                status.Foreground = (Brush)FindResource("CapacityMidBrush");
                if (hint != null) hint.Text = savedHint;
                return;
            }

            status.Text = "未登录";
            status.Foreground = (Brush)FindResource("TextTertiaryBrush");
            if (hint != null) hint.Text = emptyHint;
        }

        /// <summary>
        /// 夸克卡上的「扫码登录」按钮：弹出扫码登录窗口并立刻取一张二维码。
        /// <para>
        /// 原来这里要把左侧的二维码卡片滚进视野 —— 现在二维码搬进了独立弹窗
        /// （登录页只留四卡 + 状态 + 导入），不需要再滚了。
        /// </para>
        /// </summary>
        private void OnQuarkPanScan(object sender, RoutedEventArgs e)
        {
            OnQrLogin(sender, e);
        }

        /// <summary>当前展开的粘贴面板（"Uc"/"Aliyun"/"Xunlei"，null = 全部收起）。</summary>
        private string _panPasteKind;

        /// <summary>
        /// 展开 / 收起「手动粘贴」输入区。
        /// <para>
        /// Tag 决定操作哪一家：Uc / Aliyun / Xunlei；Tag="close"（或无 Tag）表示全部收起。
        /// 点同一个按钮再点一次 = 收起。
        /// </para>
        /// <para>
        /// ⚠️ 三块面板原来各自塞在卡片内部，展开时那张卡会被撑高、其余三卡跟着等高，
        /// 整行高度一起跳。现在三块都挂在四卡下方的**通栏行**里，只显示一块，
        /// 卡片高度恒定，页面不会因为展开而抖动。
        /// </para>
        /// </summary>
        private void OnTogglePanPaste(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            string key = btn != null ? (btn.Tag as string) : null;

            // 「收起」（Tag="close"/无）：三块全关。
            if (string.IsNullOrEmpty(key) || key == "close")
            {
                SetPanPaste(null);
                return;
            }

            // 同钮收起，异钮切换。
            bool sameOpen = key == _panPasteKind;
            SetPanPaste(sameOpen ? null : key);
            if (sameOpen) return;

            try
            {
                // 2026-11-01：CookieImportBox删⇒夸克不需Focus。
                if (key == "Uc" && UcCookieBox != null) UcCookieBox.Focus();
                else if (key == "Aliyun" && AliyunTokenBox != null) AliyunTokenBox.Focus();
                else if (key == "Xunlei" && XunleiTokenBox != null) XunleiTokenBox.Focus();
            }
            catch
            {
                // Focus仅定光标；失败面板已展（SetPanPaste）。
            }
        }


        /// <summary>
        /// 统一设置三块粘贴面板的显隐。
        /// ⚠️ 只允许一块可见：三块叠在同一个通栏里会让页面一下长出一大截。
        /// </summary>
        private void SetPanPaste(string kind)
        {
            _panPasteKind = kind;
            bool show = kind != null;

            if (QuarkPastePanel != null)
                QuarkPastePanel.Visibility = kind == "Quark" ? Visibility.Visible : Visibility.Collapsed;
            if (UcPastePanel != null)
                UcPastePanel.Visibility = kind == "Uc" ? Visibility.Visible : Visibility.Collapsed;
            if (AliyunPastePanel != null)
                AliyunPastePanel.Visibility = kind == "Aliyun" ? Visibility.Visible : Visibility.Collapsed;
            if (XunleiPastePanel != null)
                XunleiPastePanel.Visibility = kind == "Xunlei" ? Visibility.Visible : Visibility.Collapsed;

            if (PanPasteRow != null)
                PanPasteRow.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

            if (PanPasteLabel != null)
            {
                PanPasteLabel.Text =
                    kind == "Quark" ? "夸克网盘 Cookie"
                    : kind == "Uc" ? "UC 网盘 Cookie"
                    : kind == "Aliyun" ? "阿里云盘 refresh_token"
                    : kind == "Xunlei" ? "迅雷云盘 Bearer 令牌"
                    : "";
            }
        }


        // ----下载----

        /// <summary>
        /// 未登录时使用「必须登录」的功能（下载 / 获取直链等），
        /// 用**灵动岛**轻提示（用户 m18669/m18688：所有需登录提示都改走灵动岛，不再弹模态框），
        /// 并切到登录页。原来这些入口只往日志写一行或弹模态框，用户嫌打断、要点掉。
        /// </summary>
        private bool RequireLogin(string action)
        {
            if (IsLoggedInAny) return true;

            // 🚨2026-10-26：_panAccount.StartupLoginTask恢复期点击401⇒提示稍候。
            if (IsLoginPending)
            {
                // 恢复中：稍候，不切页。
                NoticeNeedLogin("登录态正在恢复中，请稍等几秒再试（不用重新登录）", false);
                Log("登录态正在恢复，已跳过本次「" + action + "」。稍等几秒再试即可。");
                return false;
            }

            // 未登录：灵动岛提示+切登录页。
            NoticeNeedLogin(action + "需要先登录，已为你切到登录页。");
            return false;
        }


        /// <summary>
        /// 启动时那次「恢复上次登录态」还在跑吗？
        /// <para>
        /// 这期间点下载/续传会拿到 401 —— 不是账号失效，只是校验没完成。
        /// 用它把按钮变灰并给出说明，恢复完成后自动解禁。
        /// </para>
        /// </summary>
        private bool IsLoginPending
        {
            get
            {
                var t = _panAccount.StartupLoginTask;
                return t != null && !t.IsCompleted;
            }
        }


        /// <summary>
        /// 按「登录态是否就绪」刷新下载按钮的可用性与提示。
        /// 恢复期间变灰 + 悬停说明；恢复完成后（无论成功失败）都解禁 ——
        /// 失败时该走正常的「需要登录」提示，不能把按钮永久锁死。
        /// </summary>
        private void UpdateLoginPendingUi()
        {
            bool pending = IsLoginPending && !IsLoggedInAny;
            try
            {
                if (DownloadSelBtn != null)
                {
                    DownloadSelBtn.IsEnabled = !pending;
                    DownloadSelBtn.ToolTip = pending ? "登录态正在恢复中，请稍候…" : null;
                }
                if (DownloadAllBtn != null)
                {
                    DownloadAllBtn.IsEnabled = !pending;
                    DownloadAllBtn.ToolTip = pending ? "登录态正在恢复中，请稍候…" : null;
                }
            }
            catch
            {
                // 仅等待期置灰下载；异常仍可用（点击被拦），登录后恢复。
            }
        }


        // ----登录----

        // OnLoginClick（仅Tabs.SelectedIndex=3）随「登录」删；与「获取二维码」「导入Cookie」重复。

        /// <summary>
        /// 打开账号管理弹窗：列出**这一家网盘**保存的账号，可一键切换 / 删除。
        /// </summary>
        /// <remarks>
        /// 用户要求「点夸克的账号列表时只显示夸克的账号，点迅雷的显示迅雷的」，
        /// 所以按发送者身上的 Tag（网盘名）过滤。Tag 为空时（理论上不会）退化为全部。
        /// </remarks>
        private void OnOpenAccounts(object sender, RoutedEventArgs e)
        {
            PanKind? filter = null;
            var fe = sender as FrameworkElement;
            string tag = fe != null ? (fe.Tag as string) : null;
            if (!string.IsNullOrEmpty(tag))
            {
                PanKind parsed;
                if (Enum.TryParse(tag, true, out parsed))
                    filter = parsed;
            }

            // 本家无档勿弹空列表；IsLoggedInAny：阿里/迅雷_panAccount.Client null亦已登录。
            if (!IsLoggedInAny)
            {
                int saved = CountSavedAccounts(filter);
                if (saved == 0)
                {
                    if (filter == null || filter == PanKind.Quark)
                    {
                        // 仅夸克扫码，余内嵌。
                        Log("还没有已保存的账号，正在获取二维码…请用夸克 App 扫码登录。");
                        OnQrLogin(sender, e);
                        return;
                    }
                    AppDialog.Show(this,
                        "还没有保存的" + PanUrlParser.DisplayNameOf(filter.Value)
                        + "账号。请点该卡片上的「内嵌登录」，登录成功后会自动保存。",
                        "账号列表", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            ShowAccountsDialog(filter);
        }


        /// <summary>数一数本机保存了几个账号（可按网盘过滤）。</summary>
        private static int CountSavedAccounts(PanKind? filter)
        {
            try
            {
                // 只读本家子目录。
                return AccountStore.LoadAll(filter).Count;
            }
            catch { return 0; }
        }


        private void ShowAccountsDialog(PanKind? filter)
        {
            // 判行：Key优先，Cookie兜底。
            string curKey = _settings.CurrentAccountKey ?? "";
            if (string.IsNullOrEmpty(curKey))
                curKey = _panAccount.Client != null ? (_panAccount.Client.AccountSig ?? "") : "";
            // CurrentAccountKey唯一记录当前登录账号，必属ActiveKind家；看别家列表不可比。
            if (filter.HasValue && filter.Value != _panAccount.ActiveKind)
                curKey = "";

            bool allPans = !filter.HasValue;
            string panName = allPans ? "" : PanUrlParser.DisplayNameOf(filter.Value);
            string titleText = allPans ? "账号列表" : panName + " 账号";

            var win = new Window
            {
                Owner = this,
                Title = titleText,
                ResizeMode = ResizeMode.NoResize,
            };
            DialogChrome.StyleWindow(win, 520, 420);

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 说明
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 列表
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 按钮

            // 2026-12-06（讨厌灰包白）：原三层块套块⇒单行文字+窗口底色，1px淡分隔线。
            var hint = DialogChrome.Hint(
                allPans
                    ? "点一行即可切换，不用重新登录。删除会同时清掉本机保存的登录信息。"
                    : "点一行即可切换；删除会清掉本机保存的这份登录信息。",
                0, 12);
            Grid.SetRow(hint, 0);
            root.Children.Add(hint);

            var listPanel = new StackPanel { Margin = new Thickness(0) };
            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Content = listPanel,
                MaxHeight = 420,
                Padding = new Thickness(0, 0, 2, 0),
            };
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);

            Action rebuild = null;
            // 折叠态存弹窗层，rebuild不重置。
            var collapsed = new System.Collections.Generic.HashSet<PanKind>();
            rebuild = () =>
            {
                listPanel.Children.Clear();
                var accounts = new List<AccountProfile>();
                try
                {
                    // 本家；filter空读四家。
                    accounts.AddRange(AccountStore.LoadAll(filter));
                }
                catch
                {
                    // 档案读不到⇒accounts空，走空态分支，窗口可开关。
                }

                if (accounts.Count == 0)
                {
                    listPanel.Children.Add(BuildAccountEmpty(allPans ? "" : panName));
                    return;
                }

                if (allPans)
                {
                    foreach (var kind in new[]
                    {
                        PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                        PanKind.C139, PanKind.Ctfile, PanKind.Tianyi, PanKind.PikPak,
                    })
                    {
                        var group = accounts.FindAll(x => x.PanKind == (int)kind);
                        if (group.Count == 0) continue;
                        bool folded = collapsed.Contains(kind);
                        var k = kind;
                        listPanel.Children.Add(BuildAccountGroupHeader(kind, group.Count, folded, () =>
                        {
                            if (!collapsed.Remove(k)) collapsed.Add(k);
                            rebuild();
                        }));
                        if (!folded)
                        {
                            for (int i = 0; i < group.Count; i++)
                                listPanel.Children.Add(BuildAccountRow(
                                    group[i], curKey, win, rebuild, false, i == group.Count - 1));
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < accounts.Count; i++)
                        listPanel.Children.Add(BuildAccountRow(
                            accounts[i], curKey, win, rebuild, false, i == accounts.Count - 1));
                }
            };
            rebuild();

            var loginBtn = DialogChrome.PrimaryButton("登录新账号");
            var exportBtn = DialogChrome.SecondaryButton("导出清单");
            var closeBtn = DialogChrome.SecondaryButton("关闭");
            var btns = DialogChrome.ButtonRow(loginBtn, exportBtn, closeBtn);
            btns.Margin = new Thickness(0, 16, 0, 0);
            Grid.SetRow(btns, 2);
            root.Children.Add(btns);

            exportBtn.Click += (s, ev) => ExportAccountList();

            loginBtn.Click += (s, ev) =>
            {
                // 收弹窗；夸克扫码，余三家内嵌。
                win.Close();
                Tabs.SelectedIndex = 3;
                if (filter == PanKind.Quark || allPans)
                {
                    OnQrLogin(this, new RoutedEventArgs());
                }
                else
                {
                    OpenWebLoginForNewAccount(filter ?? _panAccount.ActiveKind);
                }
            };
            closeBtn.Click += (s, ev) => win.Close();

            win.Content = root;
            DialogChrome.FitToContent(win, root, 520);
            win.ShowDialog();
        }

        /// <summary>账号列表的空态：居中两行小字，不用灰底块。</summary>
        private StackPanel BuildAccountEmpty(string panName)
        {
            var empty = new StackPanel { Margin = new Thickness(16, 32, 16, 32) };
            empty.Children.Add(new TextBlock
            {
                Text = "还没有保存的" + (string.IsNullOrEmpty(panName) ? "" : panName) + "账号",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (Brush)(TryFindResource("TextSecondaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55))),
            });
            empty.Children.Add(new TextBlock
            {
                Text = "登录成功后会自动保存一份，下次可直接切换。",
                FontSize = 11,
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Foreground = (Brush)(TryFindResource("TextTertiaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
            });
            return empty;
        }


        /// <summary>
        /// 「全部账号」视图里的网盘分节标题（夸克 / UC / 阿里云盘 / 迅雷云盘）。
        /// 只在混合视图出现；单家视图本身就只有一家，不需要再分节。
        /// </summary>
        private Border BuildAccountGroupHeader(PanKind kind, int count, bool folded, Action onToggle)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            // 展开↓收起→。
            var chevron = new System.Windows.Shapes.Path
            {
                Data = System.Windows.Media.Geometry.Parse(folded ? "M0,0 L4,4 L8,0" : "M0,0 L4,4 L0,8"),
                Stroke = (Brush)(TryFindResource("TextTertiaryBrush")
                                 ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 8,
                Height = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0),
            };
            row.Children.Add(chevron);

            // 2026-12-06：去3px竖色条；标题小灰字+数量。
            row.Children.Add(new TextBlock
            {
                Text = PanUrlParser.DisplayNameOf(kind),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)(TryFindResource("TextSecondaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55))),
            });

            row.Children.Add(new TextBlock
            {
                Text = "  " + count + " 个",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)(TryFindResource("TextTertiaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
            });

            var header = new Border
            {
                Child = row,
                Padding = new Thickness(6, 12, 6, 6),
                Background = Brushes.Transparent,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = folded ? "点击展开该网盘的账号" : "点击收起该网盘的账号",
            };
            header.MouseLeftButtonUp += (s, e) =>
            {
                if (onToggle != null) onToggle();
            };
            return header;
        }


        /// <summary>账号列表里的一行：网盘色块 + 昵称/副标题 + 「切换」「删除」。</summary>
        /// <param name="curKey">当前登录账号的 Key（来自 <see cref="AppSettings.CurrentAccountKey"/>）。</param>
        /// <param name="showPan">是否在副标题里带上网盘名（「全部账号」视图才需要）。</param>
        /// <summary>
        /// 导出账号清单（**不含 Cookie / 令牌**，可以安全地贴给别人排查）。
        /// 换机器时账号库用 DPAPI 加密解不开，这份清单至少能看出原来有哪些账号。
        /// </summary>
        private void ExportAccountList()
        {
            try
            {
                var all = AccountStore.LoadAll();
                var sb = new StringBuilder();
                sb.AppendLine("鸽子下载 账号清单（不含密码/凭证，可安全分享）");
                sb.AppendLine("导出时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
                sb.AppendLine();
                foreach (var a in all)
                {
                    if (a == null)
                        continue;
                    string id = string.IsNullOrEmpty(a.AccountId) ? a.Key : a.AccountId;
                    sb.AppendLine("[" + PanUrlParser.DisplayNameOf((PanKind)a.PanKind) + "] "
                        + a.Caption
                        + "  ID=" + (id ?? "")
                        + (a.IsPrimary ? "  (主账号)" : "")
                        + "  上次登录=" + (a.LastUsedUtc > DateTime.MinValue
                            ? a.LastUsedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                            : "从未"));
                }
                string dir = Path.GetDirectoryName(SettingsStore.FilePath);
                if (string.IsNullOrEmpty(dir))
                    dir = AppDomain.CurrentDomain.BaseDirectory;
                string path = Path.Combine(dir, "accounts-export.txt");
                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
                Log("账号清单已导出（不含凭证）：" + path);
            }
            catch (Exception ex)
            {
                Log("导出账号清单失败：" + ex.Message);
            }
        }


        /// <summary>从本地缓存文件解码头像；失败保持色块（由 catch / ImageFailed 兜住）。</summary>
        private static void SetAccountAvatarSource(Image img, TextBlock shortName, string path)
        {
            try
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.EndInit();
                img.Source = bmp;
                img.Visibility = Visibility.Visible;
                shortName.Visibility = Visibility.Collapsed;
            }
            catch
            {
                // 缓存文件损坏/格式不识：保持色块缩写，下次重建会重新下载。
            }
        }


        /// <summary>同家网盘存在同名（昵称相同、Key 不同）账号时，返回「ID 后四位」用于区分；否则空串。</summary>
        private static string SameNameIdHint(PanKind kind, AccountProfile acc)
        {
            try
            {
                string nick = acc.Nick ?? "";
                if (string.IsNullOrEmpty(nick))
                    return "";
                var list = AccountStore.LoadAll(kind);
                foreach (var x in list)
                {
                    if (x == null || string.Equals(x.Key, acc.Key, StringComparison.Ordinal))
                        continue;
                    if (!string.Equals(x.Nick ?? "", nick, StringComparison.Ordinal))
                        continue;
                    string k = acc.Key ?? "";
                    if (k.Length > 4)
                        k = k.Substring(k.Length - 4);
                    return "ID " + k;
                }
            }
            catch
            {
                // 读档失败就不加尾号：列表照常显示，只是少了区分信息。
            }
            return "";
        }


        /// <summary>
        /// 账号行左边的头像：有 <see cref="AccountProfile.AvatarUrl"/> 就显示圆形头像，
        /// 没有、或图片加载失败（网络/URL 失效）就回退成网盘色块 + 缩写 —— 列表永远有东西可看。
        /// <para>
        /// 用 <see cref="BitmapImage.UriSource"/> 的默认按需解码（异步下载），
        /// 不在 UI 线程同步拉图；失败走 <see cref="Image.ImageFailed"/> 静默回退。
        /// </para>
        /// </summary>
        private Border BuildAccountAvatar(PanKind kind, AccountProfile acc)
        {
            var shortName = new TextBlock
            {
                Text = PanShortName(kind),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var inner = new Grid();
            inner.Children.Add(shortName);

            if (acc != null && !string.IsNullOrEmpty(acc.AvatarUrl))
            {
                string url = acc.AvatarUrl;
                var img = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
                img.ImageFailed += (s2, e2) =>
                {
                    img.Visibility = Visibility.Collapsed;
                    shortName.Visibility = Visibility.Visible;
                    // 静默回退会让人以为「这家没头像」；留一条详细日志能分清是 URL 失效还是网络问题。
                    LogDetail("账号头像加载失败，回退色块：" + url);
                };
                inner.Children.Add(img);

                string cached = AccountAvatarCache.PathFor(url);
                if (!string.IsNullOrEmpty(cached) && File.Exists(cached))
                {
                    SetAccountAvatarSource(img, shortName, cached);
                }
                else
                {
                    // 🚨2026-12-20：外链直接交给 BitmapImage 时，它用 .NET 默认 UA 去拉，
                    // 图床按 UA 返回占位图（实测解码出来只有 1×1），列表就永远看不到头像。
                    // 先显示色块，后台按浏览器 UA 下到本地缓存，成功后再贴图。
                    AccountAvatarCache.EnsureAsync(url, path =>
                    {
                        if (string.IsNullOrEmpty(path))
                            return;
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            SetAccountAvatarSource(img, shortName, path);
                        }));
                    });
                }
            }

            return new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Background = PanTintBrush(kind),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 11, 0),
                Clip = new EllipseGeometry(new Point(14, 14), 14, 14),
                Child = inner,
            };
        }

        private Border BuildAccountRow(AccountProfile acc, string curKey,
            Window owner, Action rebuild, bool showPan, bool isLast)
        {
            // 原比整串Cookie⇒刷新不合，「切换」仍可点；现优先Key（夸克uid），Cookie兜底。
            // ⚠️2026-10-25：IsPrimary=本家下次切谁，非「正在使用」（=激活且主账号）。
            // 🚨2026-11-14修「阿里/迅雷不高亮」：兜底Cookie原取夸克（Client?.CookieStr??_settings.Cookie，二家null）⇒不合；按本行取凭证。
            bool isPrimary = acc.IsPrimary;
            var kind = (PanKind)acc.PanKind;
            string curCookie = PanCredentialFor(kind);
            // 兜底比指纹：Cookie常刷新（__puus三小时一换）⇒整串永不相等。
            bool cookieMatch = false;
            if (string.IsNullOrEmpty(curKey)
                && !string.IsNullOrEmpty(curCookie)
                && !string.IsNullOrEmpty(acc.Cookie))
            {
                try
                {
                    cookieMatch = string.Equals(
                        AccountStore.StableCookieFingerprint(acc.Cookie),
                        AccountStore.StableCookieFingerprint(curCookie),
                        StringComparison.Ordinal);
                }
                catch { cookieMatch = false; }
            }
            bool isCurrent = (isPrimary && _panAccount.ActiveKind == kind)
                || (!string.IsNullOrEmpty(curKey)
                    ? string.Equals(acc.Key, curKey, StringComparison.Ordinal)
                    : cookieMatch);


            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 当前账号竖条
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 头像
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 昵称/副标题
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });   // 动作

            // 有则圆头像，无/失败→色块+缩写；2026-12-06头像/名称须在列表可见。
            // 当前账号左2px主色条；同日弃1px蓝框+浅蓝底。
            var accentBar = new Border
            {
                Width = 2,
                Height = 30,
                CornerRadius = new CornerRadius(1),
                Background = (Brush)(TryFindResource("PrimaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x4F, 0x6B, 0xED))),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0),
                Visibility = isCurrent ? Visibility.Visible : Visibility.Hidden,
            };
            Grid.SetColumn(accentBar, 0);
            grid.Children.Add(accentBar);

            var badge = BuildAccountAvatar(kind, acc);
            badge.Margin = new Thickness(0, 0, 11, 0);
            Grid.SetColumn(badge, 1);
            grid.Children.Add(badge);

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            var nameLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            nameLine.Children.Add(new TextBlock
            {
                // 备注优先，无则昵称。
                Text = acc.Caption,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (isCurrent)
            {
                // 「使用中」淡胶囊，同状态区。
                var primary = (Brush)(TryFindResource("PrimaryBrush")
                                     ?? new SolidColorBrush(Color.FromRgb(0x4F, 0x6B, 0xED)));
                nameLine.Children.Add(new Border
                {
                    Background = WithAlpha(primary, 0x1C),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 0, 5, 1),
                    Margin = new Thickness(7, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "使用中",
                        FontSize = 9.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = primary,
                    },
                });
            }
            texts.Children.Add(nameLine);
            string sub;
            if (acc.CredentialUnreadable) sub = "凭据已失效 · 请重新登录";
            else if (isCurrent) sub = "主账号";   // 「使用中」已经在名字旁边了，这里不重复
            else if (isPrimary) sub = "主账号";   // 这家网盘下次切过去就用它
            else if (acc.LastUsedUtc > DateTime.MinValue)
                sub = "上次登录 " + acc.LastUsedUtc.ToLocalTime().ToString("MM-dd HH:mm");
            else sub = "本机已保存";

            // 2026-12-20：同家同名不同号时补「ID 后四位」——否则两行长得一模一样，
            // 用户不点改名根本分不清哪个是哪个。
            string sameNameHint = SameNameIdHint(kind, acc);
            if (!string.IsNullOrEmpty(sameNameHint))
                sub = sameNameHint + " · " + sub;
            // 有备注并显昵称。
            if (!string.IsNullOrEmpty(acc.Remark) && !string.IsNullOrEmpty(acc.Nick))
                sub = acc.Nick + "  ·  " + sub;
            if (showPan)
                sub = PanUrlParser.DisplayNameOf(kind) + "  ·  " + sub;
            texts.Children.Add(new TextBlock
            {
                Text = sub,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0),
                // 三级灰：竖条+胶囊已表状态，副标题勿再染绿。
                Foreground = (Brush)(TryFindResource("TextTertiaryBrush")
                    ?? new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88))),
            });
            Grid.SetColumn(texts, 2);
            grid.Children.Add(texts);

            // 三动作一行，常态0.55、悬停提亮；旧版常亮显重。
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.55,
            };

            // 改名：同家同名靠此区分；备注仅显示。
            var ghostStyle = TryFindResource("GhostButton") as Style;
            var renameBtn = new Button
            {
                Content = "改名",
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (ghostStyle != null) renameBtn.Style = ghostStyle;
            renameBtn.Click += (s, ev) =>
            {
                string input = PromptText(owner, "给账号起个名字",
                    "当前昵称：" + acc.DisplayName + "（留空 = 恢复显示昵称）", acc.Remark ?? "");
                if (input == null)
                    return;
                if (AccountStore.SetRemark(acc.PanKind, acc.Key, input))
                {
                    Log("账号「" + acc.DisplayName + "」的备注已改为「" +
                        (string.IsNullOrEmpty(input.Trim()) ? acc.DisplayName : input.Trim()) + "」");
                }
                else
                {
                    // 写盘失败勿报成功；rebuild读旧值。
                    Log("账号「" + acc.DisplayName + "」的备注没能保存（写盘失败），已保留原备注");
                }
                rebuild();
            };
            actions.Children.Add(renameBtn);

            var switchBtn = new Button
            {
                Content = "切换",
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 2, 0),
                IsEnabled = !isCurrent,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = isCurrent ? Visibility.Collapsed : Visibility.Visible,
            };
            // 原SecondaryButton白底描边，旁为幽灵按钮⇒统一幽灵。
            if (ghostStyle != null) switchBtn.Style = ghostStyle;
            switchBtn.Click += async (s, ev) =>
            {
                // 换机/换用户后凭据解不开（DPAPI绑机器+用户）⇒须明说。
                if (acc.CredentialUnreadable)
                {
                    AppDialog.Show(owner,
                        "账号「" + acc.Caption + "」的登录凭据是加密保存的，"
                        + "只能在同一台电脑、同一个 Windows 用户下解密。\n\n"
                        + "现在解不开了（换了电脑、重装过系统，或换了 Windows 用户），"
                        + "请重新登录一次，登录后会重新生成一份本机可用的凭据。",
                        "凭据已失效", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                switchBtn.IsEnabled = false;
                switchBtn.Content = "切换中…";
                // 按档案网盘登录，勿用ActiveKind（夸克Cookie交迅雷必败）。
                // 🚨2026-10-28：须分流两入口；ApplyLoginAsync总new QuarkClient、只认夸克/UC，provider系必败、刷「未登录」⇒切换点不动。
                // provider 通道统一判据（除夸克/UC 外全走 ApplyProviderLoginAsync）。
                PanKind accKind = (PanKind)acc.PanKind;
                try
                {
                    if (LinkRoutePolicy.IsProviderKind(accKind))
                        await ApplyProviderLoginAsync(accKind, acc.Cookie, true);
                    else
                        await ApplyLoginAsync(acc.Cookie, accKind);
                }
                catch (Exception ex)
                {
                    Log("切换到账号「" + acc.DisplayName + "」失败：" + ex.Message);
                }
                owner.Close();
            };
            actions.Children.Add(switchBtn);

            var delBtn = new Button
            {
                Content = "删除",
                Padding = new Thickness(9, 3, 9, 3),
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (ghostStyle != null) delBtn.Style = ghostStyle;
            var dangerBrush = TryFindResource("DangerBrush") as Brush;
            if (dangerBrush != null) delBtn.Foreground = dangerBrush;
            delBtn.Click += (s, ev) =>
            {
                string tip = "将删除本机保存的账号「" + acc.DisplayName + "」的登录信息，" +
                             "之后要切回它需要重新登录。";
                // 属实：旧版只删accounts/{key}.xml，当前账号Cookie仍留GeZi.config.xml；现删当前账号并退出登录。
                if (isCurrent)
                    tip += "\n（这是当前账号：删除后会同时退出登录，需要重新登录才能再用。）";
                var r = AppDialog.Show(owner, tip + "\n\n确定删除吗？", "删除账号",
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (r != MessageBoxResult.OK)
                    return;
                string removeError;
                if (AccountStore.Remove(acc.PanKind, acc.Key, acc.SourcePath, out removeError))
                {
                    Log("已删除本机保存的账号「" + acc.DisplayName + "」");
                    // 2026-12-20：本家无余档⇒清配置凭证；旧版仅删当前网盘才DoLogout，余者仍旧。
                    try
                    {
                        if (AccountStore.LoadAll((PanKind)acc.PanKind).Count == 0)
                        {
                            switch ((PanKind)acc.PanKind)
                            {
                                case PanKind.Uc: _settings.UcCookie = ""; break;
                                case PanKind.Aliyun:
                                    _settings.AliyunRefreshToken = "";
                                    _settings.AliyunAccessToken = "";
                                    _settings.AliyunDeviceId = "";
                                    _settings.AliyunDevicePrivateKey = "";
                                    break;
                                case PanKind.Xunlei: _settings.XunleiPanToken = ""; break;
                                case PanKind.C139: _settings.C139Cookie = ""; break;
                                case PanKind.Ctfile: _settings.CtfileCookie = ""; break;
                                case PanKind.Tianyi: _settings.TianyiCookie = ""; break;
                                case PanKind.PikPak:
                                    _settings.PikPakRefreshToken = "";
                                    // 设备指纹是「这台机器」的标识，不是凭证，保留（同阿里设备身份的处理）。
                                    break;
                                default: _settings.Cookie = ""; break;
                            }
                            SettingsStore.Save(_settings);
                            Log("这家网盘已经没有保存的账号，配置里的登录凭证已清除。");
                        }
                    }
                    catch (Exception ex) { LogDetail("清理删号后的配置凭证失败：" + ex.Message); }
                    // 🚨2026-12-04（T68）：删号须清直链缓存（旧链仍可下，key仅fid、换号命中）；低频，整体清。
                    _linkCache.Clear();

                    // 续传任务属已删账号，必因无凭据失败⇒须先告知。
                    try
                    {
                        string deletedTag = AccountStore.StableCookieFingerprint(acc.Cookie);
                        if (!string.IsNullOrEmpty(deletedTag))
                        {
                            int affected = 0;
                            foreach (var pt in HistoryStore.GetPending())
                            {
                                if (pt != null
                                    && string.Equals(pt.AccountTag, deletedTag, StringComparison.Ordinal))
                                {
                                    affected++;
                                }
                            }
                            if (affected > 0)
                            {
                                Log("注意：有 " + affected + " 个续传任务属于刚删除的账号，"
                                    + "重新登录该账号后才能继续（下载进度记录都还在）。");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        LogDetail("统计删号影响的续传任务失败：" + ex.Message);
                    }
                    // 删当前账号⇒同清配置Cookie。
                    if (isCurrent)
                    {
                        DoLogout("已删除当前账号，同时退出登录。");
                        owner.Close();
                        return;
                    }
                    // 🚨2026-12-13：isCurrent依Key/Cookie指纹可失配（旧档Key空/Cookie轮换）；删后复核本家账号，无则退出。
                    if (_panAccount.ActiveKind == (PanKind)acc.PanKind
                        && (string.IsNullOrEmpty(_settings.CurrentAccountKey)
                            || AccountStore.Get(acc.PanKind, _settings.CurrentAccountKey) == null))
                    {
                        DoLogout("已删除正在使用的账号，同时退出登录。");
                        owner.Close();
                        return;
                    }
                    // 🚨2026-12-13：删同家他号亦须重画四卡+「当前状态」；旧版仅rebuild()弹窗。
                    try { RefreshPanCards(); } catch { /* 派生显示，刷新失败不影响删除结果 */ }
                    try { RefreshPanStateList(force: true); } catch { /* 同上 */ }
                    rebuild();
                }
                else
                {
                    // 🚨2026-11-14：勿写死「占用」，见AccountStore.Remove。
                    AppDialog.Show(owner,
                        "删除失败：" + (string.IsNullOrEmpty(removeError) ? "没有找到这个账号档案。" : removeError),
                        "删除账号", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            actions.Children.Add(delBtn);

            Grid.SetColumn(actions, 3);
            grid.Children.Add(actions);

            // 2026-12-06：原白底圆角1px卡片套灰Card⇒行无底/角/边，直铺底色。
            // 行间1px淡线（末行不画）；当前账号=左2px主色条+「使用中」胶囊。
            // 悬停浮0x0C，动作常显。
            var rowBorder = new Border
            {
                Child = grid,
                Padding = new Thickness(4, 9, 4, 9),
                Background = Brushes.Transparent,
                BorderBrush = (Brush)(TryFindResource("BorderBrushSoft")
                                     ?? new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xF0))),
                BorderThickness = new Thickness(0, 0, 0, isLast ? 0 : 1),
                Cursor = System.Windows.Input.Cursors.Arrow,
            };

            Brush hoverBg = WithAlpha((Brush)(TryFindResource("TextPrimaryBrush") ?? Brushes.Black), 0x0C);
            rowBorder.MouseEnter += (s2, e2) =>
            {
                rowBorder.Background = hoverBg;
                actions.Opacity = 1.0;
            };
            rowBorder.MouseLeave += (s2, e2) =>
            {
                rowBorder.Background = Brushes.Transparent;
                actions.Opacity = 0.55;
            };
            return rowBorder;
        }


        /// <summary>
        /// 一个极简的「输入一行文字」弹窗（项目里原来没有输入框对话框）。
        /// 返回 null = 用户取消；返回空串 = 用户清空了内容（调用方按"恢复默认"处理）。
        /// </summary>
        private string PromptText(Window owner, string title, string hint, string initial)
        {
            var win = new Window
            {
                Owner = owner,
                Title = title,
                ResizeMode = ResizeMode.NoResize,
            };
            // 高40+26+42+48+44≈200，留10px。
            DialogChrome.StyleWindow(win, 380, 210);

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 标题
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 说明
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 输入框
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 按钮

            // 自绘标题栏已有标题（2026-10-26）。
            var hintText = DialogChrome.Hint(hint, 4, 0);
            Grid.SetRow(hintText, 1);
            root.Children.Add(hintText);

            var box = new TextBox
            {
                Text = initial ?? "",
                Height = 36,
                MaxLength = 24,
                Margin = new Thickness(0, 12, 0, 0),
                VerticalContentAlignment = VerticalAlignment.Center,
            };
            Grid.SetRow(box, 2);
            root.Children.Add(box);

            string result = null;
            var ok = DialogChrome.PrimaryButton("保存");
            var cancel = DialogChrome.SecondaryButton("取消");
            ok.IsDefault = true;
            cancel.IsCancel = true;
            var row = DialogChrome.ButtonRow(ok, cancel);
            row.Margin = new Thickness(0, 12, 0, 0);
            row.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetRow(row, 3);
            root.Children.Add(row);

            ok.Click += (s, ev) => { result = box.Text ?? ""; win.Close(); };
            cancel.Click += (s, ev) => win.Close();
            win.Loaded += (s, ev) => { box.Focus(); box.SelectAll(); };

            win.Content = root;
            win.ShowDialog();
            return result;
        }


        /// <summary>
        /// 从**文件**导入 Cookie 并登录。
        /// </summary>
        /// <remarks>
        /// 用户反馈「为什么没有导入 cookie 文件进行登录的功能」——
        /// 原来只能把 Cookie 文本粘进输入框，而浏览器扩展导出的是**文件**。
        /// 支持 .json（Cookie-Editor / EditThisCookie 的导出格式）与 .txt（原始 Cookie 串），
        /// 解析交给 <see cref="GeZi.Core.Support.CookieText"/>。
        /// </remarks>
        /// <summary>
        /// 导出当前登录 Cookie 到桌面文件。
        /// ⚠️ 用户明确要求：**不要复制到剪贴板**（原话「无论是导出直链还是导出
        /// cookie都不要复制到粘贴板上」）—— 所以这里只写文件。
        /// 写的是**原始 Cookie 串**（`k=v; k=v`），可直接粘回「导入 Cookie」框。
        /// </summary>
        private void OnExportCookie(object sender, RoutedEventArgs e)
        {
            if (!IsLoggedInAny)
            {
                NoticeNeedLogin("导出凭证需要先登录，已切到登录页");
                return;
            }
            try
            {
                // 夸克系导出Cookie；阿里/迅雷导出令牌本身；文件名/文案随变。
                bool quarkLike = OwnIsQuarkLike && _panAccount.Client != null;
                string secret = quarkLike ? _panAccount.Client.CookieStr : (OwnProviderToken() ?? "");
                string label = quarkLike
                    ? "Cookie"
                    : (PanUrlParser.DisplayNameOf(_panAccount.ActiveKind) + " 令牌");
                if (string.IsNullOrWhiteSpace(secret))
                {
                    Log("当前账号没有可导出的凭证");
                    return;
                }
                string outFile = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                    "GeZi-" + (quarkLike ? "Cookie" : "Token") + "-"
                        + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                File.WriteAllText(outFile, secret, new UTF8Encoding(false));

                Log("已导出 " + label + "：" + outFile);
                AppDialog.Show(this,
                    "已把当前登录 " + label + " 导出到：\n\n" + outFile +
                    "\n\n注意：它等同于账号登录凭证，请勿分享给他人。",
                    "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                Log("导出凭证失败：" + ex.Message);
                AppDialog.Show(this,
                    "导出失败：" + ErrorText.Describe(ex) + "。",
                    "导出失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }


        /// <summary>
        /// 备选登录：拉起默认浏览器，在网页里扫码登录夸克网盘，
        /// 再把浏览器里的 Cookie 拿回来粘贴导入。
        /// 应用内二维码登录走的是 OpenSSL 桥（pan.quark.cn 那个
        /// 必须过 WAF 的请求），个别网络/系统环境下可能失败；浏览器登录是最通用的兜底。
        /// 夸克网页版本身支持扫码登录，用户登录后从浏览器拿 Cookie 粘回来即可。
        /// </summary>
        private void OnAltLogin(object sender, RoutedEventArgs e)
        {
            try
            {
                // UseShellExecute+URL⇒默认浏览器打开。
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "https://pan.quark.cn/",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                Log("打开浏览器失败：" + ex.Message);
                AppDialog.Show(this,
                    "没能打开默认浏览器。\n\n请手动访问 pan.quark.cn ，登录后在浏览器里"
                    + "复制 Cookie，再粘回上方的「导入 Cookie」输入框。",
                    "备选登录", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Log("已打开浏览器（pan.quark.cn）进行备选登录。");
            AppDialog.Show(this,
                "已在浏览器打开夸克网盘。登录后按 F12 →「网络」→ 任选一个请求，"
                + "复制请求头里的整条 Cookie，粘回上方输入框即可。\n"
                + "（也可以用浏览器扩展导出 Cookie 文件，回来点「从文件导入」）",
                "备选登录", MessageBoxButton.OK, MessageBoxImage.Information);
        }


        /// <summary>
        /// 退出登录：清掉内存里的客户端 + 配置里保存的 Cookie/昵称/头像。
        /// </summary>
        /// <remarks>
        /// 登录页那个「登出」按钮已按用户要求删掉，但这个能力没丢 ——
        /// 它被挪进了「切换账号」窗口（那里才是账号管理的地方），
        /// 并且**删除当前账号时也会走这里**（否则只删档案、Cookie 还在配置里，
        /// 表现为"删了但账号还存在"，正是用户反馈的旧版问题）。
        /// </remarks>
        private void DoLogout(string reason)
        {
            PanKind loggedOutKind = _panAccount.ActiveKind;
            try { _panAccount.Client?.StopKeepAlive(); } catch { /* 登出先停心跳再 Dispose；StopKeepAlive 失败不影响紧接着的 Dispose，_panAccount.Client 随后置空，缓存与凭证也会继续清理。 */ }
            _panAccount.Client?.Dispose();
            _panAccount.Client = null;
            // 阿里/迅雷客户端亦须释放置空，否则IsLoggedInAny仍true。
            try { _panAccount.OwnProvider?.Dispose(); } catch { }
            _panAccount.OwnProvider = null;
            // 缓存实例亦须销毁，否则复活已登出会话。
            DropCachedPan(_panAccount.ActiveKind);
            // 🚨2026-12-20：登出/删号后仍显示「已登录」的根因 ——
            // PanSignedIn 先看 PanLive（实测通过的缓存），登出只清客户端与凭证、不动 PanLive。
            InvalidatePanLive(loggedOutKind);
            // 登出=换账号：直链/目录/导航快照皆废（InvalidateAccountCaches）。
            InvalidateAccountCaches();
            // 只清本家凭证：登出UC勿抹夸克Cookie。
            switch (_panAccount.ActiveKind)
            {
                case PanKind.Uc:
                    _settings.UcCookie = "";
                    break;
                case PanKind.Aliyun:
                    _settings.AliyunRefreshToken = "";
                    _settings.AliyunAccessToken = "";
                    // 🚨2026-12-20：设备身份（device_id + secp256k1）**登出时不清**。
                    // 它不是凭证，而是「这台机器」的标识；清了下次登录就会被阿里当成新设备，
                    // 十台上限很快耗尽。真正要清的是上面两行 token。
                    break;
                case PanKind.Xunlei:
                    _settings.XunleiPanToken = "";
                    break;
                case PanKind.C139:
                    _settings.C139Cookie = "";
                    break;
                case PanKind.Ctfile:
                    _settings.CtfileCookie = "";
                    break;
                case PanKind.Tianyi:
                    _settings.TianyiCookie = "";
                    break;
                case PanKind.PikPak:
                    _settings.PikPakRefreshToken = "";
                    // 设备指纹不是凭证，登出不清（同阿里设备身份的处理）。
                    break;
                default:
                    _settings.Cookie = "";
                    break;
            }
            _settings.Who = "";
            _settings.AvatarUrl = "";
            _settings.CurrentAccountKey = "";
            SettingsStore.Save(_settings);
            UpdateAccountCard(null, 0, 0);
            // 勿隐藏「切换账号」：兼登录入口（有档名「选择账号」），显示归SyncLoginPageState。
            // 若在「我的网盘」则清空列表。
            if (!ShareMode)
                ResetNav();
            Log(string.IsNullOrEmpty(reason) ? "已登出" : reason);
        }


        /// <summary>
        /// 销毁并移除某一家网盘的缓存实例（登出、凭证被替换、校验失败时用）。
        /// </summary>
        private void DropCachedPan(PanKind kind)
        {
            QuarkClient qc;
            if (_panAccount.QuarkCache.TryGetValue(kind, out qc))
            {
                _panAccount.QuarkCache.Remove(kind);
                if (qc != null && !ReferenceEquals(qc, _panAccount.Client))
                {
                    try { qc.StopKeepAlive(); } catch { /* 先从 _panAccount.QuarkCache 移除再停心跳；即使 StopKeepAlive 抛错，下面仍会 Dispose，缓存里已经查不到这个实例。 */ }
                    try { qc.Dispose(); } catch { /* Dispose 失败只留下一个已从字典移除的客户端，登出或换凭证后的新实例不会复用它。 */ }
                }
            }

            IPanProvider pp;
            if (_panAccount.ProviderCache.TryGetValue(kind, out pp))
            {
                _panAccount.ProviderCache.Remove(kind);
                if (pp != null && !ReferenceEquals(pp, _panAccount.OwnProvider))
                {
                    try { pp.Dispose(); } catch { /* provider 已从 _panAccount.ProviderCache 移除；Dispose 失败不影响 _panAccount.OwnProvider 与后续重新登录，废实例不会再被取到。 */ }
                }
            }
        }


        /// <summary>
        /// 把「当前正在用」的那家网盘实例**存进缓存**（停心跳，但不销毁）。
        /// <para>
        /// 🚨 2026-10-25：用户反馈「我在我的网盘中切换网盘，在我的账号中又会重新登录，
        /// 这也太浪费性能了」。根因是切换时把旧实例 Dispose 掉了，切回来只能重新登录。
        /// 账号和凭证都没变，实例本来可以直接复用 —— 所以切走时只是「停用」。
        /// </para>
        /// <para>
        /// 必须 <c>StopKeepAlive()</c>：四家的心跳同时跑会各自定时发请求，
        /// 白白多三份流量与线程。
        /// </para>
        /// </summary>
        private void ParkCurrentPan(PanKind? replacing = null)
        {
            // replacing非空=本家即换新凭证/实例，旧实例直接销毁。
            bool dropQuark = replacing.HasValue && _panAccount.ActiveKind == replacing.Value;
            bool dropProvider = replacing.HasValue && _panAccount.ActiveKind == replacing.Value;

            if (_panAccount.Client != null)
            {
                try { _panAccount.Client.StopKeepAlive(); } catch { /* 停心跳失败不影响下一行的缓存或销毁分支；实例要么进 _panAccount.QuarkCache 复用，要么被 Dispose，不会两边同时持有。 */ }
                if (IsLoggedInAny && !dropQuark)
                    _panAccount.QuarkCache[_panAccount.ActiveKind] = _panAccount.Client;
                else
                {
                    try { _panAccount.Client.Dispose(); } catch { /* replacing 有值说明这家马上换新凭证，旧实例不再入缓存；Dispose 失败只会留下无引用对象。 */ }
                }
            }

            if (_panAccount.OwnProvider != null)
            {
                if (IsLoggedInAny && !dropProvider)
                    _panAccount.ProviderCache[_panAccount.ActiveKind] = _panAccount.OwnProvider;
                else
                {
                    try { _panAccount.OwnProvider.Dispose(); } catch { /* 阿里或迅雷的旧 provider 不再入缓存，Dispose 失败不影响新实例接管 _panAccount.OwnProvider。 */ }
                }
            }
        }


        /// <summary>
        /// 直接启用**缓存里已经登录好的**那家网盘，不发任何校验请求。
        /// </summary>
        /// <returns>缓存里有这家就返回 true（切换完成）；没有返回 false（调用方去走完整登录）。</returns>
        /// <remarks>
        /// 只做「指针切换 + 界面同步 + 载目录」，**不做** ValidateAsync / ResolveAccountInfoAsync
        /// —— 那两步正是「切一次卡 5~6 秒」的全部来源。
        /// </remarks>
        private async Task<bool> ActivateCachedPanAsync(PanKind kind)
        {
            QuarkClient qc;
            IPanProvider pp;
            bool haveQuark = _panAccount.QuarkCache.TryGetValue(kind, out qc) && qc != null;
            bool haveProvider = _panAccount.ProviderCache.TryGetValue(kind, out pp) && pp != null;
            if (!haveQuark && !haveProvider)
                return false;

            // 取出即移出字典（Client/OwnProvider持有）；不移则DropCachedPan漏。
            _panAccount.QuarkCache.Remove(kind);
            _panAccount.ProviderCache.Remove(kind);

            // 🚨旧当前实例须先入缓存；旧版只StopKeepAlive并置null⇒「夸克→阿里→夸克」重登3~4秒（缓存命中则秒切）。
            ParkCurrentPan();
            _panAccount.Client = null;
            _panAccount.OwnProvider = null;

            if (haveQuark)
            {
                _panAccount.Client = qc;
                _panAccount.ActiveKind = kind;
                _panAccount.Client.LoginExpired -= _cachedLoginExpiredHandler;
                _panAccount.Client.LoginExpired += _cachedLoginExpiredHandler;
                _panAccount.Client.CookieChanged -= _cachedCookieChangedHandler;
                _panAccount.Client.CookieChanged += _cachedCookieChangedHandler;
                _panAccount.Client.StartKeepAlive();
            }
            else
            {
                _panAccount.OwnProvider = pp;
                _panAccount.ActiveKind = kind;
            }

            _panAccount.LoginExpired = false;
            InvalidateAccountCaches();

            // 🚨方案A（2026-10-25）：切网盘=只切浏览，勿动ActivePanKind/Who/AvatarUrl/CurrentAccountKey。
            string nick = PanLiveNick(kind);
            if (string.IsNullOrEmpty(nick) && haveQuark && !string.IsNullOrEmpty(qc.AccountSig))
                nick = qc.AccountSig;
            if (string.IsNullOrEmpty(nick) && haveProvider && !string.IsNullOrEmpty(pp.AccountName))
                nick = pp.AccountName;
            if (string.IsNullOrEmpty(nick))
                nick = PanUrlParser.DisplayNameOf(kind);

            // 传kind：nick属刚切家，勿猜ActiveKind（2026-11-02）。
            UpdateAccountCard(nick, 0, 0, kind);
            LogDetail("已切换到 " + PanUrlParser.DisplayNameOf(kind) + "（复用已登录会话，未重新登录）");

            // 记「最后浏览」，启动直达；只写LastBrowsePanKind。
            RememberBrowsePan(kind);

            if (!ShareMode)
            {
                ResetNav();
                await LoadDirAsync("0");
            }
            await RefreshCapacityAsync();
            return true;
        }


        /// <summary>
        /// 记住「最后浏览的是哪家网盘」，下次启动先打开它。
        /// <para>
        /// 🚨 这个字段与「登录身份」（<c>ActivePanKind</c> / <c>Who</c> / <c>AvatarUrl</c> /
        /// <c>CurrentAccountKey</c>）**是两件事**，别合并 —— 合并会重演 2026-10-25
        /// 用户骂过的问题（「在我的网盘里选不同的网盘为什么会影响我的账号登录」）。
        /// </para>
        /// <para>
        /// 为什么要单独记：原来启动只读 <c>ActivePanKind</c>，而它只在**登录成功**时写入，
        /// 在「我的网盘」里点页签走的是浏览快路径、压根不落盘 —— 于是
        /// 「切回夸克 → 重启又跳迅雷」会一直复现，记忆从来没被更新过。
        /// </para>
        /// </summary>
        private void RememberBrowsePan(PanKind kind)
        {
            try
            {
                if (_settings.LastBrowsePanKind == (int)kind) return;
                _settings.LastBrowsePanKind = (int)kind;
                SettingsStore.Save(_settings);
            }
            catch (Exception ex)
            {
                // 记不住仅回退旧逻辑。
                LogDetail("记住上次浏览的网盘失败：" + ex.Message);
            }
        }


        /// <summary>缓存实例复用时挂的「登录过期」回调（与完整登录时行为一致）。</summary>
        private void _cachedLoginExpiredHandler()        {
            try
            {
                // 心跳仅服务端明确凭据无效时触发（T66），带出原因。
                var c = _panAccount.Client;
                string reason = c != null && c.LoginState != null && !string.IsNullOrEmpty(c.LoginState.Reason)
                    ? "保活心跳连续失败：" + c.LoginState.Reason
                    : "保活心跳连续失败";
                Dispatcher.BeginInvoke(new Action(() => ShowLoginExpired(reason)));
            }
            catch
            {
                // 后台回调，此处切UI弹「已过期」；Dispatcher关闭则免。
            }
        }


        /// <summary>
        /// 会话 Cookie 被自动续期后的落盘回调。
        /// <para>
        /// 🚨 2026-10-28：<c>QuarkClient.RefreshPuusAsync</c> 拿到新的 <c>__puus</c>
        /// 只写内存，唯一落盘点是登录成功那一段 —— 于是：
        /// ① 重启后用的还是启动时的旧 <c>__puus</c>，第一个请求 401，
        ///   而重试前有一段 <c>Task.Delay(2~4s)</c> 的抖动退避 ⇒ 「每次启动都慢几秒」；
        /// ② <c>__pus</c> 若也轮换了，旧值落盘 = 下次启动直接失效，用户被迫重新扫码。
        /// </para>
        /// <para>
        /// 事件在后台线程触发，这里只做「读当前 Cookie → 写配置/档案」，
        /// 两者内部各自有锁，不需要切 UI 线程。
        /// </para>
        /// </summary>
        private void _cachedCookieChangedHandler()
        {
            try
            {
                // 节流：401风暴勿全量写。
                if ((DateTime.UtcNow - _panAccount.LastCookiePersistUtc).TotalSeconds < 60)
                    return;
                _panAccount.LastCookiePersistUtc = DateTime.UtcNow;

                var c = _panAccount.Client;
                if (c == null)
                    return;
                string cookie = c.CookieStr;
                if (string.IsNullOrEmpty(cookie))
                    return;

                PanKind kind = _panAccount.ActiveKind;
                // 只写本家字段；混存则UC Cookie登夸克。
                if (kind == PanKind.Uc)
                    _settings.UcCookie = cookie;
                else if (kind == PanKind.Quark)
                    _settings.Cookie = cookie;
                else
                    return;   // 阿里/迅雷不走 Cookie，别在这里乱写
                SettingsStore.Save(_settings);

                // 档案副本同同步，否则切回仍旧Cookie。
                // 🚨2026-11-22修「串账号」：旧版CurrentAccountKey归属、Cookie用ActiveKind⇒AccountStore.Save(夸克key,…,网盘=UC)建档。
                // 现按Cookie指纹反查归属，查不到不写。
                string acctKey = AccountStore.FindKeyByCookie((int)kind, cookie);
                if (string.IsNullOrEmpty(acctKey)
                    && _settings.ActivePanKind == (int)kind
                    && !string.IsNullOrEmpty(_settings.CurrentAccountKey))
                {
                    // 指纹不识但登录即本家⇒key安全。
                    acctKey = _settings.CurrentAccountKey;
                }

                if (!string.IsNullOrEmpty(acctKey))
                {
                    AccountStore.Save(acctKey, _settings.Who, cookie, (int)kind);
                }
                else
                {
                    LogDetail("Cookie 已续期落盘，但没能确定它属于哪份账号档案（不写档案，避免串号）");
                }

                // 🚨2026-10-28：续期成功须撤「已过期」；旧版仅重登录清，抖动后红字挂到重启。
                // 事件在后台线程⇒切UI改状态。
                if (_panAccount.LoginExpired)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            _panAccount.LoginExpired = false;
                            UpdateAccountCard(PanLiveNick(_panAccount.ActiveKind), 0, 0);
                        }
                        catch
                        {
                            // 仅撤「已过期」红字（LoginExpired=false）；失败由SyncLoginPageState重画。
                        }
                    }));
                }
            }
            catch
            {
                // 新Cookie仅此落盘；Save吞异常⇒重启旧__puus、首请求401；记Detail或返回失败。
            }
        }


        /// <summary>
        /// 校验并启用一个账号的凭证。
        /// <para>
        /// <paramref name="kind"/> 决定这次登录归属哪个网盘：
        /// 夸克与 UC 共用同一套 ucpro 协议，<see cref="QuarkClient"/> 靠 Kind
        /// 切域名/pr/请求头即可服务两家，所以这里只有一处 new，不需要两个客户端类。
        /// </para>
        /// </summary>
        private async Task ApplyLoginAsync(string cookie, PanKind kind)
        {
            // 2026-12-06卡顿打点（仅Detail）。
            var sw = Stopwatch.StartNew();
            try
            {
                // 新凭证⇒仅作废本家实测。
                InvalidatePanLive(kind);
                var client = new QuarkClient(cookie, kind);
                var (valid, nick) = await client.ValidateAsync();
                LogDetail("[耗时] quark.校验 " + sw.ElapsedMilliseconds + "ms"); sw.Restart();

                // ⚠️account/info在pan.quark.cn，.NET必被RST（WAF按ClientHello指纹过滤SChannel）⇒兜底「已登录用户」+空头像。
                // 借OpenSSL补真实信息。
                string realAvatar = null;
                if (valid)
                {
                    var resolved = await ResolveAccountInfoAsync(client, cookie, valid, nick);
                    LogDetail("[耗时] quark.账号信息(含桥) " + sw.ElapsedMilliseconds + "ms"); sw.Restart();
                    valid = resolved.valid;
                    if (!string.IsNullOrEmpty(resolved.nick)) nick = resolved.nick;
                    realAvatar = resolved.avatar;
                }

                if (valid)
                {
                    // 换账号：旧实例入缓存（四家标签常切回）；同kind被新实例替换者直接销毁。
                    ParkCurrentPan(kind);

                    _panAccount.Client = client;
                    // 切回夸克系：旧provider入缓存勿Dispose。
                    _panAccount.OwnProvider = null;
                    // 归属随本次登录；卡片名/网盘接口由此定。
                    _panAccount.ActiveKind = kind;
                    // 2026-12-06：当前实例勿入QuarkCache；双引用破坏ReferenceEquals⇒DoLogout/DropCachedPan各Dispose。
                    // 保活连败⇒登录失效；后台线程切UI。
                    // ⚠️用固定方法勿lambda：复用则无法-=，叠回调。
                    _panAccount.Client.LoginExpired -= _cachedLoginExpiredHandler;
                    _panAccount.Client.LoginExpired += _cachedLoginExpiredHandler;
                    _panAccount.Client.CookieChanged -= _cachedCookieChangedHandler;
                    _panAccount.Client.CookieChanged += _cachedCookieChangedHandler;
                    _panAccount.Client.StartKeepAlive();
                    _panAccount.LoginExpired = false;   // 新登录成功 → 清掉"已过期"标记
                    // 换账号⇒直链/目录/导航快照全废（InvalidateAccountCaches）。
                    InvalidateAccountCaches();
                    // 凭证写对应网盘字段；混存则UC Cookie登夸克必败。
                    if (kind == PanKind.Uc)
                        _settings.UcCookie = client.CookieStr;
                    else
                        _settings.Cookie = client.CookieStr;
                    _settings.ActivePanKind = (int)kind;
                    // 登录成功顺记「最后浏览」。
                    _settings.LastBrowsePanKind = (int)kind;
                    _settings.Who = nick;
                    // 记昵称：切回走缓存路径、不再ValidateAsync。
                    _panAccount.PanNick[kind] = nick ?? "";
                    // 头像存探测值；空串回退首字。
                    _settings.AvatarUrl = realAvatar ?? client.AvatarUrl ?? "";

                    // 登录成功存档案，可在「切换账号」一键切回；标识优先夸克uid，缺则昵称。
                    string acctKey = !string.IsNullOrEmpty(client.AccountSig) ? client.AccountSig : nick;
                    // 2026-12-13：AccountSig/昵称可空⇒acctKey空则跳过建档；兜底唯一标识必落盘，指纹查重收敛。
                    if (string.IsNullOrEmpty(acctKey))
                    {
                        acctKey = "acct-" + (int)kind + "-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                        LogDetail("账号标识为空，已用兜底标识建档: " + acctKey);
                    }
                    // 记「当前账号」，列表据此置灰「切换」；⚠️须在SettingsStore.Save前赋值（实测仍存迅雷用户）。
                    _settings.CurrentAccountKey = acctKey ?? "";
                    SettingsStore.Save(_settings);
                    LogDetail("[耗时] quark.写配置 " + sw.ElapsedMilliseconds + "ms"); sw.Restart();

                    if (!string.IsNullOrEmpty(acctKey))
                    {
                        AccountStore.Save(acctKey, nick, client.CookieStr, (int)kind);
                    LogDetail("[耗时] quark.写档案 " + sw.ElapsedMilliseconds + "ms"); sw.Restart();
                    // 头像URL写档（取不到留原值）。
                    AccountStore.UpdateAvatar((int)kind, acctKey, realAvatar ?? client.AvatarUrl ?? "");
                        // 本次=本家主账号。
                        AccountStore.SetPrimary((int)kind, acctKey);
                    }

                    // 传kind：登录网盘即事实源。
                    UpdateAccountCard(nick, 0, 0, kind);
                    LogDetail("[耗时] quark.刷账号卡 " + sw.ElapsedMilliseconds + "ms"); sw.Restart();
                    // 「切换账号」显示归SyncLoginPageState。
                    Log("登录成功: " + nick);

                    // 若在「我的网盘」：缓存已清而界面仍旧⇒立即载新账号根目录（本次bug）。
                    if (!ShareMode)
                    {
                        ResetNav();
                        await LoadDirAsync("0");
                    }

                    await RefreshCapacityAsync();
                    LogDetail("[耗时] quark.容量+目录 " + sw.ElapsedMilliseconds + "ms");
                }
                else
                {
                    var state = client.LoginState;
                    client.Dispose();

                    if (state.NeedsRelogin)
                    {
                        UpdateAccountCard(null, 0, 0);
                        // 须说明种类：缺__pus（重登录）vs __puus过期（已试刷新）。
                        LogDetail("登录校验失败原因：" + DescribeLoginFailure(cookie, nick));
                        Log("登录校验失败: " + nick);
                    }
                    else
                    {
                        // 🚨T66：网络/风控/未知≠登录失效；弹重登录徒增扫码；卡片「凭证已保存」。
                        LogDetail("暂时无法确认登录态：" + state.Reason + "（未判为失效，稍后重试即可）");
                        Log("登录校验未完成: " + state.Reason);
                        RefreshPanCards();
                    }
                }
            }
            catch (Exception ex)
            {
                Log("登录出错: " + ex.Message);
            }
        }


        /// <summary>
        /// 登录校验失败时给出一句**能指导用户动作**的提示。
        /// <para>
        /// 原来一律写「Cookie 已失效，请重新登录」，把三种完全不同的情况混成了一句：
        /// ① 缺 <c>__pus</c>（长效凭证根本没抓到，只能重新登录）；
        /// ② 有 <c>__pus</c>，但 <c>__puus</c> 过期且自动续期也被拒（服务端不认了）；
        /// ③ 网络/风控抖动（等一会儿重试即可）。
        /// 用户看到笼统的"失效"只会反复重新登录，却不知道是抓取不完整。
        /// </para>
        /// </summary>
        private static string DescribeLoginFailure(string cookie, string reason)
        {
            var dict = QuarkSession.ParseCookies(cookie);
            string pus, puus;
            dict.TryGetValue(UcConstants.CookiePus, out pus);
            dict.TryGetValue(UcConstants.CookiePuus, out puus);

            if (string.IsNullOrEmpty(pus))
                return "登录凭证不完整：缺少 __pus（长效凭证），请重新登录";
            if (string.IsNullOrEmpty(puus))
                return "登录凭证不完整：缺少 __puus（会话凭证），请重新登录";

            // 双凭证在⇒会话作废或风控。
            if (!string.IsNullOrEmpty(reason)
                && (reason.Contains("401") || reason.Contains("412")))
                return "登录态已被服务端作废（自动续期未成功），请重新登录";
            if (!string.IsNullOrEmpty(reason)
                && (reason.Contains("超时") || reason.Contains("网络")))
                return "网络异常，未能确认登录态，请稍后重试";

            return "Cookie 已失效，请重新登录";
        }


        /// <summary>
        /// 校验并启用一个 **provider 通道网盘**账号（阿里 / 迅雷 / 139 / 城通 / 天翼 / PikPak）。
        /// <para>
        /// 与 <see cref="ApplyLoginAsync(string, PanKind)"/> 的区别：这些家不走
        /// <see cref="QuarkClient"/>（协议完全不同），凭证或是令牌（阿里 refresh_token、
        /// 迅雷 pan_token、PikPak pprt:），或是各家自己的网页 Cookie（139 / 城通 / 天翼）。
        /// 所以这里单独一条路：建 provider → 校验 → 存凭证 → 换账号 → 拉容量与根目录。
        /// </para>
        /// </summary>
        /// <param name="kind">接受全部 provider 通道网盘（阿里 / 迅雷 / 139 / 城通 / 天翼 / PikPak）。</param>
        /// <param name="credential">
        /// 阿里 = <c>rt:&lt;refresh_token&gt;</c> 或 <c>at:&lt;access_token&gt;</c>（可无前缀，按 refresh_token）；
        /// 迅雷 = pan_token；139 / 城通 / 天翼 = 网页 Cookie 整串；
        /// PikPak = <c>pprt:&lt;refresh_token&gt;</c>（可无前缀）。
        /// </param>
        /// <param name="notifyFailure">
        /// 失败时是否弹窗告知原因。用户**主动点**「验证登录态」时为 true ——
        /// 否则失败只写左下角提示和日志，用户在设置页根本看不到任何反应
        /// （这正是"点了验证登录态根本没有用"的由来）。
        /// 内嵌登录成功后自动调用时为 false，避免登录窗口刚关就弹一个失败框。
        /// </param>
        private async Task ApplyProviderLoginAsync(PanKind kind, string credential,
            bool notifyFailure = false)
        {
            // 2026-12-06启动分段计时（Detail）。
            var swLogin = Stopwatch.StartNew();
            // provider 通道统一判据：夸克/UC 走 ApplyLoginAsync，其余六家都走这里。
            if (!LinkRoutePolicy.IsProviderKind(kind))
            {
                Log("内部错误：ApplyProviderLoginAsync 只处理 provider 通道网盘（非夸克/UC）。");
                return;
            }

            // 新凭证⇒仅作废本家实测。
            InvalidatePanLive(kind);

            // 存原始凭证：迅雷续期覆盖credential，丢xlrec设备号。
            string credentialForArchive = credential;

            // AliyunTokenScript：rt:=可续refresh_token；at:=短期token（~2h）；无前缀按refresh_token。
            string aliyunRt = "";
            string aliyunAt = "";
            if (kind == PanKind.Aliyun)
            {
                string raw = credential ?? "";
                if (raw.StartsWith("at:", StringComparison.Ordinal))
                    aliyunAt = raw.Substring(3);
                else if (raw.StartsWith("rt:", StringComparison.Ordinal))
                    aliyunRt = raw.Substring(3);
                else
                    aliyunRt = raw;
            }

            IPanProvider provider = null;
            try
            {
                // xlrec:at|rt|sub|dev|cap；device_id随机⇒captcha_required。
                string xunleiToken = credential;
                // ⚠️XunleiWebDeviceId；XunleiDeviceId=账号登录⇒400 captcha_required。
                string xunleiDeviceId = !string.IsNullOrEmpty(_settings.XunleiWebDeviceId)
                    ? _settings.XunleiWebDeviceId
                    : _settings.XunleiDeviceId;
                string xunleiCaptcha = _settings.XunleiCaptchaToken;
                string xlRt = null, xlSub = null;
                string recAt, recDev, recCap;
                if (kind == PanKind.Xunlei
                    && XunleiProtocol.TryParseRecord(credential ?? "",
                        out recAt, out xlRt, out xlSub, out recDev, out recCap))
                {
                    xunleiToken = recAt;
                    if (!string.IsNullOrEmpty(recDev)) xunleiDeviceId = recDev;
                    if (!string.IsNullOrEmpty(recCap)) xunleiCaptcha = recCap;

                    // 🚨🚨2026-11-01：xlrec含rt，旧版弃xlRt⇒XunleiWebRefreshToken恒空⇒只能试账号登录那套（OAuth不同）⇒必败。
                    // 日志：仅「登录成功:迅雷用户」，无「迅雷令牌续期成功」，16:03:41/16:04:10相隔29秒重登⇒必须存rt。
                    if (!string.IsNullOrEmpty(xlRt))
                        _settings.XunleiWebRefreshToken = xlRt;
                }

                // 🚨2026-11-01：xlrt:=仅refresh_token；须先换access_token，否则ValidateAsync必401。
                if (kind == PanKind.Xunlei && !string.IsNullOrEmpty(credential)
                    && credential.StartsWith("xlrt:", StringComparison.Ordinal))
                {
                    string rt = credential.Substring(5);
                    bool isWeb = string.Equals(rt, _settings.XunleiWebRefreshToken, StringComparison.Ordinal);
                    try
                    {
                        using (var refresher = new XunleiLoginService(xunleiDeviceId))
                        {
                            XunleiLoginResult renewed = isWeb
                                ? await refresher.RefreshWebAsync(rt, _settings.XunleiWebDeviceId).ConfigureAwait(true)
                                : await refresher.RefreshAsync(rt).ConfigureAwait(true);

                            if (renewed != null && renewed.Ok
                                && !string.IsNullOrEmpty(renewed.AccessToken))
                            {
                                xunleiToken = renewed.AccessToken;
                                if (!string.IsNullOrEmpty(refresher.DeviceId))
                                    _settings.XunleiDeviceId = refresher.DeviceId;
                                if (!string.IsNullOrEmpty(renewed.RefreshToken))
                                {
                                    if (isWeb) _settings.XunleiWebRefreshToken = renewed.RefreshToken;
                                    else _settings.XunleiRefreshToken = renewed.RefreshToken;
                                }
                                Log("迅雷令牌续期成功（已用刷新令牌换新）。");
                            }
                            else
                            {
                                Log("迅雷令牌续期失败：" + (refresher.LastError ?? "需要重新登录。"));
                            }
                        }
                    }
                    catch (Exception rex)
                    {
                        Log("迅雷令牌续期异常：" + rex.Message);
                    }
                }

                if (kind == PanKind.Aliyun)
                {
                    provider = !string.IsNullOrEmpty(aliyunAt)
                        ? new AliyunClient(null, null, null, aliyunAt,
                            _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey)
                        : new AliyunClient(aliyunRt, null, null, null,
                            _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey);
                }
                else if (kind == PanKind.Xunlei)
                {
                    provider = AttachXunleiCaptcha(
                        new XunleiClient(xunleiToken, xunleiCaptcha, null, xunleiDeviceId,
                            null, _settings.XunleiRefreshToken, _settings.XunleiWebRefreshToken));
                }
                else
                {
                    // 新四家：注册表统一建客户端；本次传入的凭证优先于配置旧值
                    // （账号列表「切换」直接交档案凭证，配置里可能还是别号的）。
                    var cred = BuildCredential(kind);
                    if (!string.IsNullOrEmpty(credential))
                    {
                        switch (kind)
                        {
                            case PanKind.C139: cred.C139Cookie = credential; break;
                            case PanKind.Ctfile: cred.CtfileCookie = credential; break;
                            case PanKind.Tianyi: cred.TianyiCookie = credential; break;
                            case PanKind.PikPak: cred.PikPakRefreshToken = credential; break;
                        }
                    }
                    provider = PanProviderRegistry.Create(kind, cred);
                }

                var (valid, nick) = await provider.ValidateAsync().ConfigureAwait(true);
                // 2026-12-06打点：校验。
                LogDetail("[耗时] provider.校验 " + swLogin.ElapsedMilliseconds + "ms");
                swLogin.Restart();

                // 迅雷pan_token 2h；有refresh_token则静默换新；两套OAuth：账号登录（client_secret）→网页（JSON+桌面UA）。
                if (!valid && kind == PanKind.Xunlei
                    && (!string.IsNullOrEmpty(_settings.XunleiRefreshToken)
                        || !string.IsNullOrEmpty(_settings.XunleiWebRefreshToken))
                    && _settings.XunleiRefreshFailStreak < 2)
                {
                    Log("迅雷令牌已过期，正在用刷新令牌自动续期…");
                    try
                    {
                        using (var refresher = new XunleiLoginService(_settings.XunleiDeviceId))
                        {
                            XunleiLoginResult renewed = null;

                            if (!string.IsNullOrEmpty(_settings.XunleiRefreshToken))
                            {
                                renewed = await refresher.RefreshAsync(_settings.XunleiRefreshToken)
                                    .ConfigureAwait(true);
                                if (renewed != null && renewed.Ok)
                                {
                                    if (!string.IsNullOrEmpty(refresher.DeviceId))
                                        _settings.XunleiDeviceId = refresher.DeviceId;
                                    if (!string.IsNullOrEmpty(renewed.RefreshToken))
                                        _settings.XunleiRefreshToken = renewed.RefreshToken;
                                }
                                else
                                {
                                    Log("账号登录刷新令牌续期失败：" + refresher.LastError);
                                    renewed = null;
                                }
                            }

                            if (renewed == null && !string.IsNullOrEmpty(_settings.XunleiWebRefreshToken))
                            {
                                renewed = await refresher.RefreshWebAsync(
                                    _settings.XunleiWebRefreshToken, _settings.XunleiWebDeviceId)
                                    .ConfigureAwait(true);
                                if (renewed != null && renewed.Ok)
                                {
                                    if (!string.IsNullOrEmpty(renewed.RefreshToken))
                                        _settings.XunleiWebRefreshToken = renewed.RefreshToken;
                                }
                                else
                                {
                                    Log("网页登录刷新令牌续期失败：" + refresher.LastError);
                                    renewed = null;
                                }
                            }

                            if (renewed != null && renewed.Ok)
                            {
                                // T35：续期成功⇒归零。
                                if (_settings.XunleiRefreshFailStreak != 0)
                                {
                                    _settings.XunleiRefreshFailStreak = 0;
                                    try { SettingsStore.Save(_settings); } catch { /* 不能静默：连续被拒计数归零后落盘失败，重启仍是旧计数，会让「已停止自动续期」继续生效；SettingsStore.Save 静默吞异常，应记 Detail。 */ }
                                }
                                credential = renewed.AccessToken;
                                if (XunleiTokenBox != null)
                                    XunleiTokenBox.Text = renewed.AccessToken;
                                _settings.XunleiPanToken = renewed.AccessToken;

                                try { provider.Dispose(); } catch { /* 换新令牌前先释放旧 provider；Dispose 失败不影响下面 new XunleiClient 接管，旧实例已不再被引用。 */ }
                                provider = AttachXunleiCaptcha(
                                    new XunleiClient(renewed.AccessToken, _settings.XunleiCaptchaToken,
                                        null, xunleiDeviceId));
                                var again = await provider.ValidateAsync().ConfigureAwait(true);
                                valid = again.Item1;
                                nick = again.Item2;
                                Log(valid ? "迅雷令牌续期成功。" : "迅雷令牌续期后仍无效：" + provider.LastError);
                            }
                            else
                            {
                                // T35：仅400/invalid_grant算吊销；抖动/超时不计数。
                                string lastErr = refresher.LastError ?? "";
                                bool revoked = lastErr.IndexOf("HTTP 400", StringComparison.OrdinalIgnoreCase) >= 0
                                    || lastErr.IndexOf("invalid_grant", StringComparison.OrdinalIgnoreCase) >= 0;
                                if (revoked)
                                {
                                    _settings.XunleiRefreshFailStreak++;
                                    try { SettingsStore.Save(_settings); } catch { /* 不能静默：被服务端拒绝的次数靠这次落盘跨重启；Save 静默失败会让重启后计数归零、自动续期再多试一次，应记 Detail。 */ }
                                }

                                if (_settings.XunleiRefreshFailStreak >= 2)
                                {
                                    Log("迅雷刷新令牌已连续 " + _settings.XunleiRefreshFailStreak
                                        + " 次被服务端拒绝（" + lastErr + "），已停止自动续期。"
                                        + "请到设置页重新登录迅雷（扫码），登录成功后会自动恢复。");
                                }
                                else
                                {
                                    Log("迅雷令牌续期失败：需要重新登录。");
                                }
                            }

                            // 🚨刷新令牌单次有效、用即轮换：成败皆可能发新值；旧版仅登录成功才Save，失败return⇒新值丢失、旧值作废⇒下次登录失效；立即落盘。
                            try { SettingsStore.Save(_settings); } catch { }
                        }
                    }
                    catch (Exception rex)
                    {
                        Log("迅雷令牌续期异常：" + rex.Message);
                    }
                }

                // T35：登录有效（扫码/续期）⇒被拒计数归零。
                if (valid && kind == PanKind.Xunlei && _settings.XunleiRefreshFailStreak != 0)
                {
                    _settings.XunleiRefreshFailStreak = 0;
                    try { SettingsStore.Save(_settings); } catch { /* 不能静默：登录态已有效、连续被拒计数清零，落盘失败会让重启后仍按「已停止自动续期」处理，应记 Detail。 */ }
                }

                if (!valid)
                {
                    // 失败原因用provider记录（过期/拒绝/网络），缺则统一结论。
                    var state = (provider as IPanLoginStateSource)?.LoginState
                        ?? PanLoginState.Unknown(provider.LastError);
                    string reason = string.IsNullOrEmpty(provider.LastError)
                        ? state.Reason : provider.LastError;
                    string panName = PanUrlParser.DisplayNameOf(kind);

                    try { provider.Dispose(); } catch { /* 校验失败的 provider 不接管 _panAccount.OwnProvider，这里释放；Dispose 失败不影响后面 UpdateAccountCard 与日志揭示的失败结论。 */ }

                    if (state.NeedsRelogin)
                    {
                        string hint = string.IsNullOrEmpty(reason)
                            ? panName + " 登录态无效，请重新登录"
                            : panName + " 登录态无效：" + reason;

                        UpdateAccountCard(null, 0, 0);
                        LogDetail(hint);
                        Log(panName + " 登录校验失败" + (string.IsNullOrEmpty(reason) ? "" : "：" + reason));

                        if (notifyFailure)
                        {
                            AppDialog.Show(this,
                                hint + "\n\n请重新点「" + LoginEntryName + "」；"
                                + "手动粘贴的话注意要把整条凭证复制完整。",
                                panName + " 登录失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    }
                    else
                    {
                        // 🚨T66：超时/5xx/风控/验证码≠失效；凭证留。
                        RefreshPanCards();
                        string hint = panName + " 暂时无法确认登录态：" + reason
                            + "（未判为失效，稍后重试即可）";
                        LogDetail(hint);
                        Log(panName + " 登录校验未完成：" + reason);

                        if (notifyFailure)
                        {
                            AppDialog.Show(this, hint,
                                panName + " 校验未完成", MessageBoxButton.OK, MessageBoxImage.Information);
                        }
                    }
                    return;
                }

                // 换账号：旧夸克客户端/provider入缓存；同kind被替换者销毁。
                ParkCurrentPan(kind);

                _panAccount.Client = null;                  // 阿里/迅雷不用 QuarkClient
                _panAccount.OwnProvider = provider;
                _panAccount.ActiveKind = kind;
                _panAccount.ProviderCache[kind] = provider;

                InvalidateAccountCaches();

                // 登录成功写本家凭证字段；混存则别家凭证登本家必败。
                switch (kind)
                {
                    case PanKind.Aliyun:
                        // 阿里：refresh_token优先，否则access_token。
                        _settings.AliyunRefreshToken = aliyunRt;
                        _settings.AliyunAccessToken = aliyunAt;
                        // 设备身份须落盘，否则每次启动如新设备登录、触发风控。
                        var aliClient = provider as AliyunClient;
                        if (aliClient != null)
                        {
                            if (!string.IsNullOrEmpty(aliClient.DeviceId))
                                _settings.AliyunDeviceId = aliClient.DeviceId;
                            if (!string.IsNullOrEmpty(aliClient.DevicePrivateKey))
                                _settings.AliyunDevicePrivateKey = aliClient.DevicePrivateKey;
                        }
                        break;
                    case PanKind.Xunlei:
                        _settings.XunleiPanToken = credential;
                        break;
                    case PanKind.C139:
                        _settings.C139Cookie = credential;
                        break;
                    case PanKind.Ctfile:
                        _settings.CtfileCookie = credential;
                        break;
                    case PanKind.Tianyi:
                        _settings.TianyiCookie = credential;
                        break;
                    case PanKind.PikPak:
                        // PikPak 统一存 pprt: 前缀串；设备指纹随登录落盘。
                        _settings.PikPakRefreshToken =
                            (credential ?? "").StartsWith("pprt:", StringComparison.Ordinal)
                                ? credential
                                : "pprt:" + (credential ?? "");
                        var ppClient = provider as PikPakClient;
                        if (ppClient != null && !string.IsNullOrEmpty(ppClient.DeviceId))
                            _settings.PikPakDeviceId = ppClient.DeviceId;
                        break;
                }
                _settings.ActivePanKind = (int)kind;
                // 登录成功顺记「最后浏览」。
                _settings.LastBrowsePanKind = (int)kind;
                _settings.Who = string.IsNullOrEmpty(nick) ? PanUrlParser.DisplayNameOf(kind) : nick;
                // 记昵称：切回不再ValidateAsync。
                _panAccount.PanNick[kind] = _settings.Who;
                // 头像：阿里/v2/user/get、迅雷/drive/v1/about；空串回退首字。
                _settings.AvatarUrl = provider.AvatarUrl ?? "";

                // 存档案：旧版仅夸克/UC存（ApplyLoginAsync），阿里/迅雷从不写⇒列表恒空；标识优先provider账号名，缺则昵称。
                // 🚨🚨2026-11-03：迅雷AccountName恒空⇒acctKey回退「迅雷用户」重复4份（-8715cdad/-9e173f7f/-03064786）⇒须以设备号参与Key。
                // 🚨2026-11-22：身份优先账号id——阿里user_id（provider.AccountId）、迅雷xlrec的sub；设备号属登录方式级，仅兜底。
                string accountId = provider.AccountId;
                if (string.IsNullOrEmpty(accountId))
                    accountId = AccountStore.AccountIdOf(credentialForArchive ?? "");
                // 落盘供ComputeAccountTag判同一账号；空值勿覆盖。
                if (!string.IsNullOrEmpty(accountId))
                {
                    if (kind == PanKind.Aliyun && _settings.AliyunUserId != accountId)
                        _settings.AliyunUserId = accountId;
                    else if (kind == PanKind.Xunlei && _settings.XunleiWebSub != accountId)
                        _settings.XunleiWebSub = accountId;
                }

                string acctKey = provider.AccountName;
                if (string.IsNullOrEmpty(acctKey))
                {
                    if (!string.IsNullOrEmpty(accountId))
                    {
                        acctKey = _settings.Who + "-"
                            + accountId.Substring(0, Math.Min(8, accountId.Length));
                    }
                    else
                    {
                        string dev = AccountStore.ExtractDeviceIdForDisplay(credentialForArchive ?? "");
                        acctKey = string.IsNullOrEmpty(dev)
                            ? _settings.Who
                            : _settings.Who + "-" + dev.Substring(0, Math.Min(8, dev.Length));
                    }
                }

                // 🚨2026-11-22：CurrentAccountKey须等于档案key；旧写_settings.Who⇒列表高亮（Account.cs:752）与续期写档错位。
                if (string.IsNullOrEmpty(acctKey))
                    acctKey = _settings.Who;
                // 2026-12-13：昵称可空（迅雷AccountName恒空）⇒acctKey空跳过建档；兜底唯一标识，指纹查重收敛。
                if (string.IsNullOrEmpty(acctKey))
                {
                    acctKey = "acct-" + (int)kind + "-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                    LogDetail("账号标识为空，已用兜底标识建档: " + acctKey);
                }
                _settings.CurrentAccountKey = acctKey;
                SettingsStore.Save(_settings);
                LogDetail("[耗时] provider.写配置 " + swLogin.ElapsedMilliseconds + "ms");
                swLogin.Restart();

                if (!string.IsNullOrEmpty(acctKey))
                {
                    AccountStore.Save(acctKey, _settings.Who, credentialForArchive ?? "", (int)kind, accountId);
                    // 头像：/v2/user/get、/drive/v1/about。
                    AccountStore.UpdateAvatar((int)kind, acctKey, provider.AvatarUrl ?? "");
                    // 本次账号=本家主账号。
                    AccountStore.SetPrimary((int)kind, acctKey);
                }
                // 校验或已换refresh_token。
                PersistProviderToken();

                // 传kind：登录即kind家，勿用ActiveKind。
                UpdateAccountCard(_settings.Who, 0, 0, kind);
                LogDetail("[耗时] provider.刷账号卡(含四卡/状态行) " + swLogin.ElapsedMilliseconds + "ms");
                swLogin.Restart();
                Log("登录成功: " + _settings.Who + "（" + ActivePanDisplayName + "）");
                if (kind == PanKind.Aliyun && !string.IsNullOrEmpty(aliyunAt))
                    Log("提示：本次只拿到阿里的短期令牌（无 refresh_token），约两小时后失效，届时需重新登录。");
                // 设备会话失败则「我的网盘」无目录，须当场说明。
                var aliForNote = provider as AliyunClient;
                if (aliForNote != null && !string.IsNullOrEmpty(aliForNote.DeviceSessionNote))
                {
                    Log("阿里云盘设备会话未建立：" + aliForNote.DeviceSessionNote);
                    LogDetail("已登录（设备会话未建立，网盘列表可能打不开）");
                    // 2026-12-05：阿里登录设备达上限，改灵动岛提示去清。
                    bool deviceLimit = aliForNote.DeviceSessionNote.IndexOf("登录设备", StringComparison.Ordinal) >= 0
                        || aliForNote.DeviceSessionNote.IndexOf("result", StringComparison.OrdinalIgnoreCase) >= 0;
                    ShowIslandNotice(deviceLimit
                        ? "阿里登录设备已到上限，请清理后再登录使用"
                        : "阿里设备会话未建立，网盘列表可能打不开");
                }

                if (!ShareMode)
                {
                    ResetNav();
                    await LoadDirAsync("0");
                }

                await RefreshCapacityAsync();
                LogDetail("[耗时] provider.容量+目录 " + swLogin.ElapsedMilliseconds + "ms");
            }
            catch (Exception ex)
            {
                if (provider != null && !ReferenceEquals(provider, _panAccount.OwnProvider))
                {
                    try { provider.Dispose(); } catch { /* 登录整体失败时释放临时 provider（_panAccount.OwnProvider 另有归属），Dispose 失败不影响下面的 Log 与错误弹窗。 */ }
                }
                Log("登录出错: " + ex.Message);
                if (notifyFailure)
                {
                    AppDialog.Show(this,
                        PanUrlParser.DisplayNameOf(kind) + " 登录失败："
                        + ErrorText.Describe(ex) + "。",
                        "登录失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }


        /// <summary>
        /// 登录已失效的统一提示（心跳发现 / 手动刷新发现 都走这里）。
        /// 三件事一起做，缺一不可：
        ///   ① 账号卡变成"登录已过期"的红色状态（否则界面还显示着已登录，用户不知道）；
        ///   ② 弹一条托盘通知（用户可能正把窗口收在托盘里）；
        ///   ③ 写一行日志。
        /// 重新扫码登录成功后，`ApplyLoginAsync` 会把卡片恢复正常。
        /// </summary>
        private void ShowLoginExpired(string reason)
        {
            _panAccount.LoginExpired = true;
            try
            {
                // 侧栏账号卡已删，此处只刷「当前状态」为未登录；「已过期」归BuildPanStateRow。
                SyncLoginPageState(null, 0, 0);
            }
            catch
            {
                // LoginExpired已true；此处刷未登录；失败由SyncLoginPageState再读。
            }

            Log("登录已过期：" + (reason ?? "") + " 请到「登录」页重新扫码。");
            try
            {
                _tray?.ShowBalloon("登录已过期",
                    ActivePanDisplayName + " 登录状态已失效，请打开主窗口到「登录」页重新登录。");
            }
            catch
            {
                // 托盘气泡仅补充；失败有日志，主窗下次仍显过期。
            }
        }


        /// <summary>
        /// 定时刷容量（默认 5 分钟，与保活心跳同频）。
        /// 原来容量**只在启动那一次拉取**，所以下载完一批文件后卡片上的
        /// "已用 / 总量"还是启动时的数字（用户问「账号状态多久刷新一次」时发现的）。
        /// 这里补上定时刷新；隐藏到托盘时也照刷（一个很轻的接口）。
        /// </summary>
        private async void OnCapacityTick()
        {
            if (_panAccount.LoginExpired) return;
            try { await RefreshCapacityAsync(); } catch { /* RefreshCapacityAsync 自己吞掉全部异常并保留旧容量显示；async void 定时器这里只是双保险，不会让 UI 线程崩掉。 */ }
        }


        /// <summary>
        /// 当前登录账号的昵称（按网盘各自取）。
        /// <para>
        /// 🚨 不能直接用 <c>_settings.Who</c>：它是「最后登录的那个账号」的昵称，
        /// 四家网盘来回切换后它和 <c>_panAccount.ActiveKind</c> 不是一回事 ——
        /// 用户实测的「夸克网盘 + 迅雷用户」串位就是它造成的。
        /// </para>
        /// </summary>
        private string ActivePanNick()
        {
            string nick = PanLiveNick(_panAccount.ActiveKind);
            if (!string.IsNullOrEmpty(nick))
                return nick;
            return _settings.Who ?? "";
        }


        private async Task RefreshCapacityAsync()
        {
            // 2026-12-06：原仅OwnCapacityAsync()查激活家，余三家停留启动值；现四家并发刷。
            try
            {
                var kinds = new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                    PanKind.C139, PanKind.Ctfile, PanKind.Tianyi, PanKind.PikPak,
                };
                var tasks = new List<Task>();
                foreach (var kind in kinds)
                {
                    if (!PanSignedIn(kind) && !HasPanCredential(kind))
                        continue;
                    tasks.Add(FillPanCapacityAsync(kind));
                }
                await Task.WhenAll(tasks);

                // 登录页顶卡仅显当前账号容量。
                PanKind activeKind = _panAccount.ActiveKind;
                long total = PanTotalOf(activeKind);
                long used = PanUsedOf(activeKind);
                UpdateAccountCard(ActivePanNick(), total > 0 ? used : 0, total > 0 ? total : 0);
                RefreshPanStateList(force: true);
            }
            catch (Exception ex)
            {
                // 容量5分钟一查；失败保留上次「已用/总量」，记Detail。
                LogDetail("[账号] 容量刷新失败: " + ex.GetType().Name + " " + ex.Message);
            }
        }


        /// <summary>
        /// 账号状态的**唯一入口**：昵称与容量进「登录」页的「当前状态」卡。
        /// <para>
        /// 侧栏左下角那张账号卡已按用户要求删除（「软件左下角的账号卡不需要了」），
        /// 所以这里不再碰任何控件，只把状态转给 <see cref="SyncLoginPageState"/>。
        /// 方法名与签名保持不变 —— 它有 10 个调用点，改名只会制造无谓的改动面。
        /// </para>
        /// </summary>
        /// <param name="nick">昵称；null 或空表示未登录</param>
        /// <param name="used">已用容量（字节）</param>
        /// <param name="total">总容量（字节）；≤0 表示未知</param>
        /// <param name="kind">
        /// 这个昵称/容量属于哪家网盘。null = 当前账号那家。
        /// <para>
        /// 🚨 2026-11-02：必须支持显式指定，否则「登录阿里时顺手刷新夸克容量」
        /// 这类调用会把阿里的昵称写进夸克的槽位（见 SyncLoginPageState 的注释）。
        /// </para>
        /// </param>
        private void UpdateAccountCard(string nick, long used, long total, PanKind? kind = null)
        {
            SyncLoginPageState(nick, used, total, kind);
        }
    }
}
