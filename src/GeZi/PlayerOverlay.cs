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
    /// 画面上的反馈层：点画面切换播放/暂停时的一次性图标、长按倍速时**常驻**的「2x」、
    /// 长按快退时一次性的「««」。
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
    /// 🚨 两种形态：<see cref="Flash"/> 是画面中央的播放/暂停图标（**没有圆底**，
    /// 靠投影在浅色画面上立住）；<see cref="FlashText"/> / <see cref="HoldText"/>
    /// 是画面顶部的纯文字（「2x」「««」）。几何一律取仓库的 <c>Icons.xaml</c>
    /// （Lucide 官方形状），**不要在这里手搓路径**。
    /// </para>
    /// </summary>
    internal sealed class PlayerOverlay : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;

        // 资源里找不到时的兜底：同样是 Lucide 官方几何（play / pause），不是随手画的。
        private const string FallbackPlay = "M5,3 L19,12 L5,21 Z";
        private const string FallbackPause = "M6,4 H10 V20 H6 Z M14,4 H18 V20 H14 Z";

        private const double IconSize = 126;
        private const double IconGlyph = 52;

        /// <summary>文字形态的窗口尺寸（DIP）。调用方按它算居中位置。</summary>
        private const double TextWidth = 240;
        private const double TextHeight = 56;

        private const double TextFontSize = 22;

        public static double TextModeWidth { get { return TextWidth; } }
        public static double TextModeHeight { get { return TextHeight; } }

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

            _icon = new Path
            {
                Fill = Brushes.White,
                Stretch = Stretch.Uniform,
                Width = IconGlyph,
                Height = IconGlyph,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Data = Resolve("IconPlay", FallbackPlay),
                // 没有圆底之后，浅色画面上白色图标会糊掉：一圈柔和投影把它托起来。
                Effect = new DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 12,
                    ShadowDepth = 0,
                    Opacity = 0.85
                }
            };

            _label = new TextBlock
            {
                FontSize = TextFontSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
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
                Children = { _icon, _label }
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
        /// 在画面中央淡入淡出一次播放/暂停图标。坐标是**屏幕 DIP 的中心点**
        /// （调用方已按 DPI 换算好）—— 传中心而不是左上角，切换形态时不会算错位置。
        /// </summary>
        public void Flash(bool playing, double centerX, double centerY)
        {
            UseIconMode();

            _label.Visibility = Visibility.Collapsed;
            _icon.Visibility = Visibility.Visible;
            _icon.Data = Resolve(playing ? "IconPauseFilled" : "IconPlay",
                                 playing ? FallbackPause : FallbackPlay);

            FadeInOut(centerX - IconSize / 2, centerY - IconSize / 2);
        }

        /// <summary>画面顶部淡入淡出一次文字（长按快退的「««」）。坐标是中心点。</summary>
        public void FlashText(string label, double centerX, double centerY)
        {
            PrepareText(label);
            FadeInOut(centerX - TextWidth / 2, centerY - TextHeight / 2);
        }

        /// <summary>
        /// 画面顶部**常驻**显示一段文字（按住右键的 2 倍速）。
        /// 淡入后一直停在那儿，直到 <see cref="HideText"/>。
        /// </summary>
        public void HoldText(string label, double centerX, double centerY)
        {
            PrepareText(label);

            _token++;
            Left = centerX - TextWidth / 2;
            Top = centerY - TextHeight / 2;

            if (!IsVisible)
                Show();

            try
            {
                BeginAnimation(OpacityProperty, null);
                Opacity = 0;
                BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0, 0.92, TimeSpan.FromMilliseconds(150)));
            }
            catch
            {
                // 动画起不来就直接显示：宁可没有淡入，也不能没有反馈。
                Opacity = 0.92;
            }
        }

        /// <summary>把常驻文字收掉（松开方向键、失焦、或开始新的提示）。</summary>
        public void HideText()
        {
            _token++;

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
        }

        private void PrepareText(string label)
        {
            Width = TextWidth;
            Height = TextHeight;

            _icon.Visibility = Visibility.Collapsed;
            _label.Text = label ?? string.Empty;
            _label.Visibility = Visibility.Visible;
        }

        private void UseIconMode()
        {
            Width = IconSize;
            Height = IconSize;
        }

        private void FadeInOut(double left, double top)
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

        /// <summary>图标几何一律取 Icons.xaml（Lucide 官方形状）；取不到才用同源的兜底常量。</summary>
        private static Geometry Resolve(string key, string fallback)
        {
            try
            {
                Application app = Application.Current;
                if (app != null)
                {
                    Geometry g = app.TryFindResource(key) as Geometry;
                    if (g != null)
                        return g;
                }
            }
            catch
            {
                // 资源字典没加载完：走兜底。
            }

            return Geometry.Parse(fallback);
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
