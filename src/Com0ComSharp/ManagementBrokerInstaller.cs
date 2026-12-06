using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Com0ComSharp;

internal static class ManagementBrokerInstaller
{
    private const uint ScManagerAllAccess = 0xF003F;
    private const uint ServiceAllAccess = 0xF01FF;
    private const uint ServiceWin32OwnProcess = 0x10;
    private const uint ServiceAutoStart = 2;
    private const uint ServiceErrorNormal = 1;

    internal static bool IsAdministrator() => WindowsDiagnostics.IsAdministrator();

    internal static CommandResult ExecuteUsbSetup(DriverPackage package, Com0ComOperation operation, string? brokerPath,
        string? brokerHash, IReadOnlyDictionary<string, string> packageHashes)
    {
        if (!package.IsUsb || !IsAdministrator() || !Environment.Is64BitProcess)
            throw new InvalidOperationException("Virtual serial setup requires the 64-bit administrator helper.");
        package.VerifyUsbFiles();
        // Two apps can both discover an absent service before either UAC
        // dialog completes. Only one setup process may change it at a time.
        using var setup = new Mutex(false, @"Global\Com0ComSharp.UsbSetup");
        try
        {
            if (!setup.WaitOne(TimeSpan.FromSeconds(60))) throw new TimeoutException("Another virtual serial setup is still running.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            return ExecuteUsbSetupLocked(package, operation, brokerPath, brokerHash, packageHashes);
        }
        finally { setup.ReleaseMutex(); }
    }

    private static CommandResult ExecuteUsbSetupLocked(DriverPackage package, Com0ComOperation operation, string? brokerPath,
        string? brokerHash, IReadOnlyDictionary<string, string> packageHashes)
    {
        if (operation == Com0ComOperation.InstallDriver)
        {
            var options = new ClientOptions(timeout: TimeSpan.FromSeconds(5));
            var ready = new ManagementBrokerClient(package, options).ProbeAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (ready.Success) return ready;
        }
        return operation switch
        {
            Com0ComOperation.InstallDriver when brokerPath is not null && brokerHash is not null => Install(package, brokerPath, brokerHash, packageHashes),
            Com0ComOperation.InstallDriver => throw new FileNotFoundException("Deploy the matching Com0ComSharp.Broker.exe for first-time setup.", brokerPath),
            Com0ComOperation.UninstallDriver => UninstallUsb(package),
            _ => throw new InvalidDataException("The signed driver helper accepts only installation and removal.")
        };
    }

    internal static CommandResult Install(DriverPackage package, string brokerSource, string expectedBrokerHash, IReadOnlyDictionary<string, string>? expectedPackageHashes = null)
    {
        WindowsDiagnostics.EnsureWindows();
        if (!IsAdministrator()) throw new UnauthorizedAccessException("Administrator approval is required to install the management service.");
        VerifyBrokerForInstall(brokerSource, expectedBrokerHash);
        expectedPackageHashes ??= package.Fingerprint();
        if (!SameFingerprint(expectedPackageHashes, package.Fingerprint()))
            throw new InvalidDataException("The native package changed during setup.");
        var usb = package.IsUsb;
        var serviceName = ManagementBrokerLocation.ServiceName(usb);
        var root = ManagementBrokerLocation.Root(usb);
        var driverDirectory = ManagementBrokerLocation.DriverDirectory(usb);
        StopAndDeleteService(serviceName);

        Directory.CreateDirectory(driverDirectory);
        foreach (var name in package.Files)
            CopyForInstall(Path.Combine(package.DirectoryPath, name), Path.Combine(driverDirectory, name));
        var serviceExecutable = Path.Combine(root, "Com0ComSharp.Broker.exe");
        CopyForInstall(brokerSource, serviceExecutable);
        VerifyFileHash(serviceExecutable, expectedBrokerHash);

        var protectedPackage = DriverPackage.Open(driverDirectory);
        if (!SameFingerprint(expectedPackageHashes, protectedPackage.Fingerprint()))
            throw new InvalidDataException("The protected driver package differs from the package used during setup.");

        var result = new CommandResult(Com0ComOperation.InstallDriver, 0, "The management service was installed.", FailureKind.None);
        if (usb)
        {
            Com0ComClient.ValidatePackagePolicy(protectedPackage, new[] { Com0ComCommand.InstallDriver() }, false);
            result = UsbWindowsDevices.Install(protectedPackage, inf => File.WriteAllText(Path.Combine(root, "PublishedInf.txt"), inf));
            if (!result.Success) return result;
        }

        var serviceMode = usb ? "--usb-service" : "--service";
        var commandLine = $"\"{serviceExecutable}\" {serviceMode} \"{driverDirectory}\"";
        var manager = OpenSCManager(null, null, ScManagerAllAccess);
        if (manager == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open Windows Service Control Manager.");
        try
        {
            var service = CreateService(manager, serviceName, usb ? "Com0ComSharp Virtual Serial Broker" : "Com0ComSharp Pair Management Broker", ServiceAllAccess,
                ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal, commandLine, null, IntPtr.Zero,
                null, "LocalSystem", null);
            if (service == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not register the Com0ComSharp management service.");
            try
            {
                if (!StartService(service, 0, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not start the Com0ComSharp management service.");
                WaitForState(service, 4);
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
        return result;
    }

    internal static void VerifyBrokerForInstall(string path, string expectedHash)
    {
        if (!Path.GetFileName(path).Equals("Com0ComSharp.Broker.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The service executable must be named Com0ComSharp.Broker.exe.");
        VerifyFileHash(path, expectedHash);
    }

    internal static void StopForDriverRemoval(bool usb = false)
    {
        using var service = OpenInstalledService(ManagementBrokerLocation.ServiceName(usb));
        if (service is null) return;
        StopService(service.Handle);
    }

    internal static void RestoreAfterFailedDriverRemoval(bool usb = false)
    {
        using var service = OpenInstalledService(ManagementBrokerLocation.ServiceName(usb));
        if (service is null) return;
        if (!StartService(service.Handle, 0, IntPtr.Zero) && Marshal.GetLastWin32Error() != 1056)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not restart the management service after driver removal failed.");
        WaitForState(service.Handle, 4);
    }

    internal static void Uninstall()
    {
        WindowsDiagnostics.EnsureWindows();
        if (!IsAdministrator()) throw new UnauthorizedAccessException("Administrator approval is required to remove the management service.");
        StopAndDeleteService(ManagementBrokerLocation.ServiceName(false));
        var root = ManagementBrokerLocation.InstallRoot;
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    internal static CommandResult UninstallUsb(DriverPackage package)
    {
        if (!IsAdministrator()) throw new UnauthorizedAccessException("Administrator approval is required to remove the virtual serial driver.");
        const Com0ComOperation operation = Com0ComOperation.UninstallDriver;
        var root = ManagementBrokerLocation.Root(true);
        var serviceName = ManagementBrokerLocation.ServiceName(true);
        StopForDriverRemoval(usb: true);
        var serviceDeleted = false;
        try
        {
            var records = UsbPortStore.Load();
            foreach (var record in records.ToArray())
            {
                record.Active = false;
                UsbPortStore.Save(records);
                if (UsbPortStore.RemovePortRecords(record.Endpoints)) return RestartRequired();
                records.Remove(record);
                UsbPortStore.Save(records);
            }
            if (UsbWindowsDevices.RemoveController()) return RestartRequired();
            var receipt = Path.Combine(root, "PublishedInf.txt");
            var removedDriver = !File.Exists(receipt) || UsbWindowsDevices.RemoveStagedInf(package, File.ReadAllText(receipt).Trim());
            StopAndDeleteService(serviceName);
            serviceDeleted = true;
            if (Directory.Exists(root)) Directory.Delete(root, true);
            return new(operation, 0, removedDriver ? "The virtual serial driver and management service were removed."
                : "The virtual serial controller and management service were removed. A shared driver remains in use.", FailureKind.None);
        }
        finally
        {
            if (!serviceDeleted) RestoreAfterFailedDriverRemoval(usb: true);
        }

        static CommandResult RestartRequired() => new(operation, 3010, "Restart Windows and run UninstallDriver again to finish removal.", FailureKind.None, true);
    }

    internal static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return RuntimeCompatibility.ToHexString(sha.ComputeHash(stream));
    }

    internal static void CopyForInstall(string source, string destination)
    {
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase)) return;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try { File.Copy(source, destination, true); return; }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33 && DateTime.UtcNow < deadline)
            { Thread.Sleep(100); } // A stopped service can take a moment to release its executable.
        }
    }

    private static void VerifyFileHash(string path, string expected)
    {
        if (!File.Exists(path) || !string.Equals(HashFile(path), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The broker executable changed before elevation completed.");
    }

    private static bool SameFingerprint(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right)
        => left.Count == right.Count && left.All(x => right.TryGetValue(x.Key, out var hash) && string.Equals(hash, x.Value, StringComparison.OrdinalIgnoreCase));

    private static void StopAndDeleteService(string serviceName)
    {
        var manager = OpenSCManager(null, null, ScManagerAllAccess);
        if (manager == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var service = OpenService(manager, serviceName, ServiceAllAccess);
            if (service == IntPtr.Zero)
            {
                if (Marshal.GetLastWin32Error() == 1060) return;
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open the existing management service.");
            }
            try
            {
                StopService(service);
                if (!DeleteService(service) && Marshal.GetLastWin32Error() != 1072)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not remove the existing management service registration.");
            }
            finally { CloseServiceHandle(service); }
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                var remaining = OpenService(manager, serviceName, ServiceAllAccess);
                if (remaining == IntPtr.Zero && Marshal.GetLastWin32Error() == 1060) return;
                if (remaining != IntPtr.Zero) CloseServiceHandle(remaining);
                Thread.Sleep(250);
            }
            throw new TimeoutException("The old management service is still being removed.");
        }
        finally { CloseServiceHandle(manager); }
    }

    private static void StopService(IntPtr service)
    {
        if (!ControlService(service, 1, out var status))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 1062 && error != 1061) throw new Win32Exception(error, "Could not stop the management service.");
            if (error == 1062) return;
        }
        WaitForState(service, 1);
    }

    private static void WaitForState(IntPtr service, uint desired)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (!QueryServiceStatus(service, out var status)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (status.CurrentState == desired) return;
            if (desired == 4 && status.CurrentState == 1)
                throw new Win32Exception((int)status.Win32ExitCode, "The Com0ComSharp management service stopped during startup.");
            Thread.Sleep(200);
        }
        throw new TimeoutException("The management service did not reach the requested state.");
    }

    private sealed class ServiceHandle(IntPtr handle) : IDisposable
    {
        internal IntPtr Handle { get; } = handle;
        public void Dispose() { if (Handle != IntPtr.Zero) CloseServiceHandle(Handle); }
    }

    private static ServiceHandle? OpenInstalledService(string serviceName)
    {
        var manager = OpenSCManager(null, null, ScManagerAllAccess);
        if (manager == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var service = OpenService(manager, serviceName, ServiceAllAccess);
            if (service == IntPtr.Zero)
            {
                if (Marshal.GetLastWin32Error() == 1060) return null;
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            return new(service);
        }
        finally { CloseServiceHandle(manager); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct ServiceStatus { public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint; }
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateService(IntPtr manager, string name, string displayName, uint desiredAccess, uint serviceType, uint startType, uint errorControl, string binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string account, string? password);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool StartService(IntPtr service, uint argCount, IntPtr args);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteService(IntPtr service);
    [DllImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseServiceHandle(IntPtr handle);
}
