// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Text.RegularExpressions;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;

namespace GeZi.Providers.Shared
{
    /// <summary>多网盘分享链接识别器。 职责只有一件事：**从一段粘贴进来的文本里判断是哪个网盘、分享 ID 是什么、提取码是什么**。</summary>
    public static class PanUrlParser
    {
        // ---- 各网盘的域名特征 ----
        // 用 host 判断而不是整串包含，避免 "quark.cn.evil.com" 这类伪装被误判。
        private static readonly Regex QuarkHost =
            new Regex(@"^(?:[\w-]+\.)*quark\.cn$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex UcHost =
            new Regex(@"^(?:[\w-]+\.)*uc\.cn$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AliyunHost =
            new Regex(@"^(?:[\w-]+\.)*(?:aliyundrive\.com|alipan\.com)$",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex XunleiHost =
            new Regex(@"^(?:[\w-]+\.)*xunlei\.com$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ---- 分享 ID ----
        // 夸克/UC/阿里/迅雷都是 /s/{id}；id 允许字母数字下划线与短横。
        private static readonly Regex ShareId =
            new Regex(@"/s/([A-Za-z0-9_-]{4,64})", RegexOptions.Compiled);

        // 子目录 fid：/s/{id}/{fid}，fid 通常是 32 位十六进制（夸克/UC）
        private static readonly Regex StartFid =
            new Regex(@"/s/[A-Za-z0-9_-]{4,64}/([A-Za-z0-9]{16,64})", RegexOptions.Compiled);

        // ---- 提取码 ----
        // 链接里的 ?pwd=xxxx
        private static readonly Regex PasscodeQuery =
            new Regex(@"[?&](?:pwd|password|passcode|code)=([A-Za-z0-9]{1,16})",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // ⚠️ 负向后顾不能省：分享 ID 本身可能叫 pwd1234，
        private static readonly Regex PasscodeCn = new Regex(
            @"(?<![/A-Za-z0-9])(?:提取码|提取碼|密码|密碼|访问码|訪問碼|分享码|口令)\s*[=:：]?\s*([A-Za-z0-9]{1,16})",
            RegexOptions.Compiled);

        /// <summary>解析一段文本。识别不出网盘或分享 ID 时返回 null（调用方给"无法识别"提示）。</summary>
        public static PanShareRef Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            string url = ExtractFirstUrl(text);
            if (string.IsNullOrEmpty(url))
                return null;

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return null;

            PanKind? kind = DetectKind(uri.Host);
            if (kind == null)
                return null;

            var m = ShareId.Match(uri.AbsoluteUri);
            if (!m.Success)
                return null;

            var result = new PanShareRef
            {
                Kind = kind.Value,
                ShareId = m.Groups[1].Value,
                RawUrl = text,
            };

            // 子目录 fid（只有夸克/UC 用得上；其它网盘忽略）
            var fm = StartFid.Match(uri.AbsoluteUri);
            if (fm.Success)
                result.StartFid = fm.Groups[1].Value;

            // 提取码：先看查询参数，再看整段文案
            var pm = PasscodeQuery.Match(uri.Query);
            if (pm.Success)
            {
                result.Passcode = pm.Groups[1].Value;
            }
            else
            {
                var cn = PasscodeCn.Match(text);
                if (cn.Success)
                    result.Passcode = cn.Groups[1].Value;
            }

            return result;
        }

        /// <summary>按域名判断网盘类型；不认识返回 null。</summary>
        public static PanKind? DetectKind(string host)
        {
            if (string.IsNullOrEmpty(host))
                return null;

            if (QuarkHost.IsMatch(host)) return PanKind.Quark;
            if (UcHost.IsMatch(host)) return PanKind.Uc;
            if (AliyunHost.IsMatch(host)) return PanKind.Aliyun;
            if (XunleiHost.IsMatch(host)) return PanKind.Xunlei;
            return null;
        }

        /// <summary>从任意文本里抠出第一个 http(s) 链接。</summary>
        private static string ExtractFirstUrl(string text)
        {
            var m = Regex.Match(text, @"https?://[^\s""'<>，。；、）】]+", RegexOptions.IgnoreCase);
            if (m.Success)
                return m.Value.TrimEnd('.', ',', ';', ')', ']', '}');

            // 没有协议头时，按域名特征补一个（用户常直接粘 "pan.quark.cn/s/xxx"）
            var bare = Regex.Match(text,
                @"(?:[\w-]+\.)*(?:quark\.cn|uc\.cn|aliyundrive\.com|alipan\.com|xunlei\.com)/[^\s""'<>，。；、）】]+",
                RegexOptions.IgnoreCase);
            if (bare.Success)
                return "https://" + bare.Value.TrimEnd('.', ',', ';', ')', ']', '}');

            return null;
        }

        /// <summary>网盘展示名。</summary>
        public static string DisplayNameOf(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark: return "夸克网盘";
                case PanKind.Uc: return "UC网盘";
                case PanKind.Aliyun: return "阿里云盘";
                case PanKind.Xunlei: return "迅雷云盘";
                default: return kind.ToString();
            }
        }
    }
}