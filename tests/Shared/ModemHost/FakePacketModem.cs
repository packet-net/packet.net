using Packet.ModemHost;

namespace Packet.Ax25.OfdmFm.Tests.Support;

/// <summary>
/// An <see cref="IPacketModem"/> test double for the package's tests. The test raises every event,
/// reads the recorded calls in order, sets the modem's clock and the answers its methods return,
/// and reads the order in which handlers subscribed to <see cref="Transmitted"/>. It has no
/// threads and no clock of its own.
/// </summary>
public sealed class FakePacketModem : IPacketModem
{
    /// <summary>A recorded call to the modem, in the order it was made.</summary>
    public abstract record ModemCall;

    /// <summary>A recorded <see cref="SetIdentity"/> call and its answer.</summary>
    public sealed record SetIdentityCall(string Callsign, IdentityResult Result) : ModemCall;

    /// <summary>A recorded <see cref="Cancel(HostTag)"/> or <see cref="Cancel(LinkAddress)"/> call.</summary>
    public abstract record CancelCall : ModemCall;

    /// <summary>A recorded <see cref="Cancel(HostTag)"/> call and its answer.</summary>
    public sealed record CancelTagCall(HostTag Tag, int Result) : CancelCall;

    /// <summary>A recorded <see cref="Cancel(LinkAddress)"/> call and its answer.</summary>
    public sealed record CancelAddressCall(LinkAddress Address, int Result) : CancelCall;

    /// <summary>A recorded <see cref="Send"/> call and its answer. <paramref name="Datagram"/> is a copy of the bytes.</summary>
    public sealed record SendCall(
        byte[] Datagram,
        LinkAddress To,
        LinkAddress From,
        byte Protocol,
        HostTag Tag,
        bool ReportWanted,
        SendPriority Priority,
        SendResult Result) : ModemCall;

    private readonly List<ModemCall> calls = [];
    private readonly List<Action<TransmittedEvent>> transmittedSubscribers = [];
    private readonly List<Action<ChannelBusyEvent>> channelBusySubscribers = [];
    private readonly List<Action<BurstNotDecodedEvent>> burstNotDecodedSubscribers = [];
    private readonly List<Action<BurstFinishedEvent>> burstFinishedSubscribers = [];
    private readonly List<Action<ReceivingEvent>> receivingSubscribers = [];

    public ModemCapabilities Capabilities { get; set; } = ModemCapabilities.AdaptiveModem;

    public double NowSeconds { get; set; }

    /// <summary>The answer <see cref="Send"/> returns.</summary>
    public SendResult SendAnswer { get; set; } = SendResult.Accepted;

    /// <summary>When set, <see cref="Send"/> throws this instead of answering.</summary>
    public Exception? SendException { get; set; }

    /// <summary>The answer <see cref="SetIdentity"/> returns.</summary>
    public IdentityResult IdentityAnswer { get; set; } = IdentityResult.Accepted;

    /// <summary>The answer both <see cref="Cancel(HostTag)"/> and <see cref="Cancel(LinkAddress)"/> return.</summary>
    public int CancelAnswer { get; set; }

    /// <summary>The list <see cref="Snapshot"/> returns.</summary>
    public IReadOnlyList<LinkStateEvent> SnapshotResult { get; set; } = [];

    /// <summary>Every recorded <see cref="Send"/>, <see cref="Cancel(HostTag)"/>, <see cref="Cancel(LinkAddress)"/> and <see cref="SetIdentity"/> call, in order.</summary>
    public IReadOnlyList<ModemCall> Calls => calls;

    /// <summary>The recorded <see cref="Send"/> calls, in order.</summary>
    public IReadOnlyList<SendCall> Sends => [.. calls.OfType<SendCall>()];

    /// <summary>The recorded cancel calls, in order.</summary>
    public IReadOnlyList<CancelCall> Cancels => [.. calls.OfType<CancelCall>()];

    /// <summary>The recorded <see cref="SetIdentity"/> calls, in order.</summary>
    public IReadOnlyList<SetIdentityCall> Identities => [.. calls.OfType<SetIdentityCall>()];

    /// <summary>The handlers subscribed to <see cref="Transmitted"/>, in subscription order.</summary>
    public IReadOnlyList<Action<TransmittedEvent>> TransmittedSubscribers => transmittedSubscribers;

    /// <summary>How many handlers are subscribed to <see cref="Receiving"/>.</summary>
    public int ReceivingSubscriberCount => receivingSubscribers.Count;

    /// <summary>How many handlers are subscribed to <see cref="BurstFinished"/>.</summary>
    public int BurstFinishedSubscriberCount => burstFinishedSubscribers.Count;

    /// <summary>How many handlers are subscribed to <see cref="BurstNotDecoded"/>.</summary>
    public int BurstNotDecodedSubscriberCount => burstNotDecodedSubscribers.Count;

    /// <summary>How many handlers are subscribed to <see cref="ChannelBusy"/>.</summary>
    public int ChannelBusySubscriberCount => channelBusySubscribers.Count;

    public event Action<ReceivedEvent>? Received;

    public event Action<ReceivingEvent>? Receiving
    {
        add
        {
            if (value is not null)
            {
                receivingSubscribers.Add(value);
            }
        }

        remove
        {
            if (value is not null)
            {
                int index = receivingSubscribers.LastIndexOf(value);
                if (index >= 0)
                {
                    receivingSubscribers.RemoveAt(index);
                }
            }
        }
    }

    public event Action<BurstFinishedEvent>? BurstFinished
    {
        add
        {
            if (value is not null)
            {
                burstFinishedSubscribers.Add(value);
            }
        }

        remove
        {
            if (value is not null)
            {
                int index = burstFinishedSubscribers.LastIndexOf(value);
                if (index >= 0)
                {
                    burstFinishedSubscribers.RemoveAt(index);
                }
            }
        }
    }

    public event Action<TransmittedEvent>? Transmitted
    {
        add
        {
            if (value is not null)
            {
                transmittedSubscribers.Add(value);
            }
        }

        remove
        {
            if (value is not null)
            {
                int index = transmittedSubscribers.LastIndexOf(value);
                if (index >= 0)
                {
                    transmittedSubscribers.RemoveAt(index);
                }
            }
        }
    }

    public event Action<DroppedEvent>? Dropped;

    public event Action<LinkStateEvent>? LinkState;

    public event Action<ChannelBusyEvent>? ChannelBusy
    {
        add
        {
            if (value is not null)
            {
                channelBusySubscribers.Add(value);
            }
        }

        remove
        {
            if (value is not null)
            {
                int index = channelBusySubscribers.LastIndexOf(value);
                if (index >= 0)
                {
                    channelBusySubscribers.RemoveAt(index);
                }
            }
        }
    }

    public event Action<PathReportEvent>? PathReport;

    public event Action<BurstNotDecodedEvent>? BurstNotDecoded
    {
        add
        {
            if (value is not null)
            {
                burstNotDecodedSubscribers.Add(value);
            }
        }

        remove
        {
            if (value is not null)
            {
                int index = burstNotDecodedSubscribers.LastIndexOf(value);
                if (index >= 0)
                {
                    burstNotDecodedSubscribers.RemoveAt(index);
                }
            }
        }
    }

    public event Action<CongestionEvent>? Congestion;

    public event Action<ChannelOccupancyEvent>? ChannelOccupancyReported;

    public IdentityResult SetIdentity(string callsign)
    {
        IdentityResult result = IdentityAnswer;
        calls.Add(new SetIdentityCall(callsign, result));
        return result;
    }

    public SendResult Send(
        ReadOnlyMemory<byte> datagram,
        LinkAddress to,
        LinkAddress from,
        byte protocol,
        HostTag tag,
        bool reportWanted = false,
        SendPriority priority = SendPriority.Ordinary)
    {
        if (SendException is { } exception)
        {
            throw exception;
        }

        SendResult result = SendAnswer;
        calls.Add(new SendCall(datagram.ToArray(), to, from, protocol, tag, reportWanted, priority, result));
        return result;
    }

    public int Cancel(HostTag tag)
    {
        int result = CancelAnswer;
        calls.Add(new CancelTagCall(tag, result));
        return result;
    }

    public int Cancel(LinkAddress address)
    {
        int result = CancelAnswer;
        calls.Add(new CancelAddressCall(address, result));
        return result;
    }

    /// <summary>How many times <see cref="Snapshot"/> has been called.</summary>
    public int SnapshotCalls { get; private set; }

    public IReadOnlyList<LinkStateEvent> Snapshot()
    {
        SnapshotCalls++;
        return SnapshotResult;
    }

    public void RaiseReceived(ReceivedEvent e) => Received?.Invoke(e);

    public void RaiseReceiving(ReceivingEvent e)
    {
        foreach (Action<ReceivingEvent> subscriber in receivingSubscribers.ToArray())
        {
            subscriber(e);
        }
    }

    public void RaiseBurstFinished(BurstFinishedEvent e)
    {
        foreach (Action<BurstFinishedEvent> subscriber in burstFinishedSubscribers.ToArray())
        {
            subscriber(e);
        }
    }

    public void RaiseTransmitted(TransmittedEvent e)
    {
        foreach (Action<TransmittedEvent> subscriber in transmittedSubscribers.ToArray())
        {
            subscriber(e);
        }
    }

    public void RaiseDropped(DroppedEvent e) => Dropped?.Invoke(e);

    public void RaiseLinkState(LinkStateEvent e) => LinkState?.Invoke(e);

    public void RaiseChannelBusy(ChannelBusyEvent e)
    {
        foreach (Action<ChannelBusyEvent> subscriber in channelBusySubscribers.ToArray())
        {
            subscriber(e);
        }
    }

    public void RaisePathReport(PathReportEvent e) => PathReport?.Invoke(e);

    public void RaiseBurstNotDecoded(BurstNotDecodedEvent e)
    {
        foreach (Action<BurstNotDecodedEvent> handler in burstNotDecodedSubscribers.ToArray())
        {
            handler(e);
        }
    }

    public void RaiseCongestion(CongestionEvent e) => Congestion?.Invoke(e);

    public void RaiseChannelOccupancyReported(ChannelOccupancyEvent e) => ChannelOccupancyReported?.Invoke(e);
}
