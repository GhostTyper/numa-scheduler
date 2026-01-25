using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace NumaScheduler
{
    public class NumaNode
    {
        private readonly WorkerCpu[] _queueCpus;
        private TimingCpu? _timingCpu;
        private readonly NumaTaskQueue _taskQueue;

        private readonly object _timerSync;
        private readonly List<TimerEntry> _timerHeap;
        private readonly List<TimerEntry> _timerFires;
        private readonly List<NumaTask> _timerTasks;
        private int _pendingTimers;

        public IEnumerable<Cpu> Cpus
        {
            get
            {
                WorkerCpu[] queueCpus = _queueCpus;
                for (int index = 0; index < queueCpus.Length; index++)
                    yield return queueCpus[index];
            }
        }
        public IReadOnlyList<WorkerCpu> QueueCpus => _queueCpus;
        internal NumaTaskQueue TaskQueue => _taskQueue;

        internal TimingCpu? TimingCpu
        {
            get => _timingCpu;
            set => _timingCpu = value;
        }

        private readonly ConcurrentQueue<Queue<byte[]>> _full64KQueues = new ConcurrentQueue<Queue<byte[]>>();
        private readonly ConcurrentQueue<Queue<byte[]>> _full20MQueues = new ConcurrentQueue<Queue<byte[]>>();
        private readonly ConcurrentQueue<Queue<byte[]>> _empty64KQueues = new ConcurrentQueue<Queue<byte[]>>();
        private readonly ConcurrentQueue<Queue<byte[]>> _empty20MQueues = new ConcurrentQueue<Queue<byte[]>>();
        private int _full64KQueueCount;
        private int _full20MQueueCount;
        private const int Full64KQueueLimit = 16 * 32;
        private const int Full20MQueueLimit = 16;


        public NumaNode(WorkerCpu[] queueCpus)
        {
            _queueCpus = queueCpus;
            _timingCpu = null;
            _taskQueue = new NumaTaskQueue(queueCpus.Length);
            _timerSync = new object();
            _timerHeap = new List<TimerEntry>(64);
            _timerFires = new List<TimerEntry>(64);
            _timerTasks = new List<NumaTask>(64);
            _pendingTimers = 0;
            _full64KQueueCount = 0;
            _full20MQueueCount = 0;
        }

        internal int PendingShortTasks => _taskQueue.PendingShortCount;
        internal int PendingLongTasks => _taskQueue.PendingLongCount;

        /// <summary>
        /// Posts a short task to this node without capturing or flowing ExecutionContext (AsyncLocal/Culture/etc.).
        /// The callback executes on scheduler threads with no restored ambient context.
        /// Exceptions thrown by the callback are caught and silently ignored.
        /// </summary>
        /// <param name="callback">Callback to execute on a scheduler thread.</param>
        /// <param name="state">Optional state passed to the callback.</param>
        public void Post(SendOrPostCallback callback, object? state)
        {
            PostInternal(callback, state);
        }

        internal void PostTimer(SendOrPostCallback callback, object? state)
        {
            PostInternal(callback, state);
        }

        internal void Post(Task task, NumaTaskScheduler scheduler)
        {
            NumaTask queued = new NumaTask(task, scheduler);

            if (TryGetLocalQueueIndex(out int queueIndex))
                _taskQueue.PushShortWork(queueIndex, queued);
            else
                _taskQueue.PushShortWork(queued);
        }

        /// <summary>
        /// Posts a long task to this node without capturing or flowing ExecutionContext (AsyncLocal/Culture/etc.).
        /// The callback executes on scheduler threads with no restored ambient context.
        /// Exceptions thrown by the callback are caught and silently ignored.
        /// </summary>
        /// <param name="callback">Callback to execute on a scheduler thread.</param>
        /// <param name="state">Optional state passed to the callback.</param>
        public void PostLong(SendOrPostCallback callback, object? state)
        {
            NumaTask task = new NumaTask(callback, state);
            _taskQueue.PushLongWork(task);
        }

        internal void PostLong(Task task, NumaTaskScheduler scheduler)
        {
            NumaTask queued = new NumaTask(task, scheduler);
            _taskQueue.PushLongWork(queued);
        }

        /// <summary>
        /// Switches execution to the long-task queue without capturing or flowing ExecutionContext (AsyncLocal/Culture/etc.).
        /// The continuation runs as a long task on scheduler threads with no restored ambient context.
        /// The next await resumes via the current SynchronizationContext (short-task queue).
        /// </summary>
        /// <returns>An awaitable that transitions execution to the long-task queue.</returns>
        public LongTaskAwaitable ToLongTask()
        {
            return new LongTaskAwaitable(this);
        }

        /// <summary>
        /// Returns a node-local timer that does not flow ExecutionContext into scheduler threads.
        /// Continuations resume via the current SynchronizationContext when awaited.
        /// </summary>
        /// <returns>A timer bound to this NUMA node.</returns>
        public Timer GetTimer()
        {
            return new Timer(this);
        }

        /// <summary>
        /// Creates a delay without capturing ExecutionContext and resumes via the current SynchronizationContext.
        /// </summary>
        /// <param name="delay">Delay duration. Zero or negative delays complete synchronously.</param>
        /// <returns>A ValueTask that completes when the delay elapses.</returns>
        public ValueTask Delay(TimeSpan delay)
        {
            if (delay <= TimeSpan.Zero)
                return default;

            long delayTicks = ToStopwatchTicks(delay);
            if (delayTicks <= 0)
                return default;

            long now = Stopwatch.GetTimestamp();
            long dueTicks = now + delayTicks;
            if (dueTicks < 0)
                dueTicks = long.MaxValue;

            DelayWaiter waiter = new DelayWaiter(this);
            return waiter.Schedule(dueTicks);
        }

        internal void EnqueueTimer(TimerEntry entry, long dueTicks)
        {
            entry.Reset(dueTicks);

            lock (_timerSync)
            {
                List<TimerEntry> heap = _timerHeap;
                int index = heap.Count;
                heap.Add(entry);
                HeapifyUp(heap, entry, index);

                Interlocked.Increment(ref _pendingTimers);
            }
        }

        internal void DrainTimers()
        {
            if (Volatile.Read(ref _pendingTimers) == 0)
            {
                lock (_timerSync)
                {
                    if (_pendingTimers == 0)
                    {
                        if (_timerHeap.Count != 0)
                        {
                            for (int index = 0; index < _timerHeap.Count; index++)
                                _timerHeap[index].HeapIndex = -1;

                            _timerHeap.Clear();
                        }

                        return;
                    }
                }
            }

            long now = Stopwatch.GetTimestamp();
            List<TimerEntry> fired = _timerFires;
            fired.Clear();

            lock (_timerSync)
            {
                List<TimerEntry> heap = _timerHeap;
                int count = heap.Count;

                while (count != 0)
                {
                    TimerEntry root = heap[0];
                    if (root.DueTicks > now)
                        break;

                    int lastIndex = count - 1;
                    TimerEntry last = heap[lastIndex];
                    heap.RemoveAt(lastIndex);
                    root.HeapIndex = -1;

                    if (lastIndex != 0)
                        HeapifyDown(heap, last, 0);

                    fired.Add(root);
                    count = heap.Count;
                }
            }

            if (fired.Count == 0)
                return;

            List<NumaTask> tasks = _timerTasks;
            tasks.Clear();

            for (int index = 0; index < fired.Count; index++)
            {
                TimerEntry entry = fired[index];
                if (!entry.TryDequeue())
                    continue;

                Interlocked.Decrement(ref _pendingTimers);

                if (entry.Target.TryCreateTask(out NumaTask task))
                    tasks.Add(task);
            }

            fired.Clear();

            if (tasks.Count == 0)
                return;

            _taskQueue.PushShortWorkBatch(tasks, tasks.Count);
            tasks.Clear();
        }

        internal bool TryCancelTimer(TimerEntry entry)
        {
            if (!entry.TryCancel())
                return false;

            lock (_timerSync)
            {
                List<TimerEntry> heap = _timerHeap;
                int index = entry.HeapIndex;

                if ((uint)index >= (uint)heap.Count || !ReferenceEquals(heap[index], entry))
                {
                    index = -1;

                    for (int scan = 0; scan < heap.Count; scan++)
                        if (ReferenceEquals(heap[scan], entry))
                        {
                            index = scan;
                            break;
                        }

                    if (index < 0)
                        entry.HeapIndex = -1;
                }

                if (index >= 0)
                {
                    TimerEntry removed = heap[index];
                    removed.HeapIndex = -1;

                    int lastIndex = heap.Count - 1;
                    if (index == lastIndex)
                        heap.RemoveAt(lastIndex);
                    else
                    {
                        TimerEntry last = heap[lastIndex];
                        heap.RemoveAt(lastIndex);

                        if (index > 0)
                        {
                            int parent = (index - 1) / 2;
                            if (last.DueTicks < heap[parent].DueTicks)
                                HeapifyUp(heap, last, index);
                            else
                                HeapifyDown(heap, last, index);
                        }
                        else
                            HeapifyDown(heap, last, index);
                    }
                }
            }

            Interlocked.Decrement(ref _pendingTimers);
            return true;
        }

        private static void HeapifyUp(List<TimerEntry> heap, TimerEntry entry, int index)
        {
            long dueTicks = entry.DueTicks;

            while (index > 0)
            {
                int parent = (index - 1) / 2;
                TimerEntry parentEntry = heap[parent];

                if (parentEntry.DueTicks <= dueTicks)
                    break;

                heap[index] = parentEntry;
                parentEntry.HeapIndex = index;
                index = parent;
            }

            heap[index] = entry;
            entry.HeapIndex = index;
        }

        private static void HeapifyDown(List<TimerEntry> heap, TimerEntry entry, int index)
        {
            int count = heap.Count;
            long dueTicks = entry.DueTicks;

            while (true)
            {
                int left = (index * 2) + 1;
                if (left >= count)
                    break;

                int right = left + 1;
                int smallest = right < count && heap[right].DueTicks < heap[left].DueTicks ? right : left;

                if (heap[smallest].DueTicks >= dueTicks)
                    break;

                TimerEntry child = heap[smallest];
                heap[index] = child;
                child.HeapIndex = index;
                index = smallest;
            }

            heap[index] = entry;
            entry.HeapIndex = index;
        }

        private void PostInternal(SendOrPostCallback callback, object? state)
        {
            NumaTask task = new NumaTask(callback, state);

            if (TryGetLocalQueueIndex(out int queueIndex))
                _taskQueue.PushShortWork(queueIndex, task);
            else
                _taskQueue.PushShortWork(task);
        }

        internal bool TryTakeFull64KQueue([NotNullWhen(true)] out Queue<byte[]>? queue)
        {
            if (_full64KQueues.TryDequeue(out queue))
            {
                Interlocked.Decrement(ref _full64KQueueCount);
                return true;
            }

            return false;
        }

        internal bool TryTakeFull20MQueue([NotNullWhen(true)] out Queue<byte[]>? queue)
        {
            if (_full20MQueues.TryDequeue(out queue))
            {
                Interlocked.Decrement(ref _full20MQueueCount);
                return true;
            }

            return false;
        }

        internal bool ReturnFull64KQueue(Queue<byte[]> queue)
        {
            while (true)
            {
                int current = Volatile.Read(ref _full64KQueueCount);
                if (current >= Full64KQueueLimit)
                    return false;

                int next = current + 1;
                if (Interlocked.CompareExchange(ref _full64KQueueCount, next, current) == current)
                    break;
            }

            _full64KQueues.Enqueue(queue);
            return true;
        }

        internal bool ReturnFull20MQueue(Queue<byte[]> queue)
        {
            while (true)
            {
                int current = Volatile.Read(ref _full20MQueueCount);
                if (current >= Full20MQueueLimit)
                    return false;

                int next = current + 1;
                if (Interlocked.CompareExchange(ref _full20MQueueCount, next, current) == current)
                    break;
            }

            _full20MQueues.Enqueue(queue);
            return true;
        }

        private bool TryGetLocalQueueIndex(out int queueIndex)
        {
            if (Cpu.TryGetCurrent(out Cpu? current) && current is WorkerCpu worker && ReferenceEquals(worker.Node, this))
            {
                queueIndex = worker.QueueIndex;
                return true;
            }

            if (SynchronizationContext.Current is NumaSynchronizationContext context)
            {
                WorkerCpu cpu = context.Cpu;
                if (ReferenceEquals(cpu.Node, this))
                {
                    queueIndex = cpu.QueueIndex;
                    return true;
                }
            }

            queueIndex = 0;
            return false;
        }

        internal bool TryTakeEmpty64KQueue([NotNullWhen(true)] out Queue<byte[]>? queue)
        {
            return _empty64KQueues.TryDequeue(out queue);
        }

        internal bool TryTakeEmpty20MQueue([NotNullWhen(true)] out Queue<byte[]>? queue)
        {
            return _empty20MQueues.TryDequeue(out queue);
        }

        internal void ReturnEmpty64KQueue(Queue<byte[]> queue)
        {
            Debug.Assert(queue is not null, "queue can't be null.");
            Debug.Assert(queue.Count == 0, "queue must be empty.");

            _empty64KQueues.Enqueue(queue);
        }

        internal void ReturnEmpty20MQueue(Queue<byte[]> queue)
        {
            Debug.Assert(queue is not null, "queue can't be null.");
            Debug.Assert(queue.Count == 0, "queue must be empty.");

            _empty20MQueues.Enqueue(queue);
        }

        internal static long ToStopwatchTicks(TimeSpan span)
        {
            if (span <= TimeSpan.Zero)
                return 0;

            double ticks = span.Ticks * (double)Stopwatch.Frequency / TimeSpan.TicksPerSecond;
            if (ticks <= 0)
                return 0;

            if (ticks >= long.MaxValue)
                return long.MaxValue;

            return (long)ticks;
        }

        internal sealed class TimerEntry
        {
            public readonly ITimerTarget Target;
            public long DueTicks;
            private int _state;
            public int HeapIndex;

            public TimerEntry(ITimerTarget target)
            {
                Target = target;
                DueTicks = 0;
                _state = 0;
                HeapIndex = -1;
            }

            public void Reset(long dueTicks)
            {
                DueTicks = dueTicks;
                Volatile.Write(ref _state, 0);
                HeapIndex = -1;
            }

            public bool TryCancel()
            {
                return Interlocked.CompareExchange(ref _state, 1, 0) == 0;
            }

            public bool TryDequeue()
            {
                return Interlocked.CompareExchange(ref _state, 2, 0) == 0;
            }
        }
    }
}
