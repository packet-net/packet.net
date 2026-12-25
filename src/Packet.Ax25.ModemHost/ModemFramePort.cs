using Packet.ModemHost;

namespace Packet.Ax25.ModemHost;

/// <summary>
/// The AX.25 frame port of a modem host: a whole AX.25 frame in, sent as a datagram of
/// protocol 0x00 through an <see cref="IPacketModem"/>, and every received datagram of that
/// protocol handed up as a received frame. A program makes one with <see cref="Attach"/>.
/// </summary>
/// <remarks>
/// <para><b>Sending.</b> The link addresses come from the frame's header through <see cref="Ax25Hops"/>
/// (the packet.net library reads the frame; nothing here looks inside it): the datagram goes to the
/// next hop, as the station the frame is being transmitted as; a UI frame with no digipeater still
/// to repeat it goes to everyone. Spelled as ASCII <c>CALL-SSID</c>, upper case, SSID 0 bare. An
/// acknowledgement or response (RR, RNR, REJ, SREJ, UA, DM) is expedited, the rest ordinary, except
/// that one is sent as ordinary while an ordinary frame to the same station is still waiting: the
/// link needs its frames in order. No report is asked for: AX.25 acknowledges for itself. One tag
/// per frame, from a counter; the task completes when the modem raises
/// <see cref="IPacketModem.Transmitted"/> for it and faults when it raises
/// <see cref="IPacketModem.Dropped"/>. A frame the modem refuses, or whose header does not read,
/// faults the task and sends nothing. A send refused for want of a callsign faults with
/// <see cref="ModemNoIdentityException"/>.</para>
/// <para><b>Threads.</b> The modem may raise its events on its own thread inside its lock. The
/// handlers here only complete tasks (with continuations run asynchronously, so no caller's code
/// runs there) or raise <see cref="FrameReceived"/> with a copy of a received frame; they never
/// call the modem. A <see cref="FrameReceived"/> handler runs inside the modem's handler and must
/// return promptly, not throw and not call the modem; the same holds for <see cref="NonAx25Counted"/>.</para>
/// </remarks>
public sealed class ModemFramePort : IDisposable
{
    private readonly IPacketModem _modem;
    private readonly bool _adaptive;
    private readonly bool _expeditedFirstSlot;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, TaskCompletionSource<TransmittedEvent?>> _outstanding = [];
    private readonly Dictionary<long, LinkAddress> _ordinaryTo = [];
    private readonly Dictionary<LinkAddress, int> _ordinaryAhead = [];
    private readonly Action<ReceivedEvent> _onReceived;
    private readonly Action<TransmittedEvent> _onTransmitted;
    private readonly Action<DroppedEvent> _onDropped;
    private readonly bool _remembersSent;
    private readonly Dictionary<long, string> _sentKinds = [];
    private readonly Dictionary<long, SentFrame> _sentFrames = [];
    private readonly Queue<long> _sentOrder = [];
    private readonly Dictionary<string, bool> _pendingWidth = [];
    private readonly Dictionary<string, bool> _linkWidth = [];
    private long _nextTag;
    private long _nonAx25;
    private string? _callsign;
    private bool _disposed;

    private ModemFramePort(IPacketModem modem)
    {
        _modem = modem;
        ModemCapabilities stated = modem.Capabilities;
        _adaptive = stated.Adaptive;
        _expeditedFirstSlot = stated.ExpeditedFirstSlot;
        _remembersSent = stated.BurstNotDecoded;
        _onReceived = OnReceived;
        _onTransmitted = OnTransmitted;
        _onDropped = OnDropped;
    }

    /// <summary>
    /// Makes a port over <paramref name="modem"/>. The caller disposes the port before the modem.
    /// </summary>
    public static ModemFramePort Attach(IPacketModem modem)
    {
        ArgumentNullException.ThrowIfNull(modem);
        var port = new ModemFramePort(modem);
        modem.Received += port._onReceived;
        modem.Transmitted += port._onTransmitted;
        modem.Dropped += port._onDropped;
        return port;
    }

    /// <summary>Datagrams heard whose protocol byte is not 0x00 (a whole AX.25 frame). They are not delivered as frames.</summary>
    public long NonAx25Datagrams => Interlocked.Read(ref _nonAx25);

    /// <summary>Raised after <see cref="NonAx25Datagrams"/> has moved, on the thread that heard it.</summary>
    public event Action? NonAx25Counted;

    /// <summary>Raised for every received datagram of protocol 0x00 (a whole AX.25 frame) with a copy of its bytes, on the thread that heard it inside the modem's handler. A handler must return promptly, not throw and not call the modem.</summary>
    public event Action<byte[]>? FrameReceived;

    /// <summary>The callsign this port last set through <see cref="SetIdentity"/>, or null if it has set none. A refusal naming the callsign the station already transmits as reads this because <see cref="IPacketModem"/> has no callsign getter.</summary>
    public string? Callsign
    {
        get
        {
            lock (_gate)
            {
                return _callsign;
            }
        }
    }

    /// <summary>
    /// Gives <paramref name="callsign"/> to the modem through <see cref="IPacketModem.SetIdentity"/>
    /// and keeps it as <see cref="Callsign"/> when accepted.
    /// </summary>
    public IdentityResult SetIdentity(string callsign)
    {
        IdentityResult result = _modem.SetIdentity(callsign);
        if (result == IdentityResult.Accepted)
        {
            lock (_gate)
            {
                _callsign = callsign;
            }
        }

        return result;
    }

    /// <summary>How many frames accepted as ordinary, an acknowledgement held to the order of its station's frames among them, have not yet been reported transmitted or dropped.</summary>
    public int OrdinaryWaiting
    {
        get
        {
            lock (_gate)
            {
                return _ordinaryTo.Count;
            }
        }
    }

    /// <summary>How many frames have been accepted by the modem and not yet reported transmitted or dropped.</summary>
    public int Outstanding
    {
        get
        {
            lock (_gate)
            {
                return _outstanding.Count;
            }
        }
    }

    /// <summary>The choice of link addresses and urgency for a frame, or null when its header does not read. The first element is where the datagram goes, the second who it is from.</summary>
    public static (LinkAddress To, LinkAddress From, SendPriority Priority)? Plan(byte[] frame)
    {
        if (Ax25Hops.NextHop(frame) is not { } nextHop || Ax25Hops.HeardStation(frame) is not { } from)
        {
            return null;
        }

        LinkAddress to = Ax25Hops.IsUiWithNoDigipeaterPending(frame) ? LinkAddress.Everyone : LinkAddress.FromAscii(nextHop);
        return (to, LinkAddress.FromAscii(from), Ax25Hops.IsExpedited(frame) ? SendPriority.Expedited : SendPriority.Ordinary);
    }

    /// <summary>How many recently sent frames' kinds are kept for <see cref="SentKind"/>.</summary>
    public const int SentMemory = 256;

    /// <summary>
    /// What a recently sent frame was (see <see cref="Ax25Hops.Describe"/>), by the tag it went with, or null when the tag is not known: not one of this port's, too long ago, or the modem does not state <c>BurstNotDecoded</c>
    /// (nothing is kept then).
    /// </summary>
    public string? SentKind(long tag)
    {
        lock (_gate)
        {
            return _sentKinds.TryGetValue(tag, out string? kind) ? kind : null;
        }
    }

    /// <summary>The tag of the frame most recently handed to the modem, 0 when none has been.</summary>
    public long LastTag => Interlocked.Read(ref _nextTag);

    /// <summary>The link and kind of a recently sent frame (see <see cref="Ax25Hops.Identify"/>), by the tag it went with, or null when the tag is not known (as for <see cref="SentKind"/>).</summary>
    public SentFrame? SentFrameOf(long tag)
    {
        lock (_gate)
        {
            return _sentFrames.TryGetValue(tag, out SentFrame sent) ? sent : null;
        }
    }

    /// <summary>
    /// True when a frame of the link <paramref name="local"/> to <paramref name="remote"/> was handed to the modem after the one tagged <paramref name="tag"/> and is still remembered (as for <see cref="SentFrameOf"/>).
    /// A frame the stack has queued but not yet handed to this port (held for a busy channel, say) is not seen; at worst the far end then gets the same RR twice, and a second RR with N(R) = V(A) changes nothing there.
    /// </summary>
    public bool SentOnLinkSince(long tag, string local, string remote)
    {
        lock (_gate)
        {
            foreach (long later in _sentOrder)
            {
                if (later > tag && _sentFrames.TryGetValue(later, out SentFrame sent) && sent.Local == local && sent.Remote == remote)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Sends a whole AX.25 frame as a datagram of protocol 0x00. The task's result is the modem's report of the transmission (its upper reply wait among it).</summary>
    public Task<TransmittedEvent?> TransmitReporting(byte[] frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        (LinkAddress To, LinkAddress From, SendPriority Priority) plan;
        if (Plan(frame) is { } read)
        {
            plan = read;
        }
        else if (_adaptive)
        {
            return Task.FromException<TransmittedEvent?>(new InvalidOperationException("frame addresses unreadable, not sent"));
        }
        else
        {
            // A modem with one fixed rate loses nothing by sending a frame it cannot read to everyone, as itself.
            string? callsign = Callsign;
            if (callsign is null)
            {
                return Task.FromException<TransmittedEvent?>(new ModemNoIdentityException("no callsign set, not sent"));
            }

            plan = (LinkAddress.Everyone, LinkAddress.FromAscii(callsign), SendPriority.Ordinary);
        }

        var done = new TaskCompletionSource<TransmittedEvent?>(TaskCreationOptions.RunContinuationsAsynchronously);
        long tag = Interlocked.Increment(ref _nextTag);
        // Without a first slot on air, jumping the modem's queue buys little and could reorder a link's frames: every frame goes ordinary, in the order given.
        SendPriority priority = _expeditedFirstSlot ? plan.Priority : SendPriority.Ordinary;

        // Registered before the call: the modem may report the datagram's fate as soon as it has released its lock.
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.FromException<TransmittedEvent?>(new InvalidOperationException("frame port closed"));
            }

            _outstanding.Add(tag, done);
            if (_remembersSent)
            {
                // Kept after the report of the transmission: a burst the far end could not decode is reported later, by tag.
                string? pair = Ax25Hops.PairKey(frame);
                LearnWidth(frame);
                bool? width = pair is not null && _linkWidth.TryGetValue(pair, out bool wide) ? wide : null;
                _sentKinds[tag] = Ax25Hops.Describe(frame, width);
                if (Ax25Hops.Identify(frame, width) is { } identified)
                {
                    _sentFrames[tag] = identified;
                }

                _sentOrder.Enqueue(tag);
                while (_sentOrder.Count > SentMemory)
                {
                    long old = _sentOrder.Dequeue();
                    _sentKinds.Remove(old);
                    _sentFrames.Remove(old);
                }
            }

            // AX.25 relies on frames arriving in the order they were sent. The modem sends an expedited datagram ahead of ordinary ones, so an acknowledgement sent after an I frame that is still queued
            // for the same station would arrive first, with an N(R) that the I frame then appears to take back: the receiver resets the link. An acknowledgement goes first only when nothing ordinary is ahead of it.
            if (priority == SendPriority.Expedited && _ordinaryAhead.TryGetValue(plan.To, out int ahead) && ahead > 0)
            {
                priority = SendPriority.Ordinary;
            }

            if (priority == SendPriority.Ordinary)
            {
                _ordinaryTo[tag] = plan.To;
                _ordinaryAhead[plan.To] = _ordinaryAhead.GetValueOrDefault(plan.To) + 1;
            }
        }

        SendResult result;
        try
        {
            result = _modem.Send(frame, plan.To, plan.From, LinkProtocol.Ax25Frame, new HostTag(tag), reportWanted: false, priority);
        }
        catch (ArgumentException e)
        {
            // A modem may reject bad arguments (an empty datagram or a bad address, say): report that as a failed send with the library's one-line message and the caught exception as the inner one.
            Forget(tag);
            return Task.FromException<TransmittedEvent?>(new InvalidOperationException(OneLine(e), e));
        }
        catch
        {
            Forget(tag);
            throw;
        }

        if (result != SendResult.Accepted)
        {
            Forget(tag);
            if (result == SendResult.NoIdentity)
            {
                return Task.FromException<TransmittedEvent?>(new ModemNoIdentityException(Refusal(result, plan.To)));
            }

            return Task.FromException<TransmittedEvent?>(new InvalidOperationException(Refusal(result, plan.To)));
        }

        return done.Task;
    }

    private string Refusal(SendResult result, LinkAddress to) => result switch
    {
        SendResult.NoIdentity => "no callsign set, not sent",
        SendResult.QueueFull => $"queue to {Name(to)} full, not sent",
        SendResult.TooLarge => $"frame too large for one burst to {Name(to)} now{RoomNote(to)}, not sent",
        _ => $"refused ({result}), not sent",
    };

    private string RoomNote(LinkAddress to)
    {
        foreach (LinkStateEvent state in _modem.Snapshot())
        {
            if (state.Address.Equals(to))
            {
                return $" ({state.DatagramRoom} bytes room)";
            }
        }

        return string.Empty;
    }

    private static string Name(LinkAddress address) => address.IsEveryone ? "everyone" : System.Text.Encoding.ASCII.GetString(address.Bytes);

    private static string OneLine(ArgumentException exception)
    {
        string message = exception.Message;
        if (exception.ParamName is not null)
        {
            string suffix = $" (Parameter '{exception.ParamName}')";
            if (message.EndsWith(suffix, StringComparison.Ordinal))
            {
                message = message[..^suffix.Length];
            }
        }

        return message;
    }

    private void Forget(long tag)
    {
        lock (_gate)
        {
            _outstanding.Remove(tag);
            ReleaseOrdinary(tag);
        }
    }

    private TaskCompletionSource<TransmittedEvent?>? Take(long tag)
    {
        lock (_gate)
        {
            ReleaseOrdinary(tag);
            return _outstanding.Remove(tag, out TaskCompletionSource<TransmittedEvent?>? done) ? done : null;
        }
    }

    /// <summary>Under the gate: an ordinary frame is no longer ahead of the acknowledgements that follow it.</summary>
    private void ReleaseOrdinary(long tag)
    {
        if (_ordinaryTo.Remove(tag, out LinkAddress to) && _ordinaryAhead.TryGetValue(to, out int count))
        {
            if (count <= 1)
            {
                _ordinaryAhead.Remove(to);
            }
            else
            {
                _ordinaryAhead[to] = count - 1;
            }
        }
    }

    // The three handlers run on the modem's thread inside its lock: no modem calls, no caller's code except async continuations or the FrameReceived event in the modem's own Received handler.
    private void OnTransmitted(TransmittedEvent e) => Take(e.Tag.Value)?.TrySetResult(e);

    private void OnDropped(DroppedEvent e) => Take(e.Tag.Value)?.TrySetException(new InvalidOperationException(e.Reason switch
    {
        DropReason.Cancelled => "frame cancelled before it was sent",
        DropReason.Expired => "frame expired in the queue",
        DropReason.NoLongerFits => "frame no longer fits one burst at the link's present format",
        DropReason.LinkClosed => "frame dropped: modem closed",
        _ => $"frame dropped ({e.Reason})",
    }));

    /// <summary>
    /// Under the gate: what a call, an answer or a refusal seen in either direction says about a link's control-field width. A SABME or SABM names the width it asks for; a UA makes it the link's; a DM
    /// leaves the link's width unknown until the next call is answered. Only kept for a modem that reports undecoded bursts, which is all that reads it.
    /// </summary>
    private void LearnWidth(byte[] frame)
    {
        if (Ax25Hops.LinkEvidence(frame) is not var (pair, type))
        {
            return;
        }

        if (_pendingWidth.Count + _linkWidth.Count > 512)
        {
            _pendingWidth.Clear();
            _linkWidth.Clear();
        }

        switch (type)
        {
            case Packet.Ax25.Ax25FrameType.Sabme:
                _pendingWidth[pair] = true;
                break;
            case Packet.Ax25.Ax25FrameType.Sabm:
                _pendingWidth[pair] = false;
                break;
            case Packet.Ax25.Ax25FrameType.Ua when _pendingWidth.Remove(pair, out bool wide):
                _linkWidth[pair] = wide;
                break;
            case Packet.Ax25.Ax25FrameType.Dm:
                _pendingWidth.Remove(pair);
                _linkWidth.Remove(pair);
                break;
        }
    }

    private void OnReceived(ReceivedEvent e)
    {
        if (e.Protocol != LinkProtocol.Ax25Frame)
        {
            Interlocked.Increment(ref _nonAx25);
            NonAx25Counted?.Invoke();
            return;
        }

        byte[] frame = e.Datagram.ToArray();
        if (_remembersSent)
        {
            lock (_gate)
            {
                LearnWidth(frame);
            }
        }

        FrameReceived?.Invoke(frame);
    }

    /// <summary>Stops listening to the modem and faults every frame still waiting to go. Safe to call twice.</summary>
    public void Dispose()
    {
        TaskCompletionSource<TransmittedEvent?>[] pending;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pending = [.. _outstanding.Values];
            _outstanding.Clear();
            _ordinaryTo.Clear();
            _ordinaryAhead.Clear();
        }

        _modem.Received -= _onReceived;
        _modem.Transmitted -= _onTransmitted;
        _modem.Dropped -= _onDropped;
        foreach (TaskCompletionSource<TransmittedEvent?> done in pending)
        {
            done.TrySetException(new InvalidOperationException("frame port closed"));
        }
    }
}
