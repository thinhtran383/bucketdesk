using BucketDesk.Core;

namespace BucketDesk.Tests;

public class UnitTests
{
    [Fact]
    public void AccountStore_KeepsSecretsOutOfPlainJson()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bd-acc-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "accounts.json");
        var s = new AccountStore(path, new XorProtector());
        s.Accounts.Add(new Account { Name = "a", AccessKeyId = "AKIA1", SecretKey = "SUPERSECRET123", SessionToken = "TOK999", ProxyPassword = "pw777" });
        s.Save();
        var raw = File.ReadAllText(path);
        Assert.DoesNotContain("SUPERSECRET123", raw);
        Assert.DoesNotContain("TOK999", raw);
        Assert.DoesNotContain("pw777", raw);
        Assert.Contains("AKIA1", raw);
        var s2 = new AccountStore(path, new XorProtector());
        s2.Load();
        Assert.Equal("SUPERSECRET123", s2.Accounts[0].SecretKey);
        Assert.Equal("TOK999", s2.Accounts[0].SessionToken);
        Assert.Equal("pw777", s2.Accounts[0].ProxyPassword);
        Assert.Same(s2.Accounts[0], s2.Find("A"));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void AccountStore_WrongKey_LeavesSecretEmpty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bd-acc-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "accounts.json");
        var s = new AccountStore(path, new XorProtector());
        s.Accounts.Add(new Account { Name = "a", SecretKey = "x" });
        s.Save();
        var s2 = new AccountStore(path, new ThrowingProtector());
        s2.Load();
        Assert.Equal("", s2.Accounts[0].SecretKey);
        Directory.Delete(dir, true);
    }

    private sealed class ThrowingProtector : ISecretProtector
    {
        public byte[] Protect(byte[] d) => d;
        public byte[] Unprotect(byte[] d) => throw new System.Security.Cryptography.CryptographicException();
    }

    [Theory]
    [InlineData("a/b/c.txt", "c.txt", "a/b/")]
    [InlineData("a/b/", "b", "a/")]
    [InlineData("c.txt", "c.txt", "")]
    public void KeyPath_NameParent(string key, string name, string parent)
    {
        Assert.Equal(name, KeyPath.Name(key));
        Assert.Equal(parent, KeyPath.Parent(key));
    }

    [Fact]
    public void KeyPath_Misc()
    {
        Assert.Equal(("bk", "x/y"), KeyPath.SplitUri("s3://bk/x/y"));
        Assert.Equal(("bk", ""), KeyPath.SplitUri("bk"));
        Assert.Equal("p/q/r.txt", KeyPath.Combine("p", "q\\r.txt"));
        Assert.Equal(Path.Combine("a_b", "c_"), KeyPath.ToLocalRelative("a:b/c?"));
    }

    [Fact]
    public void Wildcard_IncludeExclude()
    {
        var f = new WildcardFilter("*.jpg;*.png", "*thumb*");
        Assert.True(f.IsMatch("x/photo.JPG"));
        Assert.False(f.IsMatch("x/photo_thumb.jpg"));
        Assert.False(f.IsMatch("doc.txt"));
        var g = new WildcardFilter("logs/**;-*.tmp");
        Assert.True(g.IsMatch("logs/2024/a.log"));
        Assert.False(g.IsMatch("logs/a.tmp"));
        Assert.False(g.IsMatch("other/a.log"));
        Assert.True(new WildcardFilter().IsMatch("anything"));
    }

    [Fact]
    public void UploadRules_ResolveWithVariables()
    {
        var rules = new List<UploadRule>
        {
            new() { Mask = "*", Headers = { ["x-amz-meta-src"] = "{filename}" } },
            new() { Mask = "*.css;*.js", Headers = { ["Cache-Control"] = "max-age=31536000" }, StorageClass = "STANDARD_IA" },
            new() { Mask = "*", Bucket = "other", CannedAcl = "public-read" },
        };
        var o = UploadOptions.Resolve(rules, "site", "assets/app.js", @"C:\x\app.js", "assets/app.js", 10);
        Assert.Equal("max-age=31536000", o.Headers["Cache-Control"]);
        Assert.Equal("app.js", o.Headers["x-amz-meta-src"]);
        Assert.Equal("STANDARD_IA", o.StorageClass);
        Assert.Equal("", o.CannedAcl);
    }

    [Fact]
    public void Bytes_Format()
    {
        Assert.Equal("512 B", Bytes.Format(512));
        Assert.Equal("1.50 KB", Bytes.Format(1536));
        Assert.True(Bytes.IsPlainMd5ETag("\"d41d8cd98f00b204e9800998ecf8427e\""));
        Assert.False(Bytes.IsPlainMd5ETag("d41d8cd98f00b204e9800998ecf8427e-3"));
    }

    [Fact]
    public void Cors_JsonRoundTrip()
    {
        var rules = BucketConfig.CorsFromJson(BucketConfig.CorsTemplate);
        Assert.Single(rules);
        Assert.Contains("GET", rules[0].AllowedMethods);
        var back = BucketConfig.CorsFromJson(BucketConfig.CorsToJson(rules));
        Assert.Equal(3000, back[0].MaxAgeSeconds);
    }

    [Fact]
    public void Lifecycle_JsonRoundTrip()
    {
        var rules = BucketConfig.LifecycleFromJson(BucketConfig.LifecycleTemplate);
        Assert.Single(rules);
        Assert.Equal("logs/", rules[0].Filter.Prefix);
        Assert.Equal(365, rules[0].Expiration.Days);
        var json = BucketConfig.LifecycleToJson(rules);
        var again = BucketConfig.LifecycleFromJson(json);
        Assert.Equal("STANDARD_IA", again[0].Transitions[0].StorageClass.Value);
        Assert.Equal(7, again[0].AbortIncompleteMultipartUpload.DaysAfterInitiation);
    }

    [Fact]
    public async Task MultipartETag_MatchesFormula()
    {
        var f = Path.GetTempFileName();
        var data = new byte[11 * 1024 * 1024];
        new Random(1).NextBytes(data);
        await File.WriteAllBytesAsync(f, data);
        var tag = await MultipartETag.ComputeAsync(f, 5 * 1024 * 1024);
        Assert.EndsWith("-3", tag);
        File.Delete(f);
    }

    [Fact]
    public async Task Limiter_SlowsDown()
    {
        var l = new BandwidthLimiter { BytesPerSecond = 200 * 1024 };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 10; i++) await l.WaitAsync(64 * 1024, default); // 640 KB @ 200 KB/s ≈ 3.2 s, trừ 0 khởi đầu
        Assert.True(sw.Elapsed.TotalSeconds > 2.0, sw.Elapsed.ToString());
    }

    [Fact]
    public async Task Cli_HelpAndBadAccount()
    {
        var store = new AccountStore(Path.Combine(Path.GetTempPath(), "nope", "a.json"), new XorProtector());
        var o = new StringWriter(); var e = new StringWriter();
        var cli = new CliRunner(store, new AppSettings(), o, e);
        Assert.Equal(0, await cli.RunAsync(new[] { "help" }));
        Assert.Contains("bucketdesk sync", o.ToString());
        Assert.Equal(2, await cli.RunAsync(new[] { "ls", "khong-co" }));
    }
}
