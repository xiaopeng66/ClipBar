using System.Windows.Threading;

namespace ClipBar.App.ViewModels;

public sealed partial class MainViewModel
{
    internal sealed class FilterInputTurn
    {
        private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(8);
        private readonly object _gate = new();
        private readonly DispatcherOperation _operation;
        private readonly TimeProvider _clock;
        private readonly ITimer _deadline;
        private DispatcherOperation? _deadlineCheck;
        private long _renewedAt;
        private bool _checkQueued;
        private bool _retired;

        internal FilterInputTurn(Dispatcher dispatcher, TimeProvider? clock = null)
        {
            _clock = clock ?? TimeProvider.System;
            _operation = dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Input);
            _deadline = _clock.CreateTimer(static state => ((FilterInputTurn)state!).OnDeadline(), this,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _operation.Completed += OnFinished;
            _operation.Aborted += OnFinished;
            Renew();
        }

        internal Task Task => _operation.Task;

        internal bool IsPending
        {
            get
            {
                lock (_gate)
                    return !_retired && _operation.Status == DispatcherOperationStatus.Pending;
            }
        }

        internal void Renew()
        {
            lock (_gate)
            {
                if (_retired) return;
                _renewedAt = _clock.GetTimestamp();
                _deadline.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
            }
            if (_operation.Status != DispatcherOperationStatus.Pending) Retire();
            else TrySetPriority(DispatcherPriority.Input);
        }

        private void OnDeadline()
        {
            lock (_gate)
            {
                if (_retired || _checkQueued) return;
                // Change cannot retract a worker already queued for an older intent.
                var remaining = QuietPeriod - _clock.GetElapsedTime(_renewedAt);
                if (remaining > TimeSpan.Zero)
                {
                    _deadline.Change(remaining, Timeout.InfiniteTimeSpan);
                    return;
                }
                _checkQueued = true;
            }
            try
            {
                // Do not hold our gate across Dispatcher calls: its synchronous hooks
                // may ask the UI thread to cancel this very turn. The one foreground
                // check also keeps every priority change on the owning UI thread.
                var check = _operation.Dispatcher.InvokeAsync(CheckDeadline, DispatcherPriority.Loaded);
                bool abort;
                lock (_gate)
                {
                    abort = _retired || !_checkQueued || check.Status != DispatcherOperationStatus.Pending;
                    if (!abort) _deadlineCheck = check;
                }
                if (abort) check.Abort();
            }
            catch (Exception exception) when (IsNonFatal(exception)) { Retire(); }
        }

        private void CheckDeadline()
        {
            lock (_gate)
            {
                _deadlineCheck = null;
                _checkQueued = false;
                if (_retired) return;
                var remaining = QuietPeriod - _clock.GetElapsedTime(_renewedAt);
                if (remaining > TimeSpan.Zero)
                {
                    _deadline.Change(remaining, Timeout.InfiniteTimeSpan);
                    return;
                }
            }
            if (_operation.Status != DispatcherOperationStatus.Pending) Retire();
            // Input is gated by native pending messages; Loaded is foreground work.
            // Promote the same no-op, not the caller's captured await continuation.
            else TrySetPriority(DispatcherPriority.Loaded);
        }

        private void TrySetPriority(DispatcherPriority priority)
        {
            try { _operation.Priority = priority; }
            catch (Exception exception) when (IsNonFatal(exception))
            {
                // An observer failure must not escape the deadline path or create a
                // replacement task. The original Input operation remains fenced.
                Retire();
            }
        }

        private static bool IsNonFatal(Exception exception)
            => exception is not OutOfMemoryException and not StackOverflowException and not AccessViolationException;

        private void OnFinished(object? sender, EventArgs args) => Retire();

        private void Retire()
        {
            DispatcherOperation? check;
            lock (_gate)
            {
                if (_retired) return;
                _retired = true;
                _deadline.Dispose();
                check = _deadlineCheck;
                _deadlineCheck = null;
                _checkQueued = false;
            }
            _operation.Completed -= OnFinished;
            _operation.Aborted -= OnFinished;
            check?.Abort();
        }

        internal void Cancel()
        {
            Retire();
            // Abort may synchronously resume cancelled waiters. The owner detached
            // this turn first, so its cleanup cannot clear a reentrant new intent.
            _operation.Abort();
        }
    }
}
