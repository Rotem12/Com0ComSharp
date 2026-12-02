# VSPE-style usage

```csharp
var api = new Com0ComApi();
int connector = api.CreateDevice("Connector", "21;0");
int pair = api.CreateDevice("Pair", "22;23;1");
api.SetBaudRateEmulation(pair, false);
api.DestroyDevice(connector);
api.Stop();
```

`CreateDevice("COM21", false)`, `CreateDevice("21", false)`, and `CreateDevice(21, false)` are equivalent. Open the port with `SerialPort` and set the desired baud rate there. Use `CreatePair` when two applications need to exchange data.

Use `GetDevices()`, `GetDeviceInfo(id)`, or `GetDeviceIndexByComPortIndex(21)` to find existing devices. Use the `Async` methods in UI event handlers. `Com0ComException.Result` reports operation failures and whether a restart is needed.
