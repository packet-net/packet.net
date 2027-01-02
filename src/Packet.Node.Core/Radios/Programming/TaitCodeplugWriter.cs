using System.Globalization;
using M0LTE.Tait.Codeplug;

namespace Packet.Node.Core.Radios.Programming;

/// <summary>What a completed programming run learned about the radio it read (and, on a program
/// run, wrote).</summary>
/// <param name="Model">The radio's product code (e.g. <c>TMAB12-B100_0201</c>).</param>
/// <param name="Serial">The radio's serial number.</param>
/// <param name="BackupPath">Where the codeplug read off the radio was snapshotted, or null when no
/// backup directory was configured.</param>
/// <param name="RecordsWritten">How many codeplug records the write block committed. 0 on a
/// read-only run.</param>
/// <param name="Current">The settings the radio's codeplug held when it was read - before a byte of
/// any plan was applied.</param>
public sealed record TaitCodeplugWriteOutcome(
    string? Model,
    string? Serial,
    string? BackupPath,
    int RecordsWritten,
    TaitRadioSettings? Current = null);

/// <summary>
/// The hardware seam of a programming run: everything that touches the radio's serial port, behind
/// one blocking call. Production is <see cref="TaitCodeplugWriter"/> over
/// <c>M0LTE.Tait.Codeplug</c>; the session tests substitute a scripted double so the whole
/// take-the-port-down / program / bring-it-back orchestration - and every path that must put the
/// port back - runs with no radio and no serial port.
/// </summary>
/// <remarks>
/// Deliberately synchronous: the codeplug library's protocol engine is lock-step blocking I/O, and
/// pretending otherwise would only add a layer of fake asynchrony. The session runs it on a
/// background thread.
/// </remarks>
internal interface ITaitCodeplugWriter
{
    /// <summary>
    /// Read the radio's codeplug and, when <paramref name="plan"/> is not null, apply it and write
    /// it back.
    /// </summary>
    /// <param name="devicePath">The serial device the radio's programming interface is on.</param>
    /// <param name="plan">What to write, or null for a read-only run.</param>
    /// <param name="backupDirectory">Where to snapshot the codeplug as read, or null to skip the
    /// snapshot (no directory configured).</param>
    /// <param name="report">Progress sink: state, an optional 0..1 fraction within it, and a line
    /// of operator-facing text. Called on the calling thread, often.</param>
    /// <param name="cancellationToken">Abandons the run. Honoured up to the moment the write block
    /// opens; past that the codeplug is being modified and the write always runs to its commit.</param>
    /// <param name="ccdiBaud">The rate at which this node controls the radio over CCDI <b>on this
    /// same device</b>, or null when it does not. Lets the run restart the radio itself.</param>
    /// <param name="refuse">Given the serial number read from the radio, why it must not be written,
    /// or null. Asked before anything is written; not asked for a read.</param>
    TaitCodeplugWriteOutcome Program(
        string devicePath,
        TaitProgramPlan? plan,
        string? backupDirectory,
        Action<TaitProgramState, double?, string> report,
        CancellationToken cancellationToken,
        int? ccdiBaud = null,
        Func<string?, string?>? refuse = null);
}

/// <summary>
/// The production <see cref="ITaitCodeplugWriter"/>: <c>M0LTE.Tait.Codeplug</c>'s
/// <see cref="TaitProgrammer"/> over the local serial port.
/// </summary>
/// <remarks>
/// <para>
/// The sequence is the CLI's <c>patch</c> verb, command for command: connect (which is where the
/// operator may have to power-cycle the radio), read the whole codeplug, snapshot it to a <c>.m8p</c> file,
/// apply the plan, write it back. Read-modify-write rather than a canned image, so everything the
/// plan does not name - the radio's identity, its audio routing, its GPS and customer-data blocks -
/// survives. The identity comes out of the image's own section 0 rather than a separate
/// <c>Interrogate</c>, so nothing goes down the wire that the CLI's proven path does not send.
/// </para>
/// <para>
/// The port opens at 19200, the rate the programming handshake runs at; no baud probing, because
/// the boot-latch flow only gives one power-cycle to get it right. The library's own guards stay
/// on: it refuses to write a radio whose codeplug database version is not one the field map is
/// validated against.
/// </para>
/// </remarks>
internal sealed class TaitCodeplugWriter : ITaitCodeplugWriter
{
    /// <summary>How long the connect keeps probing for the radio's boot banner. The operator has to
    /// walk to the radio and switch it off and on again, so this is generous.</summary>
    internal static readonly TimeSpan PowerCycleWait = TimeSpan.FromSeconds(90);

    /// <summary>The line rate the programming handshake runs at.</summary>
    internal const int ProgrammingBaud = 19200;

    /// <summary>How long to try before asking for a power-cycle: two probes, because a radio that was
    /// ready has been seen to miss the first.</summary>
    private static readonly TimeSpan QuickWait = TimeSpan.FromSeconds(2.5);

    private static readonly TimeSpan ResetSettle = TimeSpan.FromMilliseconds(20);

    private readonly Func<string, ISerialLine> openLine;

    /// <summary>The shared production instance (opens a real serial port).</summary>
    internal static TaitCodeplugWriter Instance { get; } = new();

    /// <summary>Create the writer. <paramref name="openLine"/> is the serial-port factory; null
    /// opens a real <see cref="SerialPortLine"/> at <see cref="ProgrammingBaud"/>.</summary>
    internal TaitCodeplugWriter(Func<string, ISerialLine>? openLine = null)
    {
        this.openLine = openLine ?? (path => new SerialPortLine(path, ProgrammingBaud));
    }

    /// <inheritdoc/>
    public TaitCodeplugWriteOutcome Program(
        string devicePath,
        TaitProgramPlan? plan,
        string? backupDirectory,
        Action<TaitProgramState, double?, string> report,
        CancellationToken cancellationToken,
        int? ccdiBaud = null,
        Func<string?, string?>? refuse = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(devicePath);
        ArgumentNullException.ThrowIfNull(report);

        using ISerialLine line = openLine(devicePath);
        using TaitProgrammer programmer = Connect(line, ccdiBaud, report, cancellationToken);
        programmer.Progress += (_, p) => report(MapPhase(p.Phase), p.Fraction, p.What);

        report(TaitProgramState.Reading, null, "programming mode latched; reading the codeplug");
        CodeplugImage image = programmer.ReadImage(cancellationToken: cancellationToken);
        TaitIdentity identity = TaitIdentity.FromSectionZero(
            [.. image.Records.Where(r => r.Section == 0x00)]);

        TaitRadioSettings current = TaitCodeplugReader.Describe(image);
        report(TaitProgramState.Reading, null,
            $"read {image.Records.Count} records from {identity.Model ?? "an unidentified radio"}" +
            $" s/n {identity.Serial ?? "?"}, codeplug database {current.DatabaseVersion ?? "(unknown)"}");
        report(TaitProgramState.Reading, null, DescribeCurrent(current));

        string? backupPath = SaveBackup(image, backupDirectory, identity, report);

        if (plan is null)
        {
            report(TaitProgramState.Reading, null, "read only - nothing was written to the radio");
            return new TaitCodeplugWriteOutcome(identity.Model, identity.Serial, backupPath, 0, current);
        }

        if (refuse?.Invoke(identity.Serial) is { } wrongRadio)
        {
            throw new InvalidOperationException(wrongRadio);
        }

        // Band split first: refusing here costs the operator a power-cycle, but writing a 70 cm
        // frequency into a 2 m radio costs them a radio that transmits nowhere useful.
        if (plan.CheckBand(identity.Model) is { } bandRefusal)
        {
            throw new InvalidOperationException(bandRefusal);
        }

        CodeplugFields fields = CodeplugFields.Open(image);
        int before = fields.ChannelCount;
        plan.ApplyTo(fields);
        if (plan.ReplaceChannelTable && before > 1)
        {
            report(TaitProgramState.Writing, null,
                $"channel table shrunk from {before} channels to 1");
        }

        report(TaitProgramState.Writing, null, $"writing {plan}");
        int written = programmer.WriteImage(fields.Image, cancellationToken);
        report(TaitProgramState.Writing, null,
            $"{written} records committed - the radio restarts on the new codeplug by itself");

        return new TaitCodeplugWriteOutcome(identity.Model, identity.Serial, backupPath, written, current);
    }

    /// <summary>
    /// Get the radio into programming mode, asking for a power-cycle only when it is needed. A radio
    /// whose CCDI is not on the microphone socket answers the first probe there at once (measured on
    /// a TM8110: the <c>v</c> banner comes 0.64 s after the reset). One whose CCDI is on that socket
    /// takes the probe as CCDI, so if this node already controls it over this device it is restarted
    /// with a CCDI reset, which opens the same window. Only then is the operator asked.
    /// </summary>
    /// <remarks>The CCDI reset is not tried on an unknown radio: one that powers up in transparent
    /// mode at that rate would put the byte on the air.</remarks>
    private static TaitProgrammer Connect(
        ISerialLine line, int? ccdiBaud, Action<TaitProgramState, double?, string> report,
        CancellationToken cancellationToken)
    {
        report(TaitProgramState.Starting, null,
            $"opened {line.PortName} at {ProgrammingBaud} baud; trying the radio without a power-cycle");
        if (TryConnect(line, QuickWait, cancellationToken) is { } ready)
        {
            return ready;
        }

        if (ccdiBaud is { } baud)
        {
            report(TaitProgramState.Starting, null, "restarting the radio over its control channel");
            line.SetBaudRate(baud);
            line.Write("^"u8.ToArray(), 0, 1);
            Thread.Sleep(ResetSettle);   // let the byte leave before the rate changes under it
            line.SetBaudRate(ProgrammingBaud);
            if (TryConnect(line, QuickWait, cancellationToken) is { } restarted)
            {
                return restarted;
            }
        }

        report(TaitProgramState.PowerCycle, null, "power-cycle the radio now");
        long deadline = Environment.TickCount64 + (long)PowerCycleWait.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            // An attempt also ends early when the radio answers the reset and then goes quiet.
            var left = TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));
            if (TryConnect(line, left, cancellationToken) is { } latched)
            {
                return latched;
            }
        }

        throw new TimeoutException(
            $"the radio did not enter programming mode within {(int)PowerCycleWait.TotalSeconds} s");
    }

    /// <summary>One attempt to latch programming mode, or null when the radio does not answer. The
    /// line stays open either way: a programmer that never connected holds nothing else.</summary>
    private static TaitProgrammer? TryConnect(ISerialLine line, TimeSpan wait, CancellationToken cancellationToken)
    {
        var programmer = new TaitProgrammer(
            line, new ProgrammerOptions { ConnectWaitMs = (int)wait.TotalMilliseconds });
        try
        {
            programmer.Connect(cancellationToken);
            return programmer;
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>One line of "what this radio is set to now", for the run's feed. A codeplug on an
    /// unmapped database version says so instead, because that is the fact that decides whether a
    /// write is even possible.</summary>
    private static string DescribeCurrent(TaitRadioSettings s) =>
        s.RxFrequencyHz is { } rx
            ? $"currently: channel 1 rx {TaitProgramPlan.Describe(rx)}" +
              (s.TxFrequencyHz is { } tx && tx != rx ? $" tx {TaitProgramPlan.Describe(tx)}" : " (simplex)") +
              $", {s.Bandwidth}, {s.Power} power, tones rx={s.RxTone ?? "?"}/tx={s.TxTone ?? "?"}" +
              $", {s.ChannelCount} channel(s), pdn profile {s.Profile}"
            : $"this node's field map does not cover codeplug database version " +
              $"'{s.DatabaseVersion ?? "(unknown)"}', so its settings cannot be read and a write would be refused";

    /// <summary>
    /// Snapshot the codeplug exactly as it was read, before a byte of any plan is applied - the
    /// library's first safety rail, and the only way back if a write turns out to have been a
    /// mistake. A snapshot failure is reported and the run continues: refusing to program because a
    /// disk write failed would be a worse outcome than programming without the belt.
    /// </summary>
    private static string? SaveBackup(
        CodeplugImage image, string? backupDirectory, TaitIdentity identity,
        Action<TaitProgramState, double?, string> report)
    {
        if (string.IsNullOrWhiteSpace(backupDirectory))
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(backupDirectory);
            string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string serial = Sanitise(identity.Serial) is { Length: > 0 } s ? s : "unknown";
            string path = Path.Combine(backupDirectory, $"tait-{serial}-{stamp}.m8p");
            File.WriteAllText(path, image.ToM8p());
            report(TaitProgramState.Reading, null, $"codeplug saved to {path}");
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            report(TaitProgramState.Reading, null, $"could not save the codeplug snapshot: {ex.Message}");
            return null;
        }
    }

    private static string Sanitise(string? value) =>
        new([.. (value ?? string.Empty).Where(char.IsAsciiLetterOrDigit)]);

    private static TaitProgramState MapPhase(ProgrammerPhase phase) => phase switch
    {
        ProgrammerPhase.WaitingForRadio => TaitProgramState.PowerCycle,
        ProgrammerPhase.Connected or ProgrammerPhase.Reading => TaitProgramState.Reading,
        _ => TaitProgramState.Writing,
    };
}
