using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Com0ComSharp.VirtualUsb;

// Only the local controller imports this endpoint. The listener does not list
// devices and the import name is random, independent of the serial and COM name.
internal sealed class UsbIpSerialPort : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<byte[]> incoming = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { SingleReader = true });
    private readonly SemaphoreSlim modemChanged = new(0, 1);
    private readonly Task server;
    private volatile bool dtr;
    private volatile bool connected;
    private volatile UsbIpSerialPort? peer;
    private byte[]? remaining;
    private int remainingOffset;

    internal string Serial { get; }
    internal bool SuperSpeed { get; }
    internal string BusId { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
    internal int TcpPort { get; }
    internal UsbIpSerialPort? Peer
    {
        get => peer;
        set { peer = value; SignalModemChanged(); }
    }
    internal volatile bool EmulateBaudRate;
    internal bool Connected => connected;
    internal int HubPort { get; set; }
    internal IDisposable? QuietDevicePreparation { get; set; }

    internal UsbIpSerialPort(string serial, bool emulateBaudRate, bool superSpeed)
    {
        Serial = serial;
        SuperSpeed = superSpeed;
        EmulateBaudRate = emulateBaudRate;
        listener.ExclusiveAddressUse = true;
        listener.Start(2);
        TcpPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        server = ListenAsync();
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        incoming.Writer.TryComplete();
        listener.Stop();
        try { await server.ConfigureAwait(false); }
        finally { modemChanged.Dispose(); stop.Dispose(); }
    }

    private async Task ListenAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
                client.NoDelay = true;
                var stream = client.GetStream();
                using (var importDeadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                {
                    importDeadline.CancelAfter(TimeSpan.FromSeconds(2));
                    if (!await ImportAsync(stream, importDeadline.Token).ConfigureAwait(false)) continue;
                }
                connected = true;
                await new Session(this, stream).ServeAsync(stop.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                if (stop.IsCancellationRequested) return;
                Trace.WriteLine($"USB serial {Serial} disconnected: {e.Message}");
            }
            finally
            {
                connected = false;
                SetDtr(false);
            }
        }
    }

    private async Task<bool> ImportAsync(NetworkStream stream, CancellationToken token)
    {
        var request = new byte[40];
        await stream.ReadExactlyAsync(request.AsMemory(0, 8), token).ConfigureAwait(false);
        // USB/IP v1.1.1 OP_REQ_IMPORT
        if (Read(request, 0) != 0x0111_8003 || Read(request, 4) != 0) return false;
        await stream.ReadExactlyAsync(request.AsMemory(8), token).ConfigureAwait(false);
        var matches = request.AsSpan(8, 32).SequenceEqual(FixedString(BusId, 32));
        var reply = new byte[matches ? 320 : 8];
        Write(reply, 0, 0x0111_0003);
        if (matches)
        {
            FixedString("/sys/devices/com0comsharp/" + BusId, 256).CopyTo(reply, 8);
            FixedString(BusId, 32).CopyTo(reply, 264);
            Write(reply, 296, 1); // bus number
            Write(reply, 300, 1); // device number (one device per listener)
            Write(reply, 304, SuperSpeed ? 5u : 2u); // USB/IP SuperSpeed or full speed.
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(308), CdcSerial.VendorId);
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(310), CdcSerial.ProductId);
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(312), CdcSerial.Revision);
            new byte[] { 0xef, 2, 1, 1, 1, 2 }.CopyTo(reply, 314);
        }
        else Write(reply, 4, 1);
        await stream.WriteAsync(reply, token).ConfigureAwait(false);
        return matches;
    }

    private static byte[] FixedString(string value, int size)
    {
        var bytes = new byte[size];
        Encoding.ASCII.GetBytes(value, bytes);
        return bytes;
    }

    private void SetDtr(bool value)
    {
        if (dtr == value) return;
        dtr = value;
        Peer?.SignalModemChanged();
    }

    private void SignalModemChanged()
    {
        try { modemChanged.Release(); }
        catch (Exception e) when (e is SemaphoreFullException or ObjectDisposedException) { }
    }

    private async Task<byte[]> ReceiveAsync(int count, CancellationToken token)
    {
        if (count == 0) return [];
        if (remaining is null)
        {
            remaining = await incoming.Reader.ReadAsync(token).ConfigureAwait(false);
            remainingOffset = 0;
        }
        var take = Math.Min(count, remaining.Length - remainingOffset);
        var bytes = remaining.AsSpan(remainingOffset, take).ToArray();
        remainingOffset += take;
        if (remainingOffset == remaining.Length) remaining = null;
        return bytes;
    }

    private async Task TransmitAsync(byte[] data, double secondsPerByte, CancellationToken token)
    {
        var target = Peer;
        var pacing = Stopwatch.StartNew();
        // Deliver about 10 ms of line data at a time while emulating. Use the
        // elapsed clock so timer rounding does not accumulate across chunks.
        var chunk = secondsPerByte > 0 ? Math.Clamp((int)(0.010 / secondsPerByte), 1, 4096) : 4096;
        for (var offset = 0; offset < data.Length;)
        {
            var count = Math.Min(chunk, data.Length - offset);
            if (secondsPerByte > 0)
            {
                var wait = TimeSpan.FromSeconds((offset + count) * secondsPerByte) - pacing.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (target is not null)
            {
                try { await target.incoming.Writer.WriteAsync(data.AsSpan(offset, count).ToArray(), token).ConfigureAwait(false); }
                catch (ChannelClosedException) { target = null; }
            }
            offset += count;
        }
    }

    private readonly record struct Transfer(uint Seq, int Length, byte[] Data, double Pace, CancellationTokenSource Cancellation);

    private sealed class Session(UsbIpSerialPort port, NetworkStream stream)
    {
        private const int HeaderSize = 48;
        private const int MaxTransfer = 256 * 1024;
        private const int Stalled = -32, Cancelled = -104, Busy = -16;
        private readonly CdcSerial cdc = new(port.Serial, port.SuperSpeed);
        private readonly object gate = new();
        private readonly Dictionary<uint, CancellationTokenSource> pending = [];
        private readonly Channel<Transfer> tx = Channel.CreateBounded<Transfer>(8);
        private readonly Channel<Transfer> rx = Channel.CreateBounded<Transfer>(16);
        private readonly Channel<Transfer> notifications = Channel.CreateBounded<Transfer>(4);
        private readonly Channel<byte[]> replies = Channel.CreateBounded<byte[]>(64);
        private bool? lastCarrier;

        internal async Task ServeAsync(CancellationToken stop)
        {
            using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var workers = new[]
            {
                ListenAsync(session.Token), SendRepliesAsync(session.Token),
                WorkAsync(tx.Reader, TransmitAsync, session.Token), WorkAsync(rx.Reader, ReceiveAsync, session.Token),
                WorkAsync(notifications.Reader, NotifyAsync, session.Token)
            };
            await Task.WhenAny(workers).ConfigureAwait(false);
            session.Cancel();
            try { await Task.WhenAll(workers).ConfigureAwait(false); }
            finally
            {
                foreach (var queue in new[] { tx.Reader, rx.Reader, notifications.Reader })
                    while (queue.TryRead(out var transfer)) transfer.Cancellation.Dispose();
                pending.Clear();
            }
        }

        private async Task ListenAsync(CancellationToken token)
        {
            var header = new byte[HeaderSize];
            while (!token.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
                var command = Read(header, 0);
                var seq = Read(header, 4);
                if (command == 2) // CMD_UNLINK
                {
                    Unlink(seq, Read(header, 20));
                    continue;
                }
                var direction = Read(header, 12);
                var endpoint = Read(header, 16);
                var count = Read(header, 24);
                var packets = Read(header, 32);
                if (command != 1 || direction > 1 || count > MaxTransfer || packets is not (0 or uint.MaxValue))
                    throw new InvalidDataException("Unsupported USB serial transfer.");
                var data = direction == 0 && count != 0 ? new byte[count] : [];
                if (data.Length != 0) await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
                if (endpoint == 0)
                {
                    var reply = cdc.Control(header.AsSpan(40, 8).ToArray(), data);
                    port.SetDtr(cdc.Dtr);
                    if (reply?.Length > count) throw new InvalidDataException("Control reply exceeds the requested length.");
                    QueueReply(SubmitReply(seq, reply is null ? Stalled : 0, reply ?? [], direction == 0 ? data.Length : reply?.Length ?? 0));
                    continue;
                }
                var queue = (direction, endpoint) switch
                {
                    (0, CdcSerial.BulkOut) => tx.Writer,
                    (1, CdcSerial.BulkIn) => rx.Writer,
                    (1, CdcSerial.Notification) => notifications.Writer,
                    _ => null
                };
                if (queue is null) QueueReply(SubmitReply(seq, Stalled, [], 0));
                else QueueTransfer(queue, seq, (int)count, data, token);
            }
        }

        private void QueueTransfer(ChannelWriter<Transfer> queue, uint seq, int count, byte[] data, CancellationToken token)
        {
            lock (gate)
            {
                if (pending.ContainsKey(seq)) throw new InvalidDataException("Duplicate pending USB transfer.");
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                pending.Add(seq, cancellation);
                var transfer = new Transfer(seq, count, data, port.EmulateBaudRate ? cdc.SecondsPerByte : 0, cancellation);
                if (queue.TryWrite(transfer)) return;
                pending.Remove(seq);
                cancellation.Dispose();
                QueueReply(SubmitReply(seq, Busy, [], 0));
            }
        }

        private void Unlink(uint seq, uint victim)
        {
            lock (gate)
            {
                var active = pending.Remove(victim, out var cancellation);
                var reply = new byte[HeaderSize];
                Write(reply, 0, 4); // RET_UNLINK
                Write(reply, 4, seq);
                Write(reply, 20, active ? unchecked((uint)Cancelled) : 0);
                if (active) cancellation!.Cancel();
                QueueReply(reply);
            }
        }

        private async Task WorkAsync(ChannelReader<Transfer> queue, Func<Transfer, Task<byte[]>> action, CancellationToken stop)
        {
            await foreach (var transfer in queue.ReadAllAsync(stop).ConfigureAwait(false))
            {
                try
                {
                    transfer.Cancellation.Token.ThrowIfCancellationRequested();
                    var data = await action(transfer).ConfigureAwait(false);
                    lock (gate)
                    {
                        if (RemovePending(transfer))
                            QueueReply(SubmitReply(transfer.Seq, 0, data, transfer.Data.Length + data.Length));
                    }
                }
                catch (OperationCanceledException) when (transfer.Cancellation.IsCancellationRequested) { }
                finally
                {
                    lock (gate) RemovePending(transfer);
                    transfer.Cancellation.Dispose();
                }
            }
        }

        private bool RemovePending(Transfer transfer)
            => pending.TryGetValue(transfer.Seq, out var current) && current == transfer.Cancellation && pending.Remove(transfer.Seq);

        private async Task<byte[]> TransmitAsync(Transfer t)
        {
            await port.TransmitAsync(t.Data, t.Pace, t.Cancellation.Token).ConfigureAwait(false);
            return [];
        }

        private Task<byte[]> ReceiveAsync(Transfer t) => port.ReceiveAsync(t.Length, t.Cancellation.Token);

        private async Task<byte[]> NotifyAsync(Transfer t)
        {
            while (true)
            {
                var carrier = port.Peer?.dtr ?? true;
                if (lastCarrier != carrier)
                {
                    lastCarrier = carrier;
                    var state = CdcSerial.SerialState(carrier);
                    return state.AsSpan(0, Math.Min(state.Length, t.Length)).ToArray();
                }
                await port.modemChanged.WaitAsync(t.Cancellation.Token).ConfigureAwait(false);
            }
        }

        private void QueueReply(byte[] reply)
        {
            if (!replies.Writer.TryWrite(reply)) throw new IOException("The USB serial controller stopped reading replies.");
        }

        private async Task SendRepliesAsync(CancellationToken stop)
        {
            await foreach (var reply in replies.Reader.ReadAllAsync(stop).ConfigureAwait(false))
                await stream.WriteAsync(reply, stop).ConfigureAwait(false);
        }

        private static byte[] SubmitReply(uint seq, int status, byte[] payload, int length)
        {
            var data = new byte[HeaderSize + payload.Length];
            Write(data, 0, 3); // RET_SUBMIT
            Write(data, 4, seq);
            Write(data, 20, unchecked((uint)status));
            Write(data, 24, status == 0 ? (uint)length : 0);
            payload.CopyTo(data, HeaderSize);
            return data;
        }
    }

    private static uint Read(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
    private static void Write(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset), value);
}
