using System.Text;
using M0LTE.Tait.Codeplug;
using Packet.Node.Core.Configuration;
using Packet.Node.Core.Radios.Programming;

namespace Packet.Node.Tests.Radios;

/// <summary>Which serial ports a Tait may be programmed over, and when the operator has to
/// power-cycle it.</summary>
[Trait("Category", "Node")]
public sealed class TaitProgrammingLeadTests
{
    [Fact]
    public void Only_a_free_port_that_is_not_the_internal_boards_can_be_chosen()
    {
        var port = new PortConfig
        {
            Id = "vhf-1",
            Transport = new OfdmFmTransportConfig { Device = "plughw:CARD=TaitCM108,DEV=0" },
            Radio = new PortRadioConfig { Kind = RadioKinds.TaitCcdi, Port = "/dev/ttyUSB7" },
        };
        var other = new PortConfig { Id = "hf", Transport = new NinoTncTransport { Device = "/dev/ttyACM0" } };
        var config = new NodeConfig { Identity = new Identity { Callsign = "M0LTE-1" }, Ports = [port, other] };

        var ports = TaitProgrammingPorts.List(
            config, port,
            new Dictionary<string, string> { ["/dev/ttyUSB5"] = "port 'uhf' radio" },
            ["/dev/ttyACM0", "/dev/ttyUSB0", "/dev/ttyUSB1", "/dev/ttyUSB2", "/dev/ttyUSB5", "/dev/ttyUSB7"],
            d => d switch
            {
                "/dev/ttyUSB0" => "/dev/serial/by-id/usb-M9TWM_TaitInterface_20000005-I-if00-port0",
                _ => null,
            },
            d => d == "/dev/ttyUSB1" ? "TaitProgramming" : null);   // two alike: no by-id name

        ports.Where(p => p.Usable).Select(p => p.DevicePath).Should().Equal("/dev/ttyUSB2", "/dev/ttyUSB7");
        ports[0].Reason.Should().Contain("port 'hf' transport");
        ports[1].Reason.Should().Contain("microphone socket");
        ports[2].Reason.Should().Contain("microphone socket");
        ports[4].Reason.Should().Contain("port 'uhf' radio");
    }

    [Theory]
    [InlineData(true, null, false)]      // CCDI is elsewhere: the programmer is answered at once
    [InlineData(false, null, true)]      // CCDI is on this lead and nothing knows its rate
    [InlineData(false, 28800, false)]    // this node has the radio open, so it restarts it
    public void The_operator_is_asked_to_power_cycle_only_when_it_is_needed(bool answers, int? ccdiBaud, bool asked)
    {
        var line = new Radio { Answers = answers };
        var states = new List<TaitProgramState>();

        new TaitCodeplugWriter(_ => line).Program(
            "/dev/ttyUSB2", null, null, (s, _, _) =>
            {
                states.Add(s);
                line.Answers |= s == TaitProgramState.PowerCycle;
            },
            CancellationToken.None, ccdiBaud);

        states.Contains(TaitProgramState.PowerCycle).Should().Be(asked);
        states.Should().Contain(TaitProgramState.Reading);
        line.ResetsAt28800.Should().Be(ccdiBaud is null ? 0 : 1);
        line.Disposed.Should().BeTrue();
    }

    [Theory]
    [InlineData("19925369", null, "19925369", null)]
    [InlineData("19925369", null, "19925328", "set to use s/n 19925369")]
    [InlineData(null, "19925328", "19925328", "belongs to port 'hf'")]
    [InlineData(null, null, "19925328", null)]
    public void A_radio_that_is_not_this_ports_is_refused(string? own, string? others, string found, string? why)
    {
        var port = Bound("vhf-1", own);
        var config = new NodeConfig { Identity = new Identity { Callsign = "M0LTE-1" }, Ports = [port, Bound("hf", others)] };

        string? refusal = NodeHostProgrammingGateway.RadioRefusal(config, port, found);

        if (why is null)
        {
            refusal.Should().BeNull();
        }
        else
        {
            refusal.Should().Contain(why);
        }

        static PortConfig Bound(string id, string? serial) => new()
        {
            Id = id,
            Transport = new NinoTncTransport { Device = $"/dev/tty-{id}" },
            Radio = serial is null ? null : new PortRadioConfig { Kind = RadioKinds.TaitCcdi, Serial = serial },
        };
    }

    [Fact]
    public void A_refused_radio_is_read_but_never_written()
    {
        var line = new Radio { Answers = true };
        TaitProgramPlan.TryParse(
            new TaitProgramRequest(146_500_000, null, "narrow", "low", "pdn-internal"), out var plan, out _);

        var act = () => new TaitCodeplugWriter(_ => line).Program(
            "/dev/ttyUSB2", plan, null, (_, _, _) => { }, CancellationToken.None, refuse: _ => "wrong radio");

        act.Should().Throw<InvalidOperationException>().WithMessage("wrong radio");
        line.Sent.Should().NotContain(c => c.StartsWith('w') || c.StartsWith('p'));
    }

    /// <summary>A radio with an empty codeplug.</summary>
    private sealed class Radio : ISerialLine
    {
        private readonly Queue<byte> reply = new();
        private int baud = 19200;
        internal bool Answers { get; set; }

        internal List<string> Sent { get; } = [];

        public string PortName => "/dev/ttyUSB2";

        internal int ResetsAt28800 { get; private set; }

        internal bool Disposed { get; private set; }

        public int Read(byte[] buffer, int offset, int count)
        {
            if (!reply.TryDequeue(out byte b))
            {
                Thread.Sleep(20);
                throw new TimeoutException();
            }

            buffer[offset] = b;
            return 1;
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            string sent = Encoding.ASCII.GetString(buffer, offset, count);
            Sent.Add(sent);
            if (sent != "^")
            {
                reply.Enqueue((byte)'>');
            }
            else if (baud == 28800)
            {
                ResetsAt28800++;
                Answers = true;
            }
            else if (Answers)
            {
                reply.Enqueue((byte)'v');
            }
        }

        public void SetBaudRate(int baudRate) => baud = baudRate;

        public void Dispose() => Disposed = true;
    }
}
