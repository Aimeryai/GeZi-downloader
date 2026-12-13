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

using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;

namespace GeZi
{
    /// <summary>
    /// GeZi 自己的播放窗口 —— 引擎是 libvlc（用户装的 VLC），界面是 GeZi 的。
    ///
    /// <para>
    /// 为什么不用 WPF 的 <c>MediaElement</c>：它走 Windows Media Player 的老管线，
    /// MKV 容器、HEVC、Dolby Vision、DDP 5.1 全都播不了 —— 而用户下的大多是这类文件。
    /// 用 libvlc 就没有这个问题，且不增加安装包体积（复用用户装的 VLC）。
    /// </para>
    /// <para>
    /// ⚠️ 图标状态由窗口自己维护（<c>_paused</c>），不去轮询 <c>IsPlaying</c> ——
    /// 缓冲期间 <c>IsPlaying</c> 会短暂为 false，跟着它转图标就会闪。
    /// </para>
    /// </summary>
    public partial class PlayerWindow : Window
    {
        private readonly string _title;
        private readonly string _target;
        private readonly Action<string> _log;

        private LibVlc _vlc;
        private DispatcherTimer _tick;
        private bool _draggingSeek;
        private bool _paused;
        private bool _fullScreen;
        private WindowState _stateBeforeFullScreen = WindowState.Normal;
        private double _rate = 1.0;
        private bool _started;
        private DateTime _openedAtUtc;

        private static readonly double[] Rates = { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };

        /// <param name="title">标题栏显示的名字（一般是文件名）。</param>
        /// <param name="target">本地文件路径或 http URL。</param>
        public PlayerWindow(string title, string target, Action<string> log = null)
        {
            InitializeComponent();

            _title = string.IsNullOrEmpty(title) ? "播放器" : title;
            _target = target;
            _log = log;

            Title = _title;
            TitleText.Text = _title;

            Loaded += OnLoaded;
            Closed += OnClosed;
            StateChanged += OnStateChanged;
            PreviewKeyDown += OnPreviewKeyDown;

            // WinForms 面板会吃掉 WPF 的鼠标事件，点击/双击全屏都挂在面板自己的事件上。
            VideoPanel.MouseClick += OnVideoClick;
            VideoPanel.MouseDoubleClick += OnVideoDoubleClick;

            SetPlayingIcon(true);
            UpdateVolumeText();
        }

        // ------------------------------------------------------------ 生命周期

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            TryApplyRoundedCorners();

            // WindowsFormsHost 的原生窗口要等布局跑完才存在，推迟一轮再交给 VLC。
            Dispatcher.BeginInvoke(new Action(StartPlayback), DispatcherPriority.Loaded);
        }

        private void StartPlayback()
        {
            if (_started)
                return;
            _started = true;

            SetStatus("正在打开…", true);

            IntPtr hwnd = VideoPanel.Handle;
            if (hwnd == IntPtr.Zero)
            {
                SetStatus("画面窗口尚未就绪，请重开一次", false);
                WriteLog("播放窗口：原生画面窗口没创建出来");
                return;
            }

            _vlc = LibVlc.Create();
            if (_vlc == null)
            {
                SetStatus("没有找到 libvlc.dll —— 请确认本机装了 VLC", false);
                WriteLog("播放窗口：libvlc 加载失败（找不到 libvlc.dll 或导出函数不全）");
                return;
            }

            WriteLog("播放窗口：已加载 " + LibVlc.FindLibVlc() + "，开始打开 " + _target);
            _openedAtUtc = DateTime.UtcNow;

            if (!_vlc.Open(_target, hwnd))
            {
                SetStatus("打不开这个文件（或直链已失效）", false);
                WriteLog("播放窗口：libvlc_media_player_play 返回失败");
                return;
            }

            _vlc.Volume = (int)VolumeBar.Value;
            _vlc.Rate = (float)_rate;

            _tick = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _tick.Tick += OnTick;
            _tick.Start();
        }

        private void OnClosed(object sender, EventArgs e)
        {
            if (_tick != null)
            {
                _tick.Stop();
                _tick = null;
            }

            if (_vlc != null)
            {
                try { _vlc.Dispose(); } catch { }
                _vlc = null;
            }
        }

        private void TryApplyRoundedCorners()
        {
            // 与主窗一致：交给 DWM 做圆角（Win11 生效，Win10 无效果但不报错）。
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero)
                    return;
                int pref = 2;   // DWMWCP_ROUND
                DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */,
                    ref pref, sizeof(int));
            }
            catch
            {
                // 老系统没有这个属性：保持直角即可。
            }
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        // ------------------------------------------------------------ 状态刷新

        private void OnTick(object sender, EventArgs e)
        {
            if (_vlc == null)
                return;

            long len = _vlc.LengthMs;
            long pos = _vlc.TimeMs;
            int state = _vlc.State;

            if (len > 0)
            {
                if (!_draggingSeek)
                {
                    SeekBar.Maximum = len;
                    SeekBar.Value = pos < 0 ? 0 : (pos > len ? len : pos);
                }
                TimeText.Text = Fmt(pos) + " / " + Fmt(len);

                if (state == 6)
                    SetPlayingIcon(false);          // 播完了：回到「播放」图标

                if (StatusBar.Visibility == Visibility.Visible && (state == 3 || state == 4))
                    HideStatus();
            }
            else
            {
                TimeText.Text = "00:00 / 00:00";

                if (state == 7)
                    SetStatus("libvlc 报错：这个文件解不开（或直链已失效）", false);
                else if (state == 1)
                    SetStatus("正在打开…", true);
                else if (state == 2)
                    SetStatus("缓冲中…", true);
                else
                {
                    double waited = (DateTime.UtcNow - _openedAtUtc).TotalSeconds;
                    SetStatus(waited > 25
                        ? "等了 " + (int)waited + " 秒还没起来，可以点右侧「用 VLC 打开」先看"
                        : "正在打开…", true);
                }
            }
        }

        private static string Fmt(long ms)
        {
            if (ms < 0)
                ms = 0;

            long total = ms / 1000;
            long h = total / 3600;
            long m = (total % 3600) / 60;
            long s = total % 60;

            return h > 0
                ? string.Format("{0}:{1:00}:{2:00}", h, m, s)
                : string.Format("{0:00}:{1:00}", m, s);
        }

        // ------------------------------------------------------------ 状态带

        private void SetStatus(string text, bool busy)
        {
            StatusText.Text = text ?? string.Empty;
            StatusBar.Visibility = Visibility.Visible;
            SpinnerIcon.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

            if (busy)
            {
                var anim = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(1.1)))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
            }
            else
            {
                SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            }
        }

        private void HideStatus()
        {
            SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            StatusBar.Visibility = Visibility.Collapsed;
        }

        private void WriteLog(string message)
        {
            if (_log == null || string.IsNullOrEmpty(message))
                return;
            try { _log(message); } catch { }
        }

        // ------------------------------------------------------------ 播放控制

        private void SetPlayingIcon(bool playing)
        {
            PlayPauseIcon.Data = (Geometry)FindResource(playing ? "PlayerPauseGeometry" : "IconPlay");
        }

        private void TogglePlayPause()
        {
            if (_vlc == null)
                return;

            _paused = !_paused;
            _vlc.SetPaused(_paused);
            SetPlayingIcon(!_paused);

            if (StatusBar.Visibility == Visibility.Visible && _vlc.LengthMs > 0)
                HideStatus();
        }

        private void OnPlayPauseClick(object sender, RoutedEventArgs e)
        {
            TogglePlayPause();
        }

        private void OnVideoClick(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left)
                TogglePlayPause();
        }

        private void OnVideoDoubleClick(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left)
                ToggleFullScreen();
        }

        private void OnBackClick(object sender, RoutedEventArgs e)
        {
            if (_vlc == null)
                return;

            long t = _vlc.TimeMs - 10000;
            _vlc.SeekTo(t < 0 ? 0 : t);
        }

        private void OnForwardClick(object sender, RoutedEventArgs e)
        {
            if (_vlc == null)
                return;

            long len = _vlc.LengthMs;
            long t = _vlc.TimeMs + 10000;
            if (len > 0 && t > len - 1000)
                t = len - 1000;
            _vlc.SeekTo(t < 0 ? 0 : t);
        }

        private void OnSeekDragStart(object sender, MouseButtonEventArgs e)
        {
            _draggingSeek = true;
        }

        private void OnSeekDragEnd(object sender, MouseButtonEventArgs e)
        {
            _draggingSeek = false;
            if (_vlc != null)
                _vlc.SeekTo((long)SeekBar.Value);
        }

        private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_vlc != null)
                _vlc.Volume = (int)e.NewValue;
            UpdateVolumeText();
        }

        private void UpdateVolumeText()
        {
            if (VolumeText != null)
                VolumeText.Text = (int)VolumeBar.Value + "%";
        }

        private void OnRateClick(object sender, RoutedEventArgs e)
        {
            int idx = 0;
            for (int i = 0; i < Rates.Length; i++)
            {
                if (Math.Abs(Rates[i] - _rate) < 0.01)
                {
                    idx = (i + 1) % Rates.Length;
                    break;
                }
            }

            _rate = Rates[idx];
            RateBtn.Content = _rate.ToString("0.0#") + "x";

            if (_vlc != null)
                _vlc.Rate = (float)_rate;
        }

        // ------------------------------------------------------------ 全屏

        private void OnFullScreenClick(object sender, RoutedEventArgs e)
        {
            ToggleFullScreen();
        }

        private void ToggleFullScreen()
        {
            _fullScreen = !_fullScreen;

            if (_fullScreen)
            {
                _stateBeforeFullScreen = WindowState;

                CaptionBar.Visibility = Visibility.Collapsed;
                ControlBar.Visibility = Visibility.Collapsed;
                StatusBar.Visibility = Visibility.Collapsed;
                RootBorder.BorderThickness = new Thickness(0);

                // 最大化会尊重任务栏；真全屏要自己占满整块屏幕。
                Chrome.ResizeBorderThickness = new Thickness(0);
                Chrome.CaptionHeight = 0;
                WindowState = WindowState.Normal;
                Left = 0;
                Top = 0;
                Width = SystemParameters.PrimaryScreenWidth;
                Height = SystemParameters.PrimaryScreenHeight;
                Topmost = true;
            }
            else
            {
                Topmost = false;
                Chrome.ResizeBorderThickness = new Thickness(6);
                Chrome.CaptionHeight = 44;

                CaptionBar.Visibility = Visibility.Visible;
                ControlBar.Visibility = Visibility.Visible;
                RootBorder.BorderThickness = new Thickness(1);

                WindowState = _stateBeforeFullScreen == WindowState.Maximized
                    ? WindowState.Maximized
                    : WindowState.Normal;
            }
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && _fullScreen)
            {
                ToggleFullScreen();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Space)
            {
                TogglePlayPause();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Left)
            {
                OnBackClick(sender, null);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Right)
            {
                OnForwardClick(sender, null);
                e.Handled = true;
            }
        }

        // ------------------------------------------------------------ 兜底

        /// <summary>画面出不来时，用外部 VLC 播放同一个源（代理 URL 或文件路径）。</summary>
        private void OnOpenExternalClick(object sender, RoutedEventArgs e)
        {
            bool ok = _target.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? ShellLaunch.OpenUrlInPlayer(_target)
                : ShellLaunch.OpenFile(_target);

            SetStatus(ok ? "已用外部 VLC 打开同一份数据" : "外部播放器启动失败", false);
        }

        // ------------------------------------------------------------ 标题栏

        private void OnMinimizeClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void OnMaximizeClick(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnStateChanged(object sender, EventArgs e)
        {
            if (_fullScreen)
                return;

            // 最大化时去掉外框：WindowChrome 的 resize 边框在最大化状态下会把
            // 内容顶出屏幕，底部控制条会被任务栏压住。
            RootBorder.BorderThickness = WindowState == WindowState.Maximized
                ? new Thickness(0)
                : new Thickness(1);

            if (MaxBtnIcon != null)
            {
                MaxBtnIcon.Data = (Geometry)FindResource(
                    WindowState == WindowState.Maximized ? "IconRestore" : "IconMaximize");
            }
        }
    }
}
