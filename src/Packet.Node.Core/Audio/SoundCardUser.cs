using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;
using Packet.SoundModem.Modems;

namespace Packet.Node.Core.Audio;

/// <summary>Something in the configuration that uses a sound card: a port, ARDOP or paging.</summary>
/// <param name="Id"><c>port:&lt;id&gt;</c>, <c>ardop</c> or <c>paging</c>.</param>
/// <param name="Name">What an operator calls it.</param>
/// <param name="Device">The ALSA device.</param>
/// <param name="Mode">The modem.</param>
/// <param name="Fm">Whether the modem runs over an FM radio.</param>
/// <param name="BandwidthKhz">An <c>ofdm-fm</c> port's occupied bandwidth cap.</param>
/// <param name="BurstPeak">What its transmissions peak at, until the open port says.</param>
public sealed record SoundCardUser(
    string Id, string Name, string Device, string Mode, bool Fm, double? BandwidthKhz, double BurstPeak)
{
    /// <summary>Every user of a sound card in <paramref name="config"/>. A FlexRadio is not one.</summary>
    public static IEnumerable<SoundCardUser> All(NodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        foreach (PortConfig port in config.Ports)
        {
            SoundCardUser? card = port.Transport switch
            {
                SoundModemTransportConfig sm => new SoundCardUser(
                    $"port:{port.Id}", port.Id, sm.Device, sm.Mode,
                    ModemCatalog.RadioPathFor(sm.Mode) != RadioPath.Ssb, null, SoundCardSession.DefaultBurstPeak),
                OfdmFmTransportConfig fm => new SoundCardUser(
                    $"port:{port.Id}", port.Id, fm.Device, TransportKinds.OfdmFm, true, fm.OccupiedBandwidthKhz,
                    OfdmFmPortTransport.BurstPeak),
                _ => null,
            };
            if (card is not null && !SoundModemFlexDevice.IsFlex(card.Device))
            {
                yield return card;
            }
        }

        if (config.Ardop is { Enabled: true } ardop && !SoundModemFlexDevice.IsFlex(ardop.Device))
        {
            yield return new SoundCardUser("ardop", "ARDOP", ardop.Device, "ardop", false, null, SoundCardSession.DefaultBurstPeak);
        }

        if (config.Paging is { Enabled: true } paging && !SoundModemFlexDevice.IsFlex(paging.Device))
        {
            yield return new SoundCardUser("paging", "Paging", paging.Device, "pocsag", true, null, SoundCardSession.DefaultBurstPeak);
        }
    }
}
