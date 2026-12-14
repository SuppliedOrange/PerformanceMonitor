using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PerformanceMonitorSetup;

/// <summary>
/// Installs, repairs and removes the service, tray and shortcuts. Every action
/// is idempotent so running setup over an existing install works as an update.
/// </summary>
internal static class Installer
{
    private const string ServiceName = "PerformanceMonitor";
    private const string DisplayName = "Performance Monitor Service";
    private const string Description = "System performance monitoring service for Wallpaper Engine";
    private const string RunValueName = "PerformanceMonitorTray";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PerformanceMonitor";

    public static string InstallDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PerformanceMonitor");

    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

    public static bool IsInstalled
    {
        get
        {
            using RegistryKey key = Registry.LocalMachine.OpenSubKey(UninstallKey, false);
            return key != null;
        }
    }

    public static bool HwinfoInstalled
    {
        get
        {
            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return File.Exists(Path.Combine(programFiles, "HWiNFO64", "HWiNFO64.exe")) ||
                File.Exists(Path.Combine(programFiles, "HWiNFO32", "HWiNFO32.exe"));
        }
    }

    public static void Install(bool loginStartup, bool installHwinfo, bool interactive, Action<string> report)
    {
        report("Stopping any existing service...");
        StopService(report);

        report("Stopping the old tray...");
        StopTray();

        report("Copying files...");
        Directory.CreateDirectory(InstallDirectory);

        Extract("PerformanceMonitor-Go.exe", Path.Combine(InstallDirectory, "PerformanceMonitor-Go.exe"));
        Extract("PerformanceMonitorTray.exe", Path.Combine(InstallDirectory, "PerformanceMonitorTray.exe"));
        Extract("app.ico", Path.Combine(InstallDirectory, "app.ico"));
        CopySelfToUninstaller();

        report("Creating the service...");
        CreateService();

        // Register the uninstall entry before the cosmetic steps, so a
        // failure there still leaves a repairable, uninstallable install.
        WriteUninstallEntry();

        report("Creating the shortcut...");
        CreateShortcut();
        RemoveLegacyShortcut();

        if (loginStartup)
        {
            SetLoginStartup();
        }
        else
        {
            RemoveLoginStartup();
        }

        report("Starting the tray...");
        StartTray();

        if (installHwinfo && !HwinfoInstalled)
        {
            InstallHwinfo(interactive, report);
        }

        report("Installed. The tray is running.");
    }

    public static void Uninstall(Action<string> report, bool uninstallHwinfo = false)
    {
        report("Stopping the service...");
        StopService(report);

        report("Stopping the tray...");
        StopTray();

        report("Removing shortcuts and login entry...");
        RemoveLoginStartupEverywhere();
        RemoveTrayState();
        RemoveShortcuts();
        report("Removing data...");
        TryDeleteDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "PerformanceMonitor"));

        report("Removing files...");
        ScheduleDirectoryDelete(InstallDirectory);

        // HWiNFO is a separate product the user may want to keep for other
        // tools, so removing it is always an explicit extra choice, never a
        // side effect of uninstalling this app.
        if (uninstallHwinfo && HwinfoInstalled)
        {
            report("Uninstalling HWiNFO...");
            UninstallHwinfo(report);
        }

        // The Apps and Features entry goes last, after the files it points
        // at are gone, so a failed cleanup keeps a working retry path.
        RemoveUninstallEntry();
    }

    private static void StopService(Action<string> report)
    {
        ServiceController service = null;

        try
        {
            service = new ServiceController(ServiceName);
            _ = service.Status;
        }
        catch
        {
            service?.Dispose();
            return;
        }

        try
        {
            if (service.Status != ServiceControllerStatus.Stopped)
            {
                report("Stopping the service...");

                try
                {
                    service.Stop();
                    service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
                catch
                {
                    // A stuck stop is still followed by a delete.
                }
            }
        }
        finally
        {
            service.Dispose();
        }

        report("Deleting the service...");
        Run("sc.exe", "delete " + ServiceName, 20000, out _);

        for (int attempt = 0; attempt < 40; attempt++)
        {
            if (!ServiceExists())
            {
                return;
            }

            Thread.Sleep(250);
        }

        // Proceeding anyway would copy binaries over a service that may
        // still be running them; fail loudly with the retry path intact.
        throw new InvalidOperationException(
            "The previous PerformanceMonitor service is still present. Reboot, or remove it with sc.exe delete PerformanceMonitor, then run setup again.");
    }

    private static bool ServiceExists()
    {
        ServiceController service = null;

        try
        {
            service = new ServiceController(ServiceName);
            _ = service.Status;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            service?.Dispose();
        }
    }

    private static void CreateService()
    {
        string binary = Path.Combine(InstallDirectory, "PerformanceMonitor-Go.exe");

        string arguments =
            "create " + ServiceName +
            " binPath= \"" + binary + "\"" +
            " start= auto" +
            " DisplayName= \"" + DisplayName + "\"";

        int code = Run("sc.exe", arguments, 20000, out string output);

        if (code != 0)
        {
            throw new InvalidOperationException("Could not create the service: " + output);
        }

        Run("sc.exe", "description " + ServiceName + " \"" + Description + "\"", 20000, out _);
        Run("sc.exe", "failure " + ServiceName + " reset= 86400 actions= restart/60000/restart/60000/restart/60000", 20000, out _);
        Run("sc.exe", "start " + ServiceName, 20000, out output);

        using ServiceController service = new(ServiceName);

        try
        {
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException(
                "The service was created but did not start. " + exception.Message + "\n\n" + output);
        }
    }

    private static void Extract(string suffix, string target)
    {
        using Stream stream = OpenResource(suffix)
            ?? throw new InvalidOperationException("The installer is missing " + suffix + ".");

        // Write beside the target, then replace in one move, so a failed
        // copy never leaves a truncated executable behind.
        string temporary = target + ".tmp";

        using (FileStream file = File.Create(temporary))
        {
            stream.CopyTo(file);
        }

        // MOVEFILE_REPLACE_EXISTING (0x1) | MOVEFILE_COPY_ALLOWED (0x2).
        if (!MoveFileEx(temporary, target, 0x3))
        {
            try
            {
                File.Delete(temporary);
            }
            catch
            {
                // The failure below is the one that matters.
            }

            throw new InvalidOperationException("Could not install " + Path.GetFileName(target) + ".");
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, int flags);

    private static Stream OpenResource(string suffix)
    {
        Assembly assembly = Assembly.GetExecutingAssembly();

        string name = assembly.GetManifestResourceNames()
            .FirstOrDefault(candidate => candidate.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

        return name == null ? null : assembly.GetManifestResourceStream(name);
    }

    private static void CopySelfToUninstaller()
    {
        string target = Path.Combine(InstallDirectory, "Uninstall.exe");

        if (string.Equals(Application.ExecutablePath, target, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        File.Copy(Application.ExecutablePath, target, true);
    }

    private static void CreateShortcut()
    {
        string programs = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            "Programs");

        Directory.CreateDirectory(programs);

        string linkPath = Path.Combine(programs, "Performance Monitor.lnk");
        Type shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell is unavailable.");

        dynamic shell = Activator.CreateInstance(shellType);
        dynamic shortcut = shell.CreateShortcut(linkPath);

        shortcut.TargetPath = Path.Combine(InstallDirectory, "PerformanceMonitorTray.exe");
        shortcut.Arguments = "-settings";
        shortcut.WorkingDirectory = InstallDirectory;
        shortcut.IconLocation = Path.Combine(InstallDirectory, "app.ico");
        shortcut.Description = "Performance Monitor settings";
        shortcut.Save();
    }

    private static void RemoveLegacyShortcut()
    {
        string programs = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs));

        TryDeleteFile(Path.Combine(programs, "Performance Monitor.lnk"));
    }

    private static void RemoveShortcuts()
    {
        string common = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            "Programs");

        string perUser = Environment.GetFolderPath(Environment.SpecialFolder.Programs);

        TryDeleteFile(Path.Combine(common, "Performance Monitor.lnk"));
        TryDeleteFile(Path.Combine(perUser, "Performance Monitor.lnk"));
    }

    private static void SetLoginStartup()
    {
        using RegistryKey key = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Run")
            ?? throw new InvalidOperationException("The login Run key is not writable.");

        key.SetValue(
            RunValueName,
            "\"" + Path.Combine(InstallDirectory, "PerformanceMonitorTray.exe") + "\"");
    }

    private static void RemoveLoginStartup()
    {
        using RegistryKey key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Run",
            true);

        key?.DeleteValue(RunValueName, false);
    }

    // Uninstall cleanup across every loaded user hive, so other users do
    // not keep a Run entry pointing at a deleted tray. Best effort per
    // hive: one that cannot be opened must not block the rest.
    // The tray's own state: its first-run marker key and temp log files.
    // Leaving the marker behind suppressed the first-run window on the
    // next install, which reads as leftover junk rather than a preference.
    private static void RemoveTrayState()
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\PerformanceMonitor", false);
        }
        catch
        {
            // Best effort: a locked or already-gone key must not block uninstall.
        }

        try
        {
            foreach (string sid in Registry.Users.GetSubKeyNames())
            {
                if (!sid.StartsWith("S-1-") || sid.EndsWith("_Classes"))
                {
                    continue;
                }

                try
                {
                    using RegistryKey hive = Registry.Users.OpenSubKey(sid, true);
                    hive?.DeleteSubKeyTree(@"Software\PerformanceMonitor", false);
                }
                catch
                {
                    // One user's hive must not block the rest.
                }
            }
        }
        catch
        {
            // Enumeration itself is best effort.
        }

        foreach (string name in new[] { "PerformanceMonitorTray.log", "PerformanceMonitorTray.activate" })
        {
            try
            {
                File.Delete(Path.Combine(Path.GetTempPath(), name));
            }
            catch
            {
                // A log still held by a dying tray process may not delete;
                // it is in %TEMP% and harmless.
            }
        }
    }

    private static void RemoveLoginStartupEverywhere()
    {
        RemoveLoginStartup();

        try
        {
            foreach (string sid in Registry.Users.GetSubKeyNames())
            {
                if (!sid.StartsWith("S-1-") || sid.EndsWith("_Classes"))
                {
                    continue;
                }

                try
                {
                    using RegistryKey key = Registry.Users.OpenSubKey(
                        sid + @"\Software\Microsoft\Windows\CurrentVersion\Run",
                        true);

                    key?.DeleteValue(RunValueName, false);
                }
                catch
                {
                    // One user's hive must not block the rest.
                }
            }
        }
        catch
        {
            // Enumeration itself is best effort.
        }
    }

    private static void WriteUninstallEntry()
    {
        using RegistryKey key = Registry.LocalMachine.CreateSubKey(UninstallKey)
            ?? throw new InvalidOperationException("The uninstall registry key is not writable.");

        string tray = Path.Combine(InstallDirectory, "PerformanceMonitorTray.exe");
        string uninstaller = Path.Combine(InstallDirectory, "Uninstall.exe");

        key.SetValue("DisplayName", "Performance Monitor");
        key.SetValue("DisplayVersion", Version);
        key.SetValue("Publisher", "PerformanceMonitor-Go");
        key.SetValue("InstallLocation", InstallDirectory);
        key.SetValue("DisplayIcon", tray);
        key.SetValue("UninstallString", "\"" + uninstaller + "\" /uninstall");
        key.SetValue("QuietUninstallString", "\"" + uninstaller + "\" /uninstall /silent");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", EstimateSize(), RegistryValueKind.DWord);
    }

    private static int EstimateSize()
    {
        long bytes = 0;

        try
        {
            foreach (string file in Directory.GetFiles(InstallDirectory))
            {
                bytes += new FileInfo(file).Length;
            }
        }
        catch
        {
            // A size estimate is not worth failing an install over.
        }

        return (int)Math.Max(1, bytes / 1024);
    }

    private static void RemoveUninstallEntry()
    {
        Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
    }

    private static void StartTray()
    {
        string tray = Path.Combine(InstallDirectory, "PerformanceMonitorTray.exe");

        try
        {
            // Explorer launches it at the user's integrity level, not the
            // installer's elevated token.
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + tray + "\"")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            try
            {
                Process.Start(tray);
            }
            catch
            {
                // The shortcut still works.
            }
        }
    }

    private static void StopTray()
    {
        foreach (Process process in Process.GetProcessesByName("PerformanceMonitorTray"))
        {
            try
            {
                process.Kill();
                process.WaitForExit(5000);
            }
            catch
            {
                // A tray that refuses to die is replaced on next login.
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static void InstallHwinfo(bool interactive, Action<string> report)
    {
        string winget = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "WindowsApps",
            "winget.exe");

        const string arguments =
            "install --id REALiX.HWiNFO -e --source winget --accept-package-agreements --accept-source-agreements";

        if (!File.Exists(winget))
        {
            if (!interactive)
            {
                throw new InvalidOperationException(
                    "winget is not available; install HWiNFO from hwinfo.com.");
            }

            try
            {
                Process.Start(new ProcessStartInfo("https://www.hwinfo.com/download/")
                {
                    UseShellExecute = true,
                });
            }
            catch
            {
                // The message below still explains where to get it.
            }

            MessageBox.Show(
                "winget is not available. Install HWiNFO from hwinfo.com, then open the tray's HWiNFO panel.",
                "Performance Monitor",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);

            return;
        }

        report("Installing HWiNFO, this can take a minute...");

        if (!interactive)
        {
            string result = RunCapture(winget, arguments, 300000);

            if (!HwinfoInstalled)
            {
                throw new InvalidOperationException(
                    "HWiNFO did not install.\n\n" + Trim(result));
            }

            return;
        }

        string output = "";
        Exception failure = null;

        // Keep the setup window responsive while winget downloads and runs the
        // Inno installer. The winget console is hidden; the progress window says
        // what is happening, and the result is reported afterwards.
        using ProgressForm progress = new("Installing HWiNFO");
        progress.Show();
        Application.DoEvents();

        Thread worker = new(() =>
        {
            try
            {
                output = RunCapture(winget, arguments, 300000);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        })
        {
            IsBackground = true,
            Name = "hwinfo-install",
        };

        worker.Start();

        while (worker.IsAlive)
        {
            Application.DoEvents();
            Thread.Sleep(50);
        }

        progress.Close();

        if (HwinfoInstalled)
        {
            MessageBox.Show(
                "HWiNFO is installed. Open the tray's HWiNFO panel and press Set up readings - it turns on Gadget reporting and ticks the temperature and fan readings for you.",
                "Performance Monitor",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);

            return;
        }

        string detail = failure != null ? failure.Message : Trim(output);

        MessageBox.Show(
            "HWiNFO did not install." +
            (detail.Length > 0 ? "\n\nwinget said:\n" + detail : "") +
            "\n\nYou can install it from hwinfo.com.",
            "Performance Monitor",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
    }

    /// <summary>
    /// Removes HWiNFO with winget when the user asked for it during PM
    /// uninstall. Failures are reported but never fail the PM uninstall:
    /// HWiNFO staying installed is a safe outcome.
    /// </summary>
    private static void UninstallHwinfo(Action<string> report)
    {
        try
        {
            string winget = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "WindowsApps",
                "winget.exe");

            if (!File.Exists(winget))
            {
                report("winget is not available; HWiNFO was left installed.");
                return;
            }

            string result = RunCapture(
                winget,
                "uninstall --id REALiX.HWiNFO -e --source winget --accept-source-agreements",
                300000);

            if (HwinfoInstalled)
            {
                report("HWiNFO could not be removed automatically; remove it from Apps and Features if you want it gone.\n\n" + Trim(result));
            }
            else
            {
                report("HWiNFO removed.");
            }
        }
        catch (Exception exception)
        {
            report("HWiNFO removal failed; it was left installed. " + exception.Message);
        }
    }

    /// <summary>Runs a command hidden and returns its combined output.</summary>
    private static string RunCapture(string fileName, string arguments, int timeoutMs)
    {
        ProcessStartInfo info = new(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException("Could not start winget.");

        // Read both streams asynchronously. Reading one to the end before
        // the other can deadlock against a full pipe buffer, and a hung
        // child holding stdout open would defeat the timeout entirely.

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeoutMs))
        {
            try
            {
                process.Kill();
            }
            catch
            {
                // Timed out.
            }

            process.WaitForExit(5000);
            return "timed out";
        }

        return (stdoutTask.Result + "\n" + stderrTask.Result).Trim();
    }

    /// <summary>Keeps the failure message readable when winget is verbose.</summary>
    private static string Trim(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

        return lines.Length <= 6
            ? string.Join("\n", lines)
            : string.Join("\n", lines, lines.Length - 6, 6);
    }

    private static void ScheduleDirectoryDelete(string directory)
    {
        try
        {
            // Wait for this uninstaller process to exit first. The previous
            // fixed two-second delay raced the final confirmation dialog:
            // the running Uninstall.exe image is locked, so the delete
            // silently failed whenever the user was slower than the timer.
            string pid = Process.GetCurrentProcess().Id.ToString();
            string escaped = directory.Replace("'", "''");
            string script =
                "Wait-Process -Id " + pid + " -ErrorAction SilentlyContinue; " +
                "Remove-Item -LiteralPath '" + escaped + "' -Recurse -Force -ErrorAction SilentlyContinue";

            Process.Start(new ProcessStartInfo(
                "powershell.exe",
                "-NoProfile -WindowStyle Hidden -NonInteractive -Command \"" + script + "\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch
        {
            // Leaving the folder behind is better than failing the uninstall.
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
        catch
        {
            // Logs may be locked; the uninstaller continues.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A shortcut that cannot be deleted is harmless.
        }
    }

    private static int Run(string fileName, string arguments, int timeoutMs, out string output)
    {
        output = "";

        ProcessStartInfo info = new(fileName, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        using Process process = Process.Start(info)
            ?? throw new InvalidOperationException("Could not start " + fileName + ".");

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(timeoutMs))
        {
            try
            {
                process.Kill();
            }
            catch
            {
                // Timed out.
            }

            process.WaitForExit(5000);
            output = "timed out";
            return -1;
        }

        output = (stdoutTask.Result + "\n" + stderrTask.Result).Trim();
        return process.ExitCode;
    }
}
