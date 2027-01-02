using System.Text.Json;
using System.Threading.Channels;
using Packet.Node.Core.Api;
using Packet.Node.Core.Audio;
using Packet.Node.Core.Audit;
using Packet.Node.Core.Configuration;

namespace Packet.Node.Api;

/// <summary>
/// The sound card levels: <c>GET /api/v1/audio/levels</c> lists every sound card in the
/// configuration, <c>PUT /audio/levels/{id}</c> sets its levels, <c>GET …/meter</c> streams what it is
/// hearing, and <c>POST</c> and <c>DELETE …/tone</c> send and stop the deviation test tone. Reading is
/// read-scoped. Setting a level or transmitting is admin-scoped and audited.
/// </summary>
public static class PdnAudioLevelsApi
{
    /// <summary>Map the endpoints under <c>/api/v1</c>.</summary>
    public static void MapPdnAudioLevelsApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var read = app.MapGroup("/api/v1").RequireAuthorization(PdnAuthPolicies.Read);
        var admin = app.MapGroup("/api/v1").RequireAuthorization(PdnAuthPolicies.Admin);

        read.MapGet("/audio/levels", async (IConfigProvider config, SoundCardLevelService levels, CancellationToken ct) =>
        {
            var rows = new List<SoundCardLevels>();
            foreach (SoundCardUser card in SoundCardUser.All(config.Current))
            {
                rows.Add(levels.Describe(card, await levels.ReadAsync(card.Device, ct)));
            }

            return Results.Ok(rows);
        });

        admin.MapPut("/audio/levels/{id}", async (
            string id, SoundCardLevelRequest request, HttpContext ctx, IConfigProvider config,
            SoundCardLevelService levels, IAuditLog audit, TimeProvider clock) =>
        {
            if (Find(config.Current, id) is not { } card)
            {
                return NoCard(id);
            }

            if ((request.ReceiveDb is null && request.TransmitDb is null)
                || !double.IsFinite(request.ReceiveDb ?? 0) || !double.IsFinite(request.TransmitDb ?? 0))
            {
                return Results.BadRequest(new { error = "Give a receive level, a transmit level, or both, in dB." });
            }

            // Not the request's token: a level half moved because the browser went away would be
            // neither the old one nor the new.
            SoundCardState state = await levels.SetAsync(card.Device, request.ReceiveDb, request.TransmitDb, CancellationToken.None);
            audit.RecordRest(ctx, clock, "audio.levels", id, state.Problem is null ? "ok" : "failed",
                FormattableString.Invariant($"receive={request.ReceiveDb} dB transmit={request.TransmitDb} dB"));
            return Results.Ok(levels.Describe(card, state));
        });

        read.MapGet("/audio/levels/{id}/meter", MeterAsync).WithMetadata(AcceptsQueryAccessToken.Instance);

        admin.MapPost("/audio/levels/{id}/tone", (
            string id, SoundCardToneRequest request, HttpContext ctx, IConfigProvider config,
            SoundCardLevelService levels, IAuditLog audit, TimeProvider clock) =>
        {
            if (Find(config.Current, id) is not { } card)
            {
                return NoCard(id);
            }

            if (levels.SessionFor(card.Device) is not { } session)
            {
                return Results.Conflict(new { error = $"{card.Name} is not running, so it cannot transmit." });
            }

            if (!card.Fm)
            {
                return Results.Conflict(new { error = "The tone sets FM deviation, and this is not an FM mode." });
            }

            if (config.Current.Identity.Callsign.StartsWith("N0CALL", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Conflict(new { error = "Set the node's callsign first: the tone is identified with it." });
            }

            if (session.StartTone(request.ToneHz, request.Seconds, config.Current.Identity.Callsign) is { } refused)
            {
                return Results.Conflict(new { error = refused });
            }

            audit.RecordRest(ctx, clock, "audio.tone", id, "requested",
                FormattableString.Invariant($"{request.ToneHz:0.#} Hz for {request.Seconds} s"));
            return Results.Accepted(value: session.Tone);
        });

        admin.MapDelete("/audio/levels/{id}/tone", (
            string id, HttpContext ctx, IConfigProvider config, SoundCardLevelService levels, IAuditLog audit, TimeProvider clock) =>
        {
            if (Find(config.Current, id) is not { } card)
            {
                return NoCard(id);
            }

            levels.SessionFor(card.Device)?.StopTone();
            audit.RecordRest(ctx, clock, "audio.tone.stop", id, "ok");
            return Results.NoContent();
        });
    }

    private static IResult NoCard(string id) => Results.NotFound(new { error = $"Nothing called '{id}' uses a sound card." });

    private static SoundCardUser? Find(NodeConfig config, string id) => SoundCardUser.All(config).FirstOrDefault(c => c.Id == id);

    private static async Task MeterAsync(
        string id, HttpContext ctx, IConfigProvider config, SoundCardLevelService levels, TimeProvider clock)
    {
        if (Find(config.Current, id) is not { } card || levels.SessionFor(card.Device) is not { } session)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        // Ends with the card, so that the browser reconnects to a port that has restarted.
        using var until = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, session.Closed);
        SseWriter.Begin(ctx);

        // Filled from the receive thread, which a slow browser must never hold up.
        var readings = Channel.CreateBounded<SoundCardReading>(
            new BoundedChannelOptions(4) { FullMode = BoundedChannelFullMode.DropOldest });
        using IDisposable watching = session.Watch(reading => readings.Writer.TryWrite(reading));
        await SseWriter.CommentAsync(ctx, "connected", until.Token);
        await SseWriter.PumpAsync(
            ctx, readings.Reader, clock, "level", reading => JsonSerializer.Serialize(reading, JsonSerializerOptions.Web), until.Token);
    }
}
