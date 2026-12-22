using System.Text.Json;
using System.Text.Json.Serialization;

namespace BucketDesk.Core;

public enum AccountKind
{
    /// <summary>Amazon S3 với access key / secret key.</summary>
    AmazonS3,
    /// <summary>Dịch vụ tương thích S3 (MinIO, Wasabi, R2, B2, Spaces...).</summary>
    S3Compatible,
    /// <summary>Dùng một profile trong ~/.aws/credentials hoặc ~/.aws/config.</summary>
    AwsProfile,
    /// <summary>Truy cập ẩn danh bucket công khai.</summary>
    Anonymous,
}

public sealed class Account
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public AccountKind Kind { get; set; } = AccountKind.AmazonS3;
    public string Provider { get; set; } = "Amazon S3";
    /// <summary>Endpoint cho dịch vụ tương thích, ví dụ https://s3.wasabisys.com. Rỗng với Amazon.</summary>
    public string Endpoint { get; set; } = "";
    public string Region { get; set; } = "us-east-1";
    public string AccessKeyId { get; set; } = "";
    public string ProfileName { get; set; } = "";
    public bool ForcePathStyle { get; set; }
    public bool UseAccelerate { get; set; }
    public bool UseDualstack { get; set; }
    /// <summary>Chỉ tính checksum khi bắt buộc (cần với nhiều dịch vụ tương thích S3 cũ).</summary>
    public bool ChecksumOnlyWhenRequired { get; set; } = true;
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; }
    public string ProxyUser { get; set; } = "";
    public bool IgnoreTlsErrors { get; set; }
    /// <summary>Bucket không thuộc tài khoản nhưng được chia sẻ cho bạn (hoặc bucket công khai).</summary>
    public List<string> ExternalBuckets { get; set; } = new();
    /// <summary>Storage class tuỳ chỉnh cho dịch vụ tương thích.</summary>
    public List<string> CustomStorageClasses { get; set; } = new();

    // Bí mật: không bao giờ ghi ra JSON ở dạng thường.
    [JsonIgnore] public string SecretKey { get; set; } = "";
    [JsonIgnore] public string SessionToken { get; set; } = "";
    [JsonIgnore] public string ProxyPassword { get; set; } = "";

    /// <summary>Bí mật đã mã hoá (DPAPI trên Windows), base64.</summary>
    public string? ProtectedSecrets { get; set; }

    public override string ToString() => Name;

    public Account Clone()
    {
        var json = JsonSerializer.Serialize(this, AccountStore.JsonOptions);
        var a = JsonSerializer.Deserialize<Account>(json, AccountStore.JsonOptions)!;
        a.SecretKey = SecretKey; a.SessionToken = SessionToken; a.ProxyPassword = ProxyPassword;
        return a;
    }
}

public sealed record ProviderPreset(string Name, string EndpointTemplate, string DefaultRegion, bool PathStyle, string Hint)
{
    public static readonly ProviderPreset[] All =
    {
        new("Amazon S3", "", "us-east-1", false, "Để trống endpoint."),
        new("Amazon S3 (China)", "https://s3.{region}.amazonaws.com.cn", "cn-north-1", false, ""),
        new("Cloudflare R2", "https://<account-id>.r2.cloudflarestorage.com", "auto", true, "Thay <account-id> bằng Account ID của Cloudflare."),
        new("Backblaze B2", "https://s3.{region}.backblazeb2.com", "us-west-004", false, "Region lấy từ endpoint của bucket, ví dụ us-west-004."),
        new("Wasabi", "https://s3.{region}.wasabisys.com", "us-east-1", false, ""),
        new("DigitalOcean Spaces", "https://{region}.digitaloceanspaces.com", "sgp1", false, ""),
        new("MinIO", "http://localhost:9000", "us-east-1", true, ""),
        new("Google Cloud Storage (HMAC)", "https://storage.googleapis.com", "auto", true, "Dùng HMAC key của GCS."),
        new("Akamai / Linode", "https://{region}.linodeobjects.com", "ap-south-1", false, ""),
        new("Scaleway", "https://s3.{region}.scw.cloud", "fr-par", false, ""),
        new("IDrive e2", "https://<endpoint>", "us-east-1", true, ""),
        new("Oracle Cloud", "https://<namespace>.compat.objectstorage.{region}.oraclecloud.com", "ap-singapore-1", true, ""),
        new("Viettel / VNPT / FPT / khác", "https://", "us-east-1", true, "Nhập endpoint nhà cung cấp đưa."),
    };

    public string BuildEndpoint(string region) => EndpointTemplate.Replace("{region}", region);
}

/// <summary>Mã hoá / giải mã bí mật. Trên Windows dùng DPAPI (CurrentUser).</summary>
public interface ISecretProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

public sealed class AccountStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly ISecretProtector _protector;

    public List<Account> Accounts { get; private set; } = new();

    public AccountStore(string path, ISecretProtector protector)
    {
        _path = path;
        _protector = protector;
    }

    public string FilePath => _path;

    private sealed class Secrets
    {
        public string S { get; set; } = "";
        public string T { get; set; } = "";
        public string P { get; set; } = "";
    }

    public void Load()
    {
        Accounts = new();
        if (!File.Exists(_path)) return;
        var list = JsonSerializer.Deserialize<List<Account>>(File.ReadAllText(_path), JsonOptions) ?? new();
        foreach (var a in list)
        {
            if (!string.IsNullOrEmpty(a.ProtectedSecrets))
            {
                try
                {
                    var raw = _protector.Unprotect(Convert.FromBase64String(a.ProtectedSecrets));
                    var s = JsonSerializer.Deserialize<Secrets>(raw) ?? new Secrets();
                    a.SecretKey = s.S; a.SessionToken = s.T; a.ProxyPassword = s.P;
                }
                catch
                {
                    // Không giải mã được (file chép từ máy/người dùng khác): để trống, người dùng nhập lại.
                }
            }
            Accounts.Add(a);
        }
    }

    public void Save()
    {
        foreach (var a in Accounts)
        {
            var s = new Secrets { S = a.SecretKey, T = a.SessionToken, P = a.ProxyPassword };
            var raw = JsonSerializer.SerializeToUtf8Bytes(s);
            a.ProtectedSecrets = Convert.ToBase64String(_protector.Protect(raw));
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Accounts, JsonOptions));
        File.Move(tmp, _path, true);
    }

    public Account? Find(string nameOrId) =>
        Accounts.FirstOrDefault(a => a.Id == nameOrId) ??
        Accounts.FirstOrDefault(a => string.Equals(a.Name, nameOrId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Đọc tên profile trong ~/.aws/credentials và ~/.aws/config.</summary>
public static class AwsProfiles
{
    public static List<string> ListProfileNames(string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (file, isConfig) in new[] { (Path.Combine(home, ".aws", "credentials"), false), (Path.Combine(home, ".aws", "config"), true) })
        {
            if (!File.Exists(file)) continue;
            foreach (var line in File.ReadAllLines(file))
            {
                var t = line.Trim();
                if (!t.StartsWith('[') || !t.EndsWith(']')) continue;
                var n = t[1..^1].Trim();
                if (isConfig)
                {
                    if (n.StartsWith("profile ")) n = n["profile ".Length..].Trim();
                    else if (n != "default") continue; // sso-session, services...
                }
                names.Add(n);
            }
        }
        return names.ToList();
    }
}
