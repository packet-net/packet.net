using System.Net;
using M0LTE.Pocsag;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;
using Packet.SoundModem.Pocsag;

namespace Packet.Node.Core.Paging;

/// <summary>
/// Hosts the POCSAG paging service: a TCP line server (PAGE/HEARD) that transmits and receives
/// POCSAG pages over a dedicated soundmodem audio device. Off by default. Reconciles on config
/// change like the RHP server - serialized, teardown-then-rebuild, and a device/bind failure is
/// logged rather than thrown so it can never crash the node.
/// </summary>
public sealed partial class PagingHostedService : IHostedService, IAsyncDisposable
{
    // POCSAG (512/1200/2400 baud FSK) runs at the 12 kHz audio-band DSP rate.
    private const int DspRate = 12000;

    private readonly IConfigProvider _config;
    private readonly ILogger<PagingHostedService> _logger;
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private IDisposable? _subscription;
    private PagingConfig? _running;
    private SoundModemChannelHost? _host;
    private PagingTcpServer? _server;
    private volatile bool _disposed;
    private readonly TimeProvider _time;
    private readonly SoundModemRetry _retry;
    private readonly Audio.SoundCardLevelService? _levels;
    private bool _faulted;

    public PagingHostedService(IConfigProvider config, ILoggerFactory? loggerFactory = null, TimeProvider? timeProvider = null,
        Audio.SoundCardLevelService? levels = null)
    {
        _levels = levels;
        _time = timeProvider ?? TimeProvider.System;
        _retry = new SoundModemRetry(_time);
        _config = config;
        _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<PagingHostedService>();
    }

    /// <summary>The key-up limit of the open device, or null when not running. Test seam.</summary>
    internal TimeSpan? KeyUpLimit => _host?.KeyUpLimit;

    /// <summary>The bound paging server port, or 0 when not running. Diagnostic / test seam.</summary>
    internal int LocalPort => _server?.LocalPort ?? 0;

    /// <summary>Completes when no reconcile, teardown or reopen is in progress. Test seam.</summary>
    internal async Task Settled()
    {
        await _reconcileGate.WaitAsync().ConfigureAwait(false);
        _reconcileGate.Release();
    }

    /// <inheritdoc/>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReconcileAsync(_config.Current.Paging).ConfigureAwait(false);
        // Hot-reload: a changed paging block restarts just this service. Reconcile is serialized so
        // a burst of config edits can't interleave restarts.
        _subscription = _config.OnChange(next => _ = ReconcileAsync(next.Paging));
    }

    private async Task ReconcileAsync(PagingConfig next)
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
    private async Task<bool> TryOpenAsync(PagingConfig next, bool retrying)
    {
        try
        {
            PocsagPolarity polarity = next.InvertPolarity ? PocsagPolarity.Inverted : PocsagPolarity.Normal;
            IPAddress bind = IPAddress.TryParse(next.Bind, out var parsed) ? parsed : IPAddress.Loopback;

            _host = await SoundModemChannelHost.OpenAsync(
                next.Device, DspRate, next.CaptureRate, next.Ptt, next.Flex,
                SoundModemFlexDevice.PacketBuffer, CancellationToken.None, time: _time, logger: _logger,
                keyUpLimit: SoundModemTransmitGuard.PagingKeyUpLimit, levels: _levels).ConfigureAwait(false);
            WatchForFault(_host, next.Device);
            _server = new PagingTcpServer(_host.Channel, next.Port, next.Baud, polarity, bind);
            _server.Start();
            LogListening(next.Bind, _server.LocalPort, _server.Mode);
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

    private void ArmRetry(PagingConfig config) => _retry.Arm(async cancel =>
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
        // Host first: stopping the channel's RX pump severs the channel→decoder receive tap before
        // the server (which owns the POCSAG decoder) is disposed, so the pump can't call into it.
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

    [LoggerMessage(Level = LogLevel.Information, Message = "POCSAG paging listening on {Bind}:{Port} ({Mode})")]
    private partial void LogListening(string bind, int port, string mode);

    [LoggerMessage(Level = LogLevel.Error, Message = "POCSAG paging failed to start on {Device} port {Port}")]
    private partial void LogStartFailed(Exception exception, string device, int port);

    [LoggerMessage(Level = LogLevel.Error, Message = "POCSAG paging on {Device}: {Reason}; PTT released, retrying")]
    private partial void LogFaulted(string device, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "POCSAG paging on {Device} is back")]
    private partial void LogBack(string device);

    [LoggerMessage(Level = LogLevel.Debug, Message = "POCSAG paging on {Device}: still not opening ({Reason})")]
    private partial void LogRetryFailed(string device, string reason);
}
