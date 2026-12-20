// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.ComponentModel;
using GeZi.DownloadEngine;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;

using GeZi.Services;
namespace GeZi
{
    /// <summary>任务列表条目（带变更通知，供进度条/状态实时刷新）。</summary>
    public class TaskItem : INotifyPropertyChanged
    {
        public DownloadJob Job { get; }
        public string Name { get; }

        /// <summary>任务所属网盘的中文名（夸克 / UC / 阿里云盘 / 迅雷云盘）。</summary>
        public string PanGroup { get; }

        /// <summary>第二级分组：这条任务属于**哪一次「点下载」**（同一次选中的文件共用一个 ID）。</summary>
        public string TaskGroupId { get; }

        /// <summary>第二级分组的**显示名**（任务名：优先用选中的目录名，其次"任务 N"）。</summary>
        public string TaskGroupName { get; }

        /// <summary>是否已写入下载历史。终态只记一次，防止重复上报把历史刷屏。</summary>
        public bool HistoryRecorded { get; set; }

        public TaskItem(DownloadJob job, string name,
            string taskGroupId = null, string taskGroupName = null)
        {
            Job = job;
            Name = name;

            // 第二级分组：没传就退化成"这个文件自成一组"（用文件名兜底）。
            // 这样即使某个调用点忘了传，列表也不会崩成一级 —— 只是那几条各自成组。
            TaskGroupId = string.IsNullOrWhiteSpace(taskGroupId)
                ? "single:" + (name ?? "")
                : taskGroupId;
            // ⚠️ 分组头显示的**就是这个字段**（CollectionViewGroup.Name 就是分组键），
            //    所以它必须是人话。ID 只用来区分"同名但不同任务"的两批文件。
            TaskGroupName = string.IsNullOrWhiteSpace(taskGroupName)
                ? (name ?? "")
                : taskGroupName;

            // 分组名：兜底必须和 PanUrlParser.DisplayNameOf 的返回值**完全一致**，
            // 否则同一家网盘会裂成两个分组（历史上兜底写的是「夸克」，而正常路径
            string group = PanUrlParser.DisplayNameOf(GeZi.Core.Api.PanKind.Quark);
            try
            {
                if (job != null && job.Pending != null)
                    group = PanUrlParser.DisplayNameOf((GeZi.Core.Api.PanKind)job.Pending.PanKind);
            }
            // 取不到网盘显示名时退回夸克默认名：Pending 为空是刚入队还没解析，分组排序仍可用
            catch { }
            PanGroup = string.IsNullOrWhiteSpace(group)
                ? PanUrlParser.DisplayNameOf(GeZi.Core.Api.PanKind.Quark)
                : group;
        }

        private JobState _state = JobState.Queued;
        public JobState State
        {
            get => _state;
            set { _state = value; OnChanged(nameof(State)); OnChanged(nameof(StatusText)); OnChanged(nameof(DetailText)); OnChanged(nameof(SpeedText)); OnChanged(nameof(CanPlay)); }
        }

        // ─────────────────────────────────────────────────────────────

        /// <summary>车道格子总数（固定 20，按比例映射并发数）。</summary>
        public const int LaneSlots = 20;

        private int _activeConns;
        /// <summary>当前活跃连接数（内核 DiagnosticsSnapshot.ActiveConnections）。</summary>
        public int ActiveConnections
        {
            get => _activeConns;
            set
            {
                bool changed = _activeConns != value;
                _activeConns = value;

                // 🚨🚨 2026-11-22：换链时连接会全部断开重连，诊断快照（5 秒一次）
                // 真停下来（暂停/完成/失败）不走这条，立刻清零。
                if (value > 0)
                {
                    _laneShown = value;
                    _laneHoldUntilTicks = Environment.TickCount + LaneHoldMs;
                }
                else if (State != JobState.Downloading
                         || Environment.TickCount > _laneHoldUntilTicks)
                {
                    _laneShown = value;
                }

                if (changed)
                {
                    OnChanged(nameof(ActiveConnections));
                    OnChanged(nameof(LaneText));
                }
                OnChanged(nameof(LaneFilled));
            }
        }

        /// <summary>车道显示用的活跃数：换链空窗期内保留上一次的值（见 ActiveConnections）。</summary>
        private int _laneShown;

        /// <summary>保留截止时刻（ 基准）。</summary>
        private long _laneHoldUntilTicks;

        /// <summary>换链空窗里车道最多保留多久（毫秒）。</summary>
        private const int LaneHoldMs = 8000;

        private int _workerCount;
        /// <summary>本次任务实际启用的并发上限（DiagnosticsSnapshot.WorkerCount）。</summary>
        public int WorkerCount
        {
            get => _workerCount;
            set
            {
                if (_workerCount == value) return;
                _workerCount = value;
                OnChanged(nameof(WorkerCount));
                OnChanged(nameof(LaneFilled));
                OnChanged(nameof(LaneText));
            }
        }

        /// <summary>车道格子：长度固定 ，前 N 个为 true（= 点亮）。</summary>
        /// <remarks>
        /// 🚨 2026-10-31：原先这里是个返回 <c>bool[]</c> 的属性，每次读取都新建数组，
        /// 绑到 <c>ItemsControl.ItemsSource</c> 上 → 进度每 500ms 报一次，每个在跑的
        /// 任务就要把 20 个 Border 全部销毁重建（3 个并发 = 每秒 120 个 Border 的创建销毁）。
        /// 现在改成只暴露**点亮的格子数**，由自绘控件 <see cref="LaneStrip"/> 画出来：
        /// 一个元素、零子项、零数据绑定。
        /// </remarks>
        public int LaneFilled
        {
            get
            {
                int wc = _workerCount;
                // 2026-11-22：用 _laneShown 而不是 _activeConns —— 换链空窗期里
                // 真实活跃数是 0，但界面要保持上一次的亮灯数，否则就是「一瞬全灰」。
                int ac = _laneShown;
                if (ac < 0) ac = 0;
                if (wc > 0 && ac > wc) ac = wc;
                // 小并发时按比例四舍五入会得到 0 → 20 格全灰，看起来像「车道根本没显示」。
                // 只要确实有活跃连接就至少点亮一格，让用户看得到「连接在跑」。
                int filled;
                if (wc > 0)
                {
                    filled = (int)System.Math.Round((double)ac / wc * LaneSlots);
                }
                else
                {
                    // 上限还没送到（内核要等分片规划完），但有活跃连接 → 先亮一格占位，
                    // 避免整条车道看起来是空的。
                    filled = ac > 0 ? 1 : 0;
                }
                if (ac > 0 && filled < 1) filled = 1;
                if (filled > LaneSlots) filled = LaneSlots;
                return filled;
            }
        }

        /// <summary>车道文字："12/16 连接"。</summary>
        /// <remarks>
        /// 上限没拿到时（内核要等分片规划完才写 workerCountBox，
        /// 刚起步的前几秒确实会是 0），**不要**把整段文字吞掉 —— 有活跃连接就先显示出来。
        /// 这同时是个探针：若长期只看到「12 连接」而永远变不成「12/16 连接」，
        /// 说明是 WorkerCount 没送到（内核侧），而不是任务匹配失败（UI 侧），一眼可辨。
        /// </remarks>
        public string LaneText
        {
            get
            {
                if (_workerCount > 0) return _laneShown + "/" + _workerCount + " 连接";
                return _laneShown > 0 ? _laneShown + " 连接" : "";
            }
        }

        /// <summary>这个任务现在能不能「播放」—— 决定任务行右边那个「播放」按钮显不显示。</summary>
        /// <remarks>
        /// 共写模式已物理删除，落盘方式唯一「独立分片 + 边合并」：
        /// 目标文件不预分配、从 0 连续增长 → 播放器看到的是"被截断但内容连续"的文件，
        /// 这正是能正常边下边播的情况。因此下载中即可播放，无需再按写入方式判断。
        /// </remarks>
        public bool CanPlay
        {
            get
            {
                if (Job == null) return false;

                // 2026-12-05：顺序写（ResolvedStorageMode == 0）已下架、恒走共写，
                // 原来那个「顺序写不下完不给播」的分支永远不会命中，已删。

                // 2026-12-05 用户拍板：目标盘是**机械硬盘**时，没下完一律不给播放入口。
                if (State != JobState.Completed && IsHddTarget)
                    return false;

                // 2026-12-20（用户：「没检测到 VLC 的时候本来就没有播放按钮」）：
                // 播放只有两条路 —— 内置窗口（要 libvlc）或外部 VLC。两样都没有时点「播放」
                // 只会弹一句「无法打开」，所以入口直接收起。
                if (!LibVlc.Available && PlayerLocator.Find() == null)
                    return false;

                return true;
            }
        }

        /// <summary>目标盘是不是机械硬盘。**严格判定**：探不出（USB 桥、网络盘）不算机械盘 —— 这里宁可少提示一句，也不要对着一块固态盘说「机械盘不能边下边看」。</summary>
        private bool IsHddTarget
        {
            get
            {
                if (Job == null || string.IsNullOrEmpty(Job.Dest)) return false;
                return GeZi.DownloadEngine.Storage.DiskMedia.DetectForPath(Job.Dest)
                    == GeZi.DownloadEngine.Storage.DiskMediaKind.Hdd;
            }
        }


        private string _error = "";
        public string Error
        {
            get => _error;
            set { _error = value ?? ""; OnChanged(nameof(Error)); OnChanged(nameof(DetailText)); }
        }

        private double _percent;
        public double Percent
        {
            get => _percent;
            set
            {
                // 🚨 值没变就什么都不做（2026-10-31）。进度帧每秒上百次，
                if (value == _percent) return;
                _percent = value;
                OnChanged(nameof(Percent));
                OnChanged(nameof(PercentText));
            }
        }

        /// <summary>当前阶段说明（来自核心层的 ）。</summary>
        private string _phase = "";
        public string Phase
        {
            get => _phase;
            set
            {
                var v = value ?? "";
                if (v == _phase) return;          // 每 500ms 上报一次，值不变就别刷 UI
                _phase = v;
                OnChanged(nameof(Phase));
                OnChanged(nameof(StatusText));
            }
        }

        private double _speed;
        public double Speed
        {
            get => _speed;
            // SpeedText 要看它决定显示速度还是「0 B/s」/留空（见下）。
            set
            {
                // 值没变就别推（暂停中、卡住、0 速度时这一帧毫无意义）
                if (value == _speed) return;
                _speed = value;
                OnChanged(nameof(SpeedText));
                OnChanged(nameof(StatusText));
            }
        }

        /// <summary>🚨 2026-11-07：界面展示用的**平滑速度**（5 秒滑动平均，来自 Bandwidth.SmoothedSpeed）。</summary>
        private double _displaySpeed = -1;
        /// <summary>界面显示用的「幽灵速度」：换链空窗期里保持上一次值并缓慢衰减。</summary>
        private double _speedGhost;

        /// <summary>幽灵速度的时间基准（）。</summary>
        private long _speedGhostTicks;

        /// <summary>「一个字节都没进来」多久之后，界面就承认速度是 0（秒）。</summary>
        /// <remarks>
        /// 🚨 2026-11-22：卡在 99.x% 之后引擎不再抛进度帧，界面就冻在最后一帧上 ——
        /// 用户 issue #33 看到的是「13:39:56 和 13:47:56 都显示 320.68 KB/s」，
        /// 一个假速度挂了八分钟。判据复用 <see cref="LastProgressUtc"/>
        /// （<see cref="Done"/> 只在真正变化时才刷它），不要另造时间戳。
        /// 取 5 秒：明显大于换链空窗的 1~2 秒，保住幽灵速度那套平滑，不会闪归零。
        /// </remarks>
        private const int SpeedStallSeconds = 5;

        /// <summary>界面展示速度（5 秒平滑值）。</summary>
        public double DisplaySpeed
        {
            get
            {
                double raw = _displaySpeed < 0 ? _speed : _displaySpeed;
                if (State != JobState.Downloading || _speedGhost <= 0) return raw;
                long now = Environment.TickCount;
                double secs = (now - _speedGhostTicks) / 1000.0;
                if (secs <= 0) return _speedGhost;
                double decayed = _speedGhost * System.Math.Pow(0.7, secs);
                return decayed > raw ? decayed : raw;
            }
            set
            {
                _displaySpeed = value;

                // 掉到幽灵值的三分之一以下（换链空窗 / 断流重连）：保持幽灵、只触发刷新，
                if (State == JobState.Downloading && _speedGhost > value * 3)
                {
                    OnChanged(nameof(SpeedText));
                    return;
                }

                _speedGhost = value;
                _speedGhostTicks = Environment.TickCount;
                OnChanged(nameof(SpeedText));
            }
        }

        /// <summary>本次任务全程的峰值速度（字节/秒，取 5 秒平滑速度的历史最大值）。</summary>
        public double PeakBps { get; private set; }

        /// <summary>分链速度明细（字节/秒），只在日志里拼「链1 x / 链2 y / 链3 z」时读。</summary>
        public double[] LinkSpeeds { get; set; }

        /// <summary>用最新的平滑速度喂一次峰值维护（比当前峰值大才更新）。</summary>
        public void TrackPeak(double displaySpeed)
        {
            if (displaySpeed > PeakBps) PeakBps = displaySpeed;
        }

        /// <summary>本次任务是否出现过停滞/风控信号（一旦置 true 就不回退）。</summary>
        public bool StalledOnce { get; set; }

        /// <summary>用户**已经按过暂停**（界面立刻显示「已暂停 / 0 B/s」）， 但下载器内部还在收尾（worker 要跑完手上那一次读）。</summary>
        /// <remarks>
        /// 暂停是**闸门式**的：`PauseToken.WaitIfPausedAsync` 让 worker
        /// 在每次读完之后才阻塞，所以在途的请求要跑完。而核心层的进度上报
        /// `JobProgressAdapter` **永远报 `Downloading`**（见 DownloadScheduler），
        /// 于是 UI 刚设好的 `Paused` 会被下一帧进度覆盖掉 ——
        /// 表现就是用户看到的「图标先变成三角、随后又变回两个竖杠」。
        /// 所以：置位后，<c>OnJobUpdate</c> 会**忽略核心报来的 Downloading**，
        /// 并且**冻结速度**（不收核心上报的残余速度）。
        /// 暂停**即时**生效：不再有「暂停中…」这个渐降中间态，
        /// 一按就是「已暂停 / 0 B/s」（速度由 <c>MainWindow.PauseTask</c> 立刻置 0）。
        /// </remarks>
        private bool _pauseRequested;
        public bool PauseRequested
        {
            get => _pauseRequested;
            set
            {
                _pauseRequested = value;
                OnChanged(nameof(PauseRequested));
                OnChanged(nameof(StatusText));
                OnChanged(nameof(DetailText));
            }
        }

        /// <summary>用户已经点了「删除并移除」，但下载器还没真正停下来。</summary>
        private bool _deletePending;
        public bool DeletePending
        {
            get => _deletePending;
            set
            {
                if (_deletePending == value) return;
                _deletePending = value;
                OnChanged(nameof(DeletePending));
                OnChanged(nameof(StatusText));
                OnChanged(nameof(DetailText));
            }
        }

        /// <summary>「删除本地文件」只移除任务行，**不碰磁盘**。</summary>
        public bool KeepLocalFiles { get; set; }

        private long _done;
        public long Done
        {
            get => _done;
            set
            {
                // 只有才刷新时间戳。
                if (value != _done)
                {
                    _done = value;
                    LastProgressUtc = DateTime.UtcNow;
                }
                OnChanged(nameof(DoneText));
            }
        }

        /// <summary>最近一次**进度真的前进**的时刻（UTC）。</summary>
        public DateTime LastProgressUtc { get; private set; } = DateTime.UtcNow;

        /// <summary>最近一次进入「失败」的时刻（UTC）。</summary>
        public DateTime FailedAtUtc { get; set; } = DateTime.MinValue;


        private long _total;
        public long Total
        {
            get => _total;
            set
            {
                // 总大小在一次任务里基本恒定，每帧无条件刷 DoneText 纯浪费
                if (value == _total) return;
                _total = value;
                OnChanged(nameof(DoneText));
            }
        }

        public string StatusText
        {
            get
            {
                // 删除优先于一切状态：用户已经点了删除，这时显示「下载中」「取消中…」都会让人
                // 以为是操作没生效。等行真的消失，才是"删掉了"。
                if (DeletePending) return "正在删除…";

                switch (State)
                {
                    case JobState.Queued: return "排队中";
                    case JobState.Downloading:
                        // 收尾（合并分片）阶段：核心层会上报阶段说明。
                        return string.IsNullOrEmpty(_phase) ? "下载中" : _phase;
                    case JobState.Paused:
                        // 暂停**即时**生效：取消「暂停中…」这个中间态。
                        return "已暂停";
                    case JobState.Completed: return "完成";
                    case JobState.Failed: return "失败";
                    case JobState.Cancelled: return "已取消";
                    // 去重跳过：不是失败，没有出错，只是同一个文件已经在下了。
                    case JobState.Skipped: return "已跳过";
                    case JobState.Cancelling: return "取消中…";
                    default: return "";
                }
            }
        }

        /// <summary>状态 + 失败原因，用于任务列表显示，确保错误一眼可见。</summary>
        public string DetailText
        {
            get
            {
                if (State == JobState.Failed && !string.IsNullOrEmpty(Error))
                    return "失败: " + Error;
                // 「已跳过」带上原因，否则用户只看到三个字，不知道该怎么办。
                if (State == JobState.Skipped && !string.IsNullOrEmpty(Error))
                    return "已跳过: " + Error;
                if (State == JobState.Completed && !string.IsNullOrEmpty(Error))
                    return StatusText + " · " + Error;
                return StatusText;
            }
        }

        /// <summary>百分比文本。 🚨 **必须截断，不能四舍五入** —— 原来直接 `ToString("F1")`，于是 99.95% 会被舍入成「**100.0%**」： 用户看到 100% 却还在跑、文件也没下完（实测反馈：「明明…</summary>
        public string PercentText
        {
            get
            {
                if (_percent >= 100.0)
                    return "100.0%";
                double truncated = Math.Floor(_percent * 10.0) / 10.0;
                if (truncated < 0) truncated = 0;
                return truncated.ToString("F1") + "%";
            }
        }

        /// <summary>速度文本。只有在"下载中"才展示速度，其余状态返回空串—— 否则任务完成/暂停后最后一帧的残留速度会一直挂在界面上，看起来像还在跑。</summary>
        public string SpeedText
        {
            get
            {
                // 暂停时明确显示「0 B/s」：
                if (State == JobState.Paused)
                    return "0 B/s";
                if (State != JobState.Downloading)
                    return "";       // 完成/失败/取消：不留残余速度
                // 🚨 2026-11-22：停滞必须由界面自己承认。引擎没字节就不再抛帧，
                if (string.IsNullOrEmpty(Phase)
                    && (DateTime.UtcNow - LastProgressUtc).TotalSeconds >= SpeedStallSeconds)
                    return "0 B/s";
                // 🚨 2026-11-07：显示用 5 秒平滑值，调度仍用瞬时 Speed。
                double shown = DisplaySpeed;
                if (shown < 1.0)
                    return "…";
                return Util.FormatSize((long)shown) + "/s";
            }
        }

        /// <summary>让 重新求值一次。</summary>
        /// <remarks>
        /// 绑定只在属性变更通知到达时才重读；任务卡住时引擎不再抛进度帧，
        /// 也就没有任何通知 —— 屏幕上的速度会一直停在最后一帧。
        /// MainWindow 用 1 秒节拍对「正在下载但久无进展」的行调这里，
        /// 停滞判据才有机会生效。正常下载时不需要它（帧本身就够密）。
        /// </remarks>
        public void RefreshSpeedText() => OnChanged(nameof(SpeedText));

        public string DoneText => _total > 0
            ? Util.FormatSize(_done) + " / " + Util.FormatSize(_total)
            : Util.FormatSize(_done);

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        /// <summary>播放器装了/卸了之后刷新「播放」按钮的可见性。</summary>
        internal void RaiseCanPlayChanged() => OnChanged(nameof(CanPlay));

        /// <summary>磁盘写满已经弹过提示，别每秒弹一次。</summary>
        public bool SpaceWarned { get; set; }
    }
}
