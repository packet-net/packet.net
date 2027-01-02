using Packet.Node.Core.Audio;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Radios;
using Packet.SoundModem.Linux;

namespace Packet.Node.Tests.Audio;

/// <summary>What the port editor's Audio device and PTT pickers are offered.</summary>
[Trait("Category", "Node")]
public sealed class AudioDeviceScannerTests
{
    private static readonly RadioInterface Cm108 = Card("C-Media USB PnP Sound Device", 1, "Device", 0, 0) with
    {
        Kind = RadioInterfaceKind.Cm108,
        Hidraw = "/dev/hidraw-pdn-test",
    };

    private static readonly RadioInterface Codec = Card("USB Audio CODEC", 2, "CODEC", 0, 0);

    private static RadioInterface Card(string name, int number, string id, int? capture, int? playback) =>
        new(name, RadioInterfaceKind.SoundCard, new AlsaCard(number, id, capture, playback), null, null, id, null, null, null);

    private static AudioDeviceScanner Scanner(
        IReadOnlyList<RadioInterface> interfaces, IReadOnlyList<string>? serial = null,
        bool canOpen = true, string? byIdDirectory = null) =>
        new(() => interfaces, () => serial ?? [], (_, _) => canOpen,
            new SerialByIdResolver(byIdDirectory ?? Path.Combine(Path.GetTempPath(), "pdn-no-such-by-id")));

    private static NodeConfig Config(params TransportConfig[] transports) => new()
    {
        SchemaVersion = 1,
        Identity = new Identity { Callsign = "M0LTE-1" },
        Ports = [.. transports.Select((t, i) => new PortConfig { Id = $"p{i}", Enabled = true, Transport = t })],
    };

    [Fact]
    public void A_card_is_offered_by_id_with_the_PTT_on_the_same_interface()
    {
        var scan = Scanner([Cm108, Codec]).Scan(Config());

        scan.AudioDevices.Select(d => d.Device).Should().Equal("plughw:CARD=Device,DEV=0", "plughw:CARD=CODEC,DEV=0");
        scan.AudioDevices[0].SuggestedPtt.Should().Be("cm108:/dev/hidraw-pdn-test");
        scan.AudioDevices[1].SuggestedPtt.Should().BeNull();
        scan.PttDevices.Should().ContainSingle().Which.Spec.Should().Be(scan.AudioDevices[0].SuggestedPtt);
    }

    [Fact]
    public void A_card_that_cannot_both_hear_and_speak_on_one_device_is_left_out()
    {
        Scanner([
            Card("Webcam", 1, "Cam", 0, null),
            Card("HDMI", 2, "HDMI", null, 3),
            Card("Split", 3, "Split", 0, 1),
        ]).Scan(Config()).AudioDevices.Should().BeEmpty();
    }

    [Theory]
    [InlineData("plughw:2,0")]
    [InlineData("hw:2")]
    [InlineData("hw:CODEC")]
    [InlineData("plughw:CARD=CODEC,DEV=0")]
    [InlineData("plughw:DEV=0,CARD=2")]
    public void A_card_in_use_is_marked_however_the_config_spells_it(string device)
    {
        foreach (TransportConfig transport in new TransportConfig[]
        {
            new SoundModemTransportConfig { Device = device },
            new OfdmFmTransportConfig { Device = device },
        })
        {
            var scan = Scanner([Cm108, Codec]).Scan(Config(transport));
            scan.AudioDevices[0].ClaimedBy.Should().BeNull();
            scan.AudioDevices[1].ClaimedBy.Should().Be("port 'p0'");
        }
    }

    [Theory]
    [InlineData("default")]
    [InlineData("flex:192.168.1.5")]
    [InlineData("flex:1")]
    [InlineData("hw:Unplugged")]
    [InlineData("")]
    public void A_device_that_names_no_present_card_claims_nothing(string device) =>
        Scanner([Cm108, Codec]).Scan(Config(new SoundModemTransportConfig { Device = device }))
            .AudioDevices.Should().OnlyContain(d => d.ClaimedBy == null);

    [Fact]
    public void The_ARDOP_and_paging_services_claim_their_card_only_while_enabled()
    {
        var config = Config() with { Ardop = new ArdopConfig { Enabled = true, Device = "hw:1" } };
        Scanner([Cm108]).Scan(config).AudioDevices[0].ClaimedBy.Should().Be("the ARDOP service");

        var off = config with { Ardop = config.Ardop! with { Enabled = false } };
        Scanner([Cm108]).Scan(off).AudioDevices[0].ClaimedBy.Should().BeNull();
    }

    [Fact]
    public void A_disabled_port_leaves_its_card_free()
    {
        var config = Config(new SoundModemTransportConfig { Device = "hw:2" });
        config = config with { Ports = [config.Ports[0] with { Enabled = false }] };
        Scanner([Codec]).Scan(config).AudioDevices[0].ClaimedBy.Should().BeNull();
    }

    [Fact]
    public void A_serial_port_on_the_card_is_not_guessed_to_be_its_PTT() =>
        Scanner([Codec with { SerialPort = "/dev/ttyPDN0" }]).Scan(Config())
            .AudioDevices[0].SuggestedPtt.Should().BeNull();

    [Fact]
    public void A_malformed_path_in_the_config_does_not_break_the_listing() =>
        Scanner([Codec]).Scan(Config(new SoundModemTransportConfig { Ptt = "serial:/dev/\0" }))
            .AudioDevices.Should().ContainSingle();

    [Fact]
    public void Hardware_whose_device_nodes_are_absent_is_left_out()
    {
        // A container sees the host's sysfs, but only the nodes it was given.
        AudioDeviceScanner.WithDeviceNodes([Cm108, Codec], _ => false).Should().BeEmpty();

        var cardOnly = AudioDeviceScanner.WithDeviceNodes([Cm108, Codec], n => n.StartsWith("/dev/snd/pcmC1", StringComparison.Ordinal));
        cardOnly.Should().ContainSingle().Which.Should().Be(Cm108 with { Hidraw = null });

        AudioDeviceScanner.WithDeviceNodes([Cm108, Codec], _ => true).Should().Equal(Cm108, Codec);
    }

    [Fact]
    public void This_machines_own_devices_can_be_listed() =>
        new AudioDeviceScanner().Scan(Config()).AudioDevices.Should().OnlyContain(d => d.Device.StartsWith("plughw:CARD="));

    [Fact]
    public void Every_serial_port_offers_RTS_and_DTR_and_says_what_else_uses_it()
    {
        var scan = Scanner([], ["/dev/ttyPDN0"]).Scan(
            Config(new SoundModemTransportConfig { Device = "default", Ptt = "serial:/dev/ttyPDN0:dtr" }));

        scan.PttDevices.Select(p => p.Spec).Should().Equal("serial:/dev/ttyPDN0:rts", "serial:/dev/ttyPDN0:dtr");
        scan.PttDevices.Should().OnlyContain(p => p.ClaimedBy == "port 'p0' PTT");
    }

    [Fact]
    public void Every_offered_value_is_one_the_validator_accepts()
    {
        var dir = Directory.CreateTempSubdirectory("pdn-by-id-").FullName;
        try
        {
            // A by-id name with colons in it cannot be written in a colon-separated PTT spec.
            var plain = Path.Combine(dir, "ttyA");
            var colons = Path.Combine(dir, "ttyB");
            var byId = Directory.CreateDirectory(Path.Combine(dir, "by-id")).FullName;
            foreach (var (node, link) in new[] { (plain, "usb-FTDI-if00"), (colons, "usb-Espressif_68:B6:B3-if00") })
            {
                File.WriteAllText(node, "");
                File.CreateSymbolicLink(Path.Combine(byId, link), node);
            }

            var scan = Scanner([Cm108], [plain, colons], byIdDirectory: byId).Scan(Config());

            scan.PttDevices.Should().Contain(p => p.Spec == $"serial:{byId}/usb-FTDI-if00:rts");
            scan.PttDevices.Should().Contain(p => p.Spec == $"serial:{colons}:rts");
            var validator = new OfdmFmValidator();
            foreach (var ptt in scan.PttDevices)
            {
                validator.Validate(new OfdmFmTransportConfig { Device = scan.AudioDevices[0].Device, Ptt = ptt.Spec })
                    .IsValid.Should().BeTrue(ptt.Spec);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_device_the_node_may_not_open_is_still_listed_and_says_so()
    {
        var scan = Scanner([Cm108], ["/dev/ttyPDN0"], canOpen: false).Scan(Config());

        scan.AudioDevices.Should().OnlyContain(d => !d.Accessible).And.HaveCount(1);
        scan.PttDevices.Should().OnlyContain(d => !d.Accessible).And.HaveCount(3);
    }

    [Theory]
    [InlineData(11)]
    [InlineData(16)]
    public void The_editors_two_bandwidths_are_valid(double khz) =>
        new OfdmFmValidator().Validate(new OfdmFmTransportConfig { OccupiedBandwidthKhz = khz }).IsValid.Should().BeTrue();
}
