namespace Packet.Node.Core.Hosting;

/// <summary>
/// The node's own writable state directory: the directory the node keeps <c>pdn.db</c> in, which
/// is the packaged unit's <c>WorkingDirectory</c> (<c>/var/lib/packetnet</c>) or wherever an
/// operator's <c>--db</c> / <c>PACKETNET_DB</c> points. Per-port persistent state that is not in
/// the database lives under this directory (the OFDM-FM identification notes under
/// <c>ofdm-fm/</c>), so a dev node keeps them beside its database rather than in a packaged path.
/// </summary>
/// <param name="Path">An absolute directory the node process can write.</param>
public sealed record NodeStateDirectory(string Path);
