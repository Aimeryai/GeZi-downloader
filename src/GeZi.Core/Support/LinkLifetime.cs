// GeZi —— 多网盘下载器 (Multi-cloud downloader)

namespace GeZi.Core.Support
{
    /// <summary>直链寿命的唯一来源。 🚨 2026-10-30 建立：以前「缓存多久」和「自愈时一次刷新能撑多久」是两处独立硬编码 （`LinkCache` 600 秒 / 融合引擎 300 秒），而且缓存比服务端有效期还长 —— 等…</summary>
    public static class LinkLifetime
    {
        /// <summary>服务端直链有效期（秒）。</summary>
        public const int ServerSeconds = 300;

        /// <summary>自愈估算时，一次刷新实际「可用」的比例。</summary>
        public const double UsableRatio = 0.75;

        /// <summary>本地缓存可用时长（秒）。</summary>
        public const int CacheSeconds = 240;
    }
}
