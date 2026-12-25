// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Windows;
using System.Windows.Media;
using GeZi.Services;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

namespace GeZi
{
    /// <summary>「更新详情」窗口（2026-10-18 新一代）。</summary>
    public partial class UpdatePromptWindow : Window
    {
        private readonly GitHubRelease _release;

        /// <summary>用户在详情窗里点了「忽略此版本」。</summary>
        public bool IgnoredByUser { get; private set; }

        public UpdatePromptWindow(GitHubRelease release)
        {
            if (release == null) throw new ArgumentNullException("release");
            _release = release;

            InitializeComponent();

            NewVersionText.Text = "发现新版本 v" + _release.Version;
            CurrentVersionText.Text = "当前版本 v" + (UpdateService.CurrentVersion != null
                ? UpdateService.CurrentVersion.ToString() : "?");

            // 徽章：有发布时间就显示日期，否则显示安装包大小，都没有显示版本标签
            if (_release.PublishedAt.HasValue)
                SizeText.Text = _release.PublishedAt.Value.ToLocalTime().ToString("yyyy-MM-dd") + " 发布";
            else if (_release.AssetSize > 0)
                // 🚨 2026-11-04：统一走 Util.FormatSize（1024 进制），不再手写 /1048576.0。
                SizeText.Text = Util.FormatSize(_release.AssetSize);
            else
                SizeText.Text = "v" + _release.TagName;

            // 🚨 2026-12-06：原来把 Markdown 原文塞进 TextBox，界面里全是 ## 与 **。
            // 渲染失败不能让窗口打不开 —— 退回整段纯文本，宁可少排版也不丢内容。
            string body = string.IsNullOrWhiteSpace(_release.Body)
                ? "（这个版本没有写更新说明，可打开 Release 页查看。）"
                : _release.Body.Trim();
            try
            {
                BodyBox.Document = ReleaseNotes.Render(
                    body, 12, BrushOf("TextSecondaryBrush", Brushes.Gray),
                    BrushOf("TextTertiaryBrush", Brushes.Gray),
                    BrushOf("BorderBrushStrong", Brushes.Gainsboro));
            }
            catch
            {
                BodyBox.Document = new System.Windows.Documents.FlowDocument(
                    new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(body)));
            }



            // 🚨 2026-11-15：Release 里没挂附件（或附件名没匹配上）时，
            // 否则用户点了只会得到一句「打开失败」，比没有更糟。
            bool hasAsset = !string.IsNullOrEmpty(_release.AssetUrl);
            if (DownloadBtn != null)
                DownloadBtn.Visibility = hasAsset ? Visibility.Visible : Visibility.Collapsed;

            Opacity = 0;
            Loaded += (s, e) =>
            {
                DialogChrome.ApplyRoundedCorners(this);
                DialogChrome.AnimateWindowIn(this);
            };
        }

        /// <summary>「直接下载」：打开安装包直链（GitHub 附件 URL）。</summary>
        private void OnDownloadClick(object sender, RoutedEventArgs e)
        {
            string url = _release.AssetUrl;
            if (string.IsNullOrEmpty(url))
            {
                OnOpenPageClick(sender, e);
                return;
            }
            OpenUrl(url);
            try { Close(); } catch { /* 地址已交给浏览器；关提示窗失败只留一个空窗，用户可自己关 */ }
        }

        /// <summary>「前往下载」：打开 Release 详情页（浏览器下载安装包）。</summary>
        private void OnOpenPageClick(object sender, RoutedEventArgs e)
        {
            string url = _release.HtmlUrl;
            if (string.IsNullOrEmpty(url))
                url = UpdateService.ReleasesPageUrl;
            OpenUrl(url);
            try { Close(); } catch { /* 同上：链接已打开，关闭失败不影响更新提示的其它入口 */ }
        }

        /// <summary>用默认浏览器打开一个地址；失败就把地址摆出来让用户手动复制。</summary>
        private void OpenUrl(string url)
        {
            try
            {
                if (!ShellLaunch.OpenUrl(url))
                    AppDialog.Show(this, "打开浏览器失败，请手动访问：\n\n" + url, "更新");
            }
            catch (Exception)
            {
                // 两种失败（ShellLaunch 返回 false / 抛异常）给同一句可操作的话：
                // 直接把网址摆出来让用户手动复制，不再贴异常原文。
                AppDialog.Show(this, "打开浏览器失败，请手动访问：\n\n" + url, "更新");
            }
        }

        /// <summary>「忽略此版本」：记下标记，由调用方落盘（之后不再提示这个版本）。</summary>
        private void OnIgnoreClick(object sender, RoutedEventArgs e)
        {
            IgnoredByUser = true;
            try { Close(); } catch { /* 忽略标记已记在内存，关窗失败不影响下次启动的判断 */ }
        }

        /// <summary>取主题画笔；资源缺失（设计期 / 无主题宿主）时用给定兜底色。</summary>
        private Brush BrushOf(string key, Brush fallback)
        {
            try
            {
                var b = FindResource(key) as Brush;
                if (b != null) return b;
            }
            catch
            {
                // 资源字典没加载（设计期、测试宿主）→ 用兜底色，渲染不能因此中断
            }
            return fallback;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            try { Close(); } catch { /* 关闭提示窗，失败时窗口已不存在 */ }
        }
    }
}
