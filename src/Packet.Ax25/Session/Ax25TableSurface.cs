using Packet.Ax25.Sdl;
using SdlEvent = Packet.Ax25.Sdl.Ax25Event;

namespace Packet.Ax25.Session;

/// <summary>
/// The generated tables packet.net runs, as far as the session core needs them: each run
/// state's saved inputs (the figure's Save symbol, "Requeue"), as emitted by
/// Packet.Ax25.Sdl 0.14.0 (AX.25 2.3 fix E: ax25spec PR #134 and #205; ax25sdl #97, #116,
/// #120).
/// </summary>
/// <remarks>
/// A state's save list is part of its transition table: an input the state saves is held
/// in arrival order and consumed in the first state entered (the same state included) that
/// does not save it (docs/explorer.md pinned semantic 19; AX.25 2.2 C1.2).
/// </remarks>
internal static class Ax25TableSurface
{
    /// <summary>Saved inputs per run state, by state name.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<SdlEvent>> SavesByState { get; } =
        new Dictionary<string, IReadOnlyList<SdlEvent>>
        {
            ["Disconnected"] = DataLink_Disconnected.Saves,
            ["AwaitingConnection"] = DataLink_AwaitingConnection.Saves,
            ["AwaitingV22Connection"] = DataLink_AwaitingV22Connection.Saves,
            ["Connected"] = DataLink_Connected.Saves,
            ["AwaitingRelease"] = DataLink_AwaitingRelease.Saves,
            ["TimerRecovery"] = DataLink_TimerRecovery.Saves,
            ["Ready"] = ManagementDataLink_Ready.Saves,
            ["Negotiating"] = ManagementDataLink_Negotiating.Saves,
        };

    /// <summary>True when <paramref name="state"/> saves <paramref name="on"/>.</summary>
    public static bool Saves(string state, SdlEvent on) =>
        SavesByState.TryGetValue(state, out var saves) && saves.Contains(on);
}
