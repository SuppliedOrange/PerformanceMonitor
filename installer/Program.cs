using System;
using System.Linq;
using System.Windows.Forms;

namespace PerformanceMonitorSetup;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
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
            RunUninstaller(silent);
            return;
        }

        if (silent)
        {
            try
            {
                Installer.Install(true, hwinfo, false, _ => { });
            }
            catch (Exception exception)
            {
                MessageBox.Show(
                    exception.Message,
                    "Performance Monitor",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            return;
        }

        Application.Run(new SetupForm());
    }

    private static void RunUninstaller(bool silent)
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
                return;
            }
        }

        if (silent)
        {
            try
            {
                Installer.Uninstall(_ => { });
            }
            catch (Exception exception)
            {
                MessageBox.Show(
                    exception.Message,
                    "Performance Monitor",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            return;
        }

        using ProgressForm progress = new("Removing Performance Monitor");
        progress.Show();
        Application.DoEvents();

        try
        {
            Installer.Uninstall(progress.Report);
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                exception.Message,
                "Performance Monitor",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        progress.Close();

        MessageBox.Show(
            "Performance Monitor has been removed.",
            "Performance Monitor",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }
}
