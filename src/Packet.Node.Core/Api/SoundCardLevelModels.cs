namespace Packet.Node.Core.Api;

/// <summary>One of a sound card's two levels, in dB.</summary>
/// <param name="Control">The card's own name for the control, or null where the level is made in
/// software alone because the card has no transmit control with a dB scale.</param>
/// <param name="Db">The level now. For transmit, the card's control plus the software part.</param>
/// <param name="MinDb">The least it can be set to.</param>
/// <param name="MaxDb">The most.</param>
/// <param name="CardDb">The card's part, as it reads back.</param>
/// <param name="TrimDb">The software part: 0 or less, and always 0 for receive.</param>
/// <param name="Set">True once the level has been set here, from when the node holds it.</param>
public sealed record SoundCardLevel(
    string? Control, double Db, double MinDb, double MaxDb, double? CardDb, double TrimDb, bool Set);

/// <summary>Something on the card the node keeps switched off.</summary>
/// <param name="Control">The card's own name for it.</param>
/// <param name="What"><c>agc</c>, <c>boost</c>, <c>monitor</c> or <c>effect</c>.</param>
/// <param name="Off">What the card reads back. False means it would not switch off.</param>
public sealed record SoundCardHeldOff(string Control, string What, bool Off);

/// <summary>A sound card's mixer as the node holds it.</summary>
/// <param name="Receive">The capture level, or null when the card has none in dB.</param>
/// <param name="Transmit">The playback level, or null when the card cannot be reached.</param>
/// <param name="HeldOff">Automatic gain, boost, monitoring and effects, all kept off.</param>
/// <param name="Problem">Why the mixer could not be read, or null.</param>
public sealed record SoundCardState(
    SoundCardLevel? Receive,
    SoundCardLevel? Transmit,
    IReadOnlyList<SoundCardHeldOff> HeldOff,
    string? Problem);

/// <summary>A sound card in the configuration, what uses it, and its levels
/// (<c>GET /api/v1/audio/levels</c>).</summary>
/// <param name="Id"><c>port:&lt;id&gt;</c>, <c>ardop</c> or <c>paging</c>.</param>
/// <param name="Name">The user of the card, for an operator.</param>
/// <param name="Device">The ALSA device.</param>
/// <param name="Mode">The modem.</param>
/// <param name="Fm">True when the modem runs over an FM radio, false for SSB.</param>
/// <param name="BandwidthKhz">An <c>ofdm-fm</c> port's occupied bandwidth cap.</param>
/// <param name="Running">Whether the card is open, which the meter and the test tone need.</param>
/// <param name="BurstPeak">What the modem's transmissions peak at, as a fraction of full scale.</param>
/// <param name="ToneAmplitude">What the test tone peaks at, on the same scale.</param>
/// <param name="Card">The card's mixer.</param>
public sealed record SoundCardLevels(
    string Id,
    string Name,
    string Device,
    string Mode,
    bool Fm,
    double? BandwidthKhz,
    bool Running,
    double BurstPeak,
    double ToneAmplitude,
    SoundCardState Card);

/// <summary>New levels, in dB. A null is left alone.</summary>
public sealed record SoundCardLevelRequest(double? ReceiveDb, double? TransmitDb);

/// <summary>A test tone to transmit.</summary>
public sealed record SoundCardToneRequest(double ToneHz, int Seconds);

/// <summary>The latest test tone.</summary>
/// <param name="State"><c>waiting</c> for a clear channel, <c>identifying</c>, <c>sending</c>,
/// <c>done</c> or <c>failed</c>.</param>
/// <param name="SecondsLeft">Of the tone, while it is being sent.</param>
/// <param name="Message">Why it failed.</param>
public sealed record SoundCardTone(
    string State, double ToneHz, int Seconds, int? SecondsLeft = null, string? Message = null);

/// <summary>A fifth of a second of the audio arriving from the card.</summary>
/// <param name="RmsDbfs">Its level, or null while the station transmits.</param>
/// <param name="PeakDbfs">Its loudest sample.</param>
/// <param name="Clipped">Whether the card ran out of range.</param>
public sealed record SoundCardReading(
    double? RmsDbfs, double? PeakDbfs, bool Clipped, bool Transmitting, SoundCardTone? Tone);
