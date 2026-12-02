using System.Diagnostics;
using System.IO.Ports;
using Com0ComSharp;
using Com0ComSharp.VirtualUsb;

if (args.Length != 1 || !WindowsDiagnostics.IsAdministrator() || UsbWindowsDevices.ControllerInstanceId() is not null)
    throw new InvalidOperationException("Use a disposable, elevated Windows test VM with no Com0ComSharp USB controller.");
var package = DriverPackage.OpenUsb(args[0]);
Com0ComClient.ValidatePackagePolicy(package, new[] { Com0ComCommand.InstallDriver() }, false);
var initial = WindowsDiagnostics.GetReservedComPortNames();
try
{
    var install = UsbWindowsDevices.Install(package);
    install.ThrowIfFailed();
    if (install.RebootRequired) throw new InvalidOperationException("Controller installation needs a reboot.");
    Console.WriteLine(install.Output);
    var requested = Enumerable.Range(21, 200).Select(n => "COM" + n).Where(n => !WindowsDiagnostics.GetUnavailableComPortNames().Contains(n)).Take(2).ToArray();
    foreach (var emulate in new[] { false, true })
    {
        await using var a = new UsbIpSerialPort("C0C" + Guid.NewGuid().ToString("N"), emulate);
        await using var b = new UsbIpSerialPort("C0C" + Guid.NewGuid().ToString("N"), emulate);
        a.Peer = b;
        b.Peer = a;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await Attach(a, requested[0], names);
            await Attach(b, requested[1], names);
            using var source = Open(requested[0]);
            using var receiver = Open(requested[1]);
            var expected = Enumerable.Range(0, 30).Select(n => (byte)(n * 7)).ToArray();
            var actual = new byte[expected.Length];
            var time = Stopwatch.StartNew();
            var write = Task.Run(() => source.Write(expected, 0, expected.Length));
            for (var offset = 0; offset < actual.Length;) offset += receiver.Read(actual, offset, actual.Length - offset);
            await write;
            if (!actual.SequenceEqual(expected)) throw new IOException("Transfer mismatch.");
            Console.WriteLine($"SerialPort.Open passed for {requested[0]} and {requested[1]}. Baud emulation {emulate}, 30 bytes at 300 baud in {time.Elapsed.TotalMilliseconds:F0} ms.");
            if (emulate && time.ElapsedMilliseconds < 920 || !emulate && time.ElapsedMilliseconds > 750)
                throw new IOException("Unexpected baud emulation timing.");
        }
        finally
        {
            foreach (var port in new[] { a, b })
            {
                var device = UsbWindowsDevices.FindPort(port.Serial);
                if (port.HubPort != 0 && port.Connected) UsbWindowsDevices.Detach(port.HubPort);
                if (UsbWindowsDevices.RemovePortRecords(port.Serial, device?.InstanceId)) throw new IOException("Temporary port needs a restart to remove.");
            }
            foreach (var name in names) UsbWindowsDevices.ReleaseName(name);
        }
    }
    if (!initial.SequenceEqual(WindowsDiagnostics.GetReservedComPortNames())) throw new IOException("COM reservations changed during the smoke test.");
}
finally { UsbWindowsDevices.RemoveController(); }

static async Task Attach(UsbIpSerialPort port, string target, HashSet<string> names)
{
    UsbWindowsDevices.ClaimName(target);
    names.Add(target);
    port.HubPort = UsbWindowsDevices.Attach(port.TcpPort, port.BusId);
    var timeout = Stopwatch.StartNew();
    UsbWindowsDevices.PortDevice? device;
    while ((device = UsbWindowsDevices.FindPort(port.Serial))?.Started != true)
    {
        if (timeout.Elapsed > TimeSpan.FromSeconds(20)) throw new IOException("Windows did not enumerate the new USB COM port.");
        await Task.Delay(50);
    }
    Console.WriteLine($"Windows enumerated {device.InstanceId} as {device.Name}.");
    if (device.Name is { } original) names.Add(original);
    if (UsbWindowsDevices.RenamePort(port.Serial, target)) throw new IOException("Windows requires a restart to rename the temporary port.");
    while (!UsbWindowsDevices.NameReady(UsbWindowsDevices.FindPort(port.Serial), target))
    {
        if (timeout.Elapsed > TimeSpan.FromSeconds(25)) throw new IOException(target + " never became ready.");
        await Task.Delay(50);
    }
}

static SerialPort Open(string name)
{
    var port = new SerialPort(name, 300) { ReadTimeout = 5000, WriteTimeout = 5000 };
    try { port.Open(); return port; }
    catch { port.Dispose(); throw; }
}
