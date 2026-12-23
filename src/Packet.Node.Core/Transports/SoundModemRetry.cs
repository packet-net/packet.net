namespace Packet.Node.Core.Transports;

/// <summary>
/// Reopens a sound-card service after its device failed, for the services with no port supervisor
/// (ARDOP and paging): the same backoff as the supervisor's, 5 s doubling to 60 s.
/// </summary>
/// <remarks>The owner calls <see cref="Arm"/> and <see cref="Cancel"/> under its own gate.</remarks>
internal sealed class SoundModemRetry(TimeProvider time)
{
    private CancellationTokenSource? _cancel;

    /// <summary>Calls <paramref name="attempt"/> after each delay until it returns true or
    /// <see cref="Cancel"/> is called. Replaces a loop already running.</summary>
    public void Arm(Func<CancellationToken, Task<bool>> attempt)
    {
        Cancel();
        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        CancellationToken token = cancel.Token;

        // The first delay is on the clock before this returns.
        Task first = Task.Delay(Hosting.PortSupervisor.RetryInitialDelay, time, token);
        _ = RunAsync(first, attempt, token);
    }

    public void Cancel()
    {
        // Not disposed: the loop may still hold the token, and the source has no timer of its own.
        _cancel?.Cancel();
        _cancel = null;
    }

    private async Task RunAsync(Task wait, Func<CancellationToken, Task<bool>> attempt, CancellationToken token)
    {
        TimeSpan delay = Hosting.PortSupervisor.RetryInitialDelay;
        try
        {
            while (true)
            {
                await wait.ConfigureAwait(false);
                if (await attempt(token).ConfigureAwait(false))
                {
                    return;
                }

                delay = delay * 2 > Hosting.PortSupervisor.RetryMaxDelay ? Hosting.PortSupervisor.RetryMaxDelay : delay * 2;
                wait = Task.Delay(delay, time, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }
}
