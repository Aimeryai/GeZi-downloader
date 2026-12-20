// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Text.RegularExpressions;

namespace GeZi.Core.Support
{
    /// <summary>运行日志脱敏 —— 把凭证类字符串从日志里抹掉再落盘。</summary>
    public static class LogRedactor
    {
        /// <summary>打码后的占位符。</summary>
        public const string Mask = "***";

        /// <summary>短于这个长度的值不打码（本来就不是凭证，打码反而丢信息）。</summary>
        private const int MinSecretLength = 8;

        // ---- 查询串里的签名类参数：name=value（名字后面必须紧跟 = ） ----
        private static readonly Regex QuerySecret = new Regex(
            @"(?<![A-Za-z0-9])" +
            @"(?<name>Signature|sign|st|auth_key|authkey|token|access_token|refresh_token|" +
            @"pan_token|__puus|__pus|ckey|expires_key)[=:](?<value>[^&\s""'<>]{4,})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ---- 单字母参数 e：只在查询串语境里算参数（前面必须是 ? 或 &） ----
        // 🚨 2026-11-22 修的真 bug：原来把裸 `e` 混在上面的名字表里，于是
        private static readonly Regex QueryExpirySecret = new Regex(
            @"(?<=[?&])e=(?<value>[^&\s""'<>]{4,})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ---- 请求头 / Cookie 串：Key: value 或 Key=value ----
        private static readonly Regex HeaderSecret = new Regex(
            @"(?<![A-Za-z0-9])(?<name>Authorization|Cookie|Set-Cookie|Bearer)\s*[:=]\s*(?<value>[^\r\n，。]{8,})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ---- 明显是令牌的独立串（很长且像 base64/jwt） ----
        private static readonly Regex JwtSecret = new Regex(
            @"\beyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{4,}",
            RegexOptions.Compiled);

        /// <summary>脱敏一条日志。null / 空串原样返回。</summary>
        public static string Redact(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string s = text;

            s = QuerySecret.Replace(s, m =>
            {
                string v = m.Groups["value"].Value;
                return m.Groups["name"].Value + "=" + MaskValue(v);
            });

            s = QueryExpirySecret.Replace(s, m => "e=" + MaskValue(m.Groups["value"].Value));

            s = HeaderSecret.Replace(s, m =>
            {
                return m.Groups["name"].Value + "=" + Mask;
            });

            s = JwtSecret.Replace(s, Mask);

            return s;
        }

        /// <summary>保留前 4 位便于分辨是同一个令牌，其余打码。</summary>
        private static string MaskValue(string v)
        {
            if (string.IsNullOrEmpty(v)) return v;

            // ⚠️ 为什么不能只看 StartsWith("***")：打好码之后形如 `abcd***`，
            if (v.IndexOf(Mask, StringComparison.Ordinal) >= 0) return v;

            if (v.Length < MinSecretLength) return Mask;
            return v.Substring(0, 4) + Mask;
        }
    }
}
