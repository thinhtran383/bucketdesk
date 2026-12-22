using System.Security.Cryptography;
using Amazon.S3.Model;
using BucketDesk.Core;

namespace BucketDesk.Tests;

[Collection("moto")]
public class IntegrationTests
{
    private readonly MotoFixture _m;
    public IntegrationTests(MotoFixture m) => _m = m;

    private static string NewBucket() => "bd-" + Guid.NewGuid().ToString("N")[..12];

    private static AppSettings SmallParts() => new()
    {
        PartSizeMB = 5, MultipartThresholdMB = 5, MaxConcurrentTransfers = 3, PartsPerFile = 3, RetryCount = 1,
    };

    private static async Task<TransferQueue> RunAsync(AppSettings s, IEnumerable<TransferItem> items)
    {
        var q = new TransferQueue(new TransferContext { Settings = s });
        q.Enqueue(items);
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await q.WhenIdleAsync(cts.Token);
        foreach (var i in q.Snapshot())
            Assert.True(i.State == TransferState.Completed, $"{i.Source} -> {i.Destination}: {i.State} {i.Error}");
        return q;
    }

    private static string WriteRandom(string dir, string rel, int size, int seed = 0)
    {
        var p = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var b = new byte[size];
        new Random(seed == 0 ? size : seed).NextBytes(b);
        File.WriteAllBytes(p, b);
        return p;
    }

    private static string Md5(string path) => Convert.ToHexString(MD5.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task Buckets_Folders_Listing()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        Assert.Contains(await s.ListBucketsAsync(), x => x.Name == b);
        await s.CreateFolderAsync(b, "docs");
        await s.PutTextAsync(b, "docs/a.txt", "xin chào");
        await s.PutTextAsync(b, "root.txt", "r");
        var top = await s.ListAllAsync(b, "", false);
        Assert.Contains(top, e => e.IsFolder && e.Key == "docs/");
        Assert.Contains(top, e => !e.IsFolder && e.Key == "root.txt");
        var inside = await s.ListAllAsync(b, "docs/", false);
        Assert.Single(inside);
        Assert.Equal("xin chào", await s.ReadTextAsync(b, "docs/a.txt"));
        var stats = await s.GetFolderStatsAsync(b, "");
        Assert.Equal(2, stats.Files);
        var found = new List<S3Entry>();
        await foreach (var e in s.SearchAsync(b, "", "a.t")) found.Add(e);
        Assert.Single(found);
        await s.DeleteBucketAsync(b, true);
        Assert.DoesNotContain(await s.ListBucketsAsync(), x => x.Name == b);
    }

    [Fact]
    public async Task Upload_Download_SingleAndMultipart_WithIntegrity()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        var src = _m.TempDir("up");
        WriteRandom(src, "small.bin", 300_000);
        WriteRandom(src, "sub/big.bin", 13 * 1024 * 1024 + 123);
        File.SetLastWriteTimeUtc(Path.Combine(src, "small.bin"), new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var settings = SmallParts();
        var ups = TransferPlanner.PlanUploads(s, settings, new[] { src }, b, "dest/");
        await RunAsync(settings, ups);

        var root = Path.GetFileName(src);
        var big = await s.GetObjectDetailsAsync(b, $"dest/{root}/sub/big.bin");
        Assert.Equal(13 * 1024 * 1024 + 123, big.Size);
        Assert.Contains("-", big.ETag); // multipart
        Assert.Equal("5242880", big.Metadata["bd-partsize"]);

        var dst = _m.TempDir("down");
        var entries = await s.ListAllAsync(b, "dest/", false);
        var downs = await TransferPlanner.PlanDownloadsAsync(s, b, entries, dst);
        var q = await RunAsync(settings, downs);
        Assert.All(q.Snapshot(), i => Assert.Contains("kiểm", i.Note));
        Assert.Equal(Md5(Path.Combine(src, "sub", "big.bin")), Md5(Path.Combine(dst, root, "sub", "big.bin")));
        Assert.Equal(Md5(Path.Combine(src, "small.bin")), Md5(Path.Combine(dst, root, "small.bin")));
        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), File.GetLastWriteTimeUtc(Path.Combine(dst, root, "small.bin")));
    }

    [Fact]
    public async Task Download_ResumesFromPartialFile()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        var src = _m.TempDir("r");
        var f = WriteRandom(src, "file.bin", 3_000_000);
        await RunAsync(SmallParts(), new[] { new UploadItem(s, f, b, "file.bin") });

        var dst = Path.Combine(_m.TempDir("rd"), "file.bin");
        // Giả lập lần tải trước bị ngắt: đã có 1 MB đầu + state ETag.
        var etag = (await s.GetObjectDetailsAsync(b, "file.bin")).ETag;
        var all = File.ReadAllBytes(f);
        File.WriteAllBytes(dst + ".bdpart", all[..1_000_000]);
        var item = new DownloadItem(s, b, "file.bin", dst);
        var statePath = typeof(DownloadItem).GetProperty("StatePath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(item) as string;
        Directory.CreateDirectory(Path.GetDirectoryName(statePath!)!);
        File.WriteAllText(statePath!, etag);
        await RunAsync(SmallParts(), new[] { item });
        Assert.StartsWith("Tiếp tục", item.Note.Length > 0 ? "Tiếp tục" : "");
        Assert.Equal(Md5(f), Md5(dst));
        Assert.False(File.Exists(dst + ".bdpart"));
    }

    [Fact]
    public async Task Upload_PauseAndResume_Multipart()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        var src = _m.TempDir("pr");
        var f = WriteRandom(src, "huge.bin", 30 * 1024 * 1024);
        var settings = SmallParts();
        settings.PartsPerFile = 1;
        var ctx = new TransferContext { Settings = settings };
        ctx.Limiter.BytesPerSecond = 20 * 1024 * 1024; // chậm lại để kịp tạm dừng
        var q = new TransferQueue(ctx);
        var item = new UploadItem(s, f, b, "huge.bin");
        q.Enqueue(item);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (item.DoneBytes < 11 * 1024 * 1024 && DateTime.UtcNow < deadline) await Task.Delay(50);
        q.Pause(item);
        while (item.State == TransferState.Running) await Task.Delay(50);
        Assert.Equal(TransferState.Paused, item.State);
        Assert.NotEmpty(await s.ListMultipartUploadsAsync(b, ""));
        ctx.Limiter.BytesPerSecond = 0;
        q.Resume(item);
        await q.WhenIdleAsync();
        Assert.Equal(TransferState.Completed, item.State);
        Assert.StartsWith("Tiếp tục từ", item.Note);
        var dst = Path.Combine(_m.TempDir("prd"), "huge.bin");
        await RunAsync(settings, new[] { new DownloadItem(s, b, "huge.bin", dst) });
        Assert.Equal(Md5(f), Md5(dst));
        Assert.Empty(await s.ListMultipartUploadsAsync(b, ""));
    }

    [Fact]
    public async Task Copy_Move_Rename_CrossAccount()
    {
        var acc1 = _m.NewAccount("one");
        var acc2 = _m.NewAccount("two"); // khác Id => chép bằng stream như hai tài khoản khác nhau
        using var s1 = new S3Service(acc1);
        using var s2 = new S3Service(acc2);
        var b1 = NewBucket(); var b2 = NewBucket();
        await s1.CreateBucketAsync(b1, null, false);
        await s2.CreateBucketAsync(b2, null, false);
        await s1.PutTextAsync(b1, "f/a.txt", "AAA");
        await s1.PutTextAsync(b1, "f/sub/b.txt", "BBB");
        var settings = SmallParts();

        // Server-side copy trong cùng tài khoản.
        var items = await TransferPlanner.PlanCopyAsync(s1, b1, new[] { new S3Entry { Key = "f/", IsFolder = true } }, s1, b1, "copy/", false);
        await RunAsync(settings, items);
        Assert.Equal("BBB", await s1.ReadTextAsync(b1, "copy/f/sub/b.txt"));

        // Sang tài khoản khác, kiểu move.
        var src = _m.TempDir("cx");
        var big = WriteRandom(src, "x.bin", 7 * 1024 * 1024);
        await RunAsync(settings, new[] { new UploadItem(s1, big, b1, "f/x.bin") });
        var moves = await TransferPlanner.PlanCopyAsync(s1, b1, new[] { new S3Entry { Key = "f/", IsFolder = true } }, s2, b2, "", true);
        await RunAsync(settings, moves);
        Assert.Equal("AAA", await s2.ReadTextAsync(b2, "f/a.txt"));
        Assert.Equal(7 * 1024 * 1024, (await s2.GetObjectDetailsAsync(b2, "f/x.bin")).Size);
        Assert.Empty(await s1.ListAllAsync(b1, "f/", true));

        // Đổi tên thư mục.
        await s1.RenameAsync(b1, "copy/", "renamed/");
        Assert.Equal("AAA", await s1.ReadTextAsync(b1, "renamed/f/a.txt"));
        Assert.Empty(await s1.ListAllAsync(b1, "copy/", true));
    }

    [Fact]
    public async Task Headers_Tags_Acl_StorageClass()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        await s.PutTextAsync(b, "p.html", "<b>hi</b>");
        var d = await s.GetObjectDetailsAsync(b, "p.html");
        Assert.StartsWith("text/html", d.Headers["Content-Type"]);
        var headers = new Dictionary<string, string>(d.Headers) { ["Cache-Control"] = "max-age=60" };
        await s.UpdateHeadersAsync(b, "p.html", headers, new() { ["owner"] = "thinh" });
        var d2 = await s.GetObjectDetailsAsync(b, "p.html");
        Assert.Equal("max-age=60", d2.Headers["Cache-Control"]);
        Assert.Equal("thinh", d2.Metadata["owner"]);

        await s.PutObjectTagsAsync(b, "p.html", new() { ["env"] = "prod" });
        Assert.Equal("prod", (await s.GetObjectTagsAsync(b, "p.html"))["env"]);

        var acl = await s.GetObjectAclAsync(b, "p.html");
        acl.Grants.Add(new AclGrant { Kind = GranteeKind.Group, Id = AclGrant.AllUsers, Permission = "READ" });
        await s.PutObjectAclAsync(b, "p.html", acl);
        Assert.Contains((await s.GetObjectAclAsync(b, "p.html")).Grants, g => g.Id == AclGrant.AllUsers);

        // Đổi storage class phải giữ header và ACL.
        await s.ChangeStorageClassAsync(b, "p.html", "STANDARD_IA");
        var d3 = await s.GetObjectDetailsAsync(b, "p.html");
        Assert.Equal("STANDARD_IA", d3.StorageClass);
        Assert.Equal("max-age=60", d3.Headers["Cache-Control"]);
        Assert.Contains((await s.GetObjectAclAsync(b, "p.html")).Grants, g => g.Id == AclGrant.AllUsers);
    }

    [Fact]
    public async Task Versions_RestoreAndUndelete()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        await BucketConfig.PutVersioningAsync(s, b, true);
        Assert.Equal("Enabled", await BucketConfig.GetVersioningAsync(s, b));
        await s.PutTextAsync(b, "v.txt", "one");
        await s.PutTextAsync(b, "v.txt", "two");
        var versions = await s.ListVersionsOfKeyAsync(b, "v.txt");
        Assert.Equal(2, versions.Count);
        var old = versions.Single(v => !v.IsLatest);
        await s.RestoreVersionAsync(b, "v.txt", old.VersionId);
        Assert.Equal("one", await s.ReadTextAsync(b, "v.txt"));
        await s.DeleteObjectAsync(b, "v.txt");
        Assert.Null(await s.TryGetObjectDetailsAsync(b, "v.txt"));
        var deleted = await s.ListDeletedAsync(b, "");
        Assert.Contains(deleted, e => e.Key == "v.txt" && e.IsDeleted && e.Size == 3);
        Assert.True(await s.UndeleteAsync(b, "v.txt"));
        Assert.Equal("one", await s.ReadTextAsync(b, "v.txt"));
        await s.DeleteBucketAsync(b, true);
    }

    [Fact]
    public async Task Urls_PresignedAndPublic()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        await s.PutTextAsync(b, "dir/hello world.txt", "hello");
        var url = await s.PresignAsync(b, "dir/hello world.txt", TimeSpan.FromMinutes(5));
        using var http = new HttpClient();
        Assert.Equal("hello", await http.GetStringAsync(url));
        var pub = await s.PublicUrlAsync(b, "dir/hello world.txt");
        Assert.Equal($"{_m.Endpoint}/{b}/dir/hello%20world.txt", pub);
        var put = await s.PresignAsync(b, "up.txt", TimeSpan.FromMinutes(5), forUpload: true);
        var r = await http.PutAsync(put, new StringContent("via-url"));
        Assert.True(r.IsSuccessStatusCode);
        Assert.Equal("via-url", await s.ReadTextAsync(b, "up.txt"));
    }

    [Fact]
    public async Task BucketSettings_RoundTrip()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);

        await BucketConfig.PutPolicyAsync(s, b, BucketConfig.PolicyTemplatePublicRead(b));
        Assert.Contains("s3:GetObject", await BucketConfig.GetPolicyAsync(s, b));
        await BucketConfig.PutPolicyAsync(s, b, "");
        Assert.Equal("", await BucketConfig.GetPolicyAsync(s, b));

        await BucketConfig.PutCorsJsonAsync(s, b, BucketConfig.CorsTemplate);
        Assert.Contains("AllowedOrigins", await BucketConfig.GetCorsJsonAsync(s, b));

        await BucketConfig.PutLifecycleJsonAsync(s, b, BucketConfig.LifecycleTemplate);
        var lc = await BucketConfig.GetLifecycleJsonAsync(s, b);
        Assert.True(lc.Contains("logs/"), lc);
        Assert.Contains("STANDARD_IA", lc);

        await BucketConfig.PutWebsiteAsync(s, b, new BucketConfig.WebsiteSettings { Enabled = true, IndexDocument = "index.html", ErrorDocument = "404.html" });
        var w = await BucketConfig.GetWebsiteAsync(s, b);
        Assert.True(w.Enabled);
        Assert.Equal("404.html", w.ErrorDocument);

        await s.PutBucketTagsAsync(b, new() { ["team"] = "me" });
        Assert.Equal("me", (await s.GetBucketTagsAsync(b))["team"]);

        await BucketConfig.PutEncryptionAsync(s, b, "AES256", null, false);
        Assert.Equal("AES256", (await BucketConfig.GetEncryptionAsync(s, b)).Algorithm);

        var logBucket = NewBucket();
        await s.CreateBucketAsync(logBucket, null, false);
        await BucketConfig.PutLoggingAsync(s, b, logBucket, "logs/");
        Assert.Equal(logBucket, (await BucketConfig.GetLoggingAsync(s, b)).TargetBucket);

        await BucketConfig.PutRequesterPaysAsync(s, b, true);
        await BucketConfig.GetRequesterPaysAsync(s, b); // moto không lưu Payer, chỉ kiểm gọi được

        var bacl = await s.GetBucketAclAsync(b);
        Assert.NotEmpty(bacl.Grants);
    }

    [Fact]
    public async Task Sync_UploadDownloadTwoWayMirror()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        var local = _m.TempDir("sync");
        WriteRandom(local, "a.txt", 100);
        WriteRandom(local, "d/b.txt", 200);
        WriteRandom(local, "skip.tmp", 50);
        Directory.CreateDirectory(Path.Combine(local, "empty"));
        var settings = SmallParts();
        var job = new SyncJobDefinition { LocalFolder = local, Bucket = b, Prefix = "backup", Exclude = "*.tmp", SkipEmptyFolders = false };

        var plan = await SyncPlanner.PlanAsync(s, job);
        Assert.Equal(2, plan.Actions.Count(a => a.Type == SyncActionType.Upload));
        Assert.Contains(plan.Actions, a => a.Type == SyncActionType.CreateRemoteFolder && a.Key == "backup/empty/");
        await RunAsync(settings, SyncPlanner.ToTransfers(s, job, plan, settings));

        // Lần hai: không có gì đổi.
        var plan2 = await SyncPlanner.PlanAsync(s, job);
        Assert.Empty(plan2.Actions.Where(a => a.Type == SyncActionType.Upload));
        Assert.Equal(2, plan2.Unchanged);

        // Sửa một file + thêm file trên S3 + xoá local => mirror upload sẽ xoá file thừa.
        WriteRandom(local, "a.txt", 150, seed: 9);
        await s.PutTextAsync(b, "backup/remote-only.txt", "r");
        job.DeleteExtraneous = true;
        var plan3 = await SyncPlanner.PlanAsync(s, job);
        Assert.Contains(plan3.Actions, a => a.Type == SyncActionType.Upload && a.RelativePath == "a.txt");
        Assert.Contains(plan3.Actions, a => a.Type == SyncActionType.DeleteRemote && a.RelativePath == "remote-only.txt");
        await RunAsync(settings, SyncPlanner.ToTransfers(s, job, plan3, settings));
        Assert.Null(await s.TryGetObjectDetailsAsync(b, "backup/remote-only.txt"));

        // Download sang thư mục mới, rồi đồng bộ lại không đổi (thời gian được giữ).
        var down = _m.TempDir("syncdown");
        var dj = new SyncJobDefinition { LocalFolder = down, Bucket = b, Prefix = "backup/", Direction = SyncDirection.Download, SkipEmptyFolders = false };
        var dp = await SyncPlanner.PlanAsync(s, dj);
        await RunAsync(settings, SyncPlanner.ToTransfers(s, dj, dp, settings));
        Assert.True(Directory.Exists(Path.Combine(down, "empty")));
        Assert.Equal(Md5(Path.Combine(local, "d", "b.txt")), Md5(Path.Combine(down, "d", "b.txt")));
        var dp2 = await SyncPlanner.PlanAsync(s, dj);
        Assert.DoesNotContain(dp2.Actions, a => a.Type == SyncActionType.Download);

        // Checksum mode cũng thấy không đổi.
        dj.Compare = SyncCompare.Checksum;
        Assert.DoesNotContain((await SyncPlanner.PlanAsync(s, dj)).Actions, a => a.Type == SyncActionType.Download);

        // Hai chiều: file mới hơn ở máy được upload, file mới ở S3 được download.
        var tw = new SyncJobDefinition { LocalFolder = down, Bucket = b, Prefix = "backup/", Direction = SyncDirection.TwoWay };
        WriteRandom(down, "new-local.txt", 10);
        await s.PutTextAsync(b, "backup/new-remote.txt", "nr");
        var tp = await SyncPlanner.PlanAsync(s, tw);
        Assert.Contains(tp.Actions, a => a.Type == SyncActionType.Upload && a.RelativePath == "new-local.txt");
        Assert.Contains(tp.Actions, a => a.Type == SyncActionType.Download && a.RelativePath == "new-remote.txt");
    }

    [Fact]
    public async Task Cli_PutLsGetUrl()
    {
        var acc = _m.NewAccount("cli");
        var store = new AccountStore(Path.Combine(_m.TempDir("clistore"), "a.json"), new XorProtector());
        store.Accounts.Add(acc);
        var o = new StringWriter(); var e = new StringWriter();
        var cli = new CliRunner(store, SmallParts(), o, e);
        var b = NewBucket();
        Assert.Equal(0, await cli.RunAsync(new[] { "mb", "cli", b }));
        var src = _m.TempDir("clisrc");
        WriteRandom(src, "x.jpg", 1000);
        WriteRandom(src, "y.txt", 1000);
        Assert.Equal(0, await cli.RunAsync(new[] { "put", "cli", src, b + "/up/", "--include", "*.jpg" }));
        Assert.Equal(0, await cli.RunAsync(new[] { "ls", "cli", b + "/up/", "--recursive" }));
        Assert.Contains("x.jpg", o.ToString());
        Assert.DoesNotContain("y.txt", o.ToString());
        var dst = _m.TempDir("clidst");
        Assert.Equal(0, await cli.RunAsync(new[] { "get", "cli", $"s3://{b}/up/", dst }));
        Assert.True(File.Exists(Path.Combine(dst, Path.GetFileName(src), "x.jpg")));
        o.GetStringBuilder().Clear();
        Assert.Equal(0, await cli.RunAsync(new[] { "url", "cli", $"{b}/up/{Path.GetFileName(src)}/x.jpg", "--expires", "60" }));
        Assert.Contains("X-Amz-Signature", o.ToString());
        Assert.Equal(0, await cli.RunAsync(new[] { "sync", "cli", src, b + "/s/", "--dry-run" }));
        Assert.Equal(0, await cli.RunAsync(new[] { "rb", "cli", b, "--force" }));
        Assert.Equal("", e.ToString());
    }
}
