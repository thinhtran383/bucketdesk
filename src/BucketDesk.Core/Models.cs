namespace BucketDesk.Core;

public sealed class BucketItem
{
    public string Name { get; init; } = "";
    public DateTime? Created { get; init; }
    public string Region { get; set; } = "";
    public bool External { get; init; }
    public override string ToString() => Name;
}

public sealed class S3Entry
{
    public string Key { get; init; } = "";
    public bool IsFolder { get; init; }
    public long Size { get; init; }
    public DateTime? LastModified { get; init; }
    public string ETag { get; init; } = "";
    public string StorageClass { get; init; } = "";
    public string Owner { get; init; } = "";
    /// <summary>File đã xoá (phiên bản mới nhất là delete marker) - chỉ hiện khi bật "Hiện file đã xoá".</summary>
    public bool IsDeleted { get; init; }
    public string Name => KeyPath.Name(Key);
}

public sealed class VersionEntry
{
    public string Key { get; init; } = "";
    public string VersionId { get; init; } = "";
    public bool IsLatest { get; init; }
    public bool IsDeleteMarker { get; init; }
    public long Size { get; init; }
    public DateTime? LastModified { get; init; }
    public string ETag { get; init; } = "";
    public string StorageClass { get; init; } = "";
}

public enum GranteeKind { CanonicalUser, Group, Email }

public sealed class AclGrant
{
    public GranteeKind Kind { get; set; }
    /// <summary>Canonical ID, URI nhóm hoặc email tuỳ Kind.</summary>
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>FULL_CONTROL, READ, WRITE, READ_ACP, WRITE_ACP.</summary>
    public string Permission { get; set; } = "READ";

    public const string AllUsers = "http://acs.amazonaws.com/groups/global/AllUsers";
    public const string AuthenticatedUsers = "http://acs.amazonaws.com/groups/global/AuthenticatedUsers";
    public const string LogDelivery = "http://acs.amazonaws.com/groups/s3/LogDelivery";

    public string Describe() => Kind switch
    {
        GranteeKind.Group when Id == AllUsers => "Mọi người (công khai)",
        GranteeKind.Group when Id == AuthenticatedUsers => "Mọi tài khoản AWS đã đăng nhập",
        GranteeKind.Group when Id == LogDelivery => "S3 Log Delivery",
        GranteeKind.Email => Id,
        _ => string.IsNullOrEmpty(DisplayName) ? Id : $"{DisplayName} ({Id})",
    };
}

public sealed class AclInfo
{
    public string OwnerId { get; set; } = "";
    public string OwnerName { get; set; } = "";
    public List<AclGrant> Grants { get; set; } = new();
}

public sealed class ObjectDetails
{
    public string Bucket { get; init; } = "";
    public string Key { get; init; } = "";
    public string? VersionId { get; init; }
    public long Size { get; init; }
    public DateTime? LastModified { get; init; }
    public string ETag { get; init; } = "";
    public string StorageClass { get; init; } = "";
    public string ServerSideEncryption { get; init; } = "";
    public string KmsKeyId { get; init; } = "";
    public string Restore { get; init; } = "";
    public string ObjectLockMode { get; init; } = "";
    public DateTime? ObjectLockRetainUntil { get; init; }
    public string LegalHold { get; init; } = "";
    public int? PartsCount { get; init; }
    /// <summary>Header HTTP chuẩn có thể sửa: Content-Type, Cache-Control, Content-Disposition, Content-Encoding, Content-Language, Expires, x-amz-website-redirect-location.</summary>
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Metadata người dùng (không có tiền tố x-amz-meta-).</summary>
    public Dictionary<string, string> Metadata { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class FolderStats
{
    public long Files { get; set; }
    public long Folders { get; set; }
    public long Bytes { get; set; }
}

public sealed class BucketSummary
{
    public string Region { get; set; } = "";
    public string Versioning { get; set; } = "";
    public string Encryption { get; set; } = "";
    public string ObjectLock { get; set; } = "";
    public string RequestPayer { get; set; } = "";
    public string Accelerate { get; set; } = "";
}
