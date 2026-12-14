using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace PerformanceMonitorTray;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Log.Write("tray starting " + Application.ProductVersion);

        Application.ThreadException += (_, eventArgs) => Log.Error("ui", eventArgs.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
            Log.Error("unhandled", eventArgs.ExceptionObject as Exception ?? new Exception("unknown"));

        string[] arguments = Environment.GetCommandLineArgs();

        if (arguments.Any(argument =>
                argument.Equals("--enable-gadget", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                // Same guard as the panel: HWiNFO rewrites its settings on
                // exit, so enabling the switch while it runs would be lost.

                if (HwinfoProbe.IsRunning())
                {
                    Log.Write("gadget switch not enabled: HWiNFO is running");
                    Environment.ExitCode = 1;
                    return;
                }

                HwinfoProbe.EnableGadget();
                Log.Write("gadget switch enabled from command line");
            }
            catch (Exception exception)
            {
                Log.Error("gadget switch", exception);
                Environment.ExitCode = 1;
            }

            return;
        }

        if (arguments.Any(argument =>
                argument.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                Log.Write("selftest status port " + PipeClient.GetStatus().Port);
            }
            catch (Exception exception)
            {
                Log.Error("selftest", exception);
                Environment.ExitCode = 1;
            }

            return;
        }

        if (arguments.Any(argument =>
                argument.Equals("--hwinfo-setup", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = HwinfoSetup.RunSetup();
            return;
        }

        // One tray per session. A second launch (Start Menu shortcut while
        // the tray is already running) leaves an activation note the running
        // tray picks up on its next poll, instead of a duplicate icon.

        using Mutex single = new(true, @"Local\PerformanceMonitorTray", out bool createdNew);

        if (!createdNew)
        {
            TrayActivation.Request(arguments);
            Log.Write("second tray launch forwarded to the running tray");
            return;
        }

        // There is deliberately no main form. An ApplicationContext keeps the
        // process alive on its own, so closing a dialog can never end the tray.
        Application.Run(new TrayContext());
    }
}

/// <summary>Second-instance activation through a note file in %TEMP%.</summary>
internal static class TrayActivation
{
    private static readonly string NotePath = Path.Combine(
        Path.GetTempPath(),
        "PerformanceMonitorTray.activate");

    public static void Request(string[] arguments)
    {
        string panel = PanelFor(arguments);

        if (panel.Length == 0)
        {
            return;
        }

        try
        {
            File.WriteAllText(NotePath, panel);
        }
        catch
        {
            // The running tray also polls; a lost note is not fatal.
        }
    }

    public static string Consume()
    {
        try
        {
            if (!File.Exists(NotePath))
            {
                return "";
            }

            string panel = File.ReadAllText(NotePath).Trim();
            File.Delete(NotePath);
            return panel;
        }
        catch
        {
            return "";
        }
    }

    private static string PanelFor(string[] arguments)
    {
        if (arguments.Any(argument =>
                argument.Equals("-settings", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("--settings", StringComparison.OrdinalIgnoreCase)))
        {
            return "settings";
        }

        if (arguments.Any(argument =>
                argument.Equals("-hwinfo", StringComparison.OrdinalIgnoreCase) ||
                argument.Equals("--hwinfo", StringComparison.OrdinalIgnoreCase)))
        {
            return "hwinfo";
        }

        return "";
    }
}

/// <summary>Owns the icon, the menu, the status poll and the dialogs.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _icon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _powerItem;
    private readonly Control _anchor = new();

    private StatusInfo _status = new();
    private bool _reachable;
    private int _refreshing;

    public TrayContext()
    {
        _menu = new ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            ShowImageMargin = false,
            ShowCheckMargin = false,
            BackColor = Theme.Background,
            ForeColor = Theme.Text,
            Font = Theme.Body,
            Padding = new Padding(3),
        };

        _statusItem = new ToolStripMenuItem("Connecting...") { Enabled = false };
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());

        _pauseItem = AddItem("Pause sampling", TogglePause);
        _powerItem = AddItem("Stop monitoring", TogglePower);
        AddItem("Status...", OpenWelcome);
        AddItem("Settings...", OpenSettings);
        AddItem("HWiNFO sensors...", OpenHwinfo);

        _menu.Items.Add(new ToolStripSeparator());
        AddItem("Open data folder", OpenDataFolder);
        AddItem("Open log", OpenLog);
        AddItem("Restart service (admin)", RestartService);

        _menu.Items.Add(new ToolStripSeparator());
        AddItem("Exit tray", ExitTray);

        _menu.Opening += (_, _) => RefreshSoon();

        _icon = new NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "Performance Monitor",
            ContextMenuStrip = _menu,
            Visible = true,
        };

        _icon.DoubleClick += (_, _) => OpenSettings();

        // Forces a handle so the poll thread can marshal onto the UI thread.
        _ = _anchor.Handle;

        Thread poll = new(PollLoop) { IsBackground = true, Name = "service-status" };
        poll.Start();

        ScheduleFirstRun();

        OpenRequestedPanel();
    }

    private ToolStripMenuItem AddItem(string text, Action action)
    {
        ToolStripMenuItem item = new(text) { Padding = new Padding(4, 3, 4, 3) };
        item.Click += (_, _) => action();
        _menu.Items.Add(item);
        return item;
    }

    private static Icon LoadIcon()
    {
        try
        {
            return new Icon(Path.Combine(AppContext.BaseDirectory, "app.ico"));
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    private void PollLoop()
    {
        bool failLogged = false;

        while (true)
        {
            StatusInfo status = null;
            string error = null;

            try
            {
                status = PipeClient.GetStatus();
                failLogged = false;
            }
            catch (Exception exception)
            {
                error = exception.Message;

                // Log once per outage, not every two seconds: a stopped
                // service should not churn the tray log forever.

                if (!failLogged)
                {
                    Log.Error("status poll", exception);
                    failLogged = true;
                }
            }

            try
            {
                _anchor.BeginInvoke(new Action(() => ApplyStatus(status, error)));
            }
            catch
            {
                return;
            }

            Thread.Sleep(2000);
            CheckActivation();
        }
    }

    private void CheckActivation()
    {
        string panel = TrayActivation.Consume();

        if (panel.Length == 0)
        {
            return;
        }

        Log.Write("opening requested panel from second launch");

        try
        {
            _anchor.BeginInvoke(new Action(() =>
            {
                if (panel == "hwinfo")
                {
                    OpenHwinfo();
                }
                else
                {
                    OpenSettings();
                }
            }));
        }
        catch
        {
            // The tray is shutting down.
        }
    }

    private void ApplyStatus(StatusInfo status, string error)
    {
        _reachable = status != null && error == null;

        if (!_reachable)
        {
            _status = new StatusInfo();
            _statusItem.Text = "Service unreachable";
            _pauseItem.Enabled = false;
            _powerItem.Text = "Start service (admin)";
            _powerItem.Enabled = true;
            _icon.Text = "Performance Monitor: service unreachable";
            return;
        }

        _status = status;

        if (!status.Running)
        {
            _statusItem.Text = "Monitoring off";
            _pauseItem.Enabled = false;
            _powerItem.Text = "Start monitoring";
            _icon.Text = "Performance Monitor: monitoring off";
            return;
        }

        _statusItem.Text = status.Paused
            ? "Paused, port " + status.Port
            : "Running on port " + status.Port;

        _pauseItem.Text = status.Paused ? "Resume sampling" : "Pause sampling";
        _pauseItem.Enabled = true;
        _powerItem.Text = "Stop monitoring";
        _powerItem.Enabled = true;

        _icon.Text = status.Paused
            ? "Performance Monitor: paused"
            : "Performance Monitor: running on " + status.Port;
    }

    private void RefreshSoon()
    {
        // Single-flight: the service pipe is handled one connection at a
        // time per instance, so overlapping refreshes only manufacture
        // connect timeouts and an out-of-order status overwrite.

        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                StatusInfo status = null;
                string error = null;

                try
                {
                    status = PipeClient.GetStatus();
                }
                catch (Exception exception)
                {
                    // The poll loop owns failure logging; this refresh only
                    // needs to show the unreachable state.
                    error = exception.Message;
                }

                try
                {
                    _anchor.BeginInvoke(new Action(() => ApplyStatus(status, error)));
                }
                catch
                {
                    // The tray is shutting down.
                }
            }
            finally
            {
                Volatile.Write(ref _refreshing, 0);
            }
        });
    }

    private void TogglePause()
    {
        try
        {
            PipeClient.SendCommand(_status.Paused ? "resume" : "pause");
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }

        RefreshSoon();
    }

    private void TogglePower()
    {
        if (!_reachable)
        {
            RestartService();
            return;
        }

        try
        {
            PipeClient.SendCommand(_status.Running ? "off" : "on");
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }

        RefreshSoon();
    }

    private void OpenSettings()
    {
        if (!_reachable)
        {
            ShowError("The service is not reachable, so settings cannot be changed. Start the service first.");
            return;
        }

        try
        {
            using SettingsForm form = new(_status);
            form.ShowDialog();
        }
        catch (Exception exception)
        {
            Log.Error("settings panel", exception);
            ShowError(exception.Message);
        }

        RefreshSoon();
    }

    private void OpenWelcome()
    {
        try
        {
            using WelcomeForm form = new(_status, OpenSettings, OpenHwinfo);
            form.ShowDialog();
        }
        catch (Exception exception)
        {
            Log.Error("status panel", exception);
            ShowError(exception.Message);
        }

        RefreshSoon();
    }

    /// <summary>
    /// Shows the status window once after a fresh install, so the user sees
    /// whether the wallpaper is connected without finding the tray menu.
    /// </summary>
    private void ScheduleFirstRun()
    {
        if (WelcomeState.Shown)
        {
            return;
        }

        WelcomeState.MarkShown();

        Thread starter = new(() =>
        {
            // Give the first status poll time to land.
            Thread.Sleep(1800);

            try
            {
                _anchor.BeginInvoke(new Action(OpenWelcome));
            }
            catch
            {
                // The tray is shutting down.
            }
        })
        {
            IsBackground = true,
            Name = "first-run",
        };

        starter.Start();
    }

    private void OpenHwinfo()
    {
        try
        {
            using HwinfoForm form = new(_status);
            form.ShowDialog();
        }
        catch (Exception exception)
        {
            Log.Error("hwinfo panel", exception);
            ShowError(exception.Message);
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "\"" + DataFolder() + "\"",
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private void OpenLog()
    {
        string path = Path.Combine(DataFolder(), "performance_monitor_go.log");

        if (!File.Exists(path))
        {
            ShowError("The service has not written a log yet.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            ShowError(exception.Message);
        }
    }

    private void RestartService()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -WindowStyle Hidden -Command \"Restart-Service -Name PerformanceMonitor -Force\"",
                Verb = "runas",
                UseShellExecute = true,
            });
        }
        catch (Exception exception)
        {
            // Cancelling the UAC prompt is not an error worth a dialog.
            Log.Write("restart service: " + exception.Message);
        }
    }

    private void ExitTray()
    {
        _icon.Visible = false;
        _icon.Dispose();
        ExitThread();
    }

    private static string DataFolder()
    {
        string basePath = Environment.GetEnvironmentVariable("ProgramData") ?? @"C:\ProgramData";
        return Path.Combine(basePath, "PerformanceMonitor");
    }

    private static void ShowError(string message)
    {
        MessageBox.Show(
            message,
            "Performance Monitor",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }

    private void OpenRequestedPanel()
    {
        string[] arguments = Environment.GetCommandLineArgs();

        bool settings = arguments.Any(argument =>
            argument.Equals("-settings", StringComparison.OrdinalIgnoreCase) ||
            argument.Equals("--settings", StringComparison.OrdinalIgnoreCase));

        bool hwinfo = arguments.Any(argument =>
            argument.Equals("-hwinfo", StringComparison.OrdinalIgnoreCase) ||
            argument.Equals("--hwinfo", StringComparison.OrdinalIgnoreCase));

        if (!settings && !hwinfo)
        {
            return;
        }

        Log.Write("opening requested panel");

        Thread opener = new(() =>
        {
            // Let the first status poll land so the panel opens with real values.
            Thread.Sleep(1200);

            try
            {
                _anchor.BeginInvoke(new Action(() =>
                {
                    if (settings)
                    {
                        OpenSettings();
                    }
                    else
                    {
                        OpenHwinfo();
                    }
                }));
            }
            catch
            {
                // The tray is shutting down.
            }
        })
        {
            IsBackground = true,
            Name = "panel-opener",
        };

        opener.Start();
    }
}

/// <summary>Dark colours for the context menu.</summary>
internal sealed class DarkColorTable : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground => Theme.Background;
    public override Color MenuItemSelected => Theme.Surface;
    public override Color MenuItemSelectedGradientBegin => Theme.Surface;
    public override Color MenuItemSelectedGradientEnd => Theme.Surface;
    public override Color MenuItemBorder => Theme.Border;
    public override Color MenuBorder => Theme.Border;
    public override Color SeparatorDark => Theme.Border;
    public override Color SeparatorLight => Theme.Border;
}

internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
{
    public DarkMenuRenderer() : base(new DarkColorTable())
    {
        RoundedEdges = false;
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Theme.Text : Theme.Muted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;

        using Pen pen = new(Theme.Border);
        e.Graphics.DrawLine(pen, 10, y, e.ToolStrip.Width - 10, y);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using Pen pen = new(Theme.Border);
        e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }
}
