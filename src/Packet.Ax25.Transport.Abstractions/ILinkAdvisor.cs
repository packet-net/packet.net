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
}

/// <summary>
/// A received burst has finished. <see cref="From"/> is advisory and must not be matched on: one
/// burst can carry frames for several sessions.
/// </summary>
/// <param name="From">The sender, as <c>CALL-SSID</c> text, when known.</param>
/// <param name="Decoded">False when the burst failed to decode.</param>
public readonly record struct LinkBurstFinished(string? From, bool Decoded);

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
