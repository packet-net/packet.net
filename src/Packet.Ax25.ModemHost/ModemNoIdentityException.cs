namespace Packet.Ax25.ModemHost;

/// <summary>
/// A frame could not go on air because the modem has no callsign yet. The message says so in
/// one line.
/// </summary>
public sealed class ModemNoIdentityException(string message) : InvalidOperationException(message);
