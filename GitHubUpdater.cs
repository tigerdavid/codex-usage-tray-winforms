using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Forms;

namespace CodexUsageTray;

internal static class GitHubUpdater
{
    private const string Repository = "tigerdavid/codex-usage-tray-winforms";
    private const string ReleaseApi = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const string ReleasePage = "https://github.com/" + Repository + "/releases/latest";
    private const string AssetName = "CodexUsageTray-WinForms-light.zip";
    private const long MaxDownloadBytes = 50 * 1024 * 1024;

    public static string CurrentVersion =>
        (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0)).ToString(3);

    public static async Task<bool> CheckAndPrepareAsync(string proxyUrl, IWin32Window? owner)
    {
        using var client = CreateClient(proxyUrl);
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseApi);
        request.Headers.Add("Accept", "application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.Add("User-Agent", $"codex-usage-tray-winforms/{CurrentVersion}");

        using var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync();
            if (response.StatusCode == HttpStatusCode.Forbidden &&
                (errorBody.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
                 response.ReasonPhrase?.Contains("rate limit", StringComparison.OrdinalIgnoreCase) == true))
            {
                var rateLimitAnswer = MessageBox.Show(
                    owner,
                    "GitHub API 临时限流，程序无法自动检查更新。\r\n\r\n可以稍后重试，或现在打开 GitHub Release 页面手动下载最新版。\r\n\r\n是否打开下载页面？",
                    "GitHub 更新",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (rateLimitAnswer == DialogResult.Yes)
                    Process.Start(new ProcessStartInfo(ReleasePage) { UseShellExecute = true });
                return false;
            }
            response.EnsureSuccessStatusCode();
        }
        await using var responseStream = await response.Content.ReadAsStreamAsync();
        using var release = await JsonDocument.ParseAsync(responseStream);

        var root = release.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? throw new InvalidDataException("GitHub Release 缺少版本号");
        var latestVersion = ParseVersion(tag);
        var currentVersion = ParseVersion(CurrentVersion);
        if (latestVersion <= currentVersion)
        {
            MessageBox.Show(owner, $"当前版本 v{CurrentVersion} 已是最新版本。", "GitHub 更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        JsonElement? selectedAsset = null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (string.Equals(name, AssetName, StringComparison.Ordinal))
            {
                selectedAsset = asset;
                break;
            }
            if (selectedAsset is null &&
                name.StartsWith("CodexUsageTray-WinForms", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                selectedAsset = asset;
            }
        }
        if (selectedAsset is null) throw new InvalidDataException($"Release {tag} 中找不到 CodexUsageTray-WinForms 更新包");
        var downloadUrl = selectedAsset.Value.GetProperty("browser_download_url").GetString();
        string? expectedDigest = null;
        if (selectedAsset.Value.TryGetProperty("digest", out var digestElement)) expectedDigest = digestElement.GetString();
        if (downloadUrl is null) throw new InvalidDataException($"Release {tag} 的更新包缺少下载地址");
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var assetUri)
            || assetUri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(assetUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("GitHub 返回了不受信任的下载地址");

        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        if (notes.Length > 800) notes = notes[..800] + "…";
        var answer = MessageBox.Show(
            owner,
            $"发现新版本 {tag}（当前 v{CurrentVersion}）。\r\n\r\n{notes}\r\n\r\n是否下载并安装？程序会自动重启，并保留旧 EXE 备份。",
            "GitHub 更新",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return false;

        var workDir = Path.Combine(Path.GetTempPath(), $"CodexUsageTray-update-{tag.TrimStart('v', 'V')}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var zipPath = Path.Combine(workDir, AssetName);
        using (var assetResponse = await client.GetAsync(assetUri, HttpCompletionOption.ResponseHeadersRead))
        {
            assetResponse.EnsureSuccessStatusCode();
            if (assetResponse.Content.Headers.ContentLength is > MaxDownloadBytes)
                throw new InvalidDataException("更新包超过 50 MB，已拒绝下载");
            await using var input = await assetResponse.Content.ReadAsStreamAsync();
            await using var output = File.Create(zipPath);
            await input.CopyToAsync(output);
        }
        if (new FileInfo(zipPath).Length is <= 0 or > MaxDownloadBytes)
            throw new InvalidDataException("更新包大小无效");
        VerifyDigest(zipPath, expectedDigest);

        var extractDir = Path.Combine(workDir, "extracted");
        Directory.CreateDirectory(extractDir);
        ExtractZipSafely(zipPath, extractDir);
        var newExe = Directory.EnumerateFiles(extractDir, "CodexUsageTray.exe", SearchOption.AllDirectories).SingleOrDefault()
            ?? throw new InvalidDataException("更新包中找不到 CodexUsageTray.exe");
        if (new FileInfo(newExe).Length < 50_000)
            throw new InvalidDataException("更新程序文件异常小，已拒绝安装");

        var currentExe = Environment.ProcessPath ?? Application.ExecutablePath;
        if (!string.Equals(Path.GetFileName(currentExe), "CodexUsageTray.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前不是从发布版 CodexUsageTray.exe 启动，不能执行自更新");
        PrepareReplacementScript(newExe, currentExe, tag);
        return true;
    }

    private static HttpClient CreateClient(string proxyUrl)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true };
        if (!string.IsNullOrWhiteSpace(proxyUrl)) handler.Proxy = new WebProxy(proxyUrl);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
    }

    private static Version ParseVersion(string value)
    {
        var normalized = value.Trim().TrimStart('v', 'V').Split('-', 2)[0];
        if (!Version.TryParse(normalized, out var version))
            throw new InvalidDataException($"无法解析版本号：{value}");
        return version;
    }

    private static void VerifyDigest(string path, string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return;
        var parts = digest.Split(':', 2);
        if (parts.Length != 2 || !string.Equals(parts[0], "sha256", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Release 使用了不支持的校验格式");
        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(actual, parts[1], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包 SHA-256 校验失败");
    }

    private static void ExtractZipSafely(string zipPath, string destination)
    {
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            var outputPath = Path.GetFullPath(Path.Combine(destination, entry.FullName));
            if (!outputPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("更新包包含非法路径");
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(outputPath);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            entry.ExtractToFile(outputPath, true);
        }
    }

    private static void PrepareReplacementScript(string sourceExe, string targetExe, string tag)
    {
        var appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CodexUsageTrayWinForms");
        Directory.CreateDirectory(appDataDir);
        var safeTag = string.Concat(tag.Where(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_'));
        var scriptPath = Path.Combine(appDataDir, $"apply-update-{safeTag}.ps1");
        var backupPath = targetExe + $".bak-v{CurrentVersion}-{DateTime.Now:yyyyMMdd-HHmmss}";
        var logPath = Path.Combine(appDataDir, "update-error.log");
        var script = """
param(
  [int]$ProcessId,
  [string]$Source,
  [string]$Target,
  [string]$Backup,
  [string]$Log
)
$ErrorActionPreference = 'Stop'
try {
  Wait-Process -Id $ProcessId -Timeout 30 -ErrorAction SilentlyContinue
  $staged = "$Target.new"
  Copy-Item -LiteralPath $Source -Destination $staged -Force
  if (Test-Path -LiteralPath $Target) {
    Copy-Item -LiteralPath $Target -Destination $Backup -Force
  }
  Move-Item -LiteralPath $staged -Destination $Target -Force
  Start-Process -FilePath $Target
} catch {
  $_ | Out-String | Set-Content -LiteralPath $Log -Encoding UTF8
  if ((Test-Path -LiteralPath $Backup) -and -not (Test-Path -LiteralPath $Target)) {
    Copy-Item -LiteralPath $Backup -Destination $Target -Force
  }
}
""";
        File.WriteAllText(scriptPath, script);

        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(scriptPath);
        start.ArgumentList.Add("-ProcessId");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        start.ArgumentList.Add("-Source");
        start.ArgumentList.Add(sourceExe);
        start.ArgumentList.Add("-Target");
        start.ArgumentList.Add(targetExe);
        start.ArgumentList.Add("-Backup");
        start.ArgumentList.Add(backupPath);
        start.ArgumentList.Add("-Log");
        start.ArgumentList.Add(logPath);
        Process.Start(start);
    }
}
