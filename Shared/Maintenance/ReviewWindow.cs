using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace ICeClass.Maintenance
{
    // Long paths and the full inventory stay available without crowding the main window.
    internal sealed class ReviewWindow : MaintenanceForm
    {
        internal ReviewWindow(Client[] clients, Operation? mode, bool preview)
        {
            var remnants = clients.All(c => !c.Installed);
            var action = MaintenanceRequest.ActionName(mode, remnants);
            var effect = MaintenanceRequest.Effect(mode, remnants);
            Text = "班伴 · " + action + (preview ? "（只读预览）" : "");
            ShowInTaskbar = false;
            ShowIcon = false;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(512, 348);
            var title = new Label { Text = action, Font = new Font(Font.FontFamily, 15F, FontStyle.Bold), BackColor = Color.Transparent,
                Bounds = new Rectangle(20, 15, 436, 32), TextAlign = ContentAlignment.MiddleLeft };
            var hint = new Label { Text = effect, Font = Font, ForeColor = MaintenanceStyle.Muted, Bounds = new Rectangle(21, 49, 468, 30),
                BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleLeft };
            var list = new TextBox
            {
                ReadOnly = true, Multiline = true, WordWrap = true, ScrollBars = ScrollBars.Vertical,
                BorderStyle = BorderStyle.None, BackColor = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(247, 252, 255),
                ForeColor = MaintenanceStyle.Ink, AccessibleName = "本机程序位置和资料", Dock = DockStyle.Fill,
                Text = string.Join("\r\n\r\n", clients.Select(c => c.Title + "\r\n" + MaintenanceRequest.Description(c, mode)))
            };
            var panel = new Panel { Bounds = new Rectangle(24, 89, 464, 174), BackColor = Color.Transparent, Padding = new Padding(14) };
            panel.Paint += (_, e) => MaintenanceStyle.Surface(e.Graphics, panel.ClientRectangle, (int)(16 * e.Graphics.DpiX / 96f),
                list.BackColor, SystemInformation.HighContrast ? SystemColors.WindowText : MaintenanceStyle.Line);
            panel.Controls.Add(list);
            var buttonFont = new Font(Font.FontFamily, 12F, FontStyle.Bold);
            var cancel = new ActionButton(mode == null ? "关闭" : "取消") { DialogResult = DialogResult.Cancel,
                Font = buttonFont, Bounds = new Rectangle(mode == null ? 382 : 242, 282, 106, 44) };
            Controls.AddRange(new Control[] { title, hint, panel, cancel });
            if (mode != null)
            {
                string verb = MaintenanceRequest.ConfirmText(mode.Value, remnants);
                var confirm = new ActionButton(verb, ActionStyle.Remove) { DialogResult = DialogResult.OK,
                    Font = buttonFont, Bounds = new Rectangle(360, 282, 128, 44), Enabled = !preview, AccessibleDescription = effect };
                Controls.Add(confirm);
            }
            CancelButton = cancel;
            ActiveControl = cancel;
            Load += (_, __) =>
            {
                // Measure after Windows wraps paths at the actual display scale.
                int lines = list.GetLineFromCharIndex(list.TextLength) + 1;
                int spare = list.Height - (lines * list.Font.Height + list.Font.Height / 2);
                if (spare <= 0) return;
                list.ScrollBars = ScrollBars.None;
                panel.Height -= spare;
                foreach (var button in Controls.OfType<Button>()) button.Top -= spare;
                ClientSize = new Size(ClientSize.Width, ClientSize.Height - spare);
                CenterToParent();
            };
            Shown += (_, __) => cancel.Focus();
            ResumeLayout(true);
        }
    }
}
