using Library.Core;
using Library.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

internal static class GatewayWindowVerification
{
    const string Page = "https://kimochi.info/download/fixture.payload.signature/";
    const string FormAction = "https://kimochi.info/download/file/";
    const string Unrelated = "https://kimochi.info/unrelated";
    const string Drive = "https://drive.google.com/file/d/OrdinaryTestFile/view";
    const string Mirror = "https://www.workupload.com/file/AnotherFixture";
    static readonly Type Dialog = typeof(MainWindow).Assembly.GetType("Library.Windows.DownloadGatewayWindow", true)!;
    static readonly Type RunSession = typeof(MainWindow).Assembly.GetType("Library.Windows.GatewayRunConfirmation", true)!;
    const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    enum Route { DirectRedirect, UnrelatedRedirect, ManualPaste, EditedOffer, FixturePost, ReferrerlessLink, ReferrerlessLinkWithFrame, AutoButton, FormRedirectPage, UnsolicitedFormRedirectPage, AmbiguousFormRedirectPage }

    public static async Task Run(string root)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(65));
        string profile = Path.Combine(root, "profile");
        var owner = new Window { Left = -10000, Top = -10000, Width = 100, Height = 100, ShowActivated = false, ShowInTaskbar = false };
        owner.Show();
        try
        {
            using var run = (IDisposable)Activator.CreateInstance(RunSession, true)!;
            var getEnvironment = RunSession.GetMethod("GetEnvironment", Private)!;
            var environment = await (Task<CoreWebView2Environment>)getEnvironment.Invoke(run, [owner, profile])!;
            var sessionController = (CoreWebView2Controller)RunSession.GetField("sessionController", Private)!.GetValue(run)!;
            if (sessionController.IsVisible || sessionController.CoreWebView2.Source is not ("" or "about:blank"))
                throw new InvalidDataException("The session holder must be invisible and blank.");

            var scenarios = new List<string>();
            int providerRequests = 0;
            var requestingCases = new List<string>();
            int uncancelledProviderNavigations = 0, committedProviderPages = 0, startedDownloads = 0;
            string? formMethod = null;
            async Task Check(string name, IDisposable? session, string? expected, string destination, Route route, bool auto)
            {
                var dialog = (Window)Activator.CreateInstance(Dialog, Private, null, [owner, Page, "Fixture article", session, expected], null)!;
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = -10000;
                dialog.Top = -10000;
                dialog.ShowActivated = false;
                dialog.ShowInTaskbar = false;
                dialog.Show();
                WebView2? view = null;
                try
                {
                    var initiator = Dialog.GetMethod("KnownInitiator", Private)!;
                    bool Known(string source, string? referrer, int frames) =>
                        (bool)initiator.Invoke(dialog, [source, referrer, frames])!;
                    if (!Known(Page, null, 0) || !Known(FormAction, null, 0) ||
                        Known(Page, null, 1) || Known(Page, "https://example.org/ad", 0) || Known(Unrelated, null, 0))
                        throw new InvalidDataException("Missing/contrary referrer or unknown document was classified incorrectly.");
                    view = await (Task<WebView2?>)Dialog.GetMethod("CreateView", Private)!.Invoke(dialog, [environment, false])!;
                    var core = view!.CoreWebView2;
                    var address = (TextBox)Dialog.GetField("filePage", Private)!.GetValue(dialog)!;
                    var accept = (Button)Dialog.GetField("accept", Private)!.GetValue(dialog)!;
                    var result = (TaskCompletionSource<string>)Dialog.GetField("result", Private)!.GetValue(dialog)!;
                    var offered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    bool hasButton = route is Route.AutoButton or Route.FormRedirectPage or Route.AmbiguousFormRedirectPage;
                    bool hasRedirectPage = route is Route.FormRedirectPage or Route.UnsolicitedFormRedirectPage or Route.AmbiguousFormRedirectPage;
                    int formRequests = 0;
                    address.TextChanged += (_, _) => { if (address.Text == destination) offered.TrySetResult(); };
                    core.NavigationCompleted += (_, e) => { if (e.IsSuccess && core.Source == Page) loaded.TrySetResult(); };
                    core.NavigationStarting += (_, e) => { if (e.Uri == destination && !e.Cancel) uncancelledProviderNavigations++; };
                    core.ContentLoading += (_, _) => { if (core.Source == destination) committedProviderPages++; };
                    core.DownloadStarting += (_, e) => { startedDownloads++; e.Cancel = true; };
                    core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                    core.WebResourceRequested += (_, e) =>
                    {
                        string url = e.Request.Uri;
                        if (url == Page && (hasButton || route is Route.FixturePost or Route.ReferrerlessLink or Route.ReferrerlessLinkWithFrame))
                        {
                            string content = "<!doctype html><title>Local fixture</title>";
                            if (hasButton)
                                content += """
                                    <form id="downloadForm" method="post" action="/download/file/">
                                      <button id="downloadBtn" type="submit" style="text-transform:uppercase" disabled>Download File</button>
                                    </form>
                                    """;
                            else if (route != Route.FixturePost)
                                content += $"<a style='display:block;width:240px;height:100px' href='{destination}'>Open fixture file</a>";
                            if (route is Route.ReferrerlessLinkWithFrame or Route.FormRedirectPage)
                                content += "<iframe src='https://example.org/inert-frame'></iframe>";
                            var html = new MemoryStream(Encoding.UTF8.GetBytes(content));
                            string policy = route == Route.FormRedirectPage ? "no-referrer" : "same-origin";
                            e.Response = environment.CreateWebResourceResponse(html, 200, "OK", $"Content-Type: text/html; charset=utf-8\r\nReferrer-Policy: {policy}");
                        }
                        else if (url == Page || url == Unrelated || url == FormAction)
                        {
                            if (url == FormAction)
                            {
                                formRequests++;
                                formMethod = e.Request.Method;
                            }
                            if (url == FormAction && hasRedirectPage)
                            {
                                string html = "<!doctype html><title>Redirecting</title><h1>Redirecting to your download...</h1>"
                                    + "<iframe src='https://example.org/ad'></iframe><script>";
                                if (route == Route.AmbiguousFormRedirectPage)
                                    html += """const other = "https://drive.google.com/file/d/AnotherFixturePage/view";""";
                                html += "setTimeout(() => location.assign(" + JsonSerializer.Serialize(destination) + "), 250)</script>";
                                e.Response = environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(html)),
                                    200, "OK", "Content-Type: text/html; charset=utf-8\r\nReferrer-Policy: no-referrer");
                            }
                            else
                            {
                                string next = url == Page ? route switch
                                {
                                    Route.UnrelatedRedirect => Unrelated,
                                    Route.UnsolicitedFormRedirectPage => Unrelated,
                                    _ => destination
                                } : url == Unrelated && route == Route.UnsolicitedFormRedirectPage ? FormAction : destination;
                                e.Response = environment.CreateWebResourceResponse(null, 303, "See Other", "Location: " + next);
                            }
                        }
                        else
                        {
                            if (url == destination) { providerRequests++; requestingCases.Add(name); }
                            e.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", "");
                        }
                    };
                    if (route == Route.ManualPaste) address.Text = destination;
                    else
                    {
                        core.Navigate(Page);
                        if (hasButton)
                        {
                            await loaded.Task.WaitAsync(deadline.Token);
                            await Task.Delay(1100, deadline.Token);
                            if (formRequests != 0 || result.Task.IsCompleted)
                                throw new InvalidDataException("The disabled control was activated.");
                            // Model the fixture site's verification and countdown finishing while
                            // leaving a separately marked disabled control unavailable.
                            await core.ExecuteScriptAsync("""
                                const button = document.getElementById('downloadBtn');
                                button.setAttribute('aria-disabled', 'true');
                                button.disabled = false;
                                """);
                            await Task.Delay(600, deadline.Token);
                            if (formRequests != 0)
                                throw new InvalidDataException("The site's disabled state was ignored.");
                            await core.ExecuteScriptAsync("document.getElementById('downloadBtn').removeAttribute('aria-disabled')");
                            if (session == null || expected == null)
                            {
                                await Task.Delay(700, deadline.Token);
                                if (formRequests != 0)
                                    throw new InvalidDataException("A form was activated outside a known serial item.");
                                await core.ExecuteScriptAsync("document.getElementById('downloadBtn').click()");
                            }
                        }
                        if (route == Route.FixturePost)
                        {
                            await loaded.Task.WaitAsync(deadline.Token);
                            // Issue a synthetic request only to our intercepted endpoint. No page script or form is used.
                            var request = environment.CreateWebResourceRequest(FormAction, "POST", new MemoryStream([1]), "Referer: " + Page);
                            core.NavigateWithWebResourceRequest(request);
                        }
                        if (route is Route.ReferrerlessLink or Route.ReferrerlessLinkWithFrame)
                        {
                            await loaded.Task.WaitAsync(deadline.Token);
                            // An ordinary click on an inert local fixture hyperlink, without page scripts or forms.
                            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", """{"type":"mousePressed","x":28,"y":24,"button":"left","clickCount":1}""");
                            await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", """{"type":"mouseReleased","x":28,"y":24,"button":"left","clickCount":1}""");
                        }
                    }
                    await Task.WhenAny(result.Task, offered.Task).WaitAsync(TimeSpan.FromSeconds(8), deadline.Token);
                    if (result.Task.IsCompleted != auto)
                        throw new InvalidDataException(name + ": destination confirmation did not follow run policy.");
                    if (!auto)
                    {
                        if (route == Route.EditedOffer || route == Route.ManualPaste)
                        {
                            address.Text = "https://example.org/unrelated";
                            if (accept.IsEnabled) throw new InvalidDataException("An unsupported page was offered.");
                            address.Text = destination;
                        }
                        if (!accept.IsEnabled) throw new InvalidDataException(name + ": valid URL cannot be confirmed.");
                        accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    if (await result.Task.WaitAsync(deadline.Token) != destination)
                        throw new InvalidDataException(name + ": confirmed URL changed.");
                    if (hasButton && (formRequests != 1 || formMethod != "POST"))
                        throw new InvalidDataException("The fixture form must submit once through its ordinary POST.");
                    scenarios.Add(name);
                }
                catch (Exception error) { throw new InvalidDataException("Fixture case failed: " + name, error); }
                finally { view?.Dispose(); dialog.Close(); }
            }

            await Check("single-matching-post-continues", null, "drive.google.com", Drive, Route.FixturePost, true);
            await Check("first-matching-offer-accepted", run, "drive.google.com", Drive, Route.DirectRedirect, true);
            await Check("edited-unknown-provider-requires-confirmation", run, null, Drive, Route.EditedOffer, false);
            await Check("known-post-redirect-accepted", run, "drive.google.com", Drive, Route.FixturePost, true);
            await Check("enabled-download-button-continues-serial-run", run, "drive.google.com", Drive, Route.AutoButton, true);
            await Check("single-item-manual-download-button-continues", null, "drive.google.com", Drive, Route.AutoButton, true);
            await Check("unknown-provider-keeps-manual-download-button", run, null, Drive, Route.AutoButton, false);
            await Check("trusted-form-page-can-redirect-without-confirmation", run, "drive.google.com", Drive, Route.FormRedirectPage, true);
            await Check("ambiguous-declared-destination-needs-confirmation", run, "drive.google.com", Drive, Route.AmbiguousFormRedirectPage, false);
            await Check("unrelated-navigation-to-form-page-needs-confirmation", run, "drive.google.com", Drive, Route.UnsolicitedFormRedirectPage, false);
            await Check("trusted-form-page-cannot-auto-accept-wrong-provider", run, "workupload.com", Drive, Route.FormRedirectPage, false);
            await Check("referrerless-user-link-accepted", run, "drive.google.com", Drive, Route.ReferrerlessLink, true);
            await Check("referrerless-click-with-frame-needs-confirmation", run, "drive.google.com", Drive, Route.ReferrerlessLinkWithFrame, false);
            await Check("next-matching-provider-accepted", run, "workupload.com", Mirror, Route.DirectRedirect, true);
            await Check("unexpected-provider-requires-confirmation", run, "workupload.com", Drive, Route.DirectRedirect, false);
            await Check("unknown-provider-requires-confirmation", run, null, Drive, Route.DirectRedirect, false);
            await Check("unrelated-redirect-requires-confirmation", run, "drive.google.com", Drive, Route.UnrelatedRedirect, false);
            await Check("pasted-url-requires-confirmation", run, "drive.google.com", Drive, Route.ManualPaste, false);
            using var nextRun = (IDisposable)Activator.CreateInstance(RunSession, true)!;
            await Check("new-serial-run-accepts-first-match", nextRun, "drive.google.com", Drive, Route.FixturePost, true);
            await Check("single-item-matching-direct-redirect-continues", null, "drive.google.com", Drive, Route.DirectRedirect, true);
            if (uncancelledProviderNavigations != 0 || committedProviderPages != 0 || startedDownloads != 0 || formMethod != "POST")
                throw new InvalidDataException($"Fixture method {formMethod}, uncancelled {uncancelledProviderNavigations}, committed {committedProviderPages}, downloads {startedDownloads}.");
            var reopened = await (Task<CoreWebView2Environment>)getEnvironment.Invoke(run, [owner, profile])!;
            if (!ReferenceEquals(environment, reopened) || !ReferenceEquals(sessionController,
                RunSession.GetField("sessionController", Private)!.GetValue(run)))
                throw new InvalidDataException("The serial run lost its browser session.");
            run.Dispose();
            if (RunSession.GetField("sessionController", Private)!.GetValue(run) != null)
                throw new InvalidDataException("The browser session holder was retained.");

            // Fail path validation before invoking the browser runtime so this cancellation
            // scenario cannot start an orphaned process for an unusable profile.
            string unavailable = root + "\0invalid-profile";
            Task<string> OpenDialog(IDisposable? session, CancellationToken ct) =>
                (Task<string>)Dialog.GetMethod("Confirm", BindingFlags.NonPublic | BindingFlags.Static)!
                    .Invoke(null, [owner, Page, "Fixture article", unavailable, ct, session, "drive.google.com"])!;
            var deferred = OpenDialog(nextRun, deadline.Token);
            if (LogicalTreeHelper.FindLogicalNode(owner.OwnedWindows[0], "DeferEntry") is not Button { IsVisible: true } defer)
                throw new InvalidDataException("The serial run must offer to defer this item.");
            defer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try { await deferred.WaitAsync(deadline.Token); throw new InvalidDataException("Deferral was ignored."); }
            catch (DownloadEntryDeferredException) { }
            if (owner.OwnedWindows.Count != 0) throw new InvalidDataException("The deferred window stayed open.");
            scenarios.Add("defer-signals-current-item-and-closes");

            var closed = OpenDialog(nextRun, deadline.Token);
            owner.OwnedWindows[0].Close();
            try { await closed.WaitAsync(deadline.Token); throw new InvalidDataException("Closing the run did not cancel it."); }
            catch (OperationCanceledException) when (closed.IsCanceled && !deadline.IsCancellationRequested) { }
            scenarios.Add("closing-serial-window-cancels");

            using var cancel = new CancellationTokenSource();
            var pending = OpenDialog(null, cancel.Token);
            if (LogicalTreeHelper.FindLogicalNode(owner.OwnedWindows[0], "DeferEntry") != null)
                throw new InvalidDataException("Single-item verification must not offer to defer.");
            cancel.Cancel();
            try { await pending.WaitAsync(deadline.Token); throw new InvalidDataException("Cancel was ignored."); }
            catch (OperationCanceledException) when (pending.IsCanceled) { }
            if (owner.OwnedWindows.Count != 0) throw new InvalidDataException("The verification window stayed open.");
            await File.WriteAllTextAsync(Path.Combine(root, "results.json"), JsonSerializer.Serialize(new
            {
                passed = true, scenarios, formMethod, uncancelledProviderNavigations, committedProviderPages, startedDownloads,
                locallyInterceptedProviderRequests = providerRequests, requestingCases, cancellationClosedWindow = true, sharedBlankControllerClosed = true
            }));
        }
        finally { owner.Close(); }
    }
}
