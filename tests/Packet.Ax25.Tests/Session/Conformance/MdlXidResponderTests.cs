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

    /// <summary>ax25spec#132: crossed XID commands. With the quirk the command received while
    /// negotiating is answered at once and our own exchange carries on. Without it the command
    /// is saved (figure C5.2 Negotiating Saves) and answered once our own exchange ends and the
    /// MDL enters Ready (docs/explorer.md pinned semantic 19).</summary>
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
            rig.Sent.Should().HaveCount(1, "the command is held, not answered, while negotiating");
            rig.Context.K.Should().NotBe(3);
        }

        rig.Signals.Should().BeEmpty();

        // Finish our own exchange with a response echoing the command we sent. Entering Ready
        // releases the saved command, which Ready's XID Command arm answers (P = 1).
        Ax25Frame.TryParse(rig.Sent[0], out var ownCommand).Should().BeTrue();
        rig.Mdl.OnXidReceived(Ax25Frame.Xid(
            Local, Remote, ownCommand!.Info.Span, isCommand: false, pollFinal: true));

        rig.Mdl.State.Should().Be("Ready");
        rig.Signals.OfType<MdlNegotiateConfirmSignal>().Should().ContainSingle();
        if (quirk)
        {
            rig.Sent.Should().HaveCount(2, "the quirk answered the command at once and saved nothing");
        }
        else
        {
            rig.Sent.Should().HaveCount(2, "the saved command is released into Ready and answered then");
            Ax25Frame.TryParse(rig.Sent[1], out var released).Should().BeTrue();
            released!.IsResponse.Should().BeTrue();
            released.PollFinal.Should().BeTrue();
        }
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

    /// <summary>ax25spec#132 off: both sides of a crossed XID command save the other's command
    /// rather than answer it (figure C5.2 Negotiating Saves). Each is answered when that
    /// station's own exchange ends and its MDL enters Ready.</summary>
    [Fact]
    public void Both_crossed_commands_are_saved_with_the_132_quirk_off_and_answered_when_each_negotiation_ends()
    {
        var quirks = Ax25SessionQuirks.Default with { Ax25Spec132MdlAnswersXidCommandWhileNegotiating = false };
        using var a = new Rig(NewContext(extended: true, srej: true, quirks: quirks));
        using var b = new Rig(NewContext(extended: true, srej: true, quirks: quirks));
        a.Mdl.Negotiate();
        b.Mdl.Negotiate();
        var fromA = Ax25Frame.TryParse(a.Sent[0], out var ca) ? ca! : throw new InvalidOperationException();
        var fromB = Ax25Frame.TryParse(b.Sent[0], out var cb) ? cb! : throw new InvalidOperationException();

        a.Mdl.RespondToXidCommand(fromB);
        b.Mdl.RespondToXidCommand(fromA);

        a.Sent.Should().ContainSingle("the crossed command is saved while negotiating, not answered");
        b.Sent.Should().ContainSingle("the crossed command is saved while negotiating, not answered");
        a.Mdl.State.Should().Be("Negotiating");
        b.Mdl.State.Should().Be("Negotiating");
        a.Signals.Should().BeEmpty();
        b.Signals.Should().BeEmpty();

        // Each own exchange completes; Ready then releases that station's saved command.
        a.Mdl.OnXidReceived(Ax25Frame.Xid(
            Local, Remote, fromA.Info.Span, isCommand: false, pollFinal: true));
        b.Mdl.OnXidReceived(Ax25Frame.Xid(
            Local, Remote, fromB.Info.Span, isCommand: false, pollFinal: true));

        a.Mdl.State.Should().Be("Ready");
        b.Mdl.State.Should().Be("Ready");
        a.Signals.OfType<MdlNegotiateConfirmSignal>().Should().ContainSingle();
        b.Signals.OfType<MdlNegotiateConfirmSignal>().Should().ContainSingle();
        a.Sent.Should().HaveCount(2);
        b.Sent.Should().HaveCount(2);
        Ax25Frame.TryParse(a.Sent[1], out var responseA).Should().BeTrue();
        Ax25Frame.TryParse(b.Sent[1], out var responseB).Should().BeTrue();
        responseA!.IsResponse.Should().BeTrue();
        responseB!.IsResponse.Should().BeTrue();
        responseA.PollFinal.Should().BeTrue();
        responseB.PollFinal.Should().BeTrue();
    }

    /// <summary>Figure C5.2 Negotiating saves MDL-NEGOTIATE Request: a second request while the
    /// first exchange is open causes nothing and is held; it runs from Ready when the first
    /// exchange ends (docs/explorer.md pinned semantic 19).</summary>
    [Fact]
    public void An_MDL_negotiate_request_while_negotiating_is_held_and_runs_after()
    {
        using var rig = new Rig(NewContext(extended: true, srej: true));
        rig.Mdl.Negotiate();
        rig.Mdl.State.Should().Be("Negotiating");
        rig.Sent.Should().ContainSingle();

        rig.Mdl.Negotiate();
        rig.Mdl.State.Should().Be("Negotiating");
        rig.Sent.Should().ContainSingle("the held request causes nothing while negotiating");
        rig.Signals.Should().BeEmpty();

        Ax25Frame.TryParse(rig.Sent[0], out var first).Should().BeTrue();
        rig.Mdl.OnXidReceived(Ax25Frame.Xid(
            Local, Remote, first!.Info.Span, isCommand: false, pollFinal: true));

        rig.Mdl.State.Should().Be("Negotiating", "the held request starts a second exchange from Ready");
        rig.Signals.OfType<MdlNegotiateConfirmSignal>().Should().ContainSingle("the first exchange confirmed");
        rig.Sent.Should().HaveCount(2);
        Ax25Frame.TryParse(rig.Sent[1], out var second).Should().BeTrue();
        second!.IsCommand.Should().BeTrue();
        second.PollFinal.Should().BeTrue();
        rig.Scheduler.IsRunning(Ax25TimerNames.TM201).Should().BeTrue();
    }
}
