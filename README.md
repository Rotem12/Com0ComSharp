# Com0ComSharp

Virtual COM ports for C# on Windows x64. Supports .NET Framework 4.6.2–4.8.1 and .NET 8–10.

Install the NuGet package and extract `Com0ComSharp.Helpers.win-x64.zip` beside your app. The bundle includes the Microsoft-signed driver. [Download](https://github.com/Rotem12/Com0ComSharp/releases/latest)

```csharp
using Com0ComSharp;
using System.IO.Ports;

var api = new Com0ComApi();
int id = api.CreateDevice("COM21", true);
var bridgePort = new SerialPort(api.GetBridgePortName("COM21"), 9600);
bridgePort.Open();
```

The other app opens `COM21` with `SerialPort`. The bridge can use its existing `DataReceived` handler on `bridgePort`. Bridge names are outside the public `COM1`–`COM4096` range.

First use installs the driver and auto-start service with one Windows administrator prompt. Create, destroy, and `Stop()` calls run as a standard user after setup. `InstallDriver()` lets you run setup explicitly.

Use `false` to disable baud emulation, `DestroyDevice(id)` to remove one device, or `Stop()` to remove all devices. [Setup](docs/deployment.md) · [VSPE usage](docs/vspe-migration.md) · [.NET Framework](docs/framework-compatibility.md)
