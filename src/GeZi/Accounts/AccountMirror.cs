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
using System.IO;
using GeZi.Core.Accounts;
using GeZi.Core.Api;
using GeZi.Core.Support;
using GeZi.Services.Accounts;

namespace GeZi
{
    /// <summary>
    /// 账号仓库在宿主侧的入口：初始化、首次迁移、以及旧存储的镜像写。
    /// <para>
    /// 🚨 第 2 步刻意**只写不读**：旧 XML / 配置仍然是读路径，所有调用方一行不用改。
    /// 等新库在真机上跑过一轮、确认迁移数据完整，再把读路径切过来（第 3 步）。
    /// 这样任何一步出问题都能原地退回，不会「改一处、崩一片」。
    /// </para>
    /// <para>
    /// 初始化失败（库被占用 / 文件损坏 / 目录不可写）时返回 null，宿主继续用旧存储 ——
    /// 账号是产品的地基，不能因为新存储起不来就让用户登不上。
    /// </para>
    /// </summary>
    internal static class AccountMirror
    {
        private static readonly object Gate = new object();
        private static IAccountRepository _repo;
        private static bool _initialized;
        private static string _initError;

        /// <summary>日志出口（MainWindow 启动时挂上）。</summary>
        public static Action<string> Log { get; set; }

        /// <summary>仓库实例；初始化失败返回 null（调用方必须判空）。</summary>
        public static IAccountRepository Repository
        {
            get { return Ensure(); }
        }

        /// <summary>本机账号库路径（诊断用）。</summary>
        public static string DatabasePath
        {
            get
            {
                string dir = Path.GetDirectoryName(SettingsStore.FilePath);
                if (string.IsNullOrEmpty(dir))
                    dir = Environment.CurrentDirectory;
                return Path.Combine(dir, "accounts.db");
            }
        }

        /// <summary>初始化是否失败过（界面可据此提示「账号库不可用」）。</summary>
        public static string InitError
        {
            get { return _initError; }
        }

        /// <summary>
        /// 取某家网盘**主账号**的凭证原文；库不可用 / 没有主账号 / 密钥读不出时返回 null。
        /// <para>
        /// 这是「当前生效凭证」的新入口：启动自动登录、账号列表高亮、续传兜底都走它，
        /// 不再各自去 <c>Settings.Cookie</c> / <c>AliyunRefreshToken</c> 里猜。
        /// </para>
        /// </summary>
        public static string PrimarySecret(PanKind kind)
        {
            var repo = Ensure();
            if (repo == null)
                return null;

            try
            {
                AccountRecord primary = repo.FindPrimary(kind);
                if (primary == null)
                    return null;

                return repo.ReadSecret(kind, primary.Key);
            }
            catch (Exception ex)
            {
                Report("读账号库主账号失败（回退旧配置）", ex);
                return null;
            }
        }

        /// <summary>写入或覆盖一个账号（<paramref name="secret"/> 为空时只更新元数据）。</summary>
        public static void MirrorUpsert(PanKind kind, string key, string nick, string secret,
            string accountId, bool isPrimary)
        {
            if (string.IsNullOrEmpty(key))
                return;

            var repo = Ensure();
            if (repo == null)
                return;

            try
            {
                AccountRecord existing = repo.Find(kind, key);
                var record = new AccountRecord
                {
                    Key = key,
                    Kind = kind,
                    Nick = nick ?? "",
                    AccountId = accountId ?? "",
                    Identity = string.IsNullOrEmpty(secret)
                        ? (existing != null ? existing.Identity : "")
                        : AccountIdentity.Fingerprint(secret, accountId),
                    IsPrimary = isPrimary,
                    SecretRef = AccountRefs.For(kind, key),
                    CreatedUtc = existing != null ? existing.CreatedUtc : DateTime.UtcNow,
                    LastUsedUtc = DateTime.UtcNow,
                    State = AccountState.Ok,
                };

                repo.Upsert(record, secret);
            }
            catch (Exception ex)
            {
                Report("镜像写账号失败（旧存储不受影响）", ex);
            }
        }

        /// <summary>账号被删除时同步删掉仓库记录与密钥。</summary>
        public static void MirrorRemove(PanKind kind, string key)
        {
            if (string.IsNullOrEmpty(key))
                return;

            var repo = Ensure();
            if (repo == null)
                return;

            try
            {
                repo.Remove(kind, key);

                // 删掉的若是主账号，把「最近使用」的那一个补成主账号 ——
                // 与旧路径 EnsurePrimaryForKind 的行为保持一致。
                if (repo.FindPrimary(kind) == null)
                {
                    var rest = repo.List(kind);
                    if (rest.Count > 0)
                        repo.SetPrimary(kind, rest[0].Key);
                }
            }
            catch (Exception ex) { Report("镜像删账号失败（旧存储不受影响）", ex); }
        }

        /// <summary>主账号切换时同步标记。</summary>
        public static void MirrorSetPrimary(PanKind kind, string key)
        {
            if (string.IsNullOrEmpty(key))
                return;

            var repo = Ensure();
            if (repo == null)
                return;

            try
            {
                if (repo.Find(kind, key) != null)
                    repo.SetPrimary(kind, key);
            }
            catch (Exception ex)
            {
                Report("镜像设主账号失败（旧存储不受影响）", ex);
            }
        }

        /// <summary>
        /// 续期/轮换后把新密钥写回账号记录 —— **这正是旧代码缺的那一步**。
        /// <para>
        /// 旧路径里 <c>PersistProviderToken</c> / <c>SaveAliyunCredentialQuietly</c> 只写配置，
        /// 不回写档案，于是同一账号在列表里切回来时拿到的是过期凭证。
        /// 现在按 Key 优先、指纹兜底找到记录并轮换密钥。
        /// </para>
        /// </summary>
        public static void MirrorSecret(PanKind kind, string key, string identity, string secret)
        {
            if (string.IsNullOrEmpty(secret))
                return;

            var repo = Ensure();
            if (repo == null)
                return;

            try
            {
                AccountRecord target = null;
                if (!string.IsNullOrEmpty(key))
                    target = repo.Find(kind, key);

                if (target == null && !string.IsNullOrEmpty(identity))
                {
                    foreach (var r in repo.List(kind))
                    {
                        if (string.Equals(r.Identity, identity, StringComparison.Ordinal))
                        {
                            target = r;
                            break;
                        }
                    }
                }

                if (target == null)
                    return;   // 还没建档：登录保存那条路会补上

                repo.RotateSecret(kind, target.Key, secret);
            }
            catch (Exception ex)
            {
                Report("续期密钥写回账号库失败", ex);
            }
        }

        /// <summary>仓库首次可用时，把旧 XML 档案一次性搬进来（幂等）。</summary>
        private static int MigrateLegacyIfNeeded(IAccountRepository repo)
        {
            if (repo == null || repo.Count > 0)
                return 0;

            var legacy = new List<LegacyAccount>();
            foreach (PanKind kind in new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei })
            {
                List<AccountProfile> list;
                try { list = AccountStore.LoadLegacyFromDisk(kind); }
                catch (Exception ex)
                {
                    Report("读旧档案失败（" + kind + "）", ex);
                    continue;
                }

                if (list == null)
                    continue;

                foreach (var p in list)
                {
                    if (p == null || string.IsNullOrEmpty(p.Key) || string.IsNullOrEmpty(p.Cookie))
                        continue;

                    legacy.Add(new LegacyAccount
                    {
                        Kind = kind,
                        Key = p.Key,
                        Nick = p.Nick,
                        Secret = p.Cookie,
                        AccountId = p.AccountId,
                        Remark = p.Remark,
                        AvatarUrl = p.AvatarUrl,
                        IsPrimary = p.IsPrimary,
                    });
                }
            }

            int imported = AccountMigration.Import(repo, legacy, DateTime.UtcNow);
            if (imported > 0)
                Report("旧账号档案已迁入账号库：" + imported + " 条");
            return imported;
        }

        private static IAccountRepository Ensure()
        {
            bool first = false;
            lock (Gate)
            {
                if (_initialized)
                    return _repo;

                _initialized = true;
                first = true;
                try
                {
                    string dir = Path.GetDirectoryName(SettingsStore.FilePath);
                    if (string.IsNullOrEmpty(dir))
                        dir = Environment.CurrentDirectory;

                    var vault = new ChainedSecretVault(new ISecretVault[]
                    {
                        new WindowsCredentialVault(),
                        new DpapiSecretVault(dir),
                    }, Log);

                    _repo = new LiteDbAccountRepository(Path.Combine(dir, "accounts.db"), vault, Log);
                }
                catch (Exception ex)
                {
                    _initError = ex.Message;
                    Report("账号库初始化失败，继续使用旧档案", ex);
                    _repo = null;
                    return null;
                }
            }

            if (first)
            {
                // 迁移必须在 Gate 之外：它要读旧档案（AccountStore.Locker），
                // 两个锁同时在手会形成锁环 —— 登录保存与账号列表并发时直接死锁。
                MigrateLegacyIfNeeded(_repo);
            }

            return _repo;
        }

        private static void Report(string message, Exception ex)
        {
            try
            {
                Action<string> log = Log;
                if (log != null)
                    log(message + "：" + (ex == null ? "" : ex.GetType().Name + " " + ex.Message));
            }
            catch
            {
                // 日志通道坏了不能反过来影响账号流程
            }
        }

        private static void Report(string message)
        {
            Report(message, null);
        }
    }
}
