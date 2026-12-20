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

using GeZi.Core.Api;

namespace GeZi.Core.Support
{
    /// <summary>
    /// 降速时该做什么动作（2026-11-22，用户原话「不同的网盘有不同策略」）。
    /// </summary>
    public enum SlowHealAction
    {
        /// <summary>
        /// 不换链：本网盘的限速来自**单台 CDN 主机**或**单 IP 总带宽**，
        /// 换一条链只是换签名，服务端配额一分不多 —— 换了纯属空转。
        /// </summary>
        None = 0,

        /// <summary>
        /// 热切换直链 + 让活跃分片重连：本网盘的多条直链可能落在**不同节点**，
        /// 换一条确实有机会换到给得多的那台。
        /// </summary>
        HotSwitchLink = 1,
    }

    /// <summary>
    /// 各网盘的「降速自愈」策略表。
    ///
    /// <para>
    /// 🚨 2026-11-22 第二轮（用户实测纠正）：
    /// 上一版是按「换链能不能换到不同节点」分流的 —— 夸克三条直链同一主机，判成「不换链」。
    /// 但实测证明真正起作用的是**换链之后连接有没有跟着重建**：
    /// 换链只改「下一次请求用哪个地址」，512 路在飞连接全挂旧地址，
    /// 分片 1.45 MB、每路 9.2 KB/s，要 170 秒才轮到新请求 —— 等于没换。
    /// 而原来的「重建 service」能把 512 条连接全部换新，速度确实回到 20 兆以上。
    /// ⇒ 所以四家**统一启用换链**，差别只落在「换完怎么重建连接」上（见调用方）：
    /// 分片多的分批重建，分片少的一次断完。链池与取链频率的逻辑一行不动。
    /// </para>
    /// <para>
    /// 阈值仍按网盘分开（<see cref="FloorBpsFor"/>）：迅雷峰值实测只有 0.6~1.5 MB/s，
    /// 拿 5 MB/s 当「掉速线」它永远触发不了；阿里单 IP 2.5 MB/s 硬限同理。
    /// </para>
    /// </summary>
    public static class PanHealPolicy
    {
        /// <summary>
        /// 这个网盘掉速时该做什么。
        /// </summary>
        /// <summary>
        /// 这个网盘掉速时该做什么（带用户开关）。
        /// <para>
        /// 🚨 2026-12-13：用户关掉「链接池换链加速下载」时，降速自愈也必须一起停 ——
        /// 否则关了开关照样因为速度低换链，与用户看到的界面语义不符。
        /// 关掉后只保留「直链失效才换链」这一条路（那条在 FusionDownloader 的失败分类里，
        /// 与这里无关）。
        /// </para>
        /// </summary>
        public static SlowHealAction ActionFor(int panKind, bool speedHealEnabled)
        {
            return speedHealEnabled ? ActionFor(panKind) : SlowHealAction.None;
        }

        public static SlowHealAction ActionFor(int panKind)
        {
            // 2026-11-22 二轮：四家统一换链。None 留按网盘关（现无人走）；轮换有效，换完须连接跟上。
            return SlowHealAction.HotSwitchLink;
        }

        /// <summary>
        /// 这个网盘「真的掉速了」的绝对下限（字节/秒）。
        ///
        /// <para>
        /// 依据是各家实测上限，不是拍脑袋：夸克能到 30 MB/s、UC 单 IP 7~8、
        /// 阿里 2.5 硬限、迅雷 16 路 0.6~1.5。阈值必须落在各家自己的量级里，
        /// 否则要么永远触发不了（迅雷用 5 MB/s 就是），要么正常波动就被判掉速。
        /// </para>
        /// </summary>
        public static double FloorBpsFor(int panKind)
        {
            switch (panKind)
            {
                case (int)PanKind.Xunlei: return 512 * 1024;      // 0.5 MB/s
                case (int)PanKind.Aliyun: return 1024 * 1024;     // 1 MB/s
                case (int)PanKind.Uc: return 2 * 1024 * 1024;     // 2 MB/s
                case (int)PanKind.C139: return 2 * 1024 * 1024;   // 2 MB/s（OBS 预签名，未见硬限）
                case (int)PanKind.Ctfile: return 256 * 1024;      // 0.25 MB/s（免费档服务端限速）
                case (int)PanKind.Tianyi: return 1024 * 1024;     // 1 MB/s（按账号等级）
                case (int)PanKind.PikPak: return 1024 * 1024;     // 1 MB/s（非会员限速+境外链路）
                default: return 5 * 1024 * 1024;                  // 夸克 5 MB/s
            }
        }

        /// <summary>日志用：为什么这家不做换链（说明给用户看，避免以为程序卡了）。</summary>
        public static string ReasonFor(int panKind)
        {
            switch (panKind)
            {
                case (int)PanKind.Uc:
                    return "UC 单 IP 总带宽 7~8 MB/s";
                case (int)PanKind.Aliyun:
                    return "阿里单 IP 约 2.5 MB/s 硬限速";
                case (int)PanKind.Xunlei:
                    return "迅雷并发封 16，超了会大面积 503";
                case (int)PanKind.C139:
                    return "移动 139 为 OBS 预签名直链，未见单 IP 硬限速";
                case (int)PanKind.Ctfile:
                    return "城通免费档服务端限速，加连接无效";
                case (int)PanKind.Tianyi:
                    return "天翼签名 CDN，限速随账号等级";
                case (int)PanKind.PikPak:
                    return "PikPak 非会员限速且境外链路延迟高";
                default:
                    return "夸克按连接限速，加连接线性有效";
            }
        }
    }
}
