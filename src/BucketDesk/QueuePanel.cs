using BucketDesk.Core;

namespace BucketDesk;

/// <summary>Bảng hàng đợi truyền file: tiến độ, tốc độ, tạm dừng / tiếp tục / huỷ / thử lại.</summary>
internal sealed class QueuePanel : UserControl
{
    private readonly TransferQueue _queue;
    private readonly ListView _list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, VirtualMode = true, OwnerDraw = true, HideSelection = false,
    };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly NumericUpDown _limit = new() { Maximum = 10_000_000, Increment = 256, Width = 90 };
    private readonly NumericUpDown _parallel = new() { Minimum = 1, Maximum = 32, Width = 50 };
    private readonly Label _summary = new() { AutoSize = true, Margin = new Padding(10, 8, 3, 3) };
    private IReadOnlyList<TransferItem> _snap = Array.Empty<TransferItem>();
    private readonly AppSettings _settings;

    public event Action? SettingsChanged;

    public QueuePanel(TransferQueue queue, AppSettings settings)
    {
        _queue = queue; _settings = settings;
        foreach (var (h, w) in new[] { ("Loại", 70), ("Nguồn", 300), ("Đích", 300), ("Kích thước", 90), ("Tiến độ", 120), ("Tốc độ", 90), ("Trạng thái", 90), ("Ghi chú / lỗi", 300) })
            _list.Columns.Add(h, w);
        _list.RetrieveVirtualItem += (_, e) => e.Item = MakeItem(e.ItemIndex);
        _list.DrawColumnHeader += (_, e) => e.DrawDefault = true;
        _list.DrawItem += (_, _) => { };
        _list.DrawSubItem += DrawSubItem;
        _limit.Value = Math.Min(_limit.Maximum, settings.BandwidthLimitKBps);
        _parallel.Value = Math.Clamp(settings.MaxConcurrentTransfers, 1, 32);
        _limit.ValueChanged += (_, _) =>
        {
            settings.BandwidthLimitKBps = (int)_limit.Value;
            _queue.Context.Limiter.BytesPerSecond = settings.BandwidthLimitKBps * 1024L;
            SettingsChanged?.Invoke();
        };
        _parallel.ValueChanged += (_, _) => { settings.MaxConcurrentTransfers = (int)_parallel.Value; SettingsChanged?.Invoke(); };

        var bar = Ui.Bar(
            Ui.Btn("Tạm dừng", (_, _) => ForSelected(_queue.Pause), 90, "pause"),
            Ui.Btn("Tiếp tục", (_, _) => ForSelected(_queue.Resume), 90, "play"),
            Ui.Btn("Huỷ", (_, _) => ForSelected(_queue.Cancel), 70, "stop"),
            Ui.Btn("Dừng hết", (_, _) => _queue.PauseAll(), 90, "pause-all"),
            Ui.Btn("Chạy hết", (_, _) => _queue.ResumeAll(), 90, "play-all"),
            Ui.Btn("Thử lại lỗi", (_, _) => _queue.RetryFailed(), 100, "refresh"),
            Ui.Btn("Dọn mục xong", (_, _) => { _queue.ClearFinished(); Refresh(true); }, 110, "clear"),
            new Label { Text = "Giới hạn KB/s (0 = không):", AutoSize = true, Margin = new Padding(12, 8, 3, 3) }, _limit,
            new Label { Text = "Song song:", AutoSize = true, Margin = new Padding(8, 8, 3, 3) }, _parallel,
            _summary);
        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]
        {
            Ui.Item("Tạm dừng", () => ForSelected(_queue.Pause)),
            Ui.Item("Tiếp tục", () => ForSelected(_queue.Resume)),
            Ui.Item("Huỷ", () => ForSelected(_queue.Cancel)),
            Ui.Item("Bỏ khỏi danh sách", () => { ForSelected(_queue.Remove); Refresh(true); }),
            Ui.Item("Mở thư mục chứa file", OpenLocalFolder),
            Ui.Item("Copy lỗi", () => Ui.CopyText(string.Join(Environment.NewLine, Selected().Where(i => i.Error != "").Select(i => $"{i.Source}: {i.Error}")))),
        });
        _list.ContextMenuStrip = menu;
        Ui.StyleList(_list);
        _list.BorderStyle = BorderStyle.FixedSingle;
        Controls.Add(_list);
        Controls.Add(bar);
        _timer.Tick += (_, _) => Refresh(false);
        _timer.Start();
    }

    private List<TransferItem> Selected() =>
        _list.SelectedIndices.Cast<int>().Where(i => i < _snap.Count).Select(i => _snap[i]).ToList();

    private void ForSelected(Action<TransferItem> a)
    {
        foreach (var i in Selected()) a(i);
    }

    private void OpenLocalFolder()
    {
        var it = Selected().FirstOrDefault();
        var path = it switch { DownloadItem d => d.LocalPath, UploadItem u => u.LocalPath, _ => null };
        if (path == null) return;
        try { System.Diagnostics.Process.Start("explorer.exe", File.Exists(path) ? $"/select,\"{path}\"" : $"\"{Path.GetDirectoryName(path)}\""); } catch { }
    }

    public void Refresh(bool force)
    {
        if (!Visible && !force) return;
        _snap = _queue.Snapshot();
        if (_list.VirtualListSize != _snap.Count) _list.VirtualListSize = _snap.Count;
        _list.Invalidate();
        var running = _snap.Count(i => i.State == TransferState.Running);
        var queued = _snap.Count(i => i.State == TransferState.Queued);
        var failed = _snap.Count(i => i.State == TransferState.Failed);
        var speed = _snap.Where(i => i.State == TransferState.Running).Sum(i => i.SpeedBytesPerSec);
        _summary.Text = $"Đang chạy {running}, chờ {queued}, lỗi {failed}, tổng tốc độ {Bytes.Speed(speed)}";
    }

    private static string StateText(TransferState s) => s switch
    {
        TransferState.Queued => "Chờ", TransferState.Running => "Đang chạy", TransferState.Paused => "Tạm dừng",
        TransferState.Completed => "Xong", TransferState.Failed => "Lỗi", _ => "Đã huỷ",
    };

    private static string KindText(TransferKind k) => k switch
    {
        TransferKind.Upload => "Upload", TransferKind.Download => "Download", TransferKind.Copy => "Copy", _ => "Tác vụ",
    };

    private ListViewItem MakeItem(int index)
    {
        if (index >= _snap.Count) return new ListViewItem(new string[8]);
        var t = _snap[index];
        var item = new ListViewItem(new[]
        {
            KindText(t.Kind), t.Source, t.Destination, t.TotalBytes > 0 ? Bytes.Format(t.TotalBytes) : "",
            t.Percent + "%", t.State == TransferState.Running ? Bytes.Speed(t.SpeedBytesPerSec) : "",
            StateText(t.State), string.IsNullOrEmpty(t.Error) ? t.Note : t.Error,
        });
        if (index % 2 == 1) item.BackColor = Ui.AltRow;
        if (t.State == TransferState.Failed) item.ForeColor = Color.Firebrick;
        else if (t.State == TransferState.Completed) item.ForeColor = SystemColors.GrayText;
        return item;
    }

    private void DrawSubItem(object? sender, DrawListViewSubItemEventArgs e)
    {
        if (e.ColumnIndex != 4 || e.ItemIndex >= _snap.Count) { e.DrawDefault = true; return; }
        var t = _snap[e.ItemIndex];
        var selected = _list.SelectedIndices.Contains(e.ItemIndex);
        using (var bg = new SolidBrush(selected ? SystemColors.Highlight : e.ItemIndex % 2 == 1 ? Ui.AltRow : SystemColors.Window))
            e.Graphics.FillRectangle(bg, e.Bounds);
        using (var gl = new Pen(Ui.GridLine)) e.Graphics.DrawLine(gl, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        var r = Rectangle.Inflate(e.Bounds, -4, -4);
        e.Graphics.DrawRectangle(SystemPens.ControlDark, r);
        var w = (int)(r.Width * t.Percent / 100.0);
        using var b = new SolidBrush(t.State == TransferState.Failed ? Color.IndianRed : t.State == TransferState.Paused ? Color.Goldenrod : Color.MediumSeaGreen);
        if (w > 1) e.Graphics.FillRectangle(b, r.X + 1, r.Y + 1, w - 1, r.Height - 1);
        TextRenderer.DrawText(e.Graphics, t.Percent + "%", _list.Font, r, SystemColors.ControlText, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
