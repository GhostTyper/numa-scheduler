using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;

namespace NumaScheduler
{
    internal sealed class DelayWaiter : IValueTaskSource, ITimerTarget
    {
        private ManualResetValueTaskSourceCore<bool> _core;
        private readonly NumaNode _node;
        private int _pending;
        private readonly NumaNode.TimerEntry _entry;
        private Action<object?>? _continuation;
        private object? _continuationState;

        private static readonly Action<object?> _queueContinuation = QueueContinuation;
        private static readonly SendOrPostCallback _invokeContinuation = InvokeContinuation;

        internal DelayWaiter(NumaNode node)
        {
            _node = node;
            _core = new ManualResetValueTaskSourceCore<bool>();
            _pending = 0;
            _entry = new NumaNode.TimerEntry(this);
            _continuation = null;
            _continuationState = null;
        }

        internal ValueTask Schedule(long dueTicks)
        {
            _core.Reset();
            if (Interlocked.CompareExchange(ref _pending, 1, 0) != 0)
                throw new InvalidOperationException("Delay has a pending schedule.");

            _node.EnqueueTimer(_entry, dueTicks);
            return new ValueTask(this, _core.Version);
        }

        bool ITimerTarget.TryCreateTask(out NumaTask task)
        {
            if (Interlocked.CompareExchange(ref _pending, 2, 1) != 1)
            {
                task = default;
                return false;
            }

            task = new NumaTask(Complete, this);
            return true;
        }

        private static void Complete(object? state)
        {
            DelayWaiter waiter = (DelayWaiter)state!;
            waiter._core.SetResult(true);
            Interlocked.Exchange(ref waiter._pending, 0);
        }

        ValueTaskSourceStatus IValueTaskSource.GetStatus(short token)
        {
            return _core.GetStatus(token);
        }

        void IValueTaskSource.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            ValueTaskSourceOnCompletedFlags localFlags = flags & ~ValueTaskSourceOnCompletedFlags.FlowExecutionContext;
            if ((localFlags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) != 0)
            {
                _core.OnCompleted(continuation, state, token, localFlags);
                return;
            }

            _continuation = continuation;
            _continuationState = state;
            _core.OnCompleted(_queueContinuation, this, token, localFlags);
        }

        void IValueTaskSource.GetResult(short token)
        {
            _ = _core.GetResult(token);
        }

        private static void QueueContinuation(object? state)
        {
            DelayWaiter waiter = (DelayWaiter)state!;
            waiter._node.PostTimer(_invokeContinuation, waiter);
        }

        private static void InvokeContinuation(object? state)
        {
            DelayWaiter waiter = (DelayWaiter)state!;
            Action<object?> continuation = waiter._continuation!;
            object? continuationState = waiter._continuationState;

            waiter._continuation = null;
            waiter._continuationState = null;

            continuation(continuationState);
        }
    }

    internal sealed class TimerWaiter : IValueTaskSource<bool>, ITimerTarget
    {
        private ManualResetValueTaskSourceCore<bool> _core;
        private readonly NumaNode _node;
        private int _pending;
        private int _cancelRequested;
        private readonly NumaNode.TimerEntry _entry;
        private Action<object?>? _continuation;
        private object? _continuationState;

        private static readonly Action<object?> _queueContinuation = QueueContinuation;
        private static readonly SendOrPostCallback _invokeContinuation = InvokeContinuation;

        internal TimerWaiter(NumaNode node)
        {
            _node = node;
            _core = new ManualResetValueTaskSourceCore<bool>();
            _pending = 0;
            _cancelRequested = 0;
            _entry = new NumaNode.TimerEntry(this);
            _continuation = null;
            _continuationState = null;
        }

        internal bool TryBeginSchedule()
        {
            return Interlocked.CompareExchange(ref _pending, 1, 0) == 0;
        }

        internal void CancelPending()
        {
            int state = Volatile.Read(ref _pending);
            if (state == 0)
                return;

            if (state == 2)
            {
                Volatile.Write(ref _cancelRequested, 1);
                return;
            }

            if (Interlocked.CompareExchange(ref _pending, 2, 1) != 1)
            {
                if (Volatile.Read(ref _pending) == 2)
                    Volatile.Write(ref _cancelRequested, 1);

                return;
            }

            _node.TryCancelTimer(_entry);

            _core.SetResult(false);
            Interlocked.Exchange(ref _pending, 0);
        }

        internal ValueTask<bool> Schedule(long dueTicks)
        {
            _core.Reset();
            Volatile.Write(ref _cancelRequested, 0);
            _node.EnqueueTimer(_entry, dueTicks);
            return new ValueTask<bool>(this, _core.Version);
        }

        internal ValueTask<bool> ScheduleImmediate()
        {
            _core.Reset();
            Volatile.Write(ref _cancelRequested, 0);

            if (Interlocked.CompareExchange(ref _pending, 2, 1) != 1)
                return new ValueTask<bool>(false);

            _node.PostTimer(CompleteTrue, this);
            return new ValueTask<bool>(this, _core.Version);
        }

        bool ITimerTarget.TryCreateTask(out NumaTask task)
        {
            if (Interlocked.CompareExchange(ref _pending, 2, 1) != 1)
            {
                task = default;
                return false;
            }

            task = new NumaTask(CompleteTrue, this);
            return true;
        }

        private static void CompleteTrue(object? state)
        {
            TimerWaiter waiter = (TimerWaiter)state!;
            Interlocked.Exchange(ref waiter._pending, 0);
            bool cancelled = Interlocked.Exchange(ref waiter._cancelRequested, 0) != 0;
            waiter._core.SetResult(!cancelled);
        }

        private static void CompleteFalse(object? state)
        {
            TimerWaiter waiter = (TimerWaiter)state!;
            Interlocked.Exchange(ref waiter._pending, 0);
            Interlocked.Exchange(ref waiter._cancelRequested, 0);
            waiter._core.SetResult(false);
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token)
        {
            return _core.GetStatus(token);
        }

        void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            ValueTaskSourceOnCompletedFlags localFlags = flags & ~ValueTaskSourceOnCompletedFlags.FlowExecutionContext;
            if ((localFlags & ValueTaskSourceOnCompletedFlags.UseSchedulingContext) != 0)
            {
                _core.OnCompleted(continuation, state, token, localFlags);
                return;
            }

            _continuation = continuation;
            _continuationState = state;
            _core.OnCompleted(_queueContinuation, this, token, localFlags);
        }

        bool IValueTaskSource<bool>.GetResult(short token)
        {
            return _core.GetResult(token);
        }

        private static void QueueContinuation(object? state)
        {
            TimerWaiter waiter = (TimerWaiter)state!;
            waiter._node.PostTimer(_invokeContinuation, waiter);
        }

        private static void InvokeContinuation(object? state)
        {
            TimerWaiter waiter = (TimerWaiter)state!;
            Action<object?> continuation = waiter._continuation!;
            object? continuationState = waiter._continuationState;

            waiter._continuation = null;
            waiter._continuationState = null;

            continuation(continuationState);
        }
    }

    public sealed class Timer : IDisposable
    {
        private readonly object _sync;
        private readonly NumaNode _node;
        private readonly TimerWaiter _waiter;
        private long _dueTicks;
        private int _disposed;

        internal Timer(NumaNode node)
        {
            _sync = new object();
            _node = node;
            _waiter = new TimerWaiter(node);
            _dueTicks = 0;
            _disposed = 0;
        }

        /// <summary>
        /// Awaits the next interval tick without flowing ExecutionContext into scheduler threads.
        /// Continuations resume via the current SynchronizationContext when awaited.
        /// </summary>
        /// <param name="interval">Interval between ticks.</param>
        /// <returns>true when the interval tick fires; false when the timer is disposed or canceled.</returns>
        public ValueTask<bool> Interval(TimeSpan interval)
        {
            if (interval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(interval));

            lock (_sync)
            {
                if (_disposed != 0)
                    return new ValueTask<bool>(false);

                if (!_waiter.TryBeginSchedule())
                    throw new InvalidOperationException("Timer has a pending interval.");

                try
                {
                    long periodTicks = NumaNode.ToStopwatchTicks(interval);
                    if (periodTicks <= 0)
                        periodTicks = 1;

                    long now = Stopwatch.GetTimestamp();
                    long due = _dueTicks;
                    if (due == 0)
                        due = now;

                    due += periodTicks;

                    if (due < now)
                    {
                        long overdue = now - due;
                        long skipped = (overdue / periodTicks) + 1;
                        long nextDue = due + (skipped * periodTicks);
                        _dueTicks = nextDue - periodTicks;
                        return _waiter.ScheduleImmediate();
                    }

                    _dueTicks = due;
                    return _waiter.Schedule(due);
                }
                catch
                {
                    _waiter.CancelPending();
                    throw;
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed != 0)
                    return;

                _disposed = 1;
                _waiter.CancelPending();
            }
        }
    }
}
