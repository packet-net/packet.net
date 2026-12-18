using System.Collections.Concurrent;
using System.Text;
using Packet.Ax25;
using Packet.Core;
using Packet.Kiss.Serial;

namespace Packet.Kiss.NinoTnc.Tests;

/// <summary>
/// A scripted NinoTNC on the driver's fake serial line. It decodes what the driver writes and answers as the firmware does:
/// SETHW changes the running mode, GETALL gets a status reply for that mode, GETVER and GETRSSI get their replies, and every ACKMODE frame
/// is echoed (unless it is told to stay silent, or to hold the echoes until they are released). The test can inject any frame the firmware
/// sends unasked: a periodic status report, a TX-Test diagnostic, an over-air test frame, an RSSI reading, a version reply, or a plain data frame.
/// </summary>
internal sealed class ScriptedNinoTnc : ISerialPortIo
{
    // The periodic status report as the firmware sends it: a fake UI header (TNC>USB) and the numeric register run.
    private static readonly byte[] StatusPayload = Convert.FromHexString("AAA684404040E0A89C864040406103F0")
        .Concat(Encoding.ASCII.GetBytes("=00:3.44=06:00000002=07:0000000D")).ToArray();

    private readonly BlockingCollection<byte[]?> reads = new();
    private readonly object gate = new();
    private readonly KissDecoder decoder = new();
    private readonly List<byte[]> rawWrites = [];
    private readonly List<KissFrame> frames = [];
    private readonly List<byte[]> heldEchoes = [];
    private readonly List<(int Count, TaskCompletionSource Done)> waiters = [];
    private byte mode = 6;

    public string PortName => "SCRIPTEDNINO";

    /// <summary>The TNC never echoes ACKMODE frames (set false to echo again).</summary>
    public bool Silent { get; set; }

    /// <summary>Echoes are kept back until <see cref="ReleaseEchoes"/>.</summary>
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
            reads.Add(echo);
        }

        return held.Length;
    }

    public void InjectData(byte[] ax25) => reads.Add(KissEncoder.Encode(0, KissCommand.Data, ax25));

    public void InjectStatusReport() => reads.Add(KissEncoder.Encode(0, KissCommand.Data, StatusPayload));

    public void InjectTxTestFrame() =>
        reads.Add(KissEncoder.Encode(0, KissCommand.Data, Encoding.ASCII.GetBytes("x\u0001\u0002=FirmwareVr:3.44=BrdSwchMod:040F0002=TxPktCount:00000000=PreamblCnt:00000000")));

    /// <summary>The frame another NinoTNC put on the air when its TX-Test button was pressed, heard through this one.</summary>
    public void InjectAirTestFrame() =>
        reads.Add(KissEncoder.Encode(0, KissCommand.Data, AirTestFrame()));

    public void InjectRssiReading() => reads.Add(KissEncoder.Encode(14, KissCommand.Data, Encoding.ASCII.GetBytes("RSSI:-62.54")));

    public void InjectVersionReply() => reads.Add(KissEncoder.Encode(14, KissCommand.Data, Encoding.ASCII.GetBytes("3.44")));

    public static byte[] AirTestFrame() => Ax25Frame.Ui(
        destination: new Callsign("CQBEEP", 5),
        source: new Callsign("M0LTE"),
        info: Convert.FromHexString("7B31202122232425262728292A2B2C2D2E2F303132333435363738393A3B3C3D3E3F404142434445464748494A4B4C4D4E4F505152")).ToBytes();

    public int Read(byte[] buffer, int offset, int count)
    {
        if (!reads.TryTake(out byte[]? data, System.Threading.Timeout.Infinite) || data is null)
        {
            throw new IOException("port closed");
        }

        int n = Math.Min(count, data.Length);
        Array.Copy(data, 0, buffer, offset, n);
        return n;
    }

    public void Write(byte[] buffer, int offset, int count)
    {
        byte[] written = buffer[offset..(offset + count)];
        List<byte[]> replies = [];
        lock (gate)
        {
            rawWrites.Add(written);
            foreach (KissFrame frame in decoder.Push(written))
            {
                frames.Add(frame);
                React(frame, replies);
            }

            foreach ((int target, TaskCompletionSource done) in waiters.Where(w => w.Count <= frames.Count).ToList())
            {
                done.TrySetResult();
                waiters.Remove((target, done));
            }
        }

        foreach (byte[] reply in replies)
        {
            reads.Add(reply);
        }
    }

    public void Dispose() => reads.CompleteAdding();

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
