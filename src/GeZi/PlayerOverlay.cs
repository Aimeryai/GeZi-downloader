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
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace GeZi
{
    /// <summary>
    /// 点画面切换播放/暂停时「淡一下」的图标，以及长按倍速/快退时的一段文字。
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
    /// <para>
    /// 🚨 两种形态：<see cref="Flash"/> 是画面中央的播放/暂停图标（带一层半透明黑圆底，
    /// 否则浅色画面里白图标看不清）；<see cref="FlashText"/> 是画面**顶部**的纯文字
    /// （「2x」「««」），**不要圆底** —— 用户明确说那个圆太大、太抢眼。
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

        private const double IconSize = 126;

        /// <summary>文字形态的窗口尺寸（DIP）。调用方要按它算居中位置。</summary>
        private const double TextWidth = 240;
        private const double TextHeight = 56;

        private const double TextFontSize = 22;

        public static double TextModeWidth { get { return TextWidth; } }
        public static double TextModeHeight { get { return TextHeight; } }

        private readonly Ellipse _backdrop;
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
            Width = IconSize;
            Height = IconSize;

            _backdrop = new Ellipse
            {
                Fill = new SolidColorBrush(Color.FromArgb(0x7A, 0, 0, 0))
            };

            _icon = new Path
            {
                Fill = Brushes.White,
                Stretch = Stretch.Uniform,
                Width = IconSize * 0.40,
                Height = IconSize * 0.40,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Data = Geometry.Parse(PlayGeometry)
            };

            _label = new TextBlock
            {
                FontSize = TextFontSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                // 没有圆底之后，浅色画面里白字会糊掉，加一层柔和阴影把它「托」起来。
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 10,
                    ShadowDepth = 0,
                    Opacity = 0.75
                }
            };

            Content = new Grid
            {
                Background = Brushes.Transparent,
                Children = { _backdrop, _icon, _label }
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
        /// 在指定位置淡入淡出一次播放/暂停图标。坐标是**屏幕 DIP**（调用方已按 DPI 换算好），
        /// 指的是窗口左上角。
        /// </summary>
        public void Flash(bool playing, double left, double top)
        {
            UseIconMode();
            _label.Visibility = Visibility.Collapsed;
            _icon.Visibility = Visibility.Visible;
            _icon.Data = Geometry.Parse(playing ? PauseGeometry : PlayGeometry);
            Play(left, top);
        }

        /// <summary>
        /// 淡入淡出一段纯文字（长按倍速的「2x」、长按快退的「««」）：没有圆底，
        /// 字号也小得多。坐标同样是**屏幕 DIP**、窗口左上角。
        /// </summary>
        public void FlashText(string label, double left, double top)
        {
            Width = TextWidth;
            Height = TextHeight;

            _backdrop.Visibility = Visibility.Collapsed;
            _icon.Visibility = Visibility.Collapsed;
            _label.Text = label ?? string.Empty;
            _label.Visibility = Visibility.Visible;

            Play(left, top);
        }

        private void UseIconMode()
        {
            Width = IconSize;
            Height = IconSize;
            _backdrop.Visibility = Visibility.Visible;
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
