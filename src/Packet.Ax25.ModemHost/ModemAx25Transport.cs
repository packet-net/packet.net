using System.Runtime.CompilerServices;
using Packet.Ax25.Transport;
using Packet.ModemHost;
using FacetPathState = Packet.Ax25.Transport.LinkPathState;
using ModemPathState = Packet.ModemHost.LinkPathState;

namespace Packet.Ax25.ModemHost;

/// <summary>
/// The AX.25 stack's view of a modem's frame port: <see cref="IAx25Transport"/> to send and receive whole frames, <see cref="ITxCompletionTransport"/> so that the stack starts its acknowledgement timer from
/// <c>Transmitted</c> (a frame can wait a long time for a busy channel) and not from the moment it handed the frame over, and <see cref="ILinkAdvisor"/> so that the stack holds its timers while the channel is busy
/// or a burst is still being decoded, and acknowledges when a burst has finished, and advises on each peer's link; each only as far as the modem states it (see the capabilities remark). No carrier sense is offered: the station does its own.
/// </summary>
/// <remarks>
/// <para><b>Capabilities.</b> The modem's own statement (<see cref="IPacketModem.Capabilities"/>, read once when this is made) decides what is followed. <see cref="Busy"/>, the bracket and <see cref="BurstFinished"/> below apply only
/// when it states <c>ReceivingBracket</c>, and the channel's busy only when it states <c>ChannelBusy</c>; an event the modem says it never raises is not subscribed to. The one outstanding copy applies only when it states
/// <c>ExactTransmitted</c> (<see cref="OffersCompletion"/>), and a completion carries a reply wait only when it states <c>ReplyWait</c>. A link state becomes advice only when it states <c>Adaptive</c>, and never when its knowledge is <c>Configured</c>.</para>
/// <para><b>One outstanding copy (with ExactTransmitted).</b> The stack can retransmit a frame while its first copy is still queued in the modem. A frame whose bytes equal one still outstanding is not sent again: its task completes
/// when the original's does, with the same outcome, and no second datagram is queued.</para>
/// <para><b>At rest.</b> A bench has to know when the stack has no work in hand, so that it moves the clock and feeds audio only then. <see cref="AtRest"/> says so from what this class sees of the three places the stack hands
/// work across a thread: frames in (queued here inside the modem's Received handler, then taken by the stack's pump), and completions out (the modem's report, then a continuation here, which completes the task the stack awaits
/// inline). Everything else the stack does is synchronous on the thread that gave it the event.</para>
/// <para><b>Busy.</b> <see cref="Busy"/> is on while the host's channel is busy, or from the header of a received burst (<see cref="IPacketModem.Receiving"/>) until the stack has been through every frame that burst
/// carried. The modem raises each frame (<see cref="IPacketModem.Received"/>) and then its close of the burst (<see cref="IPacketModem.BurstFinished"/>) on its own thread inside its lock; the frames are queued here by then
/// but the stack may not have been through them, so the close is not passed on there: the transport notes how many frames the modem had handed up, and when that many are consumed the <see cref="ReceiveAsync"/> loop drops the bracket from <see cref="Busy"/>,
/// raises <see cref="BusyChanged"/> and then <see cref="BurstFinished"/>, on the stack's own thread, between frames. An acknowledgement the stack sends from that event therefore follows the burst's frames, and a timer held for
/// the burst resumes only after them.</para>
/// <para><b>The bound.</b> A burst that never closes in band (a stack that has stopped reading, a host that lost the close) must not hold the stack's timers for ever. Each bracket carries a deadline, the burst's stated end plus
/// <see cref="DecodeLimit"/> on the transport's clock; the latest of those is the bound. When it passes, every bracket still held is dropped, <see cref="Busy"/> falls, one warning is raised, and a late close from the host
/// for a dropped bracket is ignored. The stack's own acknowledgement timer then does what the burst's close would have done.</para>
/// </remarks>
public sealed partial class ModemAx25Transport : ITxCompletionTransport, ILinkAdvisor
{
    /// <summary>
    /// How long past a burst's stated end the stack is given to have decoded it and been through its frames before its bracket is dropped. Several times the worst Pi 4 receive measured (3.2 s, a failing burst, library 0.6.2).
    /// </summary>
    public static readonly TimeSpan DecodeLimit = TimeSpan.FromSeconds(15);

    private readonly ModemFramePort _port;
    private readonly IPacketModem _modem;
    private readonly TimeProvider _time;
    private readonly bool _exactTransmitted;
    private readonly bool _replyWait;
    private readonly bool _followsChannelBusy;
    private readonly bool _followsBrackets;
    private readonly bool _adaptive;
    private readonly bool _reportsBurstNotDecoded;
    private readonly IModemLifetime? _lifetime;
    private readonly Action _onClosed;
    private bool _closed;
    private IAx25Transport? _view;
    private readonly Lock _gate = new();
    private readonly Lock _timerGate = new();
    private readonly Queue<Ax25InboundFrame> _queue = [];
    private readonly Dictionary<string, Outstanding> _outstanding = [];
    private readonly Action<byte[]> _onFrame;
    private readonly Action<ReceivedEvent> _onHostReceived;
    private readonly Action<TransmittedEvent> _onTransmitted;
    private readonly Action<DroppedEvent> _onDropped;
    private readonly Action<ChannelBusyEvent> _onChannelBusy;
    private readonly Action<ReceivingEvent> _onReceiving;
    private readonly Action<BurstFinishedEvent> _onBurstFinished;
    private readonly Action<LinkStateEvent> _onLinkState;
    private readonly Action<BurstNotDecodedEvent> _onBurstNotDecoded;
    private readonly HashSet<long> _reportedTags = [];
    private readonly Queue<long> _reportedOrder = [];
    private readonly Queue<PendingClose> _closes = [];
    private readonly Queue<PendingNotice> _notices = [];
    private readonly Dictionary<string, long> _actedThrough = [];
    private readonly Dictionary<uint, LinkAdvice> _advice = [];
    private readonly ITimer _bound;
    private bool _channelBusy;
    private int _brackets;
    private readonly List<(long Seq, LinkAddress From)> _open = [];
    private long _nextSeq;
    private long _unrepeatable;
    private long _droppedThrough = -1;
    private DateTimeOffset? _deadline;
    private bool _busyRaised;
    private TaskCompletionSource? _waiter;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _heardByHost;
    private long _consumed;
    private long _reportedByModem;
    private long _completed;
    private bool _parked;
    private bool _started;
    private bool _disposed;

    /// <param name="port">The frame port, attached to <paramref name="modem"/>.</param>
    /// <param name="modem">The modem the port was made over.</param>
    /// <param name="time">The clock a frame's receive and completion times are read from.</param>
    public ModemAx25Transport(ModemFramePort port, IPacketModem modem, TimeProvider time)
    {
        _port = port;
        _modem = modem;
        _time = time;
        ModemCapabilities stated = modem.Capabilities;
        _exactTransmitted = stated.ExactTransmitted;
        _replyWait = stated.ReplyWait;
        _followsChannelBusy = stated.ChannelBusy;
        _followsBrackets = stated.ReceivingBracket;
        _adaptive = stated.Adaptive;
        _reportsBurstNotDecoded = stated.BurstNotDecoded;
        _lifetime = modem as IModemLifetime;
        _onClosed = OnClosed;
        _onFrame = OnFrame;
        _onHostReceived = OnHostReceived;
        _onTransmitted = _ => Count(ref _reportedByModem);
        _onDropped = _ => Count(ref _reportedByModem);
        _onChannelBusy = OnChannelBusy;
        _onReceiving = OnReceiving;
        _onBurstFinished = OnBurstFinished;
        _onLinkState = OnLinkState;
        _onBurstNotDecoded = OnBurstNotDecoded;
        _bound = time.CreateTimer(_ => OnBound(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        // One copy of what the host already knows, taken here and not from a handler, so that advice is there for a peer the station learned before this was made.
        foreach (LinkStateEvent state in modem.Snapshot())
        {
            if (Advise(state) is { } known && _adaptive)
            {
                _advice.TryAdd(LinkAddress.FromAscii(known.Peer).Key, known);
            }
        }

        port.FrameReceived += _onFrame;
        modem.Received += _onHostReceived;
        modem.Transmitted += _onTransmitted;
        modem.Dropped += _onDropped;
        modem.LinkState += _onLinkState;

        // An event the modem says it never raises is not subscribed to.
        if (_lifetime is { } lifetime)
        {
            lifetime.Closed += _onClosed;
            if (lifetime.IsClosed)
            {
                // Under the gate and never a plain store: a Closed raised since the subscription must not be overwritten.
                lock (_gate)
                {
                    _closed = true;
                }
            }
        }

        if (_followsChannelBusy)
        {
            modem.ChannelBusy += _onChannelBusy;
        }

        if (_followsBrackets)
        {
            modem.Receiving += _onReceiving;
            modem.BurstFinished += _onBurstFinished;
        }

        if (_reportsBurstNotDecoded)
        {
            modem.BurstNotDecoded += _onBurstNotDecoded;
        }
    }

    /// <summary>
    /// True when the modem reports a frame transmitted when it has left the transmitter, so that a completion is a real end of transmission to start the stack's acknowledgement timer from. False: the modem
    /// reports on write, and the stack is better served by its own timers.
    /// </summary>
    public bool OffersCompletion => _exactTransmitted;

    /// <summary>
    /// True when the stack has something to be advised by: the modem brackets received bursts, or states its channel busy, or is adaptive (its link states describe a real path). False: no advice is offered and
    /// the stack runs on its own timers.
    /// </summary>
    public bool OffersAdvice => _followsBrackets || _followsChannelBusy || _adaptive;

    /// <summary>True once a modem that can say so (<see cref="IModemLifetime"/>) has closed. A modem without it never does.</summary>
    public bool IsClosed
    {
        get
        {
            lock (_gate)
            {
                return _closed;
            }
        }
    }

    /// <summary>
    /// What to hand the AX.25 stack: this transport when it offers both completion and advice, otherwise a view that forwards only what is offered. The stack probes the object it is given with <c>is</c>
    /// for each facet, so a modem that states neither is not given a completion it cannot honour or advice it cannot give.
    /// </summary>
    public IAx25Transport ForStack()
    {
        lock (_gate)
        {
            return _view ??= (OffersCompletion, OffersAdvice) switch
            {
                (true, true) => this,
                (true, false) => new CompletionView(this),
                (false, true) => new AdviceView(this),
                _ => new PlainView(this),
            };
        }
    }

    /// <inheritdoc />
    public bool Busy
    {
        get
        {
            lock (_gate)
            {
                return BusyLevel();
            }
        }
    }

    /// <inheritdoc />
    public event Action? BusyChanged;

    /// <inheritdoc />
    public event Action<LinkBurstFinished>? BurstFinished;

    /// <inheritdoc />
    public event Action<LinkAdvice>? AdviceChanged;

    /// <summary>Raised, with a plain line, when the bound released brackets the stack never closed. Raised on the thread of the clock's timer.</summary>
    public event Action<string>? Warning;

    /// <inheritdoc />
    public LinkAdvice? AdviceFor(string peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        uint key;
        try
        {
            key = LinkAddress.FromAscii(peer.ToUpperInvariant()).Key;
        }
        catch (ArgumentException)
        {
            return null;
        }

        lock (_gate)
        {
            return _advice.TryGetValue(key, out LinkAdvice advice) ? advice : null;
        }
    }

    /// <summary>
    /// True when the stack has nothing in hand that this class can see: every frame the modem handed up has been through the stack's pump, the pump is waiting for the next, and every report of a transmission has
    /// been turned into the completion the stack was waiting for. Frames still waiting in the modem for the air are not the stack's work.
    /// </summary>
    public bool AtRest
    {
        get
        {
            lock (_gate)
            {
                return _started && _parked && _queue.Count == 0 && _closes.Count == 0 && _notices.Count == 0
                    && _heardByHost == _consumed
                    && _reportedByModem == _completed;
            }
        }
    }

    /// <summary>
    /// True when the stack is <see cref="AtRest"/> and nothing it handed over is still waiting for the air: every frame has been transmitted or refused. A program about to stop its transmitter looks at this
    /// first, so that a reply the stack has just queued (a UA to a DISC) is not lost.
    /// </summary>
    public bool Idle
    {
        get
        {
            lock (_gate)
            {
                return _outstanding.Count == 0 && AtRest;
            }
        }
    }

    /// <summary>Raised, with a plain reason, each time the modem refuses or drops a frame the stack sent (queue full, too big, address lost). Raised wherever the task fails; the stack's own recovery is left alone.</summary>
    public event Action<string>? Refused;

    /// <summary>
    /// Raised, with a plain line, when the modem says a burst this station sent was heard and not decoded (only a modem that states <c>BurstNotDecoded</c>): the link, and what the burst carried
    /// (<c>I N(S)=3</c>, <c>RR N(R)=5</c>, <c>other UA</c>) or <c>unknown tags</c> when the transport no longer knows them; a report for tags already reported ends <c>(repeat report)</c>. What was done about it is said by <see cref="BurstNotDecodedActed"/>.
    /// Raised on the modem's thread inside its lock: return promptly.
    /// </summary>
    public event Action<string>? BurstNotDecodedReported;

    /// <summary>
    /// Raised, with a plain line, once for each <see cref="BurstNotDecodedReported"/> report, saying what was done about it: <c>T1 expired early</c>, <c>RR sent again</c>, or <c>log only: </c> and the reason (unknown tags, a
    /// repeat report, no I frame in the burst, a link width not known, a report older than one already acted on, a newer frame sent to the link since a lost supervisory one, or whatever the stack said). Raised on the modem's thread inside its lock when the transport itself decides nothing is to
    /// be done, otherwise on the stack's thread after the stack has judged it.
    /// </summary>
    public event Action<string>? BurstNotDecodedActed;

    /// <inheritdoc />
    public event Action<LinkBurstNotDecoded>? BurstNotDecoded;

    /// <summary>For a failing test: the counts <see cref="AtRest"/> reads.</summary>
    public string Describe()
    {
        lock (_gate)
        {
            return $"started={_started} parked={_parked} queued={_queue.Count} closes={_closes.Count} brackets={_brackets} heardByHost={_heardByHost} consumed={_consumed} reported={_reportedByModem} completed={_completed} outstanding={_outstanding.Count}";
        }
    }

    /// <summary>The signal for the next change of anything <see cref="AtRest"/> reads. Take it before looking, never after.</summary>
    public Task Changed()
    {
        lock (_gate)
        {
            return _changed.Task;
        }
    }

    /// <summary>Frames handed to the stack and finished with.</summary>
    public long FramesConsumed
    {
        get
        {
            lock (_gate)
            {
                return _consumed;
            }
        }
    }

    /// <inheritdoc />
    public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
    {
        if (IsClosed)
        {
            return Task.FromException(new InvalidOperationException("modem closed"));
        }

        Submit(ax25.ToArray(), wait: null);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (IsClosed)
        {
            return Task.FromException<TxCompletion>(new InvalidOperationException("modem closed"));
        }

        // A task from a source whose continuations run where it is completed: the stack's re-arm of its acknowledgement timer then runs before this class counts the completion.
        var wait = new Waiter(_time.GetUtcNow());
        Submit(ax25.ToArray(), wait);
        return wait.Source.Task;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Ax25InboundFrame frame = default;
            PendingClose close = default;
            PendingNotice notice = default;
            bool noticing = false;
            long actedThrough = 0;
            bool closing = false;
            bool ended = false;
            TaskCompletionSource? wait = null;
            lock (_gate)
            {
                _started = true;
                if (_closes.Count > 0 && _closes.Peek().Target <= _consumed)
                {
                    // Every frame the host had handed up when the burst closed has been through the stack: the burst's close is due, ahead of whatever later burst is queued behind it.
                    close = _closes.Dequeue();
                    closing = true;
                    _parked = false;
                    _brackets--;
                    if (_brackets == 0)
                    {
                        _deadline = null;
                    }
                }
                else if (_queue.Count > 0)
                {
                    frame = _queue.Dequeue();
                    _parked = false;
                }
                else if (_notices.Count > 0)
                {
                    // Last in line: every frame the modem handed up, an acknowledgement among them, has been through the stack, so what the report is about is judged against the link as it now is.
                    notice = _notices.Dequeue();
                    noticing = true;
                    _parked = false;
                    _actedThrough.TryGetValue(notice.Key, out actedThrough);
                }
                else if (_closed)
                {
                    ended = true;
                    _parked = true;
                }
                else
                {
                    wait = _waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _parked = true;
                }
            }

            if (ended)
            {
                // The modem has closed and every frame it handed up has been through the stack: the stream ends, and the node's reconnect can begin.
                Signal();
                yield break;
            }

            if (closing)
            {
                SyncBound();
                RaiseBusyIfChanged();
                Raise(() => BurstFinished?.Invoke(new LinkBurstFinished(close.From, close.Decoded)));
                Signal();
                continue;
            }

            if (noticing)
            {
                PassOn(notice, actedThrough);
                Signal();
                continue;
            }

            if (wait is not null)
            {
                Signal();
                bool stopped = false;
                try
                {
                    await wait.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    stopped = true;
                }

                if (stopped)
                {
                    yield break;
                }

                continue;
            }

            yield return frame;

            // The stack has come back for the next: it has finished with this one, its whole reaction included.
            lock (_gate)
            {
                _consumed++;
            }

            Signal();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? waiter;
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            waiter = _waiter;
        }

        _port.FrameReceived -= _onFrame;
        _modem.Received -= _onHostReceived;
        _modem.Transmitted -= _onTransmitted;
        _modem.Dropped -= _onDropped;
        if (_lifetime is { } closing)
        {
            closing.Closed -= _onClosed;
        }

        if (_followsChannelBusy)
        {
            _modem.ChannelBusy -= _onChannelBusy;
        }

        if (_followsBrackets)
        {
            _modem.Receiving -= _onReceiving;
            _modem.BurstFinished -= _onBurstFinished;
        }

        if (_reportsBurstNotDecoded)
        {
            _modem.BurstNotDecoded -= _onBurstNotDecoded;
        }

        _modem.LinkState -= _onLinkState;
        _bound.Dispose();
        waiter?.TrySetException(new OperationCanceledException());
        return ValueTask.CompletedTask;
    }

    private bool BusyLevel() => _channelBusy || _brackets > 0;

    private void RaiseBusyIfChanged()
    {
        bool changed;
        lock (_gate)
        {
            bool level = BusyLevel();
            changed = level != _busyRaised;
            _busyRaised = level;
        }

        if (changed)
        {
            Raise(() => BusyChanged?.Invoke());
        }
    }

    /// <summary>Runs a handler of one of the facet's events. A handler's fault must not reach the host's receive thread or end the stack's pump.</summary>
    private static void Raise(Action raise)
    {
        try
        {
            raise();
        }
        catch (Exception)
        {
            // The consumer's own fault: the facet has nothing to say about it.
        }
    }

    private void OnClosed()
    {
        TaskCompletionSource? waiter;
        Waiter[] stranded;
        lock (_gate)
        {
            _closed = true;
            waiter = _waiter;
            _waiter = null;

            // A modem that has closed may never report on what it was holding: the sends still waiting for a report end here.
            stranded = [.. _outstanding.Values.SelectMany(o => o.Waiters)];
            _outstanding.Clear();
        }

        foreach (Waiter lost in stranded)
        {
            lost.Source.TrySetException(new InvalidOperationException("modem closed"));
        }

        waiter?.TrySetResult();
        Signal();
    }

    private void OnChannelBusy(ChannelBusyEvent e)
    {
        // Raised on the receive thread inside the host's lock: no host calls.
        lock (_gate)
        {
            _channelBusy = e.Busy;
        }

        RaiseBusyIfChanged();
    }

    private void OnReceiving(ReceivingEvent e)
    {
        // The modem's own clock is read under the modem's lock, which this thread already holds: the interface allows NowSeconds inside a handler.
        double behind = Math.Max(0, e.ExpectedEndSeconds - _modem.NowSeconds);
        lock (_gate)
        {
            DateTimeOffset deadline = _time.GetUtcNow() + TimeSpan.FromSeconds(behind) + DecodeLimit;
            _brackets++;
            _open.Add((_nextSeq++, e.From));
            _deadline = _deadline is { } latest && latest > deadline ? latest : deadline;
        }

        SyncBound();
        RaiseBusyIfChanged();
    }

    private void OnBurstFinished(BurstFinishedEvent e)
    {
        // Inside the modem's lock, after the burst's frames were queued here but perhaps before the stack has been through them: note how many the modem has handed up, and let the ReceiveAsync loop close the bracket when the stack is through them.
        TaskCompletionSource? waiter;
        lock (_gate)
        {
            // A close belongs to the oldest open bracket of the same sender. One the bound has dropped is ignored; a burst opened after the bound has a later number and is never mistaken for it.
            int at = _open.FindIndex(o => o.From.Equals(e.From));
            if (at < 0)
            {
                return;
            }

            long seq = _open[at].Seq;
            _open.RemoveAt(at);
            if (seq <= _droppedThrough)
            {
                return;
            }

            string? from = e.From.IsEveryone || e.From.IsKeyOnly || e.From.IsEmpty ? null : System.Text.Encoding.ASCII.GetString(e.From.Bytes);
            _closes.Enqueue(new PendingClose(_heardByHost, from, e.Decoded));
            waiter = _waiter;
            _waiter = null;
            _parked = false;
        }

        waiter?.TrySetResult();
        Signal();
    }

    private void OnBurstNotDecoded(BurstNotDecodedEvent e)
    {
        // Inside the modem's lock: read only this class's and the port's own state, and say the line. What the stack is to be told is queued for its own thread (see ReceiveAsync).
        var kinds = new List<string>();
        var sent = new List<(long Tag, SentFrame Frame)>();
        int unknown = 0;
        bool repeat = e.Tags.Count > 0;
        string? reason = null;
        TaskCompletionSource? waiter = null;
        lock (_gate)
        {
            foreach (HostTag tag in e.Tags)
            {
                if (_port.SentKind(tag.Value) is { } kind)
                {
                    kinds.Add(kind);
                    if (_port.SentFrameOf(tag.Value) is { } frame)
                    {
                        sent.Add((tag.Value, frame));
                    }
                }
                else
                {
                    unknown++;
                }

                if (_reportedTags.Add(tag.Value))
                {
                    repeat = false;
                    _reportedOrder.Enqueue(tag.Value);
                    while (_reportedOrder.Count > ModemFramePort.SentMemory)
                    {
                        _reportedTags.Remove(_reportedOrder.Dequeue());
                    }
                }
            }

            if (kinds.Count == 0)
            {
                reason = e.Tags.Count == 0 ? "no tags" : "unknown tags";
            }
            else if (repeat)
            {
                reason = "repeat report";
            }
            else
            {
                // A link's I frames go to the stack with their N(S). A link with no I frame in the burst goes with its supervisory frames, when the burst held nothing else of that link: the stack judges whether
                // the lost frame still says what the link says now (an RR it can send again). Anything else of a link, a UA say, is the tables' to repeat on their own timers.
                reason = "no I frame in the burst";
                bool queued = false;
                foreach (var link in sent.GroupBy(s => (s.Frame.Local, s.Frame.Remote)))
                {
                    var frames = link.Where(s => s.Frame.IsI).ToList();
                    bool supervisoryOnly = frames.Count == 0;
                    if (supervisoryOnly)
                    {
                        if (!link.All(s => s.Frame.IsSupervisory))
                        {
                            continue;
                        }

                        if (unknown > 0)
                        {
                            // The tags the transport no longer knows may have been I frames of this link: what the burst said cannot be told.
                            reason = queued ? null : "unknown tags beside the supervisory frames";
                            continue;
                        }

                        frames = [.. link];
                        if (frames.Any(s => s.Frame.Supervisory is null || s.Frame.Extended is null))
                        {
                            reason = queued ? null : "link width not known";
                            continue;
                        }
                    }
                    else if (frames.Any(s => s.Frame.SendNumber is null || s.Frame.Extended is null))
                    {
                        reason = queued ? null : "link width not known";
                        continue;
                    }

                    LinkBurstNotDecoded notice = supervisoryOnly
                        ? new LinkBurstNotDecoded(link.Key.Local, link.Key.Remote, frames[0].Frame.Extended!.Value, [])
                        {
                            SupervisoryFrames = [.. frames.Select(s => s.Frame.Supervisory!.Value)],
                        }
                        : new LinkBurstNotDecoded(link.Key.Local, link.Key.Remote, frames[0].Frame.Extended!.Value, [.. frames.Select(s => s.Frame.SendNumber!.Value)]);
                    _notices.Enqueue(new PendingNotice(notice, $"{link.Key.Local}|{link.Key.Remote}", link.Max(s => s.Tag)));
                    reason = null;
                    queued = true;
                }

                if (queued)
                {
                    while (_notices.Count > ModemFramePort.SentMemory)
                    {
                        _notices.Dequeue();
                    }

                    waiter = _waiter;
                    _waiter = null;
                    _parked = false;
                }
            }
        }

        string to = e.Address.IsEveryone ? "everyone" : System.Text.Encoding.ASCII.GetString(e.Address.Bytes);
        string what = (kinds.Count, unknown) switch
        {
            (0, 0) => "no tags",
            (0, _) => "unknown tags",
            (_, 0) => string.Join(", ", kinds),
            _ => $"{string.Join(", ", kinds)}, {unknown} unknown",
        };
        Raise(() => BurstNotDecodedReported?.Invoke($"burst to {to} not decoded: {what}{(repeat ? " (repeat report)" : string.Empty)}"));
        if (reason is not null)
        {
            Raise(() => BurstNotDecodedActed?.Invoke($"burst to {to} not decoded: log only: {reason}"));
        }

        waiter?.TrySetResult();
        Signal();
    }

    // On the stack's thread, between frames. A report whose frames were all sent before the last one acted on is covered by what the stack then resent, so only a burst sent since can ask for more.
    private void PassOn(PendingNotice pending, long actedThrough)
    {
        LinkBurstNotDecoded notice = pending.Notice;
        if (pending.MaxTag <= actedThrough)
        {
            notice.Outcome = "log only: report older than one already acted on";
        }
        else if (notice.SendNumbers.Count == 0 && _port.SentOnLinkSince(pending.MaxTag, notice.Local, notice.Remote))
        {
            // A lost supervisory frame is only worth sending again while it is the link's latest word: any frame of the link sent since carries a newer N(R), or resets the link.
            notice.Outcome = "log only: a newer frame went to the link since";
        }
        else
        {
            long sentThrough = _port.LastTag;
            Raise(() => BurstNotDecoded?.Invoke(notice));
            notice.Outcome ??= "log only: nothing on the stack acts on it";
            if (notice.Acted)
            {
                lock (_gate)
                {
                    _actedThrough[pending.Key] = sentThrough;
                }
            }
        }

        Raise(() => BurstNotDecodedActed?.Invoke($"burst to {notice.Remote} not decoded: {notice.Outcome}"));
    }

    private void OnBound()
    {
        int dropped;
        lock (_gate)
        {
            if (_brackets == 0 || _deadline is not { } deadline)
            {
                return;
            }

            if (_time.GetUtcNow() < deadline)
            {
                // Fired early by this clock (a tick clock and the wall clock disagree, or the wall clock stepped): point the timer at what is left, so busy cannot stay on.
                dropped = 0;
            }
            else
            {
                // The brackets still open will each close later, or never: their closes are ignored by sequence. A close already noted is dropped with the rest.
                dropped = _brackets;
                _droppedThrough = _nextSeq - 1;
                _closes.Clear();
                _brackets = 0;
                _deadline = null;
            }
        }

        if (dropped == 0)
        {
            SyncBound();
            return;
        }

        SyncBound();
        RaiseBusyIfChanged();
        Raise(() => Warning?.Invoke($"{dropped} received burst(s) not finished {DecodeLimit.TotalSeconds:0} s after their end: timers released, the acknowledgement timer will answer"));
        Signal();
    }

    /// <summary>Points the bound's timer at the latest deadline, or stops it when no bracket is held.</summary>
    private void SyncBound()
    {
        lock (_timerGate)
        {
            DateTimeOffset? deadline;
            lock (_gate)
            {
                deadline = _brackets > 0 ? _deadline : null;
            }

            _bound.Change(deadline is { } due ? TimeSpan.FromTicks(Math.Max(0, (due - _time.GetUtcNow()).Ticks)) : Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnLinkState(LinkStateEvent state)
    {
        if (!_adaptive || Advise(state) is not { } advice)
        {
            return;
        }

        bool changed;
        lock (_gate)
        {
            uint key = LinkAddress.FromAscii(advice.Peer).Key;
            changed = !_advice.TryGetValue(key, out LinkAdvice before) || before != advice;
            _advice[key] = advice;
        }

        if (changed)
        {
            Raise(() => AdviceChanged?.Invoke(advice));
        }
    }

    /// <summary>The facet's advice for what the station says about a link, or null for an address that names no peer (everyone, or a key with no call).</summary>
    private static LinkAdvice? Advise(LinkStateEvent state)
    {
        // A configured link state is one fixed answer per address, not something the modem learned: it is not advice.
        if (state.Knowledge == LinkKnowledge.Configured || state.Address.IsEveryone || state.Address.IsKeyOnly || state.Address.IsEmpty)
        {
            return null;
        }

        FacetPathState path = state.PathState switch
        {
            ModemPathState.Up => FacetPathState.Up,
            ModemPathState.BeingQueried => FacetPathState.BeingQueried,
            ModemPathState.Gone => FacetPathState.Gone,
            _ => state.Gone ? FacetPathState.Gone : FacetPathState.Unknown,
        };
        return new LinkAdvice(
            System.Text.Encoding.ASCII.GetString(state.Address.Bytes),
            state.Located,
            state.RateBitsPerSecond,
            state.RecommendedRateBitsPerSecond,
            state.DatagramRoom,
            state.BurstRoom,
            state.ReplyWaitTypicalSeconds,
            state.ReplyWaitUpperSeconds,
            path);
    }

    private readonly record struct PendingNotice(LinkBurstNotDecoded Notice, string Key, long MaxTag);

    private readonly record struct PendingClose(long Target, string? From, bool Decoded);

    private void OnHostReceived(ReceivedEvent e)
    {
        // Raised on the receive thread, inside the host's lock, before the audio call that carried the datagram returns: the count is up before anything can look.
        if (e.Protocol == LinkProtocol.Ax25Frame)
        {
            Count(ref _heardByHost);
        }
    }

    private void OnFrame(byte[] frame)
    {
        TaskCompletionSource? waiter;
        lock (_gate)
        {
            _queue.Enqueue(new Ax25InboundFrame(frame, 0, _time.GetUtcNow()));
            waiter = _waiter;
            _waiter = null;
            _parked = false;
        }

        waiter?.TrySetResult();
        Signal();
    }

    private void Count(ref long counter)
    {
        lock (_gate)
        {
            counter++;
        }

        Signal();
    }

    private void Signal()
    {
        TaskCompletionSource old;
        lock (_gate)
        {
            old = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        old.TrySetResult();
    }

    private void Submit(byte[] frame, Waiter? wait)
    {
        // One outstanding copy of a byte-equal frame is kept only when the modem's Transmitted is exact; otherwise every send is its own, under a key no other frame shares.
        string key = _exactTransmitted ? Convert.ToBase64String(frame) : $"#{Interlocked.Increment(ref _unrepeatable)}";
        lock (_gate)
        {
            if (_closed)
            {
                wait?.Source.TrySetException(new InvalidOperationException("modem closed"));
                return;
            }

            // A copy whose transmission the modem has already reported is not outstanding, even before its continuation below has removed it: a byte-equal frame sent now (an RR sent again, say) goes on
            // air again instead of being folded into one that has already gone.
            if (_outstanding.TryGetValue(key, out Outstanding? original) && original.Sent is not { IsCompleted: true })
            {
                if (wait is not null)
                {
                    original.Waiters.Add(wait);
                }

                return;
            }
        }

        // The port is called outside the gate: it takes the host's lock, which holds the gate in its handlers.
        Task<TransmittedEvent?> sent = _port.TransmitReporting(frame);
        bool refusedAtOnce = sent.IsCompleted;
        var entry = new Outstanding { Sent = sent };
        if (wait is not null)
        {
            entry.Waiters.Add(wait);
        }

        if (!refusedAtOnce)
        {
            bool closedMeanwhile;
            lock (_gate)
            {
                closedMeanwhile = _closed;
                if (!closedMeanwhile)
                {
                    _outstanding[key] = entry;
                }
            }

            if (closedMeanwhile)
            {
                // The modem closed between the send and this registration, and may never report: end the waiters now.
                foreach (Waiter lost in entry.Waiters)
                {
                    lost.Source.TrySetException(new InvalidOperationException("modem closed"));
                }
            }
        }

        _ = sent.ContinueWith(
            finished =>
            {
                Waiter[] waiters;
                lock (_gate)
                {
                    // Only this send's own entry: a byte-equal frame sent after this one went may have registered its own under the key.
                    if (_outstanding.TryGetValue(key, out Outstanding? registered) && registered == entry)
                    {
                        _outstanding.Remove(key);
                    }

                    waiters = [.. entry.Waiters];
                }

                DateTimeOffset now = _time.GetUtcNow();
                // Unwrap the task's AggregateException without discarding the failure's own inner exception.
                Exception? failure = finished.Exception?.InnerException;
                TimeSpan? replyWaitUpper = _replyWait && failure is null && finished.Result is { } report ? TimeSpan.FromSeconds(report.ReplyWaitUpperSeconds) : null;
                foreach (Waiter waiter in waiters)
                {
                    if (failure is null)
                    {
                        waiter.Source.TrySetResult(new TxCompletion(waiter.Queued, now) { ReplyWaitUpper = replyWaitUpper });
                    }
                    else
                    {
                        waiter.Source.TrySetException(failure);
                    }
                }

                if (failure is not null)
                {
                    Refused?.Invoke(failure.Message);
                }

                if (!refusedAtOnce)
                {
                    Count(ref _completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private sealed class Waiter(DateTimeOffset queued)
    {
        public DateTimeOffset Queued { get; } = queued;

        public TaskCompletionSource<TxCompletion> Source { get; } = new();
    }

    private sealed class Outstanding
    {
        public List<Waiter> Waiters { get; } = [];

        /// <summary>The port's report of the transmission; complete as soon as the modem has reported it.</summary>
        public Task? Sent { get; init; }
    }
}
