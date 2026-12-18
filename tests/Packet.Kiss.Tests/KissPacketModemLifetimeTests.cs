using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Transport;
using Packet.Kiss;
using Packet.ModemHost;

namespace Packet.Kiss.Tests;

/// <summary>A KISS link that ends: what waits is dropped as LinkClosed, then Closed is raised once, then nothing.</summary>
public sealed class KissPacketModemLifetimeTests
{
    private static readonly LinkAddress Alice = LinkAddress.FromAscii("M0LTE-1");
    private static readonly LinkAddress Bob = LinkAddress.FromAscii("G9XYZ");

    // Hang backstop only: a healthy run never waits on it.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_link_that_ends_drops_what_waits_then_says_closed_once()
    {
        using var rig = new Rig(ackMode: false);
        rig.Driver.HoldWrites = true;
        rig.Send(1);
        rig.Send(2);
        rig.Send(3);
        await rig.Driver.WriteStartedAsync();

        // The driver is slow to notice the end: the held write ignores cancellation until the test lets it go.
        rig.Driver.EndReceiveStream();
        await rig.Driver.CancelSeenAsync();
        rig.Closed.Task.IsCompleted.Should().BeFalse("Closed follows the drops, and the writer has not finished");
        rig.Driver.ReleaseWrites();
        await rig.Closed.Task.WaitAsync(Backstop);
        await rig.Modem.DisposeAsync();

        rig.Sequence.Take(3).Should().OnlyContain(s => s.StartsWith("Dropped:", StringComparison.Ordinal) && s.EndsWith(":LinkClosed", StringComparison.Ordinal));
        rig.Sequence.Take(3).Select(s => s.Split(':')[1]).Should().BeEquivalentTo(new[] { "1", "2", "3" });
        rig.Sequence.Should().HaveCount(4, "three drops, then Closed once, then nothing");
        rig.Sequence[3].Should().Be("Closed");
        rig.ClosedWasClosed.Should().Equal(true);
    }

    [Fact]
    public async Task A_link_that_ends_under_ackmode_drops_what_waits_for_an_echo_and_a_late_echo_raises_nothing()
    {
        using var rig = new Rig(ackMode: true);
        rig.Send(1);
        rig.Send(2);
        await rig.Driver.WriteStartedAsync();
        await rig.Driver.WriteStartedAsync();

        rig.Driver.EndReceiveStream();
        await rig.Closed.Task.WaitAsync(Backstop);
        rig.Driver.EchoAll();
        await rig.Modem.DisposeAsync();

        rig.Sequence.Take(2).Should().OnlyContain(s => s.EndsWith(":LinkClosed", StringComparison.Ordinal));
        rig.Sequence.Should().HaveCount(3);
        rig.Sequence[2].Should().Be("Closed");
    }

    [Fact]
    public async Task A_faulted_receive_stream_ends_the_link_the_same_way()
    {
        using var rig = new Rig(ackMode: false);
        rig.Driver.HoldWrites = true;
        rig.Send(1);
        await rig.Driver.WriteStartedAsync();

        rig.Driver.FaultReceiveStream(new IOException("connection reset"));
        await rig.Driver.CancelSeenAsync();
        rig.Driver.ReleaseWrites();
        await rig.Closed.Task.WaitAsync(Backstop);
        await rig.Modem.DisposeAsync();

        rig.Sequence.Should().Equal("Dropped:1:LinkClosed", "Closed");
    }

    [Fact]
    public async Task A_closed_modem_with_nothing_waiting_still_raises_closed_and_refuses_sends()
    {
        using var rig = new Rig(ackMode: false);
        rig.Modem.IsClosed.Should().BeFalse();

        rig.Driver.EndReceiveStream();
        await rig.Closed.Task.WaitAsync(Backstop);

        rig.Modem.IsClosed.Should().BeTrue();
        rig.Sequence.Should().Equal("Closed");
        ((Action)(() => rig.Send(9))).Should().Throw<InvalidOperationException>().WithMessage("modem closed");
        await rig.Modem.DisposeAsync();
        rig.Sequence.Should().Equal("Closed");
        (rig.Modem as IModemLifetime).Should().NotBeNull("a host finds the interface with is");
    }

    [Fact]
    public async Task Disposing_drops_what_waits_then_says_closed_once()
    {
        var rig = new Rig(ackMode: false);
        rig.Driver.HoldWrites = true;
        rig.Send(1);
        rig.Send(2);
        await rig.Driver.WriteStartedAsync();

        Task dispose = rig.Modem.DisposeAsync().AsTask();
        await rig.Driver.CancelSeenAsync();
        rig.Driver.ReleaseWrites();
        await dispose;
        await rig.Modem.DisposeAsync();

        rig.Sequence.Take(2).Should().OnlyContain(s => s.EndsWith(":LinkClosed", StringComparison.Ordinal));
        rig.Sequence.Should().HaveCount(3);
        rig.Sequence[2].Should().Be("Closed");
        rig.Dispose();
    }

    private sealed class Rig : IDisposable
    {
        private readonly object gate = new();

        public Rig(bool ackMode)
        {
            Driver = new LifeDriver();
            Modem = new KissPacketModem(Driver, new KissPacketModemOptions { AckMode = ackMode }, new FakeTimeProvider());
            Modem.SetIdentity("M0LTE-1");
            Modem.Dropped += e => Add($"Dropped:{e.Tag.Value}:{e.Reason}");
            Modem.Transmitted += e => Add($"Transmitted:{e.Tag.Value}");
            Modem.Closed += () =>
            {
                lock (gate)
                {
                    ClosedWasClosed.Add(Modem.IsClosed);
                }

                Add("Closed");
                Closed.TrySetResult();
            };
        }

        public LifeDriver Driver { get; }

        public KissPacketModem Modem { get; }

        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<bool> ClosedWasClosed { get; } = [];

        public IReadOnlyList<string> Sequence
        {
            get
            {
                lock (gate)
                {
                    return [.. sequence];
                }
            }
        }

        private readonly List<string> sequence = [];

        public void Send(int tag)
            => Modem.Send(new byte[] { (byte)tag }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(tag)).Should().Be(SendResult.Accepted);

        public void Dispose() => Modem.DisposeAsync().AsTask().GetAwaiter().GetResult();

        private void Add(string s)
        {
            lock (gate)
            {
                sequence.Add(s);
            }
        }
    }

    /// <summary>A driver the test holds on signals: a held write waits for the test and then reports a cancel, an ACKMODE echo waits for the test, and the receive stream ends or faults when the test says.</summary>
    private sealed class LifeDriver : ITxCompletionTransport
    {
        private readonly object gate = new();
        private readonly Channel<int> started = Channel.CreateUnbounded<int>();
        private readonly TaskCompletionSource cancelSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<TaskCompletionSource<TxCompletion>> echoes = [];
        private readonly TaskCompletionSource receiveEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool HoldWrites { get; set; }

        public async Task WriteStartedAsync()
        {
            using var cts = new CancellationTokenSource(Backstop);
            await started.Reader.ReadAsync(cts.Token);
        }

        public Task CancelSeenAsync() => cancelSeen.Task.WaitAsync(Backstop);

        public void ReleaseWrites() => release.TrySetResult();

        public void EndReceiveStream() => receiveEnd.TrySetResult();

        public void FaultReceiveStream(Exception ex) => receiveEnd.TrySetException(ex);

        public void EchoAll()
        {
            lock (gate)
            {
                foreach (var e in echoes)
                {
                    e.TrySetResult(new TxCompletion(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
                }
            }
        }

        public async Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default)
        {
            started.Writer.TryWrite(0);
            if (HoldWrites)
            {
                // Slow to notice a cancel: the write does not end until the test lets it, and then it reports the cancel.
                using CancellationTokenRegistration seen = cancellationToken.Register(() => cancelSeen.TrySetResult());
                await release.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            var tcs = new TaskCompletionSource<TxCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                echoes.Add(tcs);
            }

            started.Writer.TryWrite(0);
            return tcs.Task;
        }

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await receiveEnd.Task.WaitAsync(cancellationToken);
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
