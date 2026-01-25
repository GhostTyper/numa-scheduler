using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;

namespace NumaScheduler
{
    class NumaTaskQueue
    {
        private readonly ConcurrentQueue<NumaTask> _longTasks;

        private readonly Queue<NumaTask>[] _shortQueues;
        private readonly object[] _shortSyncs;

        private readonly CpuNumaTaskQueue?[] _cpus;
        private readonly List<CpuNumaTaskQueue> _cpusReady;
        private readonly object _cpusSync;

        private int _shortCount;
        private int _longCount;
        private uint _timingRR;

        public NumaTaskQueue(int cpuCount)
        {
            _longTasks = new ConcurrentQueue<NumaTask>();
            _shortQueues = new Queue<NumaTask>[cpuCount];
            _shortSyncs = new object[cpuCount];

            _cpus = new CpuNumaTaskQueue?[cpuCount];
            _cpusReady = new List<CpuNumaTaskQueue>(cpuCount);
            _cpusSync = new object();

            for (int position = 0; position < cpuCount; position++)
            {
                _shortQueues[position] = new Queue<NumaTask>(64);
                _shortSyncs[position] = new object();
            }

            _shortCount = 0;
            _longCount = 0;
        }

        public void BindCpu(int id, Cpu cpu)
        {
            if ((uint)id >= (uint)_cpus.Length)
                throw new ArgumentOutOfRangeException(nameof(id));

            lock (_cpusSync)
                if (_cpus[id] is null)
                {
                    CpuNumaTaskQueue entry = new CpuNumaTaskQueue(id, cpu);
                    _cpus[id] = entry;
                    _cpusReady.Add(entry);
                }
                else
                    throw new InvalidOperationException("CPU already bound.");
        }

        internal int PendingShortCount
        {
            get => Volatile.Read(ref _shortCount);
        }

        internal int PendingLongCount
        {
            get => Volatile.Read(ref _longCount);
        }

        /// <summary>
        /// Gets a Task for the timing cpu: Only short running tasks are allowed and if the cpu calls this it
        /// did wake up on it's own, so we remove it from the running cpus list.
        /// </summary>
        /// <param name="task">The task, if available.</param>
        /// <returns>true, if a new task is available.</returns>
        public bool TryGetTimingCpuTask([NotNullWhen(true)] out NumaTask task)
        {
            for (int position = 0; position < _shortQueues.Length; position++)
                lock (_shortSyncs[position])
                    if (_shortQueues[position].TryDequeue(out task))
                    {
                        Interlocked.Decrement(ref _shortCount);

                        CpuNumaTaskQueue timingCpu = _cpus[0]!;

                        if (!timingCpu.IsRunning)
                            lock (_cpusSync)
                                if (!timingCpu.IsRunning)
                                {
                                    timingCpu.MarkRunning();
                                    _cpusReady.Remove(timingCpu);
                                }

                        return true;
                    }

            task = default;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGetWorkTask(int id, [NotNullWhen(true)] out NumaTask task, ref bool longRunning)
        {
            if (id * 25 < Volatile.Read(ref _shortCount))
            {
                for (int position = id; position < _shortQueues.Length; position++)
                {
                    if (_shortQueues[position].Count == 0)
                        continue;

                    lock (_shortSyncs[position])
                        if (_shortQueues[position].TryDequeue(out task))
                        {
                            Interlocked.Decrement(ref _shortCount);
                            longRunning = false;
                            return true;
                        }
                }

                for (int position = 0; position < id; position++)
                {
                    if (_shortQueues[position].Count == 0)
                        continue;

                    lock (_shortSyncs[position])
                        if (_shortQueues[position].TryDequeue(out task))
                        {
                            Interlocked.Decrement(ref _shortCount);
                            longRunning = false;
                            return true;
                        }
                }
            }

            if (_longTasks.TryDequeue(out task))
            {
                Interlocked.Decrement(ref _longCount);
                longRunning = true;
                return true;
            }

            for (int position = id; position < _shortQueues.Length; position++)
            {
                if (_shortQueues[position].Count == 0)
                    continue;

                lock (_shortSyncs[position])
                    if (_shortQueues[position].TryDequeue(out task))
                    {
                        Interlocked.Decrement(ref _shortCount);
                        longRunning = false;
                        return true;
                    }
            }

            for (int position = 0; position < id; position++)
            {
                if (_shortQueues[position].Count == 0)
                    continue;

                lock (_shortSyncs[position])
                    if (_shortQueues[position].TryDequeue(out task))
                    {
                        Interlocked.Decrement(ref _shortCount);
                        longRunning = false;
                        return true;
                    }
            }

            task = default;
            return false;
        }

        public bool TrySleep(int id)
        {
            CpuNumaTaskQueue cpu = _cpus[id]!;

            if (cpu.IsRunning)
                lock (_cpusSync)
                    if (cpu.IsRunning)
                    {
                        Interlocked.Exchange(ref cpu._isRunning, 0);
                        _cpusReady.Add(cpu);
                    }

            bool hasShort = Volatile.Read(ref _shortCount) > 0;
            bool hasLong = id != 0 && Volatile.Read(ref _longCount) > 0;

            if (hasShort || hasLong)
            {
                lock (_cpusSync)
                    if (!cpu.IsRunning)
                    {
                        int index = _cpusReady.IndexOf(cpu);
                        if (index >= 0)
                            _cpusReady.RemoveAt(index);

                        cpu.MarkRunning();
                    }

                return false;
            }

            return true;
        }

        public void PushShortWork(NumaTask task)
        {
            int id = (int)(Interlocked.Increment(ref _timingRR) % (uint)_shortQueues.Length);

            lock (_shortSyncs[id])
                _shortQueues[id].Enqueue(task);

            Interlocked.Increment(ref _shortCount);

            CpuNumaTaskQueue? activate = null;

            CpuNumaTaskQueue localCpu = _cpus[id]!;

            if (!localCpu.IsRunning)
                lock (_cpusSync)
                    if (!localCpu.IsRunning)
                    {
                        localCpu.MarkRunning();
                        _cpusReady.Remove(localCpu);
                        activate = localCpu;
                    }

            if (activate is null)
                lock (_cpusSync)
                    if (_cpusReady.Count > 0)
                    {
                        int readyIndex = _cpusReady.Count - 1;
                        CpuNumaTaskQueue cpu = _cpusReady[readyIndex];
                        _cpusReady.RemoveAt(readyIndex);
                        cpu.MarkRunning();
                        activate = cpu;
                    }

            if (activate is not null)
                activate.Cpu.Activate();
        }

        public void PushShortWorkBatch(List<NumaTask> tasks, int count)
        {
            if (count == 0)
                return;

            int queueCount = _shortQueues.Length;
            int taskIndex = 0;

            while (taskIndex < count)
            {
                int remaining = count - taskIndex;
                int batch = remaining > 5 ? 5 : remaining;
                int queueIndex;

                if (queueCount == 1)
                    queueIndex = 0;
                else
                {
                    int index0 = Random.Shared.Next(queueCount);
                    int index1 = Random.Shared.Next(queueCount - 1);

                    if (index1 >= index0)
                        index1++;

                    int count0 = _shortQueues[index0].Count;
                    int count1 = _shortQueues[index1].Count;
                    queueIndex = count0 <= count1 ? index0 : index1;
                }

                lock (_shortSyncs[queueIndex])
                {
                    Queue<NumaTask> queue = _shortQueues[queueIndex];
                    for (int index = 0; index < batch; index++)
                        queue.Enqueue(tasks[taskIndex + index]);
                }

                Interlocked.Add(ref _shortCount, batch);

                CpuNumaTaskQueue? activate = null;
                CpuNumaTaskQueue localCpu = _cpus[queueIndex]!;

                if (!localCpu.IsRunning)
                    lock (_cpusSync)
                        if (!localCpu.IsRunning)
                        {
                            localCpu.MarkRunning();
                            _cpusReady.Remove(localCpu);
                            activate = localCpu;
                        }

                if (activate is null)
                    lock (_cpusSync)
                        if (_cpusReady.Count > 0)
                        {
                            int readyIndex = _cpusReady.Count - 1;
                            CpuNumaTaskQueue cpu = _cpusReady[readyIndex];
                            _cpusReady.RemoveAt(readyIndex);
                            cpu.MarkRunning();
                            activate = cpu;
                        }

                if (activate is not null)
                    activate.Cpu.Activate();

                taskIndex += batch;
            }
        }

        public void PushShortWork(int id, NumaTask task)
        {
            lock (_shortSyncs[id])
                _shortQueues[id].Enqueue(task);

            Interlocked.Increment(ref _shortCount);

            CpuNumaTaskQueue? activate = null;

            CpuNumaTaskQueue localCpu = _cpus[id]!;

            if (!localCpu.IsRunning)
                lock (_cpusSync)
                    if (!localCpu.IsRunning)
                    {
                        localCpu.MarkRunning();
                        _cpusReady.Remove(localCpu);
                        activate = localCpu;
                    }

            if (activate is null)
                lock (_cpusSync)
                    if (_cpusReady.Count > 0)
                    {
                        int index = _cpusReady.Count - 1;
                        CpuNumaTaskQueue cpu = _cpusReady[index];
                        _cpusReady.RemoveAt(index);
                        cpu.MarkRunning();
                        activate = cpu;
                    }

            if (activate is not null)
                activate.Cpu.Activate();
        }

        public void PushLongWork(NumaTask task)
        {
            _longTasks.Enqueue(task);
            Interlocked.Increment(ref _longCount);

            CpuNumaTaskQueue? activate = null;

            lock (_cpusSync)
                for (int index = _cpusReady.Count - 1; index >= 0; index--)
                {
                    CpuNumaTaskQueue cpu = _cpusReady[index];
                    if (cpu.Id == 0)
                        continue;

                    _cpusReady.RemoveAt(index);
                    cpu.MarkRunning();
                    activate = cpu;
                    break;
                }

            if (activate is not null)
                activate.Cpu.Activate();
        }

    }
}
