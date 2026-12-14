using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using Microsoft.Win32;

namespace PerformanceMonitorTray;

/// <summary>
/// Automated HWiNFO Gadget setup, run in a hidden elevated helper pass
/// ("--hwinfo-setup") launched by the HWiNFO panel.
///
/// Why a helper: HWiNFO writes its main settings to an INI file in
/// Program Files (admin-only) and its per-reading Gadget flags to the
/// user's registry while closed. The tray itself is medium integrity, so
/// one elevated pass does the writes. The pass:
///
///   1. writes the INI prep keys (shared memory on, sensors on startup
///      minimized, minimize instead of closing, no welcome/summary);
///   2. launches HWiNFO so its sensors publish shared memory;
///   3. enumerates every reading from HWiNFO shared memory (SM2);
///   4. stops HWiNFO, writes InVSB flags for the chosen readings;
///   5. relaunches HWiNFO and waits until the readings publish.
///
/// Exit codes: 0 done, 1 error, 2 HWiNFO was running, 3 shared memory
/// never appeared, 4 no readings matched, 5 HWiNFO not installed,
/// 6 flags written but readings did not appear.
/// </summary>
internal static class HwinfoSetup
{
    internal static readonly string LogPath = Path.Combine(
        Path.GetTempPath(),
        "PerformanceMonitorHwinfoSetup.log");

    private const string Sm2Name = @"Global\HWiNFO_SENS_SM2";
    private const uint Sm2Signature = 0x53695748;

    private sealed class SmSensor
    {
        public uint Id;
        public uint Instance;
        public string NameOrig = "";
        public string NameUser = "";
        public int Order;
    }

    private sealed class SmReading
    {
        public int Type;
        public SmSensor Sensor;
        public uint ReadingId;
        public string LabelOrig = "";
        public string LabelUser = "";
        public string Unit = "";
        public int Order;
    }

    private sealed class IniSnapshot
    {
        public bool Existed;
        public readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly List<KeyValuePair<string, string>> PrepKeys = new List<KeyValuePair<string, string>>
    {
        new KeyValuePair<string, string>("SensorsSM", "1"),
        new KeyValuePair<string, string>("MinimalizeSensors", "1"),
        new KeyValuePair<string, string>("MinimalizeSensorsClose", "1"),
        new KeyValuePair<string, string>("ShowWelcomeAndProgress", "0"),
        new KeyValuePair<string, string>("OpenSensors", "1"),
        new KeyValuePair<string, string>("OpenSystemSummary", "0"),
        new KeyValuePair<string, string>("MinimalizeMainWnd", "1"),
    };

    public static int RunSetup()
    {
        try
        {
            return RunSetupCore();
        }
        catch (Exception exception)
        {
            Log("error: " + exception.Message);
            return 1;
        }
    }

    private static int RunSetupCore()
    {
        Log("setup started");

        string installPath = HwinfoProbe.FindInstallPath();

        if (installPath.Length == 0)
        {
            Log("HWiNFO is not installed");
            return 5;
        }

        if (HwinfoProbe.IsRunning())
        {
            Log("HWiNFO is running; close it first");
            return 2;
        }

        string iniPath = IniPathFor(installPath);
        IniSnapshot snapshot = CaptureIniSnapshot(iniPath);
        bool existingUser = snapshot.Existed || HasRegistrySensorsSettings();

        WritePrepIni(installPath);
        HwinfoProbe.EnableGadget();
        Log(existingUser
            ? "settings prepared (your previous window preferences will be restored)"
            : "settings prepared (shared memory, minimized sensors)");

        LaunchHwinfo(installPath);
        Log("launched HWiNFO, waiting for sensors");

        List<SmReading> readings = null;

        for (int attempt = 0; attempt < 45 && readings == null; attempt++)
        {
            readings = TryReadSm2();
            if (readings == null || readings.Count == 0)
            {
                readings = null;
                System.Threading.Thread.Sleep(2000);
            }
        }

        if (readings == null)
        {
            Log("shared memory never appeared");
            return 3;
        }

        List<SmReading> chosen = ChooseReadings(readings);

        if (chosen.Count == 0)
        {
            Log("no matching temperature or fan readings found");
            return 4;
        }

        Log("selected: " + string.Join(", ", chosen.Select(reading => reading.LabelOrig)));

        StopHwinfo();
        RestorePrepIni(installPath, snapshot, existingUser);
        int expectedReadings = WriteFlags(chosen);
        Log("gadget flags written; relaunching HWiNFO");

        LaunchHwinfo(installPath);

        for (int attempt = 0; attempt < 45; attempt++)
        {
            if (attempt >= 3)
            {
                MinimizeHwinfoWindows();
            }

            if (CountVsbLabels() >= expectedReadings)
            {
                Log("readings are publishing");
                return 0;
            }

            System.Threading.Thread.Sleep(2000);
        }

        Log("flags written but readings did not appear");
        return 6;
    }

    private static void LaunchHwinfo(string installPath)
    {
        Process.Start(new ProcessStartInfo(installPath) { UseShellExecute = true });
    }

    private static void StopHwinfo()
    {
        foreach (string name in new[] { "HWiNFO64", "HWiNFO32" })
        {
            foreach (Process process in Process.GetProcessesByName(name))
            {
                try
                {
                    process.Kill();
                    process.WaitForExit(10000);
                }
                catch
                {
                    // Best effort: the rewrite below is also safe-ish if a
                    // lingering process exits on its own right after.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        System.Threading.Thread.Sleep(2000);
    }

    /// <summary>Reads the SM2 section; null when HWiNFO is not publishing it.</summary>
    private static List<SmReading> TryReadSm2()
    {
        MemoryMappedFile mapping = null;

        try
        {
            mapping = MemoryMappedFile.OpenExisting(Sm2Name, MemoryMappedFileRights.Read);
        }
        catch
        {
            return null;
        }

        using (mapping)
        {
            byte[] header = new byte[48];

            using (MemoryMappedViewAccessor accessor = mapping.CreateViewAccessor(0, 48, MemoryMappedFileAccess.Read))
            {
                if (accessor.ReadArray(0, header, 0, header.Length) != header.Length)
                {
                    return null;
                }
            }

            if (BitConverter.ToUInt32(header, 0) != Sm2Signature)
            {
                return null;
            }

            uint offsetSensors = BitConverter.ToUInt32(header, 20);
            uint sizeSensor = BitConverter.ToUInt32(header, 24);
            uint numSensors = BitConverter.ToUInt32(header, 28);
            uint offsetReadings = BitConverter.ToUInt32(header, 32);
            uint sizeReading = BitConverter.ToUInt32(header, 36);
            uint numReadings = BitConverter.ToUInt32(header, 40);

            long total = Math.Max(
                (long)offsetSensors + (long)sizeSensor * numSensors,
                (long)offsetReadings + (long)sizeReading * numReadings);

            if (sizeSensor < 264 || sizeSensor > 4096 ||
                sizeReading < 316 || sizeReading > 4096 ||
                numSensors > 4096 || numReadings > 100000 ||
                total <= 48 || total > 64 * 1024 * 1024)
            {
                return null;
            }

            byte[] buffer = new byte[total];

            using (MemoryMappedViewAccessor accessor = mapping.CreateViewAccessor(0, total, MemoryMappedFileAccess.Read))
            {
                if (accessor.ReadArray(0, buffer, 0, buffer.Length) != buffer.Length)
                {
                    return null;
                }
            }

            List<SmSensor> sensors = new List<SmSensor>();

            for (int i = 0; i < numSensors; i++)
            {
                int at = (int)offsetSensors + i * (int)sizeSensor;
                sensors.Add(new SmSensor
                {
                    Id = BitConverter.ToUInt32(buffer, at),
                    Instance = BitConverter.ToUInt32(buffer, at + 4),
                    NameOrig = ReadAnsi(buffer, at + 8, 128),
                    NameUser = ReadAnsi(buffer, at + 136, 128),
                    Order = i,
                });
            }

            List<SmReading> readings = new List<SmReading>();

            for (int i = 0; i < numReadings; i++)
            {
                int at = (int)offsetReadings + i * (int)sizeReading;
                int sensorIndex = (int)BitConverter.ToUInt32(buffer, at + 4);

                if (sensorIndex < 0 || sensorIndex >= sensors.Count)
                {
                    continue;
                }

                readings.Add(new SmReading
                {
                    Type = (int)BitConverter.ToUInt32(buffer, at),
                    Sensor = sensors[sensorIndex],
                    ReadingId = BitConverter.ToUInt32(buffer, at + 8),
                    LabelOrig = ReadAnsi(buffer, at + 12, 128),
                    LabelUser = ReadAnsi(buffer, at + 140, 128),
                    Unit = ReadAnsi(buffer, at + 268, 16),
                    Order = i,
                });
            }

            return readings;
        }
    }

    private static string ReadAnsi(byte[] buffer, int offset, int length)
    {
        int end = offset;
        int limit = Math.Min(buffer.Length, offset + length);

        while (end < limit && buffer[end] != 0)
        {
            end++;
        }

        return Encoding.Default.GetString(buffer, offset, end - offset).Trim();
    }

    /// <summary>
    /// Picks the readings worth publishing: one CPU temperature, the
    /// discrete GPU's temperature/hot spot/memory-junction/fan, and the
    /// CPU fan. Ordered by shared-memory order for stable slot indices.
    /// </summary>
    private static List<SmReading> ChooseReadings(List<SmReading> readings)
    {
        List<SmReading> chosen = new List<SmReading>();

        void Add(SmReading reading)
        {
            if (reading != null && !chosen.Contains(reading))
            {
                chosen.Add(reading);
            }
        }

        SmReading cpuTemp = readings
            .Where(reading => reading.Type == 1 && CpuTempPriority(reading) < 99)
            .OrderBy(reading => CpuTempPriority(reading))
            .ThenBy(reading => reading.Order)
            .FirstOrDefault();
        Add(cpuTemp);

        SmSensor gpuSensor = readings
            .Select(reading => reading.Sensor)
            .Distinct()
            .Where(sensor => IsGpuSensor(sensor))
            .OrderBy(sensor => GpuPreference(sensor))
            .ThenBy(sensor => sensor.Order)
            .FirstOrDefault();

        if (gpuSensor != null)
        {
            Add(FirstOn(gpuSensor, readings, reading => reading.Type == 1 && reading.LabelOrig == "GPU Temperature"));
            Add(FirstOn(gpuSensor, readings, reading => reading.Type == 1 && Contains(reading.LabelOrig, "Hot Spot")));
            Add(FirstOn(gpuSensor, readings, reading => reading.Type == 1 && Contains(reading.LabelOrig, "Memory Junction")));
            Add(FirstOn(gpuSensor, readings, reading => reading.Type == 3));
        }

        Add(readings.FirstOrDefault(reading => reading.Type == 3 && reading.LabelOrig == "CPU"));

        return chosen.OrderBy(reading => reading.Order).Take(8).ToList();
    }

    private static SmReading FirstOn(SmSensor sensor, List<SmReading> readings, Func<SmReading, bool> predicate)
    {
        return readings
            .Where(reading => reading.Sensor == sensor && predicate(reading))
            .OrderBy(reading => reading.Order)
            .FirstOrDefault();
    }

    private static int CpuTempPriority(SmReading reading)
    {
        string label = reading.LabelOrig ?? "";

        if (label == "CPU (Tctl/Tdie)")
        {
            return 0;
        }

        if (Contains(label, "Tctl/Tdie"))
        {
            return 1;
        }

        if (Contains(label, "(Tdie)"))
        {
            return 2;
        }

        // Motherboard sensor CPU temperature (e.g. ITE "CPU"), useful when
        // no DTS reading exists; never preferred over a die temperature.
        if (label == "CPU" && reading.Sensor != null && !SensorName(reading).Contains("CPU ["))
        {
            return 3;
        }

        return 99;
    }

    private static bool IsGpuSensor(SmSensor sensor)
    {
        string name = SensorName(sensor);
        return Contains(name, "GPU") || Contains(name, "GeForce") || Contains(name, "Radeon");
    }

    private static int GpuPreference(SmSensor sensor)
    {
        string name = SensorName(sensor);

        if (name.StartsWith("dGPU", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (Contains(name, "GeForce"))
        {
            return 1;
        }

        if (Contains(name, "Radeon"))
        {
            return 2;
        }

        if (name.StartsWith("iGPU", StringComparison.OrdinalIgnoreCase))
        {
            return 3;
        }

        return 4;
    }

    private static string SensorName(SmSensor sensor)
    {
        if (sensor == null)
        {
            return "";
        }

        return !string.IsNullOrWhiteSpace(sensor.NameOrig) ? sensor.NameOrig : sensor.NameUser ?? "";
    }

    private static string SensorName(SmReading reading)
    {
        return SensorName(reading.Sensor);
    }

    private static bool Contains(string text, string fragment)
    {
        return text != null && text.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// Writes InVSB/VSBidx flags additively: readings the user already
    /// ticked keep their slots, new flags append above the highest
    /// existing slot, so existing consumers of VSB indices keep working.
    /// The registry item name is the reading type prefix plus the low
    /// 24 bits of the SM2 reading ID (which packs type in the top byte),
    /// verified against HWiNFO 8.60's own writes.
    /// </summary>
    private static int WriteFlags(List<SmReading> chosen)
    {
        HwinfoProbe.EnableGadget();

        HashSet<string> alreadyFlagged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int nextIndex = ScanExistingFlags(alreadyFlagged);

        int newlyWritten = 0;

        foreach (SmReading reading in chosen)
        {
            string prefix = TypePrefix(reading.Type);

            if (prefix == null)
            {
                continue;
            }

            string item = prefix + (reading.ReadingId & 0xFFFFFF).ToString();
            string sensorKey = reading.Sensor.Id.ToString("X8") + "_" + reading.Sensor.Instance;
            string identity = sensorKey + "\\" + item;

            if (alreadyFlagged.Contains(identity))
            {
                Log("already publishing: " + reading.LabelOrig);
                continue;
            }

            string path = @"SOFTWARE\HWiNFO64\Sensors\" + identity;

            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(path))
            {
                key.SetValue("InVSB", 1, RegistryValueKind.DWord);
                key.SetValue("VSBidx", nextIndex, RegistryValueKind.DWord);
            }

            Log("flagged " + reading.LabelOrig + " -> " + item + " slot " + nextIndex);
            nextIndex++;
            newlyWritten++;
        }

        return alreadyFlagged.Count + newlyWritten;
    }

    /// <summary>Collects existing Gadget ticks and their highest slot index.</summary>
    /// <returns>The next free VSB slot index.</returns>
    private static int ScanExistingFlags(HashSet<string> flagged)
    {
        int maxIndex = -1;

        try
        {
            using (RegistryKey sensors = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\HWiNFO64\Sensors"))
            {
                if (sensors == null)
                {
                    return 0;
                }

                foreach (string sensorName in sensors.GetSubKeyNames())
                {
                    using (RegistryKey sensorKey = sensors.OpenSubKey(sensorName))
                    {
                        if (sensorKey == null)
                        {
                            continue;
                        }

                        foreach (string itemName in sensorKey.GetSubKeyNames())
                        {
                            using (RegistryKey itemKey = sensorKey.OpenSubKey(itemName))
                            {
                                if (itemKey?.GetValue("InVSB") is int inVsb && inVsb == 1)
                                {
                                    flagged.Add(sensorName + "\\" + itemName);

                                    if (itemKey.GetValue("VSBidx") is int index)
                                    {
                                        maxIndex = Math.Max(maxIndex, index);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // An unreadable hive simply means no existing ticks found.
        }

        return maxIndex + 1;
    }

    private static string TypePrefix(int type)
    {
        switch (type)
        {
            case 1: return "Temp";
            case 2: return "Volt";
            case 3: return "Fan";
            case 4: return "Curr";
            case 5: return "Power";
            case 6: return "Clock";
            case 7: return "Usage";
            default: return null;
        }
    }

    private static int CountVsbLabels()
    {
        int best = 0;

        foreach (RegistryKey root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using (RegistryKey key = root.OpenSubKey(@"SOFTWARE\HWiNFO64\VSB"))
                {
                    if (key == null)
                    {
                        continue;
                    }

                    int count = 0;

                    foreach (string name in key.GetValueNames())
                    {
                        if (name.StartsWith("Label", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(name.Substring(5), out _))
                        {
                            count++;
                        }
                    }

                    best = Math.Max(best, count);
                }
            }
            catch
            {
                // A hive that cannot be opened simply contributes nothing.
            }
        }

        return best;
    }

    /// <summary>
    /// Upserts the [Settings] keys that make HWiNFO launch straight into
    /// minimized sensors publishing shared memory. Other lines and
    /// sections in the file are preserved.
    /// </summary>
    private static void WritePrepIni(string installPath)
    {
        UpsertIniKeys(IniPathFor(installPath), PrepKeys);
    }

    private static string IniPathFor(string installPath)
    {
        return Path.Combine(Path.GetDirectoryName(installPath), "HWiNFO64.INI");
    }

    private static IniSnapshot CaptureIniSnapshot(string iniPath)
    {
        IniSnapshot snapshot = new IniSnapshot();

        if (!File.Exists(iniPath))
        {
            return snapshot;
        }

        snapshot.Existed = true;
        bool inSettings = false;

        foreach (string rawLine in File.ReadAllLines(iniPath, Encoding.Default))
        {
            string line = rawLine.Trim();

            if (line.StartsWith("["))
            {
                inSettings = line.Equals("[Settings]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inSettings)
            {
                continue;
            }

            int equals = line.IndexOf('=');

            if (equals <= 0)
            {
                continue;
            }

            string key = line.Substring(0, equals).Trim();

            if (PrepKeys.Any(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
            {
                snapshot.Values[key] = line.Substring(equals + 1).Trim();
            }
        }

        return snapshot;
    }

    private static bool HasRegistrySensorsSettings()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\HWiNFO64\Sensors"))
            {
                return key != null && (key.GetValueNames().Length > 0 || key.SubKeyCount > 0);
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Restores borrowed preferences for an existing HWiNFO user: shared
    /// memory and the summary/main-window behavior return to their prior
    /// values (or absence). Keys required for publishing to keep working
    /// after setup (OpenSensors, MinimalizeSensors, and
    /// MinimalizeSensorsClose when it was absent) stay at prep values.
    /// ShowWelcomeAndProgress also stays 0: without it every HWiNFO launch
    /// stops at the start window instead of going straight to sensors.
    /// </summary>
    private static void RestorePrepIni(string installPath, IniSnapshot snapshot, bool existingUser)
    {
        if (!existingUser)
        {
            return;
        }

        string iniPath = IniPathFor(installPath);
        var changes = new List<KeyValuePair<string, string>>();

        foreach (string key in new[] { "SensorsSM", "OpenSystemSummary", "MinimalizeMainWnd" })
        {
            changes.Add(new KeyValuePair<string, string>(
                key,
                snapshot.Values.TryGetValue(key, out string original) ? original : null));
        }

        if (snapshot.Values.TryGetValue("MinimalizeSensorsClose", out string closeOriginal))
        {
            changes.Add(new KeyValuePair<string, string>("MinimalizeSensorsClose", closeOriginal));
        }

        UpsertIniKeys(iniPath, changes);
        Log("restored your previous HWiNFO window preferences");

        if (!snapshot.Existed)
        {
            try
            {
                List<string> remaining = File.ReadAllLines(iniPath, Encoding.Default)
                    .Where(line => !string.IsNullOrWhiteSpace(line))
                    .ToList();

                if (remaining.Count == 1 && remaining[0].Trim().Equals("[Settings]", StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(iniPath);
                }
            }
            catch
            {
                // Leaving a header-only INI behind is harmless.
            }
        }
    }

    private static void UpsertIniKeys(string iniPath, List<KeyValuePair<string, string>> wanted)
    {
        List<string> lines = File.Exists(iniPath)
            ? new List<string>(File.ReadAllLines(iniPath, Encoding.Default))
            : new List<string>();

        int sectionStart = lines.FindIndex(line =>
            line.Trim().Equals("[Settings]", StringComparison.OrdinalIgnoreCase));

        if (sectionStart < 0)
        {
            lines.Add("[Settings]");
            sectionStart = lines.Count - 1;
        }

        int sectionEnd = lines.Count;

        for (int i = sectionStart + 1; i < lines.Count; i++)
        {
            if (lines[i].Trim().StartsWith("["))
            {
                sectionEnd = i;
                break;
            }
        }

        HashSet<string> found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<int> removeIndexes = new HashSet<int>();

        for (int i = sectionStart + 1; i < sectionEnd; i++)
        {
            string line = lines[i];
            int equals = line.IndexOf('=');

            if (equals <= 0)
            {
                continue;
            }

            string key = line.Substring(0, equals).Trim();
            KeyValuePair<string, string>[] match = wanted.Where(pair => pair.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();

            if (match.Length > 0)
            {
                if (match[0].Value == null)
                {
                    removeIndexes.Add(i);
                }
                else
                {
                    lines[i] = key + "=" + match[0].Value;
                }

                found.Add(key);
            }
        }

        if (removeIndexes.Count > 0)
        {
            lines = lines.Where((line, index) => !removeIndexes.Contains(index)).ToList();
            sectionEnd -= removeIndexes.Count(index => index < sectionEnd);
        }

        List<string> missing = wanted
            .Where(pair => pair.Value != null && !found.Contains(pair.Key))
            .Select(pair => pair.Key + "=" + pair.Value)
            .ToList();

        lines.InsertRange(sectionEnd, missing);

        string temporary = iniPath + ".tmp";
        File.WriteAllLines(temporary, lines, Encoding.Default);
        File.Copy(temporary, iniPath, true);
        File.Delete(temporary);
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    /// <summary>
    /// Minimizes HWiNFO main/summary windows after the final launch, so
    /// restored window preferences do not leave them covering the desktop
    /// while sensors keep publishing from the tray.
    /// </summary>
    private static void MinimizeHwinfoWindows()
    {
        try
        {
            HashSet<uint> pids = new HashSet<uint>();

            foreach (string name in new[] { "HWiNFO64", "HWiNFO32" })
            {
                foreach (Process process in Process.GetProcessesByName(name))
                {
                    pids.Add((uint)process.Id);
                    process.Dispose();
                }
            }

            if (pids.Count == 0)
            {
                return;
            }

            EnumWindows((hWnd, lParam) =>
            {
                uint pid;
                GetWindowThreadProcessId(hWnd, out pid);

                if (!pids.Contains(pid) || !IsWindowVisible(hWnd))
                {
                    return true;
                }

                StringBuilder title = new StringBuilder(512);
                GetWindowText(hWnd, title, 512);
                string text = title.ToString();

                if (text.IndexOf("HWiNFO", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    text.IndexOf("Sensors Status", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    ShowWindow(hWnd, 6); // SW_MINIMIZE
                }

                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Cosmetic only; publishing does not depend on it.
        }
    }

    private static void Log(string message)
    {
        string line = DateTime.Now.ToString("HH:mm:ss") + " " + message;

        try
        {
            File.AppendAllText(LogPath, line + Environment.NewLine);
        }
        catch
        {
            // Logging must never fail the setup.
        }

        Console.WriteLine(line);
    }
}
