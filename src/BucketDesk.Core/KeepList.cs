using System.Globalization;
using System.Text;
using Amazon.S3.Model;

namespace BucketDesk.Core;

/// <summary>
/// Dọn bucket theo "danh sách giữ lại": object có key trong danh sách thì giữ, còn lại liệt kê ra để xem,
/// xuất CSV và chỉ xoá khi người dùng xác nhận.
/// </summary>
public static class KeepList
{
    /// <summary>
    /// Đọc danh sách key: mỗi dòng một key. Chấp nhận CSV (lấy cột đầu, bỏ dòng tiêu đề "key"),
    /// s3://bucket/key, URL https (lấy phần đường dẫn), dòng trống và dòng bắt đầu bằng # bị bỏ qua.
    /// </summary>
    public static HashSet<string> Parse(string text, string? bucket = null)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var r = new StringReader(text);
        string? line;
        var first = true;
        while ((line = r.ReadLine()) != null)
        {
            var t = line.Trim().TrimStart('\uFEFF');
            if (t.Length == 0 || t.StartsWith('#')) continue;
            t = FirstCsvColumn(t).Trim();
            if (first)
            {
                first = false;
                if (t.Equals("key", StringComparison.OrdinalIgnoreCase) || t.Equals("Key", StringComparison.Ordinal) || t.Equals("path", StringComparison.OrdinalIgnoreCase)) continue;
            }
            var k = Normalize(t, bucket);
            if (k.Length > 0) set.Add(k);
        }
        return set;
    }

    private static string FirstCsvColumn(string line)
    {
        if (line.StartsWith('"'))
        {
            var sb = new StringBuilder();
            for (var i = 1; i < line.Length; i++)
            {
                if (line[i] == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else break;
                }
                else sb.Append(line[i]);
            }
            return sb.ToString();
        }
        // Chỉ tách theo dấu phẩy / tab khi giống CSV (tên file có thể chứa dấu phẩy nên ưu tiên tab).
        var tab = line.IndexOf('\t');
        if (tab >= 0) return line[..tab];
        var comma = line.IndexOf(',');
        return comma >= 0 && LooksLikeCsvTail(line[(comma + 1)..]) ? line[..comma] : line;
    }

    private static bool LooksLikeCsvTail(string tail)
    {
        // "key,1234,2024-01-01..." -> cột sau là số / ngày => là CSV.
        var next = tail.Split(',')[0].Trim().Trim('"');
        return next.Length == 0 || long.TryParse(next, NumberStyles.Any, CultureInfo.InvariantCulture, out _) ||
               DateTime.TryParse(next, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    public static string Normalize(string raw, string? bucket)
    {
        var t = raw.Trim();
        if (t.StartsWith("s3://", StringComparison.OrdinalIgnoreCase))
        {
            var (b, k) = KeyPath.SplitUri(t);
            return bucket == null || b == bucket ? k : "";
        }
        if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || t.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(t, UriKind.Absolute, out var u)) return "";
            var path = Uri.UnescapeDataString(u.AbsolutePath.TrimStart('/'));
            // Kiểu path-style: /bucket/key
            if (bucket != null && path.StartsWith(bucket + "/") && !u.Host.StartsWith(bucket + ".", StringComparison.OrdinalIgnoreCase))
                path = path[(bucket.Length + 1)..];
            return path;
        }
        return t.Replace('\\', '/').TrimStart('/');
    }

    public sealed class Plan
    {
        public string Bucket { get; init; } = "";
        public string Prefix { get; init; } = "";
        public long Scanned { get; set; }
        public long KeepCount { get; set; }
        public long KeepBytes { get; set; }
        public List<S3Entry> ToDelete { get; } = new();
        public long DeleteBytes { get; set; }
        /// <summary>Key có trong danh sách nhưng không thấy trên bucket.</summary>
        public List<string> Missing { get; } = new();
        public long FolderMarkersSkipped { get; set; }
    }

    /// <summary>
    /// So danh sách với bucket. Key trong danh sách có thể là key đầy đủ hoặc tương đối so với prefix.
    /// Marker thư mục ("abc/") không bị đưa vào danh sách xoá.
    /// </summary>
    public static async Task<Plan> PlanAsync(S3Service s, string bucket, string prefix, HashSet<string> keep,
        IProgress<long>? scanned = null, CancellationToken ct = default)
    {
        prefix = KeyPath.AsFolder(prefix.TrimStart('/'));
        var plan = new Plan { Bucket = bucket, Prefix = prefix };
        var found = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var page in s.ListAsync(bucket, prefix, true, ct))
        {
            foreach (var e in page)
            {
                plan.Scanned++;
                if (e.IsFolder || (e.Key.EndsWith('/') && e.Size == 0)) { plan.FolderMarkersSkipped++; continue; }
                var rel = e.Key[prefix.Length..];
                if (keep.Contains(e.Key)) { found.Add(e.Key); plan.KeepCount++; plan.KeepBytes += e.Size; }
                else if (prefix.Length > 0 && keep.Contains(rel)) { found.Add(rel); plan.KeepCount++; plan.KeepBytes += e.Size; }
                else { plan.ToDelete.Add(e); plan.DeleteBytes += e.Size; }
            }
            scanned?.Report(plan.Scanned);
        }
        foreach (var k in keep)
            if (!found.Contains(k)) plan.Missing.Add(k);
        plan.Missing.Sort(StringComparer.Ordinal);
        return plan;
    }

    public static string ToCsv(IEnumerable<S3Entry> entries)
    {
        var sb = new StringBuilder("key,size,last_modified,storage_class\n");
        foreach (var e in entries)
            sb.Append(Csv(e.Key)).Append(',').Append(e.Size).Append(',')
              .Append(e.LastModified?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ") ?? "").Append(',').Append(e.StorageClass).Append('\n');
        return sb.ToString();
    }

    private static string Csv(string v) => v.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;

    /// <summary>
    /// Xoá các object trong kế hoạch. Với bucket bật versioning, nếu <paramref name="allVersions"/> thì xoá luôn mọi phiên bản
    /// (cách duy nhất để thật sự giảm dung lượng); nếu không, S3 chỉ đặt delete marker.
    /// </summary>
    public static async Task<int> DeleteAsync(S3Service s, Plan plan, bool allVersions, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var keys = plan.ToDelete.Select(e => e.Key).ToList();
        if (!allVersions)
            return await s.DeleteKeysAsync(plan.Bucket, keys.Select(k => new KeyVersion { Key = k }), progress, ct);

        var set = new HashSet<string>(keys, StringComparer.Ordinal);
        var total = 0;
        var batch = new List<KeyVersion>();
        await foreach (var page in s.ListVersionsAsync(plan.Bucket, plan.Prefix, ct))
        {
            batch.AddRange(page.Where(v => set.Contains(v.Key)).Select(v => new KeyVersion { Key = v.Key, VersionId = v.VersionId == "null" ? null : v.VersionId }));
            if (batch.Count >= 1000)
            {
                total += await s.DeleteKeysAsync(plan.Bucket, batch, null, ct);
                batch.Clear();
                progress?.Report($"Đã xoá {total:N0} phiên bản");
            }
        }
        if (batch.Count > 0) total += await s.DeleteKeysAsync(plan.Bucket, batch, null, ct);
        progress?.Report($"Đã xoá {total:N0} phiên bản của {set.Count:N0} object");
        return total;
    }
}
