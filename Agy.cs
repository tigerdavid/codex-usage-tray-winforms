using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace CodexUsageTray;

internal sealed class GoogleError(string message,string? report=null) : Exception(message) { public string Report => report ?? Message; }

internal static class Agy
{
    internal static volatile bool Personal;
    internal static volatile bool SeparateProfile;
    static bool UserGateway(){
        try{
            var home=Environment.GetEnvironmentVariable("USERPROFILE")??Home;
            var file=Path.Combine(home,".gemini","config","config.json");
            if(!File.Exists(file) || new FileInfo(file).Length>2097152)return false;
            using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllText(file),new System.Text.Json.JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=System.Text.Json.JsonCommentHandling.Skip});
            return doc.RootElement.TryGetProperty("gateway",out var gateway) && gateway.TryGetProperty("url",out var url) && !string.IsNullOrWhiteSpace(url.GetString());
        }catch{return false;}
    }
    internal static void Configure(bool personal){
        Personal=personal;
        SeparateProfile=personal && UserGateway();
    }
    static readonly string[] GatewayKeys={"AGY_LLM_GATEWAY_URL","AGY_LLM_GATEWAY_API_KEY","AGY_ACP_ENABLE_GATEWAY_AUTH"};
    static bool HasGateway=>!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(GatewayKeys[0]));
    static string Mode(string text){
        bool Has(string key)=>text.Contains(key,StringComparison.OrdinalIgnoreCase);
        if(Has("Signed in via Enterprise LLM Gateway"))return "网关";
        if(Has("API key"))return "API Key";
        if(Has("OAuth"))return "OAuth";
        if(Has("Google"))return "Google";
        return "未知模式";
    }
    const string Url="https://github.com/google-antigravity/antigravity-cli/releases/download/1.6.1/agy_cli_windows_x64.zip";
    const string ZipHash="6125A39B0DEE763DC826BF16F272DDAA5E535E0057FA95046B9D67C6D5150EBD";
    const string ExeHash="D198EFC2F2B164E5F8662646967354DF2FF73F7D36180FF4D5D9833A2190060B";
    static readonly string Local=Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    static readonly string Home=Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly string Root=Path.Combine(Local,"CodexUsageTrayWinForms");
    static readonly string Managed=Path.Combine(Root,"components","1.6.1");
    static (string Path,long Length,DateTime Modified)? cache;
    static async Task<(int Exit,string Output,string Error)> Run(string path,string args,string proxy,int ms,CancellationToken cancel,bool interactive=false,string? candidate=null)
    {
        var info=new ProcessStartInfo(path,args){UseShellExecute=false,WorkingDirectory=Home,CreateNoWindow=!interactive,
            RedirectStandardOutput=!interactive,RedirectStandardError=!interactive,RedirectStandardInput=!interactive};
        info.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"]="true";
        // Personal mode is explicit, affects this child only and preserves network proxy settings.
        if(Personal && candidate==null)foreach(var key in GatewayKeys)info.Environment.Remove(key);
        if(Personal && SeparateProfile && candidate==null){
            var home=Path.Combine(Root,"personal-profile");
            Directory.CreateDirectory(home);
            info.WorkingDirectory=home;
            info.Environment["USERPROFILE"]=home;
            info.Environment["HOME"]=home;
        }
        if(candidate!=null)info.Environment["TRAY_AGY_CHECK"]=candidate;
        if(!string.IsNullOrWhiteSpace(proxy))info.Environment["HTTPS_PROXY"]=info.Environment["HTTP_PROXY"]=proxy;
        cancel.ThrowIfCancellationRequested();
        using var p=Process.Start(info)??throw new GoogleError("组件启动失败");
        using var until=CancellationTokenSource.CreateLinkedTokenSource(cancel);until.CancelAfter(ms);
        try {
            if(!interactive)p.StandardInput.Close();
            var output=interactive?Task.FromResult(""):p.StandardOutput.ReadToEndAsync(until.Token);
            var errors=interactive?Task.FromResult(""):p.StandardError.ReadToEndAsync(until.Token);
            await Task.WhenAll(p.WaitForExitAsync(until.Token),output,errors).WaitAsync(until.Token);
            return (p.ExitCode,await output,await errors);
        }catch {try{if(!p.HasExited)p.Kill(true);}catch{} throw;}
    }
    internal static async Task<bool> Compatible(string file)
    {
        try {
            var f=new FileInfo(file); if(!f.Exists || f.Length<1000000)return false;
            using var locked=File.OpenRead(file);
            if(Convert.ToHexString(await SHA256.HashDataAsync(locked))==ExeHash)return true;
            // Never run an arbitrary agy.exe from PATH. Check Windows trust and Google publisher first.
            var ps=Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
            const string check="-NoProfile -NonInteractive -Command \"$s=Get-AuthenticodeSignature -LiteralPath $env:TRAY_AGY_CHECK; if ($s.Status -eq 'Valid' -and $s.SignerCertificate.Subject -match '^CN=Google LLC,') { exit 0 }; exit 1\"";
            if((await Run(ps,check,"",25000,default,false,file)).Exit!=0)return false;
            var v=await Run(file,"--version","",10000,default);
            var match=Regex.Match(v.Output,@"\b\d+\.\d+\.\d+\b");
            return v.Exit==0 && Version.TryParse(match.Value,out var version) && version>=new Version(1,5,22);
        }catch{return false;}
    }
    static IEnumerable<string> Candidates(){
        yield return Path.Combine(Managed,"agy.exe");
        yield return Path.Combine(Root,"agy.exe");
        yield return Path.Combine(Local,"agy","bin","agy.exe");
        yield return Path.Combine(Home,".local","bin","agy.exe");
        yield return Path.Combine(Home,".gemini","bin","agy.exe");
        foreach(var dir in (Environment.GetEnvironmentVariable("PATH")??"").Split(';')){
            var d=dir.Trim().Trim('"');
            if(Path.IsPathFullyQualified(d) && !d.StartsWith("\\\\"))yield return Path.Combine(d,"agy.exe");
        }
    }
    internal static async Task<string?> Find(){
        if(cache is {} c){var f=new FileInfo(c.Path);if(f.Exists && f.Length==c.Length && f.LastWriteTimeUtc==c.Modified)return c.Path;cache=null;}
        foreach(var path in Candidates().Distinct(StringComparer.OrdinalIgnoreCase))if(await Compatible(path)){
            var f=new FileInfo(path); cache=(path,f.Length,f.LastWriteTimeUtc);return path;
        }
        return null;
    }
    internal static async Task<string> Install(string dir,string proxy,IProgress<string> progress,CancellationToken ct){
        Directory.CreateDirectory(dir);
        var target=Path.Combine(dir,"agy.exe");
        if(await Compatible(target))return target;
        var id=Guid.NewGuid().ToString("N");
        using var http=new HttpClient(new HttpClientHandler{Proxy=string.IsNullOrWhiteSpace(proxy)?null:new WebProxy(proxy)}){Timeout=TimeSpan.FromMinutes(10)};
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CodexUsageTray/0.5.3");
        progress.Report("正在连接 Google 官方 GitHub 发布页…");
        using var res=await http.GetAsync(Url,HttpCompletionOption.ResponseHeadersRead,ct);
        if(!res.IsSuccessStatusCode)throw new GoogleError($"下载失败 HTTP {(int)res.StatusCode}，请检查代理后重试");
        await using var input=await res.Content.ReadAsStreamAsync(ct);
        using var zip=new FileStream(Path.Combine(dir,id+".zip"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,131072,FileOptions.DeleteOnClose|FileOptions.Asynchronous);
        var buf=new byte[131072]; int n,last=-1;
        while((n=await input.ReadAsync(buf,ct))>0){
            if(zip.Length+n>109575047)throw new GoogleError("安装包大小异常");
            await zip.WriteAsync(buf.AsMemory(0,n),ct);
            int percent=(int)(zip.Position*100/109575047);if(percent!=last){last=percent;progress.Report($"正在下载官方组件 {percent}%（约 110 MB）");}
        }
        progress.Report("正在校验安装包和程序…");zip.Position=0;
        if(Convert.ToHexString(await SHA256.HashDataAsync(zip,ct))!=ZipHash)throw new GoogleError("安装包校验失败，未安装");
        zip.Position=0;using var archive=new ZipArchive(zip,ZipArchiveMode.Read,true);
        var entry=archive.GetEntry("antigravity.exe");
        if(entry?.Length!=325098784)throw new GoogleError("组件格式错误");
        var staging=Path.Combine(dir,id+".partial");
        await using(var dest=new FileStream(staging,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,131072,true)){
            using var src=entry.Open();await src.CopyToAsync(dest,ct);dest.Position=0;
            if(Convert.ToHexString(await SHA256.HashDataAsync(dest,ct))!=ExeHash)throw new GoogleError("程序校验失败，未启用");
        }
        ct.ThrowIfCancellationRequested();
        if(File.Exists(target))File.Replace(staging,target,target+".bak-"+id);else File.Move(staging,target);
        cache=null; return target;
    }
    internal static async Task<bool> SignedIn(string path,string proxy,CancellationToken ct)=>
        await LoginMode(path,proxy,ct) is not "未通过";
    static async Task<string> LoginMode(string path,string proxy,CancellationToken ct){
        var r=await Run(path,"login --status",proxy,20000,ct);
        return r.Exit==0 ? Mode(r.Output+"\n"+r.Error) : "未通过";
    }
    static GoogleError GatewayError()=>new GoogleError("网关模式",Personal?
        "官方组件仍报告企业网关；请核对设备管理策略，不更改管理员配置。":
        "当前为网关登录，个人订阅请在允许个人登录的电脑上勾选「个人订阅模式」。");
    internal static async Task Setup(string proxy,IProgress<string> progress,CancellationToken ct){
        progress.Report("正在检测官方组件…");
        var path=await Find()??await Install(Managed,proxy,progress,ct);
        progress.Report("正在检查登录状态…");
        var mode=await LoginMode(path,proxy,ct);
        if(mode=="网关")throw GatewayError();
        if(mode!="未通过")return;
        progress.Report("请在浏览器中完成 Google 登录…");
        var result=await Run(path,"login",proxy,300000,ct,true);
        if(result.Exit!=0 || !await SignedIn(path,proxy,ct))throw new GoogleError("登录未完成，请重新设置");
    }
    // Reports contain only fixed labels; never pass through CLI stdout, URLs or credentials.
    internal static string Reason(string text){
        bool Has(params string[] keys)=>keys.Any(k=>text.Contains(k,StringComparison.OrdinalIgnoreCase));
        if(Has("proxyconnect","proxy error","proxy authentication","socks connect","proxyconnecttcp"))return "代理连接或认证失败";
        if(Has("x509","certificate","unknown authority"))return "TLS 证书验证失败";
        if(Has("no such host","getaddrinfo","name resolution","server misbehaving"))return "DNS 解析失败";
        if(Has("connection refused","actively refused","connectex","dial tcp"))return "TCP 连接失败";
        if(Has("timeout","timed out","deadline exceeded"))return "请求超时";
        if(Has("connection reset","eof","forcibly closed","broken pipe"))return "连接被中断";
        if(Has("service_disabled"))return "SERVICE_DISABLED";
        if(Has("unsupported country","not available in your region","location is not supported"))return "服务提示地区不可用";
        if(Has("invalid_grant","unauthenticated","401","unauthorized"))return "授权无效或过期 (401/invalid_grant)";
        if(Has("permission_denied","permission denied","forbidden","403"))return "访问被拒绝 (403/权限)";
        if(Has("429","resource_exhausted","too many requests"))return "请求受限 (429/资源限制)";
        if(Has("500","502","503","504","service unavailable"))return "上游服务错误 (5xx)";
        if(Has("please sign in","not signed in","authentication required","please log in"))return "usage 要求登录";
        if(Has("api key","api_key"))return "API Key 模式不支持订阅查询";
        if(Has("keyring","credential manager","keychain"))return "系统凭据存储异常";
        if(Has("terms of service","tos acceptance"))return "服务条款待确认";
        if(Has("no quota summary is available for this account"))return "当前账号无额度汇总";
        if(Has("no quota","no buckets","no usage"))return "未返回额度窗口";
        if(Has("invalid character","unmarshal","invalid json"))return "响应格式异常";
        if(Has("unknown command","unknown flag"))return "组件命令不兼容";
        return "未识别的组件错误";
    }
    internal static async Task<GeminiQuota> Fetch(string proxy,int timeout){
        var path=await Find()??throw new GoogleError("右键一键设置");
        var report=new List<string>();
        for(int i=1;i<=2;i++){
            bool independent=i==2 || Personal;
            var result=await Run(path,independent?"--no-server usage --json":"usage --json",proxy,Math.Clamp(timeout,20000,60000),default);
            if(independent && result.Exit==2 && result.Error.Contains("no-server")){
                independent=false;
                result=await Run(path,"usage --json",proxy,Math.Clamp(timeout,20000,60000),default);
            }
            if(result.Exit==0)return GeminiQuota.Parse(result.Output);
            var error=result.Error+"\n"+result.Output;
            var reason=Reason(error);
            var stage=Regex.IsMatch(error,@"load\s*code\s*assist",RegexOptions.IgnoreCase)?"项目查询":
                error.Contains("quota summary",StringComparison.OrdinalIgnoreCase)?"额度汇总":"usage";
            report.Add($"第 {i} 次 usage（{(independent?"独立":"默认")}）：退出码 {result.Exit} · {stage} · {reason}");
            if(i==1 && !Regex.IsMatch(reason,"403|429|401|SERVICE_DISABLED|地区|条款|API Key")){
                await Task.Delay(2500);continue;
            }
            string status="检测超时"; bool? signed=null;
            try{status=await LoginMode(path,proxy,default);signed=status!="未通过";}catch(OperationCanceledException){}
            var route=string.IsNullOrWhiteSpace(proxy)?"继承系统环境":"已配置";
            if(Uri.TryCreate(proxy,UriKind.Absolute,out var uri) && uri.IsLoopback && uri.Port>0){
                using var tcp=new System.Net.Sockets.TcpClient();using var ct=new CancellationTokenSource(1500);
                try{await tcp.ConnectAsync(uri.Host,uri.Port,ct.Token);route=$"本机端口 {uri.Port} 可连接";}
                catch{route=$"本机端口 {uri.Port} 不可连接";}
            }
            string version="未知";
            try{var v=await Run(path,"--version",proxy,5000,default);var m=Regex.Match(v.Output,@"^\s*(\d{1,3}\.\d{1,3}\.\d{1,3})\s*$");if(m.Success)version=m.Groups[1].Value;}catch{}
            report.Add($"agy {version} · 登录检测：{status}\r\n代理：{route}");
            report.Add($"网关环境：{(HasGateway?(Personal?"已隔离":"检测到"):"未检测到")}");
            report.Add($"用户网关配置：{(UserGateway()?"检测到":"未检测到")} · 独立目录：{(SeparateProfile?"已启用":"未启用")}");
            if(status=="网关")report.Add(GatewayError().Report);
            if(status=="未通过" && SeparateProfile)report.Add("请右键 → 一键设置 Gemini，在独立目录下完成首次个人登录。");
            if(status=="API Key")report.Add("API Key 不提供个人订阅额度。");
            if(signed==true && reason=="usage 要求登录")report.Add("登录检测与查询不一致，不能据此判定授权已过期。");
            throw new GoogleError(signed==false?"登录检查失败":"查询失败·见诊断",string.Join("\r\n",report));
        }
        throw new InvalidOperationException();
    }
}