using System.Buffers.Binary;
using System.Text;

namespace Com0ComSharp.VirtualUsb;

// CDC ACM descriptors and control replies adapted from SerialLoom (MIT).
// The identity is for a software-only device on our local virtual bus.
internal sealed class CdcSerial(string serial, bool superSpeed)
{
    internal const ushort VendorId = 0xffff;
    internal const ushort ProductId = 0xc05c;
    internal const ushort Revision = 0x0100;
    internal const int BulkOut = 1, BulkIn = 2, Notification = 3;

    private static readonly byte[] Device =
    [
        18, 1, 0, 2, 0xef, 2, 1, 64,
        unchecked((byte)VendorId), (byte)(VendorId >> 8), unchecked((byte)ProductId), (byte)(ProductId >> 8),
        unchecked((byte)Revision), (byte)(Revision >> 8), 1, 2, 3, 1
    ];
    private static readonly byte[] SuperSpeedDevice =
    [
        18, 1, 0, 3, 0xef, 2, 1, 9,
        unchecked((byte)VendorId), (byte)(VendorId >> 8), unchecked((byte)ProductId), (byte)(ProductId >> 8),
        unchecked((byte)Revision), (byte)(Revision >> 8), 1, 2, 3, 1
    ];

    private static readonly byte[] CommunicationInterface =
    [
        8, 11, 0, 2, 2, 2, 1, 0,             // CDC interface association
        9, 4, 0, 0, 1, 2, 2, 1, 0,          // Communication interface
        5, 0x24, 0, 0x10, 1,                // CDC 1.10
        5, 0x24, 1, 0, 1,                   // Call management
        4, 0x24, 2, 2,                      // Line coding and control line state
        5, 0x24, 6, 0, 1,                   // CDC union
    ];

    private static readonly byte[] Configuration =
    [
        9, 2, 75, 0, 2, 1, 0, 0x80, 50,
        .. CommunicationInterface,
        7, 5, 0x83, 3, 16, 0, 16,            // Notifications
        9, 4, 1, 0, 2, 0x0a, 0, 0, 0,       // Data interface
        7, 5, 0x01, 2, 64, 0, 0,
        7, 5, 0x82, 2, 64, 0, 0
    ];

    private static readonly byte[] SuperSpeedConfiguration =
    [
        9, 2, 93, 0, 2, 1, 0, 0x80, 13,
        .. CommunicationInterface,
        7, 5, 0x83, 3, 16, 0, 8,             // Notifications every 16 ms.
        6, 0x30, 0, 0, 16, 0,               // SuperSpeed endpoint companions.
        9, 4, 1, 0, 2, 0x0a, 0, 0, 0,
        7, 5, 0x01, 2, 0, 4, 0,              // 1024-byte bulk packets.
        6, 0x30, 0, 0, 0, 0,
        7, 5, 0x82, 2, 0, 4, 0,
        6, 0x30, 0, 0, 0, 0
    ];

    private static readonly byte[] SuperSpeedBos =
    [
        5, 0x0f, 22, 0, 2,
        7, 0x10, 2, 2, 0, 0, 0,              // USB 2 extension with LPM.
        10, 0x10, 3, 0, 0x0e, 0, 1, 10, 0xff, 7 // SuperSpeed device capability.
    ];

    private byte[] coding = [0x80, 0x25, 0, 0, 0, 0, 8]; // 9600 8N1
    private bool configured;
    internal bool Dtr { get; private set; }

    internal double SecondsPerByte
    {
        get
        {
            var rate = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(coding));
            var stopBits = coding[4] switch { 1 => 1.5, 2 => 2, _ => 1 };
            var parityBits = coding[5] == 0 ? 0 : 1;
            return (1 + Math.Clamp((int)coding[6], 5, 16) + parityBits + stopBits) / rate;
        }
    }

    // Null means a USB STALL. An empty array acknowledges a request with no IN data.
    internal byte[]? Control(byte[] setup, byte[] payload)
    {
        var type = setup[0];
        var value = BinaryPrimitives.ReadUInt16LittleEndian(setup.AsSpan(2));
        var length = BinaryPrimitives.ReadUInt16LittleEndian(setup.AsSpan(6));
        byte[]? reply;
        switch (type, setup[1])
        {
            case (0x80, 6):
                reply = (value >> 8, value & 0xff) switch
                {
                    (1, 0) => superSpeed ? SuperSpeedDevice : Device,
                    (2, 0) => superSpeed ? SuperSpeedConfiguration : Configuration,
                    (0x0f, 0) when superSpeed => SuperSpeedBos,
                    (3, 0) => [4, 3, 9, 4], // English (US)
                    (3, 1) => TextDescriptor("Com0ComSharp"),
                    (3, 2) => TextDescriptor("Com0ComSharp Virtual Serial Port"),
                    (3, 3) => TextDescriptor(serial),
                    _ => null
                };
                break;
            case (>= 0x80 and <= 0x82, 0): reply = [0, 0]; break;
            case (0x80, 8): reply = [configured ? (byte)1 : (byte)0]; break;
            case (0, 9): configured = value == 1; reply = []; break;
            case (0, 5):
            case (<= 2, 1 or 3):
            case (1, 11): reply = []; break;
            case (0, 0x30) when superSpeed && payload.Length == 6:
            case (0, 0x31) when superSpeed && length == 0: reply = []; break;
            case (0x81, 10): reply = [0]; break;
            case (0x21, 0x20) when length == 7 && payload.Length == 7: coding = payload; reply = []; break;
            case (0xa1, 0x21): reply = coding; break;
            case (0x21, 0x22): Dtr = (value & 1) != 0; reply = []; break;
            case (0x21, 0x23): reply = []; break;
            default: return null;
        }
        return reply is not null && reply.Length > length ? reply.AsSpan(0, length).ToArray() : reply;
    }

    internal static byte[] SerialState(bool carrier) => [0xa1, 0x20, 0, 0, 0, 0, 2, 0, carrier ? (byte)3 : (byte)0, 0];

    private static byte[] TextDescriptor(string value)
    {
        var text = Encoding.Unicode.GetBytes(value);
        var descriptor = new byte[2 + text.Length];
        descriptor[0] = checked((byte)descriptor.Length);
        descriptor[1] = 3;
        text.CopyTo(descriptor, 2);
        return descriptor;
    }
}
