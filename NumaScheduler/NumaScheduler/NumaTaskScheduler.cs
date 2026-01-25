using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace NumaScheduler
{
    /// <summary>
    /// Schedules tasks onto NUMA worker CPUs. ExecutionContext is not stripped for externally created tasks.
    /// To prevent flow, tasks must be created under ExecutionContext.SuppressFlow() (for example from scheduler callbacks).
    /// Blocking waits (Wait/Result/GetAwaiter().GetResult()) on scheduler threads are not supported and may deadlock.
    /// Multiple schedulers are not supported; only a single Scheduler instance per process is allowed.
    /// The NumaSynchronizationContext must only be active on scheduler threads; do not set it on other threads.
    /// Misuse can cause inline execution on unbound threads and break affinity/no-flow expectations.
    /// </summary>
    public sealed class NumaTaskScheduler : TaskScheduler
    {
        internal NumaTaskScheduler()
        {
        }

        protected override void QueueTask(Task task)
        {
            if (SynchronizationContext.Current is NumaSynchronizationContext numaContext)
            {
                WorkerCpu cpu = numaContext.Cpu;
                cpu.Node.Post(task, this);
                return;
            }

            Scheduler.Post(task, this);
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
        {
            if (SynchronizationContext.Current is not NumaSynchronizationContext)
                return false;

            if (taskWasPreviouslyQueued)
                return false;

            return ExecuteTask(task);
        }

        protected override IEnumerable<Task>? GetScheduledTasks()
        {
            return null;
        }

        internal bool ExecuteTask(Task task)
        {
            return TryExecuteTask(task);
        }
    }
}
