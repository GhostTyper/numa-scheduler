using System;

namespace NumaScheduler
{
    /// <summary>
    /// Configures per-CPU memory pools used by the scheduler threads.
    /// Pools are eagerly initialized when scheduler threads start.
    /// </summary>
    public sealed class CpuMemoryPoolConfig
    {
        public static readonly CpuMemoryPoolConfig Default = new CpuMemoryPoolConfig(128, 16, 4);

        public readonly int SmallInitialCount;
        public readonly int LargeInitialCount;
        public readonly int MaxFactor;

        /// <summary>
        /// Creates a memory pool configuration for scheduler CPUs.
        /// </summary>
        /// <param name="smallInitialCount">Initial number of 64 KiB buffers per CPU.</param>
        /// <param name="largeInitialCount">Initial number of 20 MiB buffers per CPU.</param>
        /// <param name="maxFactor">Maximum growth multiplier for each pool.</param>
        public CpuMemoryPoolConfig(int smallInitialCount, int largeInitialCount, int maxFactor)
        {
            if (smallInitialCount < 1)
                throw new ArgumentOutOfRangeException(nameof(smallInitialCount), "Small initial count must be at least 1.");

            if (largeInitialCount < 1)
                throw new ArgumentOutOfRangeException(nameof(largeInitialCount), "Large initial count must be at least 1.");

            if (maxFactor < 1)
                throw new ArgumentOutOfRangeException(nameof(maxFactor), "Max factor must be at least 1.");

            SmallInitialCount = smallInitialCount;
            LargeInitialCount = largeInitialCount;
            MaxFactor = maxFactor;
        }
    }
}
