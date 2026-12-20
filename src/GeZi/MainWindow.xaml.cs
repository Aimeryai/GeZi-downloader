// GeZi —— 多网盘下载器 (Multi-cloud downloader)

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;   // ToggleButton（续传列表的真复选框）
using System.Windows.Data;                  // Binding（同上）
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;   // RenderTargetBitmap（主题切换的双快照）
using System.Windows.Threading;
using GeZi.Core.Api;
using GeZi.DownloadEngine;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Services;
using System.Text.RegularExpressions;

// 所以这里必须 using —— WPF 项目不会自动带入。
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using SelectionMode = System.Windows.Controls.SelectionMode;
using MessageBox = System.Windows.MessageBox;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Run = System.Windows.Documents.Run;
using TextTrimming = System.Windows.TextTrimming;
// 加载态用到的类型与已有名称冲突，统一取别名
using DiagClock = System.Diagnostics.Stopwatch;
using GeZi.Providers;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using ShapePath = System.Windows.Shapes.Path;   // 避免与 System.IO.Path 撞名

namespace GeZi
{
    public partial class MainWindow : Window, IStoredCleanupHost
    {
        private readonly ObservableCollection<ShareFileItem> _files = new ObservableCollection<ShareFileItem>();

        // ⚠️ 批量入队时**必须**逐条 Add（走 AddTaskRows 的挂起开关），
        // 绝不能再用 DeferRefresh 包住一批 Add —— 那是非法用法，会抛
        private readonly ObservableCollection<TaskItem> _tasks = new ObservableCollection<TaskItem>();

        // 批量插入任务行期间挂起集合变更的副作用（空态/计数/待办落盘），
        // 由 AddTaskRows 在末尾统一同步一次。只影响这三项同步，不影响数据本身。
        private bool _suppressTaskSync;


        // 分类：全部 / 进行中（Queued+Downloading+Paused）/ 失败（Failed+Cancelled）/ 已完成
        private string _taskFilter = "all";

        private System.ComponentModel.ICollectionView _taskView;

        private readonly List<string> _pathList = new List<string>();

        private readonly Stack<string> _fidStack = new Stack<string>();


        // ---------------- 托盘 / 小窗 / 退出（2026-10-03） ----------------
        /// <summary>托盘图标（常驻通知区）。</summary>
        private TrayIcon _tray;

        /// <summary>悬浮小窗（按需创建，关掉后置空）。</summary>
        private MiniWindow _mini;

        /// <summary>小窗拖动中的坐标缓存（只在关闭时落盘一次，避免拖动时疯狂写配置）。</summary>
        private double _miniLeft, _miniTop;

        /// <summary>是否正在走"真退出"流程。</summary>
        private bool _exiting;

        /// <summary>托盘气泡只提示一次（首次隐藏时），之后不再打扰。</summary>
        private bool _trayHintShown;


        /// <summary>一个模式的导航快照。</summary>
        /// <remarks>
        /// 用户反馈：「解析完链接之后点击我的网盘再返回这里，发现还需要重新解析，
        /// 没有显示解析后的文件」。根因是 <see cref="OnModeChanged"/> **无条件**调 ResetNav()，
        /// 把 _files/_fidStack/_pathList 全清了，切回来时分享状态已经没了。
        /// 现在两种模式各自留一份快照，来回切换时**原样恢复**（连列表内容都不重新请求）。
        /// </remarks>
        private sealed class NavSnapshot
        {
            public List<ShareFileItem> Files = new List<ShareFileItem>();
            public string CurFid = "0";
            public List<string> FidStack = new List<string>();
            public List<string> PathList = new List<string>();
            public string PwdId;
            public string Stoken;
            public string StartFid;   // 分享进入目录（切模式再切回来不能丢）
        }


        /// <summary>「分享」模式与「我的网盘」模式各自的导航快照。</summary>
        private readonly NavSnapshot _shareNav = new NavSnapshot();

        private readonly NavSnapshot _driveNav = new NavSnapshot();


        /// <summary>文件列表的筛选视图 + 当前筛选词（空 = 不筛选）。</summary>
        private System.ComponentModel.ICollectionView _filesView;

        private string _fileFilter = "";


        /// <summary>是否正在加载目录。仅供皮肤层区分「加载中」与「真的空」两种状态 —— 不影响任何下载/请求逻辑。</summary>
        private volatile bool _loadingDir;


        /// <summary>正在用代码给设置控件赋值（LoadSettingsToUi）时为 true。</summary>
        private bool _applyingSettings;


        private readonly List<string> _pendingCleanupFids = new List<string>();

        private readonly object _cleanupLock = new object();


        /// <summary>当前登录账号状态（客户端、四家缓存、登录过期、容量显示态都归它）。</summary>
        private readonly PanAccount _panAccount = new PanAccount();

        /// <summary>当前分享会话（解析出的网盘/凭证/子目录/中转目录都归它）。</summary>
        private readonly ShareSession _share = new ShareSession();


        /// <summary>分享路径统一从这里取客户端（当前账号是夸克时就是 _panAccount.Client）。</summary>
        private QuarkClient ShareClient
        {
            get { return _share.Client ?? _panAccount.Client; }
        }


        /// <summary>「转存到自己网盘再取直链」这条路径该用哪个客户端（null = 当前分享不属于夸克系，没有转存这条路）。</summary>
        private QuarkClient TransitClient
        {
            get
            {
                PanKind kind = ShareMode ? _share.Kind : _panAccount.ActiveKind;
                if (kind != PanKind.Quark && kind != PanKind.Uc)
                    return null;
                var c = ShareMode ? ShareClient : _panAccount.Client;
                // 🚨 2026-12-04（T19）：未登录时必须返回 null。
                if (c == null || string.IsNullOrEmpty(c.CookieStr))
                    return null;
                return c;
            }
        }


        /// <summary>「我的网盘」切换的**序号**：每次点一家网盘就 +1。</summary>
        private int _panSwitchSeq;


        /// <summary>串行化网盘切换：同一时刻只允许一个切换在跑，避免两个切换互相改状态。</summary>
        private readonly SemaphoreSlim _panSwitchGate = new SemaphoreSlim(1, 1);


        /// <summary>下一次重建「我的网盘」切换条时，滑块要不要走滑动动画。</summary>
        private bool _panThumbAnimate;


        /// <summary>当前登录账号的展示名（"夸克网盘" / "UC网盘" / "阿里云盘" / "迅雷云盘"）。</summary>
        private string ActivePanDisplayName
        {
            get
            {
                switch (_panAccount.ActiveKind)
                {
                    case PanKind.Uc: return "UC网盘";
                    case PanKind.Aliyun: return "阿里云盘";
                    case PanKind.Xunlei: return "迅雷云盘";
                    default: return "夸克网盘";
                }
            }
        }


        /// <summary>当前账号是不是"夸克系"（夸克 / UC）—— 决定自有网盘走 _panAccount.Client 还是 _panAccount.OwnProvider。</summary>
        private bool OwnIsQuarkLike
        {
            get { return !GeZi.Core.Support.LinkRoutePolicy.IsProviderKind(_panAccount.ActiveKind); }
        }


        // ⚠️ 原来这里有一个 CanBrowseOwnDrive 属性（判断当前账号能否浏览自有网盘）。


        /// <summary>这条下载「来自哪家网盘」—— 分享下载看 _share.Kind，自有网盘下载看 _panAccount.ActiveKind。</summary>
        private PanKind DownloadPanKind
        {
            get { return ShareMode ? _share.Kind : _panAccount.ActiveKind; }
        }


        /// <summary>下载时该带的 Referer（null = 用下载器默认的夸克 Referer）。</summary>
        private string OwnDownloadReferer
        {
            get { return DownloadRefererFor(DownloadPanKind); }
        }


        // ---------------- 按网盘取下载头（两处共用，别各写一份） ----------------

        /// <summary>按网盘取下载 Referer。</summary>
        internal static string DownloadRefererFor(PanKind kind)
        {
            return PanClientProfile.For(kind).Referer;
        }


        /// <summary>按网盘取下载 User-Agent（与取链同族同版本）。</summary>
        internal static string DownloadUserAgentFor(PanKind kind)
        {
            return PanClientProfile.For(kind).DownloadUserAgent;
        }


        /// <summary>按网盘取下载 Origin。</summary>
        internal static string DownloadOriginFor(PanKind kind)
        {
            return PanClientProfile.For(kind).Origin;
        }


        /// <summary>按网盘取下载数据面的**额外请求头**（Sec-Ch-Ua / Sec-Fetch-* / Accept-Language 等）。</summary>
        internal static Dictionary<string, string> DownloadExtraHeadersFor(PanKind kind)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            PanClientProfile.ApplyHeaders(kind, d);
            // Cookie / Origin / Accept / User-Agent 由调用方单独设置，别在这里重复。
            d.Remove("Cookie");
            return d;
        }


        /// <summary>下载数据面是否走 OpenSSL 桥。</summary>
        /// <remarks>
        /// 2026-12-20：改成永远 false。实测（直连、完整头、POST 分享解析）SChannel 对
        /// pan.quark.cn / pc-api.uc.cn 都能完成握手并拿到业务 JSON，原来「只有 UC 需要」
        /// 的依据已经失效。保留方法是为了出问题时一行改回 true。
        /// </remarks>
        internal static bool DownloadUseOpenSslFor(PanKind kind)
        {
            return false;
        }


        /// <summary>2026-11-04：拼「源文件指纹」，写进 .geziresume，用于识别 「同一目标路径换成了另一个源文件」。</summary>
        /// <param name="size">源文件字节数（网盘接口给的，0 表示未知）。</param>
        /// <param name="panKind">源文件所在网盘（PanKind 的整数值）。</param>
        /// <param name="fid">源文件在网盘上的 fid（为空则退回只用前两项）。</param>
        /// <remarks>
        /// 实现放在 <see cref="GeZi.Core.Support.SourceKey"/>（Core 层），
        /// 因为**自检项目不引用 WPF 主项目**，放这里它测不到。
        /// 这里只做一层转发，保证 UI 侧调用点不用改。
        /// </remarks>
        internal static string BuildSourceKey(long size, int panKind, string fid)
        {
            return GeZi.Core.Support.SourceKey.Build(size, panKind, fid);
        }


        /// <summary>下载任务该带的 User-Agent。</summary>
        private string OwnDownloadUserAgent
        {
            get { return DownloadUserAgentFor(DownloadPanKind); }
        }


        /// <summary>下载任务该带的 Origin，必须与 同源。</summary>
        private string OwnDownloadOrigin
        {
            get { return DownloadOriginFor(DownloadPanKind); }
        }


        /// <summary>下载数据面是否走 OpenSSL 桥。</summary>
        private bool OwnDownloadUseOpenSsl
        {
            get { return DownloadUseOpenSslFor(DownloadPanKind); }
        }


        /// <summary>下载任务该带的 Cookie。</summary>
        private string DownloadCookie
        {
            get
            {
                // 不能只看 ShareMode —— 自有网盘下阿里时 _panAccount.Client 是 null，
                PanKind kind = DownloadPanKind;
                if (kind == PanKind.Aliyun || kind == PanKind.Xunlei) return "";
                // ⚠️ 用 ShareClient 而不是 _panAccount.Client：UC 分享时真正取链的客户端是
                var c = ShareMode ? ShareClient : _panAccount.Client;
                return c != null ? c.CookieStr : "";
            }
        }


        /// <summary>当前是否**已经登录了某个账号**（四家任意一家）。</summary>
        private bool IsLoggedInAny
        {
            get { return OwnIsQuarkLike ? _panAccount.Client != null : _panAccount.OwnProvider != null; }
        }


        /// <summary>当前分享是否由**独立 provider**（阿里 / 迅雷）承载。</summary>
        private bool UsesProvider
        {
            get { return LinkRoutePolicy.IsProviderKind(_share.Kind); }
        }


        private string _curFid = "0";

        /// <summary>设置对象的所有权在 SettingsAccess；这里只是转发，setter 必须真写回去。</summary>
        private readonly SettingsAccess _settingsAccess = new SettingsAccess();

        private AppSettings _settings { get => _settingsAccess.Current; set => _settingsAccess.Current = value; }

        private DownloadScheduler _scheduler;


        /// <summary>直链短时缓存（TTL 600s），避免重复取链触发夸克限流。</summary>
        private readonly LinkCache _linkCache = new LinkCache();

        /// <summary>自动慢速重试的扫描定时器（30 秒一轮，判据在 AutoRetryPolicy）。</summary>
        private System.Windows.Threading.DispatcherTimer _autoRetryTimer;

        /// <summary>每个目标路径已经自动重试过几轮。</summary>
        private readonly System.Collections.Generic.Dictionary<string, int> _autoRetryRoundsByDest
            = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>直链缓存的**唯一**访问入口：每次读写前把当前账号指纹同步给缓存。</summary>
        private LinkCache LinkCacheForAccount
        {
            get
            {
                _linkCache.Scope = DirCacheAccountTag;
                return _linkCache;
            }
        }

        /// <summary>2026-11-21：一旦确认「取多次也拿不到不同的直链」，本轮就不再尝试建池。</summary>
        private bool _altLinksUnavailable;


        // ---------------- 「入队」可终止（2026-10-11） ----------------

        /// <summary>当前「入队」流程的取消源。</summary>
        private CancellationTokenSource _enqueueCts;


        /// <summary>正在显示「入队中」的那个按钮（终止时用来改文案）。</summary>
        private Button _enqueueBusyBtn;


        // ---------------- 剪贴板自动解析（2026-10-08） ----------------

        /// <summary>剪贴板监听注册在哪个窗口句柄上（IntPtr.Zero = 没注册）。</summary>
        private IntPtr _clipboardHookHwnd;


        /// <summary>「跨进程激活消息钩子 + 剪贴板监听」已经挂在哪个窗口句柄上 （IntPtr.Zero = 还没挂）。</summary>
        private IntPtr _hooksOnHwnd;


        /// <summary>上一次因剪贴板自动解析处理过的分享 ID。</summary>
        private string _clipboardLastPwdId;


        /// <summary>从剪贴板文本里圈出候选 URL 的正则。</summary>
        private static readonly Regex ClipboardUrlRx =
            new Regex(@"https?://[^\s""'<>）】\]]+", RegexOptions.Compiled);


        /// <summary>剪贴板文本超过这么多字符就**不看**（约 2 万字符）。</summary>
        private const int MaxClipboardScanChars = 20000;


        private bool ShareMode => ShareModeRadio.IsChecked == true;


        // ---------------- 单次处理文件数提醒 ----------------
        private const int ConfirmThreshold = 100;   // 超过该数量时先弹确认（软提醒）


        public MainWindow()
        {
            InitializeComponent();

            // 2026-12-04：现场诊断探针（UI 卡顿/慢操作/资源曲线）。
            // 必须在 InitializeComponent 之后启动：它要拿 UI 线程的 Dispatcher。
            DiagProbe.Sink = LogDetail;
            DiagProbe.Start(Dispatcher);
            FileList.ItemsSource = _files;
            // 当前目录的筛选视图（名称包含关键字才显示）。空关键字 = 全部显示。
            _filesView = System.Windows.Data.CollectionViewSource.GetDefaultView(_files);
            _filesView.Filter = o =>
            {
                var f = o as ShareFileItem;
                if (f == null) return false;
                var w = _fileFilter ?? "";
                return w.Length == 0 ||
                       (f.Name ?? "").IndexOf(w, StringComparison.CurrentCultureIgnoreCase) >= 0;
            };
            // 用 ICollectionView 包一层：分类 Tab 切换时只 Refresh 过滤器，不动数据源
            _taskView = System.Windows.Data.CollectionViewSource.GetDefaultView(_tasks);
            _taskView.Filter = TaskFilterPredicate;
            // 任务列表按「网盘」分组（用户要求：第一级是网盘，网盘之下才是任务）。
            _taskView.GroupDescriptions.Add(
                new System.Windows.Data.PropertyGroupDescription("PanGroup"));
            // ⚠️ 这里的个数必须与 MainWindow.xaml 里 ListBox.GroupStyle 的个数**相等**，
            // 比在这里挂 ValueConverter 简单，也不会踩绑定失败静默回落的坑。
            _taskView.GroupDescriptions.Add(
                new System.Windows.Data.PropertyGroupDescription("TaskGroupName"));
            TaskList.ItemsSource = _taskView;
            ShareModeRadio.IsChecked = true;

            // 侧栏导航（ListBox）与内容区（TabControl）的初始对齐。
            UpdateAccountCard(null, 0, 0);
            // 否则账号列表会出现「有账号但没一个在用」的中间态。
            // 失败不抛（档案属于锦上添花，不能挡住启动）。
            try { AccountStore.EnsurePrimaryFlags(); } catch { }
            // 2026-12-06：收敛阿里/迅雷的历史重复档案（同一昵称只留一份）。
            // 旧版每次续期都会把同一个账号建成新档案，用户实测阿里目录里堆了 6 份。
            try
            {
                int dup = AccountStore.DedupeAllProviderAccounts();
                if (dup > 0)
                    LogDetail("[账号] 启动时收敛了 " + dup + " 份重复的阿里/迅雷档案");
            }
            catch { /* 收敛失败只是多留几份历史档案，不影响登录 */ }
            NavList.SelectedIndex = 0;
            Tabs.SelectedIndex = 0;
            Tabs.SelectionChanged += OnTabsSelectionChanged;

            // 窗口句柄一（重）建好，就把「跨进程激活消息钩子 + 剪贴板监听」挂上去。
            SourceInitialized += (s, e) => AttachWindowHooks();

            // 空状态提示：集合有变化就同步一次可见性。
            _files.CollectionChanged += (s, e) => RequestUpdateEmptyStates();

            // 文件列表快滑到底部时继续加载下一页（分页逻辑见 LoadDirAsync / LoadMoreItems）。
            FileList.AddHandler(System.Windows.Controls.ScrollViewer.ScrollChangedEvent,
                new System.Windows.Controls.ScrollChangedEventHandler(OnFileListScrollChanged));
            _tasks.CollectionChanged += (s, e) =>
            {
                // 批量插入期间由 AddTaskRows 挂起，末尾统一同步一次，避免 N 次 O(n) 重算。
                if (_suppressTaskSync) return;
                UpdateEmptyStates();
                // 任务增删后同步分类 Tab 的计数（"共 N 条"）
                UpdateTaskFilterCounts();
                // 任务被移出列表时必须同步「未完成任务」记录，
                // 否则删掉的任务下次启动还会被当成可续传任务弹出来。
                SyncPending();
            };
            // 筛选视图变化也要刷新（筛选后可能一条都不剩）
            _filesView.CollectionChanged += (s, e) => UpdateEmptyStates();

            // 日志攒批刷新器：把高频日志合并成一次 UI 写入（见 Log 的注释）。
            // 用 Background 优先级 —— 让进度条等更要紧的 UI 更新先跑。
            _logFlushTimer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromMilliseconds(LogFlushMs),
                System.Windows.Threading.DispatcherPriority.Background,
                (s, e) => FlushLogs(),
                Dispatcher);
            _logFlushTimer.Start();

            // 🚨 2026-11-03：日志清理定时器（每 6 小时一次）。
            _logPurgeTimer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromHours(6),
                System.Windows.Threading.DispatcherPriority.Background,
                (s, e) => { try { LogStore.PurgeOldLogs(); } catch { /* LogStore.PurgeOldLogs 内部整段 try/catch（每份文件的占用/权限也都单独跳过），不会外抛；6 小时后的下一次 Tick 会重试。 */ } },
                Dispatcher);
            _logPurgeTimer.Start();

            // 全局未处理异常也灌进界面日志（见 App.LogFatal）。
            App.LogSink = (text, detail) => EnqueueLog(text, detail);

            // 把上次关闭前的日志灌回来（2026-10-26 用户诉求「退出重进不丢」）。
            RestoreLogFromDisk();

            // ---- 保活：下载期间阻止系统空闲睡眠 ----
            _sleepGuardTimer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromSeconds(SleepGuardTickSec),
                System.Windows.Threading.DispatcherPriority.Background,
                (s, e) => RefreshSleepGuard(),
                Dispatcher);
            _sleepGuardTimer.Start();

            // ---- 停滞指示：卡住时界面必须自己说出来 ----
            _stallTickTimer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromSeconds(StallTickSec),
                System.Windows.Threading.DispatcherPriority.Background,
                (s, e) => RefreshStallIndicators(),
                Dispatcher);
            _stallTickTimer.Start();
            // 把保活的状态变化写进日志 —— 用户能看到"为什么电脑没睡"（不做开关，但保留知情权）。
            SleepGuard.Log = Log;

            // 11 个任务就是每分钟 130+ 行，把"开始/完成/失败"这些真正有用的行全冲掉了
            // 自动慢速重试：失败满 3 分钟后自己再试一轮，最多 2 轮。
            _autoRetryTimer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromSeconds(30),
                System.Windows.Threading.DispatcherPriority.Background,
                (s2, e) => RunAutoRetryPass(),
                Dispatcher);
            _autoRetryTimer.Start();

            _progressLogTimer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromSeconds(ProgressLogSec),
                System.Windows.Threading.DispatcherPriority.Background,
                (s2, e2) => LogAggregateProgress(),
                Dispatcher);
            _progressLogTimer.Start();

            // 定时刷容量（用户要求）。与保活心跳同频 5 分钟 —— 下载会改变已用空间，
            // 光靠启动那一次拉取，卡片上的容量会一直是旧的。
            _capacityTimer = new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromSeconds(CapacityRefreshSec),
                System.Windows.Threading.DispatcherPriority.Background,
                (s3, e3) => OnCapacityTick(),
                Dispatcher);
            _capacityTimer.Start();

            _settings = SettingsStore.Load();

            // 2026-12-06：左下角小贴士（一行轮换 + 可关闭）。
            InitTips();

            // 必须晚于 _settings：AutoClean 判据与 LoadStoredJournal 都依赖设置已就绪。
            QuarkClient.Diag = msg => LogDetail(msg);

            _cleanupService = new StoredCleanupService(this);

            // 2026-11-21：h2 通道的默认值从「只有环境变量」改成「配置文件」。
            GeZi.DownloadEngine.Models.H2Switch.ConfiguredDefault = _settings.UseH2;

            // 但那个类不依赖 UI，只能通过这个回调把话传到日志面板，否则用户
            HistoryStore.LogSink = msg =>
            {
                try { Log(msg); } catch { /* LogSink 是给 HistoryStore 这类无 UI 依赖的类回调用的，契约要求绝不抛；Log 走 EnqueueLog，链路自身已兜底。 */ }
            };
            AdvisorStore.LogSink = msg =>
            {
                try { Log(msg); } catch { /* 同上：AdvisorStore 的提示走 Log→EnqueueLog，自带 try/catch；丢一行界面日志不影响风控建议的采集。 */ }
            };
            FavoriteStore.LogSink = msg =>
            {
                try { Log(msg); } catch { /* 同上：FavoriteStore 的提示走 Log→EnqueueLog；收藏数据的读写不依赖这条提示。 */ }
            };
            // 2026-12-04：续传文件的读写失败原来全是裸 catch ——
            GeZi.DownloadEngine.Resume.FileResumeStore.LogSink = msg =>
            {
                try { LogDetail(msg); } catch { /* LogDetail 直接转 EnqueueLog（自带 try/catch）；续传存储的这条提示丢了只是少一行详细日志，续传文件本身由 FileResumeStore 自己兜底。 */ }
            };
            // 夸克/UC 的重试与限流排队：为什么「今天这家特别慢」，这几行能直接回答。
            GeZi.Providers.Quark.QuarkSession.DiagSink = msg =>
            {
                try { LogDetail(msg); } catch { /* LogDetail 走 EnqueueLog 已兜底；夸克会话的诊断行丢了不影响重试与限流排队。 */ }
            };
            // 阿里/迅雷批量取链的部分失败（并发化后失败被隔离，不能变成静默）。
            GeZi.Providers.Aliyun.AliyunClient.DiagSink = msg =>
            {
                try { LogDetail(msg); } catch { /* LogDetail 走 EnqueueLog 已兜底；阿里批量取链的部分失败仍由调用点自己上报，不靠这条 sink。 */ }
            };
            GeZi.Providers.Xunlei.XunleiClient.DiagSink = msg =>
            {
                try { LogDetail(msg); } catch { /* LogDetail 走 EnqueueLog 已兜底；迅雷诊断行丢了不影响取链与 captcha 流程。 */ }
            };

            // 迅雷取码器与「内嵌登录」窗口共用 profile-xunlei（deviceid 必须一致，
            // 不能换目录），而 WebView2 不允许同一用户数据目录开两个环境。
            XunleiCaptchaFetcher.IsBlocked = () => _panWebLoginOpen;

            // 迅雷的 captcha 和「签发它的那台设备」是绑定的：配置文件里存的设备号
            XunleiCaptchaFetcher.DeviceIdSink = dev =>
            {
                try
                {
                    if (string.IsNullOrEmpty(dev) || _settings == null)
                        return;
                    if (string.Equals(_settings.XunleiWebDeviceId, dev, StringComparison.Ordinal))
                        return;
                    _settings.XunleiWebDeviceId = dev;
                    SettingsStore.Save(_settings);
                }
                catch
                {
                    // SettingsStore.Save 内部从不外抛（失败只记 LastError）；设备号回写失败只是下次启动仍拿旧 deviceid 试错，captcha 会重新申请。
                }
            };

            // 🚨 2026-12-03（T03）：上次因不可写被降级的目录，如果现在恢复可写就切回去。
            //    降级只应影响那一次运行，不能把用户选的目录永久换掉。
            if (!string.IsNullOrEmpty(_settings.OutDirFallbackFrom)
                && Util.IsWritable(_settings.OutDirFallbackFrom))
            {
                Log("原下载目录已恢复可写，切回: " + _settings.OutDirFallbackFrom);
                _settings.OutDir = _settings.OutDirFallbackFrom;
                _settings.OutDirFallbackFrom = "";
                SettingsStore.Save(_settings);
            }

            // 确定一个「真正可写」的下载目录：已保存的 → 真实下载目录 → 本地应用数据目录 → 程序目录
            string resolved = null;
            string[] candidates =
            {
                _settings.OutDir,
                Path.Combine(Util.GetDownloadsFolder(), "鸽子下载"),
                Util.GetLocalAppDataDir(),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Downloads"),
            };
            // 表现是「降级成功、下到一半磁盘满」，比一开始就失败更难排查。
            resolved = GeZi.Core.Support.OutDirFallbackRules.Pick(
                candidates,
                c => Util.IsWritable(c),
                c => FreeSpaceOn(c));

            if (resolved == null)
                resolved = Util.GetLocalAppDataDir();

            if (!string.Equals(resolved, _settings.OutDir, StringComparison.OrdinalIgnoreCase))
            {
                // 记住原目录，下次启动若恢复可写就自动切回（T03）。
                if (!string.IsNullOrEmpty(_settings.OutDir))
                    _settings.OutDirFallbackFrom = _settings.OutDir;
                _settings.OutDir = resolved;
                SettingsStore.Save(_settings);
                Log("下载目录不可写（可能是 Windows「受控文件夹访问」拦截），已临时改用: " + resolved
                    + "（原目录已保留，恢复可写后下次启动会切回）");
            }

            _scheduler = new DownloadScheduler(EffectiveConcurrentTasks());
            _scheduler.Log = LogFromWorker;
            _scheduler.Diagnostics = OnDiagnostics;
            ApplyFusionSettingsToScheduler();
            LoadSettingsToUi();
            // 捕获点 1/4：设置回填完、目录可写兜底跑完之后建第一版策略。
            RebuildPolicy();

            // 🚨 启动标记（2026-12-05 用户要求）：每次启动第一行就能确认
            try
            {
                int tier = GeZi.Core.Support.SpeedTier.Normalize(_settings.SpeedTier);
                int tierCeil = GeZi.Core.Support.SpeedTier.Ceiling(tier);
                int pool = GeZi.Core.Support.ConcurrencyBudget.ForExplicit(
                    tierCeil, EffectiveConcurrentTasks());
                LogDetail("启动 GeZi " + typeof(MainWindow).Assembly.GetName().Version
                    + "，档位 " + GeZi.Core.Support.SpeedTier.Name(tier)
                    + "（单任务 " + tierCeil + "），同时下载 " + EffectiveConcurrentTasks()
                    + "，全局并发池 " + (pool > 0 ? pool.ToString() : "自动")
                    + "，日志 " + LogStore.FilePath);
            }
            catch
            {
                // 启动标记失败不影响启动（LogStore.FilePath 求值异常时只是少一行）
            }

            // 同时用**上次落盘的版本号**恢复红点状态 —— 红点必须跨会话保持，
            // 否则用户重启一次、红点就没了（而本次可能因节流根本没去查）。
            UpdateService.Attach(_settings);

            // 加载完成后再提示未完成任务（此时窗口已就绪，弹窗才有 Owner）
            Loaded += (s, e) =>            {
                // 账号库的日志接进主日志（初始化/迁移/镜像失败的可见入口）。
                AccountMirror.Log = Log;

                // 预热账号库：首次启动把旧档案迁进来（幂等），也让「库打不开」尽早出现在日志里，
                // 而不是等用户点账号列表时才发现。
                try { var unusedRepo = AccountMirror.Repository; } catch { }

                // 🚨 小屏笔记本（1366×768，工作区约 728 高）上 XAML 里写死的
                try { FitToWorkArea(); } catch { }

                // 根因在单实例激活逻辑（见 App.ActivateExistingInstance），这里再兜一道：
                try
                {
                    if (!IsVisible) Show();
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                }
                catch
                {
                    // 启动时强制显示/激活只是姿态兜底；失败时从托盘双击仍能拉起窗口（RestoreFromTray 是独立实现）。
                }

                // 先启动分片清扫（后台线程），再弹续传询问 ——
                StartPartsSweep();

                // 🚨🚨 2026-11-01 修复「重启后续传不动、账号一直显示未登录」：
                // 🚨🚨 2026-11-01 又一个坑（本次实测抓到）：
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                    new Action(() =>
                    {
                        _ = ShowPendingAfterLoginAsync();
                    }));

                // 顺手把「未完成 N」入口点亮（不弹窗，只是让入口在页签行右侧可见）。
                try { RefreshPendingEntry(); } catch { }

                // 🚨 2026-12-05：这里原来是 BeginInvoke(delegate, priority) —— 命中
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                    new Action(async () =>
                    {
                        try
                        {
                            // 先用落盘结论提示：节流挡的是网络请求，不该把「已知有新版本」一起挡掉
                            // （2026-12-06 用户反馈：十分钟内重启过一次，就再也没见过更新提示）。
                            NotifyCachedUpdateIfAny();
                            await UpdateService.RunStartupCheckAsync(_settings, OnUpdateFound);
                        }
                        catch (Exception ex)
                        {
                            // 启动检查必须静默（不弹窗，理由见 UpdateService），但要落一条 Detail：
                            // 更新提示长期不出现时，这是唯一能查的线索。
                            LogDetail("[更新] 启动检查失败: " + ex.GetType().Name + " " + ex.Message);
                        }
                    }));

                // ⚠️ **必须放在 Loaded 里**：它要拿窗口句柄（HWND），
                ApplyWindowRoundedCorners();

                // ⚠️ 也必须在 Loaded 里：NotifyIcon 需要一个窗口句柄来收任务栏消息，
                InitTray();

                // 「再点一次 exe 把窗口拉起来」的消息钩子、以及
            };

            // ⚠️ 顺序不能乱：旧版本只认识夸克/UC，用户升级后旧 Cookie 仍在，
            // 所以这两家必须排在前面，保持"升级后行为不变"。
            {
                // 启动时要先打开的那一家：
                PanKind want = _settings.LastBrowsePanKind >= 0
                    ? (PanKind)_settings.LastBrowsePanKind
                    : (_settings.ActivePanKind == (int)PanKind.Uc ? PanKind.Uc
                        : _settings.ActivePanKind == (int)PanKind.Aliyun ? PanKind.Aliyun
                        : _settings.ActivePanKind == (int)PanKind.Xunlei ? PanKind.Xunlei
                        : PanKind.Quark);

                var order = new List<PanKind>
                {
                    want,
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
                };

                // 🚨 2026-12-13：账号档案（<c>accounts\<网盘>\*.xml</c>）才是「记住的账号」，
                //   登录态另存于配置。用户删掉档案后配置里的 Cookie 还在，界面就继续显示
                //   「已登录 + 上次的昵称」，而那份 Cookie 往往早已失效 —— 真正浏览/下载时才报未登录。
                //   这里**逐家**校正：这家有凭证、但这家的账号目录一个档案都没有 → 视为这家账号已被删，
                //   清掉这家凭证并按未登录走。只删某一家、或某家里只删一个账号（还有别的档案）都不受影响。
                bool archivesTrimmed = false;
                foreach (var k in new[] { PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei })
                {
                    try
                    {
                        if (!HasPanCredential(k) || AccountStore.LoadAll(k).Count > 0)
                            continue;
                        switch (k)
                        {
                            case PanKind.Quark:
                                _settings.Cookie = "";
                                break;
                            case PanKind.Uc:
                                _settings.UcCookie = "";
                                break;
                            case PanKind.Aliyun:
                                _settings.AliyunRefreshToken = "";
                                _settings.AliyunAccessToken = "";
                                _settings.AliyunDeviceId = "";
                                _settings.AliyunDevicePrivateKey = "";
                                break;
                            case PanKind.Xunlei:
                                _settings.XunleiPanToken = "";
                                _settings.XunleiWebRefreshToken = "";
                                _settings.XunleiRefreshToken = "";
                                break;
                        }
                        archivesTrimmed = true;
                        Log("账号档案已不存在，已按未登录处理：" + k + "（需要时请重新登录）");
                    }
                    catch
                    {
                        // 档案目录读不到时不动凭证：宁可显示得保守，也不能凭空把登录态清掉。
                    }
                }
                if (archivesTrimmed)
                {
                    _settings.Who = "";
                    _settings.AvatarUrl = "";
                    _settings.CurrentAccountKey = "";
                    SettingsStore.Save(_settings);
                }

                PanKind pick = PanKind.Quark;
                string cred = null;
                var seen = new HashSet<PanKind>();
                foreach (var k in order)
                {
                    if (!seen.Add(k)) continue;      // 去重（第一项可能与后面的重复）
                    // 账号库优先：库里这家网盘的主账号就是「上次真正在用的那个」。
                    // 库不可用 / 没记录时，下面每个分支再回退旧配置。
                    string c = AccountMirror.PrimarySecret(k);
                    switch (k)
                    {
                        case PanKind.Uc:
                            if (string.IsNullOrEmpty(c)) c = _settings.UcCookie;
                            break;
                        case PanKind.Aliyun:
                            // 优先可续期的 refresh_token；网页只给过短期令牌时退回 access_token。
                            if (string.IsNullOrEmpty(c))
                            {
                                c = !string.IsNullOrEmpty(_settings.AliyunRefreshToken)
                                    ? "rt:" + _settings.AliyunRefreshToken
                                    : (!string.IsNullOrEmpty(_settings.AliyunAccessToken)
                                        ? "at:" + _settings.AliyunAccessToken
                                        : null);
                            }
                            break;
                        case PanKind.Xunlei:
                            // 🚨 2026-11-01 修复：原来只取 XunleiPanToken（两小时寿命的 access_token），
                            // 一旦过期就必须重新登录 —— 哪怕手里明明有能续期的 refresh_token。
                            if (string.IsNullOrEmpty(c))
                            {
                                c = !string.IsNullOrEmpty(_settings.XunleiPanToken)
                                    ? _settings.XunleiPanToken
                                    : (!string.IsNullOrEmpty(_settings.XunleiWebRefreshToken)
                                        ? "xlrt:" + _settings.XunleiWebRefreshToken
                                        : (!string.IsNullOrEmpty(_settings.XunleiRefreshToken)
                                            ? "xlrt:" + _settings.XunleiRefreshToken
                                            : null));
                            }
                            break;
                        default:
                            if (string.IsNullOrEmpty(c)) c = _settings.Cookie;
                            break;
                    }
                    if (!string.IsNullOrEmpty(c))
                    {
                        pick = k;
                        cred = c;
                        break;
                    }
                }


                if (cred != null)
                {
                    _panAccount.ActiveKind = pick;
                    Log("正在自动登录（" + ActivePanDisplayName + "）…");
                    // 这期间卡片不能一直挂着"未登录" —— 用户会以为登录失败
                    UpdateAccountCard(string.IsNullOrEmpty(_settings.Who) ? null : _settings.Who, 0, 0);
                    LogDetail("正在校验登录态…");
                    // 记下这个任务：续传前要等它（见 EnsureClientForResumeAsync）。
                    _panAccount.StartupLoginTask = pick == PanKind.Aliyun || pick == PanKind.Xunlei
                        ? ApplyProviderLoginAsync(pick, cred)
                        : ApplyLoginAsync(cred, pick);

                    // 校验期间把下载按钮变灰并给出提示，完成后再解禁
                    //（用户反馈：刚进软件就点下载会直接 401）。
                    UpdateLoginPendingUi();
                    var loginTask = _panAccount.StartupLoginTask;
                    if (loginTask != null)
                    {
                        loginTask.ContinueWith(_ =>
                        {
                            try
                            {
                                Dispatcher.BeginInvoke(new Action(() =>
                                {
                                    try { UpdateLoginPendingUi(); } catch { /* UpdateLoginPendingUi 内部自己 try/catch，且每次调用都按 _panAccount.StartupLoginTask/IsLoggedInAny 现算；异常到不了这里。 */ }
                                }));
                            }
                            catch
                            {
                                // ContinueWith 在窗口已销毁时 BeginInvoke 会抛；跳过这一次 UI 刷新即可，登录任务本身已结束。
                            }
                        }, System.Threading.Tasks.TaskScheduler.Default);
                    }
                }
                else
                {
                    Log("未登录：可用「分享链接」模式下载公开分享，或到「登录」页扫码登录。");
                }
            }

            // 首屏必须主动刷一次空状态。
            UpdateEmptyStates();

            // 合并后的「暂停全部/恢复全部」按钮，Content 是代码里
            UpdatePauseAllButton(force: true);

            // 2026-11-02：关于页的版本号在启动时填一次（XAML 里是占位 "v?"）。
            try { RefreshAboutPage(); } catch { }
        }


        /// <summary>等登录就绪后再弹续传框（真正异步，异常不会静默）。</summary>
        private async Task ShowPendingAfterLoginAsync()
        {
            try
            {
                await WaitStartupLoginBeforePendingAsync().ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                LogDetail("等待登录态时出错（不影响弹窗）：" + ex.Message);
            }

            try
            {
                ShowPendingOnStartup();
            }
            catch (Exception ex)
            {
                // 弹窗失败必须留下痕迹，否则用户只看到「没弹」而无从排查。
                Log("未完成任务提示打开失败：" + ex.Message);
            }

            // 2026-12-04（T24）：孤儿续传记录只在「本轮任务清单已确定」之后才扫，
            // 否则会把还在恢复队列里的记录当成没人要的。全程后台线程 + 回收站。
            try { SweepOrphanResumeFiles(); } catch (Exception ex) { LogDetail("清理孤儿续传记录未执行：" + ex.Message); }
        }


        /// <summary>把主窗口收进当前工作区（已扣掉任务栏）。</summary>
        private void FitToWorkArea()
        {
            Rect wa = SystemParameters.WorkArea;
            if (wa.Width <= 0 || wa.Height <= 0) return;

            // 留一点边距，别贴着屏幕边缘（看起来像被挤住）。
            const double margin = 16;
            double maxW = Math.Max(640, wa.Width - margin * 2);
            double maxH = Math.Max(480, wa.Height - margin * 2);

            if (Width > maxW) Width = maxW;
            if (Height > maxH) Height = maxH;

            // 居中到工作区（WindowStartupLocation=CenterScreen 是按整屏算的，
            // 收小之后要重新摆一次，否则会偏向屏幕右上）。
            Left = wa.Left + (wa.Width - Width) / 2;
            Top = wa.Top + (wa.Height - Height) / 2;
        }


        // ---------------- 基础 ----------------

        /// <summary>待刷入 LogBox 的日志行（跨线程入队，UI 定时器出队）。</summary>
        /// <summary>日志队列溢出时只提示一次（见 EnqueueLog 的上限说明）。</summary>
        private int _logQueueOverflowNotified;

        private readonly System.Collections.Concurrent.ConcurrentQueue<LogLine> _logQueue =
            new System.Collections.Concurrent.ConcurrentQueue<LogLine>();


        /// <summary>一行日志：文本 + 是否"专业级"。</summary>
        private sealed class LogLine
        {
            public string Text;
            /// <summary>true = 专业级（点「详细」才显示）。</summary>
            public bool Detail;
            /// <summary>true = **只进诊断包**：连「详细」视图都不显示，只有 GeZi.log / 诊断包里有。</summary>
            public bool Trace;
        }


        /// <summary>全量日志历史（UI 线程独占访问）。</summary>
        private readonly List<LogLine> _logAll = new List<LogLine>();


        /// <summary>true = 显示全部（含专业级）；false = 只显示日常级。</summary>
        private bool _logVerbose;


        /// <summary>日志**视图**落后于内存历史 （需要下一次可见时整体重建）。</summary>
        private bool _logViewDirty;


        /// <summary>日志攒批刷新器。见 的注释。</summary>
        private System.Windows.Threading.DispatcherTimer _logFlushTimer;

        /// <summary>日志过期清理定时器（2026-11-03，每 6 小时跑一次 PurgeOldLogs）。</summary>
        private System.Windows.Threading.DispatcherTimer _logPurgeTimer;


        /// <summary>保活复查定时器：有任务活跃下载时阻止系统空闲睡眠。</summary>
        private System.Windows.Threading.DispatcherTimer _sleepGuardTimer;

        /// <summary>停滞指示灯定时器：任务卡住时引擎不再抛帧，靠它给速度那行补一个刷新节拍。</summary>
        private System.Windows.Threading.DispatcherTimer _stallTickTimer;


        /// <summary>停滞指示灯的节拍（秒）。</summary>
        /// <remarks>
        /// 只做一件事：对「正在下载但久无进展」的行触发一次 SpeedText 重算。
        /// 正常下载时这些行根本不进这次判断 —— 帧本身就够密，不需要额外节拍。
        /// </remarks>
        private const int StallTickSec = 1;


        /// <summary>保活复查间隔（秒）。30 秒足够——系统空闲睡眠的阈值通常是分钟级。</summary>
        private const int SleepGuardTickSec = 30;


        /// <summary>「无进展超时」（分钟）：任务处于 Downloading/Queued 但这么久没有前进， 就认定它**卡死**了，不再为它保活（让电脑照睡，下次启动会由 「未完成的任务」对话框提醒用户）。</summary>
        private const int SleepGuardStaleMinutes = 5;


        /// <summary>日志刷入 UI 的间隔（毫秒）。</summary>
        private const int LogFlushMs = 200;


        /// <summary>窗口隐藏到托盘时的日志刷新间隔（没人在看，降频省点 CPU）。</summary>
        private const int LogFlushMsHidden = 2000;


        /// <summary>LogBox 保留的最大行数（超出后从头砍）。</summary>
        /// <remarks>
        /// 加了"后台驻留"之后这条变得必要：以前关闭=退出，
        /// 日志最多活一次会话；现在窗口一收就能挂好几天，日志会**无限增长**，
        /// 既吃内存又让 TextBox 越来越卡（每次 AppendText 都要重排）。
        /// 2000 行足够回溯一次下载的完整过程，再多也没人翻。
        /// 🚨 但**别靠调小这个数来解决卡顿**：卡顿的真因是「满额后每 200ms 全量重建一次」，
        /// 行数调小只是让每次重建便宜一点，频率问题原封不动。
        /// 正解见 <c>TrimSweep</c> 与 <c>TrimLogLines</c> 的注释。
        /// </remarks>
        private const int LogMaxLines = 2000;

        /// <summary>日志框**最多渲染**多少行（2026-11-22，用户实测「切到详细卡两秒」）。</summary>
        private const int LogVisibleMaxLines = 800;

        /// <summary>上一次把日志整体重建进 LogBox 时 _logAll 的条数（2026-11-22）。</summary>
        private int _logRenderedCount;


        /// <summary>日志满额后**一次腾出多少行**（批量裁剪的步长）。</summary>
        private const int TrimSweep = 500;


        /// <summary>定时刷容量的间隔（秒）。</summary>
        private const int CapacityRefreshSec = 300;


        /// <summary>定时刷容量的定时器。</summary>
        private System.Windows.Threading.DispatcherTimer _capacityTimer;


        /// <summary>「总」进度日志的间隔（秒）。</summary>
        private const int ProgressLogSec = 10;


        /// <summary>进度汇总日志的定时器。</summary>
        private System.Windows.Threading.DispatcherTimer _progressLogTimer;


        /// <summary>上一行汇总日志的内容，用于去重（没变化就不重复打）。</summary>
        private string _lastProgressLog;


        // ---------------- 按钮「加载中」态 ----------------

        /// <summary>正在显示加载态的按钮。用于**拒绝重入**（防重复提交）。</summary>
        private readonly HashSet<Button> _busyButtons = new HashSet<Button>();


        /// <summary>加载态的最短显示时长（毫秒）。</summary>
        private const int MinBusyMs = UiBusy.MinBusyMs;


        // ---------------- 「入队」可终止（2026-10-11） ----------------

        /// <summary>「入队中」按钮的文案（按钮保持可点，再点一次即终止）。</summary>
        private const string EnqueueBusyText = "入队中";


        /// <summary>历史面板是不是开着（开关按钮与关闭逻辑都看它）。</summary>
        private bool HistoryOpen
        {
            get { return HistoryOverlay != null && HistoryOverlay.Visibility == Visibility.Visible; }
        }


        // ---------------- 目录分页 / 缓存（2026-10-09） ----------------

        /// <summary>界面里一次"露"多少条（用户要求 10）。</summary>
        private const int DirRevealSize = 10;


        /// <summary>一个目录已取到的内容 + 分页游标（缓存里存的就是它）。</summary>
        private sealed class DirCacheEntry
        {
            /// <summary>已取到的条目（已按"目录在前、文件在后"排好）。</summary>
            public List<ShareFileItem> Items = new List<ShareFileItem>();
            /// <summary>下一批要取接口的第几页。</summary>
            public int NextPage = 2;
            /// <summary>接口那边还有没有下一页。</summary>
            public bool HasMore;
            /// <summary>已经放进 _files 的条数。</summary>
            public int RevealCount;
        }


        /// <summary>目录缓存：缓存键 → 已取内容。</summary>
        private readonly Dictionary<string, DirCacheEntry> _dirCache =
            new Dictionary<string, DirCacheEntry>();


        /// <summary>当前目录对应的那一份缓存（没加载过时为 null）。</summary>
        private DirCacheEntry _curDir;


        /// <summary>目录加载的"代"：切目录后，旧的异步结果要作废（否则会覆盖新目录）。</summary>
        private int _dirLoadToken;


        /// <summary>正在取下一批（防重入：滚动事件会连发好几条）。</summary>
        private bool _dirLoadingMore;


        /// <summary>待算大小的文件夹**队列**（随"露出来"的条目增长）。</summary>
        private readonly List<ShareFileItem> _dirSizeQueue = new List<ShareFileItem>();


        /// <summary>队列是否正在被消费（空了就置回 false）。</summary>
        private bool _dirSizeRunning;


        /// <summary>本轮（同一次目录加载）还能发多少次请求。</summary>
        private int _dirSizeBudget;


        /// <summary>当前这轮目录大小扫描的取消源。</summary>
        private CancellationTokenSource _dirSizeCts;


        /// <summary>目录大小扫描的「代」：每次换目录/换网盘 +1，旧一代的后台任务必须整轮作废。</summary>
        private int _dirSizeGen;


        /// <summary>一轮目录大小扫描的**上下文快照**。</summary>
        private sealed class DirSizeScanContext
        {
            public int Gen;
            public bool ShareMode;
            public PanKind Kind;
            public string PwdId;
            public string Stoken;
            public string AccountTag;
        }


        /// <summary>本轮扫描的上下文；null = 还没有扫描。</summary>
        private DirSizeScanContext _dirSizeCtx;


        /// <summary>单次目录扫描的**请求预算**上限。</summary>
        /// <remarks>
        /// 递归求和是"每个子目录一次请求"。一个几千文件的分享可能展开成几百次请求 ——
        /// 既慢又容易踩到风控。所以给个预算，超了就停手（剩下的标成「—」而不是 0），
        /// 宁可少算也不要因为一个后台功能把接口打爆。
        /// </remarks>
        private const int DirSizeRequestBudget = 300;


        // ---------------- 目录路径条（面包屑，2026-10-08 改为可点击） ----------------

        /// <summary>面包屑的一节。</summary>
        private sealed class Crumb
        {
            /// <summary>显示名（第一段固定是「根目录」）。</summary>
            public string Name;
            /// <summary>这一层对应的 fid；点它就是要跳到这个目录。</summary>
            public string Fid;
            /// <summary>是不是当前所在层（当前层不做成链接）。</summary>
            public bool IsCurrent;
        }


        // ---------------- 连接数按文件大小比例分配 ----------------

        /// <summary>总连接预算。见 。</summary>
        private const int DownloadConnBudget = GeZi.DownloadEngine.ThreadAllocator.DefaultBudget;


        /// <summary>单个文件的最低连接数。见 。</summary>
        private const int MinThreadsPerFile = GeZi.DownloadEngine.ThreadAllocator.MinPerFile;


        /// <summary>内部信号：转存因网盘容量不足失败，请求上层降级到免转存。</summary>
        private sealed class CapacityDowngradeException : Exception
        {
            public CapacityDowngradeException() : base("网盘容量不足") { }
        }


        /// <summary>上次写入 pending 时的状态签名，用于避免高频重复写盘。</summary>
        private string _pendingSig;


        /// <summary>上次 看到的「任务状态分布」轻量指纹。</summary>
        private int _pendingLightSig = -1;


        /// <summary>「取链抑制」深度：&gt;0 表示正在顺次取链入队，此时抑制 pending 落盘。</summary>
        private int _pendingSuppress;

        /// <summary>抑制期间已跳过的次数；达到上限后强制落盘一次再清零。</summary>
        private int _pendingSkipped;

        /// <summary>抑制期间最多连续跳过几次（每 10 块 ≈ 300 个文件强制落一次）。</summary>
        private const int _pendingSkipLimit = 10;


        /// <summary>Job → 任务行的反查索引。</summary>
        private readonly System.Collections.Generic.Dictionary<DownloadJob, TaskItem> _taskByJob
            = new System.Collections.Generic.Dictionary<DownloadJob, TaskItem>();


        /// <summary>扫一遍失败任务，到点就自动重来一轮（见 ）。</summary>
        private void RunAutoRetryPass()
        {
            try
            {
                if (_tasks.Count == 0) return;

                DateTime now = DateTime.UtcNow;
                // 先快照：ResumePendingBatchAsync 会改动 _tasks，边遍历边改会抛。
                var candidates = new List<TaskItem>();
                foreach (var t in _tasks)
                {
                    if (t == null || t.State != JobState.Failed || t.Job == null) continue;
                    if (t.FailedAtUtc == DateTime.MinValue) continue;

                    bool retryable = GeZi.Core.Support.RetryPolicy.IsRetryableFailure(t.Error);
                    var since = now - t.FailedAtUtc;
                    int rounds;
                    if (!_autoRetryRoundsByDest.TryGetValue(t.Job.Dest ?? "", out rounds))
                        rounds = 0;
                    if (!GeZi.Core.Support.AutoRetryPolicy.ShouldRetry(retryable, rounds, since))
                        continue;

                    candidates.Add(t);
                }

                foreach (var t in candidates)
                {
                    string key = t.Job.Dest ?? "";
                    int rounds;
                    if (!_autoRetryRoundsByDest.TryGetValue(key, out rounds))
                        rounds = 0;
                    // 记账表只增不减会随「失败→重试→再失败」缓慢膨胀：超过 500 条整体清空，
                    // 代价只是丢弃的旧记录重新从第 1 轮算起（安全侧）。
                    if (_autoRetryRoundsByDest.Count > 500)
                        _autoRetryRoundsByDest.Clear();
                    _autoRetryRoundsByDest[key] = rounds + 1;

                    LogDetail("[自动重试] " + t.Name + " 第 " + (rounds + 1) + "/"
                        + GeZi.Core.Support.AutoRetryPolicy.MaxRounds
                        + " 次（" + (int)(now - t.FailedAtUtc).TotalSeconds + " 秒前失败："
                        + (t.Error ?? "原因未知") + "）。进度会从断点继续。");
                    RetryFailedTask(t);
                }
            }
            catch (Exception ex)
            {
                // 自动重试是兜底，不能因为它自己出错影响下载
                try { LogDetail("[自动重试] 本轮扫描失败: " + ex.GetType().Name + " " + ex.Message); } catch { }
            }
        }

        /// <summary>上次刷新「暂停全部/恢复全部」按钮时用的状态签名，避免每帧重建 Content。</summary>
        private string _pauseAllSig;


        // ---------------- 启动时的未完成任务提示 ----------------

        // ---------------- 诊断面板 ----------------

        /// <summary>最近一次诊断快照（按任务名分组，最新的覆盖）。</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DiagnosticsSnapshot>
            _diagLatest = new System.Collections.Concurrent.ConcurrentDictionary<string, DiagnosticsSnapshot>(
                StringComparer.OrdinalIgnoreCase);

        // 2026-11-02：诊断面板 UI 已删除，_diagWindow 字段随之移除。


        // 2026-11-02：DiagRow 随诊断面板一起删除。


        /// <summary>续传对话框里的一行（带勾选）。</summary>
        private sealed class PendingRow : INotifyPropertyChanged
        {
            public PendingTask Task { get; }
            private bool _checked;
            public bool IsChecked
            {
                get => _checked;
                set { _checked = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked))); }
            }
            public string Display { get; }

            /// <summary>文件名（行模板的主文本）。</summary>
            public string FileName { get; }

            /// <summary>副文本：文件大小。</summary>
            public string SubText { get; }

            /// <summary>纯文件大小（行模板右侧用；工具提示里仍用 SubText 的完整说明）。</summary>
            public string SizeText { get; }

            /// <summary>右侧状态标记：不可续传时显示 ResumePolicy 给的徽章文字，否则空串。</summary>
            public string BadgeText { get; }

            // ---- 2026-11-05：按日期分组（今天 / 昨天 / 更早）----

            /// <summary>分组标题（界面 GroupStyle 显示这一行）。</summary>
            public string DateGroup { get; }

            /// <summary>分组排序键：今天 0 / 昨天 1 / 同年更早 2 / 跨年或未知 3。</summary>
            public int DateGroupOrder { get; }

            /// <summary>组内排序用（同一组内按创建时刻倒序，新的在上）。</summary>
            public long CreatedAtTicks { get; }

            /// <summary>能否续传。委托给 （ResumePolicy 的结论）。</summary>
            public bool CanResume => CanResumeValue;

            public PendingRow(PendingTask t)
            {
                Task = t;
                // 一行要能一眼看出"这是哪个文件、多大、能不能接着下"。
                // 那是"能不能续传"的标记，却长得就像"已经勾选" —— 用户以为文件被
                string size = (t != null && t.Size > 0) ? "   " + Util.FormatSize(t.Size) : "";
                SizeText = (t != null && t.Size > 0) ? Util.FormatSize(t.Size) : "";
                // 上次为什么没下完：落盘在 PendingTask.ResumeHint（见 SyncPending）。
                // 行内只放一句短的（会被省略号截断），完整原因在 ToolTip 里。
                string lastFail = t?.ResumeHint;
                string why = CanResume ? "" : "   （信息不全，需重新下载）";
                Display = (t?.Name ?? "(未知)") + size + why;

                // 2026-11-01 重做续传界面：行模板改成三段式，需要拆开的字段。
                FileName = t?.Name ?? "(未知)";
                string sizeText = (t != null && t.Size > 0) ? Util.FormatSize(t.Size) : "大小未知";
                SubText = string.IsNullOrEmpty(lastFail)
                    ? sizeText
                    : sizeText + "   · 上次失败：" + lastFail;

                // 🚨 2026-11-02：徽章只在**真正缺凭证**时才出现。
                // 2026-11-02：判据必须与 ResumePolicy.CanResume **完全一致**，
                var chk = t != null ? t.Check() : null;
                CanResumeValue = chk == null || chk.Can;
                BadgeText = chk != null && !chk.Can ? (chk.Badge ?? "不可续传") : "";
                // 悬停看完整原因 + 下一步动作（行内放不下长文案）
                TipText = chk != null && !chk.Can
                    ? ((chk.Reason ?? "") + (string.IsNullOrEmpty(chk.NextAction) ? "" : "\n\n" + chk.NextAction))
                    : (string.IsNullOrEmpty(lastFail)
                        ? null
                        : "上次失败：" + lastFail + "\n\n进度都在，勾选后点「继续下载」会从断点接着下。");
                Display = FileName + size + (CanResumeValue ? "" : "   （" + (chk?.Badge ?? "不可续传") + "）");

                // 2026-11-05：按「任务创建日期」分组。旧记录 CreatedAtTicks=0 → 归到「更早」，
                // 绝不能 fallback 成今天（否则所有老任务一升级都变成"今天"）。
                DateGroup = t != null ? t.DateGroupLabel() : "更早";
                DateGroupOrder = t != null ? t.DateGroupOrder() : 3;
                CreatedAtTicks = t != null ? t.CreatedAtTicks : 0;
            }

            /// <summary>这条任务到底能不能续传（由 ResumePolicy 判定，界面只展示）。</summary>
            public bool CanResumeValue { get; private set; }

            /// <summary>不可续传时的完整原因 + 下一步（鼠标悬停显示）。</summary>
            public string TipText { get; private set; }

            public event PropertyChangedEventHandler PropertyChanged;

            // ListBoxItem 的**无障碍名**取的是数据项的 ToString()（即使设了
            public override string ToString() { return Display; }
        }


        // ---------------- 设置 ----------------

        /// <summary>可选的并发档位。**最后一项必须等于 ChunkSplitter.MaxRealConcurrency**， 否则会出现"界面能选、代码却夹不到"的假承诺。</summary>
        private static readonly int[] ThreadPresets = { 16, 32, 64, 128, 256, 512, 1024, 2048 };

        /// <summary>迅雷云盘单独的并发档位（2026-11-22，用户要求加 6 路 / 8 路）。</summary>
        private static readonly int[] XunleiThreadPresets = { 6, 8, 16, 32, 64, 128, 256, 512, 1024, 2048 };


        /// <summary>「机械盘连接上限」的可选档位。</summary>
        // 2026-12-04（T69）：补 8 / 16 两档低并发预设。机械盘随机写受寻道限制，
        private static readonly int[] HddThreadPresets = { 8, 16, 32, 64, 96, 128, 192, 256, 512, 1024 };

        /// <summary>全场总速上限的下拉档位（KB/s）。</summary>
        private static readonly int[] MaxTotalSpeedPresets = { 0, 1024, 2048, 5120, 10240, 20480, 51200 };


        /// <summary>并发上限的单一事实来源，取自核心层常量。</summary>
        private static int ConcurrencyCap => GeZi.DownloadEngine.Planning.ChunkSplitter.MaxRealConcurrency;


        // ================= 外观主题（2026-10-04 新增） =================

        /// <summary>连续点击时只让最后一次收尾。</summary>
        private int _themeRevealSeq;


        /// <summary>当前是否有下载批次在跑。</summary>
        private int _batchRunningCount;

        private bool _batchRunning
        {
            get { return System.Threading.Volatile.Read(ref _batchRunningCount) > 0; }
        }


        /// <summary>当前扫码流程的取消源。点「获取二维码」或「刷新」都会新建一个并取消上一个 —— 否则旧轮询还在跑：它一旦过期就会调 HideQrImage() 把**新**二维码收起来。</summary>
        private CancellationTokenSource _qrFlowCts;


        /// <summary>账号卡上那个小刷新按钮：**重新校验登录态 + 拉最新昵称/头像/容量**。</summary>
        /// <summary>`QuarkClient.ValidateAsync` 在拿不到真名时返回的**兜底昵称**。</summary>
        private const string FallbackNick = "已登录用户";


        // ---------------- 自绘标题栏 ----------------

        // 判等是防死循环的关键：不加判等，两边会互相触发 SelectionChanged

        private bool _syncingNav;


        /// <summary>已排队的空状态刷新（把连续多次集合变化合并成一次计算）。</summary>
        private bool _emptyStatePending;
    }
}
