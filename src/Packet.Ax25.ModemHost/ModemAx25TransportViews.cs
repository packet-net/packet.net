using Packet.Ax25.Transport;

namespace Packet.Ax25.ModemHost;

// What the stack is handed when the modem offers less than the whole transport. The stack decides what to do by probing the object with `is`, so a view is a class that implements exactly
// the facets on offer and forwards each member to the transport.

public sealed partial class ModemAx25Transport
{
    private abstract class View(ModemAx25Transport transport) : IAx25Transport
    {
        protected ModemAx25Transport Transport { get; } = transport;

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Transport.SendAsync(ax25, cancellationToken);

        public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default) => Transport.ReceiveAsync(cancellationToken);

        public ValueTask DisposeAsync() => Transport.DisposeAsync();
    }

    private sealed class CompletionView(ModemAx25Transport transport) : View(transport), ITxCompletionTransport
    {
        public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Transport.SendAwaitingCompletionAsync(ax25, timeout, cancellationToken);
    }

    private sealed class AdviceView(ModemAx25Transport transport) : View(transport), ILinkAdvisor
    {
        public bool Busy => Transport.Busy;

        public event Action? BusyChanged
        {
            add => Transport.BusyChanged += value;
            remove => Transport.BusyChanged -= value;
        }

        public event Action<LinkBurstFinished>? BurstFinished
        {
            add => Transport.BurstFinished += value;
            remove => Transport.BurstFinished -= value;
        }

        public event Action<LinkBurstNotDecoded>? BurstNotDecoded
        {
            add => Transport.BurstNotDecoded += value;
            remove => Transport.BurstNotDecoded -= value;
        }

        public event Action<LinkAdvice>? AdviceChanged
        {
            add => Transport.AdviceChanged += value;
            remove => Transport.AdviceChanged -= value;
        }

        public LinkAdvice? AdviceFor(string peer) => Transport.AdviceFor(peer);
    }

    private sealed class PlainView(ModemAx25Transport transport) : View(transport);
}
