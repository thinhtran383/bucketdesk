using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;

namespace BucketDesk.Core;

public enum TransferState { Queued, Running, Paused, Completed, Failed, Cancelled }
public enum TransferKind { Upload, Download, Copy, Task }

/// <summary>Môi trường chung cho các lượt truyền.</summary>
public sealed class TransferContext
{
    public AppSettings Settings { get; init; } = new();
    public BandwidthLimiter Limiter { get; } = new();
    public Action<string>? Log { get; init; }
    /// <summary>Mật khẩu cho nén / mã hoá phía máy.</summary>
    public Keyring? Keyring { get; set; }
    public long PartSize => Math.Max(5, Settings.PartSizeMB) * 1024L * 1024;
    public long MultipartThreshold => Math.Max(5, Settings.MultipartThresholdMB) * 1024L * 1024;

    /// <summary>Chọn part size để không vượt 10.000 part.</summary>
    public long PartSizeFor(long fileSize)
    {
        var p = PartSize;
        while (fileSize / p >= 10000) p *= 2;
        return p;
    }
}

public abstract class TransferItem
{
    private static long _nextId;
    public long Id { get; } = Interlocked.Increment(ref _nextId);
    public abstract TransferKind Kind { get; }
    public abstract string Source { get; }
    public abstract string Destination { get; }
    public string Group { get; init; } = "";
    public long TotalBytes { get; protected set; }
    private long _done;
    public long DoneBytes => Interlocked.Read(ref _done);
    public TransferState State { get; internal set; } = TransferState.Queued;
    public string Error { get; internal set; } = "";
    public string Note { get; protected set; } = "";
    public DateTime? Started { get; internal set; }
    public DateTime? Finished { get; internal set; }
    public int Attempts { get; internal set; }

    internal CancellationTokenSource? Cts;
    internal volatile bool PauseRequested;

    // Đo tốc độ (trung bình trượt ~3 giây).
    private readonly Queue<(double t, long b)> _samples = new();
    private readonly Stopwatch _sw = Stopwatch.StartNew();

    protected void AddProgress(long delta) => Interlocked.Add(ref _done, delta);
    protected void SetProgress(long value) => Interlocked.Exchange(ref _done, value);

    public double SpeedBytesPerSec
    {
        get
        {
            lock (_samples)
            {
                var now = _sw.Elapsed.TotalSeconds;
                _samples.Enqueue((now, DoneBytes));
                while (_samples.Count > 2 && now - _samples.Peek().t > 3) _samples.Dequeue();
                var first = _samples.Peek();
                return now - first.t < 0.2 ? 0 : Math.Max(0, (DoneBytes - first.b) / (now - first.t));
            }
        }
    }

    public int Percent => TotalBytes <= 0 ? (State == TransferState.Completed ? 100 : 0) : (int)Math.Min(100, DoneBytes * 100 / TotalBytes);

    public abstract Task RunAsync(TransferContext ctx, CancellationToken ct);

    /// <summary>Dọn dẹp khi bị huỷ hẳn (không phải tạm dừng).</summary>
    public virtual Task OnCancelledAsync(TransferContext ctx) => Task.CompletedTask;

    public bool IsFinished => State is TransferState.Completed or TransferState.Failed or TransferState.Cancelled;
}

/// <summary>Hàng đợi truyền: chạy song song tối đa N mục, tạm dừng / tiếp tục / huỷ / thử lại.</summary>
public sealed class TransferQueue
{
    private readonly List<TransferItem> _items = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _signal = new(0);
    public TransferContext Context { get; }
    public event Action<TransferItem>? ItemFinished;

    public TransferQueue(TransferContext ctx)
    {
        Context = ctx;
        _ = Task.Run(PumpAsync);
    }

    public IReadOnlyList<TransferItem> Snapshot()
    {
        lock (_lock) return _items.ToList();
    }

    public void Enqueue(IEnumerable<TransferItem> items)
    {
        lock (_lock) _items.AddRange(items);
        _signal.Release();
    }

    public void Enqueue(TransferItem item) => Enqueue(new[] { item });

    public int ActiveCount { get { lock (_lock) return _items.Count(i => i.State is TransferState.Running or TransferState.Queued); } }

    private async Task PumpAsync()
    {
        while (true)
        {
            await _signal.WaitAsync(TimeSpan.FromMilliseconds(500));
            while (true)
            {
                TransferItem? next;
                lock (_lock)
                {
                    var running = _items.Count(i => i.State == TransferState.Running);
                    if (running >= Math.Max(1, Context.Settings.MaxConcurrentTransfers)) break;
                    next = _items.FirstOrDefault(i => i.State == TransferState.Queued);
                    if (next == null) break;
                    next.State = TransferState.Running;
                }
                _ = Task.Run(() => RunItemAsync(next));
            }
        }
    }

    private async Task RunItemAsync(TransferItem item)
    {
        item.Cts = new CancellationTokenSource();
        item.PauseRequested = false;
        item.Started ??= DateTime.Now;
        item.Error = "";
        var retries = Math.Max(0, Context.Settings.RetryCount);
        while (true)
        {
            item.Attempts++;
            try
            {
                await item.RunAsync(Context, item.Cts.Token);
                item.State = TransferState.Completed;
                break;
            }
            catch (OperationCanceledException) when (item.Cts.IsCancellationRequested)
            {
                if (item.PauseRequested) item.State = TransferState.Paused;
                else
                {
                    item.State = TransferState.Cancelled;
                    try { await item.OnCancelledAsync(Context); } catch { }
                }
                break;
            }
            catch (Exception ex)
            {
                if (IsFatal(ex) || item.Attempts > retries)
                {
                    item.Error = Describe(ex);
                    item.State = TransferState.Failed;
                    Context.Log?.Invoke($"Lỗi: {item.Source} → {item.Destination}: {item.Error}");
                    break;
                }
                Context.Log?.Invoke($"Thử lại ({item.Attempts}/{retries}): {item.Source}: {Describe(ex)}");
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * item.Attempts)), item.Cts.Token); }
                catch (OperationCanceledException) { continue; }
            }
        }
        item.Finished = DateTime.Now;
        if (item.State == TransferState.Completed) Context.Log?.Invoke($"Xong: {item.Source} → {item.Destination}");
        _signal.Release();
        try { ItemFinished?.Invoke(item); } catch { }
    }

    private static bool IsFatal(Exception ex) => ex switch
    {
        AmazonS3Exception s3 => s3.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.BadRequest
                                    or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed,
        FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException => true,
        _ => false,
    };

    public static string Describe(Exception ex) => ex switch
    {
        AmazonS3Exception s3 => $"{(int)s3.StatusCode} {s3.ErrorCode}: {s3.Message}",
        _ => ex.Message,
    };

    public void Pause(TransferItem item)
    {
        if (item.State == TransferState.Running) { item.PauseRequested = true; item.Cts?.Cancel(); }
        else if (item.State == TransferState.Queued) item.State = TransferState.Paused;
    }

    public void Resume(TransferItem item)
    {
        if (item.State is TransferState.Paused or TransferState.Failed or TransferState.Cancelled)
        {
            item.Attempts = 0;
            item.State = TransferState.Queued;
            _signal.Release();
        }
    }

    public void Cancel(TransferItem item)
    {
        if (item.State == TransferState.Running) { item.PauseRequested = false; item.Cts?.Cancel(); }
        else if (item.State is TransferState.Queued or TransferState.Paused)
        {
            item.State = TransferState.Cancelled;
            _ = item.OnCancelledAsync(Context);
        }
    }

    public void PauseAll() { foreach (var i in Snapshot()) Pause(i); }
    public void ResumeAll() { foreach (var i in Snapshot().Where(i => i.State == TransferState.Paused)) Resume(i); }
    public void CancelAll() { foreach (var i in Snapshot().Where(i => !i.IsFinished)) Cancel(i); }
    public void RetryFailed() { foreach (var i in Snapshot().Where(i => i.State == TransferState.Failed)) Resume(i); }

    public void ClearFinished()
    {
        lock (_lock) _items.RemoveAll(i => i.State is TransferState.Completed or TransferState.Cancelled);
    }

    public void Remove(TransferItem item)
    {
        if (!item.IsFinished && item.State != TransferState.Paused) return;
        lock (_lock) _items.Remove(item);
    }

    /// <summary>Đợi cho tới khi mọi mục đã kết thúc hoặc tạm dừng (dùng cho dòng lệnh và test).</summary>
    public async Task WhenIdleAsync(CancellationToken ct = default)
    {
        while (Snapshot().Any(i => i.State is TransferState.Queued or TransferState.Running))
            await Task.Delay(100, ct);
    }
}

// ───────────────────────── Upload ─────────────────────────

public sealed class UploadItem : TransferItem
{
    public S3Service Service { get; }
    public string LocalPath { get; }
    public string Bucket { get; }
    public string Key { get; }
    public UploadOptions Options { get; init; } = new();
    public override TransferKind Kind => TransferKind.Upload;
    public override string Source => LocalPath;
    public override string Destination => $"{Bucket}/{Key}";

    public UploadItem(S3Service service, string localPath, string bucket, string key)
    {
        Service = service; LocalPath = localPath; Bucket = bucket; Key = key;
        try { TotalBytes = new FileInfo(localPath).Length; } catch { }
    }

    private sealed class ResumeState
    {
        public string UploadId { get; set; } = "";
        public long PartSize { get; set; }
        public long FileSize { get; set; }
        public long FileTicks { get; set; }
        public Dictionary<int, string> Parts { get; set; } = new();
    }

    private string StatePath => Path.Combine(AppPaths.ResumeDir, "up-" + Hash($"{Service.Account.Id}|{Bucket}|{Key}|{LocalPath}") + ".json");

    internal static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..24].ToLowerInvariant();

    private FileInfo _src = null!;
    private EncodeResult? _encoded;
    private string? _stagingPath;

    public override async Task RunAsync(TransferContext ctx, CancellationToken ct)
    {
        _src = new FileInfo(LocalPath);
        if (!_src.Exists) throw new FileNotFoundException("Không thấy file", LocalPath);
        var fi = _src;
        _encoded = null;
        SetProgress(0);
        if (Options.Compress || Options.Encrypt)
        {
            (fi, _encoded) = await PrepareEncodedAsync(ctx, ct);
            SetProgress(0);
        }
        TotalBytes = fi.Length;
        var client = await Service.ClientForAsync(Bucket, ct);
        if (fi.Length <= ctx.MultipartThreshold) await PutSingleAsync(ctx, client, fi, ct);
        else await PutMultipartAsync(ctx, client, fi, ct);
        CleanupStaging();
        if (_encoded != null)
            Note = $"{(_encoded.Compressed ? "Nén" : "")}{(_encoded.Compressed && _encoded.Mode == "bdx1" ? " + " : "")}{(_encoded.Mode == "bdx1" ? "mã hoá" : "")}: " +
                   $"{Bytes.Format(_encoded.OriginalSize)} → {Bytes.Format(_encoded.EncodedSize)}";
    }

    /// <summary>Nén / mã hoá vào thư mục tạm. Dùng lại bản đã làm nếu file gốc không đổi (để tiếp tục upload dở).</summary>
    private async Task<(FileInfo, EncodeResult)> PrepareEncodedAsync(TransferContext ctx, CancellationToken ct)
    {
        string? password = null, keyId = "";
        if (Options.Encrypt)
        {
            var k = ctx.Keyring?.Active;
            if (k == null || string.IsNullOrEmpty(k.Password))
                throw new InvalidOperationException("Chưa đặt mật khẩu mã hoá phía máy (Công cụ > Mật khẩu mã hoá phía máy).");
            password = k.Password; keyId = k.Id;
        }
        var level = ctx.Settings.CompressionLevel;
        var name = Hash($"{_src.FullName}|{_src.Length}|{_src.LastWriteTimeUtc.Ticks}|{Options.Compress}|{keyId}|{level}|{Service.Account.Id}|{Bucket}|{Key}");
        Directory.CreateDirectory(AppPaths.StagingDir);
        _stagingPath = Path.Combine(AppPaths.StagingDir, name + ".bdx");
        var metaPath = _stagingPath + ".json";
        if (File.Exists(_stagingPath) && File.Exists(metaPath))
        {
            try
            {
                var old = JsonSerializer.Deserialize<EncodeResult>(File.ReadAllText(metaPath));
                if (old != null && old.EncodedSize == new FileInfo(_stagingPath).Length) return (new FileInfo(_stagingPath), old);
            }
            catch { }
        }
        Note = Options.Encrypt ? "Đang nén / mã hoá…" : "Đang nén…";
        TotalBytes = _src.Length;
        var tmp = _stagingPath + ".tmp";
        try
        {
            var r = await ClientCrypto.EncodeFileAsync(_src.FullName, tmp, Options.Compress, password, level, AddProgress, ct);
            File.Move(tmp, _stagingPath, true);
            File.WriteAllText(metaPath, JsonSerializer.Serialize(r));
            Note = "";
            return (new FileInfo(_stagingPath), r);
        }
        finally { try { File.Delete(tmp); } catch { } }
    }

    private void CleanupStaging()
    {
        if (_stagingPath == null) return;
        try { File.Delete(_stagingPath); } catch { }
        try { File.Delete(_stagingPath + ".json"); } catch { }
    }

    private void ApplyCommon(HeadersCollection headers, MetadataCollection metadata, TransferContext ctx)
    {
        var fi = _src;
        headers.ContentType = ContentTypes.Guess(fi.Name);
        foreach (var (k, v) in Options.Headers)
        {
            if (k.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase)) metadata[k] = v;
            else if (k.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) headers.ContentType = v;
            else if (k.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase)) headers.CacheControl = v;
            else if (k.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase)) headers.ContentDisposition = v;
            else if (k.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase)) headers.ContentEncoding = v;
            else headers[k] = v;
        }
        if (ctx.Settings.PreserveModifiedTime)
            metadata["x-amz-meta-bd-mtime"] = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeSeconds().ToString();
        if (_encoded != null)
        {
            metadata["x-amz-meta-" + ClientCrypto.MetaMode] = _encoded.Mode;
            metadata["x-amz-meta-" + ClientCrypto.MetaOrigSize] = _encoded.OriginalSize.ToString();
            metadata["x-amz-meta-" + ClientCrypto.MetaOrigMd5] = _encoded.OriginalMd5;
            metadata["x-amz-meta-" + ClientCrypto.MetaOrigType] = headers.ContentType ?? "";
            if (_encoded.Mode == "bdx1")
            {
                metadata["x-amz-meta-" + ClientCrypto.MetaKeyId] = _encoded.KeyId;
                headers.ContentType = "application/octet-stream";
            }
            else headers.ContentEncoding = "gzip"; // trình duyệt mở qua URL sẽ tự giải nén
        }
    }

    private List<Tag>? TagSet => Options.Tags.Count == 0 ? null : Options.Tags.Select(t => new Tag { Key = t.Key, Value = t.Value }).ToList();

    private async Task PutSingleAsync(TransferContext ctx, AmazonS3Client client, FileInfo fi, CancellationToken ct)
    {
        string? md5 = null;
        if (ctx.Settings.VerifyIntegrity)
        {
            await using var hs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
            md5 = Convert.ToBase64String(await MD5.HashDataAsync(hs, ct));
        }
        var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        await using var ps = new ProgressStream(fs, ctx.Limiter, AddProgress);
        var req = new PutObjectRequest { BucketName = Bucket, Key = Key, InputStream = ps, AutoCloseStream = false, MD5Digest = md5, TagSet = TagSet };
        ApplyCommon(req.Headers, req.Metadata, ctx);
        if (!string.IsNullOrEmpty(Options.StorageClass)) req.StorageClass = new S3StorageClass(Options.StorageClass);
        if (!string.IsNullOrEmpty(Options.ServerSideEncryption)) req.ServerSideEncryptionMethod = new ServerSideEncryptionMethod(Options.ServerSideEncryption);
        if (!string.IsNullOrEmpty(Options.KmsKeyId)) req.ServerSideEncryptionKeyManagementServiceKeyId = Options.KmsKeyId;
        if (!string.IsNullOrEmpty(Options.CannedAcl)) req.CannedACL = new S3CannedACL(Options.CannedAcl);
        await client.PutObjectAsync(req, ct);
        SetProgress(fi.Length);
    }

    private ResumeState? LoadState()
    {
        try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<ResumeState>(File.ReadAllText(StatePath)) : null; }
        catch { return null; }
    }

    private void SaveState(ResumeState s)
    {
        Directory.CreateDirectory(AppPaths.ResumeDir);
        var tmp = StatePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s));
        File.Move(tmp, StatePath, true);
    }

    private async Task PutMultipartAsync(TransferContext ctx, AmazonS3Client client, FileInfo fi, CancellationToken ct)
    {
        var state = LoadState();
        if (state != null && (state.FileSize != fi.Length || state.FileTicks != fi.LastWriteTimeUtc.Ticks)) state = null;
        if (state != null)
        {
            // Kiểm tra upload cũ còn trên server, lấy danh sách part đã có.
            try
            {
                var present = new Dictionary<int, string>();
                var lp = new ListPartsRequest { BucketName = Bucket, Key = Key, UploadId = state.UploadId };
                while (true)
                {
                    var r = await client.ListPartsAsync(lp, ct);
                    foreach (var p in r.Parts ?? new List<PartDetail>())
                        if (p.PartNumber is int pn && state.Parts.TryGetValue(pn, out var et) && Bytes.CleanETag(et) == Bytes.CleanETag(p.ETag))
                            present[pn] = p.ETag;
                    if (r.IsTruncated != true) break;
                    lp.PartNumberMarker = r.NextPartNumberMarker?.ToString();
                }
                state.Parts = present;
                Note = $"Tiếp tục từ {present.Count} part";
            }
            catch (AmazonS3Exception) { state = null; }
        }
        if (state == null)
        {
            var partSize = ctx.PartSizeFor(fi.Length);
            var init = new InitiateMultipartUploadRequest { BucketName = Bucket, Key = Key, TagSet = TagSet };
            ApplyCommon(init.Headers, init.Metadata, ctx);
            init.Metadata["x-amz-meta-bd-partsize"] = partSize.ToString();
            if (!string.IsNullOrEmpty(Options.StorageClass)) init.StorageClass = new S3StorageClass(Options.StorageClass);
            if (!string.IsNullOrEmpty(Options.ServerSideEncryption)) init.ServerSideEncryptionMethod = new ServerSideEncryptionMethod(Options.ServerSideEncryption);
            if (!string.IsNullOrEmpty(Options.KmsKeyId)) init.ServerSideEncryptionKeyManagementServiceKeyId = Options.KmsKeyId;
            if (!string.IsNullOrEmpty(Options.CannedAcl)) init.CannedACL = new S3CannedACL(Options.CannedAcl);
            var r = await client.InitiateMultipartUploadAsync(init, ct);
            state = new ResumeState { UploadId = r.UploadId, PartSize = partSize, FileSize = fi.Length, FileTicks = fi.LastWriteTimeUtc.Ticks };
            SaveState(state);
        }

        var partCount = (int)((fi.Length + state.PartSize - 1) / state.PartSize);
        long doneAlready = 0;
        foreach (var pn in state.Parts.Keys) doneAlready += Math.Min(state.PartSize, fi.Length - (pn - 1) * state.PartSize);
        SetProgress(doneAlready);

        var saveLock = new object();
        using var gate = new SemaphoreSlim(Math.Max(1, ctx.Settings.PartsPerFile));
        var tasks = new List<Task>();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        for (var pn = 1; pn <= partCount; pn++)
        {
            if (state.Parts.ContainsKey(pn)) continue;
            await gate.WaitAsync(linked.Token);
            var partNo = pn;
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    var start = (partNo - 1) * state.PartSize;
                    var len = Math.Min(state.PartSize, fi.Length - start);
                    var etag = await UploadPartWithRetryAsync(ctx, client, state.UploadId, fi.FullName, partNo, start, len, linked.Token);
                    lock (saveLock) { state.Parts[partNo] = etag; SaveState(state); }
                }
                catch { linked.Cancel(); throw; }
                finally { gate.Release(); }
            }, linked.Token));
        }
        try { await Task.WhenAll(tasks); }
        catch when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }

        var complete = new CompleteMultipartUploadRequest { BucketName = Bucket, Key = Key, UploadId = state.UploadId };
        complete.AddPartETags(state.Parts.OrderBy(p => p.Key).Select(p => new PartETag(p.Key, p.Value)));
        await client.CompleteMultipartUploadAsync(complete, ct);
        try { File.Delete(StatePath); } catch { }
        SetProgress(fi.Length);
    }

    private async Task<string> UploadPartWithRetryAsync(TransferContext ctx, AmazonS3Client client, string uploadId, string path,
        int partNo, long start, long len, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            long reported = 0;
            try
            {
                string? md5 = null;
                if (ctx.Settings.VerifyIntegrity)
                {
                    await using var hs = new SubStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true), start, len);
                    md5 = Convert.ToBase64String(await MD5.HashDataAsync(hs, ct));
                }
                var sub = new SubStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true), start, len);
                await using var ps = new ProgressStream(sub, ctx.Limiter, d => { reported += d; AddProgress(d); });
                var r = await client.UploadPartAsync(new UploadPartRequest
                {
                    BucketName = Bucket, Key = Key, UploadId = uploadId, PartNumber = partNo, PartSize = len,
                    InputStream = ps, MD5Digest = md5,
                }, ct);
                AddProgress(len - reported);
                return r.ETag;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < 4 &&
                                       !(ex is AmazonS3Exception s3 && s3.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
            {
                AddProgress(-reported);
                ctx.Log?.Invoke($"Thử lại part {partNo} của {LocalPath}: {TransferQueue.Describe(ex)}");
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
            }
            catch
            {
                AddProgress(-reported);
                throw;
            }
        }
    }

    public override async Task OnCancelledAsync(TransferContext ctx)
    {
        CleanupStaging();
        var s = LoadState();
        if (s == null) return;
        try { await Service.AbortMultipartAsync(Bucket, Key, s.UploadId); } catch { }
        try { File.Delete(StatePath); } catch { }
    }
}

// ───────────────────────── Download ─────────────────────────

public sealed class DownloadItem : TransferItem
{
    public S3Service Service { get; }
    public string Bucket { get; }
    public string Key { get; }
    public string? VersionId { get; init; }
    public string LocalPath { get; }
    public override TransferKind Kind => TransferKind.Download;
    public override string Source => $"{Bucket}/{Key}" + (VersionId != null ? $" (v {VersionId})" : "");
    public override string Destination => LocalPath;

    public DownloadItem(S3Service service, string bucket, string key, string localPath, long size = 0)
    {
        Service = service; Bucket = bucket; Key = key; LocalPath = localPath; TotalBytes = size;
    }

    private string PartPath => LocalPath + ".bdpart";
    private string StatePath => Path.Combine(AppPaths.ResumeDir, "down-" + UploadItem.Hash($"{Service.Account.Id}|{Bucket}|{Key}|{VersionId}|{LocalPath}") + ".json");

    public override async Task RunAsync(TransferContext ctx, CancellationToken ct)
    {
        var client = await Service.ClientForAsync(Bucket, ct);
        var head = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = Bucket, Key = Key, VersionId = VersionId }, ct);
        TotalBytes = head.ContentLength;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(LocalPath))!);

        long offset = 0;
        var etag = Bytes.CleanETag(head.ETag);
        if (File.Exists(PartPath) && File.Exists(StatePath) && File.ReadAllText(StatePath).Trim() == etag)
            offset = new FileInfo(PartPath).Length;
        if (offset > TotalBytes) offset = 0;
        if (offset == 0 && File.Exists(PartPath)) File.Delete(PartPath);
        Directory.CreateDirectory(AppPaths.ResumeDir);
        await File.WriteAllTextAsync(StatePath, etag, ct);
        if (offset > 0) Note = $"Tiếp tục từ {Bytes.Format(offset)}";
        SetProgress(offset);

        if (offset < TotalBytes || TotalBytes == 0)
        {
            var req = new GetObjectRequest { BucketName = Bucket, Key = Key, VersionId = VersionId };
            if (offset > 0) { req.ByteRange = new ByteRange(offset, TotalBytes - 1); req.EtagToMatch = head.ETag; }
            using var resp = await client.GetObjectAsync(req, ct);
            await using var fs = new FileStream(PartPath, offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
            var buf = new byte[256 * 1024];
            var stream = resp.ResponseStream;
            int n;
            while ((n = await stream.ReadAsync(buf.AsMemory(0, 64 * 1024), ct)) > 0)
            {
                await ctx.Limiter.WaitAsync(n, ct);
                await fs.WriteAsync(buf.AsMemory(0, n), ct);
                AddProgress(n);
            }
        }

        if (new FileInfo(PartPath).Length != TotalBytes)
            throw new IOException($"Tải về thiếu dữ liệu ({new FileInfo(PartPath).Length}/{TotalBytes} byte).");

        var sse = head.ServerSideEncryptionMethod?.Value ?? "";
        if (ctx.Settings.VerifyIntegrity && Bytes.IsPlainMd5ETag(etag) && !sse.StartsWith("aws:kms"))
        {
            var md5 = await Bytes.Md5OfFileAsync(PartPath, ct);
            if (md5 != etag)
            {
                File.Delete(PartPath);
                throw new IOException($"Sai checksum MD5 (server {etag}, nhận {md5}).");
            }
            Note = "Đã kiểm MD5";
        }
        else if (ctx.Settings.VerifyIntegrity && head.Metadata.Keys.Contains("x-amz-meta-bd-partsize") &&
                 long.TryParse(head.Metadata["x-amz-meta-bd-partsize"], out var ps) && etag.Contains('-'))
        {
            var local = await MultipartETag.ComputeAsync(PartPath, ps, ct);
            if (local != etag)
            {
                File.Delete(PartPath);
                throw new IOException($"Sai checksum multipart (server {etag}, nhận {local}).");
            }
            Note = "Đã kiểm checksum";
        }

        var cse = Meta(head, ClientCrypto.MetaMode);
        if (!string.IsNullOrEmpty(cse) && ctx.Settings.AutoDecodeOnDownload)
        {
            var verified = Note.StartsWith("Đã kiểm");
            Note = "Đang giải nén / giải mã…";
            var dec = LocalPath + ".bddec";
            try
            {
                var (size, md5) = await ClientCrypto.DecodeFileAsync(PartPath, dec, cse, id => ctx.Keyring?.PasswordFor(id), ct);
                if (long.TryParse(Meta(head, ClientCrypto.MetaOrigSize), out var origSize) && origSize != size)
                    throw new InvalidDataException($"Sai kích thước sau khi giải mã ({size}/{origSize}).");
                var origMd5 = Meta(head, ClientCrypto.MetaOrigMd5);
                if (ctx.Settings.VerifyIntegrity && !string.IsNullOrEmpty(origMd5) && origMd5 != md5)
                    throw new InvalidDataException("Sai MD5 sau khi giải mã.");
                File.Move(dec, LocalPath, true);
                File.Delete(PartPath);
                Note = (cse == "bdx1" ? "Đã giải mã" : "Đã giải nén") + (verified || ctx.Settings.VerifyIntegrity ? ", đã kiểm" : "");
            }
            finally { try { File.Delete(dec); } catch { } }
        }
        else File.Move(PartPath, LocalPath, true);
        try { File.Delete(StatePath); } catch { }

        if (ctx.Settings.PreserveModifiedTime)
        {
            DateTime? t = head.LastModified?.ToUniversalTime();
            if (head.Metadata.Keys.Contains("x-amz-meta-bd-mtime") && long.TryParse(head.Metadata["x-amz-meta-bd-mtime"], out var unix))
                t = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
            if (t.HasValue) File.SetLastWriteTimeUtc(LocalPath, t.Value);
        }
    }

    private static string Meta(Amazon.S3.Model.GetObjectMetadataResponse head, string name)
    {
        var k = "x-amz-meta-" + name;
        return head.Metadata.Keys.Contains(k) ? head.Metadata[k] : "";
    }

    public override Task OnCancelledAsync(TransferContext ctx)
    {
        try { File.Delete(PartPath); } catch { }
        try { File.Delete(StatePath); } catch { }
        return Task.CompletedTask;
    }
}

public static class MultipartETag
{
    /// <summary>ETag kiểu S3 multipart: md5(nối md5 từng part) + "-số part".</summary>
    public static async Task<string> ComputeAsync(string path, long partSize, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        var len = fs.Length;
        if (len <= partSize && len > 0)
        {
            // Vẫn là multipart nếu upload theo multipart, dù chỉ 1 part.
        }
        using var all = new MemoryStream();
        var parts = 0;
        for (long pos = 0; pos < len || (len == 0 && parts == 0); pos += partSize)
        {
            var sub = new SubStream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true), pos, Math.Min(partSize, len - pos));
            await using (sub) all.Write(await MD5.HashDataAsync(sub, ct));
            parts++;
            if (len == 0) break;
        }
        return Bytes.Md5Hex(MD5.HashData(all.ToArray())) + "-" + parts;
    }
}

// ───────────────────────── Copy (cùng hoặc khác tài khoản) ─────────────────────────

public sealed class CopyItem : TransferItem
{
    public S3Service SourceService { get; }
    public string SourceBucket { get; }
    public string SourceKey { get; }
    public string? SourceVersionId { get; init; }
    public S3Service DestService { get; }
    public string DestBucket { get; }
    public string DestKey { get; }
    public bool DeleteSource { get; init; }
    public override TransferKind Kind => TransferKind.Copy;
    public override string Source => $"{SourceService.Account.Name}:{SourceBucket}/{SourceKey}";
    public override string Destination => $"{DestService.Account.Name}:{DestBucket}/{DestKey}";

    public CopyItem(S3Service src, string srcBucket, string srcKey, S3Service dst, string dstBucket, string dstKey, long size = 0)
    {
        SourceService = src; SourceBucket = srcBucket; SourceKey = srcKey; DestService = dst; DestBucket = dstBucket; DestKey = dstKey; TotalBytes = size;
    }

    public override async Task RunAsync(TransferContext ctx, CancellationToken ct)
    {
        SetProgress(0);
        if (SourceService.Account.Id == DestService.Account.Id)
        {
            await SourceService.CopyAsync(SourceBucket, SourceKey, DestBucket, DestKey,
                new S3Service.CopyOptions { SourceVersionId = SourceVersionId }, new Progress<long>(SetProgress), ct);
        }
        else
        {
            await StreamCopyAsync(ctx, ct);
        }
        if (DeleteSource) await SourceService.DeleteObjectAsync(SourceBucket, SourceKey, null, ct);
        SetProgress(TotalBytes);
    }

    private async Task StreamCopyAsync(TransferContext ctx, CancellationToken ct)
    {
        var details = await SourceService.GetObjectDetailsAsync(SourceBucket, SourceKey, SourceVersionId, ct);
        TotalBytes = details.Size;
        var sc = await SourceService.ClientForAsync(SourceBucket, ct);
        var dc = await DestService.ClientForAsync(DestBucket, ct);
        using var resp = await sc.GetObjectAsync(new GetObjectRequest { BucketName = SourceBucket, Key = SourceKey, VersionId = SourceVersionId }, ct);
        var src = resp.ResponseStream;
        var copyMeta = new ObjectDetails { Headers = details.Headers, Metadata = details.Metadata };

        if (details.Size <= ctx.MultipartThreshold)
        {
            var ms = new MemoryStream((int)details.Size);
            await CopyThrottledAsync(ctx, src, ms, details.Size, ct);
            ms.Position = 0;
            var put = new PutObjectRequest { BucketName = DestBucket, Key = DestKey, InputStream = ms };
            S3Service.ApplyHeaders(put.Headers, put.Metadata, copyMeta);
            await dc.PutObjectAsync(put, ct);
            return;
        }

        var partSize = ctx.PartSizeFor(details.Size);
        var init = new InitiateMultipartUploadRequest { BucketName = DestBucket, Key = DestKey };
        S3Service.ApplyHeaders(init.Headers, init.Metadata, copyMeta);
        var up = await dc.InitiateMultipartUploadAsync(init, ct);
        try
        {
            var parts = new List<PartETag>();
            long pos = 0; var n = 1;
            while (pos < details.Size)
            {
                var len = Math.Min(partSize, details.Size - pos);
                var ms = new MemoryStream((int)len);
                await CopyThrottledAsync(ctx, src, ms, len, ct);
                ms.Position = 0;
                var r = await dc.UploadPartAsync(new UploadPartRequest
                {
                    BucketName = DestBucket, Key = DestKey, UploadId = up.UploadId, PartNumber = n, PartSize = len, InputStream = ms,
                }, ct);
                parts.Add(new PartETag(n, r.ETag));
                pos += len; n++;
            }
            var done = new CompleteMultipartUploadRequest { BucketName = DestBucket, Key = DestKey, UploadId = up.UploadId };
            done.AddPartETags(parts);
            await dc.CompleteMultipartUploadAsync(done, ct);
        }
        catch
        {
            try { await dc.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = DestBucket, Key = DestKey, UploadId = up.UploadId }, CancellationToken.None); } catch { }
            throw;
        }
    }

    private async Task CopyThrottledAsync(TransferContext ctx, Stream src, Stream dst, long count, CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        while (count > 0)
        {
            var n = await src.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, count)), ct);
            if (n == 0) throw new IOException("Nguồn kết thúc sớm.");
            await ctx.Limiter.WaitAsync(n, ct);
            await dst.WriteAsync(buf.AsMemory(0, n), ct);
            AddProgress(n);
            count -= n;
        }
    }
}

// ───────────────────────── Việc chung (xoá, đổi storage class...) ─────────────────────────

public sealed class ActionItem : TransferItem
{
    private readonly Func<IProgress<string>, CancellationToken, Task> _work;
    private readonly string _src;
    private readonly string _dst;
    public override TransferKind Kind => TransferKind.Task;
    public override string Source => _src;
    public override string Destination => _dst;

    public ActionItem(string title, string target, Func<IProgress<string>, CancellationToken, Task> work)
    {
        _src = title; _dst = target; _work = work;
    }

    public override async Task RunAsync(TransferContext ctx, CancellationToken ct)
    {
        await _work(new SyncProgress(s => Note = s), ct);
        Note = string.IsNullOrEmpty(Note) ? "Xong" : Note;
    }

    private sealed class SyncProgress : IProgress<string>
    {
        private readonly Action<string> _a;
        public SyncProgress(Action<string> a) => _a = a;
        public void Report(string value) => _a(value);
    }
}
