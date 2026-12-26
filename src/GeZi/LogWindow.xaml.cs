// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Text;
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

        /// <summary>首次显示的行数（立即上屏，不卡）。</summary>
        private const int InitialLines = 120;

        /// <summary>每批补加载的更早行数。</summary>
        private const int BatchLines = 120;

        private string _fullText;
        private List<string> _earlierLines;
        private int _earlierCursor;
        private int _loadToken;

        /// <summary>
        /// 2026-12-25（用户：「日志一次性全加载太卡，要分批加载」）：
        /// 一次性把 800 行塞进 TextBox（非虚拟化）会卡住 UI 线程。
        /// 现在先立即显示最后 InitialLines 行，再用 Dispatcher 分批把更早的行前置插入，
        /// 每批之间让出消息循环，窗口打开瞬间就能看到最新日志。
        /// </summary>
        public void SetText(string text)
        {
            try
            {
                text = text ?? "";
                if (string.Equals(_fullText, text, StringComparison.Ordinal)) return;
                _fullText = text;
                _loadToken++;
                int token = _loadToken;
                _earlierLines = null;
                _earlierCursor = 0;

                var lines = new List<string>();
                int start = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    if (text[i] == '\n')
                    {
                        lines.Add(text.Substring(start, i - start + 1));
                        start = i + 1;
                    }
                }
                if (start < text.Length) lines.Add(text.Substring(start));

                int first = Math.Min(lines.Count, InitialLines);
                int from = lines.Count - first;
                var sb = new StringBuilder();
                for (int i = from; i < lines.Count; i++) sb.Append(lines[i]);
                LogBox.Text = sb.ToString();
                LogBox.ScrollToEnd();

                if (from > 0)
                {
                    _earlierLines = lines;
                    _earlierCursor = from;
                    ScheduleEarlierBatch(token);
                }
            }
            catch
            {
                // 重画失败保留上一版；下次重建再尝试
            }
        }

        private void ScheduleEarlierBatch(int token)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    if (token != _loadToken || _earlierLines == null || _earlierCursor <= 0) return;
                    int from = Math.Max(0, _earlierCursor - BatchLines);
                    var sb = new StringBuilder();
                    for (int i = from; i < _earlierCursor; i++) sb.Append(_earlierLines[i]);
                    _earlierCursor = from;
                    LogBox.Text = sb.ToString() + LogBox.Text;
                    LogBox.ScrollToEnd();
                    if (_earlierCursor > 0) ScheduleEarlierBatch(token);
                    else _earlierLines = null;
                }
                catch
                {
                    // 分批加载失败时保留已显示部分
                }
            }), System.Windows.Threading.DispatcherPriority.Background);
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
