using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
namespace CodexUsageTray;
internal sealed class GoogleError(string message, string? report=null) : Exception(message) { public string Report => report ?? Message; }
internal static class GoogleQuota
{
    record Grant(string Id,string Secret,string Refresh);
    static readonly string FileName=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CodexUsageTrayWinForms","google.dpapi");
    static string? token;
    static DateTimeOffset until;
    static byte[] Seal(Grant g)=>ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(g),null,DataProtectionScope.CurrentUser);
    static Grant Open(byte[] b)=>JsonSerializer.Deserialize<Grant>(ProtectedData.Unprotect(b,null,DataProtectionScope.CurrentUser))!;
    static void Save(Grant g){
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        var tmp=FileName+Guid.NewGuid().ToString("N"); File.WriteAllBytes(tmp,Seal(g)); File.Move(tmp,FileName,true);
    }
    static HttpClient Client(string proxy,int timeout){
        var h=new HttpClientHandler{AllowAutoRedirect=false};
        if(!string.IsNullOrWhiteSpace(proxy)) h.Proxy=new WebProxy(proxy);
        return new HttpClient(h){Timeout=TimeSpan.FromMilliseconds(Math.Clamp(timeout,10000,60000))};
    }
    static string Url64(byte[] bytes)=>Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
    static string Challenge(string v)=>Url64(SHA256.HashData(Encoding.ASCII.GetBytes(v)));
    static string? Code(string line,string state){
        var parts=line.Split(' ');
        if(parts.Length!=3 || parts[0]!="GET" || !parts[1].StartsWith("/?",StringComparison.Ordinal))return null;
        var q=HttpUtility.ParseQueryString(parts[1][2..]);
        if(q["state"]!=state)return null;
        if(q["error"]!=null)throw new GoogleError("Google 未批准授权");
        return q["code"];
    }
    static async Task<string> Callback(TcpListener server,string state,CancellationToken ct){
        while(true){
            using var socket=await server.AcceptTcpClientAsync(ct);
            using var stream=socket.GetStream();
            using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct); limit.CancelAfter(4000);
            var buf=new byte[16384]; int n=0;
            try{
                while(n<buf.Length){
                    int r=await stream.ReadAsync(buf.AsMemory(n),limit.Token); if(r==0)break;
                    n+=r; if(Encoding.ASCII.GetString(buf,0,n).Contains("\r\n\r\n"))break;
                }
                var code=Code(Encoding.ASCII.GetString(buf,0,n).Split("\r\n")[0],state);
                string response=string.IsNullOrEmpty(code)?"400 Bad Request\r\nConnection: close\r\n\r\n":"200 OK\r\nCache-Control: no-store\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\nReturn to Codex Tray to check authorization.";
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 "+response),limit.Token);
                if(!string.IsNullOrEmpty(code))return code;
            }catch(OperationCanceledException) when(!ct.IsCancellationRequested){}catch(IOException){}
        }
    }
    static async Task<Grant> Exchange(HttpClient http,Grant g,Dictionary<string,string> fields){
        fields["client_id"]=g.Id; fields["client_secret"]=g.Secret;
        using var res=await http.PostAsync("https://oauth2.googleapis.com/token",new FormUrlEncodedContent(fields));
        if(!res.IsSuccessStatusCode)throw GoogleDiagnostic.Parse("OAuth token",(int)res.StatusCode,await res.Content.ReadAsStringAsync());
        var j=await res.Content.ReadFromJsonAsync<JsonElement>();
        string? refresh=j.TryGetProperty("refresh_token",out var f)?f.GetString():g.Refresh;
        if(string.IsNullOrEmpty(refresh))throw new GoogleError("未获得离线授权");
        var next=g with {Refresh=refresh};
        var access=j.GetProperty("access_token").GetString() ?? throw new InvalidDataException();
        var expires=DateTimeOffset.UtcNow.AddSeconds(j.GetProperty("expires_in").GetInt32()-90);
        if(next!=g)Save(next);
        token=access; until=expires; return next;
    }
    public static async Task Login(string proxy){
        Grant g;
        if(File.Exists(FileName) && MessageBox.Show("使用上次的 Google 桌面客户端？选择否可导入其他客户端。","Gemini",MessageBoxButtons.YesNo)==DialogResult.Yes)g=Open(File.ReadAllBytes(FileName)) with {Refresh=""};
        else {
            using var picker=new OpenFileDialog{Title="选择 Google Cloud 桌面应用 OAuth 客户端 JSON（不是用户令牌）",Filter="OAuth JSON|*.json"};
            if(picker.ShowDialog()!=DialogResult.OK)throw new OperationCanceledException();
            using var doc=JsonDocument.Parse(File.ReadAllBytes(picker.FileName));
            var info=doc.RootElement.GetProperty("installed");
            g=new(info.GetProperty("client_id").GetString()!,info.GetProperty("client_secret").GetString()!,"");
            if(!g.Id.EndsWith(".apps.googleusercontent.com",StringComparison.Ordinal))throw new InvalidDataException();
        }
        using var server=new TcpListener(IPAddress.Loopback,0);server.Start();
        string redirect=$"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}/";
        string state=Url64(RandomNumberGenerator.GetBytes(32)), verifier=Url64(RandomNumberGenerator.GetBytes(32));
        using var query=new FormUrlEncodedContent(new Dictionary<string,string>{["client_id"]=g.Id,["redirect_uri"]=redirect,["response_type"]="code",["state"]=state,["code_challenge"]=Challenge(verifier),["code_challenge_method"]="S256",["access_type"]="offline",["prompt"]="consent",["scope"]="https://www.googleapis.com/auth/cloud-platform"});
        Process.Start(new ProcessStartInfo("https://accounts.google.com/o/oauth2/v2/auth?"+await query.ReadAsStringAsync()){UseShellExecute=true});
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var code=await Callback(server,state,deadline.Token); server.Stop();
        using var http=Client(proxy,30000);
        await Exchange(http,g,new(){["grant_type"]="authorization_code",["code"]=code,["code_verifier"]=verifier,["redirect_uri"]=redirect});
    }
    static async Task<JsonElement> Post(HttpClient http,string action,object body){
        using var req=new HttpRequestMessage(HttpMethod.Post,"https://daily-cloudcode-pa.googleapis.com/v1internal:"+action){Content=JsonContent.Create(body)};
        req.Headers.Authorization=new("Bearer",token);req.Headers.UserAgent.ParseAdd("CodexUsageTray/0.4.1");
        using var res=await http.SendAsync(req);
        if(res.StatusCode==HttpStatusCode.Unauthorized){token=null;throw new UnauthorizedAccessException();}
        if(!res.IsSuccessStatusCode)throw GoogleDiagnostic.Parse(action,(int)res.StatusCode,await res.Content.ReadAsStringAsync());
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }
    public static async Task<GeminiQuota> Fetch(string proxy,int timeout){
        if(!File.Exists(FileName))throw new GoogleError("右键登录 Google");
        using var http=Client(proxy,timeout);
        for(int i=0;i<2;i++)try{
            if(token==null || until<=DateTimeOffset.UtcNow){
                var g=Open(File.ReadAllBytes(FileName));
                await Exchange(http,g,new(){["grant_type"]="refresh_token",["refresh_token"]=g.Refresh});
            }
            var data=await Post(http,"loadCodeAssist",new {metadata=new {ideType="IDE_UNSPECIFIED",platform="PLATFORM_UNSPECIFIED",pluginType="PLUGIN_UNSPECIFIED"}});
            if(!data.TryGetProperty("cloudaicompanionProject",out var p))throw new GoogleError("未获取到订阅项目");
            var project=p.ValueKind==JsonValueKind.Object?p.GetProperty("id").GetString():p.GetString();
            if(string.IsNullOrWhiteSpace(project))throw new GoogleError("订阅项目为空");
            return GeminiQuota.Parse((await Post(http,"retrieveUserQuotaSummary",new {project})).GetRawText());
        }catch(UnauthorizedAccessException){}
        throw new GoogleError("授权失效 401，请重新登录");
    }
#if DEBUG
    internal static void SelfTest(){
        var g=new Grant("test","local","only");
        if(Open(Seal(g))!=g || Code("GET /?state=a&code=x HTTP/1.1","b")!=null || Code("GET /?state=a&code=x HTTP/1.1","a")!="x" || Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk")!="E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM")throw new Exception();
        Console.WriteLine("PASS DPAPI, state, PKCE");
        GoogleDiagnostic.Test();
    }
#endif
}
