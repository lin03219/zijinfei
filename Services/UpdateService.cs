using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace FundingRateMonitor.Services;

/// <summary>GitHub Release 信息</summary>
public class ReleaseInfo
{
    public string TagName { get; set; } = "";
    public string Name { get; set; } = "";
    public string Body { get; set; } = "";
    public List<ReleaseAsset> Assets { get; set; } = new();
}

/// <summary>GitHub Release 附件</summary>
public class ReleaseAsset
{
    public string Name { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public long Size { get; set; }
}
/// <summary>在线更新服务：检测 GitHub 最新版 → 下载 exe → 替换重启</summary>
public class UpdateService
{
    private readonly string _repo;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static Version? CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version;

    public UpdateService(string repo)
    {
        _repo = repo;
    }

    /// <summary>查询 GitHub Releases 最新版本</summary>
    public async Task<ReleaseInfo?> CheckLatestAsync()
    {
        if (string.IsNullOrWhiteSpace(_repo)) return null;
        var url = string.Format("https://api.github.com/repos/{0}/releases/latest", _repo);
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("User-Agent", "FundingRateMonitor-Updater");
        req.Headers.Add("Accept", "application/vnd.github+json");
        using var resp = await _http.SendAsync(req);
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        return new ReleaseInfo
        {
            TagName = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "",
            Name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
            Body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
            Assets = root.TryGetProperty("assets", out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Select(x => new ReleaseAsset
                {
                    Name = x.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "",
                    DownloadUrl = x.TryGetProperty("browser_download_url", out var du) ? du.GetString() ?? "" : "",
                    Size = x.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var s) ? s : 0,
                }).ToList()
                : new List<ReleaseAsset>(),
        };
    }


    /// <summary>解析 tag（如 v2.0.1）为版本号</summary>
    public static Version? ParseTagVersion(string tag)
    {
        var v = tag.TrimStart("vV".ToCharArray());
        return Version.TryParse(v, out var ver) ? ver : null;
    }

    /// <summary>下载文件到目标路径</summary>
    public async Task DownloadAsync(string url, string destPath, IProgress<double>? progress = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("User-Agent", "FundingRateMonitor-Updater");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync();
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long read = 0;
        int n;
        while ((n = await src.ReadAsync(buffer)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, n));
            read += n;
            if (total > 0) progress?.Report((double)read / total);
        }
    }


    /// <summary>替换旧 exe 并重启：生成 update.bat，退出当前进程后 bat 完成替换</summary>
    public void ApplyUpdate(string newExePath)
    {
        var baseDir = AppDomain.CurrentDomain.BaseDirectory;
        var exePath = Path.Combine(baseDir, "FundingRateMonitor.exe");
        var batPath = Path.Combine(baseDir, "update.bat");
        var script = string.Join(Environment.NewLine,
            "@echo off",
            "timeout /t 3 /nobreak >nul",
            string.Format("move /y \"{0}\" \"{1}\"", newExePath, exePath),
            string.Format("start \"\" \"{0}\"", exePath),
            "del \"%~f0\"");
        File.WriteAllText(batPath, script);
        Process.Start(new ProcessStartInfo
        {
            FileName = batPath,
            UseShellExecute = true,
            WorkingDirectory = baseDir,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
        Environment.Exit(0);
    }
}

