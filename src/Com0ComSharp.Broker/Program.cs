using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Com0ComSharp;
using Com0ComSharp.VirtualUsb;

if (args.Length == 2 && args[0] is "--service" or "--usb-service")
{
    BrokerService.Run(Path.GetFullPath(args[1]), args[0] == "--usb-service");
    return;
}
Console.Error.WriteLine("This executable is installed and run by Windows Service Control Manager.");
return;

internal static class BrokerService
{
    private static readonly CancellationTokenSource Stop = new();
    private static string packagePath = "";
    private static string serviceName = "";
    private static bool usb;
    private static ServiceMainCallback? serviceMain;
    private static HandlerCallback? handler;
    private static IntPtr statusHandle;

    internal static void Run(string directory, bool useUsb)
    {
        packagePath = directory;
        usb = useUsb;
        serviceName = ManagementBrokerLocation.ServiceName(usb);
        serviceMain = OnServiceMain;
        var table = new[] { new ServiceTableEntry { Name = serviceName, Main = serviceMain }, new ServiceTableEntry() };
        if (!StartServiceCtrlDispatcher(table)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static void OnServiceMain(uint argc, IntPtr argv)
    {
        handler = OnControl;
        statusHandle = RegisterServiceCtrlHandlerEx(serviceName, handler, IntPtr.Zero);
        if (statusHandle == IntPtr.Zero) return;
        SetStatus(2, 0, 30000);
        try
        {
            var package = DriverPackage.Open(packagePath);
            if (package.IsUsb != usb) throw new InvalidDataException("The broker service has the wrong driver package.");
            ServeAsync(package, Stop.Token).GetAwaiter().GetResult();
            SetStatus(1, 0, 0);
        }
        catch
        {
            SetStatus(1, 1, 0);
        }
    }

    private static uint OnControl(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        if (control is 1 or 5) { SetStatus(3, 0, 30000); Stop.Cancel(); }
        return 0;
    }

    private static void SetStatus(uint state, uint error, uint waitHint)
    {
        if (statusHandle == IntPtr.Zero) return;
        var status = new ServiceStatus { ServiceType = 0x10, CurrentState = state, ControlsAccepted = state == 4 ? 5u : 0u, Win32ExitCode = error, WaitHint = waitHint };
        SetServiceStatus(statusHandle, ref status);
    }

    private static async Task ServeAsync(DriverPackage package, CancellationToken stop)
    {
        await using var usbPorts = package.IsUsb ? new UsbPortManager() : null;
        var hashes = package.Fingerprint();
        var staged = usbPorts is null || StagedDriverPackage.IsInstalled(package);
        var restore = usbPorts is null ? Task.CompletedTask : Task.Run(() => usbPorts.RestoreAsync(stop));
        while (!stop.IsCancellationRequested)
        {
            using var pipe = CreatePipe();
            SetStatus(4, 0, 0); // Running means the pipe is listening, not just that the process exists.
            try
            {
                await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                using var requestDeadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                requestDeadline.CancelAfter(TimeSpan.FromSeconds(10));
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, true);
                var line = await RuntimeCompatibility.ReadBoundedLineAsync(reader, 65536, requestDeadline.Token).ConfigureAwait(false);
                await restore.ConfigureAwait(false);
                var result = line is null
                    ? new CommandResult(Com0ComOperation.RemovePair, -1, "Empty request.", FailureKind.HelperFailed)
                    : await ManagementBrokerProtocol.ProcessAsync(package, line,
                        (command, request, token) => usbPorts is not null ? usbPorts.ExecuteAsync(command, request.SuppressDeviceSounds, token)
                            : new Com0ComClient(package, new ClientOptions(elevation: ElevationMode.RequireAdministrator,
                                allowLegacyDriver: request.AllowLegacy)).ExecuteAsync(command, token),
                        usbPorts is null ? FastWindowsDevices.GetPairsForStop : usbPorts.GetPairsForStop,
                        () => usbPorts is null ? StagedDriverPackage.IsInstalled(package) : staged,
                        stop, usbPorts is null ? null : UsbWindowsDevices.CheckController, usbPorts is null ? null : hashes).ConfigureAwait(false);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                await writer.WriteLineAsync(JsonSerializer.Serialize(result)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                if (pipe.IsConnected)
                {
                    try
                    {
                        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                        await writer.WriteLineAsync(JsonSerializer.Serialize(new CommandResult(Com0ComOperation.Help, -1, e.Message, FailureKind.HelperFailed))).ConfigureAwait(false);
                    }
                    catch (IOException) { } // A disconnected caller must not terminate the service.
                }
            }
        }
        try { await restore.ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(usb ? ManagementBrokerClient.UsbPipeName : ManagementBrokerClient.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 65536, 65536, security);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct ServiceTableEntry { public string? Name; public ServiceMainCallback? Main; }
    [StructLayout(LayoutKind.Sequential)] private struct ServiceStatus { public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate void ServiceMainCallback(uint argc, IntPtr argv);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate uint HandlerCallback(uint control, uint eventType, IntPtr eventData, IntPtr context);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool StartServiceCtrlDispatcher([In] ServiceTableEntry[] table);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr RegisterServiceCtrlHandlerEx(string name, HandlerCallback callback, IntPtr context);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetServiceStatus(IntPtr handle, ref ServiceStatus status);
}
