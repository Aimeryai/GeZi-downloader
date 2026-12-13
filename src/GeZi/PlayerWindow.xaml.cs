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
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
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
    /// 播放源可能是本地文件，也可能是「边下边看」的本地代理 URL，两种都是 flv/vlc 能开的 MRL。
    /// </para>
    /// </summary>
    public partial class PlayerWindow : Window
    {
        private readonly string _title;
        private readonly string _target;
        private readonly Action<string> _log;
        private DateTime _openedAtUtc;

        private LibVlc _vlc;
        private DispatcherTimer _tick;
        private bool _draggingSeek;
        private bool _fullScreen;
        private WindowState _stateBeforeFullScreen = WindowState.Normal;
        private double _rate = 1.0;
        private bool _started;

        private static readonly double[] Rates = { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };

        /// <param name="title">标题栏显示的名字（一般是文件名）。</param>
        /// <param name="target">本地文件路径或 http URL。</param>
        public PlayerWindow(string title, string target, Action<string> log = null)
        {
            InitializeComponent();

            _log = log;

            _title = string.IsNullOrEmpty(title) ? "播放器" : title;
            _target = target;

            Title = _title;
            TitleText.Text = _title;

            Loaded += OnLoaded;
            Closed += OnClosed;
            StateChanged += OnStateChanged;
            PreviewKeyDown += OnPreviewKeyDown;
            // WinForms 面板会吃掉 WPF 的鼠标事件，双击全屏挂在面板自己的事件上。
            VideoPanel.MouseDoubleClick += (s2, e2) => ToggleFullScreen();

        }

        // ------------------------------------------------------------ 生命周期

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            TryApplyRoundedCorners();

            // VideoHost 的原生窗口要等布局跑完才存在，推迟一轮再交给 VLC。
            Dispatcher.BeginInvoke(new Action(StartPlayback), DispatcherPriority.Loaded);
        }

        private void StartPlayback()
        {
            if (_started)
                return;
            _started = true;

            // WinForms Panel 第一次访问 Handle 时才真正创建原生窗口，这里正好把它逼出来。
            IntPtr hwnd = VideoPanel.Handle;
            if (hwnd == IntPtr.Zero)
            {
                SetStatus("画面窗口尚未就绪，请重开一次");
                WriteLog("播放窗口：原生画面窗口没创建出来");
                return;
            }

            _vlc = LibVlc.Create();
            if (_vlc == null)
            {
                SetStatus("没有找到 libvlc.dll —— 请确认本机装了 VLC");
                WriteLog("播放窗口：libvlc 加载失败（找不到 libvlc.dll 或导出函数不全）");
                return;
            }

            WriteLog("播放窗口：已加载 " + LibVlc.FindLibVlc() + "，开始打开 " + _target);
            _openedAtUtc = DateTime.UtcNow;

            if (!_vlc.Open(_target, hwnd))
            {
                SetStatus("打不开这个文件（或直链已失效）");
                WriteLog("播放窗口：libvlc_media_player_play 返回失败");
                return;
            }

            _vlc.Volume = (int)VolumeBar.Value;
            _vlc.Rate = (float)_rate;

            SetStatus(string.Empty);
            PlayPauseIcon.Data = (Geometry)FindResource("IconPause");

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

            if (len <= 0 && state >= 0 && state != 3)
            {
                // 还没拿到时长：如实反映 libvlc 的状态，别让人以为窗口卡死了。
                if (state == 7)
                    SetStatus("libvlc 报错：这个文件解不开（或直链已失效）");
                else if (state == 1)
                    SetStatus("正在打开…");
                else if (state == 2)
                    SetStatus("缓冲中…");
                else if (state == 0 || state == 5)
                {
                    double waited = (DateTime.UtcNow - _openedAtUtc).TotalSeconds;
                    SetStatus(waited > 20
                        ? "等了 " + (int)waited + " 秒还没起来（点「用 VLC 打开」可先用外部播放器看）"
                        : "正在打开…");
                }
            }

            if (len > 0)
            {
                if (!_draggingSeek)
                {
                    SeekBar.Maximum = len;
                    SeekBar.Value = pos < 0 ? 0 : (pos > len ? len : pos);
                }
                TimeText.Text = Fmt(pos) + " / " + Fmt(len);
                if (StatusBar.Visibility == Visibility.Visible && _vlc.IsPlaying)
                    SetStatus(string.Empty);
            }
            else
            {
                TimeText.Text = "缓冲中…";
            }

            PlayPauseIcon.Data = (Geometry)FindResource(_vlc.IsPlaying ? "IconPause" : "IconPlay");
        }

        private void SetStatus(string text)
        {
            StatusText.Text = text ?? string.Empty;
            StatusBar.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void WriteLog(string message)
        {
            if (_log == null || string.IsNullOrEmpty(message))
                return;
            try { _log(message); } catch { }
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

        // ------------------------------------------------------------ 控制

        private void OnPlayPauseClick(object sender, RoutedEventArgs e)
        {
            if (_vlc == null)
                return;

            bool playing = _vlc.IsPlaying;
            _vlc.SetPaused(playing);
            PlayPauseIcon.Data = (Geometry)FindResource(playing ? "IconPlay" : "IconPause");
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

        private void OnSnapshotClick(object sender, RoutedEventArgs e)
        {
            if (_vlc == null)
                return;

            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "鸽子下载截图");
                Directory.CreateDirectory(dir);

                string name = Path.GetFileNameWithoutExtension(_title);
                if (string.IsNullOrEmpty(name))
                    name = "frame";
                foreach (char bad in Path.GetInvalidFileNameChars())
                    name = name.Replace(bad, '_');

                string file = Path.Combine(dir,
                    name + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png");

                if (_vlc.TakeSnapshot(file))
                    SetStatus("截图已保存：" + file);
                else
                    SetStatus("截图失败（画面可能还没出来）");
            }
            catch (Exception ex)
            {
                SetStatus("截图失败：" + ex.Message);
            }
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
                RootBorder.BorderThickness = new Thickness(0);
                WindowState = WindowState.Maximized;
                FullScreenBtn.Content = "退出全屏";
            }
            else
            {
                CaptionBar.Visibility = Visibility.Visible;
                ControlBar.Visibility = Visibility.Visible;
                RootBorder.BorderThickness = new Thickness(1);
                WindowState = _stateBeforeFullScreen;
                FullScreenBtn.Content = "全屏";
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

            if (e.Key == Key.Space && _vlc != null)
            {
                bool playing = _vlc.IsPlaying;
                _vlc.SetPaused(playing);
                PlayPauseIcon.Data = (Geometry)FindResource(playing ? "IconPlay" : "IconPause");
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

        /// <summary>兜底：画面出不来时，用外部 VLC 播放同一个源（代理 URL 或文件路径）。</summary>
        private void OnOpenExternalClick(object sender, RoutedEventArgs e)
        {
            bool ok = _target.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? ShellLaunch.OpenUrlInPlayer(_target)
                : ShellLaunch.OpenFile(_target);

            SetStatus(ok ? "已用外部 VLC 打开同一份数据" : "外部播放器启动失败");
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
            if (MaxBtn == null)
                return;

            var icon = MaxBtn.Content as System.Windows.Shapes.Path;
            if (icon == null)
                return;

            icon.Data = (Geometry)FindResource(
                WindowState == WindowState.Maximized ? "IconRestore" : "IconMaximize");
        }

    }
}
