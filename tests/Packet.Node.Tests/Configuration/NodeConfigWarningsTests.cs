using Packet.Node.Core.Configuration;

namespace Packet.Node.Tests.Configuration;

/// <summary>
/// The duplicate-MqttInstance quirk warning (#586): two ports resolving to the same MQTT
/// <c>{instance}</c> label silently merge their kissproxy topic streams. That can be intentional
/// (multi-port same-band feeding one collector key), so it is a validation-PASSING logged warning -
/// surfaced through the providers' <c>WarnOnConfigQuirks</c> at config load/apply, the same channel
/// the NET/ROM routing resolver warns through - never a hard error.
/// </summary>
[Trait("Category", "Node")]
public sealed class NodeConfigWarningsTests
{
    private static PortConfig Port(string id, string? mqttInstance = null, int tcpPort = 8001) => new()
    {
        Id = id,
        MqttInstance = mqttInstance,
        Transport = new KissTcpTransport { Host = "127.0.0.1", Port = tcpPort },
    };

    private static NodeConfig Config(params PortConfig[] ports) => new()
    {
        Identity = new Identity { Callsign = "M0LTE-1" },
        Ports = ports,
    };

    [Fact]
    public void Two_ports_sharing_an_explicit_mqtt_instance_warn_but_validate()
    {
        var config = Config(Port("2m", "2m", 8001), Port("2m-2", "2m", 8002));

        var warnings = NodeConfigWarnings.DuplicateMqttInstances(config);

        warnings.Should().ContainSingle()
            .Which.Should().Contain("'2m'").And.Contain("'2m-2'").And.Contain("merge");
        new NodeConfigValidator().Validate(config).IsValid.Should().BeTrue("merging streams may be intentional");
    }

    [Fact]
    public void An_explicit_label_colliding_with_another_ports_default_warns_too()
    {
        // Port "vhf" explicitly labels itself "2m"; port "2m" has no label so its id IS its label -
        // the emitter resolves both to {instance}=2m, so they merge just the same.
        var config = Config(Port("2m", tcpPort: 8001), Port("vhf", "2m", 8002));

        NodeConfigWarnings.DuplicateMqttInstances(config).Should().ContainSingle();
    }

    [Fact]
    public void Distinct_labels_produce_no_warning()
    {
        var config = Config(Port("2m", "2m", 8001), Port("70cm", "70cm", 8002), Port("hf", tcpPort: 8003));

        NodeConfigWarnings.DuplicateMqttInstances(config).Should().BeEmpty();
    }

    [Fact]
    public void Each_shared_label_warns_once()
    {
        var config = Config(
            Port("a", "2m", 8001), Port("b", "2m", 8002),
            Port("c", "70cm", 8003), Port("d", "70cm", 8004));

        NodeConfigWarnings.DuplicateMqttInstances(config).Should().HaveCount(2);
    }

    [Fact]
    public void A_port_named_with_another_position_s_number_warns()
    {
        // #841: an id match wins over a position, so on [id "2", id "1"] an RHPv2 app asking
        // for port 1 gets the second entry. Both ports are named.
        var config = Config(Port("2", tcpPort: 8001), Port("1", tcpPort: 8002));

        var warnings = NodeConfigWarnings.NumericIdsOutOfPosition(config);

        warnings.Should().HaveCount(2);
        warnings[0].Should().Contain("port '2' is port 1").And.Contain("asking for port 2");
        new NodeConfigValidator().Validate(config).IsValid.Should().BeTrue("a numeric id is legal");
    }

    [Theory]
    [InlineData("1", "vhf")]    // a number in its own position: no disagreement
    [InlineData("vhf", "7")]    // a number no position has: nothing to shadow
    [InlineData("vhf", "hf")]
    public void Ids_that_agree_with_their_position_or_are_not_positions_do_not_warn(string first, string second)
    {
        var config = Config(Port(first, tcpPort: 8001), Port(second, tcpPort: 8002));

        NodeConfigWarnings.NumericIdsOutOfPosition(config).Should().BeEmpty();
    }

    private static PortConfig OfdmPort(
        Ax25PortParams? ax25 = null,
        KissParams? kiss = null,
        string? profile = null,
        PortCompatConfig? compat = null,
        PortLinkConfig? link = null) => new()
    {
        Id = "vhf",
        Transport = new OfdmFmTransportConfig { Device = "default" },
        Ax25 = ax25,
        Kiss = kiss,
        Profile = profile,
        Compat = compat,
        Link = link,
    };

    [Fact]
    public void An_ofdm_fm_port_names_each_ignored_setting_in_the_daemons_words()
    {
        var warnings = NodeConfigWarnings.IgnoredOnOfdmFm(OfdmPort(
            ax25: new Ax25PortParams { T1Ms = 6000, T2Ms = 3000, T3Ms = 300_000, N2 = 10, WindowSize = 4, N1 = 256, MaxCachedPeers = 8 },
            kiss: new KissParams { TxDelay = 30, Persistence = 63, SlotTime = 10, TxTail = 0, AckMode = true },
            profile: "slow-afsk1200",
            compat: new PortCompatConfig { Preset = "bpq" },
            link: new PortLinkConfig { Dial = LinkDialPreference.V20, PreConnectXid = LinkPreConnectXid.On }));

        warnings.Should().Equal(
            "ofdm-fm vhf: frack ignored, set by the modem",
            "ofdm-fm vhf: resptime ignored, set by the modem",
            "ofdm-fm vhf: t3 ignored, set by the modem",
            "ofdm-fm vhf: maxframe ignored, set by the modem",
            "ofdm-fm vhf: paclen ignored, set by the modem",
            "ofdm-fm vhf: retries ignored, set by the modem",
            "ofdm-fm vhf: maxcachedpeers ignored, set by the modem",
            "ofdm-fm vhf: txdelay ignored, set by the modem",
            "ofdm-fm vhf: persistence ignored, set by the modem",
            "ofdm-fm vhf: slottime ignored, set by the modem",
            "ofdm-fm vhf: txtail ignored, set by the modem",
            "ofdm-fm vhf: ackmode ignored, set by the modem",
            "ofdm-fm vhf: profile ignored, set by the modem",
            "ofdm-fm vhf: compat ignored, set by the modem",
            "ofdm-fm vhf: dial ignored, set by the modem",
            "ofdm-fm vhf: preconnectxid ignored, set by the modem");
    }

    [Fact]
    public void A_value_set_twice_is_named_once()
    {
        // slow-afsk1200 would set T1 10 s and the operator sets the same timer explicitly: one
        // line for frack either way, because the station owns it.
        NodeConfigWarnings.IgnoredOnOfdmFm(OfdmPort(
                ax25: new Ax25PortParams { T1Ms = 10_000 }, profile: "slow-afsk1200"))
            .Should().Equal(
                "ofdm-fm vhf: frack ignored, set by the modem",
                "ofdm-fm vhf: profile ignored, set by the modem");
    }

    [Fact]
    public void An_ofdm_fm_port_with_nothing_to_ignore_says_nothing()
    {
        NodeConfigWarnings.IgnoredOnOfdmFm(OfdmPort()).Should().BeEmpty();

        // The port already starts T1 at Transmitted, which is what the switch asks for.
        NodeConfigWarnings.IgnoredOnOfdmFm(OfdmPort(kiss: new KissParams { T1FromTxComplete = true }))
            .Should().BeEmpty();
    }

    [Fact]
    public void Another_kind_has_no_ignored_settings()
    {
        var port = Port("vhf") with
        {
            Ax25 = new Ax25PortParams { T1Ms = 6000, WindowSize = 4 },
            Kiss = new KissParams { TxDelay = 30 },
            Profile = "slow-afsk1200",
            Link = new PortLinkConfig { Dial = LinkDialPreference.V20 },
        };

        NodeConfigWarnings.IgnoredOnOfdmFm(port).Should().BeEmpty(
            "every one of those settings takes effect on a KISS-speaking port");
    }
}
