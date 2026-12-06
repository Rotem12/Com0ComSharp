using System.Text.Json;

namespace Com0ComSharp;

internal sealed record UsbPortRecord(string Serial, string Name, bool EmulateBaudRate)
{
    public bool NameClaimed { get; set; }
    public string? OriginalName { get; set; }
    public string? InstanceId { get; set; }
}

internal sealed record UsbDeviceRecord(int Index, UsbPortRecord A, UsbPortRecord? B)
{
    // An incomplete create or remove is cleaned up when the service next starts.
    public bool Active { get; set; }
    public bool SuppressDeviceSounds { get; init; } = true;
    public UsbPortRecord? Bridge { get; set; }
    public bool BridgeReady { get; set; }
    internal IEnumerable<UsbPortRecord> Endpoints
    {
        get
        {
            yield return A;
            if (B is not null) yield return B;
            if (Bridge is not null) yield return Bridge;
        }
    }

    internal VirtualPortPair ToPair() => new(Index, ToPort(A, "A"), B is null ? null : ToPort(B, "B"));

    private VirtualPort ToPort(UsbPortRecord port, string side) => new($"CNC{side}{Index}", port.Name,
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["EmuBR"] = port.EmulateBaudRate ? "yes" : "no" });
}

internal static class UsbPortStore
{
    private static string StorePath => Path.Combine(ManagementBrokerLocation.Root(true), "ports.json");

    internal static List<UsbDeviceRecord> Load()
    {
        try
        {
            using var stream = File.Open(StorePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<List<UsbDeviceRecord>>(stream) ?? throw new InvalidDataException("The virtual serial port inventory is empty.");
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
    }

    internal static void Save(List<UsbDeviceRecord> records)
    {
        var path = StorePath;
        var temp = path + ".tmp";
        try
        {
            using (var stream = File.Create(temp))
            {
                JsonSerializer.Serialize(stream, records);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }

    internal static IReadOnlyList<VirtualPortPair> GetPairs() => Load().Where(d => d.Active).Select(d => d.ToPair()).ToArray();

    internal static bool RemovePortRecords(IEnumerable<UsbPortRecord> ports)
    {
        foreach (var port in ports)
            if (RemovePortRecord(port)) return true;
        return false;
    }

    private static bool RemovePortRecord(UsbPortRecord port)
    {
        if (UsbWindowsDevices.RemovePortRecords(port.Serial, port.InstanceId)) return true;
        if (port.OriginalName is not null) UsbWindowsDevices.ReleaseName(port.OriginalName);
        if (port.NameClaimed) UsbWindowsDevices.ReleaseName(port.Name);
        port.NameClaimed = false;
        port.OriginalName = null;
        return false;
    }
}
