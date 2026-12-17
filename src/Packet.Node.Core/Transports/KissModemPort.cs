using Packet.Ax25.ModemHost;
using Packet.Ax25.Transport;
using Packet.Kiss;
using Packet.ModemHost;

namespace Packet.Node.Core.Transports;

/// <summary>
/// A KISS port behind the modem host interface: owns the KISS driver, a <see cref="KissPacketModem"/> over it and a
/// <see cref="ModemAx25Transport"/> over that, and presents the facets of the transport's <see cref="ModemAx25Transport.ForStack"/>
/// view to the stack. Everything above it is the node's existing chain (<see cref="ReconnectingKissModem"/>,
/// <see cref="PacingKissModem"/>, the listener).
/// </summary>
/// <remarks>
/// <para><b>Shape.</b> ACKMODE is on when the port asks for it (<c>kiss.ackMode</c> or <c>kiss.t1FromTxComplete</c>) and the driver can do it
/// (<see cref="ITxCompletionTransport"/>). The echo timeout is 5 s with <c>ackMode</c>, where the pacing wrapper hands the modem one frame at a
/// time and the timeout runs from that hand-off, and 30 s with <c>t1FromTxComplete</c> alone, where a whole window of frames can be queued in
/// the TNC ahead of an echo. Completion is offered to the stack only in ACKMODE, so a plain port is never asked for a completion it cannot give.</para>
/// <para><b>Identity.</b> A modem without a callsign does not send, so the node callsign is set at construction, on every dial.</para>
/// <para><b>Driver.</b> <see cref="Driver"/> is the real KISS object, for the node code that needs it. The CSMA parameters go straight to it.</para>
/// </remarks>
internal class KissModemPort : IAx25Transport, ICsmaChannelParams
{
    /// <summary>The echo timeout with <c>ackMode</c>: the pacing wrapper's figure.</summary>
    public static readonly TimeSpan PacedAckTimeout = PacingKissModem.DefaultPacingTimeout;

    /// <summary>The echo timeout with <c>t1FromTxComplete</c> alone: the drivers' own figure.</summary>
    public static readonly TimeSpan UnpacedAckTimeout = TimeSpan.FromSeconds(30);

    private readonly KissPacketModem _modem;
    private readonly ModemFramePort _port;
    private readonly ModemAx25Transport _transport;
    private protected readonly IAx25Transport _stack;
    private int _disposed;

    private KissModemPort(IAx25Transport driver, KissPacketModem modem, ModemFramePort port, ModemAx25Transport transport)
    {
        Driver = driver;
        _modem = modem;
        _port = port;
        _transport = transport;
        _stack = transport.ForStack();
    }

    /// <summary>The KISS driver under the modem.</summary>
    public IAx25Transport Driver { get; }

    /// <summary>The transport over the modem, for a test that watches what the stack was handed.</summary>
    internal ModemAx25Transport Transport => _transport;

    /// <summary>The modem over the driver, for a test.</summary>
    internal KissPacketModem Modem => _modem;

    /// <summary>
    /// Builds the port over an open driver and owns it from here: a failure disposes the driver as well.
    /// </summary>
    /// <param name="driver">An open KISS driver.</param>
    /// <param name="callsign">The node callsign, base only. Null: the port listens only.</param>
    /// <param name="ackMode">The port's <c>kiss.ackMode</c>.</param>
    /// <param name="t1FromTxComplete">The port's <c>kiss.t1FromTxComplete</c>.</param>
    /// <param name="time">The clock for the echo timeout and frame times.</param>
    public static async Task<KissModemPort> OpenAsync(
        IAx25Transport driver, string? callsign, bool ackMode, bool t1FromTxComplete, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(time);

        // The inner driver is checked here: the reconnect and pacing wrappers claim completion whatever they wrap.
        bool useAck = (ackMode || t1FromTxComplete) && driver is ITxCompletionTransport;
        var options = new KissPacketModemOptions
        {
            AckMode = useAck,
            AckTimeout = ackMode ? PacedAckTimeout : UnpacedAckTimeout,
        };

        KissPacketModem? modem = null;
        ModemFramePort? port = null;
        ModemAx25Transport? transport = null;
        try
        {
            modem = new KissPacketModem(driver, options, time);
            port = ModemFramePort.Attach(modem);
            if (callsign is { Length: > 0 }
                && port.SetIdentity(callsign.ToUpperInvariant()) != IdentityResult.Accepted)
            {
                throw new InvalidOperationException($"the KISS modem refused the callsign {callsign}");
            }

            transport = new ModemAx25Transport(port, modem, time);
            return transport.OffersCompletion
                ? new CompletionPort(driver, modem, port, transport)
                : new KissModemPort(driver, modem, port, transport);
        }
        catch
        {
            if (transport is not null)
            {
                await transport.DisposeAsync().ConfigureAwait(false);
            }

            port?.Dispose();
            if (modem is not null)
            {
                await modem.DisposeAsync().ConfigureAwait(false);
            }

            await driver.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc/>
    public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        => _stack.SendAsync(ax25, cancellationToken);

    /// <inheritdoc/>
    public IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync(CancellationToken cancellationToken = default)
        => _stack.ReceiveAsync(cancellationToken);

    /// <inheritdoc/>
    public Task SetTxDelayAsync(byte tenMsUnits, CancellationToken cancellationToken = default)
        => Driver is ICsmaChannelParams c ? c.SetTxDelayAsync(tenMsUnits, cancellationToken) : Task.CompletedTask;

    /// <inheritdoc/>
    public Task SetPersistenceAsync(byte value, CancellationToken cancellationToken = default)
        => Driver is ICsmaChannelParams c ? c.SetPersistenceAsync(value, cancellationToken) : Task.CompletedTask;

    /// <inheritdoc/>
    public Task SetSlotTimeAsync(byte tenMsUnits, CancellationToken cancellationToken = default)
        => Driver is ICsmaChannelParams c ? c.SetSlotTimeAsync(tenMsUnits, cancellationToken) : Task.CompletedTask;

    /// <inheritdoc/>
    public Task SetTxTailAsync(byte tenMsUnits, CancellationToken cancellationToken = default)
        => Driver is ICsmaChannelParams c ? c.SetTxTailAsync(tenMsUnits, cancellationToken) : Task.CompletedTask;

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _transport.DisposeAsync().ConfigureAwait(false);
        _port.Dispose();
        await _modem.DisposeAsync().ConfigureAwait(false);
        await Driver.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The port of a modem that states exact transmit reports (ACKMODE): the stack may ask for a completion.</summary>
    private sealed class CompletionPort(IAx25Transport driver, KissPacketModem modem, ModemFramePort port, ModemAx25Transport transport)
        : KissModemPort(driver, modem, port, transport), ITxCompletionTransport
    {
        public Task<TxCompletion> SendAwaitingCompletionAsync(
            ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => ((ITxCompletionTransport)_stack).SendAwaitingCompletionAsync(ax25, timeout, cancellationToken);
    }
}
