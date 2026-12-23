using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CefSharp;
using Newtonsoft.Json.Linq;
using YeyouPlusPlus.PhoneBox;

namespace YeyouPlusPlus
{
    public partial class MainWindow : Window
    {
        /// <summary>一个标签页（浏览器标签，或电脑连电脑的从机画面标签）。</summary>
        private class BrowserTab
        {
            public BrowserHost Host;              // 浏览器标签的 CEF 宿主
            public PhoneBoxClientView ClientView; // 从机画面标签（非浏览器）
            public string Title;
            public bool HasNavigated; // 是否已真正导航过（非 about:blank）
            public bool IsShadow;     // 影子标签（独立 RequestContext，历史不记录）
            public bool IsClient { get { return ClientView != null; } }
            /// <summary>地址栏展示用地址（本地 swf 标签显示 swf 路径，为空则回退 Host.Address）。</summary>
            public string DisplayAddress;
            /// <summary>是否跳过历史记录（本地 swf 包装页是临时文件，不应入历史）。</summary>
            public bool SkipHistory;

            // ===== 新标签加载看门狗（修复新标签偶发永久白屏） =====
            /// <summary>标签的初始 URL（构造函数传给 CefSharp 的那个，看门狗重试用）。</summary>
            public string InitialUrl;
            /// <summary>影子标签的独立 RequestContext（看门狗重建宿主时需要复用）。</summary>
            public IRequestContext RequestContext;
            /// <summary>首次导航是否已启动（出现过加载或地址事件）。看门狗据此解除。</summary>
            public bool NavigationStarted;
            /// <summary>看门狗代数：宿主被重建后 +1，旧代看门狗自动失效。</summary>
            public int WatchdogGeneration;
            /// <summary>看门狗已重建宿主的次数（上限 1 次，防止无限循环）。</summary>
            public int RecreateCount;
        }

        private readonly List<BrowserTab> tabs = new List<BrowserTab>();
        private int activeTabIndex = -1;

        private readonly DispatcherTimer speedTimer;
        private readonly DispatcherTimer cacheTimer;
        private readonly DispatcherTimer titleTimer;
        private long lastCacheSize;
        private PasswordFillPopup passwordFillPopup;
        private BrowserHost passwordFillHost;
        private int frameCount;
        private int fps;
        private bool sidebarCollapsed;
        private bool updatingZoomUi;
        private List<ReleaseInfo> releases;
        private readonly DispatcherTimer zoomDebounce;
        private double pendingZoomPercent = 100;
        private bool shadowSidebarExpanded;

        // ===== 下载反馈面板 =====
        private bool downloadPanelDismissed;
        private HashSet<int> knownDownloadIds = new HashSet<int>();
        private readonly DispatcherTimer downloadRefreshTimer;
        private bool downloadRefreshPending;

        // ===== 全局统一音量 =====
        private readonly DispatcherTimer volumeTimer;

        // ===== 全屏沉浸式 + 右下角悬浮球 =====
        private bool immersive;
        private FloatingBallWindow floatingBall;
        private readonly LowLevelKeyboardHook immersiveEscHook;

        // ===== 标签切换快捷键（Ctrl+Tab / Ctrl+PageDown / Ctrl+PageUp / Ctrl+1~9） =====
        private readonly TabSwitchHotkeyHook tabSwitchHook;

        // 沉浸式进入前的 UI 状态快照（退出时逐项还原）。
        private GridLength immersiveSidebarWidth;
        private GridLength immersiveShadowSidebarWidth;
        private Visibility immersiveSidebarVisibility;
        private bool immersiveShadowPopupOpen;
        private Visibility immersiveTabBarVisibility;
        private Visibility immersiveBookmarkBarVisibility;
        private Visibility immersiveToolbarVisibility;
        private Visibility immersiveStatusBarVisibility;
        private double immersiveAspectRatio;
        private BrowserHost immersiveHost;
        private Brush immersiveContainerBg;

        // ===== 底部「操作小技巧」轮换提示条 =====
        private static readonly string[] OperationTips =
        {
            "主页图标连点 5 次，解锁隐藏的视频背景主题",
            "工具栏「变速」可让游戏 0.5x ~ 5x 变速",
            "「影子」可同屏小号多开，账号互不干扰",
            "工具栏「联机」生成 8 位码，可与手机或另一台电脑同屏",
            "地址栏输入关键词按回车，即可搜索",
            "点星标收藏当前页，收藏夹随时找回",
            "右上角可切换日间 / 夜间模式",
            "Ctrl+Tab / Ctrl+PageDown 下一标签，Ctrl+PageUp 上一标签，Ctrl+1~9 跳转标签",
            "哔哩哔哩健谈的白云是最帅的up主"
        };
        private readonly DispatcherTimer tipsTimer;
        private int tipsIndex;

        // ===== 主页提示胶囊（短句，固定四条） =====
        private static readonly string[] HomeTipChips =
        {
            "变速齿轮在工具栏",
            "影子多开小号",
            "手机联机同屏玩",
            "支持本地 swf"
        };

        /// <summary>远程联机面板（主窗口内视图，合并主机 + 从机）。</summary>
        // PhoneBoxPanel 控件在 MainWindow.xaml 中以 x:Name="PhoneBoxPanel" 声明，由 InitializeComponent 生成。

        // ===== 视频背景主题（隐藏彩蛋：主页连点 5 次切换） =====
        private int homeClickCount;
        private DateTime lastHomeClick = DateTime.MinValue;
        private bool videoThemeActive;
        private bool videoThemeUnlocked; // 隐藏主题是否已解锁（解锁后本次运行内保持 true）。
        private bool videoSoundOn; // 视频背景声音开关，默认静音。
        private bool videoSourceLoaded;

        /// <summary>当前激活标签的浏览器宿主。</summary>
        private BrowserHost CurrentHost
        {
            get { return activeTabIndex >= 0 && activeTabIndex < tabs.Count ? tabs[activeTabIndex].Host : null; }
        }

        public MainWindow()
        {
            InitializeComponent();

            // 恢复视频背景主题状态（解锁状态与激活状态均持久化，重启后保留）。
            videoThemeUnlocked = AppSettingsStore.Current.VideoThemeUnlocked;
            videoThemeActive = AppSettingsStore.Current.VideoThemeActive;

            // 初始化倍速下拉。
            SpeedCombo.ItemsSource = new[] { "0.5x", "1x", "1.5x", "2x", "3x", "5x" };
            SpeedCombo.SelectedIndex = 1; // 默认 1x

            // 倍速应用定时器：每 1 秒下发一次倍率（同时确保新的 Flash 子进程被及时注入）。
            speedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            speedTimer.Tick += (s, e) => ApplySpeed();
            speedTimer.Start();

            // 缓存监控定时器：每 30 秒检查一次缓存目录大小（启动先立即查一次）。
            cacheTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            cacheTimer.Tick += CacheTimer_Tick;
            cacheTimer.Start();
            CacheTimer_Tick(null, EventArgs.Empty);

            // 底部操作小技巧：每 20 秒轮换一条，启动即显示第一条。
            tipsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
            tipsTimer.Tick += (s, e) => ShowNextTip();
            tipsTimer.Start();
            ShowNextTip();

            // 帧率统计 + 标题刷新（每秒）。
            CompositionTarget.Rendering += (s, e) => frameCount++;

            // 视频背景兜底：在视频主题激活时每帧检查播放位置，接近末尾提前重置，
            // 避免 MediaEnded 后 seek 出现黑屏（MediaElement 直接渲染、循环更可靠）。
            CompositionTarget.Rendering += VideoTheme_OnRendering;
            titleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            titleTimer.Tick += (s, e) =>
            {
                fps = frameCount;
                frameCount = 0;
                UpdateTitle();
            };
            titleTimer.Start();

            // 缩放 debounce：拖动滑块停止 150ms 后才真正应用缩放并写入记忆，
            // 避免拖动过程中高频调用 CEF SetZoomLevel + 磁盘写入导致的卡顿。
            zoomDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            zoomDebounce.Tick += (s, e) =>
            {
                zoomDebounce.Stop();
                ApplyZoomNow();
            };

            // 全局统一音量：滑块 / 静音 → 本进程 Core Audio 会话。
            VolumeBar.VolumeChanged += pct => AudioVolumeController.SetVolume(pct / 100f);
            VolumeBar.MuteChanged += muted => AudioVolumeController.SetMuted(muted);

            // 音量「粘住」：定时枚举本进程音频会话，把缓存音量应用到新出现的会话。
            volumeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            volumeTimer.Tick += (s, e) => AudioVolumeController.Apply();
            volumeTimer.Start();

            // 沉浸式全局 Esc 钩子：只在进入沉浸式时挂载，退出即卸载。
            immersiveEscHook = new LowLevelKeyboardHook(ExitImmersive, () => new WindowInteropHelper(this).Handle);

            // 标签切换快捷键钩子：常驻（Loaded 时挂载，OnClosed 卸载），
            // 用 WH_KEYBOARD_LL 才能在 CEF 网页获得焦点时也能收到按键。
            tabSwitchHook = new TabSwitchHotkeyHook(
                () => new WindowInteropHelper(this).Handle,
                SwitchToNextTab,
                SwitchToPreviousTab,
                SwitchToTabByNumber);

            // 沉浸式期间窗口 resize 时重新等比缩放 letterbox。
            SizeChanged += (s, e) =>
            {
                if (immersive)
                {
                    ApplyImmersiveLetterbox();
                }
            };

            // 站点图标下载完成后刷新快捷入口。
            QuickLinks.IconUpdated += OnQuickLinkIconUpdated;

            // 收藏数据变更 → 刷新星标状态（书签栏自身也订阅 Changed 做即时刷新）。
            Favorites.Changed += OnFavoritesChanged;

            // 书签栏点击 → 新标签打开。
            BookmarkBar.NavigateRequested += url => OpenInTab(url);

            // 初始不创建空标签：启动直接显示主页。about:blank 空标签是「永久白屏」的藏身处
            // （CEF 偶发初始导航卡死，用户一切到它就是空白浏览器视图，点「+」也会复现）；
            // 所有标签一律带真实目标 URL 创建（主页搜索 / 书签 / 快捷方式 / 弹窗均走 OpenInTab）。
            activeTabIndex = -1;
            // [修复] RenderTabs 延迟到窗口 Loaded 后执行：构造期向常驻 TabStrip
            // 填充内容会干扰后续 CEF HwndHost 的 SetParent 呈现（浏览器空白）。
            Loaded += (s, e) =>
            {
                RenderTabs();
                RestoreVideoThemeState();
                tabSwitchHook.Start();
            };

            // 远程联机面板：注入抓屏目标 + 订阅从机标签请求。
            // 推流前切回浏览器视图并强制布局，确保游戏标签的 CEF 窗口可见/已重建，
            // 避免抓屏拿不到游戏窗口而回退抓整个屏幕（把其他软件也分享出去）。
            PhoneBoxPanel.CaptureWindowProvider = () =>
            {
                Action ensureVisible = () =>
                {
                    ShowView("browser");
                    UpdateLayout();
                };
                if (Dispatcher.CheckAccess())
                {
                    ensureVisible();
                }
                else
                {
                    Dispatcher.Invoke(ensureVisible);
                }
                return CurrentHost != null ? CurrentHost.Handle : IntPtr.Zero;
            };
            PhoneBoxPanel.ClientTabRequested += OpenClientTab;

            // 下载反馈：预创建下载目录并扫描已有文件（UI 线程），随后下载线程只做纯内存判重。
            DownloadManager.Instance.PrepareReservations();

            // 下载反馈：节流刷新定时器（200ms 合并高频进度回调）。
            downloadRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            downloadRefreshTimer.Tick += (s, e) =>
            {
                downloadRefreshTimer.Stop();
                if (downloadRefreshPending)
                {
                    downloadRefreshPending = false;
                    RefreshDownloadPanel();
                }
            };

            // 下载反馈：订阅 DownloadManager 变更，切回 UI 线程刷新底部下载面板。
            DownloadManager.Instance.Changed += OnDownloadsChanged;

            // 下载面板 Popup 跟随主窗口移动 / 缩放 / 最大化还原（PlacementTarget 相对定位
            // 通常已自动跟随，这里在窗口位置、尺寸、状态变化时兜底强制重算，确保始终贴底）。
            LocationChanged += (s, e) => RepositionDownloadPopup();
            SizeChanged += (s, e) => RepositionDownloadPopup();
            StateChanged += (s, e) => RepositionDownloadPopup();

            RenderQuickLinks();
            RenderHomeTips();
            BookmarkBar.Refresh();
            RefreshSettingsView();
            UpdateThemeToggleIcon();

            // 主页中上部内容按画面高度 27% 定位、搜索框按可用宽度等比缩小。
            HomePanel.SizeChanged += HomePanel_SizeChanged;

            // 影子浮层被点击外部关闭时同步折叠状态。
            ShadowPopup.Closed += (s, e) => shadowSidebarExpanded = false;

            // 主页右上角实时天气（失败静默隐藏）。
            LoadHomeWeather();

            // 启动默认执行一次检查更新（网络失败静默）。
            RunUpdateCheck(manual: false);
        }

        // ================= 主页布局：定位 / 提示 / 天气 =================

        /// <summary>
        /// 地址栏胶囊宽度：工具栏宽度的 45%，限制在 280~760，且不超过中间星号列的可用宽度
        /// （可用宽度不足 280 时按可用宽度显示，最小 120）。左右按钮组为 Auto 列，任何情况下不被挤压。
        /// </summary>
        private void BrowserToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 工具栏左右内边距 8+10，胶囊左右外边距 4+4。
            double available = BrowserToolbar.ActualWidth
                               - ToolbarLeftGroup.ActualWidth - ToolbarRightGroup.ActualWidth - 26;
            double width = BrowserToolbar.ActualWidth * 0.45;
            if (width > available)
            {
                width = available;
            }
            if (width > 760)
            {
                width = 760;
            }
            if (width < 280)
            {
                width = Math.Max(available, 120);
            }
            AddressPill.Width = Math.Round(width);
        }

        /// <summary>主页壁纸仅在下述条件同时满足时显示：主页视图 + 非视频背景主题。</summary>
        private void UpdateWallpaperVisibility()
        {
            bool show = HomePanel.Visibility == Visibility.Visible && !videoThemeActive;
            HomeWallpaper.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 搜索框竖直中心定在窗口高度约 28% 处（按窗口计，顶部标签栏 / 工具栏 / 书签栏占去的高度已扣除）；
        /// 搜索框宽 560，窄窗口按可用宽度约 56% 缩小（最小 280）。
        /// </summary>
        private void HomePanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            double w = HomePanel.ActualWidth;
            double topBars = TabBarBorder.ActualHeight + BrowserToolbar.ActualHeight + BookmarkBar.ActualHeight;
            double window = HomePanel.ActualHeight + topBars + StatusBarBorder.ActualHeight;
            double top = 0.28 * window - topBars - HomeSearchPanel.Height / 2;
            if (top < 0)
            {
                top = 0;
            }
            HomeCenterPanel.Margin = new Thickness(0, Math.Round(top), 0, 0);

            if (w > 0)
            {
                double searchWidth = Math.Min(560, Math.Round(w * 0.56));
                if (searchWidth < 280)
                {
                    searchWidth = 280;
                }
                HomeSearchPanel.Width = searchWidth;

                // 提示胶囊：自然宽度（不换行）与可用宽度取小，超出时自动换行。
                HomeTipPanel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double natural = HomeTipPanel.DesiredSize.Width;
                HomeTipPanel.Width = Math.Min(natural, Math.Max(0, w - 32));
            }
        }

        /// <summary>把主页提示胶囊（固定四条短句）渲染成白色胶囊（宽度随文字自适应，完整内容在 ToolTip）。</summary>
        private void RenderHomeTips()
        {
            HomeTipPanel.Children.Clear();
            foreach (string tip in HomeTipChips)
            {
                var chip = new Border { Style = (Style)FindResource("TipChip"), ToolTip = tip };
                chip.Child = new TextBlock
                {
                    Text = tip,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47))
                };
                HomeTipPanel.Children.Add(chip);
            }
        }

        /// <summary>后台获取天气，结果回到界面线程后更新文字；关闭开关或任何失败都保持隐藏且不发请求。</summary>
        private async void LoadHomeWeather()
        {
            if (!AppSettingsStore.Current.ShowHomeWeather)
            {
                HomeWeatherPanel.Visibility = Visibility.Collapsed;
                return;
            }
            WeatherInfo info = null;
            try
            {
                info = await HomeWeatherService.GetAsync();
            }
            catch
            {
                info = null;
            }
            // 请求期间设置被关闭：丢弃结果并隐藏。
            if (!AppSettingsStore.Current.ShowHomeWeather || info == null || HomeWeatherPanel == null)
            {
                HomeWeatherPanel.Visibility = Visibility.Collapsed;
                return;
            }
            WeatherCityText.Text = info.City;
            SetWeatherIcon(HomeWeatherService.KindFor(info.WeatherCode));
            WeatherTempText.Text = Math.Round(info.Temperature) + "°C";
            HomeWeatherPanel.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// 天气图标：晴用 IconFont 太阳字形；其余天气用 XAML 绘制（云 + 可选的太阳圆点 / 雨丝 / 雪点 / 闪电），
        /// 因为部分 Windows 版本的 Segoe MDL2 Assets 没有天气字形。
        /// </summary>
        private void SetWeatherIcon(string kind)
        {
            bool clear = kind == "clear";
            WeatherIconText.Visibility = clear ? Visibility.Visible : Visibility.Collapsed;
            WeatherIconDrawing.Visibility = clear ? Visibility.Collapsed : Visibility.Visible;
            if (clear)
            {
                WeatherIconText.Text = "\uE706";
                return;
            }

            // 少云：云朵左上方露出黄色太阳圆点（圆点在 XAML 中位于云朵图层之下）。
            WeatherSunDot.Visibility = kind == "partly" ? Visibility.Visible : Visibility.Collapsed;

            // 云朵：两个圆 + 底部矩形合并（同一填充色，重叠处自然融合）；有降水时整体上移给下方留空。
            bool precipitation = kind == "rain" || kind == "snow" || kind == "thunder";
            var cloud = new GeometryGroup();
            cloud.Children.Add(new EllipseGeometry(new Point(9, 13.5), 4.5, 4.5));
            cloud.Children.Add(new EllipseGeometry(new Point(15, 11.5), 5.5, 5.5));
            cloud.Children.Add(new RectangleGeometry(new Rect(7, 12.5, 12, 6)));
            if (precipitation)
            {
                cloud.Transform = new TranslateTransform(0, -2);
            }

            var fill = new GeometryGroup();
            fill.Children.Add(cloud);

            var strokes = new GeometryGroup();
            switch (kind)
            {
                case "rain":
                    strokes.Children.Add(Line(9, 18.5, 8, 22));
                    strokes.Children.Add(Line(13.5, 18.5, 12.5, 22));
                    strokes.Children.Add(Line(18, 18.5, 17, 22));
                    break;
                case "snow":
                    fill.Children.Add(new EllipseGeometry(new Point(9, 20.5), 1.3, 1.3));
                    fill.Children.Add(new EllipseGeometry(new Point(13.5, 21.5), 1.3, 1.3));
                    fill.Children.Add(new EllipseGeometry(new Point(18, 20.5), 1.3, 1.3));
                    break;
                case "thunder":
                    var bolt = new StreamGeometry();
                    using (var ctx = bolt.Open())
                    {
                        ctx.BeginFigure(new Point(13.5, 16.5), true, true);
                        ctx.LineTo(new Point(10.5, 21), true, true);
                        ctx.LineTo(new Point(13, 21), true, true);
                        ctx.LineTo(new Point(12, 24), true, true);
                        ctx.LineTo(new Point(15.5, 19.5), true, true);
                        ctx.LineTo(new Point(13.2, 19.5), true, true);
                    }
                    fill.Children.Add(bolt);
                    break;
            }

            WeatherIconFill.Data = fill;
            WeatherIconStroke.Data = strokes;
        }

        private static StreamGeometry Line(double x1, double y1, double x2, double y2)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(x1, y1), false, false);
                ctx.LineTo(new Point(x2, y2), true, false);
            }
            return g;
        }

        /// <summary>
        /// 底部状态栏模式：主页视图下底部条透明（壁纸铺到窗口最底部）、状态文字居中并带浅色胶囊底，
        /// 保留音量条（白色样式叠在壁纸上，后台标签的游戏还在出声时可调），隐藏帧率（红字在壁纸上刺眼）；
        /// 其他视图恢复为细条（左侧状态文字、中间提示、右侧音量条与帧率），
        /// 视频背景主题激活时保持半透明玻璃底色，否则使用 Theme.CardBg。
        /// </summary>
        private void ApplyStatusBarMode(bool homeView)
        {
            if (homeView)
            {
                StatusBarBorder.Background = Brushes.Transparent;
                StatusBarBorder.BorderThickness = new Thickness(0);
                StatusBarBorder.Padding = new Thickness(10, 4, 10, 10);
                StatusCapsule.Background = new SolidColorBrush(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
                StatusCapsule.Padding = new Thickness(12, 4, 12, 4);
                StatusCapsule.HorizontalAlignment = HorizontalAlignment.Center;
                StatusText.Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47));
                StatusText.TextAlignment = TextAlignment.Center;
                Grid.SetColumn(StatusCapsule, 1);
                TipsText.Visibility = Visibility.Collapsed;
                StatusRightPanel.Visibility = Visibility.Visible;
                VolumeBar.Visibility = Visibility.Visible;
                FpsText.Visibility = Visibility.Collapsed;
                VolumeBar.SetLightStyle(true);
            }
            else
            {
                if (videoThemeActive)
                {
                    StatusBarBorder.Background = new SolidColorBrush(
                        Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
                }
                else
                {
                    StatusBarBorder.SetResourceReference(Border.BackgroundProperty, "Theme.CardBg");
                }
                StatusBarBorder.BorderThickness = new Thickness(0, 1, 0, 0);
                StatusBarBorder.Padding = new Thickness(10, 0, 10, 0);
                StatusCapsule.Background = Brushes.Transparent;
                StatusCapsule.Padding = new Thickness(0);
                StatusCapsule.HorizontalAlignment = HorizontalAlignment.Left;
                StatusText.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextSecondary");
                StatusText.TextAlignment = TextAlignment.Left;
                Grid.SetColumn(StatusCapsule, 0);
                TipsText.Visibility = Visibility.Visible;
                StatusRightPanel.Visibility = Visibility.Visible;
                VolumeBar.Visibility = Visibility.Visible;
                FpsText.Visibility = Visibility.Visible;
                VolumeBar.SetLightStyle(false);
            }
        }

        // ================= 标题（帧率 + 缓存量） =================

        private void UpdateTitle()
        {
            // 帧率在底部细条右侧红色显示（标题栏文字颜色受系统控制、无法单独改红），
            // 标题栏只保留缓存量。
            Title = string.Format("页游++   ｜   缓存 {0}", FormatBytes(lastCacheSize));
            FpsText.Text = fps + " FPS";
        }

        /// <summary>轮换显示下一条操作小技巧（索引循环取模）。</summary>
        private void ShowNextTip()
        {
            if (OperationTips.Length == 0)
            {
                TipsText.Text = string.Empty;
                return;
            }
            TipsText.Text = OperationTips[tipsIndex % OperationTips.Length];
            tipsIndex++;
        }

        // ================= 标签系统 =================

        private int CreateTab(string initialUrl = "about:blank", IRequestContext requestContext = null,
            bool skipHistory = false)
        {
            var tab = new BrowserTab();
            tab.HasNavigated = initialUrl != "about:blank";
            tab.IsShadow = requestContext != null;
            // 在事件处理器挂载前同步设置，避免依赖 Dispatcher.InvokeAsync 的隐式派发时序。
            tab.SkipHistory = skipHistory;
            // 看门狗重建宿主时需要的元数据（初始 URL 与影子隔离 context）。
            tab.InitialUrl = initialUrl;
            tab.RequestContext = requestContext;

            var host = CreateHostForTab(tab, initialUrl, requestContext);
            tabs.Add(tab);
            BrowserContainer.Children.Add(host);
            ArmNewTabLoadWatchdog(tab);
            return tabs.Count - 1;
        }

        /// <summary>
        /// 为标签创建 CEF 宿主并挂载全部事件（CreateTab 与看门狗重建共用，保证两条路径行为一致）。
        /// 初始 URL 直接传给 ChromiumWebBrowser 构造函数（CEF 原生机制，时序安全）；
        /// 若在 OnAfterCreated 时机手动 Load 会被主 frame 未就绪吞掉（影子标签空白根因）。
        /// </summary>
        private BrowserHost CreateHostForTab(BrowserTab tab, string initialUrl, IRequestContext requestContext)
        {
            var host = new BrowserHost(initialUrl, requestContext);
            tab.Host = host;

            host.AddressChanged += (s, e) => Dispatcher.InvokeAsync(() => OnTabAddressChanged(tab));
            host.TitleChanged += (s, e) => Dispatcher.InvokeAsync(() => OnTabTitleChanged(tab));
            host.LoadingStateChanged += (s, e) => Dispatcher.InvokeAsync(() => OnTabLoadingStateChanged(tab));
            host.PopupRequested += url => Dispatcher.InvokeAsync(() => OpenInTab(url));
            host.LoginCaptured += (u, p, origin, action) =>
                Dispatcher.InvokeAsync(() => OnLoginCaptured(tab, u, p, origin, action));
            host.LoginFieldFocused += (origin, rect) =>
                Dispatcher.InvokeAsync(() => OnLoginFieldFocused(tab, origin, rect));
            return host;
        }

        // ================= 新标签加载看门狗 =================

        /// <summary>
        /// 新标签加载看门狗：修复「新建标签偶发永久白屏」。
        /// 实测该故障表现为：CEF 浏览器与其窗口已创建（BuildWindowCore / 尺寸 / 可见性均正常），
        /// 但初始导航卡死在提交之前——渲染进程永不启动、Chrome_RenderWidgetHostHWND 不出现、
        /// 页面永久白屏（v2.6.9 与 v2.7.0 均可复现，非界面重构引入，触发与机器状态相关）。
        /// 看门狗兜底：初始 URL 非空的标签若 5 秒内地址未离开 about:blank，则重试 Load
        /// （两轮，间隔 10 秒）；仍无进展则整体重建宿主（最多 1 次）。地址事件出现即解除，
        /// 不影响正常路径（慢页面最多被重新导航一次，无副作用）。
        /// </summary>
        private void ArmNewTabLoadWatchdog(BrowserTab tab)
        {
            if (string.IsNullOrEmpty(tab.InitialUrl) || tab.InitialUrl == "about:blank")
            {
                // about:blank 新标签没有预期导航，不挂看门狗。
                return;
            }
            int generation = ++tab.WatchdogGeneration;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            int step = 0;
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                // 标签已关闭 / 导航已启动 / 宿主已被重建（换代）：看门狗解除。
                if (!tabs.Contains(tab) || tab.NavigationStarted ||
                    tab.WatchdogGeneration != generation || tab.IsClient || tab.Host == null)
                {
                    return;
                }
                step++;
                if (step <= 2)
                {
                    SetStatus("检测到新标签加载无响应，正在重试…");
                    // Load 对已初始化浏览器直接导航；未初始化则走 pendingUrl 延迟加载。
                    tab.Host.Load(tab.InitialUrl);
                    timer.Interval = TimeSpan.FromSeconds(10);
                    timer.Start();
                }
                else
                {
                    RecreateTabHost(tab);
                }
            };
            timer.Start();
        }

        /// <summary>
        /// 重建标签宿主（看门狗第三级兜底）：沿用初始 URL 与原 RequestContext（影子隔离保持），
        /// 走与 CreateTab 完全相同的「URL 传构造函数」时序设计，并重新挂看门狗。
        /// </summary>
        private void RecreateTabHost(BrowserTab tab)
        {
            if (tab.RecreateCount >= 1)
            {
                SetStatus("新标签加载失败，请手动刷新重试");
                return;
            }
            tab.RecreateCount++;
            int index = tabs.IndexOf(tab);
            if (index < 0 || tab.IsClient || tab.Host == null)
            {
                return;
            }
            bool wasActive = index == activeTabIndex;

            // 摘除并释放旧宿主（与 CloseTab 相同的清理路径）。
            var oldHost = tab.Host;
            BrowserContainer.Children.Remove(oldHost);
            tab.Host = null;
            oldHost.Dispose();

            SetStatus("新标签持续无响应，正在重建标签…");
            var host = CreateHostForTab(tab, tab.InitialUrl, tab.RequestContext);
            BrowserContainer.Children.Add(host);
            if (wasActive)
            {
                ApplyActiveTab();
            }
            else
            {
                host.Visibility = Visibility.Collapsed;
            }
            ArmNewTabLoadWatchdog(tab);
        }

        private void OnTabAddressChanged(BrowserTab tab)
        {
            var addr = tab.Host.Address;
            if (!string.IsNullOrEmpty(addr) && addr != "about:blank")
            {
                tab.HasNavigated = true;
                // 看门狗：地址事件出现即视为导航已启动。
                tab.NavigationStarted = true;
            }

            // 导航即隐藏填充浮层；影子标签（隔离浏览）与本地 swf 临时页不记入主历史。
            ClosePasswordFillPopup();
            if (!tab.IsShadow && !tab.SkipHistory)
            {
                HistoryService.Record(addr, tab.Host.Title);
            }

            if (IsActiveTab(tab))
            {
                AddressBox.Text = !string.IsNullOrEmpty(tab.DisplayAddress) ? tab.DisplayAddress : addr;
                UpdateNavButtons();
                UpdateFavoriteButton();
                CheckShadowAutoExpand();
            }
        }

        private void OnTabTitleChanged(BrowserTab tab)
        {
            tab.Title = tab.Host.Title;
            if (!tab.IsShadow && !tab.SkipHistory)
            {
                HistoryService.UpdateTitle(tab.Host.Address, tab.Host.Title);
            }
            RenderTabs();
        }

        private void OnTabLoadingStateChanged(BrowserTab tab)
        {
            // 看门狗解除判定只在 OnTabAddressChanged（地址变为非 about:blank）处置位。
            // 此处刻意不置位：导航卡死的标签恰恰会收到一次瞬时的 True→False 假加载事件
            //（初始导航在提交前被吞），若以加载事件为信号，看门狗会被假事件提前解除而失效。

            // 页面加载事件对所有标签生效（缩放/注入不受「当前激活标签」限制）——
            // 否则「原页面尚未加载完就打开影子」时，原页面因不再是激活标签，
            // 加载完成事件在此处被提前 return 跳过，导致缩放应用丢失（缩放失效）。
            if (tab.Host.IsLoading)
            {
                // 页面开始加载时立即触发一次注入检查：进入副本等场景会新建
                // Flash 插件进程，及时注入可避免等定时周期 tick 造成变速空窗。
                SpeedHack.EnsureInject();
            }
            else
            {
                ApplyStoredZoom(tab);
            }

            // 前进/后退按钮状态只对激活标签有意义。
            if (IsActiveTab(tab))
            {
                UpdateNavButtons();
            }
        }

        private bool IsActiveTab(BrowserTab tab)
        {
            return activeTabIndex >= 0 && activeTabIndex < tabs.Count && tabs[activeTabIndex] == tab;
        }

        private void SwitchTab(int index)
        {
            if (index < 0 || index >= tabs.Count)
            {
                return;
            }
            activeTabIndex = index;
            ApplyActiveTab();
            ShowView("browser");
        }

        // ===== 标签切换快捷键（Ctrl+Tab / Ctrl+PageDown 下一标签，Ctrl+PageUp 上一标签，Ctrl+1~9 跳转） =====

        private void SwitchToNextTab()
        {
            if (tabs.Count <= 1)
            {
                return;
            }
            int next = activeTabIndex + 1;
            if (next >= tabs.Count)
            {
                next = 0;
            }
            SwitchTab(next);
        }

        private void SwitchToPreviousTab()
        {
            if (tabs.Count <= 1)
            {
                return;
            }
            int prev = activeTabIndex - 1;
            if (prev < 0)
            {
                prev = tabs.Count - 1;
            }
            SwitchTab(prev);
        }

        private void SwitchToTabByNumber(int index)
        {
            if (tabs.Count == 0)
            {
                return;
            }
            // index 为 0~7 表示第 1~8 个标签；-1 表示最后一个标签（Ctrl+9）。
            var target = index < 0 ? tabs.Count - 1 : index;
            if (target < 0 || target >= tabs.Count)
            {
                return;
            }
            SwitchTab(target);
        }

        private void ApplyActiveTab()
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                var tab = tabs[i];
                var visible = i == activeTabIndex ? Visibility.Visible : Visibility.Collapsed;
                if (tab.IsClient)
                {
                    tab.ClientView.Visibility = visible;
                }
                else
                {
                    tab.Host.Visibility = visible;
                }
            }
            RenderTabs();
            UpdateClientKeyboard();
            var h = CurrentHost;
            if (h != null)
            {
                var activeTab = tabs[activeTabIndex];
                AddressBox.Text = !string.IsNullOrEmpty(activeTab.DisplayAddress)
                    ? activeTab.DisplayAddress
                    : h.Address;
                UpdateNavButtons();
                UpdateFavoriteButton();
                CheckShadowAutoExpand();
            }
        }

        /// <summary>仅当从机画面标签处于激活状态时，才把键盘捕获挂到该从机。</summary>
        private void UpdateClientKeyboard()
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                var tab = tabs[i];
                if (tab.IsClient)
                {
                    if (i == activeTabIndex)
                    {
                        tab.ClientView.AttachKeyboard(this);
                    }
                    else
                    {
                        tab.ClientView.DetachKeyboard(this);
                    }
                }
            }
        }

        private void CloseTab(int index)
        {
            if (index < 0 || index >= tabs.Count)
            {
                return;
            }
            var tab = tabs[index];
            tabs.RemoveAt(index);
            if (tab.IsClient)
            {
                BrowserContainer.Children.Remove(tab.ClientView);
                tab.ClientView.DetachKeyboard(this);
                tab.ClientView.Dispose();
            }
            else
            {
                BrowserContainer.Children.Remove(tab.Host);
                tab.Host.Dispose();
            }

            if (tabs.Count == 0)
            {
                activeTabIndex = -1;
                RenderTabs(); // 清空标签栏，避免关闭最后一个标签后残留。
                ShowView("home");
                return;
            }

            if (index == activeTabIndex)
            {
                // 关闭的是激活标签：优先激活原 index 的后一个（关闭后落在同一 index），
                // 若原 index 已是末尾则激活前一个。
                activeTabIndex = Math.Min(index, tabs.Count - 1);
            }
            else if (index < activeTabIndex)
            {
                // 关闭的是激活标签之前的标签：激活标签整体左移一位。
                activeTabIndex--;
            }
            // 关闭的是激活标签之后的标签：激活标签位置不变。

            ApplyActiveTab();
        }

        private void NewTabButton_Click(object sender, RoutedEventArgs e)
        {
            // 新建标签直接路由到主页：主页本身就是「美观的新标签起始页」
            // （壁纸 + 搜索框 + 提示胶囊 + 快捷方式），从源头消灭 about:blank 空白标签——
            // CEF 偶发初始导航卡死会让空白标签永久白屏（Chrome_RenderWidgetHostHWND 不出现）。
            // 用户在主页输入搜索词 / 网址，或点书签 / 快捷方式时，再以真实 URL 创建新标签。
            ShowView("home");
        }

        /// <summary>在标签中打开用户输入：先归一化（网址 or 关键词→按当前搜索引擎搜索），复用已初始化的空白标签，否则新建标签。</summary>
        private void OpenInTab(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return;
            }
            string url = ResolveUrl(input);
            int idx = -1;
            for (int i = 0; i < tabs.Count; i++)
            {
                // 只复用「已完成初始化的空白浏览器标签」：从机画面标签（IsClient，Host 为 null）
                // 与宿主尚不存在的标签一律跳过——否则对 Host 为 null 的标签取 Address 会直接
                // NullReferenceException（联机从机连接后回主页搜索即可触发）。
                if (tabs[i].IsClient || tabs[i].Host == null)
                {
                    continue;
                }
                // 只复用已完成初始化的空白标签；未初始化的复用同样会踩「过早 Load」坑。
                if (!tabs[i].HasNavigated && tabs[i].Host.Address == "about:blank"
                    && tabs[i].Host.IsBrowserInitialized)
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0)
            {
                // 新建标签：直接以归一化后的 URL 初始化（CEF 原生机制，避免过早 Load 被吞）。
                idx = CreateTab(url);
                activeTabIndex = idx;
                ApplyActiveTab();
                ShowView("browser");
                AddressBox.Text = url;
                return;
            }
            activeTabIndex = idx;
            ApplyActiveTab();
            ShowView("browser");
            NavigateOnTab(idx, url);
        }

        private void NavigateOnTab(int index, string input)
        {
            if (string.IsNullOrWhiteSpace(input) || index < 0 || index >= tabs.Count)
            {
                return;
            }
            string url = ResolveUrl(input);
            tabs[index].Host.Load(url);
            tabs[index].HasNavigated = true;
            if (index == activeTabIndex)
            {
                AddressBox.Text = url;
            }
        }

        private void RenderTabs()
        {
            TabStrip.Children.Clear();
            var iconFont = (FontFamily)FindResource("IconFont");
            var closeStyle = (Style)FindResource("TabCloseButton");
            for (int i = 0; i < tabs.Count; i++)
            {
                int idx = i;
                var tab = tabs[i];
                var title = string.IsNullOrWhiteSpace(tab.Title) ? "新标签页" : tab.Title;
                if (title.Length > 16)
                {
                    title = title.Substring(0, 16);
                }

                // 标签内容：标题 + 关闭按钮（关闭按钮悬停 / 激活时才显示，样式见 TabCloseButton）。
                var grid = new Grid { Width = 168, MaxWidth = 168 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var titleText = new TextBlock
                {
                    Text = title,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 6, 0)
                };
                Grid.SetColumn(titleText, 0);
                grid.Children.Add(titleText);

                var closeBtn = new Button
                {
                    Style = closeStyle,
                    Content = "\uE711",
                    FontFamily = iconFont,
                    ToolTip = "关闭标签页"
                };
                closeBtn.Click += (s, e) => { e.Handled = true; CloseTab(idx); };
                Grid.SetColumn(closeBtn, 1);
                grid.Children.Add(closeBtn);

                var tb = new ToggleButton
                {
                    Style = (Style)FindResource("TabButton"),
                    IsChecked = i == activeTabIndex,
                    Content = grid,
                    Margin = new Thickness(0, 0, 2, 0),
                    Tag = idx
                };
                tb.Click += (s, e) =>
                {
                    // 关闭按钮的点击会冒泡到这里（OriginalSource 为 Button）；
                    // 虽然 closeBtn.Click 已置 e.Handled=true 拦截，这里再兜底一层，
                    // 确保点 × 只关闭标签、不触发切换（避免关闭后 activeTabIndex 错乱）。
                    if (!(e.OriginalSource is Button))
                    {
                        SwitchTab(idx);
                    }
                };
                TabStrip.Children.Add(tb);
            }
        }

        // ================= 视图切换 =================

        private void ShowView(string view)
        {
            HomePanel.Visibility = view == "home" ? Visibility.Visible : Visibility.Collapsed;
            BrowserView.Visibility = view == "browser" ? Visibility.Visible : Visibility.Collapsed;
            SettingsPanel.Visibility = view == "settings" ? Visibility.Visible : Visibility.Collapsed;
            PhoneBoxPanel.Visibility = view == "phonebox" ? Visibility.Visible : Visibility.Collapsed;

            ApplyBookmarkBarVisibility();

            // 悬浮球仅浏览器视图显示（主页 / 设置 / 联机视图隐藏）。
            if (view == "browser")
            {
                ShowFloatingBall();
            }
            else
            {
                HideFloatingBall();
            }

            NavHomeButton.Tag = view == "home" ? "selected" : null;
            NavSettingsButton.Tag = view == "settings" ? "selected" : null;
            NavPhoneBoxButton.Tag = view == "phonebox" ? "selected" : null;

            // 底部状态栏：主页视图透明胶囊（壁纸铺到窗口底部），其余视图细条。
            ApplyStatusBarMode(view == "home");
            UpdateWallpaperVisibility();

            // 浏览器视图自动收拢侧边栏，其他视图自动展开。
            var wantCollapsed = view == "browser";
            if (sidebarCollapsed != wantCollapsed)
            {
                ToggleSidebar();
            }

            if (view == "home")
            {
                RenderQuickLinks();
            }
            if (view == "settings")
            {
                RefreshSettingsView();
            }

            // 从机画面标签仅在「浏览器视图 + 处于激活状态」时捕获键盘，其他视图一律解除。
            if (view == "browser")
            {
                UpdateClientKeyboard();
            }
            else
            {
                DetachAllClientKeyboard();
            }
        }

        private void DetachAllClientKeyboard()
        {
            foreach (var tab in tabs)
            {
                if (tab.IsClient)
                {
                    tab.ClientView.DetachKeyboard(this);
                }
            }
        }

        private void NavHome_Click(object sender, RoutedEventArgs e)
        {
            ShowView("home");
            DetectVideoThemeTrigger();
        }

        private void NavSettings_Click(object sender, RoutedEventArgs e) => ShowView("settings");

        private void NavPhoneBox_Click(object sender, RoutedEventArgs e) => ShowView("phonebox");

        private void NavHistory_Click(object sender, RoutedEventArgs e)
        {
            var win = new HistoryWindow();
            win.Owner = this;
            win.NavigateRequested += url => OpenInTab(url);
            win.ShowDialog();
        }

        private void ToggleSidebarButton_Click(object sender, RoutedEventArgs e) => ToggleSidebar();

        private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
        {
            var dark = !ThemeManager.IsDark;
            ThemeManager.Apply(dark);
            AppSettingsStore.Current.IsDarkMode = dark;
            AppSettingsStore.Save();
            UpdateThemeToggleIcon();
            SetStatus(dark ? "已切换到夜间模式" : "已切换到日间模式");
        }

        private void UpdateThemeToggleIcon()
        {
            // 日间显示月亮（点击切夜间），夜间显示太阳（点击切日间）。
            ThemeToggleButton.Content = ThemeManager.IsDark ? "\uE706" : "\uE708";
        }

        /// <summary>
        /// 收拢 / 展开侧边栏的逻辑保留（折叠容器内元素随之切换），
        /// 但左侧栏已从界面移除：SidebarColumn 宽度恒为 0。
        /// </summary>
        private void ToggleSidebar()
        {
            sidebarCollapsed = !sidebarCollapsed;
            SidebarColumn.Width = new GridLength(0);
            SidebarHeader.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
            NavHomeText.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
            NavPhoneBoxText.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
            NavHistoryText.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
            NavSettingsText.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
            ToggleSidebarText.Visibility = sidebarCollapsed ? Visibility.Collapsed : Visibility.Visible;
            ToggleSidebarIcon.Text = sidebarCollapsed ? "\uE76A" : "\uE76B";
            var pad = sidebarCollapsed ? new Thickness(0, 9, 0, 9) : new Thickness(12, 9, 12, 9);
            var align = sidebarCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            NavHomeButton.Padding = pad;
            NavPhoneBoxButton.Padding = pad;
            NavHistoryButton.Padding = pad;
            NavSettingsButton.Padding = pad;
            NavHomeButton.HorizontalContentAlignment = align;
            NavPhoneBoxButton.HorizontalContentAlignment = align;
            NavHistoryButton.HorizontalContentAlignment = align;
            NavSettingsButton.HorizontalContentAlignment = align;
            ToggleSidebarButton.Padding = pad;
            ToggleSidebarButton.HorizontalContentAlignment = align;
        }

        // ================= 视频背景主题（隐藏彩蛋：主页连点 5 次切换） =================

        /// <summary>主页导航按钮连点检测：单次点击间隔超过约 1.5 秒则重置计数，连点 5 次触发。</summary>
        private void DetectVideoThemeTrigger()
        {
            var now = DateTime.UtcNow;
            if (lastHomeClick != DateTime.MinValue &&
                (now - lastHomeClick).TotalMilliseconds > 1500)
            {
                homeClickCount = 0;
            }
            lastHomeClick = now;
            homeClickCount++;
            if (homeClickCount >= 5)
            {
                homeClickCount = 0;
                lastHomeClick = DateTime.MinValue;
                ToggleVideoTheme();
            }
        }

        /// <summary>切换视频背景主题（再连点 5 次或点主题切换按钮可切回；与日间 / 夜间主题互不影响）。</summary>
        private void ToggleVideoTheme()
        {
            videoThemeActive = !videoThemeActive;

            if (videoThemeActive)
            {
                // 一旦进入隐藏主题即解锁，解锁状态持久保持，切回经典后仍可再切回。
                videoThemeUnlocked = true;
                EnsureVideoSourceLoaded();
                BgVideo.Visibility = Visibility.Visible;
                videoSoundOn = false;
                if (BgVideo != null && BgVideo.Source != null)
                {
                    BgVideo.IsMuted = true;
                    BgVideo.Play();
                }
                ApplyGlassEffect();
                UpdateVideoThemeButtons();
                UpdateVideoSoundIcon();
                SetStatus("已切换到隐藏主题");
            }
            else
            {
                if (BgVideo != null && BgVideo.Source != null)
                {
                    BgVideo.Stop();
                }
                BgVideo.Visibility = Visibility.Collapsed;
                RestoreSolidBackgrounds();
                UpdateVideoThemeButtons();
                SetStatus("已切换到经典主题");
            }

            // 持久化解锁 / 激活状态：关闭软件重开后自动恢复。
            AppSettingsStore.Current.VideoThemeUnlocked = videoThemeUnlocked;
            AppSettingsStore.Current.VideoThemeActive = videoThemeActive;
            AppSettingsStore.Save();
        }

        /// <summary>主题切换按钮解锁后常驻显示，声音开关仅隐藏主题激活时显示。</summary>
        private void UpdateVideoThemeButtons()
        {
            ThemeSwitchButton.Visibility = videoThemeUnlocked ? Visibility.Visible : Visibility.Collapsed;
            ThemeSwitchButton.ToolTip = videoThemeActive ? "切换到经典主题" : "切换到隐藏主题";
            VideoSoundButton.Visibility = videoThemeActive ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>窗口 Loaded 时恢复持久化的视频背景主题状态（上次退出时隐藏主题激活则自动恢复视频层与玻璃材质）。</summary>
        private void RestoreVideoThemeState()
        {
            if (videoThemeActive)
            {
                EnsureVideoSourceLoaded();
                BgVideo.Visibility = Visibility.Visible;
                if (BgVideo != null && BgVideo.Source != null)
                {
                    BgVideo.IsMuted = true;
                    BgVideo.Play();
                }
                ApplyGlassEffect();
            }
            UpdateVideoThemeButtons();
        }

        /// <summary>隐藏主题激活时，把标签栏 / 工具栏 / 状态栏改为半透明白色液态玻璃，并收起主页壁纸让视频透出。</summary>
        private void ApplyGlassEffect()
        {
            var glass = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
            Sidebar.Background = glass;
            TabBarBorder.Background = glass;
            BrowserToolbar.Background = glass;
            StatusBarBorder.Background = glass;
            ShadowSidebar.Background = glass;
            UpdateWallpaperVisibility();
        }

        /// <summary>切回经典主题时，恢复标签栏 / 工具栏 / 状态栏的动态资源引用（保持日夜主题联动）并还原主页壁纸。</summary>
        private void RestoreSolidBackgrounds()
        {
            Sidebar.SetResourceReference(Border.BackgroundProperty, "Theme.SidebarBg");
            TabBarBorder.SetResourceReference(Border.BackgroundProperty, "Theme.TabBarBg");
            BrowserToolbar.SetResourceReference(Border.BackgroundProperty, "Theme.TabBarBg");
            StatusBarBorder.SetResourceReference(Border.BackgroundProperty, "Theme.CardBg");
            ShadowSidebar.SetResourceReference(Border.BackgroundProperty, "Theme.SidebarBg");
            UpdateWallpaperVisibility();
        }

        /// <summary>主题切换按钮：在隐藏主题 / 经典主题间自由切换。</summary>
        private void ThemeSwitchButton_Click(object sender, RoutedEventArgs e)
        {
            ToggleVideoTheme();
        }

        /// <summary>懒加载视频源：程序目录 Assets\video\intro.mp4，文件缺失 / 解码失败时静默容错。</summary>
        private void EnsureVideoSourceLoaded()
        {
            if (videoSourceLoaded || BgVideo == null)
            {
                return;
            }
            videoSourceLoaded = true;

            string videoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "video", "intro.mp4");
            if (!File.Exists(videoPath))
            {
                return;
            }

            try
            {
                BgVideo.Source = new Uri(videoPath, UriKind.Absolute);
                BgVideo.MediaEnded += (s, e) =>
                {
                    // 循环播放：结束后回到起点继续播放。
                    BgVideo.Position = TimeSpan.Zero;
                    BgVideo.Play();
                };
            }
            catch
            {
                // 视频解码失败等异常：保持普通背景，不崩溃。
            }
        }

        /// <summary>背景视频声音开关（有声 / 静音）。</summary>
        private void VideoSoundButton_Click(object sender, RoutedEventArgs e)
        {
            videoSoundOn = !videoSoundOn;
            if (BgVideo != null)
            {
                BgVideo.IsMuted = !videoSoundOn;
            }
            UpdateVideoSoundIcon();
            SetStatus(videoSoundOn ? "背景视频声音已开启" : "背景视频声音已关闭");
        }

        private void UpdateVideoSoundIcon()
        {
            // E767 = 有声，E74F = 静音。
            VideoSoundButton.Content = videoSoundOn ? "\uE767" : "\uE74F";
        }

        /// <summary>视频背景无缝循环：仅主题激活时每帧检查，距结束不足 50ms 提前重置到开头。</summary>
        private void VideoTheme_OnRendering(object sender, EventArgs e)
        {
            if (videoThemeActive && BgVideo != null &&
                BgVideo.Visibility == Visibility.Visible)
            {
                // 无缝循环：距结束不足 50ms 时提前重置到开头，避免 MediaEnded 后 seek 黑屏
                if (BgVideo.NaturalDuration.HasTimeSpan)
                {
                    var total = BgVideo.NaturalDuration.TimeSpan;
                    if (total > TimeSpan.Zero && (total - BgVideo.Position) <= TimeSpan.FromMilliseconds(50))
                    {
                        BgVideo.Position = TimeSpan.Zero;
                    }
                }
            }
        }

        // ================= 浏览器操作 =================

        private void ApplySpeed()
        {
            if (SpeedCombo.SelectedItem is string s && s.EndsWith("x")
                && double.TryParse(s.TrimEnd('x'), out double speed))
            {
                SpeedHack.SetSpeed(speed);
            }
        }

        private void UpdateNavButtons()
        {
            var h = CurrentHost;
            BackButton.IsEnabled = h != null && h.CanGoBack;
            ForwardButton.IsEnabled = h != null && h.CanGoForward;
        }

        private void Navigate(string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return;
            }
            if (activeTabIndex < 0 || activeTabIndex >= tabs.Count)
            {
                // 无标签时（如启动即停在主页）在地址栏输入回车：直接新建标签打开，
                // 而不是被 NavigateOnTab 的 index 校验静默丢弃（用户输入毫无反应）。
                OpenInTab(input);
                return;
            }
            NavigateOnTab(activeTabIndex, input);
        }

        private static bool IsUrl(string s)
        {
            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return s.Contains(".") && !s.Contains(" ") && !s.Contains("　");
        }

        /// <summary>把地址栏 / 搜索框输入归一化为可加载 URL：网址原样，关键词按当前设置的搜索引擎搜索。</summary>
        private static string ResolveUrl(string input)
        {
            input = (input ?? string.Empty).Trim();
            if (IsUrl(input))
            {
                return input.Contains("://") ? input : "http://" + input;
            }
            string template = SearchEngines.GetTemplate(AppSettingsStore.Current.SearchEngine);
            return template + Uri.EscapeDataString(input);
        }

        private void HomeSearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                SubmitHomeSearch();
            }
        }

        /// <summary>搜索框回车与蓝色搜索按钮共用的搜索动作：在标签中打开并清空输入。</summary>
        private void SubmitHomeSearch()
        {
            if (string.IsNullOrWhiteSpace(HomeSearchBox.Text))
            {
                return;
            }
            OpenInTab(HomeSearchBox.Text);
            HomeSearchBox.Text = string.Empty;
        }

        private void HomeSearchButton_Click(object sender, RoutedEventArgs e)
        {
            SubmitHomeSearch();
        }

        private void HomeSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            HomeSearchHint.Visibility = string.IsNullOrEmpty(HomeSearchBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void AddressBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                Navigate(AddressBox.Text);
            }
        }

        /// <summary>地址栏为空时显示占位文字「搜索网址或 Web 地址」。</summary>
        private void AddressBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (AddressHint == null)
            {
                return;
            }
            AddressHint.Visibility = string.IsNullOrEmpty(AddressBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        // ================= 本地 swf 游玩 =================

        private void OpenLocalSwfButton_Click(object sender, RoutedEventArgs e)
        {
            OpenLocalSwf();
        }

        /// <summary>弹出文件选择框，选中本地 .swf 后在新标签页用 Flash 打开。</summary>
        private void OpenLocalSwf()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择本地 swf 文件",
                Filter = "Flash 文件 (*.swf)|*.swf|所有文件 (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false
            };

            if (dlg.ShowDialog(this) != true)
            {
                return;
            }

            OpenLocalSwfFile(dlg.FileName);
        }

        /// <summary>校验并打开指定路径的本地 swf（路径含中文 / 空格亦可）。</summary>
        private void OpenLocalSwfFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                // 兜底校验扩展名，避免用户绕过过滤器选中其它类型。
                if (!string.Equals(Path.GetExtension(path), ".swf", StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show("请选择 .swf 格式的 Flash 文件。", "页游++",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var wrapperUri = LocalSwfPlayer.CreateWrapper(path);
                var swfUri = LocalSwfPlayer.ToFileUri(path);

                // 新标签页加载包装 HTML，标题取 swf 文件名，地址栏展示 swf 的 file:// 路径。
                // skipHistory 在 CreateTab 内同步设置；DisplayAddress 也在事件派发前同步赋值，
                // 保证 OnTabAddressChanged / ApplyActiveTab 读取到最终值，不依赖隐式时序。
                var idx = CreateTab(wrapperUri, null, skipHistory: true);
                tabs[idx].DisplayAddress = swfUri;
                activeTabIndex = idx;
                ApplyActiveTab();
                ShowView("browser");
                AddressBox.Text = swfUri;
                SetStatus("已打开本地 swf：" + Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法打开本地 swf：" + ex.Message, "页游++",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                SetStatus("打开本地 swf 失败");
            }
        }

        private void BackButton_Click(object sender, RoutedEventArgs e) => CurrentHost?.Back();
        private void ForwardButton_Click(object sender, RoutedEventArgs e) => CurrentHost?.Forward();
        private void ReloadButton_Click(object sender, RoutedEventArgs e) => CurrentHost?.Reload();
        private void HomeButton_Click(object sender, RoutedEventArgs e) => ShowView("home");

        private void SpeedCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ApplySpeed();
        }

        // ================= 页面缩放（滑块无级 + 按站记忆） =================

        private void ApplyStoredZoom(BrowserTab tab)
        {
            var addr = tab.Host.Address;
            if (string.IsNullOrEmpty(addr) || addr == "about:blank")
            {
                return;
            }
            var percent = ZoomStore.Get(addr);
            if (Math.Abs(percent - 100) > 0.5)
            {
                tab.Host.SetZoomPercent(percent);
            }
        }

        private void ZoomButton_Click(object sender, RoutedEventArgs e)
        {
            var h = CurrentHost;
            if (h == null)
            {
                return;
            }
            var addr = h.Address;
            var current = string.IsNullOrEmpty(addr) || addr == "about:blank"
                ? 100
                : ZoomStore.Get(addr);

            updatingZoomUi = true;
            ZoomSlider.Value = current;
            ZoomValueText.Text = ((int)current) + "%";
            updatingZoomUi = false;
            ZoomPopup.IsOpen = true;
        }

        private void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // XAML 解析设置 Minimum/Maximum 时就会触发本事件，此时构造函数尚未执行、
            // zoomDebounce / ZoomValueText 可能还是 null，必须判空。
            if (ZoomValueText != null)
            {
                ZoomValueText.Text = ((int)e.NewValue) + "%";
            }
            if (updatingZoomUi || zoomDebounce == null)
            {
                return;
            }
            // debounce：拖动停止后才真正应用，避免高频 SetZoomLevel + 磁盘写入卡顿。
            pendingZoomPercent = e.NewValue;
            zoomDebounce.Stop();
            zoomDebounce.Start();
        }

        private void ApplyZoomNow()
        {
            var h = CurrentHost;
            if (h == null)
            {
                return;
            }
            h.SetZoomPercent(pendingZoomPercent);
            var addr = h.Address;
            if (!string.IsNullOrEmpty(addr) && addr != "about:blank")
            {
                ZoomStore.Set(addr, pendingZoomPercent);
            }
        }

        private void ZoomResetButton_Click(object sender, RoutedEventArgs e)
        {
            updatingZoomUi = true;
            ZoomSlider.Value = 100;
            updatingZoomUi = false;
            ZoomValueText.Text = "100%";

            pendingZoomPercent = 100;
            zoomDebounce.Stop();
            ApplyZoomNow();
        }

        // ================= 收藏 =================

        private void FavoriteButton_Click(object sender, RoutedEventArgs e)
        {
            var h = CurrentHost;
            if (h == null)
            {
                return;
            }
            var url = h.Address;
            if (string.IsNullOrEmpty(url) || url == "about:blank")
            {
                SetStatus("当前页面无法收藏");
                return;
            }

            var dlg = new SaveBookmarkWindow(url, h.Title) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                if (dlg.RemoveExisting)
                {
                    Favorites.RemoveByUrl(url);
                    SetStatus("已取消收藏");
                }
                else
                {
                    var folder = dlg.SelectedFolder;
                    if (!string.IsNullOrEmpty(dlg.NewFolderName))
                    {
                        // P0：新建文件夹只建到顶层（选父级放 P1）。
                        folder = Favorites.AddFolder(dlg.NewFolderName, null);
                    }
                    Favorites.AddBookmark(url, dlg.BookmarkName, folder);
                    SetStatus("已收藏");
                }
            }
            UpdateFavoriteButton();
        }

        private void UpdateFavoriteButton()
        {
            var h = CurrentHost;
            var fav = h != null && !string.IsNullOrEmpty(h.Address) && Favorites.Contains(h.Address);
            // E735 = 实心星（已收藏），E734 = 空心星（未收藏）。
            FavoriteButton.Content = fav ? "\uE735" : "\uE734";
            FavoriteButton.Foreground = fav
                ? (Brush)FindResource("Theme.Accent")
                : (Brush)FindResource("Theme.TextPrimary");
        }

        private void OnFavoritesChanged()
        {
            Dispatcher.InvokeAsync(() => UpdateFavoriteButton());
        }

        /// <summary>根据当前视图与「显示书签栏」开关，决定书签栏可见性。</summary>
        private void ApplyBookmarkBarVisibility()
        {
            bool show = AppSettingsStore.Current.ShowBookmarkBar;
            bool inMainView = HomePanel.Visibility == Visibility.Visible ||
                              BrowserView.Visibility == Visibility.Visible;
            BookmarkBar.Visibility = show && inMainView ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ShowBookmarkBarCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (ShowBookmarkBarCheckBox == null)
            {
                return;
            }
            AppSettingsStore.Current.ShowBookmarkBar = ShowBookmarkBarCheckBox.IsChecked == true;
            AppSettingsStore.Save();
            ApplyBookmarkBarVisibility();
        }

        /// <summary>「主页显示天气」开关：立即保存并生效；关闭时彻底不再发起天气请求。</summary>
        private void ShowWeatherCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            AppSettingsStore.Current.ShowHomeWeather = ShowWeatherCheckBox.IsChecked == true;
            AppSettingsStore.Save();
            if (ShowWeatherCheckBox.IsChecked == true)
            {
                LoadHomeWeather();
            }
            else
            {
                HomeWeatherPanel.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>按当前设置的搜索引擎 key 回填下拉框选中项。</summary>
        private void SelectSearchEngine(string key)
        {
            if (SearchEngineComboBox == null)
            {
                return;
            }
            foreach (var item in SearchEngineComboBox.Items)
            {
                if (item is ComboBoxItem cbi &&
                    string.Equals(cbi.Tag as string, key, StringComparison.OrdinalIgnoreCase))
                {
                    SearchEngineComboBox.SelectedItem = item;
                    return;
                }
            }
            if (SearchEngineComboBox.Items.Count > 0)
            {
                SearchEngineComboBox.SelectedIndex = 0;
            }
        }

        private void SearchEngineComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SearchEngineComboBox == null)
            {
                return;
            }
            var item = SearchEngineComboBox.SelectedItem as ComboBoxItem;
            if (item == null)
            {
                return;
            }
            string key = item.Tag as string;
            if (string.IsNullOrEmpty(key) ||
                string.Equals(key, AppSettingsStore.Current.SearchEngine, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            AppSettingsStore.Current.SearchEngine = key;
            AppSettingsStore.Save();
        }

        private void FavoritesButton_Click(object sender, RoutedEventArgs e)
        {
            var win = new FavoritesWindow();
            win.Owner = this;
            win.NavigateRequested += url => OpenInTab(url);
            win.ShowDialog();
        }

        private void ClearCacheButton_Click(object sender, RoutedEventArgs e)
        {
            CacheManager.ClearCache(() =>
            {
                SetStatus("缓存已清理");
                MessageBox.Show("缓存已清理（登录状态已保留）。", "页游++", MessageBoxButton.OK, MessageBoxImage.Information);
            });
        }

        // ================= 密码管理器 =================

        /// <summary>登录表单提交捕获：判重后弹保存/更新窗（密码不同弹更新，相同静默）。</summary>
        private void OnLoginCaptured(BrowserTab tab, string username, string password, string origin, string actionUrl)
        {
            if (string.IsNullOrWhiteSpace(password))
            {
                return;
            }

            var existing = PasswordManager.Find(origin, username);
            if (existing == null)
            {
                var prompt = new PasswordSavePromptWindow(origin, username, isUpdate: false) { Owner = this };
                if (prompt.ShowDialog() == true)
                {
                    PasswordManager.Save(origin, username, password, actionUrl);
                    SetStatus("已保存密码");
                }
                return;
            }

            var existingPlain = PasswordManager.Decrypt(existing.PasswordEncrypted);
            if (existingPlain != password)
            {
                var prompt = new PasswordSavePromptWindow(origin, username, isUpdate: true) { Owner = this };
                if (prompt.ShowDialog() == true)
                {
                    PasswordManager.Update(origin, existing.Username, username, password);
                    SetStatus("已更新密码");
                }
            }
            // 密码相同则静默跳过。
        }

        /// <summary>输入框聚焦：有已存账号则在输入框下方弹填充浮层。</summary>
        private void OnLoginFieldFocused(BrowserTab tab, string origin, string rectJson)
        {
            if (!IsActiveTab(tab))
            {
                return;
            }
            if (!TryParseRect(rectJson, out double x, out double y, out double w, out double h))
            {
                return;
            }

            var entries = PasswordManager.GetForSite(origin);
            if (entries.Count == 0)
            {
                ClosePasswordFillPopup();
                return;
            }

            var host = tab.Host;
            var screen = host.ViewportToScreen(x, y + h);
            var dip = DeviceToDip(new Point(screen.X, screen.Y));
            ShowPasswordFillPopup(host, dip.X, dip.Y, entries);
        }

        private void ShowPasswordFillPopup(BrowserHost host, double screenX, double screenY,
            System.Collections.Generic.List<PasswordEntry> entries)
        {
            if (passwordFillPopup == null)
            {
                passwordFillPopup = new PasswordFillPopup();
                passwordFillPopup.EntrySelected += entry =>
                {
                    passwordFillHost?.FillPassword(entry.Username, PasswordManager.Decrypt(entry.PasswordEncrypted));
                    SetStatus("已填充账号密码");
                };
            }
            passwordFillHost = host;
            passwordFillPopup.ShowAt(screenX, screenY, entries);
        }

        private void ClosePasswordFillPopup()
        {
            passwordFillHost = null;
            passwordFillPopup?.Hide();
        }

        private void PasswordManagerButton_Click(object sender, RoutedEventArgs e)
        {
            var win = new PasswordManagerWindow { Owner = this };
            win.ShowDialog();
        }

        private static bool TryParseRect(string json, out double x, out double y, out double w, out double h)
        {
            x = y = w = h = 0;
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }
            try
            {
                var o = JObject.Parse(json);
                x = (double?)o["x"] ?? 0;
                y = (double?)o["y"] ?? 0;
                w = (double?)o["w"] ?? 0;
                h = (double?)o["h"] ?? 0;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>屏幕物理像素 → WPF 设备无关单位（DIP）。</summary>
        private Point DeviceToDip(Point device)
        {
            var source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                return source.CompositionTarget.TransformFromDevice.Transform(device);
            }
            return device;
        }


        // ================= 远程联机：从机画面标签页 =================

        /// <summary>
        /// 从机配对成功后，新建一个标签页显示主机画面并承载虚拟按键操控。
        /// </summary>
        private void OpenClientTab(RelayTunnel tunnel)
        {
            var view = new PhoneBoxClientView();
            var tab = new BrowserTab
            {
                ClientView = view,
                Title = "联机 · 从机",
            };
            view.ConnectedChanged += isConnected =>
            {
                Dispatcher.InvokeAsync(() =>
                {
                    tab.Title = isConnected ? "联机 · 从机" : "联机 · 已断开";
                    RenderTabs();
                });
            };

            tabs.Add(tab);
            BrowserContainer.Children.Add(view);

            view.Start(tunnel);

            activeTabIndex = tabs.Count - 1;
            ApplyActiveTab();
            ShowView("browser");
            PhoneBoxPanel.OnClientTabOpened();
        }

        // ================= 快捷入口 =================

        private void OnQuickLinkIconUpdated()
        {
            Dispatcher.InvokeAsync(RenderQuickLinks);
        }

        private void RenderQuickLinks()
        {
            QuickLinkPanel.Children.Clear();
            var iconFont = (FontFamily)FindResource("IconFont");
            var buttonStyle = (Style)FindResource("QuickLinkButton");
            var blockStyle = (Style)FindResource("QuickLinkIconBlock");
            var shadow = (System.Windows.Media.Effects.Effect)FindResource("HomeTextShadow");
            int firstEmpty = -1;

            for (int i = 0; i < QuickLinks.SlotCount; i++)
            {
                var item = QuickLinks.Get(i);
                if (item == null)
                {
                    if (firstEmpty < 0)
                    {
                        firstEmpty = i;
                    }
                    continue;
                }

                int index = i;
                var display = QuickLinks.GetDisplayName(item);

                // 图标块（56x56 圆角 14 半透明白底）：站点图标，缺失时回退地球字形。
                var block = new Border { Style = blockStyle };
                UIElement icon = null;
                if (!string.IsNullOrEmpty(item.IconPath) && File.Exists(item.IconPath))
                {
                    try
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.UriSource = new Uri(item.IconPath);
                        bi.DecodePixelWidth = 68;
                        bi.EndInit();
                        bi.Freeze();
                        icon = new Image { Source = bi, Width = 34, Height = 34 };
                    }
                    catch
                    {
                        icon = null;
                    }
                }
                if (icon == null)
                {
                    icon = new TextBlock
                    {
                        Text = "\uE774",
                        FontFamily = iconFont,
                        FontSize = 24,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = (Brush)FindResource("Theme.Accent")
                    };
                }
                block.Child = icon;

                var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                stack.Children.Add(block);
                stack.Children.Add(new TextBlock
                {
                    Text = display,
                    FontSize = 11,
                    Margin = new Thickness(0, 6, 0, 0),
                    MaxWidth = 76,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = Brushes.White,
                    Effect = shadow
                });

                var btn = new Button
                {
                    Style = buttonStyle,
                    Tag = index,
                    Content = stack,
                    ToolTip = item.Url
                };
                btn.Click += QuickLinkButton_Click;

                var menu = new ContextMenu();
                var deleteItem = new MenuItem { Header = "删除", Tag = index, FontSize = 13 };
                deleteItem.Click += (s, e) =>
                {
                    QuickLinks.Remove((int)deleteItem.Tag);
                    RenderQuickLinks();
                    SetStatus("已删除快捷入口");
                };
                menu.Items.Add(deleteItem);
                btn.ContextMenu = menu;

                QuickLinkPanel.Children.Add(btn);
            }

            // 末尾「+」添加快捷方式（仅在还有空位时显示，添加到第一个空位）。
            if (firstEmpty >= 0)
            {
                int index = firstEmpty;
                var addBlock = new Border { Style = blockStyle };
                addBlock.Child = new TextBlock
                {
                    Text = "\uE710",
                    FontFamily = iconFont,
                    FontSize = 18,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x3A, 0x3F, 0x47))
                };
                var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                stack.Children.Add(addBlock);
                stack.Children.Add(new TextBlock
                {
                    Text = "添加快捷方式",
                    MaxWidth = 76,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontSize = 11,
                    Margin = new Thickness(0, 6, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Foreground = Brushes.White,
                    Effect = shadow
                });
                var btn = new Button
                {
                    Style = buttonStyle,
                    Tag = index,
                    Content = stack,
                    ToolTip = "点击添加快捷入口"
                };
                btn.Click += QuickLinkButton_Click;
                QuickLinkPanel.Children.Add(btn);
            }
        }

        private void QuickLinkButton_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button btn) || !(btn.Tag is int index))
            {
                return;
            }

            var item = QuickLinks.Get(index);
            if (item == null)
            {
                OpenQuickLinkWindow(index);
            }
            else
            {
                OpenInTab(item.Url);
            }
        }

        private void OpenQuickLinkWindow(int index)
        {
            var win = new QuickLinkWindow();
            win.Owner = this;
            if (win.ShowDialog() == true)
            {
                QuickLinks.Set(index, win.Url, win.LinkName);
                RenderQuickLinks();
                SetStatus("已保存快捷入口");
            }
        }

        // ================= 缓存自动清理 =================

        private void CacheTimer_Tick(object sender, EventArgs e)
        {
            // 阈值判断 + 后台清理由 CacheCleaner 负责；测量结果回传用于标题栏展示缓存量。
            CacheCleaner.EnsureBelowThreshold(
                onMeasured: size => lastCacheSize = size,
                onCleaned: () => SetStatus("缓存已超过阈值，已自动清理"));
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024L * 1024L)
            {
                return (bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.0") + " GB";
            }
            if (bytes >= 1024L * 1024L)
            {
                return (bytes / (1024.0 * 1024.0)).ToString("0.0") + " MB";
            }
            if (bytes >= 1024L)
            {
                return (bytes / 1024.0).ToString("0.0") + " KB";
            }
            return bytes + " B";
        }

        private void SetStatus(string text)
        {
            StatusText.Text = text ?? string.Empty;
        }

        // ================= 下载反馈（Chrome 风底部下载面板） =================

        private void OnDownloadsChanged()
        {
            // DownloadManager 的 Changed 可能在 CEF 非 UI 线程触发，统一切回 UI 线程；
            // 用脏标记 + 200ms 定时器节流，避免高频进度回调导致列表全量重建抖动。
            Dispatcher.InvokeAsync(() =>
            {
                downloadRefreshPending = true;
                if (!downloadRefreshTimer.IsEnabled)
                {
                    downloadRefreshTimer.Start();
                }
            });
        }

        /// <summary>强制重算下载面板 Popup 的定位（窗口移动 / 缩放 / 最大化还原时兜底跟随）。</summary>
        private void RepositionDownloadPopup()
        {
            if (DownloadPopup == null || !DownloadPopup.IsOpen)
            {
                return;
            }
            // Placement="Top" 模式下 VerticalOffset 参与定位，微调即触发 Popup 重新对齐锚点。
            var offset = DownloadPopup.VerticalOffset;
            DownloadPopup.VerticalOffset = offset + 0.01;
            DownloadPopup.VerticalOffset = offset;
        }

        private void RefreshDownloadPanel()
        {
            var items = DownloadManager.Instance.Snapshot();
            if (items.Count == 0)
            {
                DownloadPopup.IsOpen = false;
                downloadPanelDismissed = false;
                knownDownloadIds.Clear();
                return;
            }

            // 出现新下载时自动重新弹出面板（用户手动关闭后，旧下载继续进度不打扰）。
            var currentIds = new HashSet<int>(items.Select(x => x.Id));
            bool hasNew = currentIds.Any(id => !knownDownloadIds.Contains(id));
            knownDownloadIds = currentIds;
            if (hasNew)
            {
                downloadPanelDismissed = false;
            }

            DownloadPopup.IsOpen = !downloadPanelDismissed;

            DownloadList.Children.Clear();
            foreach (var item in items)
            {
                DownloadList.Children.Add(BuildDownloadItemUi(item));
            }
        }

        private UIElement BuildDownloadItemUi(DownloadEntry entry)
        {
            var border = new Border
            {
                Margin = new Thickness(0, 0, 0, 6),
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0)
            };
            border.SetResourceReference(Border.BackgroundProperty, "Theme.WindowBg");

            var root = new StackPanel();

            // 首行：文件名 + 状态文字。
            var header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(entry.FileName) ? "download.bin" : entry.FileName,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = entry.FullPath
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextPrimary");
            Grid.SetColumn(nameText, 0);
            header.Children.Add(nameText);

            var statusText = new TextBlock
            {
                Text = FormatDownloadStatus(entry),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            ApplyStatusForeground(statusText, entry.Status);
            Grid.SetColumn(statusText, 1);
            header.Children.Add(statusText);
            root.Children.Add(header);

            // 进度条仅下载中显示。
            if (entry.Status == DownloadStatus.Downloading)
            {
                root.Children.Add(new ProgressBar
                {
                    Minimum = 0,
                    Maximum = 100,
                    Value = ClampPercent(entry.PercentComplete),
                    Height = 6,
                    Margin = new Thickness(0, 8, 0, 0)
                });
            }

            // 操作区：下载中可取消；完成后可打开 / 在文件夹中显示；其它终止态可移除。
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 8, 0, 0)
            };

            if (entry.Status == DownloadStatus.Downloading)
            {
                // 尚未拿到 CEF 取消回调前禁用取消，避免点击静默无效。
                var cancelBtn = MakeDownloadButton("取消", () =>
                {
                    DownloadManager.Instance.Cancel(entry.Id);
                }, enabled: entry.CanCancel);
                if (!entry.CanCancel)
                {
                    cancelBtn.ToolTip = "正在准备，稍候可取消";
                }
                actions.Children.Add(cancelBtn);
            }
            else if (entry.Status == DownloadStatus.Completed)
            {
                actions.Children.Add(MakeDownloadButton("打开", () => OpenDownload(entry)));
                actions.Children.Add(MakeDownloadButton("在文件夹中显示", () => RevealDownload(entry)));
            }
            else
            {
                actions.Children.Add(MakeDownloadButton("移除", () =>
                {
                    DownloadManager.Instance.Remove(entry.Id);
                }));
            }
            root.Children.Add(actions);

            border.Child = root;
            return border;
        }

        private Button MakeDownloadButton(string text, Action onClick, bool enabled = true)
        {
            var btn = new Button
            {
                Style = (Style)FindResource("SmallButton"),
                Content = text,
                Margin = new Thickness(0, 0, 6, 0),
                IsEnabled = enabled
            };
            btn.Click += (s, e) => onClick();
            return btn;
        }

        private static string FormatDownloadStatus(DownloadEntry entry)
        {
            switch (entry.Status)
            {
                case DownloadStatus.Downloading:
                    return "下载中 " + ClampPercent(entry.PercentComplete) + "%";
                case DownloadStatus.Completed:
                    return "已完成";
                case DownloadStatus.Cancelled:
                    return "已取消";
                case DownloadStatus.Failed:
                    return "下载失败 / 已中断";
                default:
                    return string.Empty;
            }
        }

        private static int ClampPercent(int percent)
        {
            if (percent < 0)
            {
                return 0;
            }
            if (percent > 100)
            {
                return 100;
            }
            return percent;
        }

        private void ApplyStatusForeground(TextBlock tb, DownloadStatus status)
        {
            switch (status)
            {
                case DownloadStatus.Downloading:
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "Theme.Accent");
                    break;
                case DownloadStatus.Completed:
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextSecondary");
                    break;
                case DownloadStatus.Cancelled:
                case DownloadStatus.Failed:
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "Theme.Danger");
                    break;
                default:
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "Theme.TextSecondary");
                    break;
            }
        }

        private void OpenDownload(DownloadEntry entry)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(entry.FullPath) || !File.Exists(entry.FullPath))
                {
                    SetStatus("文件不存在：" + entry.FileName);
                    return;
                }
                Process.Start(new ProcessStartInfo(entry.FullPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                SetStatus("打开文件失败：" + ex.Message);
            }
        }

        private void RevealDownload(DownloadEntry entry)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(entry.FullPath))
                {
                    SetStatus("路径无效：" + entry.FileName);
                    return;
                }
                var full = Path.GetFullPath(entry.FullPath);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "/select,\"" + full + "\"",
                    UseShellExecute = false
                });
            }
            catch (Exception ex)
            {
                SetStatus("在文件夹中显示失败：" + ex.Message);
            }
        }

        private void ClearCompletedButton_Click(object sender, RoutedEventArgs e)
        {
            DownloadManager.Instance.ClearCompleted();
        }

        private void CloseDownloadPanelButton_Click(object sender, RoutedEventArgs e)
        {
            downloadPanelDismissed = true;
            DownloadPopup.IsOpen = false;
        }

        private void DownloadsButton_Click(object sender, RoutedEventArgs e)
        {
            // 工具栏「下载」按钮：手动重开被关闭的下载面板。
            downloadPanelDismissed = false;
            RefreshDownloadPanel();
        }

        // ================= 全屏沉浸式 + 右下角悬浮球 =================

        /// <summary>懒创建悬浮球窗口（Owner=this，独立置顶 HWND），并订阅主窗口联动事件。</summary>
        private void EnsureFloatingBall()
        {
            if (floatingBall != null)
            {
                return;
            }

            floatingBall = new FloatingBallWindow { Owner = this };
            floatingBall.ImmersiveToggleRequested += OnFloatingBallToggle;

            // 随主窗口移动 / 缩放 / 最大化联动；最小化时隐藏悬浮球。
            LocationChanged += (s, e) => floatingBall.Reposition();
            SizeChanged += (s, e) => floatingBall.Reposition();
            StateChanged += (s, e) =>
            {
                if (WindowState == WindowState.Minimized)
                {
                    floatingBall.HideBall();
                }
                else if (BrowserView.Visibility == Visibility.Visible)
                {
                    floatingBall.ShowBall();
                }
            };
        }

        private void ShowFloatingBall()
        {
            EnsureFloatingBall();
            floatingBall.ShowBall();
        }

        private void HideFloatingBall()
        {
            floatingBall?.HideBall();
        }

        private void OnFloatingBallToggle()
        {
            if (immersive)
            {
                ExitImmersive();
            }
            else
            {
                EnterImmersive();
            }
        }

        /// <summary>
        /// 进入应用内沉浸式：隐藏自身边栏 / 工具栏 / 标签条 / 书签栏 / 状态栏（含底部音量条），
        /// 仅保留游戏画面并按进入前的纵横比等比居中（letterbox 黑边），保留系统任务栏与窗口边框。
        /// </summary>
        private void EnterImmersive()
        {
            if (immersive)
            {
                return;
            }
            immersive = true;

            // 纵横比基准 = 进入沉浸式前 BrowserContainer 的实际宽高比（兜底 16:9）。
            immersiveAspectRatio = BrowserContainer.ActualWidth > 0 && BrowserContainer.ActualHeight > 0
                ? BrowserContainer.ActualWidth / BrowserContainer.ActualHeight
                : 16.0 / 9.0;

            // 快照当前 UI 状态，退出时逐项还原。
            immersiveSidebarWidth = SidebarColumn.Width;
            immersiveShadowSidebarWidth = ShadowSidebarColumn.Width;
            immersiveSidebarVisibility = Sidebar.Visibility;
            immersiveShadowPopupOpen = ShadowPopup.IsOpen;
            immersiveTabBarVisibility = TabBarBorder.Visibility;
            immersiveBookmarkBarVisibility = BookmarkBar.Visibility;
            immersiveToolbarVisibility = BrowserToolbar.Visibility;
            immersiveStatusBarVisibility = StatusBarBorder.Visibility;
            immersiveContainerBg = BrowserContainer.Background;

            // 隐藏左侧边栏（列宽 0 + Collapsed）、影子浮层、顶部标签条、书签栏、浏览器工具栏、底部状态栏（含音量条）。
            SidebarColumn.Width = new GridLength(0);
            Sidebar.Visibility = Visibility.Collapsed;
            ShadowSidebarColumn.Width = new GridLength(0);
            SetShadowSidebar(false);
            TabBarBorder.Visibility = Visibility.Collapsed;
            BookmarkBar.Visibility = Visibility.Collapsed;
            BrowserToolbar.Visibility = Visibility.Collapsed;
            StatusBarBorder.Visibility = Visibility.Collapsed;

            // 强制布局，拿到隐藏 chrome 后的可用区。
            UpdateLayout();

            // letterbox：黑边填充 + 等比缩放。
            // HwndHost 禁用 RenderTransform / LayoutTransform，只能直接改 Width/Height + Alignment。
            BrowserContainer.Background = Brushes.Black;
            immersiveHost = CurrentHost; // 联机从机画面标签的 Host 为 null，跳过等比缩放。
            ApplyImmersiveLetterbox();

            // 只在沉浸式期间挂载全局 Esc 钩子，退出即卸载。
            immersiveEscHook.Start();
            // 沉浸式下标签栏隐藏、letterbox 绑定单一宿主，切标签无意义且会破坏缩放，
            // 因此期间禁用标签切换快捷键，退出沉浸式时再恢复。
            tabSwitchHook.Stop();
            floatingBall?.SetImmersive(true);
            SetStatus("已进入全屏沉浸式浏览（按 Esc 退出）");
        }

        /// <summary>
        /// 按进入沉浸式时的纵横比，把当前浏览器宿主等比缩放居中到可用区（黑边填充）。
        /// 沉浸式期间窗口 resize 会重复调用本方法以重算 letterbox。
        /// </summary>
        private void ApplyImmersiveLetterbox()
        {
            if (!immersive || immersiveHost == null)
            {
                return;
            }

            double availW = BrowserContainer.ActualWidth;
            double availH = BrowserContainer.ActualHeight;
            if (availW <= 0 || availH <= 0)
            {
                return;
            }

            double fitW = Math.Min(availW, availH * immersiveAspectRatio);
            double fitH = fitW / immersiveAspectRatio;

            // 超高窗口反向收敛，避免算出的高度超出可用区。
            if (fitH > availH)
            {
                fitH = availH;
                fitW = fitH * immersiveAspectRatio;
            }

            immersiveHost.Width = fitW;
            immersiveHost.Height = fitH;
            immersiveHost.HorizontalAlignment = HorizontalAlignment.Center;
            immersiveHost.VerticalAlignment = VerticalAlignment.Center;
        }

        /// <summary>退出沉浸式：还原全部 UI 与浏览器宿主布局。</summary>
        private void ExitImmersive()
        {
            if (!immersive)
            {
                return;
            }
            immersive = false;

            immersiveEscHook.Stop();
            // 退出沉浸式后恢复标签切换快捷键（Start 幂等，若已在运行则不会重复挂载）。
            tabSwitchHook.Start();

            // 还原浏览器宿主为拉伸填充。
            if (immersiveHost != null)
            {
                immersiveHost.Width = double.NaN;
                immersiveHost.Height = double.NaN;
                immersiveHost.HorizontalAlignment = HorizontalAlignment.Stretch;
                immersiveHost.VerticalAlignment = VerticalAlignment.Stretch;
                immersiveHost = null;
            }
            BrowserContainer.Background = immersiveContainerBg;

            // 还原全部 UI 状态（影子浮层走 SetShadowSidebar，保证 shadowSidebarExpanded /
            // ShadowContent.Visibility / 列表内容一并同步，不能直写 IsOpen）。
            SidebarColumn.Width = immersiveSidebarWidth;
            ShadowSidebarColumn.Width = immersiveShadowSidebarWidth;
            Sidebar.Visibility = immersiveSidebarVisibility;
            SetShadowSidebar(immersiveShadowPopupOpen);
            TabBarBorder.Visibility = immersiveTabBarVisibility;
            BookmarkBar.Visibility = immersiveBookmarkBarVisibility;
            BrowserToolbar.Visibility = immersiveToolbarVisibility;
            StatusBarBorder.Visibility = immersiveStatusBarVisibility;

            floatingBall?.SetImmersive(false);
            SetStatus("已退出全屏沉浸式浏览");
        }

        // ================= 影子 =================

        private void ShadowToggleButton_Click(object sender, RoutedEventArgs e)
        {
            SetShadowSidebar(!shadowSidebarExpanded);
        }

        /// <summary>打开 / 关闭影子浮层（Popup 锚定工具栏影子按钮，可盖在网页之上）。</summary>
        private void SetShadowSidebar(bool expanded)
        {
            shadowSidebarExpanded = expanded;
            ShadowSidebarColumn.Width = new GridLength(0);
            ShadowContent.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            ShadowPopup.IsOpen = expanded;
            if (expanded)
            {
                RenderShadowList();
            }
        }

        /// <summary>
        /// 导航到某个网站后检查：若有影子则给影子按钮加小圆点提示（不自动弹出浮层打扰用户）。
        /// </summary>
        private void CheckShadowAutoExpand()
        {
            var h = CurrentHost;
            var addr = h != null ? h.Address : string.Empty;
            bool hasShadow = !string.IsNullOrEmpty(addr) && addr != "about:blank"
                             && ShadowManager.HasShadowForHost(addr);
            ShadowDot.Visibility = hasShadow ? Visibility.Visible : Visibility.Collapsed;
            if (shadowSidebarExpanded)
            {
                RenderShadowList();
            }
        }

        private void AddShadowButton_Click(object sender, RoutedEventArgs e)
        {
            var h = CurrentHost;
            if (h == null || string.IsNullOrEmpty(h.Address) || h.Address == "about:blank")
            {
                SetStatus("请先打开一个网页再添加影子");
                return;
            }

            var win = new ShadowWindow { Owner = this };
            if (win.ShowDialog() == true)
            {
                var shadow = ShadowManager.Add(win.ShadowName, h.Address, h.Address);
                RenderShadowList();
                SetStatus("已添加影子：" + shadow.Name);
                OpenShadow(shadow);
            }
        }

        private void RenderShadowList()
        {
            ShadowList.Children.Clear();
            var h = CurrentHost;
            var host = h != null ? h.Address : string.Empty;
            var shadows = ShadowManager.GetForHost(host);
            ShadowListTitle.Text = shadows.Count > 0
                ? "已添加的影子（" + shadows.Count + "）"
                : "当前网站暂无影子";

            foreach (var sh in shadows)
            {
                var grid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var openBtn = new Button
                {
                    Style = (Style)FindResource("ShadowItemButton"),
                    Content = sh.Name,
                    Tag = sh.Id,
                    ToolTip = sh.Url
                };
                openBtn.Click += ShadowOpen_Click;
                Grid.SetColumn(openBtn, 0);
                grid.Children.Add(openBtn);

                var iconStyle = (Style)FindResource("IconButton");
                var renameBtn = new Button
                {
                    Style = iconStyle,
                    Content = "\uE70F",
                    FontFamily = (FontFamily)FindResource("IconFont"),
                    Tag = sh.Id,
                    Width = 28,
                    Height = 28,
                    Margin = new Thickness(4, 0, 0, 0),
                    FontSize = 11,
                    ToolTip = "重命名影子"
                };
                renameBtn.Click += ShadowRename_Click;
                Grid.SetColumn(renameBtn, 1);
                grid.Children.Add(renameBtn);

                var delBtn = new Button
                {
                    Style = iconStyle,
                    Content = "\uE74D",
                    FontFamily = (FontFamily)FindResource("IconFont"),
                    Tag = sh.Id,
                    Width = 28,
                    Height = 28,
                    Margin = new Thickness(2, 0, 0, 0),
                    FontSize = 11,
                    ToolTip = "删除影子"
                };
                delBtn.Click += ShadowDelete_Click;
                Grid.SetColumn(delBtn, 2);
                grid.Children.Add(delBtn);

                ShadowList.Children.Add(grid);
            }
        }

        private void ShadowOpen_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string id)
            {
                var sh = ShadowManager.Items.FirstOrDefault(x => x.Id == id);
                if (sh != null)
                {
                    OpenShadow(sh);
                }
            }
        }

        private void ShadowRename_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button btn) || !(btn.Tag is string id))
            {
                return;
            }
            var sh = ShadowManager.Items.FirstOrDefault(x => x.Id == id);
            if (sh == null)
            {
                return;
            }
            var win = new ShadowWindow(sh.Name) { Owner = this };
            if (win.ShowDialog() == true)
            {
                ShadowManager.Rename(id, win.ShadowName);
                RenderShadowList();
                SetStatus("已重命名影子：" + ShadowManager.Items.FirstOrDefault(x => x.Id == id)?.Name);
            }
        }

        private void ShadowDelete_Click(object sender, RoutedEventArgs e)
        {
            if (!(sender is Button btn) || !(btn.Tag is string id))
            {
                return;
            }
            var confirm = MessageBox.Show("删除该影子及其数据？此操作不可恢复。",
                "页游++", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (confirm == MessageBoxResult.Yes)
            {
                ShadowManager.Remove(id);
                RenderShadowList();
                SetStatus("已删除影子");
            }
        }

        /// <summary>在新标签页中打开影子（独立 RequestContext，cookie/缓存隔离）。</summary>
        private void OpenShadow(ShadowItem sh)
        {
            try
            {
                var context = ShadowManager.GetContext(sh.Id);
                // 直接以目标 URL + 独立 context 创建标签（CEF 原生导航机制，时序安全）。
                var idx = CreateTab(sh.Url, context);
                activeTabIndex = idx;
                ApplyActiveTab();
                ShowView("browser");
                AddressBox.Text = sh.Url;
                SetShadowSidebar(false);
            }
            catch (Exception ex)
            {
                SetStatus("打开影子失败：" + ex.Message);
            }
        }

        // ================= 设置 =================

        private void RefreshSettingsView()
        {
            DataDirBox.Text = AppPaths.DataDir;
            DownloadDirBox.Text = AppPaths.DownloadDir;
            CacheThresholdBox.Text = AppSettingsStore.Current.CacheCleanThresholdMB.ToString();
            ShowBookmarkBarCheckBox.IsChecked = AppSettingsStore.Current.ShowBookmarkBar;
            ShowWeatherCheckBox.IsChecked = AppSettingsStore.Current.ShowHomeWeather;
            SelectSearchEngine(AppSettingsStore.Current.SearchEngine);
            CurrentVersionText.Text = "当前版本 v" + UpdateChecker.CurrentVersion;
            if (releases != null)
            {
                RenderReleaseList();
            }
        }

        private void SaveCacheThresholdButton_Click(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(CacheThresholdBox.Text.Trim(), out int mb))
            {
                if (mb < 100)
                {
                    mb = 100;
                }
                AppSettingsStore.Current.CacheCleanThresholdMB = mb;
                AppSettingsStore.Save();
                CacheThresholdBox.Text = mb.ToString();
                SetStatus("缓存自动清理阈值已保存：" + mb + " MB");
            }
            else
            {
                MessageBox.Show("请输入有效的数字（MB，最低 100）。", "页游++",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private static string PickFolder(string description)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = description,
                ShowNewFolderButton = true
            })
            {
                return dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dlg.SelectedPath : null;
            }
        }

        private static void CopyDir(string src, string dst)
        {
            if (!Directory.Exists(src))
            {
                return;
            }
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src))
            {
                File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            }
            foreach (var d in Directory.GetDirectories(src))
            {
                CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
            }
        }

        private void ChangeDataDirButton_Click(object sender, RoutedEventArgs e)
        {
            var newPath = PickFolder("选择新的数据存储路径");
            if (string.IsNullOrEmpty(newPath))
            {
                return;
            }

            var oldDir = AppPaths.DataDir;
            if (string.Equals(Path.GetFullPath(newPath).TrimEnd('\\'),
                              Path.GetFullPath(oldDir).TrimEnd('\\'),
                              StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("新路径与当前路径相同。", "页游++", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var confirm = MessageBox.Show(
                "数据（收藏、快捷入口、图标、下载）将迁移到：\n" + newPath + "\n\n是否继续？",
                "页游++", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(newPath);
                foreach (var f in new[] { "favorites.json", "quicklinks.json", "zoom.json", "shadows.json", "history.json", "passwords.json" })
                {
                    var src = Path.Combine(oldDir, f);
                    if (File.Exists(src))
                    {
                        File.Copy(src, Path.Combine(newPath, f), true);
                    }
                }
                CopyDir(Path.Combine(oldDir, "icons"), Path.Combine(newPath, "icons"));
                CopyDir(Path.Combine(oldDir, "downloads"), Path.Combine(newPath, "downloads"));
                CopyDir(Path.Combine(oldDir, "profiles"), Path.Combine(newPath, "profiles"));

                AppSettingsStore.Current.DataDirPath = newPath;
                AppSettingsStore.Save();
                AppSettingsStore.WriteDataDirToRegistry(newPath);

                // 数据目录变更会连带默认下载目录（data/downloads）变化，重解析并重扫预留集。
                AppPaths.InvalidateDownloadDir();
                DownloadManager.Instance.ResetReservations();
                DownloadManager.Instance.PrepareReservations();

                QuickLinks.Reload();
                Favorites.Reload();
                ShadowManager.Reload();
                HistoryService.Reload();
                PasswordManager.Reload();
                RenderQuickLinks();
                RefreshSettingsView();
                SetStatus("数据存储路径已更新");
                MessageBox.Show("数据存储路径已更新。", "页游++", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("迁移失败：" + ex.Message, "页游++", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void ChangeDownloadDirButton_Click(object sender, RoutedEventArgs e)
        {
            var newPath = PickFolder("选择下载保存路径");
            if (string.IsNullOrEmpty(newPath))
            {
                return;
            }

            AppSettingsStore.Current.DownloadDirPath = newPath;
            AppSettingsStore.Save();

            // 目录变更：使下载目录缓存失效，并重扫新目录既有文件，避免同名覆盖。
            AppPaths.InvalidateDownloadDir();
            DownloadManager.Instance.ResetReservations();
            DownloadManager.Instance.PrepareReservations();

            RefreshSettingsView();
            SetStatus("下载保存路径已更新");
        }

        private void RepoLink_Click(object sender, MouseButtonEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = UpdateChecker.RepoUrl,
                    UseShellExecute = true
                });
            }
            catch
            {
                // 忽略打开失败。
            }
        }

        // ================= 检查更新 / 版本选择 =================

        private void CheckUpdateButton_Click(object sender, RoutedEventArgs e)
        {
            RunUpdateCheck(manual: true);
        }

        private void RunUpdateCheck(bool manual)
        {
            CheckUpdateButton.IsEnabled = false;
            if (manual)
            {
                UpdateStatusText.Text = "正在检查更新…";
            }

            Task.Run(() =>
            {
                try
                {
                    return UpdateChecker.GetReleases();
                }
                catch
                {
                    return null;
                }
            })
            .ContinueWith(t =>
            {
                CheckUpdateButton.IsEnabled = true;
                if (t.IsFaulted || t.Result == null || t.Result.Count == 0)
                {
                    UpdateBadge.Visibility = Visibility.Collapsed;
                    if (manual)
                    {
                        UpdateStatusText.Text = "检查失败，请检查网络后重试。";
                    }
                    return;
                }
                OnReleasesLoaded(t.Result, manual);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void OnReleasesLoaded(List<ReleaseInfo> list, bool manual)
        {
            releases = list;
            if (SettingsPanel.Visibility == Visibility.Visible)
            {
                RenderReleaseList();
            }

            // 检查更新：仅关注稳定版。
            var stable = UpdateChecker.LatestStable(list);
            var hasNew = stable != null && UpdateChecker.IsNewer(stable.Tag, UpdateChecker.CurrentVersion);
            UpdateBadge.Visibility = hasNew ? Visibility.Visible : Visibility.Collapsed;

            if (hasNew)
            {
                UpdateStatusText.Text = "发现新的稳定版本 v" + stable.Tag +
                    "（当前 v" + UpdateChecker.CurrentVersion + "）。可在下方版本列表中选择安装。";
                SetStatus("发现新的稳定版本 v" + stable.Tag + "，可在设置中更新");
            }
            else if (manual)
            {
                UpdateStatusText.Text = "当前已是最新稳定版。";
            }
            else
            {
                UpdateStatusText.Text = "自动检查完成，当前为最新稳定版。";
            }
        }

        private void RenderReleaseList()
        {
            ReleaseList.Items.Clear();
            if (releases == null)
            {
                return;
            }

            foreach (var r in releases)
            {
                var grid = new Grid { Margin = new Thickness(0) };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { Orientation = Orientation.Horizontal };
                left.Children.Add(new TextBlock
                {
                    Text = "v" + r.Tag,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                });
                left.Children.Add(new Border
                {
                    Background = new SolidColorBrush(r.IsStable
                        ? (Color)ColorConverter.ConvertFromString("#E2F0E4")
                        : (Color)ColorConverter.ConvertFromString("#EDEDF2")),
                    CornerRadius = new CornerRadius(4),
                    Margin = new Thickness(8, 0, 0, 0),
                    Padding = new Thickness(6, 1, 6, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = r.TypeText,
                        FontSize = 11,
                        Foreground = new SolidColorBrush(r.IsStable
                            ? (Color)ColorConverter.ConvertFromString("#2B7A3F")
                            : (Color)ColorConverter.ConvertFromString("#6A6E7C"))
                    }
                });
                left.Children.Add(new TextBlock
                {
                    Text = r.PublishedAt == DateTime.MinValue
                        ? string.Empty
                        : r.PublishedAt.ToString("yyyy-MM-dd"),
                    FontSize = 12,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)FindResource("Theme.TextSecondary")
                });
                Grid.SetColumn(left, 0);
                grid.Children.Add(left);

                var sizeText = new TextBlock
                {
                    Text = FormatBytes(r.AssetSize),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)FindResource("Theme.TextSecondary")
                };
                Grid.SetColumn(sizeText, 1);
                grid.Children.Add(sizeText);

                ReleaseList.Items.Add(new ListBoxItem { Tag = r, Content = grid });
            }
        }

        private void ReleaseList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            InstallSelected();
        }

        private void InstallButton_Click(object sender, RoutedEventArgs e)
        {
            InstallSelected();
        }

        private void InstallSelected()
        {
            if (!(ReleaseList.SelectedItem is ListBoxItem lbi) || !(lbi.Tag is ReleaseInfo r))
            {
                MessageBox.Show("请先在列表中选择一个版本。", "页游++", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            MessageBoxResult confirm;
            if (r.IsStable)
            {
                confirm = MessageBox.Show(
                    "将下载并覆盖安装 v" + r.Tag + "（配置与数据保留）。\n\n是否继续？",
                    "页游++", MessageBoxButton.YesNo, MessageBoxImage.Question);
            }
            else
            {
                confirm = MessageBox.Show(
                    "v" + r.Tag + " 是测试版，可能不够稳定，一般不建议使用。\n\n仍要安装吗？",
                    "页游++", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            }
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            InstallButton.IsEnabled = false;
            UpdateStatusText.Text = "正在下载 v" + r.Tag + " … 0%";

            var destDir = Path.Combine(AppPaths.DataDir, "update");
            var dest = Path.Combine(destDir, "YeyouPlusPlus_" + r.Tag + "_Setup.exe");

            Task.Run(() =>
            {
                Directory.CreateDirectory(destDir);
                UpdateChecker.DownloadFile(r.AssetUrl, dest,
                    pct => Dispatcher.InvokeAsync(() =>
                        UpdateStatusText.Text = "正在下载 v" + r.Tag + " … " + pct + "%"));
            })
            .ContinueWith(t =>
            {
                InstallButton.IsEnabled = true;
                if (t.IsFaulted)
                {
                    var msg = t.Exception != null && t.Exception.InnerException != null
                        ? t.Exception.InnerException.Message
                        : "未知错误";
                    UpdateStatusText.Text = "下载失败：" + msg;
                    MessageBox.Show("下载失败：" + msg, "页游++", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                UpdateStatusText.Text = "下载完成，正在备份数据并启动安装…";
                // 覆盖安装会删除安装目录（旧版安装脚本行为），先备份数据防止账号/收藏丢失。
                // 备份放在后台线程执行，避免在 UI 线程同步复制大目录导致界面卡死；
                // 备份（无论成败）完成后，再回到 UI 线程启动安装程序。
                Task.Run(() =>
                {
                    try
                    {
                        DataBackup.Backup();
                    }
                    catch
                    {
                        // 备份失败不阻塞安装流程。
                    }
                }).ContinueWith(_ =>
                {
                    if (UpdateChecker.LaunchInstaller(dest))
                    {
                        Application.Current.Shutdown();
                    }
                    else
                    {
                        UpdateStatusText.Text = "安装程序启动失败。";
                    }
                }, TaskScheduler.FromCurrentSynchronizationContext());
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        protected override void OnClosed(EventArgs e)
        {
            // 退出软件时停止主机推流，并释放所有标签（含从机画面标签）资源。
            PhoneBoxPanel.Shutdown();

            QuickLinks.IconUpdated -= OnQuickLinkIconUpdated;
            Favorites.Changed -= OnFavoritesChanged;
            DownloadManager.Instance.Changed -= OnDownloadsChanged;
            speedTimer?.Stop();
            cacheTimer?.Stop();
            titleTimer?.Stop();
            zoomDebounce?.Stop();
            tipsTimer?.Stop();
            volumeTimer?.Stop();
            downloadRefreshTimer?.Stop();
            foreach (var tab in tabs)
            {
                if (tab.IsClient)
                {
                    tab.ClientView.DetachKeyboard(this);
                    tab.ClientView.Dispose();
                }
                else
                {
                    tab.Host.Dispose();
                }
            }
            tabs.Clear();

            // 关闭填充浮层（独立顶层窗口）。
            passwordFillHost = null;
            passwordFillPopup?.Close();

            // 卸载沉浸式 Esc 钩子（若处于沉浸式直接关闭窗口），并关闭右下角悬浮球。
            immersiveEscHook?.Stop();
            tabSwitchHook?.Dispose();
            floatingBall?.Close();

            // 关闭时最后查一次缓存阈值（后台尽力清理，不阻塞退出）。
            CacheCleaner.EnsureBelowThreshold();

            base.OnClosed(e);
        }
    }
}
