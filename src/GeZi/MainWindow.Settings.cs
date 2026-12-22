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

        // ---------------- 窗口圆角 ----------------

        /// <summary>给窗口加系统级圆角（实现在 ， 小窗共用同一份）。</summary>
        private void ApplyWindowRoundedCorners()
        {
            DialogChrome.ApplyRoundedCorners(this);
        }


        /// <summary>设置页「跟随系统代理」开关（2026-10-11 新增）。</summary>
        /// <summary>链接池换链加速开关（2026-12-05）。</summary>
        private void OnLinkPoolChanged(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            try
            {
                bool on = LinkPoolOnRadio.IsChecked == true;
                _settings.AltLinks = on ? 3 : 1;
                _settings.LinkPoolConfigured = true;
                _altLinksUnavailable = false;
                SettingsStore.Save(_settings);
                Log(on
                    ? "已开启「链接池换链加速下载」：大文件会预取多条直链并分流，速度掉下来时会换链重连（下一个任务生效）；直链失效时的自动换链不受影响。"
                    : "已关闭「链接池换链加速下载」：改为单链取链，速度掉下来也不会换链，只有直链失效时才换（下一个任务生效）。");
            }
            catch (Exception ex)
            {
                Log("链接池设置保存失败: " + ex.Message);
            }
        }


        private void OnUseSystemProxyChanged(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            try
            {
                bool on = UseSystemProxyCheck.IsChecked == true;
                _settings.UseSystemProxy = on;
                SettingsStore.Save(_settings);
                NetworkOptions.UseSystemProxy = on;
                Log(on
                    ? "已开启「跟随系统代理」：之后新建的连接会走 Windows 系统代理（重新开始下载 / 重新登录后生效）。"
                    : "已关闭「跟随系统代理」：之后的连接一律直连。");
            }
            catch (Exception ex)
            {
                Log("代理设置保存失败: " + ex.Message);
            }
        }


        /// <summary>滑到底部时继续加载：缓冲里还有没露的直接露，取完了才去要下一页。</summary>
        private async void LoadMoreItems()
        {
            if (_dirLoadingMore || _curDir == null) return;

            if (_files.Count < _curDir.Items.Count)
            {
                RevealNextBatch();
                UpdateDirMoreHint();
                return;
            }
            if (!_curDir.HasMore) return;      // 真到底了

            _dirLoadingMore = true;
            int token = _dirLoadToken;
            string fid = _curFid;
            try
            {
                var page = await FetchDirPageAsync(fid, _curDir.NextPage);
                if (token != _dirLoadToken) return;   // 期间又切了目录 → 作废
                _curDir.Items.AddRange(SortDirEntries(page.Items));
                _curDir.NextPage++;
                _curDir.HasMore = page.HasMore;
                RevealNextBatch();
                LogDetail("继续加载：本页 " + page.Items.Count + " 项（已取 "
                    + _curDir.Items.Count + " 项）");
            }
            catch (Exception ex)
            {
                Log("加载更多失败: " + ex.Message);
            }
            finally
            {
                _dirLoadingMore = false;
                UpdateDirMoreHint();
            }
        }


        private async Task<List<DownloadItem>> NoSaveGetItemsAsync(List<ShareFileItem> files,
            CancellationToken ct = default(CancellationToken))
        {
            ct.ThrowIfCancellationRequested();
            // ⚠️ 必须在**任何 await 之前**取快照：下载准备期间用户可能双击进别的目录，
            // _pathList 会变（提取码同理，下载器回调更不能回头读 PassBox）。
            string shareDir = CurrentShareRelDir();
            string passcode = _share.Passcode;
            string startFid = _share.StartFid;
            var targets = files.Select(f => new LinkTarget { Fid = f.Fid, Token = f.Token, Name = f.Name }).ToList();
            var urlOf = await FetchUrlsWithRetryAsync(targets, fromShare: true, ct: ct);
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
                        Fid = f.Fid, Token = f.Token, FromShare = true,
                        // 🚨 2026-11-03：把原始分享链接与转存 fid 也带上，
                        //   续传记录靠它们实现「百分百可恢复」。
                        ShareUrl = _share.ShareUrl,
                        SavedFid = link.StoredId,
                        // f.RelDir 是「相对当前浏览目录」的，拼上 shareDir 才是「相对分享进入点」的完整路径
                        Passcode = passcode, StartFid = startFid,
                        ShareRelDir = Path.Combine(shareDir, f.RelDir ?? ""),
                        StoredKind = _share.Kind,
                        // 🚨 2026-11-22：分享上下文跟着任务走，换链不再读全局 _share.PwdId/_share.Stoken
                        PwdId = _share.PwdId, Stoken = _share.Stoken,
                        PanKind = _share.Kind,
                        AccountKey = ComputeAccountTag((int)_share.Kind),
                    };
                    // 阿里/迅雷分享取链会先转存一份，这个 id 要留到任务结束再删。
                    // ⚠️ 必须走 NoteStored：它同时落盘，崩溃后下次启动能补删。
                    NoteStored(item, _share.Kind, link.StoredId);
                    items.Add(item);
                }
                else
                    LogDetail("跳过（无直链）: " + f.Name);
            }
            return items;
        }


        private async Task<List<DownloadItem>> SaveAndGetItemsAsync(List<ShareFileItem> files,
            CancellationToken ct = default(CancellationToken))
        {
            var items = new List<DownloadItem>();
            ct.ThrowIfCancellationRequested();

            // 🚨 转存用的客户端必须是**当前分享那一家**（夸克 / UC），不能用 _panAccount.Client。
            //    用户实测：登录着迅雷时下 UC 分享，_panAccount.Client 是 null → 整批失败。
            QuarkClient transit = TransitClient;
            if (transit == null)
            {
                Log("当前分享网盘不支持「转存后下载」，已改走免转存路径。");
                return await NoSaveGetItemsAsync(files, ct);
            }

            string toFid = await EnsureFolderAsync(QuarkConstants.DefaultFolder);
            if (string.IsNullOrEmpty(toFid))
            {
                Log("无法创建中转文件夹，转存失败");
                return items;
            }

            // 转存失败（非容量类）的批次，循环结束后统一走免转存兜底。
            var failedBatches = new List<List<ShareFileItem>>();

            for (int i = 0; i < files.Count; i += 50)
            {
                ct.ThrowIfCancellationRequested();   // 每批转存前查一次 → 终止不必等整批跑完
                var batch = files.Skip(i).Take(50).ToList();
                var fids = batch.Select(f => f.Fid).ToList();
                var tokens = batch.Select(f => f.Token).ToList();
                List<string> newFids;
                try
                {
                    newFids = await transit.SaveShareAndGetFidsAsync(fids, tokens, toFid, _share.PwdId, _share.Stoken, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;   // 终止入队：原样上抛（否则会被下面的 catch 吞成"转存失败"继续跑）
                }
                catch (QuarkApiException ex) when (QuarkClient.IsCapacityMessage(ex.Message))
                {
                    // 容量不足：不用"continue 跳过这批"，而是整批降级 ——
                    // 容量满时后续每批都会失败，继续试只是浪费时间与请求额度。
                    throw new CapacityDowngradeException();
                }
                catch (Exception ex)
                {
                    // 原来转到一半失败（接口抖动、同名冲突、额度）这一批 50 个文件就没了，
                    Log("转存失败: " + ex.Message);
                    failedBatches.Add(batch);
                    continue;
                }

                if (newFids.Count > 0)
                {
                    // 🚨 转存**一旦成功就立刻登记待清理** —— 不能像原来那样等到本批循环
                    // 2026-12-20：连归属网盘一起记（"kind|fid"）。只记 fid 时批末清理
                    // 只能拿「当前激活」的客户端去删，下 UC 分享时激活着夸克就删错了家。
                    lock (_cleanupLock)
                    {
                        int cleanupKind = (int)_share.Kind;
                        foreach (var f in newFids)
                            _pendingCleanupFids.Add(cleanupKind + "|" + f);
                    }

                    ct.ThrowIfCancellationRequested();

                    // -> 白跑满 6 轮（0+1+1.5+2+2.5+3 = 10 秒）。改成只在取链失败时才回头校验。
                    var targets = new List<LinkTarget>();
                    for (int j = 0; j < newFids.Count; j++)
                    {
                        targets.Add(new LinkTarget
                        {
                            Fid = newFids[j],
                            Name = j < batch.Count ? batch[j].Name : newFids[j],
                        });
                    }
                    // 🚨 transit: true —— 这些 fid 在「转存用的中转文件夹」里，
                    // 归属**当前分享那一家**（夸克或 UC）的账号，必须用 TransitClient 取链。
                    var urlOf = await FetchUrlsWithRetryAsync(targets, fromShare: false, ct: ct, transit: true);

                    if (urlOf.Count == 0)
                    {
                        // 一个都没取到 -> 可能是转存没真正落盘，这时才做 ListDir 校验
                        ct.ThrowIfCancellationRequested();
                        newFids = await ResolveSavedFidsAsync(toFid, newFids);
                        if (newFids.Count == 0)
                        {
                            LogDetail("转存后校验：目标目录里找不到刚转存的文件，本批跳过");
                            continue;
                        }
                        targets = new List<LinkTarget>();
                        for (int j = 0; j < newFids.Count; j++)
                        {
                            targets.Add(new LinkTarget
                            {
                                Fid = newFids[j],
                                Name = j < batch.Count ? batch[j].Name : newFids[j],
                            });
                        }
                        urlOf = await FetchUrlsWithRetryAsync(targets, fromShare: false, ct: ct, transit: true);
                    }

                    for (int j = 0; j < newFids.Count && j < batch.Count; j++)
                    {
                        DownloadLink link;
                        if (urlOf.TryGetValue(newFids[j], out link))
                        {
                            var savedItem = new DownloadItem
                            {
                                Name = batch[j].Name, Size = batch[j].Size, Url = link.DownloadUrl, RelDir = batch[j].RelDir,
                                Md5 = link.Md5, Sha1 = link.Sha1, Sha256 = link.Sha256,
                                // 转存后要按"新 fid"取链，所以这里记的是转存后的 fid，不是分享里的
                                Fid = newFids[j], FromShare = false,
                                // 🚨 2026-11-03：原始链接 + 转存后 fid 都带上（续传兜底）
                                ShareUrl = _share.ShareUrl,
                                SavedFid = newFids[j],
                                // 🚨 2026-11-22：转存后仍是"这家网盘"的任务，换链要用对客户端
                                PanKind = _share.Kind,
                                AccountKey = ComputeAccountTag((int)_share.Kind),
                            };
                            // 2026-12-20：转存副本登记到**任务**（并落盘崩溃恢复日志），
                            // 删任务时 CleanupStoredForDestAsync 才找得到它。
                            NoteStored(savedItem, _share.Kind, newFids[j]);
                            items.Add(savedItem);
                        }
                        else
                            LogDetail("无直链: " + batch[j].Name);
                    }
                }
            }

            // 免转存兜底（2026-12-05）：只有「这家网盘本来就支持免转存直链」时才做 ——
            // 阿里/迅雷必须转存，没有这条路。失败也只记日志，绝不影响已转存成功的那部分。
            if (failedBatches.Count > 0)
            {
                if (!LinkRoutePolicy.SupportsNoSaveDirectLink(_share.Kind))
                {
                    Log("这 " + failedBatches.Count + " 批转存失败：" + PanUrlParser.DisplayNameOf(_share.Kind)
                        + " 必须先转存才能下载，请检查空间与登录态后重试。");
                }
                else
                {
                    int recovered = 0;
                    foreach (var batch in failedBatches)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            var alt = await NoSaveGetItemsAsync(batch, ct).ConfigureAwait(true);
                            if (alt != null && alt.Count > 0)
                            {
                                items.AddRange(alt);
                                recovered += alt.Count;
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            LogDetail("免转存兜底也失败: " + ex.Message);
                        }
                    }
                    Log("转存失败，已改走免转存：" + recovered + " 个文件（共 "
                        + failedBatches.Count + " 批）");
                }
            }
            return items;
        }


        private void LoadSettingsToUi()
        {
            // 置位期间控件赋值会触发 SelectionChanged/Click，必须挡住，
            // 否则会用"界面上的默认值"反向覆盖用户已保存的配置。
            _applyingSettings = true;
            try
            {
                // 🚨 2026-11-07：全局并发下拉已从设置页删除（只留「四网盘分别设置」按钮）。
                HddThreadsBox.SelectedIndex = HddPresetToIndex(_settings.HddMaxConcurrency);
                // 下拉必须显示**真正生效**的值：机械盘上无论配置写的是几，实际只跑 1 个，
                RefreshConcurrentBoxForDisk();
                OutDirBox.Text = _settings.OutDir;
                // 启动回填不算「改目录」：先记下来，之后发现变化才弹磁盘检测
                _lastDiskHintDir = _settings.OutDir;
                AutoCleanCheck.IsChecked = _settings.AutoClean;
                // 严格校验（默认关 = 快速校验）
                StrictVerifyCheck.IsChecked = _settings.StrictVerify;
                // 2026-11-01（用户拍板方案 B）：设置页「分片/缓存根目录」输入框已整块删除，
                SyncMaxTotalSpeedBox();
                CloseActionBox.SelectedIndex = (int)_settings.OnCloseButton;
                // 剪贴板自动解析（默认开）。注意这里**只回填控件**：真正的注册在窗口句柄
                // 建好之后由 AttachWindowHooks→ApplyClipboardListener 做。
                ClipboardAutoParseCheck.IsChecked = _settings.ClipboardAutoParse;
                // 跟随系统代理（默认关 = 直连）
                UseSystemProxyCheck.IsChecked = _settings.UseSystemProxy;
                // 链接池换链加速（默认关）：AltLinks >= 2 视为开启。
                // 两段单选必须显式各设一次，否则两段都不选中、滑块会停在错误位置。
                if (_settings.AltLinks >= 2)
                    LinkPoolOnRadio.IsChecked = true;
                else
                    LinkPoolOffRadio.IsChecked = true;
                // 外观主题：把配置里的选择回填到三个单选（_applyingSettings 已挡掉 Checked）
                SyncThemeRadios();
                // 速度档位（标准/输出/超载）：同样在 _applyingSettings 里回填，不回写配置。
                SyncSpeedTierRadios();
                // 2026-12-20：八段网盘选择器按配置回填显示值（_applyingSettings 已挡掉 Checked）。
                SyncPanThreadRadios();

                // 多网盘凭证回填。明文直接显示在输入框里 —— 它们只在本机、只给本机用户看，
                // 且落盘是加密的；这里再遮成圆点反而会让用户没法核对是否粘对。
                try
                {
                    UcCookieBox.Text = _settings.UcCookie ?? "";
                    // 回填：优先可续期的 refresh_token；只有短期令牌时带 at: 前缀显示，
                    // 让用户一眼看出"这条两小时后会失效"，而不是以为永久有效。
                    AliyunTokenBox.Text = !string.IsNullOrEmpty(_settings.AliyunRefreshToken)
                        ? _settings.AliyunRefreshToken
                        : (!string.IsNullOrEmpty(_settings.AliyunAccessToken)
                            ? "at:" + _settings.AliyunAccessToken
                            : "");
                    XunleiTokenBox.Text = _settings.XunleiPanToken ?? "";
                    // _settings.XunleiCaptchaToken 字段保留，只作为自动申请失败时的历史兜底。
                }
                catch
                {
                    // 回填的是设置页控件，旧布局里可能不存在；抛了之后各框保持 XAML 默认空值，_settings 本身不受影响，后面的 Refresh* 照常执行。
                }

                // 内嵌登录的可用性（运行时缺失时置灰按钮，不阻塞任何东西）
                RefreshUcRuntimeStatus();
                // 四张网盘卡的状态（已登录 / 凭证已保存 / 未登录）
                RefreshPanCards();
                // 🚨 2026-11-08 修「未登录冷启动时『当前状态』卡下面四行不显示」：
                RefreshPanStateList();
            }
            finally
            {
                _applyingSettings = false;
            }
            // 把「跟随系统代理」告知核心层（静态开关，影响之后新建的所有连接）。
            // ⚠️ 必须在**建 QuarkClient / 起下载之前**写进去，否则首批连接仍按旧值建。
            NetworkOptions.UseSystemProxy = _settings.UseSystemProxy;
            // 把诊断日志接进界面日志框：外部启动是否成功、ShellExecute 返回码多少，
            // 都要能看到 —— 否则每次失败都只能猜。
            ShellLaunch.Log = Log;
            // 探测本机播放器，供设置页展示 + 「打开」按钮选用
            RefreshPlayerStatus();
        }


        /// <summary>
        /// 2026-12-20：把配置里的 per-pan 连接数回填到八段选择器上。
        /// ⚠️ 这八段是「按下去开弹窗」的临时按钮（弹窗关闭即清选中，见 OpenPerPanThreadsDialog），
        /// 且同组 RadioButton 只允许一个选中 —— 所以这里**不回填 IsChecked**（保持全不选中），
        /// 「已配置 / 未配置」的显示值放进 ToolTip：非 0 = 用户显式配置过，0 = 未配置走默认。
        /// </summary>
        private void SyncPanThreadRadios()
        {
            SyncOnePanThreadRadio(PanThreadQuarkRadio, "夸克网盘", _settings.ThreadsQuark);
            SyncOnePanThreadRadio(PanThreadUcRadio, "UC 网盘", _settings.ThreadsUc);
            SyncOnePanThreadRadio(PanThreadAliyunRadio, "阿里云盘", _settings.ThreadsAliyun);
            SyncOnePanThreadRadio(PanThreadXunleiRadio, "迅雷云盘", _settings.ThreadsXunlei);
            SyncOnePanThreadRadio(PanThreadC139Radio, "移动云盘", _settings.ThreadsC139);
            SyncOnePanThreadRadio(PanThreadCtfileRadio, "城通网盘", _settings.ThreadsCtfile);
            SyncOnePanThreadRadio(PanThreadTianyiRadio, "天翼云盘", _settings.ThreadsTianyi);
            SyncOnePanThreadRadio(PanThreadPikPakRadio, "PikPak", _settings.ThreadsPikPak);
        }

        /// <summary>单段回填：只写 ToolTip，不动 IsChecked（理由见 SyncPanThreadRadios）。</summary>
        private static void SyncOnePanThreadRadio(RadioButton radio, string name, int configured)
        {
            if (radio == null) return;
            radio.ToolTip = configured > 0
                ? name + "：已配置 " + configured + " 路，点击调整"
                : name + "：未单独配置，按默认值跑，点击设置";
        }

        /// <summary>点四段网盘选择器的某一段：该段自己反色（RadioButton 模板）， 然后打开**这一家**的连接数弹窗。</summary>
        private void OnPerPanSegmentChecked(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            if (BlockSettingsWhenBusy(sender)) return;

            PanKind kind = PanKind.Quark;
            if (ReferenceEquals(sender, PanThreadUcRadio)) kind = PanKind.Uc;
            else if (ReferenceEquals(sender, PanThreadAliyunRadio)) kind = PanKind.Aliyun;
            else if (ReferenceEquals(sender, PanThreadXunleiRadio)) kind = PanKind.Xunlei;
            // 2026-12-20：第二条胶囊的新四家。不加判断会静默落进夸克分支（开错弹窗）。
            else if (ReferenceEquals(sender, PanThreadC139Radio)) kind = PanKind.C139;
            else if (ReferenceEquals(sender, PanThreadCtfileRadio)) kind = PanKind.Ctfile;
            else if (ReferenceEquals(sender, PanThreadTianyiRadio)) kind = PanKind.Tianyi;
            else if (ReferenceEquals(sender, PanThreadPikPakRadio)) kind = PanKind.PikPak;

            OpenPerPanThreadsDialog(kind);
        }

        /// <summary>四段选择器/弹窗里用的网盘全名。</summary>
        private static string PanThreadsNameOf(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return "UC 网盘";
                case PanKind.Aliyun: return "阿里云盘";
                case PanKind.Xunlei: return "迅雷云盘";
                case PanKind.C139: return "移动云盘";
                case PanKind.Ctfile: return "城通网盘";
                case PanKind.Tianyi: return "天翼云盘";
                case PanKind.PikPak: return "PikPak";
                default: return "夸克网盘";
            }
        }

        /// <summary>每家一句「为什么要这么设」的说明（与旧四家弹窗同一套文案）。</summary>
        private static string PanThreadsHintOf(PanKind kind)
        {
            switch (kind)
            {
                // 原来 UC / 阿里写的是「单 IP 总带宽约 7~8 MB/s」「单 IP 约 2.5 MB/s 硬限速」，
                case PanKind.Uc: return "单 IP 有总带宽限制，默认 256 路";
                case PanKind.Aliyun: return "单 IP 有总带宽限制，默认 64 路";
                case PanKind.Xunlei: return "16 路以上易 503，降到 8 路常常更快（默认 16 路）";
                // 2026-12-20 新四家：默认路数由引擎侧 DefaultThreadsFor 决定，这里不写死数字。
                case PanKind.C139: return "按连接限速，加连接基本有效（用默认即可）";
                case PanKind.Ctfile: return "免费档为服务端限速，加连接也突破不了上限（用默认即可）";
                case PanKind.Tianyi: return "单 IP 有总带宽限制，连接过多易被限流（用默认即可）";
                case PanKind.PikPak: return "境外接口延迟高，非会员服务端限速（用默认即可）";
                default: return "按连接限速，加连接线性有效（默认 512 路）";
            }
        }

        /// <summary>单家网盘连接数弹窗（2026-12-05 完全重做，四家共用）。</summary>
        private void OpenPerPanThreadsDialog(PanKind kind)
        {
            string name = PanThreadsNameOf(kind);
            string hintText = PanThreadsHintOf(kind);

            var dlg = new Window
            {
                Owner = this,
                Title = name + "连接数",
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            // 216 → 240：下拉框下面多了一行辅助说明（helper text），
            // 不加高度的话会把按钮行顶出窗口底部。
            DialogChrome.StyleWindow(dlg, 420, 268);
            // 白底：现代 modal 的内容区是「一张纸」，不是灰底上再摆一张白卡。
            var surface = TryFindResource("SurfaceBrush") as Brush;
            if (surface != null) dlg.Background = surface;

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 说明
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 表单
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 按钮

            var hint = new TextBlock
            {
                Text = hintText,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            Grid.SetRow(hint, 0);
            root.Children.Add(hint);

            int[] presets = kind == PanKind.Xunlei
                ? SpeedTier.VisiblePresets(XunleiThreadPresets, _settings.SpeedTier)
                : SpeedTier.VisiblePresets(ThreadPresets, _settings.SpeedTier);

            var form = new StackPanel { Margin = new Thickness(0, 20, 0, 0) };

            // 否则「512」与「512 条（默认）」的信息就丢了。
            var labelRow = new Grid();
            labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = "连接数",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            labelRow.Children.Add(label);

            var valueText = new TextBlock
            {
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            Grid.SetColumn(valueText, 1);
            labelRow.Children.Add(valueText);

            form.Children.Add(labelRow);

            int def = DefaultThreadsFor(kind);
            var labels = new List<string>(presets.Length);
            foreach (int v in presets) labels.Add(v.ToString());

            var picker = new GeZi.Controls.HorizontalWheelPicker { Margin = new Thickness(0, 6, 0, 0) };
            picker.SetItems(labels, PresetIndexIn(presets, ThreadsFor(kind)));
            form.Children.Add(picker);

            Action syncValueText = () =>
            {
                int i = picker.SelectedIndex;
                if (i < 0 || i >= presets.Length) { valueText.Text = ""; return; }
                valueText.Text = presets[i] + " 条" + (presets[i] == def ? "  ·  默认" : "");
            };
            syncValueText();

            // 2026-12-05 用户要求：把那句话放成下拉框的辅助说明（helper text）。
            var boxTip = new TextBlock
            {
                Text = "并非线程越多越快，大多时用默认即可",
                FontSize = 11.5,
                Margin = new Thickness(0, 8, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            };
            boxTip.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            form.Children.Add(boxTip);

            Grid.SetRow(form, 1);
            root.Children.Add(form);

            bool reverting = false;
            picker.SelectedIndexChanged += (s2, e2) =>
            {
                syncValueText();
                if (reverting) return;
                if (picker.SelectedIndex < 0 || picker.SelectedIndex >= presets.Length) return;
                int chosen = presets[picker.SelectedIndex];
                int prev = ThreadsFor(kind);

                // 夸克是按连接线性加速的（文件里写明），加连接基本只有收益；
                if (chosen > def && kind != PanKind.Quark)
                {
                    // 2026-12-22（用户）：文案改成正常弹窗话术 + 加「此后不再提示」，
                    // 按网盘分别记住：勾过的网盘不再弹，其它网盘照常弹。
                    bool skipped = _settings.ThreadRiskWarnSkipped != null
                        && _settings.ThreadRiskWarnSkipped.Contains(kind.ToString());
                    if (!skipped)
                    {
                        bool dontAsk;
                        var warn = AppDialog.ShowWithDontAsk(dlg,
                            "将「" + name + "」的单文件并发数从 " + def + " 调到 " + chosen + "。\n"
                            + "并发过高时，网盘可能限速甚至临时封禁，建议保持默认值。",
                            "确认调高并发数",
                            "仍然调高", "保持默认",
                            MessageBoxImage.Warning, out dontAsk);
                        if (warn != MessageBoxResult.OK)
                        {
                            // 回滚到调之前的值；回滚本身会再触发一次事件，用 reverting 挡掉。
                            reverting = true;
                            picker.SelectedIndex = PresetIndexIn(presets, prev);
                            reverting = false;
                            syncValueText();
                            return;
                        }
                        if (dontAsk)
                        {
                            if (_settings.ThreadRiskWarnSkipped == null)
                                _settings.ThreadRiskWarnSkipped = new List<string>();
                            if (!_settings.ThreadRiskWarnSkipped.Contains(kind.ToString()))
                                _settings.ThreadRiskWarnSkipped.Add(kind.ToString());
                            SettingsStore.Save(_settings);
                        }
                    }
                }

                WritePerPanThreads(kind, chosen);
            };

            // 分隔线 + 右对齐按钮：完成是实心主按钮，恢复默认是文字按钮。
            var footer = new StackPanel { Margin = new Thickness(0, 22, 0, 0) };
            var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 14) };
            divider.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
            footer.Children.Add(divider);

            var resetBtn = DialogChrome.SecondaryButton("恢复默认");
            resetBtn.ToolTip = "恢复成按这家服务端上限取好的默认值";
            var okBtn = new Button { Content = "完成", MinWidth = 88 };
            var primaryStyle = TryFindResource("PrimaryButton") as Style;
            if (primaryStyle != null) okBtn.Style = primaryStyle;
            okBtn.Click += (s2, e2) => { dlg.Close(); };

            resetBtn.Click += (s2, e2) =>
            {
                picker.SelectedIndex = PresetIndexIn(presets, DefaultThreadsFor(kind));
            };

            var btns = DialogChrome.ButtonRow(resetBtn, okBtn);
            footer.Children.Add(btns);
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            // 关闭弹窗后取消四段的选中：它只是「按下去开弹窗」的临时状态，
            // 不应留下一个永久反色的段（用户 2026-12-05 指出）。
            dlg.Closed += (s2, e2) =>
            {
                bool prev = _applyingSettings;
                _applyingSettings = true;
                try
                {
                    PanThreadQuarkRadio.IsChecked = false;
                    PanThreadUcRadio.IsChecked = false;
                    PanThreadAliyunRadio.IsChecked = false;
                    PanThreadXunleiRadio.IsChecked = false;
                    // 2026-12-20：第二条胶囊的新四家也要清，否则会留下一个永久反色的段。
                    PanThreadC139Radio.IsChecked = false;
                    PanThreadCtfileRadio.IsChecked = false;
                    PanThreadTianyiRadio.IsChecked = false;
                    PanThreadPikPakRadio.IsChecked = false;
                }
                finally
                {
                    _applyingSettings = prev;
                }
            };

            // 2026-12-06（用户要求）：弹窗开着的时候，电脑的 ← / → 就能调档位 ——
            dlg.PreviewKeyDown += (s2, e2) =>
            {
                if (picker.HandleNavigationKey(e2.Key)) e2.Handled = true;
            };

            dlg.Content = root;
            // 2026-12-06：按内容取高度 —— 写死 268 会在「完成」下面留一大片空白（用户截图指出）。
            DialogChrome.FitToContent(dlg, root, 420);
            dlg.ShowDialog();
        }


        /// <summary>写一个网盘的线程覆盖值并即时落盘 + 重建调度器。</summary>
        private void WritePerPanThreads(PanKind kind, int value)
        {
            switch (kind)
            {
                case PanKind.Uc: _settings.ThreadsUc = value; break;
                case PanKind.Aliyun: _settings.ThreadsAliyun = value; break;
                case PanKind.Xunlei: _settings.ThreadsXunlei = value; break;
                // 2026-12-20 新四家：0=未配置的语义不变，这里写的是用户显式选的值。
                case PanKind.C139: _settings.ThreadsC139 = value; break;
                case PanKind.Ctfile: _settings.ThreadsCtfile = value; break;
                case PanKind.Tianyi: _settings.ThreadsTianyi = value; break;
                case PanKind.PikPak: _settings.ThreadsPikPak = value; break;
                default: _settings.ThreadsQuark = value; break;
            }
            ApplySettings();
            // 弹窗里改完值，胶囊上的「已配置 N 路」提示跟着刷新。
            SyncPanThreadRadios();
        }


        // 🚨 语义是「**天花板**」不是「预设值」：
        // 🚨 颜色绝不能直接拿主题画刷：主题画刷是共享实例，可能已被 Freeze，
        private static readonly Color SpeedBoostColor = Color.FromRgb(0xD4, 0xA0, 0x17);      // 金
        private static readonly Color SpeedOverloadColor = Color.FromRgb(0xD9, 0x3F, 0x3F);   // 红

        /// <summary>档位单选被切换。写盘 → 夹掉四家超额值 → 重建调度器 → 动画换色。</summary>
        private void OnSpeedTierChanged(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;

            int tier;
            if (ReferenceEquals(sender, SpeedBoostRadio)) tier = SpeedTier.Boost;
            else if (ReferenceEquals(sender, SpeedOverloadRadio)) tier = SpeedTier.Overload;
            else if (ReferenceEquals(sender, SpeedStandardRadio)) tier = SpeedTier.Standard;
            else tier = SpeedTier.Normalize(_settings.SpeedTier);   // 不认识的来源 → 保持原档

            bool changed = SpeedTier.Normalize(_settings.SpeedTier) != tier;
            _settings.SpeedTier = tier;
            ApplySpeedTierVisual(true);
            if (!changed) return;

            // 切到更低档位时，四家里**已经配得比新天花板还高**的值必须夹下来，
            // 否则用户会以为「我选了标准，怎么还跑 4096」。
            int ceiling = SpeedTier.Ceiling(tier);
            bool clamped = false;
            if (_settings.ThreadsQuark > ceiling) { _settings.ThreadsQuark = ceiling; clamped = true; }
            if (_settings.ThreadsUc > ceiling) { _settings.ThreadsUc = ceiling; clamped = true; }
            if (_settings.ThreadsAliyun > ceiling) { _settings.ThreadsAliyun = ceiling; clamped = true; }
            if (_settings.ThreadsXunlei > ceiling) { _settings.ThreadsXunlei = ceiling; clamped = true; }
            // 2026-12-20：新四家同样要夹，否则切低档位后它们还会跑超额值。
            if (_settings.ThreadsC139 > ceiling) { _settings.ThreadsC139 = ceiling; clamped = true; }
            if (_settings.ThreadsCtfile > ceiling) { _settings.ThreadsCtfile = ceiling; clamped = true; }
            if (_settings.ThreadsTianyi > ceiling) { _settings.ThreadsTianyi = ceiling; clamped = true; }
            if (_settings.ThreadsPikPak > ceiling) { _settings.ThreadsPikPak = ceiling; clamped = true; }

            // 🚨 不回写 _settings.Threads（2026-11-07 红线）：它只是「未单独配置」时的回落基准，
            //    被 SpeedTier 的 ceiling 通过 MaxParallelFor 再夹一道就够了。

            SettingsStore.Save(_settings);
            // 捕获点 4/4：这条路径**不走** ApplySettings，而且上面刚夹过四个 per-pan 值 ——
            // 不重建快照的话 ThreadsFor 还会拿夹之前的旧值。
            RebuildPolicy();
            RecreateScheduler();
            // 2026-12-20：夹取可能改了新四家的值，胶囊提示也要跟着刷新（此路径不走 ApplySettings）。
            SyncPanThreadRadios();

            Log(string.Format("速度档位：{0}（{1}）", SpeedTier.Name(tier), SpeedTier.Hint(tier)));
            if (clamped)
                ShowIslandNotice(string.Format("已切到「{0}」，高于 {1} 条连接的网盘设置已自动降下来",
                    SpeedTier.Name(tier), ceiling));
        }

        /// <summary>把当前档位画到滑块上（首次赋值不做动画）。</summary>
        private void ApplySpeedTierVisual(bool animate)
        {
            if (SpeedThumb == null) return;

            int tier = SpeedTier.Normalize(_settings.SpeedTier);

            if (tier != SpeedTier.Boost && tier != SpeedTier.Overload)
            {
                // 标准档：从金/红切回来时先走一次 200ms 过渡，
                // 结束后把 Background 交还给 DynamicResource（之后换肤无需任何回调）。
                Color std = SpeedStandardThumbColor();
                var cur = SpeedThumb.Background as SolidColorBrush;
                if (animate && cur != null && !cur.IsFrozen && cur.Color != std)
                {
                    cur.BeginAnimation(SolidColorBrush.ColorProperty, null);
                    var fade = new ColorAnimation
                    {
                        From = cur.Color,
                        To = std,
                        Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                        FillBehavior = FillBehavior.Stop,
                    };
                    fade.Completed += (s, e) =>
                    {
                        SpeedThumb.BeginAnimation(Border.BackgroundProperty, null);
                        SpeedThumb.SetResourceReference(Border.BackgroundProperty, "SpeedStandardThumbBrush");
                    };
                    cur.BeginAnimation(SolidColorBrush.ColorProperty, fade);
                    return;
                }
                SpeedThumb.BeginAnimation(Border.BackgroundProperty, null);
                SpeedThumb.SetResourceReference(Border.BackgroundProperty, "SpeedStandardThumbBrush");
                return;
            }

            Color target = tier == SpeedTier.Boost ? SpeedBoostColor : SpeedOverloadColor;
            Color from = SpeedStandardThumbColor();
            var brush = SpeedThumb.Background as SolidColorBrush;
            if (brush != null && !brush.IsFrozen) from = brush.Color;

            if (!animate || from == target)
            {
                SpeedThumb.BeginAnimation(Border.BackgroundProperty, null);
                SpeedThumb.Background = new SolidColorBrush(target);
                return;
            }

            // 金/红是与主题无关的强调色：自己持有一个可动画的画刷，
            // 动画结束后回写 base value（与原来 FillBehavior=Stop 的理由相同）。
            var own = new SolidColorBrush(from);
            SpeedThumb.BeginAnimation(Border.BackgroundProperty, null);
            SpeedThumb.Background = own;
            var anim = new ColorAnimation
            {
                From = from,
                To = target,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                FillBehavior = FillBehavior.Stop,
            };
            anim.Completed += (s, e) =>
            {
                own.BeginAnimation(SolidColorBrush.ColorProperty, null);
                own.Color = target;
            };
            own.BeginAnimation(SolidColorBrush.ColorProperty, anim);
        }

        /// <summary>从主题资源里取“标准”档滑块当前主题的底色（不保留引用）。</summary>
        private Color SpeedStandardThumbColor()
        {
            var b = TryFindResource("SpeedStandardThumbBrush") as SolidColorBrush;
            return b != null ? b.Color : Color.FromRgb(0xFF, 0xFF, 0xFF);
        }

        /// <summary>把配置里的档位回填到三个单选上（不触发 OnSpeedTierChanged）。</summary>
        private void SyncSpeedTierRadios()
        {
            int tier = SpeedTier.Normalize(_settings.SpeedTier);
            bool prev = _applyingSettings;
            _applyingSettings = true;
            try
            {
                SpeedStandardRadio.IsChecked = tier == SpeedTier.Standard;
                SpeedBoostRadio.IsChecked = tier == SpeedTier.Boost;
                SpeedOverloadRadio.IsChecked = tier == SpeedTier.Overload;
            }
            finally
            {
                _applyingSettings = prev;
            }
            // 回填时不做动画：窗口刚起来，动画只会让人以为"刚才变了什么"。
            ApplySpeedTierVisual(false);
        }

        /// <summary>全场总速上限变更（0 = 不限，其余是 KB/s 档位）。</summary>
        private void OnMaxTotalSpeedChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_applyingSettings) return;
            int idx = MaxTotalSpeedBox.SelectedIndex;
            if (idx < 0 || idx >= MaxTotalSpeedPresets.Length) idx = 0;
            _settings.MaxTotalSpeedKb = MaxTotalSpeedPresets[idx];

            // 🚨 2026-12-04（审计发现）：这里原来**只改内存** —— 既不落盘，也不走
            // 其余设置项都走 ApplySettings → SettingsStore.Save，这里必须自己补。
            try
            {
                SettingsStore.Save(_settings);
                // 捕获点 3/4：这条路径**不走** ApplySettings，漏了就是「限速改了不生效」。
                RebuildPolicy();
                LogDetail("全局限速已保存：" + (MaxTotalSpeedPresets[idx] > 0
                    ? MaxTotalSpeedPresets[idx] + " KB/s" : "不限")
                    + "（对下一批任务生效）");
            }
            catch (Exception ex)
            {
                LogDetail("保存全局限速失败: " + ex.Message);
            }
        }

        /// <summary>把配置里的总速上限回填到下拉框（不触发 OnMaxTotalSpeedChanged）。</summary>
        private void SyncMaxTotalSpeedBox()
        {
            int kb = _settings.MaxTotalSpeedKb;
            int best = 0, bestDiff = int.MaxValue;
            for (int i = 0; i < MaxTotalSpeedPresets.Length; i++)
            {
                int diff = Math.Abs(MaxTotalSpeedPresets[i] - kb);
                if (diff < bestDiff) { bestDiff = diff; best = i; }
            }

            bool prev = _applyingSettings;
            _applyingSettings = true;
            try
            {
                MaxTotalSpeedBox.SelectedIndex = best;
            }
            finally
            {
                _applyingSettings = prev;
            }
        }

        /// <summary>上一次提示过介质判定的下载目录；null = 还没有记录（启动回填阶段不弹窗）。</summary>
        private string _lastDiskHintDir;

        /// <summary>下载目录变了就告诉用户「这块盘是什么」（用户 2026-11-22 要求）。</summary>
        private void HintDiskMediaIfOutDirChanged()
        {
            string dir = _settings?.OutDir;
            if (string.Equals(_lastDiskHintDir, dir, StringComparison.OrdinalIgnoreCase)) return;

            bool firstTime = _lastDiskHintDir == null;
            _lastDiskHintDir = dir;
            if (firstTime || string.IsNullOrEmpty(dir)) return;

            try
            {
                var kind = DiskMedia.DetectForPath(dir);
                bool usb = DiskMedia.IsUsbAttached(dir);
                string media = DiskMedia.Describe(kind) + (usb ? "，走 USB 总线" : "");

                AppDialog.Show(this,
                    // 2026-12-04（T52）：原来这里写「落盘方式：共写（先按大小预分配，再分段写入）」——
                    "下载目录已改为：" + dir + Environment.NewLine
                        + "检测到：" + media + Environment.NewLine
                        + "写入方式：自动，按文件大小分段写入（不需要选择模式）。",
                    "磁盘检测", MessageBoxButton.OK);
            }
            catch (Exception ex)
            {
                // 提示失败绝不能影响改目录本身
                LogDetail("磁盘检测提示失败：" + ex.Message);
            }
        }

        /// <summary>在一组候选档位里找与 最接近的下标。</summary>
        private static int PresetIndexIn(int[] presets, int value)
        {
            if (presets == null || presets.Length == 0) return 0;
            int best = 0;
            int bestDiff = int.MaxValue;
            for (int i = 0; i < presets.Length; i++)
            {
                int d = Math.Abs(presets[i] - value);
                if (d < bestDiff)
                {
                    bestDiff = d;
                    best = i;
                }
            }
            return best;
        }


        /// <summary>设置改为**即时生效**，不再有「保存设置」按钮。</summary>
        private void OnSettingChanged(object sender, RoutedEventArgs e)
        {
            if (_applyingSettings) return;
            ApplySettings();
        }


        /// <summary>按当前下载目录的盘型刷新「同时下载任务数」下拉：显示**生效值**（机械盘 = 1）， 机械盘上直接禁用，并把原因写进 ToolTip。</summary>
        private void RefreshConcurrentBoxForDisk()
        {
            bool prev = _applyingSettings;
            _applyingSettings = true;
            try
            {
                int eff = EffectiveConcurrentTasks();
                if (eff < 1) eff = 1;
                if (eff > 3) eff = 3;
                if (ConcurrentBox != null) ConcurrentBox.SelectedIndex = eff - 1;

                bool hdd = false;
                try
                {
                    hdd = _settings != null && !string.IsNullOrEmpty(_settings.OutDir)
                        && GeZi.DownloadEngine.Storage.DiskMedia.TreatsAsHdd(_settings.OutDir);
                }
                catch
                {
                    // 探测失败：保持下拉可用，实际调度已由 EffectiveConcurrentTasks 兜底
                }

                if (ConcurrentBox != null)
                {
                    // 2026-12-05 用户要求：**不要禁用**。一个点不开的下拉会让人以为界面坏了；
                    // 允许展开看选项，选完再改回 1 并用灵动岛说明原因（见 OnGuardedSettingChanged）。
                    ConcurrentBox.IsEnabled = true;
                    ConcurrentBox.ToolTip = hdd
                        ? "目标盘是机械硬盘：同时只能跑 1 个任务（磁头在多个文件之间来回寻道，并发越高越慢）。"
                        : "同时跑几个任务。固态盘最多 3 个，再多总速也不会涨。";
                }
            }
            finally
            {
                _applyingSettings = prev;
            }
        }


        /// <summary>机械盘上「同时下载任务数」被锁在 1：下拉可以展开，但选完会被改回去。</summary>
        private bool IsConcurrentLockedToHdd()
        {
            try
            {
                return _settings != null && !string.IsNullOrEmpty(_settings.OutDir)
                    && GeZi.DownloadEngine.Storage.DiskMedia.TreatsAsHdd(_settings.OutDir);
            }
            catch
            {
                // 探测失败按未锁定处理：不要因为一次探测异常就把用户的选择吞掉
                return false;
            }
        }


        /// <summary>把「机械盘连接上限」的字节档位映射成下拉框索引（取最接近的档）。</summary>
        private static int HddPresetToIndex(int threads)
        {
            int best = 3, bestDiff = int.MaxValue;
            for (int i = 0; i < HddThreadPresets.Length; i++)
            {
                int diff = Math.Abs(HddThreadPresets[i] - threads);
                if (diff < bestDiff) { bestDiff = diff; best = i; }
            }
            return best;
        }


        /// <summary>文本框里按回车 = 立刻生效（不必先点别处）。</summary>
        private void OnSettingKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            if (_applyingSettings) return;
            ApplySettings();
            e.Handled = true;
        }


        /// <summary>从界面读取全部设置项 → 落盘 → 重建调度器。</summary>
        private void ApplySettings()
        {
            try
            {
                // 2026-11-02：下拉选择，索引 + 1 = 并发数；空选时回落默认 3。
                int conc = ConcurrentBox.SelectedIndex >= 0 ? ConcurrentBox.SelectedIndex + 1 : 3;

                // 🚨 2026-11-07：**不再写 `_settings.Threads`**。

                if (conc < 1) conc = 1;
                if (conc > 3) conc = 3;   // 2026-12-05 用户要求：上限从 6 收到 3
                // 否则用户以后把下载目录换回固态盘，会发现并发莫名其妙变成了 1。
                bool concHdd = false;
                try
                {
                    string probeDir = NormalizeDir(OutDirBox.Text);
                    concHdd = !string.IsNullOrEmpty(probeDir)
                        && GeZi.DownloadEngine.Storage.DiskMedia.TreatsAsHdd(probeDir);
                }
                catch
                {
                    // 探测失败：按普通路径写入，实际调度已由 EffectiveConcurrentTasks 兜底
                }
                if (!concHdd) _settings.ConcurrentTasks = conc;

                // ⚠️ 必须规范化：用户手输的可能是 `C:/a/b`（正斜杠），
                _settings.OutDir = NormalizeDir(OutDirBox.Text);
                // 🚨 用户把输入框清空 → 存成空串 → 之后 Path.Combine("", 子目录) 是相对路径，
                if (string.IsNullOrEmpty(_settings.OutDir))
                {
                    _settings.OutDir = Path.Combine(Util.GetDownloadsFolder(), "鸽子下载");
                    OutDirBox.Text = _settings.OutDir;
                }
                _settings.AutoClean = AutoCleanCheck.IsChecked == true;
                _settings.StrictVerify = StrictVerifyCheck.IsChecked == true;
                // 2026-11-01（方案 B）：输入框已删除，这里不再取值、不再改写 PartsRoot，
                int hddIdx = HddThreadsBox.SelectedIndex;
                if (hddIdx < 0 || hddIdx >= HddThreadPresets.Length) hddIdx = 2;   // 默认 32（数组第 3 项，2026-12-04 拍板）
                _settings.HddMaxConcurrency = HddThreadPresets[hddIdx];
                // 全场总速上限（0 = 不限）：下拉索引 → KB/s。
                int speedIdx = MaxTotalSpeedBox.SelectedIndex;
                if (speedIdx < 0 || speedIdx >= MaxTotalSpeedPresets.Length) speedIdx = 0;
                _settings.MaxTotalSpeedKb = MaxTotalSpeedPresets[speedIdx];
                _settings.OnCloseButton = (CloseAction)Math.Max(0,
                    Math.Min(2, CloseActionBox.SelectedIndex));

                // 多网盘凭证：手动粘贴，落盘时由 SettingsStore 统一 DPAPI 加密。
                // 用 try 兜住 —— 这几个控件在旧布局里可能不存在，不能因为一个 null 就丢掉整次保存。
                try
                {
                    _settings.UcCookie = (UcCookieBox.Text ?? "").Trim();
                    {
                        // 允许用户在框里贴 at:… （短期令牌）或 rt:… / 裸 refresh_token。
                        string aliRaw = (AliyunTokenBox.Text ?? "").Trim();
                        if (aliRaw.StartsWith("at:", StringComparison.Ordinal))
                        {
                            _settings.AliyunAccessToken = aliRaw.Substring(3);
                            _settings.AliyunRefreshToken = "";
                        }
                        else
                        {
                            _settings.AliyunRefreshToken = aliRaw.StartsWith("rt:", StringComparison.Ordinal)
                                ? aliRaw.Substring(3)
                                : aliRaw;
                            _settings.AliyunAccessToken = "";
                        }
                    }
                    _settings.XunleiPanToken = (XunleiTokenBox.Text ?? "").Trim();
                    // x-captcha-token 输入框已删除，这里不再写 _settings.XunleiCaptchaToken：
                    // 自动申请的 token 由 XunleiClient 内部持有，不落盘（临时、5 分钟过期）。
                }
                catch
                {
                    // 注释写明这几个控件在旧布局里可能不存在；读不到时剩余凭证字段保持 Load 出来的旧值，紧接着的 SettingsStore.Save 不会把已存凭证写空。
                }

                SettingsStore.Save(_settings);
                // 捕获点 2/4：绝大多数设置项走这里。
                RebuildPolicy();
                RecreateScheduler();
                // 目录可能刚变（机械盘 ↔ 固态盘），并发下拉要跟着换成新的生效值/禁用态
                RefreshConcurrentBoxForDisk();
                // 2026-12-06：播放器卡的机械盘遮罩也要跟着换盘动 —— 换到固态盘就得立刻恢复可用。
                RefreshPlayerHddMask();
                // 凭证可能刚被粘贴或清空 → 四张网盘卡的状态跟着变
                RefreshPanCards();

                // 🚨 2026-11-07：日志改用**各网盘实际生效值**，不再报那个已被删除的全局值。
                //    这样用户改完设置看日志就能直接核对「我设的到底生效没有」。
                // 2026-12-20：四家扩八家，日志把新四家的实际生效值一并报出来。
                Log(string.Format(
                    "设置已生效（并发：夸克 {0} / UC {1} / 阿里 {2} / 迅雷 {3} / 移动 {4} / 城通 {5} / 天翼 {6} / PikPak {7} 路，同时下载 {8} 个）",
                    ThreadsFor(PanKind.Quark), ThreadsFor(PanKind.Uc),
                    ThreadsFor(PanKind.Aliyun), ThreadsFor(PanKind.Xunlei),
                    ThreadsFor(PanKind.C139), ThreadsFor(PanKind.Ctfile),
                    ThreadsFor(PanKind.Tianyi), ThreadsFor(PanKind.PikPak), conc));
            }
            catch (Exception ex)
            {
                Log("设置保存失败：" + ex.Message);
            }
        }
    }
}
