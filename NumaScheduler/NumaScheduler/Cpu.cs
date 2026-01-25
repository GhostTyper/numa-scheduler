using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace NumaScheduler
{
    public abstract class Cpu
    {
        [ThreadStatic]
        protected static Cpu? _current;

        protected readonly NumaNode _node;
        protected readonly NativeCalls _native;

        protected readonly CpuIdSet _cpuSet;
        private int _queueIndex;

        protected bool _isLongRunning;

        private readonly int _smallInitialCount;
        private readonly int _largeInitialCount;
        private readonly int _maxFactor;

        private Queue<byte[]> _memory64K;
        private Queue<byte[]> _return64;

        private Queue<byte[]> _memory20M;
        private Queue<byte[]> _return20;

        protected readonly AutoResetEvent _runControl;
        private readonly ManualResetEventSlim _startGate;
        private Exception? _startException;
        private int _startGateDisposed;
        protected Thread? _thread;

        protected volatile bool _running;
        protected bool _started;

        private const int SmallBlockSize = 64 * 1024;
        private const int LargeBlockSize = 20 * 1024 * 1024;

        protected Cpu(NumaNode node, NativeCalls native, CpuIdSet cpuSet, CpuMemoryPoolConfig poolConfig)
        {
            _node = node;
            _native = native;

            _cpuSet = cpuSet;
            _queueIndex = 0;
            _isLongRunning = false;

            _smallInitialCount = poolConfig.SmallInitialCount;
            _largeInitialCount = poolConfig.LargeInitialCount;
            _maxFactor = poolConfig.MaxFactor;

            _memory64K = new Queue<byte[]>(_smallInitialCount * _maxFactor);
            _return64 = new Queue<byte[]>(_smallInitialCount);

            _memory20M = new Queue<byte[]>(_largeInitialCount * _maxFactor);
            _return20 = new Queue<byte[]>(_largeInitialCount);

            _runControl = new AutoResetEvent(false);
            _startGate = new ManualResetEventSlim(false);
            _startException = null;
            _startGateDisposed = 0;

            _running = true;
            _started = false;

            _thread = null;
        }

        public static Cpu Current => _current ?? throw new InvalidOperationException("Current thread is not running on a scheduler CPU.");

        internal static bool TryGetCurrent([NotNullWhen(true)] out Cpu? cpu)
        {
            cpu = _current;
            return cpu is not null;
        }

        public NumaNode Node => _node;

        public CpuIdSet CpuSet => _cpuSet;
        internal int QueueIndex
        {
            get => _queueIndex;
            set => _queueIndex = value;
        }

        public bool IsLongRunning => Volatile.Read(ref _isLongRunning);

        public byte[] RentMemory64K()
        {
            if (_memory64K.TryDequeue(out byte[]? localBuffer))
                return localBuffer;

            if (_node.TryTakeFull64KQueue(out Queue<byte[]>? queue64) && queue64.TryDequeue(out byte[]? pulled))
            {
                Queue<byte[]> oldQueue = _memory64K;
                _memory64K = queue64;
                _node.ReturnEmpty64KQueue(oldQueue);
                return pulled;
            }

            return new byte[SmallBlockSize];
        }

        public void ReturnMemory64K(byte[] buffer)
        {
            Debug.Assert(buffer is not null && buffer.Length == SmallBlockSize, "64K buffer contract violated.");

            if (_memory64K.Count < _smallInitialCount * _maxFactor)
            {
                _memory64K.Enqueue(buffer);
                return;
            }

            _return64.Enqueue(buffer);
            if (_return64.Count >= _smallInitialCount)
            {
                if (_node.ReturnFull64KQueue(_return64))
                {
                    if (!_node.TryTakeEmpty64KQueue(out Queue<byte[]>? empty))
                        empty = new Queue<byte[]>(_smallInitialCount);

                    _return64 = empty;
                }
                else
                    _return64.Clear();
            }
        }

        public byte[] RentMemory20M()
        {
            if (_memory20M.TryDequeue(out byte[]? localBuffer))
                return localBuffer;

            if (_node.TryTakeFull20MQueue(out Queue<byte[]>? queue20) && queue20.TryDequeue(out byte[]? pulled))
            {
                Queue<byte[]> oldQueue = _memory20M;
                _memory20M = queue20;
                _node.ReturnEmpty20MQueue(oldQueue);
                return pulled;
            }

            return new byte[LargeBlockSize];
        }

        public void ReturnMemory20M(byte[] buffer)
        {
            Debug.Assert(buffer is not null && buffer.Length == LargeBlockSize, "20M buffer contract violated.");

            if (_memory20M.Count < _largeInitialCount * _maxFactor)
            {
                _memory20M.Enqueue(buffer);
                return;
            }

            _return20.Enqueue(buffer);
            if (_return20.Count >= _largeInitialCount)
            {
                if (_node.ReturnFull20MQueue(_return20))
                {
                    if (!_node.TryTakeEmpty20MQueue(out Queue<byte[]>? empty))
                        empty = new Queue<byte[]>(_largeInitialCount);

                    _return20 = empty;
                }
                else
                    _return20.Clear();
            }
        }

        protected void InitializeMemoryPools()
        {
            for (int index = 0; index < _smallInitialCount; index++)
                _memory64K.Enqueue(new byte[SmallBlockSize]);

            for (int index = 0; index < _largeInitialCount; index++)
                _memory20M.Enqueue(new byte[LargeBlockSize]);
        }

        protected virtual void ThreadMain()
        {
            throw new InvalidOperationException("CPU thread main not implemented.");
        }


        internal void InitializeThread()
        {
            Debug.Assert(_thread is null, "Thread already initialized.");

            _thread = new Thread(ThreadMain);
            _thread.IsBackground = true;
        }

        internal void SignalStarted(Exception? exception)
        {
            if (exception is not null)
                _startException = exception;

            _startGate.Set();
        }

        internal void WaitForStart()
        {
            _startGate.Wait();
            DisposeStartGate();

            if (_startException is not null)
                throw new InvalidOperationException("CPU initialization failed.", _startException);
        }

        internal void CleanupInitializationFailure()
        {
            _running = false;
            _runControl.Set();

            if (_started)
            {
                if (_thread is null)
                    Debug.Fail("CPU thread not initialized.");
                else if ((_thread.ThreadState & System.Threading.ThreadState.Unstarted) == 0)
                    _thread.Join();
            }

            DisposeStartGate();
        }

        private protected void DisposeStartGate()
        {
            if (Interlocked.Exchange(ref _startGateDisposed, 1) == 0)
                _startGate.Dispose();
        }

        private protected static void ExecuteTask(NumaTask task)
        {
            if (task.ScheduledTask is Task scheduledTask)
            {
                if (task.TaskScheduler is NumaTaskScheduler scheduler)
                    scheduler.ExecuteTask(scheduledTask);

                return;
            }

            if (task.Callback is SendOrPostCallback callback)
                callback(task.State);
        }

        internal void Run()
        {
            Debug.Assert(_thread is not null, "CPU thread not initialized.");

            _started = true;

            _thread!.Start();
        }

        internal void Activate()
        {
            _runControl.Set();
        }
    }
}
