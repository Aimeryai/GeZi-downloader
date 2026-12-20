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
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GeZi.Core.Accounts;
using GeZi.Core.Support;

namespace GeZi.Services.Accounts
{
    /// <summary>
    /// DPAPI 文件保险箱：密钥用当前用户的 DPAPI 加密后落盘。
    /// <para>
    /// 它是**兜底层**，不是首选：凭据管理器有 2560 字节上限，阿里/迅雷的令牌可能超；
    /// 另外某些精简系统上凭据管理器服务不可用。两种情况都退回这里。
    /// </para>
    /// <para>
    /// 文件名用引用的 SHA-256，而不是把引用直接拼进路径 —— 引用里带中文、斜杠、冒号，
    /// 直接拼会踩非法字符；哈希后长度固定、大小写不敏感的文件系统也不会撞。
    /// </para>
    /// </summary>
    public sealed class DpapiSecretVault : ISecretVault
    {
        private readonly string _dir;

        public DpapiSecretVault(string rootDir)
        {
            _dir = Path.Combine(rootDir, "secrets");
        }

        public string Name
        {
            get { return "dpapi-file"; }
        }

        public bool TryGet(string reference, out string secret)
        {
            secret = null;
            try
            {
                string path = PathOf(reference);
                if (!File.Exists(path))
                    return false;

                string stored = File.ReadAllText(path, Encoding.UTF8);
                secret = SecretProtector.Unprotect(stored);
                return !string.IsNullOrEmpty(secret);
            }
            catch
            {
                // 读不出来按「没有」处理：调用方会把账号标成 Unreadable，而不是崩掉。
                return false;
            }
        }

        public bool Set(string reference, string secret)
        {
            if (string.IsNullOrEmpty(reference) || string.IsNullOrEmpty(secret))
                return false;

            try
            {
                Directory.CreateDirectory(_dir);

                string stored = SecretProtector.Protect(secret);
                if (string.IsNullOrEmpty(stored))
                    return false;

                string path = PathOf(reference);
                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, stored, new UTF8Encoding(false));

                if (File.Exists(path))
                    File.Replace(tmp, path, null);
                else
                    File.Move(tmp, path);

                return true;
            }
            catch
            {
                // 加密失败 / 磁盘满 / 权限不足：交给链式保险箱的下一层。
                return false;
            }
        }

        public void Delete(string reference)
        {
            try
            {
                string path = PathOf(reference);
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // 删不掉只影响「残留一个加密文件」，不影响账号本身。
            }
        }

        private string PathOf(string reference)
        {
            return Path.Combine(_dir, HashOf(reference) + ".bin");
        }

        private static string HashOf(string reference)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(reference ?? ""));
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }
    }
}
