// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Windows;

namespace GeZi
{
    /// <summary>独立运行日志窗口（非模态）。关闭后日志继续收进内存，再次打开可重建查看。</summary>
    public partial class LogWindow : Window
    {
        public event Action<bool> VerboseChanged;
        public event Action ExportRequested;

        private bool _ready;

        public LogWindow()
        {
            InitializeComponent();
            DialogChrome.StyleWindow(this, 780, 500);
            DialogChrome.SetWindowSurface(this, "DialogBgBrush", "BorderBrushStrong");
            _ready = true;
        }

        /// <summary>窗口是否正显示在屏幕上且没有被最小化。</summary>
        public bool IsViewOnScreen
        {
            get
            {
                try
                {
                    return IsVisible && WindowState != WindowState.Minimized;
                }
                catch
                {
                    return false;
                }
            }
        }

        public void SetVerbose(bool verbose)
        {
            _ready = false;
            try
            {
                LogVerboseRadio.IsChecked = verbose;
                LogBriefRadio.IsChecked = !verbose;
            }
            finally
            {
                _ready = true;
            }
        }

        public void SetText(string text)
        {
            try
            {
                text = text ?? "";
                if (!string.Equals(LogBox.Text, text, StringComparison.Ordinal))
                {
                    LogBox.Text = text;
                    LogBox.ScrollToEnd();
                }
            }
            catch
            {
                // 重画失败保留上一版；下次重建再尝试
            }
        }

        public void AppendText(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) return;
                LogBox.AppendText(text);
                LogBox.ScrollToEnd();
            }
            catch
            {
                // 增量写入失败时保留旧内容，主窗会在下次重建补上
            }
        }

        private void OnVerboseChanged(object sender, RoutedEventArgs e)
        {
            if (!_ready) return;
            try { VerboseChanged?.Invoke(LogVerboseRadio.IsChecked == true); }
            catch
            {
                // 档位切换的回调异常不应打断日志窗口本身
            }
        }

        private void OnExportClick(object sender, RoutedEventArgs e)
        {
            try { ExportRequested?.Invoke(); }
            catch
            {
                // 导出入口失败时保留窗口与现有日志
            }
        }
    }
}
