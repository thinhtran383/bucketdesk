using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BucketDesk.Core;

public enum CompressionPreset { Fastest, Optimal, SmallestSize }

/// <summary>Mật khẩu dùng cho mã hoá phía máy. Lưu trong keys.json, mật khẩu được bảo vệ bằng ISecretProtector (DPAPI).</summary>
public sealed class Keyring
{
    public sealed class KeyEntry
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        public DateTime Added { get; set; } = DateTime.Now;
        public string Protected { get; set; } = "";
        [JsonIgnore] public string Password { get; set; } = "";
        public override string ToString() => $"{Id}  {Label}  ({Added:yyyy-MM-dd})";
    }

    public List<KeyEntry> Keys { get; set; } = new();
    public string ActiveId { get; set; } = "";

    [JsonIgnore] public KeyEntry? Active => Keys.FirstOrDefault(k => k.Id == ActiveId);

    public string? PasswordFor(string keyId) => Keys.FirstOrDefault(k => k.Id == keyId)?.Password;

    /// <summary>Thêm mật khẩu (hoặc lấy lại nếu đã có). Trả về Id khoá.</summary>
    public KeyEntry Add(string password, string label, bool makeActive)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("Mật khẩu rỗng.");
        var id = ClientCrypto.KeyId(password);
        var k = Keys.FirstOrDefault(x => x.Id == id);
        if (k == null) Keys.Add(k = new KeyEntry { Id = id, Label = label, Password = password });
        if (makeActive) ActiveId = id;
        return k;
    }

    public static Keyring Load(string path, ISecretProtector protector)
    {
        if (!File.Exists(path)) return new Keyring();
        var r = JsonSerializer.Deserialize<Keyring>(File.ReadAllText(path)) ?? new Keyring();
        foreach (var k in r.Keys)
        {
            try { k.Password = Encoding.UTF8.GetString(protector.Unprotect(Convert.FromBase64String(k.Protected))); }
            catch { k.Password = ""; }
        }
        r.Keys.RemoveAll(k => k.Password.Length == 0 && k.Protected.Length == 0);
        return r;
    }

    public void Save(string path, ISecretProtector protector)
    {
        foreach (var k in Keys.Where(k => k.Password.Length > 0))
            k.Protected = Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(k.Password)));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, true);
    }
}

public sealed class EncodeResult
{
    public string Mode { get; set; } = "";      // "gzip" hoặc "bdx1"
    public long OriginalSize { get; set; }
    public string OriginalMd5 { get; set; } = "";
    public long EncodedSize { get; set; }
    public string KeyId { get; set; } = "";
    public bool Compressed { get; set; }
}

/// <summary>
/// Nén (gzip) và/hoặc mã hoá phía máy trước khi upload.
/// Định dạng mã hoá "BDX1": AES-256-GCM theo từng khối 1 MiB, khoá dẫn xuất từ mật khẩu bằng PBKDF2-SHA256
/// (200.000 vòng, salt ngẫu nhiên mỗi file). Mỗi khối có tag xác thực riêng; khối cuối được đánh dấu để phát hiện file bị cắt.
/// </summary>
public static class ClientCrypto
{
    public const string MetaMode = "bd-cse";
    public const string MetaOrigSize = "bd-orig-size";
    public const string MetaOrigMd5 = "bd-orig-md5";
    public const string MetaKeyId = "bd-keyid";
    public const string MetaOrigType = "bd-orig-type";

    private static readonly byte[] Magic = "BDX1"u8.ToArray();
    public const int HeaderSize = 4 + 1 + 1 + 4 + 16 + 8 + 4 + 16; // 54
    internal const int ChunkSize = 1 << 20;
    private const int Iterations = 200_000;

    public static string KeyId(string password)
    {
        var d = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), "BucketDesk.keyid.v1"u8.ToArray(), 100_000, HashAlgorithmName.SHA256, 32);
        return Convert.ToHexString(d)[..16].ToLowerInvariant();
    }

    internal static byte[] DeriveKey(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    public static CompressionLevel Level(CompressionPreset p) => p switch
    {
        CompressionPreset.Fastest => CompressionLevel.Fastest,
        CompressionPreset.SmallestSize => CompressionLevel.SmallestSize,
        _ => CompressionLevel.Optimal,
    };

    /// <summary>Biến file nguồn thành file đích đã nén / mã hoá.</summary>
    public static async Task<EncodeResult> EncodeFileAsync(string src, string dst, bool compress, string? password,
        CompressionPreset level = CompressionPreset.Optimal, Action<long>? progress = null, CancellationToken ct = default)
    {
        if (!compress && string.IsNullOrEmpty(password)) throw new ArgumentException("Không có gì để làm.");
        var r = new EncodeResult { Compressed = compress, Mode = string.IsNullOrEmpty(password) ? "gzip" : "bdx1" };
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        await using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true))
        await using (var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
        {
            Stream sink = output;
            BdxEncryptStream? enc = null;
            if (!string.IsNullOrEmpty(password))
            {
                r.KeyId = KeyId(password);
                sink = enc = new BdxEncryptStream(output, password, r.KeyId, compress);
            }
            GZipStream? gz = compress ? new GZipStream(sink, Level(level), leaveOpen: true) : null;
            var target = (Stream?)gz ?? sink;
            var buf = new byte[256 * 1024];
            int n;
            while ((n = await input.ReadAsync(buf, ct)) > 0)
            {
                md5.AppendData(buf, 0, n);
                await target.WriteAsync(buf.AsMemory(0, n), ct);
                r.OriginalSize += n;
                progress?.Invoke(n);
            }
            if (gz != null) await gz.DisposeAsync();
            if (enc != null) await enc.DisposeAsync();
            await output.FlushAsync(ct);
        }
        r.OriginalMd5 = Bytes.Md5Hex(md5.GetHashAndReset());
        r.EncodedSize = new FileInfo(dst).Length;
        return r;
    }

    /// <summary>Mở stream đọc ra nội dung gốc từ dữ liệu đã nén / mã hoá.</summary>
    public static Stream OpenDecoding(Stream raw, string mode, Func<string, string?> passwordFor)
    {
        switch (mode)
        {
            case "gzip":
                return new GZipStream(raw, CompressionMode.Decompress);
            case "bdx1":
                var dec = new BdxDecryptStream(raw, passwordFor);
                return dec.Compressed ? new GZipStream(dec, CompressionMode.Decompress) : dec;
            default:
                throw new NotSupportedException($"Kiểu mã hoá phía máy không rõ: {mode}");
        }
    }

    /// <summary>Giải nén / giải mã file. Trả về (kích thước, md5) của nội dung gốc.</summary>
    public static async Task<(long Size, string Md5)> DecodeFileAsync(string src, string dst, string mode, Func<string, string?> passwordFor,
        CancellationToken ct = default)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long total = 0;
        await using (var raw = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true))
        await using (var input = OpenDecoding(raw, mode, passwordFor))
        await using (var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
        {
            var buf = new byte[256 * 1024];
            int n;
            while ((n = await input.ReadAsync(buf, ct)) > 0)
            {
                md5.AppendData(buf, 0, n);
                await output.WriteAsync(buf.AsMemory(0, n), ct);
                total += n;
            }
        }
        return (total, Bytes.Md5Hex(md5.GetHashAndReset()));
    }

    internal static byte[] BuildHeader(bool compressed, byte[] salt, byte[] noncePrefix, string keyId, int iterations)
    {
        var h = new byte[HeaderSize];
        Magic.CopyTo(h, 0);
        h[4] = 1;
        h[5] = (byte)(compressed ? 1 : 0);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(6), iterations);
        salt.CopyTo(h, 10);
        noncePrefix.CopyTo(h, 26);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(34), ChunkSize);
        Encoding.ASCII.GetBytes(keyId.PadRight(16)[..16]).CopyTo(h, 38);
        return h;
    }

    internal static byte[] Nonce(byte[] prefix, int index)
    {
        var n = new byte[12];
        prefix.CopyTo(n, 0);
        BinaryPrimitives.WriteInt32BigEndian(n.AsSpan(8), index);
        return n;
    }

    internal static byte[] Aad(byte[] header, int index, bool last)
    {
        var a = new byte[header.Length + 5];
        header.CopyTo(a, 0);
        BinaryPrimitives.WriteInt32BigEndian(a.AsSpan(header.Length), index);
        a[^1] = (byte)(last ? 1 : 0);
        return a;
    }

    internal const int Iter = Iterations;
}

/// <summary>Stream chỉ ghi: mã hoá theo khối AES-256-GCM, ghi header BDX1.</summary>
public sealed class BdxEncryptStream : Stream
{
    private readonly Stream _out;
    private readonly AesGcm _aes;
    private readonly byte[] _header;
    private readonly byte[] _prefix;
    private readonly byte[] _buf = new byte[ClientCrypto.ChunkSize];
    private int _len;
    private int _index;
    private bool _done;

    public BdxEncryptStream(Stream output, string password, string keyId, bool compressed)
    {
        _out = output;
        var salt = RandomNumberGenerator.GetBytes(16);
        _prefix = RandomNumberGenerator.GetBytes(8);
        _aes = new AesGcm(ClientCrypto.DeriveKey(password, salt, ClientCrypto.Iter), 16);
        _header = ClientCrypto.BuildHeader(compressed, salt, _prefix, keyId, ClientCrypto.Iter);
        _out.Write(_header);
    }

    private void Emit(bool last)
    {
        var cipher = new byte[_len];
        var tag = new byte[16];
        _aes.Encrypt(ClientCrypto.Nonce(_prefix, _index), _buf.AsSpan(0, _len), cipher, tag, ClientCrypto.Aad(_header, _index, last));
        var lenField = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(lenField, (uint)_len | (last ? 0x80000000u : 0));
        _out.Write(lenField);
        _out.Write(cipher);
        _out.Write(tag);
        _index++;
        _len = 0;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            if (_len == _buf.Length) Emit(false);
            var n = Math.Min(data.Length, _buf.Length - _len);
            data[..n].CopyTo(_buf.AsSpan(_len));
            _len += n;
            data = data[n..];
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        Write(buffer.AsSpan(offset, count));
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_done)
        {
            _done = true;
            Emit(true);
            _aes.Dispose();
        }
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Stream chỉ đọc: giải mã dữ liệu BDX1 (đọc tuần tự, dùng được với stream mạng).</summary>
public sealed class BdxDecryptStream : Stream
{
    private readonly Stream _in;
    private readonly AesGcm _aes;
    private readonly byte[] _header = new byte[ClientCrypto.HeaderSize];
    private readonly byte[] _prefix = new byte[8];
    private byte[] _plain = Array.Empty<byte>();
    private int _pos;
    private int _index;
    private bool _sawLast;
    public bool Compressed { get; }
    public string KeyId { get; }

    public BdxDecryptStream(Stream input, Func<string, string?> passwordFor)
    {
        _in = input;
        ReadExact(_header);
        if (!_header.AsSpan(0, 4).SequenceEqual("BDX1"u8) || _header[4] != 1) throw new InvalidDataException("Không phải file mã hoá BucketDesk (BDX1).");
        Compressed = (_header[5] & 1) != 0;
        var iterations = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(6));
        var salt = _header.AsSpan(10, 16).ToArray();
        _header.AsSpan(26, 8).CopyTo(_prefix);
        if (BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(34)) != ClientCrypto.ChunkSize) throw new InvalidDataException("Kích thước khối không hỗ trợ.");
        KeyId = Encoding.ASCII.GetString(_header, 38, 16).Trim();
        var password = passwordFor(KeyId);
        if (string.IsNullOrEmpty(password))
            throw new MissingPasswordException(KeyId);
        _aes = new AesGcm(ClientCrypto.DeriveKey(password, salt, iterations), 16);
    }

    private bool ReadExact(Span<byte> buf, bool allowEof = false)
    {
        var got = 0;
        while (got < buf.Length)
        {
            var n = _in.Read(buf[got..]);
            if (n == 0)
            {
                if (allowEof && got == 0) return false;
                throw new InvalidDataException("File mã hoá bị cắt cụt.");
            }
            got += n;
        }
        return true;
    }

    private bool NextChunk()
    {
        if (_sawLast) return false;
        Span<byte> lenField = stackalloc byte[4];
        if (!ReadExact(lenField, allowEof: true)) throw new InvalidDataException("File mã hoá bị cắt cụt (thiếu khối cuối).");
        var raw = BinaryPrimitives.ReadUInt32LittleEndian(lenField);
        var last = (raw & 0x80000000u) != 0;
        var len = (int)(raw & 0x7FFFFFFF);
        if (len > ClientCrypto.ChunkSize) throw new InvalidDataException("Khối mã hoá hỏng.");
        var cipher = new byte[len];
        var tag = new byte[16];
        ReadExact(cipher);
        ReadExact(tag);
        _plain = new byte[len];
        try { _aes.Decrypt(ClientCrypto.Nonce(_prefix, _index), cipher, tag, _plain, ClientCrypto.Aad(_header, _index, last)); }
        catch (CryptographicException) { throw new InvalidDataException("Sai mật khẩu hoặc dữ liệu đã bị sửa (xác thực AES-GCM thất bại)."); }
        _pos = 0;
        _index++;
        _sawLast = last;
        return true;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        while (_pos >= _plain.Length)
            if (!NextChunk()) return 0;
        var n = Math.Min(buffer.Length, _plain.Length - _pos);
        _plain.AsSpan(_pos, n).CopyTo(buffer);
        _pos += n;
        return n;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => ValueTask.FromResult(Read(buffer.Span));
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Read(buffer, offset, count));

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _aes?.Dispose(); _in.Dispose(); }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

public sealed class MissingPasswordException : InvalidOperationException
{
    public string KeyId { get; }
    public MissingPasswordException(string keyId)
        : base($"Chưa có mật khẩu cho khoá {keyId}. Thêm ở Công cụ > Mật khẩu mã hoá phía máy, rồi bấm Thử lại.") => KeyId = keyId;
}
