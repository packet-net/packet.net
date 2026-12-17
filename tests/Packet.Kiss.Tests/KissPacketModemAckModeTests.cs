using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using Packet.Ax25.Transport;
using Packet.Kiss;
using Packet.ModemHost;

namespace Packet.Kiss.Tests;

/// <summary>KissPacketModem under ACKMODE: Transmitted follows the TNC's echo, and a missed echo is one Expired drop.</summary>
public sealed class KissPacketModemAckModeTests
{
    private static readonly LinkAddress Alice = LinkAddress.FromAscii("M0LTE-1");
    private static readonly LinkAddress Bob = LinkAddress.FromAscii("G9XYZ");

    // Hang backstop only: a healthy run never waits on it.
    private static readonly TimeSpan Backstop = TimeSpan.FromSeconds(30);

    [Fact]
    public void Ackmode_makes_transmitted_exact_and_changes_nothing_else()
    {
        using var rig = new Rig();
        rig.Modem.Capabilities.Should().Be(ModemCapabilities.PlainModem with { ExactTransmitted = true });
    }

    [Fact]
    public void Ackmode_needs_a_driver_with_tx_completion()
    {
        ((Action)(() => new KissPacketModem(new PlainOnlyDriver(), new KissPacketModemOptions { AckMode = true }, TimeProvider.System)))
            .Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task With_ackmode_transmitted_follows_the_echo()
    {
        using var rig = new Rig();
        rig.Modem.Send(new byte[] { 1, 2 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(5)).Should().Be(SendResult.Accepted);
        await rig.Driver.NextCallAsync();
        rig.Driver.Written.Should().HaveCount(1);
        rig.Outcomes.Pending.Should().Be(0, "a write is not the burst leaving the transmitter");

        rig.Time.Advance(TimeSpan.FromSeconds(2));
        rig.Driver.Echo(0);

        (await rig.Outcomes.NextAsync()).Should().Be(new Outcome(new HostTag(5), null));
        rig.Transmitted.Single().TimeOutSeconds.Should().Be(2);
        rig.Dropped.Should().BeEmpty();
    }

    [Fact]
    public async Task A_missed_echo_ends_in_one_expired_drop()
    {
        using var rig = new Rig(new KissPacketModemOptions { AckMode = true, AckTimeout = TimeSpan.FromSeconds(5) });
        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1)).Should().Be(SendResult.Accepted);
        await rig.Driver.NextCallAsync();

        rig.Time.Advance(TimeSpan.FromSeconds(4.9));
        rig.Time.Advance(TimeSpan.FromSeconds(0.1));

        (await rig.Outcomes.NextAsync()).Should().Be(new Outcome(new HostTag(1), DropReason.Expired));
        rig.Driver.Echo(0);
        await rig.Modem.DisposeAsync();
        rig.Driver.WrittenCount.Should().Be(1);
        rig.Outcomes.Pending.Should().Be(0, "a late echo raises nothing more, and nothing is left running once the modem is disposed");
        rig.Transmitted.Should().BeEmpty();
    }

    [Fact]
    public async Task Writes_do_not_wait_for_an_earlier_echo()
    {
        using var rig = new Rig();
        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 2 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(2)).Should().Be(SendResult.Accepted);
        rig.Modem.Send(new byte[] { 3 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(3)).Should().Be(SendResult.Accepted);

        for (int i = 0; i < 3; i++)
        {
            await rig.Driver.NextCallAsync();
        }

        rig.Driver.Written.Select(w => w[0]).Should().Equal(new byte[] { 1, 2, 3 }, "all three are written before any echo");
        rig.Outcomes.Pending.Should().Be(0);

        rig.Driver.Echo(2);
        rig.Driver.Echo(0);
        rig.Driver.Echo(1);
        var tags = new List<HostTag>();
        for (int i = 0; i < 3; i++)
        {
            tags.Add((await rig.Outcomes.NextAsync()).Tag);
        }

        tags.Should().BeEquivalentTo(new[] { new HostTag(1), new HostTag(2), new HostTag(3) });
        rig.Dropped.Should().BeEmpty();
    }

    [Fact]
    public async Task Under_ackmode_the_receive_pump_runs_with_nobody_subscribed_to_received()
    {
        using var rig = new Rig();
        await rig.Driver.ReceiveStartedAsync();
    }

    [Fact]
    public async Task An_outcome_being_raised_when_the_modem_is_disposed_finishes_before_dispose_returns()
    {
        var rig = new Rig();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool returned = false;
        rig.Modem.Transmitted += _ =>
        {
            entered.TrySetResult();
            release.Task.Wait(Backstop);
            returned = true;
        };
        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1));
        await rig.Driver.NextCallAsync();
        rig.Driver.Echo(0);
        await entered.Task.WaitAsync(Backstop);

        Task dispose = rig.Modem.DisposeAsync().AsTask();

        // Gives a dispose that wrongly ignores the running outcome the chance to finish; a healthy run does not depend on how long this lasts.
        SpinWait.SpinUntil(() => dispose.IsCompleted, TimeSpan.FromMilliseconds(500)).Should().BeFalse("the outcome is still being raised");
        release.SetResult();
        await dispose;
        returned.Should().BeTrue();
    }

    [Fact]
    public async Task Finished_outcomes_are_not_kept()
    {
        using var rig = new Rig();
        for (int i = 0; i < 3; i++)
        {
            rig.Modem.Send(new byte[] { (byte)i }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(i));
            await rig.Driver.NextCallAsync();
            rig.Driver.Echo(i);
            await rig.Outcomes.NextAsync();
        }

        await Packet.Tests.Shared.TestWait.ForAsync(() => rig.Modem.OutcomesInFlight == 0, "the finished outcomes to be released");
    }

    [Fact]
    public async Task Disposing_drops_what_waits_for_an_echo_with_link_closed()
    {
        var rig = new Rig();
        rig.Modem.Send(new byte[] { 1 }, Bob, Alice, LinkProtocol.Ax25Frame, new HostTag(1));
        await rig.Driver.NextCallAsync();

        await rig.Modem.DisposeAsync();

        rig.Dropped.Select(d => (d.Tag, d.Reason)).Should().Equal((new HostTag(1), DropReason.LinkClosed));
        rig.Transmitted.Should().BeEmpty();
        rig.Dispose();
    }

    private sealed class Rig : IDisposable
    {
        private readonly List<TransmittedEvent> transmitted = [];
        private readonly List<DroppedEvent> dropped = [];
        private readonly Channel<Outcome> channel = Channel.CreateUnbounded<Outcome>();
        private int pending;

        public Rig(KissPacketModemOptions? options = null)
        {
            Time = new FakeTimeProvider();
            Driver = new AckDriver();
            Modem = new KissPacketModem(Driver, options ?? new KissPacketModemOptions { AckMode = true }, Time);
            Modem.SetIdentity("M0LTE-1");
            Modem.Transmitted += e =>
            {
                lock (transmitted)
                {
                    transmitted.Add(e);
                }

                Post(new Outcome(e.Tag, null));
            };
            Modem.Dropped += e =>
            {
                lock (dropped)
                {
                    dropped.Add(e);
                }

                Post(new Outcome(e.Tag, e.Reason));
            };
            Outcomes = this;
        }

        public FakeTimeProvider Time { get; }

        public AckDriver Driver { get; }

        public KissPacketModem Modem { get; }

        public Rig Outcomes { get; }

        public int Pending => Volatile.Read(ref pending);

        public IReadOnlyList<TransmittedEvent> Transmitted
        {
            get
            {
                lock (transmitted)
                {
                    return [.. transmitted];
                }
            }
        }

        public IReadOnlyList<DroppedEvent> Dropped
        {
            get
            {
                lock (dropped)
                {
                    return [.. dropped];
                }
            }
        }

        public async Task<Outcome> NextAsync()
        {
            using var cts = new CancellationTokenSource(Backstop);
            Outcome o = await channel.Reader.ReadAsync(cts.Token);
            Interlocked.Decrement(ref pending);
            return o;
        }

        public void Dispose() => Modem.DisposeAsync().AsTask().GetAwaiter().GetResult();

        private void Post(Outcome o)
        {
            Interlocked.Increment(ref pending);
            channel.Writer.TryWrite(o);
        }
    }

    private sealed record Outcome(HostTag Tag, DropReason? DropReason);

    private sealed class PlainOnlyDriver : IAx25Transport
    {
        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>An ACKMODE driver whose echoes the test sends by hand, by the order the frames were written.</summary>
    private sealed class AckDriver : ITxCompletionTransport
    {
        private readonly object gate = new();
        private readonly List<byte[]> written = [];
        private readonly List<TaskCompletionSource<TxCompletion>> waiters = [];
        private readonly TaskCompletionSource receiveStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<int> calls = Channel.CreateUnbounded<int>();

        public IReadOnlyList<byte[]> Written
        {
            get
            {
                lock (gate)
                {
                    return [.. written];
                }
            }
        }

        public int WrittenCount => Written.Count;

        public Task ReceiveStartedAsync() => receiveStarted.Task.WaitAsync(Backstop);

        public async IAsyncEnumerable<Ax25InboundFrame> ReceiveAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            receiveStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        public async Task NextCallAsync()
        {
            using var cts = new CancellationTokenSource(Backstop);
            await calls.Reader.ReadAsync(cts.Token);
        }

        public void Echo(int index)
        {
            TaskCompletionSource<TxCompletion> tcs;
            lock (gate)
            {
                tcs = waiters[index];
            }

            tcs.TrySetResult(new TxCompletion(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        }

        public Task SendAsync(ReadOnlyMemory<byte> ax25, CancellationToken cancellationToken = default) => throw new InvalidOperationException("plain write under ACKMODE");

        public Task<TxCompletion> SendAwaitingCompletionAsync(ReadOnlyMemory<byte> ax25, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            var tcs = new TaskCompletionSource<TxCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                written.Add(ax25.ToArray());
                waiters.Add(tcs);
            }

            calls.Writer.TryWrite(0);
            return tcs.Task.WaitAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
