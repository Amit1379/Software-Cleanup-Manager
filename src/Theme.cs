using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace InstalledSoftwareManager
{
    /// <summary>Shared colours, sizes and control styling for every window.</summary>
    internal static class Theme
    {
        public static readonly Color Ink = Color.FromArgb(17, 24, 39);
        public static readonly Color Muted = Color.FromArgb(107, 114, 128);
        public static readonly Color Line = Color.FromArgb(229, 231, 235);
        public static readonly Color Surface = Color.White;
        public static readonly Color Canvas = Color.FromArgb(243, 244, 246);
        public static readonly Color HeaderBand = Color.FromArgb(31, 41, 55);
        public static readonly Color Accent = Color.FromArgb(37, 99, 235);
        public static readonly Color AccentSoft = Color.FromArgb(219, 234, 254);
        public static readonly Color Danger = Color.FromArgb(185, 28, 28);
        public static readonly Color Warn = Color.FromArgb(180, 83, 9);
        public static readonly Color WarnBand = Color.FromArgb(146, 64, 14);
        public static readonly Color Preview = Color.FromArgb(30, 64, 175);
        public static readonly Color Ok = Color.FromArgb(21, 128, 61);
        public static readonly Color OkSoft = Color.FromArgb(220, 252, 231);
        public static readonly Color WarnSoft = Color.FromArgb(254, 243, 199);
        public static readonly Color BlockSoft = Color.FromArgb(243, 244, 246);

        static float _scale = 0;
        public static float ScaleFactor
        {
            get
            {
                if (_scale == 0)
                {
                    try { using (var g = Graphics.FromHwnd(IntPtr.Zero)) _scale = g.DpiX / 96f; }
                    catch { _scale = 1; }
                }
                return _scale;
            }
        }

        /// <summary>Pixels at 96 DPI -> pixels at the current DPI.</summary>
        public static int S(int px) { return (int)Math.Round(px * ScaleFactor); }

        public static Font UiFont(float pt = 9f, FontStyle st = FontStyle.Regular) { return new Font("Segoe UI", pt, st); }
        public static Font Semibold(float pt) { try { return new Font("Segoe UI Semibold", pt); } catch { return new Font("Segoe UI", pt, FontStyle.Bold); } }

        public static void Window(Form f)
        {
            f.Font = UiFont();
            f.BackColor = Surface;
            f.ForeColor = Ink;
            f.AutoScaleMode = AutoScaleMode.None;   // sizes are DPI-scaled explicitly with S()
        }

        // ------------------------------------------------------------------ buttons

        static void Flat(Button b, Color back, Color fore, Color border, bool size = true)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = back;
            b.ForeColor = fore;
            b.FlatAppearance.BorderColor = border;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.MouseOverBackColor = back == Surface ? Canvas : ControlPaint.Light(back, 0.15f);
            b.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(back, 0.05f);
            b.Cursor = Cursors.Hand;
            b.UseVisualStyleBackColor = false;
            if (!size) return;   // dialogs that auto-scale their own sizes
            b.Height = S(32);
            b.Padding = new Padding(S(8), 0, S(8), 0);
            if (b.AutoSize) b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        }

        /// <summary>
        /// Restyles one of the older review dialogs (header label, list, detail box, button bar) without touching
        /// their layout sizes, which those forms auto-scale themselves.
        /// </summary>
        public static void Dialog(Form f, Label header, Color band, ListView list, TextBox detail, Control bottom, Button danger, params Button[] others)
        {
            f.BackColor = Surface;
            header.BackColor = band;
            header.ForeColor = Color.White;
            header.Font = Semibold(10f);
            header.Padding = new Padding(14, 9, 14, 6);
            list.BorderStyle = BorderStyle.None;
            list.Font = UiFont(9.5f);
            list.BackColor = Surface;
            list.ForeColor = Ink;
            var il = new ImageList();
            il.ImageSize = new Size(1, S(26));   // taller rows
            list.SmallImageList = il;
            if (detail != null)
            {
                detail.BorderStyle = BorderStyle.None;
                detail.BackColor = Canvas;
                detail.ForeColor = Ink;
            }
            bottom.BackColor = Canvas;
            if (danger != null)
            {
                Flat(danger, Danger, Color.White, Danger, false);
                danger.Font = Semibold(9f);
                EventHandler paint = delegate
                {
                    danger.BackColor = danger.Enabled ? Danger : Color.FromArgb(229, 186, 186);
                    danger.FlatAppearance.BorderColor = danger.BackColor;
                };
                danger.EnabledChanged += paint;
                paint(danger, EventArgs.Empty);
            }
            foreach (var b in others)
                if (b != null) Flat(b, Surface, Ink, Color.FromArgb(209, 213, 219), false);
        }

        public static Button Primary(Button b) { Flat(b, Accent, Color.White, Accent); b.Font = Semibold(9.5f); return b; }
        public static Button DangerButton(Button b) { Flat(b, Danger, Color.White, Danger); b.Font = Semibold(9.5f); return b; }
        public static Button Secondary(Button b) { Flat(b, Surface, Ink, Color.FromArgb(209, 213, 219)); b.FlatAppearance.MouseOverBackColor = Canvas; return b; }

        public static Button Make(string text, Func<Button, Button> style, int minWidth = 0)
        {
            var b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.MinimumSize = new Size(S(minWidth), S(32));
            b.Margin = new Padding(S(3), S(3), S(3), S(3));
            return style(b);
        }

        // ------------------------------------------------------------------ header band used by every window

        public sealed class Band : Panel
        {
            public string Title = "", Subtitle = "";
            public Band(Color back)
            {
                DoubleBuffered = true;
                BackColor = back;
                Dock = DockStyle.Top;
                Height = S(56);
                Padding = new Padding(S(16), S(10), S(16), S(10));
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                using (var tf = Semibold(13f))
                using (var sf = UiFont(9f))
                {
                    int y = Padding.Top;
                    TextRenderer.DrawText(e.Graphics, Title, tf, new Point(Padding.Left, y), Color.White, TextFormatFlags.NoPrefix);
                    y += TextRenderer.MeasureText(Title.Length > 0 ? Title : "A", tf).Height + S(2);
                    var r = new Rectangle(Padding.Left, y, Width - Padding.Left - Padding.Right - ReservedRight, Height - y - S(4));
                    TextRenderer.DrawText(e.Graphics, Subtitle, sf, r, Color.FromArgb(220, 226, 235),
                        TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);
                }
            }
            public void SetText(string title, string subtitle)
            {
                Title = title ?? ""; Subtitle = subtitle ?? "";
                Fit();
            }
            const int ReservedRight = 0;
            int lastWidth = -1;
            void Fit()
            {
                lastWidth = Width;
                using (var tf = Semibold(13f))
                using (var sf = UiFont(9f))
                {
                    int w = Math.Max(S(300), Width - Padding.Left - Padding.Right - ReservedRight);
                    int h = Padding.Top + TextRenderer.MeasureText(Title.Length > 0 ? Title : "A", tf).Height + S(2) +
                            TextRenderer.MeasureText(Subtitle.Length > 0 ? Subtitle : " ", sf, new Size(w, 0), TextFormatFlags.WordBreak).Height + Padding.Bottom;
                    int target = Math.Max(S(56), h);
                    if (Height != target) Height = target;
                }
                Invalidate();
            }
            protected override void OnResize(EventArgs e) { base.OnResize(e); if (Width != lastWidth) Fit(); else Invalidate(); }
        }

        // ------------------------------------------------------------------ list views

        /// <summary>Taller rows for a details ListView (the classic small-image-list trick).</summary>
        public static void ListView(ListView lv, int rowHeight = 28)
        {
            lv.BorderStyle = BorderStyle.None;
            lv.Font = UiFont(9.5f);
            lv.BackColor = Surface;
            lv.ForeColor = Ink;
            var il = new ImageList();
            il.ImageSize = new Size(1, S(rowHeight));
            lv.SmallImageList = il;
        }

        public static TextBox DetailBox(TextBox t)
        {
            t.BorderStyle = BorderStyle.None;
            t.BackColor = Canvas;
            t.ForeColor = Ink;
            t.Font = new Font("Consolas", 9.5f);
            return t;
        }

        // ------------------------------------------------------------------ status pills

        /// <summary>Draws a rounded label at the left of r; returns its right edge.</summary>
        public static int Pill(Graphics g, Rectangle r, string text, Color back, Color fore, Font f)
        {
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var size = TextRenderer.MeasureText(g, text, f, Size.Empty, TextFormatFlags.NoPadding);
            int h = Math.Min(r.Height - S(8), size.Height + S(4));
            int w = Math.Min(r.Width - S(8), size.Width + S(16));
            var pr = new Rectangle(r.X + S(6), r.Y + (r.Height - h) / 2, w, h);
            using (var path = Rounded(pr, h / 2))
            using (var br = new SolidBrush(back))
                g.FillPath(br, path);
            g.SmoothingMode = old;
            TextRenderer.DrawText(g, text, f, pr, fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                                  TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
            return pr.Right;
        }

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int d = Math.Max(1, radius * 2);
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // ------------------------------------------------------------------ search box placeholder

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        public static void Placeholder(TextBox t, string text)
        {
            t.HandleCreated += delegate { SendMessage(t.Handle, 0x1501 /* EM_SETCUEBANNER */, (IntPtr)1, text); };
            if (t.IsHandleCreated) SendMessage(t.Handle, 0x1501, (IntPtr)1, text);
        }
    }

    /// <summary>App icons from DisplayIcon (read as image resources only; nothing is executed), with letter tiles as fallback.</summary>
    internal static class AppIcons
    {
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern uint ExtractIconEx(string file, int index, IntPtr[] large, IntPtr[] small, uint count);
        [DllImport("user32.dll")]
        static extern bool DestroyIcon(IntPtr h);

        static readonly Dictionary<string, Bitmap> cache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
        static readonly object gate = new object();

        static readonly Color[] TileColors =
        {
            Color.FromArgb(37, 99, 235), Color.FromArgb(5, 150, 105), Color.FromArgb(217, 119, 6), Color.FromArgb(124, 58, 237),
            Color.FromArgb(219, 39, 119), Color.FromArgb(8, 145, 178), Color.FromArgb(75, 85, 99), Color.FromArgb(220, 38, 38)
        };

        public static Bitmap Tile(string name, int size)
        {
            string key = "tile|" + size + "|" + (string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1).ToUpperInvariant());
            lock (gate)
            {
                Bitmap b;
                if (cache.TryGetValue(key, out b)) return b;
                b = new Bitmap(size, size);
                int h = 0;
                foreach (char ch in name ?? "") h = h * 31 + ch;
                using (var g = Graphics.FromImage(b))
                using (var br = new SolidBrush(TileColors[Math.Abs(h % TileColors.Length)]))
                using (var path = Theme.Rounded(new Rectangle(0, 0, size - 1, size - 1), size / 4))
                using (var f = new Font("Segoe UI Semibold", size * 0.42f, GraphicsUnit.Pixel))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillPath(br, path);
                    TextRenderer.DrawText(g, key.Substring(key.Length - 1), f, new Rectangle(0, 0, size, size), Color.White,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
                cache[key] = b;
                return b;
            }
        }

        /// <summary>Background-thread safe. Returns null when no usable icon (caller shows the tile).</summary>
        public static Bitmap FromDisplayIcon(string raw, Func<string, string> expand, int size)
        {
            if (string.IsNullOrWhiteSpace(raw) || Sanitize.HasControlChars(raw)) return null;
            string s = raw.Trim();
            int index = 0;
            if (s.StartsWith("\""))
            {
                int end = s.IndexOf('"', 1);
                if (end < 0) return null;
                string rest = s.Substring(end + 1).Trim().TrimStart(',');
                s = s.Substring(1, end - 1);
                int.TryParse(rest.Trim(), out index);
            }
            else
            {
                int comma = s.LastIndexOf(',');
                if (comma > 2 && int.TryParse(s.Substring(comma + 1).Trim(), out index)) s = s.Substring(0, comma);
            }
            try { s = expand(s.Trim()); } catch { return null; }
            if (s.Length < 4 || !char.IsLetter(s[0]) || s[1] != ':' || s[2] != '\\' || s.IndexOf('%') >= 0) return null;   // local paths only, no UNC
            string ext = Path.GetExtension(s).ToLowerInvariant();
            if (ext != ".exe" && ext != ".ico" && ext != ".dll") return null;
            string key = s + "|" + index + "|" + size;
            lock (gate) { Bitmap c; if (cache.TryGetValue(key, out c)) return c; }
            Bitmap result = null;
            try
            {
                if (!File.Exists(s)) return null;
                var large = new IntPtr[1];
                var small = new IntPtr[1];
                if (ExtractIconEx(s, index, large, small, 1) > 0)
                {
                    IntPtr h = size > 20 ? (large[0] != IntPtr.Zero ? large[0] : small[0]) : (small[0] != IntPtr.Zero ? small[0] : large[0]);
                    if (h != IntPtr.Zero)
                        using (var ic = Icon.FromHandle(h))
                        using (var bmp = ic.ToBitmap())
                        {
                            result = new Bitmap(size, size);
                            using (var g = Graphics.FromImage(result))
                            {
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                g.DrawImage(bmp, 0, 0, size, size);
                            }
                        }
                    if (large[0] != IntPtr.Zero) DestroyIcon(large[0]);
                    if (small[0] != IntPtr.Zero) DestroyIcon(small[0]);
                }
            }
            catch { result = null; }
            lock (gate) cache[key] = result;
            return result;
        }
    }
}
