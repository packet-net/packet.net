using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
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
internal partial class KissModemPort : IAx25Transport, ICsmaChannelParams
{
    /// <summary>The echo timeout with <c>ackMode</c>: the pacing wrapper's figure.</summary>
    public static readonly TimeSpan PacedAckTimeout = PacingKissModem.DefaultPacingTimeout;

    /// <summary>The echo timeout with <c>t1FromTxComplete</c> alone: the drivers' own figure.</summary>
    public static readonly TimeSpan UnpacedAckTimeout = TimeSpan.FromSeconds(30);

    private readonly KissPacketModem _modem;
    private readonly ModemFramePort _port;
    private readonly ModemAx25Transport _transport;
    private protected readonly IAx25Transport _stack;
    private readonly ILogger _logger;
    private readonly string _endpoint;
    private readonly TimeProvider _time;
    private readonly object _flightGate = new();
    private int _inFlight;
    private TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    private KissModemPort(IAx25Transport driver, KissPacketModem modem, ModemFramePort port, ModemAx25Transport transport, ILogger logger, string endpoint, TimeProvider time)
    {
        _time = time;
        Driver = driver;
        _logger = logger;
        _endpoint = endpoint;
        transport.Refused += text => LogRefused(_logger, _endpoint, text);
        transport.Warning += text => LogWarning(_logger, _endpoint, text);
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

    /// <summary>True once the modem's link has gone (the driver's stream ended or the port is disposed), from the moment the modem starts closing, before its waiting frames have been dropped.</summary>
    public bool IsClosed => _modem.IsClosed;

    /// <summary>
    /// Builds the port over an open driver and owns it from here: a failure disposes the driver as well.
    /// </summary>
    /// <param name="driver">An open KISS driver.</param>
    /// <param name="callsign">The node callsign, base only. Null: the port listens only.</param>
    /// <param name="ackMode">The port's <c>kiss.ackMode</c>.</param>
    /// <param name="t1FromTxComplete">The port's <c>kiss.t1FromTxComplete</c>.</param>
    /// <param name="time">The clock for the echo timeout and frame times.</param>
    /// <param name="logger">Where a refused frame and the transport's one warning are said, a line each. Null: nowhere.</param>
    /// <param name="endpoint">The port's endpoint text for those lines.</param>
    public static async Task<KissModemPort> OpenAsync(
        IAx25Transport driver, string? callsign, bool ackMode, bool t1FromTxComplete, TimeProvider time,
        ILogger? logger = null, string endpoint = "kiss-tcp")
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
            ILogger log = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
            return transport.OffersCompletion
                ? new CompletionPort(driver, modem, port, transport, log, endpoint, time)
                : new KissModemPort(driver, modem, port, transport, log, endpoint, time);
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

    /// <summary>
    /// The stack's frames. When the modem's link fails the stream faults with <see cref="KissLinkClosedException"/> instead of ending cleanly, so a listener
    /// straight on the port stops and the supervisor faults and retries the port, as it did with the bare driver. A re-dial wrapper treats it as the drop it is.
    /// A port that is being disposed ends cleanly.
    /// </summary>
    public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (Ax25InboundFrame frame in _stack.ReceiveAsync(cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return frame;
        }

        if (Volatile.Read(ref _disposed) == 0 && !cancellationToken.IsCancellationRequested && _modem.IsClosed)
        {
            // Completion sends still in flight fail first, with the link gone (see CompletionPort), so that the pacing wrapper sees them fail while the re-dial
            // wrapper still reads the link as down: the stream ends for the re-dial only after they have.
            await DrainedAsync().ConfigureAwait(false);
            throw new KissLinkClosedException();
        }
    }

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

    [LoggerMessage(EventId = 5114, Level = LogLevel.Warning, Message = "KISS port {Endpoint}: {Text}")]
    private static partial void LogRefused(ILogger logger, string endpoint, string text);

    [LoggerMessage(EventId = 5115, Level = LogLevel.Warning, Message = "KISS port {Endpoint}: {Text}")]
    private static partial void LogWarning(ILogger logger, string endpoint, string text);

    private void BeginFlight()
    {
        lock (_flightGate)
        {
            if (_inFlight++ == 0)
            {
                _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private void EndFlight()
    {
        lock (_flightGate)
        {
            if (--_inFlight == 0)
            {
                _drained.TrySetResult();
            }
        }
    }

    private async Task DrainedAsync()
    {
        Task drained;
        lock (_flightGate)
        {
            if (_inFlight == 0)
            {
                return;
            }

            drained = _drained.Task;
        }

        try
        {
            await drained.WaitAsync(ClosedWait, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Never held up for ever by a send that does not end.
        }
    }

    private static readonly TimeSpan ClosedWait = TimeSpan.FromSeconds(5);

    private async Task WaitForClosedAsync()
    {
        if (IsClosed)
        {
            return;
        }

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnClosed() => closed.TrySetResult();
        _modem.Closed += OnClosed;
        try
        {
            if (IsClosed)
            {
                return;
            }

            await closed.Task.WaitAsync(ClosedWait, _time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A failed write that left the link standing: the caller still gets the failure it would have had.
        }
        finally
        {
            _modem.Closed -= OnClosed;
        }
    }

    /// <summary>The port of a modem that states exact transmit reports (ACKMODE): the stack may ask for a completion.</summary>
    /// <remarks>
    /// The failures a completion send ends in are translated to what the pacing wrapper and its log already expect from a KISS driver: a link that has gone is an
    /// <see cref="ObjectDisposedException"/> (so a frame in flight when the TNC drops is re-sent on the new link, #664) and a missed echo is a <see cref="TimeoutException"/>
    /// (a debug line, not a warning with a stack trace).
    /// </remarks>
    private sealed class CompletionPort(IAx25Transport driver, KissPacketModem modem, ModemFramePort port, ModemAx25Transport transport, ILogger logger, string endpoint, TimeProvider time)
        : KissModemPort(driver, modem, port, transport, logger, endpoint, time), ITxCompletionTransport
    {
        public async Task<TxCompletion> SendAwaitingCompletionAsync(
            ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            BeginFlight();
            try
            {
                return await ((ITxCompletionTransport)_stack).SendAwaitingCompletionAsync(ax25, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (IsClosed || ex.Message.Contains("modem closed", StringComparison.Ordinal))
            {
                // The driver can fail the echo wait a moment before the modem has seen its stream end: wait for the modem to say closed, so that the re-dial wrapper
                // already reads the port as down when the pacing wrapper looks.
                await WaitForClosedAsync().ConfigureAwait(false);
                throw new ObjectDisposedException(nameof(KissModemPort), ex);
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("frame expired", StringComparison.Ordinal))
            {
                throw new TimeoutException("the TNC did not echo the frame in time", ex);
            }
            finally
            {
                EndFlight();
            }
        }
    }
}

/// <summary>A KISS port's link has closed: the driver's stream ended or faulted.</summary>
internal sealed class KissLinkClosedException : IOException
{
    public KissLinkClosedException()
        : base("KISS link closed")
    {
    }
}
