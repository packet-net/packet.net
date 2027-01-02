using Packet.Node.Core.Api;
using Packet.Node.Core.Configuration;

namespace Packet.Node.Core.Audio;

/// <summary>Lists the sound cards and PTT lines a port could use. The seam behind
/// <c>GET /api/v1/audio/devices</c>.</summary>
public interface IAudioDeviceScanner
{
    /// <summary>List them, marking what <paramref name="current"/> already uses. Leave the port
    /// being edited out of <paramref name="current"/>, or it is told its own card is taken.</summary>
    AudioDeviceScan Scan(NodeConfig current);
}
