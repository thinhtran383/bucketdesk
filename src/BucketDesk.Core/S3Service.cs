using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;

namespace BucketDesk.Core;

/// <summary>Các thao tác S3 cấp cao cho một tài khoản. Tự chọn đúng region cho từng bucket với Amazon S3.</summary>
public sealed class S3Service : IDisposable
{
    public const long MaxSingleCopy = 5L * 1024 * 1024 * 1024; // 5 GB
    public const long CopyPartSize = 512L * 1024 * 1024;

    public Account Account { get; }
    private readonly AmazonS3Client _default;
    private readonly ConcurrentDictionary<string, AmazonS3Client> _byRegion = new();
    private readonly ConcurrentDictionary<string, string> _bucketRegion = new();

    public S3Service(Account account)
    {
        Account = account;
        _default = S3ClientFactory.Create(account);
    }

    public bool IsAmazon => Account.Kind is AccountKind.AmazonS3 or AccountKind.AwsProfile ||
                            (Account.Kind == AccountKind.Anonymous && string.IsNullOrWhiteSpace(Account.Endpoint));

    public AmazonS3Client DefaultClient => _default;

    public async Task<AmazonS3Client> ClientForAsync(string bucket, CancellationToken ct = default)
    {
        if (!IsAmazon || string.IsNullOrEmpty(bucket)) return _default;
        var region = await GetBucketRegionAsync(bucket, ct);
        if (string.IsNullOrEmpty(region) || region == Account.Region) return _default;
        return _byRegion.GetOrAdd(region, r => S3ClientFactory.Create(Account, r));
    }

    public async Task<string> GetBucketRegionAsync(string bucket, CancellationToken ct = default)
    {
        if (_bucketRegion.TryGetValue(bucket, out var r)) return r;
        try
        {
            var resp = await _default.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = bucket }, ct);
            var loc = resp.Location?.Value ?? "";
            r = loc switch { "" => "us-east-1", "EU" => "eu-west-1", _ => loc };
        }
        catch (AmazonS3Exception)
        {
            // Không có quyền GetBucketLocation (bucket chia sẻ, ẩn danh): thử HEAD để đọc header x-amz-bucket-region.
            r = await TryHeadRegionAsync(bucket, ct) ?? (IsAmazon ? "" : Account.Region);
        }
        if (!string.IsNullOrEmpty(r)) _bucketRegion[bucket] = r;
        return r;
    }

    private static async Task<string?> TryHeadRegionAsync(string bucket, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var req = new HttpRequestMessage(HttpMethod.Head, $"https://{bucket}.s3.amazonaws.com/");
            using var resp = await http.SendAsync(req, ct);
            return resp.Headers.TryGetValues("x-amz-bucket-region", out var v) ? v.FirstOrDefault() : null;
        }
        catch { return null; }
    }

    public void RememberRegion(string bucket, string region)
    {
        if (!string.IsNullOrEmpty(region)) _bucketRegion[bucket] = region;
    }

    // ───────────────────────── Bucket ─────────────────────────

    public async Task<List<BucketItem>> ListBucketsAsync(CancellationToken ct = default)
    {
        var list = new List<BucketItem>();
        if (Account.Kind != AccountKind.Anonymous)
        {
            string? token = null;
            do
            {
                var resp = await _default.ListBucketsAsync(new ListBucketsRequest { ContinuationToken = token }, ct);
                foreach (var b in resp.Buckets ?? new List<S3Bucket>())
                {
                    var item = new BucketItem { Name = b.BucketName, Created = b.CreationDate, Region = b.BucketRegion ?? "" };
                    if (!string.IsNullOrEmpty(item.Region)) RememberRegion(item.Name, item.Region);
                    list.Add(item);
                }
                token = resp.ContinuationToken;
            } while (!string.IsNullOrEmpty(token));
        }
        foreach (var ext in Account.ExternalBuckets.Where(e => list.All(b => b.Name != e)))
            list.Add(new BucketItem { Name = ext, External = true });
        return list;
    }

    public async Task CreateBucketAsync(string name, string? region, bool objectLock, CancellationToken ct = default)
    {
        var req = new PutBucketRequest { BucketName = name, ObjectLockEnabledForBucket = objectLock ? true : null };
        var client = _default;
        if (IsAmazon && !string.IsNullOrEmpty(region))
        {
            req.BucketRegionName = region;
            client = region == Account.Region ? _default : _byRegion.GetOrAdd(region, r => S3ClientFactory.Create(Account, r));
        }
        await client.PutBucketAsync(req, ct);
        if (!string.IsNullOrEmpty(region)) RememberRegion(name, region);
    }

    /// <summary>Xoá bucket; nếu force thì xoá hết object và mọi phiên bản trước.</summary>
    public async Task DeleteBucketAsync(string name, bool force, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (force)
        {
            await DeleteAllVersionsAsync(name, "", progress, ct);
            await DeletePrefixAsync(name, "", progress, ct);
            await AbortAllMultipartAsync(name, "", ct);
        }
        var c = await ClientForAsync(name, ct);
        await c.DeleteBucketAsync(new DeleteBucketRequest { BucketName = name }, ct);
    }

    // ───────────────────────── Liệt kê ─────────────────────────

    /// <summary>Liệt kê theo trang. Không recursive: thư mục con xuất hiện như mục IsFolder.</summary>
    public async IAsyncEnumerable<List<S3Entry>> ListAsync(string bucket, string prefix, bool recursive,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var req = new ListObjectsV2Request
        {
            BucketName = bucket,
            Prefix = string.IsNullOrEmpty(prefix) ? null : prefix,
            Delimiter = recursive ? null : "/",
            MaxKeys = 1000,
        };
        do
        {
            var resp = await c.ListObjectsV2Async(req, ct);
            var page = new List<S3Entry>();
            foreach (var p in resp.CommonPrefixes ?? new List<string>())
                page.Add(new S3Entry { Key = p, IsFolder = true });
            foreach (var o in resp.S3Objects ?? new List<S3Object>())
            {
                // Bỏ object "thư mục" của chính prefix đang xem.
                if (o.Key == prefix) continue;
                var isFolderMarker = o.Key.EndsWith('/') && (o.Size ?? 0) == 0;
                if (isFolderMarker && !recursive) continue;
                page.Add(new S3Entry
                {
                    Key = o.Key, IsFolder = isFolderMarker, Size = o.Size ?? 0, LastModified = o.LastModified,
                    ETag = Bytes.CleanETag(o.ETag), StorageClass = o.StorageClass?.Value ?? "STANDARD",
                    Owner = o.Owner?.DisplayName ?? "",
                });
            }
            yield return page;
            req.ContinuationToken = resp.NextContinuationToken;
            if (resp.IsTruncated != true) break;
        } while (true);
    }

    public async Task<List<S3Entry>> ListAllAsync(string bucket, string prefix, bool recursive, CancellationToken ct = default)
    {
        var all = new List<S3Entry>();
        await foreach (var page in ListAsync(bucket, prefix, recursive, ct)) all.AddRange(page);
        return all;
    }

    public async Task<FolderStats> GetFolderStatsAsync(string bucket, string prefix, CancellationToken ct = default)
    {
        var s = new FolderStats();
        await foreach (var page in ListAsync(bucket, prefix, true, ct))
            foreach (var e in page)
            {
                if (e.IsFolder) s.Folders++;
                else { s.Files++; s.Bytes += e.Size; }
            }
        return s;
    }

    /// <summary>Tìm object theo mẫu tên (wildcard) trong prefix, đệ quy.</summary>
    public async IAsyncEnumerable<S3Entry> SearchAsync(string bucket, string prefix, string pattern,
        long? minSize = null, long? maxSize = null, DateTime? modifiedAfter = null, DateTime? modifiedBefore = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var p = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern.Trim();
        if (!p.Contains('*') && !p.Contains('?')) p = "*" + p + "*";
        var filter = new WildcardFilter(p);
        await foreach (var page in ListAsync(bucket, prefix, true, ct))
            foreach (var e in page)
            {
                if (e.IsFolder) continue;
                if (!filter.IsMatch(e.Name)) continue;
                if (minSize.HasValue && e.Size < minSize) continue;
                if (maxSize.HasValue && e.Size > maxSize) continue;
                if (modifiedAfter.HasValue && e.LastModified < modifiedAfter) continue;
                if (modifiedBefore.HasValue && e.LastModified > modifiedBefore) continue;
                yield return e;
            }
    }

    /// <summary>File đã bị xoá ngay trong prefix (bucket có versioning): phiên bản mới nhất là delete marker.</summary>
    public async Task<List<S3Entry>> ListDeletedAsync(string bucket, string prefix, CancellationToken ct = default)
    {
        var list = new List<S3Entry>();
        var c = await ClientForAsync(bucket, ct);
        var req = new ListVersionsRequest { BucketName = bucket, Prefix = string.IsNullOrEmpty(prefix) ? null : prefix, Delimiter = "/", MaxKeys = 1000 };
        var latestByKey = new Dictionary<string, S3ObjectVersion>();
        var lastReal = new Dictionary<string, S3ObjectVersion>();
        while (true)
        {
            ListVersionsResponse resp;
            try { resp = await c.ListVersionsAsync(req, ct); }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotImplemented) { return list; }
            foreach (var v in resp.Versions ?? new List<S3ObjectVersion>())
            {
                if (v.IsLatest == true) latestByKey[v.Key] = v;
                if (v.IsDeleteMarker != true && !lastReal.ContainsKey(v.Key)) lastReal[v.Key] = v;
            }
            if (resp.IsTruncated != true) break;
            req.KeyMarker = resp.NextKeyMarker; req.VersionIdMarker = resp.NextVersionIdMarker;
        }
        foreach (var (key, v) in latestByKey)
        {
            if (v.IsDeleteMarker != true || key.EndsWith('/')) continue;
            lastReal.TryGetValue(key, out var real);
            list.Add(new S3Entry
            {
                Key = key, IsDeleted = true, Size = real?.Size ?? 0, LastModified = v.LastModified,
                ETag = Bytes.CleanETag(real?.ETag), StorageClass = real?.StorageClass?.Value ?? "",
            });
        }
        return list;
    }

    // ───────────────────────── Tạo / xoá ─────────────────────────

    public async Task CreateFolderAsync(string bucket, string folderKey, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        await c.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket, Key = KeyPath.AsFolder(folderKey), InputStream = new MemoryStream(), ContentType = "application/x-directory",
        }, ct);
    }

    public async Task PutTextAsync(string bucket, string key, string text, string? contentType = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        await c.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket, Key = key, ContentBody = text,
            ContentType = contentType ?? (ContentTypes.Guess(key) is var t && t != "application/octet-stream" ? t : "text/plain") + "; charset=utf-8",
        }, ct);
    }

    public async Task DeleteObjectAsync(string bucket, string key, string? versionId = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        await c.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = key, VersionId = versionId }, ct);
    }

    /// <summary>Xoá nhiều key (gộp 1000/lần). Trả về số đã xoá.</summary>
    public async Task<int> DeleteKeysAsync(string bucket, IEnumerable<KeyVersion> keys, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var total = 0;
        var errors = new List<string>();
        foreach (var batch in keys.Chunk(1000))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var resp = await c.DeleteObjectsAsync(new DeleteObjectsRequest { BucketName = bucket, Objects = batch.ToList(), Quiet = true }, ct);
                var errs = resp.DeleteErrors ?? new List<DeleteError>();
                total += batch.Length - errs.Count;
                errors.AddRange(errs.Select(e => $"{e.Key}: {e.Code} {e.Message}"));
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.NotImplemented or HttpStatusCode.BadRequest && batch.Length > 0)
            {
                // Một số dịch vụ không hỗ trợ DeleteObjects: xoá từng cái.
                foreach (var k in batch)
                {
                    await c.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = k.Key, VersionId = k.VersionId }, ct);
                    total++;
                }
            }
            progress?.Report($"Đã xoá {total} mục");
        }
        if (errors.Count > 0)
            throw new IOException($"Không xoá được {errors.Count} mục, ví dụ: " + string.Join("; ", errors.Take(3)));
        return total;
    }

    /// <summary>Xoá mọi object (phiên bản hiện tại) dưới prefix.</summary>
    public async Task<int> DeletePrefixAsync(string bucket, string prefix, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var total = 0;
        await foreach (var page in ListAsync(bucket, prefix, true, ct))
        {
            var keys = page.Select(e => new KeyVersion { Key = e.Key }).ToList();
            if (keys.Count == 0) continue;
            total += await DeleteKeysAsync(bucket, keys, null, ct);
            progress?.Report($"Đã xoá {total} mục");
        }
        // Xoá marker của chính thư mục.
        if (prefix.EndsWith('/'))
        {
            try { await DeleteObjectAsync(bucket, prefix, null, ct); } catch (AmazonS3Exception) { }
        }
        return total;
    }

    public async Task<int> DeleteAllVersionsAsync(string bucket, string prefix, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var total = 0;
        await foreach (var page in ListVersionsAsync(bucket, prefix, ct))
        {
            var keys = page.Select(v => new KeyVersion { Key = v.Key, VersionId = v.VersionId }).ToList();
            if (keys.Count == 0) continue;
            total += await DeleteKeysAsync(bucket, keys, null, ct);
            progress?.Report($"Đã xoá {total} phiên bản");
        }
        return total;
    }

    public async Task AbortAllMultipartAsync(string bucket, string prefix, CancellationToken ct = default)
    {
        foreach (var u in await ListMultipartUploadsAsync(bucket, prefix, ct))
            await AbortMultipartAsync(bucket, u.Key, u.UploadId, ct);
    }

    public async Task<List<MultipartUpload>> ListMultipartUploadsAsync(string bucket, string prefix, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var all = new List<MultipartUpload>();
        var req = new ListMultipartUploadsRequest { BucketName = bucket, Prefix = string.IsNullOrEmpty(prefix) ? null : prefix };
        while (true)
        {
            ListMultipartUploadsResponse resp;
            try { resp = await c.ListMultipartUploadsAsync(req, ct); }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotImplemented) { break; }
            all.AddRange(resp.MultipartUploads ?? new List<MultipartUpload>());
            if (resp.IsTruncated != true) break;
            req.KeyMarker = resp.NextKeyMarker; req.UploadIdMarker = resp.NextUploadIdMarker;
        }
        return all;
    }

    public async Task AbortMultipartAsync(string bucket, string key, string uploadId, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        await c.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = bucket, Key = key, UploadId = uploadId }, ct);
    }

    // ───────────────────────── Copy / move / rename ─────────────────────────

    public sealed class CopyOptions
    {
        public string? SourceVersionId { get; init; }
        /// <summary>Nếu khác null: thay toàn bộ header/metadata (MetadataDirective=REPLACE).</summary>
        public ObjectDetails? ReplaceWith { get; init; }
        public string? StorageClass { get; init; }
        public string? ServerSideEncryption { get; init; }
        public string? KmsKeyId { get; init; }
        public string? CannedAcl { get; init; }
        /// <summary>Giữ nguyên ACL của object nguồn (đọc rồi đặt lại sau khi copy).</summary>
        public bool PreserveAcl { get; init; } = true;
    }

    /// <summary>Copy phía server trong cùng tài khoản; tự dùng multipart copy khi lớn hơn 5 GB.</summary>
    public async Task CopyAsync(string srcBucket, string srcKey, string dstBucket, string dstKey, CopyOptions? opt = null,
        IProgress<long>? bytesDone = null, CancellationToken ct = default)
    {
        opt ??= new CopyOptions();
        var src = await GetObjectDetailsAsync(srcBucket, srcKey, opt.SourceVersionId, ct);
        var dc = await ClientForAsync(dstBucket, ct);
        AclInfo? acl = null;
        if (opt.PreserveAcl && string.IsNullOrEmpty(opt.CannedAcl))
        {
            try { acl = await GetObjectAclAsync(srcBucket, srcKey, opt.SourceVersionId, ct); } catch { acl = null; }
        }

        var storageClass = opt.StorageClass ?? (string.IsNullOrEmpty(src.StorageClass) ? null : src.StorageClass);
        var sse = opt.ServerSideEncryption ?? (string.IsNullOrEmpty(src.ServerSideEncryption) ? null : src.ServerSideEncryption);
        var kms = opt.KmsKeyId ?? (string.IsNullOrEmpty(src.KmsKeyId) ? null : src.KmsKeyId);
        var meta = opt.ReplaceWith ?? src;
        var replace = opt.ReplaceWith != null;

        if (src.Size <= MaxSingleCopy)
        {
            var req = new CopyObjectRequest
            {
                SourceBucket = srcBucket, SourceKey = srcKey, SourceVersionId = opt.SourceVersionId,
                DestinationBucket = dstBucket, DestinationKey = dstKey,
                MetadataDirective = replace ? S3MetadataDirective.REPLACE : S3MetadataDirective.COPY,
            };
            if (storageClass != null && storageClass != "STANDARD") req.StorageClass = new S3StorageClass(storageClass);
            else if (storageClass == "STANDARD" && opt.StorageClass != null) req.StorageClass = S3StorageClass.Standard;
            ApplySse(req, sse, kms);
            if (!string.IsNullOrEmpty(opt.CannedAcl)) req.CannedACL = new S3CannedACL(opt.CannedAcl);
            if (replace) ApplyHeaders(req.Headers, req.Metadata, meta);
            // Copy đè lên chính nó mà không đổi gì thì S3 từ chối; thêm REPLACE với metadata cũ.
            if (srcBucket == dstBucket && srcKey == dstKey && !replace)
            {
                req.MetadataDirective = S3MetadataDirective.REPLACE;
                ApplyHeaders(req.Headers, req.Metadata, src);
            }
            await dc.CopyObjectAsync(req, ct);
            bytesDone?.Report(src.Size);
        }
        else
        {
            var init = new InitiateMultipartUploadRequest { BucketName = dstBucket, Key = dstKey };
            ApplyHeaders(init.Headers, init.Metadata, meta);
            if (storageClass != null) init.StorageClass = new S3StorageClass(storageClass);
            if (!string.IsNullOrEmpty(sse)) init.ServerSideEncryptionMethod = new ServerSideEncryptionMethod(sse);
            if (!string.IsNullOrEmpty(kms)) init.ServerSideEncryptionKeyManagementServiceKeyId = kms;
            if (!string.IsNullOrEmpty(opt.CannedAcl)) init.CannedACL = new S3CannedACL(opt.CannedAcl);
            var up = await dc.InitiateMultipartUploadAsync(init, ct);
            try
            {
                var parts = new List<PartETag>();
                long pos = 0; var n = 1;
                while (pos < src.Size)
                {
                    var last = Math.Min(pos + CopyPartSize, src.Size) - 1;
                    var r = await dc.CopyPartAsync(new CopyPartRequest
                    {
                        SourceBucket = srcBucket, SourceKey = srcKey, SourceVersionId = opt.SourceVersionId,
                        DestinationBucket = dstBucket, DestinationKey = dstKey, UploadId = up.UploadId,
                        PartNumber = n, FirstByte = pos, LastByte = last,
                    }, ct);
                    parts.Add(new PartETag(n, r.ETag));
                    bytesDone?.Report(last + 1);
                    pos = last + 1; n++;
                }
                var done = new CompleteMultipartUploadRequest { BucketName = dstBucket, Key = dstKey, UploadId = up.UploadId };
                done.AddPartETags(parts);
                await dc.CompleteMultipartUploadAsync(done, ct);
            }
            catch
            {
                try { await dc.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = dstBucket, Key = dstKey, UploadId = up.UploadId }, CancellationToken.None); } catch { }
                throw;
            }
        }

        if (acl != null)
        {
            try { await PutObjectAclAsync(dstBucket, dstKey, acl, null, ct); } catch { /* đích không hỗ trợ ACL */ }
        }
    }

    private static void ApplySse(CopyObjectRequest req, string? sse, string? kms)
    {
        if (string.IsNullOrEmpty(sse)) return;
        req.ServerSideEncryptionMethod = new ServerSideEncryptionMethod(sse);
        if (!string.IsNullOrEmpty(kms) && sse.StartsWith("aws:kms")) req.ServerSideEncryptionKeyManagementServiceKeyId = kms;
    }

    public static void ApplyHeaders(HeadersCollection headers, MetadataCollection metadata, ObjectDetails d)
    {
        foreach (var (k, v) in d.Headers)
        {
            if (string.IsNullOrEmpty(v)) continue;
            switch (k.ToLowerInvariant())
            {
                case "content-type": headers.ContentType = v; break;
                case "cache-control": headers.CacheControl = v; break;
                case "content-disposition": headers.ContentDisposition = v; break;
                case "content-encoding": headers.ContentEncoding = v; break;
                case "expires": headers["Expires"] = v; break;
                case "content-language": headers["Content-Language"] = v; break;
                default: headers[k] = v; break;
            }
        }
        foreach (var (k, v) in d.Metadata) metadata[k.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase) ? k : "x-amz-meta-" + k] = v;
    }

    public async Task MoveAsync(string srcBucket, string srcKey, string dstBucket, string dstKey, CancellationToken ct = default)
    {
        if (srcBucket == dstBucket && srcKey == dstKey) return;
        await CopyAsync(srcBucket, srcKey, dstBucket, dstKey, null, null, ct);
        await DeleteObjectAsync(srcBucket, srcKey, null, ct);
    }

    /// <summary>Đổi tên file hoặc thư mục (copy rồi xoá).</summary>
    public async Task<int> RenameAsync(string bucket, string oldKey, string newKey, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!oldKey.EndsWith('/'))
        {
            await MoveAsync(bucket, oldKey, bucket, newKey, ct);
            return 1;
        }
        newKey = KeyPath.AsFolder(newKey);
        var items = await ListAllAsync(bucket, oldKey, true, ct);
        var n = 0;
        foreach (var e in items)
        {
            await MoveAsync(bucket, e.Key, bucket, newKey + e.Key[oldKey.Length..], ct);
            progress?.Report($"Đã chuyển {++n}/{items.Count}");
        }
        try
        {
            var meta = await TryGetObjectDetailsAsync(bucket, oldKey, ct);
            if (meta != null) await MoveAsync(bucket, oldKey, bucket, newKey, ct);
        }
        catch { }
        return n;
    }

    // ───────────────────────── Thuộc tính / header ─────────────────────────

    private static readonly string[] EditableHeaders =
        { "Content-Type", "Cache-Control", "Content-Disposition", "Content-Encoding", "Content-Language", "Expires", "x-amz-website-redirect-location" };

    public async Task<ObjectDetails?> TryGetObjectDetailsAsync(string bucket, string key, CancellationToken ct = default)
    {
        try { return await GetObjectDetailsAsync(bucket, key, null, ct); }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    public async Task<ObjectDetails> GetObjectDetailsAsync(string bucket, string key, string? versionId = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var m = await c.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucket, Key = key, VersionId = versionId }, ct);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Put(string name, string? v) { if (!string.IsNullOrEmpty(v)) headers[name] = v; }
        Put("Content-Type", m.Headers.ContentType);
        Put("Cache-Control", m.Headers.CacheControl);
        Put("Content-Disposition", m.Headers.ContentDisposition);
        Put("Content-Encoding", m.Headers.ContentEncoding);
        Put("Content-Language", m.ContentLanguage ?? (m.Headers.Keys.Contains("Content-Language") ? m.Headers["Content-Language"] : null));
        Put("Expires", m.ExpiresString);
        Put("x-amz-website-redirect-location", m.WebsiteRedirectLocation);
        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in m.Metadata.Keys)
        {
            var name = k.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase) ? k["x-amz-meta-".Length..] : k;
            meta[name] = m.Metadata[k];
        }
        return new ObjectDetails
        {
            Bucket = bucket, Key = key, VersionId = m.VersionId, Size = m.ContentLength, LastModified = m.LastModified,
            ETag = Bytes.CleanETag(m.ETag), StorageClass = m.StorageClass?.Value ?? "STANDARD",
            ServerSideEncryption = m.ServerSideEncryptionMethod?.Value ?? "", KmsKeyId = m.ServerSideEncryptionKeyManagementServiceKeyId ?? "",
            Restore = m.RestoreInProgress == true ? "Đang khôi phục" : m.RestoreExpiration is { } exp ? $"Đã khôi phục tới {exp:yyyy-MM-dd HH:mm}" : "",
            ObjectLockMode = m.ObjectLockMode?.Value ?? "", ObjectLockRetainUntil = m.ObjectLockRetainUntilDate,
            LegalHold = m.ObjectLockLegalHoldStatus?.Value ?? "", PartsCount = m.PartsCount,
            Headers = headers, Metadata = meta,
        };
    }

    /// <summary>Ghi lại header + metadata bằng cách copy đè chính nó (giữ ACL, storage class, mã hoá).</summary>
    public async Task UpdateHeadersAsync(string bucket, string key, Dictionary<string, string> headers, Dictionary<string, string> metadata, CancellationToken ct = default)
    {
        var d = new ObjectDetails { Bucket = bucket, Key = key, Headers = new(headers, StringComparer.OrdinalIgnoreCase), Metadata = new(metadata, StringComparer.OrdinalIgnoreCase) };
        await CopyAsync(bucket, key, bucket, key, new CopyOptions { ReplaceWith = d }, null, ct);
    }

    public async Task ChangeStorageClassAsync(string bucket, string key, string storageClass, CancellationToken ct = default)
    {
        var src = await GetObjectDetailsAsync(bucket, key, null, ct);
        await CopyAsync(bucket, key, bucket, key, new CopyOptions { ReplaceWith = src, StorageClass = storageClass }, null, ct);
    }

    public async Task SetEncryptionAsync(string bucket, string key, string sse, string? kmsKeyId, CancellationToken ct = default)
    {
        var src = await GetObjectDetailsAsync(bucket, key, null, ct);
        await CopyAsync(bucket, key, bucket, key, new CopyOptions { ReplaceWith = src, ServerSideEncryption = sse, KmsKeyId = kmsKeyId }, null, ct);
    }

    public async Task RestoreFromArchiveAsync(string bucket, string key, int days, string tier, string? versionId = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        await c.RestoreObjectAsync(new RestoreObjectRequest
        {
            BucketName = bucket, Key = key, VersionId = versionId, Days = days, Tier = new GlacierJobTier(tier),
        }, ct);
    }

    public async Task<byte[]> ReadRangeAsync(string bucket, string key, long maxBytes, string? versionId = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var req = new GetObjectRequest { BucketName = bucket, Key = key, VersionId = versionId };
        if (maxBytes > 0) req.ByteRange = new ByteRange(0, maxBytes - 1);
        try
        {
            using var resp = await c.GetObjectAsync(req, ct);
            using var ms = new MemoryStream();
            await resp.ResponseStream.CopyToAsync(ms, ct);
            return ms.ToArray();
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return Array.Empty<byte>(); // object rỗng
        }
    }

    public async Task<string> ReadTextAsync(string bucket, string key, CancellationToken ct = default) =>
        Encoding.UTF8.GetString(await ReadRangeAsync(bucket, key, 0, null, ct));

    // ───────────────────────── ACL ─────────────────────────

    private static AclInfo ToAcl(Owner? owner, List<S3Grant>? grants) => new()
    {
        OwnerId = owner?.Id ?? "",
        OwnerName = owner?.DisplayName ?? "",
        Grants = (grants ?? new List<S3Grant>()).Select(g => new AclGrant
        {
            Kind = g.Grantee?.Type == GranteeType.Group ? GranteeKind.Group
                 : g.Grantee?.Type == GranteeType.Email ? GranteeKind.Email : GranteeKind.CanonicalUser,
            Id = g.Grantee?.Type == GranteeType.Group ? g.Grantee.URI ?? ""
               : g.Grantee?.Type == GranteeType.Email ? g.Grantee.EmailAddress ?? "" : g.Grantee?.CanonicalUser ?? "",
            DisplayName = g.Grantee?.DisplayName ?? "",
            Permission = g.Permission?.Value ?? "",
        }).ToList(),
    };

    private static S3AccessControlList ToPolicy(AclInfo acl) => new()
    {
        Owner = new Owner { Id = acl.OwnerId, DisplayName = string.IsNullOrEmpty(acl.OwnerName) ? null : acl.OwnerName },
        Grants = acl.Grants.Select(g => new S3Grant
        {
            Permission = new S3Permission(g.Permission),
            Grantee = g.Kind switch
            {
                GranteeKind.Group => new S3Grantee { URI = g.Id },
                GranteeKind.Email => new S3Grantee { EmailAddress = g.Id },
                _ => new S3Grantee { CanonicalUser = g.Id },
            },
        }).ToList(),
    };

    public async Task<AclInfo> GetObjectAclAsync(string bucket, string key, string? versionId = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var r = await c.GetObjectAclAsync(new GetObjectAclRequest { BucketName = bucket, Key = key, VersionId = versionId }, ct);
        return ToAcl(r.Owner, r.Grants);
    }

    public async Task PutObjectAclAsync(string bucket, string key, AclInfo acl, string? versionId = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        // Dùng header x-amz-grant-* (được hỗ trợ rộng hơn body XML ở các dịch vụ tương thích).
        string? H(string perm)
        {
            var g = acl.Grants.Where(x => x.Permission == perm).Select(x => x.Kind switch
            {
                GranteeKind.Group => $"uri=\"{x.Id}\"",
                GranteeKind.Email => $"emailAddress=\"{x.Id}\"",
                _ => $"id=\"{x.Id}\"",
            }).ToList();
            return g.Count == 0 ? null : string.Join(", ", g);
        }
        var req = new PutObjectAclRequest
        {
            BucketName = bucket, Key = key, VersionId = versionId,
            GrantFullControl = H("FULL_CONTROL"), GrantRead = H("READ"), GrantReadACP = H("READ_ACP"), GrantWriteACP = H("WRITE_ACP"),
        };
        if (req.GrantFullControl == null && req.GrantRead == null && req.GrantReadACP == null && req.GrantWriteACP == null)
            req.ACL = S3CannedACL.Private;
        await c.PutObjectAclAsync(req, ct);
    }

    public async Task PutObjectCannedAclAsync(string bucket, string key, string cannedAcl, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        await c.PutObjectAclAsync(new PutObjectAclRequest { BucketName = bucket, Key = key, ACL = new S3CannedACL(cannedAcl) }, ct);
    }

    public async Task<AclInfo> GetBucketAclAsync(string bucket, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var r = await c.GetBucketAclAsync(new GetBucketAclRequest { BucketName = bucket }, ct);
        return ToAcl(r.Owner, r.Grants);
    }

    public async Task PutBucketAclAsync(string bucket, AclInfo acl, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        await c.PutBucketAclAsync(new PutBucketAclRequest { BucketName = bucket, AccessControlPolicy = ToPolicy(acl) }, ct);
    }

    // ───────────────────────── Tag ─────────────────────────

    public async Task<Dictionary<string, string>> GetObjectTagsAsync(string bucket, string key, string? versionId = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var r = await c.GetObjectTaggingAsync(new GetObjectTaggingRequest { BucketName = bucket, Key = key, VersionId = versionId }, ct);
        return (r.Tagging ?? new List<Tag>()).ToDictionary(t => t.Key, t => t.Value);
    }

    public async Task PutObjectTagsAsync(string bucket, string key, Dictionary<string, string> tags, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        if (tags.Count == 0)
            await c.DeleteObjectTaggingAsync(new DeleteObjectTaggingRequest { BucketName = bucket, Key = key }, ct);
        else
            await c.PutObjectTaggingAsync(new PutObjectTaggingRequest
            {
                BucketName = bucket, Key = key,
                Tagging = new Tagging { TagSet = tags.Select(t => new Tag { Key = t.Key, Value = t.Value }).ToList() },
            }, ct);
    }

    public async Task<Dictionary<string, string>> GetBucketTagsAsync(string bucket, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        try
        {
            var r = await c.GetBucketTaggingAsync(new GetBucketTaggingRequest { BucketName = bucket }, ct);
            return (r.TagSet ?? new List<Tag>()).ToDictionary(t => t.Key, t => t.Value);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "NoSuchTagSet" || ex.StatusCode == HttpStatusCode.NotFound) { return new(); }
    }

    public async Task PutBucketTagsAsync(string bucket, Dictionary<string, string> tags, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        if (tags.Count == 0)
            await c.DeleteBucketTaggingAsync(new DeleteBucketTaggingRequest { BucketName = bucket }, ct);
        else
            await c.PutBucketTaggingAsync(new PutBucketTaggingRequest
            {
                BucketName = bucket, TagSet = tags.Select(t => new Tag { Key = t.Key, Value = t.Value }).ToList(),
            }, ct);
    }

    // ───────────────────────── Phiên bản ─────────────────────────

    public async IAsyncEnumerable<List<VersionEntry>> ListVersionsAsync(string bucket, string prefix,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var req = new ListVersionsRequest { BucketName = bucket, Prefix = string.IsNullOrEmpty(prefix) ? null : prefix, MaxKeys = 1000 };
        while (true)
        {
            var resp = await c.ListVersionsAsync(req, ct);
            yield return (resp.Versions ?? new List<S3ObjectVersion>()).Select(v => new VersionEntry
            {
                Key = v.Key, VersionId = v.VersionId ?? "null", IsLatest = v.IsLatest == true, IsDeleteMarker = v.IsDeleteMarker == true,
                Size = v.Size ?? 0, LastModified = v.LastModified, ETag = Bytes.CleanETag(v.ETag), StorageClass = v.StorageClass?.Value ?? "",
            }).ToList();
            if (resp.IsTruncated != true) break;
            req.KeyMarker = resp.NextKeyMarker; req.VersionIdMarker = resp.NextVersionIdMarker;
        }
    }

    public async Task<List<VersionEntry>> ListVersionsOfKeyAsync(string bucket, string key, CancellationToken ct = default)
    {
        var all = new List<VersionEntry>();
        await foreach (var page in ListVersionsAsync(bucket, key, ct))
            all.AddRange(page.Where(v => v.Key == key));
        return all;
    }

    /// <summary>Đưa một phiên bản cũ trở thành phiên bản hiện tại (copy phiên bản đó đè lên key).</summary>
    public Task RestoreVersionAsync(string bucket, string key, string versionId, CancellationToken ct = default) =>
        CopyAsync(bucket, key, bucket, key, new CopyOptions { SourceVersionId = versionId }, null, ct);

    /// <summary>Khôi phục file đã xoá bằng cách xoá delete marker mới nhất.</summary>
    public async Task<bool> UndeleteAsync(string bucket, string key, CancellationToken ct = default)
    {
        var versions = await ListVersionsOfKeyAsync(bucket, key, ct);
        var marker = versions.FirstOrDefault(v => v.IsLatest && v.IsDeleteMarker);
        if (marker == null) return false;
        await DeleteObjectAsync(bucket, key, marker.VersionId, ct);
        return true;
    }

    // ───────────────────────── URL ─────────────────────────

    public async Task<string> PresignAsync(string bucket, string key, TimeSpan expires, string? versionId = null,
        bool forUpload = false, string? downloadFileName = null, CancellationToken ct = default)
    {
        var c = await ClientForAsync(bucket, ct);
        var req = new GetPreSignedUrlRequest
        {
            BucketName = bucket, Key = key, VersionId = versionId, Expires = DateTime.UtcNow.Add(expires),
            Verb = forUpload ? HttpVerb.PUT : HttpVerb.GET,
            Protocol = (c.Config.ServiceURL ?? "https").StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS,
        };
        if (!string.IsNullOrEmpty(downloadFileName))
            req.ResponseHeaderOverrides.ContentDisposition = $"attachment; filename=\"{downloadFileName}\"";
        return await c.GetPreSignedURLAsync(req);
    }

    /// <summary>URL không ký (dùng được nếu object/bucket công khai).</summary>
    public async Task<string> PublicUrlAsync(string bucket, string key, CancellationToken ct = default)
    {
        var encKey = string.Join('/', key.Split('/').Select(Uri.EscapeDataString));
        if (!IsAmazon)
        {
            var ep = S3ClientFactory.BuildConfig(Account).ServiceURL!.TrimEnd('/');
            if (Account.ForcePathStyle) return $"{ep}/{bucket}/{encKey}";
            var u = new Uri(ep);
            return $"{u.Scheme}://{bucket}.{u.Authority}{u.AbsolutePath.TrimEnd('/')}/{encKey}";
        }
        var region = await GetBucketRegionAsync(bucket, ct);
        if (bucket.Contains('.')) return $"https://s3.{(string.IsNullOrEmpty(region) ? "us-east-1" : region)}.amazonaws.com/{bucket}/{encKey}";
        return string.IsNullOrEmpty(region) || region == "us-east-1"
            ? $"https://{bucket}.s3.amazonaws.com/{encKey}"
            : $"https://{bucket}.s3.{region}.amazonaws.com/{encKey}";
    }

    public static string S3Uri(string bucket, string key) => $"s3://{bucket}/{key}";

    public void Dispose()
    {
        _default.Dispose();
        foreach (var c in _byRegion.Values) c.Dispose();
    }
}
