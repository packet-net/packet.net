namespace Packet.Ax25.Transport;

/// <summary>
/// Optional capability: a transport that knows the state of the channel and of its peers well
/// enough to advise the data-link layer on timing. Standalone, like <see cref="ICarrierSense"/>:
/// it does not derive from <see cref="IAx25Transport"/>, and consumers feature-detect it with
/// <c>transport is ILinkAdvisor</c>. A wrapper that hides the transport must forward the facet.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Busy"/> is for timers only: it never gates a send, and a transport with this
/// facet is expected to own channel access.
/// </para>
/// <para>
/// Threading and ordering rules, which are the contract:
/// </para>
/// <list type="number">
/// <item><description><see cref="BusyChanged"/> and <see cref="AdviceChanged"/> may be raised on any thread, including inside the transport's own lock. A handler reads, copies and returns. It must not send or call the transport. A transport must also not complete or fault a send task inline under a lock that <see cref="BusyChanged"/> handlers, or <see cref="Busy"/>, also take: the consumer's continuation runs inline and may read <see cref="Busy"/>.</description></item>
/// <item><description><see cref="Busy"/> is a level. Two threads may raise <see cref="BusyChanged"/>; the handler reads <see cref="Busy"/> and applies it idempotently, so order does not matter.</description></item>
/// <item><description><see cref="BurstFinished"/> is raised on the thread that enumerates <c>ReceiveAsync</c>, between frames, after every frame of that burst has been yielded and the consumer has come back for the next one. A handler may send.</description></item>
/// <item><description><see cref="Busy"/> does not go false for a burst before rule 3's point for that burst.</description></item>
/// <item><description>Every <see cref="ITxCompletionTransport.SendAwaitingCompletionAsync"/> on such a transport ends: completed when the frame has left, or faulted when it will not go.</description></item>
/// <item><description>A burst that fails to decode still gets its <see cref="BurstFinished"/> (<see cref="LinkBurstFinished.Decoded"/> false).</description></item>
/// </list>
/// </remarks>
public interface ILinkAdvisor
{
    /// <summary>True while the channel is busy, or a burst is still being received, decoded or handed up.</summary>
    bool Busy { get; }

    /// <summary>Raised when <see cref="Busy"/> may have changed. Carries no value: read <see cref="Busy"/> again.</summary>
    event Action? BusyChanged;

    /// <summary>Raised once per received burst, after the burst's frames have been through the consumer.</summary>
    event Action<LinkBurstFinished>? BurstFinished;

    /// <summary>Raised per peer when its <see cref="LinkAdvice"/> changes.</summary>
    event Action<LinkAdvice>? AdviceChanged;

    /// <summary>The latest advice for <paramref name="peer"/> (<c>CALL-SSID</c> text), or <c>null</c> when none is known.</summary>
    LinkAdvice? AdviceFor(string peer);

    /// <summary>
    /// Raised when the modem says a burst this station sent was heard by the far end and its payload failed to decode, and the burst carried I frames of one link, or only supervisory frames of one link (see
    /// <see cref="LinkBurstNotDecoded"/>: <see cref="LinkBurstNotDecoded.SendNumbers"/> is empty for the second kind). The
    /// transport has already judged what it can: the tags are its own, it is not a repeat or a report older than one already passed on. The consumer judges the rest against its link state and sets
    /// <see cref="LinkBurstNotDecoded.Outcome"/>. Raised on the thread that enumerates <c>ReceiveAsync</c>, between frames and after every frame already handed up has been through the consumer, so a handler may send.
    /// A transport that never states the report never raises it; the default does nothing.
    /// </summary>
    event Action<LinkBurstNotDecoded>? BurstNotDecoded
    {
        add { }
        remove { }
    }
}

/// <summary>
/// A received burst has finished. <see cref="From"/> is advisory and must not be matched on: one
/// burst can carry frames for several sessions.
/// </summary>
/// <param name="From">The sender, as <c>CALL-SSID</c> text, when known.</param>
/// <param name="Decoded">False when the burst failed to decode.</param>
public readonly record struct LinkBurstFinished(string? From, bool Decoded);

/// <summary>
/// A burst this station sent was heard and not decoded by the far end, and it carried I frames of the link <see cref="Local"/> to <see cref="Remote"/>, or only supervisory frames of it (then
/// <see cref="SendNumbers"/> is empty and <see cref="SupervisoryFrames"/> says what they were). A hint: the report has no sequence number and the modem resends nothing.
/// </summary>
public sealed class LinkBurstNotDecoded(string local, string remote, bool extended, IReadOnlyList<int> sendNumbers)
{
    /// <summary>This station on the link, as <c>CALL-SSID</c> text.</summary>
    public string Local { get; } = local;

    /// <summary>The far station on the link, as <c>CALL-SSID</c> text.</summary>
    public string Remote { get; } = remote;

    /// <summary>True when the link's control fields are modulo 128.</summary>
    public bool Extended { get; } = extended;

    /// <summary>The N(S) of each I frame in the burst, in the order sent.</summary>
    public IReadOnlyList<int> SendNumbers { get; } = sendNumbers;

    /// <summary>The supervisory frames of the link in the burst, in the order sent, when the burst held no I frame of the link. Empty otherwise.</summary>
    public IReadOnlyList<LinkSupervisoryFrame> SupervisoryFrames { get; init; } = [];

    /// <summary>Set by the consumer to true when it acted on the report (not when it only logged it).</summary>
    public bool Acted { get; set; }

    /// <summary>Set by the consumer: what it did, for the log (<c>T1 expired early</c>, or <c>log only: ...</c> with the reason). Null when nothing handled it.</summary>
    public string? Outcome { get; set; }
}

/// <summary>A supervisory frame this station sent, as far as a <see cref="LinkBurstNotDecoded"/> consumer needs it.</summary>
/// <param name="Kind">RR, RNR, REJ or SREJ.</param>
/// <param name="ReceiveNumber">The frame's N(R).</param>
/// <param name="PollFinal">The P or F bit.</param>
/// <param name="Command">True for a command, false for a response.</param>
public readonly record struct LinkSupervisoryFrame(LinkSupervisoryKind Kind, int ReceiveNumber, bool PollFinal, bool Command);

/// <summary>The kind of a <see cref="LinkSupervisoryFrame"/>.</summary>
public enum LinkSupervisoryKind
{
    /// <summary>Receive ready.</summary>
    Rr = 0,
    /// <summary>Receive not ready.</summary>
    Rnr = 1,
    /// <summary>Reject.</summary>
    Rej = 2,
    /// <summary>Selective reject.</summary>
    Srej = 3,
}

/// <summary>What the transport currently knows about the path to one peer.</summary>
/// <param name="Peer">The peer, as <c>CALL-SSID</c> text.</param>
/// <param name="Located">Whether the peer has been located on the channel.</param>
/// <param name="RateOutBitsPerSecond">Rate towards the peer, when known.</param>
/// <param name="RateBackBitsPerSecond">Rate back from the peer, when known.</param>
/// <param name="DatagramRoomBytes">Room in one datagram burst.</param>
/// <param name="BurstRoomBytes">Room in one burst.</param>
/// <param name="ReplyWaitTypicalSeconds">Typical wait for the peer's reply, when known.</param>
/// <param name="ReplyWaitUpperSeconds">Upper bound on the wait for the peer's reply, when known.</param>
/// <param name="PathState">State of the path.</param>
public readonly record struct LinkAdvice(
    string Peer,
    bool Located,
    double? RateOutBitsPerSecond,
    double? RateBackBitsPerSecond,
    int DatagramRoomBytes,
    int BurstRoomBytes,
    double? ReplyWaitTypicalSeconds,
    double? ReplyWaitUpperSeconds,
    LinkPathState PathState);

/// <summary>State of the path to a peer.</summary>
public enum LinkPathState
{
    /// <summary>Not known.</summary>
    Unknown = 0,
    /// <summary>The path is up.</summary>
    Up = 1,
    /// <summary>The path is being queried.</summary>
    BeingQueried = 2,
    /// <summary>The path is gone.</summary>
    Gone = 3,
}
