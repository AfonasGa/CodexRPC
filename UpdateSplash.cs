using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

sealed class UpdateSplash : Form
{
    readonly Image brand;
    readonly Font headline = new Font("Segoe UI", 26, FontStyle.Bold);
    readonly Font copy = new Font("Segoe UI", 11);

    public UpdateSplash(string version, string downloadUrl)
    {
        Text = "Codex RPC обновился";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(494, 282);
        BackColor = Color.FromArgb(245, 240, 253);
        using (var stream = typeof(UpdateSplash).Assembly.GetManifestResourceStream("Dashboard.brand.png"))
        using (var bitmap = Image.FromStream(stream)) brand = new Bitmap(bitmap);

        var header = new Panel { Dock = DockStyle.Top, Height = 115, BackColor = Color.FromArgb(34, 26, 59) };
        var logo = new PictureBox { Image = brand, SizeMode = PictureBoxSizeMode.Zoom,
            Location = new Point(21, 21), Size = new Size(74, 74) };
        header.Controls.Add(logo);
        header.Controls.Add(new Label {
            Text = "RPC обновился", Font = headline, ForeColor = Color.FromArgb(251, 247, 255),
            BackColor = Color.Transparent, Location = new Point(107, 22), Size = new Size(366, 53)
        });
        header.Controls.Add(new Label {
            Text = "Версия " + version, Font = copy, ForeColor = Color.FromArgb(213, 192, 253),
            BackColor = Color.Transparent, Location = new Point(110, 75), AutoSize = true
        });

        Controls.Add(header);
        Controls.Add(new Label {
            Text = "В Codex Tool есть Telegram-уведомления, защита от сна и Discord Rich Presence.",
            Font = copy, ForeColor = Color.FromArgb(53, 42, 75), Location = new Point(26, 136), Size = new Size(438, 62)
        });
        var download = new Button { Text = "Скачать Codex Tool", Font = copy, Location = new Point(27, 216),
            Size = new Size(192, 40), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(87, 60, 174), ForeColor = Color.White };
        download.FlatAppearance.BorderSize = 0;
        download.Click += (sender, args) =>
        {
            try
            {
                using (Process.Start(new ProcessStartInfo(downloadUrl) { UseShellExecute = true })) { }
                Close();
            }
            catch { MessageBox.Show(this, "Не удалось открыть ссылку на скачивание.", Text); }
        };
        var later = new Button { Text = "Позже", Font = copy, Location = new Point(229, 216),
            Size = new Size(96, 40), FlatStyle = FlatStyle.Flat, BackColor = BackColor, ForeColor = Color.FromArgb(63, 49, 90) };
        later.FlatAppearance.BorderColor = Color.FromArgb(190, 173, 217);
        later.Click += (sender, args) => Close();
        Controls.Add(download);
        Controls.Add(later);
        CancelButton = later;
        ActiveControl = later;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { brand.Dispose(); headline.Dispose(); copy.Dispose(); }
    }
}
