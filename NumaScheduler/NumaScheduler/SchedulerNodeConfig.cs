using System;
using System.Collections.Generic;

namespace NumaScheduler
{
    /// <summary>
    /// Defines the CPU sets for one NUMA node. CPU sets may overlap or be empty and oversubscription is allowed.
    /// The scheduler only requires that each node defines at least two CPU instances (timing + worker), not that
    /// the sets map to distinct or even present logical CPUs.
    /// </summary>
    public sealed class SchedulerNodeConfig
    {
        public readonly CpuIdSet TimingCpu;
        public readonly IReadOnlyList<CpuIdSet> WorkerCpus;

        /// <summary>
        /// Creates a node configuration with a timing CPU set and worker CPU sets.
        /// </summary>
        /// <param name="timingCpu">CPU set used for the timing CPU of this node.</param>
        /// <param name="workerCpus">CPU sets used for the worker CPUs of this node.</param>
        public SchedulerNodeConfig(CpuIdSet timingCpu, IReadOnlyList<CpuIdSet> workerCpus)
        {
            if (timingCpu is null)
                throw new ArgumentNullException(nameof(timingCpu));

            if (workerCpus is null)
                throw new ArgumentNullException(nameof(workerCpus));

            List<CpuIdSet> copied = new List<CpuIdSet>(workerCpus.Count);

            for (int index = 0; index < workerCpus.Count; index++)
            {
                CpuIdSet cpuSet = workerCpus[index];
                if (cpuSet is null)
                    throw new ArgumentException($"Worker CPU set at index {index} is null.", nameof(workerCpus));

                copied.Add(cpuSet);
            }

            TimingCpu = timingCpu;
            WorkerCpus = copied;
        }
    }
}
