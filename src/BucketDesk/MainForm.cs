using System.Runtime.InteropServices;
using BucketDesk.Core;

namespace BucketDesk;

internal sealed partial class MainForm : Form
{
    private readonly AccountStore _store = new(AppPaths.Accounts, new DpapiProtector());
    private readonly AppSettings _settings = AppSettings.Load(AppPaths.Settings);
    private readonly Keyring _keys = LoadKeys();

    private static Keyring LoadKeys()
    {
        try { return Keyring.Load(AppPaths.Keys, new DpapiProtector()); }
        catch (Exception ex) { AppLog.Write("Không đọc được keys.json: " + ex.Message); return new Keyring(); }
    }
    private readonly TransferQueue _queue;
    private readonly Dictionary<string, S3Service> _services = new();

    private S3Service? _svc;
    private string? _bucket;
    private string _prefix = "";
    private List<S3Entry> _entries = new();
    private List<S3Entry> _view = new();
    private List<BucketItem> _buckets = new();
    private CancellationTokenSource? _listCts;
    private bool _flat, _showDeleted, _searchMode;
    private string _searchText = "";
    private int _sortColumn;
    private bool _sortAsc = true;
    private readonly Stack<(string Bucket, string Prefix)> _back = new();

    // ── controls ──
    private readonly MenuStrip _menu = new();
    private readonly ToolStrip _tools = new() { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 3, 6, 3) };
    private readonly ToolStripComboBox _accountBox = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200, ToolTipText = "Tài khoản" };
    private readonly ToolStripTextBox _searchBox = new() { Width = 180, ToolTipText = "Tìm theo tên (đệ quy trong thư mục hiện tại). Hỗ trợ * và ?" };
    private readonly TextBox _bucketFilter = new() { Dock = DockStyle.Top, PlaceholderText = "Lọc bucket…" };
    private readonly ListView _bucketList = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, AllowDrop = true };
    private readonly TextBox _address = new() { Dock = DockStyle.Fill };
    private readonly TextBox _fileFilter = new() { Width = 160, PlaceholderText = "Lọc tên trong danh sách…" };
    private readonly ListView _files = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, VirtualMode = true, AllowDrop = true };
    private readonly TabControl _bottom = new() { Dock = DockStyle.Fill };
    private readonly StatusStrip _status = new();
    private readonly ToolStripStatusLabel _statusText = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _statusSel = new();
    private readonly SplitContainer _vsplit = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 6 };
    private readonly SplitContainer _hsplit = new() { Dock = DockStyle.Fill, SplitterWidth = 6 };
    private readonly System.Windows.Forms.Timer _detailsTimer = new() { Interval = 300 };
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 1200 };
    private readonly ContextMenuStrip _fileMenu = new();
    private readonly ContextMenuStrip _bucketMenu = new();
    private QueuePanel _queuePanel = null!;

    public MainForm()
    {
        Text = "BucketDesk";
        Size = new Size(1280, 820);
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        KeyPreview = true;
        Ui.IconSize = Math.Max(16, (int)Math.Round(16 * DeviceDpi / 96.0));
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        var ctx = new TransferContext { Settings = _settings, Log = AppLog.Write, Keyring = _keys };
        ctx.Limiter.BytesPerSecond = _settings.BandwidthLimitKBps * 1024L;
        _queue = new TransferQueue(ctx);
        _queue.ItemFinished += OnItemFinished;

        try { _store.Load(); }
        catch (Exception ex) { MessageBox.Show("Không đọc được danh sách tài khoản: " + ex.Message, "BucketDesk"); }

        BuildMenu();
        BuildToolbar();
        BuildLayout();
        BuildDetails();
        BuildContextMenus();
        WireEvents();

        _status.Items.AddRange(new ToolStripItem[] { _statusText, _statusSel });
        Controls.Add(_vsplit);
        Controls.Add(_status);
        Controls.Add(_tools);
        Controls.Add(_menu);
        MainMenuStrip = _menu;

        Shown += (_, _) =>
        {
            _vsplit.SplitterDistance = (int)(ClientSize.Height * 0.58);
            _hsplit.SplitterDistance = Math.Min(300, ClientSize.Width / 4);
            ReloadAccounts(_settings.LastAccountId);
            if (_store.Accounts.Count == 0)
            {
                SetStatus("Chưa có tài khoản. Bấm \"Thêm tài khoản\" để bắt đầu.");
                BeginInvoke(AddAccount);
            }
        };
        FormClosing += OnClosing;
    }

    // ───────────────────────── Bố cục ─────────────────────────

    private void BuildToolbar()
    {
        _tools.ImageScalingSize = new Size(Ui.IconSize, Ui.IconSize);
        ToolStripButton B(string text, string tip, Action a, string icon, bool iconOnly = false)
        {
            var b = new ToolStripButton(text)
            {
                ToolTipText = tip, Image = Ui.Icon(icon), ImageScaling = ToolStripItemImageScaling.None,
                DisplayStyle = iconOnly ? ToolStripItemDisplayStyle.Image : ToolStripItemDisplayStyle.ImageAndText,
                TextImageRelation = TextImageRelation.ImageBeforeText, Padding = new Padding(3, 2, 3, 2),
            };
            b.Click += (_, _) => a();
            return b;
        }
        _tools.Items.AddRange(new ToolStripItem[]
        {
            new ToolStripLabel("Tài khoản:") { Image = Ui.Icon("user"), ImageScaling = ToolStripItemImageScaling.None, DisplayStyle = ToolStripItemDisplayStyle.ImageAndText },
            _accountBox,
            B("Thêm tài khoản", "Thêm tài khoản", AddAccount, "user-plus", iconOnly: true),
            new ToolStripSeparator(),
            B("Quay lại", "Quay lại (Alt+←)", GoBack, "back", iconOnly: true),
            B("Lên", "Lên thư mục cha (Backspace)", GoUp, "up", iconOnly: true),
            B("Làm mới", "Làm mới (F5)", () => RefreshList(), "refresh", iconOnly: true),
            new ToolStripSeparator(),
            B("Upload file", "Upload file vào thư mục hiện tại", UploadFiles, "upload"),
            B("Upload thư mục", "Upload cả thư mục", UploadFolder, "folder-up"),
            B("Tải về", "Tải mục đã chọn về máy", () => DownloadSelected(true), "download"),
            B("Thư mục mới", "Tạo thư mục", NewFolder, "folder-plus"),
            B("Xoá", "Xoá mục đã chọn (Delete)", DeleteSelected, "delete"),
            B("URL", "Tạo URL cho file đã chọn", GenerateUrls, "link"),
            new ToolStripSeparator(),
            B("Đồng bộ", "Đồng bộ thư mục máy hoặc bucket ⇄ bucket", OpenSync, "sync"),
            new ToolStripSeparator(),
            new ToolStripLabel { Image = Ui.Icon("search"), ImageScaling = ToolStripItemImageScaling.None, DisplayStyle = ToolStripItemDisplayStyle.Image },
            _searchBox,
            B("Tìm", "Tìm đệ quy trong thư mục hiện tại (Ctrl+F)", Search, "search"),
        });
    }

    private void BuildMenu()
    {
        var acc = new ToolStripMenuItem("&Tài khoản");
        acc.DropDownItems.AddRange(new ToolStripItem[]
        {
            Ui.Item("Thêm tài khoản…", AddAccount, icon: "user-plus"),
            Ui.Item("Sửa tài khoản…", EditAccount, icon: "rename"),
            Ui.Item("Xoá tài khoản", DeleteAccount, icon: "delete"),
            Ui.Item("Nhập profile từ AWS CLI", ImportProfiles),
            new ToolStripSeparator(),
            Ui.Item("Thoát", Close),
        });
        var bucket = new ToolStripMenuItem("&Bucket");
        bucket.DropDownItems.AddRange(new ToolStripItem[]
        {
            Ui.Item("Tạo bucket…", CreateBucket, icon: "bucket-plus"),
            Ui.Item("Xoá bucket…", DeleteBucket, icon: "delete"),
            Ui.Item("Cài đặt bucket…", OpenBucketSettings, icon: "gear"),
            Ui.Item("Thêm bucket ngoài (được chia sẻ / công khai)…", AddExternalBucket),
            Ui.Item("Thống kê dung lượng", BucketStats, icon: "stats"),
            Ui.Item("Làm mới danh sách bucket", LoadBuckets, icon: "refresh"),
        });
        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.AddRange(new ToolStripItem[]
        {
            Ui.Item("Upload file…", UploadFiles, Keys.Control | Keys.U, "upload"),
            Ui.Item("Upload thư mục…", UploadFolder, icon: "folder-up"),
            UploadSpecialMenu(),
            Ui.Item("Tải về…", () => DownloadSelected(true), Keys.Control | Keys.D, "download"),
            Ui.Item("Mở", OpenSelected, icon: "open"),
            new ToolStripSeparator(),
            Ui.Item("Thư mục mới…", NewFolder, Keys.Control | Keys.N, "folder-plus"),
            Ui.Item("File văn bản mới…", NewTextFile, icon: "file-plus"),
            Ui.Item("Đổi tên…", Rename, icon: "rename"),
            Ui.Item("Xoá", DeleteSelected, icon: "delete"),
            new ToolStripSeparator(),
            Ui.Item("Copy", () => SetClipboard(false), Keys.Control | Keys.C, "copy"),
            Ui.Item("Cut", () => SetClipboard(true), Keys.Control | Keys.X),
            Ui.Item("Paste", Paste, Keys.Control | Keys.V, "paste"),
            new ToolStripSeparator(),
            Ui.Item("Tạo URL…", GenerateUrls, icon: "link"),
            Ui.Item("Chọn tất cả", SelectAll, Keys.Control | Keys.A),
        });
        var view = new ToolStripMenuItem("&Xem");
        var flat = new ToolStripMenuItem("Xem phẳng (mọi file trong thư mục con)") { CheckOnClick = true };
        flat.CheckedChanged += (_, _) => { _flat = flat.Checked; RefreshList(); };
        var deleted = new ToolStripMenuItem("Hiện file đã xoá (bucket có versioning)") { CheckOnClick = true };
        deleted.CheckedChanged += (_, _) => { _showDeleted = deleted.Checked; RefreshList(); };
        view.DropDownItems.AddRange(new ToolStripItem[] { flat, deleted, Ui.Item("Làm mới", () => RefreshList(), Keys.F5, "refresh") });
        var tools = new ToolStripMenuItem("&Công cụ");
        tools.DropDownItems.AddRange(new ToolStripItem[]
        {
            Ui.Item("Đồng bộ (thư mục máy hoặc bucket ⇄ bucket)…", OpenSync, icon: "sync"),
            Ui.Item("Quy tắc upload tự động (header, storage class, ACL, nén, mã hoá)…", OpenUploadRules),
            Ui.Item("Mật khẩu mã hoá phía máy…", () => OpenKeys(), icon: "lock"),
            Ui.Item("Giữ lại theo danh sách key (dọn bucket)…", () => OpenKeepList(null), icon: "filter"),
            Ui.Item("Cài đặt…", OpenSettings, icon: "gear"),
            new ToolStripSeparator(),
            Ui.Item("Mở thư mục dữ liệu", () => System.Diagnostics.Process.Start("explorer.exe", $"\"{AppPaths.Root}\"")),
        });
        var help = new ToolStripMenuItem("Trợ &giúp");
        help.DropDownItems.Add(Ui.Item("Dòng lệnh…", () => Ui.Info(this, CliRunner.Help, "Dòng lệnh")));
        help.DropDownItems.Add(Ui.Item("Giới thiệu", () => Ui.Info(this, $"BucketDesk {Application.ProductVersion}\nTrình quản lý S3 cá nhân.\nDữ liệu: {AppPaths.Root}")));
        _menu.Items.AddRange(new ToolStripItem[] { acc, bucket, file, view, tools, help });
    }

    private void BuildLayout()
    {
        _menu.ImageScalingSize = new Size(Ui.IconSize, Ui.IconSize);
        _bucketList.Columns.Add("Bucket", 170);
        _bucketList.Columns.Add("Region", 80);
        _bucketList.Columns.Add("Tạo lúc", 115);
        Ui.StyleList(_bucketList);
        Ui.StyleList(_files);
        _bucketList.Resize += (_, _) => FitBucketColumns();
        var filterBox = new Panel { Dock = DockStyle.Top, Height = _bucketFilter.PreferredHeight + 10, Padding = new Padding(5), BackColor = SystemColors.Window };
        _bucketFilter.Dock = DockStyle.Fill;
        filterBox.Controls.Add(_bucketFilter);
        var filterLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Ui.GridLine };
        _hsplit.Panel1.Controls.Add(Ui.Section("Bucket", "bucket", filterBox, filterLine, _bucketList));
        _hsplit.Panel1.Padding = new Padding(4, 4, 0, 0);
        _hsplit.Panel2.Padding = new Padding(0, 4, 4, 0);
        _vsplit.Panel2.Padding = new Padding(4, 0, 4, 2);

        foreach (var (h, w) in new[] { ("Tên", 380), ("Kích thước", 90), ("Loại", 120), ("Sửa lúc", 140), ("Storage class", 110), ("ETag", 250) })
            _files.Columns.Add(h, w);
        _files.Columns[1].TextAlign = HorizontalAlignment.Right;
        _files.SmallImageList = ShellIcons.Images;
        var addr = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 3, AutoSize = true, Padding = new Padding(4, 4, 4, 4), BackColor = SystemColors.Window };
        addr.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        addr.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        addr.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        addr.Controls.Add(new Label { Image = Ui.Icon("folder"), Size = new Size(Ui.IconSize + 6, Ui.IconSize + 6), Margin = new Padding(0, 2, 2, 0) });
        addr.Controls.Add(_address);
        addr.Controls.Add(_fileFilter);
        var addrLine = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = Ui.GridLine };
        _hsplit.Panel2.Controls.Add(Ui.Section("Nội dung", "folder", addr, addrLine, _files));

        _vsplit.Panel1.Controls.Add(_hsplit);
        _vsplit.Panel2.Controls.Add(_bottom);
    }

    private void WireEvents()
    {
        _accountBox.SelectedIndexChanged += (_, _) => { if (_accountBox.SelectedItem is Account a) SelectAccount(a); };
        _bucketFilter.TextChanged += (_, _) => FillBucketList();
        _bucketList.SelectedIndexChanged += (_, _) =>
        {
            if (_bucketList.SelectedItems.Count == 1 && _bucketList.SelectedItems[0].Tag is BucketItem b && b.Name != _bucket)
                Navigate(b.Name, "");
        };
        _bucketList.MouseClick += (_, e) =>
        {
            if (_bucketList.GetItemAt(e.X, e.Y)?.Tag is BucketItem b && b.Name == _bucket && (_prefix.Length > 0 || _searchMode))
                Navigate(b.Name, "");
        };
        _bucketList.DragEnter += (_, e) => e.Effect = e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        _bucketList.DragDrop += (_, e) =>
        {
            var pt = _bucketList.PointToClient(new Point(e.X, e.Y));
            if (_bucketList.GetItemAt(pt.X, pt.Y)?.Tag is BucketItem b && e.Data?.GetData(DataFormats.FileDrop) is string[] paths)
                EnqueueUploads(paths, b.Name, "");
        };
        _address.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            var (b, p) = KeyPath.SplitUri(_address.Text);
            if (!string.IsNullOrEmpty(b)) Navigate(b, p.Length == 0 || p.EndsWith('/') ? p : p + "/");
        };
        _fileFilter.TextChanged += (_, _) => ApplyView();
        _searchBox.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; Search(); } };

        _files.RetrieveVirtualItem += (_, e) => e.Item = MakeFileItem(e.ItemIndex);
        _files.ColumnClick += (_, e) =>
        {
            if (_sortColumn == e.Column) _sortAsc = !_sortAsc; else { _sortColumn = e.Column; _sortAsc = true; }
            ApplyView();
        };
        _files.DoubleClick += (_, _) => OpenSelected();
        _files.SelectedIndexChanged += (_, _) => SelectionChanged();
        _files.VirtualItemsSelectionRangeChanged += (_, _) => SelectionChanged();
        _files.DragEnter += FilesDragOver;
        _files.DragOver += FilesDragOver;
        _files.DragDrop += FilesDragDrop;
        _files.ItemDrag += (_, _) => StartDrag();

        _detailsTimer.Tick += (_, _) => { _detailsTimer.Stop(); LoadDetails(); };
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); RefreshList(keepSelection: true); };
        _bottom.SelectedIndexChanged += (_, _) => { _detailsFor = null; LoadDetails(); };
        AppLog.Line += line => { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => AppendLog(line)); };
        _queuePanel.SettingsChanged += SaveSettings;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_files.Focused)
        {
            switch (keyData)
            {
                case Keys.Enter: OpenSelected(); return true;
                case Keys.Back: GoUp(); return true;
                case Keys.Delete: DeleteSelected(); return true;
                case Keys.F2: Rename(); return true;
                case Keys.Shift | Keys.Delete: DeleteSelected(); return true;
            }
        }
        switch (keyData)
        {
            case Keys.Alt | Keys.Left: GoBack(); return true;
            case Keys.Control | Keys.F: _searchBox.Focus(); return true;
            case Keys.Control | Keys.L: _address.Focus(); _address.SelectAll(); return true;
        }
        if (!_files.Focused && keyData is (Keys.Control | Keys.C) or (Keys.Control | Keys.X) or (Keys.Control | Keys.V) or (Keys.Control | Keys.A))
            return false; // để ô chữ tự xử lý copy/paste
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ───────────────────────── Tài khoản ─────────────────────────

    private void ReloadAccounts(string? selectId)
    {
        _accountBox.Items.Clear();
        foreach (var a in _store.Accounts) _accountBox.Items.Add(a);
        var sel = _store.Accounts.FirstOrDefault(a => a.Id == selectId) ?? _store.Accounts.FirstOrDefault();
        if (sel != null) _accountBox.SelectedItem = sel;
        else { _svc = null; _buckets.Clear(); FillBucketList(); ClearFiles(); }
    }

    private S3Service ServiceFor(Account a)
    {
        if (!_services.TryGetValue(a.Id, out var s))
            _services[a.Id] = s = new S3Service(a);
        return s;
    }

    private void DropService(Account a)
    {
        if (_services.Remove(a.Id, out var s) && _queue.ActiveCount == 0) s.Dispose();
    }

    private void SelectAccount(Account a)
    {
        try { _svc = ServiceFor(a); }
        catch (Exception ex) { Ui.ShowError(this, ex, "Không dùng được tài khoản"); _svc = null; return; }
        _settings.LastAccountId = a.Id;
        Text = $"BucketDesk - {a.Name}";
        _bucket = null; _prefix = ""; _back.Clear();
        ClearFiles();
        LoadBuckets();
    }

    private Account? CurrentAccount => _accountBox.SelectedItem as Account;

    private void AddAccount()
    {
        using var f = new AccountForm(null);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        _store.Accounts.Add(f.Account);
        SaveAccounts();
        ReloadAccounts(f.Account.Id);
    }

    private void EditAccount()
    {
        if (CurrentAccount is not { } a) return;
        using var f = new AccountForm(a);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        var i = _store.Accounts.IndexOf(a);
        _store.Accounts[i] = f.Account;
        f.Account.Id = a.Id;
        DropService(a);
        SaveAccounts();
        ReloadAccounts(a.Id);
    }

    private void DeleteAccount()
    {
        if (CurrentAccount is not { } a || !Ui.Confirm(this, $"Xoá tài khoản \"{a.Name}\" khỏi BucketDesk? (Không xoá gì trên S3.)")) return;
        _store.Accounts.Remove(a);
        DropService(a);
        SaveAccounts();
        ReloadAccounts(null);
    }

    private void ImportProfiles()
    {
        var names = AwsProfiles.ListProfileNames();
        var added = 0;
        foreach (var n in names.Where(n => _store.Accounts.All(a => !(a.Kind == AccountKind.AwsProfile && a.ProfileName == n))))
        {
            _store.Accounts.Add(new Account { Name = "AWS: " + n, Kind = AccountKind.AwsProfile, ProfileName = n, Provider = "Amazon S3", Region = "us-east-1" });
            added++;
        }
        SaveAccounts();
        ReloadAccounts(CurrentAccount?.Id);
        Ui.Info(this, names.Count == 0 ? "Không thấy ~/.aws/credentials hoặc ~/.aws/config." : $"Đã thêm {added} profile.");
    }

    private void SaveAccounts()
    {
        try { _store.Save(); } catch (Exception ex) { Ui.ShowError(this, ex, "Không lưu được tài khoản"); }
    }

    private void SaveSettings()
    {
        try { _settings.Save(AppPaths.Settings); } catch (Exception ex) { AppLog.Write("Không lưu được cài đặt: " + ex.Message); }
    }

    // ───────────────────────── Bucket ─────────────────────────

    private void LoadBuckets()
    {
        var svc = _svc;
        if (svc == null) return;
        SetStatus("Đang tải danh sách bucket…");
        Ui.Run(this, async () =>
        {
            try
            {
                var list = await svc.ListBucketsAsync();
                if (svc != _svc) return;
                _buckets = list.OrderBy(b => b.Name).ToList();
                FillBucketList();
                SetStatus($"{_buckets.Count} bucket");
                if (_buckets.Count == 1) Navigate(_buckets[0].Name, "");
            }
            catch
            {
                _buckets = svc.Account.ExternalBuckets.Select(n => new BucketItem { Name = n, External = true }).ToList();
                FillBucketList();
                SetStatus("Không liệt kê được bucket");
                throw;
            }
        }, "Không liệt kê được bucket");
    }

    private void FillBucketList()
    {
        var filter = _bucketFilter.Text.Trim();
        _bucketList.BeginUpdate();
        _bucketList.Items.Clear();
        foreach (var b in _buckets.Where(b => filter.Length == 0 || b.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
        {
            var it = new ListViewItem(new[] { b.Name, b.Region, b.Created?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? (b.External ? "(ngoài)" : "") }) { Tag = b };
            if (b.External) it.ForeColor = Color.SteelBlue;
            if (_bucketList.Items.Count % 2 == 1) it.BackColor = Ui.AltRow;
            if (b.Name == _bucket) it.Selected = true;
            _bucketList.Items.Add(it);
        }
        _bucketList.EndUpdate();
    }

    private void FitBucketColumns()
    {
        if (_bucketList.Columns.Count < 3) return;
        var w = _bucketList.ClientSize.Width - _bucketList.Columns[1].Width - _bucketList.Columns[2].Width - 2;
        _bucketList.Columns[0].Width = Math.Max(90, w);
    }

    private string? SelectedBucketName => (_bucketList.SelectedItems.Count == 1 ? _bucketList.SelectedItems[0].Tag as BucketItem : null)?.Name ?? _bucket;

    private void CreateBucket()
    {
        if (_svc is not { } s) return;
        using var f = new CreateBucketForm(s);
        if (f.ShowDialog(this) != DialogResult.OK) return;
        Ui.Run(this, async () =>
        {
            await s.CreateBucketAsync(f.BucketName, f.BucketRegion, f.ObjectLock);
            if (f.Versioning && !f.ObjectLock) await BucketConfig.PutVersioningAsync(s, f.BucketName, true);
            AppLog.Write($"Đã tạo bucket {f.BucketName}");
            LoadBuckets();
        }, "Không tạo được bucket");
    }

    private void DeleteBucket()
    {
        if (_svc is not { } s || SelectedBucketName is not { } name) return;
        var ext = _buckets.FirstOrDefault(b => b.Name == name)?.External == true;
        if (ext) { RemoveExternalBucket(name); return; }
        Ui.Run(this, async () =>
        {
            var empty = !(await s.ListAllAsync(name, "", false)).Any();
            if (!empty)
            {
                var typed = Ui.Prompt(this, "Xoá bucket không rỗng",
                    $"Bucket \"{name}\" còn dữ liệu. Toàn bộ object và mọi phiên bản sẽ bị xoá vĩnh viễn.\nGõ lại tên bucket để xác nhận:");
                if (typed?.Trim() != name) return;
                _queue.Enqueue(new ActionItem($"Xoá bucket {name}", name, async (p, ct) =>
                {
                    await s.DeleteBucketAsync(name, true, p, ct);
                    BeginInvoke(LoadBuckets);
                }));
                SelectQueueTab();
                return;
            }
            if (!Ui.Confirm(this, $"Xoá bucket rỗng \"{name}\"?")) return;
            await s.DeleteBucketAsync(name, false);
            AppLog.Write($"Đã xoá bucket {name}");
            if (_bucket == name) { _bucket = null; ClearFiles(); }
            LoadBuckets();
        }, "Không xoá được bucket");
    }

    private void OpenBucketSettings()
    {
        if (_svc is not { } s || SelectedBucketName is not { } name) return;
        using var f = new BucketSettingsForm(s, name, _buckets.Select(b => b.Name).ToList());
        f.ShowDialog(this);
    }

    private void AddExternalBucket()
    {
        if (CurrentAccount is not { } a) return;
        var name = Ui.Prompt(this, "Bucket ngoài", "Tên bucket được chia sẻ cho bạn hoặc bucket công khai:");
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim().Replace("s3://", "").Trim('/');
        if (!a.ExternalBuckets.Contains(name)) a.ExternalBuckets.Add(name);
        SaveAccounts();
        LoadBuckets();
    }

    private void RemoveExternalBucket(string name)
    {
        if (CurrentAccount is not { } a || !Ui.Confirm(this, $"Bỏ bucket ngoài \"{name}\" khỏi danh sách? (Không xoá gì trên S3.)")) return;
        a.ExternalBuckets.Remove(name);
        SaveAccounts();
        LoadBuckets();
    }

    private void BucketStats()
    {
        if (_svc is not { } s || SelectedBucketName is not { } name) return;
        SetStatus($"Đang đếm {name}…");
        Ui.Run(this, async () =>
        {
            var st = await s.GetFolderStatsAsync(name, "");
            SetStatus("");
            Ui.Info(this, $"Bucket {name}\n{st.Files:N0} file, {st.Folders:N0} thư mục rỗng/marker\nTổng {Bytes.Format(st.Bytes)} ({st.Bytes:N0} byte)");
        });
    }

    // ───────────────────────── Duyệt file ─────────────────────────

    private void Navigate(string bucket, string prefix, bool pushHistory = true)
    {
        if (pushHistory && _bucket != null && (_bucket != bucket || _prefix != prefix)) _back.Push((_bucket, _prefix));
        _bucket = bucket;
        _prefix = KeyPath.AsFolder(prefix);
        _searchMode = false;
        _fileFilter.Text = "";
        foreach (ListViewItem it in _bucketList.Items) it.Selected = (it.Tag as BucketItem)?.Name == bucket;
        RefreshList();
    }

    private void GoUp()
    {
        if (_bucket == null) return;
        if (_searchMode) { Navigate(_bucket, _prefix, false); return; }
        if (_prefix.Length == 0) return;
        Navigate(_bucket, KeyPath.Parent(_prefix));
    }

    private void GoBack()
    {
        if (_back.Count == 0) return;
        var (b, p) = _back.Pop();
        Navigate(b, p, false);
    }

    private void ClearFiles()
    {
        _listCts?.Cancel();
        _entries = new(); _view = new();
        _files.VirtualListSize = 0;
        _files.Invalidate();
        _address.Text = "";
        _details.Clear();
    }

    private void RefreshList(bool keepSelection = false)
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        if (_searchMode) { Search(); return; }
        _listCts?.Cancel();
        var cts = _listCts = new CancellationTokenSource();
        var keep = keepSelection ? SelectedEntries().Select(e => e.Key).ToHashSet() : new HashSet<string>();
        var prefix = _prefix;
        _address.Text = $"{bucket}/{prefix}";
        _detailsFor = null;
        _detailsTimer.Stop(); _detailsTimer.Start();
        var list = new List<S3Entry>();
        _entries = list;
        ApplyView();
        SetStatus("Đang tải…");
        Ui.Run(this, async () =>
        {
            var last = Environment.TickCount64;
            await foreach (var page in s.ListAsync(bucket, prefix, _flat, cts.Token))
            {
                list.AddRange(page);
                if (Environment.TickCount64 - last > 400) { ApplyView(); SetStatus($"Đang tải… {list.Count:N0} mục"); last = Environment.TickCount64; }
            }
            if (_showDeleted)
            {
                try { list.AddRange(await s.ListDeletedAsync(bucket, prefix, cts.Token)); } catch (Exception ex) { AppLog.Write("Không đọc được file đã xoá: " + ex.Message); }
            }
            if (cts.IsCancellationRequested) return;
            ApplyView();
            if (keep.Count > 0) RestoreSelection(keep);
            var files = list.Count(e => !e.IsFolder && !e.IsDeleted);
            SetStatus($"{list.Count(e => e.IsFolder):N0} thư mục, {files:N0} file, {Bytes.Format(list.Where(e => !e.IsDeleted).Sum(e => e.Size))}");
        }, "Không liệt kê được");
    }

    private void Search()
    {
        if (_svc is not { } s || _bucket is not { } bucket) return;
        var text = _searchBox.Text.Trim();
        if (text.Length == 0) { if (_searchMode) Navigate(bucket, _prefix, false); return; }
        _listCts?.Cancel();
        var cts = _listCts = new CancellationTokenSource();
        _searchMode = true; _searchText = text;
        var list = new List<S3Entry>();
        _entries = list;
        ApplyView();
        _address.Text = $"{bucket}/{_prefix}  🔍 {text}";
        SetStatus($"Đang tìm \"{text}\"…");
        Ui.Run(this, async () =>
        {
            var last = Environment.TickCount64;
            await foreach (var e in s.SearchAsync(bucket, _prefix, text, ct: cts.Token))
            {
                list.Add(e);
                if (Environment.TickCount64 - last > 400) { ApplyView(); last = Environment.TickCount64; SetStatus($"Đang tìm… thấy {list.Count:N0}"); }
            }
            ApplyView();
            SetStatus($"Tìm thấy {list.Count:N0} file khớp \"{text}\" trong {bucket}/{_prefix} (Backspace để quay lại)");
        }, "Tìm kiếm lỗi");
    }

    private void ApplyView()
    {
        IEnumerable<S3Entry> q = _entries;
        var f = _fileFilter.Text.Trim();
        if (f.Length > 0)
        {
            var wf = new WildcardFilter(f.Contains('*') || f.Contains('?') ? f : "*" + f + "*");
            q = q.Where(e => wf.IsMatch(e.Name));
        }
        Func<S3Entry, IComparable> key = _sortColumn switch
        {
            1 => e => e.Size,
            2 => e => Path.GetExtension(e.Name).ToLowerInvariant(),
            3 => e => e.LastModified ?? DateTime.MinValue,
            4 => e => e.StorageClass,
            5 => e => e.ETag,
            _ => e => DisplayName(e).ToLowerInvariant(),
        };
        var ordered = q.OrderBy(e => e.IsFolder ? 0 : 1);
        ordered = _sortAsc ? ordered.ThenBy(key) : ordered.ThenByDescending(key);
        _view = ordered.ToList();
        _files.VirtualListSize = _view.Count;
        _files.Invalidate();
    }

    private string DisplayName(S3Entry e)
    {
        if (_searchMode || _flat) return e.Key.StartsWith(_prefix) ? e.Key[_prefix.Length..] : e.Key;
        return e.Name;
    }

    private ListViewItem MakeFileItem(int i)
    {
        if (i >= _view.Count) return new ListViewItem(new string[6]);
        var e = _view[i];
        var name = DisplayName(e) + (e.IsDeleted ? "  (đã xoá)" : "");
        var it = new ListViewItem(new[]
        {
            name, e.IsFolder ? "" : Bytes.Format(e.Size), ShellIcons.TypeName(e.Name, e.IsFolder),
            e.LastModified?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "", e.IsFolder ? "" : e.StorageClass, e.ETag,
        }) { ImageIndex = ShellIcons.IndexFor(e.Name, e.IsFolder) };
        if (i % 2 == 1) it.BackColor = Ui.AltRow;
        if (e.IsDeleted) it.ForeColor = SystemColors.GrayText;
        else if (e.StorageClass is "GLACIER" or "DEEP_ARCHIVE") it.ForeColor = Color.SteelBlue;
        return it;
    }

    private List<S3Entry> SelectedEntries() =>
        _files.SelectedIndices.Cast<int>().Where(i => i < _view.Count).Select(i => _view[i]).ToList();

    private void RestoreSelection(HashSet<string> keys)
    {
        _files.SelectedIndices.Clear();
        for (var i = 0; i < _view.Count; i++) if (keys.Contains(_view[i].Key)) _files.SelectedIndices.Add(i);
    }

    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref LVITEM lParam);
    [StructLayout(LayoutKind.Sequential)]
    private struct LVITEM { public uint mask; public int iItem; public int iSubItem; public uint state; public uint stateMask; public IntPtr pszText; public int cchTextMax; public int iImage; public IntPtr lParam; }

    private void SelectAll()
    {
        if (!_files.Focused && !_files.ContainsFocus) return;
        var it = new LVITEM { stateMask = 2, state = 2 }; // LVIS_SELECTED
        SendMessage(_files.Handle, 0x102B /* LVM_SETITEMSTATE */, new IntPtr(-1), ref it);
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        var sel = SelectedEntries();
        _statusSel.Text = sel.Count == 0 ? "" : $"Đã chọn {sel.Count:N0}, {Bytes.Format(sel.Sum(e => e.Size))}";
        _detailsTimer.Stop(); _detailsTimer.Start();
    }

    private void SetStatus(string text) => _statusText.Text = text;

    private void OnItemFinished(TransferItem item)
    {
        if (!IsHandleCreated || IsDisposed) return;
        var dest = item switch { UploadItem u => (u.Bucket, u.Key), CopyItem c => (c.DestBucket, c.DestKey), ActionItem => (_bucket ?? "", _prefix), _ => ("", "") };
        if (dest.Item1 == _bucket && dest.Item2.StartsWith(_prefix))
            BeginInvoke(() => { _refreshTimer.Stop(); _refreshTimer.Start(); });
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        var active = _queue.Snapshot().Count(i => i.State is TransferState.Running or TransferState.Queued);
        if (active > 0 && !Ui.Confirm(this, $"Còn {active} mục đang chạy hoặc chờ. Thoát và tạm dừng chúng?\n(File lớn sẽ tự tiếp tục khi bạn upload / tải lại cùng file.)"))
        {
            e.Cancel = true;
            return;
        }
        _queue.PauseAll();
        SaveSettings();
    }
}
