using Library.Core;
using Library.Windows;
using Microsoft.Web.WebView2.Core;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;

internal static class Program
{
    [STAThread]static void Main(string[] args)
    {
        string root=Path.GetFullPath(args.FirstOrDefault()??"artifacts/in-app-verification-20261016/browser-"+Store.Id());
        if(!root.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned artifacts required.");
        Directory.CreateDirectory(root);var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Startup+=async(_,_)=>
        {
            try
            {
                if(args.ElementAtOrDefault(1)=="live")await VerifyLive(root,args[2],args[3],long.Parse(args[4]));
                else if(args.ElementAtOrDefault(1)=="gateway-form")await GatewayWindowVerification.Run(root);
                else await Verify(root,args.ElementAtOrDefault(1)??"blob");
                app.Shutdown(0);
            }
            catch(Exception error){await File.WriteAllTextAsync(Path.Combine(root,"error.txt"),error.ToString());app.Shutdown(1);}
        };
        app.Run();
    }
    static async Task VerifyLive(string root,string page,string expectedSha256,long expectedBytes)
    {
        if(!BrowserDownloadRules.IsWorkuploadPage(page)||expectedBytes<=0||expectedBytes>1024L*1024*1024||!System.Text.RegularExpressions.Regex.IsMatch(expectedSha256,"^[A-Fa-f0-9]{64}$"))throw new ArgumentException("Explicit Workupload page, size (up to 1 GiB), and SHA-256 required.");
        bool reusedProfile=Directory.Exists(Path.Combine(root,"profile"));
        var store=new Store(Path.Combine(root,"db"));var settings=store.GetSettings();settings.ArchiveRoot=Path.GetFullPath("artifacts/workupload-live-files-"+Store.Id()[..8]);store.SaveSettings(settings);
        // Exercise the production resolver and receiver without touching a user's library.
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(5));
        string resolved=await new KimochiDownloads(store).Resolve(page,true,deadline.Token);
        var receiver=new Downloads(store){MaximumBytes=expectedBytes};string id=await receiver.Create(resolved,deadline.Token);
        var type=typeof(MainWindow).Assembly.GetType("Library.Windows.BrowserDownloadWindow")!;
        var window=(Window)Activator.CreateInstance(type,true)!;int browserCalls=0;bool visibleDuringDownload=false,activeDuringDownload=false;
        Func<CoreWebView2,Task> setup=core=>
        {
            void Trace(string text)=>File.AppendAllText(Path.Combine(root,"browser-trace.txt"),DateTime.UtcNow.ToString("O")+" "+text+"\n");
            core.NavigationCompleted+=(_,e)=>Trace("navigation "+core.Source+" success="+e.IsSuccess);
            core.DownloadStarting+=(_,e)=>{visibleDuringDownload|=window.IsVisible;activeDuringDownload|=window.IsActive;Trace("download "+e.DownloadOperation.Uri);e.DownloadOperation.StateChanged+=(_,_)=>Trace("state "+e.DownloadOperation.State+" bytes="+e.DownloadOperation.BytesReceived);};
            return Task.CompletedTask;
        };
        type.GetProperty("BeforeNavigate",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(window,setup);
        BrowserDownloadHandler browser=(request,progress,ct)=>{browserCalls++;return (Task<BrowserDownloadResult>)type.GetMethod("Receive",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,[request,Path.Combine(root,"profile"),progress,ct])!;};
        var result=await receiver.ReceiveInBrowser(id,browser,ct:deadline.Token);
        await receiver.ReceiveInBrowser(id,browser,ct:deadline.Token);
        await receiver.Receive(id,ct:deadline.Token);
        string actualHash=await Files.Hash(result.OutputPath!,deadline.Token);
        bool passed=result.State=="complete"&&result.ReceivedBytes==expectedBytes&&actualHash.Equals(expectedSha256,StringComparison.OrdinalIgnoreCase)&&browserCalls==1&&!visibleDuringDownload&&!activeDuringDownload;
        await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{passed,page,resolved,result,actualHash,expectedSha256,expectedBytes,browserCalls,visibleDuringDownload,activeDuringDownload,reusedProfile,scope="Live public Workupload /start page in a hidden production WebView2 session. Zero UI input or clicks; same-session JavaScript and download. Size/SHA-256 verified against the known public file; completed transfer retried without reopening a browser. No intercepted response, imported cookies, custom challenge solver, registration or extraction."},new JsonSerializerOptions{WriteIndented=true}));
        if(!passed)throw new InvalidDataException("Live browser download size/hash mismatch.");
    }
    static async Task Verify(string root,string mode)
    {
        bool network=mode is "network" or "redirect-file" or "maximum",noDownload=mode is "timeout" or "cancel" or "wrong-file",rejected=mode=="maximum";
        byte[] zipBytes;using(var memory=new MemoryStream()){using(var zip=new ZipArchive(memory,ZipArchiveMode.Create,true)){using var writer=new StreamWriter(zip.CreateEntry("readme.txt").Open());writer.Write("Benign in-app browser download fixture.");}zipBytes=memory.ToArray();}
        bool cookieSeen=false,cookieHeaderSeen=false,visibleDuringDownload=false,activeDuringDownload=false;int pageRequests=0,filePageRequests=0,downloadRequests=0;Task? cookieCheck=null;var store=new Store(Path.Combine(root,"db"));var settings=store.GetSettings();settings.ArchiveRoot=Path.GetFullPath("artifacts/browser-files-"+Store.Id()[..8]);store.SaveSettings(settings);var receiver=new Downloads(store);
        string id=await receiver.Create("https://workupload.com/file/BrowserFixture");
        if(rejected)receiver.MaximumBytes=1;
        var type=typeof(MainWindow).Assembly.GetType("Library.Windows.BrowserDownloadWindow")!;
        var window=(Window)Activator.CreateInstance(type,true)!;
        if(mode is "timeout" or "wrong-file")type.GetProperty("StartTimeout",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(window,TimeSpan.FromSeconds(5));
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(25));
        Func<CoreWebView2,Task> setup=core=>
        {
            void Trace(string message)=>File.AppendAllText(Path.Combine(root,"browser-trace.txt"),DateTime.UtcNow.ToString("O")+" "+message+"\n");
            core.NavigationCompleted+=async(_,e)=>Trace("navigation "+e.IsSuccess+" "+e.WebErrorStatus+" body="+await core.ExecuteScriptAsync("document.body?.innerText"));
            async Task CheckCookies(){cookieSeen=(await core.CookieManager.GetCookiesAsync("https://workupload.com/download/fixture.zip")).Any(c=>c.Name=="gl_fixture"&&c.Value=="session");}
            core.DownloadStarting+=(_,e)=>{downloadRequests++;visibleDuringDownload|=window.IsVisible;activeDuringDownload|=window.IsActive;if(!e.Cancel)cookieCheck=CheckCookies();Trace("download "+e.DownloadOperation.Uri+" "+e.DownloadOperation.MimeType+" "+e.ResultFilePath+" cancel="+e.Cancel);e.DownloadOperation.StateChanged+=(_,_)=>Trace("state "+e.DownloadOperation.State+" "+e.DownloadOperation.InterruptReason+" bytes="+e.DownloadOperation.BytesReceived);};
            core.AddWebResourceRequestedFilter("https://workupload.com/*",CoreWebView2WebResourceContext.All);
            core.WebResourceRequested+=(_,e)=>
            {
                Trace("request "+e.Request.Uri);
                if(e.Request.Uri=="https://workupload.com/start/BrowserFixture")
                {
                    pageRequests++;string html="<!doctype html><html><body><h1>Browser session acceptance</h1><p>Benign local fixture; no real verification service.</p><a id='download' download='fixture.zip'>Download fixture</a><script>document.cookie='gl_fixture=session; Secure; Path=/; SameSite=Lax';let bytes=Uint8Array.from(atob('"+Convert.ToBase64String(zipBytes)+"'),c=>c.charCodeAt(0));document.getElementById('download').href="+(network?"'https://workupload.com/download/fixture.zip'":"URL.createObjectURL(new Blob([bytes],{type:'application/zip'}))")+";setTimeout(()=>document.getElementById('download').click(),100)</script></body></html>";
                    if(noDownload)html="<!doctype html><html><body>Waiting page with no download.</body></html>";
                    if(mode=="redirect-file"&&pageRequests==1)html="<!doctype html><html><body><script>location.replace('/file/BrowserFixture')</script></body></html>";
                    if(mode=="wrong-file")html="<!doctype html><html><body><script>location.replace('/file/OtherFile')</script></body></html>";
                    e.Response=core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes(html)),200,"OK","Content-Type: text/html\r\nSet-Cookie: gl_fixture=session; Secure; HttpOnly; Path=/; SameSite=Lax\r\n");
                    if(mode=="cancel")deadline.CancelAfter(TimeSpan.FromMilliseconds(500));
                }
                else if(e.Request.Uri=="https://workupload.com/file/BrowserFixture"&&mode=="redirect-file"||e.Request.Uri=="https://workupload.com/file/OtherFile"&&mode=="wrong-file")
                {
                    filePageRequests++;
                    e.Response=core.Environment.CreateWebResourceResponse(new MemoryStream(Encoding.UTF8.GetBytes("<!doctype html><html><body><h1>Fixture archive</h1><a class='btn nu-reward'>Download</a></body></html>")),200,"OK","Content-Type: text/html\r\n");
                }
                else if(e.Request.Uri=="https://workupload.com/download/fixture.zip")
                {
                    cookieHeaderSeen=e.Request.Headers.Contains("Cookie")&&e.Request.Headers.GetHeader("Cookie").Contains("gl_fixture=session");
                    e.Response=core.Environment.CreateWebResourceResponse(new MemoryStream(zipBytes),200,"OK",$"Content-Type: application/zip\r\nContent-Disposition: attachment; filename=fixture.zip\r\nContent-Length: {zipBytes.Length}\r\n");
                }
                else e.Response=core.Environment.CreateWebResourceResponse(new MemoryStream(),404,"Not Found","Content-Type: text/plain\r\n");
            };
            return Task.CompletedTask;
        };
        type.GetProperty("BeforeNavigate",BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(window,setup);
        BrowserDownloadHandler browser=(request,progress,ct)=>(Task<BrowserDownloadResult>)type.GetMethod("Receive",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,[request,Path.Combine(root,"profile"),progress,ct])!;
        Exception? failure=null;
        try{await receiver.ReceiveInBrowser(id,browser,ct:deadline.Token);}catch(Exception e)when(noDownload||rejected){failure=e;}
        var result=receiver.Get(id);if(cookieCheck!=null)await cookieCheck;if(!noDownload&&!rejected)await receiver.Receive(id);
        bool passed=rejected
            ?failure is InvalidDataException&&result.State=="needs-review"&&result.OutputPath==null&&downloadRequests==1&&!visibleDuringDownload&&!activeDuringDownload
            :noDownload
            ?pageRequests==1&&downloadRequests==0&&result.OutputPath==null&&(mode=="cancel"?failure is OperationCanceledException&&result.State=="cancelled":failure is InvalidDataException&&result.State=="needs-review")&&(mode!="wrong-file"||filePageRequests==1)
            :result.State=="complete"&&File.ReadAllBytes(result.OutputPath!).SequenceEqual(zipBytes)&&cookieSeen&&(!network||cookieHeaderSeen)&&pageRequests==(mode=="redirect-file"?2:1)&&filePageRequests==(mode=="redirect-file"?1:0)&&downloadRequests==1&&!visibleDuringDownload&&!activeDuringDownload;
        var report=new{passed,mode,pageRequests,filePageRequests,downloadRequests,cookieSeen,cookieHeaderSeen,visibleDuringDownload,activeDuringDownload,bytes=result.ReceivedBytes,sha256=result.Sha256,error=failure?.Message,state=result.State,scope="Actual hidden production WebView2 control with an intercepted /start HTTPS page. Same-session cookies, automatic archive publication/hash verification, file-page redirect continuation, or bounded no-download timeout/cancellation. Zero UI input; no live challenge solved or remote archive fetched."};
        await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));if(!passed)throw new InvalidDataException("Browser session download verification failed.");
    }
}
