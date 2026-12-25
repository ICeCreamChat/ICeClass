using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ICeClass.Maintenance
{
    // Same static scene as ClassroomGlassHost.DrawScene. The standalone uninstaller
    // must work when the Avalonia runtime and the application files are gone.
    internal class MaintenanceForm : Form
    {
        protected MaintenanceForm()
        {
            SuspendLayout();
            Font = new Font("Microsoft YaHei UI", 11.25F);
            ForeColor = MaintenanceStyle.Ink;
            BackColor = SystemColors.Window;
            DoubleBuffered = true;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (SystemInformation.HighContrast || ClientSize.Width < 1 || ClientSize.Height < 1)
            {
                base.OnPaintBackground(e);
                return;
            }
            var g = e.Graphics;
            float w = ClientSize.Width, h = ClientSize.Height;
            using var tint = new LinearGradientBrush(Point.Empty, new PointF(w, h), Color.White, Color.White)
            {
                InterpolationColors = new ColorBlend {
                    Colors = new[] { Color.FromArgb(234, 248, 255), Color.FromArgb(181, 212, 235), Color.FromArgb(211, 234, 248) },
                    Positions = new[] { 0f, .7f, 1f }
                }
            };
            g.FillRectangle(tint, ClientRectangle);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var band = new Pen(Color.FromArgb(90, 248, 253, 255), w * .12f);
            using var top = new Pen(Color.FromArgb(140, Color.White), w * .008f);
            using var bottom = new Pen(Color.FromArgb(130, 249, 254, 255), w * .015f);
            g.DrawEllipse(band, w * .33f, -h * .85f, w * 1.37f, h * 1.47f);
            g.DrawEllipse(top, -w * .56f, -h * .4f, w * 1.66f, h * 1.89f);
            g.DrawEllipse(bottom, -w * .2f, h * .68f, w * 1.65f, h * 1.55f);
        }
    }

    internal static class MaintenanceStyle
    {
        internal static Color Ink => SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(25, 60, 89);
        internal static Color Muted => SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(62, 91, 114);
        internal static readonly Color Blue = Color.FromArgb(7, 92, 173);
        internal static readonly Color Line = Color.FromArgb(220, Color.White);
        internal const TextFormatFlags Format = TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter |
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;

        internal static void Surface(Graphics g, Rectangle bounds, int radius, Color fill, Color line, float width = 1,
            Color? end = null)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new RectangleF(bounds.Left + width / 2, bounds.Top + width / 2, bounds.Width - width, bounds.Height - width);
            int d = 2 * radius;
            using var path = new GraphicsPath();
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            using Brush brush = end.HasValue
                ? new LinearGradientBrush(bounds, fill, end.Value, LinearGradientMode.ForwardDiagonal)
                : new SolidBrush(fill);
            using var pen = new Pen(line, width);
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }

        internal static void Symbol(Graphics g, string symbol, Rectangle bounds, Color color, float size)
        {
            using var font = new Font("Segoe MDL2 Assets", size, FontStyle.Regular, GraphicsUnit.Pixel);
            TextRenderer.DrawText(g, symbol, font, bounds, color, Format | TextFormatFlags.HorizontalCenter);
        }
    }

    // Native button and checkbox semantics for keyboard and screen reader users.
    internal sealed class ClientRow : CheckBox
    {
        private readonly Bitmap artwork;
        private readonly string title;
        private string subtitle;

        internal ClientRow(bool teacher)
        {
            title = WindowsInstall.Name(teacher);
            using var stream = typeof(ClientRow).Assembly.GetManifestResourceStream(teacher ? "Teacher.ico" : "Classroom.ico");
            // Let Windows decode the PNG-compressed ICO before scaling it for this display.
            using var icon = new Icon(stream, 128, 128);
            using var decoded = Icon.FromHandle(icon.Handle);
            artwork = decoded.ToBitmap();
            AutoSize = false;
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            BackColor = Color.Transparent;
            // Flat buttons default to opaque. Restore parent painting before the translucent fill.
            SetStyle(ControlStyles.Opaque, false);
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
            Bind(null, false);
        }

        internal void Bind(Client client, bool selected)
        {
            Tag = client;
            subtitle = MaintenanceRequest.Summary(client);
            Text = title + Environment.NewLine + subtitle;
            AccessibleName = title + "，" + subtitle;
            Enabled = client?.Found == true;
            Checked = selected;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
            var g = e.Graphics;
            int Px(int value) => (int)Math.Round(value * g.DpiX / 96f);
            var hot = Enabled && ClientRectangle.Contains(PointToClient(MousePosition));
            var blue = MaintenanceStyle.Blue;
            Color fill = Color.FromArgb(Checked || hot ? 218 : 175, Color.White);
            var border = Focused && ShowFocusCues ? MaintenanceStyle.Blue : Checked ? Color.FromArgb(17, 121, 217) :
                hot ? Color.FromArgb(108, 167, 218) : MaintenanceStyle.Line;
            MaintenanceStyle.Surface(g, ClientRectangle, Px(23), fill, border, (Checked || Focused ? 2 : 1) * g.DpiX / 96f,
                Color.FromArgb(Checked || hot ? 195 : 125, 229, 245, 255));
            var icon = new Rectangle(Px(20), (Height - Px(52)) / 2, Px(52), Px(52));
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(artwork, icon);
            g.PixelOffsetMode = PixelOffsetMode.Default;
            int left = icon.Right + Px(16);
            int available = Width - left - Px(56);
            using var bold = new Font(Font.FontFamily, 13.5f, FontStyle.Bold);
            TextRenderer.DrawText(g, title, bold, new Rectangle(left, Height / 2 - Px(27), available, Px(26)),
                Enabled ? MaintenanceStyle.Ink : MaintenanceStyle.Muted, MaintenanceStyle.Format);
            TextRenderer.DrawText(g, subtitle, Font, new Rectangle(left, Height / 2 + Px(2), available, Px(24)),
                MaintenanceStyle.Muted, MaintenanceStyle.Format);
            if (Enabled)
            {
                var check = new Rectangle(Width - Px(42), (Height - Px(21)) / 2, Px(21), Px(21));
                MaintenanceStyle.Surface(g, check, Px(5), Checked ? blue : Color.White,
                    Checked ? blue : Color.FromArgb(125, 143, 164), Math.Max(1, g.DpiX / 96f));
                if (Checked) MaintenanceStyle.Symbol(g, "\uE73E", check, Color.White, Px(15));
            }
            if (Focused && ShowFocusCues)
                MaintenanceStyle.Surface(g, Rectangle.Inflate(ClientRectangle, -Px(5), -Px(5)), Px(18),
                    Color.Transparent, Color.FromArgb(78, 135, 178), g.DpiX / 96f);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) artwork.Dispose();
            base.Dispose(disposing);
        }
    }

    internal enum ActionStyle { Neutral, Primary, Remove, Refresh, More, Details }

    internal sealed class ActionButton : Button
    {
        internal ActionStyle Style;
        internal ActionButton(string text, ActionStyle style = ActionStyle.Neutral)
        {
            Text = text;
            Style = style;
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            BackColor = Color.Transparent;
            // Repaint corners and link backgrounds even when this button alone is invalidated.
            SetStyle(ControlStyles.Opaque, false);
            SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
            var g = e.Graphics;
            int Px(int value) => (int)Math.Round(value * g.DpiX / 96f);
            var hot = Enabled && ClientRectangle.Contains(PointToClient(MousePosition));
            bool pressed = hot && Capture;
            bool primary = Style == ActionStyle.Primary || Style == ActionStyle.Remove;
            bool link = Style == ActionStyle.Refresh || Style == ActionStyle.More || Style == ActionStyle.Details;
            var ink = Style == ActionStyle.Refresh ? MaintenanceStyle.Blue : Color.FromArgb(35, 79, 115);
            var fill = pressed ? Color.FromArgb(220, 236, 249) : hot ? Color.White : Color.FromArgb(200, 248, 253, 255);
            Color? end = null;
            if (primary)
            {
                if (Style == ActionStyle.Remove)
                    fill = pressed ? Color.FromArgb(144, 53, 47) : hot ? Color.FromArgb(165, 61, 54) : Color.FromArgb(183, 76, 67);
                else
                {
                    fill = pressed ? Color.FromArgb(0, 91, 184) : hot ? Color.FromArgb(0, 109, 214) : Color.FromArgb(22, 129, 230);
                    end = Color.FromArgb(0, 100, 215);
                }
                ink = Color.White;
            }
            if (!Enabled) { fill = Color.FromArgb(230, 239, 246); ink = Color.FromArgb(91, 113, 132); end = null; }
            if (!link || hot) MaintenanceStyle.Surface(g, ClientRectangle, Px(13), fill,
                link || primary ? fill : Color.FromArgb(155, 168, 193, 215), Math.Max(1, g.DpiX / 96f), end);
            var area = ClientRectangle;
            if (Style == ActionStyle.Refresh || Style == ActionStyle.More)
            {
                bool refresh = Style == ActionStyle.Refresh;
                var symbol = new Rectangle(refresh ? Px(7) : Width - Px(28), 0, Px(20), Height);
                MaintenanceStyle.Symbol(g, refresh ? "\uE72C" : "\uE70D", symbol, ink, Px(refresh ? 15 : 12));
                if (refresh) area.X += Px(22);
                area.Width -= Px(22);
            }
            TextRenderer.DrawText(g, Text, Font, area, ink, MaintenanceStyle.Format | TextFormatFlags.HorizontalCenter);
            if (Focused && ShowFocusCues)
                MaintenanceStyle.Surface(g, Rectangle.Inflate(ClientRectangle, -Px(4), -Px(4)), Px(9),
                    Color.Transparent, primary && Enabled ? Color.White : Color.FromArgb(78, 135, 178), g.DpiX / 96f);
        }
    }
}
