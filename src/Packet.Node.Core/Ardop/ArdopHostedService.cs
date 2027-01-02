using System.Net;
using M0LTE.Ardop;
using M0LTE.Ardop.Host;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;
using Packet.SoundModem.Channel;

namespace Packet.Node.Core.Ardop;

/// <summary>
/// Hosts the ARDOP virtual TNC: an ardopcf-compatible TCP host interface (command socket + a data
/// socket on <c>port+1</c>) backed by a dedicated 12 kHz soundmodem channel, so external ARDOP
/// hosts (BPQ, Pat, Winlink) can drive this node's soundcard/FlexRadio as an ARDOP modem. Off by
/// default. Reconciles like the RHP server - serialized, teardown-then-rebuild, never throwing on a
/// device/bind failure.
/// </summary>
public sealed partial class ArdopHostedService : IHostedService, IAsyncDisposable
{
    private readonly IConfigProvider _config;
    private readonly ILogger<ArdopHostedService> _logger;
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private IDisposable? _subscription;
    private ArdopConfig? _running;
    private SoundModemChannelHost? _host;
    private ArdopHostServer? _server;
    private volatile bool _disposed;
    private readonly TimeProvider _time;
    private readonly SoundModemRetry _retry;
    private readonly Audio.SoundCardLevelService? _levels;
    private bool _faulted;

    public ArdopHostedService(IConfigProvider config, ILoggerFactory? loggerFactory = null, TimeProvider? timeProvider = null,
        Audio.SoundCardLevelService? levels = null)
    {
        _levels = levels;
        _time = timeProvider ?? TimeProvider.System;
        _retry = new SoundModemRetry(_time);
        _config = config;
        _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<ArdopHostedService>();
    }

    /// <summary>The key-up limit of the open device, or null when not running. Test seam.</summary>
    internal TimeSpan? KeyUpLimit => _host?.KeyUpLimit;

    /// <summary>The bound command-socket port, or 0 when not running. Diagnostic / test seam.</summary>
    internal int LocalCommandPort => _server?.LocalCommandPort ?? 0;

    /// <summary>Completes when no reconcile, teardown or reopen is in progress. Test seam.</summary>
    internal async Task Settled()
    {
        await _reconcileGate.WaitAsync().ConfigureAwait(false);
        _reconcileGate.Release();
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReconcileAsync(_config.Current.Ardop).ConfigureAwait(false);
        _subscription = _config.OnChange(next => _ = ReconcileAsync(next.Ardop));
    }

    private async Task ReconcileAsync(ArdopConfig next)
    {
        await _reconcileGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_running is not null && _running == next)
            {
                return; // record equality - nothing relevant changed
            }

            _retry.Cancel();
            await TearDownAsync().ConfigureAwait(false);
            _running = next;

            if (!next.Enabled)
            {
                _faulted = false;
                return;
            }

            if (!await TryOpenAsync(next, retrying: false).ConfigureAwait(false))
            {
                if (_faulted)
                {
                    _running = null;
                    ArmRetry(next);
                }
            }
            else if (_faulted)
            {
                _faulted = false;
                LogBack(next.Device);
            }
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    // Under the gate. A failure leaves nothing open.
    private async Task<bool> TryOpenAsync(ArdopConfig next, bool retrying)
    {
        try
        {
            IPAddress bind = IPAddress.TryParse(next.Bind, out var parsed) ? parsed : IPAddress.Loopback;

            _host = await SoundModemChannelHost.OpenAsync(
                next.Device, ArdopModulator.SampleRate, next.CaptureRate, next.Ptt, next.Flex,
                SoundModemFlexDevice.ArdopBuffer, CancellationToken.None, time: _time, logger: _logger,
                keyUpLimit: SoundModemTransmitGuard.ArdopKeyUpLimit, levels: _levels).ConfigureAwait(false);
            WatchForFault(_host, next.Device);

            // ARDOP owns the channel's timing (single ARQ session): its bursts wait on neither
            // the packet p-persistent CSMA roll nor another transmitter's turnaround hold. One
            // stable identity per TNC means consecutive ARDOP bursts share a keyup, as they do
            // in the daemon.
            SoundModemChannel channel = _host.Channel;

            var tnc = new ArdopHostTnc(captureDevice: next.Device, playbackDevice: next.Device);
            tnc.Transmitter = async audio =>
            {
                // TX: the ARQ engine's modulated bursts (short PCM) are scaled to ±1 floats and
                // pushed through the channel's transmit path (the daemon's binding).
                var floats = new float[audio.Length];
                for (int i = 0; i < audio.Length; i++)
                {
                    floats[i] = audio[i] / 32768f;
                }

                try
                {
                    await channel.EnqueueTransmit(
                        _ => floats,
                        ownsChannelTiming: true,
                        source: tnc).ConfigureAwait(false);
                }
                catch (Exception refused) when (refused is InvalidOperationException or ArgumentException or OperationCanceledException)
                {
                    // The TNC's transmit worker does not survive a fault out of this delegate,
                    // so a refused burst (a receive-only channel, teardown mid-turnaround) must
                    // cost that burst only, not the whole ARDOP service.
                    LogTransmitRefused(refused);
                }
            };

            // RX: the channel's receive audio feeds the ARDOP demodulator via a tap.
            channel.AddReceiveTap(tnc.ProcessReceive);

            _server = new ArdopHostServer(tnc, next.Port, bind, ownsTnc: true);
            _server.Start();
            LogListening(next.Bind, _server.LocalCommandPort, _server.LocalDataPort);
            return true;
        }
        catch (Exception ex)
        {
            // A device open or bind clash must not crash the node. Said once: the retries are quiet.
            if (retrying)
            {
                LogRetryFailed(next.Device, ex.Message);
            }
            else
            {
                LogStartFailed(ex, next.Device, next.Port);
            }

            await TearDownAsync().ConfigureAwait(false);
            return false;
        }
    }

    private void ArmRetry(ArdopConfig config) => _retry.Arm(async cancel =>
    {
        await _reconcileGate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (cancel.IsCancellationRequested)
            {
                return true;
            }

            _running = config;
            if (!await TryOpenAsync(config, retrying: true).ConfigureAwait(false))
            {
                _running = null;
                return false;
            }

            _faulted = false;
            LogBack(config.Device);
            return true;
        }
        finally
        {
            _reconcileGate.Release();
        }
    });

    // The device failed: the host has released the PTT. Stop the service and reopen it with a
    // backoff.
    private void WatchForFault(SoundModemChannelHost host, string device) =>
        host.Faulted.Register(() =>
        {
            LogFaulted(device, host.FaultReason!);
            _ = StopFaultedAsync(host);
        });

    private async Task StopFaultedAsync(SoundModemChannelHost host)
    {
        if (_disposed)
        {
            return;
        }

        await _reconcileGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_host, host) && _running is { } config)
            {
                _faulted = true;
                try
                {
                    await TearDownAsync().ConfigureAwait(false);
                }
                finally
                {
                    _running = null;
                    ArmRetry(config);
                }
            }
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    private async Task TearDownAsync()
    {
        // Host first: stopping the channel's RX pump + transmitter severs the channel→TNC receive
        // tap and the TNC→channel transmit path before the TNC (owned by the server) is disposed,
        // so neither side can call into a disposed peer.
        SoundModemChannelHost? host = _host;
        _host = null;
        try
        {
            if (host is not null)
            {
                await host.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (_server is { } server)
            {
                _server = null;
                await server.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _subscription?.Dispose();
        _subscription = null;
        if (_disposed)
        {
            return; // the host disposes this more than once, and the gate is gone after the first
        }

        await _reconcileGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _retry.Cancel();
            _running = null;
            await TearDownAsync().ConfigureAwait(false);
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        if (!_disposed)
        {
            _disposed = true;
            _reconcileGate.Dispose();
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "ARDOP virtual TNC listening on {Bind} (command {CommandPort}, data {DataPort})")]
    private partial void LogListening(string bind, int commandPort, int dataPort);

    [LoggerMessage(Level = LogLevel.Error, Message = "ARDOP virtual TNC failed to start on {Device} port {Port}")]
    private partial void LogStartFailed(Exception exception, string device, int port);

    [LoggerMessage(Level = LogLevel.Warning, Message = "ARDOP transmission refused")]
    private partial void LogTransmitRefused(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "ARDOP on {Device}: {Reason}; PTT released, retrying")]
    private partial void LogFaulted(string device, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "ARDOP on {Device} is back")]
    private partial void LogBack(string device);

    [LoggerMessage(Level = LogLevel.Debug, Message = "ARDOP on {Device}: still not opening ({Reason})")]
    private partial void LogRetryFailed(string device, string reason);
}
