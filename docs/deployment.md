# Setup

Extract the matching `Com0ComSharp.Helpers.win-x64.zip` into your application directory. Keep the `UsbDriver` folder beside `Com0ComSharp.Tool.exe` and `Com0ComSharp.Broker.exe`. The x64 helpers also support x86 .NET Framework apps on Windows x64.

Create ports directly to install on first use. Call `InstallDriver()` to check whether Windows needs a restart before creating a port.

```csharp
var api = new Com0ComApi();
var result = api.InstallDriver();
if (result.RebootRequired)
{
    // Ask the user to restart Windows and then retry.
    return;
}
int id = api.CreateDevice("COM21", false);
var bridgePort = new SerialPort(api.GetBridgePortName("COM21"), 9600);
bridgePort.Open();
```

On a standard account, Windows asks for administrator credentials during setup. Organizations can run setup once as part of managed deployment. The broker starts automatically and restores saved devices after a restart.

`DestroyDevice(id)` removes a device. `Stop()` removes all devices. `UninstallDriver()` removes the service and driver with administrator approval.

Virtual port connection and removal sounds are muted by default. Use `new Com0ComApi(suppressDeviceSounds: false)` to enable them for ports you create.
