using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PerformanceMonitorTray;

/// <summary>Remembers whether the first run window has been shown.</summary>
internal static class WelcomeState
{
    private const string KeyPath = @"Software\PerformanceMonitor";
    private const string ValueName = "WelcomeShown";

    public static bool Shown
    {
        get
        {
            using RegistryKey key = Registry.CurrentUser.OpenSubKey(KeyPath, false);
            object value = key?.GetValue(ValueName);

            try
            {
                return value != null && Convert.ToInt32(value) != 0;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void MarkShown()
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(KeyPath)
            ?? throw new InvalidOperationException("the tray state key is not writable");

        key.SetValue(ValueName, 1, RegistryValueKind.DWord);
    }
}

/// <summary>
/// The first run and status panel. It answers the only question a new user has:
/// is the wallpaper actually reading values, and what is still missing.
/// </summary>
internal sealed class WelcomeForm : Form
{
    private readonly StatusInfo _status;
    private readonly Action _openSettings;
    private readonly Action _openHwinfo;

    public WelcomeForm(StatusInfo status, Action openSettings, Action openHwinfo)
    {
        _status = status;
        _openSettings = openSettings;
        _openHwinfo = openHwinfo;

        Text = "Performance Monitor Status";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(520, 420);
        BackColor = Theme.Background;
        Font = Theme.Body;
        DoubleBuffered = true;
        KeyPreview = true;
        ShowInTaskbar = false;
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
            // The text header stands on its own.
        }

        Label title = Ui.Label("PERFORMANCE MONITOR", Theme.Title, Theme.Text, 62, 14);
        Label subtitle = Ui.Label("Installation check", Theme.Small, Theme.Muted, 62, 38);

        FlatButton closeButton = new()
        {
            Text = "x",
            Font = Theme.Heading,
            Location = new Point(472, 14),
            Size = new Size(30, 30),
        };
        closeButton.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { icon, title, subtitle, closeButton });

        RoundedPanel facts = new()
        {
            Location = new Point(24, 76),
            Size = new Size(472, 148),
        };
        Controls.Add(facts);

        AddRow(facts, "Service", ServiceText(status), 14);
        AddRow(facts, "GPU", GpuText(status), 46);
        AddRow(facts, "HWiNFO", HwinfoText(status, HwinfoProbe.Diagnose(status.UserSid)), 78);
        AddRow(facts, "Wallpaper", WallpaperText(status), 110);

        Label explanation = new()
        {
            Location = new Point(24, 240),
            Size = new Size(472, 96),
            AutoSize = false,
            BackColor = Theme.Background,
            ForeColor = Theme.Text,
            Font = Theme.Body,
            TextAlign = ContentAlignment.TopLeft,
            Text = Explanation(status),
        };
        Controls.Add(explanation);

        FlatButton settings = new()
        {
            Text = "Settings",
            Location = new Point(24, 360),
            Size = new Size(100, 34),
        };
        settings.Click += (_, _) =>
        {
            // Stay open underneath: closing this first meant closing the
            // child panel left the user on the desktop with no way back.
            _openSettings();
        };

        FlatButton hwinfo = new()
        {
            Text = "HWiNFO sensors",
            Location = new Point(134, 360),
            Size = new Size(130, 34),
        };
        hwinfo.Click += (_, _) =>
        {
            _openHwinfo();
        };

        FlatButton done = new()
        {
            Text = "Close",
            Accent = true,
            Location = new Point(402, 360),
            Size = new Size(94, 34),
        };
        done.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { settings, hwinfo, done });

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

    private static void AddRow(RoundedPanel panel, string label, string value, int y)
    {
        Label name = new()
        {
            Text = label,
            Font = Theme.Body,
            ForeColor = Theme.Muted,
            BackColor = Theme.Surface,
            AutoSize = true,
            Location = new Point(16, y),
        };

        Label text = new()
        {
            Text = value,
            Font = Theme.Body,
            ForeColor = Theme.Text,
            BackColor = Theme.Surface,
            AutoSize = true,
            Location = new Point(120, y),
        };

        panel.Controls.Add(name);
        panel.Controls.Add(text);
    }

    private static string ServiceText(StatusInfo status)
    {
        if (!status.Running)
        {
            return "not running";
        }

        return status.Paused
            ? "paused, port " + status.Port
            : "running on port " + status.Port;
    }

    private static string GpuText(StatusInfo status)
    {
        switch ((status.GPUBackend ?? "").ToLowerInvariant())
        {
            case "nvml":
                return "NVIDIA, temperature available";
            case "wddm":
                return "AMD or Intel, WDDM counters";
            default:
                return "not available";
        }
    }

    private static string HwinfoText(StatusInfo status, HwinfoDiagnosis diagnosis)
    {
        if (status.HwinfoSensors > 0)
        {
            return status.HwinfoSensors + " readings published";
        }

        if (!diagnosis.Installed)
        {
            return "not installed, temperatures missing";
        }

        if (!diagnosis.Running)
        {
            return "installed but not running, temperatures missing";
        }

        if (diagnosis.Sensors > 0)
        {
            return "publishing for your session but the service cannot see them";
        }

        return "running but no readings ticked for Gadget, temperatures missing";
    }

    private static string WallpaperText(StatusInfo status)
    {
        if (status.Requests <= 0 || status.LastRequestSecondsAgo < 0)
        {
            return "no requests yet";
        }

        if (status.LastRequestSecondsAgo <= 5)
        {
            return "connected, request " + Math.Round(status.LastRequestSecondsAgo) + "s ago";
        }

        return "last request " + Math.Round(status.LastRequestSecondsAgo) + "s ago";
    }

    private static string Explanation(StatusInfo status)
    {
        bool connected = status.Requests > 0 && status.LastRequestSecondsAgo >= 0 &&
                         status.LastRequestSecondsAgo <= 10;

        if (connected)
        {
            return "The wallpaper is reading values. It can show CPU, memory, disk, network, and GPU " +
                   "usage and VRAM. " + (status.HwinfoSensors > 0
                       ? "Temperatures are coming from HWiNFO."
                       : "CPU temperature, and GPU temperature on AMD and Intel, need HWiNFO. Open the HWiNFO panel to enable it.");
        }

        return "No wallpaper has asked for data yet. Open Wallpaper Engine and select a supported " +
               "wallpaper. The endpoint is http://127.0.0.1:" + status.Port + "/performance. " +
               "Temperatures need HWiNFO; everything else works without it.";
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

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, int wParam, int lParam);
}
