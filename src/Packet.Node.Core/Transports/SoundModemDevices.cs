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
            (capture as IDisposable)?.Dispose();
            try
            {
                ptt.Unkey();
            }
            finally
            {
                (ptt as IDisposable)?.Dispose();
            }

            throw;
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
}
