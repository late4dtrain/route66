using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;

namespace Late4dTrain.Route66.Execution;

/// <summary>Receives immediate operations after the router has validated their routes.</summary>
public interface IOutgoingMessageCapture
{
    void Send<T>(T message, CancellationToken token) where T : ICommand;
    void Publish<T>(T message, CancellationToken token) where T : IEvent;
}

/// <summary>Bind a capture to one router for the duration of an awaited operation.</summary>
public sealed class OutgoingCaptureScope : IDisposable
{
    private static readonly AsyncLocal<OutgoingCaptureScope?> Current = new();
    internal static bool HasCapture => Current.Value is not null;
    private readonly WeakReference<IRoute66Router>? _router;
    private OutgoingCaptureScope? _previous;
    private volatile IOutgoingMessageCapture? _capture;
    private bool _disposed;

    private OutgoingCaptureScope(IRoute66Router? router, IOutgoingMessageCapture? capture)
    {
        _previous = Current.Value;
        _router = router is null ? null : new WeakReference<IRoute66Router>(router);
        _capture = capture;
        // Suppression affects individual sends only. Keep the frame visible to the top-level batch guard.
        Current.Value = this;
    }

    public static OutgoingCaptureScope Enter(IRoute66Router router, IOutgoingMessageCapture capture) =>
        new(router ?? throw new ArgumentNullException(nameof(router)), capture ?? throw new ArgumentNullException(nameof(capture)));

    public static OutgoingCaptureScope? Suppress() => Current.Value?._router is null ? null : new(null, null);

    /// <summary>True only inside the active, unsuppressed capture that owns this scope.</summary>
    public bool IsCurrent => ReferenceEquals(Current.Value, this) && _capture is not null;

    internal static IOutgoingMessageCapture? For(IRoute66Router router)
    {
        var scope = Current.Value;
        if (scope?._router is null || !scope._router.TryGetTarget(out var owner) || !ReferenceEquals(owner, router))
        {
            return null;
        }

        return scope._capture ?? throw new InvalidOperationException("The outgoing capture is closed. Await all sends before completing the handler.");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // Children that inherited this frame must neither retain the batch nor send outside it.
        _capture = null;
        Current.Value = _previous;
        _previous = null;
    }
}
