using Library.Core;
using System.Reflection;
using System.Text.Json;

internal static class DriveConfirmationSuite
{
    public static async Task Run(string parent,string? liveUrl=null)
    {
        parent=Path.GetFullPath(parent);if(!parent.StartsWith(Path.GetFullPath("artifacts")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Owned artifacts required.");
        string root=Path.Combine(parent,"run-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Store.Id()[..8]);Directory.CreateDirectory(root);
        var method=typeof(Store).Assembly.GetType("Library.Core.DownloadHttp")!.GetMethod("GoogleDriveConfirmation",BindingFlags.NonPublic|BindingFlags.Static)!;
        const string id="abcdefghij1234567890",token="12345678-1234-1234-1234-123456789012";
        string request="https://drive.google.com/uc?export=download&id="+id,response="https://drive.usercontent.google.com/download?id="+id+"&export=download";
        string form=$"<form id='download-form' action='https://drive.usercontent.google.com/download' method='get'><input type='submit' value='Download anyway'><input type='hidden' name='id' value='{id}'><input type='hidden' name='export' value='download'><input type='hidden' name='confirm' value='t'><input type='hidden' name='uuid' value='{token}'></form>";
        var results=new List<object>();int failures=0;
        void Test(string name,string origin,string current,string html,bool expected)
        {
            try
            {
                var actual=(Uri?)method.Invoke(null,[new Uri(origin),new Uri(current),html]);
                if((actual!=null)!=expected||actual!=null&&actual.AbsoluteUri!=$"https://drive.usercontent.google.com/download?id={id}&export=download&confirm=t&uuid={token}")throw new InvalidDataException("Unexpected confirmation target.");
                results.Add(new{name,passed=true});Console.WriteLine("PASS "+name);
            }
            catch(Exception e){failures++;results.Add(new{name,passed=false,error=e.ToString()});Console.WriteLine("FAIL "+name);}
        }
        Test("known-size-warning",request,response,form,true);
        Test("double-quotes",request,response,form.Replace('\'', '"'),true);
        Test("direct-usercontent-request",response,response,form,true);
        Test("relative-action",request,response,form.Replace("action='https://drive.usercontent.google.com/download'","action='/download'"),true);
        Test("foreign-origin",request.Replace("drive.google.com","example.org"),response,form,false);
        Test("foreign-response",request,response.Replace("drive.usercontent.google.com","example.org"),form,false);
        Test("different-response-id",request,response.Replace(id,"otherFileId123"),form,false);
        Test("different-form-id",request,response,form.Replace(id,"otherFileId123"),false);
        Test("foreign-action",request,response,form.Replace("drive.usercontent.google.com","drive.usercontent.google.com.example.org"),false);
        Test("credential-action",request,response,form.Replace("https://drive.usercontent", "https://user:secret@drive.usercontent"),false);
        Test("insecure-action",request,response,form.Replace("https:","http:"),false);
        Test("alternate-port",request,response,form.Replace("google.com/download","google.com:8443/download"),false);
        Test("action-query",request,response,form.Replace("/download'","/download?other=1'"),false);
        Test("duplicate-id",request,response,form.Replace("</form>",$"<input type='hidden' name='id' value='{id}'></form>"),false);
        Test("duplicate-attribute",request,response,form.Replace("method='get'","method='get' method='post'"),false);
        Test("duplicate-request-id",request+"&id="+id,response,form,false);
        Test("missing-confirmation",request,response,form.Replace("name='confirm'","name='unknown'"),false);
        Test("login-field",request,response,form.Replace("</form>","<input type='password' name='password' value=''></form>"),false);
        Test("captcha-field",request,response,form.Replace("</form>","<input type='hidden' name='g-recaptcha-response' value=''></form>"),false);
        Test("malformed-token",request,response,form.Replace(token,"invalid"),false);
        Test("post-not-submitted",request,response,form.Replace("method='get'","method='post'"),false);
        Test("ambiguous-forms",request,response,form+form,false);
        Test("quota-or-login-page",request,response,"<html>Download quota exceeded</html>",false);
        if(liveUrl!=null)
        {
            try
            {
                var store=new Store(Path.Combine(root,"data"));var receiver=new Downloads(store){MaximumBytes=1024L*1024*1024};
                using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
                string transfer=await receiver.Create(liveUrl,timeout.Token);
                var completed=await receiver.Receive(transfer,ct:timeout.Token);var cached=await receiver.Receive(transfer,ct:timeout.Token);
                if(completed.State!="complete"||completed.ReceivedBytes<=0||completed.OutputPath!=cached.OutputPath||completed.Sha256!=await Files.Hash(completed.OutputPath!,timeout.Token))throw new InvalidDataException("Live saved receipt mismatch.");
                using var c=store.Open();if((string?)Store.Scalar(c,"PRAGMA integrity_check")!="ok"||Store.Read(c,"PRAGMA foreign_key_check",r=>r.GetValue(0)).Count!=0)throw new InvalidDataException("Live test DB integrity failure.");
                results.Add(new{name="live-receipt-and-cached-retry",passed=true,completed});Console.WriteLine("PASS live-receipt-and-cached-retry "+completed.OutputPath);
            }
            catch(Exception e){failures++;results.Add(new{name="live-receipt-and-cached-retry",passed=false,error=e.ToString()});Console.WriteLine("FAIL live-receipt-and-cached-retry "+e.Message);}
        }
        await File.WriteAllTextAsync(Path.Combine(root,"results.json"),JsonSerializer.Serialize(new{scope="Strict Drive confirmation parsing; optional actual anonymous receipt in an isolated database. No original database writes or software execution.",results},new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine("Evidence: "+root);if(failures>0)throw new Exception(failures+" Drive confirmation checks failed.");
    }
}
