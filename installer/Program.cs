using System;
using System.Linq;
using System.Windows.Forms;

namespace PerformanceMonitorSetup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool silent = args.Any(argument =>
            argument.Equals("/silent", StringComparison.OrdinalIgnoreCase));

        bool hwinfo = args.Any(argument =>
            argument.Equals("/hwinfo", StringComparison.OrdinalIgnoreCase));

        if (args.Any(argument =>
                argument.Equals("/uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            return RunUninstaller(silent, hwinfo);
        }

        if (silent)
        {
            try
            {
                Installer.Install(true, hwinfo, false, _ => { });
            }
            catch (Exception exception)
            {
                // Silent means silent: no modal dialog a script would hang
                // on, and a failure exit code the script can detect.
                Console.Error.WriteLine(exception.Message);
                return 1;
            }

            return 0;
        }

        Application.Run(new SetupForm());
        return 0;
    }

    private static int RunUninstaller(bool silent, bool uninstallHwinfoRequested)
    {
        if (!silent)
        {
            DialogResult answer = MessageBox.Show(
                "Remove Performance Monitor, its service and its data?",
                "Performance Monitor",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (answer != DialogResult.Yes)
            {
                return 0;
            }
        }

        // HWiNFO removal is always opt-in: asked here, or requested
        // explicitly with /hwinfo. Silent uninstalls without /hwinfo and
        // every default path leave HWiNFO installed.
        bool uninstallHwinfo = uninstallHwinfoRequested;

        if (!silent && !uninstallHwinfo && Installer.HwinfoInstalled)
        {
            DialogResult hwinfoAnswer = MessageBox.Show(
                "Also uninstall HWiNFO?",
                "Performance Monitor",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);

            uninstallHwinfo = hwinfoAnswer == DialogResult.Yes;
        }

        if (silent)
        {
            try
            {
                Installer.Uninstall(_ => { }, uninstallHwinfo);
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception.Message);
                return 1;
            }

            return 0;
        }

        using ProgressForm progress = new("Removing Performance Monitor");
        progress.Show();
        Application.DoEvents();

        bool removed = true;

        try
        {
            Installer.Uninstall(progress.Report, uninstallHwinfo);
        }
        catch (Exception exception)
        {
            removed = false;
            MessageBox.Show(
                exception.Message,
                "Performance Monitor",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        progress.CloseAfterOperation();

        if (removed)
        {
            MessageBox.Show(
                "Performance Monitor has been removed.",
                "Performance Monitor",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }

        return removed ? 0 : 1;
    }
}
