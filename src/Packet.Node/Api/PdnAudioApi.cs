using Microsoft.AspNetCore.Mvc;
using Packet.Node.Core.Api;
using Packet.Node.Core.Audio;
using Packet.Node.Core.Configuration;

namespace Packet.Node.Api;

/// <summary>The sound card and PTT listing behind the port editor's pickers.</summary>
public static class PdnAudioApi
{
    /// <summary>Map <c>GET /api/v1/audio/devices</c>. Read-scoped and passive, like
    /// <c>/rigs/scan</c>.</summary>
    public static void MapPdnAudioApi(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // ?port=<id> names the port being edited, whose own card and PTT line are not "in use" to
        // itself. The scanner is unregistered only in a stripped embedder.
        app.MapGroup("/api/v1").RequireAuthorization(PdnAuthPolicies.Read)
            .MapGet("/audio/devices", (string? port, [FromServices] IAudioDeviceScanner? scanner, IConfigProvider config) =>
            {
                var current = config.Current;
                var others = current with { Ports = [.. current.Ports.Where(p => p.Id != port)] };
                return Results.Ok(scanner?.Scan(others) ?? new AudioDeviceScan([], []));
            });
    }
}
