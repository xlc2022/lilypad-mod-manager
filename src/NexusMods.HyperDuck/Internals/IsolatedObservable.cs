using System;
using System.Reactive.Disposables;
using Microsoft.Extensions.Logging;

namespace NexusMods.HyperDuck.Internals;

/// <summary>
/// Keeps a subscriber that throws from stopping the source and its other subscribers: the exception is logged, the
/// subscriber gets it through <see cref="IObserver{T}.OnError"/>, and only that subscription ends.
/// </summary>
public sealed class IsolatedObservable<T>(IObservable<T> source, ILogger logger) : IObservable<T>
{
    public IDisposable Subscribe(IObserver<T> observer)
    {
        var isolated = new IsolatedObserver(observer, logger);
        isolated.Subscription.Disposable = source.Subscribe(isolated);
        return isolated.Subscription;
    }

    private sealed class IsolatedObserver(IObserver<T> next, ILogger logger) : IObserver<T>
    {
        private bool _isStopped;

        public SingleAssignmentDisposable Subscription { get; } = new();

        public void OnNext(T value)
        {
            if (_isStopped) return;
            try
            {
                next.OnNext(value);
            }
            catch (Exception e)
            {
                logger.LogError(e, "A subscriber failed to handle a database change and gets no more changes");
                OnError(e);
                Subscription.Dispose();
            }
        }

        public void OnError(Exception error)
        {
            if (_isStopped) return;
            _isStopped = true;
            try
            {
                next.OnError(error);
            }
            catch (Exception e)
            {
                // Subscribers without an error handler throw the error they get
                if (!ReferenceEquals(e, error)) logger.LogError(e, "A subscriber failed to handle an error");
            }
        }

        public void OnCompleted()
        {
            if (_isStopped) return;
            _isStopped = true;
            try
            {
                next.OnCompleted();
            }
            catch (Exception e)
            {
                logger.LogError(e, "A subscriber failed to handle the end of the database changes");
            }
        }
    }
}
