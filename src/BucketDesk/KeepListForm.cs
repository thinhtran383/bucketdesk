using System.Text;
using BucketDesk.Core;

namespace BucketDesk;

/// <summary>
/// Giữ lại theo danh sách key: object có key trong danh sách được giữ, phần còn lại hiện ra cùng dung lượng sẽ giảm,
/// xuất được CSV, và chỉ xoá khi bạn xác nhận.
/// </summary>
internal sealed class KeepListForm : Form
{
    private readonly S3Service _s;
    private readonly string _bucket;
    private readonly TransferQueue _queue;
    private readonly TextBox _prefix = new() { Width = 420 };
    private readonly TextBox _paste = new() { Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 9.5f) };
    private readonly Label _listInfo = new() { AutoSize = true, Margin = new Padding(10, 8, 3, 3) };
    private readonly CheckBox _versions = new() { Text = "Xoá luôn mọi phiên bản cũ (bucket có versioning: chỉ như vậy dung lượng mới giảm thật)", AutoSize = true };
    private readonly Label _versionInfo = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 0, 3, 6) };
    private readonly Label _progress = new() { AutoSize = true, Margin = new Padding(10, 8, 3, 3) };
    private readonly Label _keep = new() { AutoSize = true, Margin = new Padding(6), Font = new Font(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont, FontStyle.Bold) };
    private readonly Label _delete = new() { AutoSize = true, Margin = new Padding(6), ForeColor = Color.Firebrick, Font = new Font(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont, FontStyle.Bold) };
    private readonly Label _missing = new() { AutoSize = true, Margin = new Padding(6) };
    private readonly ListView _delList = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, VirtualMode = true, GridLines = true };
    private readonly ListView _missList = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, VirtualMode = true, GridLines = true };
    private readonly Button _compare;
    private readonly Button _stop;
    private readonly Button _doDelete;
    private string? _fileText;
    private string _fileName = "";
    private KeepList.Plan? _plan;
    private CancellationTokenSource? _cts;
    private readonly System.Windows.Forms.Timer _countTimer = new() { Interval = 500 };

    public KeepListForm(S3Service s, string bucket, string prefix, TransferQueue queue)
    {
        _s = s; _bucket = bucket; _queue = queue;
        Text = $"Giữ lại theo danh sách key: {bucket}";
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi; Size = new Size(1040, 780);
        MinimizeBox = false; ShowInTaskbar = false;
        _prefix.Text = prefix;

        var top = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true, Padding = new Padding(8) };
        void Row(string l, Control c) { top.Controls.Add(new Label { Text = l, AutoSize = true, Margin = new Padding(3, 8, 8, 3) }); top.Controls.Add(c); }
        FlowLayoutPanel Flow(params Control[] cs) { var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty }; f.Controls.AddRange(cs); return f; }
        Row("Bucket", new Label { Text = bucket, AutoSize = true, Margin = new Padding(3, 8, 3, 3), Font = new Font(Font, FontStyle.Bold) });
        Row("Chỉ xét trong prefix", Flow(_prefix, new Label { Text = "(trống = cả bucket)", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(6, 8, 3, 3) }));
        Row("Danh sách key giữ lại", Flow(
            Ui.Btn("Mở file (.txt / .csv)…", (_, _) => OpenFile(), 170, "open"),
            Ui.Btn("Dán từ clipboard", (_, _) => { if (Clipboard.ContainsText()) { _fileText = null; _paste.Text = Clipboard.GetText(); } }, 140, "paste"),
            _listInfo));
        Row("", _versions);
        Row("", _versionInfo);

        var pasteBox = Ui.Section("Danh sách (mỗi dòng một key; chấp nhận key đầy đủ, key tính từ prefix, s3://, URL, CSV cột đầu)", "file", _paste);
        pasteBox.Dock = DockStyle.Top; pasteBox.Height = 150;
        pasteBox.Padding = new Padding(1);

        _compare = Ui.Btn("So sánh với bucket", (_, _) => Ui.Run(this, CompareAsync), 160, "search");
        _stop = Ui.Btn("Dừng", (_, _) => _cts?.Cancel(), 80, "stop");
        _stop.Enabled = false;
        var actions = Ui.Bar(_compare, _stop, _progress);

        var summary = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4), BackColor = Ui.HeaderBack };
        summary.Controls.AddRange(new Control[] { _keep, _delete, _missing });

        foreach (var (h, w) in new[] { ("Key sẽ xoá", 560), ("Kích thước", 100), ("Sửa lúc", 140), ("Storage class", 110) }) _delList.Columns.Add(h, w);
        _delList.Columns[1].TextAlign = HorizontalAlignment.Right;
        _missList.Columns.Add("Key trong danh sách nhưng không có trên bucket", 800);
        _delList.RetrieveVirtualItem += (_, e) =>
        {
            var x = _plan!.ToDelete[e.ItemIndex];
            e.Item = new ListViewItem(new[] { x.Key, Bytes.Format(x.Size), x.LastModified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "", x.StorageClass });
            if (e.ItemIndex % 2 == 1) e.Item.BackColor = Ui.AltRow;
        };
        _missList.RetrieveVirtualItem += (_, e) =>
        {
            e.Item = new ListViewItem(_plan!.Missing[e.ItemIndex]);
            if (e.ItemIndex % 2 == 1) e.Item.BackColor = Ui.AltRow;
        };
        var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(10, 5) };
        var t1 = new TabPage("Sẽ xoá"); t1.Controls.Add(_delList);
        var t2 = new TabPage("Không thấy trên bucket"); t2.Controls.Add(_missList);
        tabs.TabPages.Add(t1); tabs.TabPages.Add(t2);

        _doDelete = Ui.Btn("Xoá các object không có trong danh sách…", (_, _) => ConfirmDelete(), 300, "delete");
        _doDelete.Enabled = false;
        var bottom = Ui.Bar(
            Ui.Btn("Xuất danh sách xoá (CSV)…", (_, _) => Export(true), 200, "download"),
            Ui.Btn("Xuất key không thấy…", (_, _) => Export(false), 170, "download"),
            _doDelete);
        bottom.Dock = DockStyle.Bottom;

        Controls.Add(tabs);
        Controls.Add(summary);
        Controls.Add(actions);
        Controls.Add(pasteBox);
        Controls.Add(top);
        Controls.Add(bottom);

        _countTimer.Tick += (_, _) => { _countTimer.Stop(); UpdateListInfo(); };
        _paste.TextChanged += (_, _) => { if (_paste.Focused) _fileText = null; _countTimer.Stop(); _countTimer.Start(); };
        Disposed += (_, _) => _countTimer.Dispose();
        FormClosing += (_, _) => _cts?.Cancel();
        Shown += (_, _) => Ui.Run(this, CheckVersioningAsync);
        UpdateListInfo();
    }

    private async Task CheckVersioningAsync()
    {
        try
        {
            var v = await BucketConfig.GetVersioningAsync(_s, _bucket);
            var on = v is "Enabled" or "Suspended";
            _versions.Checked = on;
            _versionInfo.Text = on
                ? $"Bucket đang bật versioning ({v}). Nếu bỏ ô trên, S3 chỉ đặt dấu xoá và dung lượng KHÔNG giảm."
                : "Bucket không bật versioning: xoá là giảm dung lượng ngay.";
        }
        catch { _versionInfo.Text = "Không đọc được trạng thái versioning."; }
    }

    private string CurrentText => _fileText ?? _paste.Text;

    private void UpdateListInfo()
    {
        var count = KeepList.Parse(CurrentText, _bucket).Count;
        _listInfo.Text = _fileText != null ? $"Đã nạp {Path.GetFileName(_fileName)}: {count:N0} key" : $"{count:N0} key";
    }

    private void OpenFile()
    {
        using var d = new OpenFileDialog { Filter = "Danh sách key (*.txt;*.csv)|*.txt;*.csv|Mọi file|*.*" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        _fileName = d.FileName;
        _fileText = File.ReadAllText(d.FileName);
        var lines = _fileText.Split('\n');
        _paste.Text = string.Join(Environment.NewLine, lines.Take(200).Select(l => l.TrimEnd('\r'))) +
                      (lines.Length > 200 ? $"{Environment.NewLine}… (hiện 200 dòng đầu / {lines.Length:N0})" : "");
        UpdateListInfo();
    }

    private async Task CompareAsync()
    {
        var keep = KeepList.Parse(CurrentText, _bucket);
        if (keep.Count == 0 && !Ui.Confirm(this, "Danh sách đang rỗng: MỌI object trong phạm vi sẽ nằm trong danh sách xoá. Vẫn so sánh?")) return;
        _cts = new CancellationTokenSource();
        _compare.Enabled = false; _stop.Enabled = true; _doDelete.Enabled = false;
        _plan = null; _delList.VirtualListSize = 0; _missList.VirtualListSize = 0;
        _keep.Text = _delete.Text = _missing.Text = "";
        var started = DateTime.Now;
        try
        {
            var prog = new Progress<long>(n => _progress.Text = $"Đã quét {n:N0} object… ({(DateTime.Now - started).TotalSeconds:N0} giây)");
            var prefix = _prefix.Text.Trim();
            _plan = await Task.Run(() => KeepList.PlanAsync(_s, _bucket, prefix, keep, prog, _cts.Token));
            _progress.Text = $"Đã quét xong {_plan.Scanned:N0} object trong {(DateTime.Now - started).TotalSeconds:N0} giây.";
            _keep.Text = $"Giữ lại: {_plan.KeepCount:N0} object ({Bytes.Format(_plan.KeepBytes)})";
            _delete.Text = $"Sẽ xoá: {_plan.ToDelete.Count:N0} object, dung lượng giảm {Bytes.Format(_plan.DeleteBytes)}";
            _missing.Text = $"Có trong danh sách nhưng không thấy trên bucket: {_plan.Missing.Count:N0}";
            _delList.VirtualListSize = _plan.ToDelete.Count;
            _missList.VirtualListSize = _plan.Missing.Count;
            _doDelete.Enabled = _plan.ToDelete.Count > 0;
            _doDelete.Text = $"Xoá {_plan.ToDelete.Count:N0} object ({Bytes.Format(_plan.DeleteBytes)})…";
            AppLog.Write($"Giữ theo danh sách {_bucket}/{prefix}: giữ {_plan.KeepCount:N0}, xoá {_plan.ToDelete.Count:N0} ({Bytes.Format(_plan.DeleteBytes)}), thiếu {_plan.Missing.Count:N0}");
        }
        catch (OperationCanceledException) { _progress.Text = "Đã dừng."; }
        finally { _compare.Enabled = true; _stop.Enabled = false; }
    }

    private void Export(bool toDelete)
    {
        if (_plan == null) { Ui.Info(this, "Bấm \"So sánh với bucket\" trước."); return; }
        using var d = new SaveFileDialog
        {
            FileName = toDelete ? $"{_bucket}-se-xoa.csv" : $"{_bucket}-khong-thay.txt",
            Filter = toDelete ? "CSV (*.csv)|*.csv" : "Text (*.txt)|*.txt",
        };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(d.FileName, toDelete ? KeepList.ToCsv(_plan.ToDelete) : string.Join(Environment.NewLine, _plan.Missing), new UTF8Encoding(true));
        Ui.Info(this, $"Đã ghi {(toDelete ? _plan.ToDelete.Count : _plan.Missing.Count):N0} dòng vào {d.FileName}");
    }

    private void ConfirmDelete()
    {
        if (_plan == null || _plan.ToDelete.Count == 0) return;
        var p = _plan;
        var msg = $"Xoá {p.ToDelete.Count:N0} object trong {p.Bucket}/{p.Prefix} không có trong danh sách?\n\n" +
                  $"Giữ lại: {p.KeepCount:N0} object ({Bytes.Format(p.KeepBytes)})\n" +
                  $"Xoá: {p.ToDelete.Count:N0} object, dung lượng giảm {Bytes.Format(p.DeleteBytes)}\n" +
                  (_versions.Checked ? "Xoá luôn mọi phiên bản cũ: KHÔNG khôi phục được.\n" : "Bucket có versioning thì vẫn khôi phục được qua phiên bản.\n") +
                  "\nNên bấm \"Xuất danh sách xoá\" để lưu lại trước.";
        if (MessageBox.Show(this, msg, "Xác nhận xoá", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (p.ToDelete.Count > 1000)
        {
            var typed = Ui.Prompt(this, "Xác nhận lần nữa", $"Số object sẽ xoá là {p.ToDelete.Count:N0}. Gõ đúng con số này (không dấu chấm) để xoá:");
            if (typed?.Trim().Replace(".", "").Replace(",", "") != p.ToDelete.Count.ToString()) { Ui.Info(this, "Không khớp, chưa xoá gì."); return; }
        }
        var all = _versions.Checked;
        _queue.Enqueue(new ActionItem($"Xoá {p.ToDelete.Count:N0} object không có trong danh sách giữ", $"{p.Bucket}/{p.Prefix}",
            async (prog, ct) =>
            {
                var n = await KeepList.DeleteAsync(_s, p, all, prog, ct);
                prog.Report($"Đã xoá {n:N0} mục, giảm khoảng {Bytes.Format(p.DeleteBytes)}");
            }));
        AppLog.Write($"Đưa vào hàng đợi: xoá {p.ToDelete.Count:N0} object ({Bytes.Format(p.DeleteBytes)}) trong {p.Bucket}/{p.Prefix}");
        DialogResult = DialogResult.OK;
        Close();
    }
}
