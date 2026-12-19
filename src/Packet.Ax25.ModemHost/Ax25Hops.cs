using Packet.Ax25;
using Packet.Ax25.Transport;
using Packet.Core;

namespace Packet.Ax25.ModemHost;

/// <summary>
/// Questions about an AX.25 frame's header that the polyglot router and the host-interface
/// adapters ask: which station a frame was heard from, which it is for next, whether it is a UI
/// frame for everyone, and whether it is expedited. Shared by anything else that must read a
/// header the same way.
/// </summary>
/// <remarks>
/// <para><b>It parses nothing itself.</b> <see cref="Ax25Frame"/> from packet.net reads the frame;
/// what is left here is the policy that picks an answer out of it. A frame that does not parse
/// yields null or false from every member, never a guess.</para>
/// <para><b>Parse options.</b> The library's lenient defaults, except that a blank callsign is
/// refused (<see cref="Ax25ParseOptions.AllowEmptyCallsignBase"/> off), as the router's own reader
/// always refused it. The other two leniencies stay on: trailing bytes after a supervisory frame
/// (a modulo-128 control field's second octet arrives that way, since the width is not known
/// here) and a SABM, SABME or DISC whose command/response bits say response (a legacy peer's;
/// routing does not care). Modulo 8 is assumed for the same reason: which class a control field
/// is in shows in its first octet at either modulo.</para>
/// </remarks>
public static class Ax25Hops
{
    private static readonly Ax25ParseOptions Options = new() { AllowEmptyCallsignBase = false };

    /// <summary>The station whose transmitter a received frame came from: the last digipeater
    /// that has repeated it, else the source. Null when the frame does not parse.</summary>
    public static string? HeardStation(ReadOnlySpan<byte> frame)
    {
        if (Parse(frame) is not { } parsed)
        {
            return null;
        }

        // Latest repeater first: the last digipeater with its repeated bit set is the one on the air.
        for (int n = parsed.Digipeaters.Count - 1; n >= 0; n--)
        {
            if (parsed.Digipeaters[n].CrhBit)
            {
                return Station(parsed.Digipeaters[n]);
            }
        }

        return Station(parsed.Source);
    }

    /// <summary>The station a frame to be sent must reach first: the first digipeater that has not
    /// repeated it, else the destination. Null when the frame does not parse.</summary>
    public static string? NextHop(ReadOnlySpan<byte> frame)
    {
        if (Parse(frame) is not { } parsed)
        {
            return null;
        }

        foreach (Ax25Address digipeater in parsed.Digipeaters)
        {
            if (!digipeater.CrhBit)
            {
                return Station(digipeater);
            }
        }

        return Station(parsed.Destination);
    }

    /// <summary>True for a UI frame with no digipeater still to repeat it, so it is for everyone.</summary>
    public static bool IsUiWithNoDigipeaterPending(ReadOnlySpan<byte> frame) =>
        Parse(frame) is { IsUi: true } parsed && parsed.Digipeaters.All(d => d.CrhBit);

    /// <summary>True for a frame that should not queue behind data: RR, RNR, REJ, SREJ, UA and DM.
    /// False for everything else, and for a frame that does not parse.</summary>
    public static bool IsExpedited(ReadOnlySpan<byte> frame) =>
        Parse(frame)?.FrameType is Ax25FrameType.Rr or Ax25FrameType.Rnr or Ax25FrameType.Rej
            or Ax25FrameType.Srej or Ax25FrameType.Ua or Ax25FrameType.Dm;

    /// <summary>
    /// A short plain description of a frame for a log line: <c>I N(S)=3</c>, <c>RR N(R)=5</c>, <c>RNR</c> and <c>REJ</c> likewise, otherwise <c>other</c> and the frame type, or just <c>other</c> when it does not parse.
    /// An I or S frame's control field is one octet under modulo 8 and two under modulo 128 and the octets do not say which, so the link's width is passed in: null means not known, and the line then shows the two octets after
    /// the addresses in hex instead of a sequence number (<c>RR control 6100 (modulo unknown)</c>).
    /// </summary>
    public static string Describe(ReadOnlySpan<byte> frame, bool? extended)
    {
        if (Parse(frame) is not { } first)
        {
            return "other";
        }

        Ax25FrameType type = first.FrameType;
        string? name = type switch
        {
            Ax25FrameType.I => "I",
            Ax25FrameType.Rr => "RR",
            Ax25FrameType.Rnr => "RNR",
            Ax25FrameType.Rej => "REJ",
            _ => null,
        };
        if (name is null)
        {
            return $"other {type.ToString().ToUpperInvariant()}";
        }

        if (extended is not { } wide)
        {
            int at = (2 + first.Digipeaters.Count) * Ax25Address.EncodedLength;
            ReadOnlySpan<byte> octets = frame[at..Math.Min(frame.Length, at + 2)];
            return $"{name} control {Convert.ToHexString(octets)} (modulo unknown)";
        }

        if (!Ax25Frame.TryParse(frame, Options, wide, out Ax25Frame? parsed))
        {
            return "other";
        }

        return type == Ax25FrameType.I ? $"I N(S)={parsed.Ns}" : $"{name} N(R)={parsed.Nr}";
    }

    /// <summary>
    /// Which link a frame we sent belongs to (our station and the far one, as <c>CALL-SSID</c> text: the frame's source and first destination) and, for an I frame, its N(S) when the link's width is known; for a
    /// supervisory frame, its kind, N(R), P/F bit and command/response when the width is known (<see cref="SentFrame.Supervisory"/>). Null when the frame does not parse.
    /// </summary>
    public static SentFrame? Identify(ReadOnlySpan<byte> frame, bool? extended)
    {
        if (Parse(frame) is not { } first)
        {
            return null;
        }

        bool isI = first.FrameType == Ax25FrameType.I;
        LinkSupervisoryKind? kind = first.FrameType switch
        {
            Ax25FrameType.Rr => LinkSupervisoryKind.Rr,
            Ax25FrameType.Rnr => LinkSupervisoryKind.Rnr,
            Ax25FrameType.Rej => LinkSupervisoryKind.Rej,
            Ax25FrameType.Srej => LinkSupervisoryKind.Srej,
            _ => null,
        };
        int? sendNumber = null;
        LinkSupervisoryFrame? supervisory = null;
        if ((isI || kind is not null) && extended is { } wide && Ax25Frame.TryParse(frame, Options, wide, out Ax25Frame? parsed))
        {
            if (isI)
            {
                sendNumber = parsed.Ns;
            }
            else
            {
                supervisory = new LinkSupervisoryFrame(kind!.Value, parsed.Nr, parsed.PollFinal, parsed.IsCommand);
            }
        }

        return new SentFrame(Station(first.Source), Station(first.Destination), isI, extended, sendNumber) { Supervisory = supervisory, IsSupervisory = kind is not null };
    }

    /// <summary>The kind of a frame that says what width a link's control fields have (SABM, SABME, UA, DM) and the key of the two stations it is between, or null for any other frame.</summary>
    public static (string Pair, Ax25FrameType Type)? LinkEvidence(ReadOnlySpan<byte> frame)
    {
        if (Parse(frame) is not { } parsed || parsed.FrameType is not (Ax25FrameType.Sabm or Ax25FrameType.Sabme or Ax25FrameType.Ua or Ax25FrameType.Dm))
        {
            return null;
        }

        return (PairKey(parsed), parsed.FrameType);
    }

    /// <summary>The key of the two stations a frame is between, the same whichever way it goes, or null when it does not parse.</summary>
    public static string? PairKey(ReadOnlySpan<byte> frame) => Parse(frame) is { } parsed ? PairKey(parsed) : null;

    private static string PairKey(Ax25Frame parsed)
    {
        string one = Station(parsed.Destination);
        string two = Station(parsed.Source);
        return string.CompareOrdinal(one, two) <= 0 ? $"{one}|{two}" : $"{two}|{one}";
    }

    /// <summary>An address as text: upper case <c>CALL-SSID</c>, SSID 0 written bare.</summary>
    private static string Station(Ax25Address address) => address.Callsign.ToString();

    private static Ax25Frame? Parse(ReadOnlySpan<byte> frame) =>
        Ax25Frame.TryParse(frame, Options, out Ax25Frame? parsed) ? parsed : null;
}

/// <summary>A frame this station sent: the link it was on (<paramref name="Local"/> to <paramref name="Remote"/>), whether it was an I frame, the link's width when known, and the I frame's N(S) when the width is known.</summary>
public readonly record struct SentFrame(string Local, string Remote, bool IsI, bool? Extended, int? SendNumber)
{
    /// <summary>For a supervisory frame (RR, RNR, REJ, SREJ) on a link whose width is known: what it was. Null for any other frame, or when the width is not known.</summary>
    public LinkSupervisoryFrame? Supervisory { get; init; }

    /// <summary>True for a supervisory frame (RR, RNR, REJ, SREJ) whatever the link's width: <see cref="Supervisory"/> says more when the width is known.</summary>
    public bool IsSupervisory { get; init; }
}
