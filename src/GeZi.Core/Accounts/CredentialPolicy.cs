// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using System;
using GeZi.Core.Api;
using GeZi.Core.Support;

namespace GeZi.Core.Accounts
{
    /// <summary>
    /// 凭证的语义类型。旧代码把三种语义塞进同一个 <c>Cookie</c> 字段，
    /// 于是每条路径都要写 <c>if (阿里 || 迅雷)</c> —— 这个枚举就是把那些特判收口。
    /// </summary>
    public enum CredentialKind
    {
        /// <summary>Cookie 串（夸克 / UC）。</summary>
        Cookie = 0,

        /// <summary>可续期的 OAuth 令牌（阿里 rt / 迅雷 xlrt）。</summary>
        OAuthToken = 1,

        /// <summary>打包串（迅雷 xlrec：at|rt|sub|dev|cap）。</summary>
        OpaqueBundle = 2,
    }

    /// <summary>
    /// 一家网盘的凭证策略：只回答「这是谁」「过期没有」两个问题，不碰网络。
    /// <para>
    /// 续期本身（阿里要开 WebView2、迅雷要换 refresh_token）仍留在宿主层 ——
    /// 那是 UI 编排，不是账号身份。
    /// </para>
    /// </summary>
    public interface ICredentialPolicy
    {
        PanKind Kind { get; }

        CredentialKind CredentialKind { get; }

        /// <summary>凭证里的账号 id；取不到返回 null（不代表没登录）。</summary>
        string AccountId(string secret);

        /// <summary>
        /// 账号指纹。**统一委托** <see cref="AccountIdentity.Fingerprint"/>，
        /// 保证与续传侧的 <c>AccountTag</c> 是同一套格式。
        /// </summary>
        string Fingerprint(string secret, string accountId);

        /// <summary>
        /// 凭证是否已经确定不可用。
        /// <para>
        /// 🚨 宁可返回 false，也不要猜：判死会让用户被要求重新登录，
        /// 而实际上可能只是服务端临时抖动（红线 14：永远不判死）。
        /// </para>
        /// </summary>
        bool IsExpired(string secret, DateTime nowUtc);
    }

    /// <summary>按网盘取策略的唯一入口。</summary>
    public static class CredentialPolicies
    {
        private static readonly ICredentialPolicy Quark = new QuarkLikeCredentialPolicy(PanKind.Quark);
        private static readonly ICredentialPolicy Uc = new QuarkLikeCredentialPolicy(PanKind.Uc);
        private static readonly ICredentialPolicy Aliyun = new AliyunCredentialPolicy();
        private static readonly ICredentialPolicy Xunlei = new XunleiCredentialPolicy();

        public static ICredentialPolicy For(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Uc: return Uc;
                case PanKind.Aliyun: return Aliyun;
                case PanKind.Xunlei: return Xunlei;
                default: return Quark;
            }
        }
    }

    /// <summary>
    /// 夸克 / UC：Cookie 串。两者同属 ucpro 后端，凭证形态完全一样，
    /// 只有网盘域名和请求头不同 —— 所以是同一个策略的两个实例。
    /// </summary>
    internal sealed class QuarkLikeCredentialPolicy : ICredentialPolicy
    {
        public QuarkLikeCredentialPolicy(PanKind kind)
        {
            Kind = kind;
        }

        public PanKind Kind { get; private set; }

        public CredentialKind CredentialKind
        {
            get { return CredentialKind.Cookie; }
        }

        public string AccountId(string secret)
        {
            return AccountIdentity.AccountIdFrom(secret);
        }

        public string Fingerprint(string secret, string accountId)
        {
            return AccountIdentity.Fingerprint(secret, accountId);
        }

        public bool IsExpired(string secret, DateTime nowUtc)
        {
            // Cookie 没有可解析的过期时刻；__puus 约 3 小时轮换一次，但**轮换不是过期**。
            // 真正失效只能由服务端 401 证明，交给调用方处理。
            return false;
        }
    }

    /// <summary>阿里云盘：<c>rt:</c>（可续期）或 <c>at:</c>（短期令牌）。</summary>
    internal sealed class AliyunCredentialPolicy : ICredentialPolicy
    {
        public PanKind Kind
        {
            get { return PanKind.Aliyun; }
        }

        public CredentialKind CredentialKind
        {
            get { return CredentialKind.OAuthToken; }
        }

        public string AccountId(string secret)
        {
            // 阿里的凭证串里没有账号 id（要调 /v2/user/get 才有），调用方从接口拿到后传进来。
            return AccountIdentity.AccountIdFrom(secret);
        }

        public string Fingerprint(string secret, string accountId)
        {
            return AccountIdentity.Fingerprint(secret, accountId);
        }

        public bool IsExpired(string secret, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(secret))
                return true;
            // 只有短期 access_token 时，过期是**确定**的（约 2 小时），
            // 但这里没有签发时刻，只能保守地认为「该去续期了」。
            return secret.StartsWith("at:", StringComparison.Ordinal);
        }
    }

    /// <summary>迅雷云盘：<c>xlrec:</c> 打包串或 <c>xlrt:</c> refresh_token。</summary>
    internal sealed class XunleiCredentialPolicy : ICredentialPolicy
    {
        public PanKind Kind
        {
            get { return PanKind.Xunlei; }
        }

        public CredentialKind CredentialKind
        {
            get
            {
                // 网页登录给的是 at|rt|sub|dev|cap 打包串；账号登录给的是 refresh_token。
                // 两者都归 OpaqueBundle：调用方一律整串交给 provider，不在这里拆。
                return CredentialKind.OpaqueBundle;
            }
        }

        public string AccountId(string secret)
        {
            return AccountIdentity.AccountIdFrom(secret);
        }

        public string Fingerprint(string secret, string accountId)
        {
            return AccountIdentity.Fingerprint(secret, accountId);
        }

        public bool IsExpired(string secret, DateTime nowUtc)
        {
            // 打包串里带 access_token 与 refresh_token，但是否过期只有服务端知道。
            // 交回调用方：请求 401 时再续期，别在这里猜。
            return string.IsNullOrEmpty(secret);
        }
    }
}
