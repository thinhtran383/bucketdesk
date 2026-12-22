using System.Runtime.InteropServices;
using BucketDesk.Core;

namespace BucketDesk;

internal static class Ui
{
    public static void ShowError(IWin32Window? owner, Exception ex, string title = "Lỗi")
    {
        var msg = ex is Amazon.S3.AmazonS3Exception ? TransferQueue.Describe(ex) : ex.Message;
        AppLog.Write($"{title}: {msg}");
        MessageBox.Show(owner, msg, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    public static bool Confirm(IWin32Window? owner, string text, string title = "Xác nhận") =>
        MessageBox.Show(owner, text, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    public static void Info(IWin32Window? owner, string text, string title = "BucketDesk") =>
        MessageBox.Show(owner, text, title, MessageBoxButtons.OK, MessageBoxIcon.Information);

    /// <summary>Chạy việc async từ sự kiện UI, báo lỗi bằng hộp thoại, đổi con trỏ chờ.</summary>
    public static async void Run(Control owner, Func<Task> work, string? errorTitle = null)
    {
        var form = owner.FindForm();
        var old = form?.Cursor ?? Cursors.Default;
        try
        {
            if (form != null) form.Cursor = Cursors.AppStarting;
            await work();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(form, ex, errorTitle ?? "Lỗi"); }
        finally { if (form != null && !form.IsDisposed) form.Cursor = old; }
    }

    public static string? Prompt(IWin32Window? owner, string title, string label, string value = "", bool multiline = false, bool password = false)
    {
        using var f = new Form
        {
            Text = title, StartPosition = FormStartPosition.CenterParent, FormBorderStyle = multiline ? FormBorderStyle.Sizable : FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, AutoScaleMode = AutoScaleMode.Dpi,
            ClientSize = multiline ? new Size(900, 620) : new Size(520, 130),
        };
        var lbl = new Label { Text = label, AutoSize = true, Location = new Point(12, 12), MaximumSize = new Size(f.ClientSize.Width - 24, 0) };
        var tb = new TextBox { Text = value, Location = new Point(12, 36), Width = f.ClientSize.Width - 24, Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top };
        if (password) tb.UseSystemPasswordChar = true;
        if (multiline)
        {
            tb.Multiline = true; tb.ScrollBars = ScrollBars.Both; tb.AcceptsReturn = true; tb.AcceptsTab = true; tb.WordWrap = false;
            tb.Height = f.ClientSize.Height - 36 - 54; tb.Anchor |= AnchorStyles.Bottom; tb.Font = new Font("Consolas", 10);
        }
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Anchor = AnchorStyles.Right | AnchorStyles.Bottom, Size = new Size(90, 30) };
        var cancel = new Button { Text = "Huỷ", DialogResult = DialogResult.Cancel, Anchor = AnchorStyles.Right | AnchorStyles.Bottom, Size = new Size(90, 30) };
        ok.Location = new Point(f.ClientSize.Width - 200, f.ClientSize.Height - 42);
        cancel.Location = new Point(f.ClientSize.Width - 102, f.ClientSize.Height - 42);
        f.Controls.AddRange(new Control[] { lbl, tb, ok, cancel });
        f.AcceptButton = multiline ? null : ok; f.CancelButton = cancel;
        f.Shown += (_, _) => { tb.Focus(); if (!multiline) tb.SelectAll(); };
        return f.ShowDialog(owner) == DialogResult.OK ? tb.Text : null;
    }

    public static void CopyText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        for (var i = 0; i < 5; i++)
        {
            try { Clipboard.SetText(text); return; }
            catch (ExternalException) { Thread.Sleep(60); }
        }
    }

    /// <summary>Kích thước icon theo DPI màn hình (16 px ở 100%).</summary>
    public static int IconSize { get; set; } = 16;

    public static Image Icon(string name) => LineIcons.Get(name, IconSize);

    public static readonly Color BorderColor = Color.FromArgb(172, 178, 186);
    public static readonly Color HeaderBack = Color.FromArgb(232, 236, 241);
    public static readonly Color AltRow = Color.FromArgb(244, 246, 249);
    public static readonly Color GridLine = Color.FromArgb(222, 226, 231);

    /// <summary>Khung có viền và dòng tiêu đề, để tách rõ từng vùng.</summary>
    public static Panel Section(string title, string icon, params Control[] content)
    {
        var outer = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1), BackColor = BorderColor };
        var inner = new Panel { Dock = DockStyle.Fill, BackColor = SystemColors.Window };
        var header = new Label
        {
            Text = "      " + title, Dock = DockStyle.Top, Height = (int)(IconSize * 1.6), TextAlign = ContentAlignment.MiddleLeft,
            BackColor = HeaderBack, Font = new Font(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont, FontStyle.Bold),
            Image = Icon(icon), ImageAlign = ContentAlignment.MiddleLeft, Padding = new Padding(6, 0, 0, 0),
        };
        var line = new Panel { Dock = DockStyle.Top, Height = 1, BackColor = BorderColor };
        foreach (var c in content.Reverse()) inner.Controls.Add(c);
        inner.Controls.Add(line);
        inner.Controls.Add(header);
        outer.Controls.Add(inner);
        return outer;
    }

    /// <summary>Kiểu chung cho bảng ListView: kẻ dòng, không viền 3D (khung bên ngoài đã có viền).</summary>
    public static void StyleList(ListView lv)
    {
        lv.GridLines = true;
        lv.BorderStyle = BorderStyle.None;
    }

    public static ToolStripMenuItem Item(string text, Action onClick, Keys keys = Keys.None, string? icon = null)
    {
        var mi = new ToolStripMenuItem(text) { ShortcutKeys = keys };
        if (icon != null) { mi.Image = Icon(icon); mi.ImageScaling = ToolStripItemImageScaling.None; }
        mi.Click += (_, _) => onClick();
        return mi;
    }

    public static Button Btn(string text, EventHandler onClick, int width = 110, string? icon = null)
    {
        var b = new Button { Text = text, AutoSize = true, MinimumSize = new Size(width, 30), Margin = new Padding(3) };
        if (icon != null)
        {
            b.Image = Icon(icon);
            b.TextImageRelation = TextImageRelation.ImageBeforeText;
            b.ImageAlign = ContentAlignment.MiddleLeft;
            b.Padding = new Padding(4, 0, 4, 0);
        }
        b.Click += onClick;
        return b;
    }

    public static FlowLayoutPanel Bar(params Control[] controls)
    {
        var p = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = true, Padding = new Padding(2) };
        p.Controls.AddRange(controls);
        return p;
    }

    public static readonly string[] StorageClasses =
    {
        "STANDARD", "INTELLIGENT_TIERING", "STANDARD_IA", "ONEZONE_IA", "GLACIER_IR", "GLACIER", "DEEP_ARCHIVE", "REDUCED_REDUNDANCY",
    };

    public static readonly string[] CannedAcls =
    {
        "", "private", "public-read", "public-read-write", "authenticated-read", "bucket-owner-read", "bucket-owner-full-control",
    };

    public static readonly string[] AwsRegions =
    {
        "us-east-1", "us-east-2", "us-west-1", "us-west-2", "ap-southeast-1", "ap-southeast-2", "ap-southeast-3", "ap-southeast-5", "ap-southeast-7",
        "ap-northeast-1", "ap-northeast-2", "ap-northeast-3", "ap-south-1", "ap-south-2", "ap-east-1", "ca-central-1", "eu-central-1", "eu-central-2",
        "eu-west-1", "eu-west-2", "eu-west-3", "eu-north-1", "eu-south-1", "eu-south-2", "me-south-1", "me-central-1", "sa-east-1", "af-south-1",
        "il-central-1", "mx-central-1",
    };
}

/// <summary>Bảng 2 cột Tên / Giá trị.</summary>
internal sealed class KeyValueGrid : DataGridView
{
    public KeyValueGrid(string keyHeader = "Tên", string valueHeader = "Giá trị")
    {
        Dock = DockStyle.Fill;
        AllowUserToAddRows = true;
        AllowUserToDeleteRows = true;
        RowHeadersWidth = 28;
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        BackgroundColor = SystemColors.Window;
        BorderStyle = BorderStyle.FixedSingle;
        GridColor = Ui.GridLine;
        AlternatingRowsDefaultCellStyle.BackColor = Ui.AltRow;
        EnableHeadersVisualStyles = false;
        ColumnHeadersDefaultCellStyle.BackColor = Ui.HeaderBack;
        ColumnHeadersDefaultCellStyle.Font = new Font(SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont, FontStyle.Bold);
        ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        Columns.Add("k", keyHeader);
        Columns.Add("v", valueHeader);
        Columns[0].FillWeight = 35;
        Columns[1].FillWeight = 65;
    }

    public void SetData(IEnumerable<KeyValuePair<string, string>> data)
    {
        Rows.Clear();
        foreach (var (k, v) in data) Rows.Add(k, v);
    }

    public Dictionary<string, string> GetData()
    {
        EndEdit();
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (DataGridViewRow r in Rows)
        {
            if (r.IsNewRow) continue;
            var k = (r.Cells[0].Value as string ?? "").Trim();
            if (k.Length == 0) continue;
            d[k] = r.Cells[1].Value as string ?? "";
        }
        return d;
    }
}

/// <summary>Icon theo phần mở rộng, lấy từ Windows (SHGetFileInfo), có cache.</summary>
internal static class ShellIcons
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon; public int iIcon; public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint attr, ref SHFILEINFO psfi, uint cb, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

    private const uint SHGFI_ICON = 0x100, SHGFI_SMALLICON = 0x1, SHGFI_USEFILEATTRIBUTES = 0x10, SHGFI_TYPENAME = 0x400;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_NORMAL = 0x80;

    public static readonly ImageList Images = new() { ColorDepth = ColorDepth.Depth32Bit, ImageSize = new Size(16, 16) };
    private static readonly Dictionary<string, int> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> TypeNames = new(StringComparer.OrdinalIgnoreCase);

    public static int IndexFor(string name, bool folder)
    {
        var key = folder ? "<dir>" : Path.GetExtension(name);
        if (Cache.TryGetValue(key, out var i)) return i;
        var info = new SHFILEINFO();
        try
        {
            SHGetFileInfo(folder ? "folder" : "file" + key, folder ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL, ref info,
                (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_SMALLICON | SHGFI_USEFILEATTRIBUTES | SHGFI_TYPENAME);
            if (info.hIcon != IntPtr.Zero)
            {
                using var ic = Icon.FromHandle(info.hIcon);
                Images.Images.Add((Icon)ic.Clone());
                DestroyIcon(info.hIcon);
                i = Images.Images.Count - 1;
            }
            else i = -1;
            TypeNames[key] = info.szTypeName ?? "";
        }
        catch { i = -1; }
        Cache[key] = i;
        return i;
    }

    public static string TypeName(string name, bool folder)
    {
        var key = folder ? "<dir>" : Path.GetExtension(name);
        if (!TypeNames.ContainsKey(key)) IndexFor(name, folder);
        return TypeNames.TryGetValue(key, out var t) && !string.IsNullOrEmpty(t) ? t : (folder ? "Thư mục" : key.TrimStart('.').ToUpperInvariant() + " file");
    }
}
