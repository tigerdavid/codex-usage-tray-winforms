using System.Diagnostics;
using System.Text.RegularExpressions;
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

    private const string Releases = "https://github.com/" + Repository + "/releases/";
    internal record Release(string Tag, string Notes, string? Digest)
    {
        public Uri Asset => new(Releases + "download/" + Tag + "/" + AssetName);
    }

    private static string StableTag(string? tag)
    {
        if (tag == null || !Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") || !Version.TryParse(tag[1..], out _))
            throw new InvalidDataException("无法识别 GitHub 正式版标签");
        return tag;
    }

    internal static async Task<Release> FindRelease(HttpClient client, Version current)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseApi);
            request.Headers.Add("Accept", "application/vnd.github+json");
            using var response = await client.SendAsync(request, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = json.RootElement;
            var tag = StableTag(root.GetProperty("tag_name").GetString());
            if (ParseVersion(tag) <= current) return new(tag, "", null);
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != AssetName) continue;
                var result = new Release(tag, root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                    asset.TryGetProperty("digest", out var digest) ? digest.GetString() : null);
                if (asset.GetProperty("browser_download_url").GetString() != result.Asset.AbsoluteUri)
                    throw new InvalidDataException("更新包地址与正式版不匹配");
                if (!string.IsNullOrWhiteSpace(result.Digest)) return result;
                return result with { Digest = await WebDigest(client, tag) };
            }
            throw new InvalidDataException($"{tag} 缺少 {AssetName}");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException)
        {
            // GitHub's website has a separate availability/rate limit from the REST API.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var page = await client.GetAsync(ReleasePage, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            page.EnsureSuccessStatusCode();
            var url = page.RequestMessage?.RequestUri?.AbsoluteUri ?? "";
            const string prefix = Releases + "tag/";
            if (!url.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidDataException("GitHub 未返回本仓库的正式版页面");
            var tag = StableTag(url[prefix.Length..]);
            return new(tag, "版本信息来自 GitHub 正式发布页。", ParseVersion(tag) > current ? await WebDigest(client, tag) : null);
        }
    }

    private static async Task<string> WebDigest(HttpClient client, string tag)
    {
        var url = Releases + "expanded_assets/" + tag;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await client.GetAsync(url, limit.Token);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.AbsoluteUri != url) throw new InvalidDataException("更新包列表地址异常");
        var html = await response.Content.ReadAsStringAsync(limit.Token);
        var digests = Regex.Matches(html, @"<clipboard-copy\b[^>]*>", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1))
            .Where(m => m.Value.Contains($"aria-label=\"Copy to clipboard digest for {AssetName}\"", StringComparison.Ordinal))
            .Select(m => Regex.Match(m.Value, "\\svalue=\"(sha256:[a-fA-F0-9]{64})\"").Groups[1].Value).ToArray();
        if (digests.Length != 1 || digests[0].Length == 0) throw new InvalidDataException("无法确认官方更新包 SHA-256，已停止更新");
        return digests[0];
    }

    public static async Task<bool> CheckAndPrepareAsync(string proxyUrl, IWin32Window? owner)
    {
        using var client = CreateClient(proxyUrl);
        var currentVersion = ParseVersion(CurrentVersion);
        var release = await FindRelease(client, currentVersion);
        var tag = release.Tag;
        var latestVersion = ParseVersion(tag);
        if (latestVersion <= currentVersion)
        {
            MessageBox.Show(owner, $"当前版本 v{CurrentVersion} 已是最新版本。", "GitHub 更新", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }

        var assetUri = release.Asset;
        var expectedDigest = release.Digest;
        var notes = release.Notes;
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
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(90) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"codex-usage-tray-winforms/{CurrentVersion}");
        return client;
    }

    private static Version ParseVersion(string value)
    {
        var normalized = value.Trim().TrimStart('v', 'V').Split('-', 2)[0];
        if (!Version.TryParse(normalized, out var version))
            throw new InvalidDataException($"无法解析版本号：{value}");
        return version;
    }

    internal static void VerifyDigest(string path, string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) throw new InvalidDataException("缺少更新包校验值");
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