using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Hosting;
using Packet.Node.Core.Rigs;

namespace Packet.Node.Core.Radios.Programming;

/// <summary>Why a programming run was refused.</summary>
public enum TaitProgramStartError
{
    /// <summary>The port id is unknown (→ HTTP 404).</summary>
    NotFound,

    /// <summary>The request is malformed, or the port cannot host a run - no radio, the wrong kind
    /// of radio, or one this node cannot reach a programming interface on (→ HTTP 400).</summary>
    BadRequest,

    /// <summary>The port is already busy - a run or a tuning session holds it (→ HTTP 409).</summary>
    Conflict,
}

/// <summary>A programming run was refused; <see cref="Error"/> classifies it for the API.</summary>
public sealed class TaitProgramStartException : Exception
{
    /// <summary>Create with a classification and an operator-facing reason.</summary>
    public TaitProgramStartException(TaitProgramStartError error, string message)
        : base(message)
    {
        Error = error;
    }

    /// <summary>Parameterless form (framework convention).</summary>
    public TaitProgramStartException()
    {
    }

    /// <summary>Create with a message only (defaults to <see cref="TaitProgramStartError.BadRequest"/>).</summary>
    public TaitProgramStartException(string message)
        : base(message)
    {
    }

    /// <summary>Create with a message and inner exception (framework convention).</summary>
    public TaitProgramStartException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The refusal classification.</summary>
    public TaitProgramStartError Error { get; }
}

/// <summary>
/// The node's Tait codeplug-programming service (packet-net/packet.net#779): at most one run per
/// port, each one taking its port out of service, driving the attached radio's programming
/// interface, and putting the port back. A DI singleton; disposing it cancels every live run, which
/// restores every port it holds.
/// </summary>
/// <remarks>
/// <para>
/// <b>Locally-cabled radios only.</b> The programming handshake is a boot-time latch: the radio has
/// to be power-cycled while the node probes for its banner, and the line has to be re-clocked to
/// 19200 for the transfer. A head-end-bound radio (the split-station topology) is refused rather
/// than half-supported - its device is at the far end of a TCP bridge, and nothing here has been
/// exercised against one. A <c>rig</c>-kind radio has no Tait programming interface at all.
/// </para>
/// <para>
/// <b>The finished run stays.</b> A terminal run is kept on its port until the next one replaces it,
/// so the operator can still read the feed - and the failure reason - after it has ended. Starting a
/// new run on a port whose last one has finished simply supersedes it.
/// </para>
/// </remarks>
public sealed partial class TaitProgrammingService : IAsyncDisposable
{
    private readonly ITaitProgrammingGateway gateway;
    private readonly ITaitCodeplugWriter writer;
    private readonly Func<string, bool> portBusy;
    private readonly string? backupDirectory;
    private readonly ILogger<TaitProgrammingService> logger;
    private readonly TimeProvider clock;
    private readonly ConcurrentDictionary<string, TaitProgrammingSession> runs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim startGate = new(1, 1);
    private int disposed;

    /// <summary>Create the service.</summary>
    /// <param name="host">The node host (supervisor access + the exclusive gate for port down/up).</param>
    /// <param name="logger">Logger for run failures / diagnostics.</param>
    /// <param name="backupDirectory">Where each run snapshots the pre-change codeplug (a
    /// <c>.m8p</c> per run), or null to skip the snapshot.</param>
    /// <param name="portBusy">Optional: whether some other operator-initiated session already holds
    /// a port (the tuning registry). A busy port is refused rather than yanked out from under it.</param>
    /// <param name="clock">Time source for run timestamps; null = system.</param>
    public TaitProgrammingService(
        NodeHostedService host,
        ILogger<TaitProgrammingService> logger,
        string? backupDirectory = null,
        Func<string, bool>? portBusy = null,
        TimeProvider? clock = null)
        : this(NodeHostProgrammingGateway.For(host, logger), TaitCodeplugWriter.Instance, logger, backupDirectory, portBusy, clock)
    {
    }

    /// <summary>
    /// Test seam (InternalsVisibleTo <c>Packet.Node.Tests</c>): the same service over a fake gateway
    /// and a scripted codeplug writer, so the whole preflight / port-down / program / port-back
    /// orchestration is drivable without a node host, a port or a radio.
    /// </summary>
    /// <param name="gateway">Node-host operations (production: the host's supervisor).</param>
    /// <param name="writer">The hardware seam (production: <see cref="TaitCodeplugWriter"/>).</param>
    /// <param name="logger">Logger for run failures / diagnostics.</param>
    /// <param name="backupDirectory">Where each run snapshots the pre-change codeplug, or null.</param>
    /// <param name="portBusy">Whether another session holds a port; null = nothing else does.</param>
    /// <param name="clock">Time source for run timestamps; null = system.</param>
    internal TaitProgrammingService(
        ITaitProgrammingGateway gateway,
        ITaitCodeplugWriter writer,
        ILogger<TaitProgrammingService> logger,
        string? backupDirectory = null,
        Func<string, bool>? portBusy = null,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(logger);
        this.gateway = gateway;
        this.writer = writer;
        this.logger = logger;
        this.backupDirectory = backupDirectory;
        this.portBusy = portBusy ?? (_ => false);
        this.clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Start a run on <paramref name="portId"/>. Returns as soon as the run is accepted and
    /// registered - the work itself is minutes long and is watched on the event feed.
    /// </summary>
    /// <param name="portId">The port whose attached radio to program.</param>
    /// <param name="request">What to write.</param>
    /// <param name="cancellationToken">Abandons the <em>start</em> (not the run it starts).</param>
    /// <exception cref="TaitProgramStartException">The run was refused; see
    /// <see cref="TaitProgramStartException.Error"/>.</exception>
    public async Task<TaitProgramInfo> StartAsync(
        string portId, TaitProgramRequest? request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(portId);

        if (!TaitProgramPlan.TryParse(request, out var plan, out string parseError))
        {
            throw new TaitProgramStartException(TaitProgramStartError.BadRequest, parseError);
        }

        return await StartAsync(portId, TaitProgramMode.Program, plan, request!.ProgrammingPort, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Start a <b>read-only</b> run on <paramref name="portId"/>: the same port-down, power-cycle
    /// and codeplug read, with no write. What the radio is currently set to lands in the run's
    /// <see cref="TaitProgramInfo.Current"/>, which is what the panel's Read button fills the form
    /// from. It costs the port the same few minutes off the air, so it is refused for the same
    /// reasons a write is.
    /// </summary>
    /// <param name="portId">The port whose attached radio to read.</param>
    /// <param name="programmingPort">The serial port the programming lead is on, or null for the
    /// port's own radio control lead.</param>
    /// <param name="cancellationToken">Abandons the <em>start</em> (not the run it starts).</param>
    /// <exception cref="TaitProgramStartException">The run was refused.</exception>
    public Task<TaitProgramInfo> StartReadAsync(
        string portId, string? programmingPort = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(portId);
        return StartAsync(portId, TaitProgramMode.Read, plan: null, programmingPort, cancellationToken);
    }

    /// <summary>The serial ports the programming lead could be on, or null for an unknown port. Only
    /// looks at what is plugged in: nothing is opened.</summary>
    /// <param name="portId">The port whose radio is to be programmed.</param>
    public IReadOnlyList<TaitProgrammingPort>? Ports(string portId)
    {
        ArgumentNullException.ThrowIfNull(portId);
        return gateway.GetPortConfig(portId) is { } port ? gateway.ProgrammingPorts(port) : null;
    }

    private async Task<TaitProgramInfo> StartAsync(
        string portId, TaitProgramMode mode, TaitProgramPlan? plan, string? programmingPort,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        await startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var radio = Preflight(portId, programmingPort);

            // The device path is free while the port is still up: the live CCDI driver knows exactly
            // which device it is talking to. A port-bound radio's config answers even when the port
            // is down. Only a serial-bound radio on a stopped port is left to a scan, which the run
            // does after the teardown (a scan cannot see a device the node holds open).
            string? live = gateway.LiveRadioDevicePath(portId);
            string? controlPath = live ?? (string.IsNullOrWhiteSpace(radio?.Port) ? null : radio.Port);
            string? devicePath = string.IsNullOrWhiteSpace(programmingPort) ? controlPath : programmingPort;

            // Only a radio this node has open over CCDI on the programming lead itself may be
            // restarted over CCDI: the config alone does not prove what is on the other end.
            int? ccdiBaud = live is not null && devicePath is not null && radio is not null
                && ClaimedSerialDevices.Canonicalise(live) == ClaimedSerialDevices.Canonicalise(devicePath)
                    ? radio.Baud
                    : null;

            var session = new TaitProgrammingSession(
                portId, mode, plan, radio, devicePath, controlPath, ccdiBaud, gateway, writer, backupDirectory, logger, clock);
            // Preflight has already established that anything here is terminal, so superseding it
            // is safe - and releases its cancellation source.
            if (runs.TryRemove(portId, out var previous))
            {
                previous.Dispose();
            }

            runs[portId] = session;
            session.Start();
            string summary = plan?.ToString() ?? "read only";
            LogRunStarted(portId, devicePath ?? "(to be located)", summary);
            return session.Info;
        }
        finally
        {
            startGate.Release();
        }
    }

    /// <summary>The run on a port - live or the last one that finished - or null when there has been
    /// none since this node started.</summary>
    public TaitProgramInfo? Get(string portId)
    {
        ArgumentNullException.ThrowIfNull(portId);
        return runs.TryGetValue(portId, out var session) ? session.Info : null;
    }

    /// <summary>
    /// Subscribe to a port's run feed: every event so far, then live ones (a finished run replays
    /// its history and completes the reader immediately). Returns null - leaving
    /// <paramref name="reader"/> unset - when there has been no run on this port, which the API maps
    /// to a 404.
    /// </summary>
    /// <param name="portId">The port whose run to watch.</param>
    /// <param name="reader">The channel to read <see cref="TaitProgramEvent"/>s from.</param>
    /// <returns>A subscription to dispose when the client goes away, or null.</returns>
    public IDisposable? Subscribe(string portId, out ChannelReader<TaitProgramEvent> reader)
    {
        ArgumentNullException.ThrowIfNull(portId);
        if (!runs.TryGetValue(portId, out var session))
        {
            reader = Channel.CreateUnbounded<TaitProgramEvent>().Reader;
            return null;
        }

        return session.Subscribe(out reader);
    }

    /// <summary>
    /// Cancel the live run on a port. Returns false when there is none (or it has already finished).
    /// Resolves once the run has ended and the port is back in service.
    /// </summary>
    /// <param name="portId">The port whose run to abandon.</param>
    public async Task<bool> CancelAsync(string portId)
    {
        ArgumentNullException.ThrowIfNull(portId);
        if (!runs.TryGetValue(portId, out var session) || session.IsTerminal)
        {
            return false;
        }

        await session.CancelAsync().ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        foreach (var session in runs.Values.ToArray())
        {
            try
            {
                await session.CancelAsync().ConfigureAwait(false);
                session.Dispose();
            }
            catch (Exception ex)
            {
                // Shutdown must not be blocked by a run that will not die; the port restore is in
                // the run's own finally, and the supervisor's shutdown tears everything down anyway.
                LogCancelFailed(session.PortId, ex.Message);
            }
        }

        startGate.Dispose();
    }

    /// <summary>The checks a run has to pass before a port is touched, returning the port's radio
    /// block, or null when it has none (the radio is then reached through the programming lead
    /// only).</summary>
    private PortRadioConfig? Preflight(string portId, string? programmingPort)
    {
        var port = gateway.GetPortConfig(portId)
            ?? throw new TaitProgramStartException(
                TaitProgramStartError.NotFound, $"no port '{portId}' in this node's config");

        bool leadChosen = !string.IsNullOrWhiteSpace(programmingPort);
        if (port.Radio is not { } radio)
        {
            if (!leadChosen)
            {
                throw new TaitProgramStartException(
                    TaitProgramStartError.BadRequest,
                    $"port '{portId}' has no radio attached, so say which serial port the programming lead is on");
            }

            CheckLead(port, programmingPort!);
            CheckFree(portId);
            return null;
        }

        if (!RadioKinds.Is(radio.Kind, RadioKinds.TaitCcdi))
        {
            throw new TaitProgramStartException(
                TaitProgramStartError.BadRequest,
                $"port '{portId}' has a '{radio.Kind}' radio; codeplug programming is a Tait TM8100/TM8200 (tait-ccdi) operation");
        }

        if (radio.IsHeadEndBound)
        {
            throw new TaitProgramStartException(
                TaitProgramStartError.BadRequest,
                $"the radio on port '{portId}' lives on head-end '{radio.HeadEndId}'. Programming latches the radio at " +
                "boot over a directly-cabled serial line, so it has to be done from the machine the radio is plugged " +
                "into - or with the tait-codeplug CLI at the head-end.");
        }

        if (leadChosen)
        {
            CheckLead(port, programmingPort!);
        }
        else if ((gateway.LiveRadioDevicePath(portId) ?? radio.Port) is { Length: > 0 } control
            && TaitProgrammingPorts.InternalBoardReasonFor(control) is { } reason)
        {
            throw new TaitProgramStartException(
                TaitProgramStartError.BadRequest,
                $"the radio on port '{portId}' is controlled through {reason}. Connect a programming lead there and choose its serial port");
        }
        else if (string.IsNullOrWhiteSpace(radio.Serial) && string.IsNullOrWhiteSpace(radio.Port))
        {
            throw new TaitProgramStartException(
                TaitProgramStartError.BadRequest,
                $"the radio on port '{portId}' is bound to neither a CCDI serial nor a device path, so there is " +
                "nothing to program");
        }

        CheckFree(portId);
        return radio;
    }

    /// <summary>Refuse a serial port the programming lead cannot be on. The list is what is plugged
    /// in, so this also keeps a request from opening an arbitrary path.</summary>
    private void CheckLead(PortConfig port, string programmingPort)
    {
        string wanted = ClaimedSerialDevices.Canonicalise(programmingPort);
        var match = gateway.ProgrammingPorts(port)
            .FirstOrDefault(p => ClaimedSerialDevices.Canonicalise(p.DevicePath) == wanted)
            ?? throw new TaitProgramStartException(
                TaitProgramStartError.BadRequest,
                $"there is no serial port '{programmingPort}' on this machine - is the programming lead plugged in?");
        if (!match.Usable)
        {
            throw new TaitProgramStartException(
                TaitProgramStartError.BadRequest, $"'{programmingPort}' cannot be used: {match.Reason}");
        }
    }

    private void CheckFree(string portId)
    {
        if (runs.TryGetValue(portId, out var existing) && !existing.IsTerminal)
        {
            throw new TaitProgramStartException(
                TaitProgramStartError.Conflict, $"port '{portId}' is already being programmed");
        }

        if (portBusy(portId))
        {
            throw new TaitProgramStartException(
                TaitProgramStartError.Conflict,
                $"port '{portId}' is busy with a tuning session - stop it first");
        }
    }

    [LoggerMessage(EventId = 7790, Level = LogLevel.Information,
        Message = "port {PortId}: programming the attached Tait on {DevicePath} ({Plan})")]
    private partial void LogRunStarted(string portId, string devicePath, string plan);

    [LoggerMessage(EventId = 7791, Level = LogLevel.Warning,
        Message = "port {PortId}: could not cancel the codeplug programming run cleanly: {Reason}")]
    private partial void LogCancelFailed(string portId, string reason);
}
