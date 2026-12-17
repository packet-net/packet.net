using Packet.Core;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Session;
using Packet.Ax25.Transport;
using Packet.Kiss;

namespace Packet.Kiss.Tests;

/// <summary>A whole AX.25 link over the shim: two listeners, each over the modem-neutral transport over a KissPacketModem over an in-memory KISS pipe.</summary>
public sealed class KissPacketModemLinkTests
{
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_link_connects_moves_a_payload_each_way_and_disconnects(bool ackMode)
    {
        var time = new FakeTimeProvider();
        var relay = new KissTestRelay(time);
        var call = new Callsign("M0AAA", 1);
        var peer = new Callsign("M0BBB", 2);
        var options = new KissPacketModemOptions { AckMode = ackMode };
        await using var a = KissStation.OnShim(call, relay.Clients[0], time, options);
        await using var b = KissStation.OnShim(peer, relay.Clients[1], time, options);

        var accepted = new TaskCompletionSource<Ax25Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Listener.SessionAccepted += (_, e) => accepted.TrySetResult(e.Session);
        await a.Listener.StartAsync();
        await b.Listener.StartAsync();

        using var cts = new CancellationTokenSource(Backstop);
        Ax25Session sessionA = await a.Listener.ConnectAsync(peer, call, extended: false, preConnectXidNegotiatesSrej: false, cts.Token);
        Ax25Session sessionB = await accepted.Task.WaitAsync(cts.Token);

        byte[] toB = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        byte[] toA = Enumerable.Range(0, 60).Select(i => (byte)(255 - i)).ToArray();
        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gotA = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        sessionB.DataLinkSignalEmitted += (_, sig) =>
        {
            if (sig is DataLinkDataIndication d)
            {
                gotB.TrySetResult(d.Info.ToArray());
            }
        };
        sessionA.DataLinkSignalEmitted += (_, sig) =>
        {
            if (sig is DataLinkDataIndication d)
            {
                gotA.TrySetResult(d.Info.ToArray());
            }
        };

        sessionA.PostEvent(new DlDataRequest(toB));
        (await gotB.Task.WaitAsync(cts.Token)).Should().Equal(toB);
        sessionB.PostEvent(new DlDataRequest(toA));
        (await gotA.Task.WaitAsync(cts.Token)).Should().Equal(toA);

        var closedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sessionA.DataLinkSignalEmitted += (_, sig) =>
        {
            if (sig is DataLinkDisconnectConfirm or DataLinkDisconnectIndication)
            {
                closedA.TrySetResult();
            }
        };
        sessionB.DataLinkSignalEmitted += (_, sig) =>
        {
            if (sig is DataLinkDisconnectConfirm or DataLinkDisconnectIndication)
            {
                closedB.TrySetResult();
            }
        };
        sessionA.PostEvent(new DlDisconnectRequest());
        await closedA.Task.WaitAsync(cts.Token);
        await closedB.Task.WaitAsync(cts.Token);
        sessionA.CurrentState.Should().Be("Disconnected");

        await relay.StopAsync();
    }

    [Fact]
    public async Task A_stack_over_the_shim_sees_the_end_of_the_kiss_stream()
    {
        var time = new FakeTimeProvider();
        var relay = new KissTestRelay(time);
        await using var a = KissStation.OnShim(new Callsign("M0AAA", 1), relay.Clients[0], time, new KissPacketModemOptions());
        IAsyncEnumerator<Ax25InboundFrame> frames = a.Stack.ReceiveAsync().GetAsyncEnumerator();
        Task<bool> next = frames.MoveNextAsync().AsTask();

        await relay.EndStreamAsync(0);

        (await next.WaitAsync(Backstop)).Should().BeFalse("the stack's receive stream ends with the KISS stream");
        a.Modem!.IsClosed.Should().BeTrue();
        a.Transport!.IsClosed.Should().BeTrue();
        Func<Task> send = () => a.Stack.SendAsync(new byte[] { 1, 2, 3 });
        await send.Should().ThrowAsync<InvalidOperationException>();
        await relay.StopAsync();
    }
}
