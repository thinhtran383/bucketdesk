using BucketDesk.Core;

namespace BucketDesk;

internal sealed partial class MainForm
{
    private readonly DetailsHost _details = new();
    private string? _detailsFor;
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 9), BackColor = SystemColors.Window };

    private sealed class DetailsHost
    {
        public TextBox Info = null!;
        public KeyValueGrid Headers = null!;
        public Label HeadersNote = null!;
        public AclEditor Acl = null!;
        public Label AclNote = null!;
        public KeyValueGrid Tags = null!;
        public Label TagsNote = null!;
        public VersionsPanel Versions = null!;
        public PreviewPanel Preview = null!;
        public TabPage InfoTab = null!, HeadersTab = null!, AclTab = null!, TagsTab = null!, VersionsTab = null!, PreviewTab = null!;

        public void Clear()
        {
            Info.Text = ""; Headers.Rows.Clear(); Tags.Rows.Clear(); Versions.Clear(); Preview.Clear();
            HeadersNote.Text = TagsNote.Text = AclNote.Text = "";
        }
    }

    private void BuildDetails()
    {
        _queuePanel = new QueuePanel(_queue, _settings) { Dock = DockStyle.Fill };
        var queueTab = new TabPage("Hàng đợi");
        queueTab.Controls.Add(_queuePanel);

        var d = _details;
        d.Info = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, Font = new Font("Consolas", 9.5f), BackColor = SystemColors.Window };
        d.InfoTab = new TabPage("Thông tin");
        d.InfoTab.Controls.Add(d.Info);

        d.Headers = new KeyValueGrid("Header / metadata", "Giá trị");
        d.HeadersNote = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(10, 8, 3, 3) };
        d.HeadersTab = new TabPage("Header HTTP");
        d.HeadersTab.Controls.Add(d.Headers);
        d.HeadersTab.Controls.Add(Ui.Bar(Ui.Btn("Lưu header", (_, _) => SaveHeaders(), icon: "save"), Ui.Btn("Thêm Cache-Control", (_, _) => d.Headers.Rows.Add("Cache-Control", "max-age=86400"), 140, "file-plus"),
            Ui.Btn("Thêm metadata", (_, _) => d.Headers.Rows.Add("x-amz-meta-", ""), 120, "file-plus"), d.HeadersNote));

        d.Acl = new AclEditor { Dock = DockStyle.Fill };
        d.AclNote = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(10, 8, 3, 3) };
        d.Acl.Buttons.Controls.Add(Ui.Btn("Lưu quyền", (_, _) => SaveAcl(), icon: "save"));
        d.Acl.Buttons.Controls.Add(d.AclNote);
        d.AclTab = new TabPage("Quyền");
        d.AclTab.Controls.Add(d.Acl);

        d.Tags = new KeyValueGrid("Tag", "Giá trị");
        d.TagsNote = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(10, 8, 3, 3) };
        d.TagsTab = new TabPage("Tag");
        d.TagsTab.Controls.Add(d.Tags);
        d.TagsTab.Controls.Add(Ui.Bar(Ui.Btn("Lưu tag", (_, _) => SaveTags(), icon: "save"), d.TagsNote));

        d.Versions = new VersionsPanel { Dock = DockStyle.Fill };
        d.Versions.DownloadRequested += DownloadVersion;
        d.Versions.PreviewRequested += (s, b, v) => { _bottom.SelectedTab = d.PreviewTab; d.Preview.Show(s, b, new S3Entry { Key = v.Key, Size = v.Size }, v.VersionId); _detailsFor = "preview-version"; };
        d.Versions.UrlRequested += (s, b, v) => { using var f = new UrlForm(s, b, new[] { v.Key }, _settings.DefaultUrlExpiryHours, v.VersionId); f.ShowDialog(this); };
        d.Versions.Changed += () => RefreshList(true);
        d.VersionsTab = new TabPage("Phiên bản");
        d.VersionsTab.Controls.Add(d.Versions);

        d.Preview = new PreviewPanel { Dock = DockStyle.Fill, Keys = _keys };
        d.PreviewTab = new TabPage("Xem trước");
        d.PreviewTab.Controls.Add(d.Preview);

        var logTab = new TabPage("Nhật ký");
        logTab.Controls.Add(_log);

        _bottom.TabPages.AddRange(new[] { queueTab, d.InfoTab, d.HeadersTab, d.AclTab, d.TagsTab, d.VersionsTab, d.PreviewTab, logTab });
        var tabIcons = new ImageList { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(Ui.IconSize, Ui.IconSize) };
        var names = new[] { "queue", "info", "file", "user", "tag", "history", "eye", "log" };
        foreach (var n in names) tabIcons.Images.Add(n, Ui.Icon(n));
        _bottom.ImageList = tabIcons;
        for (var i = 0; i < _bottom.TabPages.Count; i++)
        {
            _bottom.TabPages[i].ImageKey = names[i];
            _bottom.TabPages[i].Padding = new Padding(4);
        }
        _bottom.Padding = new Point(10, 5);
    }

    private void AppendLog(string line)
    {
        if (_log.TextLength > 400_000) _log.Text = _log.Text[^200_000..];
        _log.AppendText(line + Environment.NewLine);
    }

    private void DownloadVersion(S3Service s, string bucket, VersionEntry v)
    {
        if (v.IsDeleteMarker) return;
        using var d = new SaveFileDialog { FileName = KeyPath.Name(v.Key), Title = $"Lưu phiên bản {v.VersionId}" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        _queue.Enqueue(new DownloadItem(s, bucket, v.Key, d.FileName, v.Size) { VersionId = v.VersionId });
        SelectQueueTab();
    }

    /// <summary>Nạp thẻ đang mở cho lựa chọn hiện tại (lười: chỉ thẻ đang xem).</summary>
    private void LoadDetails()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var tab = _bottom.SelectedTab;
        var d = _details;
        var sel = SelectedEntries();
        var sig = $"{tab?.Text}|{bucket}|{string.Join("|", sel.Take(50).Select(e => e.Key))}|{sel.Count}";
        if (sig == _detailsFor) return;
        _detailsFor = sig;
        var single = sel.Count == 1 ? sel[0] : null;
        var file = single is { IsFolder: false, IsDeleted: false } ? single : null;

        if (tab == d.InfoTab)
        {
            if (file != null) Ui.Run(this, async () => d.Info.Text = await DescribeAsync(s, bucket, file.Key), "Không đọc được thông tin");
            else if (single is { IsDeleted: true }) d.Info.Text = $"{single.Key}\r\nFile đã bị xoá (có delete marker). Dùng thẻ Phiên bản hoặc menu \"Khôi phục file đã xoá\".";
            else if (sel.Count > 1) d.Info.Text = $"{sel.Count:N0} mục đã chọn, {sel.Count(e => e.IsFolder)} thư mục, {Bytes.Format(sel.Sum(e => e.Size))} (chưa tính trong thư mục).";
            else
            {
                var p = single?.Key ?? _prefix;
                d.Info.Text = $"Bucket:  {bucket}\r\nPrefix:  {p}\r\nS3 URI:  s3://{bucket}/{p}\r\nĐang đếm dung lượng…";
                var token = sig;
                Ui.Run(this, async () =>
                {
                    var st = await s.GetFolderStatsAsync(bucket, p);
                    if (_detailsFor != token) return;
                    d.Info.Text = $"Bucket:  {bucket}\r\nPrefix:  {p}\r\nS3 URI:  s3://{bucket}/{p}\r\nSố file: {st.Files:N0}\r\nDung lượng: {Bytes.Format(st.Bytes)} ({st.Bytes:N0} byte)";
                });
            }
        }
        else if (tab == d.HeadersTab)
        {
            d.Headers.Rows.Clear();
            if (file != null)
            {
                d.HeadersNote.Text = "Lưu sẽ ghi lại toàn bộ header của file (copy đè, giữ quyền và storage class).";
                Ui.Run(this, async () =>
                {
                    var det = await s.GetObjectDetailsAsync(bucket, file.Key);
                    d.Headers.SetData(det.Headers.Concat(det.Metadata.Select(m => KeyValuePair.Create("x-amz-meta-" + m.Key, m.Value))));
                });
            }
            else d.HeadersNote.Text = sel.Count > 1 || single?.IsFolder == true
                ? "Nhiều mục: các header nhập ở đây sẽ được THÊM / GHI ĐÈ vào mọi file đã chọn (kể cả trong thư mục)."
                : "Chọn file để xem header.";
        }
        else if (tab == d.AclTab)
        {
            if (file != null)
            {
                d.AclNote.Text = "";
                Ui.Run(this, async () => d.Acl.SetAcl(await s.GetObjectAclAsync(bucket, file.Key), false), "Không đọc được quyền");
            }
            else if (sel.Count == 0)
            {
                d.AclNote.Text = "Quyền của bucket " + bucket;
                Ui.Run(this, async () => d.Acl.SetAcl(await s.GetBucketAclAsync(bucket), true), "Không đọc được quyền bucket");
            }
            else
            {
                d.AclNote.Text = "Nhiều mục: quyền dưới đây sẽ áp cho mọi file đã chọn (kể cả trong thư mục).";
                var first = sel.FirstOrDefault(e => !e.IsFolder);
                if (first != null) Ui.Run(this, async () => d.Acl.SetAcl(await s.GetObjectAclAsync(bucket, first.Key), false));
            }
        }
        else if (tab == d.TagsTab)
        {
            d.Tags.Rows.Clear();
            if (file != null) { d.TagsNote.Text = ""; Ui.Run(this, async () => d.Tags.SetData(await s.GetObjectTagsAsync(bucket, file.Key)), "Không đọc được tag"); }
            else d.TagsNote.Text = sel.Count > 0 ? "Nhiều mục: tag ở đây sẽ thay tag của mọi file đã chọn." : "Chọn file để xem tag.";
        }
        else if (tab == d.VersionsTab)
        {
            if (single != null) Ui.Run(this, () => d.Versions.ShowAsync(s, bucket, single.Key, !single.IsFolder), "Không đọc được phiên bản");
            else if (sel.Count == 0) Ui.Run(this, () => d.Versions.ShowAsync(s, bucket, _prefix, false), "Không đọc được phiên bản");
            else d.Versions.Clear();
        }
        else if (tab == d.PreviewTab)
        {
            if (file != null) d.Preview.Show(s, bucket, file);
            else d.Preview.Clear("Chọn một file để xem trước.");
        }
    }

    private static async Task<string> DescribeAsync(S3Service s, string bucket, string key)
    {
        var d = await s.GetObjectDetailsAsync(bucket, key);
        var lines = new List<string>
        {
            $"Key:            {key}",
            $"Kích thước:     {Bytes.Format(d.Size)} ({d.Size:N0} byte)",
            $"Sửa lúc:        {d.LastModified?.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
            $"ETag:           {d.ETag}" + (d.ETag.Contains('-') ? "  (multipart)" : ""),
            $"Storage class:  {d.StorageClass}",
            $"Mã hoá:         {(string.IsNullOrEmpty(d.ServerSideEncryption) ? "không" : d.ServerSideEncryption)} {d.KmsKeyId}",
            $"Version ID:     {d.VersionId ?? "(không versioning)"}",
            $"S3 URI:         s3://{bucket}/{key}",
            $"URL công khai:  {await s.PublicUrlAsync(bucket, key)}",
        };
        if (d.Metadata.TryGetValue(ClientCrypto.MetaMode, out var cse))
        {
            d.Metadata.TryGetValue(ClientCrypto.MetaOrigSize, out var os);
            d.Metadata.TryGetValue(ClientCrypto.MetaKeyId, out var kid);
            var what = cse == "bdx1" ? $"mã hoá AES-256 phía máy (khoá {kid})" : "nén gzip phía máy";
            lines.Add($"Phía máy:       {what}, gốc {(long.TryParse(os, out var o) ? Bytes.Format(o) : "?")}; tự giải khi tải về");
        }
        if (!string.IsNullOrEmpty(d.Restore)) lines.Add($"Khôi phục:      {d.Restore}");
        if (!string.IsNullOrEmpty(d.ObjectLockMode)) lines.Add($"Object Lock:    {d.ObjectLockMode} tới {d.ObjectLockRetainUntil:yyyy-MM-dd HH:mm}");
        if (!string.IsNullOrEmpty(d.LegalHold)) lines.Add($"Legal hold:     {d.LegalHold}");
        if (d.Metadata.TryGetValue("bd-mtime", out var mt) && long.TryParse(mt, out var unix))
            lines.Add($"File gốc sửa:   {DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime:yyyy-MM-dd HH:mm:ss}");
        lines.Add("");
        lines.AddRange(d.Headers.Select(h => $"{h.Key}: {h.Value}"));
        lines.AddRange(d.Metadata.Select(m => $"x-amz-meta-{m.Key}: {m.Value}"));
        return string.Join(Environment.NewLine, lines);
    }

    private static (Dictionary<string, string> Headers, Dictionary<string, string> Meta) SplitHeaders(Dictionary<string, string> all)
    {
        var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var m = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in all)
        {
            if (k.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase)) { if (k.Length > 11) m[k[11..]] = v; }
            else h[k] = v;
        }
        return (h, m);
    }

    private void SaveHeaders()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries().Where(e => !e.IsDeleted).ToList();
        if (sel.Count == 0) return;
        var (headers, meta) = SplitHeaders(_details.Headers.GetData());
        if (sel.Count == 1 && !sel[0].IsFolder)
        {
            var key = sel[0].Key;
            Ui.Run(this, async () =>
            {
                await s.UpdateHeadersAsync(bucket, key, headers, meta);
                AppLog.Write($"Đã lưu header {bucket}/{key}");
                _detailsFor = null; LoadDetails();
            }, "Không lưu được header");
            return;
        }
        if (headers.Count + meta.Count == 0) return;
        EnqueueBulk("Cập nhật header", async (svc, b, k, ct) =>
        {
            var d = await svc.GetObjectDetailsAsync(b, k, null, ct);
            foreach (var (hk, hv) in headers) d.Headers[hk] = hv;
            foreach (var (mk, mv) in meta) d.Metadata[mk] = mv;
            await svc.UpdateHeadersAsync(b, k, d.Headers, d.Metadata, ct);
        });
    }

    private void SaveAcl()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries().Where(e => !e.IsDeleted).ToList();
        var acl = _details.Acl.GetAcl();
        if (sel.Count == 0)
        {
            Ui.Run(this, async () => { await s.PutBucketAclAsync(bucket, acl); Ui.Info(this, "Đã lưu quyền bucket."); }, "Không lưu được quyền");
            return;
        }
        if (sel.Count == 1 && !sel[0].IsFolder)
        {
            var key = sel[0].Key;
            Ui.Run(this, async () => { await s.PutObjectAclAsync(bucket, key, acl); AppLog.Write($"Đã lưu quyền {bucket}/{key}"); _detailsFor = null; LoadDetails(); }, "Không lưu được quyền");
            return;
        }
        EnqueueBulk("Cập nhật quyền", (svc, b, k, ct) => svc.PutObjectAclAsync(b, k, acl, null, ct));
    }

    private void SaveTags()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries().Where(e => !e.IsDeleted).ToList();
        var tags = _details.Tags.GetData();
        if (sel.Count == 1 && !sel[0].IsFolder)
        {
            var key = sel[0].Key;
            Ui.Run(this, async () => { await s.PutObjectTagsAsync(bucket, key, tags); AppLog.Write($"Đã lưu tag {bucket}/{key}"); }, "Không lưu được tag");
            return;
        }
        if (sel.Count > 0) EnqueueBulk("Cập nhật tag", (svc, b, k, ct) => svc.PutObjectTagsAsync(b, k, tags, ct));
    }
}
