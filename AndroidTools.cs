using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;

namespace EllesonWireless;

record CommandResult(int Code, string Output, string Error)
{
    public string Detail => string.IsNullOrWhiteSpace(Error) ? Output.Trim() : Error.Trim();
}
record AdbDevice(string Address, string State, string Model, string TransportId, bool Usb);
record MdnsService(string Name, string Kind, string Endpoint);
record DisplaySize(int Width, int Height);
record ActivePhone(string Address, string TransportId, DisplaySize Display, bool Usb);

sealed class AndroidTools
{
    public readonly string Adb;
    public readonly string? Decoder;

    public AndroidTools()
    {
        Adb = FindTool("adb.exe", "ELLESON_ADB", Path.Combine("tools", "platform-tools", "adb.exe"))
            ?? throw new FileNotFoundException("Official ADB was not found. Extract Google Platform-Tools to tools\\platform-tools next to the app.");
        Decoder = FindTool("ffmpeg.exe", "ELLESON_FFMPEG", Path.Combine("tools", "ffmpeg.exe"));
    }

    static string? FindTool(string name, string setting, string bundled)
    {
        var configured = Environment.GetEnvironmentVariable(setting)?.Trim('"');
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return Path.GetFullPath(configured);
        var local = Path.Combine(AppContext.BaseDirectory, bundled);
        if (File.Exists(local)) return local;
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var candidate = Path.Combine(folder.Trim('"'), name);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    public static Process Start(string executable, IEnumerable<string> args, bool input = false)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = input
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start " + Path.GetFileName(executable));
    }

    public static void Stop(Process? process)
    {
        try { if (process is { HasExited: false }) process.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public async Task<CommandResult> Run(CancellationToken cancellation, params string[] args)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(args[0] == "pair" ? 18_000 : 4_000);
        using var process = Start(Adb, args, args[0] == "pair");
        // Discard the pairing exchange's echoed output and never put the code in the process arguments.
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return new(process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new(-1, "", "ADB timed out.");
        }
        finally { Stop(process); }
    }

    public async Task<bool> Pair(string endpoint, string code, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(18_000);
        using var process = Start(Adb, ["pair", endpoint], input: true);
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.StandardInput.WriteLineAsync(code.AsMemory(), timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            return process.ExitCode == 0 &&
                (await stdout.ConfigureAwait(false)).Contains("Successfully paired", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return false; }
        catch (IOException) { return false; }
        finally { Stop(process); }
    }

    public async Task<List<AdbDevice>> Devices(CancellationToken cancellation)
    {
        var result = await Run(cancellation, "devices", "-l").ConfigureAwait(false);
        if (result.Code != 0) throw new IOException(result.Detail);
        var devices = new List<AdbDevice>();
        foreach (var line in result.Output.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[0] == "List" || parts[0].StartsWith('*')) continue;
            string SerialField(string key) => parts.FirstOrDefault(item => item.StartsWith(key))?[key.Length..] ?? "";
            var wireless = parts[0].Contains("_adb-tls-connect._tcp", StringComparison.OrdinalIgnoreCase) ||
                TryEndpoint(parts[0], out _);
            devices.Add(new(parts[0], parts[1], SerialField("model:"), SerialField("transport_id:"),
                !wireless && !parts[0].StartsWith("emulator-")));
        }
        return devices;
    }

    public async Task<List<MdnsService>> Discover(CancellationToken cancellation)
    {
        var result = await Run(cancellation, "mdns", "services").ConfigureAwait(false);
        var services = new List<MdnsService>();
        foreach (var line in result.Output.Split('\n'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3) continue;
            var kind = parts[1].TrimEnd('.');
            if (kind is not ("_adb-tls-connect._tcp" or "_adb-tls-pairing._tcp")) continue;
            var address = parts.Skip(2).FirstOrDefault(item => TryEndpoint(item, out _));
            if (address != null && TryEndpoint(address, out var endpoint)) services.Add(new(parts[0], kind, endpoint));
        }
        return services;
    }

    public static bool TryEndpoint(string address, out string endpoint)
    {
        endpoint = "";
        if (!IPEndPoint.TryParse(address.Trim(), out var parsed) || parsed.Port == 0) return false;
        if (parsed.Address.Equals(IPAddress.Any) || parsed.Address.Equals(IPAddress.IPv6Any)
            || IPAddress.IsLoopback(parsed.Address) || parsed.Address.IsIPv6Multicast) return false;
        endpoint = parsed.ToString();
        return true;
    }

    public async Task<(string Serial, DisplaySize? Display)> Identify(AdbDevice device, CancellationToken cancellation)
    {
        var result = await Run(cancellation, "-t", device.TransportId, "shell",
            "getprop ro.serialno; dumpsys window displays | grep -E 'Display: mDisplayId=|DisplayFrames w='; wm size").ConfigureAwait(false);
        if (result.Code != 0) return ("", null);
        var lines = result.Output.Trim().Split('\n');
        if (lines.Length == 0) return ("", null);
        var size = Regex.Match(result.Output, @"mDisplayId=0\b[^\r\n]*[\r\n]+\s*DisplayFrames w=(\d+) h=(\d+)");
        if (!size.Success) size = Regex.Match(result.Output, @"(?:Override|Physical) size:\s*(\d+)x(\d+)(?![\s\S]*(?:Override|Physical) size:)");
        DisplaySize? display = size.Success && int.TryParse(size.Groups[1].Value, out var width)
            && int.TryParse(size.Groups[2].Value, out var height) && width > 0 && height > 0
            ? new(width, height) : null;
        return (lines[0].Trim(), display);
    }
}
