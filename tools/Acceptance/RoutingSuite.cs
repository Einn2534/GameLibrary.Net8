using Library.Core;
using System.Net;
using System.Reflection;
using System.Text.Json;

internal static class RoutingSuite
{
    public static async Task Run(string parent)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned artifacts required.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);
        var method=typeof(Store).Assembly.GetType("Library.Core.DownloadHttp")!.GetMethod("KimochiRoutingHeader",BindingFlags.Static|BindingFlags.NonPublic)!;
        var results=new List<object>();int failures=0;
        void Test(string name,string source,HttpStatusCode status,string[] values,string? expected,bool reject=false)
        {
            using var response=new HttpResponseMessage(status){RequestMessage=new HttpRequestMessage(HttpMethod.Get,source)};
            if(values.Length>0)response.Headers.TryAddWithoutValidation("x-download-url",values);
            try
            {
                string? actual=null;bool rejected=false;
                try{actual=(method.Invoke(null,[response]) as Uri)?.AbsoluteUri;}catch(TargetInvocationException e)when(e.InnerException is ArgumentException or InvalidDataException){rejected=true;}
                if(rejected!=reject||!rejected&&actual!=expected)throw new InvalidDataException("Unexpected routing decision.");
                results.Add(new{name,passed=true,source,status=(int)status,values,actual,rejected});Console.WriteLine("PASS "+name);
            }
            catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name);}
        }
        const string gateway="https://kimochi.info/download/file/?dl=observed-public-route";
        const string file="https://drive.google.com/file/d/1jW988oqGFDZ9zutzi9IqW2xKoWL3z6Uy/view?usp=sharing";
        Test("observed-302-without-location",gateway,HttpStatusCode.Found,[file],file);
        Test("gateway-200",gateway,HttpStatusCode.OK,[file],file);
        Test("www-gateway-html-entity","https://www.kimochi.info/download/file/",HttpStatusCode.Found,["https://example.org/file?a=1&amp;b=2"],"https://example.org/file?a=1&b=2");
        Test("foreign-header-ignored","https://example.org/download/file/",HttpStatusCode.Found,[file],null);
        Test("lookalike-host-ignored","https://kimochi.info.example.org/download/file/",HttpStatusCode.Found,[file],null);
        Test("article-header-ignored","https://kimochi.info/article",HttpStatusCode.Found,[file],null);
        Test("error-header-ignored",gateway,HttpStatusCode.Forbidden,[file],null);
        Test("missing-header",gateway,HttpStatusCode.Found,[],null);
        Test("multiple-header-refused",gateway,HttpStatusCode.Found,[file,"https://example.org/other"],null,true);
        Test("relative-target-refused",gateway,HttpStatusCode.Found,["/file"],null,true);
        Test("http-target-refused",gateway,HttpStatusCode.Found,["http://example.org/file"],null,true);
        Test("loopback-target-refused",gateway,HttpStatusCode.Found,["https://127.0.0.1/file"],null,true);
        Test("credentials-target-refused",gateway,HttpStatusCode.Found,["https://user:secret@example.org/file"],null,true);
        Test("blank-target-refused",gateway,HttpStatusCode.Found,[" "],null,true);
        Test("http-gateway-ignored","http://kimochi.info/download/file/",HttpStatusCode.Found,[file],null);
        Test("comma-joined-header-refused",gateway,HttpStatusCode.Found,[file+", https://workupload.com/file/example"],null,true);
        Test("space-joined-header-refused",gateway,HttpStatusCode.Found,[file+" https://workupload.com/file/example"],null,true);
        Test("comma-no-space-header-refused",gateway,HttpStatusCode.Found,[file+",https://workupload.com/file/example"],null,true);
        Test("control-in-header-refused",gateway,HttpStatusCode.Found,[file+"\t"],null,true);
        try
        {
            const string groups="<section id='downloads'><h2>Download</h2><span>folder_zip</span><span>PC v2.2</span><a href='/download/pc'>Google Drive</a><a href='/download/pc-mirror'>MediaFire</a><span>folder_zip</span><span>Android</span><a href='/download/mobile'>Google Drive</a><a href='/download/mobile-mirror'>Workupload</a></section>";
            var links=KimochiDownloads.ParseLinks(groups,"https://kimochi.info/controlled-article");
            if(links.Length!=4||links[0].Platform!="pc"||links[1].Platform!="pc"||links[2].Platform!="android"||links[3].Platform!="android"||!links[0].Label.StartsWith("PC v2.2 — ")||links.Count(l=>l.Channel=="primary")!=2)throw new InvalidDataException("Download variant context changed or was collapsed.");
            results.Add(new{name="article-variant-groups-retained",passed=true,links});Console.WriteLine("PASS article-variant-groups-retained");
        }
        catch(Exception e){failures++;results.Add(new{name="article-variant-groups-retained",passed=false,error=e.ToString()});}
        await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Synthetic HTTP response parsing only. No real HTTP, authentication, asset receipt, pipeline or native-host acceptance. Real service behavior is recorded separately.",results},new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine("Evidence: "+root);if(failures>0)throw new Exception(failures+" routing checks failed.");
    }
}
