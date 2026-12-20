// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// ---- 本文件是 MainWindow 的 partial 之一（代码规范化拆分，2026-10-24） ----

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
using GeZi.DownloadEngine.Storage;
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

        // ---------------- 自有网盘访问层（当前账号） ----------------

        /// <summary>列当前账号网盘的某个目录（全部条目，不分页）。</summary>
        private async Task<IReadOnlyList<QuarkFileEntry>> OwnListDirAsync(string fid)
        {
            if (OwnIsQuarkLike)
                return await _panAccount.Client.ListDirAsync(fid).ConfigureAwait(true);

            if (_panAccount.OwnProvider == null)
                throw new InvalidOperationException(ActivePanDisplayName + " 客户端未就绪，请重新登录。");
            return await _panAccount.OwnProvider.ListOwnDirAsync(fid).ConfigureAwait(true);
        }


        /// <summary>列当前账号网盘目录的**一页**。</summary>
        private async Task<QuarkClient.DirPage> OwnListDirPageAsync(string fid, int page)
        {
            if (OwnIsQuarkLike)
            {
                // 2026-11-01 修复「切换网盘后一直卡在正在加载」（用户实测截图）：
                var c = _panAccount.Client;
                if (c == null)
                {
                    LogDetail("目录加载被跳过：当前没有可用的网盘客户端（可能正在切换网盘）。");
                    return new QuarkClient.DirPage();
                }
                return await c.ListDirPageAsync(fid, page).ConfigureAwait(true);
            }

            var one = new QuarkClient.DirPage();
            if (page > 1)
                return one;
            var entries = await OwnListDirAsync(fid).ConfigureAwait(true);
            if (entries != null)
                one.Items.AddRange(entries);
            one.HasMore = false;
            return one;
        }


        // ---------------- 模式切换 ----------------

        private async void OnModeChanged(object sender, RoutedEventArgs e)
        {
            if (SharePanel == null)
                return;

            bool nowShare = ShareMode;

            // 2026-12-05 修「切网盘还没加载完就切回解析页，页面串掉」：
            _dirLoadToken++;

            // ⚠️ 这里原来有一个「当前账号能不能浏览自有网盘」的拦截弹窗

            SharePanel.Visibility = nowShare ? Visibility.Visible : Visibility.Collapsed;
            // 「我的网盘」专属的四家网盘切换条：分享模式下没有意义
            // （分享链接自己就带着网盘类型，不需要选）。
            if (DrivePanTabsHost != null)
                DrivePanTabsHost.Visibility = nowShare ? Visibility.Collapsed : Visibility.Visible;
            if (!nowShare)
                RefreshDrivePanTabs();

            // ① 先把**离开的那个模式**的导航状态存下来
            CaptureNav(nowShare ? _driveNav : _shareNav);

            // ② 再恢复**进入的那个模式**上次的状态。
            var snap = nowShare ? _shareNav : _driveNav;
            if (snap.Files.Count > 0)
            {
                ApplyNav(snap);
                LogDetail("已切回上次的目录" + (snap.PathList.Count > 0
                        ? "：" + string.Join(" / ", snap.PathList)
                        : "（根目录）"));
                return;
            }

            // ③ 没有快照（首次进入该模式）才走原来的流程
            ResetNav();
            if (!nowShare)
            {
                if (!IsLoggedInAny)
                {
                    // 2026-11-14：原来只往日志写一行「网盘模式需要先登录」，
                    RequireLogin("浏览我的网盘");
                    return;
                }
                await LoadDirAsync("0");
            }
        }


        /// <summary>把当前导航状态存进指定快照。</summary>
        private void CaptureNav(NavSnapshot into)
        {
            if (into == null) return;
            into.Files = _files.ToList();
            into.CurFid = _curFid;
            into.FidStack = _fidStack.ToList();   // Stack.ToList() = 栈顶在前（pop 顺序）
            into.PathList = _pathList.ToList();
            into.PwdId = _share.PwdId;
            into.Stoken = _share.Stoken;
            into.StartFid = _share.StartFid;
        }


        /// <summary>把快照还原成当前导航状态（含分享的 pwd_id / stoken）。</summary>
        private void ApplyNav(NavSnapshot s)
        {
            if (s == null) return;

            // 🚨 2026-11-07 修「我的网盘 → 分享链接」单向卡顿：
            var boundSrc = FileList != null ? FileList.ItemsSource : null;
            try { if (FileList != null) FileList.ItemsSource = null; } catch { /* 解绑 ItemsSource 只是为了一次性填满减少重排；失败时仍在原绑定上逐条 Add，只是退回旧的慢路径，快照内容一条不少。 */ }

            _files.Clear();
            foreach (var f in s.Files) _files.Add(f);

            try { if (FileList != null) FileList.ItemsSource = boundSrc ?? _files; } catch { /* ItemsSource 赋值只是换引用、不会因集合内容抛；万一失败，_files 数据完好，下一次 ApplyNav 会用 _files 重新绑定。 */ }

            _curFid = s.CurFid ?? "0";

            _fidStack.Clear();
            // Stack.ToList() 是"栈顶在前"，还原时要倒着 push 回去才等价
            for (int i = s.FidStack.Count - 1; i >= 0; i--)
                _fidStack.Push(s.FidStack[i]);

            _pathList.Clear();
            _pathList.AddRange(s.PathList);

            _share.PwdId = s.PwdId;
            _share.Stoken = s.Stoken;
            _share.StartFid = string.IsNullOrEmpty(s.StartFid) ? "0" : s.StartFid;

            // 🚨 2026-10-25 修「解析完分享再切到我的网盘，分享里的文件会显示在我的网盘里」：
            _curDir = new DirCacheEntry
            {
                Items = new List<ShareFileItem>(s.Files),
                RevealCount = s.Files.Count,
                HasMore = false,
                NextPage = 2
            };
            // 上一轮没算完的目录大小属于别的目录，作废重来
            ResetDirSizeScan();
            UpdateDirMoreHint();

            UpdatePathText();
            UpdateEmptyStates();
        }


        private void ResetNav()
        {
            _files.Clear();
            _fidStack.Clear();
            _pathList.Clear();
            _curFid = "0";
            UpdatePathText();
        }




        /// <summary>「解析」是否正在跑。 🚨 为什么需要它：BeginBusy 那道闸门原本写在方法**中段** （副作用之后），而副作用包括 ① 把 _share.Kind 改成这次的网盘； ② _share.Provider.Disp…</summary>
        private bool _parseInFlight;

        private async void OnParseClick(object sender, RoutedEventArgs e)
        {
            if (_parseInFlight)
            {
                Log("正在解析，请稍候…");
                return;
            }

            _parseInFlight = true;
            try
            {
                await ParseShareCoreAsync().ConfigureAwait(true);
            }
            finally
            {
                _parseInFlight = false;
            }
        }

        /// <summary>解析分享的实际流程（闸门已在 里）。</summary>
        /// <param name="alreadyBusy">调用方已经把这个按钮切成忙态时传 true（口令解析那条路会先 busy 再回头调这里）， 这样按钮不会因为"重复 BeginBusy"被拒而白跑一次。</param>
        private async Task ParseShareCoreAsync(bool alreadyBusy = false)
        {
            string url = LinkBox.Text.Trim();
            if (string.IsNullOrEmpty(url))
            {
                Log("请先粘贴分享链接");
                NoticeParse("请输入分享链接或口令");
                return;
            }

            // 🚨 解析分享必须处于「分享链接」模式。
            // 也就是在「我的网盘」标签下点解析会去列**自己网盘**的目录 —— 四家全会失败
            if (ShareModeRadio != null && ShareModeRadio.IsChecked != true)
                ShareModeRadio.IsChecked = true;

            // 🚨 UC 必须跟夸克走同一条链路（2026-10-25 修）：
            var otherPan = PanUrlParser.Parse(url);
            if (otherPan != null
                && otherPan.Kind != PanKind.Quark
                && otherPan.Kind != PanKind.Uc)
            {
                await ParseOtherPanAsync(otherPan, alreadyBusy).ConfigureAwait(true);
                return;
            }

            // UC 走夸克链路时，只是把「用哪份 Cookie、打哪个域」换成 UC 的。
            var parseKind = otherPan != null ? otherPan.Kind : PanKind.Quark;
            _share.Kind = parseKind;
            _share.ShareRef = null;
            if (_share.Provider != null)
            {
                try { _share.Provider.Dispose(); } catch { /* 换分享前释放旧的 _share.Provider；Dispose 失败不影响随后置 null 和新分享解析，旧 provider 不再被引用。 */ }
                _share.Provider = null;
            }

            var info = ShareUrlParser.Parse(url);
            if (info.IsKouling)
            {
                // 夸克口令（形如 /~469d3M9zTu~:/）不是分享链接，但**可以**通过口令解析服务
                Log("识别到夸克口令（/~" + info.Kouling + "~:/），正在换成分享链接…");
                await ParseShareCommandAsync(url).ConfigureAwait(true);
                return;
            }
            if (string.IsNullOrEmpty(info.PwdId))
            {
                // 既不是四家网盘的链接，也没有 /s/xxx 形态的分享 ID。
                Log("没能从输入里认出分享 ID，按口令处理。");
                await ParseShareCommandAsync(url).ConfigureAwait(true);
                return;
            }
            string passcode = string.IsNullOrEmpty(PassBox.Text.Trim()) ? info.Passcode : PassBox.Text.Trim();
            // 整段分享文案里自带提取码时，把它回填到输入框 —— 让用户看得见"用了什么码"，
            // 否则解析失败时完全不知道是码错了还是别的原因。
            if (!string.IsNullOrEmpty(info.Passcode) && PassBox.Text.Trim() != info.Passcode)
                PassBox.Text = info.Passcode;
            _share.PwdId = info.PwdId;
            // 🚨 2026-11-03：记下**原始分享链接**（续传的百分百兜底）。
            _share.ShareUrl = LinkBox != null ? LinkBox.Text.Trim() : null;
            // 提取码留下字段副本：下载器回调（线程池线程）不能读 PassBox，
            // 而自动重解析分享（换新 stoken）必须带上它。
            _share.Passcode = passcode;
            _linkCache.Clear();   // 换分享后旧 fid 的直链不再适用
            // 目录缓存与大小缓存同理：fid 是分享内的编号，换了分享再留着会张冠李戴。
            _dirCache.Clear();
            _dirSizeCache.Clear();

            // ⚠️ 这里**绝不能**动 _panAccount.Client —— 那是"当前登录账号"的客户端（账号卡片、
            // 迅雷 时一解析夸克分享，当前账号就被顶掉，于是用户以为"必须提前切账号"。
            if (_share.Client != null)
            {
                try { _share.Client.Dispose(); } catch { /* _share.Client 马上被替换或重建；Dispose 失败只会留下无引用客户端，不影响当前 _panAccount.Client（登录账号）。 */ }
                _share.Client = null;
            }
            if (_panAccount.Client == null || _panAccount.Client.Kind != parseKind)
            {
                // 当前账号不是这家（或还没登录）→ 单独建一个只用这家 Cookie 的客户端。
                // UC 用 UcCookie，夸克用 Cookie —— 两者是不同的值、不同的域，绝不能混用。
                string shareCookie = parseKind == PanKind.Uc
                    ? (_settings.UcCookie ?? "")
                    : (_settings.Cookie ?? "");
                _share.Client = new QuarkClient(shareCookie, parseKind);
            }

            // 解析要发两次网络请求（换 stoken + 拉目录），期间必须让用户看到"在忙"
            long t0 = BusyClock();
            // ⚠️ alreadyBusy=true 时**不能**再 BeginBusy —— BeginBusy 见到按钮已在忙态
            bool ownsBusy = !alreadyBusy;
            if (ownsBusy && !BeginBusy(ParseBtn, "解析中")) return;
            SetBusy(true);
            try
            {
                _share.Stoken = await ShareClient.GetStokenAsync(info.PwdId, passcode);
                if (string.IsNullOrEmpty(_share.Stoken))
                {
                    Log("获取分享凭证失败（可能需登录或提取码错误）");
                    // 链接/口令解析不出来，界面上一律给这一句 —— 不再让用户面对
                    // 「到底是链接坏了、码错了，还是没登录」这种分不清的情况。
                    NoticeParse("链接已失效或网络故障");
                    NoticeNeedLogin("获取分享凭证失败，可能需要登录或提取码不对", false);
                    NotifyIfHidden("自动解析失败",
                        "获取分享凭证失败，可能需要登录，或分享提取码不正确。");
                    return;
                }
                ResetNav();
                _curFid = info.StartFid;
                _share.StartFid = string.IsNullOrEmpty(info.StartFid) ? "0" : info.StartFid;
                await LoadDirAsync(_curFid);
                Log("解析成功。双击文件夹进入子目录；选中文件后点「下载选中」即可下载"
                    + "（多选用 Shift / Ctrl+点击，或右键该行）。");
                // 记入解析历史（原文案是「单击进入」，我们保留双击版）
                RecordShareHistory(info.PwdId, passcode, info.StartFid);
                // 从收藏夹点进来的（收藏的是分享里的某个文件）→ 进目录后自动定位到那个文件
                TryDrillToFavoriteTarget();
                if (_files.Count == 0)
                {
                    // 分享能打开、但当前目录一个文件都没有 —— 用户看到的还是"没东西"。
                    // 提示要区分两种情况：目录真的是空的 vs 链接其实已经失效。
                    NoticeParse("链接已失效或网络故障");
                }
                else
                {
                    NoticeParse("解析成功，共 " + _files.Count + " 个文件");
                }
                NotifyIfHidden("已解析剪贴板里的分享链接",
                    _files.Count > 0
                        ? "共 " + _files.Count + " 个文件。双击托盘图标打开窗口即可下载。"
                        : "该分享的当前目录是空的（文件可能在子目录里）。双击托盘图标打开窗口查看。");
            }
            catch (PasscodeRequiredException pex)
            {
                // 需要提取码是正常业务分支，不是故障 —— 别再让用户对着
                // 「解析失败」反复重试同一个链接。直接把光标放到提取码框。
                string title = string.IsNullOrEmpty(pex.ShareTitle) ? "" : "：" + pex.ShareTitle;
                Log("该分享需要提取码" + title + "，请在提取码框填写后重试");
                NoticeParse("该分享需要提取码，请在提取码框填写后重试");
                if (PassBox != null)
                {
                    try { PassBox.Focus(); } catch { /* 提取码框已经加载出来，Focus 只影响光标位置；聚焦失败时用户点一下输入框即可，需要提取码的业务分支已正常提示。 */ }
                }
            }
            catch (Exception ex)
            {
                Log("解析失败: " + ex.Message);
                NoticeParse("链接已失效或网络故障");
                NotifyIfHidden("自动解析失败", ex.Message);
            }
            finally
            {
                SetBusy(false);
                // 只还原"自己开的"忙态：alreadyBusy 时按钮是外层（口令解析那条路）开的，
                // 由外层 EndBusyAsync 还原，否则会把外层的转圈提前撤掉。
                if (ownsBusy)
                    await EndBusyAsync(ParseBtn, t0);
            }
        }


        /// <summary>解析非夸克网盘（UC / 阿里 / 迅雷）的分享。</summary>
        /// <param name="alreadyBusy">调用方已经把这个按钮切成忙态时传 true（口令解析那条路会先 busy 再回头调这里）， 否则 会因"已在忙 → 拒绝重入"直接返回，等于什么都没干。</param>
        private async Task ParseOtherPanAsync(PanShareRef shareRef, bool alreadyBusy = false)
        {
            string panName = PanUrlParser.DisplayNameOf(shareRef.Kind);

            // ① 拿凭证建客户端
            IPanProvider provider;
            try
            {
                provider = CreateProviderFor(shareRef.Kind);
            }
            catch (Exception ex)
            {
                Log(panName + "客户端创建失败: " + ex.Message);
                return;
            }

            if (!provider.IsLoggedIn)
            {
                // （注意：持有短期 access_token 的情况 IsLoggedIn 已为 true，
                if (shareRef.Kind == PanKind.Aliyun)
                {
                    provider.Dispose();
                    TryAutoRenewAliyunCredential("解析时缺少可用令牌");
                    Log("阿里云盘令牌已过期，正在后台自动续期；完成后请再点一次「解析」。");
                    return;
                }

                string hint = PanProviderRegistry.CredentialHint(shareRef.Kind);
                Log(panName + "尚未配置登录凭证（需要：" + hint + "）。");
                NoticeNeedLogin("还没登录" + panName + "，已切到登录页");
                provider.Dispose();
                return;
            }

            // ② 切到多网盘态，清掉上一个分享的所有缓存
            _share.Provider?.Dispose();
            _share.Provider = provider;
            _share.Kind = shareRef.Kind;
            _share.ShareRef = shareRef;

            // 🚨 2026-11-15：多网盘链路（UC / 阿里 / 迅雷）以前**只认链接里自带的提取码**，
            string typedPasscode = (PassBox != null ? PassBox.Text : "").Trim();
            if (!string.IsNullOrEmpty(typedPasscode))
                shareRef.Passcode = typedPasscode;
            else if (!string.IsNullOrEmpty(shareRef.Passcode) && PassBox != null)
                PassBox.Text = shareRef.Passcode;   // 链接里带码就回填到框里，让用户看得见

            _share.Passcode = shareRef.Passcode ?? "";

            // 2026-11-02：把分享 ID 同步写进 _share.PwdId。
            _share.PwdId = shareRef.ShareId ?? "";
            // 🚨 2026-11-03：同样记下原始链接（续传兜底）。
            _share.ShareUrl = LinkBox != null ? LinkBox.Text.Trim() : null;
            _share.Stoken = "";   // 阿里/迅雷不走 stoken 那套（provider 内部自己处理）
            _linkCache.Clear();
            _dirCache.Clear();
            _dirSizeCache.Clear();

            long t0 = BusyClock();
            // ⚠️ 口令解析那条路进来时按钮已经是忙态（alreadyBusy），再 BeginBusy 会
            //    被"已在忙 → 拒绝重入"挡掉，这里就等于什么都没干就返回了。
            bool ownsBusy = !alreadyBusy;
            if (ownsBusy && !BeginBusy(ParseBtn, "解析中")) return;
            SetBusy(true);
            try
            {
                ResetNav();
                // 根目录 ID 各网盘不一样，不能一律用 "0"：
                _curFid = RootShareFidOf(shareRef.Kind, shareRef.StartFid);
                _share.StartFid = _curFid;
                await LoadDirAsync(_curFid);
                // 🚨 别对阿里/迅雷说「免转存」—— 它们必须转存才能取直链（用户已明确指出这句误导）。
                bool canFree = LinkRoutePolicy.SupportsNoSaveDirectLink(shareRef.Kind);
                Log("解析成功（" + panName + (canFree ? "，支持免转存" : "，下载时自动转存")
                    + "）。双击文件夹进入子目录；选中文件后点「下载选中」即可下载。");
                // 2026-12-05 用户报「解析历史根本不记录新链接」：真因是这条
                RecordShareHistory(shareRef.ShareId,
                    _share.Passcode,
                    string.IsNullOrEmpty(shareRef.StartFid) ? "0" : shareRef.StartFid);
                // 从收藏夹点进来的（收藏的是分享里的某个文件）→ 进目录后自动定位到那个文件
                TryDrillToFavoriteTarget();
                if (_files.Count == 0)
                    NoticeParse("链接已失效或网络故障");
                else
                    NoticeParse("解析成功，共 " + _files.Count + " 个文件");
                NotifyIfHidden("已解析 " + panName + " 分享",
                    _files.Count > 0
                        ? "共 " + _files.Count + " 个文件。双击托盘图标打开窗口即可下载。"
                        : "该分享的当前目录是空的（文件可能在子目录里）。");
            }
            catch (Exception ex)
            {
                Log(panName + "解析失败: " + ex.Message);
                NoticeParse("链接已失效或网络故障");
                NotifyIfHidden(panName + "解析失败", ex.Message);

                // 解析失败最常见的原因就是令牌过期（服务端 401 / token invalid）。
                if (shareRef.Kind == PanKind.Aliyun)
                    TryAutoRenewAliyunCredential("解析失败：" + ex.Message);
            }
            finally
            {
                SetBusy(false);
                // 只还原"自己开的"忙态：alreadyBusy 时按钮是外层（口令解析那条路）开的。
                if (ownsBusy)
                    await EndBusyAsync(ParseBtn, t0);
            }
        }


        /// <summary>分享浏览的「根目录 ID」。</summary>
        private static string RootShareFidOf(PanKind kind, string startFid)
        {
            // 子目录 fid 只对夸克/UC 有意义；其它两家即便抓到了也不该用。
            if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                return string.IsNullOrEmpty(startFid) ? "0" : startFid;

            switch (kind)
            {
                case PanKind.Aliyun: return "root";
                case PanKind.Xunlei: return "";
                default: return "0";
            }
        }


        /// <summary>从一段文本里找出**夸克网盘**的分享链接；找不到返回 null。</summary>
        private static string FindQuarkShareUrl(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            if (text.Length > MaxClipboardScanChars) return null;

            foreach (Match m in ClipboardUrlRx.Matches(text))
            {
                string u = m.Value;
                if (u.IndexOf("/s/", StringComparison.OrdinalIgnoreCase) < 0) continue;

                // URL 后面常紧跟从句标点或中文标点（"…/s/abc。以下略"、"（…/s/abc）"），
                int cut = 0;
                while (cut < u.Length && IsUrlChar(u[cut])) cut++;
                u = u.Substring(0, cut).TrimEnd('.', ',', ';', '!', '?');

                if (!IsQuarkHost(u)) continue;
                return u;
            }
            return null;
        }


        // ---------------- 目录浏览（分享/网盘统一） ----------------

        /// <summary>进入文件夹（**双击**文件夹行触发，见 ）。</summary>
        private async void EnterFolder(ShareFileItem dir)
        {
            // 目录正在加载时不响应：列表要等网络返回才刷新，这段窗口里**旧行还能点**。
            if (_loadingDir) return;

            _fidStack.Push(_curFid);
            _curFid = dir.Fid;
            _pathList.Add(dir.Name);
            UpdatePathText();
            await LoadDirAsync(dir.Fid);
        }


        /// <summary>双击文件夹进入子目录。 🚨 这是**原版行为**：第三方分支 v2.4 把它改成了「单击直接进入」 并删掉了本处理器，我们**不采纳**那个改动 —— 单击保持"选中"，双击才进目录。</summary>
        private async void OnFileListDoubleClick(object sender, MouseButtonEventArgs e)
        {
            var item = FileList.SelectedItem as ShareFileItem;
            if (item == null || !item.IsDir)
                return;
            EnterFolder(item);
        }


        /// <summary>缓存键。**必须带上模式**：分享的根 fid 和自己网盘的根 fid 都是 "0"， 不带前缀两个模式会串台（切过去会看到另一个模式的目录）。</summary>
        private string DirCacheKey(string fid)
        {
            return (ShareMode ? "s:" : "d:" + DirCacheAccountTag + ":") + (fid ?? "");
        }


        /// <summary>把一份目录内容铺到界面上：清列表 → 露第一批 → 重起大小求和。</summary>
        private void ApplyDirView(DirCacheEntry entry)
        {
            _curDir = entry;

            // 换目录时清掉上一次的筛选词，避免用户以为"新目录是空的"
            if (!string.IsNullOrEmpty(_fileFilter))
            {
                _fileFilter = "";
                try { FileFilterBox.Text = ""; } catch { /* _fileFilter 已在上一行清空，过滤结果不再包含旧词；这里只是把筛选框的显示文字清掉，失败时框里留着旧词但列表已按空筛选铺开。 */ }
            }

            _files.Clear();
            entry.RevealCount = 0;
            ResetDirSizeScan();     // 换目录了：上一轮没算完的不再算
            RevealNextBatch();
            UpdateDirMoreHint();
        }


        /// <summary>文件列表滚动：快到底部就继续加载。</summary>
        private void OnFileListScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            try
            {
                var sv = e.OriginalSource as ScrollViewer;
                if (sv == null) return;
                if (e.VerticalChange < 0) return;
                // 距底部还剩不到一屏就不算"到底"：一屏的高度 ≈ 视口高度，够宽松了
                if (sv.ScrollableHeight - sv.VerticalOffset > sv.ViewportHeight) return;
                LoadMoreItems();
            }
            catch
            {
                // 滚动加载只是增量优化：失败时已露出的条目仍在，用户再滚一下就会重新触发，目录数据与 _curDir 不受影响。
            }
        }


        /// <param name="forceRefresh">true = **跳过目录缓存**，强制向网盘重新请求。</param>
        private async Task LoadDirAsync(string fid, bool forceRefresh = false)
        {
            SetBusy(true);
            // 置位加载态并立刻刷新一次 —— 让"正在加载…"在请求发出前
            // 就出现，而不是等 SetBusy 的按钮禁用生效后才补上（会闪一下空状态）。
            _loadingDir = true;
            UpdateEmptyStates();
            int token = ++_dirLoadToken;
            try
            {
                // ⚠️ 但 forceRefresh=true 时必须跳过 —— 见方法参数的说明。
                DirCacheEntry hit;
                if (!forceRefresh && _dirCache.TryGetValue(DirCacheKey(fid), out hit))
                {
                    ApplyDirView(hit);
                    LogDetail("目录来自缓存: 共 " + hit.Items.Count + " 项（未重新请求）");
                    return;
                }

                // ② 只取第一页就先显示，剩下的等滚到底部再取
                var page = await FetchDirPageAsync(fid, 1);
                if (token != _dirLoadToken) return;   // 期间又切了目录 → 这份结果作废

                var entry = new DirCacheEntry
                {
                    Items = SortDirEntries(page.Items),
                    NextPage = 2,
                    HasMore = page.HasMore,
                };
                _dirCache[DirCacheKey(fid)] = entry;
                ApplyDirView(entry);
                LogDetail("目录加载完成: 本页 " + entry.Items.Count + " 项"
                    + (entry.HasMore ? "，下面还有（往下滑继续加载）" : ""));
            }
            catch (Exception ex)
            {
                // 2026-11-01：失败时不能只写日志 —— 用户看到的是目录区无限转圈，
                Log("加载目录失败: " + ex.Message);
                try
                {
                    _files.Clear();
                    if (FileEmptyText != null)
                        FileEmptyText.Text = "目录加载失败：" + ErrorText.Describe(ex) + "，可以点右上角「刷新」重试。";
                }
                catch
                {
                    // 真正的失败原因已经通过 Log 记录；这里只是把原因写进空状态区，写不进去也不影响 finally 里的 _loadingDir=false 与 SetBusy(false)。
                }
            }
            finally
            {
                _loadingDir = false;
                SetBusy(false);
                // _files.CollectionChanged 在清空/填充时已经触发过 UpdateEmptyStates，
                // 但"加载失败且一条都没有"这条路径不会动集合 —— 补一次保证加载态收掉。
                UpdateEmptyStates();
            }
        }


        // ---------------- 文件夹大小（后台递归求和） ----------------

        /// <summary>已算出的目录大小缓存（缓存键 → 字节数）。</summary>
        private readonly Dictionary<string, long> _dirSizeCache = new Dictionary<string, long>();


        /// <summary>大小缓存的键：与目录缓存同理，带模式前缀 + 账号指纹，免得两个模式/两个账号串台。</summary>
        private string DirSizeKey(string fid)
        {
            // 分享模式还要带上 pwdId：不同分享的 fid 空间是**各自独立**的，
            // 同一个 fid 在两个分享里可能是完全不同的两个目录。
            return (ShareMode ? "s:" + (_share.PwdId ?? "") + ":" : "d:" + DirCacheAccountTag + ":")
                 + (fid ?? "");
        }


        /// <summary>当前账号的缓存指纹（形如 0x1a2b3c4d：网盘序号 + 凭证的 FNV-1a 哈希）。</summary>
        private string DirCacheAccountTag
        {
            get
            {
                if (_dirCacheAccountTag != null)
                    return _dirCacheAccountTag;

                string cred = "";
                if (IsLoggedInAny && _settings != null)
                {
                    switch (_panAccount.ActiveKind)
                    {
                        case PanKind.Uc: cred = _settings.UcCookie ?? ""; break;
                        case PanKind.Aliyun:
                            cred = !string.IsNullOrEmpty(_settings.AliyunRefreshToken)
                                ? _settings.AliyunRefreshToken
                                : (_settings.AliyunAccessToken ?? "");
                            break;
                        case PanKind.Xunlei: cred = _settings.XunleiPanToken ?? ""; break;
                        default: cred = _settings.Cookie ?? ""; break;
                    }
                }

                // FNV-1a 32 位：够区分账号，且不可能从中还原出凭证。
                uint h = 2166136261;
                for (int i = 0; i < cred.Length; i++)
                {
                    h ^= cred[i];
                    h *= 16777619;
                }
                _dirCacheAccountTag = ((int)_panAccount.ActiveKind).ToString() + "x" + h.ToString("x8");
                return _dirCacheAccountTag;
            }
        }

        private string _dirCacheAccountTag;


        private async Task DrainDirSizeQueueAsync(CancellationToken ct, DirSizeScanContext ctx)
        {
            try
            {
                while (!ct.IsCancellationRequested && _dirSizeQueue.Count > 0)
                {
                    // 🚨 模式/账号/分享已经换了 → 整轮作废。
                    // 绝不能用**新网盘的客户端**去请求**旧网盘的 fid**：
                    if (!IsDirSizeContextCurrent(ctx))
                        return;

                    var d = _dirSizeQueue[0];
                    _dirSizeQueue.RemoveAt(0);
                    if (d == null || string.IsNullOrEmpty(d.Fid)) continue;

                    // 预算用完 → 标成"算不了"（显示「—」）。⚠️ 不能落 0：
                    // 几千个目录时预算必然用完，落 0 会让一大片文件夹看起来是空的。
                    if (_dirSizeBudget <= 0)
                    {
                        d.DirSizeFailed = true;
                        continue;
                    }
                    try
                    {
                        long total = await SumDirAsync(d.Fid, ct, () => _dirSizeBudget-- > 0, ctx);
                        if (ct.IsCancellationRequested) return;
                        if (!IsDirSizeContextCurrent(ctx)) return;
                        _dirSizeCache[DirSizeKey(d.Fid)] = total;
                        d.DirSize = total;
                    }
                    catch (OperationCanceledException)
                    {
                        // 换目录/换网盘导致的取消：不是失败，不标红
                        return;
                    }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested) return;
                        if (!IsDirSizeContextCurrent(ctx)) return;
                        d.DirSizeFailed = true;
                        LogDetail("计算文件夹大小失败（" + d.Name + "）：" + ex.Message);
                    }
                }
            }
            finally
            {
                // 只有自己这一代才能放掉「正在跑」标记：
                // 否则旧循环退出时会把新一轮的标记清掉 → 两个循环同时跑。
                if (ctx != null && ctx.Gen == _dirSizeGen)
                    _dirSizeRunning = false;
            }
        }


        private async void OnRefresh(object sender, RoutedEventArgs e)
        {
            // 刷新要重新拉一次目录（网络）→ 按钮就地变成"刷新中…"
            long t0 = BusyClock();
            if (!BeginBusy(DriveRefreshBtn, "刷新中")) return;
            try
            {
                // 「刷新」的语义就是要**绕过缓存**重新取一次
                _dirCache.Remove(DirCacheKey(_curFid));
                await LoadDirAsync(_curFid);
            }
            finally
            {
                await EndBusyAsync(DriveRefreshBtn, t0);
            }
        }


        private async void OnUp(object sender, RoutedEventArgs e)
        {
            if (_fidStack.Count == 0)
            {
                LogDetail("已在根目录");
                return;
            }
            // ⚠️ 重入检查必须放在**改导航状态之前**：否则连点时会把栈 pop 两次却不加载
            long t0 = BusyClock();
            if (!BeginBusy(DriveUpBtn, "返回中")) return;
            try
            {
                _curFid = _fidStack.Pop();
                if (_pathList.Count > 0)
                    _pathList.RemoveAt(_pathList.Count - 1);
                UpdatePathText();
                await LoadDirAsync(_curFid);
            }
            finally
            {
                await EndBusyAsync(DriveUpBtn, t0);
            }
        }


        // 第三方分支 v2.4 曾删掉「双击进入」处理器、改成单击直接进入；
        // 我们**不采纳**那个改动 —— OnFileListDoubleClick 已恢复（见上方），单击只做选中。

        /// <summary>右键按下时把光标下的行选中（若该行还没被选中）， 这样「下载选中/导出直链」对准的是用户真正点的文件， 且保留已有的多选（右键点在已选中的行上时不破坏多选）。</summary>
        private void OnFileListRightClick(object sender, MouseButtonEventArgs e)
        {
            var el = e.OriginalSource as System.Windows.DependencyObject;
            while (el != null && !(el is System.Windows.Controls.ListBoxItem))
                el = System.Windows.Media.VisualTreeHelper.GetParent(el);
            var lbi = el as System.Windows.Controls.ListBoxItem;
            if (lbi != null && !lbi.IsSelected)
            {
                FileList.SelectedItems.Clear();
                lbi.IsSelected = true;
            }

            // ⚠️ 「免转存下载」的可见性**不在这里设** —— 见 OnFileContextMenuOpened。
            //    这里只负责"右键时把该行选中"（多选时保留已选）。
        }


        /// <summary>文件列表右键菜单**即将显示**时，按当前模式/网盘决定「免转存下载」是否出现。</summary>
        private void OnFileContextMenuOpened(object sender, RoutedEventArgs e)
        {
            // 「免转存下载」只在分享模式、且不是阿里/迅雷（它们必须转存）时有意义。
            if (NoSaveDownloadMenuItem != null)
            {
                NoSaveDownloadMenuItem.Visibility =
                    ShareMode && !UsesProvider ? Visibility.Visible : Visibility.Collapsed;
            }

            // 🚨 2026-11-03：新增「删除文件」的可见性。
            bool canDelete = !ShareMode
                && FileList != null
                && FileList.SelectedItems != null
                && FileList.SelectedItems.Count > 0;
            if (DeleteFileMenuItem != null)
                DeleteFileMenuItem.Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed;
            if (DeleteFileSeparator != null)
                DeleteFileSeparator.Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed;

            // 🚨 2026-11-15 新增「收藏文件」：
            bool canFavoriteFile = ShareMode
                && FileList != null
                && FileList.SelectedItems != null
                && FileList.SelectedItems.Count > 0;
            if (FavoriteFileMenuItem != null)
                FavoriteFileMenuItem.Visibility = canFavoriteFile ? Visibility.Visible : Visibility.Collapsed;

            // 🚨 2026-11-02 空菜单兜底（用户报「右键只剩一个白点」）：
            var cm = sender as System.Windows.Controls.ContextMenu;
            if (cm == null) return;

            bool anyVisible = false;
            foreach (var item in cm.Items)
            {
                var mi = item as System.Windows.Controls.MenuItem;
                if (mi != null && mi.Visibility == Visibility.Visible)
                {
                    anyVisible = true;
                    break;
                }
                // 非 MenuItem（如 Separator）也算内容，但这里菜单里只有 MenuItem
            }

            if (!anyVisible)
            {
                // 必须异步关：Opened 事件里直接 IsOpen=false 会被 WPF 重新打开。
                e.Handled = true;
                // 🚨 2026-12-05：原来写反了 —— BeginInvoke(delegate, args) 这个重载会把
                cm.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        // 菜单已关不掉不影响后续：右键菜单已收起，IsOpen 失败只留一个不可见菜单，下次打开会重算
                        try { cm.IsOpen = false; } catch { }   // 菜单已关，关不掉不影响后续
                    }));
            }
        }


        private void OnFileListSelectAll(object sender, RoutedEventArgs e)
        {
            FileList.SelectAll();
        }


        // 原「创建分享链接」入口（右键菜单项 + OnCreateShareSelected）

        /// <summary>「删除网盘文件」：把选中的文件/文件夹从**夸克网盘**删除（进回收站后再清空）。</summary>
        /// <summary>右键菜单「删除文件」的入口。</summary>
        private void OnDeleteSelectedFiles(object sender, RoutedEventArgs e)
        {
            OnDeleteCloudSelected(sender, e);
        }


        private async void OnDeleteCloudSelected(object sender, RoutedEventArgs e)
        {
            if (!IsLoggedInAny) { RequireLogin("删除网盘文件"); return; }
            if (ShareMode) { Log("「删除网盘文件」只在「我的网盘」模式下可用（分享里的文件属于分享者）"); return; }

            var selected = FileList.SelectedItems.Cast<ShareFileItem>().ToList();
            if (selected.Count == 0) { Log("没有选中任何文件"); return; }

            // 2026-12-04（审计）：这句「会一并清空回收站」只对夸克/UC 成立。
            string purgeTip = OwnIsQuarkLike
                ? "删除后会一并清空回收站，无法恢复。"
                : "删除后文件会移入网盘「回收站」，空间不会立刻释放；要到网盘网页版清空回收站才算彻底删除。";
            var ans = AppDialog.Show(this,
                string.Format("确定从网盘删除选中的 {0} 项吗？\n\n{1}", selected.Count, purgeTip),
                "删除网盘文件", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (ans != MessageBoxResult.Yes) return;

            var fids = selected.Select(f => f.Fid).Where(f => !string.IsNullOrEmpty(f)).ToList();
            if (fids.Count == 0) return;

            // 🚨🚨 2026-11-04 修「阿里/迅雷不能删除」：
            SetBusy(true);
            try
            {
                LogDetail("正在删除网盘文件 " + fids.Count + " 项…");

                if (OwnIsQuarkLike)
                {
                    // 夸克 / UC：走当前登录账号的 QuarkClient（带 keepalive，令牌最新）
                    await _panAccount.Client.DeleteAsync(fids);
                    // 清空回收站是"锦上添花"：失败不影响删除本身（文件已进回收站），
                    // 但**不能完全静默** —— 否则用户看到"删了但空间没释放"却查不到原因。
                    try { await _panAccount.Client.PurgeRecycleAsync(fids); }
                    catch (Exception pex) { LogDetail("清空回收站没成功（文件已在回收站里，不影响删除）: " + pex.Message); }
                }
                else
                {
                    // 阿里 / 迅雷：走 provider 的 DeleteFilesAsync
                    var provider = _panAccount.OwnProvider ?? CreateProviderFor(_panAccount.ActiveKind);
                    if (provider == null)
                        throw new InvalidOperationException("这家网盘的客户端未就绪，请重新登录后再试。");
                    await provider.DeleteFilesAsync(fids);
                }

                Log("已从网盘删除 " + fids.Count + " 项。");
                // 🚨 必须 forceRefresh —— 否则读到删除前的缓存，文件看起来还在。
                await LoadDirAsync(_curFid, forceRefresh: true);
                // 🚨🚨 2026-11-14 回读校验：删除"成功"不等于"列表里真的没了"。
                var stillThere = new List<string>();
                try
                {
                    if (_curDir != null && _curDir.Items != null)
                    {
                        var want = new HashSet<string>(fids, StringComparer.Ordinal);
                        foreach (var it in _curDir.Items)
                            if (it != null && !string.IsNullOrEmpty(it.Fid) && want.Contains(it.Fid))
                                stillThere.Add(it.Name);
                    }
                }
                catch
                {
                    // 回读校验只是提示「删了还在」的附加检查；读不到 _curDir 就当没有残留，删除本身已被网盘受理，用户可点刷新确认。
                }
                if (stillThere.Count > 0)
                {
                    Log("删除已提交，但列表里仍显示 " + stillThere.Count + " 项："
                        + string.Join("、", stillThere.Take(5)));
                    AppDialog.Show(this,
                        "网盘已受理删除，但列表里还有 " + stillThere.Count + " 项没消失：\n\n"
                        + string.Join("、", stillThere.Take(5))
                        + (stillThere.Count > 5 ? " 等" : "") + "\n\n"
                        + "这些文件多半只是进了网盘的「回收站」，并没有真正删除，"
                        + "所以还会显示、也取不到直链。可以到网盘网页版清空回收站，"
                        + "或者稍后点「刷新」再看一次。",
                        "删除未完全生效", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                // 删文件会改变已用空间 —— 顺手把账号卡的容量也刷一下（用户要求）
                await RefreshCapacityAsync();
            }
            catch (Exception ex)
            {
                Log("删除网盘文件失败: " + ex.Message);
                // 用户主动发起的删除，失败必须看得见（不能只写日志）
                AppDialog.Show(this,
                    "删除没能完成：" + ex.Message + "\n\n"
                    + "已删掉的部分不会恢复。可以刷新列表看看实际结果，或稍后重试。",
                    "删除失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                SetBusy(false);
            }
        }


        /// <summary>把当前导航状态换算成面包屑（根 → 当前）。</summary>
        private List<Crumb> BuildCrumbs()
        {
            var chain = _fidStack.ToList();   // 栈顶在前
            chain.Reverse();                  // → 根在最前

            var list = new List<Crumb>();
            list.Add(new Crumb
            {
                Name = "根目录",
                Fid = chain.Count > 0 ? chain[0] : "0",
                IsCurrent = _pathList.Count == 0,
            });
            for (int i = 0; i < _pathList.Count; i++)
            {
                list.Add(new Crumb
                {
                    Name = _pathList[i],
                    Fid = (i + 1 < chain.Count) ? chain[i + 1] : _curFid,
                    IsCurrent = i == _pathList.Count - 1,
                });
            }
            return list;
        }


        /// <summary>重建目录路径条。祖先层画成可点的小按钮（悬停高亮，见 BreadcrumbButton 样式）， 当前层画成不可点的普通文字（主色 + 半粗）。</summary>
        private void UpdatePathText()
        {
            try
            {
                if (DrivePathBar == null) return;
                DrivePathBar.Children.Clear();

                var crumbs = BuildCrumbs();
                var sepStyle = (Style)FindResource("TertiaryText");
                for (int i = 0; i < crumbs.Count; i++)
                {
                    if (i > 0)
                    {
                        DrivePathBar.Children.Add(new TextBlock
                        {
                            Text = "/",
                            Style = sepStyle,
                            VerticalAlignment = VerticalAlignment.Center,
                        });
                    }
                    DrivePathBar.Children.Add(MakeCrumbElement(crumbs[i], i));
                }

                // 路径比可用宽度长时滚到最右 —— 「当前在哪一层」比左边那几节更该看得见。
                if (DrivePathScroll != null)
                {
                    DrivePathScroll.UpdateLayout();
                    DrivePathScroll.ScrollToRightEnd();
                }
            }
            catch
            {
                // 面包屑是纯显示，这一轮可能只画出前几节；_fidStack、_pathList、_curFid 都已更新，下一次导航或刷新会清空重画。
            }
        }


        /// <summary>画面包屑的一节：祖先 = 可点按钮；当前层 = 普通文字。</summary>
        private UIElement MakeCrumbElement(Crumb crumb, int level)
        {
            if (crumb.IsCurrent)
            {
                return new TextBlock
                {
                    Text = crumb.Name,
                    Style = (Style)FindResource("BreadcrumbCurrent"),
                };
            }

            var btn = new Button
            {
                Content = crumb.Name,
                Style = (Style)FindResource("BreadcrumbButton"),
                // 存**层号**而不是 fid：跳转要重建 _fidStack / _pathList，那需要知道
                Tag = level,
            };
            btn.Click += OnBreadcrumbClick;
            return btn;
        }


        /// <summary>点面包屑的某一节 = 直接跳到那一层。</summary>
        private async void OnBreadcrumbClick(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null || !(btn.Tag is int))
                return;

            // 加载中不跳 —— 与 EnterFolder 同一个理由：这段窗口里旧行/旧面包屑还在，
            // 跳一次会和正在回来的那次结果打架（栈和面包屑会被推错）。
            if (_loadingDir) return;

            int level = (int)btn.Tag;
            if (level < 0) return;

            var crumbs = BuildCrumbs();
            if (level >= crumbs.Count) return;
            if (crumbs[level].IsCurrent) return;   // 点的就是当前层，不用动

            // 把导航状态**重建**成"停在目标层"：
            _fidStack.Clear();
            for (int i = 0; i < level; i++)
                _fidStack.Push(crumbs[i].Fid);
            _pathList.Clear();
            for (int i = 1; i <= level; i++)
                _pathList.Add(crumbs[i].Name);
            _curFid = crumbs[level].Fid;

            UpdatePathText();
            LogDetail("已跳到目录：" + string.Join(" / ", _pathList));
            await LoadDirAsync(_curFid);
        }


        /// <summary>导出种类的显示名（日志与提示里用）。</summary>
        private static string FormatName(LinkExporter.Format format)
        {
            switch (format)
            {
                case LinkExporter.Format.Aria2: return "aria2c 命令";
                case LinkExporter.Format.Curl: return "curl 命令";
                case LinkExporter.Format.MotrixGui: return "Motrix 界面";
                case LinkExporter.Format.Labeled: return "纯直链";
                default: return "纯直链";
            }
        }


        /// <summary>当前浏览目录在分享内的完整相对路径（相对分享进入点 _share.StartFid）。</summary>
        private string CurrentShareRelDir()
        {
            var segs = new List<string>();
            foreach (var s in _pathList)
                if (!string.IsNullOrEmpty(s))
                    segs.Add(s);
            return segs.Count == 0 ? "" : Path.Combine(segs.ToArray());
        }


        private async Task<List<DownloadItem>> DriveGetItemsAsync(List<ShareFileItem> files,
            CancellationToken ct = default(CancellationToken))
        {
            ct.ThrowIfCancellationRequested();
            // 🚨 这里是「我的网盘」路径（fromShare: false），归属网盘就是**当前登录账号**那一家的
            PanKind driveKind = _panAccount.ActiveKind;
            var targets = files.Select(f => new LinkTarget { Fid = f.Fid, Name = f.Name }).ToList();
            var urlOf = await FetchUrlsWithRetryAsync(targets, fromShare: false, ct: ct);
            var items = new List<DownloadItem>();
            foreach (var f in files)
            {
                DownloadLink link;
                if (urlOf.TryGetValue(f.Fid, out link))
                {
                    var item = new DownloadItem
                    {
                        Name = f.Name, Size = f.Size, Url = link.DownloadUrl, RelDir = f.RelDir,
                        Md5 = link.Md5, Sha1 = link.Sha1, Sha256 = link.Sha256,
                        Fid = f.Fid, FromShare = false,
                        StoredKind = driveKind,
                        // 🚨 2026-11-22：换链要用任务自己的上下文（见 DownloadItem.PanKind 注释）
                        PanKind = driveKind,
                        AccountKey = ComputeAccountTag((int)driveKind),
                    };
                    // ⚠️ 必须走 NoteStored 而不是 item.AddStored —— 它同时落盘到
                    NoteStored(item, driveKind, link.StoredId);
                    items.Add(item);
                }
                else
                    LogDetail("无直链: " + f.Name);
            }
            return items;
        }


        /// <summary>转存后校验：等文件异步落盘，过滤不在目标目录里的 fid（对应原版 _resolve_saved_fids）。</summary>
        private async Task<List<string>> ResolveSavedFidsAsync(string toFid, List<string> fids)
        {
            // 🚨 必须用 TransitClient（当前分享那一家），不是 _panAccount.Client（当前登录账号）。
            QuarkClient cli = TransitClient;
            if (cli == null)
                return fids;

            int[] delays = { 0, 1000, 1500, 2000, 2500, 3000 };
            for (int round = 0; round < delays.Length; round++)
            {
                if (round > 0)
                    await Task.Delay(delays[round]);
                try
                {
                    var items = await cli.ListDirAsync(toFid, 1);
                    var existing = new HashSet<string>(items.Select(it => it.Fid));
                    if (fids.All(f => existing.Contains(f)))
                        return fids;
                }
                catch
                {
                    // 这轮列目录只是确认转存结果可见，失败就等下一轮（共 6 轮、逐步退避）；即使全失败也返回原 fids，调用方按原路径继续。
                }
            }
            return fids;
        }


        private async Task<string> EnsureFolderAsync(string name)
        {
            string path = "/" + name;
            try
            {
                // 🚨 客户端与判据都必须是**当前分享那一家**（TransitClient），
                // 不能用 _panAccount.Client / OwnIsQuarkLike —— 那两个看的是「当前登录账号」。
                QuarkClient cli = TransitClient;
                if (cli == null)
                    return null;

                // 命中缓存直接返回：PathFidAsync 是一次完整网络往返（0.5~1 秒），
                // 而中转文件夹名固定，一次运行内不可能变。这是「点下载要等几秒」的一环。
                string owner = cli.CookieStr ?? "";
                if (!string.IsNullOrEmpty(_share.TransitFolderFid) && _share.TransitFolderOwner == owner)
                    return _share.TransitFolderFid;

                string fid = await cli.PathFidAsync(path);
                if (string.IsNullOrEmpty(fid))
                    fid = await cli.MkdirAsync(path);

                if (!string.IsNullOrEmpty(fid))
                {
                    _share.TransitFolderFid = fid;
                    _share.TransitFolderOwner = owner;
                }
                return fid;
            }
            catch (Exception ex)
            {
                LogDetail("中转文件夹处理失败: " + ex.Message);
                return null;
            }
        }


        private async Task CleanupTransferredAsync()
        {
            List<string> fids;
            lock (_cleanupLock)
            {
                if (_pendingCleanupFids.Count == 0)
                    return;
                fids = new List<string>(_pendingCleanupFids);
                _pendingCleanupFids.Clear();
            }
            if (!_settings.AutoClean)
            {
                LogDetail("已保留网盘转存文件 " + fids.Count + " 个（可在设置里关闭自动清理）");
                return;
            }
            if (_panAccount.Client == null)
                return;
            // 阿里/迅雷分享**必须先转存到自己网盘**才能取直链（见 AGENTS.md 10.2 / 10.3）。
            // 两条路**都必须看 _settings.AutoClean** —— 缺一条就会让这个开关对那两家失效。
            if (!OwnIsQuarkLike)
                return;
            try
            {
                await _panAccount.Client.DeleteAsync(fids);
                await _panAccount.Client.PurgeRecycleAsync(fids);
                LogDetail("已清理网盘转存文件 " + fids.Count + " 个");
            }
            catch (Exception ex)
            {
                LogDetail("清理转存文件失败（不影响下载）: " + ex.Message);
            }
        }


        /// <summary>复查「保活」：有任务在**活跃地**下载就阻止系统空闲睡眠，否则释放。</summary>
        private void RefreshSleepGuard()
        {
            try
            {
                var now = DateTime.UtcNow;
                var staleAfter = TimeSpan.FromMinutes(SleepGuardStaleMinutes);

                bool active = _tasks.Any(t =>
                    (t.State == JobState.Downloading || t.State == JobState.Queued)
                    && (!string.IsNullOrEmpty(t.Phase) || (now - t.LastProgressUtc) < staleAfter));

                SleepGuard.Set(active);
            }
            catch { /* 保活失败绝不能影响下载本身 */ }
        }


        /// <summary>停滞指示灯：给「正在下载但有一阵没进展」的行补一次速度刷新。</summary>
        /// <remarks>
        /// 引擎没有字节就不再抛进度帧，绑定收不到通知就不会重读 <see cref="TaskItem.SpeedText"/>，
        /// 屏幕上那个速度会一直冻在最后一帧。这里每秒戳一次，让它有机会求值。
        /// 阈值取 3 秒而不是 5 秒：这里只决定「要不要去问一次」，真正判定停滞的仍是
        /// <see cref="TaskItem.SpeedText"/>（5 秒）。早一点问，界面就能在整 5 秒那一刻
        /// 准时变成 0 B/s，而不是多等一个节拍。
        /// </remarks>
        private void RefreshStallIndicators()
        {
            try
            {
                if (_tasks.Count == 0)
                    return;

                var now = DateTime.UtcNow;
                foreach (var t in _tasks)
                {
                    if (t.State != JobState.Downloading)
                        continue;
                    // 合并/写盘/校验阶段本来就没有网络字节，不要在那儿闪 0 B/s。
                    if (string.IsNullOrEmpty(t.Phase) && (now - t.LastProgressUtc).TotalSeconds >= 3)
                        t.RefreshSpeedText();
                }
            }
            catch { /* 指示灯坏了也不能影响下载本身 */ }
        }


        /// <summary>取路径占用的字节数（目录递归求和）；拿不到就返回 0（只用于日志）。</summary>
        private static long PathSizeSafe(string path)
        {
            try
            {
                if (File.Exists(path)) return new FileInfo(path).Length;
                if (Directory.Exists(path))
                {
                    long sum = 0;
                    foreach (string f in Directory.GetFiles(path, "*", SearchOption.AllDirectories))
                    {
                        try { sum += new FileInfo(f).Length; } catch { /* 单个文件读不到大小就跳过不计，求和只用于日志里的体积估算，不影响删除或续传决策。 */ }
                    }
                    return sum;
                }
            }
            catch
            {
                // 整个路径读不了就返回 0，调用方只用它写日志，删文件与任务状态都不依赖这个数字。
            }
            return 0;
        }


        private void DeleteLocalFiles(string dest, string name)
        {
            // 🚨🚨 2026-11-06 修「删除并移除了但 .geziresume 还在」的真因：
            int deleted = 0, delayed = 0;
            var failed = new List<string>();
            int cleanRounds = 0;
            const int Rounds = 20;
            for (int attempt = 0; attempt < Rounds; attempt++)
            {
                if (attempt > 0) Thread.Sleep(250);
                deleted = 0;
                delayed = 0;
                failed = new List<string>();
                DeleteRound(dest, out deleted, out delayed, failed);

                bool gone = !File.Exists(dest) && !File.Exists(dest + ".geziresume");
                if (gone && failed.Count == 0 && delayed == 0)
                {
                    cleanRounds++;
                    if (cleanRounds >= 2) break;   // 连续两轮干净才算真删掉
                }
                else
                {
                    cleanRounds = 0;
                }
            }

            // 收尾再补一刀：万一中途又被取消流程写回来，最后再删一次。
            // 这一刀是幂等的，文件不存在时 File.Delete 不会抛。
            try { if (File.Exists(dest + ".geziresume")) File.Delete(dest + ".geziresume"); }
            catch
            {
                // 收尾补删是幂等的尽力而为：主循环已连续两轮确认目标与 .geziresume 不存在；这里删不掉最多残留一个续传文件，不影响任务行移除。
            }

            // 日志尽量只有一行（用户要求：「日志上只会显示已成功删除本地文件XXX」）。
            // 出问题时才追加说明 —— 那种情况必须让用户看到。
            if (failed.Count == 0 && delayed == 0)
            {
                LogFromWorker("已成功删除本地文件「" + name + "」");
            }
            else
            {
                LogFromWorker(string.Format("已删除本地文件「{0}」{1}{2}",
                    name,
                    delayed > 0 ? "（" + delayed + " 项正被占用，已登记为重启后删除）" : "",
                    failed.Count > 0 ? "，" + failed.Count + " 项失败：" + string.Join("；", failed) : ""));
            }
        }


        /// <summary>把用户手输的目录规范化：去空白/去首尾引号，并统一分隔符。</summary>
        private static string NormalizeDir(string dir)
        {
            dir = (dir ?? "").Trim().Trim('"').Trim();
            if (dir.Length == 0) return "";
            try { return Path.GetFullPath(dir); } catch { return dir; }
        }


        /// <summary>「打开」：交给**系统默认程序**处理。</summary>
        private void OnOpenTaskFile(object sender, RoutedEventArgs e)
        {
            var item = (sender as System.Windows.Controls.Button)?.Tag as TaskItem
                       ?? TaskFromMenu(sender);
            if (item != null)
                OpenTaskFileCore(item);
        }


    /// <summary>
    /// 用 GeZi 自己的播放窗口打开（引擎是 libvlc，画面渲进我们的窗口）。
    ///
    /// <para>
    /// 返回 false 表示这台机器用不了内嵌播放（没装 VLC / 找不到 libvlc.dll），
    /// 调用方应回退到「启动外部播放器」，不要让用户点了播放什么反应都没有。
    /// </para>
    /// <para>
    /// 🚨 为什么不用 WPF 的 MediaElement：它走 Windows Media Player 的老管线，
    /// MKV / HEVC / Dolby Vision / DDP 5.1 全播不了，而这些正是四网盘上最常见的资源。
    /// </para>
    /// </summary>
    /// <param name="target">播放源：本地文件路径，或边下边看的本地代理 URL。</param>
    /// <param name="dest">本地文件路径（取文件名做窗口标题）。</param>
    private bool TryOpenEmbeddedPlayer(string target, string dest, TaskItem item = null)
    {
        if (!LibVlc.Available)
            return false;

        try
        {
            string title = string.Empty;
            try { title = System.IO.Path.GetFileName(dest); } catch { }
            if (string.IsNullOrEmpty(title))
                title = "鸽子下载 · 播放";

            // 音量跟着用户上次调过的值走（关窗时再写一次盘，拖动过程中不写）。
            int volume = _settings != null && _settings.PlayerVolumeSet ? _settings.PlayerVolume : 80;

            var win = new PlayerWindow(title, target, LogDetail, volume, saved =>
            {
                if (_settings == null)
                    return;
                _settings.PlayerVolume = saved;
                _settings.PlayerVolumeSet = true;
                try { SettingsStore.Save(_settings); } catch { }
            }, item);
            // WindowStartupLocation=CenterOwner 只有在设了 Owner 时才真正居中；
            // 不设的话退回系统默认位置 —— 用户看到的就是「每次窗口出现在随机的地方」。
            try { win.Owner = this; } catch { }

            win.Show();
            return true;
        }
        catch (Exception ex)
        {
            LogDetail("内嵌播放窗口没起来，退回外部播放器：" + ex.Message);
            return false;
        }
    }

        private void OpenTaskFileCore(TaskItem item)
        {
            string dest = item?.Job?.Dest;
            if (string.IsNullOrEmpty(dest)) return;

            if (!System.IO.File.Exists(dest))
            {
                Log("文件还没写盘，暂时打不开：" + dest);
                return;
            }

            // 「在软件内点播放无法播放这个文件，但从下载目录里
            long curSize = 0;
            try { curSize = new System.IO.FileInfo(dest).Length; } catch { /* 读不到长度就按 0 处理，走下面「文件还没下到能播放的部分」提示；File.Exists 刚检查过，用户稍后重试即可，不会误删文件。 */ }
            if (curSize <= 0)
            {
                Log("这个文件目前是 0 字节，还没到能播放的程度：" + dest);
                AppDialog.Show(this,
                    "文件还没下到能播放的部分，所以现在打不开。\n"
                    + "等进度涨起来再点「播放」就可以了。",
                    "暂时还播不了",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
                return;
            }

            // · 更关键的是 **MP4 的 moov（索引表）通常写在文件末尾**
            // （没做 faststart 的文件）—— 播放器必须先读到文件尾部才能播，
            if (item.State != JobState.Completed)
            {
                // 🚨 这里必须用「已下载字节数」，不能用文件长度（2026-10-24 修）。
                long doneBytes = item.Done;
                if (doneBytes <= 0) doneBytes = curSize;

                // 🚨 2026-11-06：这句原来写死「文件已预分配成完整大小」，
                // 🚨 2026-11-22：落盘方式改成「默认自动、点过才固定」之后，
                bool sequentialMode = IsSequentialStorageFor(item);
                string sizeNote = sequentialMode
                    ? "文件按顺序写入，长度会随下载逐步增长。"
                    : "文件已预分配成完整大小（长度不等于已下进度）。";
                // 🚨 2026-11-07：顺序写已跳过 moov 优先（保持连续增长），
                //    索引在文件末尾时**必须下完才能播**，不能再写「稍等再试即可」误导用户。
                string playNote = sequentialMode
                    ? "顺序写为保证进度真实，不做索引预写入；若视频索引在文件末尾，需等全部下完才能播放。"
                    : "若视频索引（moov）在文件末尾，需要等它被优先写入后才能播 —— 这属于正常现象，稍等再试即可。";
                Log(string.Format(
                    "提示: 该文件还没下完（当前已下 {0} / {1}）。{2}{3}",
                    Util.FormatSize(doneBytes), Util.FormatSize(item.Total), sizeNote, playNote));

                // 边下边看：告诉融合引擎「播放位置往后这段最优先」。
                try
                {
                    // 起点用「已下载字节数」：预分配后 curSize 恒等于总长，
                    // 拿它当起点会让优先级窗口落到文件最末尾（那里还没下），等于没设。
                    // 🚨 2026-12-13（用户拍板「中」档）：改为「跟随第一个空洞」。
                    //   原来的 [已下载字节数, +64MB) 窗口起点是总进度、落在文件中间，
                    //   而播放器从头往后顺序读，开头那个空洞永远排不上优先级 → 只能播几秒。
                    //   现在让引擎持续补齐「播放位置之后的第一个洞」，补上就自动推进，
                    //   播放器能顺着数据一直往前；不动并发、不动换链。
                    bool follow = _scheduler != null && _scheduler.SetPlaybackFollow(dest, 0);
                    bool ok = follow
                              || (_scheduler != null
                                  && _scheduler.SetPlaybackPriority(dest, doneBytes, 64L * 1024 * 1024));
                    if (follow)
                    {
                        LogDetail("边下边看：已开始从文件头补齐第一个空洞（播放会顺着数据往前走）。");

                        // 🚨 2026-12-13：只「跟随空洞」还不够 —— 播放器打开文件时第一步是
                        //   解容器：头部（几百 KB）决定轨道，末尾（Cues / moov）决定索引。
                        //   这两块如果恰好挂在慢连接上，就要等几十秒才出画面。
                        //   这里各推一把（换一条直链），不改变分片边界、不丢已收字节。
                        try
                        {
                            if (_scheduler != null)
                            {
                                _scheduler.NudgeChunkAt(dest, 0);
                                if (item.Total > 0)
                                    _scheduler.NudgeChunkAt(dest, item.Total - 1);
                            }
                        }
                        catch { }
                    }
                    else if (ok)
                        LogDetail("已把播放位置往后的 64MB 设为最优先下载（边下边看）。");
                }
                catch (Exception ex) { Log("设置播放优先级失败: " + ex.Message); }

                // 边下边看的第二个前提：**已下载的数据得真的在盘上**。
                // 写合并会把最近一批数据留在内存缓冲里，播放器用独立只读句柄读不到，
                // 表现就是「打开能播几秒、随后卡住；重启软件（收尾刷盘后）又能接着看」。
                // 这里在拉起播放器之前刷一次盘，最多等 1.5 秒，超时照常打开，绝不卡界面。
                try
                {
                    var flushTask = System.Threading.Tasks.Task.Run(
                        () => _scheduler != null && _scheduler.FlushForPlayback(dest, 1500));
                    if (flushTask.Wait(1800))
                    {
                        if (flushTask.Result)
                            LogDetail("边下边看：已把缓冲中的数据刷到磁盘。");
                    }
                    else
                    {
                        LogDetail("边下边看：刷盘超过 1.8 秒，先打开播放器（数据仍在继续写盘）。");
                    }
                }
                catch (Exception ex) { Log("边下边看刷盘失败（不影响播放）: " + ex.Message); }
            }

            // 🚨 2026-12-13（F 方案）：文件还没下完时，优先用**本地流代理**打开 ——
            //   播放器读本地 HTTP 服务，读到还没下载的位置会「缓冲等待」而不是撞空洞退出；
            //   下载引擎完全不知情（不重排队列、不占优先级、不影响并发与换链）。
            //   没有探测到播放器时退回原来的按文件路径打开。
            if (item.State != JobState.Completed)
            {
                try
                {
                    string playbackUrl = LocalPlaybackServer.Register(
                        dest,
                        (from, to) =>
                        {
                            long prefix;
                            if (_scheduler == null || !_scheduler.TryGetContiguousPrefix(dest, out prefix))
                                return true;   // 任务已不在下载（完成/取消）→ 不再拦，交给播放器
                            // 🚨 2026-12-13：原来是「to < 连续前缀」。播放器打开 MKV/MP4 时
                            //   一定会跳到文件末尾读索引（Cues/SeekHead/moov），末尾永远在
                            //   前缀之外 → 每个请求死等 60 秒 → 一直「正在打开」。
                            //   改成按分片判：已收满的片不管在哪都能读，只有真空洞才等。
                            return _scheduler.IsRangeDownloaded(dest, from, to);
                        },
                        // 2026-12-20：新增「从某个偏移起连续可读到哪」——代理据此把已下好的前缀
                        // 立刻返回，而不是死等整段 8MB 可读（那是「一直正在打开」的真正原因）。
                        (from) => _scheduler == null ? long.MaxValue : _scheduler.ReadableEndFrom(dest, from, 8L * 1024 * 1024),
                        () => item.State == JobState.Completed,                        (from, to) =>
                        {
                            // 播放器卡在这段：把那一片提到队首（只挪锚点，不重置窗口计时）。
                            try
                            {
                                if (_scheduler != null)
                                    _scheduler.PointPlaybackAt(dest, from);
                            }
                            catch { }
                        },
                        (offset) =>
                        {
                            // 等太久还没有数据：给那一片换一条直链（往回拖时最管用）。
                            try
                            {
                                if (_scheduler != null)
                                    _scheduler.NudgeChunkAt(dest, offset);
                            }
                            catch { }
                        },
                        LogDetail);

                    if (!string.IsNullOrEmpty(playbackUrl))
                    {
                        // 优先用 GeZi 自己的播放窗口（引擎是用户装的 libvlc）；
                        // 本机没有 libvlc 时退回启动外部 VLC。
                        if (TryOpenEmbeddedPlayer(playbackUrl, dest, item))
                        {
                            Log("边下边看：已在 GeZi 播放窗口里打开（还没下到的部分会自动等待，不影响下载速度）。");
                            return;
                        }

                        if (ShellLaunch.OpenUrlInPlayer(playbackUrl))
                        {
                            Log("边下边看：已通过本地代理打开（外部播放器）。");
                            return;
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogDetail("本地播放代理没起来，退回按文件打开：" + ex.Message);
                }
            }

            if (TryOpenEmbeddedPlayer(dest, dest, item))
                return;

            try
            {
                // Python Flet 能用 / GeZi 不能用，差异就在 Process.Start 重载默认走
                if (!ShellLaunch.OpenFile(dest))
                {
                    Log("打开失败（文件当前 " + Util.FormatSize(curSize) + "），请手动到下载目录查看：" + dest);
                    AppDialog.Show(this,
                        "无法打开文件，请手动到下载目录查看。\n\n" + dest,
                        "需要手动打开",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Information);
                }
            }
            catch (Exception ex) { Log("打开失败: " + ex.Message); }
        }


        /// <summary>「定位」：在资源管理器中**选中**该文件；还没写盘就打开所在目录。</summary>
        private void OnLocateTaskFile(object sender, RoutedEventArgs e)
        {
            var item = (sender as System.Windows.Controls.Button)?.Tag as TaskItem
                       ?? TaskFromMenu(sender);
            string dest = item?.Job?.Dest;
            if (string.IsNullOrEmpty(dest)) return;

            // 走 Shell API 而不是 Process.Start("explorer.exe", "/select,...")：
            string why;
            if (ShellReveal.Reveal(dest, out why))
                return;

            string reason = string.IsNullOrEmpty(why) ? "未知原因" : why;
            Log("定位失败：" + reason + "（" + dest + "）");

            // 把路径直接放进剪贴板：即使调不起资源管理器，用户也能立刻 Ctrl+V 用。
            bool copied = TryCopyToClipboard(dest);

            // 权限不足是**低完整性进程**的固有限制（不是 bug），必须说清楚怎么绕开，
            // 否则用户只会反复点「定位」然后以为软件坏了。
            bool denied = reason.IndexOf("权限", StringComparison.Ordinal) >= 0
                          || reason.IndexOf("拒绝", StringComparison.Ordinal) >= 0;
            string tip = denied
                ? "这是 Windows 的权限限制：程序运行在受管目录里，被当作低权限进程。\n"
                  + "把 GeZi-download.exe 复制到普通目录（例如 D:\\GeZi）再运行就能正常定位。"
                : "系统拒绝了资源管理器调用，请手动打开文件所在目录。";

            AppDialog.Show(this,
                "无法在资源管理器中定位该文件。\n\n"
                + tip
                + "\n\n文件完整路径（" + (copied ? "已复制到剪贴板" : "请手动复制") + "）：\n" + dest,
                "无法定位文件",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }

        /// <summary>尽力把文本放进剪贴板。剪贴板可能被别的进程独占（COM 异常）， 所以失败是正常分支，调用方据此调整提示文案。</summary>
        private static bool TryCopyToClipboard(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try
            {
                System.Windows.Clipboard.SetText(text);
                return true;
            }
            catch
            {
                return false;
            }
        }


        /// <summary>按路径打开文件（供历史窗口复用「打开」逻辑）。</summary>
        private void OpenTaskFileByPath(string path)
        {
            if (!ShellLaunch.OpenFile(path))
                Log("打开失败，请手动到下载目录查看：" + path);
        }


        /// <summary>启动时读取未完成任务记录，让用户决定**逐条/批量续传**，而不是只提示一句。</summary>
        // ---------------- 检查更新（2026-10-11 新增） ----------------

        /// <summary>启动检查确认有新版本后的回调（UI 线程）。</summary>
        private void OnUpdateFound(GitHubRelease m)
        {
            try
            {
                if (m == null) return;
                NotifyUpdateToast(m.Version, m.AssetSize);
            }
            catch
            {
                // 更新提示只是附加通知；气泡或日志失败不影响版本检查结果本身，「关于 → 检查更新」仍可手动看到同一版本信息。
            }
        }

        /// <summary>本次进程里已经提示过的版本（同一版本不重复弹气泡）。</summary>
        private string _updateNotifiedVersion;

        /// <summary>启动时先用**落盘的结论**提示一次。</summary>
        private void NotifyCachedUpdateIfAny()
        {
            try
            {
                if (_settings == null || !UpdateService.HasUpdate) return;
                UpdateVersion latest;
                if (!UpdateVersion.TryParse(_settings.UpdateLatestVersion, out latest) || latest == null) return;
                if (UpdateService.CurrentVersion != null && latest.CompareTo(UpdateService.CurrentVersion) <= 0) return;
                NotifyUpdateToast(latest, 0);
            }
            catch
            {
                // 缓存结论只是启动提示的一条捷径；读不出来就等下面的网络检查，不影响主流程
            }
        }

        /// <summary>右下角气泡提示有新版本（同一版本一次进程只弹一次）。</summary>
        private void NotifyUpdateToast(UpdateVersion version, long assetSize)
        {
            if (version == null) return;
            string key = version.ToString();
            if (!string.IsNullOrEmpty(key) && key == _updateNotifiedVersion) return;
            _updateNotifiedVersion = key;

            // 🚨 2026-11-04：不再手写 /1048576.0 —— 统一走 Util.FormatSize（1024 进制）。
            //   全程序只允许一份字节格式化实现，否则迟早又出现「两处显示不一样」。
            string size = assetSize > 0 ? "，" + Util.FormatSize(assetSize) : "";
            NotifyToast.Show("发现新版本 v" + key,
                "打开「关于 → 检查更新」查看更新说明并下载" + size, null);
            Log("发现新版本 v" + key + " — 可在「关于」页点击「检查更新」。");
        }


        /// <summary>删除文件或目录，失败静默（供丢弃续传用）。</summary>
        private static void TryDeletePath(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                else if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // 调用方删完都会用 File.Exists 或 Directory.Exists 复核并计入 failed（或登记重启后删除），这里再抛只会打断整批清理。
            }
        }


        /// <summary>把当前视觉树抓成位图。 ⚠️ 用 RenderTargetBitmap（同步绘制视觉树），不用屏幕截图 —— 不会把别的程序拍进来，也不受窗口遮挡/最小化影响。</summary>
        private static RenderTargetBitmap CaptureRoot(FrameworkElement rootEl, double scale = 1.0)
        {
            // ⚠️ 2026-10-18 用户明确不接受过渡期的模糊（"中间有一整个界面变得特别模糊"）
            var dpi = VisualTreeHelper.GetDpi(rootEl);
            double sx = dpi.DpiScaleX * scale;
            double sy = dpi.DpiScaleY * scale;
            int w = Math.Max(1, (int)Math.Ceiling(rootEl.ActualWidth * sx));
            int h = Math.Max(1, (int)Math.Ceiling(rootEl.ActualHeight * sy));
            var bmp = new RenderTargetBitmap(w, h, 96 * sx, 96 * sy, PixelFormats.Pbgra32);
            bmp.Render(rootEl);
            return bmp;
        }


        private void OnBrowseOutDir(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog { SelectedPath = _settings.OutDir })
            {
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    OutDirBox.Text = dlg.SelectedPath;
                    ApplySettings();   // 即时生效（没有"保存"按钮了）
                }
            }
        }


        /// <summary>这个任务实际会走「顺序写」还是「共写」。</summary>
        private bool IsSequentialStorageFor(TaskItem item)
        {
            // 🚨 2026-11-22：顺序写已下架，产品恒走共写 → 恒 false。
            return false;
        }

        /// <summary>在文件资源管理器中打开当前下载目录；目录不存在时先创建。</summary>
        private void OnOpenOutDir(object sender, RoutedEventArgs e)
        {
            string dir = (OutDirBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(dir)) dir = _settings.OutDir;
            try
            {
                if (!Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                    LogDetail("下载目录不存在，已创建: " + dir);
                }
                // 走统一入口：先 shell，失败再显式启动 explorer。
                // 两级都失败就**弹窗**给用户 —— 用户实测 explorer.exe 启动即崩
                if (!ShellLaunch.OpenFolder(dir))
                {
                    Log("打不开下载目录，请手动打开：" + dir);
                    AppDialog.Show(this,
                        "无法打开下载目录。\n\n请手动复制下方路径到资源管理器：\n\n" + dir,
                        "需要手动打开",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                LogDetail("打开下载目录失败: " + ex.Message);
            }
        }


        private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingNav)
                return;
            try
            {
                int i = NavList.SelectedIndex;
                if (i < 0 || i == Tabs.SelectedIndex)
                    return;
                _syncingNav = true;
                Tabs.SelectedIndex = i;
            }
            catch
            {
                // _syncingNav 在 finally 里复位，同步失败不会卡死双向联动；用户再点一次导航会重新同步 Tabs.SelectedIndex。
            }
            finally { _syncingNav = false; }
            RefreshLogViewIfStale();
        }


        private void OnTabsSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingNav)
                return;
            try
            {
                int i = Tabs.SelectedIndex;
                if (i < 0 || i == NavList.SelectedIndex)
                    return;
                _syncingNav = true;
                NavList.SelectedIndex = i;
            }
            catch
            {
                // 这次同步失败只是侧栏选中项没跟上，finally 已复位 _syncingNav，下一次切换会补上，页面内容不受影响。
            }
            finally { _syncingNav = false; }
            RefreshLogViewIfStale();
        }


        /// <summary>切页结束后补刷日志视图（如果它在没人看时挂起了）。</summary>
        private void RefreshLogViewIfStale()
        {
            try
            {
                if (_logViewDirty)
                    FlushLogs();
            }
            catch
            {
                // 日志视图补刷只是显示层；失败时 _logViewDirty 仍为 true，下一次 200ms 心跳 FlushLogs 会再刷。
            }
        }
    }
}
