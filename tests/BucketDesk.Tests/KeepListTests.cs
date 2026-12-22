using BucketDesk.Core;

namespace BucketDesk.Tests;

public class KeepListParseTests
{
    [Fact]
    public void Parse_AcceptsManyForms()
    {
        var text = "\uFEFFkey,size\n" +
                   "a/1.jpg,1234\n" +
                   "  /a/2.jpg  \n" +
                   "s3://bk/a/3.jpg\n" +
                   "s3://other/a/x.jpg\n" +
                   "https://bk.s3.amazonaws.com/a/4%20b.jpg\n" +
                   "https://s3.example.com/bk/a/5.jpg\n" +
                   "\"a/6,with,comma.jpg\",99\n" +
                   "a/7, ten co dau phay.txt\n" +
                   "a\\8.txt\n" +
                   "# ghi chú\n\n";
        var set = KeepList.Parse(text, "bk");
        Assert.Contains("a/1.jpg", set);
        Assert.Contains("a/2.jpg", set);
        Assert.Contains("a/3.jpg", set);
        Assert.DoesNotContain("a/x.jpg", set);
        Assert.Contains("a/4 b.jpg", set);
        Assert.Contains("a/5.jpg", set);
        Assert.Contains("a/6,with,comma.jpg", set);
        Assert.Contains("a/7, ten co dau phay.txt", set);
        Assert.Contains("a/8.txt", set);
        Assert.Equal(9, set.Count);
    }
}

[Collection("moto")]
public class KeepListIntegrationTests
{
    private readonly MotoFixture _m;
    public KeepListIntegrationTests(MotoFixture m) => _m = m;

    [Fact]
    public async Task Plan_Export_Delete()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = "bd-" + Guid.NewGuid().ToString("N")[..12];
        await s.CreateBucketAsync(b, null, false);
        for (var i = 0; i < 1500; i++) await s.PutTextAsync(b, $"img/{i:D4}.txt", new string('x', 10 + i % 7));
        await s.CreateFolderAsync(b, "img/empty");
        await s.PutTextAsync(b, "other/keep.txt", "k");

        // Giữ 200 file: 100 ghi key đầy đủ, 100 ghi tương đối so với prefix, thêm 3 key không tồn tại.
        var lines = Enumerable.Range(0, 100).Select(i => $"img/{i:D4}.txt")
            .Concat(Enumerable.Range(100, 100).Select(i => $"{i:D4}.txt"))
            .Concat(new[] { "img/khong-co-1.txt", "khong-co-2.txt", "img/khong-co-3.txt" });
        var keep = KeepList.Parse(string.Join("\n", lines), b);
        var progress = new List<long>();
        var plan = await KeepList.PlanAsync(s, b, "img", keep, new SyncProgressSink(progress));
        Assert.Equal(200, plan.KeepCount);
        Assert.Equal(1300, plan.ToDelete.Count);
        Assert.Equal(1, plan.FolderMarkersSkipped);
        Assert.Equal(3, plan.Missing.Count);
        Assert.Equal(plan.ToDelete.Sum(e => e.Size), plan.DeleteBytes);
        Assert.NotEmpty(progress);
        Assert.DoesNotContain(plan.ToDelete, e => e.Key.StartsWith("other/"));

        var csv = KeepList.ToCsv(plan.ToDelete);
        Assert.StartsWith("key,size,", csv);
        Assert.Equal(1301, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);

        Assert.Equal(1300, await KeepList.DeleteAsync(s, plan, false));
        var left = await s.ListAllAsync(b, "img/", true);
        Assert.Equal(201, left.Count); // 200 file + marker thư mục
        Assert.NotNull(await s.TryGetObjectDetailsAsync(b, "other/keep.txt"));
    }

    [Fact]
    public async Task Versioned_DeleteAllVersions()
    {
        using var s = new S3Service(_m.NewAccount());
        var b = "bd-" + Guid.NewGuid().ToString("N")[..12];
        await s.CreateBucketAsync(b, null, false);
        await BucketConfig.PutVersioningAsync(s, b, true);
        await s.PutTextAsync(b, "keep.txt", "1");
        await s.PutTextAsync(b, "drop.txt", "1");
        await s.PutTextAsync(b, "drop.txt", "22");
        var plan = await KeepList.PlanAsync(s, b, "", KeepList.Parse("keep.txt"));
        Assert.Single(plan.ToDelete);
        Assert.Equal(2, await KeepList.DeleteAsync(s, plan, true)); // cả 2 phiên bản của drop.txt
        Assert.Empty(await s.ListVersionsOfKeyAsync(b, "drop.txt"));
        Assert.Single(await s.ListVersionsOfKeyAsync(b, "keep.txt"));
    }

    private sealed class SyncProgressSink : IProgress<long>
    {
        private readonly List<long> _l;
        public SyncProgressSink(List<long> l) => _l = l;
        public void Report(long v) { lock (_l) _l.Add(v); }
    }
}
