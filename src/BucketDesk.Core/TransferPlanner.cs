namespace BucketDesk.Core;

/// <summary>Biến lựa chọn của người dùng (file/thư mục, object/prefix) thành các mục trong hàng đợi.</summary>
public static class TransferPlanner
{
    public static List<TransferItem> PlanUploads(S3Service svc, AppSettings settings, IEnumerable<string> localPaths,
        string bucket, string destPrefix, WildcardFilter? filter = null, string group = "", bool forceCompress = false, bool forceEncrypt = false)
    {
        var items = PlanUploadsCore(svc, settings, localPaths, bucket, destPrefix, filter, group);
        foreach (var u in items.OfType<UploadItem>())
        {
            if (forceCompress) u.Options.Compress = true;
            if (forceEncrypt) u.Options.Encrypt = true;
        }
        return items;
    }

    private static List<TransferItem> PlanUploadsCore(S3Service svc, AppSettings settings, IEnumerable<string> localPaths,
        string bucket, string destPrefix, WildcardFilter? filter, string group)
    {
        var items = new List<TransferItem>();
        var emptyDirs = new List<string>();
        destPrefix = KeyPath.AsFolder(destPrefix);
        foreach (var p in localPaths)
        {
            if (File.Exists(p))
            {
                var name = Path.GetFileName(p);
                if (filter != null && !filter.IsMatch(name)) continue;
                items.Add(MakeUpload(svc, settings, p, bucket, destPrefix + name, name, group));
            }
            else if (Directory.Exists(p))
            {
                var dirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(p));
                var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var f in Directory.EnumerateFiles(p, "*", opts))
                {
                    var rel = dirName + "/" + Path.GetRelativePath(p, f).Replace('\\', '/');
                    if (filter != null && !filter.IsMatch(rel)) continue;
                    items.Add(MakeUpload(svc, settings, f, bucket, destPrefix + rel, rel, group));
                }
                foreach (var d in Directory.EnumerateDirectories(p, "*", opts).Prepend(p))
                    if (!Directory.EnumerateFileSystemEntries(d).Any())
                    {
                        var rel = d == p ? dirName + "/" : dirName + "/" + Path.GetRelativePath(p, d).Replace('\\', '/') + "/";
                        emptyDirs.Add(destPrefix + rel);
                    }
            }
        }
        if (emptyDirs.Count > 0 && (filter == null || filter.IsEmpty))
            items.Add(new ActionItem($"Tạo {emptyDirs.Count} thư mục rỗng", bucket, async (_, ct) =>
            {
                foreach (var d in emptyDirs) await svc.CreateFolderAsync(bucket, d, ct);
            }) { Group = group });
        return items;
    }

    private static UploadItem MakeUpload(S3Service svc, AppSettings settings, string file, string bucket, string key, string rel, string group) =>
        new(svc, file, bucket, key)
        {
            Group = group,
            Options = UploadOptions.Resolve(settings.UploadRules, bucket, rel, file, key, SafeLength(file)),
        };

    private static long SafeLength(string f) { try { return new FileInfo(f).Length; } catch { return 0; } }

    public static async Task<List<TransferItem>> PlanDownloadsAsync(S3Service svc, string bucket, IEnumerable<S3Entry> entries,
        string localDir, WildcardFilter? filter = null, string group = "", CancellationToken ct = default)
    {
        var items = new List<TransferItem>();
        foreach (var e in entries)
        {
            if (!e.IsFolder)
            {
                if (filter != null && !filter.IsMatch(e.Name)) continue;
                items.Add(new DownloadItem(svc, bucket, e.Key, Path.Combine(localDir, KeyPath.ToLocalRelative(e.Name)), e.Size) { Group = group });
                continue;
            }
            var baseName = KeyPath.Name(e.Key);
            var root = Path.Combine(localDir, KeyPath.ToLocalRelative(baseName));
            Directory.CreateDirectory(root);
            foreach (var o in await svc.ListAllAsync(bucket, KeyPath.AsFolder(e.Key), true, ct))
            {
                var rel = o.Key[KeyPath.AsFolder(e.Key).Length..];
                if (o.IsFolder) { Directory.CreateDirectory(Path.Combine(root, KeyPath.ToLocalRelative(rel))); continue; }
                if (filter != null && !filter.IsMatch(baseName + "/" + rel)) continue;
                items.Add(new DownloadItem(svc, bucket, o.Key, Path.Combine(root, KeyPath.ToLocalRelative(rel)), o.Size) { Group = group });
            }
        }
        return items;
    }

    public static async Task<List<TransferItem>> PlanCopyAsync(S3Service src, string srcBucket, IEnumerable<S3Entry> entries,
        S3Service dst, string dstBucket, string dstPrefix, bool move, string group = "", CancellationToken ct = default)
    {
        dstPrefix = KeyPath.AsFolder(dstPrefix);
        var items = new List<TransferItem>();
        var folderMarkers = new List<string>();
        foreach (var e in entries)
        {
            if (!e.IsFolder)
            {
                items.Add(new CopyItem(src, srcBucket, e.Key, dst, dstBucket, dstPrefix + e.Name, e.Size) { DeleteSource = move, Group = group });
                continue;
            }
            var folder = KeyPath.AsFolder(e.Key);
            if (srcBucket == dstBucket && src.Account.Id == dst.Account.Id && (dstPrefix + KeyPath.Name(folder) + "/").StartsWith(folder))
                throw new InvalidOperationException("Không thể chép một thư mục vào chính nó.");
            foreach (var o in await src.ListAllAsync(srcBucket, folder, true, ct))
            {
                var dkey = dstPrefix + KeyPath.Name(folder) + "/" + o.Key[folder.Length..];
                if (o.IsFolder) { folderMarkers.Add(dkey); if (move) folderMarkers.Add("\u0000" + o.Key); continue; }
                items.Add(new CopyItem(src, srcBucket, o.Key, dst, dstBucket, dkey, o.Size) { DeleteSource = move, Group = group });
            }
            folderMarkers.Add(dstPrefix + KeyPath.Name(folder) + "/");
            if (move) folderMarkers.Add("\u0000" + folder); // đánh dấu xoá marker nguồn
        }
        if (folderMarkers.Count > 0)
            items.Add(new ActionItem("Tạo thư mục đích", $"{dstBucket}/{dstPrefix}", async (_, ct2) =>
            {
                foreach (var m in folderMarkers)
                {
                    if (m.StartsWith('\u0000'))
                    {
                        try { await src.DeleteObjectAsync(srcBucket, m[1..], null, ct2); } catch { }
                    }
                    else if (await dst.TryGetObjectDetailsAsync(dstBucket, m, ct2) == null &&
                             !(await dst.ListAllAsync(dstBucket, m, false, ct2)).Any())
                        await dst.CreateFolderAsync(dstBucket, m, ct2);
                }
            }) { Group = group });
        return items;
    }
}
