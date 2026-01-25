using System;

namespace NumaScheduler
{
    /// <summary>
    /// Optional scheduler-wide settings.
    /// </summary>
    public sealed class SchedulerOptions
    {
        public static readonly SchedulerOptions Default = new SchedulerOptions(CpuMemoryPoolConfig.Default);

        public readonly CpuMemoryPoolConfig MemoryPool;

        /// <summary>
        /// Creates scheduler-wide options.
        /// </summary>
        /// <param name="memoryPool">Memory pool settings used by scheduler CPUs.</param>
        public SchedulerOptions(CpuMemoryPoolConfig memoryPool)
        {
            if (memoryPool is null)
                throw new ArgumentNullException(nameof(memoryPool));

            MemoryPool = memoryPool;
        }
    }
}
