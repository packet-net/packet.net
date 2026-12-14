using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Ax25.Xid;
using Packet.Core;
using Xunit;

namespace Packet.Ax25.Tests.Session.Conformance;

/// <summary>
/// The XID responder runs Ready's XID Command arms of figure C5.1 (Packet.Ax25.Sdl 0.14.0):
/// P = 1 is answered with the agreed values, P = 0 raises MDL-ERROR (A) and is not answered, and
/// ax25spec#132 (an XID command received while negotiating is saved as drawn) is worked around by
/// answering it at once. The response bytes and the link parameters for a P = 1 command are what
/// the hand-written responder produced; <see cref="TodaysResponder"/> is that code, kept as the
/// reference.
/// </summary>
public class MdlXidResponderTests
{
    private static readonly Callsign Local = new("M0LTE", 1);
    private static readonly Callsign Remote = new("G7XYZ", 2);

    private static Ax25SessionContext NewContext(bool extended, bool srej, int k = 4, int n1 = 256, Ax25SessionQuirks? quirks = null) => new()
    {
        Local = Local,
        Remote = Remote,
        IsExtended = extended,
        SrejEnabled = srej,
        ImplicitReject = !srej,
        K = k,
        N1 = n1,
        Quirks = quirks ?? Ax25SessionQuirks.Default,
    };

    private static Ax25Frame Command(XidParameters offer, bool poll = true)
        => Ax25Frame.Xid(Local, Remote, XidInfoField.Encode(offer), isCommand: true, pollFinal: poll);

    private sealed class Rig : IDisposable
    {
        public Rig(Ax25SessionContext ctx)
        {
            Context = ctx;
            Scheduler = new SystemTimerScheduler(new FakeTimeProvider());
            Mdl = new Ax25ManagementDataLink(ctx, Scheduler, b => Sent.Add(b.ToArray()));
            Mdl.MdlSignalEmitted += (_, s) => Signals.Add(s);
        }

        public Ax25SessionContext Context { get; }
        public SystemTimerScheduler Scheduler { get; }
        public Ax25ManagementDataLink Mdl { get; }
        public List<byte[]> Sent { get; } = new();
        public List<MdlSignal> Signals { get; } = new();

        public void Dispose() => Scheduler.Dispose();
    }

    /// <summary>The responder as it was before it ran on the tables, used as the reference: merge,
    /// then answer with the agreed values at F = 1.</summary>
    private static byte[] TodaysResponder(Ax25SessionContext link, Ax25Frame command)
    {
        XidParameters commandParams =
            !command.Info.IsEmpty && XidInfoField.TryParse(command.Info.Span, out var parsed)
                ? parsed
                : new XidParameters();
        XidNegotiator.ApplyNegotiated(link, Ax25ManagementDataLink.DefaultOfferFor(link), commandParams);
        var agreed = Ax25ManagementDataLink.DefaultOfferFor(link);
        return Ax25Frame.Xid(
            destination: link.Remote,
            source: link.Local,
            info: XidInfoField.Encode(agreed),
            isCommand: false,
            pollFinal: true,
            digipeaters: link.Digipeaters).ToBytes().ToArray();
    }

    private static readonly XidParameters Mod128Srej = new()
    {
        ClassesOfProcedures = ClassesOfProcedures.HalfDuplexDefault,
        HdlcOptionalFunctions = new HdlcOptionalFunctions { Reject = RejectMode.SelectiveReject, SrejMultiframe = true, Modulo128 = true, SegmenterReassembler = true },
        IFieldLengthRxBits = XidParameters.OctetsToBits(256),
        WindowSizeRx = 32,
        AckTimerMillis = 3000,
        Retries = 10,
    };

    public static TheoryData<string, bool, bool, XidParameters> Offers => new()
    {
        { "mod-128 SREJ", true, true, Mod128Srej },
        { "mod-8 implicit reject", true, true, Mod128Srej with { HdlcOptionalFunctions = new HdlcOptionalFunctions { Reject = RejectMode.ImplicitReject, Modulo128 = false } } },
        { "mod-8 SREJ (BPQ style)", false, true, Mod128Srej with { HdlcOptionalFunctions = new HdlcOptionalFunctions { Reject = RejectMode.SelectiveReject, SrejMultiframe = true, Modulo128 = false }, WindowSizeRx = 7 } },
        { "smaller window", true, true, Mod128Srej with { WindowSizeRx = 3 } },
        { "smaller N1", true, true, Mod128Srej with { IFieldLengthRxBits = XidParameters.OctetsToBits(128) } },
        { "longer T1 and more retries", true, true, Mod128Srej with { AckTimerMillis = 6000, Retries = 15 } },
        { "full duplex offered", true, true, Mod128Srej with { ClassesOfProcedures = ClassesOfProcedures.FullDuplexCapable } },
        { "nothing offered", true, true, new XidParameters() },
        { "responder starts mod-8", false, false, Mod128Srej },
    };

    [Theory]
    [MemberData(nameof(Offers))]
    public void A_P1_command_gets_the_bytes_and_link_parameters_the_hand_written_responder_gave(
        string _, bool extended, bool srej, XidParameters offer)
    {
        var command = Command(offer);

        var reference = NewContext(extended, srej);
        var expected = TodaysResponder(reference, command);

        using var rig = new Rig(NewContext(extended, srej));
        rig.Mdl.RespondToXidCommand(command);

        rig.Sent.Should().ContainSingle().Which.Should().Equal(expected);
        rig.Signals.Should().BeEmpty();
        rig.Mdl.State.Should().Be("Ready");

        var c = rig.Context;
        c.IsExtended.Should().Be(reference.IsExtended);
        c.SrejEnabled.Should().Be(reference.SrejEnabled);
        c.ImplicitReject.Should().Be(reference.ImplicitReject);
        c.SegmenterReassemblerEnabled.Should().Be(reference.SegmenterReassemblerEnabled);
        c.HalfDuplex.Should().Be(reference.HalfDuplex);
        c.K.Should().Be(reference.K);
        c.N1.Should().Be(reference.N1);
        c.T1V.Should().Be(reference.T1V);
        c.Srt.Should().Be(reference.Srt);
        c.N2.Should().Be(reference.N2);
        c.ParametersNegotiated.Should().BeTrue();
    }

    [Fact]
    public void The_response_is_an_XID_response_with_F_set_addressed_back_to_the_caller()
    {
        using var rig = new Rig(NewContext(extended: true, srej: true));
        rig.Mdl.RespondToXidCommand(Command(Mod128Srej));

        Ax25Frame.TryParse(rig.Sent.Single(), out var frame).Should().BeTrue();
        frame!.IsResponse.Should().BeTrue();
        frame.PollFinal.Should().BeTrue();
        frame.Destination.Callsign.Should().Be(Remote);
        frame.Source.Callsign.Should().Be(Local);
    }

    /// <summary>Figure C5.1, XID Command, P not 1 (the P = 0 arm is new in the 2.3 tables):
    /// MDL-ERROR (A), no response, link untouched. Section 4.3.3.7 has no P = 0 exception, so the
    /// figure and the text disagree: packethacking/ax25spec#129.</summary>
    [Fact]
    public void A_P0_command_is_not_answered_and_raises_error_A()
    {
        using var rig = new Rig(NewContext(extended: false, srej: false));

        rig.Mdl.RespondToXidCommand(Command(Mod128Srej, poll: false));

        rig.Sent.Should().BeEmpty();
        rig.Signals.OfType<MdlErrorIndicateSignal>().Should().ContainSingle().Which.Code.Should().Be("A");
        rig.Context.IsExtended.Should().BeFalse("a command that is not answered merges nothing");
        rig.Context.ParametersNegotiated.Should().BeFalse();
        rig.Mdl.State.Should().Be("Ready");
    }

    /// <summary>ax25spec#132: crossed XID commands. With the quirk both ends answer the other's
    /// command and carry on negotiating; as drawn the command is saved (the arm does not exist in
    /// Negotiating) and is held until the exchange ends (fix E).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_command_received_while_negotiating_is_answered_with_the_132_quirk_and_saved_without_it(bool quirk)
    {
        var quirks = Ax25SessionQuirks.Default with { Ax25Spec132MdlAnswersXidCommandWhileNegotiating = quirk };
        using var rig = new Rig(NewContext(extended: true, srej: true, quirks: quirks));
        rig.Mdl.Negotiate();
        rig.Mdl.State.Should().Be("Negotiating");
        rig.Sent.Should().HaveCount(1, "our own command");

        rig.Mdl.RespondToXidCommand(Command(Mod128Srej with { WindowSizeRx = 3 }));

        rig.Mdl.State.Should().Be("Negotiating", "our own exchange is still open either way");
        rig.Scheduler.IsRunning(Ax25TimerNames.TM201).Should().BeTrue();
        if (quirk)
        {
            rig.Sent.Should().HaveCount(2);
            Ax25Frame.TryParse(rig.Sent[1], out var response).Should().BeTrue();
            response!.IsResponse.Should().BeTrue();
            response.PollFinal.Should().BeTrue();
            rig.Context.K.Should().Be(3);
        }
        else
        {
            rig.Sent.Should().HaveCount(1);
            rig.Context.K.Should().NotBe(3);
        }

        rig.Signals.Should().BeEmpty();
    }

    [Fact]
    public void Both_crossed_commands_are_answered_with_the_132_quirk()
    {
        using var a = new Rig(NewContext(extended: true, srej: true));
        using var b = new Rig(NewContext(extended: true, srej: true));
        a.Mdl.Negotiate();
        b.Mdl.Negotiate();
        var fromA = Ax25Frame.TryParse(a.Sent[0], out var ca) ? ca! : throw new InvalidOperationException();
        var fromB = Ax25Frame.TryParse(b.Sent[0], out var cb) ? cb! : throw new InvalidOperationException();

        a.Mdl.RespondToXidCommand(fromB);
        b.Mdl.RespondToXidCommand(fromA);

        a.Sent.Should().HaveCount(2);
        b.Sent.Should().HaveCount(2);
        a.Mdl.State.Should().Be("Negotiating");
        b.Mdl.State.Should().Be("Negotiating");
    }

    /// <summary>Fix E with the #132 quirk off: the command saved in Negotiating is held, not lost.
    /// When our own exchange ends (the peer's XID response, F = 1), Ready is entered and the held
    /// command is answered then, in arrival order after the response was completed.</summary>
    [Fact]
    public void A_saved_command_is_held_and_answered_when_the_exchange_ends_with_the_132_quirk_off()
    {
        var quirks = Ax25SessionQuirks.Default with { Ax25Spec132MdlAnswersXidCommandWhileNegotiating = false };
        using var rig = new Rig(NewContext(extended: true, srej: true, quirks: quirks));
        rig.Mdl.Negotiate();
        rig.Mdl.RespondToXidCommand(Command(Mod128Srej with { WindowSizeRx = 3 }));
        rig.Sent.Should().HaveCount(1, "the command is saved, nothing answers it yet");

        Ax25Frame.TryParse(rig.Sent[0], out var ours).Should().BeTrue();
        rig.Mdl.OnXidReceived(Ax25Frame.Xid(Local, Remote, ours!.Info.Span, isCommand: false, pollFinal: true));

        rig.Mdl.State.Should().Be("Ready");
        rig.Sent.Should().HaveCount(2, "the held command was dispatched on entering Ready");
        Ax25Frame.TryParse(rig.Sent[1], out var response).Should().BeTrue();
        response!.IsResponse.Should().BeTrue();
        rig.Context.K.Should().Be(3, "the held command merged after our own exchange settled");
        rig.Signals.OfType<MdlNegotiateConfirmSignal>().Should().ContainSingle();
    }

    /// <summary>Crossed commands with the quirk off: each end saves the other's command (figure C5.2),
    /// and both are answered when the exchanges end.</summary>
    [Fact]
    public void Both_crossed_commands_are_saved_with_the_132_quirk_off_and_answered_after()
    {
        var quirks = Ax25SessionQuirks.Default with { Ax25Spec132MdlAnswersXidCommandWhileNegotiating = false };
        using var a = new Rig(NewContext(extended: true, srej: true, quirks: quirks));
        using var b = new Rig(NewContext(extended: true, srej: true, quirks: quirks));
        a.Mdl.Negotiate();
        b.Mdl.Negotiate();
        Ax25Frame.TryParse(a.Sent[0], out var ca).Should().BeTrue();
        Ax25Frame.TryParse(b.Sent[0], out var cb).Should().BeTrue();

        a.Mdl.RespondToXidCommand(cb!);
        b.Mdl.RespondToXidCommand(ca!);
        a.Sent.Should().HaveCount(1);
        b.Sent.Should().HaveCount(1);
        a.Mdl.State.Should().Be("Negotiating");
        b.Mdl.State.Should().Be("Negotiating");

        // Neither answers, so each end's TM201 would run out. Here the peers' responses to the
        // commands are supplied directly, as a third party would answer them.
        a.Mdl.OnXidReceived(Ax25Frame.Xid(Local, Remote, ca!.Info.Span, isCommand: false, pollFinal: true));
        b.Mdl.OnXidReceived(Ax25Frame.Xid(Local, Remote, cb!.Info.Span, isCommand: false, pollFinal: true));

        a.Mdl.State.Should().Be("Ready");
        b.Mdl.State.Should().Be("Ready");
        a.Sent.Should().HaveCount(2, "the saved command was answered on entering Ready");
        b.Sent.Should().HaveCount(2);
    }

    /// <summary>Figure C5.2 saves a second MDL-NEGOTIATE Request while negotiating (fix E). It is held,
    /// and runs when Ready is entered: a second exchange. (The listener does not offer one, so
    /// a link whose first exchange is still settling never opens a second.)</summary>
    [Fact]
    public void A_second_negotiate_request_is_held_and_runs_after_the_first_exchange()
    {
        using var rig = new Rig(NewContext(extended: true, srej: true));
        rig.Mdl.Negotiate();
        rig.Mdl.Negotiate();
        rig.Sent.Should().HaveCount(1, "the second request is held, not a second command");

        Ax25Frame.TryParse(rig.Sent[0], out var ours).Should().BeTrue();
        rig.Mdl.OnXidReceived(Ax25Frame.Xid(Local, Remote, ours!.Info.Span, isCommand: false, pollFinal: true));

        rig.Sent.Should().HaveCount(2, "the held request opened the next exchange");
        rig.Mdl.State.Should().Be("Negotiating");
    }
}
