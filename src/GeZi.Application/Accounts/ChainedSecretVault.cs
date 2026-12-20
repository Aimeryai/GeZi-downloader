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
using GeZi.Core.Accounts;

namespace GeZi.Services.Accounts
{
    /// <summary>
    /// 链式保险箱：按顺序尝试多个后端。
    /// <para>
    /// 写：**每个后端都写**（能写的都写），只要有一个成功就算成功。
    /// 这样凭据管理器被用户清空、或换机器后 DPAPI 解不开时，另一份还能兜底；
    /// 代价是多存一份加密副本，可接受。
    /// </para>
    /// <para>
    /// 读：按顺序取第一个能读出来的。
    /// 删：每个后端都删（残留一份加密副本没有意义，反而会让用户以为没删干净）。
    /// </para>
    /// </summary>
    public sealed class ChainedSecretVault : ISecretVault
    {
        private readonly ISecretVault[] _vaults;
        private readonly Action<string> _log;

        public ChainedSecretVault(ISecretVault[] vaults, Action<string> log = null)
        {
            if (vaults == null || vaults.Length == 0)
                throw new ArgumentException("至少需要一个保险箱后端", "vaults");

            _vaults = vaults;
            _log = log;
        }

        public string Name
        {
            get { return "chained"; }
        }

        public bool TryGet(string reference, out string secret)
        {
            for (int i = 0; i < _vaults.Length; i++)
            {
                try
                {
                    if (_vaults[i].TryGet(reference, out secret) && !string.IsNullOrEmpty(secret))
                        return true;
                }
                catch (Exception ex)
                {
                    Report(_vaults[i], reference, "读", ex);
                }
            }

            secret = null;
            return false;
        }

        public bool Set(string reference, string secret)
        {
            bool any = false;
            for (int i = 0; i < _vaults.Length; i++)
            {
                try
                {
                    if (_vaults[i].Set(reference, secret))
                        any = true;
                }
                catch (Exception ex)
                {
                    Report(_vaults[i], reference, "写", ex);
                }
            }
            return any;
        }

        public void Delete(string reference)
        {
            for (int i = 0; i < _vaults.Length; i++)
            {
                try { _vaults[i].Delete(reference); }
                catch (Exception ex) { Report(_vaults[i], reference, "删", ex); }
            }
        }

        private void Report(ISecretVault vault, string reference, string action, Exception ex)
        {
            if (_log == null)
                return;
            try { _log("密钥保险箱 " + vault.Name + " " + action + "失败：" + reference + " " + ex.Message); }
            catch { /* 日志出口自己失败：再抛会把「保险箱失败」变成「日志失败」，没有意义 */ }
        }
    }
}
