using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BucketDesk.Core;

public static class KeyPath
{
    /// <summary>"a/b/c.txt" -> "c.txt"; "a/b/" -> "b".</summary>
    public static string Name(string key)
    {
        var k = key.EndsWith('/') ? key[..^1] : key;
        var i = k.LastIndexOf('/');
        return i < 0 ? k : k[(i + 1)..];
    }

    /// <summary>Thư mục cha có dấu "/" ở cuối, hoặc "" ở gốc.</summary>
    public static string Parent(string key)
    {
        var k = key.EndsWith('/') ? key[..^1] : key;
        var i = k.LastIndexOf('/');
        return i < 0 ? "" : k[..(i + 1)];
    }

    public static string AsFolder(string prefix) =>
        string.IsNullOrEmpty(prefix) || prefix.EndsWith('/') ? prefix : prefix + "/";

    public static string Combine(string prefix, string relative)
    {
        relative = relative.Replace('\\', '/').TrimStart('/');
        return AsFolder(prefix) + relative;
    }

    /// <summary>"bucket/a/b" -> ("bucket", "a/b"). Chấp nhận cả s3://bucket/a.</summary>
    public static (string Bucket, string Key) SplitUri(string path)
    {
        path = path.Trim();
        if (path.StartsWith("s3://", StringComparison.OrdinalIgnoreCase)) path = path[5..];
        path = path.TrimStart('/');
        var i = path.IndexOf('/');
        return i < 0 ? (path, "") : (path[..i], path[(i + 1)..]);
    }

    /// <summary>Đổi đường dẫn tương đối của key thành tên file hợp lệ trên Windows.</summary>
    public static string ToLocalRelative(string relKey)
    {
        var parts = relKey.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var invalid = new HashSet<char>(@"<>:""|?*".ToCharArray().Concat(Enumerable.Range(0, 32).Select(i => (char)i)));
        for (var i = 0; i < parts.Length; i++)
        {
            var sb = new StringBuilder(parts[i].Length);
            foreach (var c in parts[i]) sb.Append(invalid.Contains(c) ? '_' : c);
            var p = sb.ToString().TrimEnd('.', ' ');
            if (p.Length == 0 || p == "..") p = "_";
            parts[i] = p;
        }
        return string.Join(Path.DirectorySeparatorChar, parts);
    }
}

public static class Bytes
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string Format(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        double v = bytes; var u = 0;
        while (v >= 1024 && u < Units.Length - 1) { v /= 1024; u++; }
        return v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00", CultureInfo.InvariantCulture) + " " + Units[u];
    }

    public static string Speed(double bytesPerSec) => Format((long)bytesPerSec) + "/s";

    public static string Md5Hex(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();

    public static async Task<string> Md5OfFileAsync(string path, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        return Md5Hex(await MD5.HashDataAsync(fs, ct));
    }

    /// <summary>ETag S3 có phải MD5 thật của nội dung (không phải multipart)?</summary>
    public static bool IsPlainMd5ETag(string? etag)
    {
        var e = etag?.Trim('"') ?? "";
        return e.Length == 32 && e.All(Uri.IsHexDigit);
    }

    public static string CleanETag(string? etag) => etag?.Trim('"') ?? "";
}

/// <summary>Bộ lọc kiểu "*.jpg; *.png" và loại trừ "-*.tmp" (hoặc danh sách exclude riêng).</summary>
public sealed class WildcardFilter
{
    private readonly List<(Regex Re, bool HasSlash)> _include = new();
    private readonly List<(Regex Re, bool HasSlash)> _exclude = new();

    public WildcardFilter(string? include = null, string? exclude = null)
    {
        foreach (var p in SplitPatterns(include))
        {
            if (p.StartsWith('-')) _exclude.Add(Make(p[1..]));
            else _include.Add(Make(p));
        }
        foreach (var p in SplitPatterns(exclude)) _exclude.Add(Make(p.TrimStart('-')));
    }

    private static (Regex, bool) Make(string pattern) => (ToRegex(pattern), pattern.Contains('/'));

    public bool IsEmpty => _include.Count == 0 && _exclude.Count == 0;

    private static IEnumerable<string> SplitPatterns(string? s) =>
        (s ?? "").Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static Regex ToRegex(string pattern)
    {
        // "**" khớp qua nhiều cấp thư mục, "*" và "?" khớp trong một cấp... nhưng nếu mẫu không có "/" thì so với tên file.
        var sb = new StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*') { sb.Append(".*"); i++; }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    private static bool Matches((Regex Re, bool HasSlash) r, string relPath)
    {
        relPath = relPath.Replace('\\', '/');
        if (r.Re.IsMatch(relPath)) return true;
        // Mẫu không có "/" thì áp cho tên file.
        return !r.HasSlash && r.Re.IsMatch(KeyPath.Name(relPath));
    }

    public bool IsMatch(string relPath)
    {
        if (_exclude.Any(r => Matches(r, relPath))) return false;
        return _include.Count == 0 || _include.Any(r => Matches(r, relPath));
    }
}

public static class ContentTypes
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain", [".log"] = "text/plain", [".md"] = "text/markdown", [".csv"] = "text/csv",
        [".htm"] = "text/html", [".html"] = "text/html", [".css"] = "text/css", [".js"] = "text/javascript",
        [".mjs"] = "text/javascript", [".json"] = "application/json", [".xml"] = "application/xml",
        [".yaml"] = "application/yaml", [".yml"] = "application/yaml", [".map"] = "application/json",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".webp"] = "image/webp", [".svg"] = "image/svg+xml", [".ico"] = "image/x-icon", [".bmp"] = "image/bmp",
        [".avif"] = "image/avif", [".tif"] = "image/tiff", [".tiff"] = "image/tiff",
        [".mp4"] = "video/mp4", [".webm"] = "video/webm", [".mov"] = "video/quicktime", [".mkv"] = "video/x-matroska",
        [".m3u8"] = "application/vnd.apple.mpegurl", [".ts"] = "video/mp2t",
        [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav", [".ogg"] = "audio/ogg", [".m4a"] = "audio/mp4", [".flac"] = "audio/flac",
        [".pdf"] = "application/pdf", [".zip"] = "application/zip", [".gz"] = "application/gzip",
        [".tar"] = "application/x-tar", [".7z"] = "application/x-7z-compressed", [".rar"] = "application/vnd.rar",
        [".doc"] = "application/msword", [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel", [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint", [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".woff"] = "font/woff", [".woff2"] = "font/woff2", [".ttf"] = "font/ttf", [".otf"] = "font/otf",
        [".wasm"] = "application/wasm", [".apk"] = "application/vnd.android.package-archive", [".exe"] = "application/octet-stream",
    };

    public static string Guess(string fileName) =>
        Map.TryGetValue(Path.GetExtension(fileName), out var t) ? t : "application/octet-stream";

    public static bool IsText(string? contentType, string key)
    {
        var ext = Path.GetExtension(key).ToLowerInvariant();
        if (ext is ".txt" or ".log" or ".md" or ".csv" or ".json" or ".xml" or ".yaml" or ".yml" or ".html" or ".htm"
            or ".css" or ".js" or ".ts" or ".cs" or ".py" or ".sh" or ".ps1" or ".ini" or ".conf" or ".config" or ".sql" or ".env" or ".tsv")
            return true;
        return contentType != null && (contentType.StartsWith("text/") || contentType.Contains("json") || contentType.Contains("xml"));
    }

    public static bool IsImage(string key) =>
        Path.GetExtension(key).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".ico" or ".tif" or ".tiff";
}
