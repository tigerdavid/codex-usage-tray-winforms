using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CodexUsageTray;

internal sealed class AppConfig
{
    public bool PersonalQuota { get; set; }
    public bool WebEnabled { get; set; }
    public bool GeminiEnabled { get; set; }
    public DateTime LastGeminiNotifyAt { get; set; }
    public int RefreshSeconds { get; set; } = 60;
    public string ProxyUrl { get; set; } = "http://127.0.0.1:7897";
    public string AuthPath { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "auth.json");
    public string Endpoint { get; set; } = "https://chatgpt.com/backend-api/wham/usage";
    public int TimeoutMs { get; set; } = 10000;
    public bool ShowFloatingWindow { get; set; } = true;
    public bool AutoStart { get; set; } = false;
    public bool NotificationsEnabled { get; set; } = true;
    public int NotifyThresholdPercent { get; set; } = 20;
    public int NotifyCooldownMinutes { get; set; } = 60;
    public DateTime LastLowNotifyAt { get; set; } = DateTime.MinValue;
}

internal static class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static readonly string AppDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CodexUsageTrayWinForms");
    private static readonly string ConfigPath = Path.Combine(AppDir, "config.json");
    private static AppConfig Config = new();
    private static NotifyIcon Tray = null!;
    private static System.Windows.Forms.Timer Timer = null!;
    private static FloatingForm? Floating;
    private static SettingsForm? Settings;
    private static UsageInfo? LastUsage;
    private static string LastError = "启动中";
    private static DateTimeOffset? LastSuccessAt;
    private static int ConsecutiveFailures;
    static GeminiQuota? Gemini;
    static string GeminiError = "查询中";
    static DateTimeOffset? GeminiSuccess;
    static bool GeminiBusy, LoggingIn;
    static DateTimeOffset GeminiNext;
    static Form? SetupWindow;
    static int Generation;
    static string GeminiLine => !Config.GeminiEnabled ? "" : Gemini == null ? "Gem AG   " + GeminiError : Gemini.Summary + (GeminiError == "" ? "" : " · 已过期");
    static string ThirdLine => Config.GeminiEnabled && Gemini?.Third is {} pool ? pool.Summary + (GeminiError==""?"":" · 已过期") : "";
    static string ThirdDetail => ThirdLine!="" && GeminiError=="" ? Gemini!.Third!.Detail : "";
    static string GeminiDetail => !Config.GeminiEnabled ? "" : Gemini == null ? "" : GeminiError != "" ? $"上次成功 {GeminiSuccess:HH:mm:ss} · {GeminiError}" : Gemini.Detail + $" · 更新 {GeminiSuccess:HH:mm:ss}";
    private static bool IsRefreshing = false;
    private static bool IsCheckingForUpdates = false;

    [STAThread]
    public static void Main()
    {
        using var mutex = new System.Threading.Mutex(true, "CodexUsageTrayWinForms.SingleInstance", out var created);
        if (!created) return;
        ApplicationConfiguration.Initialize();
        LoadConfig();
        Agy.Configure(Config.PersonalQuota);
        Tray = new NotifyIcon { Visible = true, Text = "Codex Usage", Icon = MakeIcon("?", "unknown") };
        Tray.DoubleClick += (_, _) => ShowSettings();
        BuildMenu();
        if (Config.ShowFloatingWindow) ShowFloating();
        Timer = new System.Windows.Forms.Timer { Interval = Math.Max(10, Config.RefreshSeconds) * 1000 };
        Timer.Tick += async (_, _) => await RefreshUsage(true);
        Timer.Start();
        WebTimer.Tick+=async (_,_)=>await ReadWeb();
        _ = RefreshUsage();
        Application.Run();
    }

    private static void LoadConfig()
    {
        Directory.CreateDirectory(AppDir);
        if (File.Exists(ConfigPath))
        {
            try { Config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath)) ?? new AppConfig(); } catch { Config = new AppConfig(); }
        }
    }
    private static void SaveConfig()
    {
        Directory.CreateDirectory(AppDir);
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true }));
    }

    static WebUsage? web;
    static bool webBusy;
    static int webEpoch;
    static DateTimeOffset webSuccess;
    static readonly System.Windows.Forms.Timer WebTimer=new(){Interval=300000};
    static string webState="查询中";
    static string WebLine=>!Config.WebEnabled?"":web?.Summary??("Gemini Web · "+webState);
    static string WebDetail=> web==null?"":web.Detail+$" · 更新 {webSuccess:HH:mm:ss}";
    static async Task ReadWeb(bool setup=false){
        if(!Config.WebEnabled || webBusy)return;
        WebTimer.Stop();webBusy=true; BuildMenu();
        int epoch=webEpoch;
        var proxy=Config.ProxyUrl;
        try{
            if(setup){
                web=null;webState="登录后关窗";UpdateUi();
                await Task.Run(()=>WebUsage.Run(proxy,true));
                if(epoch!=webEpoch)return;
                webState="查询中";UpdateUi();
            }
            var reading=await Task.Run(()=>WebUsage.Run(proxy,false));
            if(epoch!=webEpoch)return;
            web=reading;webSuccess=DateTimeOffset.Now;webState="";
        }catch(Exception ex){
            if(epoch==webEpoch){web=null;webState=ex is GoogleError ? ex.Message : "查询失败";}
        }finally{
            webBusy=false;
            WebTimer.Enabled=Config.WebEnabled;
            UpdateUi();
        }
    }
    private static void BuildMenu()
    {
        if (Tray.ContextMenuStrip == null) {
            var menu = new ContextMenuStrip { ShowImageMargin=false };
            menu.Items.Add("立即刷新", null, async (_,_)=>await RefreshUsage());
            menu.Items.Add("显示悬浮窗",null,(_,_)=>{
                Config.ShowFloatingWindow=!Config.ShowFloatingWindow;
                try { SaveConfig(); } catch { Config.ShowFloatingWindow=!Config.ShowFloatingWindow; MessageBox.Show("无法保存设置"); return; }
                Settings?.SyncFloating(Config.ShowFloatingWindow);
                if(Config.ShowFloatingWindow) ShowFloating(); else { Floating?.Close(); Floating=null; }
                BuildMenu();
            }).Name="float";
            menu.Items.Add("设置…",null,(_,_)=>ShowSettings());
            menu.Items.Add("检查更新",null,async (_,_)=>await CheckForUpdates()).Name="update";
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出",null,(_,_)=>{Tray.Visible=false;Application.Exit();});
            Tray.ContextMenuStrip=menu;
        }
        var items=Tray.ContextMenuStrip.Items;
        items["float"]!.Text=Config.ShowFloatingWindow?"隐藏悬浮窗":"显示悬浮窗";
        items["update"]!.Enabled=!IsCheckingForUpdates;
        items["update"]!.Text=IsCheckingForUpdates?"检查中…":"检查更新";
        Settings?.SyncAccounts(Config,LoggingIn,webBusy);
    }
    private static async Task ToggleWeb(){
        Config.WebEnabled=!Config.WebEnabled;
        try{SaveConfig();}catch{Config.WebEnabled=!Config.WebEnabled;MessageBox.Show("无法保存设置");return;}
        WebTimer.Stop();webEpoch++;web=null;webState="查询中";UpdateUi();
        if(Config.WebEnabled)await ReadWeb(!Directory.Exists(WebUsage.Profile));
    }
    private static async Task ToggleGemini(){
        if(LoggingIn || !Config.GeminiEnabled){await SetupGemini();return;}
        Config.GeminiEnabled=false;
        try{SaveConfig();}catch{Config.GeminiEnabled=true;MessageBox.Show("无法保存设置");return;}
        Generation++;Gemini=null;GeminiError="未启用";UpdateUi();
    }
    private static void ShowFloating()
    {
        if (Floating is { IsDisposed: false }) return;
        Floating = new FloatingForm();
        Floating.Show();
        UpdateUi();
    }
    private static void ShowSettings()
    {
        if (Settings is { IsDisposed: false }) { Settings.Activate(); return; }
        Settings = new SettingsForm(Config, SaveSettingsFromDialog, StartCodexLogin,ToggleGemini,SetupGemini,ToggleWeb,()=>ReadWeb(true));
        Settings.FormClosed += (_, _) => Settings = null;
        Settings.Show(); UpdateUi();
    }
    private static void SaveSettingsFromDialog(AppConfig cfg)
    {
        cfg.PersonalQuota=Config.PersonalQuota;
        cfg.WebEnabled=Config.WebEnabled; cfg.LastGeminiNotifyAt=Config.LastGeminiNotifyAt; cfg.GeminiEnabled=Config.GeminiEnabled;
        cfg.LastLowNotifyAt=Config.LastLowNotifyAt; Generation++;
        Config = cfg;
        Config.RefreshSeconds = Math.Max(10, Config.RefreshSeconds);
        Timer.Interval = Config.RefreshSeconds * 1000;
        ApplyAutoStart();
        SaveConfig();
        BuildMenu();
        if (Config.ShowFloatingWindow) ShowFloating(); else { Floating?.Close(); Floating=null; }
        _ = RefreshUsage();
    }
    private static void ApplyAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            if (Config.AutoStart) key?.SetValue("CodexUsageTray", $"\"{Application.ExecutablePath}\"");
            else key?.DeleteValue("CodexUsageTray", false);
        } catch { }
    }

    static async Task SetupGemini()
    {
        if(LoggingIn){SetupWindow?.Activate();return;}
        bool personal=Config.PersonalQuota;
        if(!personal && Agy.HasGateway){
            if(MessageBox.Show("检测到网关配置，是否使用独立的个人订阅登录？原配置和网络代理不变。", "Gemini",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
            personal=true;
        }
        LoggingIn=true; Generation++; BuildMenu();
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var win=new Form{Text="Gemini · 自动设置",StartPosition=FormStartPosition.CenterScreen,
            FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false,ClientSize=new Size(450,158)};
        SetupWindow=win;
        var label=new Label{Text="正在检查组件…",Left=20,Top=18,Width=410,Height=30};
        var bar=new ProgressBar{Left=20,Top=52,Width=410,Height=12,Style=ProgressBarStyle.Marquee};
        var cancel=new Button{Text="取消",Left=339,Top=111,Width=90,Height=32};
        cancel.Click+=(_,_)=>win.Close();
        win.Controls.AddRange(new Control[]{label,bar,cancel,new Label{Text="首次使用按需安装 Google 官方组件（约 325 MB）。",Left=20,Top=82,Width=315,Height=65}});
        win.FormClosing+=(_,_)=>deadline.Cancel();
        win.Show();win.Activate();
        var progress=new Progress<string>(text=>{
            if(win.IsDisposed || deadline.IsCancellationRequested)return;
            label.Text=text;
            var m=System.Text.RegularExpressions.Regex.Match(text,@"(\d+)%");
            bar.Style=m.Success?ProgressBarStyle.Continuous:ProgressBarStyle.Marquee;
            if(m.Success)bar.Value=int.Parse(m.Groups[1].Value);
        });
        bool ready=false;
        try {
            while(GeminiBusy)await Task.Delay(100,deadline.Token);
            Agy.Configure(personal);
            await Task.Run(()=>Agy.Setup(Config.ProxyUrl,progress,deadline.Token));
            deadline.Token.ThrowIfCancellationRequested();
            var old=(Config.GeminiEnabled,Config.PersonalQuota);
            Config.GeminiEnabled=true; Config.PersonalQuota=personal;
            try { SaveConfig(); } catch { (Config.GeminiEnabled,Config.PersonalQuota)=old; throw; }
            Gemini=null; GeminiError="查询中"; ready=true;
        }catch(Exception ex){
            var msg=ex switch {GoogleError g=>g.Message,OperationCanceledException=>"已取消或超时",HttpRequestException=>"下载失败，请在设置中检查代理和 GitHub 连接。",UnauthorizedAccessException=>"无法写入本地组件目录。",IOException=>"请检查磁盘空间和组件文件占用。",_=>"组件启动失败，请重试。"};
            Agy.Configure(Config.PersonalQuota);
            if(!win.IsDisposed)MessageBox.Show(win,msg,"Gemini 设置");
        }finally{SetupWindow=null;LoggingIn=false;if(!win.IsDisposed)win.Close();UpdateUi();}
        if(ready)await RefreshGemini();
    }
    static async Task RefreshGemini()
    {
        if (!Config.GeminiEnabled || GeminiBusy || LoggingIn) return;
        GeminiBusy = true;
        int generation = Generation;
        try {
            GeminiNext=DateTimeOffset.UtcNow.AddMinutes(5);
            var reading = await Task.Run(()=>Agy.Fetch(Config.ProxyUrl,Config.TimeoutMs));
            if (generation != Generation) return;
            Gemini = reading; GeminiSuccess = DateTimeOffset.Now; GeminiError = "";
            var low = new[]{reading,reading.Third}.Where(x=>x?.Low(Config.NotifyThresholdPercent)==true).Select(x=>x!.Summary).ToArray();
            if (Config.NotificationsEnabled && low.Length>0 &&
                (DateTime.Now-Config.LastGeminiNotifyAt).TotalMinutes >= Config.NotifyCooldownMinutes) {
                Config.LastGeminiNotifyAt=DateTime.Now;
                try { SaveConfig(); Tray.ShowBalloonTip(4000,"Antigravity 额度偏低",string.Join("\n",low),ToolTipIcon.Warning); } catch { }
            }
        } catch (Exception e) {
            if (generation == Generation) GeminiError = e switch {
                OperationCanceledException => "查询超时", GoogleError g => g.Message,
                InvalidDataException or JsonException or KeyNotFoundException => "未返回有效额度",
                _ => "查询失败，请重试" };
        } finally {
            GeminiBusy = false;
            if (generation != Generation) _ = RefreshGemini(); else UpdateUi();
        }
    }

    private static async Task RefreshUsage(bool scheduled=false)
    {
        if(!scheduled) _ = ReadWeb();
        if(!scheduled || DateTimeOffset.UtcNow>=GeminiNext) _ = RefreshGemini();
        if (IsRefreshing) return;
        IsRefreshing = true;
        try
        {
            var usage = await FetchUsage();
            LastUsage = usage;
            LastError = "";
            LastSuccessAt = DateTimeOffset.Now;
            ConsecutiveFailures = 0;
            UpdateUi();
            MaybeNotify(usage);
        }
        catch (Exception ex)
        {
            LastError = NormalizeNetworkError(ex);
            ConsecutiveFailures++;
            UpdateUi();
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    private static string NormalizeNetworkError(Exception ex)
    {
        var msg = ex.Message;
        if (msg.Contains("SSL", StringComparison.OrdinalIgnoreCase) || msg.Contains("authentication", StringComparison.OrdinalIgnoreCase))
            return msg + "；通常是代理端口不可用、Clash 未启动/端口不对，或代理连接被重置。";
        return msg;
    }
    private static void UpdateUi()
    {
        var stale = LastUsage != null && ConsecutiveFailures > 0;
        var level = stale ? "warn" : LastUsage?.Level() ?? "danger";
        var summary = LastUsage?.Summary() ?? "Codex error";
        if (stale) summary += " · 数据已过期";
        var detail = LastUsage?.NextResetText() ?? LastError;
        if (stale)
        {
            var last = LastSuccessAt?.ToLocalTime().ToString("HH:mm:ss") ?? "未知";
            detail = $"上次成功 {last}；刷新失败：{LastError}";
        }
        var displayWindow = LastUsage?.DisplayPrimary ?? LastUsage?.DisplaySecondary;
        var iconText = stale ? "!" : displayWindow != null
            ? Math.Round(displayWindow.RemainingPercent).ToString("0")
            : "?";
        var oldIcon = Tray.Icon;
        Tray.Icon = MakeIcon(iconText, level);
        oldIcon?.Dispose();
        Tray.Text = (Config.GeminiEnabled ? $"{GeminiLine}\n{summary}" : $"{summary}\n{detail}").Truncate(63);
        if (ThirdLine!="") Tray.Text=$"{summary}\n{GeminiLine}\n{ThirdLine}".Truncate(127);
        if (Config.GeminiEnabled && GeminiError == "" && (Gemini?.Low(Config.NotifyThresholdPercent) == true || Gemini?.Third?.Low(Config.NotifyThresholdPercent) == true) && level == "ok") level = "warn";
        Floating?.SetStatus(LastUsage, stale, level, Config.GeminiEnabled, Gemini, GeminiError, LastError,Config.WebEnabled,web,webState);
        Settings?.SetStatus((LastUsage==null?"Codex":"Codex   "+summary,detail),
            (GeminiLine,GeminiDetail),(ThirdLine,ThirdDetail),(WebLine,WebDetail));
        BuildMenu();
    }

    private static async Task<UsageInfo> FetchUsage()
    {
        if (!File.Exists(Config.AuthPath)) throw new Exception($"找不到 Codex 登录文件：{Config.AuthPath}");
        using var authDoc = JsonDocument.Parse(await File.ReadAllTextAsync(Config.AuthPath));
        var root = authDoc.RootElement;
        var tokens = root.TryGetProperty("tokens", out var t) ? t : root;
        var token = tokens.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        var account = tokens.TryGetProperty("account_id", out var aid) ? aid.GetString() : null;
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(account)) throw new Exception("auth.json 缺少 access_token/account_id，请运行 codex login");
        if (!Uri.TryCreate(Config.Endpoint, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps
            || !string.Equals(endpoint.Host, "chatgpt.com", StringComparison.OrdinalIgnoreCase)
            || endpoint.AbsolutePath != "/backend-api/wham/usage")
            throw new Exception("Usage endpoint 必须是官方 chatgpt.com 地址，已阻止发送 OAuth token");
        var handler = new HttpClientHandler();
        if (!string.IsNullOrWhiteSpace(Config.ProxyUrl)) handler.Proxy = new WebProxy(Config.ProxyUrl);
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(Math.Max(3000, Config.TimeoutMs)) };
        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("ChatGPT-Account-Id", account);
        req.Headers.Add("User-Agent", $"codex-usage-tray-winforms/{GitHubUpdater.CurrentVersion}");
        using var res = await client.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new Exception("Codex 登录已过期，请前往 设置 → 账号与监测 → 登录 Codex");
        if (!res.IsSuccessStatusCode) throw new Exception($"HTTP {(int)res.StatusCode}: {res.ReasonPhrase}");
        return UsageInfo.Parse(text);
    }

    private static void MaybeNotify(UsageInfo usage)
    {
        if (!Config.NotificationsEnabled) return;
        var vals = new[] { usage.DisplayPrimary?.RemainingPercent, usage.DisplaySecondary?.RemainingPercent }.Where(v => v.HasValue).Select(v => v!.Value).ToArray();
        if (vals.Length == 0 || vals.Min() > Config.NotifyThresholdPercent) return;
        if ((DateTime.Now - Config.LastLowNotifyAt).TotalMinutes < Config.NotifyCooldownMinutes) return;
        Config.LastLowNotifyAt = DateTime.Now; SaveConfig();
        Tray.ShowBalloonTip(4000, "Codex 额度偏低", usage.Summary(), ToolTipIcon.Warning);
    }

    private static void StartCodexLogin()
    {
        Directory.CreateDirectory(AppDir);
        var scriptPath = Path.Combine(AppDir, "codex-login.cmd");
        var script = @"@echo off
setlocal EnableExtensions
cd /d %USERPROFILE%
echo === Codex Usage Tray login helper ===
echo.
where codex >nul 2>nul
if %errorlevel%==0 goto login

echo Codex CLI not found.
where npm >nul 2>nul
if %errorlevel%==0 goto install_codex

echo npm not found. Trying to install Node.js LTS with winget...
where winget >nul 2>nul
if not %errorlevel%==0 goto no_winget
winget install --id OpenJS.NodeJS.LTS -e --accept-source-agreements --accept-package-agreements
echo.
echo Refreshing PATH for this terminal...
set ""PATH=%ProgramFiles%\nodejs;%APPDATA%\npm;%PATH%""
where npm >nul 2>nul
if not %errorlevel%==0 goto npm_still_missing

:install_codex
echo Installing/Updating Codex CLI...
call npm install -g @openai/codex
if not %errorlevel%==0 goto npm_failed
set ""PATH=%ProgramFiles%\nodejs;%APPDATA%\npm;%PATH%""
where codex >nul 2>nul
if not %errorlevel%==0 goto codex_still_missing

:login
echo Starting codex login...
call codex login
if not %errorlevel%==0 goto login_failed
echo.
echo Codex login completed. Closing this window...
exit /b 0

:login_failed
echo.
echo Codex login failed or was cancelled. Press any key to close this window.
pause
exit /b 1

:no_winget
echo winget is not available on this Windows install.
echo Please install Node.js LTS manually: https://nodejs.org/
start https://nodejs.org/
pause
exit /b 1

:npm_still_missing
echo Node.js install finished or was attempted, but npm is still not on PATH.
echo Close this window, reopen Codex login from the tray app, or reboot Windows.
pause
exit /b 1

:npm_failed
echo npm install failed. Check network/proxy and retry.
pause
exit /b 1

:codex_still_missing
echo Codex was installed, but codex.cmd is still not on PATH.
echo Try closing this window and clicking Codex login again, or reboot Windows.
echo Expected location: %APPDATA%\npm\codex.cmd
if exist ""%APPDATA%\npm\codex.cmd"" (
  echo Found codex.cmd at expected location. Starting it directly...
  call ""%APPDATA%\npm\codex.cmd"" login
  if not %errorlevel%==0 goto login_failed
  echo.
  echo Codex login completed. Closing this window...
  exit /b 0
)
pause
exit /b 1
";
        File.WriteAllText(scriptPath, script);
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c start \"Codex Login\" cmd.exe /c \"{scriptPath}\"") { UseShellExecute = false, CreateNoWindow = true });
    }

    private static async Task CheckForUpdates()
    {
        if (IsCheckingForUpdates) return;
        IsCheckingForUpdates = true;
        BuildMenu();
        var owner = Settings is { IsDisposed: false } ? Settings : null;
        try
        {
            var updatePrepared = await GitHubUpdater.CheckAndPrepareAsync(Config.ProxyUrl, owner);
            if (!updatePrepared) return;
            Tray.Visible = false;
            Application.Exit();
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, $"检查或安装更新失败：\r\n{ex.Message}", "GitHub 更新", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            IsCheckingForUpdates = false;
            if (Tray.Visible) BuildMenu();
        }
    }

    private static Icon MakeIcon(string text, string level)
    {
        var color = level == "ok" ? Color.SeaGreen : level == "warn" ? Color.Goldenrod : level == "danger" ? Color.Firebrick : Color.DimGray;
        using var bmp = new Bitmap(64,64);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        using var b = new SolidBrush(color); g.FillRectangle(b, 0,0,64,64);
        using var f = new Font("Segoe UI", text.Length > 2 ? 18 : 24, FontStyle.Bold);
        using var tb = new SolidBrush(Color.White);
        var sz = g.MeasureString(text, f);
        g.DrawString(text, f, tb, (64-sz.Width)/2, (64-sz.Height)/2);
        var handle = bmp.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }
}

internal static class StringExt { public static string Truncate(this string s, int n) => s.Length <= n ? s : s[..n]; }

internal sealed class FloatingForm : Form
{
    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    private const int WM_NCLBUTTONDOWN = 0xA1;
    private const int HTCAPTION = 0x2;
    readonly ToolTip tip = new(){InitialDelay=300,ReshowDelay=100,AutoPopDelay=15000,ShowAlways=true};
    internal record Row(string Name,string First,string Short,string Second,string Week,string State,string Tip);
    Row codex = new("Codex","5h","—","7d","—","","Codex");
    Row? gemini, third, webRow;
    int Rows=>1+(gemini==null?0:1)+(third==null?0:1)+(webRow==null?0:1);
    string currentLevel="unknown";
    const int CardWidth=216, RowHeight=20, Pad=4;
    protected override void Dispose(bool disposing){if(disposing)tip.Dispose();base.Dispose(disposing);}

    public FloatingForm()
    {
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor=Color.FromArgb(32,33,36);
        Opacity=0.94;
        Cursor=Cursors.SizeAll;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        StartPosition=FormStartPosition.Manual;
        ClientSize = new Size(ScalePx(CardWidth),ScalePx(RowHeight+2*Pad));
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Left = area.Right - Width - ScalePx(18);
        Top = area.Bottom - Height - ScalePx(18);
        MouseDown += DragMouseDown;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        var paintRect = new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        using var path = RoundedRect(paintRect, ScalePx(9));
        using var bg = new LinearGradientBrush(ClientRectangle, LevelColor(currentLevel, true), LevelColor(currentLevel, false), LinearGradientMode.Horizontal);
        e.Graphics.FillPath(bg, path);
        using var borderPen = new Pen(Color.FromArgb(70, Color.White), 1);
        e.Graphics.DrawPath(borderPen, path);
        using var bold=new Font("Segoe UI",ScalePx(13),FontStyle.Bold,GraphicsUnit.Pixel);
        using var small=new Font("Segoe UI",ScalePx(12),FontStyle.Regular,GraphicsUnit.Pixel);
        void DrawRow(Row row,int n){
            void Cell(string text,int x,int width,bool quiet=false,bool right=false){
                var rect=new Rectangle(ScalePx(x),ScalePx(Pad+n*RowHeight),ScalePx(width),ScalePx(RowHeight));
                var flags=TextFormatFlags.SingleLine|TextFormatFlags.VerticalCenter|TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix;
                if(right)flags|=TextFormatFlags.Right;
                var color=quiet?Color.FromArgb(208,224,219):Color.White;
                TextRenderer.DrawText(e.Graphics,text,quiet?small:bold,rect,color,flags);
            }
            Cell(row.Name,10,78);
            if(row.State!=""){Cell(row.State,90,110,true,true);return;}
            Cell(row.First,80,22,true,true);Cell(row.Short,104,36,false,true);
            Cell(row.Second,148,16,true,true);Cell(row.Week,165,35,false,true);
        }
        DrawRow(codex,0);
        if(gemini!=null)DrawRow(gemini,1);
        if(third!=null)DrawRow(third,2);
        if(webRow!=null)DrawRow(webRow,Rows-1);
        base.OnPaint(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateRoundedRegion();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        LayoutStatus(keepBottomRight: true);
    }

    private void UpdateRoundedRegion()
    {
        if (ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        using var path = RoundedRect(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), ScalePx(9));
        Region?.Dispose();
        Region = new Region(path);
    }

    private int ScalePx(int value) => Math.Max(1, (int)Math.Round(value * DeviceDpi / 96.0));

    private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
    {
        int d = Math.Max(2, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Color LevelColor(string level, bool left) => level switch
    {
        "ok" => left ? Color.FromArgb(26, 112, 73) : Color.FromArgb(34, 54, 43),
        "warn" => left ? Color.FromArgb(154, 109, 24) : Color.FromArgb(66, 50, 28),
        "danger" => left ? Color.FromArgb(151, 47, 55) : Color.FromArgb(62, 34, 38),
        _ => left ? Color.FromArgb(76, 82, 96) : Color.FromArgb(35, 38, 46),
    };

    private void DragMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, 0);
    }

    static string Percent(double? n)=>n switch { null=>"—", >0 and <1=>"<1%", _=>$"{n:0}%" };
    static string Reset(DateTimeOffset? t)=>t?.ToOffset(TimeSpan.FromHours(8)).ToString("MM/dd HH:mm")??"—";
    internal static Row CodexRow(UsageInfo? usage,bool stale,string error){
        var first=usage?.DisplayPrimary;var second=usage?.DisplaySecondary;
        if(first?.Label=="W" || (first==null && second?.Label=="5H")) (first,second)=(second,first);
        string a=first?.Label.ToLowerInvariant()??"5h";
        string b=second==null || second.Label=="W"?"7d":second.Label.ToLowerInvariant();
        var state=stale?"数据已过期":usage==null?(error=="启动中"?"查询中":"查询失败"):"";
        var detail=state!=""?state:$"{a} {Reset(first?.ResetAt)}   {b} {Reset(second?.ResetAt)}";
        return new("Codex",a,Percent(first?.RemainingPercent),b,Percent(second?.RemainingPercent),state,"Codex   "+detail);
    }
    public void SetStatus(UsageInfo? usage,bool stale,string level,bool enabled,GeminiQuota? quota,string error,string codexError,bool showWeb=false,WebUsage? web=null,string webState="查询中"){
        currentLevel=level;
        codex=CodexRow(usage,stale,codexError);
        var state=quota==null?(error.Length>7?"查询失败":error):error==""?"":"数据已过期";
        var detail=state!=""?error:$"5h {Reset(quota?.ShortReset)}   7d {Reset(quota?.WeekReset)}";
        gemini=enabled?new Row("Gem AG","5h",Percent(quota?.Short),"7d",Percent(quota?.Week),state,"Gem AG   "+detail):null;
        third=enabled && quota?.Third is {} pool ? new Row(pool.Label,"5h",Percent(pool.Short),"7d",Percent(pool.Week),state,
            pool.Label+"   "+(state!=""?error:$"5h {Reset(pool.ShortReset)}   7d {Reset(pool.WeekReset)}")):null;
        webRow=!showWeb?null:new Row("Gem Web","5h",Percent(web?.Short),"7d",Percent(web?.Week),web==null?webState:"","Gemini Web   "+(web?.Detail??webState));
        var hint="重置时间（Web 按网页时间，其余为北京时间）\n"+codex.Tip+(gemini==null?"":"\n"+gemini.Tip)+(third==null?"":"\n"+third.Tip)+(webRow==null?"":"\n"+webRow.Tip);
        if(tip.GetToolTip(this)!=hint)tip.SetToolTip(this,hint);
        LayoutStatus(keepBottomRight:true);
    }
    private void LayoutStatus(bool keepBottomRight){
        var anchor=new Point(Right,Bottom);
        var size=new Size(ScalePx(CardWidth),ScalePx(2*Pad+RowHeight*Rows));
        if(ClientSize!=size){
            ClientSize=size;
            if(keepBottomRight)Location=new Point(anchor.X-Width,anchor.Y-Height);
        }
        Invalidate();
    }
}

internal sealed class SettingsForm : Form
{
    private readonly TextBox refresh = new(), proxy = new(), auth = new(), timeout = new(), threshold = new(), cooldown = new();
    readonly Label[] lines=new Label[8];
    private readonly CheckBox floating = new() { Text="显示悬浮窗" }, autostart = new() { Text="开机自启动" }, notify = new() { Text="低额度通知" };
    private readonly AppConfig cfg;
    readonly TabPage general=new("常规"), accounts=new("账号与监测"), details=new("额度详情");
    readonly Button agSwitch=new(),agLogin=new(),webSwitch=new(),webLogin=new();
    public void SyncFloating(bool visible)=>floating.Checked=visible;
    public void SyncAccounts(AppConfig c,bool busy,bool reading){
        if(IsDisposed)return;
        agSwitch.Text=busy?"查看进度":c.GeminiEnabled?"关闭监测":"开启监测";
        agLogin.Visible=c.GeminiEnabled&&!busy;
        webSwitch.Text=c.WebEnabled?"关闭监测":"开启监测";
        webLogin.Visible=c.WebEnabled; webLogin.Enabled=!reading;
        webLogin.Text=reading?"处理中…":"重新登录";
    }
    public SettingsForm(AppConfig c, Action<AppConfig> save, Action login,Func<Task> toggleAG,Func<Task> setupAG,Func<Task> toggleWeb,Func<Task> loginWeb)
    {
        cfg = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(c)) ?? new AppConfig();
        Text=$"设置 · Codex Usage Tray v{GitHubUpdater.CurrentVersion}";
        StartPosition=FormStartPosition.CenterScreen;
        AutoScaleMode=AutoScaleMode.Dpi;
        Font=new Font("Microsoft YaHei UI",9);
        ClientSize=new Size(640,420);
        var tabs=new TabControl{Dock=DockStyle.Fill,Padding=new Point(14,6)};
        tabs.TabPages.AddRange(new[]{general,accounts,details});Controls.Add(tabs);
        TableLayoutPanel Grid(TabPage page, params float[] widths){
            page.UseVisualStyleBackColor=true;
            page.AutoScroll=true;
            var grid=new TableLayoutPanel {Dock=DockStyle.Top,AutoSize=true,
                AutoSizeMode=AutoSizeMode.GrowAndShrink,ColumnCount=widths.Length,Padding=new Padding(12)};
            foreach(var width in widths)grid.ColumnStyles.Add(new ColumnStyle(
                width==0?SizeType.AutoSize:SizeType.Percent,width));
            page.Controls.Add(grid);
            return grid;
        }
        Label Caption(string text)=>new(){Text=text,AutoSize=true,UseMnemonic=false,
            Anchor=AnchorStyles.Left,Margin=new Padding(6,7,6,7)};
        var accountGrid=Grid(accounts,100,0,0);
        void Service(int row,string name,Button primary,string text,Func<Task> action,
                     Button? secondary=null,string alt="",Func<Task>? other=null){
            void Place(Button button,int col,string title,Func<Task> handler){
                button.Anchor=AnchorStyles.Right;button.AutoSize=true;button.MinimumSize=new Size(110,32);
                button.Padding=new Padding(8,3,8,3);button.Margin=new Padding(5,10,5,10);
                button.Text=title;button.UseVisualStyleBackColor=true;
                button.Click+=async (_,_)=>await handler();accountGrid.Controls.Add(button,col,row);
            }
            accountGrid.Controls.Add(Caption(name),0,row);
            if(secondary!=null && other!=null)Place(secondary,1,alt,other);
            Place(primary,2,text,action);
        }
        Service(0,"Codex",new Button(),"登录 Codex",()=>{login();return Task.CompletedTask;});
        Service(1,"Antigravity  ·  含 Claude/GPT",agSwitch,"",toggleAG,agLogin,"重新设置",setupAG);
        Service(2,"Gemini Web",webSwitch,"",toggleWeb,webLogin,"重新登录",loginWeb);
        void Note(int row,string text){
            var label=Caption(text);accountGrid.Controls.Add(label,0,row);accountGrid.SetColumnSpan(label,3);
        }
        Note(3,"监测开关立即生效。更改代理后，请先在「常规」中保存。");
        Note(4,"首次开启 Gemini Web 时，登录后请关闭专用 Chrome 窗口。");
        SyncAccounts(c,false,false);
        var fields=Grid(general,0,100);
        void Field(int row,string name,TextBox box,string value){
            fields.Controls.Add(Caption(name),0,row);
            box.Text=value;box.Anchor=AnchorStyles.Left|AnchorStyles.Right;box.Margin=new Padding(6,6,6,6);
            fields.Controls.Add(box,1,row);
        }
        Field(0,"刷新间隔（秒）",refresh,cfg.RefreshSeconds.ToString());
        Field(1,"代理",proxy,cfg.ProxyUrl);
        Field(2,"auth.json",auth,cfg.AuthPath);
        Field(3,"超时（ms）",timeout,cfg.TimeoutMs.ToString());
        var options=new FlowLayoutPanel{AutoSize=true,Dock=DockStyle.Top};
        floating.Checked=cfg.ShowFloatingWindow;autostart.Checked=cfg.AutoStart;notify.Checked=cfg.NotificationsEnabled;
        foreach(var option in new[]{floating,autostart,notify}){
            option.AutoSize=true;option.Margin=new Padding(3,6,18,6);options.Controls.Add(option);
        }
        fields.Controls.Add(options,0,4);fields.SetColumnSpan(options,2);
        Field(5,"通知阈值（%）",threshold,cfg.NotifyThresholdPercent.ToString());
        Field(6,"通知冷却（分钟）",cooldown,cfg.NotifyCooldownMinutes.ToString());
        Button btn=new(){Text="保存并刷新",AutoSize=true,Padding=new Padding(12,4,12,4),Margin=new Padding(6,10,6,6)};
        btn.Click += (_,_) => {
            if (!int.TryParse(refresh.Text, out var refreshSeconds) || refreshSeconds is < 10 or > 3600
                || !int.TryParse(timeout.Text, out var timeoutMs) || timeoutMs is < 3000 or > 120000
                || !int.TryParse(threshold.Text, out var thresholdPercent) || thresholdPercent is < 1 or > 99
                || !int.TryParse(cooldown.Text, out var cooldownMinutes) || cooldownMinutes is < 1 or > 10080)
            {
                MessageBox.Show("请检查数字范围：刷新 10-3600 秒、超时 3000-120000 ms、阈值 1-99%、冷却 1-10080 分钟。", "设置无效");
                return;
            }
            cfg.RefreshSeconds=refreshSeconds; cfg.ProxyUrl=proxy.Text; cfg.AuthPath=auth.Text; cfg.TimeoutMs=timeoutMs; cfg.ShowFloatingWindow=floating.Checked; cfg.AutoStart=autostart.Checked; cfg.NotificationsEnabled=notify.Checked; cfg.NotifyThresholdPercent=thresholdPercent; cfg.NotifyCooldownMinutes=cooldownMinutes; save(cfg);
        };
        fields.Controls.Add(btn,0,7);fields.SetColumnSpan(btn,2);
        var status=Grid(details,100);
        for(int i=0;i<lines.Length;i++){
            var line=lines[i]=Caption("");
            line.Anchor=AnchorStyles.Left|AnchorStyles.Right;
            line.Margin=i%2==0?new Padding(6,6,6,2):new Padding(6,2,6,12);
            if(i%2==0)line.Font=new Font(Font,FontStyle.Bold);else line.ForeColor=SystemColors.GrayText;
            status.Controls.Add(line,0,i);
        }
        void FitWindow(){
            var area=Screen.FromControl(this).WorkingArea;
            int unit=Math.Max(Font.Height,LogicalToDeviceUnits(16));
            MinimumSize=new Size(Math.Min(area.Width,unit*26),Math.Min(area.Height,unit*15));
            Size=SizeFromClientSize(new Size(unit*33,unit*23));
            Size=new Size(Math.Min(Width,area.Width),Math.Min(Height,area.Height));
            CenterToScreen();
        }
        Load+=(_,_)=>FitWindow();
        FontChanged+=(_,_)=>{
            for(int i=0;i<lines.Length;i+=2)lines[i].Font=new Font(Font,FontStyle.Bold);
            FitWindow();
        };
    }
    public void SetStatus(params (string Title,string Detail)[] groups){
        if(IsDisposed)return;
        var panel=lines[0].Parent!;
        panel.SuspendLayout();
        int i=0;
        foreach(var row in groups){
            if(string.IsNullOrWhiteSpace(row.Title))continue;
            lines[i++].Text=row.Title;
            lines[i++].Text=row.Detail;
        }
        while(i<lines.Length)lines[i++].Text="";
        foreach(var line in lines)line.Visible=line.Text.Length>0;
        panel.ResumeLayout(true);
    }
}