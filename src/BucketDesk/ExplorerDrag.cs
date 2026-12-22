using System.Runtime.InteropServices;
using System.Text;
using Amazon.S3.Model;
using BucketDesk.Core;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace BucketDesk;

/// <summary>
/// Kéo file từ BucketDesk thả vào Explorer (hoặc Desktop, ứng dụng khác) mà không cần tải trước:
/// cung cấp "file ảo" (FileGroupDescriptorW + FileContents). Explorer đọc thẳng từ S3 qua IStream,
/// chạy nền nhờ IDataObjectAsyncCapability, tự hiện hộp tiến độ copy của Windows.
/// File đã nén / mã hoá phía máy được giải nén / giải mã trên đường đi.
/// </summary>
internal static class ExplorerDrag
{
    [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag(int fEscapePressed, int grfKeyState);
        [PreserveSig] int GiveFeedback(int dwEffect);
    }

    [ComImport, Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDataObjectAsyncCapability
    {
        void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool fDoOpAsync);
        void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool pfIsOpAsync);
        void StartOperation(IntPtr pbcReserved);
        void InOperation([MarshalAs(UnmanagedType.Bool)] out bool pfInAsyncOp);
        void EndOperation(int hResult, IntPtr pbcReserved, uint dwEffects);
    }

    [DllImport("ole32.dll")] private static extern int DoDragDrop(ComTypes.IDataObject pDataObj, IDropSource pDropSource, int dwOKEffects, out int pdwEffect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern ushort RegisterClipboardFormat(string format);
    [DllImport("kernel32.dll")] internal static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] internal static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] internal static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] internal static extern UIntPtr GlobalSize(IntPtr h);
    [DllImport("ole32.dll")] internal static extern void ReleaseStgMedium(ref ComTypes.STGMEDIUM medium);
    [DllImport("shell32.dll")] internal static extern int SHCreateStdEnumFmtEtc(uint cfmt, [In] ComTypes.FORMATETC[] afmt, out ComTypes.IEnumFORMATETC ppenumFormatEtc);

    public const int DROPEFFECT_COPY = 1, DROPEFFECT_MOVE = 2;

    internal sealed record VFile(string RelPath, bool IsDir, long Size, bool SizeKnown, DateTime? ModifiedUtc, S3Service Svc, string Bucket, string Key);

    private sealed class DropSource : IDropSource
    {
        public int QueryContinueDrag(int fEscapePressed, int grfKeyState)
        {
            if (fEscapePressed != 0) return 0x00040101;          // DRAGDROP_S_CANCEL
            if ((grfKeyState & 1) == 0) return 0x00040100;       // DRAGDROP_S_DROP (nhả chuột trái)
            return 0;
        }
        public int GiveFeedback(int dwEffect) => 0x00040102;     // DRAGDROP_S_USEDEFAULTCURSORS
    }

    /// <summary>Lập danh sách file ảo (duyệt đệ quy thư mục, đọc metadata để biết kích thước gốc của file đã mã hoá).</summary>
    public static async Task<List<VFile>> BuildAsync(S3Service s, string bucket, IReadOnlyList<S3Entry> entries, int maxFiles, CancellationToken ct = default)
    {
        var list = new List<VFile>();
        foreach (var e in entries.Where(e => !e.IsDeleted))
        {
            if (!e.IsFolder)
            {
                list.Add(new VFile(KeyPath.ToLocalRelative(e.Name), false, e.Size, true, e.LastModified?.ToUniversalTime(), s, bucket, e.Key));
                continue;
            }
            var folder = KeyPath.AsFolder(e.Key);
            var root = KeyPath.ToLocalRelative(KeyPath.Name(folder));
            list.Add(new VFile(root, true, 0, true, null, s, bucket, folder));
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root };
            foreach (var o in await s.ListAllAsync(bucket, folder, true, ct))
            {
                var rel = Path.Combine(root, KeyPath.ToLocalRelative(o.Key[folder.Length..]));
                // Thêm các thư mục cha trước file.
                var parent = Path.GetDirectoryName(rel);
                var chain = new Stack<string>();
                while (!string.IsNullOrEmpty(parent) && !dirs.Contains(parent)) { chain.Push(parent); parent = Path.GetDirectoryName(parent); }
                while (chain.Count > 0) { var d = chain.Pop(); dirs.Add(d); list.Add(new VFile(d, true, 0, true, null, s, bucket, "")); }
                if (o.IsFolder) { if (dirs.Add(rel)) list.Add(new VFile(rel, true, 0, true, null, s, bucket, o.Key)); continue; }
                list.Add(new VFile(rel, false, o.Size, true, o.LastModified?.ToUniversalTime(), s, bucket, o.Key));
                if (list.Count > maxFiles) throw new InvalidOperationException($"Quá {maxFiles:N0} file. Hãy dùng \"Tải về\" cho thư mục lớn.");
            }
        }
        // Đọc metadata để lấy kích thước / thời gian gốc (file nén / mã hoá phía máy). Chỉ làm khi ít file.
        var files = list.Where(f => !f.IsDir).ToList();
        if (files.Count <= 400)
        {
            using var gate = new SemaphoreSlim(16);
            var fixedUp = await Task.WhenAll(files.Select(async f =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var d = await f.Svc.GetObjectDetailsAsync(f.Bucket, f.Key, null, ct);
                    var size = f.Size;
                    var mtime = f.ModifiedUtc;
                    if (d.Metadata.ContainsKey(ClientCrypto.MetaMode) && d.Metadata.TryGetValue(ClientCrypto.MetaOrigSize, out var os) && long.TryParse(os, out var o))
                        size = o;
                    if (d.Metadata.TryGetValue("bd-mtime", out var mt) && long.TryParse(mt, out var unix))
                        mtime = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
                    return f with { Size = size, ModifiedUtc = mtime };
                }
                catch { return f; }
                finally { gate.Release(); }
            }));
            var map = fixedUp.GroupBy(f => f.RelPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            list = list.Select(f => !f.IsDir && map.TryGetValue(f.RelPath, out var nf) ? nf : f).ToList();
        }
        else
        {
            // Nhiều file: không biết chắc kích thước gốc của file mã hoá, để Explorer đọc tới hết.
            list = list.Select(f => f.IsDir ? f : f with { SizeKnown = false }).ToList();
        }
        list.RemoveAll(f => f.RelPath.Length >= 259);
        return list;
    }

    /// <summary>Bắt đầu kéo (gọi trên luồng UI trong sự kiện ItemDrag). Trả về hiệu ứng thả.</summary>
    public static int Run(List<VFile> files, Keyring? keys, bool autoDecode)
    {
        var data = new VirtualFileDataObject(files, keys, autoDecode);
        DoDragDrop(data, new DropSource(), DROPEFFECT_COPY | DROPEFFECT_MOVE, out var effect);
        return effect;
    }

    // ───────────────────────── IDataObject ─────────────────────────

    private sealed class VirtualFileDataObject : ComTypes.IDataObject, IDataObjectAsyncCapability
    {
        private const int DV_E_FORMATETC = unchecked((int)0x80040064);
        private const int E_NOTIMPL = unchecked((int)0x80004001);
        private const int OLE_E_ADVISENOTSUPPORTED = unchecked((int)0x80040003);

        private readonly List<VFile> _files;
        private readonly Keyring? _keys;
        private readonly bool _decode;
        private readonly short _cfDescriptor = (short)RegisterClipboardFormat("FileGroupDescriptorW");
        private readonly short _cfContents = (short)RegisterClipboardFormat("FileContents");
        private readonly short _cfEffect = (short)RegisterClipboardFormat("Preferred DropEffect");
        private readonly short _cfInternal = (short)RegisterClipboardFormat("BucketDesk.Entries");
        private readonly Dictionary<short, byte[]> _setData = new();
        private bool _async = true, _inOp;

        public VirtualFileDataObject(List<VFile> files, Keyring? keys, bool decode)
        {
            _files = files; _keys = keys; _decode = decode;
        }

        private ComTypes.FORMATETC[] Formats() => new[]
        {
            Fmt(_cfDescriptor, ComTypes.TYMED.TYMED_HGLOBAL, -1),
            Fmt(_cfContents, ComTypes.TYMED.TYMED_ISTREAM, 0),
            Fmt(_cfEffect, ComTypes.TYMED.TYMED_HGLOBAL, -1),
            Fmt(_cfInternal, ComTypes.TYMED.TYMED_HGLOBAL, -1),
        };

        private static ComTypes.FORMATETC Fmt(short cf, ComTypes.TYMED t, int lindex) => new()
        {
            cfFormat = cf, ptd = IntPtr.Zero, dwAspect = ComTypes.DVASPECT.DVASPECT_CONTENT, lindex = lindex, tymed = t,
        };

        private static IntPtr ToHGlobal(byte[] bytes)
        {
            var h = GlobalAlloc(0x0042 /* GMEM_MOVEABLE | GMEM_ZEROINIT */, (UIntPtr)Math.Max(1, bytes.Length));
            var p = GlobalLock(h);
            Marshal.Copy(bytes, 0, p, bytes.Length);
            GlobalUnlock(h);
            return h;
        }

        private byte[] Descriptor()
        {
            const int size = 592;
            var buf = new byte[4 + size * _files.Count];
            BitConverter.GetBytes(_files.Count).CopyTo(buf, 0);
            for (var i = 0; i < _files.Count; i++)
            {
                var f = _files[i];
                var o = 4 + i * size;
                uint flags = 0x04 /*ATTRIBUTES*/ | 0x4000 /*PROGRESSUI*/ | 0x80000000 /*UNICODE*/;
                if (!f.IsDir && f.SizeKnown) flags |= 0x40; // FILESIZE
                if (f.ModifiedUtc.HasValue) flags |= 0x20; // WRITESTIME
                BitConverter.GetBytes(flags).CopyTo(buf, o);
                BitConverter.GetBytes(f.IsDir ? 0x10u : 0x80u).CopyTo(buf, o + 36);
                if (f.ModifiedUtc.HasValue) BitConverter.GetBytes(f.ModifiedUtc.Value.ToFileTimeUtc()).CopyTo(buf, o + 56);
                if (!f.IsDir)
                {
                    BitConverter.GetBytes((uint)(f.Size >> 32)).CopyTo(buf, o + 64);
                    BitConverter.GetBytes((uint)(f.Size & 0xFFFFFFFF)).CopyTo(buf, o + 68);
                }
                var name = Encoding.Unicode.GetBytes(f.RelPath);
                Array.Copy(name, 0, buf, o + 72, Math.Min(name.Length, 518));
            }
            return buf;
        }

        public void GetData(ref ComTypes.FORMATETC format, out ComTypes.STGMEDIUM medium)
        {
            medium = new ComTypes.STGMEDIUM();
            var hg = (format.tymed & ComTypes.TYMED.TYMED_HGLOBAL) != 0;
            if (format.cfFormat == _cfDescriptor && hg)
            {
                medium.tymed = ComTypes.TYMED.TYMED_HGLOBAL;
                medium.unionmember = ToHGlobal(Descriptor());
                return;
            }
            if (format.cfFormat == _cfContents && (format.tymed & ComTypes.TYMED.TYMED_ISTREAM) != 0 &&
                format.lindex >= 0 && format.lindex < _files.Count && !_files[format.lindex].IsDir)
            {
                var stream = new S3ComStream(_files[format.lindex], _keys, _decode);
                medium.tymed = ComTypes.TYMED.TYMED_ISTREAM;
                medium.unionmember = Marshal.GetComInterfaceForObject(stream, typeof(ComTypes.IStream));
                return;
            }
            if (format.cfFormat == _cfEffect && hg)
            {
                medium.tymed = ComTypes.TYMED.TYMED_HGLOBAL;
                medium.unionmember = ToHGlobal(BitConverter.GetBytes(DROPEFFECT_COPY));
                return;
            }
            if (format.cfFormat == _cfInternal && hg)
            {
                medium.tymed = ComTypes.TYMED.TYMED_HGLOBAL;
                medium.unionmember = ToHGlobal(new byte[] { 1 });
                return;
            }
            if (hg && _setData.TryGetValue(format.cfFormat, out var bytes))
            {
                medium.tymed = ComTypes.TYMED.TYMED_HGLOBAL;
                medium.unionmember = ToHGlobal(bytes);
                return;
            }
            Marshal.ThrowExceptionForHR(DV_E_FORMATETC);
        }

        public void GetDataHere(ref ComTypes.FORMATETC format, ref ComTypes.STGMEDIUM medium) => Marshal.ThrowExceptionForHR(E_NOTIMPL);

        public int QueryGetData(ref ComTypes.FORMATETC format)
        {
            var hg = (format.tymed & ComTypes.TYMED.TYMED_HGLOBAL) != 0;
            if ((format.cfFormat == _cfDescriptor || format.cfFormat == _cfEffect || format.cfFormat == _cfInternal) && hg) return 0;
            if (format.cfFormat == _cfContents && (format.tymed & ComTypes.TYMED.TYMED_ISTREAM) != 0) return 0;
            if (hg && _setData.ContainsKey(format.cfFormat)) return 0;
            return DV_E_FORMATETC;
        }

        public int GetCanonicalFormatEtc(ref ComTypes.FORMATETC formatIn, out ComTypes.FORMATETC formatOut)
        {
            formatOut = formatIn;
            formatOut.ptd = IntPtr.Zero;
            return 0x00040130; // DATA_S_SAMEFORMATETC
        }

        public void SetData(ref ComTypes.FORMATETC formatIn, ref ComTypes.STGMEDIUM medium, bool release)
        {
            // Explorer gửi lại vài định dạng (Performed DropEffect, Paste Succeeded...). Lưu lại nếu là HGLOBAL.
            if (medium.tymed == ComTypes.TYMED.TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero)
            {
                var size = (int)GlobalSize(medium.unionmember);
                var p = GlobalLock(medium.unionmember);
                var bytes = new byte[size];
                if (size > 0) Marshal.Copy(p, bytes, 0, size);
                GlobalUnlock(medium.unionmember);
                _setData[formatIn.cfFormat] = bytes;
            }
            if (release) ReleaseStgMedium(ref medium);
        }

        public ComTypes.IEnumFORMATETC EnumFormatEtc(ComTypes.DATADIR direction)
        {
            if (direction != ComTypes.DATADIR.DATADIR_GET) Marshal.ThrowExceptionForHR(E_NOTIMPL);
            var f = Formats();
            Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)f.Length, f, out var e));
            return e;
        }

        public int DAdvise(ref ComTypes.FORMATETC pFormatetc, ComTypes.ADVF advf, ComTypes.IAdviseSink adviseSink, out int connection)
        {
            connection = 0;
            return OLE_E_ADVISENOTSUPPORTED;
        }

        public void DUnadvise(int connection) => Marshal.ThrowExceptionForHR(OLE_E_ADVISENOTSUPPORTED);

        public int EnumDAdvise(out ComTypes.IEnumSTATDATA enumAdvise)
        {
            enumAdvise = null!;
            return OLE_E_ADVISENOTSUPPORTED;
        }

        // IDataObjectAsyncCapability: cho phép Explorer copy ở luồng nền, ứng dụng không bị đứng.
        public void SetAsyncMode(bool fDoOpAsync) => _async = fDoOpAsync;
        public void GetAsyncMode(out bool pfIsOpAsync) => pfIsOpAsync = _async;
        public void StartOperation(IntPtr pbcReserved) => _inOp = true;
        public void InOperation(out bool pfInAsyncOp) => pfInAsyncOp = _inOp;
        public void EndOperation(int hResult, IntPtr pbcReserved, uint dwEffects)
        {
            _inOp = false;
            AppLog.Write(hResult >= 0 ? $"Đã kéo {_files.Count(f => !f.IsDir)} file ra ngoài" : $"Kéo ra ngoài lỗi 0x{hResult:X8}");
        }
    }

    // ───────────────────────── IStream đọc từ S3 ─────────────────────────

    private sealed class S3ComStream : ComTypes.IStream
    {
        private readonly VFile _f;
        private readonly Keyring? _keys;
        private readonly bool _decode;
        private Stream? _src;
        private GetObjectResponse? _resp;
        private long _pos;
        private bool _eof;

        public S3ComStream(VFile f, Keyring? keys, bool decode) { _f = f; _keys = keys; _decode = decode; }

        private void Open()
        {
            Close();
            _resp = Task.Run(async () =>
            {
                var c = await _f.Svc.ClientForAsync(_f.Bucket);
                return await c.GetObjectAsync(new GetObjectRequest { BucketName = _f.Bucket, Key = _f.Key });
            }).GetAwaiter().GetResult();
            var mode = _resp.Metadata.Keys.Contains("x-amz-meta-" + ClientCrypto.MetaMode) ? _resp.Metadata["x-amz-meta-" + ClientCrypto.MetaMode] : "";
            _src = _decode && !string.IsNullOrEmpty(mode)
                ? ClientCrypto.OpenDecoding(_resp.ResponseStream, mode, id => _keys?.PasswordFor(id))
                : _resp.ResponseStream;
            _pos = 0;
            _eof = false;
        }

        private void Close()
        {
            try { _src?.Dispose(); } catch { }
            try { _resp?.Dispose(); } catch { }
            _src = null; _resp = null;
        }

        private int Fill(byte[] buf, int count)
        {
            if (_eof) return 0;
            if (_src == null) Open();
            var got = 0;
            while (got < count)
            {
                var n = _src!.Read(buf, got, count - got);
                if (n == 0) { _eof = true; break; }
                got += n;
            }
            _pos += got;
            if (_eof) Close();
            return got;
        }

        public void Read(byte[] pv, int cb, IntPtr pcbRead)
        {
            int n;
            try { n = Fill(pv, cb); }
            catch (Exception ex)
            {
                AppLog.Write($"Kéo ra ngoài: lỗi đọc {_f.Bucket}/{_f.Key}: {TransferQueue.Describe(ex)}");
                Close();
                throw;
            }
            if (pcbRead != IntPtr.Zero) Marshal.WriteInt32(pcbRead, n);
        }

        public void Seek(long dlibMove, int dwOrigin, IntPtr plibNewPosition)
        {
            var target = dwOrigin switch { 0 => dlibMove, 1 => _pos + dlibMove, _ => _f.Size + dlibMove };
            if (target != _pos)
            {
                if (target < _pos || _src == null) Open();
                var skip = new byte[64 * 1024];
                while (_pos < target)
                {
                    var n = Fill(skip, (int)Math.Min(skip.Length, target - _pos));
                    if (n == 0) break;
                }
            }
            if (plibNewPosition != IntPtr.Zero) Marshal.WriteInt64(plibNewPosition, _pos);
        }

        public void Stat(out ComTypes.STATSTG pstatstg, int grfStatFlag)
        {
            pstatstg = new ComTypes.STATSTG
            {
                type = 2, // STGTY_STREAM
                cbSize = _f.SizeKnown ? _f.Size : 0,
                pwcsName = (grfStatFlag & 1) != 0 ? null! : Path.GetFileName(_f.RelPath),
            };
            if (_f.ModifiedUtc.HasValue)
            {
                var ft = _f.ModifiedUtc.Value.ToFileTimeUtc();
                pstatstg.mtime = new ComTypes.FILETIME { dwLowDateTime = (int)(ft & 0xFFFFFFFF), dwHighDateTime = (int)(ft >> 32) };
            }
        }

        public void CopyTo(ComTypes.IStream pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten)
        {
            var buf = new byte[256 * 1024];
            long total = 0;
            while (total < cb)
            {
                var n = Fill(buf, (int)Math.Min(buf.Length, cb - total));
                if (n == 0) break;
                pstm.Write(buf, n, IntPtr.Zero);
                total += n;
            }
            if (pcbRead != IntPtr.Zero) Marshal.WriteInt64(pcbRead, total);
            if (pcbWritten != IntPtr.Zero) Marshal.WriteInt64(pcbWritten, total);
        }

        private const int STG_E_INVALIDFUNCTION = unchecked((int)0x80030001);
        public void Write(byte[] pv, int cb, IntPtr pcbWritten) => Marshal.ThrowExceptionForHR(STG_E_INVALIDFUNCTION);
        public void SetSize(long libNewSize) => Marshal.ThrowExceptionForHR(STG_E_INVALIDFUNCTION);
        public void Commit(int grfCommitFlags) { }
        public void Revert() => Marshal.ThrowExceptionForHR(STG_E_INVALIDFUNCTION);
        public void LockRegion(long libOffset, long cb, int dwLockType) => Marshal.ThrowExceptionForHR(STG_E_INVALIDFUNCTION);
        public void UnlockRegion(long libOffset, long cb, int dwLockType) => Marshal.ThrowExceptionForHR(STG_E_INVALIDFUNCTION);
        public void Clone(out ComTypes.IStream ppstm) { ppstm = null!; Marshal.ThrowExceptionForHR(STG_E_INVALIDFUNCTION); }
    }
}
