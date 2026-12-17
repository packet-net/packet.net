namespace Packet.Kiss;

/// <summary>Settings for a <see cref="KissPacketModem"/>.</summary>
public sealed record KissPacketModemOptions
{
    /// <summary>Send in ACKMODE so a TNC's echo marks the end of each transmission. The driver must be an <c>ITxCompletionTransport</c>. This is one choice for the whole modem and makes <c>ExactTransmitted</c> true.</summary>
    public bool AckMode { get; init; }

    /// <summary>How long an ACKMODE write waits for its echo before the datagram is dropped as expired.</summary>
    public TimeSpan AckTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The channel rate the shim reports in its configured link state and uses for the airtime estimate.</summary>
    public double RateBitsPerSecond { get; init; } = 1200;

    /// <summary>The largest datagram, in bytes, that <c>Send</c> accepts.</summary>
    public int DatagramRoom { get; init; } = 2048;
}
