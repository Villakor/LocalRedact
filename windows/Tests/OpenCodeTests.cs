using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LocalRedact;

internal static class OpenCodeTests
{
    private static void Check(bool ok,string message){if(!ok)throw new Exception("OpenCode: "+message);}
    private static async Task Reject(Func<Task> action,string message){try{await action();}catch(ProcessingException){return;}throw new Exception("OpenCode accepted: "+message);}
    private sealed class Handler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> action):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)=>action(request,token);}
    private static HttpResponseMessage Json(object value,HttpStatusCode code=HttpStatusCode.OK)=>new(code){Content=new StringContent(JsonSerializer.Serialize(value),Encoding.UTF8,"application/json")};
    private sealed class Scenario
    {
        internal readonly List<string> Routes=[];
        internal string Directory="",Version="1.18.21",Permission="deny",Session="ses_Synthetic123",ReturnedModel="demo-model",Content="[\"qa@synthetic.invalid\",\"qa@synthetic.invalid\",\"invented-value\",null,12]";
        internal bool Shared,WrongDirectory,FailDelete,Tool,ModelError,Delay,Large;
        internal string? ExpectedAuth;
        internal TaskCompletionSource PromptSeen=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal HttpMessageHandler Create()=>new Handler(Handle);
        private async Task<HttpResponseMessage> Handle(HttpRequestMessage request,CancellationToken cancel)
        {
            string path=request.RequestUri!.AbsolutePath;Routes.Add(request.Method+" "+path);Check(request.RequestUri.Host=="127.0.0.1","literal loopback host");
            if(ExpectedAuth is not null)Check(request.Headers.Authorization?.ToString()==ExpectedAuth,"local Basic auth");
            Check(path is not "/auth" and not "/config" and not "/global/config","does not read model credentials or user config");
            if(path=="/global/health")return Json(new{healthy=true,version=Version});
            var query=request.RequestUri.Query.TrimStart('?').Split('&').Select(s=>s.Split('=',2)).ToDictionary(a=>a[0],a=>Uri.UnescapeDataString(a[1]));Check(query.TryGetValue("directory",out var dir),"explicit private workspace");Directory=dir!;
            using var config=JsonDocument.Parse(File.ReadAllText(Path.Combine(Directory,"opencode.json")));var settings=config.RootElement;
            Check(settings.GetProperty("share").GetString()=="disabled"&&settings.GetProperty("permission").GetProperty("*").GetString()=="deny","private sharing and tool configuration");
            Check(settings.GetProperty("agent").GetProperty("localredact").GetProperty("steps").GetInt32()==1,"bounded agent steps");
            if(path=="/provider")return Json(new{connected=new[]{"demo"},@default=new{demo="demo-model"},all=new[]{new{id="demo",models=new Dictionary<string,object>{{"demo-model",new{id="demo-model",name="Demo model"}}}},new{id="unconnected",models=new Dictionary<string,object>{{"other",new{id="other",name="Other"}}}}}});
            if(path=="/session"&&request.Method==HttpMethod.Post){
                using var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancel));var b=body.RootElement;
                Check(b.GetProperty("permission")[0].GetProperty("action").GetString()=="deny"&&b.GetProperty("permission")[0].GetProperty("permission").GetString()=="*","deny all session permissions");
                Check(b.GetProperty("title").GetString()=="LocalRedact text analysis"&&!b.TryGetProperty("parts",out _),"neutral title; creation sends no text");
                Check(b.GetProperty("model").GetProperty("id").GetString()=="demo-model","explicit selected model");
                return Json(new{id=Session,directory=WrongDirectory?Path.GetTempPath():Directory,share=Shared?new{url="https://synthetic.invalid/shared"}:null,permission=new[]{new{permission="*",pattern="*",action=Permission}}});
            }
            Check(path.StartsWith("/session/"+Session,StringComparison.Ordinal),"only own session touched");
            if(path.EndsWith("/message",StringComparison.Ordinal)){
                using var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancel));var b=body.RootElement;Check(b.GetProperty("agent").GetString()=="localredact"&&b.GetProperty("model").GetProperty("providerID").GetString()=="demo","selected analysis agent and provider");
                Check(b.GetProperty("tools").EnumerateObject().All(p=>p.Value.ValueKind==JsonValueKind.False),"no enabled tools");
                Check(b.GetProperty("parts").GetArrayLength()==1&&b.GetProperty("parts")[0].GetProperty("type").GetString()=="text","no file attachments");
                using var data=JsonDocument.Parse(b.GetProperty("parts")[0].GetProperty("text").GetString()!);Check(data.RootElement.GetProperty("data").GetString()=="Contact qa@synthetic.invalid","excerpt as data");
                Check(!File.ReadAllText(Path.Combine(Directory,"opencode.json")).Contains("synthetic.invalid"),"no excerpt on disk");
                Check(settings.GetProperty("small_model").GetString()=="demo/demo-model","explicit helper model override");
                PromptSeen.TrySetResult();if(Delay)await Task.Delay(Timeout.InfiniteTimeSpan,cancel);
                if(Large)return new(HttpStatusCode.OK){Content=new StringContent(new string('x',140000))};
                var info=new Dictionary<string,object?>{{"role","assistant"},{"sessionID",Session},{"providerID","demo"},{"modelID",ReturnedModel}};if(ModelError)info["error"]=new{message="secret raw backend error"};
                return Json(new{info,parts=Tool?new[]{new{type="tool",text=""}}:new[]{new{type="text",text=Content}}});
            }
            if(path.EndsWith("/abort",StringComparison.Ordinal))return Json(true);
            if(request.Method==HttpMethod.Delete)return Json(!FailDelete);
            throw new Exception("Unexpected route "+path);
        }
    }
    internal static async Task Run(string root)
    {
        var connection=new OpenCodeConnection("http://localhost:4096");var model=new OpenCodeChoice("demo","demo-model","Demo model");const string excerpt="Contact qa@synthetic.invalid";
        foreach(string address in new[]{"http://192.168.1.1:4096","http://example.com:4096","http://localhost.evil.invalid:4096","http://127.0.0.1:4096/path","http://user:pw@127.0.0.1:4096","http://127.0.0.1:4096/?x=1","file:///tmp/a","http://0.0.0.0:4096","http://127.0.0.2:4096","http://[::ffff:127.0.0.1]:4096"}){
            bool refused=false;try{OpenCodeModel.Address(address);}catch(ProcessingException){refused=true;}Check(refused,"reject remote/ambiguous URL "+address);
        }
        Check(OpenCodeModel.Address(connection.Address).Host=="127.0.0.1"&&OpenCodeModel.Address("http://[::1]:4096").IsLoopback,"normalize loopback only");
        var inspect=new Scenario();var catalog=await OpenCodeModel.InspectCore(connection,default,inspect.Create());
        Check(catalog.Models.Length==1&&catalog.Models[0].ProviderId=="demo"&&catalog.Version=="1.18.21","connected models only");Check(inspect.Routes.SequenceEqual(new[]{"GET /global/health","GET /provider"})&&!System.IO.Directory.Exists(inspect.Directory),"connection test sends no prompt and removes private config");
        var normal=new Scenario{ExpectedAuth="Basic "+Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:local server password"))};var result=await OpenCodeModel.SuggestCore(connection with{Password="local server password"},model,excerpt,default,normal.Create());
        Check(result.Values.SequenceEqual(new[]{"qa@synthetic.invalid"})&&result.Notice is null,"exact substrings only, unique values");Check(normal.Routes.SequenceEqual(new[]{"GET /global/health","POST /session","POST /session/ses_Synthetic123/message","POST /session/ses_Synthetic123/abort","DELETE /session/ses_Synthetic123"})&&!System.IO.Directory.Exists(normal.Directory),"private session lifecycle cleanup");
        foreach(var bad in new[]{new Scenario{Permission="allow"},new Scenario{Shared=true},new Scenario{WrongDirectory=true}}){await Reject(()=>OpenCodeModel.SuggestCore(connection,model,excerpt,default,bad.Create()),"unsafe session");Check(!bad.Routes.Any(r=>r.EndsWith("/message"))&&bad.Routes.Any(r=>r.StartsWith("DELETE")),"no excerpt before session validation");}
        var version=new Scenario{Version="1.19.0"};await Reject(()=>OpenCodeModel.SuggestCore(connection,model,excerpt,default,version.Create()),"unknown server version");Check(version.Routes.Count==1,"unknown version receives no excerpt");
        foreach(var bad in new[]{new Scenario{ReturnedModel="other-model"},new Scenario{ModelError=true},new Scenario{Tool=true},new Scenario{Content="not-json"},new Scenario{Large=true}}){await Reject(()=>OpenCodeModel.SuggestCore(connection,model,excerpt,default,bad.Create()),"invalid/oversized model reply");Check(bad.Routes.Last().StartsWith("DELETE"),"cleanup after invalid result");}
        var unclean=new Scenario{FailDelete=true};var warned=await OpenCodeModel.SuggestCore(connection,model,excerpt,default,unclean.Create());Check(warned.Notice?.Contains("историю")==true,"cleanup failure visible with suggestions");
        using(var cancel=new CancellationTokenSource()){
            var delayed=new Scenario{Delay=true};var task=OpenCodeModel.SuggestCore(connection,model,excerpt,cancel.Token,delayed.Create());await delayed.PromptSeen.Task;cancel.Cancel();bool cancelled=false;try{await task;}catch(OperationCanceledException){cancelled=true;}Check(cancelled&&delayed.Routes.Last().StartsWith("DELETE")&&!System.IO.Directory.Exists(delayed.Directory),"cancel aborts and deletes only own session");
        }
        var timed=new Scenario{Delay=true};await Reject(()=>OpenCodeModel.SuggestCore(connection,model,excerpt,default,timed.Create(),TimeSpan.FromMilliseconds(100)),"deadline");Check(timed.Routes.Last().StartsWith("DELETE"),"timeout cleanup");
        await Reject(()=>OpenCodeModel.SuggestCore(connection,model,new string('я',2001),default,new Scenario().Create()),"UTF8 excerpt byte cap");
        await Reject(()=>OpenCodeModel.SuggestCore(connection,model with{ModelId="{file:secret}"},excerpt,default,new Scenario().Create()),"config interpolation in model ID");
        await Reject(()=>OpenCodeModel.SuggestCore(connection,model with{ModelId="demo-model\n"},excerpt,default,new Scenario().Create()),"newline in model ID");
        Check(OpenCodeModel.Suggestions("```json\n[\"qa@synthetic.invalid\",\"Contact\\nqa@synthetic.invalid\",\"absent\"]\n```",excerpt).SequenceEqual(new[]{"qa@synthetic.invalid"}),"JSON fences and invalid values filtered");
        var unauthorized=new Handler((_,_)=>Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized){Content=new StringContent("secret backend token")}));
        try{await OpenCodeModel.InspectCore(connection,default,unauthorized);throw new Exception("401 accepted");}catch(ProcessingException e){Check(!e.Message.Contains("secret backend"),"no raw errors in messages");}
        var redirected=new Handler((_,_)=>{var r=new HttpResponseMessage(HttpStatusCode.Redirect);r.Headers.Location=new Uri("https://synthetic.invalid");return Task.FromResult(r);});await Reject(()=>OpenCodeModel.InspectCore(connection,default,redirected),"redirect");
        Console.WriteLine("PASS OpenCode 1.18.21 protocol: literal loopback, local auth, connected model choice, explicit version/model, private deny-all sessions, no files/credentials/config reads, exact suggestions, cancellation/deadlines, bounded replies and cleanup notices");
    }
}
