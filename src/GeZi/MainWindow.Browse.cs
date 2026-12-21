// GeZi —— 多网盘下载器 (Multi-cloud downloader)

// MainWindow partial（2026-10-24拆分）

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

        // ---- 自有网盘访问层（当前账号） ----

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
                // 2026-11-01修「切网盘卡加载」：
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


        // ---- 模式切换 ----

        private async void OnModeChanged(object sender, RoutedEventArgs e)
        {
            if (SharePanel == null)
                return;

            bool nowShare = ShareMode;

            // 2026-12-05修「未载完切回解析页，串页」：
            _dirLoadToken++;

            // ⚠️原拦截弹窗已删

            SharePanel.Visibility = nowShare ? Visibility.Visible : Visibility.Collapsed;
            // 四家切换条仅「我的网盘」；分享链接自带类型。
            if (DrivePanTabsHost != null)
                DrivePanTabsHost.Visibility = nowShare ? Visibility.Collapsed : Visibility.Visible;
            if (!nowShare)
                RefreshDrivePanTabs();

            // ① 存离开模式导航态
            CaptureNav(nowShare ? _driveNav : _shareNav);

            // ② 恢复进入模式旧态。
            var snap = nowShare ? _shareNav : _driveNav;
            if (snap.Files.Count > 0)
            {
                ApplyNav(snap);
                LogDetail("已切回上次的目录" + (snap.PathList.Count > 0
                        ? "：" + string.Join(" / ", snap.PathList)
                        : "（根目录）"));
                return;
            }

            // ③ 无快照才走原流程
            ResetNav();
            if (!nowShare)
            {
                if (!IsLoggedInAny)
                {
                    // 2026-11-14：原仅记日志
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

            // 🚨2026-11-07单向卡顿：
            var boundSrc = FileList != null ? FileList.ItemsSource : null;
            try { if (FileList != null) FileList.ItemsSource = null; } catch { /* 解绑 ItemsSource 只是为了一次性填满减少重排；失败时仍在原绑定上逐条 Add，只是退回旧的慢路径，快照内容一条不少。 */ }

            _files.Clear();
            foreach (var f in s.Files) _files.Add(f);

            try { if (FileList != null) FileList.ItemsSource = boundSrc ?? _files; } catch { /* ItemsSource 赋值只是换引用、不会因集合内容抛；万一失败，_files 数据完好，下一次 ApplyNav 会用 _files 重新绑定。 */ }

            _curFid = s.CurFid ?? "0";

            _fidStack.Clear();
            // Stack.ToList()栈顶在前。
            for (int i = s.FidStack.Count - 1; i >= 0; i--)
                _fidStack.Push(s.FidStack[i]);

            _pathList.Clear();
            _pathList.AddRange(s.PathList);

            _share.PwdId = s.PwdId;
            _share.Stoken = s.Stoken;
            _share.StartFid = string.IsNullOrEmpty(s.StartFid) ? "0" : s.StartFid;

            // 🚨2026-10-25「网盘显分享文件」：
            _curDir = new DirCacheEntry
            {
                Items = new List<ShareFileItem>(s.Files),
                RevealCount = s.Files.Count,
                HasMore = false,
                NextPage = 2
            };
            // 旧目录大小计算作废。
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

            // 解析分享须分享链接模式；我的网盘下会列自己网盘。
            if (ShareModeRadio != null && ShareModeRadio.IsChecked != true)
                ShareModeRadio.IsChecked = true;

            // 🚨UC跟夸克同链路；其余六家协议独立，走 provider 解析。
            var otherPan = PanUrlParser.Parse(url);
            if (otherPan != null && LinkRoutePolicy.IsProviderKind(otherPan.Kind))
            {
                await ParseOtherPanAsync(otherPan, alreadyBusy).ConfigureAwait(true);
                return;
            }

            // UC走夸克链路，仅换Cookie/域。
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
                // 口令/~469d3M9zTu~:/非链接，可解析。
                Log("识别到夸克口令（/~" + info.Kouling + "~:/），正在换成分享链接…");
                await ParseShareCommandAsync(url).ConfigureAwait(true);
                return;
            }
            if (string.IsNullOrEmpty(info.PwdId))
            {
                // 非四家链接，无/s/xxx ID。
                Log("没能从输入里认出分享 ID，按口令处理。");
                await ParseShareCommandAsync(url).ConfigureAwait(true);
                return;
            }
            string passcode = string.IsNullOrEmpty(PassBox.Text.Trim()) ? info.Passcode : PassBox.Text.Trim();
            // 文案含提取码则回填，便于判断失败。
            if (!string.IsNullOrEmpty(info.Passcode) && PassBox.Text.Trim() != info.Passcode)
                PassBox.Text = info.Passcode;
            _share.PwdId = info.PwdId;
            // 🚨2026-11-03记原始链接。
            _share.ShareUrl = LinkBox != null ? LinkBox.Text.Trim() : null;
            // 提取码留副本：回调不能读PassBox，重解析须用。
            _share.Passcode = passcode;
            _linkCache.Clear();   // 换分享后旧 fid 的直链不再适用
            // 目录/大小缓存：fid仅分享内有效。
            _dirCache.Clear();
            _dirSizeCache.Clear();

            // ⚠️绝勿动_panAccount.Client；解析夸克分享会顶掉迅雷账号。
            if (_share.Client != null)
            {
                try { _share.Client.Dispose(); } catch { /* _share.Client 马上被替换或重建；Dispose 失败只会留下无引用客户端，不影响当前 _panAccount.Client（登录账号）。 */ }
                _share.Client = null;
            }
            if (_panAccount.Client == null || _panAccount.Client.Kind != parseKind)
            {
                // 非本家则单建本家客户端；UC用UcCookie、夸克用Cookie，勿混。
                string shareCookie = parseKind == PanKind.Uc
                    ? (_settings.UcCookie ?? "")
                    : (_settings.Cookie ?? "");
                _share.Client = new QuarkClient(shareCookie, parseKind);
            }

            // 解析两次请求，须显忙态。
            long t0 = BusyClock();
            // ⚠️alreadyBusy勿再BeginBusy。
            bool ownsBusy = !alreadyBusy;
            if (ownsBusy && !BeginBusy(ParseBtn, "解析中")) return;
            SetBusy(true);
            try
            {
                _share.Stoken = await ShareClient.GetStokenAsync(info.PwdId, passcode);
                if (string.IsNullOrEmpty(_share.Stoken))
                {
                    Log("获取分享凭证失败（可能需登录或提取码错误）");
                    // 解析失败统一此句，免分不清链接/码/登录。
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
                // 记解析历史（保留双击）。
                RecordShareHistory(info.PwdId, passcode, info.StartFid);
                // 收藏进入→自动定位该文件。
                TryDrillToFavoriteTarget();
                if (_files.Count == 0)
                {
                    // 空目录提示须分真空/链接失效。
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
                // 需提取码属正常，直聚焦码框。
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
                // 仅还原自开忙态；alreadyBusy归外层EndBusyAsync。
                if (ownsBusy)
                    await EndBusyAsync(ParseBtn, t0);
            }
        }


        /// <summary>解析 provider 通道网盘（阿里/迅雷/移动/城通/天翼/PikPak）的分享。</summary>
        /// <param name="alreadyBusy">调用方已经把这个按钮切成忙态时传 true（口令解析那条路会先 busy 再回头调这里）， 否则 会因"已在忙 → 拒绝重入"直接返回，等于什么都没干。</param>
        private async Task ParseOtherPanAsync(PanShareRef shareRef, bool alreadyBusy = false)
        {
            string panName = PanUrlParser.DisplayNameOf(shareRef.Kind);

            // ① 取凭证建客户端（阿里/迅雷走 CreateProviderFor；新四家凭证在 Settings 新字段）
            IPanProvider provider;
            try
            {
                provider = (shareRef.Kind == PanKind.Aliyun || shareRef.Kind == PanKind.Xunlei)
                    ? CreateProviderFor(shareRef.Kind)
                    : CreateExtendedPanProvider(shareRef.Kind);
            }
            catch (Exception ex)
            {
                Log(panName + "客户端创建失败: " + ex.Message);
                return;
            }

            if (provider == null || !provider.IsLoggedIn)
            {
                // 短期access_token已登录。
                if (shareRef.Kind == PanKind.Aliyun)
                {
                    provider?.Dispose();
                    TryAutoRenewAliyunCredential("解析时缺少可用令牌");
                    Log("阿里云盘令牌已过期，正在后台自动续期；完成后请再点一次「解析」。");
                    return;
                }

                string hint = PanProviderRegistry.CredentialHint(shareRef.Kind);
                Log(panName + "尚未配置登录凭证（需要：" + hint + "）。");
                NoticeNeedLogin("还没登录" + panName + "，已切到登录页");
                provider?.Dispose();
                return;
            }

            // ② 切多网盘态，清旧缓存。
            _share.Provider?.Dispose();
            _share.Provider = provider;
            _share.Kind = shareRef.Kind;
            _share.ShareRef = shareRef;

            // 🚨2026-11-15只认链接内提取码，
            string typedPasscode = (PassBox != null ? PassBox.Text : "").Trim();
            if (!string.IsNullOrEmpty(typedPasscode))
                shareRef.Passcode = typedPasscode;
            else if (!string.IsNullOrEmpty(shareRef.Passcode) && PassBox != null)
                PassBox.Text = shareRef.Passcode;   // 链接里带码就回填到框里，让用户看得见

            _share.Passcode = shareRef.Passcode ?? "";

            // 2026-11-02：分享ID写_share.PwdId。
            _share.PwdId = shareRef.ShareId ?? "";
            // 🚨2026-11-03：记原始链接。
            _share.ShareUrl = LinkBox != null ? LinkBox.Text.Trim() : null;
            _share.Stoken = "";   // 阿里/迅雷不走 stoken 那套（provider 内部自己处理）
            _linkCache.Clear();
            _dirCache.Clear();
            _dirSizeCache.Clear();

            long t0 = BusyClock();
            // ⚠️口令路径已忙；再BeginBusy被拒。
            bool ownsBusy = !alreadyBusy;
            if (ownsBusy && !BeginBusy(ParseBtn, "解析中")) return;
            SetBusy(true);
            try
            {
                ResetNav();
                // 根目录ID各家不同，勿用"0"。
                _curFid = RootShareFidOf(shareRef.Kind, shareRef.StartFid);
                _share.StartFid = _curFid;
                await LoadDirAsync(_curFid);
                // 🚨阿里/迅雷须转存取直链，勿称免转存。
                bool canFree = LinkRoutePolicy.SupportsNoSaveDirectLink(shareRef.Kind);
                Log("解析成功（" + panName + (canFree ? "，支持免转存" : "，下载时自动转存")
                    + "）。双击文件夹进入子目录；选中文件后点「下载选中」即可下载。");
                // 2026-12-05历史不记新链接真因：
                RecordShareHistory(shareRef.ShareId,
                    _share.Passcode,
                    string.IsNullOrEmpty(shareRef.StartFid) ? "0" : shareRef.StartFid);
                // 收藏进入→定位该文件。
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

                // 失败常见：令牌过期（401）。
                if (shareRef.Kind == PanKind.Aliyun)
                    TryAutoRenewAliyunCredential("解析失败：" + ex.Message);
            }
            finally
            {
                SetBusy(false);
                // 仅还原自开忙态，余归外层。
                if (ownsBusy)
                    await EndBusyAsync(ParseBtn, t0);
            }
        }


        /// <summary>分享浏览的「根目录 ID」。</summary>
        private static string RootShareFidOf(PanKind kind, string startFid)
        {
            // fid仅夸克/UC有效。
            if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
                return string.IsNullOrEmpty(startFid) ? "0" : startFid;

            switch (kind)
            {
                case PanKind.Aliyun: return "root";
                case PanKind.Xunlei: return "";
                case PanKind.C139: return "root";
                case PanKind.Ctfile: return "d0";
                case PanKind.Tianyi: return "-11";
                case PanKind.PikPak: return "";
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

                // URL后常跟中文标点。
                int cut = 0;
                while (cut < u.Length && IsUrlChar(u[cut])) cut++;
                u = u.Substring(0, cut).TrimEnd('.', ',', ';', '!', '?');

                if (!IsQuarkHost(u)) continue;
                return u;
            }
            return null;
        }


        // ---- 目录浏览（分享/网盘） ----

        /// <summary>进入文件夹（**双击**文件夹行触发，见 ）。</summary>
        private async void EnterFolder(ShareFileItem dir)
        {
            // 加载中不响应：旧行可点。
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

            // 换目录清筛选词。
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
                // 距底不足一屏不算到底。
                if (sv.ScrollableHeight - sv.VerticalOffset > sv.ViewportHeight) return;
                LoadMoreItems();
            }
            catch
            {
                // 滚动加载仅优化；失败条目仍在、可重触发，_curDir不变。
            }
        }


        /// <param name="forceRefresh">true = **跳过目录缓存**，强制向网盘重新请求。</param>
        private async Task LoadDirAsync(string fid, bool forceRefresh = false)
        {
            SetBusy(true);
            // 先置加载态，免SetBusy前闪空。
            _loadingDir = true;
            UpdateEmptyStates();
            int token = ++_dirLoadToken;
            try
            {
                // ⚠️forceRefresh=true跳过。
                DirCacheEntry hit;
                if (!forceRefresh && _dirCache.TryGetValue(DirCacheKey(fid), out hit))
                {
                    ApplyDirView(hit);
                    LogDetail("目录来自缓存: 共 " + hit.Items.Count + " 项（未重新请求）");
                    return;
                }

                // ② 首页先显。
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
                // 2026-11-01失败勿只记日志。
                Log("加载目录失败: " + ex.Message);
                try
                {
                    _files.Clear();
                    if (FileEmptyText != null)
                        FileEmptyText.Text = "目录加载失败：" + ErrorText.Describe(ex) + "，可以点右上角「刷新」重试。";
                }
                catch
                {
                    // 原因入Log；失败不影响finally的_loadingDir=false与SetBusy(false)。
                }
            }
            finally
            {
                _loadingDir = false;
                SetBusy(false);
                // _files.CollectionChanged已触发UpdateEmptyStates；失败空集补收加载态。
                UpdateEmptyStates();
            }
        }


        // ---- 文件夹大小（后台递归） ----

        /// <summary>已算出的目录大小缓存（缓存键 → 字节数）。</summary>
        private readonly Dictionary<string, long> _dirSizeCache = new Dictionary<string, long>();


        /// <summary>大小缓存的键：与目录缓存同理，带模式前缀 + 账号指纹，免得两个模式/两个账号串台。</summary>
        private string DirSizeKey(string fid)
        {
            // 分享模式带pwdId：fid按分享独立。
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
                        case PanKind.C139: cred = _settings.C139Cookie ?? ""; break;
                        case PanKind.Ctfile: cred = _settings.CtfileCookie ?? ""; break;
                        case PanKind.Tianyi: cred = _settings.TianyiCookie ?? ""; break;
                        case PanKind.PikPak: cred = _settings.PikPakRefreshToken ?? ""; break;
                        default: cred = _settings.Cookie ?? ""; break;
                    }
                }

                // FNV-1a 32位：不可逆。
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
                    // 🚨模式/账号/分享变⇒作废；勿新客户端旧fid。
                    if (!IsDirSizeContextCurrent(ctx))
                        return;

                    var d = _dirSizeQueue[0];
                    _dirSizeQueue.RemoveAt(0);
                    if (d == null || string.IsNullOrEmpty(d.Fid)) continue;

                    // 预算尽⇒「—」；勿落0（假空）。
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
                        // 换目录/网盘取消非失败。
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
                // 仅本代可清「正在跑」，否则双跑。
                if (ctx != null && ctx.Gen == _dirSizeGen)
                    _dirSizeRunning = false;
            }
        }


        private async void OnRefresh(object sender, RoutedEventArgs e)
        {
            // 刷新→「刷新中…」。
            long t0 = BusyClock();
            if (!BeginBusy(DriveRefreshBtn, "刷新中")) return;
            try
            {
                // 「刷新」须绕缓存。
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
            // ⚠️重入检查先于导航态。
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


        // v2.4单击进入不采纳；OnFileListDoubleClick已恢复。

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

            // ⚠️可见性归OnFileContextMenuOpened；此处仅选中。
        }


        /// <summary>文件列表右键菜单**即将显示**时，按当前模式/网盘决定「免转存下载」是否出现。</summary>
        private void OnFileContextMenuOpened(object sender, RoutedEventArgs e)
        {
            // 免转存仅分享且非阿里/迅雷。
            if (NoSaveDownloadMenuItem != null)
            {
                NoSaveDownloadMenuItem.Visibility =
                    ShareMode && !UsesProvider ? Visibility.Visible : Visibility.Collapsed;
            }

            // 🚨2026-11-03加删除可见性。
            bool canDelete = !ShareMode
                && FileList != null
                && FileList.SelectedItems != null
                && FileList.SelectedItems.Count > 0;
            if (DeleteFileMenuItem != null)
                DeleteFileMenuItem.Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed;
            if (DeleteFileSeparator != null)
                DeleteFileSeparator.Visibility = canDelete ? Visibility.Visible : Visibility.Collapsed;

            // 🚨2026-11-15加收藏。
            bool canFavoriteFile = ShareMode
                && FileList != null
                && FileList.SelectedItems != null
                && FileList.SelectedItems.Count > 0;
            if (FavoriteFileMenuItem != null)
                FavoriteFileMenuItem.Visibility = canFavoriteFile ? Visibility.Visible : Visibility.Collapsed;

            // 🚨2026-11-02空菜单兜底：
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
                // 非MenuItem也算内容。
            }

            if (!anyVisible)
            {
                // 须异步关：IsOpen=false会重开。
                e.Handled = true;
                // 🚨2026-12-05：BeginInvoke重载写反。
                cm.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() =>
                    {
                        // IsOpen失败仅留不可见菜单。
                        try { cm.IsOpen = false; } catch { }   // 菜单已关，关不掉不影响后续
                    }));
            }
        }


        private void OnFileListSelectAll(object sender, RoutedEventArgs e)
        {
            FileList.SelectAll();
        }


        // 旧「创建分享链接」入口（OnCreateShareSelected）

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

            // 2026-12-04：清回收站仅夸克/UC。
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

            // 🚨🚨阿里/迅雷不能删（2026-11-04）：
            SetBusy(true);
            try
            {
                LogDetail("正在删除网盘文件 " + fids.Count + " 项…");

                if (OwnIsQuarkLike)
                {
                    // 夸克/UC：当前账号QuarkClient（keepalive）。
                    await _panAccount.Client.DeleteAsync(fids);
                    // 清回收站为附加；失败须记日志。
                    try { await _panAccount.Client.PurgeRecycleAsync(fids); }
                    catch (Exception pex) { LogDetail("清空回收站没成功（文件已在回收站里，不影响删除）: " + pex.Message); }
                }
                else
                {
                    // 阿里/迅雷：provider.DeleteFilesAsync。
                    var provider = _panAccount.OwnProvider ?? CreateProviderFor(_panAccount.ActiveKind);
                    if (provider == null)
                        throw new InvalidOperationException("这家网盘的客户端未就绪，请重新登录后再试。");
                    await provider.DeleteFilesAsync(fids);
                }

                Log("已从网盘删除 " + fids.Count + " 项。");
                // 🚨须forceRefresh。
                await LoadDirAsync(_curFid, forceRefresh: true);
                // 🚨🚨2026-11-14删成功≠已无。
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
                    // 回读仅附加；读不到_curDir视为无残留。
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
                // 删除后刷新账号容量。
                await RefreshCapacityAsync();
            }
            catch (Exception ex)
            {
                Log("删除网盘文件失败: " + ex.Message);
                // 主动删除失败须可见。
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

                // 路径超宽滚最右，显当前层。
                if (DrivePathScroll != null)
                {
                    DrivePathScroll.UpdateLayout();
                    DrivePathScroll.ScrollToRightEnd();
                }
            }
            catch
            {
                // 面包屑纯显示；_fidStack/_pathList/_curFid已更新，下次重画。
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
                // 存层号非fid，跳转重建_fidStack/_pathList。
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

            // 加载中不跳（同EnterFolder），免与返回结果冲突。
            if (_loadingDir) return;

            int level = (int)btn.Tag;
            if (level < 0) return;

            var crumbs = BuildCrumbs();
            if (level >= crumbs.Count) return;
            if (crumbs[level].IsCurrent) return;   // 点的就是当前层，不用动

            // 导航态重建至目标层。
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
            // 🚨「我的网盘」归当前登录账号。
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
                        // 🚨2026-11-22换链用任务上下文（DownloadItem.PanKind）。
                        PanKind = driveKind,
                        AccountKey = ComputeAccountTag((int)driveKind),
                    };
                    // ⚠️须NoteStored落盘，勿item.AddStored。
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
            // 🚨须TransitClient（分享家），非_panAccount.Client。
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
                    // 列目录仅确认转存；全败返原fids。
                }
            }
            return fids;
        }


        private async Task<string> EnsureFolderAsync(string name)
        {
            string path = "/" + name;
            try
            {
                // 🚨用TransitClient；勿_panAccount.Client/OwnIsQuarkLike。
                QuarkClient cli = TransitClient;
                if (cli == null)
                    return null;

                // 缓存命中即返：PathFidAsync往返0.5~1秒。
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
            List<string> records;
            lock (_cleanupLock)
            {
                if (_pendingCleanupFids.Count == 0)
                    return;
                records = new List<string>(_pendingCleanupFids);
                _pendingCleanupFids.Clear();
            }
            if (!_settings.AutoClean)
            {
                LogDetail("已保留网盘转存文件 " + records.Count + " 个（可在设置里关闭自动清理）");
                return;
            }

            // 2026-12-20：按**归属网盘**分组清理。记录形如 "kind|fid"；
            // 旧格式（纯 fid）按当前激活网盘兜底 —— 原来一律用 _panAccount.Client，
            // 下 UC 分享时激活着夸克就会拿夸克的会话去删 UC 的 fid。
            var byKind = new Dictionary<PanKind, List<string>>();
            foreach (var rec in records)
            {
                int sep = rec.IndexOf('|');
                PanKind kind = _panAccount.ActiveKind;
                string fid = rec;
                if (sep > 0)
                {
                    int k;
                    if (int.TryParse(rec.Substring(0, sep), out k) && Enum.IsDefined(typeof(PanKind), k))
                        kind = (PanKind)k;
                    fid = rec.Substring(sep + 1);
                }
                if (string.IsNullOrEmpty(fid))
                    continue;
                List<string> list;
                if (!byKind.TryGetValue(kind, out list))
                {
                    list = new List<string>();
                    byKind[kind] = list;
                }
                list.Add(fid);
            }

            var retry = new List<string>();
            foreach (var kv in byKind)
            {
                try
                {
                    QuarkClient client = ClientForKind(kv.Key);
                    if (client == null)
                    {
                        // 没登录就留着，下次登录后再试；不能静默丢。
                        LogDetail("转存文件暂未清理（" + PanUrlParser.DisplayNameOf(kv.Key) + " 当前没有可用登录态）");
                        foreach (var f in kv.Value) retry.Add((int)kv.Key + "|" + f);
                        continue;
                    }
                    await client.DeleteAsync(kv.Value);
                    await client.PurgeRecycleAsync(kv.Value);
                    LogDetail("已清理网盘转存文件 " + kv.Value.Count + " 个（"
                        + PanUrlParser.DisplayNameOf(kv.Key) + "）");
                }
                catch (Exception ex)
                {
                    LogDetail("清理转存文件失败（不影响下载）: " + ex.Message);
                }
            }
            if (retry.Count > 0)
            {
                lock (_cleanupLock)
                    _pendingCleanupFids.AddRange(retry);
            }
        }


        /// <summary>
        /// 没有活任务时清空迅雷中转文件夹里的历史副本。
        /// <para>
        /// 旧版每次取链/换链都无条件再转存一份，迅雷遇同名自动改名成 (1)(2)(3)…，
        /// 用户实测一个任务能在网盘里堆五份、白占十几 GB。
        /// 有活任务时里面的文件可能正被下载，绝不能动。
        /// </para>
        /// </summary>
        private async Task SweepXunleiTempFolderAsync()
        {
            try
            {
                if (HasLiveTaskRows())
                    return;
                var xunlei = ResolveProviderForCleanup(PanKind.Xunlei) as GeZi.Providers.Xunlei.XunleiClient;
                if (xunlei == null)
                    return;
                int n = await xunlei.PurgeTempFolderAsync().ConfigureAwait(true);
                if (n > 0)
                    LogDetail("已清理迅雷中转文件夹里的 " + n + " 个历史副本");
            }
            catch (Exception ex)
            {
                LogDetail("清理迅雷中转文件夹失败：" + ex.Message);
            }
        }


        /// <summary>任务列表里是否还有活任务（下载中 / 排队 / 暂停 / 取消中）。</summary>
        private bool HasLiveTaskRows()
        {
            try
            {
                return _tasks.Any(t => t != null && (
                    t.State == JobState.Downloading || t.State == JobState.Queued
                    || t.State == JobState.Paused || t.State == JobState.Cancelling));
            }
            catch
            {
                // 列表遍历失败时保守拦一下，宁可多问一句也不误关正在写的文件。
                return _batchRunning;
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
                    // 无网络字节，勿闪0 B/s。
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
                // 读不到返0，仅日志用。
            }
            return 0;
        }


        private void DeleteLocalFiles(string dest, string name)
        {
            // 🚨🚨2026-11-06.geziresume残留真因：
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

            // 收尾再删一次（防写回）；幂等，File.Delete不抛。
            try { if (File.Exists(dest + ".geziresume")) File.Delete(dest + ".geziresume"); }
            catch
            {
                // 收尾补删幂等；删不掉仅残留续传文件。
            }

            // 日志一行（用户要求）；出错再说明。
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

            // 音量沿用上次；关窗写盘。
            int volume = _settings != null && _settings.PlayerVolumeSet ? _settings.PlayerVolume : 80;

            var win = new PlayerWindow(title, target, LogDetail, volume, saved =>
            {
                if (_settings == null)
                    return;
                _settings.PlayerVolume = saved;
                _settings.PlayerVolumeSet = true;
                try { SettingsStore.Save(_settings); } catch { }
            }, item);
            // CenterOwner须设Owner，否则默认位置。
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

            // 软件内不能播，目录可播。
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

            // MP4 moov常在尾（未faststart），须读尾。
            if (item.State != JobState.Completed)
            {
                // 🚨用已下载字节数（2026-10-24）。
                long doneBytes = item.Done;
                if (doneBytes <= 0) doneBytes = curSize;

                // 🚨2026-11-06原「预分配完整」；2026-11-22改自动。
                bool sequentialMode = IsSequentialStorageFor(item);
                string sizeNote = sequentialMode
                    ? "文件按顺序写入，长度会随下载逐步增长。"
                    : "文件已预分配成完整大小（长度不等于已下进度）。";
                // 🚨2026-11-07顺序写跳过moov；索引在尾须下完才播。
                string playNote = sequentialMode
                    ? "顺序写为保证进度真实，不做索引预写入；若视频索引在文件末尾，需等全部下完才能播放。"
                    : "若视频索引（moov）在文件末尾，需要等它被优先写入后才能播 —— 这属于正常现象，稍等再试即可。";
                Log(string.Format(
                    "提示: 该文件还没下完（当前已下 {0} / {1}）。{2}{3}",
                    Util.FormatSize(doneBytes), Util.FormatSize(item.Total), sizeNote, playNote));

                // 播放位置之后优先。
                try
                {
                    // 预分配后curSize=总长，窗口落末尾。
                    // 🚨2026-12-13「跟随第一空洞」：原[已下载,+64MB)落中间，顺序读开头洞无优先级⇒只播几秒；现补播放位置后首洞。
                    bool follow = _scheduler != null && _scheduler.SetPlaybackFollow(dest, 0);
                    bool ok = follow
                              || (_scheduler != null
                                  && _scheduler.SetPlaybackPriority(dest, doneBytes, 64L * 1024 * 1024));
                    if (follow)
                    {
                        // 2026-12-20：细节并入开窗那一行日志，这里不再逐条记。

                        // 🚨2026-12-13：仅跟洞不够——播放器先解容器，头尾索引在慢链上等几十秒；此处各换直链，不改分片/丢字节。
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

                        // 2026-12-21 起播预取：头部 4MB + 尾部 1MB 直接并行补，不等播放器来要。
                        // 日志证据：起播 60 秒里，头部 0–1MB 是靠救援一块块补出来的。
                        try
                        {
                            if (_scheduler != null && item.Total > 0)
                            {
                                long headTo = Math.Min(4L * 1024 * 1024 - 1, item.Total - 1);
                                _scheduler.RescueRange(dest, 0, headTo);
                                long tailFrom = Math.Max(0, item.Total - 1024 * 1024);
                                if (tailFrom > headTo)
                                    _scheduler.RescueRange(dest, tailFrom, item.Total - 1);
                            }
                        }
                        catch { }
                    }
                    else if (ok)
                    {
                        // 2026-12-20：细节并入开窗那一行日志。
                    }
                }
                catch (Exception ex) { Log("设置播放优先级失败: " + ex.Message); }

                // 2026-12-20（起播优化）：起播即把尾部索引区登记为独立优先（不挪播放锚点），
                // 不等播放器探测来拽 —— MP4 的 moov / MKV 的 Cues 常在文件尾。
                try
                {
                    if (_scheduler != null && item.Total > 0)
                    {
                        long tailStart = Math.Max(0,
                            item.Total - GeZi.Core.Support.PlaybackRange.TailWindowBytes);
                        _scheduler.PointIndexAt(dest, tailStart, item.Total - 1);
                    }
                }
                catch (Exception ex) { LogDetail("登记索引区优先失败（不影响播放）：" + ex.Message); }

                // 已下数据须真在盘；合并写留内存，只读句柄读不到⇒播几秒即卡、重启可续。
                // 2026-12-20（首帧慢）：原来是**同步等**最多 1.8 秒才开始开播放器，
                // 用户感受到的就是「点播放先愣两秒」。现在改成后台刷盘，播放器立刻起；
                // 数据没刷到盘的那几秒由本地代理的等待逻辑兜住（它本来就会等下载追上）。
                try
                {
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try
                        {
                            bool flushed = _scheduler != null
                                && _scheduler.FlushForPlayback(dest, 1500);
                            if (!flushed)
                                LogDetail("边下边看：后台刷盘未完成或超时，数据仍在继续写盘。");
                        }
                        catch (Exception flushEx)
                        {
                            LogDetail("边下边看：后台刷盘失败（不影响播放）：" + flushEx.Message);
                        }
                    });
                }
                catch (Exception ex) { Log("边下边看刷盘失败（不影响播放）: " + ex.Message); }
            }

            // 🚨2026-12-13（F方案）：未下完优先本地流代理；播放器读本地HTTP，未下处缓冲等待；未探测到则按路径开。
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
                            // 🚨2026-12-13：原判据to<连续前缀，MKV/MP4必跳末尾读索引⇒死等60秒；改按分片：满片可读，仅空洞等。
                            return _scheduler.IsRangeDownloaded(dest, from, to);
                        },
                        // 立即返回，勿死等8MB。
                        (from) => _scheduler == null ? long.MaxValue : _scheduler.ReadableEndFrom(dest, from, 8L * 1024 * 1024),
                        () => item.State == JobState.Completed,                        (from, to) =>
                        {
                            // 该片提队首（只挪锚点）。
                            try
                            {
                                if (_scheduler != null)
                                    _scheduler.PointPlaybackAt(dest, from);
                            }
                            catch { }
                        },
                        (offset) =>
                        {
                            // 久等无数据：该片换直链。
                            try
                            {
                                if (_scheduler != null)
                                    _scheduler.NudgeChunkAt(dest, offset);
                            }
                            catch { }
                        },
                        LogDetail,
                        (from, to) =>
                        {
                            // 探测/索引请求：登记索引优先（不挪播放锚点）。
                            try
                            {
                                if (_scheduler != null)
                                    _scheduler.PointIndexAt(dest, from, to);
                            }
                            catch { }
                        },
                        (timeoutMs) =>
                        {
                            // 等待时顺手刷盘，让「可读」与「在盘」口径一致。
                            try
                            {
                                if (_scheduler != null)
                                    _scheduler.FlushForPlayback(dest, timeoutMs);
                            }
                            catch { }
                        },
                        (from, to) =>
                        {
                            // 索引/探测小区间等满 1 秒：并行补齐这一小段（救援通道）。
                            try
                            {
                                if (_scheduler != null)
                                    _scheduler.RescueRange(dest, from, to);
                            }
                            catch { }
                        },
                        (from, to) =>
                        {
                            // 播放器已经读走这一段：记进消费账本，回看时优先补齐（2026-12-21）。
                            try
                            {
                                if (_scheduler != null)
                                    _scheduler.MarkPlaybackConsumed(dest, from, to);
                            }
                            catch { }
                        });

                    if (!string.IsNullOrEmpty(playbackUrl))
                    {
                        // 优先GeZi播放窗（libvlc），缺则外部VLC。
                        if (TryOpenEmbeddedPlayer(playbackUrl, dest, item))
                        {
                            Log("边下边看：已在 GeZi 播放窗口里打开（跟随空洞 + 尾部索引区优先 + 后台刷盘；没下到的部分自动等待）。");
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

            // 2026-12-20（用户）：没有 VLC 时不回退到系统默认播放器 —— 没下完的文件
            // 系统播放器打开只会花屏或报错，还会把「找不到文件」的锅甩给用户。
            if (PlayerLocator.Find() == null && !LibVlc.Available)
            {
                Log("未检测到 VLC，边下边看不可用：" + dest);
                AppDialog.Show(this,
                    "边下边看需要安装 VLC。装好后重新点播放即可，没下完也能看已缓存的部分。",
                    "未检测到 VLC",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
                return;
            }

            try
            {
                // GeZi不可：Process.Start重载默认走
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

            // 走Shell API，勿Process.Start。
            string why;
            if (ShellReveal.Reveal(dest, out why))
                return;

            string reason = string.IsNullOrEmpty(why) ? "未知原因" : why;
            Log("定位失败：" + reason + "（" + dest + "）");

            // 路径入剪贴板，可Ctrl+V。
            bool copied = TryCopyToClipboard(dest);

            // 权限不足属低完整性进程限制，须说明绕法。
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
        // ---- 检查更新（2026-10-11） ----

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
                // 更新提示仅附加；失败不影响检查。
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
                // 缓存仅启动提示；读不到走网络。
            }
        }

        /// <summary>右下角气泡提示有新版本（同一版本一次进程只弹一次）。</summary>
        private void NotifyUpdateToast(UpdateVersion version, long assetSize)
        {
            if (version == null) return;
            string key = version.ToString();
            if (!string.IsNullOrEmpty(key) && key == _updateNotifiedVersion) return;
            _updateNotifiedVersion = key;

            // 🚨2026-11-04：统一Util.FormatSize，仅一份字节格式化。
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
                // 调用方已Exists复核；再抛打断整批。
            }
        }


        /// <summary>把当前视觉树抓成位图。 ⚠️ 用 RenderTargetBitmap（同步绘制视觉树），不用屏幕截图 —— 不会把别的程序拍进来，也不受窗口遮挡/最小化影响。</summary>
        private static RenderTargetBitmap CaptureRoot(FrameworkElement rootEl, double scale = 1.0)
        {
            // ⚠️2026-10-18拒绝过渡模糊。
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
            // 🚨2026-11-22恒共写。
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
                // 先shell，再explorer；皆败弹窗。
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
                // _syncingNav在finally复位；失败不卡联动。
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
                // 同步失败仅侧栏选中未跟上；finally已复位_syncingNav。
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
                // 日志补刷仅显示层；失败留_logViewDirty，FlushLogs再刷。
            }
        }
    }
}
