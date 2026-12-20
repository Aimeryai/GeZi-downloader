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
using GeZi.DownloadEngine.Planning;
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

        /// <summary>取当前账号网盘里这些文件的直链。</summary>
        /// <summary>取当前账号网盘里这些文件的直链。</summary>
        private async Task<IReadOnlyList<DownloadLink>> OwnLinksAsync(IList<PanFileEntry> files)
        {
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();

            var targets = new List<LinkTarget>(files.Count);
            foreach (var f in files)
                targets.Add(new LinkTarget { Fid = f.Fid, Token = f.Token ?? "", Name = f.Name ?? "" });

            if (OwnIsQuarkLike)
                return await LinkFetchGateway.FetchQuarkOwnAsync(_panAccount.Client, targets).ConfigureAwait(true);

            if (_panAccount.OwnProvider == null)
                throw new InvalidOperationException(ActivePanDisplayName + " 客户端未就绪，请重新登录。");
            var links = await LinkFetchGateway
                .FetchProviderOwnAsync(_panAccount.OwnProvider, targets).ConfigureAwait(true);
            PersistProviderToken();      // 同上：取直链同样会走换 token
            return links;
        }



        /// <summary>内存日志队列上限（2026-12-04，针对「内存占用过高」）。</summary>
        private const int MaxQueuedLogLines = 20000;

        private void EnqueueLog(string msg, bool detail)
        {
            try
            {
                string text = DateTime.Now.ToString("HH:mm:ss") + "  " + msg;
                // 诊断级：引擎的分片级噪音 —— 连「详细」视图都不显示，只落盘进诊断包。
                bool summaryLine = msg != null && msg.StartsWith("（同类", StringComparison.Ordinal);
                LogLevel level = summaryLine ? LogLevel.Trace : LogClassify.Of(msg, detail);
                bool trace = level == LogLevel.Trace;

                // 🚨🚨 2026-12-05：**先落盘，再判队列容量**。
                // 界面可以丢行（防止内存堆积），磁盘一行都不能少。
                FileLog.Write(level, text);

                if (_logQueue.Count >= MaxQueuedLogLines)
                {
                    // 只提示一次：再入队一条「已丢弃」反而会继续撑大队列。
                    if (Interlocked.Exchange(ref _logQueueOverflowNotified, 1) == 0)
                    {
                        _logQueue.Enqueue(new LogLine
                        {
                            Text = DateTime.Now.ToString("HH:mm:ss") + "  [警告] 界面日志过多，已暂停显示新行"
                                + "（完整日志仍在 GeZi.log 与诊断包里）",
                            Detail = false,
                            Trace = false,
                        });
                    }
                    return;
                }

                _logQueue.Enqueue(new LogLine
                {
                    Text = text,
                    Detail = detail,
                    Trace = trace,
                });
            }
            catch
            {
                // 落盘一路由 FileLog.Write 自己兜底；这里吞的是分级/入队异常，
                // 该行界面日志会丢，下载主流程不受影响。
            }
        }


        /// <summary>进入「入队中」（**可终止**）。</summary>
        /// <returns>false = 本次点击**不应开始新的入队** —— 要么已在入队（本次点击已被当作 「终止」处理并触发了取消），要么按钮正被别的加载态占用（拒绝重入）。</returns>
        private bool BeginEnqueue(Button btn)
        {
            if (_enqueueCts != null)
            {
                // 已在入队 → 再点一次 = 终止
                RequestCancelEnqueue();
                return false;
            }

            // 按钮正显示别的加载态（如「解析中」）→ 拒绝重入
            if (btn != null && _busyButtons.Contains(btn)) return false;

            _enqueueCts = new CancellationTokenSource();
            _enqueueBusyBtn = btn;
            if (btn != null)
                BeginBusy(btn, EnqueueBusyText, cancelable: true);
            return true;
        }


        /// <summary>请求终止当前「入队」流程。</summary>
        private void RequestCancelEnqueue()
        {
            try
            {
                LogDetail("正在终止入队…");
                _enqueueCts?.Cancel();
                // 立刻给用户反馈：按钮文案改「正在终止…」并**收回可点**
                // （否则用户在流程退干净之前连点会反复触发 Cancel）。
                if (_enqueueBusyBtn != null && _busyButtons.Contains(_enqueueBusyBtn))
                {
                    _enqueueBusyBtn.Content = UiBusy.BuildContent("正在终止…", _enqueueBusyBtn);
                    _enqueueBusyBtn.IsHitTestVisible = false;
                }
            }
            catch
            {
                // LogDetail 走 EnqueueLog 自带 try/catch 不会抛，所以 _enqueueCts.Cancel 一定执行；按钮文案只是即时反馈，EndEnqueueAsync 收尾时还会再还原。
            }
        }


        /// <summary>退出「入队中」态：清掉取消源并把按钮还原（保证至少显示 MinBusyMs）。</summary>
        private async Task EndEnqueueAsync(Button btn, long startedTicks)
        {
            try { _enqueueCts?.Dispose(); } catch { /* CancellationTokenSource.Dispose 失败只意味着内部计时器/等待句柄晚一点回收；下一行无条件清空 _enqueueCts，入队状态照常退出。 */ }
            _enqueueCts = null;
            _enqueueBusyBtn = null;
            await EndBusyAsync(btn, startedTicks);
        }


        // ---------------- 分享解析 ----------------

        /// <summary>「分享链接」输入框右侧的一键清空（×）。</summary>
        private void OnClearLinkBox(object sender, RoutedEventArgs e)
        {
            try
            {
                LinkBox.Clear();
                LinkBox.Focus();   // 清空后把焦点还回去，方便直接粘贴下一条
            }
            catch
            {
                // 清空只动输入框本身，失败时框里还是原文、用户可自行删；按钮与解析状态都不依赖这一步。
            }
        }


        /// <summary>用户常把夸克分享的**整段文案**粘进来，形如： 「我用夸克网盘给你分享了「xxx.pdf」，点击链接或复制整段内容，打开「夸克APP」即可获取。</summary>
        private void OnLinkBoxPasting(object sender, DataObjectPastingEventArgs e)
        {
            try
            {
                if (!e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText))
                    return;
                string text = e.SourceDataObject.GetData(DataFormats.UnicodeText) as string;
                if (string.IsNullOrEmpty(text))
                    return;

                // 先尝试从文案里**原样抠出 URL**（保留 fid / 查询串等），比按 PwdId 重建更保真。
                var m = Regex.Match(text, @"https?://[^\s""'<>）】\]]+");
                string url = null;
                if (m.Success && m.Value.IndexOf("/s/", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    url = m.Value;
                }
                else
                {
                    // 退路：按解析出的 PwdId 重建（应对"只有纯文本、URL 被截断"等情况）
                    var info = ShareUrlParser.Parse(text);
                    if (!string.IsNullOrEmpty(info.PwdId))
                        url = "https://pan.quark.cn/s/" + info.PwdId;
                }

                if (string.IsNullOrEmpty(url))
                    return;   // 不是分享链接 → 原样粘贴，别动用户的东西

                // 用替换后的数据对象覆盖本次粘贴内容
                e.DataObject = new DataObject(DataFormats.UnicodeText, url);

                // 文案里带提取码时顺手填上（用户看得见"用了什么码"，解析失败时好排查）
                // 🚨 2026-11-15：以前**只**用夸克/UC 的 ShareUrlParser 提取提取码，
                string pastedPasscode = "";
                var info2 = ShareUrlParser.Parse(text);
                if (!string.IsNullOrEmpty(info2.Passcode))
                    pastedPasscode = info2.Passcode;
                else
                {
                    var panInfo = PanUrlParser.Parse(text);
                    if (panInfo != null && !string.IsNullOrEmpty(panInfo.Passcode))
                        pastedPasscode = panInfo.Passcode;
                }
                if (!string.IsNullOrEmpty(pastedPasscode) && string.IsNullOrEmpty(PassBox.Text.Trim()))
                    PassBox.Text = pastedPasscode;
            }
            catch { /* 粘贴绝不因为这里出错而失败 */ }
        }


        /// <summary>拆开迅雷内嵌登录返回的打包记录，把 refresh_token / sub / device_id / captcha_token 分别存进设置，只把 access_token 交给界面与登录流程。</summary>
        private string ConsumeXunleiRecord(string record)
        {
            string at, rt, sub, dev, cap;
            if (!XunleiProtocol.TryParseRecord(record, out at, out rt, out sub, out dev, out cap))
                return record;

            if (!string.IsNullOrEmpty(rt))
                _settings.XunleiWebRefreshToken = rt;
            if (!string.IsNullOrEmpty(sub))
                _settings.XunleiWebSub = sub;
            if (!string.IsNullOrEmpty(dev))
                _settings.XunleiWebDeviceId = dev;
            if (!string.IsNullOrEmpty(cap))
                _settings.XunleiCaptchaToken = cap;

            if (!string.IsNullOrEmpty(rt))
                LogDetail("[登录] 迅雷网页登录已取到 refresh_token，之后可自动续期，无需反复扫码。");
            else
                LogDetail("[登录] 迅雷网页登录未取到 refresh_token（网页可能尚未完成登录），到期后需重新扫码。");

            return at;
        }


        /// <summary>取一页目录（分享模式 / 网盘模式走各自接口）。</summary>
        private Task<QuarkClient.DirPage> FetchDirPageAsync(string fid, int page)
        {
            // 与当前解析的分享属于哪家无关。必须放在 UsesProvider 判断之前，
            // 否则解析过 UC 分享后切到「我的网盘」会跑到分享接口上去。
            if (!ShareMode)
                return OwnListDirPageAsync(fid, page);

            // 分享模式下的非夸克网盘：走 IPanProvider。这些客户端的 ListShareAsync
            if (UsesProvider)
                return FetchOtherPanDirPageAsync(fid, page);

            return ShareClient.ShareDetailPageAsync(_share.PwdId, _share.Stoken, fid, page);
        }


        /// <summary>非夸克网盘的目录页：一次性取完，转成夸克的条目类型交给界面。</summary>
        private async Task<QuarkClient.DirPage> FetchOtherPanDirPageAsync(string fid, int page)
        {
            var one = new QuarkClient.DirPage();
            if (page > 1)
                return one;     // 已经把整份目录取回来了，没有第二页

            if (_share.Provider == null || _share.ShareRef == null)
                throw new InvalidOperationException("多网盘客户端未就绪。");

            var entries = await _share.Provider.ListShareAsync(_share.ShareRef, fid)
                .ConfigureAwait(false);

            // 字段搬运统一走 Core 的 PanEntryMapper（可被自测覆盖）
            one.Items.AddRange(PanEntryMapper.ToQuarkEntries(entries));
            one.HasMore = false;
            return one;
        }


        /// <summary>把下一批（ 条）放进列表。</summary>
        private void RevealNextBatch()
        {
            if (_curDir == null) return;
            int from = _curDir.RevealCount;
            int to = Math.Min(from + DirRevealSize, _curDir.Items.Count);
            if (to <= from) return;

            var freshDirs = new List<ShareFileItem>();
            for (int i = from; i < to; i++)
            {
                var it = _curDir.Items[i];
                _files.Add(it);
                if (it.IsDir) freshDirs.Add(it);
            }
            _curDir.RevealCount = to;

            // 只给"刚露出来这几个文件夹"算大小：几千个目录不可能都算，
            // 而且用户还没滚到的那些他根本看不见。
            QueueDirSizeScan(freshDirs);
        }


        /// <summary>递归求和：文件夹 = 所有子孙文件字节数之和。</summary>
        /// <param name="takeBudget">每发一次请求调一次；返回 false 表示预算耗尽，停止下钻。</param>
        /// <param name="ctx">本轮扫描的上下文快照。每进一层都比对一次：用户中途切网盘/退出分享时立刻停手， 绝不拿新客户端去请求旧 fid（那会报 file_not_found / guest missing pwd_id）。</param>
        private async Task<long> SumDirAsync(string fid, CancellationToken ct, Func<bool> takeBudget,
            DirSizeScanContext ctx = null)
        {
            if (string.IsNullOrEmpty(fid) || ct.IsCancellationRequested) return 0;
            if (ctx != null && !IsDirSizeContextCurrent(ctx)) return 0;

            long cached;
            if (_dirSizeCache.TryGetValue(DirSizeKey(fid), out cached)) return cached;
            if (!takeBudget()) return 0;

            // 非夸克网盘：目录大小求和也要走 provider，否则会拿夸克客户端去请求，
            List<QuarkFileEntry> items;
            if (!ShareMode)
            {
                items = new List<QuarkFileEntry>(await OwnListDirAsync(fid).ConfigureAwait(true));
            }
            else if (UsesProvider)
            {
                var page = await FetchOtherPanDirPageAsync(fid, 1).ConfigureAwait(true);
                items = page.Items;
            }
            else
            {
                items = await ShareClient.ShareDetailAsync(_share.PwdId, _share.Stoken, fid);
            }

            long sum = 0;
            foreach (var it in items)
            {
                if (ct.IsCancellationRequested) return sum;
                if (ctx != null && !IsDirSizeContextCurrent(ctx)) return sum;
                if (it.IsDir)
                    sum += await SumDirAsync(it.Fid, ct, takeBudget, ctx);
                else
                    sum += it.Size;
            }
            // 上下文变了就不要写缓存：那会把旧网盘的结果记到新账号名下
            if (ctx == null || IsDirSizeContextCurrent(ctx))
                _dirSizeCache[DirSizeKey(fid)] = sum;
            return sum;
        }


        /// <summary>「免转存下载」：**不往自己网盘写中转文件**，直接从分享取链下载。</summary>
        /// <remarks>
        /// 用户要求：「右键解析后的文件应该会有免转存下载选项」。
        /// 原来这个能力是**隐式**的 —— 登录状态下默认走「转存→取直链」（更稳定，但会
        /// 往你网盘写一份、占用空间、还会留下中转垃圾），只有未登录或网盘容量不足时
        /// 才自动降级为免转存。现在给它一个显式入口。
        /// </remarks>
        private async void OnDownloadSelectedNoSave(object sender, RoutedEventArgs e)
        {
            if (!ShareMode)
            {
                Log("「免转存下载」只在分享模式下可用（网盘文件无需转存）。");
                return;
            }
            if (!RequireLogin("下载")) return;
            long t0 = BusyClock();
            if (!BeginEnqueue(DownloadSelBtn)) return;
            try
            {
                await StartDownloadAsync(
                    FileList.SelectedItems.Cast<ShareFileItem>().ToList(), _enqueueCts.Token,
                    forceNoSave: true);
            }
            catch (OperationCanceledException)
            {
                Log("已终止入队（未加入任何下载任务）。");
            }
            finally
            {
                await EndEnqueueAsync(DownloadSelBtn, t0);
            }
        }


        private async void OnDownloadSelected(object sender, RoutedEventArgs e)
        {
            if (!RequireLogin("下载")) return;
            // 下载前要先递归展开目录 + 取直链（网络）→ 按钮就地变成"入队中…"
            // 入队期间按钮保持可点：再点一次 = 终止（见 BeginEnqueue）。
            long t0 = BusyClock();
            if (!BeginEnqueue(DownloadSelBtn)) return;
            try
            {
                await StartDownloadAsync(
                    FileList.SelectedItems.Cast<ShareFileItem>().ToList(), _enqueueCts.Token);
            }
            catch (OperationCanceledException)
            {
                Log("已终止入队（未加入任何下载任务）。");
            }
            finally
            {
                await EndEnqueueAsync(DownloadSelBtn, t0);
            }
        }


        private async void OnDownloadAll(object sender, RoutedEventArgs e)
        {
            if (!RequireLogin("下载")) return;
            long t0 = BusyClock();
            if (!BeginEnqueue(DownloadAllBtn)) return;
            try
            {
                await StartDownloadAsync(_files.ToList(), _enqueueCts.Token);
            }
            catch (OperationCanceledException)
            {
                Log("已终止入队（未加入任何下载任务）。");
            }
            finally
            {
                await EndEnqueueAsync(DownloadAllBtn, t0);
            }
        }


        // ---------------- 获取直链（导出对话框） ----------------

        /// <summary>「获取直链」—— 取到链接后弹出对话框，**上方**给出三种导出格式按钮： aria2c 命令 / curl 命令 / 纯直链；点任一个即按该格式导出（写文件 + 剪贴板）。</summary>
        private async void OnFetchLinks(object sender, RoutedEventArgs e)
        {
            if (!RequireLogin("获取直链")) return;
            var selected = FileList.SelectedItems.Cast<ShareFileItem>().ToList();
            if (selected.Count == 0)
            {
                Log("没有选中任何文件");
                return;
            }

            // 取直链是"每个文件一次网络请求"，可能要好几秒；而且取完还要弹窗 ——
            long t0 = BusyClock();
            if (!BeginBusy(FetchLinksBtn, "获取中")) return;
            SetBusy(true);
            try
            {
                var files = await CollectFilesAsync(selected, "", 0);
                if (files.Count == 0) { Log("没有可获取链接的文件"); return; }
                // 文件数**不再设上限**（2026-10-26 用户要求）。

                LogDetail("共展开 " + files.Count + " 个文件，正在取直链…");
                var items = await FetchItemsChunkedAsync(files, CancellationToken.None);
                if (items == null || items.Count == 0) { Log("未取到任何直链"); return; }

                var withUrl = items.Where(it => !string.IsNullOrEmpty(it.Url)).ToList();
                int noUrl = items.Count - withUrl.Count;
                if (withUrl.Count == 0)
                {
                    Log("全部条目都没有直链（分享可能已失效或限制游客下载）。");
                    return;
                }

                Log(string.Format("取到 {0} 条直链（{1} 条无链接）。", withUrl.Count, noUrl));

                // 先收掉加载态再弹窗，否则转圈会和对话框同时存在
                await EndBusyAsync(FetchLinksBtn, t0);
                t0 = 0;
                ShowLinksDialog(withUrl, noUrl);
            }
            catch (Exception ex)
            {
                Log("获取直链失败：" + ex.Message);
            }
            finally
            {
                SetBusy(false);
                if (t0 != 0) await EndBusyAsync(FetchLinksBtn, t0);
            }
        }


        /// <summary>直链导出对话框：**上方**文件管理器式页签（三种直链种类，只负责"选"）， **中间**待导出文件清单（只有文件名，不显示链接文本）， **下方**「导出直链 / 下载文件 / 关闭」。</summary>
        private void ShowLinksDialog(List<DownloadItem> items, int noUrlCount)
        {
            var win = new Window
            {
                Owner = this,
                Title = "获取直链",
            };
            // 统一弹窗外观（背景 / 字体 / 尺寸习惯），不再裸用系统默认样式
            win.ResizeMode = ResizeMode.NoResize;
            DialogChrome.StyleWindow(win, 560, 460);
            // 2026-12-06（用户要求）：去掉「外面一层灰包着里面一层白」。
            win.SetResourceReference(Window.BackgroundProperty, "SurfaceBrush");
            DialogChrome.SetWindowSurface(win, "SurfaceBrush", "SurfaceBrush");

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 标题
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 说明
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 页签 + 文件清单
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 底部按钮

            // 标题已画在自绘标题栏里（2026-10-26），内容区不再重复。
            // 「N 个文件」这个计数原来在标题里，现在并进下面那行说明的开头。

            // ===== 说明：压成一行，说清"页签只选种类、导出靠下方按钮" =====
            var head = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                LineHeight = 19,
                Margin = new Thickness(0, 0, 0, 12),
            };
            // 与其他弹窗的 Hint 同一档灰（原来是三级灰，12px 在浅底上偏虚）
            var hintFg = TryFindResource("TextSecondaryBrush") as Brush;
            if (hintFg != null) head.Foreground = hintFg;
            // 2026-12-06（用户要求）：这里原来用红字标「后三者自带 UA 与 Cookie」，
            head.Inlines.Add(new Run(string.Format("共 {0} 个文件", items.Count)) { FontWeight = FontWeights.SemiBold });
            head.Inlines.Add(new Run(" · 选中格式后点右下角导出"));
            head.Inlines.Add(new Run(string.Format(" · 链接约 {0} 分钟内有效",
                GeZi.Core.Support.LinkLifetime.ServerSeconds / 60)));
            // 2026-12-06（用户要求）：不要 ToolTip —— 上一版把细节塞进悬浮提示，
            // 结果就是一条横跨半个屏幕的小黑框；一句话说不清的就不说。
            if (noUrlCount > 0)
                head.Inlines.Add(new Run(string.Format("（另有 {0} 条未取到链接，已略过）", noUrlCount)));

            var hintBusyText = new TextBlock
            {
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var hintBusy = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 0, 0, 12),
            };
            var hintSpin = MakeSpinner();
            hintSpin.Stroke = (TryFindResource("PrimaryBrush") as Brush) ?? Brushes.SteelBlue;
            hintBusy.Children.Add(hintSpin);
            hintBusy.Children.Add(hintBusyText);

            var hintHost = new Grid();
            hintHost.Children.Add(head);
            hintHost.Children.Add(hintBusy);
            Grid.SetRow(hintHost, 1);
            root.Children.Add(hintHost);

            // ===== 直链种类：分段控件 + 滑块指示器 =====
            var segStyle = TryFindResource("SegmentedRadio") as Style;
            var tabPlain = new RadioButton
            {
                Content = "纯直链",
                Style = segStyle,
                GroupName = "LinkFormat",
                IsChecked = true,
                Margin = new Thickness(0),
            };
            var tabCurl = new RadioButton
            {
                Content = "curl 命令",
                Style = segStyle,
                GroupName = "LinkFormat",
                Margin = new Thickness(2, 0, 0, 0),
            };
            var tabAria = new RadioButton
            {
                Content = "aria2c 命令",
                Style = segStyle,
                GroupName = "LinkFormat",
                Margin = new Thickness(2, 0, 0, 0),
            };
            var tabMotrix = new RadioButton
            {
                Content = "Motrix 界面",
                Style = segStyle,
                GroupName = "LinkFormat",
                Margin = new Thickness(2, 0, 0, 0),
            };
            // 「后两者自带 UA 与 Cookie，把它的颜色改红」。
            var tabBar = new StackPanel { Orientation = Orientation.Horizontal };
            var segGrid = new Grid();
            SegmentedSlider.SetIsEnabled(segGrid, true);
            var segThumb = new Border
            {
                CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
                Background = TryFindResource("SurfaceBrush") as Brush,
            };
            SegmentedSlider.SetThumb(segGrid, segThumb);
            segGrid.Children.Add(segThumb);
            segGrid.Children.Add(tabBar);

            var segHost = new Border
            {
                Child = segGrid,
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(8),
                Background = TryFindResource("SurfaceSunkenBrush") as Brush,
                Padding = new Thickness(3),
                Margin = new Thickness(0, 0, 0, 12),
            };

            tabBar.Children.Add(tabPlain);
            tabBar.Children.Add(tabCurl);
            tabBar.Children.Add(tabAria);
            tabBar.Children.Add(tabMotrix);

            // 互斥 + 默认选中「纯直链」（原首位按钮的位置）
            LinkExporter.Format chosen = LinkExporter.Format.PlainUrls;
            Action syncTabs = () =>
            {
                tabPlain.IsChecked = chosen == LinkExporter.Format.PlainUrls;
                tabCurl.IsChecked = chosen == LinkExporter.Format.Curl;
                tabAria.IsChecked = chosen == LinkExporter.Format.Aria2;
                tabMotrix.IsChecked = chosen == LinkExporter.Format.MotrixGui;
            };

            // 否则点完页签除了高亮变一下，界面没有任何别的动静，容易让人怀疑没生效。
            int switchSeq = 0;
            Func<LinkExporter.Format, string, Task> switchTo = async (fmt, name) =>
            {
                chosen = fmt;
                syncTabs();

                int my = ++switchSeq;
                hintBusyText.Text = "正在切换到 " + name + "…";
                head.Visibility = Visibility.Collapsed;
                hintBusy.Visibility = Visibility.Visible;

                await Task.Delay(MinBusyMs);

                if (my != switchSeq) return;   // 期间又切过 → 让最后一次来收尾
                hintBusy.Visibility = Visibility.Collapsed;
                head.Visibility = Visibility.Visible;
            };
            tabPlain.Click += (s, e) => { _ = switchTo(LinkExporter.Format.PlainUrls, "纯直链"); };
            tabCurl.Click += (s, e) => { _ = switchTo(LinkExporter.Format.Curl, "curl 命令"); };
            tabAria.Click += (s, e) => { _ = switchTo(LinkExporter.Format.Aria2, "aria2c 命令"); };
            tabMotrix.Click += (s, e) => { _ = switchTo(LinkExporter.Format.MotrixGui, "Motrix 界面"); };
            syncTabs();

            // 用 ItemsControl 而不是 ListBox —— 点上去没有选中高亮、不抢焦点、不能用键盘上下选，
            var list = new ItemsControl
            {
                FontSize = 12.5,
                Padding = new Thickness(4, 4, 4, 4),
                Background = Brushes.Transparent,
            };
            // 列表项分两级显示（符合整体 UI 的层次语言）：
            var pathBrush = TryFindResource("TextTertiaryBrush") as Brush;
            var nameBrush = TryFindResource("TextPrimaryBrush") as Brush;
            int seq = 0;
            foreach (var it in items)
            {
                seq++;
                var row = new TextBlock
                {
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(4, 6, 4, 6),
                };
                // 2026-12-06（用户要求）：左侧加序号 —— 导出后是多行文本，
                // 有编号才能和界面上的清单一条条对上。
                var seqRun = new Run(seq.ToString() + ". ");
                if (pathBrush != null) seqRun.Foreground = pathBrush;
                row.Inlines.Add(seqRun);
                if (!string.IsNullOrEmpty(it.RelDir) && pathBrush != null)
                {
                    row.Inlines.Add(new Run(it.RelDir + " \\ ") { Foreground = pathBrush });
                }
                var nm = new Run(it.Name);
                if (nameBrush != null) nm.Foreground = nameBrush;
                row.Inlines.Add(nm);
                list.Items.Add(row);
            }
            // 内容区：上面一行是直链种类分段控件，下面是文件清单卡片
            var contentArea = new Grid();
            contentArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            contentArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Grid.SetRow(segHost, 0);
            contentArea.Children.Add(segHost);

            // 2026-12-06（用户要求）：列表不再套在白卡里。
            // 整窗一色之后，卡片的圆角与边框只会在底色上再画一层轮廓，反而显脏。
            var listScroller = new ScrollViewer
            {
                Content = list,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
                Background = Brushes.Transparent,
            };
            Grid.SetRow(listScroller, 1);
            contentArea.Children.Add(listScroller);

            Grid.SetRow(contentArea, 2);
            root.Children.Add(contentArea);

            // ===== 底部按钮：等宽 =====
            var copyAll = DialogChrome.PrimaryButton("导出直链");
            var dlBtn = DialogChrome.SecondaryButton("下载文件");
            var close = DialogChrome.SecondaryButton("关闭");
            copyAll.MinWidth = 126;
            dlBtn.MinWidth = 126;
            close.MinWidth = 90;
            // 2026-12-06（用户要求）：与续传弹窗同一套底部排布。
            var btns = new Grid();
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            btns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(dlBtn, 0);
            btns.Children.Add(dlBtn);

            close.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(close, 2);
            btns.Children.Add(close);

            Grid.SetColumn(copyAll, 3);
            btns.Children.Add(copyAll);

            var footer = new StackPanel { Margin = new Thickness(0, 16, 0, 0) };
            var footerDivider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 14) };
            footerDivider.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
            footer.Children.Add(footerDivider);
            footer.Children.Add(btns);
            Grid.SetRow(footer, 3);
            root.Children.Add(footer);

            win.Content = root;

            // 导出动作只在这里发生：读页签当前选中的种类。
            copyAll.Click += (s, e) => ExportLinksFromDialog(win, items, chosen);
            dlBtn.Click += async (s, e) =>
            {
                win.Close();
                // 直接复用已取到的链接入队（避免二次取链）
                await StartDownloadFromItems(items);
            };
            close.Click += (s, e) => win.Close();

            win.ShowDialog();
        }


        /// <summary>在「获取直链」对话框里按选定格式导出（**只写桌面文件**）。</summary>
        private void ExportLinksFromDialog(Window owner, List<DownloadItem> items,
            LinkExporter.Format format)
        {
            if (!IsLoggedInAny && _share.Provider == null) { NoticeNeedLogin("导出直链需要先登录或解析分享，已切到登录页"); return; }

            var list = new List<LinkExporter.Item>();
            int skipped = 0;
            foreach (var it in items)
            {
                if (string.IsNullOrEmpty(it.Url)) { skipped++; continue; }
                string rel = string.IsNullOrEmpty(it.RelDir)
                    ? it.Name
                    : Path.Combine(it.RelDir, it.Name);
                list.Add(new LinkExporter.Item { Url = it.Url, OutputPath = rel });
            }

            // 🚨 2026-12-08 修崩溃（诊断包 + 日志实证）：
            //   这里无条件用 `ShareClient.CookieStr` 与写死的夸克 UA/Referer。
            //   `ShareClient` = `_share.Client ?? _panAccount.Client`，而 `_share.Client`
            //   只有夸克/UC 的分享路径才有 —— 用户在**阿里/迅雷页签**点「导出直链」时它是 null，
            //   于是整个方法在 UI 线程上抛 NullReferenceException：表现为点按钮毫无反应，
            //   日志里只有一行 DispatcherUnhandledException（15:16:08 取到 153 条直链，
            //   15:16:09 立刻异常）。
            //   现在按当前网盘取 UA/Referer，Cookie 只在真有夸克/UC 客户端时带上。
            PanKind exportKind = ShareMode ? _share.Kind : _panAccount.ActiveKind;
            string exportUa, exportReferer;
            switch (exportKind)
            {
                case PanKind.Uc:
                    exportUa = GeZi.Providers.Uc.UcConstants.DlUa;
                    exportReferer = GeZi.Providers.Uc.UcConstants.Referer;
                    break;
                case PanKind.Aliyun:
                    exportUa = GeZi.Providers.Aliyun.AliyunConstants.DlUa;
                    exportReferer = GeZi.Providers.Aliyun.AliyunConstants.Referer;
                    break;
                case PanKind.Xunlei:
                    exportUa = GeZi.Providers.Xunlei.XunleiConstants.DlUa;
                    exportReferer = GeZi.Providers.Xunlei.XunleiConstants.Referer;
                    break;
                default:
                    exportUa = QuarkConstants.DlUa;
                    exportReferer = QuarkConstants.Referer;
                    break;
            }
            var shareQuark = _share.Client;
            string exportCookie = shareQuark != null ? (shareQuark.CookieStr ?? "") : "";

            string text = LinkExporter.Build(list, exportUa,
                exportCookie, exportReferer, format,
                // 必须是绝对路径：Motrix 是独立进程，
                absoluteSaveDir: EffectiveOutDir());
            if (string.IsNullOrEmpty(text))
            {
                Log("没有可导出的直链");
                return;
            }

            string outFile = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                "GeZi-直链导出-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
            try
            {
                File.WriteAllText(outFile, text, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log("写导出文件失败：" + ex.Message);
                outFile = null;
            }

            Log(string.Format("已导出 {0} 条直链（格式：{1}），跳过 {2} 条无链接项。",
                list.Count, format, skipped));
            if (outFile != null)
                Log("导出文件：" + outFile);
            Log("注意：直链有时效，请尽快使用。");

            AppDialog.Show(owner,
                string.Format("已导出 {0} 条直链（{1}）。\n\n文件：\n{2}\n\n" +
                    "注意：直链带签名有时效，请尽快交给下载器使用。",
                    list.Count, FormatName(format),
                    outFile ?? "（写入失败）"),
                "导出完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }


        /// <summary>按**文件大小比例**把总连接预算分给这一批任务，返回与入参等长的线程数数组。</summary>
        /// <param name="kind">这一批任务来自哪家网盘。</param>
        /// <remarks>
        /// 🚨🚨 2026-11-07 修「设置了各网盘线程却完全没生效（只有调低有效）」。
        /// <para>
        /// 旧实现这里是 <c>Math.Min(_settings.Threads, MaxRealConcurrency)</c> —— 只读**全局**
        /// <c>_settings.Threads</c>，一个字都没读 per-pan 配置。而 per-pan 值只在调度器里
        /// 被当作 <c>MaxParallelCount</c>（上限）夹一次：
        /// </para>
        /// <code>
        /// DownloadScheduler: int want = job.Threads &gt; 0 ? job.Threads : DownloadThreads;
        ///                    if (job.MaxParallelCount &gt; 0 &amp;&amp; want &gt; job.MaxParallelCount) want = job.MaxParallelCount;
        /// </code>
        /// <para>
        /// ⇒ per-pan 值**只能往下压、永远不能往上抬**。迅雷设 16 有效（256 被压下来）、
        /// 阿里设 64 有效，但夸克设 512 **完全无效** —— 基数早就被锁成 256，而 512 这个上限
        /// 比 256 大，夹了个寂寞。用户看到的就是「怎么改都只像作用于全局」。
        /// </para>
        /// <para>
        /// 现在基数直接取 <see cref="ThreadsFor"/>(kind)：per-pan 覆盖值优先、否则走
        /// <see cref="DefaultThreadsFor"/>（全局 <c>Threads</c> 回落基准），最后叠服务端硬上限。
        /// 这样调高调低都真正生效，而迅雷 16 / 阿里 64 / UC 256 这些实测阈值仍然保留。
        /// </para>
        /// </remarks>
        private int[] AllocateThreads(IList<long> sizes, PanKind kind)
        {
            return AllocateThreads(sizes, kind, 0);
        }


        /// <summary>同上，但可以指定这一桶能用的**连接预算**（只给混合网盘分桶用）。</summary>
        /// <param name="budget">0 = 用全局 （512）—— 单网盘批走这条，行为与改造前逐字一致。</param>
        private int[] AllocateThreads(IList<long> sizes, PanKind kind, int budget)
        {
            int cap = ThreadsFor(kind);
            // 分桶预算比该网盘的上限还小时，单文件也不能拿超过预算的连接数。
            if (budget > 0 && budget < cap) cap = budget;
            return GeZi.DownloadEngine.ThreadAllocator.Allocate(
                sizes,
                cap,
                budget > 0 ? budget : DownloadConnBudget,
                MinThreadsPerFile,
                // 同时最多跑几个 —— 预算约束的是"同时并发"的量级，不是整批的账面总和
                EffectiveConcurrentTasks());
        }


        /// <summary>给**混合网盘**的一批任务分配线程数（只给续传用，新建任务时整批同源）。</summary>
        /// <remarks>
        /// <para>
        /// <see cref="ThreadAllocator.Allocate"/> 的 <c>perFileCap</c> 是**单值**参数，
        /// 而「继续下载」一批里可能同时有夸克、UC、阿里、迅雷的记录。
        /// 整批用一个 cap 必然错：按夸克算会撑爆迅雷（503 洪泛），
        /// 按迅雷算会把夸克饿到 16 路。
        /// </para>
        /// <para>
        /// ⇒ 按网盘**分桶**各算一次 <c>Allocate</c>，再按原始下标合并回去。
        /// 每家的份额仍在自己的桶内按大小比例分，语义与单网盘批次完全一致。
        /// </para>
        /// </remarks>
        private int[] AllocateThreadsByPan(IList<long> sizes, IList<PanKind> kinds)
        {
            int n = sizes == null ? 0 : sizes.Count;
            var result = new int[n];
            if (n == 0) return result;
            if (kinds == null || kinds.Count < n)
            {
                // 兜底：来源未知时按夸克（不限流）算，与升级前行为一致。
                return AllocateThreads(sizes, PanKind.Quark);
            }

            // 按网盘分桶（保持原始下标）
            var buckets = new Dictionary<PanKind, List<int>>();
            for (int i = 0; i < n; i++)
            {
                PanKind k = kinds[i];
                List<int> idx;
                if (!buckets.TryGetValue(k, out idx))
                {
                    idx = new List<int>();
                    buckets[k] = idx;
                }
                idx.Add(i);
            }

            foreach (var kv in buckets)
            {
                var sub = new List<long>(kv.Value.Count);
                foreach (int i in kv.Value) sub.Add(sizes[i]);
                // 🚨 每个桶必须分到**自己的那份预算**，不能都拿满 512。
                int bucketBudget = DownloadSizing.PanBucketBudget(
                    DownloadConnBudget, kv.Value.Count, n, MinThreadsPerFile);
                var subAlloc = AllocateThreads(sub, kv.Key, bucketBudget);
                for (int j = 0; j < kv.Value.Count && j < subAlloc.Length; j++)
                    result[kv.Value[j]] = subAlloc[j];
            }
            return result;
        }


        /// <summary>真正可用的下载根目录。 启动时会挑一个确实可写的目录写进 _settings.OutDir，但**用户可以在设置页把输入框清空** —— _settings.OutDir = NormalizeDir(OutDirBo…</summary>
        private string EffectiveOutDir()
        {
            string dir = (_settings.OutDir ?? "").Trim();
            if (dir.Length > 0) return dir;
            return Path.Combine(Util.GetDownloadsFolder(), "鸽子下载");
        }


        /// <summary>用**已取到的链接**直接建任务入队（不再重新取链）。</summary>
        private async Task StartDownloadFromItems(List<DownloadItem> items)
        {
            // 2026-12-05：这一批用的策略在**入口取一次**，之后不再读可变的 _settings ——
            // 否则用户在这批跑到一半时改设置，同一条链上会混用两版值。
            DownloadPolicy policy = UiPolicy;
            // 🚨 归属判定必须用 DownloadPanKind（分享看 _share.Kind、我的网盘看 _panAccount.ActiveKind）。
            // ② 迅雷拿夸克的 0（不限流）→ 256 并发 → 大面积 503 失败；
            PanKind srcKind = DownloadPanKind;
            var alloc = AllocateThreads(items.Select(i => i.Size).ToList(), srcKind);
            var jobs = new List<DownloadJob>();
            // 同一批里可能出现同名文件（不同目录各有一个 video.mp4）。只看磁盘时
            // 两个 dest 都还没落盘 → 会算出同一个路径 → 第二个任务被调度器当成重复丢掉。
            var takenDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (string.IsNullOrEmpty(it.Url)) continue;
                string destDir = Path.Combine(EffectiveOutDir(), it.RelDir ?? "");
                try { Directory.CreateDirectory(destDir); }
                catch (Exception ex) { Log("创建下载目录失败: " + destDir + " — " + ex.Message); continue; }

                string dest = PathUtil.UniquePath(Path.Combine(destDir, PathUtil.SanitizeFileName(it.Name)), takenDests);
                var item = it;
                jobs.Add(new DownloadJob
                {
                    Name = item.Name, Url = item.Url, Dest = dest,
                    // 降速自愈跟随「链接池换链加速下载」：关掉后只有直链失效才换链。
                    EnableSpeedHeal = _settings.AltLinks > 1,
                    // 链龄起点：排队太久时引擎会在开跑前主动换链（见 UrlIssuedUtc 的注释）。
                    UrlIssuedUtc = DateTime.UtcNow,
                    // T71：链自身声明的过期时刻（夸克/UC 300 秒、阿里 4 小时、迅雷随分享方）。
                    // 引擎有它就不用固定 TTL 猜，阿里任务不会再每 4 分钟白换一次链。
                    UrlExpiresUnix = LinkQuality.ExpiresUnix(item.Url),
                    // 非夸克网盘用签名直链，不带夸克 Cookie（避免把夸克登录态发给别家 CDN）
                    Cookie = DownloadCookie,
                    // 🚨 2026-11-22：会话续期后（__puus 约 3 小时一换）让下载请求跟着用新 Cookie，
                    // 否则「换链成功、下载一直 401」——长任务必然踩到。
                    CookieProvider = () => LiveCookieFor(srcKind, item.AccountKey),
                    Referer = OwnDownloadReferer,
                    UserAgent = OwnDownloadUserAgent,
                    Origin = OwnDownloadOrigin,
                    UseOpenSsl = OwnDownloadUseOpenSsl,
                    UseH2 = GeZi.DownloadEngine.Models.H2Switch.Enabled,
                    // 按「本任务来自哪家网盘」限流，不能按 _panAccount.ActiveKind（当前登录账号）：
                    // 迅雷更危险 —— 32 条就大面积 503，按夸克（不限）跑必然失败。
                    MaxParallelCount = ThreadsFor(srcKind),
                    // 全场总速上限（0 = 不限）：用户报「全家网络卡」时靠它压住出口带宽。
                    MaxTotalSpeedBytes = TotalSpeedCapBytes,
                    // 慢连接的绝对下限也按网盘分档（见 SlowFloorFor 的注释）：
                    // 阿里/UC 单 IP 总配额低，用夸克的 16KB/s 会把全部连接误判成慢。
                    SlowFloorBps = SlowFloorFor(srcKind),
                    // 2026-11-05：下载数据面按网盘补齐客户端头，与取链身份一致。
                    PanKind = (int)srcKind,
                    // 🚨 2026-11-14：快速校验开关（设置页「严格校验」默认关）。
                    //   true = 全量哈希/抽样；false = 只做分片覆盖+长度，收尾毫秒级。
                    StrictVerify = policy.StrictVerify,
                    ExtraHeaders = DownloadExtraHeadersFor(srcKind),
                    Threads = i < alloc.Length ? alloc[i] : ThreadsFor(srcKind),
                    Md5 = item.Md5, Sha1 = item.Sha1, Sha256 = item.Sha256,
                    // 写入方式统一取设置页的全局值（原来靠下载区的「边下边播」勾选框，
                    // 与设置页重复且容易误导，已移除该勾选框）。
                    PartsRoot = string.IsNullOrWhiteSpace(policy.PartsRoot) ? null : policy.PartsRoot,
                    // 2026-11-04：源文件指纹，写进 .geziresume，防止「同一路径换成另一个源文件」时串进度。
                    SourceKey = BuildSourceKey(item.Size, (int)srcKind, item.Fid),
                    LinkRefresher = ct => RefreshLinkAsync(item, ct),
                    AlternateUrls = await ResolveAlternateUrlsAsync(item, CancellationToken.None).ConfigureAwait(true),
                    AlternateUrlsRefresher = c => ResolveAlternateUrlsAsync(item, c),
                    // 免转存（从分享直接取链）→ 续传取不到新链，失败文案别承诺"可续传"
                    ResumeCannotRefresh = item.FromShare,
                    Pending = new PendingInfo
                    {
                        PwdId = _share.PwdId, Stoken = _share.Stoken, Passcode = item.Passcode,
                        Fid = item.Fid, Token = item.Token, FromShare = item.FromShare,
                        // 🚨 2026-11-03：把「原始分享链接」和「转存后 fid」也带进续传记录。
                        ShareUrl = item.ShareUrl ?? _share.ShareUrl,
                        SavedFid = item.SavedFid,
                        RelDir = item.RelDir ?? "", Dest = dest, Size = item.Size,
                        Md5 = item.Md5, Sha1 = item.Sha1, Sha256 = item.Sha256,
                        // 自动重解析分享的上下文（stoken 过期时换新凭证用）
                        StartFid = item.StartFid, ShareRelDir = item.ShareRelDir,
                        // 来源网盘（0=夸克）：续传时要据此选客户端
                        PanKind = (int)srcKind,
                        // 🚨 2026-11-14：同时记下"哪个账号"。只有网盘的 kind 不够 ——
                        //   换成同一家网盘的另一个账号去续传时，会拿新账号的凭证取旧账号的文件。
                        AccountTag = ComputeAccountTag((int)srcKind),
                    },
                });
                // 终态要靠 dest 反查这个条目，才能删掉取链时转存的临时副本。
                TrackItemForDest(dest, item);
            }
            if (jobs.Count == 0) { Log("没有可下载的条目。"); return; }

            LogAllocation(alloc);
            // 「下载这些文件」也是**一次下载**，同样自成一个二级分组。
            // 这条路径没有 ShareFileItem，用条目里的 RelDir 顶层目录名当任务名。
            var taskGroup = MakeTaskGroupFromItems(items);
            // 一次性加：可能一次几百条，逐条加会让分组视图反复重排
            var reuseRows = new List<TaskItem>(jobs.Count);
            foreach (var job in jobs)
                reuseRows.Add(new TaskItem(job, job.Name,
                    taskGroup != null ? taskGroup.Id : null,
                    taskGroup != null ? taskGroup.Name : null));
            AddTaskRows(reuseRows);
            Log("已加入下载队列: " + jobs.Count + " 个文件（复用已取链接）");
            // 不直接跳页签，改用灵动岛提示（用户 2026-10-26 要求）
            ShowIsland(jobs.Count, SumJobBytes(jobs));
            RunJobs(jobs);
        }



        /// <summary>网盘容量不足的事前提示（T37，2026-12-04）。</summary>
        private void NoticePanCapacityShortfall(PanKind kind, List<ShareFileItem> files)
        {
            long total = PanTotalOf(kind);
            long used = PanUsedOf(kind);
            if (total <= 0 || used < 0) return;

            long free = total - used;
            if (free <= 0) return;

            long need = 0;
            foreach (var f in files)
            {
                if (f != null && f.Size > 0) need += f.Size;
            }
            if (need <= 0 || need <= free) return;

            Log("网盘剩余空间可能不足：需要 " + Util.FormatSize(need)
                + "，剩余 " + Util.FormatSize(free) + "；转存失败时会自动改用「免转存」路径。");
            ShowIslandNotice("网盘空间可能不足，必要时自动走免转存");
        }


        private async Task StartDownloadAsync(List<ShareFileItem> selected,
            CancellationToken ct = default(CancellationToken), bool forceNoSave = false)
        {
            if (!IsLoggedInAny && _share.Provider == null)
            {
                // 🚨 2026-10-26：原来这里只往日志写一行「请先登录或解析分享」，
                RequireLogin("下载");
                return;
            }
            if (selected.Count == 0)
            {
                Log("没有选中任何文件");
                return;
            }

            // 明确告诉用户分片怎么落盘 ——
            // 用户问过「默认不是先下载引擎吗，先下载引擎有没有分片」。
            LogDetail("下载引擎：融合引擎（多连接并发写入，支持断点续传）");

            SetBusy(true);
            try
            {
                // 🚨 点下「下载」就立刻把灵动岛亮出来（用户 2026-10-29 要求：
                SetIslandStage("正在统计文件…（已找到 0 个）");
                // 🚨 归属判定必须在**任何 await 之前**取好快照。
                PanKind srcKind = DownloadPanKind;
                ct.ThrowIfCancellationRequested();
                // 🚨 展开阶段要报「已找到几个」（2026-10-30）：原来只写「正在检查文件…」，
                int foundCount = 0;
                var files = await CollectFilesAsync(selected, "", 0, ct, () =>
                {
                    foundCount++;
                    // 每 5 个刷一次（原来 20）：上千个文件时，20 个一跳
                    // 在开头几百毫秒里完全看不到数字在动，依然像卡住。
                    if (foundCount % 5 == 1)
                        SetIslandStage("正在统计文件…（已找到 " + foundCount + " 个）");
                });
                if (files.Count == 0)
                {
                    Log("没有要下载的文件");
                    return;
                }
                LogDetail("共展开 " + files.Count + " 个文件，正在取直链…");

                // 之前只有转存失败后自动降级免转存的那条日志，用户事前完全不知道；
                try { NoticePanCapacityShortfall(srcKind, files); } catch { }

                // ---- 文件数只提醒、不限制（2026-10-26 用户要求）----
                if (files.Count > ConfirmThreshold)
                {
                    // 软提醒：数量偏多但仍在上限内，让用户自己确认。
                    // 默认按钮设为"否"，避免连点两次回车就把大批任务放出去。
                    var ans = AppDialog.Show(this,
                        string.Format(
                            "本次共展开 {0} 个文件，数量较多。\n\n" +
                            "确认要一次性全部加入下载队列吗？",
                            files.Count),
                        "确认下载", MessageBoxButton.YesNo, MessageBoxImage.Question,
                        MessageBoxResult.No);
                    if (ans != MessageBoxResult.Yes)
                    {
                        Log(string.Format("已取消（本次 {0} 个文件，用户未确认）", files.Count));
                        return;
                    }
                }

                ct.ThrowIfCancellationRequested();

                // 🚨 2026-11-01 两级分组：这一次「点下载」选中的所有文件 = 一个任务，
                // ID 必须唯一 —— 两次下载可能选同名目录，按名字分会把两个任务并成一个。
                var taskGroup = MakeTaskGroup(selected);

                await QueueInChunksAsync(files, forceNoSave, srcKind, ct, taskGroup);
            }
            finally
            {
                SetBusy(false);
            }
        }


        // ==================== 取链水位（2026-10-31） ====================

        /// <summary>队列里「排队中 + 下载中」的任务数低于这个值就补货（保留给旧路径，见 里新的判据）。</summary>
        private int _queueLowWater = 6;

        /// <summary>🚨 2026-11-01 用户定的硬规则：**已取到直链但还没开始下载的，最多只允许 比「正在下载的」多两个**。</summary>
        private const int QueueAheadLimit = 2;

        /// <summary>剩余时间预算（秒）。在跑的任务按当前总速度还能跑这么久时，也提前补货 —— 这是「取链有延迟」的提前量：一块 30 个大约 0.3~2 秒，走转存路径更慢， 再留一次重试余量，20 秒是实测下来比较稳的提前量（10 秒…</summary>
        private const double QueueLeadSeconds = 20.0;

        /// <summary>水位满足时由 唤醒等待方。</summary>
        private TaskCompletionSource<bool> _watermarkTcs;

        /// <summary>按当前并发数重算低水位。</summary>
        private void ResetQueueWatermark()
        {
            int conc = EffectiveConcurrentTasks();
            // 下限 3：至少要够「一两条在跑 + 两条缓冲」，否则取链延迟会变成空转。
            _queueLowWater = Math.Max(3, conc + QueueAheadLimit);
        }

        /// <summary>当前队列是否已经降到该补货的位置。</summary>
        private bool WatermarkSatisfied()
        {
            // 🚨 2026-11-01 用户定的硬规则：
            int downloading = 0;   // 正在下载
            int queued = 0;        // 已拿到直链、排队等着下
            long remainBytes = 0;
            double speedSum = 0.0;

            for (int i = 0; i < _tasks.Count; i++)
            {
                var t = _tasks[i];
                if (t == null) continue;
                var st = t.State;
                if (st == JobState.Queued) { queued++; continue; }
                if (st != JobState.Downloading) continue;

                downloading++;
                if (t.Speed <= 0) continue;

                long total = t.Total;
                long done = (long)(total * (t.Percent / 100.0));
                long left = total - done;
                if (left > 0) remainBytes += left;
                speedSum += t.Speed;
            }

            // ① 主判据：排队数不超过「下载中 + 2」。
            if (queued <= downloading + QueueAheadLimit) return true;

            // ② 兜底：一个都没在下（全失败 / 全暂停 / 还没起来）时，
            //    等下去没有意义 —— 直接放行，否则取链循环会永久卡死在这里。
            if (downloading == 0 && queued > 0) return true;

            // ③ 时间兜底：在跑的任务按当前速度马上要跑完，提前补货避免空转。
            if (speedSum > 0 && (remainBytes / speedSum) <= QueueLeadSeconds) return true;

            return false;
        }

        /// <summary>进度回调里调一次：水位满足就唤醒正在等的取链循环。</summary>
        private void PumpWatermark()
        {
            var tcs = _watermarkTcs;
            if (tcs == null || tcs.Task.IsCompleted) return;
            if (!WatermarkSatisfied()) return;
            tcs.TrySetResult(true);
        }

        /// <summary>等到队列降到水位以下再返回。</summary>
        private async Task WaitForWatermarkAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (WatermarkSatisfied()) return;

            int idleRounds = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (WatermarkSatisfied()) return;

                var tcs = new TaskCompletionSource<bool>();
                _watermarkTcs = tcs;
                bool woken = false;
                try
                {
                    var done = await Task.WhenAny(tcs.Task, Task.Delay(2000)).ConfigureAwait(true);
                    woken = done == tcs.Task;
                }
                finally
                {
                    _watermarkTcs = null;
                }
                if (woken) return;

                // 🚨 逃生阀：连续多轮（每轮 2 秒）没有任何进度回调 —— 说明下载端
                // 要么卡住、要么全部失败、要么在某个闸门上排队。这时不能无限等，
                if (++idleRounds >= 5)
                {
                    Log("取链等待超时（队列长时间没有进度），继续取下一批。");
                    return;
                }
            }
        }


        // ==================== 二级分组：一次下载 = 一个任务 ====================

        /// <summary>一次「点下载」对应的任务分组（ID 决定分组边界，Name 决定显示什么）。</summary>
        private sealed class TaskGroupRef
        {
            public string Id;
            public string Name;
        }

        /// <summary>任务分组的单调自增序号，**只用于生成唯一 ID**，不再参与显示名。</summary>
        private int _taskGroupSeq;

        /// <summary>已经用过的任务显示名。第二级分组键用的是**显示名**， 而 WPF 按「键相等」归组 —— 两次都叫「新建文件夹」的任务会被并成一组， 用户会看到"一个任务里混了两批文件"。</summary>
        private readonly HashSet<string> _taskGroupNamesUsed = new HashSet<string>();

        /// <summary>为这一次「点下载」造一个任务分组。</summary>
        /// <summary>为「下载这些文件」（）造任务分组。</summary>
        private TaskGroupRef MakeTaskGroupFromItems(IList<DownloadItem> items)
        {
            string name = null;
            if (items != null && items.Count > 0)
            {
                string top = null;
                bool same = true;
                for (int i = 0; i < items.Count; i++)
                {
                    string rel = items[i] != null ? (items[i].RelDir ?? "") : "";
                    int cut = rel.IndexOfAny(new[] { '/', '\\' });
                    string seg = cut > 0 ? rel.Substring(0, cut) : "";
                    if (i == 0) top = seg;
                    else if (!string.Equals(top, seg, StringComparison.Ordinal)) { same = false; break; }
                }
                if (same && !string.IsNullOrWhiteSpace(top))
                    name = top.Trim();
                else if (items.Count == 1 && !string.IsNullOrWhiteSpace(items[0]?.Name))
                    name = items[0].Name.Trim();   // 单文件散选：用文件名兜底
            }
            return NewTaskGroupRef(name, DownloadPanKind);
        }


        /// <summary>造一个任务分组（两条下载入口共用）。</summary>
        private TaskGroupRef NewTaskGroupRef(string name, PanKind kind)
        {
            int seq = ++_taskGroupSeq;   // 仅用于生成唯一 ID，不参与显示

            // 名字来源（用户 2026-11-08 拍板「任务 N 误导」）：
            if (string.IsNullOrWhiteSpace(name))
                name = "下载任务";

            if (!_taskGroupNamesUsed.Add(name))
            {
                int dup = 2;
                string candidate;
                do { candidate = name + " (" + dup + ")"; dup++; }
                while (!_taskGroupNamesUsed.Add(candidate));
                name = candidate;
            }

            return new TaskGroupRef
            {
                Id = "tg:" + DateTime.Now.Ticks.ToString() + ":" + seq,
                Name = name,
            };
        }


        private TaskGroupRef MakeTaskGroup(IList<ShareFileItem> selected)
        {
            // 只选了一个**目录**时用目录名当任务名（最常见的"下整个文件夹"场景）。
            string name = null;
            if (selected != null && selected.Count > 0)
            {
                ShareFileItem dir = null;
                for (int i = 0; i < selected.Count; i++)
                {
                    var it = selected[i];
                    if (it == null || !it.IsDir) { dir = null; break; }
                    if (dir == null) dir = it;
                }
                if (dir != null && selected.Count == 1 && !string.IsNullOrWhiteSpace(dir.Name))
                    name = dir.Name.Trim();
                else if (selected.Count == 1 && selected[0] != null && !selected[0].IsDir
                         && !string.IsNullOrWhiteSpace(selected[0].Name))
                    name = selected[0].Name.Trim();   // 单文件散选：用文件名兜底
            }
            return NewTaskGroupRef(name, DownloadPanKind);
        }


        /// <summary>顺次取链 + 顺次下载。</summary>
        private async Task QueueInChunksAsync(List<ShareFileItem> files, bool forceNoSave,
            PanKind srcKind, CancellationToken ct, TaskGroupRef taskGroup = null)
        {
            // 🚨 首块单独缩小到 8 个：2000 个文件时用户最在意的是「点了多久才真正开始下载」，
            const int ChunkSize = 30;
            const int FirstChunkSize = 8;
            var chunks = new List<List<ShareFileItem>>();
            int pos = 0;
            if (files.Count > 0)
            {
                int first = Math.Min(FirstChunkSize, files.Count);
                chunks.Add(files.Take(first).ToList());
                pos = first;
            }
            for (; pos < files.Count; pos += ChunkSize)
                chunks.Add(files.Skip(pos).Take(ChunkSize).ToList());

            var chain = new ChainRun(chunks.Count, files.Count);
            var takenDests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int queued = 0;
            // 🚨 取链循环是否正常走完。只有「没走完」（取消/异常）才需要在 finally 里
            // 否则这里会再收一次 → 汇总日志打两遍、中转文件清理两次。
            bool loopCompleted = false;

            // 🚨 立刻把灵动岛亮出来，别等第一块取完。
            SetIslandChainProgress(0, files.Count);

            // 🚨 抑制 pending 落盘：取链期间每块入队都会让 _tasks.Count 变一次，
            _pendingSuppress++;
            try
            {
                // 🚨 水位驱动取链（2026-10-31）。
                // 首块不等 —— 用户刚点下载，必须立刻看到东西动起来。
                ResetQueueWatermark();

                for (int ci = 0; ci < chunks.Count; ci++)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = chunks[ci];

                    if (ci > 0)
                        await WaitForWatermarkAsync(ct);

                    ct.ThrowIfCancellationRequested();

                    List<DownloadItem> items;
                    try
                    {
                        items = await GetDownloadItemsAsync(chunk, ct, forceNoSave);
                    }
                    catch (CapacityDowngradeException) when (!forceNoSave)
                    {
                        // 容量不足：余下全部改走免转存，不再每块都撞一次墙。
                        Log("网盘空间不足，后续文件改为免转存直接下载。");
                        forceNoSave = true;
                        items = await GetDownloadItemsAsync(chunk, ct, true);
                    }

                    var jobs = await BuildJobs(items, srcKind, ct, takenDests).ConfigureAwait(true);
                    if (jobs.Count == 0)
                    {
                        chain.SkipChunk();
                        continue;
                    }

                    // 整块一次性加进列表：30 条只触发 1 次视图刷新（见 AddTaskRows 注释）
                    var newRows = new List<TaskItem>(jobs.Count);
                    foreach (var job in jobs)
                        newRows.Add(new TaskItem(job, job.Name,
                            taskGroup != null ? taskGroup.Id : null,
                            taskGroup != null ? taskGroup.Name : null));
                    AddTaskRows(newRows);
                    chain.AllJobs.AddRange(jobs);
                    queued += jobs.Count;

                    if (chunks.Count > 1)
                        Log("已加入下载队列: " + jobs.Count + " 个文件（累计 " + queued + "/" + files.Count + "）");
                    else
                        Log("已加入下载队列: " + jobs.Count + " 个文件");

                    // 灵动岛：累加已入队数量，并刷新取链进度
                    ShowIsland(jobs.Count, SumJobBytes(jobs));
                    SetIslandChainProgress(queued, files.Count);

                    chain.ChunkStarted();
                    _ = RunJobsCoreAsync(jobs, chain);
                }
                loopCompleted = true;
            }
            finally
            {
                // 解除抑制，并强制把最终状态落一次盘（抑制期间可能跳过了最后一次）
                _pendingSuppress--;
                if (_pendingSuppress <= 0)
                {
                    _pendingSuppress = 0;
                    _pendingSkipped = 0;
                    _pendingLightSig = -1;   // 让指纹失效，保证下面这次一定真落盘
                    SyncPending();
                }
                // 取链结束（无论完成还是异常/取消）→ 撤掉灵动岛上的取链进度
                ClearIslandChainProgress();
                // 只有「取链没走完」（取消/异常）才需要作废剩余块；
                // 若此时已经没有任何块在跑，就立刻收尾，避免中转文件永远不清理。
                if (!loopCompleted && chain.AbortRemaining())
                    await FinishBatchAsync(chain.AllJobs).ConfigureAwait(true);
            }

            if (queued == 0)
            {
                // 🚨 文案按网盘区分：阿里/迅雷必须转存才有直链，扯「游客额度」纯属误导；
                //    夸克/UC 才有免转存（游客额度）这条路。
                bool canFree = LinkRoutePolicy.SupportsNoSaveDirectLink(srcKind);
                Log(canFree
                    ? "没有取得直链（分享者可能关闭直链或游客额度限制）"
                    : "没有取得直链（" + PanUrlParser.DisplayNameOf(srcKind)
                      + " 需要先转存到自己网盘才能下载，请确认该网盘已登录且空间充足）");
            }
            else
            {
                LogDetail("取链完成：共 " + queued + " 个文件已加入队列。");
            }
        }


        /// <summary>分批取链并累计结果（「获取直链 / 导出直链」用）。</summary>
        private async Task<List<DownloadItem>> FetchItemsChunkedAsync(
            List<ShareFileItem> files, CancellationToken ct, bool forceNoSave = false)
        {
            const int ChunkSize = 30;
            var all = new List<DownloadItem>();
            int done = 0;

            try
            {
                for (int i = 0; i < files.Count; i += ChunkSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var chunk = files.Skip(i).Take(ChunkSize).ToList();

                    List<DownloadItem> part;
                    try
                    {
                        part = await GetDownloadItemsAsync(chunk, ct, forceNoSave);
                    }
                    catch (CapacityDowngradeException) when (!forceNoSave)
                    {
                        Log("网盘空间不足，后续文件改为免转存直接下载。");
                        forceNoSave = true;
                        part = await GetDownloadItemsAsync(chunk, ct, true);
                    }

                    if (part != null && part.Count > 0) all.AddRange(part);
                    done += chunk.Count;

                    // 只有分多批时才值得报进度（单批报进度反而闪一下）
                    if (files.Count > ChunkSize)
                    {
                        LogDetail("正在取直链 " + done + "/" + files.Count + "…");
                        SetIslandChainProgress(done, files.Count, "正在准备直链");
                    }
                }
            }
            finally
            {
                ClearIslandChainProgress();
            }
            return all;
        }


        /// <summary>把取到直链的文件组装成下载任务 （唯一目标路径、连接数分配、续传上下文）。</summary>
        private async Task<List<DownloadJob>> BuildJobs(List<DownloadItem> items, PanKind srcKind,
            CancellationToken ct, HashSet<string> takenDests)
        {
            // 同上：批处理入口取一次策略，避免批内混用两版配置。
            DownloadPolicy policy = UiPolicy;
            var jobs = new List<DownloadJob>();
            if (items == null || items.Count == 0)
                return jobs;

            // 连接数按文件大小比例分配（大文件多分、小文件少分，各不低于下限）
            // 🚨 2026-11-07：必须带上 srcKind —— 否则 per-pan 线程设置对新建任务完全无效。
            var alloc = AllocateThreads(items.Select(x => x.Size).ToList(), srcKind);
            LogAllocation(alloc);

            for (int i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var it = items[i];
                string destDir = Path.Combine(EffectiveOutDir(), it.RelDir ?? "");
                try { Directory.CreateDirectory(destDir); }
                catch (Exception ex) { Log("创建下载目录失败: " + destDir + " — " + ex.Message); continue; }
                string dest = PathUtil.UniquePath(Path.Combine(destDir, PathUtil.SanitizeFileName(it.Name)), takenDests);
                var item = it;   // 闭包捕获：每次循环一个新变量，避免所有回调指向同一个
                jobs.Add(new DownloadJob
                {
                    Name = item.Name, Url = item.Url, Dest = dest,
                    // 降速自愈跟随「链接池换链加速下载」：关掉后只有直链失效才换链。
                    EnableSpeedHeal = _settings.AltLinks > 1,
                    // 链龄起点：排队太久时引擎会在开跑前主动换链（见 UrlIssuedUtc 的注释）。
                    UrlIssuedUtc = DateTime.UtcNow,
                    // T71：链自身声明的过期时刻（夸克/UC 300 秒、阿里 4 小时、迅雷随分享方）。
                    // 引擎有它就不用固定 TTL 猜，阿里任务不会再每 4 分钟白换一次链。
                    UrlExpiresUnix = LinkQuality.ExpiresUnix(item.Url),
                    Cookie = DownloadCookie,
                    // 🚨 2026-11-22：同第一处 —— 会话续期后让下载请求跟着用新 Cookie；
                    //   账号被切走时回调返回 null，引擎退回这份快照。
                    CookieProvider = () => LiveCookieFor(srcKind, item.AccountKey),
                    Referer = OwnDownloadReferer,
                    UserAgent = OwnDownloadUserAgent,
                    Origin = OwnDownloadOrigin,
                    UseOpenSsl = OwnDownloadUseOpenSsl,
                    UseH2 = GeZi.DownloadEngine.Models.H2Switch.Enabled,
                    // 同上：按任务实际来源网盘限流，不按当前登录账号。
                    MaxParallelCount = ThreadsFor(srcKind),
                    // 全场总速上限（0 = 不限）：用户报「全家网络卡」时靠它压住出口带宽。
                    MaxTotalSpeedBytes = TotalSpeedCapBytes,
                    // 慢连接的绝对下限也按网盘分档（见 SlowFloorFor 的注释）：
                    // 阿里/UC 单 IP 总配额低，用夸克的 16KB/s 会把全部连接误判成慢。
                    SlowFloorBps = SlowFloorFor(srcKind),
                    // 2026-11-05：下载数据面按网盘补齐客户端头，与取链身份一致。
                    PanKind = (int)srcKind,
                    // 🚨 2026-11-14：快速校验开关（设置页「严格校验」默认关）。
                    StrictVerify = policy.StrictVerify,
                    ExtraHeaders = DownloadExtraHeadersFor(srcKind),
                    Threads = i < alloc.Length ? alloc[i] : ThreadsFor(srcKind),
                    Md5 = item.Md5, Sha1 = item.Sha1, Sha256 = item.Sha256,
                    // 分片根目录：留空 = 与目标同级（默认）。非空则分片集中存放，
                    // 下载目录不被 .qparts 污染，也支持分片跨盘（如放 SSD）。
                    PartsRoot = string.IsNullOrWhiteSpace(policy.PartsRoot) ? null : policy.PartsRoot,
                    // 2026-11-04：源文件指纹（同上一处，见 BuildSourceKey 的注释）。
                    SourceKey = BuildSourceKey(item.Size, (int)srcKind, item.Fid),
                    // 直链带时效签名，长任务下到一半会过期。
                    // 给下载器一个"重新取链"的口子，它就能自动换链续传，而不是整个任务失败。
                    LinkRefresher = ct2 => RefreshLinkAsync(item, ct2),
                    AlternateUrls = await ResolveAlternateUrlsAsync(item, ct).ConfigureAwait(true),
                    AlternateUrlsRefresher = c => ResolveAlternateUrlsAsync(item, c),
                    // 免转存（从分享直接取链）→ 续传取不到新链，失败文案别承诺"可续传"
                    ResumeCannotRefresh = item.FromShare,
                    // 续传上下文：写进「未完成任务」记录后，程序重启也能重取链接着下。
                    Pending = new PendingInfo
                    {
                        PwdId = _share.PwdId, Stoken = _share.Stoken,
                        Passcode = item.Passcode,   // 从 item 拿（await 之后不在 UI 线程）
                        Fid = item.Fid, Token = item.Token,
                        FromShare = item.FromShare, RelDir = item.RelDir ?? "",
                        Dest = dest, Size = item.Size,
                        Md5 = item.Md5, Sha1 = item.Sha1, Sha256 = item.Sha256,
                        // 自动重解析分享的上下文（stoken 过期时换新凭证用）
                        StartFid = item.StartFid, ShareRelDir = item.ShareRelDir,
                        PanKind = (int)srcKind,
                        // 🚨 2026-11-14：同第一处 —— 记下账号指纹，避免换账号后续传串号。
                        AccountTag = ComputeAccountTag((int)srcKind),
                        // 🚨 2026-11-03：同第一处 —— 链接与转存 fid 都要落进续传记录。
                        ShareUrl = item.ShareUrl ?? _share.ShareUrl,
                        SavedFid = item.SavedFid,
                    },
                });
                TrackItemForDest(dest, item);
            }
            return jobs;
        }


        private async Task<List<ShareFileItem>> CollectFilesAsync(IEnumerable<ShareFileItem> items,
            string relPrefix, int depth, CancellationToken ct = default(CancellationToken),
            Action onFileFound = null)
        {
            var result = new List<ShareFileItem>();
            foreach (var it in items)
            {
                ct.ThrowIfCancellationRequested();   // 每一层每个条目都查一次 → 终止响应足够快
                if (it.IsDir)
                {
                    if (depth >= 40)
                        continue;
                    List<QuarkFileEntry> children;
                    try
                    {
                        // ⚠️ 这里必须显式分支：下面的 catch 是"跳过该目录继续"，
                        if (!ShareMode)
                        {
                            children = new List<QuarkFileEntry>(
                                await OwnListDirAsync(it.Fid).ConfigureAwait(true));
                        }
                        else if (UsesProvider)
                        {
                            var page = await FetchOtherPanDirPageAsync(it.Fid, 1)
                                .ConfigureAwait(true);
                            children = page.Items;
                        }
                        else
                        {
                            children = await ShareClient.ShareDetailAsync(_share.PwdId, _share.Stoken, it.Fid);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;   // 取消不能被下面的"容错 continue"吞掉
                    }
                    catch
                    {
                        continue;
                    }
                    ct.ThrowIfCancellationRequested();
                    var kids = children.Select(c => new ShareFileItem
                    {
                        Fid = c.Fid, Name = c.Name, Size = c.Size, IsDir = c.IsDir, Token = c.Token,
                    }).ToList();
                    var sub = await CollectFilesAsync(
                        kids, Path.Combine(relPrefix, PathUtil.SanitizeFileName(it.Name)), depth + 1, ct,
                        onFileFound);
                    result.AddRange(sub);
                }
                else
                {
                    result.Add(new ShareFileItem
                    {
                        Fid = it.Fid, Name = it.Name, Size = it.Size, IsDir = false,
                        Token = it.Token, RelDir = relPrefix,
                    });
                    if (onFileFound != null)
                        onFileFound();
                }
            }
            return result;
        }


        private async Task<List<DownloadItem>> GetDownloadItemsAsync(List<ShareFileItem> files,
            CancellationToken ct = default(CancellationToken), bool forceNoSave = false)
        {
            if (ShareMode)
            {
                // 🚨 非夸克网盘（阿里 / 迅雷）必须走各自 provider 的取链路径（2026-10-25 修）。
                // 必然失败，表现就是用户说的「除了夸克以外所有网盘解析文件后无法入队下载」。
                if (_share.Kind == PanKind.Aliyun || _share.Kind == PanKind.Xunlei)
                {
                    LogDetail("按「" + PanUrlParser.DisplayNameOf(_share.Kind) + "」的取链方式入队。");
                    return await NoSaveGetItemsAsync(files, ct);
                }

                // 用户要求给「免转存下载」一个显式入口。
                if (forceNoSave)
                {
                    LogDetail("按你的选择走「免转存」路径：不写入网盘，直接从分享取链。");
                    return await NoSaveGetItemsAsync(files, ct);
                }

                // ⚠️ 这里必须按**当前分享属于哪家**取 Cookie，不能用夸克那份：
                string shareCookie = _share.Kind == PanKind.Uc
                    ? _settings.UcCookie
                    : _settings.Cookie;
                bool loggedIn = !string.IsNullOrEmpty(shareCookie);
                if (loggedIn)
                {
                    LogDetail("已登录，走「转存→取直链」路径（更稳定）");
                    try
                    {
                        return await SaveAndGetItemsAsync(files, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;   // 终止入队：原样上抛，不能被下面的"容量降级"当成失败处理
                    }
                    catch (CapacityDowngradeException)
                    {
                        // （不写入网盘、直接从分享取链），而不是让整批任务失败。
                        Log("网盘容量不足，已自动改用「免转存」路径取直链（不写入网盘）。");
                        ct.ThrowIfCancellationRequested();
                        return await NoSaveGetItemsAsync(files, ct);
                    }
                }
                LogDetail("未登录，走「免转存」路径（游客可能受额度限制）");
                return await NoSaveGetItemsAsync(files, ct);
            }
            return await DriveGetItemsAsync(files, ct);
        }


        /// <summary>取一批文件的直链（UI 侧薄包装）。</summary>
        /// <param name="transit">true = 这些 fid 在「转存用的中转文件夹」里，归属**当前分享那一家**的账号， 必须用 取链，而不是当前登录账号的客户端。</param>
        private async Task<Dictionary<string, DownloadLink>> FetchUrlsWithRetryAsync(
            List<LinkTarget> targets, bool fromShare, CancellationToken ct = default(CancellationToken),
            bool transit = false)
        {
            var outcome = await LinkFetchPipeline.FetchAsync(
                targets,
                // ⚠️ 每次都重新走属性（它会同步账号指纹），不要在方法开头取一次快照：
                //    取链耗时几秒到几十秒，期间用户可能切了账号，用旧作用域的缓存等于把别家的链喂给下载器。
                fid => LinkCacheForAccount.GetLink(fid),
                link => LinkCacheForAccount.PutLink(link),
                batch => FetchBatchAsync(batch, fromShare, transit),
                LogDetail, Log, ct);
            return outcome.Links;
        }




        /// <summary>取一批的原始实现（路由 → 网关）。</summary>
        private async Task<List<DownloadLink>> FetchBatchAsync(IList<LinkTarget> batch, bool fromShare,
            bool transit = false)
        {
            // 「走哪条取链路」只有一份判据（LinkRoutePolicy）：原来这段 if 链里散着
            switch (LinkRoutePolicy.Decide(transit, fromShare, ShareMode, _share.Kind, _panAccount.ActiveKind))
            {
                case LinkFetchRoute.Transit:
                    // 转存到中转文件夹后的取链：文件属于**当前分享那一家**的账号（夸克或 UC），
                    // 必须用 TransitClient。用 _panAccount.Client 会在「登录迅雷、下 UC 分享」时拿错客户端。
                    return await LinkFetchGateway
                        .FetchTransitAsync(TransitClient, batch).ConfigureAwait(true);

                case LinkFetchRoute.PanProviderShare:
                    // 阿里/迅雷分享：provider 的免转存取链。
                    return await LinkFetchGateway
                        .FetchProviderShareAsync(_share.Provider, _share.ShareRef, batch).ConfigureAwait(true);

                case LinkFetchRoute.QuarkShare:
                    return await LinkFetchGateway
                        .FetchQuarkShareAsync(ShareClient, _share.PwdId, _share.Stoken, batch).ConfigureAwait(true);

                default:
                {
                    // 自有网盘：夸克/UC 走全局活客户端，阿里/迅雷走 provider
                    // （区别由 OwnLinksAsync 内部按同一份判据分派）。
                    var files = new List<PanFileEntry>(batch.Count);
                    foreach (var t in batch)
                    {
                        files.Add(new PanFileEntry
                        {
                            Fid = t.Fid,
                            Token = t.Token ?? "",
                            Name = t.Name ?? "",
                        });
                    }
                    var links = await OwnLinksAsync(files).ConfigureAwait(true);
                    return links == null ? new List<DownloadLink>() : new List<DownloadLink>(links);
                }
            }
        }



        /// <summary>重新获取某个文件的直链。</summary>
        /// <summary>取多条备用直链，供分片分流使用。</summary>
        private async Task<IList<string>> ResolveAlternateUrlsAsync(DownloadItem item, CancellationToken ct)
        {
            // 2026-11-21：开关从「只能靠环境变量」改成「读配置文件，环境变量可临时覆盖」。
            if (_altLinksUnavailable)
            {
                LogDetail("多直链：本轮已确认拿不到多条不同链，不再重试（换链走单链取链）。");
                return null;
            }

            int want = 1;
            string env = null;
            try
            {
                env = Environment.GetEnvironmentVariable("GEZI_ALT_LINKS");
                int n;
                if (!string.IsNullOrEmpty(env) && int.TryParse(env, out n)) want = n;
                else if (_settings != null) want = _settings.AltLinks;
            }
            catch { want = 1; }

            if (want < 2)
            {
                // 这条以前是静默返回的，结果整轮下载跑完都不知道多链到底有没有开起来。
                LogDetail("多直链：配置 AltLinks=" + (_settings == null ? "?" : _settings.AltLinks.ToString())
                    + "，环境变量=" + (env ?? "未设置") + " → 实际 " + want + " 条，走单链。");
                return null;
            }
            if (want > 5) want = 5;   // 再多就是明显的异常客户端特征

            // 只给大文件分流：小文件几秒就下完，多取两次链不划算，
            // 一次下几百个小文件时还会把取链接口打成热点。
            if (item == null || item.Size < 200L * 1024 * 1024)
            {
                LogDetail("多直链：文件小于 200 MB（" + (item == null ? -1 : item.Size) + " 字节），不取多链。");
                return null;
            }

            var list = new List<string>(want);
            for (int i = 0; i < want; i++)
            {
                try
                {
                    string u = await RefreshLinkAsync(item, ct).ConfigureAwait(true);
                    if (string.IsNullOrEmpty(u))
                    {
                        LogDetail("多直链：第 " + (i + 1) + "/" + want + " 次取链返回空。");
                        continue;
                    }
                    if (list.Contains(u))
                    {
                        // 关键判据：如果每次都落在这里，说明服务端对同一 fid
                        // 短时间内返回同一条签名，「一次取 N 条不同链」这条路不成立。
                        LogDetail("多直链：第 " + (i + 1) + "/" + want + " 次取到 "
                            + LinkFingerprint(u) + "，与前序重复，丢弃。");
                        continue;
                    }
                    list.Add(u);
                    LogDetail("多直链：第 " + (i + 1) + "/" + want + " 次取到 " + LinkFingerprint(u) + "，新链。");
                }
                catch (Exception ex)
                {
                    // 单次取链失败不算错，能凑几条算几条
                    LogDetail("多直链：第 " + (i + 1) + "/" + want + " 次取链异常：" + ex.Message);
                }
            }

            if (list.Count < 2)
            {
                // 本轮不再试了。否则每次自愈都会再打 N 次取链接口，
                // 恰好是 23018 风控最敏感的行为 —— 拿不到就该老实退回去。
                _altLinksUnavailable = true;
                LogDetail("多直链：只拿到 " + list.Count + " 条唯一链（要 ≥2 才建池），"
                    + "退回单链，本轮不再尝试。");
                return null;
            }
            // 连接池是按 host 分的：只有落在不同 host 上的链才会各自建池、各吃一份连接额度。
            // 同一个 host 的多条链只是换个签名，能不能叠加额度就全看服务端怎么算 —— 这条日志是判断依据。
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string u in list)
            {
                try { hosts.Add(new Uri(u).Authority); }
                catch
                {
                    // 这里只是给下面那行 LogDetail 统计落在几个 host；解析失败的链照样参与分片分配，hosts.Count 少算一个只影响日志可读性。
                }
            }
            LogDetail("多直链分流：已取到 " + list.Count + " 条直链，分布在 " + hosts.Count
                + " 个主机（" + string.Join("、", hosts) + "），分片按起点取模分配。");
            return list;
        }

        /// <summary>直链的不可逆指纹：只用于日志判断「两次取链拿到的是不是同一条」。</summary>
        private static string LinkFingerprint(string url)
        {
            try
            {
                var u = new Uri(url);
                using (var md5 = System.Security.Cryptography.MD5.Create())
                {
                    byte[] h = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(url));
                    return u.Authority + "#" + BitConverter.ToString(h, 0, 4).Replace("-", "").ToLowerInvariant();
                }
            }
            catch
            {
                return "无法解析";
            }
        }

        private async Task<string> RefreshLinkAsync(DownloadItem item, CancellationToken ct)
        {
            if (item == null || string.IsNullOrEmpty(item.Fid))
                return null;

            // 🚨 2026-11-22：换链一律用**任务自己的**上下文（item 上的快照）。
            // 轻则取不到链（任务失败），重则取到**另一个账号里的同名文件**。
            PanKind kind = item.PanKind;

            // 「同一个账号永远换不了链」。照常取链，真换了账号时取链会失败，
            string mismatch = CheckItemAccountMismatch(item);
            if (!string.IsNullOrEmpty(mismatch))
                Log("换链提示「" + item.Name + "」：" + mismatch);

            // 先看一眼能省一次接口调用。但注意：下载器**是因为旧链失败才来刷新**的，
            // 所以这里必须**绕过命中缓存**，否则会把同一条坏链再喂回去 → 死循环。
            LinkCacheForAccount.Invalidate(item.Fid);

            List<DownloadLink> links;
            if (item.FromShare && (kind == PanKind.Aliyun || kind == PanKind.Xunlei))
            {
                // 🚨 2026-11-22：原来是 `UsesProvider`（读全局 _share.Kind）+ `_share.Provider` / `_share.ShareRef`，
                var shareProvider = ProviderForKind(kind);
                if (shareProvider == null)
                {
                    LogDetail("换链失败：当前没有可用的 " + PanUrlParser.DisplayNameOf(kind)
                        + " 会话（这条任务来自该网盘的分享）");
                    return null;
                }

                try
                {
                    var oneTarget = new List<LinkTarget>
                    {
                        new LinkTarget { Fid = item.Fid, Name = item.Name, Token = item.Token ?? "" },
                    };
                    var fresh = await LinkFetchGateway
                        .FetchProviderShareAsync(shareProvider, BuildShareRefForItem(item), oneTarget, ct)
                        .ConfigureAwait(false);
                    var hit2 = LinkPick.FirstUsable(fresh);
                    if (hit2 != null)
                    {
                        // 重取链又转存了一份 —— 记下来（含落盘），终态一起删。
                        NoteStored(item, kind, hit2.StoredId);
                        LinkCacheForAccount.Put(item.Fid, hit2.DownloadUrl);
                        return hit2.DownloadUrl;
                    }
                }
                catch (Exception ex)
                {
                    LogDetail("刷新直链失败（" + PanUrlParser.DisplayNameOf(_share.Kind) + "）: " + ex.Message);
                }
                return null;
            }

            if (item.FromShare)
            {
                // 当前会话后续取链都用新值（下载器回调在线程池线程，不能读 PassBox，
                // 🚨 2026-11-22：改用 item 自己的 PwdId/Stoken 与按任务网盘取的 client。
                var shareClient = ClientForKind(kind);
                if (shareClient == null)
                {
                    LogDetail("换链失败：当前没有可用的 " + PanUrlParser.DisplayNameOf(kind)
                        + " 客户端（这条任务来自该网盘的分享）");
                    return null;
                }

                string url = await GetShareLinkWithReResolveAsync(
                    shareClient, item.Fid, item.Token, item.PwdId, item.Stoken, item.Passcode,
                    item.StartFid, item.ShareRelDir,
                    (freshStoken, freshToken) =>
                    {
                        // 新凭证只回写这条任务，**绝不再动全局 _share.Stoken** ——
                        // 全局那份可能已经是另一个分享的了，写回去就是串台。
                        item.Stoken = freshStoken;
                        item.Token = freshToken;
                    }, ct).ConfigureAwait(false);
                if (url != null)
                    LinkCacheForAccount.Put(item.Fid, url);   // 新链写回缓存，供后续同类操作复用
                return url;
            }
            else
            {
                // 自有网盘：按**这条任务所属的网盘**取客户端（夸克/UC 走 QuarkClient，
                // 阿里/迅雷走 provider）。不能再用"当前网盘"那套 —— 切过网盘之后就取错了家。
                var one = new List<PanFileEntry>
                {
                    new PanFileEntry { Fid = item.Fid, Token = item.Token ?? "" },
                };
                links = (await OwnLinksForKindAsync(kind, one).ConfigureAwait(false)).ToList();
            }

            if (links == null)
                return null;
            var hit = LinkPick.FirstUsable(links);
            string u = hit == null ? null : hit.DownloadUrl;
            if (u != null)
            {
                // 新链可能带新的哈希；更新到 item，完成校验时用同一份。
                item.Md5 = hit.Md5;
                item.Sha1 = hit.Sha1;
                item.Sha256 = hit.Sha256;
                // 自有网盘重取链（阿里走转存兜底）也可能再转存一份。
                if (!string.IsNullOrEmpty(hit.StoredId))
                {
                    // 兜底判据用**这条任务的网盘**（2026-11-22 起不再读全局 DownloadPanKind）：
                    // 记错网盘的话，终态清理会去找错客户端删，删不掉还留一堆残留目录。
                    PanKind storedKind = item.StoredKind == default(PanKind) ? item.PanKind : item.StoredKind;
                    NoteStored(item, storedKind, hit.StoredId);
                }
                LinkCacheForAccount.PutLink(hit);   // 新链写回缓存，供后续同类操作复用
            }
            return u;
        }

        /// <summary>这条任务所属网盘的 QuarkClient（夸克/UC）。</summary>
        private QuarkClient ClientForKind(PanKind kind)
        {
            QuarkClient c;
            if (_panAccount.QuarkCache.TryGetValue(kind, out c) && c != null)
                return c;
            if (_panAccount.ActiveKind == kind && _panAccount.Client != null)
                return _panAccount.Client;
            return null;
        }

        /// <summary>这条任务所属网盘的 provider（阿里/迅雷）。</summary>
        private IPanProvider ProviderForKind(PanKind kind)
        {
            IPanProvider p;
            if (_panAccount.ProviderCache.TryGetValue(kind, out p) && p != null)
                return p;
            if (_panAccount.ActiveKind == kind && _panAccount.OwnProvider != null)
                return _panAccount.OwnProvider;
            return null;
        }

        /// <summary>按任务自己的字段重建分享引用（阿里/迅雷分享换链要用）。</summary>
        private PanShareRef BuildShareRefForItem(DownloadItem item)
        {
            return new PanShareRef
            {
                Kind = item.PanKind,
                ShareId = item.PwdId ?? "",
                Passcode = item.Passcode ?? "",
                StartFid = string.IsNullOrEmpty(item.StartFid) ? "0" : item.StartFid,
                RawUrl = item.ShareUrl ?? "",
            };
        }

        /// <summary>按指定网盘取自有网盘的直链。</summary>
        private async Task<IReadOnlyList<DownloadLink>> OwnLinksForKindAsync(PanKind kind, IList<PanFileEntry> files)
        {
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();

            if (LinkRoutePolicy.ChannelOf(kind) == LinkChannel.QuarkLike)
            {
                var client = ClientForKind(kind);
                if (client == null)
                {
                    LogDetail("换链失败：当前没有可用的 " + PanUrlParser.DisplayNameOf(kind) + " 客户端");
                    return new List<DownloadLink>();
                }

                var targets = new List<LinkTarget>(files.Count);
                foreach (var f in files)
                    targets.Add(new LinkTarget { Fid = f.Fid, Token = f.Token ?? "", Name = f.Name ?? "" });
                return await LinkFetchGateway.FetchQuarkOwnAsync(client, targets).ConfigureAwait(false);
            }

            var provider = ProviderForKind(kind);
            if (provider == null)
            {
                LogDetail("换链失败：当前没有可用的 " + PanUrlParser.DisplayNameOf(kind) + " 会话");
                return new List<DownloadLink>();
            }
            var targets2 = new List<LinkTarget>(files.Count);
            foreach (var f in files)
                targets2.Add(new LinkTarget { Fid = f.Fid, Token = f.Token ?? "", Name = f.Name ?? "" });
            return await LinkFetchGateway.FetchProviderOwnAsync(provider, targets2).ConfigureAwait(false);
        }

        /// <summary>这条任务的账号和「现在登录的账号」是不是同一个 —— 只用来**解释**，不拦截。</summary>
        private string CheckItemAccountMismatch(DownloadItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.AccountKey))
                return "";

            string now = ComputeAccountTag((int)item.PanKind);
            if (string.IsNullOrEmpty(now))
                return "";
            if (string.Equals(now, item.AccountKey, StringComparison.Ordinal))
                return "";
            // 只有同一类可靠身份才比较（见 Pending 那边同款注释）：
            // 老任务是 dev: 设备号，现在算出来是 aid: 账号 id，比了只会误报。
            if (!GeZi.Core.Support.AccountIdentity.Comparable(now, item.AccountKey))
                return "";

            string panName = PanUrlParser.DisplayNameOf(item.PanKind);
            string shortKey = item.AccountKey.Length > 8 ? item.AccountKey.Substring(0, 8) + "…" : item.AccountKey;
            return "这条任务是用另一个 " + panName + " 账号（" + shortKey + "）创建的，当前主账号不是它。"
                + "换回原来的账号再继续即可，已下载的部分都在，不会重下。";
        }


        /// <summary>刷新合并按钮的文案与图标：有任务在跑 → 「⏸ 暂停全部」；否则有暂停的 → 「▶ 恢复全部」； 都没有 → 置灰（点了也没意义）。</summary>
        /// <param name="force">true = 忽略签名缓存强制重建（按钮刚被点击时用）。</param>
        private void UpdatePauseAllButton(bool force = false)
        {
            if (PauseAllBtn == null) return;

            bool anyRunning = _tasks.Any(t => t.State == JobState.Downloading || t.State == JobState.Queued);
            bool anyPaused = _tasks.Any(t => t.State == JobState.Paused);
            string sig = anyRunning ? "run" : (anyPaused ? "pause" : "idle");
            if (!force && sig == _pauseAllSig) return;
            _pauseAllSig = sig;

            PauseAllBtn.IsEnabled = anyRunning || anyPaused;
            if (anyRunning)
            {
                PauseAllBtn.Content = BuildToolIconText("IconPause", "暂停全部", 2.0);
                PauseAllBtn.ToolTip = "暂停所有正在下载 / 排队的任务";
            }
            else if (anyPaused)
            {
                PauseAllBtn.Content = BuildToolIconText("IconPlay", "恢复全部", 1.6);
                PauseAllBtn.ToolTip = "恢复所有已暂停的任务";
            }
            else
            {
                // 没有任务时按钮置灰。文案固定显示「暂停全部」——
                // 显示「恢复全部」会让人以为"有东西被暂停了、可以恢复"。
                PauseAllBtn.Content = BuildToolIconText("IconPause", "暂停全部", 2.0);
                PauseAllBtn.ToolTip = "当前没有任务";
            }
        }


        /// <summary>暂停单个任务（右键菜单与行内按钮共用）。</summary>
        private void PauseTask(TaskItem t)
        {
            if (t == null) return;
            if (t.State == JobState.Downloading || t.State == JobState.Queued)
            {
                t.Job.PauseJob();
                // ⚠️ 必须先置 PauseRequested 再改 State：进度上报永远报 Downloading，
                t.PauseRequested = true;
                t.State = JobState.Paused;
                // 立刻把速度归零。
                t.Speed = 0;
                Log("已暂停: " + t.Name);
            }
            else
            {
                Log("该任务当前状态不可暂停（" + t.StatusText + "）");
            }
        }


        /// <summary>取消单个任务（右键菜单可能一次取消多个）。</summary>
        private void CancelTask(TaskItem t)
        {
            if (t == null) return;
            if (t.State == JobState.Downloading || t.State == JobState.Queued
                || t.State == JobState.Paused || t.State == JobState.Cancelling)
            {
                t.Job.CancelJob();
                // 与 CancelAll 同理：立即置「取消中」，否则窗口期内它看着还是
                // 「下载中」，用户点「清空已完成」清不掉会以为按钮坏了。
                t.State = JobState.Cancelling;
                // 实测根因**不在"丢弃"那一步**（那条路径本来就删）：而是**被取消的任务
                Log("已请求取消: " + t.Name + "（将清理本地未下完的部分）");
                CleanupCanceledTaskAsync(t.Job.Dest, t.Name);
            }
            else
            {
                Log("该任务当前状态不可取消（" + t.StatusText + "）");
            }
        }


        /// <summary>取消任务后清理它的本地残留：分片目录 / 续传元数据 / 未下完的目标文件。</summary>
        private void CleanupCanceledTaskAsync(string dest, string taskName)
        {
            if (string.IsNullOrEmpty(dest)) return;

            // ⚠️ AllPartsRoots() 要读 _settings，必须在 UI 线程先取好再进后台线程。
            var roots = AllPartsRoots();
            string name = taskName ?? "任务";

            var th = new Thread(() =>
            {
                long freed = 0;
                bool ok = false;

                for (int attempt = 0; attempt < 12; attempt++)
                {
                    if (attempt > 0) Thread.Sleep(250);

                    ok = true;
                    try
                    {
                        foreach (string path in PartsPaths.EnumeratePartialPaths(dest, roots))
                        {
                            freed += PathSizeSafe(path);
                            TryDeletePath(path);
                            if (Directory.Exists(path) || File.Exists(path)) ok = false;
                        }

                        // 目标文件本身（未下完的残件；共写模式下它可能是预分配的满尺寸空洞文件）
                        if (File.Exists(dest))
                        {
                            freed += PathSizeSafe(dest);
                            try { File.Delete(dest); } catch { /* 删不掉通常是文件还被占用；紧接的 File.Exists(dest) 复查会把它记成未清干净（ok=false），下次启动的自动清扫再兜底回收。 */ }
                            if (File.Exists(dest)) ok = false;
                        }
                    }
                    catch { ok = false; }

                    if (ok) break;
                }

                try
                {
                    LogFromWorker(ok
                        ? string.Format("已清理「{0}」的本地残留（释放 {1}）。",
                            name, Util.FormatSize(freed))
                        : string.Format("「{0}」的本地残留有文件正被占用，未能全部删除；"
                            + "下次启动的自动清扫会兜底回收。", name));
                }
                catch
                {
                    // LogFromWorker 只走 EnqueueLog / FileLog，两者各自带 try/catch，后台线程不会因为最后一行日志抛错；清扫结果已经写进日志。
                }
            })
            {
                IsBackground = true,          // 后台线程：不阻止程序退出
                Name = "GeZi-CancelCleanup",
            };
            th.Start();
        }


        /// <summary>启动时在**后台线程**清扫过期分片残留（移植自 Python Flet 版的 `_sweep_stale_parts`）。</summary>
        /// <summary>浅层探测：这些目录里**有没有任何** `.qparts` 目录（不递归深扫）。</summary>
        private static bool HasAnyQparts(IList<string> roots, string outDir)
        {
            var dirs = new List<string>();
            if (roots != null) dirs.AddRange(roots);
            if (!string.IsNullOrWhiteSpace(outDir)) dirs.Add(outDir);

            foreach (string raw in dirs)
            {
                string dir = (raw ?? "").Trim();
                if (dir.Length == 0) continue;
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    // ① 根本身就是 .qparts
                    if (dir.EndsWith(".qparts", StringComparison.OrdinalIgnoreCase))
                        return true;
                    // ② 根下一层有没有 .qparts
                    if (Directory.GetDirectories(dir, "*.qparts").Length > 0)
                        return true;
                }
                catch
                {
                    // 权限/占用 —— 当作没有，下次再试
                }
            }
            return false;
        }


        private void StartPartsSweep()
        {
            var roots = AllPartsRoots();
            string outDir = EffectiveOutDir();

            // 🚨🚨 2026-11-04 修「用户：我的下载器根本没有分片这个东西，为什么还清扫分片」：
            var t = new Thread(() =>
            {
                try
                {
                    // 🚨 先做**浅层探测**：融合引擎不产生 .qparts，
                    if (!HasAnyQparts(roots, outDir))
                        return;

                    var r = PartsSweeper.Sweep(roots, PartsSweeper.DefaultMaxAgeDays);
                    // 默认 {dest}.qparts 不在 roots 里，单独扫一遍下载目录。
                    var d = PartsSweeper.SweepDefault(
                        string.IsNullOrWhiteSpace(outDir) ? null : new[] { outDir },
                        PartsSweeper.DefaultMaxAgeDays);

                    int removed = r.Removed + d.Removed;
                    int skipped = r.Skipped + d.Skipped;
                    long freed = r.FreedBytes + d.FreedBytes;
                    // 🚨 只有**真的删了东西**才打日志。
                    if (removed > 0)
                    {
                        LogFromWorker(string.Format(
                            "已清理历史遗留的临时下载文件 {0} 个（{1}），跳过 {2} 个被占用的。",
                            removed, Util.FormatSize(freed), skipped));
                    }

                    // 上次“软删除”时文件仍被占用而留下的 *.gezi-deleting：
                    // 现在进程刚启动，不可能再被占用，直接收尾。
                    var sweepRoots = new List<string>();
                    sweepRoots.AddRange(roots);
                    if (!string.IsNullOrWhiteSpace(outDir))
                        sweepRoots.Add(outDir);
                    int pending = PartsPaths.SweepPendingDeletes(sweepRoots);
                    if (pending > 0)
                        LogFromWorker(string.Format(
                            "残留清理：删除了 {0} 个上次未能删除的半成品文件。", pending));
                }
                catch (Exception ex)
                {
                    try { LogFromWorker("临时下载文件清扫失败（已忽略）: " + ex.Message); } catch { /* 包的是 LogFromWorker，日志链路自身已兜底；清扫失败本来就被设计成「下次启动再试」，不影响本次启动。 */ }
                }
            })
            {
                IsBackground = true,             // 后台线程：不阻止程序退出
                Name = "GeZi-PartsSweep",
            };
            t.Start();

            // 🚨 2026-11-04：这条日志**删掉了**。
        }


        /// <summary>免转存取链：先用手头的（可能已过期的）stoken / share_fid_token 试一次； 失败就**自动重解析分享** —— 重新申请 stoken、沿 ShareRelDir 逐级展开定位 目标文件拿到新的 …</summary>
        /// <param name="client">取链用的客户端（续传路径可能是局部 client，不能假设是 _panAccount.Client）。</param>
        /// <summary>取一个分享内文件的直链（UI 侧包装）。</summary>
        /// <returns>直链；彻底失败返回 null（调用方按原逻辑提示"需重新解析分享"）。</returns>
        private async Task<string> GetShareLinkWithReResolveAsync(
            QuarkClient client, string fid, string token, string pwdId, string stoken,
            string passcode, string startFid, string shareRelDir,
            Action<string, string> onReResolved, CancellationToken ct)
        {
            if (client == null || string.IsNullOrEmpty(fid) || string.IsNullOrEmpty(pwdId))
                return null;

            var res = await client.ResolveShareLinkAsync(
                fid, token, pwdId, stoken, passcode, startFid, shareRelDir,
                onReResolved, LogDetail, ct).ConfigureAwait(false);

            if (res == null || res.Url == null)
            {
                // 重解析成功但第二次取链还是失败 → 静默返回 null（onReResolved 已经把新凭据写回）
                if (res != null && !res.ReResolved)
                    LogDetail("分享直链获取失败，自动重新解析分享也没有成功（分享可能已被取消、删除或改了提取码）。");
                return null;
            }

            if (res.ReResolved)
                LogDetail("分享凭证已过期，已自动重新解析分享并拿到新直链。");
            return res.Url;
        }


        // 🚨 2026-11-07：`SelectedThreads()` **已彻底删除**。


        /// <summary>当前生效 + 历史用过的**全部分片根目录**，用于清理/统计残留分片。</summary>
        private List<string> AllPartsRoots()
        {
            var outList = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string d)
            {
                d = (d ?? "").Trim();
                if (d.Length == 0) return;
                string k;
                try { k = Path.GetFullPath(d); }
                catch { k = d; }
                if (seen.Add(k)) outList.Add(d);
            }

            // 但 **历史清单必须继续读** —— 老用户旧目录里的 .qparts 残留就靠它才扫得到、清得掉。
            var policy = UiPolicy;
            Add(policy.PartsRoot);
            foreach (var d in policy.PartsDirsKnown) Add(d);
            return outList;
        }

        // ⚠️ 2026-11-01（用户拍板方案 B）：OnBrowsePartsRoot / OnOpenPartsRoot 两个方法已删除，
    }
}
