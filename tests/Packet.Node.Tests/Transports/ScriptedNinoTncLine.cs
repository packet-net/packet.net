using System.Collections.Concurrent;
using System.Text;
using Packet.Kiss;
using Packet.Kiss.NinoTnc;
using Packet.Kiss.Serial;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A scripted NinoTNC on the driver's fake serial line for node-level tests. It answers SETHW and GETALL, echoes ACKMODE
/// frames (unless silent or holding echoes) and can hand any written KISS frame to a listener (the relay below forwards air frames).
/// </summary>
internal sealed class ScriptedNinoTncLine : ISerialPortIo
{
    private readonly BlockingCollection<ReadStep?> reads = new();
    private readonly object gate = new();
    private readonly KissDecoder decoder = new();
    private readonly List<byte[]> rawWrites = [];
    private readonly List<KissFrame> frames = [];
    private readonly List<byte[]> heldEchoes = [];
    private readonly List<(int Count, TaskCompletionSource Done)> waiters = [];
    private byte mode;

    public ScriptedNinoTncLine(byte initialMode = 6)
    {
        mode = initialMode;
    }

    public string PortName => "SCRIPTEDNINO";

    /// <summary>The TNC never echoes ACKMODE frames.</summary>
    public bool Silent { get; set; }

    /// <summary>ACKMODE echoes are kept back until <see cref="ReleaseEchoes"/>.</summary>
    public bool HoldEchoes { get; set; }

    /// <summary>The TNC does not answer GETALL, GETVER or GETRSSI.</summary>
    public bool SilentToQueries { get; set; }

    public byte Mode
    {
        get
        {
            lock (gate)
            {
                return mode;
            }
        }
    }

    /// <summary>Each write the driver made, exactly as it reached the line.</summary>
    public IReadOnlyList<byte[]> RawWrites
    {
        get
        {
            lock (gate)
            {
                return [.. rawWrites];
            }
        }
    }

    /// <summary>Every KISS frame the driver wrote, decoded.</summary>
    public IReadOnlyList<KissFrame> Frames
    {
        get
        {
            lock (gate)
            {
                return [.. frames];
            }
        }
    }

    /// <summary>Raised, outside the line's lock, for every decoded frame the driver wrote, with the raw bytes of that write.</summary>
    public event Action<KissFrame, byte[]>? FrameWritten;

    /// <summary>Completes once the driver has written at least this many KISS frames.</summary>
    public Task WaitForFramesAsync(int count)
    {
        lock (gate)
        {
            if (frames.Count >= count)
            {
                return Task.CompletedTask;
            }

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((count, done));
            return done.Task;
        }
    }

    public int ReleaseEchoes()
    {
        byte[][] held;
        lock (gate)
        {
            held = [.. heldEchoes];
            heldEchoes.Clear();
        }

        foreach (byte[] echo in held)
        {
            reads.Add(new ReadStep(Data: echo));
        }

        return held.Length;
    }

    public void FeedBytes(byte[] data) => reads.Add(new ReadStep(Data: data));

    public void FeedThrow(Exception ex) => reads.Add(new ReadStep(Throw: ex));

    public int Read(byte[] buffer, int offset, int count)
    {
        if (!reads.TryTake(out ReadStep? step, System.Threading.Timeout.Infinite) || step is null)
        {
            throw new IOException("port closed");
        }

        if (step.Throw is not null)
        {
            throw step.Throw;
        }

        int n = Math.Min(count, step.Data!.Length);
        Array.Copy(step.Data, 0, buffer, offset, n);
        return n;
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        byte[] written = buffer[offset..(offset + count)];
        List<byte[]> replies = [];
        List<(KissFrame Frame, byte[] Raw)> observed = [];
        lock (gate)
        {
            rawWrites.Add(written);
            foreach (KissFrame frame in decoder.Push(written))
            {
                frames.Add(frame);
                React(frame, replies);
                observed.Add((frame, written));
            }

            foreach ((int target, TaskCompletionSource done) in waiters.Where(w => w.Count <= frames.Count).ToList())
            {
                done.TrySetResult();
                waiters.Remove((target, done));
            }
        }

        foreach (byte[] reply in replies)
        {
            reads.Add(new ReadStep(Data: reply));
        }

        foreach ((KissFrame frame, byte[] raw) in observed)
        {
            FrameWritten?.Invoke(frame, raw);
        }
    }

    public void Dispose() => reads.CompleteAdding();

    private sealed record ReadStep(byte[]? Data = null, Exception? Throw = null);

    // Called with the gate held; replies go to the line after it is released.
    private void React(KissFrame frame, List<byte[]> replies)
    {
        if (frame.Command == KissCommand.SetHardware && frame.Payload.Length == 1)
        {
            mode = (byte)(frame.Payload[0] & 0x0F);
            return;
        }

        if (frame.Command == KissCommand.AckMode && frame.Payload.Length > 2)
        {
            if (Silent)
            {
                return;
            }

            byte[] echo = KissEncoder.Encode(0, KissCommand.AckMode, frame.Payload.AsSpan(0, 2).ToArray());
            if (HoldEchoes)
            {
                heldEchoes.Add(echo);
            }
            else
            {
                replies.Add(echo);
            }

            return;
        }

        if (frame.Command == KissCommand.Data && frame.Port == 0)
        {
            return;
        }

        if (SilentToQueries)
        {
            return;
        }

        switch ((byte)frame.Command)
        {
            case NinoTncCommands.GetAllCommand:
                byte firmwareByte = NinoTncCatalog.FirmwareByteToMode.First(p => p.Value == mode).Key;
                replies.Add(KissEncoder.Encode(14, KissCommand.Data,
                    Encoding.ASCII.GetBytes($"=FirmwareVr:3.44=BrdSwchMod:040F00{firmwareByte:X2}=TxPktCount:00000000=PreamblCnt:00000000")));
                break;
            case NinoTncCommands.GetVersionCommand:
                replies.Add(KissEncoder.Encode(14, KissCommand.Data, Encoding.ASCII.GetBytes("3.44")));
                break;
            case NinoTncCommands.ExtendedCommand when frame.Payload is [NinoTncCommands.GetRssiSubcommand]:
                replies.Add(KissEncoder.Encode(14, KissCommand.Data, Encoding.ASCII.GetBytes("RSSI:-62.54")));
                break;
        }
    }
}
