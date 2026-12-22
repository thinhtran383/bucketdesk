using System.Text;
using BucketDesk.Core;

namespace BucketDesk;

/// <summary>Xem trước: văn bản, ảnh, hoặc hex.</summary>
internal sealed class PreviewPanel : UserControl
{
    private readonly TextBox _text = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 10), BackColor = SystemColors.Window };
    private readonly PictureBox _pic = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Visible = false };
    private readonly RadioButton _auto = new() { Text = "Tự động", AutoSize = true, Checked = true };
    private readonly RadioButton _hex = new() { Text = "Hex", AutoSize = true };
    private readonly RadioButton _asText = new() { Text = "Văn bản", AutoSize = true };
    private readonly Label _info = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(12, 6, 3, 3) };
    private (S3Service s, string bucket, S3Entry e, string? version)? _current;
    private CancellationTokenSource? _cts;
    public Keyring? Keys { get; set; }

    public PreviewPanel()
    {
        Controls.Add(_text); Controls.Add(_pic);
        Controls.Add(Ui.Bar(_auto, _asText, _hex, _info));
        foreach (var r in new[] { _auto, _hex, _asText }) r.CheckedChanged += (_, _) => { if (((RadioButton)r!).Checked) Reload(); };
    }

    public void Clear(string message = "")
    {
        _cts?.Cancel();
        _current = null;
        _pic.Image?.Dispose(); _pic.Image = null; _pic.Visible = false;
        _text.Visible = true; _text.Text = message; _info.Text = "";
    }

    public void Show(S3Service s, string bucket, S3Entry e, string? versionId = null)
    {
        _current = (s, bucket, e, versionId);
        Reload();
    }

    private void Reload()
    {
        if (_current is not { } c) return;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        var isImage = ContentTypes.IsImage(c.e.Key) && c.e.Size <= 25 * 1024 * 1024;
        var isText = ContentTypes.IsText(null, c.e.Key);
        var mode = _hex.Checked ? 2 : _asText.Checked ? 1 : isImage ? 3 : isText ? 1 : 2;
        var max = mode switch { 3 => c.e.Size, 2 => 4096L, _ => 256 * 1024L };
        _info.Text = "Đang tải…";
        Ui.Run(this, async () =>
        {
            var size = c.e.Size;
            byte[] data;
            var det = await c.s.GetObjectDetailsAsync(c.bucket, c.e.Key, c.version, cts.Token);
            if (det.Metadata.TryGetValue(ClientCrypto.MetaMode, out var cse))
            {
                // File nén / mã hoá phía máy: giải ra để xem (giới hạn 64 MB dữ liệu gốc trên S3).
                if (det.Size > 64 * 1024 * 1024) { _info.Text = ""; _text.Text = "File nén / mã hoá lớn, hãy tải về để xem."; return; }
                var raw = await c.s.ReadRangeAsync(c.bucket, c.e.Key, 0, c.version, cts.Token);
                if (det.Metadata.TryGetValue(ClientCrypto.MetaOrigSize, out var os) && long.TryParse(os, out var o)) size = o;
                if (mode == 3 && size > 25 * 1024 * 1024) { mode = 2; max = 4096; }
                data = await Task.Run(() =>
                {
                    using var dec = ClientCrypto.OpenDecoding(new MemoryStream(raw), cse, id => Keys?.PasswordFor(id));
                    using var ms = new MemoryStream();
                    var buf = new byte[64 * 1024];
                    int n;
                    while (ms.Length < max && (n = dec.Read(buf, 0, (int)Math.Min(buf.Length, max - ms.Length))) > 0) ms.Write(buf, 0, n);
                    return ms.ToArray();
                }, cts.Token);
            }
            else data = await c.s.ReadRangeAsync(c.bucket, c.e.Key, max, c.version, cts.Token);
            if (cts.IsCancellationRequested) return;
            _pic.Image?.Dispose(); _pic.Image = null;
            if (mode == 3)
            {
                try
                {
                    using var ms = new MemoryStream(data);
                    _pic.Image = Image.FromStream(ms);
                    _pic.Visible = true; _text.Visible = false;
                    _info.Text = $"{_pic.Image.Width}×{_pic.Image.Height}, {Bytes.Format(data.Length)}";
                    return;
                }
                catch { mode = 2; data = data.Take(4096).ToArray(); }
            }
            _pic.Visible = false; _text.Visible = true;
            _text.Text = mode == 1 ? DecodeText(data) : Hex(data);
            _info.Text = data.Length < size ? $"Hiện {Bytes.Format(data.Length)} đầu / {Bytes.Format(size)}" : Bytes.Format(data.Length);
        }, "Không xem trước được");
    }

    private static string DecodeText(byte[] data)
    {
        var s = new UTF8Encoding(false, false).GetString(data);
        return s.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
    }

    public static string Hex(byte[] data)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < data.Length; i += 16)
        {
            sb.Append(i.ToString("X8")).Append("  ");
            for (var j = 0; j < 16; j++) sb.Append(i + j < data.Length ? data[i + j].ToString("X2") + " " : "   ");
            sb.Append(' ');
            for (var j = 0; j < 16 && i + j < data.Length; j++) { var b = data[i + j]; sb.Append(b is >= 32 and < 127 ? (char)b : '.'); }
            sb.AppendLine();
        }
        return sb.ToString();
    }
}

/// <summary>Danh sách phiên bản của file (hoặc mọi phiên bản trong thư mục).</summary>
internal sealed class VersionsPanel : UserControl
{
    private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false };
    private readonly Label _info = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(12, 8, 3, 3) };
    private S3Service? _s;
    private string _bucket = "";
    private string _prefix = "";
    private bool _exact;

    public event Action<S3Service, string, VersionEntry>? DownloadRequested;
    public event Action<S3Service, string, VersionEntry>? PreviewRequested;
    public event Action<S3Service, string, VersionEntry>? UrlRequested;
    public event Action? Changed;

    public VersionsPanel()
    {
        foreach (var (h, w) in new[] { ("Key", 300), ("Version ID", 260), ("Mới nhất", 70), ("Kích thước", 90), ("Sửa lúc", 140), ("Storage class", 110), ("ETag", 240) })
            _list.Columns.Add(h, w);
        Ui.StyleList(_list);
        _list.BorderStyle = BorderStyle.FixedSingle;
        Controls.Add(_list);
        Controls.Add(Ui.Bar(
            Ui.Btn("Tải phiên bản", (_, _) => { foreach (var v in Selected()) DownloadRequested?.Invoke(_s!, _bucket, v); }, 120, "download"),
            Ui.Btn("Xem trước", (_, _) => { var v = Selected().FirstOrDefault(); if (v != null) PreviewRequested?.Invoke(_s!, _bucket, v); }, 100, "eye"),
            Ui.Btn("Đưa về hiện tại", (_, _) => RestoreSelected(), 130, "history"),
            Ui.Btn("Xoá vĩnh viễn", (_, _) => DeleteSelected(), 120, "delete"),
            Ui.Btn("URL", (_, _) => { var v = Selected().FirstOrDefault(); if (v != null) UrlRequested?.Invoke(_s!, _bucket, v); }, 70, "link"),
            Ui.Btn("Làm mới", (_, _) => Ui.Run(this, LoadAsync), 90, "refresh"),
            _info));
    }

    private List<VersionEntry> Selected() => _list.SelectedItems.Cast<ListViewItem>().Select(i => (VersionEntry)i.Tag!).ToList();

    public void Clear() { _s = null; _list.Items.Clear(); _info.Text = "Chọn một file hoặc thư mục."; }

    public Task ShowAsync(S3Service s, string bucket, string keyOrPrefix, bool exactKey)
    {
        _s = s; _bucket = bucket; _prefix = keyOrPrefix; _exact = exactKey;
        return LoadAsync();
    }

    private async Task LoadAsync()
    {
        if (_s == null) return;
        _list.BeginUpdate();
        _list.Items.Clear();
        var count = 0;
        await foreach (var page in _s.ListVersionsAsync(_bucket, _prefix))
        {
            foreach (var v in page)
            {
                if (_exact && v.Key != _prefix) continue;
                var it = new ListViewItem(new[]
                {
                    v.Key, v.VersionId, v.IsLatest ? "✓" : "", v.IsDeleteMarker ? "(dấu xoá)" : Bytes.Format(v.Size),
                    $"{v.LastModified:yyyy-MM-dd HH:mm:ss}", v.StorageClass, v.ETag,
                }) { Tag = v };
                if (v.IsDeleteMarker) it.ForeColor = Color.Firebrick;
                _list.Items.Add(it);
                if (++count >= 5000) break;
            }
            if (count >= 5000) break;
        }
        _list.EndUpdate();
        _info.Text = count == 0 ? "Không có phiên bản (bucket chưa bật versioning?)" : $"{count} phiên bản" + (count >= 5000 ? " (hiện 5000 đầu)" : "");
    }

    private void RestoreSelected()
    {
        var v = Selected().FirstOrDefault(x => !x.IsDeleteMarker);
        if (v == null || _s == null) return;
        if (!Ui.Confirm(FindForm(), $"Đưa phiên bản {v.VersionId} của {v.Key} thành phiên bản hiện tại?")) return;
        Ui.Run(this, async () => { await _s.RestoreVersionAsync(_bucket, v.Key, v.VersionId); await LoadAsync(); Changed?.Invoke(); });
    }

    private void DeleteSelected()
    {
        var sel = Selected();
        if (sel.Count == 0 || _s == null) return;
        if (!Ui.Confirm(FindForm(), $"Xoá VĨNH VIỄN {sel.Count} phiên bản? Không khôi phục được.")) return;
        Ui.Run(this, async () =>
        {
            await _s.DeleteKeysAsync(_bucket, sel.Select(v => new Amazon.S3.Model.KeyVersion { Key = v.Key, VersionId = v.VersionId }));
            await LoadAsync();
            Changed?.Invoke();
        });
    }
}
