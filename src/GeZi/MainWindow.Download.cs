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
                // 诊断级分片噪音只落盘。
                bool summaryLine = msg != null && msg.StartsWith("（同类", StringComparison.Ordinal);
                LogLevel level = summaryLine ? LogLevel.Trace : LogClassify.Of(msg, detail);
                bool trace = level == LogLevel.Trace;

                // 🚨🚨2026-12-05：先落盘再判队列；磁盘不可丢。
                FileLog.Write(level, text);

                if (_logQueue.Count >= MaxQueuedLogLines)
                {
                    // 只提示一次，免撑队列。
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
                // FileLog.Write自兜底；此处吞入队异常，主流程无碍。
            }
        }


        /// <summary>进入「入队中」（**可终止**）。</summary>
        /// <returns>false = 本次点击**不应开始新的入队** —— 要么已在入队（本次点击已被当作 「终止」处理并触发了取消），要么按钮正被别的加载态占用（拒绝重入）。</returns>
        private bool BeginEnqueue(Button btn)
        {
            if (_enqueueCts != null)
            {
                // 入队中→再点=终止
                RequestCancelEnqueue();
                return false;
            }

            // 他态按钮→拒重入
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
                // 立刻「正在终止…」并收回可点，免连点Cancel。
                if (_enqueueBusyBtn != null && _busyButtons.Contains(_enqueueBusyBtn))
                {
                    _enqueueBusyBtn.Content = UiBusy.BuildContent("正在终止…", _enqueueBusyBtn);
                    _enqueueBusyBtn.IsHitTestVisible = false;
                }
            }
            catch
            {
                // LogDetail不抛⇒_enqueueCts.Cancel必执行；EndEnqueueAsync还原文案。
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


        // ---- 分享解析 ----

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
                // 仅清输入框，失败可手删。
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

                // 先原样抠URL（保fid/查询串），胜于按PwdId重建。
                var m = Regex.Match(text, @"https?://[^\s""'<>）】\]]+");
                string url = null;
                if (m.Success && m.Value.IndexOf("/s/", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    url = m.Value;
                }
                else
                {
                    // 退路：按PwdId重建。
                    var info = ShareUrlParser.Parse(text);
                    if (!string.IsNullOrEmpty(info.PwdId))
                        url = "https://pan.quark.cn/s/" + info.PwdId;
                }

                if (string.IsNullOrEmpty(url))
                    return;   // 不是分享链接 → 原样粘贴，别动用户的东西

                // 覆盖粘贴内容
                e.DataObject = new DataObject(DataFormats.UnicodeText, url);

                // 文案带码则填上，便于排查。
                // 🚨2026-11-15：原仅夸克/UC的ShareUrlParser提码，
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
            // 与分享家无关；须先于UsesProvider，否则UC分享后切网盘走错。
            if (!ShareMode)
                return OwnListDirPageAsync(fid, page);

            // 非夸克分享走IPanProvider；其ListShareAsync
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

            // 字段搬运走PanEntryMapper（可自测）。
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

            // 只算刚露出的文件夹。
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

            // 非夸克盘：大小求和走provider。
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
            // 上下文变则不写缓存，免记错账号。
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
            // 递归展开+取直链→「入队中…」；可点=终止。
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


        // ---- 获取直链（导出） ----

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

            // 取直链每文件一次网络，数秒；还要弹窗。
            long t0 = BusyClock();
            if (!BeginBusy(FetchLinksBtn, "获取中")) return;
            SetBusy(true);
            try
            {
                var files = await CollectFilesAsync(selected, "", 0);
                if (files.Count == 0) { Log("没有可获取链接的文件"); return; }
                // 不设文件数上限（2026-10-26）。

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

                // 先收加载态再弹窗。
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
            // 统一弹窗外观。
            win.ResizeMode = ResizeMode.NoResize;
            DialogChrome.StyleWindow(win, 560, 460);
            // 2026-12-06：去灰包白。
            win.SetResourceReference(Window.BackgroundProperty, "SurfaceBrush");
            DialogChrome.SetWindowSurface(win, "SurfaceBrush", "SurfaceBrush");

            var root = DialogChrome.DialogRoot();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 标题
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 说明
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 页签 + 文件清单
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });   // 底部按钮

            // 标题在自绘栏；「N 个文件」并入说明行首。

            // ===== 说明：页签选种类，导出靠按钮 =====
            var head = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                LineHeight = 19,
                Margin = new Thickness(0, 0, 0, 12),
            };
            // 与其它Hint同灰。
            var hintFg = TryFindResource("TextSecondaryBrush") as Brush;
            if (hintFg != null) head.Foreground = hintFg;
            // 2026-12-06：原红字「后三者自带UA/Cookie」，
            head.Inlines.Add(new Run(string.Format("共 {0} 个文件", items.Count)) { FontWeight = FontWeights.SemiBold });
            head.Inlines.Add(new Run(" · 选中格式后点右下角导出"));
            head.Inlines.Add(new Run(string.Format(" · 链接约 {0} 分钟内有效",
                GeZi.Core.Support.LinkLifetime.ServerSeconds / 60)));
            // 2026-12-06：勿ToolTip（曾横跨半屏）；一句说不清就不说。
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

            // ===== 直链种类：分段+滑块 =====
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
            // 「后两者自带UA与Cookie」。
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

            // 互斥，默认「纯直链」。
            LinkExporter.Format chosen = LinkExporter.Format.PlainUrls;
            Action syncTabs = () =>
            {
                tabPlain.IsChecked = chosen == LinkExporter.Format.PlainUrls;
                tabCurl.IsChecked = chosen == LinkExporter.Format.Curl;
                tabAria.IsChecked = chosen == LinkExporter.Format.Aria2;
                tabMotrix.IsChecked = chosen == LinkExporter.Format.MotrixGui;
            };

            // 否则只变色，疑未生效。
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

            // ItemsControl非ListBox：不抢焦点/不高亮。
            var list = new ItemsControl
            {
                FontSize = 12.5,
                Padding = new Thickness(4, 4, 4, 4),
                Background = Brushes.Transparent,
            };
            // 列表项两级：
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
                // 2026-12-06：加序号，便于对照导出文本。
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
            // 上为种类控件，下为文件卡。
            var contentArea = new Grid();
            contentArea.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            contentArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Grid.SetRow(segHost, 0);
            contentArea.Children.Add(segHost);

            // 2026-12-06：列表不套白卡；整窗一色，边框显脏。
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

            // ===== 底部按钮等宽 =====
            var copyAll = DialogChrome.PrimaryButton("导出直链");
            var dlBtn = DialogChrome.SecondaryButton("下载文件");
            var close = DialogChrome.SecondaryButton("关闭");
            copyAll.MinWidth = 126;
            dlBtn.MinWidth = 126;
            close.MinWidth = 90;
            // 2026-12-06：同续传弹窗。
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

            // 导出仅此处读页签。
            copyAll.Click += (s, e) => ExportLinksFromDialog(win, items, chosen);
            dlBtn.Click += async (s, e) =>
            {
                win.Close();
                // 复用已取链接。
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

            // 🚨2026-12-08：_share.Client仅夸克/UC有⇒阿里/迅雷导出时null，UI线程NullReferenceException（取153条后崩）。
            // 现按网盘取UA/Referer，Cookie仅夸克/UC带。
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
                // 须绝对路径（Motrix独立进程）。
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
            // 分桶预算小于上限时，单文件不超预算。
            if (budget > 0 && budget < cap) cap = budget;
            return GeZi.DownloadEngine.ThreadAllocator.Allocate(
                sizes,
                cap,
                budget > 0 ? budget : DownloadConnBudget,
                MinThreadsPerFile,
                // 并发上限约束同时量级。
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
                // 来源未知按夸克不限。
                return AllocateThreads(sizes, PanKind.Quark);
            }

            // 按网盘分桶。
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
                // 🚨每桶各用己预算。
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
            // 2026-12-05：策略入口取一次，批内勿再读_settings。
            DownloadPolicy policy = UiPolicy;
            // 🚨归属用DownloadPanKind。
            // 迅雷拿夸克0→256并发→503。
            PanKind srcKind = DownloadPanKind;
            var alloc = AllocateThreads(items.Select(i => i.Size).ToList(), srcKind);
            var jobs = new List<DownloadJob>();
            // 同批可同名video.mp4；两dest未落盘→同路径→第二个被丢。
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
                    // 降速自愈随换链；关则仅失效换。
                    EnableSpeedHeal = _settings.AltLinks > 1,
                    // 链龄起点：排队久则开跑前换链。
                    UrlIssuedUtc = DateTime.UtcNow,
                    // T71：链声明过期（夸克/UC300秒、阿里4小时、迅雷随分享）。免固定TTL。
                    UrlExpiresUnix = LinkQuality.ExpiresUnix(item.Url),
                    // 非夸克盘签名直链，不带夸克Cookie。
                    Cookie = DownloadCookie,
                    // 🚨2026-11-22：续期后下载用新Cookie（__puus约3小时），否则换链成功仍401。
                    CookieProvider = () => LiveCookieFor(srcKind, item.AccountKey),
                    Referer = OwnDownloadReferer,
                    UserAgent = OwnDownloadUserAgent,
                    Origin = OwnDownloadOrigin,
                    UseOpenSsl = OwnDownloadUseOpenSsl,
                    UseH2 = GeZi.DownloadEngine.Models.H2Switch.Enabled,
                    // 按任务来源限流；迅雷32条即503，按夸克不限必败。
                    MaxParallelCount = ThreadsFor(srcKind),
                    // 全场总速上限（0=不限）。
                    MaxTotalSpeedBytes = TotalSpeedCapBytes,
                    // 慢链下限按网盘（SlowFloorFor）：阿里/UC配额低。
                    SlowFloorBps = SlowFloorFor(srcKind),
                    // 2026-11-05：数据面补客户端头。
                    PanKind = (int)srcKind,
                    // 🚨2026-11-14：快速校验（默认关）。true=全量；false=覆盖+长度。
                    StrictVerify = policy.StrictVerify,
                    ExtraHeaders = DownloadExtraHeadersFor(srcKind),
                    Threads = i < alloc.Length ? alloc[i] : ThreadsFor(srcKind),
                    Md5 = item.Md5, Sha1 = item.Sha1, Sha256 = item.Sha256,
                    // 写入方式取设置页全局值。
                    PartsRoot = string.IsNullOrWhiteSpace(policy.PartsRoot) ? null : policy.PartsRoot,
                    // 2026-11-04：源指纹写入.geziresume，防换源串进度。
                    SourceKey = BuildSourceKey(item.Size, (int)srcKind, item.Fid),
                    LinkRefresher = ct => RefreshLinkAsync(item, ct),
                    AlternateUrls = await ResolveAlternateUrlsAsync(item, CancellationToken.None).ConfigureAwait(true),
                    AlternateUrlsRefresher = c => ResolveAlternateUrlsAsync(item, c),
                    // 免转存→续传无新链，勿承诺可续。
                    ResumeCannotRefresh = item.FromShare,
                    Pending = new PendingInfo
                    {
                        PwdId = _share.PwdId, Stoken = _share.Stoken, Passcode = item.Passcode,
                        Fid = item.Fid, Token = item.Token, FromShare = item.FromShare,
                        // 🚨2026-11-03：链接+fid入续传。
                        ShareUrl = item.ShareUrl ?? _share.ShareUrl,
                        SavedFid = item.SavedFid,
                        RelDir = item.RelDir ?? "", Dest = dest, Size = item.Size,
                        Md5 = item.Md5, Sha1 = item.Sha1, Sha256 = item.Sha256,
                        // 重解析上下文（换stoken）。
                        StartFid = item.StartFid, ShareRelDir = item.ShareRelDir,
                        // 来源网盘（0=夸克）。
                        PanKind = (int)srcKind,
                        // 🚨2026-11-14：另记账号；仅kind会取旧账号文件。
                        AccountTag = ComputeAccountTag((int)srcKind),
                    },
                });
                // 终态靠dest反查转存副本。
                TrackItemForDest(dest, item);
            }
            if (jobs.Count == 0) { Log("没有可下载的条目。"); return; }

            LogAllocation(alloc);
            // 「下载这些文件」亦一任务一组；无ShareFileItem，用RelDir顶层名。
            var taskGroup = MakeTaskGroupFromItems(items);
            // 一次性加，免反复重排。
            var reuseRows = new List<TaskItem>(jobs.Count);
            foreach (var job in jobs)
                reuseRows.Add(new TaskItem(job, job.Name,
                    taskGroup != null ? taskGroup.Id : null,
                    taskGroup != null ? taskGroup.Name : null));
            AddTaskRows(reuseRows);
            Log("已加入下载队列: " + jobs.Count + " 个文件（复用已取链接）");
            // 用灵动岛（2026-10-26）。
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
                // 🚨2026-10-26：原只记日志「请先登录」，
                RequireLogin("下载");
                return;
            }
            if (selected.Count == 0)
            {
                Log("没有选中任何文件");
                return;
            }

            // 说明分片落盘（用户问过引擎分片）。
            LogDetail("下载引擎：融合引擎（多连接并发写入，支持断点续传）");

            SetBusy(true);
            try
            {
                // 🚨点下载立亮灵动岛（2026-10-29）：
                SetIslandStage("正在统计文件…（已找到 0 个）");
                // 🚨归属须在await前快照。
                PanKind srcKind = DownloadPanKind;
                ct.ThrowIfCancellationRequested();
                // 🚨展开报「已找到几个」（2026-10-30）：
                int foundCount = 0;
                var files = await CollectFilesAsync(selected, "", 0, ct, () =>
                {
                    foundCount++;
                    // 每5个刷一次（原20），免像卡住。
                    if (foundCount % 5 == 1)
                        SetIslandStage("正在统计文件…（已找到 " + foundCount + " 个）");
                });
                if (files.Count == 0)
                {
                    Log("没有要下载的文件");
                    return;
                }
                LogDetail("共展开 " + files.Count + " 个文件，正在取直链…");

                // 原仅失败后记日志。
                try { NoticePanCapacityShortfall(srcKind, files); } catch { }

                // ---- 文件数只提醒（2026-10-26）----
                if (files.Count > ConfirmThreshold)
                {
                    // 软提醒；默认「否」，免回车放行。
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

                // 🚨2026-11-01：一次下载=一任务，ID唯一防同名并组。
                var taskGroup = MakeTaskGroup(selected);

                await QueueInChunksAsync(files, forceNoSave, srcKind, ct, taskGroup);
            }
            finally
            {
                SetBusy(false);
            }
        }


        // ==== 取链水位（2026-10-31） ====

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
            // 下限3：在跑+缓冲，免空转。
            _queueLowWater = Math.Max(3, conc + QueueAheadLimit);
        }

        /// <summary>当前队列是否已经降到该补货的位置。</summary>
        private bool WatermarkSatisfied()
        {
            // 🚨2026-11-01硬规则：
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

            // ① 排队≤下载+2。
            if (queued <= downloading + QueueAheadLimit) return true;

            // ② 无一下载⇒放行，免卡死。
            if (downloading == 0 && queued > 0) return true;

            // ③ 将跑完⇒提前补货。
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

                // 🚨逃生阀：多轮无进度⇒不可无限等，
                if (++idleRounds >= 5)
                {
                    Log("取链等待超时（队列长时间没有进度），继续取下一批。");
                    return;
                }
            }
        }


        // ==== 一次下载=一任务 ====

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

            // 命名（2026-11-08）：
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
            // 仅选目录⇒用目录名。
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
            // 🚨首块8个：2000文件时先开下。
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
            // 🚨取链走完否；仅取消/异常才finally补收。
            bool loopCompleted = false;

            // 🚨立亮灵动岛。
            SetIslandChainProgress(0, files.Count);

            // 🚨抑制pending落盘（每块改_tasks.Count）。
            _pendingSuppress++;
            try
            {
                // 🚨水位驱动（2026-10-31）；首块不等。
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
                        // 容量不足⇒余下免转存。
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

                    // 整块一次加：30条仅1次刷新（AddTaskRows）。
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

                    // 累加入队数并刷进度
                    ShowIsland(jobs.Count, SumJobBytes(jobs));
                    SetIslandChainProgress(queued, files.Count);

                    chain.ChunkStarted();
                    _ = RunJobsCoreAsync(jobs, chain);
                }
                loopCompleted = true;
            }
            finally
            {
                // 解除抑制并强制落盘。
                _pendingSuppress--;
                if (_pendingSuppress <= 0)
                {
                    _pendingSuppress = 0;
                    _pendingSkipped = 0;
                    _pendingLightSig = -1;   // 让指纹失效，保证下面这次一定真落盘
                    SyncPending();
                }
                // 取链毕→撤灵动岛进度。
                ClearIslandChainProgress();
                // 仅取消/异常作废余块；无块在跑则收尾。
                if (!loopCompleted && chain.AbortRemaining())
                    await FinishBatchAsync(chain.AllJobs).ConfigureAwait(true);
            }

            if (queued == 0)
            {
                // 🚨文案按网盘：阿里/迅雷须转存；夸克/UC可免转存。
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

                    // 分批才报进度。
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
            // 批入口取一次策略。
            DownloadPolicy policy = UiPolicy;
            var jobs = new List<DownloadJob>();
            if (items == null || items.Count == 0)
                return jobs;

            // 按大小分连接。
            // 🚨2026-11-07：须带srcKind，否则per-pan设置无效。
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
                    // 降速自愈随换链。
                    EnableSpeedHeal = _settings.AltLinks > 1,
                    // 链龄起点：排队久先换链。
                    UrlIssuedUtc = DateTime.UtcNow,
                    // T71：链声明过期（夸克/UC300秒、阿里4小时、迅雷随分享）。
                    UrlExpiresUnix = LinkQuality.ExpiresUnix(item.Url),
                    Cookie = DownloadCookie,
                    // 🚨2026-11-22：续期用新Cookie；切号回调null退快照。
                    CookieProvider = () => LiveCookieFor(srcKind, item.AccountKey),
                    Referer = OwnDownloadReferer,
                    UserAgent = OwnDownloadUserAgent,
                    Origin = OwnDownloadOrigin,
                    UseOpenSsl = OwnDownloadUseOpenSsl,
                    UseH2 = GeZi.DownloadEngine.Models.H2Switch.Enabled,
                    // 按任务来源限流。
                    MaxParallelCount = ThreadsFor(srcKind),
                    // 总速上限（0=不限）。
                    MaxTotalSpeedBytes = TotalSpeedCapBytes,
                    // 慢链下限按网盘；阿里/UC配额低。
                    SlowFloorBps = SlowFloorFor(srcKind),
                    // 2026-11-05：数据面补客户端头。
                    PanKind = (int)srcKind,
                    // 🚨2026-11-14：快速校验（默认关）。
                    StrictVerify = policy.StrictVerify,
                    ExtraHeaders = DownloadExtraHeadersFor(srcKind),
                    Threads = i < alloc.Length ? alloc[i] : ThreadsFor(srcKind),
                    Md5 = item.Md5, Sha1 = item.Sha1, Sha256 = item.Sha256,
                    // 分片根目录：空=同级；非空可跨盘。
                    PartsRoot = string.IsNullOrWhiteSpace(policy.PartsRoot) ? null : policy.PartsRoot,
                    // 2026-11-04：源指纹（BuildSourceKey）。
                    SourceKey = BuildSourceKey(item.Size, (int)srcKind, item.Fid),
                    // 直链签名时效，须自动换链。
                    LinkRefresher = ct2 => RefreshLinkAsync(item, ct2),
                    AlternateUrls = await ResolveAlternateUrlsAsync(item, ct).ConfigureAwait(true),
                    AlternateUrlsRefresher = c => ResolveAlternateUrlsAsync(item, c),
                    // 免转存→勿承诺续传。
                    ResumeCannotRefresh = item.FromShare,
                    // 续传入「未完成任务」，重启可续。
                    Pending = new PendingInfo
                    {
                        PwdId = _share.PwdId, Stoken = _share.Stoken,
                        Passcode = item.Passcode,   // 从 item 拿（await 之后不在 UI 线程）
                        Fid = item.Fid, Token = item.Token,
                        FromShare = item.FromShare, RelDir = item.RelDir ?? "",
                        Dest = dest, Size = item.Size,
                        Md5 = item.Md5, Sha1 = item.Sha1, Sha256 = item.Sha256,
                        // 重解析上下文（换stoken）。
                        StartFid = item.StartFid, ShareRelDir = item.ShareRelDir,
                        PanKind = (int)srcKind,
                        // 🚨2026-11-14：记账号指纹防串。
                        AccountTag = ComputeAccountTag((int)srcKind),
                        // 🚨2026-11-03：链接+fid入续传。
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
                        // ⚠️须显式分支；catch为跳过。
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
                // 🚨阿里/迅雷须走provider取链（2026-10-25）。
                if (_share.Kind == PanKind.Aliyun || _share.Kind == PanKind.Xunlei)
                {
                    LogDetail("按「" + PanUrlParser.DisplayNameOf(_share.Kind) + "」的取链方式入队。");
                    return await NoSaveGetItemsAsync(files, ct);
                }

                // 显式免转存入口。
                if (forceNoSave)
                {
                    LogDetail("按你的选择走「免转存」路径：不写入网盘，直接从分享取链。");
                    return await NoSaveGetItemsAsync(files, ct);
                }

                // ⚠️按分享家取Cookie。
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
                        // 直接从分享取链，免整批失败。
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
            // 2026-12-20：阿里/迅雷的分享取链，**每一轮都会真的转存一份**。
            // 这里是「五六次」的真正来源：默认 5 轮重试 = 网盘里多 5 份 (1)(2)(3)(4)(5)。
            // 这两个网盘只跑一轮；失败交给任务层换链，而换链会复用已转存的 fid。
            var options = fromShare && !transit
                && (_share.Kind == PanKind.Aliyun || _share.Kind == PanKind.Xunlei)
                ? new GeZi.Providers.Shared.LinkFetchOptions { DelaysMs = new[] { 0 } }
                : null;

            var outcome = await LinkFetchPipeline.FetchAsync(
                targets,
                // ⚠️每次走属性，勿快照；切号会喂错链。
                fid => LinkCacheForAccount.GetLink(fid),
                link => LinkCacheForAccount.PutLink(link),
                batch => FetchBatchAsync(batch, fromShare, transit),
                LogDetail, Log, ct, options);
            return outcome.Links;
        }




        /// <summary>取一批的原始实现（路由 → 网关）。</summary>
        private async Task<List<DownloadLink>> FetchBatchAsync(IList<LinkTarget> batch, bool fromShare,
            bool transit = false)
        {
            // 取链路唯LinkRoutePolicy。
            switch (LinkRoutePolicy.Decide(transit, fromShare, ShareMode, _share.Kind, _panAccount.ActiveKind))
            {
                case LinkFetchRoute.Transit:
                    // 取链须TransitClient（分享家），勿_panAccount.Client。
                    return await LinkFetchGateway
                        .FetchTransitAsync(TransitClient, batch).ConfigureAwait(true);

                case LinkFetchRoute.PanProviderShare:
                    // 阿里/迅雷分享：provider免转存。
                    return await LinkFetchGateway
                        .FetchProviderShareAsync(_share.Provider, _share.ShareRef, batch).ConfigureAwait(true);

                case LinkFetchRoute.QuarkShare:
                    return await LinkFetchGateway
                        .FetchQuarkShareAsync(ShareClient, _share.PwdId, _share.Stoken, batch).ConfigureAwait(true);

                default:
                {
                    // 自有网盘：夸克/UC活客户端，阿里/迅雷provider。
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
            // 2026-12-20：同一个文件的换链**串行化**。多分片同时失败会并发进来，
            // 每个都去转存一次 —— 用户删任务/断线重试时一次就冒出好几份 (1)(2)。
            // 串行之后第二个进来时 item.SavedFid 已经写好，直接复用，不再转存。
            string gateKey = item == null ? "" : (item.Fid ?? "") + "|" + (item.Name ?? "");
            SemaphoreSlim gate = AltLinkGateFor(gateKey);
            if (gate != null)
                await gate.WaitAsync(ct).ConfigureAwait(true);
            try
            {
            // 2026-11-21：改读配置文件，环境变量可覆盖。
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
                // 原静默，不知多链是否开。
                LogDetail("多直链：配置 AltLinks=" + (_settings == null ? "?" : _settings.AltLinks.ToString())
                    + "，环境变量=" + (env ?? "未设置") + " → 实际 " + want + " 条，走单链。");
                return null;
            }
            if (want > 5) want = 5;   // 再多就是明显的异常客户端特征

            // 仅大文件分流；小文件多取链不划算。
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
                        // 若总落此⇒服务端短时同签名，「N链」不成立。
                        LogDetail("多直链：第 " + (i + 1) + "/" + want + " 次取到 "
                            + LinkFingerprint(u) + "，与前序重复，丢弃。");
                        continue;
                    }
                    list.Add(u);
                    LogDetail("多直链：第 " + (i + 1) + "/" + want + " 次取到 " + LinkFingerprint(u) + "，新链。");
                }
                catch (Exception ex)
                {
                    // 单次失败可容忍，凑几条。
                    LogDetail("多直链：第 " + (i + 1) + "/" + want + " 次取链异常：" + ex.Message);
                }
            }

            if (list.Count < 2)
            {
                // 本轮不再试，免打N次接口（23018风控）。
                _altLinksUnavailable = true;
                LogDetail("多直链：只拿到 " + list.Count + " 条唯一链（要 ≥2 才建池），"
                    + "退回单链，本轮不再尝试。");
                return null;
            }
            // 连接池按host分；同host多链能否叠加看服务端——此日志为判据。
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string u in list)
            {
                try { hosts.Add(new Uri(u).Authority); }
                catch
                {
                    // 仅统计host数写LogDetail；失败链仍参与分配。
                }
            }
            LogDetail("多直链分流：已取到 " + list.Count + " 条直链，分布在 " + hosts.Count
                + " 个主机（" + string.Join("、", hosts) + "），分片按起点取模分配。");
            return list;
            }
            finally
            {
                if (gate != null)
                    gate.Release();
            }
        }

        /// <summary>每个文件一把换链闸门：同一文件同时只允许一次取链/转存。</summary>
        private SemaphoreSlim AltLinkGateFor(string key)
        {
            if (string.IsNullOrEmpty(key))
                return null;
            lock (_altLinkGateLock)
            {
                SemaphoreSlim gate;
                if (!_altLinkGates.TryGetValue(key, out gate))
                {
                    gate = new SemaphoreSlim(1, 1);
                    _altLinkGates[key] = gate;
                }
                return gate;
            }
        }

        private readonly object _altLinkGateLock = new object();
        private readonly Dictionary<string, SemaphoreSlim> _altLinkGates =
            new Dictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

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

            // 🚨2026-11-22：换链用item上下文；重则取到别账号同名文件。
            PanKind kind = item.PanKind;

            // 照常取，真换号必败。
            string mismatch = CheckItemAccountMismatch(item);
            if (!string.IsNullOrEmpty(mismatch))
                Log("换链提示「" + item.Name + "」：" + mismatch);

            // 先查可省调用；但须绕缓存，否则坏链死循环。
            LinkCacheForAccount.Invalidate(item.Fid);

            List<DownloadLink> links;
            if (item.FromShare && (kind == PanKind.Aliyun || kind == PanKind.Xunlei))
            {
                // 🚨2026-11-22：原用UsesProvider+_share.Provider。
                var shareProvider = ProviderForKind(kind);
                if (shareProvider == null)
                {
                    LogDetail("换链失败：当前没有可用的 " + PanUrlParser.DisplayNameOf(kind)
                        + " 会话（这条任务来自该网盘的分享）");
                    return null;
                }

                try
                {
                    // 2026-12-20：先拿**已经转存过的那份**取新直链。
                    // 换链又走一次「转存」会在网盘里多出一份 (1)(2)…，用户实测一个任务堆了五份。
                    string savedFid = item.SavedFid;
                    if (string.IsNullOrEmpty(savedFid) && item.StoredIds != null && item.StoredIds.Count > 0)
                        savedFid = item.StoredIds[item.StoredIds.Count - 1];
                    if (!string.IsNullOrEmpty(savedFid))
                    {
                        try
                        {
                            var own = await OwnLinksForKindAsync(kind, new List<PanFileEntry>
                            {
                                new PanFileEntry { Fid = savedFid, Token = "" },
                            }).ConfigureAwait(false);
                            var hitOwn = LinkPick.FirstUsable(own == null ? null : own.ToList());
                            if (hitOwn != null && !string.IsNullOrEmpty(hitOwn.DownloadUrl))
                            {
                                LinkCacheForAccount.Put(item.Fid, hitOwn.DownloadUrl);
                                LogDetail("换链复用已转存副本（未重复转存）：" + item.Name);
                                return hitOwn.DownloadUrl;
                            }
                        }
                        catch (Exception ownEx)
                        {
                            LogDetail("用已转存副本换链失败，改走重新转存：" + ownEx.Message);
                        }
                    }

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
                        // 再转存→记下并落盘，终态删。
                        NoteStored(item, kind, hit2.StoredId);
                        if (!string.IsNullOrEmpty(hit2.StoredId))
                            item.SavedFid = hit2.StoredId;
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
                // 回调不能读PassBox。
                // 🚨2026-11-22：改用item的PwdId/Stoken与任务网盘client。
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
                        // 新凭证只回写本任务，勿动全局_share.Stoken。
                        item.Stoken = freshStoken;
                        item.Token = freshToken;
                    }, ct).ConfigureAwait(false);
                if (url != null)
                    LinkCacheForAccount.Put(item.Fid, url);   // 新链写回缓存，供后续同类操作复用
                return url;
            }
            else
            {
                // 按任务网盘取客户端（夸克/UC→QuarkClient，阿里/迅雷→provider）。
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
                // 新链哈希更新到item。
                item.Md5 = hit.Md5;
                item.Sha1 = hit.Sha1;
                item.Sha256 = hit.Sha256;
                // 自有网盘重取也可能再转存。
                if (!string.IsNullOrEmpty(hit.StoredId))
                {
                    // 兜底用DownloadPanKind；记错则找错客户端。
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
            // 只比同类身份：dev:设备号 vs aid:账号id，比则误报。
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
                // 无任务置灰；固定「暂停全部」。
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
                // ⚠️先PauseRequested再改State。
                t.PauseRequested = true;
                t.State = JobState.Paused;
                // 速度归零。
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
                // 立置「取消中」，否则窗口期清空失效。
                t.State = JobState.Cancelling;
                // 根因不在「丢弃」：被取消任务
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

            // ⚠️AllPartsRoots()须先取_settings。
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

                        // 目标残件（或预分配空洞）。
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
                    // LogFromWorker走EnqueueLog/FileLog，各带try/catch。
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
                    // ① 根即.qparts
                    if (dir.EndsWith(".qparts", StringComparison.OrdinalIgnoreCase))
                        return true;
                    // ② 下层有无.qparts
                    if (Directory.GetDirectories(dir, "*.qparts").Length > 0)
                        return true;
                }
                catch
                {
                    // 权限/占用→下次再试
                }
            }
            return false;
        }


        private void StartPartsSweep()
        {
            var roots = AllPartsRoots();
            string outDir = EffectiveOutDir();

            // 🚨🚨2026-11-04「我没分片为何清扫」：
            var t = new Thread(() =>
            {
                try
                {
                    // 🚨浅层探测：融合引擎不产.qparts，
                    if (!HasAnyQparts(roots, outDir))
                        return;

                    var r = PartsSweeper.Sweep(roots, PartsSweeper.DefaultMaxAgeDays);
                    // 默认.qparts不在roots，单扫下载目录。
                    var d = PartsSweeper.SweepDefault(
                        string.IsNullOrWhiteSpace(outDir) ? null : new[] { outDir },
                        PartsSweeper.DefaultMaxAgeDays);

                    int removed = r.Removed + d.Removed;
                    int skipped = r.Skipped + d.Skipped;
                    long freed = r.FreedBytes + d.FreedBytes;
                    // 🚨真删才记日志。
                    if (removed > 0)
                    {
                        LogFromWorker(string.Format(
                            "已清理历史遗留的临时下载文件 {0} 个（{1}），跳过 {2} 个被占用的。",
                            removed, Util.FormatSize(freed), skipped));
                    }

                    // 上次残留*.gezi-deleting，新进程直接收尾。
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

            // 🚨2026-11-04：日志已删。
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
                // 重解析成功但取链仍败→null（已写回）。
                if (res != null && !res.ReResolved)
                    LogDetail("分享直链获取失败，自动重新解析分享也没有成功（分享可能已被取消、删除或改了提取码）。");
                return null;
            }

            if (res.ReResolved)
                LogDetail("分享凭证已过期，已自动重新解析分享并拿到新直链。");
            return res.Url;
        }


        // 🚨2026-11-07：SelectedThreads()已删。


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

            // 历史清单仍读，清旧.qparts。
            var policy = UiPolicy;
            Add(policy.PartsRoot);
            foreach (var d in policy.PartsDirsKnown) Add(d);
            return outList;
        }

        // ⚠️2026-11-01（方案B）：两方法已删，
    }
}
