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
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace GeZi
{
    /// <summary>
    /// 点画面切换播放/暂停时，在画面中央「淡一下」的图标。
    ///
    /// <para>
    /// 为什么必须是独立窗口：画面宿主是 <c>WindowsFormsHost</c>，它用的是 airspace
    /// （原生子窗口），WPF 里再高的层级也压不到它上面 —— 在主窗口里放一个淡的
    /// <c>Path</c> 是**看不见的**。只能开一个无边框透明顶层窗口浮在上面。
    /// </para>
    /// <para>
    /// ⚠️ 必须设 <c>WS_EX_TRANSPARENT</c> 让鼠标穿透，否则它会吃掉画面中央的点击
    /// （表现是「连点两下只有一下管用」）；<c>WS_EX_NOACTIVATE</c> 保证它不抢焦点
    /// （不然空格/方向键这些快捷键就断了）。
    /// </para>
    /// </summary>
    internal sealed class PlayerOverlay : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        private const string PlayGeometry = "M6,4 L19,12 L6,20 Z";
        private const string PauseGeometry = "M7,4.5 H10.5 V19.5 H7 Z M14,4.5 H17.5 V19.5 H14 Z";

        private const double Size = 126;

        private readonly Path _icon;
        private readonly TextBlock _label;
        private int _token;

        public PlayerOverlay()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = Size;
            Height = Size;

            _icon = new Path
            {
                Fill = Brushes.White,
                Stretch = Stretch.Uniform,
                Width = Size * 0.40,
                Height = Size * 0.40,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Data = Geometry.Parse(PlayGeometry)
            };

            _label = new TextBlock
            {
                FontSize = 38,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };

            Content = new Grid
            {
                Background = Brushes.Transparent,
                Children =
                {
                    new Ellipse
                    {
                        Fill = new SolidColorBrush(Color.FromArgb(0x7A, 0, 0, 0))
                    },
                    _icon,
                    _label
                }
            };
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero)
                    return;

                long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                SetWindowLongPtr(hwnd, GWL_EXSTYLE,
                    new IntPtr(style | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW));
            }
            catch
            {
                // 拿不到扩展样式就只是「可能有 0.7 秒吃掉一次点击」，不影响播放。
            }
        }

        /// <summary>
        /// 在指定位置淡入淡出一次。坐标是**屏幕 DIP**（调用方已按 DPI 换算好）。
        /// </summary>
        public void Flash(bool playing, double left, double top)
        {
            _label.Visibility = Visibility.Collapsed;
            _icon.Visibility = Visibility.Visible;
            _icon.Data = Geometry.Parse(playing ? PauseGeometry : PlayGeometry);
            Play(left, top);
        }

        /// <summary>显示一段文字（左右长按倍速时的「2x」）。</summary>
        public void FlashLabel(string label, double left, double top)
        {
            _icon.Visibility = Visibility.Collapsed;
            _label.Text = label ?? string.Empty;
            _label.Visibility = Visibility.Visible;
            Play(left, top);
        }

        private void Play(double left, double top)
        {
            _token++;
            int token = _token;

            Left = left;
            Top = top;

            if (!IsVisible)
                Show();

            try
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 0;

                var anim = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromMilliseconds(760),
                    FillBehavior = FillBehavior.Stop
                };
                anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(0.0)));
                anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.85, KeyTime.FromPercent(0.18)));
                anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.85, KeyTime.FromPercent(0.62)));
                anim.KeyFrames.Add(new LinearDoubleKeyFrame(0.0, KeyTime.FromPercent(1.0)));
                anim.Completed += (s, e) =>
                {
                    if (token != _token)
                        return;
                    try
                    {
                        BeginAnimation(OpacityProperty, null);
                        Opacity = 0;
                        Hide();
                    }
                    catch
                    {
                        // 关窗过程中 Hide 会抛，忽略。
                    }
                };

                BeginAnimation(OpacityProperty, anim);
            }
            catch
            {
                // 动画起不来时图标仍是透明的，等于没有 —— 不能让它把播放搞挂。
            }
        }

        /// <summary>窗口要关的时候把它一起收掉，否则会在桌面上留一个孤儿小窗。</summary>
        public void Shutdown()
        {
            try
            {
                _token++;
                BeginAnimation(OpacityProperty, null);
                Hide();
                Close();
            }
            catch
            {
                // 已经关了。
            }
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    }
}
