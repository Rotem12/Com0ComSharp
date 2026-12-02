using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Com0ComSharp;

public sealed record PackageInspection(SignatureReport Driver, SignatureReport Catalog, IReadOnlyDictionary<string, int> CatalogMembers)
{
    public bool IntegrityVerified => Catalog.AuthenticodeTrusted && CatalogMembers.Values.All(x => x == 0);
    public bool MicrosoftHardwareSigned => IntegrityVerified && Catalog.MicrosoftHardwarePublisher;
    public string Acceptance => "Actual Windows Code Integrity acceptance must be checked after device creation; signature checks do not prove Windows 11 compatibility.";
}

/// <summary>A complete extracted driver package or an existing com0com installation.</summary>
public sealed class DriverPackage
{
    internal static readonly string[] RequiredFiles = ["setupc.exe", "setup.dll", "com0com.sys", "com0com.cat", "com0com.inf", "cncport.inf", "comport.inf"];
    internal static readonly string[] UsbFiles = [UsbWindowsDevices.Inf, "usbip2_ude.sys", "usbip2_ude.cat"];
    // USB/IP Win2 0.9.8.1. Keep the tested controller ABI and exact signed INF together.
    private static readonly string[] UsbHashes =
    [
        "1AE9E8DC497929DE1A6BE1291AE1DCA6A19E7FD6C0351E8C266F65DD91F15073",
        "ABD4FC43DCE40E027E4ACC884CBFE92433E026206F6565C5EE5284A39441169A",
        "84DD6CC5985857ADF1514A9EE202210FF3EE1384C9BE40FD49D6810E23E25F3A"
    ];
    public string DirectoryPath { get; }
    public string SetupExecutable => Path.Combine(DirectoryPath, "setupc.exe");
    internal bool IsUsb { get; }
    internal IReadOnlyList<string> Files => IsUsb ? UsbFiles : RequiredFiles;
    private DriverPackage(string directory, bool isUsb = false) { DirectoryPath = directory; IsUsb = isUsb; }

    public static DriverPackage Open(string directory)
    {
        directory = Path.GetFullPath(directory);
        if (File.Exists(Path.Combine(directory, UsbWindowsDevices.Inf))) return OpenUsb(directory);
        foreach (var file in RequiredFiles)
            if (!File.Exists(Path.Combine(directory, file))) throw new FileNotFoundException("Incomplete com0com package: " + file, Path.Combine(directory, file));
        var expected = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => (ushort)0x8664, Architecture.X86 => (ushort)0x014c,
            _ => throw new PlatformNotSupportedException("The upstream package contains x86/x64 drivers; ARM64 is unsupported.")
        };
        foreach (var file in new[] { "com0com.sys", "setupc.exe", "setup.dll" })
            if (ReadMachine(Path.Combine(directory, file)) != expected) throw new PlatformNotSupportedException(file + " does not match the Windows architecture. Do not mix x86 and x64 files.");
        return new(directory);
    }

    internal static DriverPackage OpenUsb(string directory)
    {
        if (RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("The bundled virtual USB driver requires Windows x64.");
        var package = new DriverPackage(Path.GetFullPath(directory), true);
        package.VerifyUsbFiles();
        return package;
    }

    internal void VerifyUsbFiles()
    {
        for (var i = 0; i < UsbFiles.Length; i++)
        {
            var path = Path.Combine(DirectoryPath, UsbFiles[i]);
            if (!File.Exists(path)) throw new FileNotFoundException("Missing signed USB driver file " + UsbFiles[i], path);
            if (!string.Equals(ManagementBrokerInstaller.HashFile(path), UsbHashes[i], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The signed USB driver file differs from the supported package: " + UsbFiles[i]);
        }
    }

    public PackageInspection Inspect()
    {
        var catalog = Path.Combine(DirectoryPath, IsUsb ? "usbip2_ude.cat" : "com0com.cat");
        var members = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var sys = IsUsb ? "usbip2_ude.sys" : "com0com.sys";
        foreach (var member in IsUsb ? new[] { sys, UsbWindowsDevices.Inf } : new[] { sys, "com0com.inf", "cncport.inf", "comport.inf" })
            members[member] = SignatureInspector.VerifyCatalogMember(catalog, Path.Combine(DirectoryPath, member));
        return new(SignatureInspector.Inspect(Path.Combine(DirectoryPath, sys)), SignatureInspector.Inspect(catalog), members);
    }

    internal IReadOnlyDictionary<string, string> Fingerprint() => Files.ToDictionary(file => file, file =>
    {
        using var stream = File.OpenRead(Path.Combine(DirectoryPath, file));
        using var hash = SHA256.Create();
        return RuntimeCompatibility.ToHexString(hash.ComputeHash(stream));
    }, StringComparer.OrdinalIgnoreCase);

    internal static ushort ReadMachine(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 64 || reader.ReadUInt16() != 0x5a4d) throw new InvalidDataException("Invalid PE file: " + path);
        stream.Position = 60;
        var offset = reader.ReadInt32();
        if (offset < 64 || offset > stream.Length - 6) throw new InvalidDataException("Invalid PE header: " + path);
        stream.Position = offset;
        if (reader.ReadUInt32() != 0x00004550) throw new InvalidDataException("Invalid PE signature: " + path);
        return reader.ReadUInt16();
    }
}
