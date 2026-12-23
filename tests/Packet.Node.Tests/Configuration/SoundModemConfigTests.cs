using Packet.Node.Core.Configuration;
using Packet.Node.Core.Transports;

namespace Packet.Node.Tests.Configuration;

public class SoundModemConfigTests
{
    private static readonly NodeConfigValidator Validator = new();

    private static NodeConfig Valid(TransportConfig transport) => new()
    {
        Identity = new Identity { Callsign = "M0LTE-1" },
        Ports = [new PortConfig { Id = "sm", Enabled = true, Transport = transport }],
    };

    [Fact]
    public void A_soundmodem_port_round_trips_through_yaml()
    {
        const string yaml = """
            identity:
              callsign: M0LTE-1
            ports:
              - id: sm
                enabled: true
                transport:
                  kind: soundmodem
                  device: plughw:1,0
                  captureRate: 48000
                  mode: bpsk300
                  frequency: 1500
                  ptt: cm108:/dev/hidraw0:3
            """;

        var reparsed = NodeConfigYaml.Parse(NodeConfigYaml.Serialize(NodeConfigYaml.Parse(yaml)));

        var transport = reparsed.Ports[0].Transport.Should().BeOfType<SoundModemTransportConfig>().Subject;
        transport.Device.Should().Be("plughw:1,0");
        transport.CaptureRate.Should().Be(48000);
        transport.Mode.Should().Be("bpsk300");
        transport.Frequency.Should().Be(1500);
        transport.Ptt.Should().Be("cm108:/dev/hidraw0:3");
        transport.DescribeEndpoint().Should().Be("soundmodem:plughw:1,0/bpsk300");
    }

    [Fact]
    public void Defaults_apply_when_only_the_kind_is_given()
    {
        const string yaml = """
            identity:
              callsign: M0LTE-1
            ports:
              - id: sm
                enabled: true
                transport:
                  kind: soundmodem
            """;

        var transport = NodeConfigYaml.Parse(yaml).Ports[0].Transport
            .Should().BeOfType<SoundModemTransportConfig>().Subject;
        transport.Device.Should().Be("default");
        transport.CaptureRate.Should().Be(48000);
        transport.Mode.Should().Be("afsk1200");
        transport.Ptt.Should().Be("");
    }

    [Fact]
    public void A_valid_soundmodem_port_validates()
    {
        Validator.Validate(Valid(new SoundModemTransportConfig
        {
            Mode = "fsk9600-il2p",
            CaptureRate = 48000,
        })).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("afsk1234")]
    [InlineData("il2p")]
    [InlineData("")]
    public void Unknown_modes_are_rejected(string mode)
    {
        var result = Validator.Validate(Valid(new SoundModemTransportConfig { Mode = mode }));
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("mode"));
    }

    [Fact]
    public void A_capture_rate_the_decimator_cannot_reach_is_rejected()
    {
        var result = Validator.Validate(Valid(new SoundModemTransportConfig
        {
            Mode = "afsk1200",
            CaptureRate = 44100, // not a multiple of 12000
        }));
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("captureRate"));
    }

    [Fact]
    public void Nine_Thousand_Six_Hundred_Requires_A_48k_Multiple()
    {
        var result = Validator.Validate(Valid(new SoundModemTransportConfig
        {
            Mode = "fsk9600",
            CaptureRate = 12000,
        }));
        result.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("serial:/dev/ttyUSB0")]
    [InlineData("serial:/dev/ttyUSB0:dtr")]
    [InlineData("cm108:/dev/hidraw0")]
    [InlineData("cm108:/dev/hidraw0:3")]
    [InlineData("")]
    public void Valid_ptt_specs_pass(string ptt)
    {
        Validator.Validate(Valid(new SoundModemTransportConfig { Ptt = ptt }))
            .IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("gpio:17")]
    [InlineData("serial:")]
    [InlineData("cm108:/dev/hidraw0:9")]
    [InlineData("serial:/dev/ttyUSB0:cts")]
    public void Invalid_ptt_specs_are_rejected(string ptt)
    {
        Validator.Validate(Valid(new SoundModemTransportConfig { Ptt = ptt }))
            .IsValid.Should().BeFalse();
    }

    [Fact]
    public void An_out_of_passband_frequency_is_rejected()
    {
        Validator.Validate(Valid(new SoundModemTransportConfig { Frequency = 5000 }))
            .IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("afsk1200-il2p-nocrc")]
    [InlineData("bpsk300-multi")]
    [InlineData("c4fsk9600")]
    [InlineData("c4fsk19200")]
    [InlineData("freedv-datac0")]
    [InlineData("freedv-datac14")]
    [InlineData("ms110d-wn0")]
    [InlineData("ms110d-wn13")]
    public void The_new_0_6_0_modes_validate(string mode)
    {
        // 48000 is a valid capture rate for every mode's DSP rate (12000 or 48000).
        Validator.Validate(Valid(new SoundModemTransportConfig { Mode = mode, CaptureRate = 48000 }))
            .IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData("ofdm-fm-narrow")]
    [InlineData("ofdm-fm-6k")]
    [InlineData("ofdm-fm-6k-fast")]
    [InlineData("ofdm-fm-8k")]
    [InlineData("ofdm-fm-8k-r56")]
    [InlineData("ofdm-fm-8k-r78")]
    [InlineData("ofdm-fm-8k-follow")]
    [InlineData("ofdm-fm-8k-adaptive")]
    public void A_removed_fixed_ofdm_fm_mode_is_refused_with_one_line_naming_the_port(string mode)
    {
        var result = Validator.Validate(Valid(new SoundModemTransportConfig { Mode = mode }));

        result.Errors.Select(e => e.ErrorMessage).Should().Equal(
            $"port sm: mode \"{mode}\" was removed; use an ofdm-fm port");
    }

    // A node upgraded with such a port in its stored config still starts; the port says why it is down.
    [Fact]
    public async Task A_port_on_a_removed_mode_does_not_open_and_says_why()
    {
        Func<Task> open = () => SoundModemFrameTransport.OpenAsync(new SoundModemTransportConfig { Mode = "ofdm-fm-8k" });

        await open.Should().ThrowAsync<NotSupportedException>()
            .WithMessage("mode \"ofdm-fm-8k\" was removed; use an ofdm-fm port");
    }

    [Fact]
    public void The_1200_baud_diversity_bank_is_not_exposed()
    {
        // bpsk1200-multi is a valid ModemCatalog mode but deliberately not surfaced by the node
        // (no over-the-air evidence for the bank at 1200 baud yet - bpsk1200 stays the legacy
        // single-carrier modem, via the override in SoundModemFrameTransport.CreateModem).
        Validator.Validate(Valid(new SoundModemTransportConfig { Mode = "bpsk1200-multi" }))
            .IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("c4fsk9600")]
    [InlineData("fsk4800-il2p")]
    public void A_frequency_on_a_baseband_mode_is_rejected(string mode)
    {
        // Baseband fsk*/c4fsk* run DC-to-Nyquist: there is no centre to move, and
        // ModemCatalog.Create throws on an override rather than ignoring it.
        var result = Validator.Validate(Valid(new SoundModemTransportConfig
        {
            Mode = mode,
            CaptureRate = 48000,
            Frequency = 1500,
        }));
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("frequency"));
    }

    [Theory]
    [InlineData("freedv-datac0")]
    [InlineData("freedv-datac14")]
    [InlineData("ms110d-wn0")]
    [InlineData("ms110d-wn13")]
    public void A_frequency_on_a_spec_fixed_mode_is_accepted(string mode)
    {
        // pdn-soundmodem 0.37.x gave the spec-fixed OFDM families a centre "by decoration"
        // (CentreSemantics.Shifted): the validated DSP stays on its native centre and
        // FrequencyShiftedModem translates the audio either side, so a band plan can place
        // them anywhere in the passband. On air nothing changes; the RF centre still sets
        // interop. Before 0.37 these refused an override alongside the baseband modes.
        Validator.Validate(Valid(new SoundModemTransportConfig
        {
            Mode = mode,
            CaptureRate = 48000,
            Frequency = 1500,
        })).IsValid.Should().BeTrue();
    }

    [Fact]
    public void The_bpsk_bank_knobs_validate()
    {
        Validator.Validate(Valid(new SoundModemTransportConfig
        {
            Mode = "bpsk300",
            OffsetPairs = 0,
            OffsetStepHz = 8.5,
            PskDetector = "coherent",
        })).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(-1, null, null)]
    [InlineData(null, 0.0, null)]
    [InlineData(null, null, "sideways")]
    public void Bad_bpsk_bank_knobs_are_rejected(int? offsetPairs, double? offsetStepHz, string? detector)
    {
        Validator.Validate(Valid(new SoundModemTransportConfig
        {
            Mode = "bpsk300",
            OffsetPairs = offsetPairs,
            OffsetStepHz = offsetStepHz,
            PskDetector = detector,
        })).IsValid.Should().BeFalse();
    }

    [Fact]
    public void A_flex_device_with_slice_tuning_round_trips_through_yaml()
    {
        const string yaml = """
            identity:
              callsign: M0LTE-1
            ports:
              - id: sm
                enabled: true
                transport:
                  kind: soundmodem
                  device: "flex:discover:B"
                  mode: bpsk300
                  flex:
                    frequency: "10.147600"
                    antenna: ANT2
                    mode: DIGU
                    daxChannel: "2"
            """;

        var reparsed = NodeConfigYaml.Parse(NodeConfigYaml.Serialize(NodeConfigYaml.Parse(yaml)));

        var transport = reparsed.Ports[0].Transport.Should().BeOfType<SoundModemTransportConfig>().Subject;
        transport.Device.Should().Be("flex:discover:B");
        transport.Flex.Should().NotBeNull();
        transport.Flex!.Frequency.Should().Be("10.147600");
        transport.Flex.Antenna.Should().Be("ANT2");
        transport.Flex.Mode.Should().Be("DIGU");
        transport.Flex.DaxChannel.Should().Be("2");
    }

    [Fact]
    public void A_flex_device_rejects_a_configured_ptt()
    {
        // A flex: device keys itself over CAT — a PTT spec would be ignored, so it is rejected.
        Validator.Validate(Valid(new SoundModemTransportConfig
        {
            Device = "flex:discover",
            Mode = "afsk1200",
            Ptt = "cm108:/dev/hidraw0",
        })).IsValid.Should().BeFalse();
    }

    [Fact]
    public void A_flex_device_is_exempt_from_capture_rate_divisibility()
    {
        // Flex supplies its own DAX clock, so captureRate is irrelevant — a value that would be
        // rejected for an ALSA device still validates here.
        Validator.Validate(Valid(new SoundModemTransportConfig
        {
            Device = "flex:discover",
            Mode = "afsk1200",
            CaptureRate = 44100,
        })).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Bank_knobs_and_a_fractional_frequency_round_trip_through_yaml()
    {
        var original = new SoundModemTransportConfig
        {
            Device = "plughw:1,0",
            Mode = "bpsk300",
            CaptureRate = 12000,
            Frequency = 1500.5,           // fractional — would truncate to 1500 with the old int parse
            OffsetPairs = 2,
            OffsetStepHz = 12.5,
            PskDetector = "coherent",
        };

        var reparsed = NodeConfigYaml.Parse(NodeConfigYaml.Serialize(Valid(original)));

        var transport = reparsed.Ports[0].Transport.Should().BeOfType<SoundModemTransportConfig>().Subject;
        transport.Frequency.Should().Be(1500.5);
        transport.OffsetPairs.Should().Be(2);
        transport.OffsetStepHz.Should().Be(12.5);
        transport.PskDetector.Should().Be("coherent");
    }
}
