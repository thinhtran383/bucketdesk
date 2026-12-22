using BucketDesk.Core;

namespace BucketDesk;

/// <summary>Cài đặt chung (PropertyGrid trên AppSettings).</summary>
internal sealed class SettingsForm : Form
{
    public SettingsForm(AppSettings settings)
    {
        Text = "Cài đặt";
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi; Size = new Size(560, 560);
        MinimizeBox = false; ShowInTaskbar = false;
        var grid = new PropertyGrid { Dock = DockStyle.Fill, SelectedObject = settings, ToolbarVisible = false, PropertySort = PropertySort.Categorized };
        var ok = new Button { Text = "Đóng", DialogResult = DialogResult.OK, MinimumSize = new Size(100, 30) };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
        bottom.Controls.Add(ok);
        bottom.Controls.Add(new Label { Text = $"Dữ liệu lưu ở {AppPaths.Root}", AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(3, 8, 20, 3) });
        Controls.Add(grid); Controls.Add(bottom);
        AcceptButton = ok;
    }
}

/// <summary>Quy tắc tự động khi upload: header, metadata, storage class, mã hoá, ACL, tag theo mẫu tên file.</summary>
internal sealed class UploadRulesForm : Form
{
    private readonly List<UploadRule> _rules;
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly CheckBox _enabled = new() { Text = "Đang bật", AutoSize = true };
    private readonly TextBox _mask = new() { Width = 320 };
    private readonly TextBox _bucket = new() { Width = 320 };
    private readonly ComboBox _class = new() { Width = 220 };
    private readonly ComboBox _sse = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _kms = new() { Width = 320 };
    private readonly ComboBox _acl = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _compress = new() { Text = "Nén (gzip) phía máy", AutoSize = true };
    private readonly CheckBox _encrypt = new() { Text = "Mã hoá AES-256 phía máy (mật khẩu đang dùng)", AutoSize = true };
    private readonly KeyValueGrid _headers = new("Header (vd Cache-Control, x-amz-meta-x)", "Giá trị");
    private readonly KeyValueGrid _tags = new("Tag", "Giá trị");
    private UploadRule? _current;

    public UploadRulesForm(AppSettings settings, IEnumerable<string> extraStorageClasses)
    {
        _rules = settings.UploadRules;
        Text = "Quy tắc upload tự động";
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi; Size = new Size(940, 620);
        MinimizeBox = false; ShowInTaskbar = false;
        _class.Items.Add(""); _class.Items.AddRange(Ui.StorageClasses); foreach (var c in extraStorageClasses) _class.Items.Add(c);
        _sse.Items.AddRange(new object[] { "", "AES256", "aws:kms", "aws:kms:dsse" });
        _acl.Items.AddRange(Ui.CannedAcls);

        var left = new Panel { Dock = DockStyle.Left, Width = 240 };
        left.Controls.Add(_list);
        left.Controls.Add(Ui.Bar(
            Ui.Btn("Thêm", (_, _) => { var r = new UploadRule { Mask = "*.jpg;*.png", Headers = { ["Cache-Control"] = "max-age=86400" } }; _rules.Add(r); Reload(r); }, 70),
            Ui.Btn("Xoá", (_, _) => { if (_current != null) { _rules.Remove(_current); _current = null; Reload(null); } }, 70)));

        var form = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true };
        void Row(string l, Control c) { form.Controls.Add(new Label { Text = l, AutoSize = true, Margin = new Padding(3, 8, 8, 3) }); form.Controls.Add(c); }
        Row("", _enabled);
        Row("Mẫu tên file", _mask);
        Row("Chỉ cho bucket (trống = mọi)", _bucket);
        Row("Storage class", _class);
        Row("Mã hoá phía server", _sse);
        Row("KMS key", _kms);
        Row("Canned ACL", _acl);
        Row("", _compress);
        Row("", _encrypt);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        var th = new TabPage("Header / metadata"); th.Controls.Add(_headers);
        var tt = new TabPage("Tag"); tt.Controls.Add(_tags);
        tabs.TabPages.Add(th); tabs.TabPages.Add(tt);
        var right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 0, 0) };
        right.Controls.Add(tabs);
        right.Controls.Add(new Label { Dock = DockStyle.Top, AutoSize = true, ForeColor = SystemColors.GrayText,
            Text = "Biến dùng được trong giá trị: {filename} {ext} {date} {datetime} {size} {key}. Quy tắc sau ghi đè quy tắc trước." });
        right.Controls.Add(form);

        var ok = new Button { Text = "Đóng", DialogResult = DialogResult.OK, MinimumSize = new Size(100, 30) };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
        bottom.Controls.Add(ok);
        Controls.Add(right); Controls.Add(left); Controls.Add(bottom);
        _list.SelectedIndexChanged += (_, _) => { Commit(); Show((UploadRule?)_list.SelectedItem); };
        FormClosing += (_, _) => Commit();
        _list.Format += (_, e) => { if (e.ListItem is UploadRule r) e.Value = $"{(r.Enabled ? "" : "[tắt] ")}{r.Mask}{(r.Bucket != "" ? " @" + r.Bucket : "")}{(r.Compress ? " [nén]" : "")}{(r.Encrypt ? " [mã hoá]" : "")}"; };
        Reload(_rules.FirstOrDefault());
    }

    private void Reload(UploadRule? select)
    {
        _list.Items.Clear();
        foreach (var r in _rules) _list.Items.Add(r);
        if (select != null) _list.SelectedItem = select; else Show(null);
    }

    private void Show(UploadRule? r)
    {
        _current = r;
        foreach (Control c in new Control[] { _enabled, _mask, _bucket, _class, _sse, _kms, _acl, _compress, _encrypt, _headers, _tags }) c.Enabled = r != null;
        if (r == null) return;
        _enabled.Checked = r.Enabled; _mask.Text = r.Mask; _bucket.Text = r.Bucket; _class.Text = r.StorageClass;
        _sse.SelectedItem = r.ServerSideEncryption; _kms.Text = r.KmsKeyId; _acl.SelectedItem = r.CannedAcl;
        _compress.Checked = r.Compress; _encrypt.Checked = r.Encrypt;
        _headers.SetData(r.Headers); _tags.SetData(r.Tags);
    }

    private void Commit()
    {
        var r = _current;
        if (r == null) return;
        r.Enabled = _enabled.Checked; r.Mask = _mask.Text.Trim(); r.Bucket = _bucket.Text.Trim(); r.StorageClass = _class.Text.Trim();
        r.ServerSideEncryption = (string?)_sse.SelectedItem ?? ""; r.KmsKeyId = _kms.Text.Trim(); r.CannedAcl = (string?)_acl.SelectedItem ?? "";
        r.Headers = new Dictionary<string, string>(_headers.GetData(), StringComparer.OrdinalIgnoreCase);
        r.Tags = _tags.GetData();
        r.Compress = _compress.Checked; r.Encrypt = _encrypt.Checked;
        var i = _list.Items.IndexOf(r);
        if (i >= 0) _list.Items[i] = r;
    }
}

/// <summary>Tạo URL (có chữ ký / công khai) cho nhiều object.</summary>
internal sealed class UrlForm : Form
{
    public UrlForm(S3Service s, string bucket, IReadOnlyList<string> keys, int defaultHours, string? versionId = null)
    {
        Text = "Tạo URL";
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi; Size = new Size(860, 460);
        MinimizeBox = false; ShowInTaskbar = false;
        var kind = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        kind.Items.AddRange(new object[] { "Có chữ ký, để tải (GET)", "Có chữ ký, để upload (PUT)", "Không ký (cần object công khai)", "S3 URI (s3://)" });
        kind.SelectedIndex = 0;
        var amount = new NumericUpDown { Minimum = 1, Maximum = 100000, Value = Math.Max(1, defaultHours), Width = 80 };
        var unit = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 90 };
        unit.Items.AddRange(new object[] { "phút", "giờ", "ngày" }); unit.SelectedIndex = 1;
        var attach = new CheckBox { Text = "Buộc tải về (Content-Disposition)", AutoSize = true };
        var output = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 9.5f) };
        var note = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(10, 8, 3, 3),
            Text = "URL có chữ ký bằng Signature V4 sống tối đa 7 ngày." };
        async Task Generate()
        {
            var span = unit.SelectedIndex switch { 0 => TimeSpan.FromMinutes((double)amount.Value), 1 => TimeSpan.FromHours((double)amount.Value), _ => TimeSpan.FromDays((double)amount.Value) };
            if (span > TimeSpan.FromDays(7) && kind.SelectedIndex <= 1) span = TimeSpan.FromDays(7);
            var lines = new List<string>();
            foreach (var k in keys)
            {
                lines.Add(kind.SelectedIndex switch
                {
                    0 => await s.PresignAsync(bucket, k, span, versionId, false, attach.Checked ? KeyPath.Name(k) : null),
                    1 => await s.PresignAsync(bucket, k, span, versionId, true),
                    2 => await s.PublicUrlAsync(bucket, k),
                    _ => S3Service.S3Uri(bucket, k),
                });
            }
            output.Text = string.Join(Environment.NewLine, lines);
        }
        var bar = Ui.Bar(kind, new Label { Text = "Hết hạn sau", AutoSize = true, Margin = new Padding(10, 8, 3, 3) }, amount, unit, attach,
            Ui.Btn("Tạo", (_, _) => Ui.Run(this, Generate), 80),
            Ui.Btn("Copy tất cả", (_, _) => Ui.CopyText(output.Text), 100), note);
        Controls.Add(output); Controls.Add(bar);
        Shown += (_, _) => Ui.Run(this, Generate);
    }
}

/// <summary>Tạo bucket.</summary>
internal sealed class CreateBucketForm : Form
{
    public string BucketName => _name.Text.Trim().ToLowerInvariant();
    public string BucketRegion => _region.Text.Trim();
    public bool ObjectLock => _lock.Checked;
    public bool Versioning => _ver.Checked;
    private readonly TextBox _name = new() { Width = 320 };
    private readonly ComboBox _region = new() { Width = 320 };
    private readonly CheckBox _lock = new() { Text = "Bật Object Lock (không tắt lại được)", AutoSize = true };
    private readonly CheckBox _ver = new() { Text = "Bật versioning", AutoSize = true };

    public CreateBucketForm(S3Service s)
    {
        Text = "Tạo bucket";
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi; FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false; ClientSize = new Size(500, 230);
        if (s.IsAmazon) _region.Items.AddRange(Ui.AwsRegions);
        _region.Text = s.Account.Region;
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(10) };
        void Row(string l, Control c) { t.Controls.Add(new Label { Text = l, AutoSize = true, Margin = new Padding(3, 8, 8, 3) }); t.Controls.Add(c); }
        Row("Tên bucket", _name); Row("Region", _region); Row("", _ver); Row("", _lock);
        var ok = new Button { Text = "Tạo", DialogResult = DialogResult.OK, MinimumSize = new Size(100, 30) };
        var cancel = new Button { Text = "Huỷ", DialogResult = DialogResult.Cancel, MinimumSize = new Size(100, 30) };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
        bottom.Controls.AddRange(new Control[] { cancel, ok });
        Controls.Add(t); Controls.Add(bottom);
        AcceptButton = ok; CancelButton = cancel;
        ok.Click += (_, _) =>
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(BucketName, "^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$"))
            {
                Ui.Info(this, "Tên bucket gồm 3-63 ký tự: chữ thường, số, dấu chấm, gạch nối; bắt đầu và kết thúc bằng chữ hoặc số.");
                DialogResult = DialogResult.None;
            }
        };
    }
}

/// <summary>Khôi phục object từ Glacier / Deep Archive.</summary>
internal sealed class RestoreForm : Form
{
    public int Days => (int)_days.Value;
    public string Tier => (string)_tier.SelectedItem!;
    private readonly NumericUpDown _days = new() { Minimum = 1, Maximum = 365, Value = 7, Width = 80 };
    private readonly ComboBox _tier = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };

    public RestoreForm(int count)
    {
        Text = $"Khôi phục {count} object từ kho lưu trữ";
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi; FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false; ClientSize = new Size(460, 190);
        _tier.Items.AddRange(new object[] { "Standard", "Bulk", "Expedited" }); _tier.SelectedIndex = 0;
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(10) };
        t.Controls.Add(new Label { Text = "Giữ bản tạm trong (ngày)", AutoSize = true, Margin = new Padding(3, 8, 8, 3) }); t.Controls.Add(_days);
        t.Controls.Add(new Label { Text = "Tốc độ", AutoSize = true, Margin = new Padding(3, 8, 8, 3) }); t.Controls.Add(_tier);
        var hint = new Label { AutoSize = true, MaximumSize = new Size(420, 0), ForeColor = SystemColors.GrayText,
            Text = "Standard: vài giờ. Bulk: rẻ nhất, lâu hơn. Expedited: vài phút (không có cho Deep Archive). AWS tính phí khôi phục." };
        t.Controls.Add(hint); t.SetColumnSpan(hint, 2);
        var ok = new Button { Text = "Khôi phục", DialogResult = DialogResult.OK, MinimumSize = new Size(100, 30) };
        var cancel = new Button { Text = "Huỷ", DialogResult = DialogResult.Cancel, MinimumSize = new Size(100, 30) };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
        bottom.Controls.AddRange(new Control[] { cancel, ok });
        Controls.Add(t); Controls.Add(bottom);
        AcceptButton = ok; CancelButton = cancel;
    }
}

/// <summary>Mật khẩu cho nén / mã hoá phía máy.</summary>
internal sealed class KeysForm : Form
{
    private readonly Keyring _keys;
    private readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    private readonly Label _active = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(4), Font = new Font(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont, FontStyle.Bold) };
    public bool Changed { get; private set; }

    public KeysForm(Keyring keys)
    {
        _keys = keys;
        Text = "Mật khẩu mã hoá phía máy";
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi; Size = new Size(720, 460);
        MinimizeBox = false; ShowInTaskbar = false;
        var note = new Label
        {
            Dock = DockStyle.Top, AutoSize = true, MaximumSize = new Size(680, 0), Padding = new Padding(4), ForeColor = Color.Firebrick,
            Text = "File mã hoá phía máy chỉ mở được bằng đúng mật khẩu đã dùng. Mất mật khẩu là mất dữ liệu: hãy ghi mật khẩu ở nơi an toàn. " +
                   "Mật khẩu lưu trên máy này được mã hoá bằng DPAPI theo tài khoản Windows của bạn.",
        };
        var bar = Ui.Bar(
            Ui.Btn("Đặt mật khẩu mới…", (_, _) => AddKey(true), 150),
            Ui.Btn("Thêm mật khẩu cũ (chỉ để giải mã)…", (_, _) => AddKey(false), 230),
            Ui.Btn("Dùng mật khẩu này để mã hoá", (_, _) => { if (_list.SelectedItem is Keyring.KeyEntry k) { _keys.ActiveId = k.Id; Changed = true; Reload(); } }, 200),
            Ui.Btn("Xoá", (_, _) => Remove(), 70));
        var close = new Button { Text = "Đóng", DialogResult = DialogResult.OK, MinimumSize = new Size(100, 30) };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
        bottom.Controls.Add(close);
        Controls.Add(_list); Controls.Add(bar); Controls.Add(_active); Controls.Add(note); Controls.Add(bottom);
        AcceptButton = close;
        Reload();
    }

    private void Reload()
    {
        _list.Items.Clear();
        foreach (var k in _keys.Keys) _list.Items.Add(k);
        _active.Text = _keys.Active is { } a ? $"Đang dùng để mã hoá: khoá {a.Id} ({a.Label})" : "Chưa đặt mật khẩu: chưa mã hoá được.";
    }

    private void AddKey(bool makeActive)
    {
        var p1 = Ui.Prompt(this, "Mật khẩu", "Nhập mật khẩu (nên dài, ví dụ 4-5 từ ngẫu nhiên):", password: true);
        if (string.IsNullOrEmpty(p1)) return;
        if (makeActive)
        {
            if (p1.Length < 8) { Ui.Info(this, "Mật khẩu cần ít nhất 8 ký tự."); return; }
            var p2 = Ui.Prompt(this, "Mật khẩu", "Nhập lại mật khẩu:", password: true);
            if (p2 != p1) { Ui.Info(this, "Hai lần nhập không khớp."); return; }
        }
        var label = Ui.Prompt(this, "Tên gợi nhớ", "Tên gợi nhớ cho khoá này (không phải mật khẩu):", makeActive ? "chính" : "cũ") ?? "";
        Cursor = Cursors.WaitCursor;
        try { _keys.Add(p1, label.Trim(), makeActive); }
        finally { Cursor = Cursors.Default; }
        Changed = true;
        Reload();
    }

    private void Remove()
    {
        if (_list.SelectedItem is not Keyring.KeyEntry k) return;
        if (!Ui.Confirm(this, $"Xoá khoá {k.Id} khỏi máy này?\nFile đã mã hoá bằng khoá này sẽ không mở được nữa cho tới khi bạn thêm lại đúng mật khẩu.")) return;
        _keys.Keys.Remove(k);
        if (_keys.ActiveId == k.Id) _keys.ActiveId = "";
        Changed = true;
        Reload();
    }
}
