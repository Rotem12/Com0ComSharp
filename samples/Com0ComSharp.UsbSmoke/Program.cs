using System.Diagnostics;
using System.IO.Ports;
using System.Runtime.InteropServices;
using Com0ComSharp;

// Run on a disposable Windows VM with COM21 and COM22 free. The two client
// phases have no helper path and must run as a standard local user.
if (args.Length < 1) throw new ArgumentException("A smoke test phase is required.");
using var log = args.Length == 2 ? new StreamWriter(args[1]) { AutoFlush = true } : null;
try
{
    var api = new Com0ComApi();
    var admin = WindowsDiagnostics.IsAdministrator();
    Write($"{args[0]} on {RuntimeInformation.FrameworkDescription}, {(Environment.Is64BitProcess ? "x64" : "x86")}, administrator={admin}");
    switch (args[0])
    {
        case "install" when admin:
            if (UsbWindowsDevices.ControllerInstanceId() is not null) throw new InvalidOperationException("Use a disposable VM with a clean driver store.");
            Check(api.InstallDriver());
            if (!api.Client.Package.Inspect().MicrosoftHardwareSigned || !api.GetEnvironment().DriverRunning)
                throw new InvalidOperationException("The signed controller did not start.");
            break;
        case "auto-install" when admin:
            if (UsbWindowsDevices.ControllerInstanceId() is not null) throw new InvalidOperationException("Automatic setup needs a clean test VM.");
            var installed = api.CreateDevice("COM21", false);
            using (var port = Open("COM21")) Write("First API use installed the driver and opened COM21.");
            Check(api.DestroyDevice(installed));
            break;
        case "uninstall" when admin:
            Check(api.UninstallDriver());
            Check(api.UninstallDriver());
            if (UsbWindowsDevices.ControllerInstanceId() is not null || StagedDriverPackage.IsInstalled(api.Client.Package))
                throw new InvalidOperationException("The virtual controller or driver package remains installed.");
            break;
        case "test" when !admin:
            await TestPortsAsync(api);
            break;
        case "restored" when !admin:
            if (api.GetDevices().Single().A?.EffectiveName != "COM21") throw new InvalidOperationException("The broker did not retain COM21.");
            Check(api.InstallDriver()); // Wait for restore to finish without setup or elevation.
            using (var reopened = Open("COM21")) Write("SerialPort.Open passed after restarting the broker service.");
            Check(api.Stop());
            AssertAbsent("COM21");
            break;
        default:
            throw new InvalidOperationException("The requested phase needs a different Windows user token.");
    }
    return 0;
}
catch (Exception e)
{
    Write(e.ToString());
    return 1;
}

async Task TestPortsAsync(Com0ComApi api)
{
    const string a = "COM21", b = "COM22";
    AssertAbsent(a);
    AssertAbsent(b);
    var baseline = SerialPort.GetPortNames();
    var reservations = WindowsDiagnostics.GetReservedComPortNames();
    var migrated = new Com0ComApi(Path.Combine(AppContext.BaseDirectory, "com0com"), new ClientOptions(allowLegacyDriver: true));
    if (!migrated.Client.Package.IsUsb) throw new InvalidOperationException("The old constructor did not find the signed bundle.");
    Check(api.InstallDriver());
    Check(migrated.InstallDriver());
    foreach (var emulate in new[] { false, true })
    {
        var clock = Stopwatch.StartNew();
        var id = api.CreateDevice("COM21", emulate);
        var created = clock.Elapsed.TotalMilliseconds;
        var info = api.GetDeviceInfo(id);
        if (info.A?.EffectiveName != a || info.B is not null || !SerialPort.GetPortNames().Except(baseline).SequenceEqual(new[] { a }))
            throw new InvalidOperationException("Expected one visible COM21 and no peer port.");
        using (var serial = Open(a))
            Write($"CreateDevice(\"COM21\", {emulate.ToString().ToLowerInvariant()}) + SerialPort.Open passed. Created in {created:F0} ms.");
        api.SetBaudRateEmulation(id, !emulate);
        if (api.GetDeviceInfo(id).A?.Parameters["EmuBR"] != (emulate ? "no" : "yes")) throw new InvalidOperationException("Baud emulation setting was not retained.");
        Check(api.DestroyDevice(id));
        AssertAbsent(a);

        api.CreatePair(a, b, emulate);
        using (var source = Open(a))
        using (var receiver = Open(b))
        {
            var expected = Enumerable.Range(0, 30).Select(n => (byte)(n * 7)).ToArray();
            var actual = new byte[expected.Length];
            var time = Stopwatch.StartNew();
            var write = Task.Run(() => source.Write(expected, 0, expected.Length));
            for (var offset = 0; offset < actual.Length;) offset += receiver.Read(actual, offset, actual.Length - offset);
            await write;
            if (!actual.SequenceEqual(expected)) throw new IOException("Transfer mismatch.");
            Write($"Pair transfer, baud emulation {emulate}, 30 bytes at 300 baud in {time.Elapsed.TotalMilliseconds:F0} ms.");
            if (emulate && time.ElapsedMilliseconds < 920 || !emulate && time.ElapsedMilliseconds > 750)
                throw new IOException("Unexpected baud emulation timing.");
        }
        Check(api.Stop());
        Check(api.Stop());
        AssertAbsent(a);
        AssertAbsent(b);
    }
    if (!reservations.SequenceEqual(WindowsDiagnostics.GetReservedComPortNames())) throw new IOException("COM reservations changed after cleanup.");
    api.CreateDevice("21", false); // Verify numeric strings and leave one device for the service restart phase.
}

void Check(CommandResult result)
{
    result.ThrowIfFailed();
    if (result.RebootRequired) throw new InvalidOperationException(result.Output);
    Write(result.Output);
}

void Write(string line) { if (log is null) Console.WriteLine(line); else log.WriteLine(line); }

static void AssertAbsent(string name)
{
    if (SerialPort.GetPortNames().Contains(name, StringComparer.OrdinalIgnoreCase)) throw new IOException(name + " is still present.");
}

static SerialPort Open(string name)
{
    var port = new SerialPort(name, 300) { ReadTimeout = 5000, WriteTimeout = 5000 };
    try { port.Open(); return port; }
    catch { port.Dispose(); throw; }
}
