using BucketDesk.Core;

namespace BucketDesk;

/// <summary>Bảng sửa ACL kiểu ô đánh dấu: mỗi người được cấp một dòng, mỗi quyền một cột.</summary>
internal sealed class AclEditor : UserControl
{
    private readonly DataGridView _grid = new()
    {
        Dock = DockStyle.Fill, AllowUserToAddRows = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = SystemColors.Window,
        BorderStyle = BorderStyle.FixedSingle, GridColor = Ui.GridLine, EnableHeadersVisualStyles = false,
    };
    private static readonly string[] Perms = { "READ", "WRITE", "READ_ACP", "WRITE_ACP", "FULL_CONTROL" };
    private AclInfo _acl = new();
    private bool _bucket;

    public FlowLayoutPanel Buttons { get; }

    public AclEditor()
    {
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Người được cấp", ReadOnly = true, FillWeight = 40 });
        foreach (var (p, h) in new[] { ("READ", "Đọc"), ("WRITE", "Ghi"), ("READ_ACP", "Đọc quyền"), ("WRITE_ACP", "Sửa quyền"), ("FULL_CONTROL", "Toàn quyền") })
            _grid.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = h, Name = p, FillWeight = 12 });
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Ui.HeaderBack;
        _grid.AlternatingRowsDefaultCellStyle.BackColor = Ui.AltRow;
        Buttons = Ui.Bar(
            Ui.Btn("Công khai đọc", (_, _) => SetGroup(AclGrant.AllUsers, "READ", true), icon: "eye"),
            Ui.Btn("Riêng tư", (_, _) => MakePrivate(), icon: "lock"),
            Ui.Btn("Thêm người…", (_, _) => AddGrantee(), icon: "user-plus"),
            Ui.Btn("Xoá dòng", (_, _) => { foreach (var r in _grid.SelectedRows.Cast<DataGridViewRow>().Where(r => r.Index > 0).ToList()) _grid.Rows.Remove(r); }));
        Controls.Add(_grid);
        Controls.Add(Buttons);
    }

    public void SetAcl(AclInfo acl, bool isBucket)
    {
        _acl = acl; _bucket = isBucket;
        _grid.Columns["WRITE"]!.Visible = isBucket;
        _grid.Rows.Clear();
        AddRow(GranteeKind.CanonicalUser, acl.OwnerId, string.IsNullOrEmpty(acl.OwnerName) ? $"Chủ sở hữu ({Short(acl.OwnerId)})" : $"Chủ sở hữu: {acl.OwnerName}");
        foreach (var g in acl.Grants)
        {
            var row = FindRow(g.Kind, g.Id) ?? AddRow(g.Kind, g.Id, g.Describe());
            if (_grid.Columns.Contains(g.Permission)) row.Cells[g.Permission].Value = true;
        }
        if (FindRow(GranteeKind.Group, AclGrant.AllUsers) == null) AddRow(GranteeKind.Group, AclGrant.AllUsers, "Mọi người (công khai)");
        if (FindRow(GranteeKind.Group, AclGrant.AuthenticatedUsers) == null) AddRow(GranteeKind.Group, AclGrant.AuthenticatedUsers, "Mọi tài khoản AWS đã đăng nhập");
    }

    private static string Short(string id) => id.Length > 12 ? id[..12] + "…" : id;

    private DataGridViewRow AddRow(GranteeKind kind, string id, string text)
    {
        var i = _grid.Rows.Add(text);
        var row = _grid.Rows[i];
        row.Tag = (kind, id);
        foreach (var p in Perms) row.Cells[p].Value = false;
        return row;
    }

    private DataGridViewRow? FindRow(GranteeKind kind, string id) =>
        _grid.Rows.Cast<DataGridViewRow>().FirstOrDefault(r => r.Tag is (GranteeKind k, string i) && k == kind && i == id);

    private void SetGroup(string uri, string perm, bool on)
    {
        var r = FindRow(GranteeKind.Group, uri) ?? AddRow(GranteeKind.Group, uri, uri);
        r.Cells[perm].Value = on;
    }

    private void MakePrivate()
    {
        foreach (DataGridViewRow r in _grid.Rows)
        {
            if (r.Index == 0) { foreach (var p in Perms) r.Cells[p].Value = p == "FULL_CONTROL"; continue; }
            foreach (var p in Perms) r.Cells[p].Value = false;
        }
    }

    private void AddGrantee()
    {
        var v = Ui.Prompt(FindForm(), "Thêm người được cấp", "Canonical user ID hoặc email của tài khoản AWS:");
        if (string.IsNullOrWhiteSpace(v)) return;
        v = v.Trim();
        var kind = v.Contains('@') ? GranteeKind.Email : GranteeKind.CanonicalUser;
        var row = FindRow(kind, v) ?? AddRow(kind, v, v);
        row.Cells["READ"].Value = true;
    }

    public AclInfo GetAcl()
    {
        _grid.EndEdit();
        var acl = new AclInfo { OwnerId = _acl.OwnerId, OwnerName = _acl.OwnerName };
        foreach (DataGridViewRow r in _grid.Rows)
        {
            if (r.Tag is not (GranteeKind kind, string id) || string.IsNullOrEmpty(id)) continue;
            foreach (var p in Perms)
            {
                if (p == "WRITE" && !_bucket) continue;
                if (r.Cells[p].Value is true)
                    acl.Grants.Add(new AclGrant { Kind = kind, Id = id, Permission = p });
            }
        }
        return acl;
    }
}
