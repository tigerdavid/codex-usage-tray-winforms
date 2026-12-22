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
    static string? GeminiReport;
    static string GeminiError = "查询中";
    static DateTimeOffset? GeminiSuccess;
    static bool GeminiBusy, LoggingIn;
    static DateTimeOffset GeminiNext;
    static Form? SetupWindow;
    static int Generation;
    static string GeminiLine => !Config.GeminiEnabled ? "" : Gemini == null ? "Gemini   " + GeminiError : Gemini.Summary + (GeminiError == "" ? "" : " · 已过期");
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

    private static void BuildMenu()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem(LastUsage?.Summary() ?? $"状态: {LastError}") { Enabled = false });
        if (Config.GeminiEnabled) {
            menu.Items.Add(new ToolStripMenuItem(GeminiLine) { Enabled=false });
            if (GeminiDetail.Length > 0) menu.Items.Add(new ToolStripMenuItem(GeminiDetail) { Enabled=false });
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("立即刷新", null, async (_, _) => await RefreshUsage());
        menu.Items.Add("设置...", null, (_, _) => ShowSettings());
        menu.Items.Add(Config.ShowFloatingWindow ? "隐藏悬浮窗" : "显示悬浮窗", null, (_, _) => { Config.ShowFloatingWindow = !Config.ShowFloatingWindow; SaveConfig(); if (Config.ShowFloatingWindow) ShowFloating(); else { Floating?.Close(); Floating=null; } BuildMenu(); });
        menu.Items.Add(LoggingIn ? "查看 Gemini 设置进度" : "一键设置 Gemini", null, async (_,_) => await SetupGemini());
        var personal=new ToolStripMenuItem("个人订阅模式"){Checked=Config.PersonalQuota,Enabled=!LoggingIn};
        personal.Click+=async (_,_)=>{
            if(LoggingIn)return;
            if(!Config.PersonalQuota && MessageBox.Show("仅适用于允许个人登录的电脑。托盘会隔离 LLM 网关变量，发现用户网关配置时使用独立目录，保留网络代理及系统管理策略。继续并检查 Google 登录？","个人订阅模式",MessageBoxButtons.YesNo)!=DialogResult.Yes)return;
            Config.PersonalQuota=!Config.PersonalQuota;
            try{SaveConfig();}catch{Config.PersonalQuota=!Config.PersonalQuota;MessageBox.Show("无法保存设置");return;}
            Generation++; Gemini=null; GeminiReport=null; GeminiError="查询中"; Agy.Configure(Config.PersonalQuota);
            UpdateUi();
            if(Config.PersonalQuota)await SetupGemini();else await RefreshGemini();
        };
        menu.Items.Add(personal);
        if(Config.GeminiEnabled) menu.Items.Add("关闭 Gemini 监测", null, (_,_) => {
            Config.GeminiEnabled=false; Generation++; GeminiReport=null; Gemini=null; GeminiError="未启用";
            SaveConfig(); UpdateUi();
        }).Enabled=!LoggingIn;
        menu.Items.Add("Gemini 诊断详情", null, (_,_) => {
            var text = "Codex Usage Tray v" + GitHubUpdater.CurrentVersion + "\r\n" +
                (!Config.GeminiEnabled ? "Gemini 监测已关闭" : GeminiReport ?? (GeminiError == "" ? "最近一次查询成功" : GeminiError));
            if (MessageBox.Show(text + "\r\n\r\n复制上述诊断信息？", "Gemini 诊断详情", MessageBoxButtons.YesNo) == DialogResult.Yes) {
                try { Clipboard.SetText(text); } catch { MessageBox.Show("剪贴板不可用，请重试。"); }
            }
        });
        menu.Items.Add("打开 Codex 登录", null, (_, _) => StartCodexLogin());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(IsCheckingForUpdates ? "正在检查 GitHub 更新..." : $"检查 GitHub 更新（当前 v{GitHubUpdater.CurrentVersion}）", null, async (_, _) => await CheckForUpdates())
            .Enabled = !IsCheckingForUpdates;
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => { Tray.Visible = false; Application.Exit(); });
        var oldMenu = Tray.ContextMenuStrip;
        Tray.ContextMenuStrip = menu;
        oldMenu?.Dispose();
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
        Settings = new SettingsForm(Config, SaveSettingsFromDialog, StartCodexLogin);
        Settings.FormClosed += (_, _) => Settings = null;
        Settings.Show(); UpdateUi();
    }
    private static void SaveSettingsFromDialog(AppConfig cfg)
    {
        cfg.PersonalQuota=Config.PersonalQuota;
        cfg.LastGeminiNotifyAt=Config.LastGeminiNotifyAt; cfg.GeminiEnabled=Config.GeminiEnabled;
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
        Agy.Configure(Config.PersonalQuota);
        LoggingIn=true; Generation++; GeminiReport=null;
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var win=new Form{Text="Gemini · 自动设置",StartPosition=FormStartPosition.CenterScreen,
            FormBorderStyle=FormBorderStyle.FixedDialog,MaximizeBox=false,MinimizeBox=false,ClientSize=new Size(450,158)};
        SetupWindow=win;
        var label=new Label{Text="正在检查组件…",Left=20,Top=18,Width=410,Height=30};
        var bar=new ProgressBar{Left=20,Top=52,Width=410,Height=12,Style=ProgressBarStyle.Marquee};
        var cancel=new Button{Text="取消",Left=339,Top=111,Width=90,Height=32};
        cancel.Click+=(_,_)=>win.Close();
        win.Controls.AddRange(new Control[]{label,bar,cancel,new Label{Text="缺少时自动安装 Google 官方组件（约 325 MB）。\r\n不修改系统 PATH，无需导入 JSON。",Left=20,Top=82,Width=315,Height=65}});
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
            await Task.Run(()=>Agy.Setup(Config.ProxyUrl,progress,deadline.Token));
            deadline.Token.ThrowIfCancellationRequested();
            Config.GeminiEnabled=true; SaveConfig(); Gemini=null; GeminiError="查询中"; ready=true;
        }catch(Exception ex){
            var msg=ex switch {GoogleError g=>g.Report,OperationCanceledException=>"已取消或超时",HttpRequestException=>"下载失败，请在设置中检查代理和 GitHub 连接。",UnauthorizedAccessException=>"无法写入本地组件目录。",IOException=>"请检查磁盘空间和组件文件占用。",_=>"组件启动失败，请重试。"};
            GeminiReport=msg;
            if(!win.IsDisposed)MessageBox.Show(win,msg,"Gemini 设置");
        }finally{SetupWindow=null;LoggingIn=false;if(!win.IsDisposed)win.Close();UpdateUi();}
        if(ready){
            await RefreshGemini();
            if(Config.GeminiEnabled)MessageBox.Show(GeminiReport ?? Gemini?.Summary ?? GeminiError,"Gemini · 首次查询");
        }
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
            GeminiReport=null; Gemini = reading; GeminiSuccess = DateTimeOffset.Now; GeminiError = "";
            if (Config.NotificationsEnabled && reading.Low(Config.NotifyThresholdPercent) &&
                (DateTime.Now-Config.LastGeminiNotifyAt).TotalMinutes >= Config.NotifyCooldownMinutes) {
                Config.LastGeminiNotifyAt=DateTime.Now;
                try { SaveConfig(); Tray.ShowBalloonTip(4000,"Gemini 额度偏低",reading.Summary,ToolTipIcon.Warning); } catch { }
            }
        } catch (Exception e) {
            if (generation == Generation) GeminiReport=(e as GoogleError)?.Report;
            if (generation == Generation) GeminiError = e switch {
                OperationCanceledException => "查询超时", GoogleError g => g.Message,
                InvalidDataException or JsonException or KeyNotFoundException => "未返回有效额度",
                _ => "检查网络或右键登录" };
        } finally {
            GeminiBusy = false;
            if (generation != Generation) _ = RefreshGemini(); else {GeminiReport ??= GeminiError.Length>0 ? GeminiError : null; UpdateUi();}
        }
    }

    private static async Task RefreshUsage(bool scheduled=false)
    {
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
        if (Config.GeminiEnabled && GeminiError == "" && Gemini?.Low(Config.NotifyThresholdPercent) == true && level == "ok") level = "warn";
        Floating?.SetStatus(summary, detail, level, GeminiLine, GeminiDetail);
        Settings?.SetStatus($"{GeminiLine}\r\n{GeminiDetail}\r\n{summary}\r\n{detail}");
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
            throw new Exception("Codex 登录已过期，请在托盘菜单点击“打开 Codex 登录”");
        if (!res.IsSuccessStatusCode) throw new Exception($"HTTP {(int)res.StatusCode}: {res.ReasonPhrase}");
        // Persist the raw response for diagnostics so the exact (and frequently
        // changing) rate_limit shape can be inspected locally without a re-login.
        SaveDebugDump(text);
        return UsageInfo.Parse(text);
    }

    private static void SaveDebugDump(string rawJson)
    {
        try
        {
            Directory.CreateDirectory(AppDir);
            File.WriteAllText(Path.Combine(AppDir, "debug-usage.json"), rawJson);
        }
        catch { /* best-effort diagnostics only */ }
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
    private const TextFormatFlags MeasureFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
    private readonly Label main = new() { AutoSize=false, ForeColor=Color.White, BackColor=Color.Transparent, Font=new Font("Segoe UI", 11.5f, FontStyle.Bold), Cursor=Cursors.SizeAll, UseMnemonic=false };
    private readonly Label sub = new() { AutoSize=false, ForeColor=Color.FromArgb(225,225,225), BackColor=Color.Transparent, Font=new Font("Segoe UI", 8.2f, FontStyle.Regular), Cursor=Cursors.SizeAll, UseMnemonic=false };
    readonly Label gem = new() { ForeColor=Color.White, BackColor=Color.Transparent, UseMnemonic=false };
    readonly Label hint = new() { ForeColor=Color.Gainsboro, BackColor=Color.Transparent, UseMnemonic=false };
    private string currentLevel = "unknown";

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
        Controls.Add(main); Controls.Add(sub);
        gem.Font=main.Font; hint.Font=sub.Font;
        foreach (var row in new[]{gem,hint}) { Controls.Add(row); row.MouseDown+=DragMouseDown; row.Cursor=Cursors.SizeAll; }
        ClientSize = new Size(ScalePx(238), ScalePx(58));
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Left = area.Right - Width - ScalePx(18);
        Top = area.Bottom - Height - ScalePx(18);
        MouseDown += DragMouseDown;
        main.MouseDown += DragMouseDown;
        sub.MouseDown += DragMouseDown;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        var paintRect = new Rectangle(0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        using var path = RoundedRect(paintRect, ScalePx(14));
        using var bg = new LinearGradientBrush(ClientRectangle, LevelColor(currentLevel, true), LevelColor(currentLevel, false), LinearGradientMode.Horizontal);
        e.Graphics.FillPath(bg, path);
        using var borderPen = new Pen(Color.FromArgb(70, Color.White), 1);
        e.Graphics.DrawPath(borderPen, path);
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
        using var path = RoundedRect(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height), ScalePx(14));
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

    public void SetStatus(string m, string s, string level, string quota, string reset)
    {
        currentLevel = level;
        gem.Text=quota; hint.Text=reset;
        main.Text = m.Truncate(32);
        sub.Text = s.Truncate(80);
        LayoutStatus(keepBottomRight: true);
    }

    private void LayoutStatus(bool keepBottomRight)
    {
        var oldRight = Right;
        var oldBottom = Bottom;
        var hasSub = !string.IsNullOrWhiteSpace(sub.Text);
        sub.Visible = hasSub;

        var padX = ScalePx(15);
        var padTop = ScalePx(7);
        var padBottom = ScalePx(8);
        var gap = hasSub ? ScalePx(6) : 0;
        var mainSize = TextRenderer.MeasureText(main.Text, main.Font, new Size(int.MaxValue, int.MaxValue), MeasureFlags);
        var subSize = hasSub ? TextRenderer.MeasureText(sub.Text, sub.Font, new Size(int.MaxValue, int.MaxValue), MeasureFlags) : Size.Empty;
        var minW = ScalePx(168);
        var maxW = Math.Max(minW, Screen.FromControl(this).WorkingArea.Width - ScalePx(36));
        var targetW = Math.Clamp(Math.Max(mainSize.Width, subSize.Width) + padX * 2 + ScalePx(4), minW, maxW);
        var targetH = Math.Max(ScalePx(hasSub ? 58 : 42), padTop + mainSize.Height + gap + (hasSub ? subSize.Height : 0) + padBottom);

        var firstH=targetH;
        foreach (var row in new[]{gem,hint}) {
            row.Visible=row.Text.Length!=0;
            if (row.Text.Length==0) continue;
            var sz=TextRenderer.MeasureText(row.Text,row.Font,new Size(int.MaxValue,int.MaxValue),MeasureFlags);
            targetW=Math.Clamp(Math.Max(targetW,sz.Width+padX*2+ScalePx(8)),minW,maxW);
            row.Top=targetH; row.Height=sz.Height+ScalePx(4); targetH+=row.Height;
        }
        if (gem.Text.Length>0) targetH+=padBottom;
        ClientSize = new Size(targetW, targetH);
        var contentW = Math.Max(1, targetW - padX * 2);
        foreach(var row in new[]{gem,hint}) { row.Left=padX; row.Width=contentW; }
        main.SetBounds(padX, hasSub ? padTop : Math.Max(padTop, (firstH - mainSize.Height) / 2), contentW, mainSize.Height + ScalePx(2));
        sub.SetBounds(padX, main.Bottom + gap, contentW, subSize.Height + ScalePx(2));

        if (keepBottomRight)
        {
            Left = oldRight - Width;
            Top = oldBottom - Height;
        }
        UpdateRoundedRegion();
        Invalidate();
    }
}

internal sealed class SettingsForm : Form
{
    private readonly TextBox refresh = new(), proxy = new(), auth = new(), endpoint = new(), timeout = new(), threshold = new(), cooldown = new(), status = new();
    private readonly CheckBox floating = new() { Text="显示悬浮窗" }, autostart = new() { Text="开机自启动" }, notify = new() { Text="低额度通知" };
    private readonly AppConfig cfg;
    public SettingsForm(AppConfig c, Action<AppConfig> save, Action login)
    {
        cfg = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(c)) ?? new AppConfig();
        Text="Codex Usage Tray 设置"; Width=560; Height=600;
        int y=15;
        Button loginBtn = new(){Text="Codex login", Left=15, Top=y, Width=110}; loginBtn.Click += (_,_)=>login(); Controls.Add(loginBtn); y+=42;
        Add("刷新间隔秒", refresh, ref y, cfg.RefreshSeconds.ToString()); Add("代理", proxy, ref y, cfg.ProxyUrl); Add("auth.json", auth, ref y, cfg.AuthPath); Add("endpoint", endpoint, ref y, cfg.Endpoint); Add("超时ms", timeout, ref y, cfg.TimeoutMs.ToString());
        floating.Left=15; floating.Top=y; floating.Checked=cfg.ShowFloatingWindow; Controls.Add(floating); autostart.Left=150; autostart.Top=y; autostart.Checked=cfg.AutoStart; Controls.Add(autostart); notify.Left=270; notify.Top=y; notify.Checked=cfg.NotificationsEnabled; Controls.Add(notify); y+=32;
        Add("通知阈值%", threshold, ref y, cfg.NotifyThresholdPercent.ToString()); Add("通知冷却分钟", cooldown, ref y, cfg.NotifyCooldownMinutes.ToString());
        Button btn=new(){Text="保存并刷新", Left=15, Top=y, Width=120};
        btn.Click += (_,_) => {
            if (!int.TryParse(refresh.Text, out var refreshSeconds) || refreshSeconds is < 10 or > 3600
                || !int.TryParse(timeout.Text, out var timeoutMs) || timeoutMs is < 3000 or > 120000
                || !int.TryParse(threshold.Text, out var thresholdPercent) || thresholdPercent is < 1 or > 99
                || !int.TryParse(cooldown.Text, out var cooldownMinutes) || cooldownMinutes is < 1 or > 10080)
            {
                MessageBox.Show("请检查数字范围：刷新 10-3600 秒、超时 3000-120000 ms、阈值 1-99%、冷却 1-10080 分钟。", "设置无效");
                return;
            }
            cfg.RefreshSeconds=refreshSeconds; cfg.ProxyUrl=proxy.Text; cfg.AuthPath=auth.Text; cfg.Endpoint=endpoint.Text; cfg.TimeoutMs=timeoutMs; cfg.ShowFloatingWindow=floating.Checked; cfg.AutoStart=autostart.Checked; cfg.NotificationsEnabled=notify.Checked; cfg.NotifyThresholdPercent=thresholdPercent; cfg.NotifyCooldownMinutes=cooldownMinutes; save(cfg);
        };
        Controls.Add(btn); y+=45;
        status.Left=15; status.Top=y; status.Width=500; status.Height=120; status.Multiline=true; status.ReadOnly=true; Controls.Add(status);
    }
    private void Add(string label, TextBox box, ref int y, string value) { Controls.Add(new Label{Text=label, Left=15, Top=y+4, Width=95}); box.Left=120; box.Top=y; box.Width=390; box.Text=value; Controls.Add(box); y+=32; }
    public void SetStatus(string s) { if (!IsDisposed) status.Text=s; }
}