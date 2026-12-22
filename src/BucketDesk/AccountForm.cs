using BucketDesk.Core;

namespace BucketDesk;

internal sealed class AccountForm : Form
{
    public Account Account { get; }

    private readonly TextBox _name = new() { Width = 360 };
    private readonly ComboBox _kind = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 };
    private readonly ComboBox _provider = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 360 };
    private readonly Label _hint = new() { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(380, 0) };
    private readonly TextBox _endpoint = new() { Width = 360 };
    private readonly ComboBox _region = new() { Width = 360 };
    private readonly TextBox _access = new() { Width = 360 };
    private readonly TextBox _secret = new() { Width = 360, UseSystemPasswordChar = true };
    private readonly CheckBox _showSecret = new() { Text = "Hiện", AutoSize = true };
    private readonly TextBox _token = new() { Width = 360, UseSystemPasswordChar = true };
    private readonly ComboBox _profile = new() { Width = 360 };
    private readonly CheckBox _pathStyle = new() { Text = "Path-style (endpoint/bucket/key)", AutoSize = true };
    private readonly CheckBox _accel = new() { Text = "Transfer Acceleration", AutoSize = true };
    private readonly CheckBox _dual = new() { Text = "Dual-stack (IPv6)", AutoSize = true };
    private readonly CheckBox _checksum = new() { Text = "Chỉ tính checksum khi bắt buộc (nên bật với dịch vụ tương thích)", AutoSize = true };
    private readonly CheckBox _tls = new() { Text = "Bỏ qua lỗi chứng chỉ TLS (chỉ dùng với máy chủ nội bộ)", AutoSize = true };
    private readonly TextBox _proxyHost = new() { Width = 220 };
    private readonly NumericUpDown _proxyPort = new() { Maximum = 65535, Width = 90 };
    private readonly TextBox _proxyUser = new() { Width = 160 };
    private readonly TextBox _proxyPass = new() { Width = 160, UseSystemPasswordChar = true };
    private readonly TextBox _classes = new() { Width = 360 };
    private readonly TextBox _external = new() { Width = 360 };

    public AccountForm(Account? existing)
    {
        Account = existing?.Clone() ?? new Account { Name = "Tài khoản mới" };
        Text = existing == null ? "Thêm tài khoản" : "Sửa tài khoản";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false; ShowInTaskbar = false;
        Size = new Size(640, 760);

        _kind.Items.AddRange(new object[] { "Amazon S3 (access key)", "Dịch vụ tương thích S3", "Profile AWS CLI (~/.aws)", "Ẩn danh (bucket công khai)" });
        foreach (var p in ProviderPreset.All) _provider.Items.Add(p.Name);
        _region.Items.AddRange(Ui.AwsRegions);
        try { _profile.Items.AddRange(AwsProfiles.ListProfileNames().ToArray()); } catch { }

        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true, Padding = new Padding(10) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(string label, Control c)
        {
            t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 8, 8, 3) });
            t.Controls.Add(c);
        }
        Control Flow(params Control[] cs)
        {
            var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
            f.Controls.AddRange(cs);
            return f;
        }
        Row("Tên hiển thị", _name);
        Row("Loại", _kind);
        Row("Nhà cung cấp", _provider);
        Row("", _hint);
        Row("Endpoint", _endpoint);
        Row("Region", _region);
        Row("Access key ID", _access);
        Row("Secret access key", Flow(_secret, _showSecret));
        Row("Session token (tuỳ chọn)", _token);
        Row("Profile AWS", _profile);
        Row("", _pathStyle);
        Row("", _accel);
        Row("", _dual);
        Row("", _checksum);
        Row("", _tls);
        Row("Proxy host : port", Flow(_proxyHost, _proxyPort));
        Row("Proxy user / mật khẩu", Flow(_proxyUser, _proxyPass));
        Row("Storage class riêng", _classes);
        Row("Bucket ngoài (chia sẻ)", _external);
        t.Controls.Add(new Label
        {
            Text = "Secret key, session token và mật khẩu proxy được mã hoá bằng DPAPI theo tài khoản Windows của bạn, không lưu dạng chữ thường.",
            AutoSize = true, MaximumSize = new Size(560, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 12, 3, 3),
        });
        t.SetColumnSpan(t.Controls[^1], 2);

        var test = Ui.Btn("Kiểm tra kết nối", (_, _) => TestConnection());
        var ok = new Button { Text = "Lưu", DialogResult = DialogResult.OK, MinimumSize = new Size(100, 30) };
        var cancel = new Button { Text = "Huỷ", DialogResult = DialogResult.Cancel, MinimumSize = new Size(100, 30) };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        bottom.Controls.AddRange(new Control[] { cancel, ok, test });
        Controls.Add(t);
        Controls.Add(bottom);
        AcceptButton = ok; CancelButton = cancel;

        _showSecret.CheckedChanged += (_, _) => _secret.UseSystemPasswordChar = !_showSecret.Checked;
        _kind.SelectedIndexChanged += (_, _) => UpdateEnabled();
        _provider.SelectedIndexChanged += (_, _) => ApplyPreset();
        ok.Click += (_, _) =>
        {
            if (!Save()) DialogResult = DialogResult.None;
        };

        LoadFrom(Account);
    }

    private bool _loading;

    private void LoadFrom(Account a)
    {
        _loading = true;
        _name.Text = a.Name;
        _kind.SelectedIndex = (int)a.Kind;
        _provider.SelectedItem = ProviderPreset.All.Any(p => p.Name == a.Provider) ? a.Provider : ProviderPreset.All[0].Name;
        _endpoint.Text = a.Endpoint;
        _region.Text = a.Region;
        _access.Text = a.AccessKeyId;
        _secret.Text = a.SecretKey;
        _token.Text = a.SessionToken;
        _profile.Text = a.ProfileName;
        _pathStyle.Checked = a.ForcePathStyle;
        _accel.Checked = a.UseAccelerate;
        _dual.Checked = a.UseDualstack;
        _checksum.Checked = a.ChecksumOnlyWhenRequired;
        _tls.Checked = a.IgnoreTlsErrors;
        _proxyHost.Text = a.ProxyHost;
        _proxyPort.Value = a.ProxyPort;
        _proxyUser.Text = a.ProxyUser;
        _proxyPass.Text = a.ProxyPassword;
        _classes.Text = string.Join(", ", a.CustomStorageClasses);
        _external.Text = string.Join(", ", a.ExternalBuckets);
        _loading = false;
        UpdateHint();
        UpdateEnabled();
    }

    private void ApplyPreset()
    {
        UpdateHint();
        if (_loading) return;
        var p = ProviderPreset.All.FirstOrDefault(x => x.Name == (string?)_provider.SelectedItem);
        if (p == null) return;
        if (p.Name.StartsWith("Amazon S3"))
        {
            _kind.SelectedIndex = p.EndpointTemplate.Length == 0 ? 0 : 1;
        }
        else if (_kind.SelectedIndex is 0 or 2) _kind.SelectedIndex = 1;
        _endpoint.Text = p.EndpointTemplate;
        _region.Text = p.DefaultRegion;
        _pathStyle.Checked = p.PathStyle;
    }

    private void UpdateHint()
    {
        var p = ProviderPreset.All.FirstOrDefault(x => x.Name == (string?)_provider.SelectedItem);
        _hint.Text = p?.Hint ?? "";
    }

    private void UpdateEnabled()
    {
        var k = (AccountKind)Math.Max(0, _kind.SelectedIndex);
        _access.Enabled = _secret.Enabled = _token.Enabled = k is AccountKind.AmazonS3 or AccountKind.S3Compatible;
        _profile.Enabled = k == AccountKind.AwsProfile;
        _endpoint.Enabled = k is AccountKind.S3Compatible or AccountKind.Anonymous;
        _accel.Enabled = _dual.Enabled = k is AccountKind.AmazonS3 or AccountKind.AwsProfile;
    }

    private bool Save()
    {
        if (string.IsNullOrWhiteSpace(_name.Text)) { Ui.Info(this, "Nhập tên tài khoản."); return false; }
        var k = (AccountKind)_kind.SelectedIndex;
        if (k == AccountKind.S3Compatible && string.IsNullOrWhiteSpace(_endpoint.Text)) { Ui.Info(this, "Dịch vụ tương thích cần endpoint."); return false; }
        WriteTo(Account);
        return true;
    }

    private void WriteTo(Account a)
    {
        a.Name = _name.Text.Trim();
        a.Kind = (AccountKind)_kind.SelectedIndex;
        a.Provider = (string?)_provider.SelectedItem ?? "";
        a.Endpoint = _endpoint.Text.Trim();
        a.Region = _region.Text.Trim();
        a.AccessKeyId = _access.Text.Trim();
        a.SecretKey = _secret.Text.Trim();
        a.SessionToken = _token.Text.Trim();
        a.ProfileName = _profile.Text.Trim();
        a.ForcePathStyle = _pathStyle.Checked;
        a.UseAccelerate = _accel.Checked;
        a.UseDualstack = _dual.Checked;
        a.ChecksumOnlyWhenRequired = _checksum.Checked;
        a.IgnoreTlsErrors = _tls.Checked;
        a.ProxyHost = _proxyHost.Text.Trim();
        a.ProxyPort = (int)_proxyPort.Value;
        a.ProxyUser = _proxyUser.Text.Trim();
        a.ProxyPassword = _proxyPass.Text;
        a.CustomStorageClasses = Split(_classes.Text);
        a.ExternalBuckets = Split(_external.Text);
    }

    private static List<string> Split(string s) =>
        s.Split(new[] { ',', ';', ' ', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    private void TestConnection()
    {
        var tmp = Account.Clone();
        WriteTo(tmp);
        Ui.Run(this, async () =>
        {
            using var s = new S3Service(tmp);
            if (tmp.Kind == AccountKind.Anonymous && tmp.ExternalBuckets.Count > 0)
                await s.ListAllAsync(tmp.ExternalBuckets[0], "", false);
            else
            {
                var buckets = await s.ListBucketsAsync();
                Ui.Info(this, $"Kết nối được. Thấy {buckets.Count} bucket.");
                return;
            }
            Ui.Info(this, "Kết nối được.");
        }, "Không kết nối được");
    }
}
