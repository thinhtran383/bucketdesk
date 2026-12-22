using BucketDesk.Core;

namespace BucketDesk;

/// <summary>
/// Đồng bộ thư mục máy ⇄ S3, hoặc bucket ⇄ bucket (kể cả giữa hai tài khoản / nhà cung cấp khác nhau).
/// Xem trước kế hoạch rồi đưa vào hàng đợi. Lưu được nhiều job.
/// </summary>
internal sealed class SyncForm : Form
{
    private readonly AppSettings _settings;
    private readonly IReadOnlyList<Account> _accounts;
    private readonly Func<Account, S3Service> _serviceFor;
    private readonly TransferQueue _queue;
    private readonly Func<bool> _ensureKey;

    private readonly ComboBox _jobs = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly RadioButton _kindLocal = new() { Text = "Thư mục máy ⇄ bucket", AutoSize = true, Checked = true };
    private readonly RadioButton _kindBucket = new() { Text = "Bucket ⇄ bucket (giữa các tài khoản)", AutoSize = true };
    private readonly ComboBox _srcAccount = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly ComboBox _srcBucket = new() { Width = 260 };
    private readonly TextBox _srcPrefix = new() { Width = 260 };
    private readonly TextBox _local = new() { Width = 420 };
    private readonly ComboBox _account = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly ComboBox _bucket = new() { Width = 260 };
    private readonly TextBox _prefix = new() { Width = 260 };
    private readonly ComboBox _direction = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly ComboBox _compare = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    private readonly CheckBox _delete = new() { Text = "Xoá ở đích những gì nguồn không còn (mirror)", AutoSize = true };
    private readonly CheckBox _skipEmpty = new() { Text = "Bỏ qua thư mục rỗng", AutoSize = true, Checked = true };
    private readonly CheckBox _compress = new() { Text = "Nén khi upload", AutoSize = true };
    private readonly CheckBox _encrypt = new() { Text = "Mã hoá khi upload", AutoSize = true };
    private readonly TextBox _include = new() { Width = 300 };
    private readonly TextBox _exclude = new() { Width = 300 };
    private readonly ListView _plan = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true };
    private readonly Label _summary = new() { AutoSize = true, Margin = new Padding(10, 8, 3, 3) };
    private readonly Label _accountLabel = Lbl("Tài khoản");
    private readonly Label _bucketLabel = Lbl("Bucket / prefix");
    private readonly List<Control> _localRows = new();
    private readonly List<Control> _bucketRows = new();
    private SyncPlan? _lastPlan;
    private SyncJobDefinition? _lastJob;

    private static Label Lbl(string t) => new() { Text = t, AutoSize = true, Margin = new Padding(3, 8, 8, 3) };

    public SyncForm(AppSettings settings, IReadOnlyList<Account> accounts, Account? current, string? bucket, string? prefix,
        Func<Account, S3Service> serviceFor, TransferQueue queue, Func<bool> ensureKey)
    {
        _settings = settings; _accounts = accounts; _serviceFor = serviceFor; _queue = queue; _ensureKey = ensureKey;
        Text = "Đồng bộ";
        StartPosition = FormStartPosition.CenterParent; AutoScaleMode = AutoScaleMode.Dpi; Size = new Size(1000, 760);
        MinimizeBox = false; ShowInTaskbar = false;

        foreach (var a in accounts) { _account.Items.Add(a); _srcAccount.Items.Add(a); }
        _account.SelectedItem = current ?? accounts.FirstOrDefault();
        _srcAccount.SelectedItem = current ?? accounts.FirstOrDefault();
        _compare.Items.AddRange(new object[] { "Kích thước + thời gian sửa", "Chỉ kích thước", "Checksum MD5 / ETag (chậm, chắc chắn)" });
        _compare.SelectedIndex = 0;
        _bucket.Text = bucket ?? ""; _prefix.Text = prefix ?? "";
        _srcBucket.Text = bucket ?? ""; _srcPrefix.Text = prefix ?? "";
        _direction.SelectedIndexChanged += (_, _) => { _delete.Enabled = _direction.SelectedIndex != 2; if (!_delete.Enabled) _delete.Checked = false; };
        _account.SelectedIndexChanged += (_, _) => LoadBuckets(_account, _bucket);
        _srcAccount.SelectedIndexChanged += (_, _) => LoadBuckets(_srcAccount, _srcBucket);
        _kindLocal.CheckedChanged += (_, _) => ApplyKind();
        _encrypt.CheckedChanged += (_, _) => { if (_encrypt.Checked && !_ensureKey()) _encrypt.Checked = false; };

        var browse = Ui.Btn("…", (_, _) =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = _local.Text, ShowNewFolderButton = true };
            if (d.ShowDialog(this) == DialogResult.OK) _local.Text = d.SelectedPath;
        }, 40);
        var t = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true, Padding = new Padding(8) };
        void Row(Label l, Control c, List<Control>? group = null)
        {
            t.Controls.Add(l); t.Controls.Add(c);
            group?.AddRange(new Control[] { l, c });
        }
        FlowLayoutPanel Flow(params Control[] cs) { var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty }; f.Controls.AddRange(cs); return f; }
        Row(Lbl("Job đã lưu"), Flow(_jobs, Ui.Btn("Lưu job", (_, _) => SaveJob(), 80), Ui.Btn("Xoá job", (_, _) => DeleteJob(), 80)));
        Row(Lbl("Kiểu"), Flow(_kindLocal, _kindBucket));
        Row(Lbl("Thư mục máy"), Flow(_local, browse), _localRows);
        Row(Lbl("Tài khoản nguồn"), _srcAccount, _bucketRows);
        Row(Lbl("Nguồn: bucket / prefix"), Flow(_srcBucket, new Label { Text = "/", AutoSize = true, Margin = new Padding(3, 8, 3, 3) }, _srcPrefix), _bucketRows);
        Row(_accountLabel, _account);
        Row(_bucketLabel, Flow(_bucket, new Label { Text = "/", AutoSize = true, Margin = new Padding(3, 8, 3, 3) }, _prefix));
        Row(Lbl("Chiều"), _direction);
        Row(Lbl("So sánh"), _compare);
        Row(Lbl("Chỉ gồm (mẫu)"), Flow(_include, new Label { Text = "Loại trừ", AutoSize = true, Margin = new Padding(10, 8, 3, 3) }, _exclude));
        Row(Lbl(""), Flow(_delete, _skipEmpty));
        Row(Lbl("Nén / mã hoá phía máy"), Flow(_compress, _encrypt), _localRows);

        foreach (var (h, w) in new[] { ("Việc", 140), ("Đường dẫn", 520), ("Kích thước", 100), ("Lý do", 150) }) _plan.Columns.Add(h, w);
        _plan.GridLines = true;
        var bar = Ui.Bar(
            Ui.Btn("Xem trước", (_, _) => Ui.Run(this, PreviewAsync), 110, "eye"),
            Ui.Btn("Đồng bộ ngay", (_, _) => Ui.Run(this, RunAsync), 130, "sync"),
            _summary);
        Controls.Add(_plan); Controls.Add(bar); Controls.Add(t);

        _jobs.Items.Add("(job mới)");
        foreach (var j in settings.SyncJobs) _jobs.Items.Add(j);
        _jobs.SelectedIndex = 0;
        _jobs.SelectedIndexChanged += (_, _) => { if (_jobs.SelectedItem is SyncJobDefinition j) LoadJob(j); };
        ApplyKind();
        LoadBuckets(_account, _bucket);
        LoadBuckets(_srcAccount, _srcBucket);
    }

    private bool BucketMode => _kindBucket.Checked;

    private void ApplyKind()
    {
        var idx = Math.Max(0, _direction.SelectedIndex);
        _direction.Items.Clear();
        _direction.Items.AddRange(BucketMode
            ? new object[] { "Nguồn → đích", "Đích → nguồn", "Hai chiều (bản mới hơn thắng, không xoá)" }
            : new object[] { "Máy tính → S3 (upload)", "S3 → máy tính (download)", "Hai chiều (bản mới hơn thắng, không xoá)" });
        _direction.SelectedIndex = idx;
        foreach (var c in _localRows) c.Visible = !BucketMode;
        foreach (var c in _bucketRows) c.Visible = BucketMode;
        _accountLabel.Text = BucketMode ? "Tài khoản đích" : "Tài khoản";
        _bucketLabel.Text = BucketMode ? "Đích: bucket / prefix" : "Bucket / prefix";
        _lastPlan = null;
    }

    private void LoadBuckets(ComboBox accountBox, ComboBox bucketBox)
    {
        if (accountBox.SelectedItem is not Account a) return;
        var keep = bucketBox.Text;
        Ui.Run(this, async () =>
        {
            var list = await _serviceFor(a).ListBucketsAsync();
            bucketBox.Items.Clear();
            foreach (var b in list) bucketBox.Items.Add(b.Name);
            bucketBox.Text = keep;
        }, "Không đọc được danh sách bucket");
    }

    private void LoadJob(SyncJobDefinition j)
    {
        if (j.Kind == SyncKind.BucketToBucket) _kindBucket.Checked = true; else _kindLocal.Checked = true;
        _account.SelectedItem = _accounts.FirstOrDefault(a => a.Id == j.AccountId) ?? _account.SelectedItem;
        _srcAccount.SelectedItem = _accounts.FirstOrDefault(a => a.Id == j.SourceAccountId) ?? _srcAccount.SelectedItem;
        _local.Text = j.LocalFolder; _bucket.Text = j.Bucket; _prefix.Text = j.Prefix;
        _srcBucket.Text = j.SourceBucket; _srcPrefix.Text = j.SourcePrefix;
        _direction.SelectedIndex = (int)j.Direction; _compare.SelectedIndex = (int)j.Compare;
        _delete.Checked = j.DeleteExtraneous; _skipEmpty.Checked = j.SkipEmptyFolders;
        _include.Text = j.Include; _exclude.Text = j.Exclude;
        _compress.Checked = j.Compress; _encrypt.Checked = j.Encrypt;
    }

    private SyncJobDefinition Current(string name = "") => new()
    {
        Name = name,
        Kind = BucketMode ? SyncKind.BucketToBucket : SyncKind.LocalToBucket,
        AccountId = (_account.SelectedItem as Account)?.Id ?? "",
        SourceAccountId = BucketMode ? (_srcAccount.SelectedItem as Account)?.Id ?? "" : "",
        SourceBucket = BucketMode ? _srcBucket.Text.Trim() : "",
        SourcePrefix = BucketMode ? _srcPrefix.Text.Trim().TrimStart('/') : "",
        LocalFolder = BucketMode ? "" : _local.Text.Trim(),
        Bucket = _bucket.Text.Trim(), Prefix = _prefix.Text.Trim().TrimStart('/'),
        Direction = (SyncDirection)_direction.SelectedIndex, Compare = (SyncCompare)_compare.SelectedIndex,
        DeleteExtraneous = _delete.Checked, SkipEmptyFolders = _skipEmpty.Checked,
        Include = _include.Text.Trim(), Exclude = _exclude.Text.Trim(),
        Compress = !BucketMode && _compress.Checked, Encrypt = !BucketMode && _encrypt.Checked,
    };

    private void SaveJob()
    {
        var existing = _jobs.SelectedItem as SyncJobDefinition;
        var suggested = existing?.Name ?? (BucketMode ? $"{_srcBucket.Text} → {_bucket.Text}" : Path.GetFileName(_local.Text.TrimEnd('\\', '/')));
        var name = Ui.Prompt(this, "Lưu job đồng bộ", "Tên job:", suggested);
        if (string.IsNullOrWhiteSpace(name)) return;
        var job = Current(name.Trim());
        if (existing != null) _settings.SyncJobs.Remove(existing);
        _settings.SyncJobs.Add(job);
        _jobs.Items.Clear(); _jobs.Items.Add("(job mới)");
        foreach (var j in _settings.SyncJobs) _jobs.Items.Add(j);
        _jobs.SelectedItem = job;
    }

    private void DeleteJob()
    {
        if (_jobs.SelectedItem is not SyncJobDefinition j || !Ui.Confirm(this, $"Xoá job \"{j.Name}\"?")) return;
        _settings.SyncJobs.Remove(j);
        _jobs.Items.Remove(j);
        _jobs.SelectedIndex = 0;
    }

    private bool Check(SyncJobDefinition j)
    {
        var ok = j.Kind == SyncKind.BucketToBucket
            ? !string.IsNullOrEmpty(j.SourceAccountId) && !string.IsNullOrEmpty(j.SourceBucket) && !string.IsNullOrEmpty(j.Bucket) && !string.IsNullOrEmpty(j.AccountId)
            : !string.IsNullOrEmpty(j.LocalFolder) && !string.IsNullOrEmpty(j.Bucket) && !string.IsNullOrEmpty(j.AccountId);
        if (!ok) Ui.Info(this, j.Kind == SyncKind.BucketToBucket ? "Chọn tài khoản và bucket cho cả nguồn và đích." : "Chọn tài khoản, thư mục máy và bucket.");
        if (ok && j.Encrypt && !_ensureKey()) return false;
        return ok;
    }

    private (S3Service Src, S3Service Dst) Services(SyncJobDefinition j)
    {
        var dst = _serviceFor(_accounts.First(a => a.Id == j.AccountId));
        var src = j.Kind == SyncKind.BucketToBucket ? _serviceFor(_accounts.First(a => a.Id == j.SourceAccountId)) : dst;
        return (src, dst);
    }

    private async Task PreviewAsync()
    {
        var job = Current();
        if (!Check(job)) return;
        var (src, dst) = Services(job);
        _summary.Text = "Đang so sánh…";
        var plan = job.Kind == SyncKind.BucketToBucket
            ? await SyncPlanner.PlanBucketsAsync(src, dst, job)
            : await SyncPlanner.PlanAsync(dst, job);
        _lastPlan = plan; _lastJob = job;
        _plan.BeginUpdate();
        _plan.Items.Clear();
        foreach (var a in plan.Actions)
        {
            var it = new ListViewItem(new[] { SyncPlan.Describe(a.Type), a.RelativePath, a.Size > 0 ? Bytes.Format(a.Size) : "", a.Reason });
            if (a.Type is SyncActionType.DeleteRemote or SyncActionType.DeleteLocal or SyncActionType.DeleteDest or SyncActionType.DeleteSource)
                it.ForeColor = Color.Firebrick;
            _plan.Items.Add(it);
        }
        _plan.EndUpdate();
        _summary.Text = plan.Summary();
    }

    private async Task RunAsync()
    {
        var job = Current();
        if (!Check(job)) return;
        if (_lastPlan == null || !SameJob(_lastJob, job)) await PreviewAsync();
        var plan = _lastPlan!;
        if (plan.Actions.Count == 0) { Ui.Info(this, "Đã đồng bộ, không có gì cần làm."); return; }
        if (plan.DeleteCount > 0 && !Ui.Confirm(this, $"Kế hoạch sẽ XOÁ {plan.DeleteCount} file ở đích. Tiếp tục?")) return;
        var (src, dst) = Services(job);
        _queue.Enqueue(job.Kind == SyncKind.BucketToBucket
            ? SyncPlanner.ToBucketTransfers(src, dst, job, plan)
            : SyncPlanner.ToTransfers(dst, job, plan, _settings));
        AppLog.Write($"Đồng bộ {job}: {plan.Summary()}");
        _lastPlan = null;
        Ui.Info(this, "Đã đưa vào hàng đợi. Theo dõi ở thẻ Hàng đợi.");
    }

    private static bool SameJob(SyncJobDefinition? a, SyncJobDefinition b) =>
        a != null && System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b);
}
