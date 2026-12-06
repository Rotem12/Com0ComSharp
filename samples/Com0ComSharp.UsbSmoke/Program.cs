using System.Diagnostics;
using System.IO.Ports;
using System.Runtime.InteropServices;
using Com0ComSharp;

// Run on a disposable Windows VM with COM21 and COM22 free. The two client
// phases have no helper path and must run as a standard local user.
if (args.Length < 1) throw new ArgumentException("A smoke test phase is required.");
using var log = args.Length >= 2 ? new StreamWriter(args[1]) { AutoFlush = true } : null;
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
        case "many" when !admin:
            TestManyConnectors(api);
            break;
        case "bridge-peer" when !admin:
            if (!SerialPort.GetPortNames().Contains("COM21", StringComparer.OrdinalIgnoreCase))
                throw new IOException("COM21 disappeared from enumeration.");
            using (var external = Open("COM21"))
            {
                var data = AppPayload();
                var time = Stopwatch.StartNew();
                external.Write(data, 0, data.Length);
                var reply = new byte[BridgePayload().Length];
                for (var offset = 0; offset < reply.Length;) offset += external.Read(reply, offset, reply.Length - offset);
                if (!reply.SequenceEqual(BridgePayload())) throw new IOException("The second process received incorrect bridge data.");
                Write($"External process opened COM21 and exchanged bytes in {time.ElapsedMilliseconds} ms.");
            }
            break;
        case "restored" when !admin:
            if (api.GetDevices().Single().A?.EffectiveName != "COM21") throw new InvalidOperationException("The broker did not retain COM21.");
            Check(api.InstallDriver()); // Wait for restore to finish without setup or elevation.
            var savedBridge = UsbPortStore.Load().Single().Bridge?.Name ?? throw new InvalidOperationException("The broker lost the saved bridge alias.");
            if (api.GetBridgePortName("COM21") != savedBridge) throw new InvalidOperationException("The bridge alias changed across a service restart.");
            var restoredDevice = UsbPortStore.Load().Single();
            AssertQuietPorts(restoredDevice.Index);
            if (!WindowsDiagnostics.GetReservedComPortNames().Contains("COM21", StringComparer.OrdinalIgnoreCase))
                throw new IOException("The restored quiet port lost its COM21 reservation.");
            await TestBridgeAsync(savedBridge).ConfigureAwait(false);
            Write("Both processes reopened the connector after restarting the broker service.");
            Check(api.Stop());
            AssertAbsent("COM21");
            var absentRecords = string.Join(", ", UsbWindowsDevices.GetPortRecordsUsingName("COM21"));
            var reserved = WindowsDiagnostics.GetUnavailableComPortNames().Contains("COM21", StringComparer.OrdinalIgnoreCase);
            var bridgeTarget = WindowsDiagnostics.GetDosDeviceTarget(savedBridge);
            if (reserved || absentRecords.Length != 0 || bridgeTarget is not null)
                throw new IOException($"After cleanup COM21 reserved={reserved}, device records={absentRecords}, bridge target={bridgeTarget}.");
            break;
        case "upgraded" when !admin:
            if (api.GetDevices().Single().A?.EffectiveName != "COM21") throw new InvalidOperationException("The upgraded broker lost the existing connector.");
            var bridge = api.GetBridgePortName("COM21");
            AssertPrivateBridgeName(api, bridge);
            AssertQuietPorts(UsbPortStore.Load().Single().Index);
            if (args.Length == 3)
            {
                var oldName = args[2];
                if (WindowsDiagnostics.GetReservedComPortNames().Contains(oldName, StringComparer.OrdinalIgnoreCase))
                    throw new IOException($"The old bridge still reserves {oldName} after upgrading.");
                var newPublicId = api.CreateDevice(oldName);
                using (var port = Open(oldName)) Write($"Reused the previous bridge number {oldName} as a public COM port.");
                Check(api.DestroyDevice(newPublicId));
            }
            await TestBridgeAsync(bridge).ConfigureAwait(false);
            Write("The connector from the previous release now supports the bridge.");
            Check(api.Stop());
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
    var audible = new Com0ComApi(suppressDeviceSounds: false);
    foreach (var emulate in new[] { false, true })
    {
        var clock = Stopwatch.StartNew();
        var id = api.CreateDevice("COM21", emulate);
        var created = clock.Elapsed.TotalMilliseconds;
        var info = api.GetDeviceInfo(id);
        if (info.A?.EffectiveName != a || info.B is not null || !SerialPort.GetPortNames().Except(baseline).SequenceEqual(new[] { a }))
            throw new InvalidOperationException("Expected one visible COM21 and no peer port.");
        var bridge = api.GetBridgePortName("21");
        AssertQuietPorts(id);
        AssertPrivateBridgeName(api, bridge);
        if (bridge == a || bridge != api.GetBridgePortName(a) || !SerialPort.GetPortNames().Except(baseline).SequenceEqual(new[] { a }))
            throw new InvalidOperationException("Expected a stable, undiscoverable bridge port behind COM21.");
        var bridgeTime = await TestBridgeAsync(bridge).ConfigureAwait(false);
        Write($"COM21 with baud emulation {emulate}: CreateDevice took {created:F0} ms. The bridge received DataReceived and the other process received its reply.");
        if (emulate && bridgeTime < 1840 || !emulate && bridgeTime > 1200)
            throw new IOException("Unexpected baud emulation timing across the bridge.");
        api.SetBaudRateEmulation(id, !emulate);
        if (api.GetDeviceInfo(id).A?.Parameters["EmuBR"] != (emulate ? "no" : "yes")) throw new InvalidOperationException("Baud emulation setting was not retained.");
        Check(api.DestroyDevice(id));
        AssertAbsent(a);

        var pair = audible.CreatePair(a, b, emulate);
        if (UsbPortStore.Load().Single(d => d.Index == pair).Endpoints.Any(p => UsbWindowsDevices.ReadPortSoundSuppression(p.Serial) != (false, false)))
            throw new InvalidOperationException("A serial port was muted with sound suppression disabled.");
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
    api.CreateDevice("21", false);
    api.GetBridgePortName("COM21"); // Leave both sides for the service restart phase.
}

void AssertQuietPorts(int index)
{
    var device = UsbPortStore.Load().Single(d => d.Index == index);
    if (!device.SuppressDeviceSounds) throw new InvalidOperationException("The broker did not save the sound setting.");
    foreach (var endpoint in device.Endpoints)
    {
        var (parent, port) = UsbWindowsDevices.ReadPortSoundSuppression(endpoint.Serial);
        if (!parent || !port)
            throw new InvalidOperationException($"{endpoint.Name} NoConnectSound: USB device={parent}, serial port={port}.");
    }
    Write("Verified NoConnectSound on the virtual USB devices and serial ports.");
}

void TestManyConnectors(Com0ComApi api)
{
    const int count = 30;
    var originallyVisible = SerialPort.GetPortNames();
    var originallyReserved = WindowsDiagnostics.GetReservedComPortNames();
    var unavailable = WindowsDiagnostics.GetUnavailableComPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
    var numbers = Enumerable.Range(1, 4096).Where(n => !unavailable.Contains(ComName(n))).Take(count).ToArray();
    if (numbers.Length != count || !numbers.Contains(29) || !numbers.Contains(11))
        throw new InvalidOperationException("Use a test machine with COM11, COM29 and 28 other COM numbers available.");
    var ports = new List<(int Number, SerialPort Bridge, SerialPort Public)>();
    var bridgeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var publicNames = numbers.Select(ComName).ToArray();
    try
    {
        // Only provision the public sides below COM11 first. In v0.9.1,
        // opening the COM29 bridge next would take COM11 for itself.
        foreach (var number in numbers.Where(n => n < 11)) Create(number);
        Create(29);
        OpenBoth(29);
        Create(11);
        OpenBoth(11);
        Write("Created and opened COM11 while COM29 and its bridge were already open.");

        foreach (var number in numbers.Where(n => n < 11)) OpenBoth(number);
        foreach (var number in numbers.Where(n => n > 11 && n != 29))
        {
            Create(number);
            OpenBoth(number);
        }
        AssertNames(originallyVisible.Concat(publicNames), SerialPort.GetPortNames(), "Unexpected visible COM ports at capacity.");
        AssertNames(originallyReserved.Concat(publicNames), WindowsDiagnostics.GetReservedComPortNames(), "Bridge ports reserved numbered COM ports.");

        // Send each connector a different sequence while all 60 handles are
        // held open, then verify that every byte reached its own peer.
        foreach (var port in ports) Send(port.Public, Payload(port.Number, 0x55));
        foreach (var port in ports)
        {
            Receive(port.Bridge, Payload(port.Number, 0x55));
            Send(port.Bridge, Payload(port.Number, 0xaa));
        }
        foreach (var port in ports) Receive(port.Public, Payload(port.Number, 0xaa));
        Write($"Verified simultaneous bidirectional transfers on {ports.Count} connectors with {ports.Count * 2} open serial handles.");
        Write($"Public ports tested: {string.Join(", ", publicNames)}.");
    }
    finally
    {
        foreach (var port in ports)
        {
            port.Public.Dispose();
            port.Bridge.Dispose();
        }
        Check(api.Stop());
    }
    AssertNames(originallyVisible, SerialPort.GetPortNames(), "Public ports remain after cleanup.");
    AssertNames(originallyReserved, WindowsDiagnostics.GetReservedComPortNames(), "COM reservations changed after cleanup.");
    if (bridgeNames.Any(name => WindowsDiagnostics.GetDosDeviceTarget(name) is not null))
        throw new IOException("A private bridge name remains after cleanup.");

    void Create(int number)
    {
        try { api.CreateDevice(number, emulateBaudRate: number % 2 == 1); }
        catch (Com0ComException e) when (e.Result.Failure == FailureKind.PortNameInUse)
        {
            var name = ComName(number);
            var records = string.Join(", ", UsbWindowsDevices.GetPortRecordsUsingName(name));
            Write($"{name} reserved={WindowsDiagnostics.GetReservedComPortNames().Contains(name)}, target={WindowsDiagnostics.GetDosDeviceTarget(name)}, device records={records}");
            throw;
        }
    }

    void OpenBoth(int number)
    {
        var name = ComName(number);
        var bridgeName = api.GetBridgePortName(name);
        AssertPrivateBridgeName(api, bridgeName);
        if (!bridgeNames.Add(bridgeName)) throw new IOException("Two connectors share a bridge name.");
        var bridge = Open(bridgeName, 9600);
        try { ports.Add((number, bridge, Open(name, 9600))); }
        catch { bridge.Dispose(); throw; }
    }

    static string ComName(int number) => "COM" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static byte[] Payload(int number, byte direction) => [(byte)number, (byte)(number >> 8), direction];
    static void Send(SerialPort port, byte[] bytes) => port.Write(bytes, 0, bytes.Length);
    static void Receive(SerialPort port, byte[] expected)
    {
        var actual = new byte[expected.Length];
        for (var offset = 0; offset < expected.Length;) offset += port.Read(actual, offset, actual.Length - offset);
        if (!actual.SequenceEqual(expected)) throw new IOException($"Data reached the wrong port ({port.PortName}).");
    }

    static void AssertNames(IEnumerable<string> expected, IEnumerable<string> actual, string error)
    {
        if (!new HashSet<string>(expected, StringComparer.OrdinalIgnoreCase).SetEquals(actual)) throw new IOException(error);
    }
}

static void AssertPrivateBridgeName(Com0ComApi api, string bridgeName)
{
    if (!bridgeName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || !uint.TryParse(bridgeName.Substring(3), out var number) || number <= 4096)
        throw new IOException($"Bridge returned a name in the public COM port range ({bridgeName}).");
    try { api.CreateDevice(bridgeName); }
    catch (ArgumentException) { return; }
    throw new IOException("CreateDevice accepted a private bridge name.");
}

async Task<long> TestBridgeAsync(string bridgeName)
{
    using var port = new SerialPort(bridgeName, 300) { ReadTimeout = 5000, WriteTimeout = 5000 };
    var received = new byte[AppPayload().Length];
    var count = 0;
    var dataReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
    port.DataReceived += (_, _) =>
    {
        try
        {
            while (count < received.Length && port.BytesToRead != 0)
                count += port.Read(received, count, Math.Min(port.BytesToRead, received.Length - count));
            if (count == received.Length) dataReceived.TrySetResult(received);
        }
        catch (Exception e) { dataReceived.TrySetException(e); }
    };
    port.Open();

    using var current = Process.GetCurrentProcess();
    using var peer = Process.Start(new ProcessStartInfo(current.MainModule!.FileName!, "bridge-peer")
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        CreateNoWindow = true
    }) ?? throw new IOException("Could not launch the second COM client.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var exited = RuntimeCompatibility.WaitForExitAsync(peer, timeout.Token);
    var output = peer.StandardOutput.ReadToEndAsync();
    try
    {
        if (await Task.WhenAny(dataReceived.Task, exited).ConfigureAwait(false) != dataReceived.Task)
            throw new IOException("The bridge did not receive the second process's bytes. " + (output.IsCompleted ? await output : ""));
        if (!(await dataReceived.Task.ConfigureAwait(false)).SequenceEqual(AppPayload()))
            throw new IOException("DataReceived delivered incorrect data to the bridge.");
        var reply = BridgePayload();
        port.Write(reply, 0, reply.Length);
        await exited.ConfigureAwait(false);
        var message = (await output.ConfigureAwait(false)).TrimEnd();
        Write(message);
        if (peer.ExitCode != 0) throw new IOException($"The COM21 process failed with exit {peer.ExitCode}.");
        var timing = System.Text.RegularExpressions.Regex.Match(message, @"exchanged bytes in ([0-9]+) ms");
        return long.Parse(timing.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }
    finally { if (!peer.HasExited) peer.Kill(); }
}

static byte[] AppPayload() => Enumerable.Range(0, 30).Select(n => (byte)(n * 7)).ToArray();
static byte[] BridgePayload() => Enumerable.Range(0, 30).Select(n => (byte)(255 - n * 5)).ToArray();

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

static SerialPort Open(string name, int baudRate = 300)
{
    var port = new SerialPort(name, baudRate) { ReadTimeout = 5000, WriteTimeout = 5000 };
    try { port.Open(); return port; }
    catch { port.Dispose(); throw; }
}
