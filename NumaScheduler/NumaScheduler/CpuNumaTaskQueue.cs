using System.Threading;

namespace NumaScheduler
{
    class CpuNumaTaskQueue
    {
        public readonly int Id;
        public readonly Cpu Cpu;
        internal int _isRunning;

        public CpuNumaTaskQueue(int id, Cpu cpu)
        {
            Id = id;
            Cpu = cpu;
            _isRunning = 0;
        }

        public bool IsRunning => Volatile.Read(ref _isRunning) != 0;

        public void MarkRunning()
        {
            Interlocked.Exchange(ref _isRunning, 1);
        }
    }
}
