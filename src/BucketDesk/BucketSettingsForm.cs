using BucketDesk.Core;

namespace BucketDesk;

/// <summary>Cài đặt bucket: tổng quan, quyền, policy, CORS, lifecycle, website, logging, mã hoá, tag.</summary>
internal sealed class BucketSettingsForm : Form
{
    private readonly S3Service _s;
    private readonly string _bucket;
    private readonly IReadOnlyList<string> _allBuckets;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly HashSet<TabPage> _loaded = new();
    private readonly Dictionary<TabPage, Func<Task>> _loaders = new();

    public BucketSettingsForm(S3Service s, string bucket, IReadOnlyList<string> allBuckets)
    {
        _s = s; _bucket = bucket; _allBuckets = allBuckets;
        Text = $"Cài đặt bucket: {bucket}";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(860, 640);
        MinimizeBox = false; ShowInTaskbar = false;
        Controls.Add(_tabs);
        BuildGeneral();
        BuildAcl();
        BuildJsonTab("Bucket policy", () => BucketConfig.GetPolicyAsync(_s, _bucket), j => BucketConfig.PutPolicyAsync(_s, _bucket, j),
            ("Mẫu: công khai đọc", () => BucketConfig.PolicyTemplatePublicRead(_bucket)),
            ("Mẫu: chỉ cho HTTPS", () => BucketConfig.PolicyTemplateHttpsOnly(_bucket)),
            ("Mẫu: chia sẻ với tài khoản AWS khác", () =>
            {
                var id = Ui.Prompt(this, "Chia sẻ bucket", "ID tài khoản AWS (12 chữ số) được đọc bucket này:");
                return string.IsNullOrWhiteSpace(id) ? null : BucketConfig.PolicyTemplateShareWithAccount(_bucket, id.Trim());
            }));
        BuildJsonTab("CORS", () => BucketConfig.GetCorsJsonAsync(_s, _bucket), j => BucketConfig.PutCorsJsonAsync(_s, _bucket, j),
            ("Mẫu CORS", () => BucketConfig.CorsTemplate));
        BuildJsonTab("Lifecycle", () => BucketConfig.GetLifecycleJsonAsync(_s, _bucket), j => BucketConfig.PutLifecycleJsonAsync(_s, _bucket, j),
            ("Mẫu lifecycle", () => BucketConfig.LifecycleTemplate));
        BuildWebsite();
        BuildLogging();
        BuildEncryption();
        BuildTags();
        BuildMultipart();
        _tabs.SelectedIndexChanged += (_, _) => LoadTab(_tabs.SelectedTab);
        Shown += (_, _) => LoadTab(_tabs.SelectedTab);
    }

    private void LoadTab(TabPage? p)
    {
        if (p == null || _loaded.Contains(p) || !_loaders.TryGetValue(p, out var load)) return;
        _loaded.Add(p);
        Ui.Run(this, load, $"Không đọc được {p.Text}");
    }

    private TabPage Page(string title, Func<Task> loader)
    {
        var p = new TabPage(title) { Padding = new Padding(8) };
        _tabs.TabPages.Add(p);
        _loaders[p] = loader;
        return p;
    }

    private Button SaveButton(Func<Task> save, string what) => Ui.Btn("Lưu", (_, _) => Ui.Run(this, async () =>
    {
        await save();
        AppLog.Write($"Đã lưu {what} cho {_bucket}");
        Ui.Info(this, $"Đã lưu {what}.");
    }, $"Không lưu được {what}"), 90, "save");

    // ── Tổng quan ──
    private void BuildGeneral()
    {
        var info = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Top, Height = 140, BorderStyle = BorderStyle.None, BackColor = SystemColors.Control };
        var versioning = new CheckBox { Text = "Bật versioning (giữ mọi phiên bản; tắt sẽ chuyển sang Suspended)", AutoSize = true };
        var payer = new CheckBox { Text = "Requester pays (người tải trả phí)", AutoSize = true };
        var accel = new CheckBox { Text = "Transfer Acceleration", AutoSize = true, Enabled = _s.IsAmazon };
        var pab = new[]
        {
            new CheckBox { Text = "Chặn ACL công khai mới (BlockPublicAcls)", AutoSize = true },
            new CheckBox { Text = "Bỏ qua ACL công khai (IgnorePublicAcls)", AutoSize = true },
            new CheckBox { Text = "Chặn policy công khai mới (BlockPublicPolicy)", AutoSize = true },
            new CheckBox { Text = "Giới hạn bucket có policy công khai (RestrictPublicBuckets)", AutoSize = true },
        };
        var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, AutoScroll = true, WrapContents = false };
        flow.Controls.Add(versioning);
        flow.Controls.Add(Ui.Btn("Lưu versioning", (_, _) => Ui.Run(this, async () =>
        {
            await BucketConfig.PutVersioningAsync(_s, _bucket, versioning.Checked);
            Ui.Info(this, "Đã lưu versioning.");
        }), 130));
        flow.Controls.Add(payer);
        flow.Controls.Add(Ui.Btn("Lưu requester pays", (_, _) => Ui.Run(this, async () =>
        {
            await BucketConfig.PutRequesterPaysAsync(_s, _bucket, payer.Checked);
            Ui.Info(this, "Đã lưu.");
        }), 150));
        flow.Controls.Add(accel);
        flow.Controls.Add(Ui.Btn("Lưu acceleration", (_, _) => Ui.Run(this, async () =>
        {
            await BucketConfig.PutAccelerateAsync(_s, _bucket, accel.Checked);
            Ui.Info(this, "Đã lưu.");
        }), 150));
        flow.Controls.Add(new Label { Text = "Chặn truy cập công khai (Block Public Access):", AutoSize = true, Margin = new Padding(3, 14, 3, 3), Font = new Font(Font, FontStyle.Bold) });
        foreach (var c in pab) flow.Controls.Add(c);
        flow.Controls.Add(Ui.Btn("Lưu chặn công khai", (_, _) => Ui.Run(this, async () =>
        {
            await BucketConfig.PutPublicAccessBlockAsync(_s, _bucket, pab.Select(c => c.Checked).ToArray());
            Ui.Info(this, "Đã lưu.");
        }), 150));

        var p = Page("Tổng quan", async () =>
        {
            var lines = new List<string> { $"Bucket: {_bucket}", $"S3 URI: s3://{_bucket}/" };
            async Task Try(Func<Task> a) { try { await a(); } catch (Exception ex) { lines.Add("  (" + TransferQueue.Describe(ex) + ")"); } }
            await Try(async () => lines.Add("Region: " + await _s.GetBucketRegionAsync(_bucket)));
            await Try(async () => { var v = await BucketConfig.GetVersioningAsync(_s, _bucket); versioning.Checked = v == "Enabled"; lines.Add("Versioning: " + v); });
            await Try(async () => lines.Add("Object Lock: " + await BucketConfig.GetObjectLockAsync(_s, _bucket)));
            await Try(async () => { payer.Checked = await BucketConfig.GetRequesterPaysAsync(_s, _bucket); });
            if (_s.IsAmazon) await Try(async () => { accel.Checked = await BucketConfig.GetAccelerateAsync(_s, _bucket); });
            await Try(async () => { var v = await BucketConfig.GetPublicAccessBlockAsync(_s, _bucket); for (var i = 0; i < 4; i++) pab[i].Checked = v[i]; });
            info.Text = string.Join(Environment.NewLine, lines);
        });
        p.Controls.Add(flow);
        p.Controls.Add(info);
    }

    // ── ACL ──
    private void BuildAcl()
    {
        var editor = new AclEditor { Dock = DockStyle.Fill };
        var p = Page("Quyền (ACL)", async () => editor.SetAcl(await _s.GetBucketAclAsync(_bucket), true));
        editor.Buttons.Controls.Add(SaveButton(() => _s.PutBucketAclAsync(_bucket, editor.GetAcl()), "quyền bucket"));
        p.Controls.Add(editor);
        p.Controls.Add(new Label
        {
            Dock = DockStyle.Top, AutoSize = true, ForeColor = SystemColors.GrayText,
            Text = "Bucket mới trên AWS thường tắt ACL (Object Ownership = Bucket owner enforced); khi đó hãy dùng bucket policy.",
        });
    }

    // ── Policy / CORS / Lifecycle ──
    private void BuildJsonTab(string title, Func<Task<string>> load, Func<string, Task> save, params (string Text, Func<string?> Make)[] templates)
    {
        var box = new TextBox
        {
            Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, AcceptsReturn = true, AcceptsTab = true,
            Dock = DockStyle.Fill, Font = new Font("Consolas", 10),
        };
        var p = Page(title, async () => box.Text = (await load()).Replace("\n", Environment.NewLine).Replace("\r\r", "\r"));
        var buttons = new List<Control>
        {
            SaveButton(() => save(box.Text), title),
            Ui.Btn("Kiểm tra JSON", (_, _) =>
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(box.Text)) System.Text.Json.Nodes.JsonNode.Parse(box.Text);
                    Ui.Info(this, "JSON hợp lệ.");
                }
                catch (Exception ex) { Ui.ShowError(this, ex, "JSON sai"); }
            }),
            Ui.Btn("Định dạng lại", (_, _) => box.Text = BucketConfig.PrettyJson(box.Text).Replace("\n", Environment.NewLine)),
            Ui.Btn("Xoá cấu hình", (_, _) =>
            {
                if (Ui.Confirm(this, $"Xoá toàn bộ {title} của bucket {_bucket}?")) Ui.Run(this, async () => { await save(""); box.Text = ""; Ui.Info(this, "Đã xoá."); });
            }),
        };
        foreach (var (text, make) in templates)
            buttons.Add(Ui.Btn(text, (_, _) => { var t = make(); if (t != null) box.Text = t.Replace("\r\n", "\n").Replace("\n", Environment.NewLine); }, 140));
        p.Controls.Add(box);
        p.Controls.Add(Ui.Bar(buttons.ToArray()));
        p.Controls.Add(new Label { Dock = DockStyle.Top, AutoSize = true, ForeColor = SystemColors.GrayText, Text = "Để trống rồi Lưu = xoá cấu hình. Định dạng giống AWS CLI (s3api)." });
    }

    // ── Website ──
    private void BuildWebsite()
    {
        var enabled = new CheckBox { Text = "Bật static website hosting", AutoSize = true };
        var index = new TextBox { Width = 300 };
        var error = new TextBox { Width = 300 };
        var host = new TextBox { Width = 300 };
        var proto = new ComboBox { Width = 100, DropDownStyle = ComboBoxStyle.DropDownList };
        proto.Items.AddRange(new object[] { "", "http", "https" });
        var endpoint = new LinkLabel { AutoSize = true };
        endpoint.LinkClicked += (_, _) => { if (endpoint.Text.StartsWith("http")) Ui.CopyText(endpoint.Text); };
        var t = Grid(("", enabled), ("Trang chỉ mục", index), ("Trang lỗi", error), ("Chuyển mọi yêu cầu tới host", host), ("Giao thức chuyển", proto), ("Địa chỉ website (bấm để copy)", endpoint));
        var p = Page("Website", async () =>
        {
            var w = await BucketConfig.GetWebsiteAsync(_s, _bucket);
            enabled.Checked = w.Enabled; index.Text = w.IndexDocument; error.Text = w.ErrorDocument; host.Text = w.RedirectAllHost; proto.SelectedItem = w.RedirectAllProtocol;
            endpoint.Text = await BucketConfig.WebsiteEndpointAsync(_s, _bucket);
        });
        p.Controls.Add(t);
        p.Controls.Add(Ui.Bar(SaveButton(() => BucketConfig.PutWebsiteAsync(_s, _bucket, new BucketConfig.WebsiteSettings
        {
            Enabled = enabled.Checked, IndexDocument = index.Text, ErrorDocument = error.Text, RedirectAllHost = host.Text, RedirectAllProtocol = (string?)proto.SelectedItem ?? "",
        }), "website")));
    }

    // ── Logging ──
    private void BuildLogging()
    {
        var target = new ComboBox { Width = 300 };
        target.Items.Add("");
        foreach (var b in _allBuckets) target.Items.Add(b);
        var prefix = new TextBox { Width = 300, Text = $"logs/{_bucket}/" };
        var t = Grid(("Bucket nhận log (trống = tắt)", target), ("Prefix", prefix));
        var p = Page("Logging", async () =>
        {
            var (tb, tp) = await BucketConfig.GetLoggingAsync(_s, _bucket);
            target.Text = tb;
            if (!string.IsNullOrEmpty(tb)) prefix.Text = tp;
        });
        p.Controls.Add(t);
        p.Controls.Add(new Label { Dock = DockStyle.Top, AutoSize = true, ForeColor = SystemColors.GrayText, Text = "Nếu bucket nhận chưa cho phép ghi log, ứng dụng tự cấp quyền (ACL Log Delivery hoặc bucket policy)." });
        p.Controls.Add(Ui.Bar(SaveButton(() => BucketConfig.PutLoggingAsync(_s, _bucket, target.Text, prefix.Text), "logging")));
    }

    // ── Mã hoá mặc định ──
    private void BuildEncryption()
    {
        var algo = new ComboBox { Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
        algo.Items.AddRange(new object[] { "(không)", "AES256", "aws:kms", "aws:kms:dsse" });
        var kms = new TextBox { Width = 420 };
        var bucketKey = new CheckBox { Text = "Bật S3 Bucket Key (giảm phí KMS)", AutoSize = true };
        var t = Grid(("Thuật toán", algo), ("KMS key ID / ARN", kms), ("", bucketKey));
        var p = Page("Mã hoá", async () =>
        {
            var (a, k, bk) = await BucketConfig.GetEncryptionAsync(_s, _bucket);
            algo.SelectedItem = string.IsNullOrEmpty(a) ? "(không)" : a;
            if (algo.SelectedIndex < 0) algo.SelectedIndex = 0;
            kms.Text = k; bucketKey.Checked = bk;
        });
        p.Controls.Add(t);
        p.Controls.Add(Ui.Bar(SaveButton(() =>
        {
            var a = algo.SelectedIndex <= 0 ? "" : (string)algo.SelectedItem!;
            return BucketConfig.PutEncryptionAsync(_s, _bucket, a, kms.Text, bucketKey.Checked);
        }, "mã hoá mặc định")));
    }

    // ── Tag ──
    private void BuildTags()
    {
        var grid = new KeyValueGrid("Khoá", "Giá trị");
        var p = Page("Tag (cost allocation)", async () => grid.SetData(await _s.GetBucketTagsAsync(_bucket)));
        p.Controls.Add(grid);
        p.Controls.Add(Ui.Bar(SaveButton(() => _s.PutBucketTagsAsync(_bucket, grid.GetData()), "tag")));
    }

    // ── Multipart dở dang ──
    private void BuildMultipart()
    {
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, CheckBoxes = true, GridLines = true };
        list.Columns.Add("Key", 420); list.Columns.Add("Bắt đầu", 160); list.Columns.Add("Upload ID", 200);
        async Task Load()
        {
            list.Items.Clear();
            foreach (var u in await _s.ListMultipartUploadsAsync(_bucket, ""))
                list.Items.Add(new ListViewItem(new[] { u.Key, $"{u.Initiated:yyyy-MM-dd HH:mm}", u.UploadId }) { Tag = u });
        }
        var p = Page("Upload dở dang", Load);
        p.Controls.Add(list);
        p.Controls.Add(Ui.Bar(
            Ui.Btn("Làm mới", (_, _) => Ui.Run(this, Load)),
            Ui.Btn("Huỷ các mục đã chọn", (_, _) => Ui.Run(this, async () =>
            {
                foreach (ListViewItem it in list.CheckedItems)
                {
                    var u = (Amazon.S3.Model.MultipartUpload)it.Tag!;
                    await _s.AbortMultipartAsync(_bucket, u.Key, u.UploadId);
                }
                await Load();
            }), 160)));
        p.Controls.Add(new Label { Dock = DockStyle.Top, AutoSize = true, ForeColor = SystemColors.GrayText, Text = "Upload multipart chưa hoàn tất vẫn bị tính phí lưu trữ. Huỷ những mục không cần tiếp tục." });
    }

    private static TableLayoutPanel Grid(params (string Label, Control Control)[] rows)
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var (l, c) in rows)
        {
            t.Controls.Add(new Label { Text = l, AutoSize = true, Margin = new Padding(3, 8, 10, 3) });
            t.Controls.Add(c);
        }
        return t;
    }
}
