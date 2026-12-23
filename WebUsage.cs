using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
namespace CodexUsageTray;
internal record WebUsage(int Short,int Week,string HourReset,string WeekReset)
{
    public string Summary=>$"Gemini Web   5h {Short}%   7d {Week}%";
    public string Detail=>$"网页重置时间  5h {HourReset} · 7d {WeekReset}";
    internal static WebUsage? Parse(IEnumerable<string> rows){
        int? h=null,w=null;
        string hr="—",wr="—";
        foreach(var text in rows){
            if(text.Length>150) continue;
            var s=Regex.Replace(text,@"\s+"," ").Trim();
            bool first=Regex.IsMatch(s,@"^(Current usage|当前用量|当前使用量|当前使用情况)");
            if(!first && !Regex.IsMatch(s,@"^(Weekly limit|每周限额|每周上限|每周使用限额)")) continue;
            var m=Regex.Match(s,@"(?<![\d.])(\d{1,3})% used|已使用\s*(\d{1,3})%",RegexOptions.IgnoreCase);
            if(!m.Success)continue;
            int n=int.Parse(m.Groups[1].Success?m.Groups[1].Value:m.Groups[2].Value,CultureInfo.InvariantCulture);
            if(n>100)return null;
            var time=Regex.Match(s,@"Resets (?:at )?((?:[A-Za-z]{3,9} \d{1,2} at )?\d{1,2}:\d\d(?: [AP]M)?)",RegexOptions.IgnoreCase);
            string reset=time.Success?time.Groups[1].Value:"—";
            if(first){h=100-n;hr=reset;}else{w=100-n;wr=reset;}
        }
        return h.HasValue && w.HasValue ? new(h.Value,w.Value,hr,wr) : null;
    }
    internal static WebUsage FromPage(string html){
        var timeout=TimeSpan.FromSeconds(2);
        var text=Regex.Replace(html,@"<(script|style|noscript)\b[^>]*>.*?</\1>"," ",RegexOptions.Singleline|RegexOptions.IgnoreCase,timeout);
        text=WebUtility.HtmlDecode(Regex.Replace(text,"<[^>]*>"," ",RegexOptions.None,timeout));
        text=Regex.Replace(text,@"\s+"," ",RegexOptions.None,timeout).Replace(" %","%");
        var current=Regex.Match(text,"Current usage|当前用量|当前使用量|当前使用情况");
        var weekly=Regex.Match(text,"Weekly limit|每周限额|每周上限|每周使用限额");
        if(current.Success && weekly.Success && weekly.Index>current.Index){
            var result=Parse(new[]{text.Substring(current.Index,Math.Min(145,weekly.Index-current.Index)),
                text.Substring(weekly.Index,Math.Min(145,text.Length-weekly.Index))});
            if(result!=null)return result;
        }
        throw new GoogleError(Regex.IsMatch(text,"Sign in|登录|登入|ログイン")?"请登录":"未读到额度");
    }
    internal static readonly string Profile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"CodexUsageTrayWinForms","WebChrome057");
    internal static async Task<WebUsage?> Run(string proxy,bool login){
        var file=new[]{Environment.SpecialFolder.ProgramFiles,Environment.SpecialFolder.ProgramFilesX86,Environment.SpecialFolder.LocalApplicationData}
            .Select(x=>Path.Combine(Environment.GetFolderPath(x),@"Google\Chrome\Application\chrome.exe")).FirstOrDefault(File.Exists)
            ?? throw new GoogleError("未安装 Chrome");
        using var locked=File.OpenRead(file);
        if(!await Agy.GoogleSigned(file))throw new GoogleError("Chrome 签名异常");
        var info=new ProcessStartInfo(file){UseShellExecute=false,CreateNoWindow=!login,RedirectStandardOutput=!login,RedirectStandardError=!login};
        var args=info.ArgumentList;
        args.Add("--user-data-dir="+Profile);
        args.Add("--disable-background-mode");args.Add("--no-first-run");args.Add("--no-default-browser-check");args.Add("--lang=en-US");
        if(!string.IsNullOrWhiteSpace(proxy)){
            if(!Uri.TryCreate(proxy,UriKind.Absolute,out var endpoint) || endpoint.Scheme is not ("http" or "https" or "socks5") || endpoint.UserInfo.Length!=0)throw new GoogleError("请检查代理");
            args.Add("--proxy-server="+endpoint.GetLeftPart(UriPartial.Authority));
        }
        if(!login){args.Add("--headless");args.Add("--timeout=25000");args.Add("--dump-dom");info.StandardOutputEncoding=Encoding.UTF8;}
        args.Add("https://gemini.google.com/usage");
        using var process=Process.Start(info)??throw new GoogleError("Chrome 启动失败");
        if(login){await process.WaitForExitAsync();return null;}
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try{
            var html=process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors=process.StandardError.BaseStream.CopyToAsync(Stream.Null,deadline.Token);
            await Task.WhenAll(html,errors,process.WaitForExitAsync(deadline.Token));
            if(process.ExitCode!=0 || html.Result.Length==0)throw new GoogleError("请检查网络");
            return FromPage(html.Result);
        }finally{try{if(!process.HasExited)process.Kill(true);}catch{}}
    }
}
