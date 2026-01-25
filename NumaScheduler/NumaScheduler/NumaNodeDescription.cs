using System;
using System.Collections.Generic;

namespace NumaScheduler
{
    public sealed class NumaNodeDescription
    {
        public readonly int Id;
        public readonly string CpuName;
        public readonly long CpuBaseClock;
        public readonly long RamBytes;
        public readonly List<LogicalCpuDescription> LogicalCpus;

        public NumaNodeDescription(int id, string cpuName, long cpuBaseClock, long ramBytes, List<LogicalCpuDescription> logicalCpus)
        {
            Id = id;
            CpuName = cpuName;
            CpuBaseClock = cpuBaseClock;
            RamBytes = ramBytes;
            LogicalCpus = logicalCpus;
        }
    }
}
