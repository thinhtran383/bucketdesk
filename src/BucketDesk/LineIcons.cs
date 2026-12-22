using System.Drawing.Drawing2D;

namespace BucketDesk;

/// <summary>Icon nét đơn sắc tự vẽ (không dùng ảnh, không màu), sắc nét ở mọi mức DPI.</summary>
internal static class LineIcons
{
    private static readonly Dictionary<(string, int), Bitmap> Cache = new();
    public static Color Ink { get; set; } = Color.FromArgb(45, 45, 48);

    public static Bitmap Get(string name, int size)
    {
        if (Cache.TryGetValue((name, size), out var b)) return b;
        b = new Bitmap(size, size);
        using (var g = Graphics.FromImage(b))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.ScaleTransform(size / 16f, size / 16f);
            using var pen = new Pen(Ink, 1.35f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            using var brush = new SolidBrush(Ink);
            Draw(g, pen, brush, name);
        }
        Cache[(name, size)] = b;
        return b;
    }

    private static void Lines(Graphics g, Pen p, params float[] xy)
    {
        var pts = new PointF[xy.Length / 2];
        for (var i = 0; i < pts.Length; i++) pts[i] = new PointF(xy[2 * i], xy[2 * i + 1]);
        g.DrawLines(p, pts);
    }

    private static void Folder(Graphics g, Pen p) =>
        g.DrawPolygon(p, new PointF[] { new(1.5f, 3.5f), new(6f, 3.5f), new(7.5f, 5f), new(14.5f, 5f), new(14.5f, 13.5f), new(1.5f, 13.5f) });

    private static void Tray(Graphics g, Pen p) => Lines(g, p, 2, 10, 2, 14, 14, 14, 14, 10);

    private static void ArcArrow(Graphics g, Pen p, float start, float sweep)
    {
        var rect = new RectangleF(3, 3, 10, 10);
        g.DrawArc(p, rect, start, sweep);
        var end = (start + sweep) * Math.PI / 180;
        var ex = 8 + 5 * (float)Math.Cos(end);
        var ey = 8 + 5 * (float)Math.Sin(end);
        // Mũi tên theo hướng tiếp tuyến.
        var dir = end + (sweep > 0 ? Math.PI / 2 : -Math.PI / 2);
        var a1 = dir + Math.PI * 0.8; var a2 = dir - Math.PI * 0.8;
        Lines(g, p, ex + 3 * (float)Math.Cos(a1), ey + 3 * (float)Math.Sin(a1), ex, ey, ex + 3 * (float)Math.Cos(a2), ey + 3 * (float)Math.Sin(a2));
    }

    private static void Draw(Graphics g, Pen p, Brush b, string name)
    {
        switch (name)
        {
            case "back": Lines(g, p, 13.5f, 8, 2.5f, 8); Lines(g, p, 7, 3.5f, 2.5f, 8, 7, 12.5f); break;
            case "forward": Lines(g, p, 2.5f, 8, 13.5f, 8); Lines(g, p, 9, 3.5f, 13.5f, 8, 9, 12.5f); break;
            case "up": Lines(g, p, 8, 13.5f, 8, 2.5f); Lines(g, p, 3.5f, 7, 8, 2.5f, 12.5f, 7); break;
            case "refresh": ArcArrow(g, p, 120, 290); break;
            case "upload": Tray(g, p); Lines(g, p, 8, 11, 8, 2); Lines(g, p, 4.5f, 5.5f, 8, 2, 11.5f, 5.5f); break;
            case "download": Tray(g, p); Lines(g, p, 8, 2, 8, 11); Lines(g, p, 4.5f, 7.5f, 8, 11, 11.5f, 7.5f); break;
            case "folder": Folder(g, p); break;
            case "folder-up": Folder(g, p); Lines(g, p, 8, 12, 8, 7); Lines(g, p, 5.8f, 9.2f, 8, 7, 10.2f, 9.2f); break;
            case "folder-plus": Folder(g, p); Lines(g, p, 8, 7, 8, 12); Lines(g, p, 5.5f, 9.5f, 10.5f, 9.5f); break;
            case "delete":
                Lines(g, p, 2.5f, 4, 13.5f, 4); Lines(g, p, 6, 4, 6, 2.2f, 10, 2.2f, 10, 4);
                Lines(g, p, 4, 4, 4.8f, 14, 11.2f, 14, 12, 4); Lines(g, p, 6.8f, 6.5f, 6.8f, 11.5f); Lines(g, p, 9.2f, 6.5f, 9.2f, 11.5f);
                break;
            case "link":
            {
                var st = g.Save();
                g.TranslateTransform(8, 8); g.RotateTransform(-45); g.TranslateTransform(-8, -8);
                RoundRect(g, p, new RectangleF(0.8f, 5.6f, 8.2f, 4.8f), 2.4f);
                RoundRect(g, p, new RectangleF(7f, 5.6f, 8.2f, 4.8f), 2.4f);
                g.Restore(st);
                break;
            }
            case "sync": ArcArrow(g, p, 200, 150); ArcArrow(g, p, 20, 150); break;
            case "search": g.DrawEllipse(p, 2, 2, 8.5f, 8.5f); Lines(g, p, 9.5f, 9.5f, 14, 14); break;
            case "user-plus":
                g.DrawEllipse(p, 2.5f, 2, 6, 6); g.DrawArc(p, 0.8f, 9.5f, 9.4f, 9, 180, 180);
                Lines(g, p, 12.5f, 4, 12.5f, 10); Lines(g, p, 9.5f, 7, 15.2f, 7); break;
            case "user": g.DrawEllipse(p, 5, 2, 6, 6); g.DrawArc(p, 2.5f, 9.5f, 11, 9, 180, 180); break;
            case "gear":
                g.DrawEllipse(p, 5.5f, 5.5f, 5, 5);
                g.DrawEllipse(p, 3, 3, 10, 10);
                for (var i = 0; i < 8; i++)
                {
                    var a = i * Math.PI / 4;
                    Lines(g, p, 8 + 5 * (float)Math.Cos(a), 8 + 5 * (float)Math.Sin(a), 8 + 6.8f * (float)Math.Cos(a), 8 + 6.8f * (float)Math.Sin(a));
                }
                break;
            case "lock":
                g.DrawRectangle(p, 3.5f, 7.5f, 9, 6.5f);
                Lines(g, p, 5.5f, 7.5f, 5.5f, 5); g.DrawArc(p, 5.5f, 2.2f, 5, 5.6f, 180, 180); Lines(g, p, 10.5f, 5, 10.5f, 7.5f);
                Lines(g, p, 8, 10, 8, 11.5f);
                break;
            case "pause": using (var tp = new Pen(Ink, 2.2f)) { g.DrawLine(tp, 5.5f, 3.5f, 5.5f, 12.5f); g.DrawLine(tp, 10.5f, 3.5f, 10.5f, 12.5f); } break;
            case "play": g.DrawPolygon(p, new PointF[] { new(5, 3), new(13, 8), new(5, 13) }); break;
            case "stop": Lines(g, p, 4, 4, 12, 12); Lines(g, p, 12, 4, 4, 12); break;
            case "pause-all": using (var tp = new Pen(Ink, 1.6f)) { g.DrawLine(tp, 3.5f, 4, 3.5f, 12); g.DrawLine(tp, 6.5f, 4, 6.5f, 12); } g.DrawRectangle(p, 9, 4, 5, 8); break;
            case "play-all": g.DrawPolygon(p, new PointF[] { new(2.5f, 3.5f), new(8.5f, 8), new(2.5f, 12.5f) }); g.DrawPolygon(p, new PointF[] { new(8, 3.5f), new(14, 8), new(8, 12.5f) }); break;
            case "check": Lines(g, p, 2.5f, 8.5f, 6.2f, 12, 13.5f, 4); break;
            case "clear": Lines(g, p, 2, 4, 9, 4); Lines(g, p, 2, 8, 9, 8); Lines(g, p, 2, 12, 7, 12); Lines(g, p, 10, 10, 14, 14); Lines(g, p, 14, 10, 10, 14); break;
            case "info": g.DrawEllipse(p, 1.5f, 1.5f, 13, 13); Lines(g, p, 8, 7, 8, 11.5f); g.FillEllipse(b, 7.2f, 4, 1.6f, 1.6f); break;
            case "open": Folder(g, p); Lines(g, p, 1.5f, 13.5f, 4, 7.5f, 15, 7.5f, 14.5f, 13.5f); break;
            case "copy": g.DrawRectangle(p, 5, 5, 9, 9); Lines(g, p, 3, 11, 2, 11, 2, 2, 11, 2, 11, 3); break;
            case "paste": g.DrawRectangle(p, 3, 3, 10, 11.5f); g.DrawRectangle(p, 6, 1.5f, 4, 3); break;
            case "rename": Lines(g, p, 2, 14, 3, 10.5f, 11, 2.5f, 13.5f, 5, 5.5f, 13, 2, 14); break;
            case "file": Lines(g, p, 3.5f, 1.5f, 9.5f, 1.5f, 12.5f, 4.5f, 12.5f, 14.5f, 3.5f, 14.5f, 3.5f, 1.5f); Lines(g, p, 9.5f, 1.5f, 9.5f, 4.5f, 12.5f, 4.5f); break;
            case "file-plus": Lines(g, p, 3.5f, 1.5f, 9.5f, 1.5f, 12.5f, 4.5f, 12.5f, 14.5f, 3.5f, 14.5f, 3.5f, 1.5f); Lines(g, p, 8, 7.5f, 8, 12.5f); Lines(g, p, 5.5f, 10, 10.5f, 10); break;
            case "bucket":
                g.DrawEllipse(p, 2, 2, 12, 3.5f);
                Lines(g, p, 2, 3.75f, 3.5f, 13); g.DrawArc(p, 3.5f, 11.5f, 9, 3, 0, 180); Lines(g, p, 14, 3.75f, 12.5f, 13);
                break;
            case "bucket-plus":
                g.DrawEllipse(p, 1, 2, 10, 3); Lines(g, p, 1, 3.5f, 2.3f, 12); g.DrawArc(p, 2.3f, 10.7f, 7.4f, 2.6f, 0, 180); Lines(g, p, 11, 3.5f, 9.7f, 12);
                Lines(g, p, 13, 8.5f, 13, 14.5f); Lines(g, p, 10, 11.5f, 16, 11.5f);
                break;
            case "save": g.DrawRectangle(p, 2, 2, 12, 12); g.DrawRectangle(p, 5, 2, 6, 4); g.DrawRectangle(p, 4.5f, 9, 7, 5); break;
            case "key": g.DrawEllipse(p, 1.5f, 5, 6, 6); Lines(g, p, 7.5f, 8, 14.5f, 8); Lines(g, p, 12, 8, 12, 11); Lines(g, p, 14.5f, 8, 14.5f, 10.5f); break;
            case "filter": g.DrawPolygon(p, new PointF[] { new(2, 2.5f), new(14, 2.5f), new(9.5f, 8), new(9.5f, 13.5f), new(6.5f, 12), new(6.5f, 8) }); break;
            case "stats": Lines(g, p, 2, 14, 14, 14); Lines(g, p, 4, 14, 4, 9); Lines(g, p, 8, 14, 8, 4); Lines(g, p, 12, 14, 12, 7); break;
            case "tag": g.DrawPolygon(p, new PointF[] { new(1.5f, 2), new(8, 2), new(14.5f, 8.5f), new(8.5f, 14.5f), new(1.5f, 8) }); g.DrawEllipse(p, 4, 4.5f, 2.4f, 2.4f); break;
            case "history": g.DrawArc(p, 2, 2, 12, 12, 200, 300); Lines(g, p, 8, 4.8f, 8, 8, 10.5f, 9.8f); Lines(g, p, 0.8f, 3.5f, 2.2f, 6.6f, 5.2f, 5.4f); break;
            case "eye": g.DrawArc(p, 1, 4, 14, 10, 200, 140); g.DrawArc(p, 1, 2, 14, 10, 20, 140); g.DrawEllipse(p, 5.8f, 4.8f, 4.4f, 4.4f); break;
            case "log": Lines(g, p, 2, 3.5f, 14, 3.5f); Lines(g, p, 2, 6.5f, 14, 6.5f); Lines(g, p, 2, 9.5f, 14, 9.5f); Lines(g, p, 2, 12.5f, 10, 12.5f); break;
            case "queue": Lines(g, p, 2, 3.5f, 9, 3.5f); Lines(g, p, 2, 8, 9, 8); Lines(g, p, 2, 12.5f, 9, 12.5f); Lines(g, p, 13, 2.5f, 13, 13.5f); Lines(g, p, 10.8f, 11.3f, 13, 13.5f, 15.2f, 11.3f); break;
            default: g.DrawRectangle(p, 2, 2, 12, 12); break;
        }
    }

    private static void RoundRect(Graphics g, Pen p, RectangleF r, float rad)
    {
        using var path = new GraphicsPath();
        var d = rad * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        g.DrawPath(p, path);
    }
}
