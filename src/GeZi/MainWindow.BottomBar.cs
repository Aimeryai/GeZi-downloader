// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Linq;
using System.Windows.Controls;
using GeZi.DownloadEngine;

namespace GeZi
{
    public partial class MainWindow
    {
        /// <summary>刷新底部仪表扁条：总速度、总进度（波浪条）、速度折线。</summary>
        private void UpdateBottomBar()
        {
            try
            {
                var active = _tasks.Where(t => t != null
                    && (t.State == JobState.Downloading
                        || t.State == JobState.Queued
                        || t.State == JobState.Paused)).ToList();

                double speed = active.Where(t => string.IsNullOrEmpty(t.Phase))
                                     .Sum(t => t.DisplaySpeed);
                if (speed < 0 || double.IsNaN(speed) || double.IsInfinity(speed)) speed = 0;

                long done = 0;
                long total = 0;
                for (int i = 0; i < active.Count; i++)
                {
                    done += active[i].Done;
                    total += active[i].Total;
                }
                if (done < 0) done = 0;
                if (total < 0) total = 0;

                string speedText = Util.FormatSize((long)speed) + "/s";
                SetBottomText(BottomTotalSpeedText, speedText);

                double ratio = total > 0 ? Math.Min(100.0, done * 100.0 / total) : 0;
                if (BottomTotalProgress != null)
                    BottomTotalProgress.Value = ratio;

                string percentText = total > 0
                    ? (Math.Floor(done * 1000.0 / total) / 10.0).ToString("F1") + "%"
                    : "0.0%";
                SetBottomText(BottomTotalPercentText, percentText);

                string bytesText = total > 0
                    ? Util.FormatSize(done) + " / " + Util.FormatSize(total)
                    : "—";
                SetBottomText(BottomTotalBytesText, bytesText);

                string tasksText = active.Count > 0 ? "正在下载 " + active.Count + " 个任务" : "空闲";
                SetBottomText(BottomTotalTasksText, tasksText);

                // 2026-12-26（用户：「原本我记得我有个速度折现统计图怎么没了」）：恢复最近 60 秒速度折线。
                if (BottomSpeedChart != null)
                {
                    BottomSpeedChart.PushSample(speed);
                    SetBottomText(BottomSpeedPeakText,
                        "峰值 " + Util.FormatSize((long)BottomSpeedChart.Peak) + "/s");
                }

                if (BottomStatusDot != null)
                {
                    var dotBrush = TryFindResource(active.Count > 0 ? "SuccessBrush" : "TextTertiaryBrush") as System.Windows.Media.Brush;
                    if (dotBrush != null) BottomStatusDot.Fill = dotBrush;
                }
            }
            catch
            {
                // 仪表栏只是展示，失败不能影响下载与主流程
            }
        }

        private static void SetBottomText(TextBlock block, string text)
        {
            if (block == null) return;
            if (string.Equals(block.Text, text, StringComparison.Ordinal)) return;
            block.Text = text;
        }
    }
}
