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

        private void ShowHistoryPanel()
        {
            try
            {
                RebuildHistoryPanel();   // 每次打开都重建：这中间可能又解析过新分享
                if (HistoryOverlay == null) return;
                HistoryOverlay.Visibility = Visibility.Visible;
                // 把焦点收到浮层自己身上：否则之后随手敲的字母会钻进底下那个**看不见的**
                // 链接框（把链接改脏），或者变成文件列表的首字母跳转。
                HistoryOverlay.Focus();
            }
            catch (Exception ex)
            {
                LogDetail("打开解析历史失败: " + ex.Message);
            }
        }


        /// <summary>解析历史面板右上角的关闭叉号。</summary>
        private void OnHistoryCloseClick(object sender, RoutedEventArgs e)
        {
            HideHistoryPanel();
        }


        private void HideHistoryPanel()
        {
            try { if (HistoryOverlay != null) HistoryOverlay.Visibility = Visibility.Collapsed; } catch { /* 收起历史面板只改 Visibility；面板没显示时这一步本来就无事可做，下次点开、按 Esc 或点遮罩都会再走同一条路径。 */ }
        }


        /// <summary>点遮罩（面板外的暗色区域）= 关闭。</summary>
        private void OnHistoryOverlayClick(object sender, MouseButtonEventArgs e)
        {
            HideHistoryPanel();
        }


        private void OnHistoryClearClick(object sender, RoutedEventArgs e)
        {
            try
            {
                HistoryStore.ClearShareHistory();
                RebuildHistoryPanel();
                Log("已清空解析历史。");
            }
            catch (Exception ex)
            {
                Log("清空解析历史失败: " + ex.Message);
            }
        }


        /// <summary>重建列表：分组标题 + 可点行（都动态生成，见 MakeHistoryRow）。</summary>
        private void RebuildHistoryPanel()
        {
            if (HistoryListPanel == null) return;
            HistoryListPanel.Children.Clear();
            _historyBadges.Clear();          // 行是重新造的，旧标签引用全部作废
            int gen = ++_historyGen;

            var items = HistoryStore.GetShareHistory();
            if (HistoryCountText != null)
                HistoryCountText.Text = items.Count > 0 ? "共 " + items.Count + " 条" : "";

            if (items.Count == 0)
            {
                HistoryListPanel.Children.Add(new TextBlock
                {
                    Text = "还没有解析记录。\n解析过的分享会留在这里，下次点一下就能重新打开。",
                    Style = (Style)FindResource("HistoryEmptyText"),
                });
                return;
            }

            // 🚨 2026-11-01：改成**分批加载**（与目录列表的 RevealNextBatch 同一套思路）。
            _historyItems = items;
            _historyCursor = 0;
            _historyLastGroup = null;
            _historyGen = gen;
            RevealNextHistoryBatch();

            // 行造完再后台校验失效（不 await：面板先出来，标签随后自己冒出来）
            _ = ProbeHistoryValidityAsync(gen);
        }


        // ---------------- 解析历史：分批加载（2026-11-01） ----------------

        /// <summary>历史面板一次铺多少条（与目录列表的 DirRevealSize 同量级）。</summary>
        private const int HistoryRevealSize = 20;

        /// <summary>本次要铺的全部记录（ 每次重建时刷新）。</summary>
        private List<ShareHistoryEntry> _historyItems = new List<ShareHistoryEntry>();

        /// <summary>已经铺到第几条（游标）。</summary>
        private int _historyCursor;

        /// <summary>上一批最后一个分组标题 —— 跨批次续接，避免同一组出现两个标题。</summary>
        private string _historyLastGroup;

        /// <summary>把下一批记录追加到面板尾部（滚动到底部时由 调）。</summary>
        private void RevealNextHistoryBatch()
        {
            if (HistoryListPanel == null) return;
            if (_historyItems == null || _historyCursor >= _historyItems.Count) return;

            int from = _historyCursor;
            int to = Math.Min(from + HistoryRevealSize, _historyItems.Count);
            for (int i = from; i < to; i++)
            {
                var it = _historyItems[i];
                // 置顶的单独成组排在最前（GetShareHistory 已经把置顶的排到前面了）
                string g = it.Pinned ? "置顶" : HistoryGroupOf(it.Time);
                if (!string.Equals(g, _historyLastGroup, StringComparison.Ordinal))
                {
                    HistoryListPanel.Children.Add(new TextBlock
                    {
                        Text = g,
                        Style = (Style)FindResource("HistoryGroupLabel"),
                    });
                    _historyLastGroup = g;
                }
                HistoryListPanel.Children.Add(MakeHistoryRow(it));
            }
            _historyCursor = to;
        }


        /// <summary>历史面板滚动：快到底部时追加下一批。</summary>
        private void OnHistoryScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            // 只有纵向滚动范围/位置变化才关心，横向（不该出现）直接忽略。
            if (e.VerticalChange == 0 && e.ExtentHeightChange == 0) return;

            var sv = sender as ScrollViewer;
            if (sv == null) return;
            // 还没铺满一屏时 ExtentHeight 可能为 0，此时也允许继续铺（避免首屏就不加载）。
            if (sv.ScrollableHeight <= 0) { RevealNextHistoryBatch(); return; }

            double remain = sv.ExtentHeight - (sv.VerticalOffset + sv.ViewportHeight);
            if (remain <= 120) RevealNextHistoryBatch();
        }


        // ---------------- 解析历史：失效校验 ----------------

        /// <summary>pwd_id → 那一行的「已失效」标签（每次重建面板重填）。</summary>
        private readonly Dictionary<string, Border> _historyBadges = new Dictionary<string, Border>();

        /// <summary>上次校验结论是否还"够新"（1 小时内）。</summary>
        private static bool FreshEnough(string at)
        {
            if (string.IsNullOrEmpty(at)) return false;
            DateTime t;
            if (!DateTime.TryParse(at, out t)) return false;
            return (DateTime.Now - t).TotalMinutes < 60;
        }

        /// <summary>面板重建代次：异步校验回来时代次变了就丢弃结果（行已经不在屏幕上了）。</summary>
        private int _historyGen;

        /// <summary>校验解析历史里保存的链接**是否还有效**，失效的在行尾打「已失效」标签。</summary>
        private async Task ProbeHistoryValidityAsync(int gen)
        {
            var todo = new List<ShareHistoryEntry>();
            foreach (var it in HistoryStore.GetShareHistory())
            {
                if (string.IsNullOrEmpty(it.PwdId)) continue;
                // 🚨 2026-11-15 去掉了「只探已经铺出来的行」的限制：
                if (it.PanKind < (int)PanKind.Quark || it.PanKind > (int)PanKind.PikPak) continue;

                // 缓存有效期 1 小时：结论已经落盘（ShareHistoryEntry.Validity / ValidityAt），
                // 所以"本会话探过"和"上次运行探过"用同一套判断，不再需要单独的内存字典。
                if (it.Validity != 0 && FreshEnough(it.ValidityAt))
                    continue;
                todo.Add(it);
            }
            if (todo.Count == 0) return;

            // 同一家网盘共用一个临时客户端（复用 TLS 连接），别每条都 new 一个。
            var providers = new Dictionary<int, IPanProvider>();
            var verdicts = new Dictionary<string, int>();
            try
            {
                using (var gate = new SemaphoreSlim(3))
                {
                    var tasks = new List<Task>();
                    foreach (var it in todo)
                    {
                        var entry = it;
                        tasks.Add(Task.Run(async () =>
                        {
                            await gate.WaitAsync().ConfigureAwait(false);
                            // 0 = 判断不了（网络问题，不落盘、不显示标签）；1 = 有效；2 = 失效。
                            int verdict = 0;
                            try
                            {
                                IPanProvider p;
                                lock (providers)
                                {
                                    if (!providers.TryGetValue(entry.PanKind, out p))
                                    {
                                        p = BuildProbeProvider((PanKind)entry.PanKind);
                                        providers[entry.PanKind] = p;
                                    }
                                }
                                if (p == null) return;

                                var shareRef = new PanShareRef
                                {
                                    Kind = (PanKind)entry.PanKind,
                                    ShareId = entry.PwdId,
                                    Passcode = entry.Passcode ?? "",
                                    StartFid = string.IsNullOrEmpty(entry.StartFid) ? "0" : entry.StartFid,
                                };

                                // 阶段一：只换凭证，不列目录。
                                var probe = await p.ProbeShareAsync(shareRef).ConfigureAwait(false);
                                if (probe == null) return;
                                if (probe.IsInvalid)
                                {
                                    verdict = 2;   // 服务端明确拒绝 = 确定失效
                                }
                                else if (probe.IsAlive)
                                {
                                    // 阶段二：只有"还活着"的才列一次目录，看是不是空分享。
                                    try
                                    {
                                        var files = await p.ListShareAsync(shareRef, shareRef.StartFid)
                                            .ConfigureAwait(false);
                                        verdict = (files != null && files.Count > 0) ? 1 : 2;
                                    }
                                    catch (QuarkApiException ex)
                                    {
                                        // 服务端明确拒绝（分享被删 / 子目录没了）= 失效；
                                        // 但 429/5xx/超时/登录态不是「明确拒绝」，一律不下结论（0）。
                                        verdict = DeadShareVerdict(ex);
                                    }
                                    catch
                                    {
                                        // 网络问题 ≠ 失效，别把好好的链接标红。
                                        verdict = 0;
                                    }
                                }
                                else
                                {
                                    // Unknown：连不上或者需要提取码才能判断 —— 不下结论。
                                    verdict = 0;
                                }
                            }
                            catch (QuarkApiException ex)
                            {
                                // 🚨🚨 2026-10-26 修「明明失效却不显示已失效」：
                                // 2026-12-04：可它同时带着 429/5xx/超时/401 —— 那几种不能再判失效
                                verdict = DeadShareVerdict(ex);
                            }
                            catch
                            {
                                // 剩下的才是真的网络问题（超时 / DNS / 断网 / TLS）。
                                // 这种情况不能算"失效"，否则断网时整列历史都会变红 —— 那是说谎。
                                verdict = 0;
                            }
                            finally
                            {
                                gate.Release();
                            }

                            if (verdict == 0) return;
                            lock (verdicts) verdicts[entry.PwdId] = verdict;
                            if (verdict == 1) return;

                            // 回到 UI 线程改标签；代次变了说明面板已经重建，这一行作废。
                            try
                            {
                                // 用 `_ =` 丢掉 DispatcherOperation：它在 .NET 4.5+ 是可 await 的，
                                // 不丢弃的话编译器会报 CS4014（本项目要求 0 警告）。
                                _ = Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    if (gen != _historyGen) return;
                                    Border b;
                                    if (_historyBadges.TryGetValue(entry.PwdId, out b) && b != null)
                                        b.Visibility = Visibility.Visible;
                                }));
                            }
                            catch
                            {
                                // 这是探测线程里点亮失效徽标的 BeginInvoke；代次 gen 已判过过期结果，窗口关闭时抛了也没有界面可更新，下次打开面板会重建徽标。
                            }
                        }));
                    }
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }

                // 一次探测得出的一批结论统一落盘（只写一次 state.json）。
                // 落盘之后重开面板/重启软件都能立刻看到「已失效」，不用再等网络。
                if (verdicts.Count > 0)
                {
                    try { HistoryStore.SetShareValidity(verdicts); } catch { /* HistoryStore.SetShareValidity 内部整段 try/catch（含 Load/Save），异常到不了这里；结论已显示在面板上，落盘失败下次打开会重新探测。 */ }
                }
            }
            finally
            {
                foreach (var kv in providers)
                {
                    if (kv.Value == null) continue;
                    try { kv.Value.Dispose(); } catch { /* 探测用的临时 provider 只是尽释放义务；Dispose 抛了也没有待回滚的状态，未释放的 HttpClient 最终由进程回收。 */ }
                }
            }
        }


        /// <summary>给「解析历史失效探测」造一个该网盘的临时客户端。</summary>
        private IPanProvider BuildProbeProvider(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark:
                    {
                        // 匿名可探：Cookie 空也造一个（QuarkSession 不会因为 Cookie 空而报错）。
                        string cookie = _settings.Cookie ?? "";
                        return new QuarkProviderAdapter(new QuarkClient(cookie, PanKind.Quark), ownsClient: true);
                    }
                case PanKind.Uc:
                    {
                        string cookie = _settings.UcCookie ?? "";
                        return new QuarkProviderAdapter(new QuarkClient(cookie, PanKind.Uc), ownsClient: true);
                    }
                case PanKind.Aliyun:
                    {
                        string at = _settings.AliyunAccessToken ?? "";
                        string rt = _settings.AliyunRefreshToken ?? "";
                        if (string.IsNullOrWhiteSpace(at) && string.IsNullOrWhiteSpace(rt)) return null;
                        return string.IsNullOrWhiteSpace(at)
                            ? new AliyunClient(rt, null, null, null,
                                _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey)
                            : new AliyunClient(null, null, null, at,
                                _settings.AliyunDeviceId, _settings.AliyunDevicePrivateKey);
                    }
                case PanKind.Xunlei:
                    {
                        string token = _settings.XunleiPanToken ?? "";
                        if (string.IsNullOrWhiteSpace(token)) return null;
                        return AttachXunleiCaptcha(
                            new XunleiClient(token, _settings.XunleiCaptchaToken, null,
                                _settings.XunleiDeviceId,
                                null, _settings.XunleiRefreshToken, _settings.XunleiWebRefreshToken));
                    }
                case PanKind.C139:
                case PanKind.Tianyi:
                case PanKind.PikPak:
                    {
                        // 需要登录态才能探：凭证空就不探（与阿里/迅雷同规矩）。
                        // 凭证取 PanCredentialFor（账号库主账号优先），经注册表建 provider。
                        if (string.IsNullOrWhiteSpace(PanCredentialFor(kind))) return null;
                        return CreateExtendedPanProvider(kind);
                    }
                case PanKind.Ctfile:
                    // 城通游客可探：Cookie 空也造一个。
                    return CreateExtendedPanProvider(kind);
                default:
                    return null;
            }
        }


        /// <summary>分组标签：按"距今天多久"给粗粒度分组（今天 / 昨天 / 更早）。</summary>
        private static string HistoryGroupOf(string raw)
        {
            DateTime t;
            if (!DateTime.TryParse(raw, out t)) return "更早";
            DateTime today = DateTime.Today;
            if (t.Date == today) return "今天";
            if (t.Date == today.AddDays(-1)) return "昨天";
            return "更早";
        }


        /// <summary>行里的时间：「今天 11:58」/「昨天 21:03」/「10-06 17:20」。</summary>
        private static string FormatHistoryTime(string raw)
        {
            DateTime t;
            if (!DateTime.TryParse(raw, out t)) return raw ?? "";
            DateTime today = DateTime.Today;
            if (t.Date == today) return "今天 " + t.ToString("HH:mm");
            if (t.Date == today.AddDays(-1)) return "昨天 " + t.ToString("HH:mm");
            return t.ToString("MM-dd HH:mm");
        }


        /// <summary>行里的副行：「夸克网盘 · 今天 11:58 · /s/1f842a86 · 提取码 4k3p」。</summary>
        private static string HistoryMetaOf(ShareHistoryEntry it)
        {
            var sb = new StringBuilder();
            // 2026-12-22：与收藏夹副标题一致，最前面标出网盘名（旧记录 PanKind 默认 0=夸克，
            // HistoryStore 加载时已用 GuessPanKind 修过）。
            sb.Append(PanUrlParser.DisplayNameOf((PanKind)it.PanKind));
            sb.Append(" · ").Append(FormatHistoryTime(it.Time));
            if (!string.IsNullOrEmpty(it.PwdId))
            {
                sb.Append(" · /s/");
                sb.Append(it.PwdId.Length > 8 ? it.PwdId.Substring(0, 8) : it.PwdId);
            }
            if (!string.IsNullOrEmpty(it.Passcode))
                sb.Append(" · 提取码 ").Append(it.Passcode);
            return sb.ToString();
        }


        /// <summary>造一行历史。整行是个 Button，点 = 重新解析那条分享。</summary>
        private UIElement MakeHistoryRow(ShareHistoryEntry it)
        {
            // 图标：文件夹用"警示色的文件夹"（与文件列表里的文件夹图标同一套语言）；
            // 没有文件夹的（根目录只有散文件）用文件图标 + 次要色。
            var icon = new Border
            {
                Width = 34, Height = 34,
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
            };
            icon.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty,
                "SurfaceSunkenBrush");
            icon.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty,
                "BorderBrushSoft");

            var glyph = new ShapePath
            {
                Data = it.IsFolder
                    ? (Geometry)FindResource("IconFolder")
                    : FileTypeIconConverter.GeometryFor(it.Name),
                Stretch = Stretch.Uniform,
                Width = 17, Height = 17,
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // 用 SetResourceReference（等价 DynamicResource）而不是直接赋 Brush：
            // 换主题时 Brushes.xaml 整份重建，握在手里的旧实例不一定跟着变。
            glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
                it.IsFolder ? "WarningBrush" : FileTypeIconConverter.BrushKeyFor(it.Name));
            icon.Child = glyph;

            var meta = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            // 2026-11-15 用户要求「就地改名」：名字这一块平时是文字，
            var nameEditor = InlineNameEditor.Create(
                it.Name ?? "",
                it.Name ?? "",
                "HistoryNameText",
                newName =>
                {
                    // 只改「显示名」，pwd_id / 提取码 / 起始 fid 一律不动 ——
                    // 那是这条记录的身份，改了它就再也点不开了。
                    string oldName = it.Name ?? "";
                    if (!HistoryStore.RenameShareHistory(it.PwdId, newName)) return false;
                    // 同步内存里这条的名字（否则这一行的 ToolTip 一直显示旧名）。
                    it.Name = newName;
                    Log("已重命名：" + oldName + " → " + newName);
                    NoticeFavorite("已重命名为「" + newName + "」");
                    return true;
                },
                null);
            meta.Children.Add(nameEditor);
            meta.Children.Add(new TextBlock
            {
                Text = HistoryMetaOf(it),
                Style = (Style)FindResource("HistoryMetaText"),
            });

            // 右上角的「已失效」小标签：面板打开后在后台逐条校验，**失效的才显示**
            // （校验逻辑见 ProbeHistoryValidityAsync）。默认收起，避免每行先闪一下灰字。
            var badgeText = new TextBlock { Text = "已失效", FontSize = 11 };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 2, 7, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 2, 0),
                Visibility = Visibility.Collapsed,
                Child = badgeText,
            };
            badge.SetResourceReference(Border.BackgroundProperty, "DangerLightBrush");
            // 🚨 2026-10-26 用户反馈「只显示一次，后面再打开就不显示了」：
            // 不用再等后台探测 —— 否则每次重开面板都要重跑一遍网络才看得到红标。
            if (it.Validity == 2) badge.Visibility = Visibility.Visible;
            if (!string.IsNullOrEmpty(it.PwdId))
                _historyBadges[it.PwdId] = badge;

            // ⚠️ 外层用 Grid 而不是横向 StackPanel：名称那个省略号只在**宽度被约束**时才生效，
            //    StackPanel 会用无限宽去量孩子，长名字就直接撑出去、不截断。
            var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star),
            });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            meta.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(icon, 0);
            Grid.SetColumn(meta, 1);
            Grid.SetColumn(badge, 2);
            row.Children.Add(icon);
            row.Children.Add(meta);
            row.Children.Add(badge);

            var btn = new Button
            {
                Content = row,
                Style = (Style)FindResource("HistoryRowButton"),
                Tag = it,     // 点击时取回这一条（见 OnHistoryItemClick）
                ToolTip = "重新解析：" + (it.Name ?? ""),
            };
            btn.Click += OnHistoryItemClick;
            btn.ContextMenu = MakeHistoryMenu(it, nameEditor);
            // 告诉名称控件：外面这层按钮就是「整行可点」的那个
            //   （改名期间要把它的点击摘掉，否则改个名会被当成「重新打开这条」）。
            nameEditor.AttachHostButton(btn, OnHistoryItemClick);
            return btn;
        }


        /// <summary>行上右键：置顶 / 取消置顶、重命名、收藏、删除这条记录。</summary>
        private ContextMenu MakeHistoryMenu(ShareHistoryEntry it, InlineNameEditor nameEditor)
        {
            // ⚠️ 菜单项是**每次重建行时新建**的，所以 Header 直接按当前状态定；
            //    操作完都会 RebuildHistoryPanel()，标签跟着刷新（不用做双向绑定）。
            var menu = new ContextMenu();

            // 🚨 2026-11-15 用户指出「这两项左边有一片空白」。
            // 根因：菜单的隐式 MenuItem 样式是**固定 22px 图标列**（给有图标的菜单用），
            var pin = new MenuItem { Header = it.Pinned ? "取消置顶" : "置顶", Style = Application.Current.TryFindResource("TrayMenuItem") as Style };
            pin.Click += (s, e) =>
            {
                try
                {
                    HistoryStore.SetSharePinned(it.PwdId, !it.Pinned);
                    RebuildHistoryPanel();
                    Log(it.Pinned ? "已取消置顶：" + it.Name : "已置顶：" + it.Name);
                }
                catch (Exception ex) { Log("置顶操作失败: " + ex.Message); }
            };

            var del = new MenuItem { Header = "删除这条记录", Style = Application.Current.TryFindResource("TrayMenuItem") as Style };
            del.Click += (s, e) =>
            {
                try
                {
                    HistoryStore.RemoveShareHistory(it.PwdId);
                    RebuildHistoryPanel();
                    Log("已从解析历史里删除：" + it.Name);
                }
                catch (Exception ex) { Log("删除记录失败: " + ex.Message); }
            };

            // 2026-11-15 用户要求：解析历史里的条目可以右键重命名。
            var rename = new MenuItem { Header = "重命名", Style = Application.Current.TryFindResource("TrayMenuItem") as Style };
            rename.Click += (s, e) =>
            {
                try
                {
                    if (nameEditor == null) return;
                    nameEditor.BeginEdit();
                }
                catch (Exception ex) { Log("重命名失败: " + ex.Message); }
            };

            // 2026-11-15 用户要求：解析历史里的条目可以直接收藏到「收藏夹」里。
            var fav = new MenuItem { Header = "收藏这条分享", Style = Application.Current.TryFindResource("TrayMenuItem") as Style };
            fav.Click += (s, e) =>
            {
                try
                {
                    var entry = new FavoriteEntry
                    {
                        PanKind = it.PanKind,
                        ShareId = it.PwdId ?? "",
                        Passcode = it.Passcode ?? "",
                        StartFid = string.IsNullOrEmpty(it.StartFid) ? "0" : it.StartFid,
                        Url = "",
                        Name = it.Name ?? "",
                        IsFile = false,
                        RelDir = "",
                    };
                    if (FavoriteStore.Add(entry))
                    {
                        NoticeFavorite("已收藏这个分享");
                        Log("已收藏分享：" + it.Name);
                    }
                    else
                    {
                        NoticeFavorite("这个分享已经在收藏夹里了");
                    }
                }
                catch (Exception ex) { Log("收藏失败: " + ex.Message); }
            };

            menu.Items.Add(pin);
            menu.Items.Add(rename);
            menu.Items.Add(fav);
            menu.Items.Add(del);
            return menu;
        }


        /// <summary>文件区工具栏上那个「解析历史」按钮（h 键之外看得见的入口）。</summary>
        private void OnShareHistoryButtonClick(object sender, RoutedEventArgs e)
        {
            ShowHistoryPanel();
        }


        /// <summary>点历史里的一条 = 重新解析那条分享。</summary>
        private void OnHistoryItemClick(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            var it = btn != null ? btn.Tag as ShareHistoryEntry : null;
            if (it == null || string.IsNullOrEmpty(it.PwdId)) return;

            HideHistoryPanel();

            // 原来那条链接指向某个子目录时，把 fid 也拼回去：OnParseClick 会把它当成
            int historyKind = (it.PanKind >= (int)PanKind.Quark && it.PanKind <= (int)PanKind.PikPak)
                ? it.PanKind : (int)PanKind.Quark;
            // 2026-12-05：原始链接优先。它是用户当时真正能打开的那条，
            // 拼出来的只是老记录的兜底。
            string url = !string.IsNullOrEmpty(it.Url)
                ? it.Url
                : BuildShareUrl((PanKind)historyKind, it.PwdId, it.StartFid);

            LogDetail("从解析历史打开：「" + (it.Name ?? it.PwdId) + "」");
            FillAndParse(url, it.Passcode);
        }


        /// <summary>解析成功后记一条历史（供 h 面板）。</summary>
        private void RecordShareHistory(string pwdId, string passcode, string startFid, string url = null)
        {
            try
            {
                // 名字取"解析后看到的第一个文件夹" —— 这正是用户认这条记录的依据；
                // 分享根目录只有散文件时退化成「（根目录）· N 个文件」。
                var firstDir = _files.FirstOrDefault(f => f.IsDir);
                string name = firstDir != null
                    ? firstDir.Name
                    : "（根目录）· " + _files.Count + " 个文件";
                HistoryStore.AddShareHistory(pwdId, passcode, startFid, name, firstDir != null,
                    (int)_share.Kind, url ?? _share.ShareUrl);
            }
            catch
            {
                // HistoryStore.AddShareHistory 内部已 catch（含 state.json 的 Load/Save），这里不会真的接到异常；记历史失败最多是这条不进列表，解析结果本身不受影响。
            }
        }


        /// <summary>下载历史的行容器样式：整行圆角底 + 悬停 / 选中反馈。</summary>
        private Style BuildHistoryRowStyle()
        {
            var style = new Style(typeof(ListBoxItem));
            style.Setters.Add(new Setter(ListBoxItem.PaddingProperty, new Thickness(0)));
            style.Setters.Add(new Setter(ListBoxItem.MarginProperty, new Thickness(0, 0, 0, 2)));
            style.Setters.Add(new Setter(ListBoxItem.BackgroundProperty, Brushes.Transparent));
            style.Setters.Add(new Setter(ListBoxItem.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            style.Setters.Add(new Setter(ListBoxItem.FocusVisualStyleProperty, null));
            style.Setters.Add(new Setter(ListBoxItem.CursorProperty, System.Windows.Input.Cursors.Hand));

            var template = new ControlTemplate(typeof(ListBoxItem));
            var box = new FrameworkElementFactory(typeof(Border));
            box.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            box.SetValue(Border.BackgroundProperty,
                new Binding("Background") { RelativeSource = RelativeSource.TemplatedParent });
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            box.AppendChild(content);
            template.VisualTree = box;
            style.Setters.Add(new Setter(Control.TemplateProperty, template));

            // 悬停用 Surface（浅色 = 白，深色 = 提亮一档）：弹窗底色已经是 AppBg，
            // 行悬停时浮起来一层才是现代列表的层级感；用 SurfaceAlt 与 AppBg 太近，看不出变化。
            var hoverBrush = TryFindResource("SurfaceBrush") as Brush ?? Brushes.Transparent;
            var selectedBrush = TryFindResource("PrimaryLightBrush") as Brush ?? hoverBrush;

            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(ListBoxItem.BackgroundProperty, hoverBrush));
            style.Triggers.Add(hover);

            // 选中排在悬停后面：鼠标停在已选行上时保持选中色，不会被 hover 抢掉。
            var selected = new Trigger { Property = ListBoxItem.IsSelectedProperty, Value = true };
            selected.Setters.Add(new Setter(ListBoxItem.BackgroundProperty, selectedBrush));
            style.Triggers.Add(selected);

            return style;
        }


        /// <summary>造一条「下载历史」列表行：文件类型图标 + 文件名 + 时间 · 大小 + 状态圆点。</summary>
        private Border BuildHistoryRow(HistoryRecord r)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });  // 图标
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 文字
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });  // 行内定位按钮
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });  // 状态

            // ---- 左：文件类型图标（与主界面文件列表同一套）----
            var glyph = new System.Windows.Shapes.Path
            {
                Data = FileTypeIconConverter.GeometryFor(r.Name),
                Stretch = Stretch.Uniform,
                Width = 17,
                Height = 17,
                StrokeThickness = 1.7,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            };
            glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
                FileTypeIconConverter.BrushKeyFor(r.Name));
            System.Windows.Controls.Grid.SetColumn(glyph, 0);
            grid.Children.Add(glyph);

            // ---- 中：文件名（主）+ 时间 · 大小（次）----
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var nameText = new TextBlock
            {
                Text = string.IsNullOrEmpty(r.Name) ? "(未命名)" : r.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            stack.Children.Add(nameText);

            var subParts = new List<string>();
            if (!string.IsNullOrEmpty(r.Time)) subParts.Add(r.Time);
            if (!string.IsNullOrEmpty(r.Size)) subParts.Add(r.Size);
            var subText = new TextBlock
            {
                Text = string.Join("  ·  ", subParts),
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            subText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            stack.Children.Add(subText);

            System.Windows.Controls.Grid.SetColumn(stack, 1);
            grid.Children.Add(stack);

            // ---- 右：状态（圆点 + 文字，不用色块，避免一整排实心标签）----
            string status = (r.Status ?? "").Trim();
            string dotKey = "TextTertiaryBrush";
            string textKey = "TextTertiaryBrush";
            if (status.Contains("完成") || status.Contains("成功"))
            {
                dotKey = "SuccessBrush";
                textKey = "SuccessBrush";
            }
            else if (status.Contains("失败") || status.Contains("错误"))
            {
                dotKey = "DangerBrush";
                textKey = "DangerBrush";
            }
            else if (status.Length == 0)
            {
                status = "未知";
            }

            var badge = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            var dot = new System.Windows.Shapes.Ellipse { Width = 6, Height = 6, VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dotKey);
            badge.Children.Add(dot);
            var badgeText = new TextBlock
            {
                Text = status,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, textKey);
            badge.Children.Add(badgeText);
            // 状态放最右（用户 2026-12-05：「定位和完成应该互换位置这样才整齐」）：
            // 状态文字长短不一，只有它靠边才能让整列右缘齐平；定位按钮在它左边。
            System.Windows.Controls.Grid.SetColumn(badge, 3);
            grid.Children.Add(badge);

            // 失败行没有文件，不放按钮，免得点了只能弹一句「定位失败」。
            bool finished = status.Contains("完成") || status.Contains("成功");
            if (finished && !string.IsNullOrEmpty(r.Path))
            {
                var locate = new Button
                {
                    Content = "定位",
                    Style = TryFindResource("GhostButton") as Style,
                    FontSize = 11,
                    Padding = new Thickness(8, 2, 8, 3),
                    Margin = new Thickness(0, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Focusable = false,
                };
                locate.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
                locate.Click += (s2, e2) =>
                {
                    if (!ShellReveal.Reveal(r.Path))
                        Log("定位失败：" + r.Path);
                };
                System.Windows.Controls.Grid.SetColumn(locate, 2);
                grid.Children.Add(locate);
            }

            var row = new Border
            {
                Child = grid,
                Padding = new Thickness(16, 10, 16, 11),
                Background = Brushes.Transparent,
            };
            // 「打开」按钮被删后，打开文件本身的能力留在双击上：不占任何视觉，
            // 也不会让界面变吵（用户 2026-12-05 只要求删按钮，没要求删功能）。
            row.MouseLeftButtonDown += (s2, e2) =>
            {
                if (e2.ClickCount != 2 || string.IsNullOrEmpty(r.Path)) return;
                if (!File.Exists(r.Path)) { Log("文件已不存在：" + r.Path); return; }
                OpenTaskFileByPath(r.Path);
            };
            return row;
        }


        // ---------------- 下载历史 ----------------

        /// <summary>「下载历史」：用最简单的窗口列出记录，支持打开/定位/清空。</summary>
        private void OnOpenHistory(object sender, RoutedEventArgs e)
        {
            var win = new Window
            {
                Title = "下载历史",
                Owner = this,
            };
            DialogChrome.StyleWindow(win, 760, 520);
            // 整窗一色，并且**跟软件主界面同一个底色**（AppBg）。
            DialogChrome.SetWindowSurface(win, "DialogBgBrush", "BorderBrushStrong");

            var grid = DialogChrome.DialogRoot();
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // 标题已画在自绘标题栏里（2026-10-26），内容区不再重复。
            var bar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            bar.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = GridLength.Auto });
            var countText = new TextBlock
            {
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            };
            countText.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
            var ghostStyle = TryFindResource("GhostButton") as Style;
            var clearBtn = new Button { Content = "清空记录", Style = ghostStyle };
            var clearDanger = TryFindResource("DangerBrush") as Brush;
            if (clearDanger != null) clearBtn.Foreground = clearDanger;
            System.Windows.Controls.Grid.SetColumn(countText, 0);
            System.Windows.Controls.Grid.SetColumn(clearBtn, 1);
            bar.Children.Add(countText);
            bar.Children.Add(clearBtn);
            System.Windows.Controls.Grid.SetRow(bar, 0);
            grid.Children.Add(bar);

            // 不画卡片边框：一条 1px 分隔线就够交代「工具栏 / 列表」的结构。
            var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 8) };
            divider.SetResourceReference(Border.BackgroundProperty, "BorderBrushSoft");
            System.Windows.Controls.Grid.SetRow(divider, 1);
            grid.Children.Add(divider);

            var list = DialogChrome.StyledList();
            list.FontSize = 12;
            list.Padding = new Thickness(0);
            // 行自己带圆角底 + 悬停/选中反馈：PlainListRow 只把内容原样摆上去，
            // 没有 hover、没有选中态，整列看着像静态日志。
            list.ItemContainerStyle = BuildHistoryRowStyle();
            System.Windows.Controls.Grid.SetRow(list, 2);
            grid.Children.Add(list);

            // "2026-10-25 17:53:36   [失败]   0 B   《你的名字》.jpg"
            var records = new List<HistoryRecord>();

            // 2026-11-01：改成分批追加（与解析历史、目录列表同一套思路）。
            const int HistoryBatch = 30;
            int revealed = 0;

            Action revealMore = () =>
            {
                int to = Math.Min(revealed + HistoryBatch, records.Count);
                for (int i = revealed; i < to; i++)
                    list.Items.Add(BuildHistoryRow(records[i]));
                revealed = to;
            };

            Action reload = () =>
            {
                records = HistoryStore.GetHistory();
                countText.Text = "共 " + records.Count + " 条记录";
                list.Items.Clear();
                revealed = 0;
                if (records.Count == 0)
                {
                    var empty = new TextBlock
                    {
                        Text = "还没有下载记录",
                        FontSize = 12,
                        Margin = new Thickness(16, 18, 16, 18),
                        HorizontalAlignment = HorizontalAlignment.Center,
                    };
                    empty.SetResourceReference(TextBlock.ForegroundProperty, "TextTertiaryBrush");
                    list.Items.Add(empty);
                    return;
                }
                revealMore();
            };

            // 滚到底部时追加下一批（阈值 3 条行高，滚动才连续）。
            list.AddHandler(System.Windows.Controls.ScrollViewer.ScrollChangedEvent,
                new System.Windows.Controls.ScrollChangedEventHandler((s2, e2) =>
                {
                    if (e2.VerticalChange == 0 && e2.ExtentHeightChange == 0) return;
                    if (revealed >= records.Count) return;
                    var sv = e2.OriginalSource as System.Windows.Controls.ScrollViewer;
                    if (sv == null) return;
                    if (sv.ScrollableHeight <= 0) { revealMore(); return; }
                    if (sv.ExtentHeight - (sv.VerticalOffset + sv.ViewportHeight) <= 90)
                        revealMore();
                }));

            reload();

            clearBtn.Click += (s2, e2) =>
            {
                var ans = AppDialog.Show(win,
                    "确定清空全部下载记录吗？（不会删除磁盘上的文件）",
                    "清空记录", MessageBoxButton.YesNo, MessageBoxImage.Question,
                    MessageBoxResult.No);
                if (ans != MessageBoxResult.Yes) return;
                HistoryStore.ClearHistory();
                reload();
                Log("已清空下载历史");
            };

            win.Content = grid;
            win.ShowDialog();
        }


        // PartsDirsKnown 字段本身**必须保留**：AllPartsRoots() 仍靠它扫老目录残留。
    }
}
