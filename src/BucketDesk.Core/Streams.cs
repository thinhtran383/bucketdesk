using System.Diagnostics;

namespace BucketDesk.Core;

/// <summary>Giới hạn băng thông chung cho mọi lượt truyền (token bucket).</summary>
public sealed class BandwidthLimiter
{
    private readonly object _lock = new();
    private long _bytesPerSecond;
    private double _tokens;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _last;

    public long BytesPerSecond
    {
        get => Interlocked.Read(ref _bytesPerSecond);
        set { Interlocked.Exchange(ref _bytesPerSecond, Math.Max(0, value)); lock (_lock) _tokens = 0; }
    }

    /// <summary>Trả về số ms cần chờ trước khi được dùng <paramref name="bytes"/>.</summary>
    private int Reserve(int bytes)
    {
        var rate = BytesPerSecond;
        if (rate <= 0) return 0;
        lock (_lock)
        {
            var now = _clock.Elapsed.TotalSeconds;
            _tokens = Math.Min(rate, _tokens + (now - _last) * rate); // tối đa 1 giây dồn lại
            _last = now;
            _tokens -= bytes;
            return _tokens >= 0 ? 0 : (int)Math.Ceiling(-_tokens / rate * 1000);
        }
    }

    public async ValueTask WaitAsync(int bytes, CancellationToken ct)
    {
        var ms = Reserve(bytes);
        if (ms > 0) await Task.Delay(ms, ct);
    }

    public void Wait(int bytes)
    {
        var ms = Reserve(bytes);
        if (ms > 0) Thread.Sleep(ms);
    }
}

/// <summary>Bọc stream đọc: giới hạn băng thông + báo tiến độ (kể cả khi SDK tua lại để thử lại).</summary>
public sealed class ProgressStream : Stream
{
    private readonly Stream _inner;
    private readonly BandwidthLimiter? _limiter;
    private readonly Action<long> _onDelta;
    private readonly bool _leaveOpen;
    private long _reported;
    private const int Chunk = 64 * 1024;

    public ProgressStream(Stream inner, BandwidthLimiter? limiter, Action<long> onDelta, bool leaveOpen = false)
    {
        _inner = inner; _limiter = limiter; _onDelta = onDelta; _leaveOpen = leaveOpen;
        _reported = inner.CanSeek ? inner.Position : 0;
        _base = _reported;
    }

    private readonly long _base;

    private void ReportPosition()
    {
        var pos = _inner.CanSeek ? _inner.Position : _reported;
        var d = pos - _reported;
        if (d != 0) { _reported = pos; _onDelta(d); }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        count = Math.Min(count, Chunk);
        _limiter?.Wait(count);
        var n = _inner.Read(buffer, offset, count);
        if (_inner.CanSeek) ReportPosition(); else { _reported += n; _onDelta(n); }
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (buffer.Length > Chunk) buffer = buffer[..Chunk];
        if (_limiter != null) await _limiter.WaitAsync(buffer.Length, ct);
        var n = await _inner.ReadAsync(buffer, ct);
        if (_inner.CanSeek) ReportPosition(); else { _reported += n; _onDelta(n); }
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position
    {
        get => _inner.Position;
        set { _inner.Position = value; ReportPosition(); }
    }
    public override long Seek(long offset, SeekOrigin origin) { var r = _inner.Seek(offset, origin); ReportPosition(); return r; }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>Huỷ phần tiến độ đã báo (dùng khi thất bại để không đếm hai lần).</summary>
    public long ReportedSinceStart => _reported - _base;

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_leaveOpen) _inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Một đoạn [start, start+length) của stream có thể tua, xem như stream riêng.</summary>
public sealed class SubStream : Stream
{
    private readonly Stream _inner;
    private readonly long _start;
    private readonly long _length;
    private long _pos;

    public SubStream(Stream inner, long start, long length)
    {
        _inner = inner; _start = start; _length = length;
        _inner.Position = start;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var remaining = _length - _pos;
        if (remaining <= 0) return 0;
        if (count > remaining) count = (int)remaining;
        _inner.Position = _start + _pos;
        var n = _inner.Read(buffer, offset, count);
        _pos += n;
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var remaining = _length - _pos;
        if (remaining <= 0) return 0;
        if (buffer.Length > remaining) buffer = buffer[..(int)remaining];
        _inner.Position = _start + _pos;
        var n = await _inner.ReadAsync(buffer, ct);
        _pos += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, _length); }
    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, _ => _length + offset };
        return _pos;
    }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
}
