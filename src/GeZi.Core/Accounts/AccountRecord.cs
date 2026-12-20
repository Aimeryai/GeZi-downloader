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
using System.Globalization;
using GeZi.Core.Api;

namespace GeZi.Core.Accounts
{
    /// <summary>
    /// 账号当前是否还能直接用。
    /// <para>
    /// 这三个值刻意保持很少：多一个状态，界面就多一种文案、逻辑就多一条分支，
    /// 而用户真正需要知道的只有「能用 / 要重登 / 读不出来」。
    /// </para>
    /// </summary>
    public enum AccountState
    {
        /// <summary>正常。</summary>
        Ok = 0,

        /// <summary>凭证过期或已失效，需要用户重新登录。</summary>
        NeedsRelogin = 1,

        /// <summary>记录还在，但密钥读不出来（换机器 / 被系统清空 / DPAPI 解不开）。</summary>
        Unreadable = 2,
    }

    /// <summary>
    /// 一个账号的**元数据**。密钥本身不在这里，只有 <see cref="SecretRef"/> 指向保险箱。
    /// <para>
    /// 🚨 为什么元数据与密钥必须分开：
    /// 元数据要能随便读、随便列（账号列表、排序、迁移），密钥要尽量少读（每次读都可能触发
    /// 凭据管理器或 DPAPI）。把两者塞进同一个字段，就会出现「列表刷新一次、解密两千次」——
    /// 这正是 <c>GeZi.state.json</c> 早先卡顿的成因。
    /// </para>
    /// <para>
    /// <see cref="Identity"/> 是**账号指纹**，格式沿用 <c>AccountIdentity.Fingerprint</c>
    /// （<c>uid:</c> / <c>aid:</c> / <c>pus:</c> / <c>dev:</c> / <c>raw:</c>）。
    /// 续传侧（<c>PendingTask.AccountTag</c>）已经存了这种格式的历史值，仓库不再套一层编码，
    /// 老记录就能直接对上 —— 这是「换存储、不换身份」的关键。
    /// </para>
    /// </summary>
    public sealed class AccountRecord
    {
        /// <summary>档案主键（沿用旧 <c>accounts/*.xml</c> 的文件名）。</summary>
        public string Key { get; set; }

        /// <summary>这家网盘。</summary>
        public PanKind Kind { get; set; }

        /// <summary>账号 id 原文（阿里 <c>user_id</c> / 迅雷 <c>sub</c>）；没有则为空。</summary>
        public string AccountId { get; set; }

        /// <summary>账号指纹（见类型注释）。</summary>
        public string Identity { get; set; }

        /// <summary>昵称。</summary>
        public string Nick { get; set; }

        /// <summary>头像 URL（可能带时效，每次登录会覆盖）。</summary>
        public string AvatarUrl { get; set; }

        /// <summary>用户备注。</summary>
        public string Remark { get; set; }

        /// <summary>是不是这家网盘的「主账号」（同一家最多一个）。</summary>
        public bool IsPrimary { get; set; }

        /// <summary>可用状态。</summary>
        public AccountState State { get; set; }

        /// <summary>保险箱里的引用（见 <see cref="AccountRefs"/>）。</summary>
        public string SecretRef { get; set; }

        /// <summary>首次建档时刻（UTC）。</summary>
        public DateTime CreatedUtc { get; set; }

        /// <summary>最后一次被使用/校验的时刻（UTC）。</summary>
        public DateTime LastUsedUtc { get; set; }
    }

    /// <summary>
    /// 保险箱引用名的唯一拼法。
    /// <para>
    /// 只有这一处拼引用名：写、读、删、迁移全部走它。历史上这个项目最贵的事故
    /// 几乎都是「同一件事写了两份判据、只改了一份」（REDLINES 第 32 条）。
    /// </para>
    /// </summary>
    public static class AccountRefs
    {
        /// <summary>拼出一个账号的保险箱引用，例如 <c>GeZi/0/abc123</c>。</summary>
        public static string For(PanKind kind, string key)
        {
            return "GeZi/"
                + ((int)kind).ToString(CultureInfo.InvariantCulture)
                + "/"
                + Uri.EscapeDataString(key ?? "");
        }

        /// <summary>从引用里还原网盘与档案 Key（诊断/迁移用；认不出返回 false）。</summary>
        public static bool TryParse(string reference, out PanKind kind, out string key)
        {
            kind = PanKind.Quark;
            key = null;
            if (string.IsNullOrEmpty(reference))
                return false;
            if (!reference.StartsWith("GeZi/", StringComparison.Ordinal))
                return false;

            string rest = reference.Substring("GeZi/".Length);
            int slash = rest.IndexOf('/');
            if (slash <= 0)
                return false;

            int value;
            if (!int.TryParse(rest.Substring(0, slash), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out value))
                return false;

            kind = (PanKind)value;
            try { key = Uri.UnescapeDataString(rest.Substring(slash + 1)); }
            catch { return false; }
            return true;
        }
    }
}
