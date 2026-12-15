using LosLms.Services;
using Microsoft.JSInterop;
using Xunit;

namespace LosLms.Tests.Ui;

public sealed class AutoSaveLoopTests
{
    [Theory]
    [InlineData(false, false)] // nothing changed on the page: writing would put old values back over newer ones
    [InlineData(true, true)]   // the browser is gone, so it cannot be asked
    [InlineData(true, false)]  // real unsaved changes
    public async Task ATickSavesOnlyWhenAConnectedPageHasUnsavedChanges(bool dirty, bool disconnected)
    {
        var browser = new Browser(dirty, disconnected);
        var saves = 0;
        using var loop = new AutoSaveLoop();

        loop.Start(browser, () => { saves++; return Task.CompletedTask; }, TimeSpan.FromMilliseconds(10));
        await browser.AskedTwice.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(dirty && !disconnected ? 1 : 0, saves);
    }

    [Fact]
    public async Task AFailedSaveKeepsTheChangesForTheNextTick()
    {
        var browser = new Browser(dirty: true, disconnected: false);
        var saves = 0;
        using var loop = new AutoSaveLoop();

        loop.Start(browser, () => ++saves == 1 ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask,
            TimeSpan.FromMilliseconds(10));
        await browser.AskedTwice.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, saves);
    }

    /// <summary>Stands in for losUnsaved in js/forms.js.</summary>
    private sealed class Browser(bool dirty, bool disconnected) : IJSRuntime
    {
        private readonly TaskCompletionSource _askedTwice = new();
        private bool _dirty = dirty;
        private int _asked;

        public Task AskedTwice => _askedTwice.Task;

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier == "losUnsaved.mark") { _dirty = true; return default; }

            // Signalled on the third ask, so two whole ticks are behind us.
            if (++_asked == 3) { _askedTwice.TrySetResult(); }
            if (disconnected) { throw new JSDisconnectedException("gone"); }

            var was = _dirty;
            _dirty = false;
            return new ValueTask<TValue>((TValue)(object)was);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }
}
