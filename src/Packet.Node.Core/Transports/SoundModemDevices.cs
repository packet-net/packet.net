using Microsoft.Extensions.Logging;
using M0LTE.Radio.Audio;
using Packet.SoundModem.Channel;

namespace Packet.Node.Core.Transports;

/// <summary>What the two sound-card paths (the channel host and the <c>soundmodem</c> transport)
/// share about opening a device and saying what its PTT did.</summary>
internal static partial class SoundModemDevices
{
    /// <summary>Test seam: opens the PTT in place of <see cref="SoundModemPtt.Create"/>.</summary>
    internal static Func<string, IPttControl>? PttOpener { get; set; }

    internal static IPttControl OpenPtt(string spec) => (PttOpener ?? SoundModemPtt.Create)(spec);

    /// <summary>
    /// Opens the PTT, then the capture, then the playback. The PTT goes first because opening it
    /// unkeys it: a key latched by an earlier crash is cleared even when the sound card will not
    /// open. A failure releases what was opened, in reverse order.
    /// </summary>
    internal static (IPttControl Ptt, TCapture Capture, IAudioOutput Output) Open<TCapture>(
        string pttSpec, Func<TCapture> openCapture, Func<IAudioOutput> openOutput)
        where TCapture : class
    {
        IPttControl ptt = OpenPtt(pttSpec);
        TCapture? capture = null;
        try
        {
            capture = openCapture();
            return (ptt, capture, openOutput());
        }
        catch
        {
            Release(capture, null, pttSpec, "audio input");
            try
            {
                ptt.Unkey();
            }
            finally
            {
                Release(ptt, null, pttSpec, "PTT");
            }

            throw;
        }
    }

    /// <summary>Disposes one device if it can be disposed. A failure is said in one line and does
    /// not stop the caller releasing the rest.</summary>
    internal static void Release(object? device, ILogger? logger, string endpoint, string what)
    {
        try
        {
            (device as IDisposable)?.Dispose();
        }
        catch (Exception ex)
        {
            if (logger is not null)
            {
                LogReleaseFailed(logger, endpoint, what, ex.Message);
            }
        }
    }

    /// <summary><see cref="Release"/> for a device that owns the others (a FlexRadio slice).</summary>
    internal static async ValueTask ReleaseOwnerAsync(IAsyncDisposable owner, ILogger? logger, string endpoint)
    {
        try
        {
            await owner.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (logger is not null)
            {
                LogReleaseFailed(logger, endpoint, "device", ex.Message);
            }
        }
    }

    /// <summary>Says each failed key or unkey of <paramref name="channel"/> in one line.</summary>
    internal static void LogPttFailures(SoundModemChannel channel, ILogger? logger, string endpoint)
    {
        channel.PttFailed += ex =>
        {
            // A refusal after a fault is not the device failing, and the fault has been said.
            if (logger is not null && ex is not PttReleasedException)
            {
                LogPttFailed(logger, endpoint, ex.Message);
            }
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Endpoint}: PTT failed ({Reason}); check the PTT device")]
    private static partial void LogPttFailed(ILogger logger, string endpoint, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Endpoint}: could not close the {Device} ({Reason})")]
    private static partial void LogReleaseFailed(ILogger logger, string endpoint, string device, string reason);
}
