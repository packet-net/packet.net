using Packet.Ax25.ModemHost;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm;

/// <summary>
/// The AX.25 frame port of an OFDM-FM modem host. The work is done by <see cref="ModemFramePort"/>
/// in Packet.Ax25.ModemHost; this class keeps the public members programs already use, and a send
/// refused for want of a callsign still faults with <see cref="OfdmFmNoIdentityException"/>.
/// </summary>
public sealed class OfdmFmFramePort : IDisposable
{
    private readonly ModemFramePort _port;

    private OfdmFmFramePort(ModemFramePort port) => _port = port;

    /// <summary>The port the work is done by, for the transport shell.</summary>
    internal ModemFramePort Inner => _port;

    /// <summary>
    /// Makes a port over <paramref name="modem"/>. The caller disposes the port before the modem.
    /// </summary>
    public static OfdmFmFramePort Attach(IPacketModem modem)
    {
        ArgumentNullException.ThrowIfNull(modem);
        return new OfdmFmFramePort(ModemFramePort.Attach(modem));
    }

    /// <summary>Datagrams heard whose protocol byte is not 0x00 (a whole AX.25 frame). They are not delivered as frames.</summary>
    public long NonAx25Datagrams => _port.NonAx25Datagrams;

    /// <summary>Raised after <see cref="NonAx25Datagrams"/> has moved, on the thread that heard it.</summary>
    public event Action? NonAx25Counted
    {
        add => _port.NonAx25Counted += value;
        remove => _port.NonAx25Counted -= value;
    }

    /// <summary>Raised for every received datagram of protocol 0x00 (a whole AX.25 frame) with a copy of its bytes, on the thread that heard it inside the modem's handler. A handler must return promptly, not throw and not call the modem.</summary>
    public event Action<byte[]>? FrameReceived
    {
        add => _port.FrameReceived += value;
        remove => _port.FrameReceived -= value;
    }

    /// <summary>The callsign this port last set through <see cref="SetIdentity"/>, or null if it has set none.</summary>
    public string? Callsign => _port.Callsign;

    /// <summary>
    /// Gives <paramref name="callsign"/> to the modem through <see cref="IPacketModem.SetIdentity"/>
    /// and keeps it as <see cref="Callsign"/> when accepted.
    /// </summary>
    public IdentityResult SetIdentity(string callsign) => _port.SetIdentity(callsign);

    /// <summary>How many frames accepted as ordinary, an acknowledgement held to the order of its station's frames among them, have not yet been reported transmitted or dropped.</summary>
    public int OrdinaryWaiting => _port.OrdinaryWaiting;

    /// <summary>How many frames have been accepted by the modem and not yet reported transmitted or dropped.</summary>
    public int Outstanding => _port.Outstanding;

    /// <summary>The choice of link addresses and urgency for a frame, or null when its header does not read. The first element is where the datagram goes, the second who it is from.</summary>
    public static (LinkAddress To, LinkAddress From, SendPriority Priority)? Plan(byte[] frame) => ModemFramePort.Plan(frame);

    /// <summary>Sends a whole AX.25 frame as a datagram of protocol 0x00. The task's result is the modem's report of the transmission (its upper reply wait among it). A send refused for want of a callsign faults with <see cref="OfdmFmNoIdentityException"/>.</summary>
    public Task<TransmittedEvent?> TransmitReporting(byte[] frame)
    {
        Task<TransmittedEvent?> sent = _port.TransmitReporting(frame);
        if (sent.IsFaulted && sent.Exception!.InnerException is ModemNoIdentityException refusal)
        {
            return Task.FromException<TransmittedEvent?>(new OfdmFmNoIdentityException(refusal.Message));
        }

        return sent;
    }

    /// <summary>Stops listening to the modem and faults every frame still waiting to go. Safe to call twice.</summary>
    public void Dispose() => _port.Dispose();
}
