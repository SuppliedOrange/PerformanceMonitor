using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace PerformanceMonitorTray;

/// <summary>
/// The settings panel. Frameless, dark, and drawn by hand so it does not look
/// like a stock WinForms dialog.
/// </summary>
internal sealed class SettingsForm : Form
{
    private readonly StatusInfo _status;
    private readonly ToggleSwitch _psutilToggle;
    private readonly ToggleSwitch _hwinfoToggle;
    private readonly ToggleSwitch _startupToggle;
    private readonly PortBox _port;

    public SettingsForm(StatusInfo status)
    {
        _status = status;

        Text = "Performance Monitor Settings";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(440, 452);
        BackColor = Theme.Background;
        Font = Theme.Body;
        DoubleBuffered = true;
        KeyPreview = true;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);

        PictureBox icon = new()
        {
            Location = new Point(20, 18),
            Size = new Size(28, 28),
            SizeMode = PictureBoxSizeMode.StretchImage,
            BackColor = Color.Transparent,
        };

        try
        {
            icon.Image = new Icon(System.IO.Path.Combine(AppContext.BaseDirectory, "app.ico")).ToBitmap();
        }
        catch
        {
            // The text header stands on its own.
        }

        Label title = Ui.Label("PERFORMANCE MONITOR", Theme.Title, Theme.Text, 58, 14);
        Label subtitle = Ui.Label(
            "v" + status.Version + " - " + StateText(status),
            Theme.Small,
            Theme.Muted,
            58,
            38);

        FlatButton closeButton = new()
        {
            Text = "x",
            Font = Theme.Heading,
            Location = new Point(392, 14),
            Size = new Size(30, 30),
        };
        closeButton.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { icon, title, subtitle, closeButton });
        Controls.Add(Ui.Divider(20, 70, 400));

        Controls.Add(Ui.Heading("Collectors", 20, 86));
        _psutilToggle = AddToggle(110, "Windows metrics", "CPU, memory, disk, network, GPU", status.CollectPsutil);
        _hwinfoToggle = AddToggle(156, "HWiNFO sensors", "Temperatures, clocks and fan speeds", status.CollectHwinfo);

        Controls.Add(Ui.Divider(20, 202, 400));
        Controls.Add(Ui.Heading("Server", 20, 216));
        Controls.Add(Ui.Label("Port", Theme.BodyStrong, Theme.Text, 20, 241));

        _port = new PortBox { Location = new Point(20, 259), Value = status.Port };
        Controls.Add(_port);

        Controls.Add(Ui.Label(
            "Wallpapers connect to 127.0.0.1 on this port",
            Theme.Small,
            Theme.Muted,
            132,
            267));

        Controls.Add(Ui.Divider(20, 310, 400));
        Controls.Add(Ui.Heading("Startup", 20, 324));
        _startupToggle = AddToggle(348, "Start tray at login", "Adds a Run entry for this user", Startup.Enabled);

        Controls.Add(Ui.Divider(20, 396, 400));
        Controls.Add(Ui.Label("Changes apply immediately", Theme.Small, Theme.Muted, 20, 412));

        FlatButton cancel = new()
        {
            Text = "Cancel",
            Location = new Point(232, 404),
            Size = new Size(88, 34),
        };
        cancel.Click += (_, _) => Close();

        FlatButton save = new()
        {
            Text = "Save",
            Accent = true,
            Location = new Point(330, 404),
            Size = new Size(90, 34),
        };
        save.Click += (_, _) => SaveSettings();

        Controls.Add(cancel);
        Controls.Add(save);

        MouseDown += DragWindow;
        title.MouseDown += DragWindow;
        subtitle.MouseDown += DragWindow;
        icon.MouseDown += DragWindow;

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
        };
    }

    private ToggleSwitch AddToggle(int y, string title, string detail, bool value)
    {
        ToggleSwitch toggle = new()
        {
            Location = new Point(20, y),
            Checked = value,
        };

        Label titleLabel = Ui.Label(title, Theme.BodyStrong, Theme.Text, 76, y - 3);
        titleLabel.BackColor = Theme.Background;

        Label detailLabel = Ui.Label(detail, Theme.Small, Theme.Muted, 76, y + 15);
        detailLabel.BackColor = Theme.Background;

        Controls.Add(toggle);
        Controls.Add(titleLabel);
        Controls.Add(detailLabel);

        return toggle;
    }

    private void SaveSettings()
    {
        int port = _port.Value;

        if (port < 1 || port > 65535)
        {
            ShowError("The port must be a number between 1 and 65535.");
            return;
        }

        // Only touch the service when a service setting actually changed.
        // Reloading restarts sampling (and, in the service, preserves the
        // on/off state), so toggling only the login entry must not restart
        // anything.

        bool serviceChanged =
            port != _status.Port ||
            _psutilToggle.Checked != _status.CollectPsutil ||
            _hwinfoToggle.Checked != _status.CollectHwinfo;

        try
        {
            if (serviceChanged)
            {
                PipeClient.ApplySettings(port, _psutilToggle.Checked, _hwinfoToggle.Checked, _status.UserSid);
                _status.Port = port;
                _status.CollectPsutil = _psutilToggle.Checked;
                _status.CollectHwinfo = _hwinfoToggle.Checked;
            }
        }
        catch (Exception exception)
        {
            ShowError("Settings were not applied: " + exception.Message);
            return;
        }

        try
        {
            Startup.Set(_startupToggle.Checked);
        }
        catch (Exception exception)
        {
            // Stay open so the user can retry the login entry alone; any
            // service settings above were already applied and are recorded
            // in _status, so a retry will not reload them again.
            ShowError("Settings were saved, but the login entry failed: " + exception.Message);
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    private void ShowError(string message)
        => MessageBox.Show(this, message, "Performance Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);

    private static string StateText(StatusInfo status)
    {
        if (!status.Running)
        {
            return "monitoring off";
        }

        return status.Paused ? "paused" : "running on port " + status.Port;
    }

    private void DragWindow(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        ReleaseCapture();
        SendMessage(Handle, 0xA1, 0x2, 0);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        // Windows 11 rounds the frame; older systems keep square corners.
        int preference = 2;
        _ = DwmSetWindowAttribute(Handle, 33, ref preference, sizeof(int));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        using Pen pen = new(Theme.Border);
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ClassStyle |= 0x00020000;
            return parameters;
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, int wParam, int lParam);
}
