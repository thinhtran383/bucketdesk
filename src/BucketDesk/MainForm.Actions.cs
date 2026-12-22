using Amazon.S3.Model;
using BucketDesk.Core;

namespace BucketDesk;

internal sealed partial class MainForm
{
    private (S3Service Svc, string Bucket, List<S3Entry> Entries)? _drag;
    private (S3Service Svc, string Bucket, List<S3Entry> Entries, bool Cut)? _clip;

    // ───────────────────────── Menu chuột phải ─────────────────────────

    private void BuildContextMenus()
    {
        _fileMenu.ImageScalingSize = new Size(Ui.IconSize, Ui.IconSize);
        _bucketMenu.ImageScalingSize = new Size(Ui.IconSize, Ui.IconSize);
        var storage = new ToolStripMenuItem("Đổi storage class") { Image = Ui.Icon("bucket"), ImageScaling = ToolStripItemImageScaling.None };
        var sse = new ToolStripMenuItem("Mã hoá phía server") { Image = Ui.Icon("lock"), ImageScaling = ToolStripItemImageScaling.None };
        foreach (var (text, val) in new[] { ("Không mã hoá", ""), ("SSE-S3 (AES256)", "AES256"), ("SSE-KMS (khoá mặc định)", "aws:kms"), ("SSE-KMS với key ID…", "kms-ask") })
            sse.DropDownItems.Add(Ui.Item(text, () => SetEncryption(val)));
        var acl = new ToolStripMenuItem("Quyền nhanh") { Image = Ui.Icon("user"), ImageScaling = ToolStripItemImageScaling.None };
        acl.DropDownItems.Add(Ui.Item("Công khai đọc (public-read)", () => SetCannedAcl("public-read")));
        acl.DropDownItems.Add(Ui.Item("Riêng tư (private)", () => SetCannedAcl("private")));
        acl.DropDownItems.Add(Ui.Item("Chủ bucket toàn quyền", () => SetCannedAcl("bucket-owner-full-control")));
        var copyMenu = new ToolStripMenuItem("Copy vào clipboard") { Image = Ui.Icon("copy"), ImageScaling = ToolStripItemImageScaling.None };
        copyMenu.DropDownItems.Add(Ui.Item("S3 URI (s3://…)", () => CopyNames(e => S3Service.S3Uri(_bucket!, e.Key))));
        copyMenu.DropDownItems.Add(Ui.Item("Key", () => CopyNames(e => e.Key)));
        copyMenu.DropDownItems.Add(Ui.Item("Tên", () => CopyNames(e => e.Name)));
        copyMenu.DropDownItems.Add(Ui.Item("URL công khai", CopyPublicUrls));

        _fileMenu.Items.AddRange(new ToolStripItem[]
        {
            Ui.Item("Mở", OpenSelected, icon: "open"),
            Ui.Item("Tải về…", () => DownloadSelected(true), icon: "download"),
            Ui.Item("Tải về thư mục lần trước", () => DownloadSelected(false)),
            Ui.Item("Sửa file văn bản…", EditTextFile, icon: "rename"),
            new ToolStripSeparator(),
            Ui.Item("Upload file…", UploadFiles, icon: "upload"),
            Ui.Item("Upload thư mục…", UploadFolder, icon: "folder-up"),
            UploadSpecialMenu(),
            Ui.Item("Thư mục mới…", NewFolder, icon: "folder-plus"),
            Ui.Item("File văn bản mới…", NewTextFile, icon: "file-plus"),
            new ToolStripSeparator(),
            Ui.Item("Copy", () => SetClipboard(false), icon: "copy"),
            Ui.Item("Cut", () => SetClipboard(true)),
            Ui.Item("Paste", Paste, icon: "paste"),
            Ui.Item("Đổi tên… (F2)", Rename, icon: "rename"),
            Ui.Item("Xoá (Delete)", DeleteSelected, icon: "delete"),
            new ToolStripSeparator(),
            Ui.Item("Tạo URL…", GenerateUrls, icon: "link"),
            copyMenu,
            storage, sse, acl,
            Ui.Item("Khôi phục từ Glacier / Deep Archive…", RestoreFromArchive),
            Ui.Item("Khôi phục file đã xoá", UndeleteSelected, icon: "history"),
            new ToolStripSeparator(),
            Ui.Item("Tính dung lượng thư mục", FolderStats, icon: "stats"),
            Ui.Item("Giữ lại theo danh sách key…", () => OpenKeepList(SelectedEntries().FirstOrDefault(e => e.IsFolder)?.Key), icon: "filter"),
            Ui.Item("Làm mới (F5)", () => RefreshList(), icon: "refresh"),
        });
        _fileMenu.Opening += (_, _) =>
        {
            storage.DropDownItems.Clear();
            foreach (var c in Ui.StorageClasses.Concat(CurrentAccount?.CustomStorageClasses ?? new()))
            {
                var cls = c;
                storage.DropDownItems.Add(Ui.Item(cls, () => ChangeStorageClass(cls)));
            }
        };
        _files.ContextMenuStrip = _fileMenu;

        _bucketMenu.Items.AddRange(new ToolStripItem[]
        {
            Ui.Item("Mở", () => { if (SelectedBucketName is { } b) Navigate(b, ""); }),
            Ui.Item("Cài đặt bucket…", OpenBucketSettings, icon: "gear"),
            Ui.Item("Thống kê dung lượng", BucketStats, icon: "stats"),
            Ui.Item("Copy tên bucket", () => { if (SelectedBucketName is { } b) Ui.CopyText(b); }, icon: "copy"),
            Ui.Item("Copy S3 URI", () => { if (SelectedBucketName is { } b) Ui.CopyText($"s3://{b}/"); }),
            new ToolStripSeparator(),
            Ui.Item("Tạo bucket…", CreateBucket, icon: "bucket-plus"),
            Ui.Item("Xoá bucket…", DeleteBucket, icon: "delete"),
            Ui.Item("Giữ lại theo danh sách key…", () => { if (SelectedBucketName is { } b) { if (b != _bucket) Navigate(b, ""); OpenKeepList(""); } }, icon: "filter"),
            Ui.Item("Thêm bucket ngoài…", AddExternalBucket),
            Ui.Item("Làm mới", LoadBuckets, icon: "refresh"),
        });
        _bucketList.ContextMenuStrip = _bucketMenu;
    }

    private bool HasLocation => _svc != null && _bucket != null;

    /// <summary>Kéo mục đã chọn: thả vào thư mục trong danh sách để di chuyển, hoặc thả ra Explorer / Desktop để tải về.</summary>
    private void StartDrag()
    {
        var sel = SelectedEntries().Where(e => !e.IsDeleted).ToList();
        if (sel.Count == 0 || _svc is not { } s || _bucket is not { } bucket) return;
        List<ExplorerDrag.VFile>? files = null;
        var old = Cursor;
        Cursor = Cursors.WaitCursor;
        try { files = Task.Run(() => ExplorerDrag.BuildAsync(s, bucket, sel, 20000)).GetAwaiter().GetResult(); }
        catch (Exception ex) { AppLog.Write("Không kéo ra ngoài được: " + TransferQueue.Describe(ex)); }
        finally { Cursor = old; }
        _drag = (s, bucket, sel);
        try
        {
            if (files != null)
                ExplorerDrag.Run(files, _keys, _settings.AutoDecodeOnDownload);
            else
            {
                // Quá nhiều file để kéo ra ngoài: chỉ cho kéo trong ứng dụng.
                var data = new DataObject();
                data.SetData("BucketDesk.Entries", "1");
                _files.DoDragDrop(data, DragDropEffects.Move | DragDropEffects.Copy);
            }
        }
        catch (Exception ex) { Ui.ShowError(this, ex, "Kéo thả lỗi"); }
        finally { _drag = null; }
    }

    private ToolStripMenuItem UploadSpecialMenu()
    {
        var m = new ToolStripMenuItem("Upload có nén / mã hoá") { Image = Ui.Icon("lock"), ImageScaling = ToolStripItemImageScaling.None };
        foreach (var (text, c, e) in new[] { ("nén", true, false), ("mã hoá", false, true), ("nén + mã hoá", true, true) })
        {
            m.DropDownItems.Add(Ui.Item($"File, {text}…", () => UploadFiles(c, e)));
            m.DropDownItems.Add(Ui.Item($"Thư mục, {text}…", () => UploadFolder(c, e)));
        }
        return m;
    }

    /// <summary>Đảm bảo đã có mật khẩu mã hoá; nếu chưa thì mở cửa sổ đặt mật khẩu.</summary>
    private bool EnsureKey()
    {
        if (_keys.Active != null) return true;
        Ui.Info(this, "Bạn chưa đặt mật khẩu mã hoá phía máy. Đặt mật khẩu ở cửa sổ tiếp theo.");
        OpenKeys();
        return _keys.Active != null;
    }

    private void OpenKeys()
    {
        using var f = new KeysForm(_keys);
        f.ShowDialog(this);
        if (!f.Changed) return;
        try { _keys.Save(AppPaths.Keys, new DpapiProtector()); }
        catch (Exception ex) { Ui.ShowError(this, ex, "Không lưu được mật khẩu"); }
    }

    // ───────────────────────── Upload ─────────────────────────

    private void UploadFiles() => UploadFiles(false, false);
    private void UploadFolder() => UploadFolder(false, false);

    private void UploadFiles(bool compress, bool encrypt)
    {
        if (!HasLocation) return;
        using var d = new OpenFileDialog { Multiselect = true, Title = $"Upload vào {_bucket}/{_prefix}" };
        if (d.ShowDialog(this) == DialogResult.OK) EnqueueUploads(d.FileNames, _bucket!, _prefix, compress, encrypt);
    }

    private void UploadFolder(bool compress, bool encrypt)
    {
        if (!HasLocation) return;
        using var d = new FolderBrowserDialog { Description = $"Upload thư mục vào {_bucket}/{_prefix}", UseDescriptionForTitle = true };
        if (d.ShowDialog(this) == DialogResult.OK) EnqueueUploads(new[] { d.SelectedPath }, _bucket!, _prefix, compress, encrypt);
    }

    private void EnqueueUploads(IEnumerable<string> paths, string bucket, string prefix, bool compress = false, bool encrypt = false)
    {
        if (_svc is not { } s) return;
        if (encrypt && !EnsureKey()) return;
        var list = paths.ToList();
        Ui.Run(this, async () =>
        {
            var items = await Task.Run(() => TransferPlanner.PlanUploads(s, _settings, list, bucket, prefix, null, $"Upload {DateTime.Now:HH:mm:ss}", compress, encrypt));
            if (items.OfType<UploadItem>().Any(u => u.Options.Encrypt) && !encrypt && !EnsureKey()) return;
            if (items.Count == 0) { Ui.Info(this, "Không có file nào để upload."); return; }
            _queue.Enqueue(items);
            AppLog.Write($"Đã thêm {items.Count} mục upload vào {bucket}/{prefix}");
            SelectQueueTab();
        }, "Không upload được");
    }

    private void FilesDragOver(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) { e.Effect = DragDropEffects.Copy; return; }
        if (e.Data?.GetDataPresent("BucketDesk.Entries") == true && _drag != null)
        {
            var target = FolderAt(e.X, e.Y);
            e.Effect = target != null && !_drag.Value.Entries.Contains(target)
                ? ((e.KeyState & 8) != 0 ? DragDropEffects.Copy : DragDropEffects.Move) : DragDropEffects.None;
            return;
        }
        e.Effect = DragDropEffects.None;
    }

    private S3Entry? FolderAt(int screenX, int screenY)
    {
        var pt = _files.PointToClient(new Point(screenX, screenY));
        var hit = _files.HitTest(pt);
        var idx = hit.Item?.Index ?? -1;
        return idx >= 0 && idx < _view.Count && _view[idx].IsFolder ? _view[idx] : null;
    }

    private void FilesDragDrop(object? sender, DragEventArgs e)
    {
        if (!HasLocation) return;
        if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths)
        {
            var target = FolderAt(e.X, e.Y);
            EnqueueUploads(paths, _bucket!, target?.Key ?? _prefix);
            return;
        }
        if (_drag is { } d && FolderAt(e.X, e.Y) is { } folder)
            EnqueueCopy(d.Svc, d.Bucket, d.Entries, _svc!, _bucket!, folder.Key, e.Effect == DragDropEffects.Move);
    }

    // ───────────────────────── Download / mở ─────────────────────────

    private void DownloadSelected(bool ask)
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries().Where(e => !e.IsDeleted).ToList();
        if (sel.Count == 0) { Ui.Info(this, "Chọn file hoặc thư mục cần tải."); return; }
        var folder = _settings.LastDownloadFolder;
        if (ask || string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            using var d = new FolderBrowserDialog { Description = "Tải về thư mục", UseDescriptionForTitle = true, SelectedPath = folder };
            if (d.ShowDialog(this) != DialogResult.OK) return;
            folder = _settings.LastDownloadFolder = d.SelectedPath;
            SaveSettings();
        }
        Ui.Run(this, async () =>
        {
            SetStatus("Đang chuẩn bị danh sách tải…");
            var items = await TransferPlanner.PlanDownloadsAsync(s, bucket, sel, folder, null, $"Download {DateTime.Now:HH:mm:ss}");
            _queue.Enqueue(items);
            SetStatus($"Đã thêm {items.Count} file vào hàng đợi tải về {folder}");
            SelectQueueTab();
        }, "Không tải được");
    }

    private void OpenSelected()
    {
        var sel = SelectedEntries();
        if (sel.Count != 1 || _svc is not { } s || _bucket is not { } bucket) return;
        var e = sel[0];
        if (e.IsFolder) { Navigate(bucket, e.Key); return; }
        if (e.IsDeleted) { Ui.Info(this, "File này đã bị xoá. Dùng \"Khôi phục file đã xoá\" hoặc thẻ Phiên bản."); return; }
        var dir = Path.Combine(Path.GetTempPath(), "BucketDesk", bucket);
        var local = Path.Combine(dir, KeyPath.ToLocalRelative(e.Key));
        var item = new DownloadItem(s, bucket, e.Key, local, e.Size) { Group = "open" };
        _queue.Enqueue(item);
        SetStatus($"Đang tải {e.Name} để mở…");
        Ui.Run(this, async () =>
        {
            while (!item.IsFinished && item.State != TransferState.Paused) await Task.Delay(150);
            if (item.State != TransferState.Completed) { Ui.Info(this, $"Không tải được: {item.Error}"); return; }
            SetStatus("");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(local) { UseShellExecute = true });
        });
    }

    // ───────────────────────── Tạo / sửa ─────────────────────────

    private void NewFolder()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var name = Ui.Prompt(this, "Thư mục mới", $"Tên thư mục trong {bucket}/{_prefix}:");
        if (string.IsNullOrWhiteSpace(name)) return;
        Ui.Run(this, async () => { await s.CreateFolderAsync(bucket, _prefix + name.Trim().Trim('/')); RefreshList(); });
    }

    private void NewTextFile()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var name = Ui.Prompt(this, "File văn bản mới", "Tên file:", "ghi-chu.txt");
        if (string.IsNullOrWhiteSpace(name)) return;
        var text = Ui.Prompt(this, name, "Nội dung:", "", multiline: true);
        if (text == null) return;
        Ui.Run(this, async () => { await s.PutTextAsync(bucket, _prefix + name.Trim(), text.Replace("\r\n", "\n")); RefreshList(); });
    }

    private void EditTextFile()
    {
        var sel = SelectedEntries();
        if (sel.Count != 1 || sel[0].IsFolder || _svc is not { } s || _bucket is not { } bucket) return;
        var e = sel[0];
        if (e.Size > 5 * 1024 * 1024) { Ui.Info(this, "File lớn hơn 5 MB, hãy tải về để sửa."); return; }
        Ui.Run(this, async () =>
        {
            var d = await s.GetObjectDetailsAsync(bucket, e.Key);
            var text = await s.ReadTextAsync(bucket, e.Key);
            var edited = Ui.Prompt(this, $"Sửa {e.Name}", "Nội dung (lưu sẽ ghi đè file, giữ header và metadata):", text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine), multiline: true);
            if (edited == null) return;
            var body = edited.Replace("\r\n", "\n");
            if (!text.Contains("\r\n") || body == text) { } else body = body.Replace("\n", "\r\n");
            var c = await s.ClientForAsync(bucket);
            var put = new PutObjectRequest { BucketName = bucket, Key = e.Key, ContentBody = body };
            S3Service.ApplyHeaders(put.Headers, put.Metadata, d);
            if (!string.IsNullOrEmpty(d.StorageClass) && d.StorageClass != "STANDARD") put.StorageClass = new Amazon.S3.S3StorageClass(d.StorageClass);
            await c.PutObjectAsync(put);
            AppLog.Write($"Đã lưu {bucket}/{e.Key}");
            RefreshList(true);
        }, "Không sửa được file");
    }

    private void Rename()
    {
        var sel = SelectedEntries();
        if (sel.Count != 1 || _svc is not { } s || _bucket is not { } bucket) return;
        var e = sel[0];
        var name = Ui.Prompt(this, "Đổi tên", "Tên mới:", e.Name);
        if (string.IsNullOrWhiteSpace(name) || name.Trim() == e.Name) return;
        var newKey = KeyPath.Parent(e.Key) + name.Trim().Trim('/') + (e.IsFolder ? "/" : "");
        if (e.IsFolder)
        {
            _queue.Enqueue(new ActionItem($"Đổi tên thư mục {e.Name} → {name}", $"{bucket}/{newKey}", (p, ct) => s.RenameAsync(bucket, e.Key, newKey, p, ct)));
            SelectQueueTab();
        }
        else Ui.Run(this, async () => { await s.RenameAsync(bucket, e.Key, newKey); RefreshList(); }, "Không đổi tên được");
    }

    private void DeleteSelected()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries().Where(e => !e.IsDeleted).ToList();
        if (sel.Count == 0) return;
        var folders = sel.Count(e => e.IsFolder);
        var msg = sel.Count == 1 ? $"Xoá \"{sel[0].Name}\"{(sel[0].IsFolder ? " và mọi thứ bên trong" : "")}?" : $"Xoá {sel.Count} mục ({folders} thư mục, gồm mọi thứ bên trong)?";
        if (_settings.ConfirmDelete && !Ui.Confirm(this, msg)) return;
        var files = sel.Where(e => !e.IsFolder).Select(e => new KeyVersion { Key = e.Key }).ToList();
        var dirs = sel.Where(e => e.IsFolder).Select(e => e.Key).ToList();
        _queue.Enqueue(new ActionItem($"Xoá {sel.Count} mục", $"{bucket}/{_prefix}", async (p, ct) =>
        {
            var n = 0;
            if (files.Count > 0) n += await s.DeleteKeysAsync(bucket, files, p, ct);
            foreach (var d in dirs) n += await s.DeletePrefixAsync(bucket, d, p, ct);
            p.Report($"Đã xoá {n} object");
        }));
        AppLog.Write($"Xoá {sel.Count} mục trong {bucket}/{_prefix}");
    }

    // ───────────────────────── Copy / cut / paste ─────────────────────────

    private void SetClipboard(bool cut)
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries().Where(e => !e.IsDeleted).ToList();
        if (sel.Count == 0) return;
        _clip = (s, bucket, sel, cut);
        SetStatus($"{(cut ? "Cắt" : "Copy")} {sel.Count} mục. Mở thư mục đích (kể cả bucket / tài khoản khác) rồi Ctrl+V.");
    }

    private void Paste()
    {
        if (!HasLocation) return;
        if (Clipboard.ContainsFileDropList())
        {
            EnqueueUploads(Clipboard.GetFileDropList().Cast<string>(), _bucket!, _prefix);
            return;
        }
        if (_clip is not { } c) return;
        EnqueueCopy(c.Svc, c.Bucket, c.Entries, _svc!, _bucket!, _prefix, c.Cut);
        if (c.Cut) _clip = null;
    }

    private void EnqueueCopy(S3Service src, string srcBucket, List<S3Entry> entries, S3Service dst, string dstBucket, string dstPrefix, bool move)
    {
        if (src.Account.Id == dst.Account.Id && srcBucket == dstBucket && entries.All(e => KeyPath.Parent(e.Key) == KeyPath.AsFolder(dstPrefix)))
        {
            Ui.Info(this, "Nguồn và đích trùng nhau.");
            return;
        }
        Ui.Run(this, async () =>
        {
            SetStatus("Đang lập danh sách copy…");
            var items = await TransferPlanner.PlanCopyAsync(src, srcBucket, entries, dst, dstBucket, dstPrefix, move, $"{(move ? "Move" : "Copy")} {DateTime.Now:HH:mm:ss}");
            _queue.Enqueue(items);
            SetStatus($"Đã thêm {items.Count} mục {(move ? "di chuyển" : "copy")} vào hàng đợi");
            SelectQueueTab();
        }, "Không copy được");
    }

    // ───────────────────────── URL / clipboard ─────────────────────────

    private void GenerateUrls()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var keys = SelectedEntries().Where(e => !e.IsFolder).Select(e => e.Key).ToList();
        if (keys.Count == 0) { Ui.Info(this, "Chọn ít nhất một file."); return; }
        using var f = new UrlForm(s, bucket, keys, _settings.DefaultUrlExpiryHours);
        f.ShowDialog(this);
    }

    private void CopyNames(Func<S3Entry, string> pick)
    {
        var sel = SelectedEntries();
        if (sel.Count > 0) Ui.CopyText(string.Join(Environment.NewLine, sel.Select(pick)));
    }

    private void CopyPublicUrls()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries();
        Ui.Run(this, async () =>
        {
            var urls = new List<string>();
            foreach (var e in sel) urls.Add(await s.PublicUrlAsync(bucket, e.Key));
            Ui.CopyText(string.Join(Environment.NewLine, urls));
            SetStatus($"Đã copy {urls.Count} URL");
        });
    }

    // ───────────────────────── Thao tác hàng loạt ─────────────────────────

    /// <summary>Chạy một thao tác cho mọi file trong lựa chọn (thư mục được duyệt đệ quy) dưới dạng một mục trong hàng đợi.</summary>
    private void EnqueueBulk(string title, Func<S3Service, string, string, CancellationToken, Task> perKey, bool includeDeleted = false)
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries().Where(e => includeDeleted || !e.IsDeleted).ToList();
        if (sel.Count == 0) return;
        _queue.Enqueue(new ActionItem(title, $"{bucket}/{_prefix} ({sel.Count} mục)", async (p, ct) =>
        {
            var keys = new List<string>();
            foreach (var e in sel)
            {
                if (!e.IsFolder) { keys.Add(e.Key); continue; }
                foreach (var o in await s.ListAllAsync(bucket, e.Key, true, ct)) if (!o.IsFolder) keys.Add(o.Key);
            }
            var done = 0; var errors = 0;
            foreach (var k in keys)
            {
                ct.ThrowIfCancellationRequested();
                try { await perKey(s, bucket, k, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors++;
                    AppLog.Write($"{title}: {k}: {TransferQueue.Describe(ex)}");
                }
                p.Report($"{++done}/{keys.Count}" + (errors > 0 ? $", {errors} lỗi" : ""));
            }
            if (errors > 0) throw new IOException($"{errors}/{keys.Count} file lỗi, xem Nhật ký.");
        }));
        SelectQueueTab();
    }

    private void ChangeStorageClass(string cls)
    {
        if (!Ui.Confirm(this, $"Đổi storage class của các mục đã chọn (kể cả trong thư mục con) sang {cls}?\nVới GLACIER / DEEP_ARCHIVE, file cần khôi phục trước khi tải.")) return;
        EnqueueBulk($"Storage class → {cls}", (s, b, k, ct) => s.ChangeStorageClassAsync(b, k, cls, ct));
    }

    private void SetEncryption(string algo)
    {
        string? kms = null;
        if (algo == "kms-ask")
        {
            kms = Ui.Prompt(this, "SSE-KMS", "KMS key ID hoặc ARN:");
            if (string.IsNullOrWhiteSpace(kms)) return;
            algo = "aws:kms";
        }
        if (algo == "")
        {
            Ui.Info(this, "S3 không cho bỏ mã hoá của object đã có; với bucket có mã hoá mặc định, object luôn được mã hoá. Chọn AES256 để dùng mã hoá cơ bản.");
            return;
        }
        EnqueueBulk($"Mã hoá {algo}", (s, b, k, ct) => s.SetEncryptionAsync(b, k, algo, kms, ct));
    }

    private void SetCannedAcl(string acl) =>
        EnqueueBulk($"Quyền → {acl}", (s, b, k, ct) => s.PutObjectCannedAclAsync(b, k, acl, ct));

    private void RestoreFromArchive()
    {
        var sel = SelectedEntries();
        if (sel.Count == 0) return;
        using var f = new RestoreForm(sel.Count);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        var days = f.Days; var tier = f.Tier;
        EnqueueBulk($"Khôi phục từ lưu trữ ({tier}, {days} ngày)", (s, b, k, ct) => s.RestoreFromArchiveAsync(b, k, days, tier, null, ct));
    }

    private void UndeleteSelected()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries().Where(e => e.IsDeleted).ToList();
        if (sel.Count == 0) { Ui.Info(this, "Bật Xem > Hiện file đã xoá, rồi chọn file (màu xám) cần khôi phục."); return; }
        Ui.Run(this, async () =>
        {
            var n = 0;
            foreach (var e in sel) if (await s.UndeleteAsync(bucket, e.Key)) n++;
            AppLog.Write($"Đã khôi phục {n} file");
            RefreshList();
        }, "Không khôi phục được");
    }

    private void FolderStats()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var sel = SelectedEntries().Where(e => e.IsFolder).ToList();
        var prefixes = sel.Count > 0 ? sel.Select(e => e.Key).ToList() : new List<string> { _prefix };
        SetStatus("Đang đếm…");
        Ui.Run(this, async () =>
        {
            var lines = new List<string>();
            foreach (var p in prefixes)
            {
                var st = await s.GetFolderStatsAsync(bucket, p);
                lines.Add($"{bucket}/{p}: {st.Files:N0} file, {Bytes.Format(st.Bytes)}");
            }
            SetStatus("");
            Ui.Info(this, string.Join(Environment.NewLine, lines), "Dung lượng");
        });
    }

    // ───────────────────────── Cửa sổ khác ─────────────────────────

    private void OpenSync()
    {
        if (_store.Accounts.Count == 0) { AddAccount(); return; }
        using var f = new SyncForm(_settings, _store.Accounts, CurrentAccount, _bucket, _prefix, ServiceFor, _queue, EnsureKey);
        f.ShowDialog(this);
        SaveSettings();
    }

    private void OpenKeepList(string? prefix)
    {
        if (_svc is not { } s || _bucket is not { } bucket) { Ui.Info(this, "Mở một bucket trước."); return; }
        using var f = new KeepListForm(s, bucket, prefix ?? _prefix, _queue);
        if (f.ShowDialog(this) == DialogResult.OK) SelectQueueTab();
    }

    private void OpenSettings()
    {
        using var f = new SettingsForm(_settings);
        f.ShowDialog(this);
        _queue.Context.Limiter.BytesPerSecond = _settings.BandwidthLimitKBps * 1024L;
        SaveSettings();
    }

    private void OpenUploadRules()
    {
        using var f = new UploadRulesForm(_settings, CurrentAccount?.CustomStorageClasses ?? new());
        f.ShowDialog(this);
        SaveSettings();
    }

    private void SelectQueueTab()
    {
        _bottom.SelectedIndex = 0;
        _queuePanel.Refresh(true);
    }
}
