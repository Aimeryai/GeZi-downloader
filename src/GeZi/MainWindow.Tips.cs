// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace GeZi
{
    /// <summary>左下角「小贴士」：一行短提示，定时轮换，可一次性关闭。</summary>
    public partial class MainWindow
    {
        /// <summary>提示内容。每条都必须是**本软件真实支持**的操作，不能写没有的功能。</summary>
        private static readonly string[] Tips =
        {
            "提取码左边有「识别二维码」，可把分享二维码图片转成链接",
            "按住 Shift 可多选文件",
            "文件上点右键可免转下载（夸克 / UC / 移动 / 城通）",
            "「获取直链」可导出 aria2c / curl 命令，交给别的下载器",
            "设置页「播放器」检测到 VLC 后，就能边下边看",
            "机械盘上下载时，并发会自动降到推荐值",
            "开启「链接池」可对大文件预取多条直链、分摊连接",
            "收藏的链接下次点一下就能重新解析",
            "「最小化到托盘」后下载不会中断",
            "八家网盘的并发数可以分别设置",
            "开启严格校验后，下载完成会做全量哈希比对",
            "直链失效时会自动换链，不用手动重试",
            "线程并非越多越好，适合的才是最好的",
        };

        private DispatcherTimer _tipTimer;
        private int _tipIndex = -1;

        /// <summary>初始化左下角小贴士（在窗口构造、配置加载之后调用）。</summary>
        private void InitTips()
        {
            if (TipHost == null || TipText == null) return;

            if (Tips.Length > 0)
            {
                _tipIndex = new Random().Next(Tips.Length);
                TipText.Text = Tips[_tipIndex];
                UpdateTipDots();
            }

            // 右下角箭头：立刻换下一条，并把 45 秒的自动轮换重新起算
            // （否则刚点完就又被定时器抢着换一次）。
            if (TipNextBtn != null)
            {
                TipNextBtn.Click += (s, e) =>
                {
                    ShowNextTip();
                    if (_tipTimer != null)
                    {
                        _tipTimer.Stop();
                        _tipTimer.Start();
                    }
                };
            }

            // 用户正在读的时候不要换走：鼠标在上面就暂停轮换。
            TipHost.MouseEnter += (s, e) => { if (_tipTimer != null) _tipTimer.Stop(); };
            TipHost.MouseLeave += (s, e) => { if (_tipTimer != null) _tipTimer.Start(); };

            // 2026-12-06（用户要求）：轮换间隔 45 秒 → 12 秒。
            // 13 条内容 × 12 秒 = 两分半多走完一轮，既能读到，也不至于等太久。
            _tipTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
            _tipTimer.Tick += (s, e) => ShowNextTip();
            _tipTimer.Start();
        }

        /// <summary>换下一条：旧文字淡出上移 → 新文字淡入下滑（大厂轮播的轻量切换，不触发布局）。</summary>
        private void ShowNextTip()
        {
            if (TipText == null || Tips.Length == 0) return;

            _tipIndex = (_tipIndex + 1) % Tips.Length;
            string next = Tips[_tipIndex];

            if (UiMotion.Enabled)
            {
                try
                {
                    var shift = TipText.RenderTransform as TranslateTransform;
                    if (shift == null)
                    {
                        shift = new TranslateTransform(0, 0);
                        TipText.RenderTransform = shift;
                    }
                    var outFade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(90));
                    outFade.Completed += (s, e) =>
                    {
                        try
                        {
                            TipText.Text = next;
                            TipText.Opacity = 0;
                            shift.Y = 4;
                            var inFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
                            {
                                EasingFunction = UiMotion.EaseOut,
                            };
                            var inMove = new DoubleAnimation(4, 0, TimeSpan.FromMilliseconds(200))
                            {
                                EasingFunction = UiMotion.EaseOut,
                            };
                            TipText.BeginAnimation(OpacityProperty, inFade);
                            shift.BeginAnimation(TranslateTransform.YProperty, inMove);
                        }
                        catch
                        {
                            // 切换动画失败时文字已换成下一条，不影响阅读
                        }
                    };
                    TipText.BeginAnimation(OpacityProperty, outFade);
                    UpdateTipDots();
                    return;
                }
                catch
                {
                    // 走下面的无动画兜底
                }
            }

            TipText.Text = next;
            TipText.BeginAnimation(OpacityProperty, null);
            TipText.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            UpdateTipDots();
        }

        /// <summary>刷新进度指示：「3 / 13」数字，切换时上滑淡出 → 更新 → 下滑淡入。</summary>
        private void UpdateTipDots()
        {
            if (TipDots == null) return;
            string next = (_tipIndex + 1) + " / " + Tips.Length;
            if (TipDots.Text == next) return;
            if (!UiMotion.Enabled)
            {
                TipDots.Text = next;
                return;
            }
            try
            {
                var shift = TipDots.RenderTransform as TranslateTransform;
                if (shift == null)
                {
                    shift = new TranslateTransform(0, 0);
                    TipDots.RenderTransform = shift;
                }
                var outFade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(80));
                outFade.Completed += (s, e) =>
                {
                    try
                    {
                        TipDots.Text = next;
                        TipDots.Opacity = 0;
                        shift.Y = 4;
                        var inFade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
                        {
                            EasingFunction = UiMotion.EaseOut,
                        };
                        var inMove = new DoubleAnimation(4, 0, TimeSpan.FromMilliseconds(180))
                        {
                            EasingFunction = UiMotion.EaseOut,
                        };
                        TipDots.BeginAnimation(OpacityProperty, inFade);
                        shift.BeginAnimation(TranslateTransform.YProperty, inMove);
                    }
                    catch
                    {
                        // 动画失败时数字已更新，不影响阅读
                    }
                };
                TipDots.BeginAnimation(OpacityProperty, outFade);
            }
            catch
            {
                TipDots.Text = next;
            }
        }
    }
}
