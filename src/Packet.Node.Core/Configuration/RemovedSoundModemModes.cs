namespace Packet.Node.Core.Configuration;

/// <summary>
/// The eight fixed OFDM-FM sound-modem modes, removed in pdn-soundmodem 0.124.0. Kept only so that
/// a <c>soundmodem</c> port still naming one is told what to use instead.
/// </summary>
internal static class RemovedSoundModemModes
{
    private static readonly string[] Names =
    [
        "ofdm-fm-narrow", "ofdm-fm-6k", "ofdm-fm-6k-fast", "ofdm-fm-8k", "ofdm-fm-8k-r56",
        "ofdm-fm-8k-r78", "ofdm-fm-8k-follow", "ofdm-fm-8k-adaptive",
    ];

    internal static bool Contains(string? mode) => Names.Contains(mode, StringComparer.OrdinalIgnoreCase);

    /// <summary>The line a removed mode is refused with, after the port's name.</summary>
    internal static string Refusal(string mode) => $"mode \"{mode}\" was removed; use an ofdm-fm port";
}
