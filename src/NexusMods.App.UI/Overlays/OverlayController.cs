using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using ReactiveUI;

namespace NexusMods.App.UI.Overlays;

/// <inheritdoc />
public class OverlayController : ReactiveObject, IOverlayController
{
    private readonly object _lockObject = new();
    public IOverlayViewModel? CurrentOverlay { get; set; }
    
    private Queue<IOverlayViewModel> _queue = new();
    public void Enqueue(IOverlayViewModel overlayViewModel)
    {
        bool changed;
        lock (_lockObject)
        {
            overlayViewModel.Controller = this;
            _queue.Enqueue(overlayViewModel);

            changed = ProcessNext();
        }

        if (changed) NotifyCurrentOverlayChanged();
    }

    public async Task<TResult?> EnqueueAndWait<TResult>(IOverlayViewModel<TResult> overlayViewModel)
    {
        Enqueue(overlayViewModel);
        await overlayViewModel.CompletionTask;
        return overlayViewModel.Result;
    }

    /// <summary>
    /// Makes the next overlay the current one if there is none. Returns whether the current overlay changed.
    /// </summary>
    private bool ProcessNext()
    {
        if (CurrentOverlay != null)
        {
            return false;
        }
        if (_queue.Count == 0)
        {
            return false;
        }
        
        CurrentOverlay = _queue.Dequeue();
        CurrentOverlay.Status = Status.Visible;
        return true;
    }

    // This waits for the UI thread, so never call it while holding the lock: the UI thread may be waiting for the lock.
    private void NotifyCurrentOverlayChanged()
    {
        Dispatcher.UIThread.Invoke(() =>
            {
                this.RaisePropertyChanged(nameof(CurrentOverlay));
            }
        );
    }

    public void Remove(IOverlayViewModel model)
    {
        var changed = false;
        lock (_lockObject)
        {
            if (CurrentOverlay == model)
            {
                var oldOverlay = CurrentOverlay;
                oldOverlay.Status = Status.Closed;
                CurrentOverlay = null;
                ProcessNext();
                changed = true;
            }
            else
            {
                var items = _queue.ToArray();
                _queue.Clear();
                foreach (var item in items)
                {
                    if (item == model)
                        continue;
                    _queue.Enqueue(item);
                }
            }
        }

        if (changed) NotifyCurrentOverlayChanged();
    }
}
