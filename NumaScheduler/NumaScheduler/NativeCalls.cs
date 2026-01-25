namespace NumaScheduler
{
    public abstract class NativeCalls
    {
        public abstract NumaTopology GatherTopology();

        public abstract void BindThreadToCpus(CpuIdSet cpuSet);
    }
}
