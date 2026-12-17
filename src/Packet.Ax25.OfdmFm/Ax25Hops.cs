namespace Packet.Ax25.OfdmFm;

/// <summary>
/// Forwards to <see cref="Packet.Ax25.ModemHost.Ax25Hops"/>, where the code now lives. Kept under
/// the old name so existing callers keep compiling.
/// </summary>
public static class Ax25Hops
{
    /// <inheritdoc cref="Packet.Ax25.ModemHost.Ax25Hops.HeardStation"/>
    public static string? HeardStation(ReadOnlySpan<byte> frame) => ModemHost.Ax25Hops.HeardStation(frame);

    /// <inheritdoc cref="Packet.Ax25.ModemHost.Ax25Hops.NextHop"/>
    public static string? NextHop(ReadOnlySpan<byte> frame) => ModemHost.Ax25Hops.NextHop(frame);

    /// <inheritdoc cref="Packet.Ax25.ModemHost.Ax25Hops.IsUiWithNoDigipeaterPending"/>
    public static bool IsUiWithNoDigipeaterPending(ReadOnlySpan<byte> frame) =>
        ModemHost.Ax25Hops.IsUiWithNoDigipeaterPending(frame);

    /// <inheritdoc cref="Packet.Ax25.ModemHost.Ax25Hops.IsExpedited"/>
    public static bool IsExpedited(ReadOnlySpan<byte> frame) => ModemHost.Ax25Hops.IsExpedited(frame);
}
