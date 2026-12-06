using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Com0ComSharp;

namespace Com0ComSharp.VirtualUsb;

// The service processes one management request at a time. Each serial endpoint
// has its own transport, so enumeration and IPC do not block existing traffic.
internal sealed class UsbPortManager : IAsyncDisposable
{
    // The signed controller provides 30 slots on each USB bus. Public ports
    // use the USB 2 bus and a connector's bridge uses the USB 3 bus.
    private const int PublicPortLimit = 30;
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
                if (!device.Active)
                {
                    await RemoveAsync(device).ConfigureAwait(false);
                    continue;
                }
                await AttachAsync(device, stop).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await DisconnectAsync(device.Endpoints).ConfigureAwait(false);
                Trace.WriteLine($"COM device {device.Index} could not be restored: {e.Message}");
                continue;
            }
            if (device.Bridge is not { } bridge) continue;
            try
            {
                if (device.BridgeReady && bridge.NameClaimed)
                {
                    // Before private names, the bridge reserved a numbered COM port.
                    await RemoveBridgeAsync(device, bridge).ConfigureAwait(false);
                    await CreateBridgeAsync(device, stop).ConfigureAwait(false);
                }
                else if (device.BridgeReady) await AttachBridgeAsync(device, bridge, stop).ConfigureAwait(false);
                else await RemoveBridgeAsync(device, bridge).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                await DisconnectAsync([bridge]).ConfigureAwait(false);
                Trace.WriteLine($"The bridge for {device.A.Name} could not be restored: {e.Message}");
            }
        }
    }

    internal async Task<CommandResult> ExecuteAsync(Com0ComCommand command, bool suppressDeviceSounds, CancellationToken stop)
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
                    return await CreateAsync(command, suppressDeviceSounds, stop).ConfigureAwait(false);
                case Com0ComOperation.RemovePair:
                    var device = devices.SingleOrDefault(d => d.Index == command.PairIndex);
                    if (device is null) return new(operation, 0, "The virtual serial device is absent.", FailureKind.None);
                    SuppressSoundsIfRequested(device, suppressDeviceSounds);
                    return await RemoveAsync(device).ConfigureAwait(false)
                        ? new(operation, 3010, "Restart Windows to complete removal.", FailureKind.None, true)
                        : new(operation, 0, "The virtual serial device was removed.", FailureKind.None);
                case Com0ComOperation.ChangePort:
                    ChangeBaud(command);
                    return new(operation, 0, "The baud emulation setting was saved.", FailureKind.None);
                case Com0ComOperation.GetBridgePortName:
                    var name = await GetBridgePortNameAsync(ComPortNames.Normalize(command.PortA?.PortName), suppressDeviceSounds, stop).ConfigureAwait(false);
                    return new(operation, 0, $"Bridge port {name} is ready.", FailureKind.None) { BridgePortName = name };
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

    private async Task<CommandResult> CreateAsync(Com0ComCommand command, bool suppressDeviceSounds, CancellationToken stop)
    {
        var a = MakePort(command.PortA!);
        var b = command.Operation == Com0ComOperation.CreateNamedPair ? MakePort(command.PortB!) : null;
        var requested = b is null ? new[] { a } : new[] { a, b };
        if (devices.Sum(d => d.B is null ? 1 : 2) + requested.Length > PublicPortLimit)
            throw new IOException($"The virtual USB controller supports up to {PublicPortLimit} public COM ports.");
        var unavailable = UnavailableNames();
        foreach (var port in requested)
            if (unavailable.Contains(port.Name) || WindowsDiagnostics.GetDosDeviceTarget(port.Name) is not null)
                throw new SerialSetupException($"{port.Name} is already in use or reserved.", FailureKind.PortNameInUse);

        var index = Enumerable.Range(0, PublicPortLimit).First(i => devices.All(d => d.Index != i));
        var device = new UsbDeviceRecord(index, a, b) { SuppressDeviceSounds = suppressDeviceSounds };
        devices.Add(device);
        try
        {
            UsbPortStore.Save(devices);
            foreach (var port in requested) ClaimName(port);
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

    private async Task<string> GetBridgePortNameAsync(string name, bool suppressDeviceSounds, CancellationToken stop)
    {
        var device = devices.SingleOrDefault(d => d.Active && d.B is null && d.A.Name == name)
            ?? throw new ArgumentException($"Create a connector for {name} before requesting its bridge port.");
        if (!attached.TryGetValue(device.A.Serial, out var publicPort) || !publicPort.Connected)
            throw new IOException($"The connector for {name} is offline.");
        SuppressSoundsIfRequested(device, suppressDeviceSounds);
        if (device.Bridge is { } existing)
        {
            if (device.BridgeReady && !existing.NameClaimed && attached.TryGetValue(existing.Serial, out var endpoint) && endpoint.Connected)
            {
                UsbWindowsDevices.HideBridgePort(existing.Serial, existing.Name);
                return existing.Name;
            }
            await RemoveBridgeAsync(device, existing).ConfigureAwait(false);
        }
        return await CreateBridgeAsync(device, stop).ConfigureAwait(false);
    }

    private void SuppressSoundsIfRequested(UsbDeviceRecord device, bool suppressDeviceSounds)
    {
        if (!suppressDeviceSounds || device.SuppressDeviceSounds) return;
        foreach (var endpoint in device.Endpoints)
            if (UsbWindowsDevices.FindPort(endpoint.Serial) is { } port)
                UsbWindowsDevices.SuppressPortSounds(endpoint.Serial, port.InstanceId);
        device.SuppressDeviceSounds = true;
        UsbPortStore.Save(devices);
    }

    private async Task<string> CreateBridgeAsync(UsbDeviceRecord device, CancellationToken stop)
    {
        // SerialPort.Open requires a numeric suffix. These DOS device aliases
        // are outside the COM name arbiter's range and need no COMDB claim.
        var unavailable = UnavailableNames();
        string name;
        do
        {
            name = "COM" + RandomNumberGenerator.GetInt32(500_000_000, 1_000_000_000).ToString(CultureInfo.InvariantCulture);
        }
        while (unavailable.Contains(name) || WindowsDiagnostics.GetDosDeviceTarget(name) is not null);
        var bridge = new UsbPortRecord("C0C" + Guid.NewGuid().ToString("N"), name, device.A.EmulateBaudRate);
        device.Bridge = bridge;
        try
        {
            UsbPortStore.Save(devices);
            await AttachBridgeAsync(device, bridge, stop).ConfigureAwait(false);
            device.BridgeReady = true;
            UsbPortStore.Save(devices);
            return bridge.Name;
        }
        catch (Exception creationError)
        {
            try { await RemoveBridgeAsync(device, bridge).ConfigureAwait(false); }
            catch (Exception cleanupError)
            {
                throw new IOException($"{creationError.Message} Bridge cleanup is pending: {cleanupError.Message}", creationError);
            }
            throw;
        }
    }

    private HashSet<string> UnavailableNames() => WindowsDiagnostics.GetUnavailableComPortNames()
        .Concat(devices.SelectMany(d => d.Endpoints).Select(p => p.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void ClaimName(UsbPortRecord port)
    {
        try { UsbWindowsDevices.ClaimName(port.Name); }
        catch (Win32Exception e) when (e.NativeErrorCode is 32 or 183 or 1200)
        { throw new SerialSetupException($"{port.Name} is already reserved.", FailureKind.PortNameInUse); }
        port.NameClaimed = true;
        UsbPortStore.Save(devices);
    }

    private static UsbPortRecord MakePort(PortSettings settings)
    {
        if (settings != new PortSettings(portName: settings.PortName, emulateBaudRate: settings.EmulateBaudRate))
            throw new NotSupportedException("Use a COM name and the baud emulation setting with the signed driver.");
        return new("C0C" + Guid.NewGuid().ToString("N"), ComPortNames.Normalize(settings.PortName), settings.EmulateBaudRate == true);
    }

    private async Task AttachAsync(UsbDeviceRecord device, CancellationToken stop)
    {
        var a = await AttachPortAsync(device.A, device.SuppressDeviceSounds, stop).ConfigureAwait(false);
        if (device.B is { } record)
        {
            var b = await AttachPortAsync(record, device.SuppressDeviceSounds, stop).ConfigureAwait(false);
            a.Peer = b;
            b.Peer = a;
        }
    }

    private async Task AttachBridgeAsync(UsbDeviceRecord device, UsbPortRecord bridge, CancellationToken stop)
    {
        var endpoint = await AttachPortAsync(bridge, device.SuppressDeviceSounds, stop, superSpeed: true).ConfigureAwait(false);
        UsbWindowsDevices.HideBridgePort(bridge.Serial, bridge.Name);
        var publicPort = attached[device.A.Serial];
        endpoint.Peer = publicPort;
        publicPort.Peer = endpoint;
    }

    private async Task<UsbIpSerialPort> AttachPortAsync(UsbPortRecord record, bool suppressDeviceSounds, CancellationToken stop, bool superSpeed = false)
    {
        stop.ThrowIfCancellationRequested();
        if (suppressDeviceSounds && record.InstanceId is { } previous)
        {
            // Windows can assign a new serial child instance when a prepared
            // USB device is reattached. Remove the old child's COM mapping first.
            if (UsbWindowsDevices.RemoveDetachedPortRecord(previous))
                throw new SerialSetupException($"Restart Windows to restore {record.Name}.", FailureKind.RebootRequired);
            if (WindowsDiagnostics.GetDosDeviceTarget(record.Name) is not null)
                throw new SerialSetupException($"{record.Name} is already in use.", FailureKind.PortNameInUse);
            if (record.NameClaimed && !WindowsDiagnostics.GetReservedComPortNames().Contains(record.Name, StringComparer.OrdinalIgnoreCase))
                ClaimName(record);
        }
        var port = new UsbIpSerialPort(record.Serial, record.EmulateBaudRate, superSpeed);
        attached.Add(record.Serial, port);
        if (suppressDeviceSounds) port.QuietDevicePreparation = UsbWindowsDevices.PrepareQuietUsbDevice(record.Serial);
        port.HubPort = UsbWindowsDevices.Attach(port.TcpPort, port.BusId);
        var enumerated = await WaitForPortAsync(record, p => p?.Started == true, stop).ConfigureAwait(false);
        record.InstanceId = enumerated.InstanceId;
        if (!string.Equals(enumerated.Name, record.Name, StringComparison.OrdinalIgnoreCase)) record.OriginalName = enumerated.Name;
        UsbPortStore.Save(devices);
        if (suppressDeviceSounds) UsbWindowsDevices.SuppressPortSounds(record.Serial, enumerated.InstanceId, preparedBeforeAttach: true);
        if (UsbWindowsDevices.RenamePort(record.Serial, record.Name))
            throw new SerialSetupException($"Restart Windows to name {record.Name}.", FailureKind.RebootRequired);
        var ready = await WaitForPortAsync(record, p => port.Connected && UsbWindowsDevices.NameReady(p, record.Name), stop).ConfigureAwait(false);
        if (suppressDeviceSounds) UsbWindowsDevices.SuppressPortSounds(record.Serial, ready.InstanceId);
        if (record.OriginalName is { } original)
        {
            UsbWindowsDevices.ReleaseName(original);
            record.OriginalName = null;
            UsbPortStore.Save(devices);
        }
        return port;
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
        if (await DisconnectAsync(device.Endpoints, removeRecords: true).ConfigureAwait(false)) return true;
        devices.Remove(device);
        UsbPortStore.Save(devices);
        return false;
    }

    private async Task RemoveBridgeAsync(UsbDeviceRecord device, UsbPortRecord record)
    {
        device.BridgeReady = false;
        UsbPortStore.Save(devices);
        if (await DisconnectAsync([record], removeRecords: true).ConfigureAwait(false))
            throw new SerialSetupException("Restart Windows to remove the previous bridge port.", FailureKind.RebootRequired);
        device.Bridge = null;
        UsbPortStore.Save(devices);
    }

    private async Task<bool> DisconnectAsync(IEnumerable<UsbPortRecord> records, bool removeRecords = false)
    {
        var preparations = new List<IDisposable>();
        try
        {
            foreach (var record in records)
            {
                if (!attached.Remove(record.Serial, out var port)) continue;
                if (port.QuietDevicePreparation is { } preparation) preparations.Add(preparation);
                if (port.Peer is { } peer) peer.Peer = null;
                port.Peer = null;
                try
                {
                    if (port.Connected && port.HubPort > 0) UsbWindowsDevices.Detach(port.HubPort);
                }
                catch (Exception e) when (e is Win32Exception or IOException) { Trace.WriteLine(e.Message); }
                finally { await port.DisposeAsync().ConfigureAwait(false); }
            }
            return removeRecords && UsbPortStore.RemovePortRecords(records);
        }
        finally
        {
            foreach (var preparation in preparations) preparation.Dispose();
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
        if (next.Bridge is { } bridge) next.Bridge = bridge with { EmulateBaudRate = enabled };
        var position = devices.IndexOf(device);
        devices[position] = next;
        try { UsbPortStore.Save(devices); }
        catch { devices[position] = device; throw; }
        if (attached.TryGetValue(port.Serial, out var endpoint)) endpoint.EmulateBaudRate = enabled;
        if (next.Bridge is { } bridgePort && attached.TryGetValue(bridgePort.Serial, out var bridgeEndpoint)) bridgeEndpoint.EmulateBaudRate = enabled;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var device in devices) await DisconnectAsync(device.Endpoints).ConfigureAwait(false);
    }

    private sealed class SerialSetupException(string message, FailureKind failure) : IOException(message)
    {
        internal FailureKind Failure { get; } = failure;
    }
}
