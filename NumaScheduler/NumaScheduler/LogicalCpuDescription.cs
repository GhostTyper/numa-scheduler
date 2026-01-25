using System;

namespace NumaScheduler
{
    public sealed class LogicalCpuDescription
    {
        public readonly int Id;
        public readonly bool Primary;
        public readonly bool HyperThreading;
        public readonly bool Efficiency;
        public bool Secondary => !Primary;

        public LogicalCpuDescription(int id, bool primary, bool hyperThreading, bool efficiency)
        {
            Id = id;
            Primary = primary;
            HyperThreading = hyperThreading;
            Efficiency = efficiency;
        }
    }
}
