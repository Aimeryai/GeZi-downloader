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

using System.Collections.Generic;
using GeZi.Core.Api;

namespace GeZi.Core.Accounts
{
    /// <summary>
    /// 账号仓库：元数据 + 密钥的**唯一真相源**。
    /// <para>
    /// 🚨 这个接口存在的全部理由，是把「当前生效凭证」和「账号档案」从两份数据合成一份。
    /// 旧结构里 <c>Settings.Cookie</c> / <c>AliyunRefreshToken</c> 等 13 个字段与
    /// <c>accounts/*.xml</c> 各记一份，续期只写前者 → 「列表里的账号」和「实际在用的凭证」
    /// 必然漂移：切回旧档案就是一条过期凭证，阿里尤其明显（2 小时必过期）。
    /// </para>
    /// <para>
    /// 约定：
    /// <list type="bullet">
    /// <item>元数据与密钥**同一次写入**（<see cref="Upsert"/>），不允许只写一半；</item>
    /// <item>删除账号必须**连密钥一起删**（<see cref="Remove"/>）；</item>
    /// <item>同一家网盘的 <see cref="AccountRecord.IsPrimary"/> 最多一个；</item>
    /// <item>所有方法都可以从 UI 线程调用，实现内部自己加锁。</item>
    /// </list>
    /// </para>
    /// </summary>
    public interface IAccountRepository
    {
        /// <summary>记录总数（诊断用）。</summary>
        int Count { get; }

        /// <summary>全部账号（按网盘、主账号、最近使用排序）。</summary>
        IReadOnlyList<AccountRecord> ListAll();

        /// <summary>某家网盘的全部账号。</summary>
        IReadOnlyList<AccountRecord> List(PanKind kind);

        /// <summary>按网盘 + Key 找；没有返回 null。</summary>
        AccountRecord Find(PanKind kind, string key);

        /// <summary>这家网盘的主账号；没有返回 null。</summary>
        AccountRecord FindPrimary(PanKind kind);

        /// <summary>
        /// 写入（新增或覆盖）元数据，并在给了 <paramref name="secret"/> 时同时写密钥。
        /// <para>
        /// <paramref name="secret"/> 传 null/空 = **只更新元数据，不动密钥**
        /// （改昵称、改备注、切主账号都走这条，避免无谓地重写密钥）。
        /// </para>
        /// </summary>
        AccountRecord Upsert(AccountRecord record, string secret);

        /// <summary>只轮换密钥（续期/刷新令牌时用），元数据不动。</summary>
        void RotateSecret(PanKind kind, string key, string secret);

        /// <summary>取密钥；读不出返回 null（调用方据此标 <see cref="AccountState.Unreadable"/>）。</summary>
        string ReadSecret(PanKind kind, string key);

        /// <summary>把某条设为主账号，同家其它记录自动取消。</summary>
        void SetPrimary(PanKind kind, string key);

        /// <summary>删除账号**及其密钥**；返回是否真的删掉了记录。</summary>
        bool Remove(PanKind kind, string key);
    }
}
