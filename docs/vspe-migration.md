# VSPE-style usage

The bridge creates the connector and opens its own `SerialPort`. The other application opens `COM21` directly. Both can read and write at the same time.

```csharp
var api = new Com0ComApi();
int id = api.CreateDevice("COM21", true);
using (var bridge = new SerialPort(api.GetBridgePortName("COM21"), 9600))
{
    bridge.DataReceived += OnDataReceived;
    bridge.Open();
    // Run the bridge until it is ready to shut down.
}
api.DestroyDevice(id);
```

`CreateDevice("COM21", false)`, `CreateDevice("21", false)`, and `CreateDevice(21, false)` disable baud emulation. VSPE-style initialization also works with `CreateDevice("Connector", "21;0")`. Use `CreatePair("COM21", "COM22")` when you want two public names.

Use `GetDevices()`, `GetDeviceInfo(id)`, or `GetDeviceIndexByComPortIndex(21)` to find existing devices. Use the `Async` methods in UI event handlers. `Com0ComException.Result` reports operation failures and whether a restart is needed.
