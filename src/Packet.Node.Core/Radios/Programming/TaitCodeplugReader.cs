using System.Globalization;
using M0LTE.Tait.Codeplug;

namespace Packet.Node.Core.Radios.Programming;

/// <summary>
/// Reads a codeplug image back out as the settings the panel shows: channel 1's frequency,
/// bandwidth, power and tones, how many channels there are, and which PDN profile the radio's data
/// block already matches. Pure - it never writes to the radio, and the image it is handed is the
/// one read off the radio before any plan is applied.
/// </summary>
internal static class TaitCodeplugReader
{
    /// <summary>
    /// Describe an image. A codeplug whose database version the field map does not cover still
    /// reports its version - that is the fact worth having, because it is exactly what the write
    /// path refuses on - with every interpreted field left null.
    /// </summary>
    /// <param name="image">The codeplug as read off the radio.</param>
    internal static TaitRadioSettings Describe(CodeplugImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        string? database = DatabaseVersion(image);

        if (!CodeplugFields.IsSupported(image))
        {
            return new TaitRadioSettings(null, null, null, null, null, null, database, null, null);
        }

        // Total by construction: this is a nicety on the way to a read or a write, and a codeplug
        // that comes back in a shape the field map trips over must not be the thing that fails the
        // run. Whatever could be read is reported; the rest is null.
        try
        {
            CodeplugFields fields = CodeplugFields.Open(image);
            if (fields.ChannelCount < 1)
            {
                return new TaitRadioSettings(null, null, null, null, null, 0, database, null, null);
            }

            long rx = fields.GetRxFrequencyHz(0);
            long tx = fields.GetTxFrequencyHz(0);
            return new TaitRadioSettings(
                rx,
                tx,
                TaitProgramPlan.BandwidthToWire(fields.GetBandwidth(0)),
                TaitProgramPlan.PowerToWire(fields.GetPowerLevel(0)),
                DetectProfile(image),
                fields.ChannelCount,
                database,
                Tone(fields.GetRxSubaudible(0)),
                Tone(fields.GetTxSubaudible(0)),
                Channels(fields),
                Connections(fields));
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException
            or ArgumentException or FormatException or IndexOutOfRangeException)
        {
            return new TaitRadioSettings(null, null, null, null, null, null, database, null, null);
        }
    }

    /// <summary>Every channel, or null if any cannot be decoded: channel 1 is still worth showing.</summary>
    private static IReadOnlyList<TaitRadioChannel>? Channels(CodeplugFields fields)
    {
        try
        {
            return [.. Enumerable.Range(0, fields.ChannelCount).Select(c => new TaitRadioChannel(
                fields.GetRxFrequencyHz(c),
                fields.GetTxFrequencyHz(c),
                TaitProgramPlan.BandwidthToWire(fields.GetBandwidth(c)),
                TaitProgramPlan.PowerToWire(fields.GetPowerLevel(c)),
                Tone(fields.GetRxSubaudible(c)),
                Tone(fields.GetTxSubaudible(c))))];
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    private static string Tone(string tone) =>
        string.Equals(tone, "none", StringComparison.OrdinalIgnoreCase) ? "none" : tone;

    /// <summary>Where the radio's CCDI, audio and PTT are. Each is read on its own, because a
    /// codeplug may lack the record behind any one of them.</summary>
    private static TaitRadioConnections Connections(CodeplugFields fields) => new(
        Value<bool>(() => fields.CcdiModeAllowed),
        Value<int>(() => int.Parse(
            fields.CommandModeBaud.ToString().AsSpan("Baud".Length), CultureInfo.InvariantCulture)),
        Text(() => fields.DataPort switch
        {
            DataPort.Mic => "mic",
            DataPort.Aux => "aux",
            DataPort.InternalOptions => "internal",
            _ => null,
        }),
        Text(() => $"R{fields.GetRxTapOutNode()}"),
        Text(() => $"T{fields.GetEptt1TapInNode()}"),
        Text(() => (Keys(fields, DigitalIoLine.AuxGpi1), Keys(fields, DigitalIoLine.IopGpio1)) switch
        {
            (true, true) => "both",
            (true, false) => "aux",
            (false, true) => "internal",
            _ => "none",
        }),
        Value<int>(() => fields.TxTimerSeconds));

    private static bool Keys(CodeplugFields fields, DigitalIoLine line) =>
        fields.GetDigitalIoRole(line) == DigitalIoRole.ExternalPtt1Input;

    private static T? Value<T>(Func<T> read) where T : struct
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    private static string? Text(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
    }

    private static bool IsUnreadable(Exception ex) => ex is NotSupportedException or InvalidOperationException
        or ArgumentException or FormatException or IndexOutOfRangeException;

    /// <summary>The codeplug's database version - from the record when it is there, else the
    /// file header.</summary>
    internal static string? DatabaseVersion(CodeplugImage image) =>
        image.DatabaseVersionFromRecord ?? image.DatabaseVersion;

    /// <summary>
    /// Which PDN profile the radio's <b>data and signalling block</b> (record 0x09) already matches,
    /// decided by applying each profile to a copy and seeing whether that block changed. The
    /// profile also writes wiring, PTT, digital I/O, key and timer blocks, but those are not part of
    /// the match: the contract is the data block (so a radio provisioned by an older library, or
    /// with customised wiring, still reports the profile its data settings hold), and the library's
    /// own later additions to those side-effect blocks cannot hide that. Extra is checked first
    /// because it is a superset of basic.
    /// </summary>
    /// <param name="image">The codeplug as read off the radio.</param>
    private static string DetectProfile(CodeplugImage image)
    {
        // Internal and extra differ in the data port, so at most one of them can match.
        if (Unchanged(image, f => f.ApplyPdnInternal()))
        {
            return "pdn-internal";
        }

        if (Unchanged(image, f => f.ApplyPdnExtra()))
        {
            return "pdn-extra";
        }

        return Unchanged(image, f => f.ApplyPdnBasic()) ? "pdn-basic" : "none";
    }

    /// <summary>
    /// Whether applying <paramref name="apply"/> leaves the data and signalling block (record 0x09)
    /// unchanged. The profile is applied to a scratch image holding the codeplug's normalized data
    /// block plus minimal valid copies of the side-effect blocks the library also writes, so a
    /// missing or malformed wiring/PTT/key/timer block, or a data block split across several
    /// records, cannot hide a matching profile. False (rather than a throw) if the block is too
    /// short or cannot be applied - profile detection is a nicety and must never fail a run.
    /// </summary>
    private static bool Unchanged(CodeplugImage image, Action<CodeplugFields> apply)
    {
        try
        {
            byte[] data = image.SectionBytes(0x09);
            byte[] expected = [.. data];
            CodeplugImage scratch = ScratchFor(data, DatabaseVersion(image) ?? "0095");
            apply(CodeplugFields.Open(scratch));
            return scratch.SectionBytes(0x09).AsSpan().SequenceEqual(expected);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException
            or ArgumentException or FormatException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    /// <summary>A profile can be applied to this minimal image without touching the operator's
    /// real side-effect records; only its normalized data block is compared afterwards.</summary>
    private static CodeplugImage ScratchFor(byte[] data, string databaseVersion) =>
        new(
            [new KeyValuePair<string, string>("DBVer", databaseVersion)],
            [
                // Item index entries for the two items the profiles resize: the audio block
                // (0x3B, 95 bits x 4) and the programmed-key list (0x18, 22 bits x 0).
                new CodeplugRecord(0x01, 0, Convert.FromHexString("181600000003003B5F0004000900")),
                // Function-use table (0x03, 65 x 14 bits), key table (0x0F, 4 x 20 bits),
                // network table (0x15, enough for the Tx timer bits), PTT table (0x19, 3 x 31
                // bits) and a structurally valid 15-line digital I/O table (0x37).
                new CodeplugRecord(0x03, 0, new byte[114]),
                new CodeplugRecord(0x09, 0, data),
                new CodeplugRecord(0x0F, 0, new byte[10]),
                new CodeplugRecord(0x15, 0, new byte[8]),
                new CodeplugRecord(0x19, 0, new byte[12]),
                new CodeplugRecord(0x37, 0, MinimalDigitalIoTable()),
            ]);

    /// <summary>A structurally valid 15-line digital I/O table: every line has a one-character
    /// label and an unassigned (all-zero) 62-bit configuration. Used only as scratch filler; the
    /// profile writes a line's configuration over it and detection never inspects the result.</summary>
    private static byte[] MinimalDigitalIoTable()
    {
        byte[] table = new byte[156]; // 15 entries x (6 + 8 + 7 + 62) bits = 1245 bits
        int pos = 0;
        for (int line = 0; line < 15; line++)
        {
            pos = PutBits(table, pos, 6, (long)line);
            pos = PutBits(table, pos, 8, 1);
            pos = PutBits(table, pos, 7, 'P');
            pos += 62;
        }

        return table;
    }

    private static int PutBits(byte[] buffer, int bitOffset, int width, long value)
    {
        for (int bit = 0; bit < width; bit++)
        {
            if (((value >> bit) & 1) != 0)
            {
                buffer[(bitOffset + bit) >> 3] |= (byte)(1 << ((bitOffset + bit) & 7));
            }
        }

        return bitOffset + width;
    }
}
