using System.Security.Cryptography;
using System.Text;
using BucketDesk.Core;

namespace BucketDesk.Tests;

public class ClientCryptoTests
{
    private static string Temp(string name) => Path.Combine(Path.GetTempPath(), "bdcc-" + Guid.NewGuid().ToString("N")[..8] + name);

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(1, false, true)]
    [InlineData(1 << 20, false, true)]
    [InlineData(3_700_000, true, true)]
    [InlineData(3_700_000, true, false)]
    public async Task RoundTrip(int size, bool compress, bool encrypt)
    {
        var src = Temp(".src");
        var data = new byte[size];
        new Random(size).NextBytes(data);
        if (size > 10) Array.Fill(data, (byte)'a', 0, size / 2); // nửa đầu nén được
        File.WriteAllBytes(src, data);
        var enc = Temp(".enc"); var dec = Temp(".dec");
        var r = await ClientCrypto.EncodeFileAsync(src, enc, compress, encrypt ? "mật-khẩu" : null);
        Assert.Equal(size, r.OriginalSize);
        Assert.Equal(encrypt ? "bdx1" : "gzip", r.Mode);
        if (encrypt) Assert.Equal("BDX1", Encoding.ASCII.GetString(File.ReadAllBytes(enc), 0, 4));
        var (outSize, md5) = await ClientCrypto.DecodeFileAsync(enc, dec, r.Mode, id => id == ClientCrypto.KeyId("mật-khẩu") ? "mật-khẩu" : null);
        Assert.Equal(size, outSize);
        Assert.Equal(r.OriginalMd5, md5);
        Assert.Equal(data, File.ReadAllBytes(dec));
        foreach (var f in new[] { src, enc, dec }) File.Delete(f);
    }

    [Fact]
    public async Task WrongPassword_Tamper_Truncate_MissingKey()
    {
        var src = Temp(".src"); var enc = Temp(".enc"); var dec = Temp(".dec");
        File.WriteAllBytes(src, RandomNumberGenerator.GetBytes(2_500_000));
        var r = await ClientCrypto.EncodeFileAsync(src, enc, false, "dung");
        await Assert.ThrowsAsync<InvalidDataException>(() => ClientCrypto.DecodeFileAsync(enc, dec, "bdx1", _ => "sai"));
        await Assert.ThrowsAsync<MissingPasswordException>(() => ClientCrypto.DecodeFileAsync(enc, dec, "bdx1", _ => null));
        var bytes = File.ReadAllBytes(enc);
        var tampered = (byte[])bytes.Clone();
        tampered[200] ^= 1;
        File.WriteAllBytes(enc, tampered);
        await Assert.ThrowsAsync<InvalidDataException>(() => ClientCrypto.DecodeFileAsync(enc, dec, "bdx1", _ => "dung"));
        File.WriteAllBytes(enc, bytes[..(bytes.Length - 100)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ClientCrypto.DecodeFileAsync(enc, dec, "bdx1", _ => "dung"));
        // Cắt đúng ranh giới khối: vẫn phải phát hiện thiếu khối cuối.
        File.WriteAllBytes(enc, bytes[..(ClientCrypto.HeaderSize + 4 + (1 << 20) + 16)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ClientCrypto.DecodeFileAsync(enc, dec, "bdx1", _ => "dung"));
        foreach (var f in new[] { src, enc, dec }) File.Delete(f);
    }

    [Fact]
    public void Keyring_ProtectsPasswords()
    {
        var path = Temp("keys.json");
        var k = new Keyring();
        var e = k.Add("bí-mật-123", "chính", true);
        k.Add("cũ", "cũ", false);
        k.Save(path, new XorProtector());
        Assert.DoesNotContain("bí-mật-123", File.ReadAllText(path));
        var k2 = Keyring.Load(path, new XorProtector());
        Assert.Equal(e.Id, k2.Active!.Id);
        Assert.Equal("bí-mật-123", k2.PasswordFor(e.Id));
        Assert.Equal("cũ", k2.PasswordFor(ClientCrypto.KeyId("cũ")));
        File.Delete(path);
    }
}

[Collection("moto")]
public class NewFeatureIntegrationTests
{
    private readonly MotoFixture _m;
    public NewFeatureIntegrationTests(MotoFixture m) => _m = m;

    private static string NewBucket() => "bd-" + Guid.NewGuid().ToString("N")[..12];

    private static AppSettings Small() => new() { PartSizeMB = 5, MultipartThresholdMB = 5, MaxConcurrentTransfers = 3, PartsPerFile = 3, RetryCount = 1 };

    private static async Task<TransferQueue> RunAsync(AppSettings s, IEnumerable<TransferItem> items, Keyring? keys = null, bool expectOk = true)
    {
        var q = new TransferQueue(new TransferContext { Settings = s, Keyring = keys });
        q.Enqueue(items);
        await q.WhenIdleAsync(new CancellationTokenSource(TimeSpan.FromMinutes(3)).Token);
        if (expectOk)
            foreach (var i in q.Snapshot()) Assert.True(i.State == TransferState.Completed, $"{i.Source}: {i.State} {i.Error}");
        return q;
    }

    private static string Write(string dir, string rel, int size, int seed)
    {
        var p = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        Array.Fill(b, (byte)'x', 0, size / 2);
        File.WriteAllBytes(p, b);
        return p;
    }

    private static string Md5(string p) => Convert.ToHexString(MD5.HashData(File.ReadAllBytes(p)));

    [Fact]
    public async Task Upload_CompressEncrypt_DownloadDecodes()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        var src = _m.TempDir("cse");
        var big = Write(src, "big.bin", 12 * 1024 * 1024 + 7, 1);
        var small = Write(src, "note.txt", 5000, 2);
        File.SetLastWriteTimeUtc(big, new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc));
        var keys = new Keyring();
        keys.Add("matkhau", "test", true);
        var settings = Small();
        var ups = TransferPlanner.PlanUploads(s, settings, new[] { big, small }, b, "enc/", forceCompress: true, forceEncrypt: true);
        await RunAsync(settings, ups, keys);

        var d = await s.GetObjectDetailsAsync(b, "enc/big.bin");
        Assert.Equal("bdx1", d.Metadata[ClientCrypto.MetaMode]);
        Assert.Equal((12 * 1024 * 1024 + 7).ToString(), d.Metadata[ClientCrypto.MetaOrigSize]);
        Assert.Equal("application/octet-stream", d.Headers["Content-Type"]);
        Assert.True(d.Size < 12 * 1024 * 1024, "phải nhỏ hơn nhờ nén");
        Assert.Equal("BDX1", Encoding.ASCII.GetString(await s.ReadRangeAsync(b, "enc/big.bin", 4)));

        // Không có khoá: lỗi rõ ràng; thêm khoá rồi thử lại thì xong (không tải lại).
        var dst = _m.TempDir("cse-down");
        var noKey = new Keyring();
        var item = new DownloadItem(s, b, "enc/big.bin", Path.Combine(dst, "big.bin"));
        var q = new TransferQueue(new TransferContext { Settings = settings, Keyring = noKey });
        q.Enqueue(item);
        await q.WhenIdleAsync();
        Assert.Equal(TransferState.Failed, item.State);
        Assert.Contains("mật khẩu", item.Error);
        noKey.Add("matkhau", "test", false);
        q.Resume(item);
        await q.WhenIdleAsync();
        Assert.Equal(TransferState.Completed, item.State);
        Assert.Equal(Md5(big), Md5(Path.Combine(dst, "big.bin")));
        Assert.Equal(new DateTime(2021, 5, 6, 7, 8, 9, DateTimeKind.Utc), File.GetLastWriteTimeUtc(Path.Combine(dst, "big.bin")));

        await RunAsync(settings, new[] { new DownloadItem(s, b, "enc/note.txt", Path.Combine(dst, "note.txt")) }, keys);
        Assert.Equal(Md5(small), Md5(Path.Combine(dst, "note.txt")));
        Assert.Empty(Directory.GetFiles(dst, "*.bd*"));
    }

    [Fact]
    public async Task Gzip_Only_And_Sync_StaysUnchanged()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = NewBucket();
        await s.CreateBucketAsync(b, null, false);
        var local = _m.TempDir("gz");
        Write(local, "a.log", 300_000, 3);
        Write(local, "sub/b.log", 7 * 1024 * 1024, 4);
        var settings = Small();
        var job = new SyncJobDefinition { LocalFolder = local, Bucket = b, Prefix = "z", Compress = true };
        var plan = await SyncPlanner.PlanAsync(s, job);
        Assert.Equal(2, plan.Actions.Count);
        await RunAsync(settings, SyncPlanner.ToTransfers(s, job, plan, settings));
        var d = await s.GetObjectDetailsAsync(b, "z/a.log");
        Assert.Equal("gzip", d.Metadata[ClientCrypto.MetaMode]);
        Assert.Equal("gzip", d.Headers["Content-Encoding"]);

        Assert.Empty((await SyncPlanner.PlanAsync(s, job)).Actions);
        job.Compare = SyncCompare.Checksum;
        Assert.Empty((await SyncPlanner.PlanAsync(s, job)).Actions);
        job.Compare = SyncCompare.SizeOnly;
        Assert.Empty((await SyncPlanner.PlanAsync(s, job)).Actions);

        var down = _m.TempDir("gz-down");
        var dj = new SyncJobDefinition { LocalFolder = down, Bucket = b, Prefix = "z", Direction = SyncDirection.Download };
        var dp = await SyncPlanner.PlanAsync(s, dj);
        await RunAsync(settings, SyncPlanner.ToTransfers(s, dj, dp, settings));
        Assert.Equal(Md5(Path.Combine(local, "sub", "b.log")), Md5(Path.Combine(down, "sub", "b.log")));
        Assert.Empty((await SyncPlanner.PlanAsync(s, dj)).Actions);
    }

    [Fact]
    public async Task BucketSync_AcrossAccounts()
    {
        using var a = new S3Service(_m.NewAccount("nguon"));
        using var c = new S3Service(_m.NewAccount("dich"));
        var ba = NewBucket(); var bc = NewBucket();
        await a.CreateBucketAsync(ba, null, false);
        await c.CreateBucketAsync(bc, null, false);
        var tmp = _m.TempDir("bs");
        var settings = Small();
        await RunAsync(settings, new TransferItem[]
        {
            new UploadItem(a, Write(tmp, "big.bin", 11 * 1024 * 1024, 5), ba, "data/big.bin"),
        });
        await a.PutTextAsync(ba, "data/x.txt", "x1");
        await a.PutTextAsync(ba, "data/d/y.txt", "y1");
        await a.PutTextAsync(ba, "data/skip.tmp", "t");
        await c.PutTextAsync(bc, "mirror/old.txt", "old");

        var job = new SyncJobDefinition
        {
            Kind = SyncKind.BucketToBucket, SourceAccountId = a.Account.Id, SourceBucket = ba, SourcePrefix = "data",
            AccountId = c.Account.Id, Bucket = bc, Prefix = "mirror", Exclude = "*.tmp",
        };
        var plan = await SyncPlanner.PlanBucketsAsync(a, c, job);
        Assert.Equal(3, plan.Actions.Count(x => x.Type == SyncActionType.CopyToDest));
        Assert.DoesNotContain(plan.Actions, x => x.Type == SyncActionType.DeleteDest);
        await RunAsync(settings, SyncPlanner.ToBucketTransfers(a, c, job, plan));
        Assert.Equal("y1", await c.ReadTextAsync(bc, "mirror/d/y.txt"));
        Assert.Equal(11 * 1024 * 1024, (await c.GetObjectDetailsAsync(bc, "mirror/big.bin")).Size);

        // Chạy lại: không có gì (kể cả file multipart có ETag khác nhau).
        Assert.Empty((await SyncPlanner.PlanBucketsAsync(a, c, job)).Actions);

        // Sửa nguồn + mirror xoá thừa.
        await Task.Delay(1100);
        await a.PutTextAsync(ba, "data/x.txt", "x2-changed");
        job.DeleteExtraneous = true;
        var p2 = await SyncPlanner.PlanBucketsAsync(a, c, job);
        Assert.Contains(p2.Actions, x => x.Type == SyncActionType.CopyToDest && x.RelativePath == "x.txt");
        Assert.Contains(p2.Actions, x => x.Type == SyncActionType.DeleteDest && x.RelativePath == "old.txt");
        await RunAsync(settings, SyncPlanner.ToBucketTransfers(a, c, job, p2));
        Assert.Equal("x2-changed", await c.ReadTextAsync(bc, "mirror/x.txt"));
        Assert.Null(await c.TryGetObjectDetailsAsync(bc, "mirror/old.txt"));

        // Hai chiều: file mới ở mỗi bên được chép sang bên kia, rồi ổn định.
        var two = new SyncJobDefinition
        {
            Kind = SyncKind.BucketToBucket, SourceAccountId = a.Account.Id, SourceBucket = ba, SourcePrefix = "data",
            AccountId = c.Account.Id, Bucket = bc, Prefix = "mirror", Direction = SyncDirection.TwoWay, Exclude = "*.tmp",
        };
        await a.PutTextAsync(ba, "data/from-a.txt", "A");
        await c.PutTextAsync(bc, "mirror/from-c.txt", "C");
        var p3 = await SyncPlanner.PlanBucketsAsync(a, c, two);
        Assert.Contains(p3.Actions, x => x.Type == SyncActionType.CopyToDest && x.RelativePath == "from-a.txt");
        Assert.Contains(p3.Actions, x => x.Type == SyncActionType.CopyToSource && x.RelativePath == "from-c.txt");
        await RunAsync(settings, SyncPlanner.ToBucketTransfers(a, c, two, p3));
        Assert.Equal("C", await a.ReadTextAsync(ba, "data/from-c.txt"));
        Assert.Equal("A", await c.ReadTextAsync(bc, "mirror/from-a.txt"));
        Assert.Empty((await SyncPlanner.PlanBucketsAsync(a, c, two)).Actions);

        // Dòng lệnh.
        var store = new AccountStore(Path.Combine(_m.TempDir("bscli"), "a.json"), new XorProtector());
        store.Accounts.Add(a.Account); store.Accounts.Add(c.Account);
        var o = new StringWriter(); var e = new StringWriter();
        Assert.Equal(0, await new CliRunner(store, settings, o, e).RunAsync(new[] { "sync-buckets", "nguon", $"{ba}/data/", "dich", $"{bc}/mirror/", "--exclude", "*.tmp", "--dry-run" }));
        Assert.Contains("0 copy sang đích", o.ToString());
        Assert.Equal("", e.ToString());
    }
}
