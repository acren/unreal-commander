using System;
using System.Threading.Tasks;

namespace LocalAutomation.Runtime.Tests;

/// <summary>
/// Passes one value from a test or task body to the code that waits for it. Only the first value counts.
/// </summary>
internal class Signal<T>
{
    // Waiters continue on another thread, so the task body that sets the signal never runs test code inline.
    private readonly TaskCompletionSource<T> _source = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Gets whether a value was set.
    /// </summary>
    public bool IsSet => _source.Task.IsCompleted;

    /// <summary>
    /// Sets the value. Later calls do nothing.
    /// </summary>
    public void Set(T value)
    {
        _source.TrySetResult(value);
    }

    /// <summary>
    /// Waits for the value, or throws a <see cref="TimeoutException"/> after the timeout.
    /// </summary>
    public Task<T> WaitAsync(int seconds)
    {
        return _source.Task.WaitAsync(TimeSpan.FromSeconds(seconds));
    }
}

/// <summary>
/// Opens one gate, or reports one event, between a test and its task bodies.
/// </summary>
internal sealed class Signal : Signal<bool>
{
    /// <summary>
    /// Sets the signal. Later calls do nothing.
    /// </summary>
    public void Set()
    {
        Set(true);
    }
}
