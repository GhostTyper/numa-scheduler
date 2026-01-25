using System;
using System.Threading;

namespace NumaScheduler
{
    public class WorkerCpu : Cpu
    {
        private readonly NumaSynchronizationContext _syncContext;

        internal WorkerCpu(NumaNode node, NativeCalls native, CpuIdSet cpuSet, CpuMemoryPoolConfig poolConfig)
            : base(node, native, cpuSet, poolConfig)
        {
            _syncContext = new NumaSynchronizationContext(this);
        }

        internal NumaSynchronizationContext SyncContext => _syncContext;

        protected override void ThreadMain()
        {
            _current = this;

            Exception? startException = null;
            try
            {
                _native.BindThreadToCpus(_cpuSet);

                SynchronizationContext.SetSynchronizationContext(_syncContext);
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
                    _runControl.WaitOne();

                    if (!_running)
                        break;

                    while (_running)
                    {
                        if (_node.TaskQueue.TryGetWorkTask(QueueIndex, out NumaTask task, ref _isLongRunning))
                        {
                            try
                            {
                                ExecuteTask(task);
                            }
                            catch { }

                            continue;
                        }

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
