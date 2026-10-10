using System;
using System.IO;
using System.Linq;
using System.Text;

namespace FundingRateMonitor.Services;

/// <summary>
/// 读取「随包数据文件」—— <c>chain_labels.json</c> / <c>chain_overrides.json</c> / <c>alert.wav</c>。
///
/// 规则：**优先用程序目录里的同名文件**（以后想换就换，不用重新编译），
/// **没有就退回 exe 内嵌的资源** —— 所以把程序发给别人时，只给一个 exe 也能跑。
/// </summary>
public static class AppResources
{
    /// <summary>打开数据流：先找磁盘文件，再退回内嵌资源；都没有返回 null。</summary>
    public static Stream? Open(string fileName)
    {
        try
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);
            if (File.Exists(path)) return File.OpenRead(path);
        }
        catch { }
        return OpenEmbedded(fileName);
    }

    /// <summary>读成 UTF-8 文本；磁盘和内嵌都没有时返回 null。</summary>
    public static string? ReadText(string fileName)
    {
        try
        {
            using var s = Open(fileName);
            if (s == null) return null;
            using var r = new StreamReader(s, Encoding.UTF8);
            return r.ReadToEnd();
        }
        catch { return null; }
    }

    /// <summary>程序目录里是否有这个文件（界面用它区分「用的是外置文件还是内嵌的」）。</summary>
    public static bool ExistsOnDisk(string fileName)
    {
        try { return File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName)); }
        catch { return false; }
    }

    /// <summary>程序目录里这个文件的最后修改时间；没有则返回 null。</summary>
    public static DateTime? DiskWriteTime(string fileName)
    {
        try
        {
            var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, fileName);
            return File.Exists(path) ? File.GetLastWriteTime(path) : null;
        }
        catch { return null; }
    }

    private static Stream? OpenEmbedded(string fileName)
    {
        try
        {
            var asm = typeof(AppResources).Assembly;
            // 资源名形如 FundingRateMonitor.chain_labels.json —— 按后缀匹配，避免前缀猜错
            var name = asm.GetManifestResourceNames()
                          .FirstOrDefault(n => n.EndsWith("." + fileName, StringComparison.OrdinalIgnoreCase));
            return name == null ? null : asm.GetManifestResourceStream(name);
        }
        catch { return null; }
    }
}
