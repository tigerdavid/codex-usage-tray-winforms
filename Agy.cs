using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
namespace CodexUsageTray;

internal sealed class GoogleError(string message) : Exception(message);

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
    internal static bool HasGateway=>UserGateway() || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(GatewayKeys[0]));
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
    internal static async Task<bool> GoogleSigned(string file)
    {
        var ps=Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
        const string check="-NoProfile -NonInteractive -Command \"$s=Get-AuthenticodeSignature -LiteralPath $env:TRAY_AGY_CHECK; if ($s.Status -eq 'Valid' -and $s.SignerCertificate.Subject -match '^CN=Google LLC,') { exit 0 }; exit 1\"";
        return (await Run(ps,check,"",25000,default,false,file)).Exit==0;
    }
    internal static async Task<bool> Compatible(string file)
    {
        try {
            var f=new FileInfo(file); if(!f.Exists || f.Length<1000000)return false;
            using var locked=File.OpenRead(file);
            if(Convert.ToHexString(await SHA256.HashDataAsync(locked))==ExeHash)return true;
            // Never run an arbitrary agy.exe from PATH. Check Windows trust and Google publisher first.
            if(!await GoogleSigned(file))return false;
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
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CodexUsageTray/0.5.4");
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
    internal static async Task<bool> SignedIn(string path,string proxy,CancellationToken ct){
        var result=await Run(path,"login --status",proxy,20000,ct);
        if(result.Exit!=0)return false;
        string status=result.Output+result.Error;
        if(status.Contains("Signed in via Enterprise LLM Gateway",StringComparison.OrdinalIgnoreCase))
            throw new GoogleError("当前网关不支持个人订阅查询");
        if(status.Contains("Signed in via Gemini API key",StringComparison.OrdinalIgnoreCase))
            throw new GoogleError("请使用 Google 账号登录");
        return true;
    }
    internal static async Task Setup(string proxy,IProgress<string> progress,CancellationToken ct){
        progress.Report("正在检测官方组件…");
        var path=await Find()??await Install(Managed,proxy,progress,ct);
        progress.Report("正在检查登录状态…");
        if(await SignedIn(path,proxy,ct))return;
        progress.Report("请在浏览器中完成 Google 登录…");
        var result=await Run(path,"login",proxy,300000,ct,true);
        if(result.Exit!=0 || !await SignedIn(path,proxy,ct))throw new GoogleError("登录未完成，请重新设置");
    }
    internal static async Task<GeminiQuota> Fetch(string proxy,int timeout){
        var path=await Find()??throw new GoogleError("请重新设置");
        int ms=Math.Clamp(timeout,20000,60000);
        for(int attempt=0; ;attempt++){
            bool independent=Personal || attempt>0;
            var result=await Run(path,independent?"--no-server usage --json":"usage --json",proxy,ms,default);
            if(independent && result.Exit==2 && result.Error.Contains("no-server"))
                result=await Run(path,"usage --json",proxy,ms,default);
            if(result.Exit==0)return GeminiQuota.Parse(result.Output);
            // Only fixed, actionable messages reach the UI. Never expose CLI output.
            var text=result.Error+"\n"+result.Output;
            bool Has(params string[] terms)=>terms.Any(t=>text.Contains(t,StringComparison.OrdinalIgnoreCase));
            if(Has("please sign in","not signed in","invalid_grant","unauthenticated","401"))throw new GoogleError("请重新登录");
            if(Has("no quota summary","api key"))throw new GoogleError("请重新设置");
            if(Has("403","permission_denied","forbidden"))throw new GoogleError("访问被拒绝");
            if(Has("429","too many requests"))throw new GoogleError("请稍后重试");
            if(attempt>0)throw new GoogleError("查询失败，请重试");
            await Task.Delay(2500);
        }
    }
}
