using CefSharp;
using CefSharp.WinForms;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace YeyouPlusPlus
{
    /// <summary>
    /// 用 HwndHost 把 WinForms 版 ChromiumWebBrowser 桥接到 WPF，
    /// 避免 CefSharp.Wpf 的 AirSpace 问题（参考 CefFlashBrowser）。
    /// </summary>
    public class BrowserHost : HwndHost, ILifeSpanHandler
    {
        private readonly ChromiumWebBrowser browser;
        private readonly PasswordFormBridge bridge;
        private string title;
        private string pendingUrl;
        private double pendingZoomPercent = 100;

        public event EventHandler AddressChanged;
        public event EventHandler TitleChanged;
        public event EventHandler LoadingStateChanged;
        /// <summary>网页请求在新窗口（target=_blank / window.open）打开时触发，参数为目标 URL。</summary>
        public event Action<string> PopupRequested;
        /// <summary>登录表单提交捕获（username, password, origin, actionUrl），已在 UI 线程触发。</summary>
        public event Action<string, string, string, string> LoginCaptured;
        /// <summary>输入框聚焦（origin, rectJson），已在 UI 线程触发。</summary>
        public event Action<string, string> LoginFieldFocused;

        public string Address => browser.Address;
        public string Title => title;
        public bool IsLoading => browser.IsLoading;
        public bool CanGoBack => browser.CanGoBack;
        public bool CanGoForward => browser.CanGoForward;
        /// <summary>[诊断] 浏览器是否已完成初始化。</summary>
        public bool IsBrowserInitializedForDiag => browser.IsBrowserInitialized;

        public BrowserHost(string initialUrl = "about:blank", IRequestContext requestContext = null)
        {
            // 传 null 用全局 RequestContext（普通浏览），
            // 传独立 context 则实现影子的 cookie/缓存隔离。
#pragma warning disable CS0618
            browser = requestContext == null
                ? new ChromiumWebBrowser(initialUrl)
                : new ChromiumWebBrowser(initialUrl, requestContext);
#pragma warning restore CS0618

            // 拦截 target=_blank / window.open：取消 CEF 默认弹窗，改走 PopupRequested 在新标签打开。
            browser.LifeSpanHandler = this;

            browser.AddressChanged += OnBrowserAddressChanged;
            browser.TitleChanged += OnBrowserTitleChanged;
            browser.LoadingStateChanged += OnBrowserLoadingStateChanged;
            browser.IsBrowserInitializedChanged += OnBrowserInitializedChanged;

            // 风险接口响应记录器：对 4399.cn 相关请求记录状态码 + 请求体 + 响应体
            // 到 %TEMP%\risk-debug.log，其它请求返回 null 不干扰。
            // 注意：CefSharp 优先走 RequestHandler；其 GetResourceRequestHandler 返回 null 时
            // 才会回退到 ResourceRequestHandlerFactory，因此 flash.cn 请求直接交给
            // FlashVerifyBlocker 取消，行为不变。
            browser.RequestHandler = new RiskLogRequestHandler();

            // 拦截重橙 Flash 的联网验证请求（api.flash.cn），避免 ppapi 进程崩溃。
            browser.ResourceRequestHandlerFactory = new FlashVerifyBlocker();

            // 下载文件保存到设置的下载目录。
            browser.DownloadHandler = new BrowserDownloadHandler();

            // 密码桥：必须在 CreateControl() 之前注册（与 handler 时序同理），否则 JS 绑定失败。
            // 显式关闭驼峰命名，保证 JS 侧方法名与 C# 方法名一致（LoginCaptured / LoginFieldFocused）。
            bridge = new PasswordFormBridge(this);
            browser.JavascriptObjectRepository.Register("yppBridge", bridge, isAsync: true,
                new BindingOptions { CamelCaseJavascriptNames = false });

            // 关键：CreateControl() 会触发底层浏览器创建，必须在所有 handler 都挂载完成后再调用，
            // 否则此时 handler 仍是默认值，之后再赋值不会生效（会导致诊断日志/请求拦截失效）。
            browser.CreateControl();
        }

        private void OnBrowserInitializedChanged(object sender, EventArgs e)
        {
            if (!browser.IsBrowserInitialized)
            {
                return;
            }

            // 启用 Flash 插件内容（自动播放，无需用户点击允许）。
            try
            {
                var host = browser.GetBrowserHost();
                host?.RequestContext.SetPreference(
                    "profile.default_content_setting_values.plugins", 1, out _);
            }
            catch
            {
                // 忽略偏好设置失败。
            }

            // 若初始化前设置过缩放，则此刻应用。
            if (Math.Abs(pendingZoomPercent - 100) > 0.01)
            {
                var z = pendingZoomPercent;
                pendingZoomPercent = 100;
                SetZoomPercent(z);
            }

            // 若初始化前调用过 Load，则此刻真正发起导航。
            // 注意：OnAfterCreated 时机主 frame 可能尚未就绪，立即 Load 会被静默吞掉
            //（影子标签/新建标签空白的根因），延迟到 Dispatcher 下一拍再导航。
            if (!string.IsNullOrEmpty(pendingUrl))
            {
                var url = pendingUrl;
                pendingUrl = null;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!browser.IsDisposed)
                    {
                        browser.Load(url);
                    }
                }), System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        private void OnBrowserAddressChanged(object sender, AddressChangedEventArgs e)
        {
            Dispatcher.InvokeAsync(() => AddressChanged?.Invoke(this, EventArgs.Empty));
        }

        private void OnBrowserTitleChanged(object sender, TitleChangedEventArgs e)
        {
            title = e.Title;
            Dispatcher.InvokeAsync(() => TitleChanged?.Invoke(this, EventArgs.Empty));
        }

        private void OnBrowserLoadingStateChanged(object sender, LoadingStateChangedEventArgs e)
        {
            if (!e.IsLoading)
            {
                // 页面加载完成后注入登录捕获/焦点上报脚本（脚本自身幂等）。
                InjectPasswordScript();
            }
            Dispatcher.InvokeAsync(() => LoadingStateChanged?.Invoke(this, EventArgs.Empty));
        }

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            SetParent(browser.Handle, hwndParent.Handle);
            return new HandleRef(this, browser.Handle);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            if (!browser.IsDisposed)
            {
                browser.Dispose();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !browser.IsDisposed)
            {
                browser.AddressChanged -= OnBrowserAddressChanged;
                browser.TitleChanged -= OnBrowserTitleChanged;
                browser.LoadingStateChanged -= OnBrowserLoadingStateChanged;
                browser.IsBrowserInitializedChanged -= OnBrowserInitializedChanged;
                browser.Dispose();
            }
            base.Dispose(disposing);
        }

        public void Load(string url)
        {
            if (browser.IsBrowserInitialized)
            {
                browser.Load(url);
                pendingUrl = null;
            }
            else
            {
                // 浏览器尚未初始化，暂存待初始化完成后自动加载。
                pendingUrl = url;
            }
        }

        public void Back() => browser.Back();
        public void Forward() => browser.Forward();
        public void Reload() => browser.Reload();
        public void Stop() => browser.Stop();

        /// <summary>
        /// 设置该浏览器音频静音（CefSharp 84 提供的 per-browser 静音包装）。
        /// 本期仅提供能力包装，不接 UI；全局统一音量由 AudioVolumeController 控制。
        /// </summary>
        public void SetAudioMuted(bool muted)
        {
            try
            {
                browser.GetBrowserHost()?.SetAudioMuted(muted);
            }
            catch
            {
                // 浏览器尚未初始化 / 已释放时静默忽略。
            }
        }

        /// <summary>设置页面缩放百分比（50~200）。</summary>
        public void SetZoomPercent(double percent)
        {
            if (percent < 25) percent = 25;
            if (percent > 300) percent = 300;

            if (browser.IsBrowserInitialized)
            {
                // Chromium 缩放级别公式：level = log(percent/100) / log(1.2)。
                var level = Math.Log(percent / 100.0) / Math.Log(1.2);
                browser.GetBrowser()?.SetZoomLevel(level);
            }
            else
            {
                pendingZoomPercent = percent;
            }
        }

        /// <summary>注入登录捕获/焦点上报脚本（脚本自身幂等）。</summary>
        private void InjectPasswordScript()
        {
            ExecuteJavaScriptAsync(PasswordScripts.Inject);
        }

        /// <summary>把脚本发往主 frame 执行（页面加载完成后使用），失败静默忽略。</summary>
        public void ExecuteJavaScriptAsync(string script)
        {
            if (string.IsNullOrEmpty(script))
            {
                return;
            }
            try
            {
                if (browser.IsDisposed || !browser.IsBrowserInitialized)
                {
                    return;
                }
                var frame = browser.GetMainFrame();
                if (frame == null)
                {
                    return;
                }
                // CefSharp 84 的 IFrame.ExecuteJavaScriptAsync 返回 void（fire-and-forget）。
                frame.ExecuteJavaScriptAsync(script);
            }
            catch
            {
                // 忽略注入失败。
            }
        }

        /// <summary>把视口坐标（CSS 像素，相对浏览器控件左上角）换算为屏幕物理像素。</summary>
        public Point ViewportToScreen(double x, double y)
        {
            try
            {
                if (!browser.IsDisposed && browser.IsHandleCreated)
                {
                    var p = browser.PointToScreen(new System.Drawing.Point(
                        (int)Math.Round(x), (int)Math.Round(y)));
                    return new Point(p.X, p.Y);
                }
            }
            catch
            {
                // 回退原始坐标。
            }
            return new Point(x, y);
        }

        /// <summary>JS 桥回传：触发 LoginCaptured 事件（已在 UI 线程）。</summary>
        public void RaiseLoginCaptured(string username, string password, string origin, string actionUrl)
        {
            LoginCaptured?.Invoke(username, password, origin, actionUrl);
        }

        /// <summary>JS 桥回传：触发 LoginFieldFocused 事件（已在 UI 线程）。</summary>
        public void RaiseLoginFieldFocused(string origin, string rectJson)
        {
            LoginFieldFocused?.Invoke(origin, rectJson);
        }

        /// <summary>回填账号/密码到当前页面（不自动提交）。</summary>
        public void FillPassword(string username, string password)
        {
            ExecuteJavaScriptAsync(PasswordScripts.BuildFillScript(username, password));
        }

        // ---- ILifeSpanHandler：把新窗口请求转成新标签页打开 ----

        /// <summary>网页请求创建弹窗（target=_blank / window.open）时回调。</summary>
        public bool OnBeforePopup(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            string targetUrl, string targetFrameName, WindowOpenDisposition targetDisposition,
            bool userGesture, IPopupFeatures popupFeatures, IWindowInfo windowInfo,
            IBrowserSettings browserSettings, ref bool noJavascriptAccess, out IWebBrowser newBrowser)
        {
            newBrowser = null;

            // 只有 target=_blank 之类的新标签请求才转成新标签页打开，
            // 并取消 CEF 默认的新窗口创建。
            if (targetDisposition == WindowOpenDisposition.NewForegroundTab ||
                targetDisposition == WindowOpenDisposition.NewBackgroundTab)
            {
                // 仅对普通 http(s) 链接转新标签；about:blank / javascript: / 空串等
                // 特殊 URL 直接取消即可，避免 OpenInTab 的 ResolveUrl 处理出错。
                if (IsHttpOrHttpsUrl(targetUrl))
                {
                    PopupRequested?.Invoke(targetUrl);
                }
                return true;
            }

            // QQ/微信扫码登录等依赖 window.open 的 OAuth 授权窗口（NewPopup/NewWindow），
            // 以及 Unknown / CurrentTab / SaveToDisk 等其它 disposition，一律放行，
            // 交给 CEF 创建真正的原生弹窗窗口，否则会因 window.opener 引用断裂导致闪退。
            //
            // 修复：此前直接 return false 走 CEF 默认 client。为保证弹窗内请求的处理与主浏览器
            // 一致，这里返回一个带 RiskLogRequestHandler 的宿主 ChromiumWebBrowser 作为 newBrowser
            // —— CefSharp 会用该控件的 ClientAdapter 作为弹窗的 CefClient，从而让弹窗内请求
            // 复用 RiskLogRequestHandler 记录风险接口响应；窗口本身仍是 CEF 原生弹窗
            // （window.opener 关系保持不变）。创建失败时回退 null + 默认行为。
            newBrowser = CreatePopupBrowser(targetUrl);

            return false;
        }

        /// <summary>
        /// 创建用于承载原生弹窗的 ChromiumWebBrowser 宿主。
        ///
        /// 说明：这个控件并不创建自己的浏览器窗口，它只是作为「CefClient / 处理器载体」——
        /// 通过 OnBeforePopup 的 newBrowser 参数交给 CEF 后，CEF 会用它的 ClientAdapter
        /// （即挂在它上面的 RiskLogRequestHandler 等处理器）作为弹窗的 client，而弹窗窗口
        /// 本身仍由 CEF 原生创建，保持 window.opener 关系。
        /// </summary>
        private ChromiumWebBrowser CreatePopupBrowser(string targetUrl)
        {
            ChromiumWebBrowser popup = null;

            // OnBeforePopup 运行在 CEF UI 线程，而 WinForms 控件必须在其创建线程
            //（本应用的 UI 线程）上创建，这里同步切回主浏览器所在的 UI 线程。
            try
            {
                if (!browser.IsDisposed && browser.IsHandleCreated)
                {
                    browser.Invoke(new Action(() =>
                    {
                        popup = new ChromiumWebBrowser(
                            string.IsNullOrEmpty(targetUrl) ? "about:blank" : targetUrl);

                        // 关键：必须在 CreateControl() 之前调用 SetAsPopup()（置 HasParent=true），
                        // 否则 CreateControl 触发的 CreateBrowser() 会多创建一个内嵌浏览器。
                        popup.SetAsPopup();

                        // 与主浏览器保持一致的处理器：
                        // 1) 请求处理器：让弹窗内请求也记录 risk 接口响应；
                        // 2) 资源请求工厂：flash.cn 验证请求同样交给 FlashVerifyBlocker 取消；
                        // 3) 下载处理器：弹窗内触发下载时仍静默保存到下载目录。
                        popup.RequestHandler = new RiskLogRequestHandler();
                        popup.ResourceRequestHandlerFactory = new FlashVerifyBlocker();
                        popup.DownloadHandler = new BrowserDownloadHandler();

                        // 弹窗内再次 window.open 时复用本处理器（转新标签 / 再建带 handler 的弹窗）。
                        popup.LifeSpanHandler = this;

                        popup.CreateControl();
                    }));
                }
            }
            catch
            {
                // 创建失败（如主控件已释放）时返回 null，回退到 CEF 默认弹窗行为。
                popup = null;
            }

            return popup;
        }

        /// <summary>在 UI 线程释放弹窗宿主控件，避免反复开关弹窗导致句柄/控件泄漏。</summary>
        private void DisposePopupOnUiThread(ChromiumWebBrowser popup)
        {
            try
            {
                if (browser.IsDisposed || !browser.IsHandleCreated)
                {
                    return;
                }

                // OnBeforeClose 在 CEF UI 线程回调，须切回创建该控件的 UI 线程再 Dispose。
                browser.Invoke(new Action(() =>
                {
                    if (!popup.IsDisposed && popup.IsHandleCreated)
                    {
                        popup.Dispose();
                    }
                }));
            }
            catch
            {
                // 忽略释放失败，避免影响正常的关闭流程。
            }
        }

        /// <summary>判断 URL 是否为普通的 http/https 链接。</summary>
        private static bool IsHttpOrHttpsUrl(string url)
        {
            return !string.IsNullOrEmpty(url) &&
                (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        }

        public void OnAfterCreated(IWebBrowser chromiumWebBrowser, IBrowser browser)
        {
        }

        public bool DoClose(IWebBrowser chromiumWebBrowser, IBrowser browser)
        {
            return false;
        }

        public void OnBeforeClose(IWebBrowser chromiumWebBrowser, IBrowser browser)
        {
            // 主浏览器控件由 HwndHost 的 DestroyWindowCore/Dispose 负责释放；
            // 这里只释放通过 OnBeforePopup 创建的弹窗宿主控件，避免泄漏。
            if (!ReferenceEquals(chromiumWebBrowser, this.browser))
            {
                var popup = chromiumWebBrowser as ChromiumWebBrowser;
                if (popup != null)
                {
                    DisposePopupOnUiThread(popup);
                }
            }
        }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);
}

/// <summary>
/// 下载处理器：文件保存到设置的下载目录（进程内唯一判重），
/// 并把下载进度 / 状态登记到 DownloadManager，供底部下载面板展示。
/// </summary>
public class BrowserDownloadHandler : IDownloadHandler
{
    public void OnBeforeDownload(IWebBrowser chromiumWebBrowser, IBrowser browser,
        DownloadItem downloadItem, IBeforeDownloadCallback callback)
    {
        if (callback.IsDisposed)
        {
            return;
        }

        string name;
        string path;

        try
        {
            // 纯路径解析（不创建目录）；目录已由 AppPaths 静态构造预创建。
            var dir = AppPaths.DownloadDirPath;
            name = string.IsNullOrWhiteSpace(downloadItem.SuggestedFileName)
                ? "download.bin"
                : SanitizeFileName(downloadItem.SuggestedFileName);
            // 纯内存判重（含进程内并发兜底），不在 CEF UI 线程做磁盘 I/O。
            path = DownloadManager.Instance.ReservePath(dir, name);
        }
        catch
        {
            // 极端情况下目录/文件名不可用，回退到程序目录兜底，避免下载流程中断。
            name = "download.bin";
            path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name);
        }

        try
        {
            // 先登记，UI 能立即看到「下载中」条目；登记失败不影响下载本身。
            DownloadManager.Instance.Add(downloadItem.Id, name, path);
        }
        catch
        {
            // 忽略登记失败。
        }

        try
        {
            callback.Continue(path, showDialog: false);
        }
        catch
        {
            // 忽略继续失败。
        }
    }

    public void OnDownloadUpdated(IWebBrowser chromiumWebBrowser, IBrowser browser,
        DownloadItem downloadItem, IDownloadItemCallback callback)
    {
        // CefSharp 文档要求：IsValid=false 时不得再读取其它成员。
        if (downloadItem == null || !downloadItem.IsValid)
        {
            return;
        }

        DownloadManager.Instance.Update(
            downloadItem.Id,
            downloadItem.PercentComplete,
            downloadItem.ReceivedBytes,
            downloadItem.TotalBytes,
            downloadItem.IsInProgress,
            downloadItem.IsComplete,
            downloadItem.IsCancelled,
            callback);
    }

    /// <summary>
    /// 防御性清理文件名：替换非法字符、去尾点/空白，并规避 Windows 保留设备名
    /// （CON/PRN/AUX/NUL/COM1~9/LPT1~9，命中时前缀下划线）。
    /// </summary>
    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "download.bin";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
            {
                chars[i] = '_';
            }
        }

        var cleaned = new string(chars).Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return "download.bin";
        }

        if (IsReservedBaseName(cleaned))
        {
            cleaned = "_" + cleaned;
        }
        return cleaned;
    }

    private static readonly string[] ReservedDeviceNames =
        { "CON", "PRN", "AUX", "NUL" };

    /// <summary>判断文件名去掉扩展名后的基名是否为 Windows 保留设备名。</summary>
    private static bool IsReservedBaseName(string fileName)
    {
        var dot = fileName.IndexOf('.');
        var baseName = dot > 0 ? fileName.Substring(0, dot) : fileName;
        if (string.IsNullOrEmpty(baseName))
        {
            return false;
        }

        var up = baseName.ToUpperInvariant();
        if (Array.IndexOf(ReservedDeviceNames, up) >= 0)
        {
            return true;
        }

        // COM1~COM9 / LPT1~LPT9。
        if ((up.StartsWith("COM") || up.StartsWith("LPT")) &&
            up.Length == 4 && up[3] >= '1' && up[3] <= '9')
        {
            return true;
        }
        return false;
    }
}
}
