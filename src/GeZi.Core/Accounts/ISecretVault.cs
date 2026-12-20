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

namespace GeZi.Core.Accounts
{
    /// <summary>
    /// 密钥保险箱：只负责「按引用名存/取/删一段字符串」，不解释这段字符串是什么。
    /// <para>
    /// 之所以抽成接口，是为了让同一套账号仓库能跑在三种后端上：
    /// Windows 凭据管理器（首选）、DPAPI 文件（兜底）、自检里的内存实现（不碰系统）。
    /// 上层（仓库/登录/续传）完全不知道密钥落在哪。
    /// </para>
    /// </summary>
    public interface ISecretVault
    {
        /// <summary>后端名字（只用于日志与诊断）。</summary>
        string Name { get; }

        /// <summary>取密钥；没有、读不出、解不开都返回 false（不抛异常）。</summary>
        bool TryGet(string reference, out string secret);

        /// <summary>
        /// 存密钥。返回 false 表示**这个后端收不下**（例如超过凭据管理器 2560 字节上限），
        /// 由链式保险箱继续尝试下一个后端 —— 不是「写失败」。
        /// </summary>
        bool Set(string reference, string secret);

        /// <summary>删密钥；本来就不存在也算成功。</summary>
        void Delete(string reference);
    }
}
