using Packet.Ax25.Session;
using Packet.Core;

namespace Packet.Node.Core.Hosting;

/// <summary>
/// The AX.25 link settings an <c>ofdm-fm</c> port runs with, forced: the modem owns the channel,
/// the format, the rate, the burst length and the window, so the operator's <c>ax25:</c>,
/// <c>kiss:</c>, <c>profile:</c> and <c>link:</c> blocks cannot tune the stack on this kind.
/// </summary>
/// <remarks>
/// <para>
/// The set is the OFDM-FM tool's <c>LinkSettings</c>: a cold exchange holds two identifications,
/// so the acknowledgement timer starts high; the window starts at one frame. The per-link tuner
/// (<c>OfdmFmLinkTuning</c>) then sets K and T1 from what the modem says about each link
/// (plan-962 A5). The timer starts from <c>Transmitted</c>, not from the moment a frame was
/// handed to the modem, which is why <see cref="Ax25ListenerOptions.RestartT1OnTxComplete"/> is
/// on. Numbering is modulo 128 (SABME), with no pre-connect XID, as the tool does; frames are 256
/// bytes, which the modem carries at any rate it has.
/// </para>
/// <para>
/// The same values are applied at construction and after every config reseed, so an <c>ax25:</c>
/// edit cannot put configured timings back (<c>Ax25Listener.UpdateSessionParameters</c>).
/// </para>
/// </remarks>
internal static class OfdmFmLinkSettings
{
    /// <summary>The first-contact acknowledgement timer.</summary>
    public static readonly TimeSpan T1 = TimeSpan.FromSeconds(30);

    /// <summary>The acknowledge-delay timer.</summary>
    public static readonly TimeSpan T2 = TimeSpan.FromSeconds(1);

    /// <summary>The inactive-link timer.</summary>
    public static readonly TimeSpan T3 = TimeSpan.FromSeconds(120);

    /// <summary>The retry count.</summary>
    public const int Retries = 10;

    /// <summary>The first-contact window.</summary>
    public const int FirstContactWindow = 1;

    /// <summary>The largest information field the stack is held to.</summary>
    public const int Paclen = 256;

    /// <summary>The live-reseedable parameters, always these values.</summary>
    public static Ax25SessionParameters Sessions() => new()
    {
        T1V = T1,
        T2 = T2,
        T3 = T3,
        N2 = Retries,
        K = FirstContactWindow,
        N1 = Paclen,
        PreferExtendedConnect = true,
        PreConnectXidNegotiatesSrej = false,
    };

    /// <summary>The listener options, always these values. No carrier sense: the modem keeps the
    /// channel for itself.</summary>
    public static Ax25ListenerOptions Options(Callsign myCall, string portName) => new()
    {
        MyCall = myCall,
        PortName = portName,
        T1V = T1,
        T2 = T2,
        T3 = T3,
        N2 = Retries,
        K = FirstContactWindow,
        PreferExtendedConnect = true,
        PreConnectXidNegotiatesSrej = false,
        RestartT1OnTxComplete = true,
        CarrierSense = null,
    };
}
