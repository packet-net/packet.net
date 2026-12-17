using Packet.Ax25.ModemHost;
using Packet.Ax25.Transport;
using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm;

/// <summary>
/// The AX.25 stack's view of the OFDM-FM frame port. The work is done by <see cref="ModemAx25Transport"/>
/// in Packet.Ax25.ModemHost; this class keeps the public surface programs already use and forwards
/// every member to it.
/// </summary>
public sealed class OfdmFmAx25Transport : ITxCompletionTransport, ILinkAdvisor
{
    private readonly ModemAx25Transport _transport;

    /// <inheritdoc cref="ModemAx25Transport.DecodeLimit"/>
    public static readonly TimeSpan DecodeLimit = ModemAx25Transport.DecodeLimit;

    /// <param name="port">The frame port, attached to <paramref name="modem"/>.</param>
    /// <param name="modem">The modem the port was made over.</param>
    /// <param name="time">The clock a frame's receive and completion times are read from.</param>
    public OfdmFmAx25Transport(OfdmFmFramePort port, IPacketModem modem, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(port);
        _transport = new ModemAx25Transport(port.Inner, modem, time);
    }

    /// <inheritdoc />
    public bool Busy => _transport.Busy;

    /// <inheritdoc />
    public event Action? BusyChanged
    {
        add => _transport.BusyChanged += value;
        remove => _transport.BusyChanged -= value;
    }

    /// <inheritdoc />
    public event Action<LinkBurstFinished>? BurstFinished
    {
        add => _transport.BurstFinished += value;
        remove => _transport.BurstFinished -= value;
    }

    /// <inheritdoc />
    public event Action<LinkAdvice>? AdviceChanged
    {
        add => _transport.AdviceChanged += value;
        remove => _transport.AdviceChanged -= value;
    }

    /// <inheritdoc cref="ModemAx25Transport.Warning"/>
    public event Action<string>? Warning
    {
        add => _transport.Warning += value;
        remove => _transport.Warning -= value;
    }

    /// <inheritdoc cref="ModemAx25Transport.Refused"/>
    public event Action<string>? Refused
    {
        add => _transport.Refused += value;
        remove => _transport.Refused -= value;
    }

    /// <inheritdoc />
    public LinkAdvice? AdviceFor(string peer) => _transport.AdviceFor(peer);

    /// <inheritdoc cref="ModemAx25Transport.AtRest"/>
    public bool AtRest => _transport.AtRest;

    /// <inheritdoc cref="ModemAx25Transport.Idle"/>
    public bool Idle => _transport.Idle;

    /// <inheritdoc cref="ModemAx25Transport.Describe"/>
    public string Describe() => _transport.Describe();

    /// <inheritdoc cref="ModemAx25Transport.Changed"/>
    public Task Changed() => _transport.Changed();

    /// <inheritdoc cref="ModemAx25Transport.FramesConsumed"/>
    public long FramesConsumed => _transport.FramesConsumed;

    /// <inheritdoc />
    public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) =>
        _transport.SendAsync(ax25, cancellationToken);

    /// <inheritdoc />
    public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        Task<TxCompletion> sent = _transport.SendAwaitingCompletionAsync(ax25, timeout, cancellationToken);

        // A refusal for want of a callsign is on the task when the call returns, and before 0.58 it was an OfdmFmNoIdentityException. Any other task is passed on as it is, so its continuations run where it is completed.
        if (sent.IsFaulted && sent.Exception!.InnerException is ModemNoIdentityException refusal)
        {
            return Task.FromException<TxCompletion>(new OfdmFmNoIdentityException(refusal.Message));
        }

        return sent;
    }

    /// <inheritdoc />
    public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default) =>
        _transport.ReceiveAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _transport.DisposeAsync();
}
