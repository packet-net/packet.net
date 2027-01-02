using Packet.Node.Core.Api;
using Packet.SoundModem.Audio;
using Packet.SoundModem.Linux;

namespace Packet.Node.Core.Audio;

/// <summary>
/// One open card mixer: which control is which, and the arithmetic of a level in dB.
/// </summary>
/// <remarks>
/// Transmit is one figure made of two parts. The card's control goes to its quietest step at or above
/// the level asked for, and software takes off the rest, so the level can move by 0.1 dB on a card
/// whose steps are 1 dB, and software only ever turns down. This is how <c>pdn-ofdm tone</c> does it.
/// Receive has only the card's steps: turning received audio down in software would not stop the card
/// clipping.
/// </remarks>
internal sealed class SoundCardMixer
{
    /// <summary>How far below the card's own range the software part can take the transmit level.</summary>
    internal const double MaxTrimDb = 30;

    /// <summary>The software range on a card with no transmit control in dB.</summary>
    internal const double SoftwareOnlyDb = 60;

    private const double Same = 0.05;

    // What a mute step reads as is far below this.
    private const double MutedDb = -1000;

    // Names seen on sound cards for processing a data signal must not go through. Whole words are not
    // looked for: a card spells these "3D Control - Switch", "Bass Boost", "Loudness".
    private static readonly string[] Effects =
        ["Loudness", "3D", "Bass Boost", "Enhance", "Equalizer", "Tone Control", "Noise Suppression", "Noise Reduction",
         "Echo", "High Pass", "Highpass", "Limiter", "Compressor", "Surround Mode", "DRC", "ALC"];

    private static readonly string[] ToneControls = ["Bass", "Treble"];

    private readonly IAlsaMixer mixer;
    private readonly string? capture;
    private readonly string? playback;
    private readonly List<(string Control, string What)> off = [];

    public SoundCardMixer(IAlsaMixer mixer)
    {
        this.mixer = mixer;
        MixerRoles roles = MixerHygiene.Identify(mixer);

        void Hold(IEnumerable<string> controls, string what)
        {
            foreach (string control in controls)
            {
                if (!off.Exists(o => o.Control == control))
                {
                    off.Add((control, what));
                }
            }
        }

        Hold(roles.Agc, "agc");
        Hold(mixer.Controls.Where(c => Has(c, "AGC") || Has(c, "Auto Gain")), "agc");
        Hold(roles.Boost, "boost");
        Hold(mixer.Controls.Where(c => Has(c, "Mic Boost")), "boost");
        Hold(mixer.Controls.Where(c => Effects.Any(e => Has(c, e))), "effect");
        Hold(roles.Monitors, "monitor");

        // A level is never one of the things held off. The roles are found by name first, so this
        // matters only on a card with unusual names.
        capture = roles.Capture is { } c && mixer.ReadDbRange(c, MixerDirection.Capture) is not null
            && !off.Exists(o => o.Control == c && o.What != "monitor") ? c : null;
        playback = roles.Playback is { } p && mixer.ReadDbRange(p, MixerDirection.Playback) is not null
            && !off.Exists(o => o.Control == p) ? p : null;
    }

    private static bool Has(string control, string word) => control.Contains(word, StringComparison.OrdinalIgnoreCase);

    public string? TransmitControl => playback;

    public string? ReceiveControl => capture;

    /// <summary>Switches off everything that is not one of the two levels, and unmutes those.
    /// True when something had to be changed.</summary>
    public bool HoldOff()
    {
        bool changed = false;
        mixer.Refresh();
        foreach ((string control, string what) in off)
        {
            if (!IsOff(control, what))
            {
                changed = true;
                SwitchOff(control, what);
            }
        }

        foreach (string control in mixer.Controls.Where(c => ToneControls.Contains(c, StringComparer.OrdinalIgnoreCase)))
        {
            foreach (MixerDirection side in new[] { MixerDirection.Playback, MixerDirection.Capture })
            {
                if (mixer.ReadDbRange(control, side) is { MinDb: <= 0, MaxDb: >= 0 }
                    && mixer.TryReadVolume(control, side, out _, out double? db) && db is { } now && Math.Abs(now) > 0.5)
                {
                    changed |= mixer.TrySetDb(control, side, 0);
                }
            }
        }

        foreach ((string? control, MixerDirection side) in new[] { (capture, MixerDirection.Capture), (playback, MixerDirection.Playback) })
        {
            if (control is not null && mixer.TryReadSwitch(control, side, out bool on) && !on)
            {
                changed |= mixer.TrySetSwitch(control, side, true);
            }
        }

        mixer.Refresh();
        return changed;
    }

    public IReadOnlyList<SoundCardHeldOff> HeldOff() =>
        [.. off.Select(o => new SoundCardHeldOff(o.Control, o.What, IsOff(o.Control, o.What)))];

    private bool IsOff(string control, string what)
    {
        if (what == "monitor")
        {
            return mixer.TryReadSwitch(control, MixerDirection.Playback, out bool playing)
                ? !playing
                : !mixer.TryReadVolume(control, MixerDirection.Playback, out int level, out _) || level == 0;
        }

        // A boost can be a switch, a level, or both.
        bool switchedOn = mixer.TryReadSwitch(control, out bool on) && on;
        bool raised = what == "boost" && mixer.TryReadVolume(control, MixerDirection.Capture, out int percent, out _) && percent > 0;
        return !switchedOn && !raised;
    }

    private void SwitchOff(string control, string what)
    {
        if (what == "monitor")
        {
            // Playback only: the capture side of the same control is the receive level.
            if (!mixer.TrySetSwitch(control, MixerDirection.Playback, false))
            {
                mixer.TrySetVolume(control, MixerDirection.Playback, 0);
            }

            return;
        }

        mixer.TrySetSwitch(control, false);
        if (what == "boost")
        {
            mixer.TrySetVolume(control, MixerDirection.Capture, 0);
        }
    }

    /// <summary>The receive level and its range, or null when the card has none in dB.</summary>
    public (double Db, double MinDb, double MaxDb)? Receive() =>
        capture is not null && Read(capture, MixerDirection.Capture) is { } level ? level : null;

    /// <summary>The card's part of the transmit level, or null when it has no control in dB.</summary>
    public (double Db, double MinDb, double MaxDb)? TransmitCard() =>
        playback is not null && Read(playback, MixerDirection.Playback) is { } level ? level : null;

    private (double Db, double MinDb, double MaxDb)? Read(string control, MixerDirection side)
    {
        mixer.Refresh();
        return mixer.ReadDbRange(control, side) is { } range
            && mixer.TryReadVolume(control, side, out _, out double? db) && db is { } now
                ? (now < MutedDb ? range.MinDb : now, range.MinDb, range.MaxDb)
                : null;
    }

    /// <summary>
    /// Puts the receive level on the nearest step to <paramref name="db"/>. With
    /// <paramref name="mustMove"/>, a change smaller than the card's step still moves it one step, so
    /// that a "1 dB louder" button is never dead on a card with 2 dB steps.
    /// </summary>
    public bool SetReceive(double db, bool mustMove)
    {
        if (capture is null || Receive() is not { } now)
        {
            return false;
        }

        double target = Math.Clamp(db, now.MinDb, now.MaxDb);
        int steps = mixer.StepsTo(capture, MixerDirection.Capture, target);
        double? above = mixer.ReadStepDb(capture, MixerDirection.Capture, steps);
        double? below = mixer.ReadStepDb(capture, MixerDirection.Capture, steps - 1);
        if (above is { } a && below is { } b && b < a && target - b < a - target)
        {
            steps--;
        }

        if (mustMove && Math.Abs(target - now.Db) > Same)
        {
            int way = target > now.Db ? 1 : -1;
            if (steps * way <= 0 && mixer.ReadStepDb(capture, MixerDirection.Capture, way) is not null)
            {
                steps = way;
            }
        }

        return mixer.TrySetStep(capture, MixerDirection.Capture, steps);
    }

    /// <summary>Where the transmit level can go.</summary>
    public (double MinDb, double MaxDb) TransmitRange() => TransmitCard() is { } card
        ? (card.MinDb - MaxTrimDb, card.MaxDb)
        : (-SoftwareOnlyDb, 0);

    /// <summary>The card step and the software part that make <paramref name="db"/>, without
    /// setting either. Steps are from where the card is.</summary>
    public (int Steps, double TrimDb) SplitTransmit(double db)
    {
        (double min, double max) = TransmitRange();
        double target = Math.Clamp(db, min, max);
        if (playback is null || TransmitCard() is not { } card)
        {
            return (0, Trim(target));
        }

        int steps = mixer.StepsTo(playback, MixerDirection.Playback, Math.Max(target, card.MinDb));
        return (steps, Trim(target - (mixer.ReadStepDb(playback, MixerDirection.Playback, steps) ?? card.Db)));
    }

    /// <summary>Moves the card's transmit control. 0 brings every channel to the first one's step.</summary>
    public bool MoveTransmit(int steps) => playback is null || mixer.TrySetStep(playback, MixerDirection.Playback, steps);

    public static double Trim(double db) => Math.Clamp(Math.Round(db, 2), -SoftwareOnlyDb, 0) + 0.0;
}
