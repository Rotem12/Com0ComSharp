using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Com0ComSharp;

// Installs one dedicated USB/IP controller. Its extension filter is not needed
// for virtual serial ports and would also match ordinary USB 3 root hubs.
internal static class UsbWindowsDevices
{
    internal const string Inf = "usbip2_ude.inf";
    private const string ControllerHardwareId = @"ROOT\USBIP_WIN2\UDE";
    private const string ControllerPrefix = @"ROOT\COM0COMSHARPUSB\";
    private static readonly Guid UsbClass = new("36fc9e60-c465-11cf-8056-444553540000");
    private static readonly Guid PortsClass = new("4d36e978-e325-11ce-bfc1-08002be10318");
    private static readonly Guid ControllerInterface = new("b4030c06-dc5f-4fcc-87eb-e5515a0935c0");
    private static readonly DevicePropertyKey NoConnectSound = new() { Format = new Guid("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), Id = 17 };
    private const uint DevPropTypeBoolean = 0x11;
    private const byte DevPropTrue = 0xff;
    private const string VirtualUsbPrefix = @"USB\VID_FFFF&PID_C05C";
    private const uint NoSuchDevice = 0xe000020b;
    private const uint NoSuchDeviceNode = 0x0d;
    private const uint DifRegisterDevice = 0x19, DifPropertyChange = 0x12;

    internal static string? ControllerInstanceId()
    {
        using var devices = DeviceSet.InClass(UsbClass, false);
        return devices.Enumerate().Select(d => devices.InstanceId(d)).SingleOrDefault(IsController);
    }

    private static bool IsController(string id) => id.StartsWith(ControllerPrefix, StringComparison.OrdinalIgnoreCase);

    internal static bool ControllerReady()
    {
        var id = ControllerInstanceId();
        return id is not null && InterfacePath(id) is not null;
    }

    internal static IReadOnlyList<DeviceStatus> GetDeviceStatus()
    {
        var result = new List<DeviceStatus>();
        using var devices = DeviceSet.Empty();
        if (ControllerInstanceId() is string id && devices.Open(id) is DeviceInfo controller)
            result.Add(new DeviceStatus(id, "Com0ComSharp virtual USB controller", null, null, Problem(controller), IsStarted(controller))
                { ProblemStatus = ReadProblemStatus(devices.Handle, ref controller) });
        foreach (var device in UsbPortStore.Load())
        {
            foreach (var port in device.Endpoints)
            {
                if (FindPort(port.Serial) is not PortDevice serial || devices.Open(serial.InstanceId) is not DeviceInfo data) continue;
                var endpoint = ReferenceEquals(port, device.A) ? "A" : "B";
                result.Add(new DeviceStatus(serial.InstanceId, "Com0ComSharp virtual serial port", $"CNC{endpoint}{device.Index}", serial.Name, Problem(data), serial.Started)
                    { ProblemStatus = ReadProblemStatus(devices.Handle, ref data) });
            }
        }
        return result;
    }

    internal static CommandResult Install(DriverPackage package, Action<string>? recordStagedInf = null)
    {
        const Com0ComOperation operation = Com0ComOperation.InstallDriver;
        var path = Path.Combine(package.DirectoryPath, Inf);
        if (ControllerReady() && StagedDriverPackage.IsInstalled(package))
            return new(operation, 0, "The virtual serial controller is installed.", FailureKind.None);
        var published = new StringBuilder(260);
        var staged = SetupCopyOEMInfW(path, null, 1, 8, published, (uint)published.Capacity, out _, IntPtr.Zero); // SP_COPY_NOOVERWRITE
        if (!staged && Marshal.GetLastWin32Error() != 80) Check(false); // Existing packages are shared.
        if (staged) recordStagedInf?.Invoke(Path.GetFileName(published.ToString()));
        var stagedInf = StagedDriverPackage.GetDriverStoreLocation(published.ToString())
            ?? throw new IOException("The controller INF was not found in Windows DriverStore.");
        using var devices = DeviceSet.InClass(UsbClass, false);
        var existing = devices.Enumerate().Where(d => IsController(devices.InstanceId(d))).ToArray();
        var created = existing.Length == 0;
        var data = created ? devices.RegisterController() : existing.Single();
        try
        {
            if (devices.Install(ref data, stagedInf)) return new(operation, 3010, "Restart Windows to start the virtual serial controller.", FailureKind.None, true);
            if (!WaitForController(devices.InstanceId(data)))
            {
                var problem = Problem(data);
                var blocked = problem is 48 or 52 || WindowsDiagnostics.IsDriverSigningStatus(ReadProblemStatus(devices.Handle, ref data));
                return new(operation, -1, $"Windows could not start the virtual USB controller (Device Manager code {problem}).",
                    blocked ? FailureKind.DriverBlocked : FailureKind.ProcessFailed);
            }
            return new(operation, 0, "The Microsoft-signed virtual serial controller is installed and running.", FailureKind.None);
        }
        catch
        {
            if (created) DiUninstallDevice(IntPtr.Zero, devices.Handle, ref data, 0, out _);
            throw;
        }
    }

    internal static CommandResult CheckController()
    {
        const Com0ComOperation operation = Com0ComOperation.InstallDriver;
        if (ControllerReady()) return new(operation, 0, "The virtual serial controller and broker are ready.", FailureKind.None);
        var id = ControllerInstanceId();
        using var devices = DeviceSet.Empty();
        if (id is null || devices.Open(id) is not DeviceInfo data)
            return new(operation, 2, "The virtual serial controller is missing.", FailureKind.NotInstalled);
        var problem = Problem(data);
        if (problem is 14) return new(operation, 3010, "Restart Windows to start the virtual serial controller.", FailureKind.None, true);
        var blocked = problem is 48 or 52 || WindowsDiagnostics.IsDriverSigningStatus(ReadProblemStatus(devices.Handle, ref data));
        return new(operation, -1, $"The virtual serial controller did not start (Device Manager code {problem}).",
            blocked ? FailureKind.DriverBlocked : FailureKind.ProcessFailed);
    }

    internal static bool RemoveStagedInf(DriverPackage package, string publishedName)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(publishedName, @"\Aoem[0-9]+\.inf\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            throw new InvalidDataException("Invalid staged INF receipt.");
        var inf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", publishedName);
        if (!File.Exists(inf) || ManagementBrokerInstaller.HashFile(inf) != ManagementBrokerInstaller.HashFile(Path.Combine(package.DirectoryPath, Inf))) return true;
        if (SetupUninstallOEMInfW(publishedName, 0, IntPtr.Zero)) return true;
        if (unchecked((uint)Marshal.GetLastWin32Error()) == 0xe000023d) return false; // Another device still needs this INF.
        Check(false);
        return false;
    }

    internal static bool RemoveController()
    {
        using var devices = DeviceSet.InClass(UsbClass, false);
        foreach (var controller in devices.Enumerate())
        {
            if (!IsController(devices.InstanceId(controller))) continue;
            var data = controller;
            Check(DiUninstallDevice(IntPtr.Zero, devices.Handle, ref data, 0, out var reboot));
            if (reboot) return true;
        }
        return false;
    }

    private static bool WaitForController(string id)
    {
        var until = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < until)
        {
            if (InterfacePath(id) is not null) return true;
            using var devices = DeviceSet.Empty();
            if (devices.Open(id) is DeviceInfo data && Problem(data) is 10 or 39 or 48 or 52) return false;
            Thread.Sleep(75);
        }
        return false;
    }

    private static string? InterfacePath(string controller)
    {
        var guid = ControllerInterface;
        if (CM_Get_Device_Interface_List_SizeW(out var size, ref guid, controller, 0) != 0 || size <= 1) return null;
        var buffer = new char[size];
        if (CM_Get_Device_Interface_ListW(ref guid, controller, buffer, size, 0) != 0) return null;
        var length = Array.IndexOf(buffer, '\0');
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    internal static int Attach(int tcpPort, string busId)
    {
        using var handle = OpenController();
        // usbip-win2 v0.9.8.1 ioctl::plugin_hardware layout, pinned with the driver.
        var input = new byte[1124];
        PutUInt32(input, 0, (uint)input.Length);
        if (busId.Length is < 1 or >= 32 || busId.Any(c => !Uri.IsHexDigit(c))) throw new ArgumentException("Invalid virtual USB bus ID.", nameof(busId));
        Encoding.ASCII.GetBytes(busId).CopyTo(input, 12);
        Encoding.ASCII.GetBytes(tcpPort.ToString(CultureInfo.InvariantCulture)).CopyTo(input, 44);
        Encoding.ASCII.GetBytes("127.0.0.1").CopyTo(input, 76);
        input[1120] = 1; // Low latency receive mode.
        var output = new byte[8];
        Check(DeviceIoControl(handle, 0x0022e018, input, (uint)input.Length, output, (uint)output.Length, out var received, IntPtr.Zero));
        var port = BitConverter.ToInt32(output, 4);
        if (received != output.Length || port < 1) throw new IOException("Invalid attach reply from the virtual USB controller.");
        return port;
    }

    internal static void Detach(int port)
    {
        if (port < 1) throw new ArgumentOutOfRangeException(nameof(port));
        using var handle = OpenController();
        var input = new byte[8];
        PutUInt32(input, 0, 8);
        PutUInt32(input, 4, (uint)port);
        Check(DeviceIoControl(handle, 0x0022e004, input, (uint)input.Length, null, 0, out _, IntPtr.Zero));
    }

    private static SafeFileHandle OpenController()
    {
        var instance = ControllerInstanceId();
        var path = instance is not null ? InterfacePath(instance) : null;
        if (path is null) throw new IOException("The virtual serial controller is not running.");
        var handle = CreateFileW(path, 0xc0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error, "Cannot open the virtual serial controller.");
    }

    internal sealed record PortDevice(string InstanceId, string? Name, bool Started);

    internal static PortDevice? FindPort(string serial)
    {
        using var devices = DeviceSet.InClass(PortsClass, true);
        var usbId = UsbDeviceId(serial);
        foreach (var data in devices.Enumerate())
        {
            var id = devices.InstanceId(data);
            if (!IsOwnedPort(id, data.DevInst, usbId)) continue;
            using var key = devices.OpenKey(data, false);
            return new(id, key?.GetValue("PortName") as string, IsStarted(data));
        }
        return null;
    }

    private static bool IsOwnedPort(string id, uint node, string usbId)
    {
        if (!id.StartsWith(VirtualUsbPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        var sawSerial = string.Equals(id, usbId, StringComparison.OrdinalIgnoreCase);
        for (var distance = 0; distance < 8 && CM_Get_Parent(out node, node, 0) == 0; distance++)
        {
            var buffer = new StringBuilder(512);
            if (CM_Get_Device_IDW(node, buffer, (uint)buffer.Capacity, 0) != 0) return false;
            var parent = buffer.ToString();
            if (string.Equals(parent, usbId, StringComparison.OrdinalIgnoreCase)) sawSerial = true;
            if (sawSerial && IsController(parent)) return true;
        }
        return false;
    }

    internal static IDisposable PrepareQuietUsbDevice(string serial)
    {
        var id = UsbDeviceId(serial);
        var devices = DeviceSet.Empty();
        try
        {
            // The USB serial identifies the parent before the hub reports arrival.
            // Keep the information set until detach. Closing a set that created
            // a device entry can clear the registry data while the device is live.
            var data = devices.Open(id) ?? devices.CreatePlaceholder(id);
            if (CM_Get_DevNode_Status(out _, out _, data.DevInst, 0) == 0 && !IsOwnedPort(id, data.DevInst, id))
                throw new IOException("Cannot verify ownership of the USB device for sound suppression.");
            SuppressConnectionSound(devices.Handle, ref data);
            return devices;
        }
        catch { devices.Dispose(); throw; }
    }

    internal static void SuppressPortSounds(string serial, string instanceId, bool preparedBeforeAttach = false)
    {
        var parentId = UsbDeviceId(serial);
        using var devices = DeviceSet.Empty();
        if (devices.Open(instanceId) is not DeviceInfo port || !IsOwnedPort(instanceId, port.DevInst, parentId)
            || devices.Open(parentId) is not DeviceInfo parent)
            throw new IOException("Cannot verify ownership of the USB serial port for sound suppression.");

        if (preparedBeforeAttach)
        {
            if (!HasSuppressedSound(devices.Handle, ref parent))
                throw new IOException("Windows lost the device's sound setting during USB enumeration.");
        }
        else SuppressConnectionSound(devices.Handle, ref parent);

        if (!string.Equals(instanceId, parentId, StringComparison.OrdinalIgnoreCase)) SuppressConnectionSound(devices.Handle, ref port);
    }

    internal static (bool UsbDevice, bool SerialPort) ReadPortSoundSuppression(string serial)
    {
        var port = FindPort(serial) ?? throw new IOException("The virtual serial port is not present.");
        using var devices = DeviceSet.Empty();
        return (devices.Open(UsbDeviceId(serial)) is DeviceInfo parent && HasSuppressedSound(devices.Handle, ref parent),
            devices.Open(port.InstanceId) is DeviceInfo child && HasSuppressedSound(devices.Handle, ref child));
    }

    private static void SuppressConnectionSound(IntPtr set, ref DeviceInfo data)
    {
        var property = NoConnectSound;
        var value = DevPropTrue;
        if (!SetupDiSetDevicePropertyW(set, ref data, ref property, DevPropTypeBoolean, ref value, sizeof(byte), 0))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not set the virtual USB device's connection sound preference.");
    }

    private static bool HasSuppressedSound(IntPtr set, ref DeviceInfo data)
    {
        var property = NoConnectSound;
        return SetupDiGetDevicePropertyW(set, ref data, ref property, out var type, out var value, sizeof(uint), out var size, 0)
            && type == DevPropTypeBoolean && size == sizeof(byte) && (byte)value == DevPropTrue;
    }

    internal static bool RenamePort(string serial, string name)
    {
        var port = FindPort(serial) ?? throw new IOException("The new USB serial device has no Windows COM port.");
        if (string.Equals(port.Name, name, StringComparison.OrdinalIgnoreCase)) return false;
        using var devices = DeviceSet.Empty();
        var data = devices.Open(port.InstanceId) ?? throw new IOException("The USB serial port disappeared before it could be named.");
        if (!IsOwnedPort(port.InstanceId, data.DevInst, UsbDeviceId(serial))) throw new IOException("Cannot verify ownership of the USB serial port.");
        using (var key = devices.OpenKey(data, true) ?? throw new IOException("The COM port has no device settings."))
            key.SetValue("PortName", name, RegistryValueKind.String);
        devices.SetString(ref data, 12, $"Com0ComSharp Virtual Serial Port ({name})");
        return devices.Restart(ref data);
    }

    internal static bool RemovePortRecords(string serial, string? portInstanceId)
    {
        using var devices = DeviceSet.Empty();
        var parent = UsbDeviceId(serial);
        // IDs come from this broker's own persisted records. Before an active
        // removal the running port has already passed the controller/serial check.
        foreach (var id in new[] { parent, portInstanceId })
        {
            if (id is null) continue;
            if (!id.StartsWith(VirtualUsbPrefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("Invalid virtual USB device record.");
            if (devices.Open(id) is not DeviceInfo data) continue;
            if (UninstallPort(devices, ref data)) return true;
        }
        return false;
    }

    internal static bool RemoveDetachedPortRecord(string instanceId)
    {
        // This exact ID was recorded when the broker verified the port's ancestry.
        if (!instanceId.StartsWith(VirtualUsbPrefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Invalid virtual USB device record.");
        using var devices = DeviceSet.Empty();
        if (devices.Open(instanceId) is not DeviceInfo data) return false;
        if (data.ClassGuid != PortsClass || CM_Get_DevNode_Status(out _, out _, data.DevInst, 0) != NoSuchDeviceNode)
            throw new IOException("The previous virtual serial port has not detached from Windows.");
        return UninstallPort(devices, ref data);
    }

    private static bool UninstallPort(DeviceSet devices, ref DeviceInfo data)
    {
        if (DiUninstallDevice(IntPtr.Zero, devices.Handle, ref data, 0, out var reboot)) return reboot;
        var error = Marshal.GetLastWin32Error();
        // Completing the USB detach can remove the instance between Open and uninstall.
        if (unchecked((uint)error) == NoSuchDevice) return false;
        throw new Win32Exception(error);
    }

    private static string UsbDeviceId(string serial)
    {
        if (serial.Length != 35 || !serial.StartsWith("C0C", StringComparison.Ordinal) || serial.Skip(3).Any(c => !Uri.IsHexDigit(c)))
            throw new ArgumentException("Invalid virtual serial number.", nameof(serial));
        return VirtualUsbPrefix + "\\" + serial;
    }

    internal static bool NameReady(PortDevice? port, string name)
    {
        if (port?.Started != true || !string.Equals(port.Name, name, StringComparison.OrdinalIgnoreCase)) return false;
        var target = WindowsDiagnostics.GetDosDeviceTarget(name);
        if (target is null) return false;
        using var serial = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM");
        return string.Equals(serial?.GetValue(target) as string, name, StringComparison.OrdinalIgnoreCase);
    }

    internal static void HideBridgePort(string serial, string name)
    {
        var port = FindPort(serial);
        var target = WindowsDiagnostics.GetDosDeviceTarget(name);
        if (port?.Started != true || !string.Equals(port.Name, name, StringComparison.OrdinalIgnoreCase) || target is null)
            throw new IOException("Windows did not finish registering the bridge port.");

        // SerialPort.GetPortNames reads this inventory. Keep the DOS link so
        // a SerialPort given the private name can still open it.
        using var inventory = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DEVICEMAP\SERIALCOMM", writable: true)
            ?? throw new IOException("Windows did not publish the serial port inventory.");
        var value = inventory.GetValue(target) as string;
        if (value is null) return;
        if (!string.Equals(value, name, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The serial inventory changed while configuring the bridge port.");
        inventory.DeleteValue(target, throwOnMissingValue: false);
    }

    internal static void ClaimName(string name)
    {
        var number = uint.Parse(ComPortNames.Normalize(name).Substring(3), CultureInfo.InvariantCulture);
        CheckCode(ComDBOpen(out var database));
        try
        {
            CheckCode(ComDBGetCurrentPortUsage(database, IntPtr.Zero, 0, 0, out var capacity));
            if (number > capacity) CheckCode(ComDBResizeDatabase(database, (number + 1023) / 1024 * 1024));
            CheckCode(ComDBClaimPort(database, number, false, out _));
        }
        finally { ComDBClose(database); }
    }

    internal static void ReleaseName(string name)
    {
        var number = uint.Parse(ComPortNames.Normalize(name).Substring(3), CultureInfo.InvariantCulture);
        if (WindowsDiagnostics.GetDosDeviceTarget(name) is not null) return;
        if (GetPortRecordsUsingName(name).Any()) return;
        CheckCode(ComDBOpen(out var database));
        try { CheckCode(ComDBReleasePort(database, number)); }
        finally { ComDBClose(database); }
    }

    internal static IEnumerable<string> GetPortRecordsUsingName(string name)
    {
        using var devices = DeviceSet.InClass(PortsClass, false);
        foreach (var data in devices.Enumerate())
        {
            using var key = devices.OpenKey(data, false);
            if (string.Equals(key?.GetValue("PortName") as string, name, StringComparison.OrdinalIgnoreCase))
                yield return devices.InstanceId(data);
        }
    }

    private static void PutUInt32(byte[] bytes, int offset, uint value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);
    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    private static void CheckCode(int error) { if (error != 0) throw new Win32Exception(error); }
    private static bool IsStarted(DeviceInfo data) => CM_Get_DevNode_Status(out var state, out var problem, data.DevInst, 0) == 0 && problem == 0 && (state & 8) != 0;
    private static uint? Problem(DeviceInfo data) => CM_Get_DevNode_Status(out _, out var code, data.DevInst, 0) == 0 ? code : null;
    private static uint? ReadProblemStatus(IntPtr set, ref DeviceInfo data)
    {
        var key = new DevicePropertyKey { Format = new Guid("4340a6c5-93fa-4706-972c-7b648008a5a7"), Id = 12 };
        return SetupDiGetDevicePropertyW(set, ref data, ref key, out var type, out var status, sizeof(uint), out _, 0) && type == 0x18 ? status : null;
    }

    private sealed class DeviceSet : IDisposable
    {
        internal IntPtr Handle { get; }
        private DeviceSet(IntPtr handle)
        {
            if (handle == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
            Handle = handle;
        }

        internal static DeviceSet InClass(Guid id, bool present) => new(SetupDiGetClassDevsW(ref id, null, IntPtr.Zero, present ? 2u : 0));
        internal static DeviceSet Empty() => new(SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero));
        private static DeviceInfo NewInfo() => new() { Size = (uint)Marshal.SizeOf<DeviceInfo>() };

        internal IEnumerable<DeviceInfo> Enumerate()
        {
            for (uint i = 0; ; i++)
            {
                var data = NewInfo();
                if (SetupDiEnumDeviceInfo(Handle, i, ref data)) yield return data;
                else
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != 259) throw new Win32Exception(error);
                    yield break;
                }
            }
        }

        internal DeviceInfo? Open(string id)
        {
            var data = NewInfo();
            if (SetupDiOpenDeviceInfoW(Handle, id, IntPtr.Zero, 0, ref data)) return data;
            var error = Marshal.GetLastWin32Error();
            if (unchecked((uint)error) == NoSuchDevice) return null;
            throw new Win32Exception(error);
        }

        internal string InstanceId(DeviceInfo data)
        {
            var value = new StringBuilder(512);
            Check(SetupDiGetDeviceInstanceIdW(Handle, ref data, value, value.Capacity, out _));
            return value.ToString();
        }

        internal RegistryKey? OpenKey(DeviceInfo data, bool write)
        {
            var handle = SetupDiOpenDevRegKey(Handle, ref data, 1, 0, 1, write ? 0x2001fu : 0x20019u);
            if (handle == new IntPtr(-1)) return null;
            var safe = new SafeRegistryHandle(handle, true);
            try { return RegistryKey.FromHandle(safe); }
            catch { safe.Dispose(); throw; }
        }

        internal DeviceInfo RegisterController()
        {
            var data = NewInfo();
            var guid = UsbClass;
            Check(SetupDiCreateDeviceInfoW(Handle, "Com0ComSharpUsb", ref guid, "Com0ComSharp Virtual Serial Controller", IntPtr.Zero, 1, ref data));
            SetString(ref data, 1, ControllerHardwareId + "\0"); // SPDRP_HARDWAREID is a MULTI_SZ.
            Check(SetupDiCallClassInstaller(DifRegisterDevice, Handle, ref data));
            return data;
        }

        internal DeviceInfo CreatePlaceholder(string instanceId)
        {
            var data = NewInfo();
            var guid = Guid.Empty; // Windows determines the device class during enumeration.
            Check(SetupDiCreateDeviceInfoW(Handle, instanceId, ref guid, "Com0ComSharp Virtual USB Device", IntPtr.Zero, 0, ref data));
            return data;
        }

        internal void SetString(ref DeviceInfo data, uint property, string value)
        {
            var bytes = Encoding.Unicode.GetBytes(value + "\0");
            Check(SetupDiSetDeviceRegistryPropertyW(Handle, ref data, property, bytes, (uint)bytes.Length));
        }

        internal bool Install(ref DeviceInfo data, string inf)
        {
            if (inf.Length >= 260) throw new IOException("The driver INF path must be shorter than 260 characters.");
            var parameters = ReadInstallParams(ref data);
            parameters.Flags |= 0x10000 | 0x800000; // DI_ENUMSINGLEINF | DI_QUIETINSTALL
            parameters.FlagsEx |= 0x800; // DI_FLAGSEX_ALLOWEXCLUDEDDRVS
            parameters.DriverPath = inf;
            Check(SetupDiSetDeviceInstallParamsW(Handle, ref data, ref parameters));
            Check(SetupDiBuildDriverInfoList(Handle, ref data, 2));
            var driver = new FastWindowsDevices.DriverInfo { Size = (uint)Marshal.SizeOf<FastWindowsDevices.DriverInfo>(), Description = "", Manufacturer = "", Provider = "" };
            Check(SetupDiEnumDriverInfoW(Handle, ref data, 2, 0, ref driver));
            Check(DiInstallDevice(IntPtr.Zero, Handle, ref data, ref driver, 2, out var reboot));
            return reboot;
        }

        internal bool Restart(ref DeviceInfo data)
        {
            var change = new PropertyChange { Size = 8, Function = DifPropertyChange, StateChange = 3, Scope = 1 };
            Check(SetupDiSetClassInstallParamsW(Handle, ref data, ref change, (uint)Marshal.SizeOf<PropertyChange>()));
            Check(SetupDiCallClassInstaller(DifPropertyChange, Handle, ref data));
            return FastWindowsDevices.RequiresReboot(ReadInstallParams(ref data).Flags);
        }

        private FastWindowsDevices.InstallParameters ReadInstallParams(ref DeviceInfo data)
        {
            var parameters = new FastWindowsDevices.InstallParameters { Size = (uint)Marshal.SizeOf<FastWindowsDevices.InstallParameters>(), DriverPath = "" };
            Check(SetupDiGetDeviceInstallParamsW(Handle, ref data, ref parameters));
            return parameters;
        }

        public void Dispose() => SetupDiDestroyDeviceInfoList(Handle);
    }

    [StructLayout(LayoutKind.Sequential)] private struct DeviceInfo { public uint Size; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct PropertyChange { public uint Size, Function, StateChange, Scope, Profile; }
    [StructLayout(LayoutKind.Sequential)] private struct DevicePropertyKey { public Guid Format; public uint Id; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupCopyOEMInfW(string source, string? media, uint mediaType, uint style, StringBuilder destination, uint size, out uint required, IntPtr component);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupUninstallOEMInfW(string inf, uint flags, IntPtr reserved);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern IntPtr SetupDiGetClassDevsW(ref Guid guid, string? enumerator, IntPtr window, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classId, IntPtr window);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string id, IntPtr window, uint flags, ref DeviceInfo data);
    [DllImport("setupapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref DeviceInfo data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref DeviceInfo data, StringBuilder id, int size, out int required);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid guid, string description, IntPtr window, uint flags, ref DeviceInfo data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref DeviceInfo data, uint property, byte[] value, uint size);
    [DllImport("setupapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref DeviceInfo data);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern IntPtr SetupDiOpenDevRegKey(IntPtr set, ref DeviceInfo data, uint scope, uint profile, uint type, uint access);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref DeviceInfo data, ref DevicePropertyKey key, out uint type, out uint status, uint size, out uint required, uint flags);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiSetDevicePropertyW(IntPtr set, ref DeviceInfo data, ref DevicePropertyKey key, uint type, ref byte value, uint size, uint flags);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiGetDeviceInstallParamsW(IntPtr set, ref DeviceInfo data, ref FastWindowsDevices.InstallParameters parameters);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiSetDeviceInstallParamsW(IntPtr set, ref DeviceInfo data, ref FastWindowsDevices.InstallParameters parameters);
    [DllImport("setupapi.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiBuildDriverInfoList(IntPtr set, ref DeviceInfo data, uint type);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiEnumDriverInfoW(IntPtr set, ref DeviceInfo data, uint type, uint index, ref FastWindowsDevices.DriverInfo driver);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiSetClassInstallParamsW(IntPtr set, ref DeviceInfo data, ref PropertyChange change, uint size);
    [DllImport("setupapi.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint CM_Get_Device_Interface_List_SizeW(out uint size, ref Guid interfaceId, string deviceId, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint CM_Get_Device_Interface_ListW(ref Guid interfaceId, string deviceId, [Out] char[] buffer, uint size, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint CM_Get_Device_IDW(uint devInst, StringBuilder buffer, uint size, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, uint inputSize, [Out] byte[]? output, uint outputSize, out uint bytes, IntPtr overlapped);
    [DllImport("newdev.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DiUninstallDevice(IntPtr window, IntPtr set, ref DeviceInfo data, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool reboot);
    [DllImport("newdev.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DiInstallDevice(IntPtr window, IntPtr set, ref DeviceInfo data, ref FastWindowsDevices.DriverInfo driver, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool reboot);
    [DllImport("msports.dll")] private static extern int ComDBOpen(out IntPtr database);
    [DllImport("msports.dll")] private static extern int ComDBClose(IntPtr database);
    [DllImport("msports.dll")] private static extern int ComDBClaimPort(IntPtr database, uint number, [MarshalAs(UnmanagedType.Bool)] bool force, [MarshalAs(UnmanagedType.Bool)] out bool forced);
    [DllImport("msports.dll")] private static extern int ComDBReleasePort(IntPtr database, uint number);
    [DllImport("msports.dll")] private static extern int ComDBGetCurrentPortUsage(IntPtr database, IntPtr buffer, uint size, uint reportType, out uint capacity);
    [DllImport("msports.dll")] private static extern int ComDBResizeDatabase(IntPtr database, uint capacity);
}
