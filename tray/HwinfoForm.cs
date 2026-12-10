using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PerformanceMonitorTray;

internal sealed class HwinfoDiagnosis
{
    public bool Installed { get; set; }
    public string InstallPath { get; set; } = "";
    public bool Running { get; set; }
    public int Sensors { get; set; }
}

/// <summary>Detects the install, the process and the Gadget values separately.</summary>
internal static class HwinfoProbe
{
    public static HwinfoDiagnosis Diagnose(string userSid)
    {
        string path = FindInstallPath();

        return new HwinfoDiagnosis
        {
            Installed = path.Length > 0,
            InstallPath = path,
            Running = IsRunning(),
            Sensors = CountSensors(userSid),
        };
    }

    public static string FindWinget()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string candidate = Path.Combine(local, "Microsoft", "WindowsApps", "winget.exe");
        return File.Exists(candidate) ? candidate : "winget.exe";
    }

    /// <summary>The global "Enable reporting to Gadget" switch.</summary>
    public static bool GadgetEnabled
    {
        get
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\HWiNFO64\Sensors",
                    false);

                object value = key?.GetValue("EnableVSB");

                return value != null && Convert.ToInt32(value) != 0;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Turns the global Gadget switch on. HWiNFO must not be running, because it
    /// holds its settings in memory and rewrites them on exit.
    /// </summary>
    public static void EnableGadget()
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\HWiNFO64\Sensors")
            ?? throw new InvalidOperationException("the HWiNFO settings key is not writable");

        key.SetValue("EnableVSB", 1, RegistryValueKind.DWord);
    }

    private static string FindInstallPath()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        string[] candidates =
        {
            Path.Combine(programFiles, "HWiNFO64", "HWiNFO64.exe"),
            Path.Combine(programFilesX86, "HWiNFO64", "HWiNFO64.exe"),
            Path.Combine(programFiles, "HWiNFO32", "HWiNFO32.exe"),
        };

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return "";
    }

    public static bool IsRunning()
    {
        return ProcessExists("HWiNFO64") || ProcessExists("HWiNFO32");
    }    private static bool ProcessExists(string name)
    {
        try
        {
            Process[] processes = Process.GetProcessesByName(name);

            foreach (Process process in processes)
            {
                process.Dispose();
            }

            return processes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static int CountSensors(string userSid)
    {
        if (!string.IsNullOrWhiteSpace(userSid))
        {
            int perUser = CountLabels(
                Registry.Users,
                userSid + @"\SOFTWARE\HWiNFO64\VSB");

            if (perUser > 0)
            {
                return perUser;
            }
        }

        int machine = CountLabels(Registry.LocalMachine, @"SOFTWARE\HWiNFO64\VSB");

        if (machine > 0)
        {
            return machine;
        }

        return CountLabels(Registry.CurrentUser, @"SOFTWARE\HWiNFO64\VSB");
    }

    private static int CountLabels(RegistryKey root, string path)
    {
        try
        {
            using RegistryKey key = root.OpenSubKey(path, false);

            if (key == null)
            {
                return 0;
            }

            int count = 0;

            foreach (string name in key.GetValueNames())
            {
                if (!name.StartsWith("Label", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (int.TryParse(name.Substring(5), out _))
                {
                    count++;
                }
            }

            return count;
        }
        catch
        {
            return 0;
        }
    }
}

/// <summary>The HWiNFO explanation and installer panel.</summary>
internal sealed class HwinfoForm : Form
{
    private readonly StatusInfo _status;

    private readonly Label _installedValue;
    private readonly Label _runningValue;
    private readonly Label _gadgetValue;
    private readonly Label _sensorsValue;
    private readonly Label _guidance;
    private readonly FlatButton _enableGadget;
    private readonly FlatButton _install;
    private readonly FlatButton _download;
    private readonly FlatButton _launch;

    private HwinfoDiagnosis _diagnosis;

    public HwinfoForm(StatusInfo status)
    {
        _status = status;
        _diagnosis = HwinfoProbe.Diagnose(status.UserSid);

        Text = "HWiNFO sensors";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(560, 470);
        BackColor = Theme.Background;
        Font = Theme.Body;
        DoubleBuffered = true;
        KeyPreview = true;
        ShowInTaskbar = false;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);

        Label title = Ui.Label("HWiNFO SENSORS", Theme.Title, Theme.Text, 20, 14);
        Label subtitle = Ui.Label(
            "Optional source for temperatures, clocks and fan speeds",
            Theme.Small,
            Theme.Muted,
            20,
            38);

        FlatButton closeButton = new()
        {
            Text = "x",
            Font = Theme.Heading,
            Location = new Point(512, 14),
            Size = new Size(30, 30),
        };
        closeButton.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { title, subtitle, closeButton });

        RoundedPanel facts = new()
        {
            Location = new Point(20, 72),
            Size = new Size(520, 128),
        };
        Controls.Add(facts);

        facts.Controls.Add(SurfaceLabel("Installed", 16, 12));
        _installedValue = SurfaceLabel("", 140, 12);
        _installedValue.AutoSize = false;
        _installedValue.Size = new Size(360, 18);
        _installedValue.AutoEllipsis = true;
        facts.Controls.Add(_installedValue);

        facts.Controls.Add(SurfaceLabel("Running", 16, 38));
        _runningValue = SurfaceLabel("", 140, 38);
        facts.Controls.Add(_runningValue);

        facts.Controls.Add(SurfaceLabel("Gadget switch", 16, 64));
        _gadgetValue = SurfaceLabel("", 140, 64);
        facts.Controls.Add(_gadgetValue);

        _enableGadget = new FlatButton
        {
            Text = "Turn on Gadget switch",
            Accent = true,
            Font = Theme.Small,
            Location = new Point(350, 86),
            Size = new Size(154, 28),
        };
        _enableGadget.Click += (_, _) => EnableGadgetSwitch();
        facts.Controls.Add(_enableGadget);

        facts.Controls.Add(SurfaceLabel("Sensors on Gadget", 16, 90));
        _sensorsValue = SurfaceLabel("", 140, 90);
        facts.Controls.Add(_sensorsValue);

        RoundedPanel guidancePanel = new()
        {
            Location = new Point(20, 206),
            Size = new Size(520, 178),
        };
        Controls.Add(guidancePanel);

        _guidance = new Label
        {
            Location = new Point(14, 12),
            Size = new Size(492, 154),
            AutoSize = false,
            BackColor = Theme.Surface,
            ForeColor = Theme.Text,
            Font = Theme.Body,
            TextAlign = ContentAlignment.TopLeft,
        };
        guidancePanel.Controls.Add(_guidance);

        _install = new FlatButton
        {
            Text = "Install with winget",
            Accent = true,
            Location = new Point(20, 410),
            Size = new Size(150, 34),
        };
        _install.Click += (_, _) => InstallWinget();

        _download = new FlatButton
        {
            Text = "Download page",
            Location = new Point(180, 410),
            Size = new Size(130, 34),
        };
        _download.Click += (_, _) => OpenUrl("https://www.hwinfo.com/download/");

        _launch = new FlatButton
        {
            Text = "Launch HWiNFO",
            Location = new Point(20, 410),
            Size = new Size(130, 34),
        };
        _launch.Click += (_, _) => LaunchHwinfo();

        FlatButton check = new()
        {
            Text = "Check again",
            Location = new Point(330, 410),
            Size = new Size(100, 34),
        };
        check.Click += (_, _) =>
        {
            _diagnosis = HwinfoProbe.Diagnose(_status.UserSid);
            RefreshState();
        };

        FlatButton close = new()
        {
            Text = "Close",
            Location = new Point(442, 410),
            Size = new Size(98, 34),
        };
        close.Click += (_, _) => Close();

        Controls.AddRange(new Control[] { _install, _download, _launch, check, close });

        MouseDown += DragWindow;
        title.MouseDown += DragWindow;
        subtitle.MouseDown += DragWindow;

        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape)
            {
                Close();
            }
        };

        RefreshState();
    }

    private static Label SurfaceLabel(string text, int x, int y)
        => new()
        {
            Text = text,
            Font = Theme.Body,
            ForeColor = Theme.Muted,
            BackColor = Theme.Surface,
            AutoSize = true,
            Location = new Point(x, y),
        };

    private void RefreshState()
    {
        bool gadgetEnabled = HwinfoProbe.GadgetEnabled;

        _installedValue.Text = _diagnosis.Installed ? _diagnosis.InstallPath : "not found";
        _runningValue.Text = _diagnosis.Running ? "yes" : "no";
        _gadgetValue.Text = gadgetEnabled ? "on" : "off";
        _sensorsValue.Text = _diagnosis.Sensors.ToString();
        _enableGadget.Visible = !gadgetEnabled;

        if (_diagnosis.Sensors > 0)
        {
            _guidance.Text =
                "HWiNFO is publishing " + _diagnosis.Sensors + " readings, and the service can see them.\n\n" +
                "The service re-reads the registry every five seconds, so the wallpaper picks them up on its own.\n\n" +
                "If one value is missing, tick \"Report value in gadget\" for that reading in HWiNFO and press Check again.";
        }
        else if (!_diagnosis.Installed)
        {
            _guidance.Text =
                "HWiNFO is not installed.\n\n" +
                "HWiNFO publishes the readings Windows cannot read: CPU die temperature, clocks, fan speeds and voltages.\n\n" +
                "Use the install or download button, then start HWiNFO once in sensors-only mode and press Check again.";
        }
        else if (!gadgetEnabled)
        {
            _guidance.Text =
                "The Gadget switch is off.\n\n" +
                "Press \"Turn on Gadget switch\" above. If HWiNFO is running, close it first: it holds settings in memory and rewrites them on exit.\n\n" +
                "The same switch is in HWiNFO: Sensors window > gear (Settings) > HWiNFO Gadget > \"Enable reporting to Gadget\".";
        }
        else
        {
            _guidance.Text =
                "The Gadget switch is on, but no readings are published yet.\n\n" +
                "In HWiNFO: Sensors window > gear (Settings) > HWiNFO Gadget > tick every reading you want under \"Report value in gadget\" > OK.\n\n" +
                "Leave HWiNFO running. The service re-reads the registry every five seconds, so nothing needs restarting.";
        }

        _install.Visible = !_diagnosis.Installed;
        _download.Visible = !_diagnosis.Installed;
        _launch.Visible = _diagnosis.Installed && !_diagnosis.Running;

        int x = 20;

        foreach (FlatButton button in new[] { _install, _download, _launch })
        {
            if (!button.Visible)
            {
                continue;
            }

            button.Left = x;
            x += button.Width + 10;
        }
    }

    private void EnableGadgetSwitch()
    {
        if (HwinfoProbe.IsRunning())
        {
            ShowError(
                "HWiNFO is running. It rewrites its settings when it exits, so close HWiNFO first, then press this button again.");
            return;
        }

        try
        {
            HwinfoProbe.EnableGadget();
            _diagnosis = HwinfoProbe.Diagnose(_status.UserSid);
            RefreshState();
        }
        catch (Exception exception)
        {
            ShowError("Could not change the Gadget switch: " + exception.Message);
        }
    }

    private void InstallWinget()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = HwinfoProbe.FindWinget(),
                Arguments = "install --id REALiX.HWiNFO -e --source winget --accept-package-agreements --accept-source-agreements",
                Verb = "runas",
                UseShellExecute = true,
            });

            MessageBox.Show(
                this,
                "Finish the winget window, then press Check again.",
                "HWiNFO",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception exception)
        {
            ShowError("winget could not start: " + exception.Message + "\n\nUse the download page instead.");
        }
    }

    private void LaunchHwinfo()
    {
        if (_diagnosis.InstallPath.Length == 0)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(_diagnosis.InstallPath) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private void ShowError(string message)
        => MessageBox.Show(this, message, "Performance Monitor", MessageBoxButtons.OK, MessageBoxIcon.Error);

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
