using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using BucketDesk.Core;

namespace BucketDesk.Tests;

/// <summary>Chạy moto_server (giả lập S3) cục bộ cho test tích hợp. Đường dẫn qua biến MOTO_SERVER.</summary>
public sealed class MotoFixture : IDisposable
{
    private readonly Process? _proc;
    public string Endpoint { get; }
    public string Root { get; }

    public MotoFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), "bdtest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Root);
        AppPaths.Root = Path.Combine(Root, "appdata");
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop();
        Endpoint = $"http://127.0.0.1:{port}";
        var exe = Environment.GetEnvironmentVariable("MOTO_SERVER") ?? "/tmp/motoenv/bin/moto_server";
        _proc = Process.Start(new ProcessStartInfo(exe, $"-H 127.0.0.1 -p {port}") { RedirectStandardError = true, RedirectStandardOutput = true });
        _proc!.ErrorDataReceived += (_, _) => { }; _proc.BeginErrorReadLine();
        _proc.OutputDataReceived += (_, _) => { }; _proc.BeginOutputReadLine();
        using var http = new HttpClient();
        for (var i = 0; i < 100; i++)
        {
            try { http.GetAsync(Endpoint + "/").Wait(); return; } catch { Thread.Sleep(200); }
        }
        throw new Exception("moto_server không chạy");
    }

    public Account NewAccount(string name = "moto") => new()
    {
        Name = name, Kind = AccountKind.S3Compatible, Provider = "MinIO", Endpoint = Endpoint, Region = "us-east-1",
        AccessKeyId = "testing", SecretKey = "testing", ForcePathStyle = true,
    };

    public string TempDir(string name)
    {
        var d = Path.Combine(Root, name + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(d);
        return d;
    }

    public void Dispose()
    {
        try { _proc?.Kill(true); } catch { }
        try { Directory.Delete(Root, true); } catch { }
    }
}

[CollectionDefinition("moto")]
public sealed class MotoCollection : ICollectionFixture<MotoFixture> { }

public sealed class XorProtector : ISecretProtector
{
    public byte[] Protect(byte[] data) => data.Select(b => (byte)(b ^ 0x5A)).Reverse().ToArray();
    public byte[] Unprotect(byte[] data) => data.Reverse().Select(b => (byte)(b ^ 0x5A)).ToArray();
}
