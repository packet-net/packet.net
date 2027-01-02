using Packet.SoundModem.Audio;

namespace Packet.Node.Tests.Audio;

/// <summary>A sound card's mixer with 1 dB steps.</summary>
internal sealed class FakeCard : IAlsaMixer
{
    private sealed class Side
    {
        public double Min { get; init; }

        public double Max { get; init; }

        public double? Level { get; set; }

        public bool? On { get; set; }
    }

    private readonly Dictionary<(string, MixerDirection), Side> sides = [];
    private readonly Dictionary<string, bool> switches = [];

    /// <summary>A CM108 with everything wrong, plus a boost and the effects of an onboard card.</summary>
    public static FakeCard Cm108()
    {
        var card = new FakeCard();
        card.sides[("Speaker", MixerDirection.Playback)] = new Side { Min = -37, Max = 0, Level = -10, On = true };
        card.sides[("Mic", MixerDirection.Capture)] = new Side { Min = -12, Max = 23, Level = 8, On = false };
        card.sides[("Mic", MixerDirection.Playback)] = new Side { Min = -23, Max = 8, Level = 0, On = true };
        card.sides[("Bass", MixerDirection.Playback)] = new Side { Min = -10, Max = 10, Level = 6 };
        card.switches["Auto Gain Control"] = true;
        card.switches["Mic Boost"] = true;
        card.switches["Loudness"] = true;
        return card;
    }

    public string Card => "hw:CARD=Fake";

    public IReadOnlyList<string> Controls => [.. sides.Keys.Select(k => k.Item1).Concat(switches.Keys).Distinct()];

    public double? Level(string control, MixerDirection direction) => sides[(control, direction)].Level;

    public void Set(string control, MixerDirection direction, double db) => sides[(control, direction)].Level = db;

    public void Set(string control, bool on) => switches[control] = on;

    public bool Switch(string control) => switches[control];

    public bool? PlaybackSwitch(string control) => sides[(control, MixerDirection.Playback)].On;

    public bool? CaptureSwitch(string control) => sides[(control, MixerDirection.Capture)].On;

    public void Refresh()
    {
    }

    public bool TrySetDb(string control, MixerDirection direction, double decibels)
    {
        if (!sides.TryGetValue((control, direction), out Side? side))
        {
            return false;
        }

        side.Level = Math.Clamp(Math.Round(decibels), side.Min, side.Max);
        return true;
    }

    public MixerDbRange? ReadDbRange(string control, MixerDirection direction) =>
        sides.TryGetValue((control, direction), out Side? side) ? new MixerDbRange(side.Min, side.Max, false) : null;

    public bool TrySetVolume(string control, MixerDirection direction, int percent) =>
        sides.TryGetValue((control, direction), out Side? side)
        && TrySetDb(control, direction, side.Min + ((side.Max - side.Min) * percent / 100));

    public int StepsTo(string control, MixerDirection direction, double decibels)
    {
        Side side = sides[(control, direction)];
        return (int)(Math.Ceiling(Math.Clamp(decibels, side.Min, side.Max) - 1e-6) - side.Level!.Value);
    }

    public double? ReadStepDb(string control, MixerDirection direction, int steps)
    {
        Side side = sides[(control, direction)];
        double level = side.Level!.Value + steps;
        return level < side.Min || level > side.Max ? null : level;
    }

    public bool TrySetStep(string control, MixerDirection direction, int steps) =>
        TrySetDb(control, direction, sides[(control, direction)].Level!.Value + steps);

    public bool TryReadVolume(string control, MixerDirection direction, out int percent, out double? decibels)
    {
        percent = 0;
        decibels = null;
        if (!sides.TryGetValue((control, direction), out Side? side))
        {
            return false;
        }

        decibels = side.Level;
        percent = (int)((side.Level!.Value - side.Min) * 100 / (side.Max - side.Min));
        return true;
    }

    public bool TrySetSwitch(string control, bool on)
    {
        if (!switches.ContainsKey(control))
        {
            return false;
        }

        switches[control] = on;
        return true;
    }

    public bool TryReadSwitch(string control, out bool on) => switches.TryGetValue(control, out on);

    public bool TrySetSwitch(string control, MixerDirection direction, bool on)
    {
        if (!sides.TryGetValue((control, direction), out Side? side) || side.On is null)
        {
            return false;
        }

        side.On = on;
        return true;
    }

    public bool TryReadSwitch(string control, MixerDirection direction, out bool on)
    {
        on = sides.TryGetValue((control, direction), out Side? side) && side.On == true;
        return side?.On is not null;
    }

    public bool HasVolume(string control, MixerDirection direction) => sides.ContainsKey((control, direction));

    public void Dispose()
    {
    }
}
