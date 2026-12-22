using System.Text;

namespace BucketDesk.Core;

/// <summary>Dòng lệnh: bucketdesk.exe &lt;lệnh&gt; ... (dùng chung lõi với giao diện).</summary>
public sealed class CliRunner
{
    private readonly AccountStore _store;
    private readonly AppSettings _settings;
    private readonly TextWriter _out;
    private readonly TextWriter _err;
    private readonly Keyring? _keyring;

    public CliRunner(AccountStore store, AppSettings settings, TextWriter output, TextWriter error, Keyring? keyring = null)
    {
        _store = store; _settings = settings; _out = output; _err = error; _keyring = keyring;
    }

    public const string Help = """
        BucketDesk - dòng lệnh
          bucketdesk accounts
          bucketdesk ls   <tài khoản> [bucket[/prefix]] [--recursive]
          bucketdesk get  <tài khoản> <bucket/key|bucket/prefix/> <thư mục máy> [--include mẫu] [--exclude mẫu] [--dry-run]
          bucketdesk put  <tài khoản> <file|thư mục> <bucket/prefix/> [--include mẫu] [--exclude mẫu] [--compress] [--encrypt] [--dry-run]
          bucketdesk sync <tài khoản> <thư mục máy> <bucket/prefix/> [--direction up|down|both] [--delete]
                          [--compare time|size|md5] [--include mẫu] [--exclude mẫu] [--compress] [--encrypt] [--dry-run]
          bucketdesk sync-buckets <tk nguồn> <bucket/prefix/> <tk đích> <bucket/prefix/> [--direction up|down|both]
                          [--delete] [--compare time|size|md5] [--include mẫu] [--exclude mẫu] [--dry-run]
          bucketdesk keep <tài khoản> <bucket/prefix/> <file danh sách key> [--export xoa.csv] [--delete] [--all-versions]
                          (giữ object có key trong danh sách; không có --delete thì chỉ báo cáo)
          bucketdesk url  <tài khoản> <bucket/key> [--expires giây] [--unsigned]
          bucketdesk rm   <tài khoản> <bucket/key|bucket/prefix/> [--recursive]
          bucketdesk mb   <tài khoản> <bucket> [--region r]
          bucketdesk rb   <tài khoản> <bucket> [--force]
        Mẫu lọc: "*.jpg;*.png", "logs/**". Tài khoản: tên hoặc Id như trong ứng dụng.
        """;

    private sealed class Args
    {
        public List<string> Pos { get; } = new();
        public Dictionary<string, string> Opt { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool Has(string n) => Opt.ContainsKey(n);
        public string? Get(string n) => Opt.TryGetValue(n, out var v) ? v : null;
    }

    private static Args Parse(string[] argv)
    {
        var a = new Args();
        var flags = new HashSet<string> { "recursive", "dry-run", "delete", "unsigned", "force", "compress", "encrypt", "all-versions" };
        for (var i = 0; i < argv.Length; i++)
        {
            if (argv[i].StartsWith("--"))
            {
                var name = argv[i][2..];
                if (flags.Contains(name)) a.Opt[name] = "1";
                else a.Opt[name] = i + 1 < argv.Length ? argv[++i] : "";
            }
            else a.Pos.Add(argv[i]);
        }
        return a;
    }

    public async Task<int> RunAsync(string[] argv, CancellationToken ct = default)
    {
        if (argv.Length == 0 || argv[0] is "help" or "--help" or "-h" or "/?") { _out.WriteLine(Help); return 0; }
        var cmd = argv[0].ToLowerInvariant();
        var a = Parse(argv[1..]);
        try
        {
            if (cmd == "accounts")
            {
                foreach (var acc in _store.Accounts) _out.WriteLine($"{acc.Name}\t{acc.Provider}\t{acc.Id}");
                return 0;
            }
            if (a.Pos.Count < 1) throw new ArgumentException("Thiếu tên tài khoản.");
            var account = _store.Find(a.Pos[0]) ?? throw new ArgumentException($"Không có tài khoản '{a.Pos[0]}'.");
            using var svc = new S3Service(account);
            if (cmd == "sync-buckets") return await SyncBucketsAsync(svc, a, ct);
            return cmd switch
            {
                "ls" => await LsAsync(svc, a, ct),
                "get" => await GetAsync(svc, a, ct),
                "put" => await PutAsync(svc, a, ct),
                "sync" => await SyncAsync(svc, a, ct),
                "url" => await UrlAsync(svc, a, ct),
                "keep" => await KeepAsync(svc, a, ct),
                "rm" => await RmAsync(svc, a, ct),
                "mb" => await MbAsync(svc, a, ct),
                "rb" => await RbAsync(svc, a, ct),
                _ => throw new ArgumentException($"Lệnh không rõ: {cmd}"),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _err.WriteLine("Lỗi: " + (ex is Amazon.S3.AmazonS3Exception ? TransferQueue.Describe(ex) : ex.Message));
            return ex is ArgumentException ? 2 : 1;
        }
    }

    private static string Need(Args a, int i, string what) => a.Pos.Count > i ? a.Pos[i] : throw new ArgumentException("Thiếu " + what + ".");

    private async Task<int> LsAsync(S3Service svc, Args a, CancellationToken ct)
    {
        if (a.Pos.Count < 2)
        {
            foreach (var b in await svc.ListBucketsAsync(ct)) _out.WriteLine($"{b.Created:yyyy-MM-dd HH:mm}  {b.Name}");
            return 0;
        }
        var (bucket, prefix) = KeyPath.SplitUri(a.Pos[1]);
        await foreach (var page in svc.ListAsync(bucket, prefix, a.Has("recursive"), ct))
            foreach (var e in page)
                _out.WriteLine(e.IsFolder ? $"{"",19}  {"DIR",12}  {e.Key}" : $"{e.LastModified:yyyy-MM-dd HH:mm:ss}  {e.Size,12}  {e.Key}");
        return 0;
    }

    private async Task<int> RunQueueAsync(List<TransferItem> items, bool dryRun, CancellationToken ct)
    {
        if (dryRun)
        {
            foreach (var i in items) _out.WriteLine($"[thử] {i.Kind}: {i.Source} -> {i.Destination}");
            _out.WriteLine($"{items.Count} mục (chạy thử, không thay đổi gì).");
            return 0;
        }
        var ctx = new TransferContext { Settings = _settings, Log = s => _out.WriteLine(s), Keyring = _keyring };
        ctx.Limiter.BytesPerSecond = _settings.BandwidthLimitKBps * 1024L;
        var q = new TransferQueue(ctx);
        q.Enqueue(items);
        await q.WhenIdleAsync(ct);
        var failed = q.Snapshot().Count(i => i.State == TransferState.Failed);
        _out.WriteLine($"Hoàn tất: {q.Snapshot().Count(i => i.State == TransferState.Completed)} xong, {failed} lỗi.");
        return failed == 0 ? 0 : 1;
    }

    private async Task<int> GetAsync(S3Service svc, Args a, CancellationToken ct)
    {
        var (bucket, key) = KeyPath.SplitUri(Need(a, 1, "bucket/key"));
        var dest = Need(a, 2, "thư mục đích");
        var filter = new WildcardFilter(a.Get("include"), a.Get("exclude"));
        Directory.CreateDirectory(dest);
        List<S3Entry> entries;
        if (key.Length == 0 || key.EndsWith('/'))
            entries = await svc.ListAllAsync(bucket, key, false, ct);
        else
        {
            var d = await svc.GetObjectDetailsAsync(bucket, key, null, ct);
            entries = new() { new S3Entry { Key = key, Size = d.Size } };
        }
        var items = await TransferPlanner.PlanDownloadsAsync(svc, bucket, entries, dest, filter.IsEmpty ? null : filter, "cli", ct);
        return await RunQueueAsync(items, a.Has("dry-run"), ct);
    }

    private async Task<int> PutAsync(S3Service svc, Args a, CancellationToken ct)
    {
        var src = Need(a, 1, "file hoặc thư mục nguồn");
        var (bucket, prefix) = KeyPath.SplitUri(Need(a, 2, "bucket/prefix"));
        var filter = new WildcardFilter(a.Get("include"), a.Get("exclude"));
        var items = TransferPlanner.PlanUploads(svc, _settings, new[] { src }, bucket, prefix, filter.IsEmpty ? null : filter, "cli",
            a.Has("compress"), a.Has("encrypt"));
        return await RunQueueAsync(items, a.Has("dry-run"), ct);
    }

    private async Task<int> SyncAsync(S3Service svc, Args a, CancellationToken ct)
    {
        var local = Need(a, 1, "thư mục máy");
        var (bucket, prefix) = KeyPath.SplitUri(Need(a, 2, "bucket/prefix"));
        var job = new SyncJobDefinition
        {
            LocalFolder = local, Bucket = bucket, Prefix = prefix,
            Direction = (a.Get("direction") ?? "up").ToLowerInvariant() switch { "down" => SyncDirection.Download, "both" => SyncDirection.TwoWay, _ => SyncDirection.Upload },
            Compare = (a.Get("compare") ?? "time").ToLowerInvariant() switch { "size" => SyncCompare.SizeOnly, "md5" => SyncCompare.Checksum, _ => SyncCompare.SizeAndTime },
            DeleteExtraneous = a.Has("delete"),
            Include = a.Get("include") ?? "", Exclude = a.Get("exclude") ?? "",
            Compress = a.Has("compress"), Encrypt = a.Has("encrypt"),
        };
        if (job.Direction == SyncDirection.TwoWay) job.DeleteExtraneous = false;
        var plan = await SyncPlanner.PlanAsync(svc, job, ct);
        _out.WriteLine(plan.Summary());
        foreach (var act in plan.Actions) _out.WriteLine($"  {act.Type,-18} {act.RelativePath}  ({act.Reason})");
        return await RunQueueAsync(SyncPlanner.ToTransfers(svc, job, plan, _settings), a.Has("dry-run"), ct);
    }

    private async Task<int> SyncBucketsAsync(S3Service src, Args a, CancellationToken ct)
    {
        var (sb, sp) = KeyPath.SplitUri(Need(a, 1, "bucket/prefix nguồn"));
        var dstName = Need(a, 2, "tài khoản đích");
        var dstAcc = _store.Find(dstName) ?? throw new ArgumentException($"Không có tài khoản '{dstName}'.");
        var (db, dp) = KeyPath.SplitUri(Need(a, 3, "bucket/prefix đích"));
        using var dst = dstAcc.Id == src.Account.Id ? null : new S3Service(dstAcc);
        var dest = dst ?? src;
        var job = new SyncJobDefinition
        {
            Kind = SyncKind.BucketToBucket,
            SourceAccountId = src.Account.Id, SourceBucket = sb, SourcePrefix = sp,
            AccountId = dstAcc.Id, Bucket = db, Prefix = dp,
            Direction = (a.Get("direction") ?? "up").ToLowerInvariant() switch { "down" => SyncDirection.Download, "both" => SyncDirection.TwoWay, _ => SyncDirection.Upload },
            Compare = (a.Get("compare") ?? "time").ToLowerInvariant() switch { "size" => SyncCompare.SizeOnly, "md5" => SyncCompare.Checksum, _ => SyncCompare.SizeAndTime },
            DeleteExtraneous = a.Has("delete") && a.Get("direction") != "both",
            Include = a.Get("include") ?? "", Exclude = a.Get("exclude") ?? "",
        };
        var plan = await SyncPlanner.PlanBucketsAsync(src, dest, job, ct);
        _out.WriteLine(plan.Summary());
        foreach (var act in plan.Actions) _out.WriteLine($"  {SyncPlan.Describe(act.Type),-18} {act.RelativePath}  ({act.Reason})");
        return await RunQueueAsync(SyncPlanner.ToBucketTransfers(src, dest, job, plan), a.Has("dry-run"), ct);
    }

    private async Task<int> KeepAsync(S3Service svc, Args a, CancellationToken ct)
    {
        var (bucket, prefix) = KeyPath.SplitUri(Need(a, 1, "bucket/prefix"));
        var file = Need(a, 2, "file danh sách key");
        var keep = KeepList.Parse(await File.ReadAllTextAsync(file, ct), bucket);
        _out.WriteLine($"Danh sách có {keep.Count:N0} key. Đang quét {bucket}/{prefix}…");
        var plan = await KeepList.PlanAsync(svc, bucket, prefix, keep, null, ct);
        _out.WriteLine($"Đã quét {plan.Scanned:N0} object.");
        _out.WriteLine($"Giữ lại: {plan.KeepCount:N0} object, {Bytes.Format(plan.KeepBytes)}");
        _out.WriteLine($"Không có trong danh sách (sẽ xoá): {plan.ToDelete.Count:N0} object, giảm {Bytes.Format(plan.DeleteBytes)}");
        _out.WriteLine($"Key trong danh sách nhưng không có trên bucket: {plan.Missing.Count:N0}");
        if (a.Get("export") is { Length: > 0 } export)
        {
            await File.WriteAllTextAsync(export, KeepList.ToCsv(plan.ToDelete), new UTF8Encoding(true), ct);
            _out.WriteLine("Đã ghi danh sách xoá vào " + export);
        }
        if (!a.Has("delete")) { _out.WriteLine("Chưa xoá gì (thêm --delete để xoá)."); return 0; }
        var n = await KeepList.DeleteAsync(svc, plan, a.Has("all-versions"), null, ct);
        _out.WriteLine($"Đã xoá {n:N0} mục.");
        return 0;
    }

    private async Task<int> UrlAsync(S3Service svc, Args a, CancellationToken ct)
    {
        var (bucket, key) = KeyPath.SplitUri(Need(a, 1, "bucket/key"));
        if (a.Has("unsigned")) _out.WriteLine(await svc.PublicUrlAsync(bucket, key, ct));
        else
        {
            var secs = int.TryParse(a.Get("expires"), out var s) ? s : _settings.DefaultUrlExpiryHours * 3600;
            _out.WriteLine(await svc.PresignAsync(bucket, key, TimeSpan.FromSeconds(secs), null, false, null, ct));
        }
        return 0;
    }

    private async Task<int> RmAsync(S3Service svc, Args a, CancellationToken ct)
    {
        var (bucket, key) = KeyPath.SplitUri(Need(a, 1, "bucket/key"));
        if (key.EndsWith('/') || key.Length == 0)
        {
            if (!a.Has("recursive")) throw new ArgumentException("Xoá thư mục cần --recursive.");
            var n = await svc.DeletePrefixAsync(bucket, key, null, ct);
            _out.WriteLine($"Đã xoá {n} object.");
        }
        else
        {
            await svc.DeleteObjectAsync(bucket, key, null, ct);
            _out.WriteLine("Đã xoá " + key);
        }
        return 0;
    }

    private async Task<int> MbAsync(S3Service svc, Args a, CancellationToken ct)
    {
        await svc.CreateBucketAsync(Need(a, 1, "tên bucket"), a.Get("region"), false, ct);
        _out.WriteLine("Đã tạo bucket.");
        return 0;
    }

    private async Task<int> RbAsync(S3Service svc, Args a, CancellationToken ct)
    {
        await svc.DeleteBucketAsync(Need(a, 1, "tên bucket"), a.Has("force"), null, ct);
        _out.WriteLine("Đã xoá bucket.");
        return 0;
    }
}
