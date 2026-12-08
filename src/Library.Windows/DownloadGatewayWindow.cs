using Library.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Library.Windows;

internal sealed class GatewayRunConfirmation : IDisposable
{
    Task<CoreWebView2Environment>? opening;
    CoreWebView2Controller? sessionController;
    bool disposed;

    internal Task<CoreWebView2Environment> GetEnvironment(Window owner, string profile)
    {
        owner.Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        return opening ??= KeepBrowserSession(owner, profile);
    }

    async Task<CoreWebView2Environment> KeepBrowserSession(Window owner, string profile)
    {
        var environment = await CoreWebView2Environment.CreateAsync(null, profile);
        ObjectDisposedException.ThrowIf(disposed, this);
        // Keep the profile's ordinary browser session alive between item windows.
        // This controller stays blank and never receives a navigation or focus.
        var controller = await environment.CreateCoreWebView2ControllerAsync(new WindowInteropHelper(owner).Handle);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            controller.IsVisible = false;
            controller.Bounds = System.Drawing.Rectangle.Empty;
            sessionController = controller;
            return environment;
        }
        finally { if (sessionController != controller) controller.Close(); }
    }

    public void Dispose()
    {
        disposed = true;
        var controller = sessionController;
        sessionController = null;
        controller?.Close();
    }
}

internal sealed class DownloadGatewayWindow : Window
{
    readonly string gatewayUrl;
    readonly Uri gateway;
    readonly GatewayRunConfirmation? run;
    readonly string? expectedProviderHost;
    readonly Grid browsers = new();
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    readonly TextBox filePage = new() { MinWidth = 100, VerticalContentAlignment = VerticalAlignment.Center };
    readonly Button accept = new() { Content = UiText.T("この配布先で続ける"), IsEnabled = false };
    readonly Button back = new() { Content = UiText.T("配布ページに戻る"), IsEnabled = false };
    readonly TaskCompletionSource<string> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool manualEntry;

    DownloadGatewayWindow(Window owner, string url, string itemLabel, GatewayRunConfirmation? run, string? expectedProviderHost)
    {
        Owner = owner;
        gatewayUrl = url;
        gateway = new Uri(url);
        this.run = run;
        this.expectedProviderHost = expectedProviderHost;
        Title = UiText.T("配布ページの確認") + " — " + gateway.Host;
        Width = 860;
        Height = 700;
        MinWidth = 480;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new DockPanel { Margin = new Thickness(12) };
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        header.Children.Add(new TextBlock
        {
            Text = itemLabel,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 17,
            Margin = new Thickness(0, 0, 0, 5)
        });
        header.Children.Add(new TextBlock
        {
            Text = run != null && expectedProviderHost != null
                ? UiText.T("人間確認が出たら操作してください。Download File が有効になると自動で進みます。")
                : UiText.T("配布ページで必要な確認を済ませ、ファイルのリンクを選んでください。"),
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold
        });
        header.Children.Add(status);
        DockPanel.SetDock(header, Dock.Top);
        layout.Children.Add(header);

        var footer = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        footer.Children.Add(new Label { Content = UiText.T("配布先のファイルページのURL"), Target = filePage });
        var selection = new DockPanel();
        DockPanel.SetDock(accept, Dock.Right);
        selection.Children.Add(accept);
        selection.Children.Add(filePage);
        footer.Children.Add(selection);
        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var external = new Button { Content = UiText.T("通常のブラウザーで開く") };
        var cancel = new Button { Content = UiText.T("中止して閉じる") };
        actions.Children.Add(back);
        actions.Children.Add(external);
        if (run != null)
        {
            var defer = new Button { Content = UiText.T("この作品は後で"), Name = "DeferEntry" };
            defer.Click += (_, _) => result.TrySetException(new DownloadEntryDeferredException());
            actions.Children.Add(defer);
        }
        actions.Children.Add(cancel);
        foreach (Button button in actions.Children)
        {
            button.Margin = new Thickness(0, 0, 8, 0);
            button.Padding = new Thickness(8, 3, 8, 3);
        }
        accept.Padding = new Thickness(8, 3, 8, 3);
        footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom);
        layout.Children.Add(footer);
        layout.Children.Add(browsers);
        Content = layout;
        status.Text = UiText.T("配布ページを開いています…");
        filePage.TextChanged += (_, _) =>
        {
            manualEntry = true;
            back.IsEnabled = true;
            accept.IsEnabled = GatewayDownloadRules.IsFilePage(filePage.Text.Trim());
        };
        accept.Click += (_, _) =>
        {
            string url = filePage.Text.Trim();
            if (GatewayDownloadRules.IsFilePage(url)) result.TrySetResult(url);
        };
        external.Click += (_, _) => OpenExternal();
        cancel.Click += (_, _) => Close();
        back.Click += (_, _) => ReturnToPage();
        Closed += (_, _) => result.TrySetCanceled();
    }

    internal static async Task<string> Confirm(Window owner, string gatewayUrl, string itemLabel, string profile, CancellationToken ct,
        GatewayRunConfirmation? run = null, string? expectedProviderHost = null)
    {
        ct.ThrowIfCancellationRequested();
        if (!GatewayDownloadRules.IsGatewayPage(gatewayUrl))
            throw new ArgumentException(UiText.T("対応する配布ページを指定してください。"), nameof(gatewayUrl));
        if (!owner.Dispatcher.CheckAccess())
            return await owner.Dispatcher.InvokeAsync(() => Confirm(owner, gatewayUrl, itemLabel, profile, ct, run, expectedProviderHost)).Task.Unwrap();
        var dialog = new DownloadGatewayWindow(owner, gatewayUrl, itemLabel, run, expectedProviderHost);
        using var cancellation = ct.Register(() => dialog.result.TrySetCanceled(ct));
        try
        {
            dialog.Show();
            _ = dialog.OpenEmbedded(profile);
            return await dialog.result.Task;
        }
        finally
        {
            foreach (WebView2 view in dialog.browsers.Children) view.Dispose();
            if (dialog.IsVisible) dialog.Close();
        }
    }

    async Task OpenEmbedded(string profile)
    {
        try
        {
            Files.RejectLinkAncestors(profile);
            var environment = run == null ? await CoreWebView2Environment.CreateAsync(null, profile)
                : await run.GetEnvironment(Owner, profile);
            if (result.Task.IsCompleted) return;
            var view = await CreateView(environment, false);
            view?.CoreWebView2.Navigate(gatewayUrl);
        }
        catch (Exception)
        {
            BrowserUnavailable();
        }
    }

    async Task<WebView2?> CreateView(CoreWebView2Environment environment, bool openedByGateway)
    {
        var view = new WebView2();
        browsers.Children.Add(view);
        await view.EnsureCoreWebView2Async(environment);
        if (result.Task.IsCompleted || !browsers.Children.Contains(view)) return null;
        var core = view.CoreWebView2;
        core.Settings.IsWebMessageEnabled = false;
        ulong? gatewayNavigation = null;
        ulong? trustedNavigation = null;
        ulong latestNavigation = 0;
        bool trustedDocument = false;
        bool automaticClickStarted = false;
        bool activatingDownloadButton = false;
        int liveFrames = 0;
        core.FrameCreated += (_, e) =>
        {
            liveFrames++;
            e.Frame.Destroyed += (_, _) => liveFrames--;
        };
        core.NavigationStarting += (_, e) =>
        {
            latestNavigation = e.NavigationId;
            string? referrer = e.RequestHeaders.Contains("Referer") ? e.RequestHeaders.GetHeader("Referer") : null;
            bool fromDownloadButton = activatingDownloadButton && core.Source == gatewayUrl;
            activatingDownloadButton = false;
            if (IsGatewayOrigin(e.Uri))
            {
                gatewayNavigation = e.NavigationId;
                bool entry = e.Uri == gatewayUrl;
                bool formAction = IsFormEndpoint(e.Uri);
                if (!e.IsRedirected)
                    trustedNavigation = entry || (formAction && trustedDocument &&
                        (fromDownloadButton || KnownInitiator(core.Source, referrer, liveFrames))) ? e.NavigationId : null;
                else if (!entry && !formAction)
                    trustedNavigation = null;
                return;
            }
            if (openedByGateway && e.Uri == "about:blank") return;
            e.Cancel = true;
            if (result.Task.IsCompleted || !IsCurrent(view) || manualEntry) return;
            bool fromGateway = IsGatewayOrigin(core.Source)
                || (e.IsRedirected && e.NavigationId == gatewayNavigation)
                || (openedByGateway && core.Source is "" or "about:blank");
            // A successful form can serve a redirect page that navigates without a user gesture.
            bool fromFormPage = trustedDocument && IsFormEndpoint(core.Source)
                && KnownInitiator(core.Source, referrer, liveFrames);
            bool certain = e.IsRedirected ? e.NavigationId == trustedNavigation
                : fromFormPage || (e.IsUserInitiated && trustedDocument && KnownInitiator(core.Source, referrer, liveFrames));
            if (fromGateway && GatewayDownloadRules.IsFilePage(e.Uri))
            {
                if (!certain && trustedDocument && IsFormEndpoint(core.Source) && expectedProviderHost != null &&
                    GatewayDownloadRules.IsExpectedFilePage(e.Uri, expectedProviderHost))
                    _ = ConfirmDeclaredRedirect(e.Uri, e.NavigationId);
                else Offer(e.Uri, certain);
            }
            else if (browsers.IsEnabled) BlockedLink();
        };
        async Task ConfirmDeclaredRedirect(string url, ulong navigation)
        {
            bool declared = await FormPageDeclaresDestination(core, url);
            if (latestNavigation == navigation && IsCurrent(view)) Offer(url, declared);
        }
        core.ContentLoading += (_, e) => trustedDocument = !e.IsErrorPage && e.NavigationId == trustedNavigation;
        core.NavigationCompleted += (_, e) =>
        {
            if (e.NavigationId != gatewayNavigation || !IsCurrent(view) || manualEntry || !browsers.IsEnabled) return;
            if (!e.IsSuccess) BrowserUnavailable();
            else status.Text = UiText.T("配布ページでの操作を待っています。");
            if (e.IsSuccess && trustedDocument && !openedByGateway && !automaticClickStarted
                && run != null && expectedProviderHost != null && core.Source == gatewayUrl)
            {
                automaticClickStarted = true;
                ulong pageNavigation = e.NavigationId;
                _ = ClickDownloadWhenReady(view, () => gatewayNavigation == pageNavigation,
                    clicking => activatingDownloadButton = clicking);
            }
        };
        core.NewWindowRequested += async (_, e) =>
        {
            e.Handled = true;
            if (!IsCurrent(view) || manualEntry || result.Task.IsCompleted || !browsers.IsEnabled) return;
            string? source = e.OriginalSourceFrameInfo?.Source;
            if (!IsGatewayOrigin(source)) return;
            if (GatewayDownloadRules.IsFilePage(e.Uri))
            {
                Offer(e.Uri, e.IsUserInitiated && trustedDocument && source == core.Source);
                return;
            }
            if (!e.IsUserInitiated || !(IsGatewayOrigin(e.Uri) || e.Uri == "about:blank"))
            {
                if (e.IsUserInitiated) BlockedLink();
                return;
            }
            // Supply a real child browsing context so a form targeting a new window keeps its POST body.
            using var deferral = e.GetDeferral();
            try
            {
                back.IsEnabled = true;
                var popup = await CreateView(environment, true);
                if (popup != null) e.NewWindow = popup.CoreWebView2;
            }
            catch (Exception) { BrowserUnavailable(); }
        };
        core.WindowCloseRequested += (_, _) =>
        {
            if (openedByGateway && IsCurrent(view) && browsers.IsEnabled)
                Dispatcher.BeginInvoke(new Action(() => { if (IsCurrent(view)) ReturnToPage(); }));
        };
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.DownloadStarting += (_, e) => { e.Handled = true; e.Cancel = true; };
        core.ProcessFailed += (_, e) =>
        {
            if (IsCurrent(view) && e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                BrowserUnavailable();
        };
        return view;
    }

    async Task ClickDownloadWhenReady(WebView2 view, Func<bool> isOnGateway, Action<bool> setActivating)
    {
        var core = view.CoreWebView2;
        // The gateway enables its own submit button after its countdown and verification.
        // Activate that control through the normal page path without accessing verification data.
        string script = $$"""
            ((activate) => {
                if (window !== window.top || document.visibilityState !== "visible" ||
                    location.href !== {{JsonSerializer.Serialize(gatewayUrl)}})
                    return false;
                const forms = document.querySelectorAll("form#downloadForm");
                const buttons = document.querySelectorAll("button#downloadBtn");
                if (forms.length !== 1 || buttons.length !== 1) return false;
                const form = forms[0];
                const button = buttons[0];
                if (button.form !== form || !form.contains(button) || button.type !== "submit" ||
                    button.innerText.trim().toLowerCase() !== "download file" || button.matches(":disabled") ||
                    button.closest('[aria-disabled="true"], [aria-hidden="true"], [hidden], [inert]') ||
                    button.hasAttribute("formaction") || button.hasAttribute("formmethod") ||
                    button.hasAttribute("formtarget") || form.method !== "post" ||
                    (form.target && form.target !== "_self")) return false;
                const action = new URL(form.action);
                if (action.origin !== location.origin || !/^\/download\/file\/?$/.test(action.pathname) ||
                    action.search || action.hash || action.username || action.password) return false;
                const style = getComputedStyle(button);
                if (style.visibility !== "visible" || style.pointerEvents === "none" ||
                    !button.getClientRects().length) return false;
                if (activate) button.click();
                return true;
            })
            """;
        bool CanClick() => !result.Task.IsCompleted && isOnGateway() && core.Source == gatewayUrl &&
            IsVisible && WindowState != WindowState.Minimized && IsCurrent(view) && browsers.IsEnabled && !manualEntry;
        try
        {
            while (!result.Task.IsCompleted && isOnGateway() && core.Source == gatewayUrl)
            {
                if (CanClick() && await core.ExecuteScriptAsync(script + "(false)") == "true" && CanClick())
                {
                    setActivating(true);
                    if (await core.ExecuteScriptAsync(script + "(true)") == "true") return;
                    setActivating(false);
                }
                await Task.Delay(500);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            setActivating(false);
            // The browser was closed or is unavailable. Its manual controls remain the fallback.
        }
    }

    static bool IsGatewayOrigin(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Host is "kimochi.info" or "www.kimochi.info";

    static async Task<bool> FormPageDeclaresDestination(CoreWebView2 core, string url)
    {
        // The redirect page may have ad frames. Only use the destination declared by the
        // top-level response to the verified form, and require the actual navigation to match.
        try
        {
            string script = $$"""
                (() => {
                    if (window !== window.top || location.href !== {{JsonSerializer.Serialize(core.Source)}})
                        return false;
                    const target = new URL({{JsonSerializer.Serialize(url)}});
                    const destinations = new Set();
                    function add(value) {
                        try {
                            const candidate = new URL(value.replace(/\\\//g, "/").replace(/&amp;/gi, "&"));
                            if (candidate.origin === target.origin) destinations.add(candidate.href);
                        } catch {}
                    }
                    for (const meta of document.querySelectorAll("meta[http-equiv]")) {
                        if (meta.httpEquiv.toLowerCase() !== "refresh") continue;
                        const match = meta.content.match(/;\s*url\s*=\s*(.+)/i);
                        if (match) add(match[1].trim().replace(/^['"]|['"]$/g, ""));
                    }
                    if (document.querySelector("h1")?.innerText.trim() === "Redirecting to your download...") {
                        for (const script of document.querySelectorAll("script:not([src])")) {
                            for (const match of script.textContent.matchAll(/(['"])(https:[^'"\s]+)\1/g)) add(match[2]);
                        }
                    }
                    return destinations.size === 1 && destinations.has(target.href);
                })()
                """;
            return await core.ExecuteScriptAsync(script) == "true";
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            return false;
        }
    }

    bool SameGatewayHost(string? url) => IsGatewayOrigin(url) && new Uri(url!).Host == gateway.Host;

    bool IsFormEndpoint(string? url) => SameGatewayHost(url) && new Uri(url!).PathAndQuery.TrimEnd('/') == "/download/file";

    bool KnownInitiator(string source, string? referrer, int liveFrames)
    {
        if (source != gatewayUrl && !IsFormEndpoint(source)) return false;
        // A cross-origin link can legitimately omit Referer. With live child frames
        // NavigationStarting cannot tell us which document initiated that navigation.
        return string.IsNullOrEmpty(referrer) ? liveFrames == 0 : SameGatewayHost(referrer);
    }

    bool IsCurrent(WebView2 view) => browsers.Children.Count > 0 && browsers.Children[browsers.Children.Count - 1] == view;

    void Offer(string url, bool certain)
    {
        if (!browsers.IsEnabled || manualEntry || result.Task.IsCompleted) return;
        if (certain && expectedProviderHost != null
            && GatewayDownloadRules.IsExpectedFilePage(url, expectedProviderHost))
        {
            result.TrySetResult(url);
            return;
        }
        filePage.Text = url;
        manualEntry = false;
        browsers.IsEnabled = false;
        back.IsEnabled = true;
        status.Text = UiText.T("配布先のURLを確認して続けてください。");
        accept.Focus();
    }

    void ReturnToPage()
    {
        if (browsers.IsEnabled && browsers.Children.Count > 1)
        {
            var last = (WebView2)browsers.Children[browsers.Children.Count - 1];
            browsers.Children.Remove(last);
            last.Dispose();
        }
        browsers.IsEnabled = true;
        filePage.Clear();
        back.IsEnabled = browsers.Children.Count > 1;
        manualEntry = false;
        status.Text = UiText.T("配布ページでの操作を待っています。");
    }

    void OpenExternal()
    {
        try
        {
            Process.Start(new ProcessStartInfo(gatewayUrl) { UseShellExecute = true });
            manualEntry = true;
            back.IsEnabled = true;
            browsers.IsEnabled = false;
            status.Text = UiText.T("通常のブラウザーで確認を済ませ、最後に開いたファイルページのURLを貼り付けてください。");
            filePage.Focus();
        }
        catch (Exception) { status.Text = UiText.T("通常のブラウザーを開けませんでした。"); }
    }

    void BlockedLink() =>
        status.Text = UiText.T("このリンクは対象外です。配布ページでファイルのリンクを選んでください。");

    void BrowserUnavailable()
    {
        if (!result.Task.IsCompleted && !manualEntry && browsers.IsEnabled)
            status.Text = UiText.T("ページを表示できませんでした。通常のブラウザーでも確認できます。");
    }
}
