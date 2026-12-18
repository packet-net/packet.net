using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Packet.Node.Core.HeadEnd;

namespace Packet.Node.Tests.Transports;

/// <summary>
/// A loopback HTTP stand-in for a head-end daemon's control plane, for supervisor tests that build their own
/// <see cref="HeadEndDeviceResolver"/> from the node's configured head-end address. Serves GET /inventory from the supplied provider,
/// accepts POST /ports/{id}/line (recording each body), and answers /healthz.
/// </summary>
internal sealed class LoopbackHeadEndServer : IAsyncDisposable, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpListener listener = new();
    private readonly Func<HeadEndInventory> inventory;
    private readonly object gate = new();
    private readonly List<LineCall> lineCalls = [];
    private readonly Task loop;

    public LoopbackHeadEndServer(Func<HeadEndInventory> inventory)
    {
        this.inventory = inventory;
        int port = FreeTcpPort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        Port = port;
        loop = Task.Run(LoopAsync);
    }

    public int Port { get; }

    public string Address => $"127.0.0.1:{Port}";

    public IReadOnlyList<LineCall> LineCalls
    {
        get
        {
            lock (gate)
            {
                return [.. lineCalls];
            }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        listener.Stop();
        listener.Close();
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async Task LoopAsync()
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            try
            {
                await HandleAsync(context).ConfigureAwait(false);
            }
            catch (Exception)
            {
                try
                {
                    context.Response.StatusCode = 500;
                    context.Response.Close();
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        string path = context.Request.Url!.AbsolutePath;
        if (context.Request.HttpMethod == "GET" && path == "/inventory")
        {
            await RespondAsync(context, 200, inventory()).ConfigureAwait(false);
            return;
        }

        if (context.Request.HttpMethod == "POST" && path.StartsWith("/ports/", StringComparison.Ordinal)
            && path.EndsWith("/line", StringComparison.Ordinal))
        {
            string body;
            using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            string deviceId = Uri.UnescapeDataString(path["/ports/".Length..^"/line".Length]);
            int baud = 57600;
            using (JsonDocument parsed = JsonDocument.Parse(body))
            {
                if (parsed.RootElement.TryGetProperty("baud", out JsonElement value))
                {
                    baud = value.GetInt32();
                }
            }

            lock (gate)
            {
                lineCalls.Add(new LineCall(deviceId, body));
            }

            await RespondAsync(context, 200, new HeadEndLineParams
            {
                Baud = baud,
                DataBits = 8,
                Parity = "none",
                StopBits = 1,
            }).ConfigureAwait(false);
            return;
        }

        if (context.Request.HttpMethod == "GET" && path == "/healthz")
        {
            await RespondAsync(context, 200, new { ok = true }).ConfigureAwait(false);
            return;
        }

        await RespondAsync(context, 404, new { error = "not found" }).ConfigureAwait(false);
    }

    private static async Task RespondAsync(HttpListenerContext context, int status, object body)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), Json);
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        context.Response.Close();
    }

    private static int FreeTcpPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    internal sealed record LineCall(string DeviceId, string Body);
}
