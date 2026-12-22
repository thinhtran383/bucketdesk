using System.ComponentModel;
using System.Text.Json;

namespace BucketDesk.Core;

/// <summary>Một quy tắc tự thêm header/metadata/storage class khi upload, áp theo mẫu tên file.</summary>
public sealed class UploadRule
{
    public bool Enabled { get; set; } = true;
    /// <summary>Mẫu, ví dụ "*.jpg;*.png" hoặc "assets/**". Rỗng = mọi file.</summary>
    public string Mask { get; set; } = "*";
    /// <summary>Bucket áp dụng (rỗng = mọi bucket).</summary>
    public string Bucket { get; set; } = "";
    /// <summary>Header, ví dụ "Cache-Control" hay "x-amz-meta-owner". Biến: {filename} {ext} {date} {datetime} {size} {key}.</summary>
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string StorageClass { get; set; } = "";
    /// <summary>"", "AES256", "aws:kms", "aws:kms:dsse".</summary>
    public string ServerSideEncryption { get; set; } = "";
    public string KmsKeyId { get; set; } = "";
    /// <summary>Canned ACL, ví dụ "public-read". Rỗng = mặc định của bucket.</summary>
    public string CannedAcl { get; set; } = "";
    public Dictionary<string, string> Tags { get; set; } = new();
    /// <summary>Nén gzip phía máy trước khi upload.</summary>
    public bool Compress { get; set; }
    /// <summary>Mã hoá AES-256 phía máy bằng mật khẩu đang dùng trước khi upload.</summary>
    public bool Encrypt { get; set; }

    public bool Applies(string bucket, string relativeName)
    {
        if (!Enabled) return false;
        if (!string.IsNullOrWhiteSpace(Bucket) && !string.Equals(Bucket.Trim(), bucket, StringComparison.OrdinalIgnoreCase)) return false;
        return string.IsNullOrWhiteSpace(Mask) || Mask.Trim() == "*" || new WildcardFilter(Mask).IsMatch(relativeName);
    }

    private static string BaseName(string path) => path[(path.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];

    public static string Expand(string value, string fileName, string key, long size, DateTime now) =>
        value.Replace("{filename}", BaseName(fileName))
             .Replace("{ext}", Path.GetExtension(BaseName(fileName)).TrimStart('.'))
             .Replace("{date}", now.ToString("yyyy-MM-dd"))
             .Replace("{datetime}", now.ToString("yyyy-MM-ddTHH:mm:ss"))
             .Replace("{size}", size.ToString())
             .Replace("{key}", key);
}

/// <summary>Kết quả gộp các quy tắc cho một file.</summary>
public sealed class UploadOptions
{
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string StorageClass { get; set; } = "";
    public string ServerSideEncryption { get; set; } = "";
    public string KmsKeyId { get; set; } = "";
    public string CannedAcl { get; set; } = "";
    public Dictionary<string, string> Tags { get; } = new();
    public bool Compress { get; set; }
    public bool Encrypt { get; set; }

    public static UploadOptions Resolve(IEnumerable<UploadRule> rules, string bucket, string relativeName, string localFile, string key, long size)
    {
        var o = new UploadOptions();
        var now = DateTime.Now;
        foreach (var r in rules.Where(r => r.Applies(bucket, relativeName)))
        {
            foreach (var (k, v) in r.Headers) o.Headers[k] = UploadRule.Expand(v, localFile, key, size, now);
            foreach (var (k, v) in r.Tags) o.Tags[k] = UploadRule.Expand(v, localFile, key, size, now);
            if (!string.IsNullOrEmpty(r.StorageClass)) o.StorageClass = r.StorageClass;
            if (!string.IsNullOrEmpty(r.ServerSideEncryption)) { o.ServerSideEncryption = r.ServerSideEncryption; o.KmsKeyId = r.KmsKeyId; }
            if (!string.IsNullOrEmpty(r.CannedAcl)) o.CannedAcl = r.CannedAcl;
            if (r.Compress) o.Compress = true;
            if (r.Encrypt) o.Encrypt = true;
        }
        return o;
    }
}

public sealed class AppSettings
{
    [Category("Truyền file"), DisplayName("Số lượt truyền song song"), Description("Số file upload/download cùng lúc.")]
    public int MaxConcurrentTransfers { get; set; } = 4;
    [Category("Truyền file"), DisplayName("Số part song song mỗi file"), Description("Với file lớn (multipart), số part gửi cùng lúc.")]
    public int PartsPerFile { get; set; } = 4;
    [Category("Truyền file"), DisplayName("Kích thước part (MB)"), Description("Tối thiểu 5 MB. Tự tăng nếu file quá lớn (S3 giới hạn 10.000 part).")]
    public int PartSizeMB { get; set; } = 16;
    [Category("Truyền file"), DisplayName("Ngưỡng dùng multipart (MB)"), Description("File lớn hơn ngưỡng này được chia part, có thể tạm dừng / tiếp tục.")]
    public int MultipartThresholdMB { get; set; } = 32;
    /// <summary>Giới hạn băng thông KB/s, 0 = không giới hạn.</summary>
    [Category("Truyền file"), DisplayName("Giới hạn băng thông (KB/s)"), Description("0 = không giới hạn. Áp chung cho mọi lượt truyền.")]
    public int BandwidthLimitKBps { get; set; }
    [Category("Truyền file"), DisplayName("Số lần thử lại"), Description("Khi lỗi mạng tạm thời.")]
    public int RetryCount { get; set; } = 3;
    [Category("Truyền file"), DisplayName("Kiểm tra toàn vẹn (MD5)"), Description("Gửi Content-MD5 khi upload và so MD5/ETag sau khi download.")]
    public bool VerifyIntegrity { get; set; } = true;
    /// <summary>Giữ ngày sửa đổi của file (lưu vào x-amz-meta-bd-mtime khi upload, đặt lại khi download).</summary>
    [Category("Truyền file"), DisplayName("Giữ ngày sửa đổi file"), Description("Lưu thời gian sửa file vào metadata bd-mtime khi upload và đặt lại khi download.")]
    public bool PreserveModifiedTime { get; set; } = true;
    [Category("Nén và mã hoá phía máy"), DisplayName("Mức nén"), Description("Fastest: nhanh nhất; Optimal: cân bằng; SmallestSize: nhỏ nhất, chậm nhất.")]
    public CompressionPreset CompressionLevel { get; set; } = CompressionPreset.Optimal;
    [Category("Nén và mã hoá phía máy"), DisplayName("Tự giải nén / giải mã khi tải về"), Description("Tắt thì file tải về giữ nguyên dạng đã nén / mã hoá.")]
    public bool AutoDecodeOnDownload { get; set; } = true;
    [Category("Giao diện"), DisplayName("Hạn URL mặc định (giờ)")]
    public int DefaultUrlExpiryHours { get; set; } = 24;
    [Category("Giao diện"), DisplayName("Hỏi trước khi xoá")]
    public bool ConfirmDelete { get; set; } = true;
    [Browsable(false)]
    public bool ShowFolderSizes { get; set; }
    [Browsable(false)]
    public string LastDownloadFolder { get; set; } = "";
    [Browsable(false)]
    public string LastAccountId { get; set; } = "";
    [Browsable(false)]
    public List<UploadRule> UploadRules { get; set; } = new();
    [Browsable(false)]
    public List<SyncJobDefinition> SyncJobs { get; set; } = new();

    public static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), AccountStore.JsonOptions) ?? new();
        }
        catch { /* file hỏng: dùng mặc định */ }
        return new AppSettings();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, AccountStore.JsonOptions));
        File.Move(tmp, path, true);
    }
}

public static class AppPaths
{
    public static string Root { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BucketDesk");
    public static string Accounts => Path.Combine(Root, "accounts.json");
    public static string Settings => Path.Combine(Root, "settings.json");
    public static string ResumeDir => Path.Combine(Root, "resume");
    public static string LogDir => Path.Combine(Root, "logs");
    public static string Keys => Path.Combine(Root, "keys.json");
    public static string StagingDir => Path.Combine(Path.GetTempPath(), "BucketDesk-staging");
}
