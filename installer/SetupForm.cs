using System;
using System.Drawing;
using System.Windows.Forms;
using PerformanceMonitorTray;

namespace PerformanceMonitorSetup;

/// <summary>The single setup page: install, repair, or remove.</summary>
internal sealed class SetupForm : Form
{
    private readonly ToggleSwitch _startup;
    private readonly ToggleSwitch _hwinfo;
    private readonly ToggleSwitch _uninstallHwinfo;
    private readonly FlatButton _install;
    private readonly FlatButton _uninstall;
    private readonly FlatButton _close;
    private readonly Label _status;

    private bool _installedNow;
    private bool _busy;

    public SetupForm()
    {
        bool installed = Installer.IsInstalled;
        bool hwinfoInstalled = Installer.HwinfoInstalled;

        Text = "Performance Monitor Setup";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 440);
        BackColor = Theme.Background;
        Font = Theme.Body;
        DoubleBuffered = true;
        KeyPreview = true;
        ShowInTaskbar = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);

        PictureBox icon = new()
        {
            Location = new Point(24, 18),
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
            // Text header is enough.
        }

        Label title = Ui.Label("PERFORMANCE MONITOR", Theme.Title, Theme.Text, 62, 14);
        Label subtitle = Ui.Label("Setup " + Installer.Version, Theme.Small, Theme.Muted, 62, 38);

        FlatButton closeButton = new()
        {
            Text = "x",
            Font = Theme.Heading,
            Location = new Point(512, 14),
            Size = new Size(30, 30),
        };
        closeButton.Click += (_, _) =>
        {
            if (!_busy)
            {
                Close();
            }
        };

        Controls.AddRange(new Control[] { icon, title, subtitle, closeButton });

        Label intro = new()
        {
            Location = new Point(24, 76),
            Size = new Size(512, 56),
            AutoSize = false,
            BackColor = Theme.Background,
            ForeColor = Theme.Text,
            Font = Theme.Body,
            TextAlign = ContentAlignment.TopLeft,
            Text = installed
                ? "Updates the monitor service and the tray in place. The wallpaper keeps using the same endpoint."
                : "Installs the monitor service and the tray. Wallpaper Engine pages can then read CPU, memory, disk, network and GPU data from this PC.",
        };

        Controls.Add(intro);

        _startup = new ToggleSwitch
        {
            Location = new Point(24, 148),
            Checked = true,
        };

        Label startupTitle = Ui.Label("Start the tray when I log in", Theme.BodyStrong, Theme.Text, 78, 145);
        startupTitle.BackColor = Theme.Background;

        Label startupDetail = Ui.Label(
            "Adds a Run entry for this user",
            Theme.Small,
            Theme.Muted,
            78,
            163);
        startupDetail.BackColor = Theme.Background;

        Controls.Add(_startup);
        Controls.Add(startupTitle);
        Controls.Add(startupDetail);

        if (installed && hwinfoInstalled)
        {
            _uninstallHwinfo = new ToggleSwitch
            {
                Location = new Point(24, 196),
                Checked = false,
            };

            Label uninstallHwinfoTitle = Ui.Label(
                "Also uninstall HWiNFO",
                Theme.BodyStrong,
                Theme.Text,
                78,
                193);
            uninstallHwinfoTitle.BackColor = Theme.Background;

            Label uninstallHwinfoDetail = Ui.Label(
                "Removes HWiNFO with winget; leaving it installed is fine too",
                Theme.Small,
                Theme.Muted,
                78,
                211);
            uninstallHwinfoDetail.BackColor = Theme.Background;

            Controls.Add(_uninstallHwinfo);
            Controls.Add(uninstallHwinfoTitle);
            Controls.Add(uninstallHwinfoDetail);
        }
        else if (hwinfoInstalled)
        {
            Label installedHwinfo = Ui.Label(
                "HWiNFO is already installed. Temperatures are available once its Gadget switch is on.",
                Theme.Small,
                Theme.Muted,
                24,
                196);
            installedHwinfo.BackColor = Theme.Background;
            installedHwinfo.AutoSize = false;
            installedHwinfo.Size = new Size(512, 32);
            Controls.Add(installedHwinfo);
        }
        else
        {
            _hwinfo = new ToggleSwitch
            {
                Location = new Point(24, 196),
                Checked = true,
            };

            Label hwinfoTitle = Ui.Label(
                "Install HWiNFO for temperatures (optional)",
                Theme.BodyStrong,
                Theme.Text,
                78,
                193);
            hwinfoTitle.BackColor = Theme.Background;

            Label hwinfoDetail = Ui.Label(
                "Everything else works without it",
                Theme.Small,
                Theme.Muted,
                78,
                211);
            hwinfoDetail.BackColor = Theme.Background;

            Controls.Add(_hwinfo);
            Controls.Add(hwinfoTitle);
            Controls.Add(hwinfoDetail);
        }

        Label path = Ui.Label(
            "Installs to " + Installer.InstallDirectory,
            Theme.Small,
            Theme.Muted,
            24,
            252);
        path.BackColor = Theme.Background;
        Controls.Add(path);

        Label unsigned = new()
        {
            Location = new Point(24, 278),
            Size = new Size(512, 36),
            AutoSize = false,
            BackColor = Theme.Background,
            ForeColor = Theme.Muted,
            Font = Theme.Small,
            TextAlign = ContentAlignment.TopLeft,
            Text = "This app is not code signed. If Windows warns, choose More info, then Run anyway.",
        };
        Controls.Add(unsigned);

        _status = new Label
        {
            Location = new Point(24, 322),
            Size = new Size(512, 44),
            AutoSize = false,
            BackColor = Theme.Background,
            ForeColor = Theme.Text,
            Font = Theme.Body,
            TextAlign = ContentAlignment.TopLeft,
            Text = "",
        };
        Controls.Add(_status);

        _install = new FlatButton
        {
            Text = installed ? "Repair / update" : "Install",
            Accent = true,
            Location = new Point(24, 384),
            Size = new Size(150, 36),
        };
        _install.Click += (_, _) => InstallClicked();

        _uninstall = new FlatButton
        {
            Text = "Uninstall",
            Location = new Point(184, 384),
            Size = new Size(100, 36),
            Visible = installed,
        };
        _uninstall.Click += (_, _) => UninstallClicked();

        _close = new FlatButton
        {
            Text = "Close",
            Location = new Point(446, 384),
            Size = new Size(90, 36),
        };
        _close.Click += (_, _) => Close();

        Controls.Add(_install);
        Controls.Add(_uninstall);
        Controls.Add(_close);

        MouseDown += DragWindow;
        title.MouseDown += DragWindow;
        subtitle.MouseDown += DragWindow;
        icon.MouseDown += DragWindow;

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && !_busy)
            {
                Close();
            }
        };
    }

    private void InstallClicked()
    {
        if (_installedNow)
        {
            Close();
            return;
        }

        _busy = true;
        _install.Enabled = false;
        _uninstall.Enabled = false;
        _close.Enabled = false;

        try
        {
            Installer.Install(
                _startup.Checked,
                _hwinfo != null && _hwinfo.Checked,
                true,
                Report);

            _installedNow = true;
            _install.Text = "Close";
            _uninstall.Visible = true;
            Report("Installed. The tray is running, and the wallpaper can read data now.");
        }
        catch (Exception exception)
        {
            Report("Install failed.");
            MessageBox.Show(
                this,
                exception.Message,
                "Performance Monitor",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            _busy = false;
            _install.Enabled = true;
            _uninstall.Enabled = true;
            _close.Enabled = true;
        }
    }

    private void UninstallClicked()
    {
        DialogResult answer = MessageBox.Show(
            this,
            "Remove Performance Monitor, its service and its data?",
            "Performance Monitor",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (answer != DialogResult.Yes)
        {
            return;
        }

        _busy = true;
        using ProgressForm progress = new("Removing Performance Monitor");
        progress.Show();
        Application.DoEvents();

        try
        {
            Installer.Uninstall(
                progress.Report,
                _uninstallHwinfo != null && _uninstallHwinfo.Checked);
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                this,
                exception.Message,
                "Performance Monitor",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        progress.CloseAfterOperation();
        _busy = false;
        Close();
    }

    /// <summary>Refuses every close path while an install is running.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_busy)
        {
            e.Cancel = true;
        }

        base.OnFormClosing(e);
    }

    private void Report(string message)
    {
        _status.Text = message;
        Application.DoEvents();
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

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, int wParam, int lParam);
}

/// <summary>A minimal dark progress window for the uninstaller.</summary>
internal sealed class ProgressForm : Form
{
    private readonly Label _label;
    private bool _allowClose;

    public ProgressForm(string title)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(440, 140);
        BackColor = Theme.Background;
        Font = Theme.Body;
        DoubleBuffered = true;
        ShowInTaskbar = false;

        Label heading = Ui.Label(title.ToUpperInvariant(), Theme.Section, Theme.Muted, 20, 16);
        heading.BackColor = Theme.Background;
        Controls.Add(heading);

        _label = new Label
        {
            Location = new Point(20, 44),
            Size = new Size(400, 60),
            AutoSize = false,
            BackColor = Theme.Background,
            ForeColor = Theme.Text,
            Font = Theme.Body,
            TextAlign = ContentAlignment.TopLeft,
            Text = "Starting...",
        };

        Controls.Add(_label);
    }

    /// <summary>Closes after the guarded operation has finished.</summary>
    public void CloseAfterOperation()
    {
        _allowClose = true;
        Close();
    }

    /// <summary>Refuses to close while the guarded operation is running.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
        }

        base.OnFormClosing(e);
    }

    public void Report(string message)
    {
        _label.Text = message;
        Application.DoEvents();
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
}
