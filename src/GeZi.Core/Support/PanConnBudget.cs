// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;

namespace GeZi.Core.Support
{
    /// <summary>按网盘划分的**连接预算**（纯计算，无 I/O、无静态可变状态）。</summary>
    public static class PanConnBudget
    {
        /// <summary>夸克：测试期全放开到 2048（与 ChunkSplitter.MaxRealConcurrency、 ThreadAllocator.DefaultBudget 同步）。</summary>
        public const int Quark = 2048;

        /// <summary>UC：测试期全放开到 2048。</summary>
        public const int Uc = 2048;

        /// <summary>阿里云盘：测试期全放开到 2048。</summary>
        public const int Aliyun = 2048;

        /// <summary>迅雷云盘：测试期全放开到 2048。</summary>
        public const int Xunlei = 2048;

        /// <summary>支持的网盘数量（PanKind: Quark=0 / Uc=1 / Aliyun=2 / Xunlei=3）。</summary>
        public const int PanCount = 4;

        /// <summary>每个任务开始时**必须阻塞拿到**的连接数下限（保证任务能真正跑起来）。</summary>
        public const int MinBlockingFloor = 16;

        /// <summary>把任意整数归一成合法的 PanKind 下标。</summary>
        public static int NormalizePanKind(int panKind)
        {
            return (panKind < 0 || panKind >= PanCount) ? 0 : panKind;
        }

        /// <summary>这个网盘可用的**总连接预算**。</summary>
        public static int BudgetFor(int panKind)
        {
            switch (NormalizePanKind(panKind))
            {
                case 1: return Uc;
                case 2: return Aliyun;
                case 3: return Xunlei;
                default: return Quark;
            }
        }

        /// <summary>单任务软上限：不超过「本网盘预算 ÷ 本网盘同时在跑的任务数 × 2」， 且不超过本网盘预算本身。</summary>
        public static int SoftCap(int panBudget, int panRunning)
        {
            if (panBudget <= 0) return 1;
            int running = panRunning < 1 ? 1 : panRunning;
            long share = panBudget / running;
            if (share < 1) share = 1;
            long soft = share * 2;
            if (soft > panBudget) soft = panBudget;
            if (soft < 1) soft = 1;
            return (int)soft;
        }

        /// <summary>单任务开始时**阻塞等待**的连接条数。</summary>
        public static int BlockingMinimum(int panBudget, int panRunning)
        {
            if (panBudget <= 0) return 1;
            int running = panRunning < 1 ? 1 : panRunning;
            int share = panBudget / running;
            if (share < 1) share = 1;
            return share < MinBlockingFloor ? share : MinBlockingFloor;
        }
    }
}
