using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ICeClass.Maintenance
{
    internal sealed class MaintenanceWindow : MaintenanceForm
    {
        private readonly Discovery discovery;
        private readonly bool preview;
        private readonly ClientRow[] rows = { new ClientRow(false), new ClientRow(true) };
        private readonly ActionButton refresh = new ActionButton("重新检测", ActionStyle.Refresh);
        private readonly ActionButton more = new ActionButton("其他操作", ActionStyle.More);
        private readonly ActionButton cancel = new ActionButton("取消") { DialogResult = DialogResult.Cancel };
        private readonly ActionButton remove = new ActionButton("彻底卸载", ActionStyle.Primary) { Enabled = false };
        private readonly ContextMenuStrip actions = new ContextMenuStrip();
        private readonly Label status = new Label { UseMnemonic = false, ForeColor = MaintenanceStyle.Muted };
        private bool busy, scanning;
        private Client[] Selected => rows.Where(row => row.Enabled && row.Checked).Select(row => (Client)row.Tag).ToArray();

        internal MaintenanceWindow(Discovery discovery, bool preview)
        {
            this.discovery = discovery;
            this.preview = preview;
            Text = "班伴 · 重置与卸载" + (preview ? "（只读预览）" : "");
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            ClientSize = new Size(552, 372);

            var body = new Panel { Dock = DockStyle.Fill, Size = new Size(552, 300), BackColor = Color.Transparent };
            var footer = new Panel { Dock = DockStyle.Bottom, Size = new Size(552, 72),
                BackColor = SystemInformation.HighContrast ? SystemColors.Window : Color.FromArgb(154, Color.White) };
            footer.Font = new Font(Font.FontFamily, 12F, FontStyle.Bold);
            footer.Paint += (_, e) =>
            {
                using var line = new Pen(SystemInformation.HighContrast ? SystemColors.WindowText : MaintenanceStyle.Line);
                e.Graphics.DrawLine(line, 0, 0, footer.Width, 0);
            };
            const AnchorStyles right = AnchorStyles.Top | AnchorStyles.Right;
            const AnchorStyles stretch = right | AnchorStyles.Left;
            body.Controls.Add(new Label { Text = "本机客户端", Font = new Font(Font.FontFamily, 16.5F, FontStyle.Bold),
                Bounds = new Rectangle(22, 14, 204, 32), TextAlign = ContentAlignment.MiddleLeft });
            refresh.SetBounds(429, 12, 108, 36);
            refresh.Anchor = right;
            refresh.Click += async (_, __) => await RefreshAsync();
            body.Controls.Add(refresh);
            for (var i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                row.SetBounds(24, 58 + i * 100, 504, 89);
                row.Anchor = stretch;
                row.CheckedChanged += (_, __) => { if (!scanning) UpdateState(); };
                body.Controls.Add(row);
            }
            body.Controls.Add(new Label { Text = "\uE946", Font = new Font("Segoe MDL2 Assets", 12F),
                Bounds = new Rectangle(22, 259, 24, 28), TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = MaintenanceStyle.Muted, AccessibleName = "提示" });
            status.SetBounds(51, 251, 478, 44);
            status.TextAlign = ContentAlignment.MiddleLeft;
            status.Anchor = stretch;
            body.Controls.Add(status);

            more.SetBounds(12, 14, 116, 44);
            more.Font = Font;
            more.Visible = false;
            cancel.SetBounds(282, 14, 106, 44);
            cancel.Anchor = right;
            remove.SetBounds(400, 14, 128, 44);
            remove.Anchor = right;
            footer.Controls.AddRange(new Control[] { more, cancel, remove });
            Controls.Add(body);
            Controls.Add(footer);
            CancelButton = cancel;
            ActiveControl = cancel;
            actions.Font = Font;
            actions.ShowImageMargin = false;
            actions.Items.Add("重置，保留程序", null, async (_, __) => await ConfirmAsync(Operation.Reset));
            actions.Items.Add("卸载，保留资料", null, async (_, __) => await ConfirmAsync(Operation.KeepData));
            actions.Items.Add(new ToolStripSeparator());
            actions.Items.Add("查看详情", null, (_, __) => ShowDetails());
            more.Click += (_, __) =>
            {
                if (more.Style == ActionStyle.Details) ShowDetails();
                else actions.Show(more, Point.Empty, ToolStripDropDownDirection.AboveRight);
            };
            cancel.Click += (_, __) => Close();
            remove.Click += async (_, __) => await ConfirmAsync(Operation.Uninstall);
            Shown += async (_, __) => { cancel.Focus(); await RefreshAsync(); };
            FormClosing += (_, e) => e.Cancel = busy;
            ResumeLayout(true);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) actions.Dispose();
            base.Dispose(disposing);
        }

        private async Task RefreshAsync()
        {
            if (busy || scanning) return;
            scanning = true;
            refresh.Enabled = remove.Enabled = more.Visible = false;
            status.Text = "正在检测本机客户端…";
            foreach (var row in rows) row.Bind(null, false);
            try
            {
                var results = await Task.Run(discovery.Scan);
                if (IsDisposed) return;
                var preferred = results.FirstOrDefault(c => c.Preferred) ?? results.FirstOrDefault(c => c.Installed)
                    ?? results.FirstOrDefault(c => c.HasIdentity) ?? results.FirstOrDefault(c => c.Found);
                for (int i = 0; i < results.Length; i++)
                {
                    rows[i].Bind(results[i], results[i] == preferred);
                    rows[i].AccessibleDescription = MaintenanceRequest.Description(results[i]);
                }
                UpdateState();
            }
            catch (Exception error)
            {
                if (!IsDisposed)
                {
                    status.Text = "检测未完成，请重试。";
                    MessageBox.Show(this, error.Message, "检测未完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            finally
            {
                scanning = false;
                if (!IsDisposed) refresh.Enabled = true;
            }
        }

        private void UpdateState()
        {
            var selected = Selected;
            bool any = selected.Length > 0;
            bool remnants = any && selected.All(c => !c.Installed);
            bool programs = any && selected.All(c => c.Installed);
            remove.Enabled = any;
            remove.Text = remnants ? "清除残留" : "彻底卸载";
            more.Visible = any;
            more.Style = programs ? ActionStyle.More : ActionStyle.Details;
            more.ContextMenuStrip = programs ? actions : null;
            more.Text = programs ? "其他操作" : "查看详情";
            more.AccessibleDescription = programs ? "重置、卸载并保留资料，或查看详情" : "查看所选客户端的本机资料和位置";
            if (discovery.Incomplete) status.Text = "已跳过无法核实的位置，可重新检测。";
            else if (!any) status.Text = rows.Any(row => row.Enabled) ? "请选择客户端。" : "未找到班伴。可在旧版运行时重新检测。";
            else if (selected.Any(c => c.Running)) status.Text = "请保存工作，从托盘退出所选客户端。";
            else status.Text = remnants ? "只清理本机，所选残留将永久删除。" : "只清理本机，未同步的记录将永久删除。";
            remove.AccessibleDescription = status.Text;
        }

        private void ShowDetails()
        {
            if (busy || scanning || Selected.Length == 0) return;
            using var dialog = new ReviewWindow(Selected, null, preview);
            dialog.ShowDialog(this);
        }

        private async Task ConfirmAsync(Operation mode)
        {
            var selection = Selected;
            if (busy || scanning || selection.Length == 0) return;
            using var dialog = new ReviewWindow(selection, mode, preview);
            if (dialog.ShowDialog(this) != DialogResult.OK || preview) return;
            busy = true;
            foreach (Control control in Controls) control.Enabled = false;
            status.Text = "正在处理，请稍候…";
            UseWaitCursor = true;
            try
            {
                var request = new MaintenanceRequest(selection, mode);
                var count = await Task.Run(() => request.Apply(discovery, Program.FinishAfterExit));
                MessageBox.Show(this, "已移除 " + count + " 个文件。" + (mode == Operation.Reset ? "请重新打开客户端。" : ""),
                    "操作完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                busy = false;
                Close();
            }
            catch (Exception error)
            {
                busy = false;
                UseWaitCursor = false;
                foreach (Control control in Controls) control.Enabled = true;
                status.Text = "操作未完成，请重新检测。";
                MessageBox.Show(this, error.Message, "操作未完成", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
