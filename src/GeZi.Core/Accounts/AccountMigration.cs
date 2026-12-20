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
using System.Collections.Generic;
using GeZi.Core.Api;

namespace GeZi.Core.Accounts
{
    /// <summary>
    /// 旧档案（<c>accounts/{kind}/{key}.xml</c>）在迁移时的一个快照。
    /// <para>
    /// 刻意做成「纯数据」：Core 不认识 XML、不认识 WPF，迁移逻辑就能被自检直接覆盖。
    /// 读旧文件的职责留在宿主层，读出来填这个结构即可。
    /// </para>
    /// </summary>
    public sealed class LegacyAccount
    {
        public PanKind Kind { get; set; }
        public string Key { get; set; }
        public string Nick { get; set; }

        /// <summary>已解密的凭证原文（Cookie / rt:xxx / xlrec:xxx）。</summary>
        public string Secret { get; set; }

        public string AccountId { get; set; }
        public string Remark { get; set; }
        public string AvatarUrl { get; set; }
        public bool IsPrimary { get; set; }
        public DateTime SavedUtc { get; set; }
    }

    /// <summary>
    /// 把旧档案一次性搬进仓库。
    /// <para>
    /// 三条硬要求：
    /// <list type="number">
    /// <item>**幂等**：跑两次结果一样，记录数不会翻倍（旧版本升级时可能因为崩溃重跑）；</item>
    /// <item>**不丢主账号**：旧档案里的主账号迁移后仍然是主账号；</item>
    /// <item>**空凭证不建档**：读不出的档案不迁（否则列表里多一行永远登不上的账号）。</item>
    /// </list>
    /// </para>
    /// </summary>
    public static class AccountMigration
    {
        /// <summary>执行迁移，返回写入/覆盖的条数。</summary>
        public static int Import(IAccountRepository repo, IEnumerable<LegacyAccount> legacy, DateTime nowUtc)
        {
            if (repo == null)
                throw new ArgumentNullException("repo");
            if (legacy == null)
                return 0;

            if (nowUtc.Kind != DateTimeKind.Utc)
                nowUtc = nowUtc.ToUniversalTime();

            int imported = 0;
            var primaries = new List<LegacyAccount>();

            foreach (var old in legacy)
            {
                if (old == null || string.IsNullOrEmpty(old.Key) || string.IsNullOrEmpty(old.Secret))
                    continue;

                AccountRecord existing = repo.Find(old.Kind, old.Key);
                var record = new AccountRecord
                {
                    Key = old.Key,
                    Kind = old.Kind,
                    AccountId = old.AccountId ?? "",
                    Identity = CredentialPolicies.For(old.Kind).Fingerprint(old.Secret, old.AccountId),
                    Nick = old.Nick ?? "",
                    AvatarUrl = old.AvatarUrl ?? "",
                    Remark = old.Remark ?? "",
                    // 主账号先全部关掉，循环结束后统一设置 —— 避免迁移中途出现两个主账号。
                    IsPrimary = false,
                    State = AccountState.Ok,
                    SecretRef = AccountRefs.For(old.Kind, old.Key),
                    CreatedUtc = existing != null
                        ? existing.CreatedUtc
                        : (old.SavedUtc == default(DateTime) ? nowUtc : old.SavedUtc.ToUniversalTime()),
                    LastUsedUtc = existing != null ? existing.LastUsedUtc : nowUtc,
                };

                repo.Upsert(record, old.Secret);
                imported++;

                if (old.IsPrimary)
                    primaries.Add(old);
            }

            for (int i = 0; i < primaries.Count; i++)
            {
                repo.SetPrimary(primaries[i].Kind, primaries[i].Key);
            }

            return imported;
        }
    }
}
