using System;
using System.Threading;

namespace NumaScheduler
{
    /// <summary>
    /// Scheduler-specific SynchronizationContext. Must only be installed on scheduler threads.
    /// Do not set this context on non-scheduler threads; misuse can cause tasks to run on unbound threads.
    /// </summary>
    public sealed class NumaSynchronizationContext : SynchronizationContext
    {
        private readonly WorkerCpu _cpu;

        internal NumaSynchronizationContext(WorkerCpu cpu)
        {
            _cpu = cpu;
        }

        internal WorkerCpu Cpu => _cpu;

        /// <summary>
        /// Posts work without capturing or flowing ExecutionContext (AsyncLocal/Culture/etc.).
        /// The callback executes on scheduler threads with no restored ambient context.
        /// Exceptions thrown by the callback are caught and silently ignored.
        /// </summary>
        /// <param name="d">Callback to execute on a scheduler thread.</param>
        /// <param name="state">Optional state passed to the callback.</param>
        public override void Post(SendOrPostCallback d, object? state)
        {
            _cpu.Node.TaskQueue.PushShortWork(_cpu.QueueIndex, new NumaTask(d, state));
        }

        /// <summary>
        /// Not supported because the scheduler is non-blocking and does not allow synchronous Send.
        /// </summary>
        /// <param name="d">Callback to execute.</param>
        /// <param name="state">Optional state passed to the callback.</param>
        public override void Send(SendOrPostCallback d, object? state)
        {
            throw new NotImplementedException("SynchronizationContext.Send is not supported by this scheduler because it violates the non-blocking design.");
        }

        public override SynchronizationContext CreateCopy()
        {
            return this;
        }
    }
}
