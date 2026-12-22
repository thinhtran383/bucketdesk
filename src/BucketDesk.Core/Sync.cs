namespace BucketDesk.Core;

public enum SyncDirection
{
    /// <summary>Máy tính → S3.</summary>
    Upload,
    /// <summary>S3 → máy tính.</summary>
    Download,
    /// <summary>Hai chiều: bản mới hơn thắng, không xoá.</summary>
    TwoWay,
}

public enum SyncCompare
{
    /// <summary>Khác kích thước hoặc thời gian sửa đổi.</summary>
    SizeAndTime,
    SizeOnly,
    /// <summary>So MD5 / ETag (chậm hơn, chính xác).</summary>
    Checksum,
}

public enum SyncKind
{
    /// <summary>Thư mục máy ⇄ bucket.</summary>
    LocalToBucket,
    /// <summary>Bucket ⇄ bucket, có thể ở hai tài khoản / nhà cung cấp khác nhau.</summary>
    BucketToBucket,
}

public sealed class SyncJobDefinition
{
    public string Name { get; set; } = "";
    public SyncKind Kind { get; set; } = SyncKind.LocalToBucket;
    /// <summary>Nguồn khi Kind = BucketToBucket (Account/Bucket/Prefix bên dưới là đích).</summary>
    public string SourceAccountId { get; set; } = "";
    public string SourceBucket { get; set; } = "";
    public string SourcePrefix { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string LocalFolder { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string Prefix { get; set; } = "";
    public SyncDirection Direction { get; set; } = SyncDirection.Upload;
    public SyncCompare Compare { get; set; } = SyncCompare.SizeAndTime;
    /// <summary>Xoá ở đích những gì không còn ở nguồn (chế độ "mirror"). Không dùng cho hai chiều.</summary>
    public bool DeleteExtraneous { get; set; }
    public string Include { get; set; } = "";
    public string Exclude { get; set; } = "";
    public bool SkipEmptyFolders { get; set; } = true;
    /// <summary>Nén / mã hoá phía máy khi upload trong job này.</summary>
    public bool Compress { get; set; }
    public bool Encrypt { get; set; }
    public override string ToString() => !string.IsNullOrEmpty(Name) ? Name
        : Kind == SyncKind.BucketToBucket ? $"{SourceBucket}/{SourcePrefix} ⇄ {Bucket}/{Prefix}" : $"{LocalFolder} ⇄ {Bucket}/{Prefix}";
}

public enum SyncActionType
{
    Upload, Download, DeleteRemote, DeleteLocal, CreateRemoteFolder, CreateLocalFolder,
    // Bucket ⇄ bucket
    CopyToDest, CopyToSource, DeleteDest, DeleteSource, CreateDestFolder, CreateSourceFolder,
}

public sealed class SyncAction
{
    public SyncActionType Type { get; init; }
    public string RelativePath { get; init; } = "";
    public string LocalPath { get; init; } = "";
    public string Key { get; init; } = "";
    /// <summary>Key bên bucket nguồn (đồng bộ bucket ⇄ bucket).</summary>
    public string SourceKey { get; init; } = "";
    public long Size { get; init; }
    public string Reason { get; init; } = "";
}

public sealed class SyncPlan
{
    public List<SyncAction> Actions { get; } = new();
    public bool IsBucketSync { get; init; }
    public int Unchanged { get; set; }
    public long BytesToUpload => Actions.Where(a => a.Type == SyncActionType.Upload).Sum(a => a.Size);
    public long BytesToDownload => Actions.Where(a => a.Type == SyncActionType.Download).Sum(a => a.Size);

    public string Summary()
    {
        var copies = Actions.Where(a => a.Type is SyncActionType.CopyToDest or SyncActionType.CopyToSource).ToList();
        if (IsBucketSync)
            return $"{Actions.Count(a => a.Type == SyncActionType.CopyToDest)} copy sang đích, " +
                   $"{Actions.Count(a => a.Type == SyncActionType.CopyToSource)} copy về nguồn ({Bytes.Format(copies.Sum(a => a.Size))}), " +
                   $"{Actions.Count(a => a.Type is SyncActionType.DeleteDest or SyncActionType.DeleteSource)} xoá, {Unchanged} không đổi";
        return $"{Actions.Count(a => a.Type == SyncActionType.Upload)} upload ({Bytes.Format(BytesToUpload)}), " +
               $"{Actions.Count(a => a.Type == SyncActionType.Download)} download ({Bytes.Format(BytesToDownload)}), " +
               $"{Actions.Count(a => a.Type is SyncActionType.DeleteRemote or SyncActionType.DeleteLocal)} xoá, " +
               $"{Unchanged} không đổi";
    }

    public static string Describe(SyncActionType t) => t switch
    {
        SyncActionType.Upload => "Upload", SyncActionType.Download => "Download",
        SyncActionType.DeleteRemote => "Xoá trên S3", SyncActionType.DeleteLocal => "Xoá ở máy",
        SyncActionType.CreateRemoteFolder => "Tạo thư mục S3", SyncActionType.CreateLocalFolder => "Tạo thư mục máy",
        SyncActionType.CopyToDest => "Copy → đích", SyncActionType.CopyToSource => "Copy → nguồn",
        SyncActionType.DeleteDest => "Xoá ở đích", SyncActionType.DeleteSource => "Xoá ở nguồn",
        SyncActionType.CreateDestFolder => "Tạo thư mục đích", _ => "Tạo thư mục nguồn",
    };

    public int DeleteCount => Actions.Count(a => a.Type is SyncActionType.DeleteRemote or SyncActionType.DeleteLocal or SyncActionType.DeleteDest or SyncActionType.DeleteSource);
}

public static class SyncPlanner
{
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(2);

    private sealed record LocalFile(string Rel, string Path, long Size, DateTime MtimeUtc);

    public static async Task<SyncPlan> PlanAsync(S3Service svc, SyncJobDefinition job, CancellationToken ct = default)
    {
        var plan = new SyncPlan();
        var filter = new WildcardFilter(job.Include, job.Exclude);
        var prefix = KeyPath.AsFolder(job.Prefix.Trim().TrimStart('/'));
        var root = Path.GetFullPath(job.LocalFolder);
        if (job.Direction != SyncDirection.Download && !Directory.Exists(root))
            throw new DirectoryNotFoundException($"Không thấy thư mục {root}");

        // Danh sách local.
        var local = new Dictionary<string, LocalFile>(StringComparer.Ordinal);
        var localDirs = new List<string>();
        if (Directory.Exists(root))
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
            foreach (var f in Directory.EnumerateFiles(root, "*", opts))
            {
                var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                if (rel.EndsWith(".bdpart")) continue;
                if (!filter.IsMatch(rel)) continue;
                var fi = new FileInfo(f);
                local[rel] = new LocalFile(rel, f, fi.Length, fi.LastWriteTimeUtc);
            }
            foreach (var d in Directory.EnumerateDirectories(root, "*", opts))
                if (!Directory.EnumerateFileSystemEntries(d).Any())
                    localDirs.Add(Path.GetRelativePath(root, d).Replace('\\', '/') + "/");
        }

        // Danh sách remote.
        var remote = new Dictionary<string, S3Entry>(StringComparer.Ordinal);
        var remoteDirs = new List<string>();
        foreach (var e in await svc.ListAllAsync(job.Bucket, prefix, true, ct))
        {
            var rel = e.Key[prefix.Length..];
            if (rel.Length == 0) continue;
            if (e.IsFolder) { remoteDirs.Add(rel); continue; }
            if (!filter.IsMatch(rel)) continue;
            remote[rel] = e;
        }

        string LocalOf(string rel) => Path.Combine(root, KeyPath.ToLocalRelative(rel));

        foreach (var (rel, lf) in local)
        {
            ct.ThrowIfCancellationRequested();
            if (!remote.TryGetValue(rel, out var re))
            {
                if (job.Direction != SyncDirection.Download)
                    plan.Actions.Add(new SyncAction { Type = SyncActionType.Upload, RelativePath = rel, LocalPath = lf.Path, Key = prefix + rel, Size = lf.Size, Reason = "Mới" });
                else if (job.DeleteExtraneous)
                    plan.Actions.Add(new SyncAction { Type = SyncActionType.DeleteLocal, RelativePath = rel, LocalPath = lf.Path, Size = lf.Size, Reason = "Không có trên S3" });
                continue;
            }
            var diff = await CompareAsync(svc, job, lf, re, ct);
            if (diff == 0) { plan.Unchanged++; continue; }
            var upload = job.Direction switch
            {
                SyncDirection.Upload => true,
                SyncDirection.Download => false,
                _ => diff > 0, // local mới hơn
            };
            plan.Actions.Add(upload
                ? new SyncAction { Type = SyncActionType.Upload, RelativePath = rel, LocalPath = lf.Path, Key = re.Key, Size = lf.Size, Reason = "Đã đổi" }
                : new SyncAction { Type = SyncActionType.Download, RelativePath = rel, LocalPath = lf.Path, Key = re.Key, Size = re.Size, Reason = "Đã đổi" });
        }

        foreach (var (rel, re) in remote)
        {
            if (local.ContainsKey(rel)) continue;
            if (job.Direction != SyncDirection.Upload)
                plan.Actions.Add(new SyncAction { Type = SyncActionType.Download, RelativePath = rel, LocalPath = LocalOf(rel), Key = re.Key, Size = re.Size, Reason = "Mới" });
            else if (job.DeleteExtraneous)
                plan.Actions.Add(new SyncAction { Type = SyncActionType.DeleteRemote, RelativePath = rel, Key = re.Key, Size = re.Size, Reason = "Không có ở máy" });
        }

        if (!job.SkipEmptyFolders)
        {
            if (job.Direction != SyncDirection.Download)
                foreach (var d in localDirs.Where(d => !remoteDirs.Contains(d) && !remote.Keys.Any(k => k.StartsWith(d))))
                    plan.Actions.Add(new SyncAction { Type = SyncActionType.CreateRemoteFolder, RelativePath = d, Key = prefix + d, Reason = "Thư mục rỗng" });
            if (job.Direction != SyncDirection.Upload)
                foreach (var d in remoteDirs.Where(d => !Directory.Exists(LocalOf(d))))
                    plan.Actions.Add(new SyncAction { Type = SyncActionType.CreateLocalFolder, RelativePath = d, LocalPath = LocalOf(d), Reason = "Thư mục rỗng" });
        }
        return plan;
    }

    /// <summary>0 = giống nhau; &gt;0 = local mới hơn; &lt;0 = remote mới hơn.</summary>
    private static async Task<int> CompareAsync(S3Service svc, SyncJobDefinition job, LocalFile lf, S3Entry re, CancellationToken ct)
    {
        // Object đã nén / mã hoá phía máy: kích thước trên S3 khác file gốc; dùng kích thước và MD5 gốc trong metadata.
        var remoteSize = re.Size;
        string? origMd5 = null;
        if (lf.Size != re.Size)
        {
            try
            {
                var d = await svc.GetObjectDetailsAsync(job.Bucket, re.Key, null, ct);
                if (d.Metadata.ContainsKey(ClientCrypto.MetaMode) && d.Metadata.TryGetValue(ClientCrypto.MetaOrigSize, out var os) && long.TryParse(os, out var osz))
                {
                    remoteSize = osz;
                    d.Metadata.TryGetValue(ClientCrypto.MetaOrigMd5, out origMd5);
                }
            }
            catch (Amazon.S3.AmazonS3Exception) { }
        }

        if (job.Compare == SyncCompare.SizeOnly)
            return lf.Size == remoteSize ? 0 : job.Direction == SyncDirection.Download ? -1 : 1;

        if (job.Compare == SyncCompare.Checksum)
        {
            if (lf.Size != remoteSize) return await NewerAsync(svc, job, lf, re, ct, forceDifferent: true);
            if (!string.IsNullOrEmpty(origMd5))
                return await Bytes.Md5OfFileAsync(lf.Path, ct) == origMd5 ? 0 : await NewerAsync(svc, job, lf, re, ct, forceDifferent: true);
            string localTag;
            if (Bytes.IsPlainMd5ETag(re.ETag)) localTag = await Bytes.Md5OfFileAsync(lf.Path, ct);
            else if (re.ETag.Contains('-'))
            {
                var d = await svc.GetObjectDetailsAsync(job.Bucket, re.Key, null, ct);
                if (!d.Metadata.TryGetValue("bd-partsize", out var psText) || !long.TryParse(psText, out var ps))
                    return await NewerAsync(svc, job, lf, re, ct, forceDifferent: false);
                localTag = await MultipartETag.ComputeAsync(lf.Path, ps, ct);
            }
            else return await NewerAsync(svc, job, lf, re, ct, forceDifferent: false);
            return localTag == re.ETag ? 0 : await NewerAsync(svc, job, lf, re, ct, forceDifferent: true);
        }

        if (lf.Size != remoteSize) return await NewerAsync(svc, job, lf, re, ct, forceDifferent: true);
        return await NewerAsync(svc, job, lf, re, ct, forceDifferent: false);
    }

    private static async Task<int> NewerAsync(S3Service svc, SyncJobDefinition job, LocalFile lf, S3Entry re, CancellationToken ct, bool forceDifferent)
    {
        var remoteTime = (re.LastModified ?? DateTime.MinValue).ToUniversalTime();
        // Upload luôn làm LastModified mới hơn file gốc; dùng bd-mtime (thời gian file gốc) nếu có.
        if (!forceDifferent || job.Direction == SyncDirection.TwoWay)
        {
            if (Math.Abs((lf.MtimeUtc - remoteTime).TotalSeconds) > Tolerance.TotalSeconds)
            {
                try
                {
                    var d = await svc.GetObjectDetailsAsync(job.Bucket, re.Key, null, ct);
                    if (d.Metadata.TryGetValue("bd-mtime", out var s) && long.TryParse(s, out var unix))
                        remoteTime = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
                }
                catch { }
            }
        }
        var delta = (lf.MtimeUtc - remoteTime).TotalSeconds;
        if (Math.Abs(delta) <= Tolerance.TotalSeconds)
            return forceDifferent ? (job.Direction == SyncDirection.Download ? -1 : 1) : 0;
        if (!forceDifferent)
        {
            // Cùng kích thước nhưng khác giờ: chỉ coi là đổi khi nguồn mới hơn đích.
            if (job.Direction == SyncDirection.Upload && delta < 0) return 0;
            if (job.Direction == SyncDirection.Download && delta > 0) return 0;
        }
        return delta > 0 ? 1 : -1;
    }

    // ───────────────────────── Bucket ⇄ bucket ─────────────────────────

    /// <summary>Lập kế hoạch đồng bộ giữa hai bucket (có thể khác tài khoản). Account/Bucket/Prefix của job là đích.</summary>
    public static async Task<SyncPlan> PlanBucketsAsync(S3Service source, S3Service dest, SyncJobDefinition job, CancellationToken ct = default)
    {
        var plan = new SyncPlan { IsBucketSync = true };
        var filter = new WildcardFilter(job.Include, job.Exclude);
        var sp = KeyPath.AsFolder(job.SourcePrefix.Trim().TrimStart('/'));
        var dp = KeyPath.AsFolder(job.Prefix.Trim().TrimStart('/'));
        if (source.Account.Id == dest.Account.Id && job.SourceBucket == job.Bucket && (sp.StartsWith(dp) || dp.StartsWith(sp)))
            throw new InvalidOperationException("Nguồn và đích chồng lên nhau (cùng bucket, prefix lồng nhau).");

        async Task<(Dictionary<string, S3Entry> Files, HashSet<string> Dirs)> ListSide(S3Service s, string bucket, string prefix)
        {
            var files = new Dictionary<string, S3Entry>(StringComparer.Ordinal);
            var dirs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in await s.ListAllAsync(bucket, prefix, true, ct))
            {
                var rel = e.Key[prefix.Length..];
                if (rel.Length == 0) continue;
                if (e.IsFolder) { dirs.Add(rel); continue; }
                if (filter.IsMatch(rel)) files[rel] = e;
            }
            return (files, dirs);
        }

        var (src, srcDirs) = await ListSide(source, job.SourceBucket, sp);
        var (dst, dstDirs) = await ListSide(dest, job.Bucket, dp);
        var toDest = job.Direction != SyncDirection.Download;   // Upload = nguồn → đích
        var toSource = job.Direction != SyncDirection.Upload;   // Download = đích → nguồn

        SyncAction CopyDest(string rel, S3Entry e, string reason) =>
            new() { Type = SyncActionType.CopyToDest, RelativePath = rel, SourceKey = e.Key, Key = dp + rel, Size = e.Size, Reason = reason };
        SyncAction CopySource(string rel, S3Entry e, string reason) =>
            new() { Type = SyncActionType.CopyToSource, RelativePath = rel, SourceKey = sp + rel, Key = e.Key, Size = e.Size, Reason = reason };

        foreach (var (rel, a) in src)
        {
            ct.ThrowIfCancellationRequested();
            if (!dst.TryGetValue(rel, out var b))
            {
                if (toDest) plan.Actions.Add(CopyDest(rel, a, "Mới"));
                else if (job.DeleteExtraneous) plan.Actions.Add(new SyncAction { Type = SyncActionType.DeleteSource, RelativePath = rel, SourceKey = a.Key, Size = a.Size, Reason = "Không có ở đích" });
                continue;
            }
            var d = await CompareObjectsAsync(source, job.SourceBucket, a, dest, job.Bucket, b, job, ct);
            if (d == 0) { plan.Unchanged++; continue; }
            if (job.Direction == SyncDirection.Upload) plan.Actions.Add(CopyDest(rel, a, "Đã đổi"));
            else if (job.Direction == SyncDirection.Download) plan.Actions.Add(CopySource(rel, b, "Đã đổi"));
            else plan.Actions.Add(d > 0 ? CopyDest(rel, a, "Nguồn mới hơn") : CopySource(rel, b, "Đích mới hơn"));
        }
        foreach (var (rel, b) in dst)
        {
            if (src.ContainsKey(rel)) continue;
            if (toSource) plan.Actions.Add(CopySource(rel, b, "Mới"));
            else if (job.DeleteExtraneous) plan.Actions.Add(new SyncAction { Type = SyncActionType.DeleteDest, RelativePath = rel, Key = b.Key, Size = b.Size, Reason = "Không có ở nguồn" });
        }
        if (!job.SkipEmptyFolders)
        {
            if (toDest)
                foreach (var dir in srcDirs.Where(x => !dstDirs.Contains(x)))
                    plan.Actions.Add(new SyncAction { Type = SyncActionType.CreateDestFolder, RelativePath = dir, Key = dp + dir, Reason = "Thư mục rỗng" });
            if (toSource)
                foreach (var dir in dstDirs.Where(x => !srcDirs.Contains(x)))
                    plan.Actions.Add(new SyncAction { Type = SyncActionType.CreateSourceFolder, RelativePath = dir, SourceKey = sp + dir, Reason = "Thư mục rỗng" });
        }
        return plan;
    }

    /// <summary>0 = coi như giống; &gt;0 = nguồn mới hơn; &lt;0 = đích mới hơn.</summary>
    private static async Task<int> CompareObjectsAsync(S3Service sa, string ba, S3Entry a, S3Service sb, string bb, S3Entry b,
        SyncJobDefinition job, CancellationToken ct)
    {
        var ta = (a.LastModified ?? DateTime.MinValue).ToUniversalTime();
        var tb = (b.LastModified ?? DateTime.MinValue).ToUniversalTime();
        var newer = ta > tb ? 1 : -1;
        if (a.Size != b.Size) return job.Direction switch { SyncDirection.Upload => 1, SyncDirection.Download => -1, _ => newer };
        if (job.Compare == SyncCompare.SizeOnly || a.ETag == b.ETag) return 0;
        if (Bytes.IsPlainMd5ETag(a.ETag) && Bytes.IsPlainMd5ETag(b.ETag))
            return job.Direction switch { SyncDirection.Upload => 1, SyncDirection.Download => -1, _ => newer }; // nội dung khác chắc chắn

        // ETag multipart không so được trực tiếp (khác part size). Dùng MD5 gốc nếu có, nếu không thì dựa vào thời gian.
        if (job.Compare == SyncCompare.Checksum)
        {
            try
            {
                var da = await sa.GetObjectDetailsAsync(ba, a.Key, null, ct);
                var db = await sb.GetObjectDetailsAsync(bb, b.Key, null, ct);
                if (da.Metadata.TryGetValue(ClientCrypto.MetaOrigMd5, out var ma) && db.Metadata.TryGetValue(ClientCrypto.MetaOrigMd5, out var mb))
                    return ma == mb ? 0 : job.Direction switch { SyncDirection.Upload => 1, SyncDirection.Download => -1, _ => newer };
            }
            catch (Amazon.S3.AmazonS3Exception) { }
        }
        if (job.Direction == SyncDirection.TwoWay) return 0; // tránh copy qua lại mãi khi chỉ khác cách chia part
        // Một chiều: bản sao ở đích luôn mới hơn bản gốc; chỉ copy lại khi bên gửi sửa sau khi bên nhận được ghi.
        var tol = Tolerance.TotalSeconds;
        if (job.Direction == SyncDirection.Upload) return (ta - tb).TotalSeconds > tol ? 1 : 0;
        return (tb - ta).TotalSeconds > tol ? -1 : 0;
    }

    public static List<TransferItem> ToBucketTransfers(S3Service source, S3Service dest, SyncJobDefinition job, SyncPlan plan)
    {
        var items = new List<TransferItem>();
        var group = "Sync " + job;
        foreach (var a in plan.Actions)
        {
            if (a.Type == SyncActionType.CopyToDest)
                items.Add(new CopyItem(source, job.SourceBucket, a.SourceKey, dest, job.Bucket, a.Key, a.Size) { Group = group });
            else if (a.Type == SyncActionType.CopyToSource)
                items.Add(new CopyItem(dest, job.Bucket, a.Key, source, job.SourceBucket, a.SourceKey, a.Size) { Group = group });
        }
        var delDest = plan.Actions.Where(a => a.Type == SyncActionType.DeleteDest).Select(a => a.Key).ToList();
        if (delDest.Count > 0)
            items.Add(new ActionItem($"Xoá {delDest.Count} object thừa ở đích", $"{job.Bucket}/{job.Prefix}", async (p, ct) =>
                await dest.DeleteKeysAsync(job.Bucket, delDest.Select(k => new Amazon.S3.Model.KeyVersion { Key = k }), p, ct)) { Group = group });
        var delSrc = plan.Actions.Where(a => a.Type == SyncActionType.DeleteSource).Select(a => a.SourceKey).ToList();
        if (delSrc.Count > 0)
            items.Add(new ActionItem($"Xoá {delSrc.Count} object thừa ở nguồn", $"{job.SourceBucket}/{job.SourcePrefix}", async (p, ct) =>
                await source.DeleteKeysAsync(job.SourceBucket, delSrc.Select(k => new Amazon.S3.Model.KeyVersion { Key = k }), p, ct)) { Group = group });
        var folders = plan.Actions.Where(a => a.Type is SyncActionType.CreateDestFolder or SyncActionType.CreateSourceFolder).ToList();
        if (folders.Count > 0)
            items.Add(new ActionItem($"Tạo {folders.Count} thư mục rỗng", job.Bucket, async (_, ct) =>
            {
                foreach (var f in folders)
                {
                    if (f.Type == SyncActionType.CreateDestFolder) await dest.CreateFolderAsync(job.Bucket, f.Key, ct);
                    else await source.CreateFolderAsync(job.SourceBucket, f.SourceKey, ct);
                }
            }) { Group = group });
        return items;
    }

    private static UploadOptions WithJobFlags(UploadOptions o, SyncJobDefinition job)
    {
        if (job.Compress) o.Compress = true;
        if (job.Encrypt) o.Encrypt = true;
        return o;
    }

    /// <summary>Biến kế hoạch thành các mục trong hàng đợi.</summary>
    public static List<TransferItem> ToTransfers(S3Service svc, SyncJobDefinition job, SyncPlan plan, AppSettings settings)
    {
        var items = new List<TransferItem>();
        var group = "Sync " + job;
        foreach (var a in plan.Actions)
        {
            switch (a.Type)
            {
                case SyncActionType.Upload:
                    items.Add(new UploadItem(svc, a.LocalPath, job.Bucket, a.Key)
                    {
                        Group = group,
                        Options = WithJobFlags(UploadOptions.Resolve(settings.UploadRules, job.Bucket, a.RelativePath, a.LocalPath, a.Key, a.Size), job),
                    });
                    break;
                case SyncActionType.Download:
                    items.Add(new DownloadItem(svc, job.Bucket, a.Key, a.LocalPath, a.Size) { Group = group });
                    break;
            }
        }
        var deletesRemote = plan.Actions.Where(a => a.Type == SyncActionType.DeleteRemote).Select(a => a.Key).ToList();
        if (deletesRemote.Count > 0)
            items.Add(new ActionItem($"Xoá {deletesRemote.Count} object thừa", $"{job.Bucket}/{job.Prefix}", async (p, ct) =>
                await svc.DeleteKeysAsync(job.Bucket, deletesRemote.Select(k => new Amazon.S3.Model.KeyVersion { Key = k }), p, ct)) { Group = group });
        var deletesLocal = plan.Actions.Where(a => a.Type == SyncActionType.DeleteLocal).Select(a => a.LocalPath).ToList();
        if (deletesLocal.Count > 0)
            items.Add(new ActionItem($"Xoá {deletesLocal.Count} file thừa ở máy", job.LocalFolder, (p, ct) =>
            {
                foreach (var f in deletesLocal) { ct.ThrowIfCancellationRequested(); File.Delete(f); }
                p.Report($"Đã xoá {deletesLocal.Count} file");
                return Task.CompletedTask;
            }) { Group = group });
        var folders = plan.Actions.Where(a => a.Type is SyncActionType.CreateRemoteFolder or SyncActionType.CreateLocalFolder).ToList();
        if (folders.Count > 0)
            items.Add(new ActionItem($"Tạo {folders.Count} thư mục rỗng", job.Bucket, async (p, ct) =>
            {
                foreach (var f in folders)
                {
                    if (f.Type == SyncActionType.CreateRemoteFolder) await svc.CreateFolderAsync(job.Bucket, f.Key, ct);
                    else Directory.CreateDirectory(f.LocalPath);
                }
            }) { Group = group });
        return items;
    }
}
