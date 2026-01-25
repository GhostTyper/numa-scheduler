using System;
using System.Threading;

namespace NumaScheduler
{
    public sealed class TimingCpu : WorkerCpu
    {
        internal TimingCpu(NumaNode node, NativeCalls native, CpuIdSet cpuSet, CpuMemoryPoolConfig poolConfig)
            : base(node, native, cpuSet, poolConfig)
        {
        }

        protected override void ThreadMain()
        {
            _current = this;

            Exception? startException = null;
            try
            {
                _native.BindThreadToCpus(_cpuSet);

                SynchronizationContext.SetSynchronizationContext(SyncContext);
                InitializeMemoryPools();
            }
            catch (Exception ex)
            {
                startException = ex;
            }

            SignalStarted(startException);
            if (startException is not null)
                return;

            AsyncFlowControl flowControl = ExecutionContext.SuppressFlow();
            try
            {
                while (_running)
                {
                    _runControl.WaitOne(1);

                    if (!_running)
                        break;

                    _node.DrainTimers();

                    while (_running)
                    {
                        if (_node.TaskQueue.TryGetTimingCpuTask(out NumaTask task))
                        {
                            _isLongRunning = false;
                            try
                            {
                                ExecuteTask(task);
                            }
                            catch { }

                            _node.DrainTimers();
                            continue;
                        }

                        _node.DrainTimers();

                        if (_node.TaskQueue.TrySleep(QueueIndex))
                            break;

                        continue;
                    }
                }
            }
            finally
            {
                flowControl.Undo();
            }
        }
    }
}
