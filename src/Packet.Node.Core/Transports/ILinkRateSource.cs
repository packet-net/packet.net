namespace Packet.Node.Core.Transports;

/// <summary>
/// What a modem knows about the link to one neighbour, for the layers above AX.25 that set their
/// own timers and draw their own displays: NET/ROM's level 4 retransmit timeout and the rate shown
/// beside a neighbour (plan-962 A7). Optional - a transport that does not implement it leaves
/// every consumer on its fixed defaults, exactly as before.
/// </summary>
/// <remarks>
/// <para><b>Threads.</b> <see cref="Changed"/> is raised where the modem's figure changed, which is
/// inside the station's lock when a link-state event caused it. A handler only copies what it is
/// given and never calls the station, the rule plan-962 section 6 sets for every node handler.</para>
/// <para><b>Units and direction.</b> Rates are bit/s; "out" is us to the neighbour, "back" is the
/// neighbour to us. The reply wait is seconds from our burst leaving until the first sample of the
/// neighbour's reply, as the modem measures it, and is what <c>M0LTE.OfdmFm.Hosting.LinkTuner.Timer</c> turns into the
/// neighbour's T1.</para>
/// </remarks>
public interface ILinkRateSource
{
    /// <summary>
    /// The figures for the neighbour named by its <c>CALL-SSID</c> text, or null when the modem
    /// has not measured it. Never calls the station: it reads the modem's own copy.
    /// </summary>
    LinkRate? RateFor(string callsign);

    /// <summary>
    /// The link-layer acknowledgement timer the modem's own tuning would set for the neighbour named by its <c>CALL-SSID</c>
    /// text, or null when it has no honest figure (no measured reply wait or back rate). A layer above AX.25 keeps its own
    /// timer at or above it, so a retransmission cannot beat the link's reply wait.
    /// </summary>
    TimeSpan? LinkTimerFor(string callsign);

    /// <summary>
    /// Raised when a neighbour's figures change, with the neighbour's <c>CALL-SSID</c> text.
    /// Inside the station's lock when a link-state event caused the change: copy and return.
    /// </summary>
    event Action<string>? Changed;
}

/// <summary>One neighbour's link figures, as <see cref="ILinkRateSource.RateFor"/> returns them.</summary>
/// <param name="RateOutBitsPerSecond">Our rate to the neighbour, bit/s, or null when unknown.</param>
/// <param name="RateBackBitsPerSecond">The neighbour's rate to us, bit/s, or null when unknown.</param>
/// <param name="ReplyWaitUpperSeconds">The upper bound on the wait for the neighbour's reply to a
/// burst, seconds, or null when unknown.</param>
public readonly record struct LinkRate(
    double? RateOutBitsPerSecond,
    double? RateBackBitsPerSecond,
    double? ReplyWaitUpperSeconds);
