using Microsoft.Extensions.Time.Testing;
using Packet.Node.Core.Configuration;
using Packet.Node.Tests.Support;

namespace Packet.Node.Tests.Configuration;

/// <summary>
/// The <c>ofdm-fm</c> port's configuration surface: the three settings (device, PTT, the optional
/// occupied-bandwidth cap), the optional raw capture block, the YAML and JSON converters, the
/// SQLite store and the validator.
/// </summary>
public class OfdmFmConfigTests
{
    private static readonly NodeConfigValidator Validator = new();

    private static NodeConfig Valid(TransportConfig transport) => new()
    {
        Identity = new Identity { Callsign = "M0LTE-1" },
        Ports = [new PortConfig { Id = "ofdm", Enabled = true, Transport = transport }],
    };

    [Fact]
    public void An_ofdm_fm_port_round_trips_through_yaml()
    {
        const string yaml = """
            identity:
              callsign: M0LTE-1
            ports:
              - id: ofdm
                enabled: true
                transport:
                  kind: ofdm-fm
                  device: plughw:1,0
                  ptt: cm108:/dev/hidraw0:3
                  occupiedBandwidthKhz: 11
            """;

        var reparsed = NodeConfigYaml.Parse(NodeConfigYaml.Serialize(NodeConfigYaml.Parse(yaml)));

        var transport = reparsed.Ports[0].Transport.Should().BeOfType<OfdmFmTransportConfig>().Subject;
        transport.Device.Should().Be("plughw:1,0");
        transport.Ptt.Should().Be("cm108:/dev/hidraw0:3");
        transport.OccupiedBandwidthKhz.Should().Be(11);
        transport.DescribeEndpoint().Should().Be("ofdm-fm:plughw:1,0");
    }

    [Fact]
    public void An_ofdm_fm_port_round_trips_through_json()
    {
        var config = Valid(new OfdmFmTransportConfig
        {
            Device = "plughw:2,0",
            Ptt = "serial:/dev/ttyUSB0:rts",
            OccupiedBandwidthKhz = 16,
        });

        var transport = NodeConfigJson.Deserialize(NodeConfigJson.Serialize(config))
            .Ports[0].Transport.Should().BeOfType<OfdmFmTransportConfig>().Subject;

        transport.Device.Should().Be("plughw:2,0");
        transport.Ptt.Should().Be("serial:/dev/ttyUSB0:rts");
        transport.OccupiedBandwidthKhz.Should().Be(16);
    }

    [Fact]
    public void An_ofdm_fm_port_round_trips_through_the_sqlite_store()
    {
        var config = Valid(new OfdmFmTransportConfig
        {
            Device = "plughw:1,0",
            Ptt = "cm108:/dev/hidraw0:3",
            OccupiedBandwidthKhz = 11,
            RawCapture = new OfdmFmRawCaptureConfig
            {
                Path = "/var/lib/packetnet/raw",
                ChunkMinutes = 5,
                MaxBytes = 17179869184,
            },
        });
        var store = new SqliteConfigStore(TestPaths.NewPath("ofdm-cfg", ".db"), new FakeTimeProvider());

        store.Save(config).Should().BeTrue();
        var (loaded, _) = store.Load()!.Value;

        loaded.Ports.Should().Equal(config.Ports, "the ofdm-fm transport must round-trip by value");
        NodeConfigJson.Serialize(loaded).Should().Be(NodeConfigJson.Serialize(config));
    }

    [Fact]
    public void Raw_capture_round_trips_through_yaml_with_soundmodem_defaults()
    {
        const string yaml = """
            identity:
              callsign: M0LTE-1
            ports:
              - id: ofdm
                enabled: true
                transport:
                  kind: ofdm-fm
                  device: plughw:1,0
                  rawCapture:
                    path: /var/lib/packetnet/raw
            """;

        var parsed = NodeConfigYaml.Parse(yaml);
        var raw = parsed.Ports[0].Transport.Should().BeOfType<OfdmFmTransportConfig>()
            .Which.RawCapture.Should().BeOfType<OfdmFmRawCaptureConfig>().Subject;
        raw.Path.Should().Be("/var/lib/packetnet/raw");
        raw.MaxBytes.Should().Be(4L * 1024 * 1024 * 1024);
        raw.ChunkMinutes.Should().Be(15);

        const string sized = """
            identity:
              callsign: M0LTE-1
            ports:
              - id: ofdm
                enabled: true
                transport:
                  kind: ofdm-fm
                  device: plughw:1,0
                  rawCapture:
                    path: /var/lib/packetnet/raw
                    maxBytes: 17179869184
                    chunkMinutes: 5
            """;
        var reparsed = NodeConfigYaml.Parse(NodeConfigYaml.Serialize(NodeConfigYaml.Parse(sized)));
        var transport = reparsed.Ports[0].Transport.Should().BeOfType<OfdmFmTransportConfig>().Subject;
        transport.RawCapture.Should().Be(new OfdmFmRawCaptureConfig
        {
            Path = "/var/lib/packetnet/raw",
            MaxBytes = 17179869184,
            ChunkMinutes = 5,
        });
    }

    [Fact]
    public void Raw_capture_round_trips_through_json()
    {
        var config = Valid(new OfdmFmTransportConfig
        {
            Device = "plughw:2,0",
            RawCapture = new OfdmFmRawCaptureConfig
            {
                Path = "/var/lib/packetnet/raw",
                ChunkMinutes = 5,
                MaxBytes = 17179869184,
            },
        });

        var transport = NodeConfigJson.Deserialize(NodeConfigJson.Serialize(config))
            .Ports[0].Transport.Should().BeOfType<OfdmFmTransportConfig>().Subject;

        transport.RawCapture.Should().Be(new OfdmFmRawCaptureConfig
        {
            Path = "/var/lib/packetnet/raw",
            ChunkMinutes = 5,
            MaxBytes = 17179869184,
        });
    }

    [Fact]
    public void Raw_capture_validation_refuses_missing_path_and_non_positive_bounds()
    {
        Validator.Validate(Valid(new OfdmFmTransportConfig { Device = "default" }))
            .IsValid.Should().BeTrue("no rawCapture block means off");

        Validator.Validate(Valid(new OfdmFmTransportConfig
        {
            RawCapture = new OfdmFmRawCaptureConfig { Path = "/var/lib/packetnet/raw" },
        })).IsValid.Should().BeTrue();

        Validator.Validate(Valid(new OfdmFmTransportConfig
        {
            RawCapture = new OfdmFmRawCaptureConfig(),
        })).Errors.Should().Contain(e => e.ErrorMessage.Contains("rawCapture.path"));

        Validator.Validate(Valid(new OfdmFmTransportConfig
        {
            RawCapture = new OfdmFmRawCaptureConfig { Path = "raw", MaxBytes = 0 },
        })).Errors.Should().Contain(e => e.ErrorMessage.Contains("maxBytes"));

        Validator.Validate(Valid(new OfdmFmTransportConfig
        {
            RawCapture = new OfdmFmRawCaptureConfig { Path = "raw", ChunkMinutes = 0 },
        })).Errors.Should().Contain(e => e.ErrorMessage.Contains("chunkMinutes"));
    }

    [Fact]
    public void Defaults_apply_when_only_the_kind_is_given()
    {
        const string yaml = """
            identity:
              callsign: M0LTE-1
            ports:
              - id: ofdm
                enabled: true
                transport:
                  kind: ofdm-fm
            """;

        var transport = NodeConfigYaml.Parse(yaml).Ports[0].Transport
            .Should().BeOfType<OfdmFmTransportConfig>().Subject;
        transport.Device.Should().Be("default");
        transport.Ptt.Should().Be("");
        transport.OccupiedBandwidthKhz.Should().BeNull();
    }

    [Fact]
    public void A_valid_ofdm_fm_port_validates()
    {
        Validator.Validate(Valid(new OfdmFmTransportConfig
        {
            Device = "plughw:1,0",
            Ptt = "cm108:/dev/hidraw0:3",
            OccupiedBandwidthKhz = 11,
        })).IsValid.Should().BeTrue();

        Validator.Validate(Valid(new OfdmFmTransportConfig { Device = "default" }))
            .IsValid.Should().BeTrue("the cap is optional");
    }

    [Fact]
    public void A_missing_device_is_rejected()
    {
        var result = Validator.Validate(Valid(new OfdmFmTransportConfig { Device = "" }));
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("device"));
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("serial:")]
    [InlineData("cm108:/dev/hidraw0:9")]
    [InlineData("cm108:/dev/hidraw0:zero")]
    public void A_bad_ptt_spec_is_rejected(string ptt)
    {
        Validator.Validate(Valid(new OfdmFmTransportConfig { Ptt = ptt }))
            .IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("serial:/dev/ttyUSB0")]
    [InlineData("serial:/dev/ttyUSB0:dtr")]
    [InlineData("cm108:/dev/hidraw0")]
    [InlineData("cm108:/dev/hidraw0:3")]
    public void A_valid_ptt_spec_passes(string ptt)
    {
        Validator.Validate(Valid(new OfdmFmTransportConfig { Ptt = ptt }))
            .IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(4)]
    [InlineData(double.NaN)]
    public void A_cap_no_burst_can_meet_is_rejected(double khz)
    {
        var result = Validator.Validate(Valid(new OfdmFmTransportConfig { OccupiedBandwidthKhz = khz }));
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("occupiedBandwidthKhz"));
    }

    [Fact]
    public void The_shortest_cap_the_station_can_meet_is_accepted()
    {
        Validator.Validate(Valid(new OfdmFmTransportConfig
        {
            OccupiedBandwidthKhz = M0LTE.OfdmFm.Station.MinimumOccupiedBandwidthKhz,
        })).IsValid.Should().BeTrue();
    }

    // #1103: an ofdm-fm port takes its carrier from a cabled Tait. #1106 built that without a
    // config that passes the validator, so these load the operator's YAML through the parser and
    // the validator, as a first boot does.
    private const string CabledTaitYaml = """
        identity:
          callsign: M0LTE-1
        ports:
          - id: ofdm
            enabled: true
            transport:
              kind: ofdm-fm
              device: "plughw:CARD=Tait1,DEV=0"
              ptt: cm108:/dev/hidraw0
            radio:
              kind: tait-ccdi
              {0}
        """;

    [Theory]
    [InlineData("port: /dev/serial/by-id/usb-TaitInterface-if00-port0")]
    [InlineData("serial: \"1G000123\"")]
    public void A_cabled_tait_on_an_ofdm_fm_port_validates(string binding)
    {
        var config = NodeConfigYaml.Parse(CabledTaitYaml.Replace("{0}", binding, StringComparison.Ordinal));

        var result = Validator.Validate(config);

        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors.Select(e => e.ErrorMessage)));
        config.Ports[0].Transport.Should().BeOfType<OfdmFmTransportConfig>();
        config.Ports[0].Radio!.Kind.Should().Be("tait-ccdi");
    }

    [Fact]
    public void A_head_end_bound_radio_on_an_ofdm_fm_port_is_refused()
    {
        // The port's audio is on this machine, so its radio is too: a radio on a head-end
        // elsewhere would be the split pair the head-end rule exists to refuse.
        var config = NodeConfigYaml.Parse(CabledTaitYaml.Replace(
            "{0}", "headEndId: he1\n      deviceId: tait-1", StringComparison.Ordinal));

        var result = Validator.Validate(config);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.ErrorMessage.Contains("head-end-bound radio"));
    }

    [Theory]
    [InlineData("serial:/dev/ttyUSB0", false)]
    [InlineData("serial:/dev/ttyUSB0:dtr", false)]
    [InlineData("serial:/dev/ttyUSB1:rts", true)]
    [InlineData("cm108:/dev/hidraw0", true)]
    [InlineData("", true)]
    public void A_serial_ptt_line_may_not_be_the_radio_control_port(string ptt, bool valid)
    {
        var config = new NodeConfig
        {
            Identity = new Identity { Callsign = "M0LTE-1" },
            Ports =
            [
                new PortConfig
                {
                    Id = "ofdm",
                    Enabled = true,
                    Transport = new OfdmFmTransportConfig { Device = "plughw:1,0", Ptt = ptt },
                    Radio = new PortRadioConfig { Kind = "tait-ccdi", Port = "/dev/ttyUSB0" },
                },
            ],
        };

        var result = Validator.Validate(config);

        result.IsValid.Should().Be(valid, string.Join("; ", result.Errors.Select(e => e.ErrorMessage)));
        if (!valid)
        {
            result.Errors.Should().Contain(e => e.ErrorMessage.Contains("name the same serial device"));
        }
    }
}
