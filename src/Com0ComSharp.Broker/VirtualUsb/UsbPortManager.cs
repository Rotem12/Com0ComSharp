using System.ComponentModel;
using System.Diagnostics;
using Com0ComSharp;

namespace Com0ComSharp.VirtualUsb;

// The service processes one management request at a time. Each serial endpoint
// has its own transport, so enumeration and IPC do not block existing traffic.
internal sealed class UsbPortManager : IAsyncDisposable
{
    private readonly List<UsbDeviceRecord> devices = UsbPortStore.Load();
    private readonly Dictionary<string, UsbIpSerialPort> attached = new(StringComparer.Ordinal);

    internal IReadOnlyList<VirtualPortPair> GetPairsForStop() => devices.Select(d => d.ToPair()).ToArray();

    internal async Task RestoreAsync(CancellationToken stop)
    {
        foreach (var device in devices.ToArray())
        {
            stop.ThrowIfCancellationRequested();
            try
            {
                if (device.Active) await AttachAsync(device, stop).ConfigureAwait(false);
                else await RemoveAsync(device).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await DisconnectAsync(device).ConfigureAwait(false);
                Trace.WriteLine($"COM device {device.Index} could not be restored: {e.Message}");
            }
        }
    }

    internal async Task<CommandResult> ExecuteAsync(Com0ComCommand command, CancellationToken stop)
    {
        var operation = command.Operation;
        try
        {
            stop.ThrowIfCancellationRequested();
            switch (operation)
            {
                case Com0ComOperation.CreateNamedConnector:
                case Com0ComOperation.CreateNamedPair:
                    var ready = UsbWindowsDevices.CheckController();
                    if (!ready.Success || ready.RebootRequired) return ready with { Operation = operation };
                    return await CreateAsync(command, stop).ConfigureAwait(false);
                case Com0ComOperation.RemovePair:
                    var device = devices.SingleOrDefault(d => d.Index == command.PairIndex);
                    if (device is null) return new(operation, 0, "The virtual serial device is absent.", FailureKind.None);
                    return await RemoveAsync(device).ConfigureAwait(false)
                        ? new(operation, 3010, "Restart Windows to complete removal.", FailureKind.None, true)
                        : new(operation, 0, "The virtual serial device was removed.", FailureKind.None);
                case Com0ComOperation.ChangePort:
                    ChangeBaud(command);
                    return new(operation, 0, "The baud emulation setting was saved.", FailureKind.None);
                default:
                    throw new NotSupportedException("This operation requires the legacy com0com backend.");
            }
        }
        catch (SerialSetupException e) { return new(operation, -1, e.Message, e.Failure, e.Failure == FailureKind.RebootRequired); }
        catch (Win32Exception e)
        {
            return new(operation, e.NativeErrorCode, e.Message, e.NativeErrorCode == 5 ? FailureKind.AccessDenied : FailureKind.ProcessFailed);
        }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException or TimeoutException)
        { return new(operation, -1, e.Message, e is TimeoutException ? FailureKind.TimedOut : FailureKind.ProcessFailed); }
    }

    private async Task<CommandResult> CreateAsync(Com0ComCommand command, CancellationToken stop)
    {
        var a = MakePort(command.PortA!);
        var b = command.Operation == Com0ComOperation.CreateNamedPair ? MakePort(command.PortB!) : null;
        if (devices.Sum(d => d.B is null ? 1 : 2) + (b is null ? 1 : 2) > 30)
            throw new IOException("The virtual USB controller supports up to 30 ports.");
        var requested = b is null ? new[] { a } : new[] { a, b };
        var unavailable = WindowsDiagnostics.GetUnavailableComPortNames()
            .Concat(devices.SelectMany(d => d.Endpoints).Select(p => p.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var port in requested)
            if (unavailable.Contains(port.Name) || WindowsDiagnostics.GetDosDeviceTarget(port.Name) is not null)
                throw new SerialSetupException($"{port.Name} is already in use or reserved.", FailureKind.PortNameInUse);

        var index = Enumerable.Range(0, 30).First(i => devices.All(d => d.Index != i));
        var device = new UsbDeviceRecord(index, a, b);
        devices.Add(device);
        try
        {
            UsbPortStore.Save(devices);
            foreach (var port in requested)
            {
                try { UsbWindowsDevices.ClaimName(port.Name); }
                catch (Win32Exception e) when (e.NativeErrorCode is 32 or 183 or 1200)
                { throw new SerialSetupException($"{port.Name} is already reserved.", FailureKind.PortNameInUse); }
                port.NameClaimed = true;
                UsbPortStore.Save(devices);
            }
            await AttachAsync(device, stop).ConfigureAwait(false);
            device.Active = true;
            UsbPortStore.Save(devices);
            return new(command.Operation, 0, $"{string.Join(" and ", requested.Select(p => p.Name))} ready.", FailureKind.None) { CreatedPairIndex = index };
        }
        catch (Exception creationError)
        {
            try
            {
                if (await RemoveAsync(device).ConfigureAwait(false))
                    throw new IOException("Restart Windows to remove the incomplete device.");
            }
            catch (Exception cleanupError)
            {
                return new(command.Operation, -1, $"{creationError.Message} Cleanup of device {index} is pending: {cleanupError.Message}", FailureKind.ProcessFailed)
                    { CreatedPairIndex = index };
            }
            throw;
        }
    }

    private static UsbPortRecord MakePort(PortSettings settings)
    {
        if (settings != new PortSettings(portName: settings.PortName, emulateBaudRate: settings.EmulateBaudRate))
            throw new NotSupportedException("Use a COM name and the baud emulation setting with the signed driver.");
        return new("C0C" + Guid.NewGuid().ToString("N"), ComPortNames.Normalize(settings.PortName), settings.EmulateBaudRate == true);
    }

    private async Task AttachAsync(UsbDeviceRecord device, CancellationToken stop)
    {
        var ports = new List<(UsbPortRecord Record, UsbIpSerialPort Port)>();
        foreach (var record in device.Endpoints)
        {
            var endpoint = new UsbIpSerialPort(record.Serial, record.EmulateBaudRate);
            attached.Add(record.Serial, endpoint);
            ports.Add((record, endpoint));
        }
        if (ports.Count == 2)
        {
            ports[0].Port.Peer = ports[1].Port;
            ports[1].Port.Peer = ports[0].Port;
        }
        foreach (var (record, port) in ports)
        {
            stop.ThrowIfCancellationRequested();
            port.HubPort = UsbWindowsDevices.Attach(port.TcpPort, port.BusId);
            var enumerated = await WaitForPortAsync(record, p => p?.Started == true, stop).ConfigureAwait(false);
            record.InstanceId = enumerated.InstanceId;
            if (!string.Equals(enumerated.Name, record.Name, StringComparison.OrdinalIgnoreCase)) record.OriginalName = enumerated.Name;
            UsbPortStore.Save(devices);
            if (UsbWindowsDevices.RenamePort(record.Serial, record.Name))
                throw new SerialSetupException($"Restart Windows to name {record.Name}.", FailureKind.RebootRequired);
            await WaitForPortAsync(record, p => port.Connected && UsbWindowsDevices.NameReady(p, record.Name), stop).ConfigureAwait(false);
            if (record.OriginalName is { } original)
            {
                UsbWindowsDevices.ReleaseName(original);
                record.OriginalName = null;
                UsbPortStore.Save(devices);
            }
        }
    }

    private static async Task<UsbWindowsDevices.PortDevice> WaitForPortAsync(UsbPortRecord record,
        Func<UsbWindowsDevices.PortDevice?, bool> ready, CancellationToken stop)
    {
        var timing = Stopwatch.StartNew();
        while (timing.Elapsed < TimeSpan.FromSeconds(15))
        {
            stop.ThrowIfCancellationRequested();
            var device = UsbWindowsDevices.FindPort(record.Serial);
            if (ready(device)) return device!;
            await Task.Delay(25, stop).ConfigureAwait(false);
        }
        throw new TimeoutException($"Windows did not finish opening the device mapping for {record.Name}.");
    }

    private async Task<bool> RemoveAsync(UsbDeviceRecord device)
    {
        device.Active = false;
        UsbPortStore.Save(devices);
        await DisconnectAsync(device).ConfigureAwait(false);
        if (UsbPortStore.RemoveDeviceRecords(device)) return true;
        devices.Remove(device);
        UsbPortStore.Save(devices);
        return false;
    }

    private async Task DisconnectAsync(UsbDeviceRecord device)
    {
        foreach (var record in device.Endpoints)
        {
            if (!attached.Remove(record.Serial, out var port)) continue;
            try
            {
                if (port.Connected && port.HubPort > 0) UsbWindowsDevices.Detach(port.HubPort);
            }
            catch (Exception e) when (e is Win32Exception or IOException) { Trace.WriteLine(e.Message); }
            finally { await port.DisposeAsync().ConfigureAwait(false); }
        }
    }

    private void ChangeBaud(Com0ComCommand command)
    {
        var settings = command.PortA!;
        if (settings.EmulateBaudRate is not bool enabled || settings != new PortSettings(emulateBaudRate: enabled))
            throw new NotSupportedException("The signed driver supports changing baud emulation on an existing port.");
        var id = command.PortId!;
        var index = int.Parse(id.AsSpan(4), System.Globalization.CultureInfo.InvariantCulture);
        var device = devices.SingleOrDefault(d => d.Active && d.Index == index);
        var port = char.ToUpperInvariant(id[3]) == 'A' ? device?.A : device?.B;
        if (port is null) throw new ArgumentException($"Virtual serial endpoint {id} does not exist.");
        var changed = port with { EmulateBaudRate = enabled };
        var next = device! with { A = port == device!.A ? changed : device.A, B = port == device.B ? changed : device.B };
        var position = devices.IndexOf(device);
        devices[position] = next;
        try { UsbPortStore.Save(devices); }
        catch { devices[position] = device; throw; }
        if (attached.TryGetValue(port.Serial, out var endpoint)) endpoint.EmulateBaudRate = enabled;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var device in devices) await DisconnectAsync(device).ConfigureAwait(false);
    }

    private sealed class SerialSetupException(string message, FailureKind failure) : IOException(message)
    {
        internal FailureKind Failure { get; } = failure;
    }
}
