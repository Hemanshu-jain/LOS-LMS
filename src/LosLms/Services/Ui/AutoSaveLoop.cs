using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.JSInterop;

namespace LosLms.Services;

/// <summary>
/// Saves a stage screen's data entry on its own, on a fixed interval until disposed. A tick writes only when the browser says the
/// page has unsaved changes (losUnsaved in js/forms.js). A page nobody is connected to cannot answer, so it writes nothing: a
/// reloaded or abandoned tab must never put its old values back over newer ones. One instance per page;
/// <see cref="Start"/> is idempotent (safe to call from a re-runnable lifecycle method), and
/// overlapping ticks are skipped so a slow save never stacks up.
/// </summary>
public sealed class AutoSaveLoop : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private int _started;
    private int _running;

    /// <summary>Begin the loop. Only the first call per instance takes effect.</summary>
    public void Start(IJSRuntime js, Func<Task> saveTick, TimeSpan interval)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _ = RunAsync(js, saveTick, interval, _cts.Token);
    }

    private async Task RunAsync(IJSRuntime js, Func<Task> saveTick, TimeSpan interval, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                // Skip if the previous tick's save is still in flight.
                if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
                {
                    continue;
                }

                try
                {
                    // Taken before saving, so anything typed while the save runs counts for the next tick.
                    if (await js.InvokeAsync<bool>("losUnsaved.take", ct))
                    {
                        try { await saveTick(); }
                        catch { await js.InvokeVoidAsync("losUnsaved.mark", ct); throw; }
                    }
                }
                catch { /* ponytail: a transient save failure, or no browser to ask, just waits for the next tick */ }
                finally { Interlocked.Exchange(ref _running, 0); }
            }
        }
        catch (OperationCanceledException) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
    }
}
