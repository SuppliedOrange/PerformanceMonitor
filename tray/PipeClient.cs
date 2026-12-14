using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Web.Script.Serialization;

namespace PerformanceMonitorTray;

/// <summary>One status snapshot from the service.</summary>
internal sealed class StatusInfo
{
    public bool Running { get; set; }
    public bool Paused { get; set; }
    public int Port { get; set; }
    public bool Gpu { get; set; }
    public int HwinfoSensors { get; set; }
    public bool CollectPsutil { get; set; }
    public bool CollectHwinfo { get; set; }
    public string UserSid { get; set; } = "";
    public double UptimeSeconds { get; set; }
    public long SampleAvgUs { get; set; }
    public long SampleMaxUs { get; set; }
    public string GPUBackend { get; set; } = "";
    public long Requests { get; set; }
    public double LastRequestSecondsAgo { get; set; }
    public string Version { get; set; } = "";
}

/// <summary>Client for the service's local named pipe.</summary>
internal static class PipeClient
{
    private const string PipeName = "PerformanceMonitorControl";

    public static StatusInfo GetStatus()
        => Send("{\"command\":\"status\"}");

    public static void SendCommand(string command)
        => Send("{\"command\":\"" + Escape(command) + "\"}");

    public static StatusInfo ApplySettings(int port, bool psutil, bool hwinfo, string userSid)
    {
        string request =
            "{\"command\":\"reload\",\"config\":{\"port\":" + port +
            ",\"psutil\":" + Bool(psutil) +
            ",\"hwinfo\":" + Bool(hwinfo) +
            ",\"user_sid\":\"" + Escape(userSid ?? "") + "\"}}";

        return Send(request);
    }

    private static StatusInfo Send(string request)
    {
        using NamedPipeClientStream pipe = new(".", PipeName, PipeDirection.InOut, PipeOptions.None);

        pipe.Connect(1000);

        // Bound every read: Connect's timeout does not cover a service that
        // accepts the pipe and then never replies, which would otherwise
        // hang the calling (possibly UI) thread forever.

        try
        {
            pipe.ReadTimeout = 3000;
        }
        catch
        {
            // Timeout support varies; an unbounded read still works.
        }

        // Write raw bytes. A StreamWriter disposed after the service closes the
        // pipe flushes into it and throws, losing a valid reply.
        byte[] payload = Encoding.UTF8.GetBytes(request + "\n");

        pipe.Write(payload, 0, payload.Length);
        pipe.Flush();

        using StreamReader reader = new(pipe, Encoding.UTF8);

        string line = reader.ReadLine()
            ?? throw new IOException("the service closed the pipe without a reply");

        JavaScriptSerializer serializer = new();
        Dictionary<string, object> root;

        try
        {
            root = serializer.Deserialize<Dictionary<string, object>>(line);
        }
        catch (Exception exception)
        {
            throw new IOException("the service sent an unreadable reply", exception);
        }

        if (root == null)
        {
            throw new IOException("the service sent an unreadable reply");
        }

        if (!BoolValue(root, "ok"))
        {
            string error = StringValue(root, "error");
            throw new InvalidOperationException(
                error.Length > 0 ? error : "the service refused the command");
        }

        if (!(Get(root, "status") is Dictionary<string, object> status))
        {
            throw new InvalidOperationException("the service returned no status");
        }

        return new StatusInfo
        {
            Running = BoolValue(status, "running"),
            Paused = BoolValue(status, "paused"),
            Port = IntValue(status, "port"),
            Gpu = BoolValue(status, "gpu"),
            HwinfoSensors = IntValue(status, "hwinfo_sensors"),
            CollectPsutil = BoolValue(status, "collect_psutil"),
            CollectHwinfo = BoolValue(status, "collect_hwinfo"),
            UserSid = StringValue(status, "user_sid"),
            UptimeSeconds = DoubleValue(status, "uptime_seconds"),
            SampleAvgUs = LongValue(status, "sample_avg_us"),
            SampleMaxUs = LongValue(status, "sample_max_us"),
            GPUBackend = StringValue(status, "gpu_backend"),
            Requests = LongValue(status, "requests"),
            LastRequestSecondsAgo = DoubleValue(status, "last_request_seconds_ago"),
            Version = StringValue(status, "version"),
        };
    }

    private static object Get(Dictionary<string, object> source, string key)
    {
        return source.TryGetValue(key, out object value) ? value : null;
    }

    private static bool BoolValue(Dictionary<string, object> source, string key)
    {
        object value = Get(source, key);
        return value != null && Convert.ToBoolean(value);
    }

    private static int IntValue(Dictionary<string, object> source, string key)
    {
        object value = Get(source, key);
        return value == null ? 0 : Convert.ToInt32(value);
    }

    private static long LongValue(Dictionary<string, object> source, string key)
    {
        object value = Get(source, key);
        return value == null ? 0 : Convert.ToInt64(value);
    }

    private static double DoubleValue(Dictionary<string, object> source, string key)
    {
        object value = Get(source, key);
        return value == null ? 0 : Convert.ToDouble(value);
    }

    private static string StringValue(Dictionary<string, object> source, string key)
    {
        object value = Get(source, key);
        return value == null ? "" : Convert.ToString(value) ?? "";
    }

    private static string Bool(bool value)
        => value ? "true" : "false";

    private static string Escape(string value)
    {
        StringBuilder builder = new();

        foreach (char character in value)
        {
            switch (character)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (character < ' ')
                    {
                        builder.Append($"\\u{(int)character:x4}");
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        return builder.ToString();
    }
}
