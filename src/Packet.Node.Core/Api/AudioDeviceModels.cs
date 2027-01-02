namespace Packet.Node.Core.Api;

/// <summary>
/// The sound cards and PTT lines on this machine (<c>GET /api/v1/audio/devices</c>): what the port
/// editor's Audio device and PTT pickers offer for a <c>soundmodem</c> or <c>ofdm-fm</c> port.
/// Nothing is opened to produce it.
/// </summary>
/// <param name="AudioDevices">One row per sound card with both capture and playback, radio
/// interfaces first.</param>
/// <param name="PttDevices">One row per PTT line: CM108-compatible GPIO, then RTS and DTR on each
/// serial port. VOX is not a device and is not listed.</param>
public sealed record AudioDeviceScan(
    IReadOnlyList<AudioScanDevice> AudioDevices,
    IReadOnlyList<PttScanDevice> PttDevices);

/// <summary>One sound card that could carry a port.</summary>
/// <param name="Device">The value for a transport's <c>device:</c>, by card id so that it survives
/// the card numbering changing (<c>plughw:CARD=CODEC,DEV=0</c>).</param>
/// <param name="Name">What the card calls itself.</param>
/// <param name="SuggestedPtt">The <c>ptt:</c> spec of the card's own CM108-type GPIO, or null when it
/// has none.</param>
/// <param name="ClaimedBy">What already uses the card in the current config, or null.</param>
/// <param name="Accessible">False when the node's user may not open the card.</param>
public sealed record AudioScanDevice(
    string Device,
    string Name,
    string? SuggestedPtt,
    string? ClaimedBy,
    bool Accessible);

/// <summary>One PTT line.</summary>
/// <param name="Spec">The value for a transport's <c>ptt:</c>.</param>
/// <param name="Name">What the line is, for an operator.</param>
/// <param name="Method"><c>cm108</c> or <c>serial</c>.</param>
/// <param name="ClaimedBy">What else names the same device in the current config, or null. Not a
/// bar to choosing it: one cable often carries both CAT and PTT.</param>
/// <param name="Accessible">False when the node's user may not open the device.</param>
public sealed record PttScanDevice(
    string Spec,
    string Name,
    string Method,
    string? ClaimedBy,
    bool Accessible);
