using System.Globalization;
using Packet.Node.Core.Api;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Modems;
using Packet.Node.Core.Radios;
using Packet.Node.Core.Rigs;
using Packet.SoundModem.FlexRadio;
using Packet.SoundModem.Linux;

namespace Packet.Node.Core.Audio;

/// <summary>
/// The production <see cref="IAudioDeviceScanner"/>, over pdn-soundmodem's Linux interface
/// discovery. Passive: it reads sysfs and asks the kernel about permissions, and never opens a
/// sound card, a hidraw node or a serial port. Off Linux it lists serial lines only.
/// </summary>
public sealed class AudioDeviceScanner : IAudioDeviceScanner
{
    private readonly Func<IReadOnlyList<RadioInterface>> discover;
    private readonly Func<IReadOnlyList<string>> serialPorts;
    private readonly Func<RadioInterface, PttMethod, bool> canOpen;
    private readonly SerialByIdResolver byId;

    /// <summary>Build the scanner. Each collaborator is injectable for tests; null takes the
    /// machine's own.</summary>
    /// <param name="discover">The sound cards and what shares their USB device.</param>
    /// <param name="serialPorts">Serial device paths that could carry a PTT line.</param>
    /// <param name="canOpen">Whether this process may open an interface's card and PTT line.</param>
    /// <param name="byId">udev by-id resolver.</param>
    public AudioDeviceScanner(
        Func<IReadOnlyList<RadioInterface>>? discover = null,
        Func<IReadOnlyList<string>>? serialPorts = null,
        Func<RadioInterface, PttMethod, bool>? canOpen = null,
        SerialByIdResolver? byId = null)
    {
        this.discover = discover ?? DiscoverInterfaces;
        this.serialPorts = serialPorts ?? ModemScanner.EnumerateCandidateDevices;
        this.canOpen = canOpen ?? CanOpen;
        this.byId = byId ?? new SerialByIdResolver();
    }

    /// <inheritdoc/>
    public AudioDeviceScan Scan(NodeConfig current)
    {
        ArgumentNullException.ThrowIfNull(current);

        var interfaces = discover();
        var cardClaims = CardClaims(current, interfaces);
        var pttClaims = PttClaims(current);

        var audio = new List<AudioScanDevice>();
        var ptt = new List<PttScanDevice>();
        foreach (var found in interfaces)
        {
            // One `device:` serves both directions, so the card needs capture and playback on the
            // same PCM number. A webcam microphone or an HDMI output is not a port.
            if (found.Card is not { CapturePcm: { } pcm } card || pcm != card.PlaybackPcm)
            {
                continue;
            }

            var cm108 = found.Hidraw is null ? null : $"cm108:{found.Hidraw}";
            audio.Add(new AudioScanDevice(
                pcm,
                found.Name,
                // Only GPIO is suggested. A serial port on the same USB device may be CAT, and which
                // line keys it differs between interfaces.
                cm108,
                cardClaims.GetValueOrDefault(card.Number),
                canOpen(found with { Hidraw = null }, PttMethod.None)));

            if (cm108 is not null)
            {
                ptt.Add(new PttScanDevice(
                    cm108,
                    $"{found.Name}, GPIO 3 ({found.Hidraw})",
                    "cm108",
                    pttClaims.GetValueOrDefault(ClaimedSerialDevices.Canonicalise(found.Hidraw!)),
                    canOpen(found with { Card = null }, PttMethod.Cm108Hid)));
            }
        }

        foreach (var kernelPath in serialPorts())
        {
            var claimedBy = pttClaims.GetValueOrDefault(ClaimedSerialDevices.Canonicalise(kernelPath));
            var accessible = canOpen(
                new RadioInterface(kernelPath, RadioInterfaceKind.SoundCard, null, null, kernelPath, kernelPath, null, null, null),
                PttMethod.Serial);
            var label = byId.Resolve(kernelPath) is { } link
                ? $"{Path.GetFileName(link)} ({kernelPath})"
                : kernelPath;
            foreach (var line in new[] { "rts", "dtr" })
            {
                ptt.Add(new PttScanDevice(
                    SerialSpec(kernelPath, line), $"{line.ToUpperInvariant()} on {label}", "serial", claimedBy, accessible));
            }
        }

        return new AudioDeviceScan(audio, ptt);
    }

    /// <summary>
    /// <c>serial:&lt;device&gt;:rts</c>, by the stable by-id name where there is one. The spec is
    /// colon-separated, so a by-id name with a colon in it (an ESP32's USB serial is its MAC
    /// address) cannot be written in one; those keep the kernel path.
    /// </summary>
    private string SerialSpec(string device, string line)
    {
        var kernelPath = ClaimedSerialDevices.Canonicalise(device);
        var stable = byId.Resolve(device);
        return $"serial:{(stable is null || stable.Contains(':', StringComparison.Ordinal) ? kernelPath : stable)}:{line}";
    }

    // Who uses each card, by card number, however the config spells the device. A disabled port
    // holds no card, so its card stays free to pick.
    private static Dictionary<int, string> CardClaims(NodeConfig config, IReadOnlyList<RadioInterface> interfaces)
    {
        var claims = new Dictionary<int, string>();
        void Claim(string? device, string by)
        {
            if (CardNumber(device, interfaces) is { } number)
            {
                claims.TryAdd(number, by);
            }
        }

        foreach (var port in config.Ports.Where(p => p.Enabled))
        {
            Claim(SoundTransport(port.Transport).Device, $"port '{port.Id}'");
        }
        if (config.Ardop is { Enabled: true } ardop)
        {
            Claim(ardop.Device, "the ARDOP service");
        }
        if (config.Paging is { Enabled: true } paging)
        {
            Claim(paging.Device, "the paging service");
        }
        return claims;
    }

    // Who names each serial or hidraw device, by canonical path.
    private static Dictionary<string, string> PttClaims(NodeConfig config)
    {
        var claims = new Dictionary<string, string>(ClaimedSerialDevices.Collect(config), StringComparer.Ordinal);
        void Claim(string? spec, string by)
        {
            var parts = (spec ?? "").Split(':');
            if (parts is ["serial" or "cm108", { Length: > 0 } device, ..])
            {
                claims.TryAdd(ClaimedSerialDevices.Canonicalise(device), by);
            }
        }

        foreach (var port in config.Ports)
        {
            Claim(SoundTransport(port.Transport).Ptt, $"port '{port.Id}' PTT");
        }
        if (config.Ardop is { Enabled: true } ardop)
        {
            Claim(ardop.Ptt, "the ARDOP service's PTT");
        }
        if (config.Paging is { Enabled: true } paging)
        {
            Claim(paging.Ptt, "the paging service's PTT");
        }
        return claims;
    }

    private static (string? Device, string? Ptt) SoundTransport(TransportConfig transport) => transport switch
    {
        SoundModemTransportConfig s => (s.Device, s.Ptt),
        OfdmFmTransportConfig o => (o.Device, o.Ptt),
        _ => (null, null),
    };

    /// <summary>
    /// The card an ALSA name opens: <c>plughw:1,0</c>, <c>hw:CODEC</c> and
    /// <c>plughw:CARD=CODEC,DEV=0</c> may all be one card. Null for a name that does not say
    /// (<c>default</c>, a <c>flex:</c> device) or a card that is not plugged in.
    /// </summary>
    internal static int? CardNumber(string? device, IReadOnlyList<RadioInterface> interfaces)
    {
        var colon = device?.IndexOf(':', StringComparison.Ordinal) ?? -1;
        if (colon < 0 || FlexDevice.IsFlex(device!))
        {
            return null;
        }

        var arguments = device![(colon + 1)..].Split(',');
        var card = Array.Find(arguments, a => a.StartsWith("CARD=", StringComparison.Ordinal))?[5..]
            ?? arguments[0];
        return int.TryParse(card, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : interfaces.FirstOrDefault(i => i.Card?.Id == card)?.Card?.Number;
    }

    private static IReadOnlyList<RadioInterface> DiscoverInterfaces() =>
        OperatingSystem.IsLinux() ? WithDeviceNodes(RadioInterfaces.Discover(), File.Exists) : [];

    /// <summary>
    /// Only what has device nodes to open. In a container sysfs shows the host's cards and hidraw
    /// devices whether or not their nodes were passed in.
    /// </summary>
    internal static IReadOnlyList<RadioInterface> WithDeviceNodes(
        IReadOnlyList<RadioInterface> interfaces, Func<string, bool> exists) =>
        [.. interfaces
            .Where(i => i.Card is { } card
                && (card.CaptureNode is not { } capture || exists(capture))
                && (card.PlaybackNode is not { } playback || exists(playback)))
            .Select(i => i.Hidraw is { } hidraw && !exists(hidraw) ? i with { Hidraw = null } : i)];

    // A node that has gone is not a permission problem; the next listing leaves it out.
    private static bool CanOpen(RadioInterface device, PttMethod ptt) =>
        !OperatingSystem.IsLinux() || DeviceAccess.Check(device, ptt).All(p => p.Missing || p.Purpose == DevicePurpose.Mixer);
}
