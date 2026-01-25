using System;
using System.Collections.Generic;

namespace NumaScheduler
{
    public sealed class SchedulerConfig
    {
        public readonly IReadOnlyList<SchedulerNodeConfig> Nodes;

        private SchedulerConfig(List<SchedulerNodeConfig> nodes)
        {
            Nodes = nodes;
        }

        /// <summary>
        /// Builds a scheduler config from explicit nodes. This validates that each node is non-null and that at least
        /// one node is provided, but does not validate CPU IDs or enforce distinct bindings.
        /// </summary>
        /// <param name="nodes">Scheduler node definitions to include in the config.</param>
        /// <returns>A validated scheduler configuration.</returns>
        public static SchedulerConfig FromNodes(IReadOnlyList<SchedulerNodeConfig>? nodes)
        {
            if (nodes is null)
                throw new ArgumentNullException(nameof(nodes));

            if (nodes.Count == 0)
                throw new ArgumentException("At least one NUMA node is required.", nameof(nodes));

            List<SchedulerNodeConfig> list = new List<SchedulerNodeConfig>(nodes.Count);

            for (int index = 0; index < nodes.Count; index++)
            {
                SchedulerNodeConfig node = nodes[index];
                if (node is null)
                    throw new ArgumentException($"Scheduler node at index {index} is null.", nameof(nodes));

                list.Add(node);
            }

            return new SchedulerConfig(list);
        }

        /// <summary>
        /// Builds a scheduler config from the current system topology.
        /// </summary>
        /// <param name="ignoreNuma">true to merge all CPUs into a virtual NUMA node; false to respect NUMA nodes.</param>
        /// <returns>A scheduler configuration derived from the system topology.</returns>
        public static SchedulerConfig FromTopology(bool ignoreNuma)
        {
            NumaTopology topology = Scheduler.GatherTopology();
            return FromTopology(topology, ignoreNuma);
        }

        /// <summary>
        /// Builds a scheduler config from system topology. This path uses actual logical CPUs and throws if fewer
        /// than two logical CPUs are available for a node after schema filtering.
        /// </summary>
        /// <param name="topology">Topology snapshot to derive the config from.</param>
        /// <param name="ignoreNuma">true to merge all CPUs into a virtual NUMA node; false to respect NUMA nodes.</param>
        /// <returns>A scheduler configuration derived from the supplied topology.</returns>
        public static SchedulerConfig FromTopology(NumaTopology topology, bool ignoreNuma)
        {
            List<SchedulerNodeConfig> nodes = new List<SchedulerNodeConfig>();
            IReadOnlyList<NumaNodeDescription> topologyNodes = topology.Nodes;

            if (ignoreNuma)
            {
                List<LogicalCpuDescription> allCpus = new List<LogicalCpuDescription>();
                bool hasHyperThreading = false;

                for (int index = 0; index < topologyNodes.Count; index++)
                {
                    NumaNodeDescription node = topologyNodes[index];
                    List<LogicalCpuDescription> nodeCpus = node.LogicalCpus;

                    for (int cpuIndex = 0; cpuIndex < nodeCpus.Count; cpuIndex++)
                    {
                        LogicalCpuDescription cpu = nodeCpus[cpuIndex];
                        allCpus.Add(cpu);
                        if (cpu.HyperThreading)
                            hasHyperThreading = true;
                    }
                }

                if (!hasHyperThreading)
                {
                    List<LogicalCpuDescription> reservedCpus = new List<LogicalCpuDescription>();

                    for (int index = 0; index < topologyNodes.Count; index++)
                    {
                        NumaNodeDescription node = topologyNodes[index];
                        LogicalCpuDescription[] nodeAllCpus = node.LogicalCpus.ToArray();
                        LogicalCpuDescription[] nodeReserved;

                        SelectReservedCpusForNoHyperThreading(nodeAllCpus, out nodeReserved, out _);

                        int usableCount = nodeAllCpus.Length - nodeReserved.Length;
                        if (usableCount < 2)
                            throw new InvalidOperationException("At least 2 CPU cores are required per NUMA node.");

                        for (int reservedIndex = 0; reservedIndex < nodeReserved.Length; reservedIndex++)
                            reservedCpus.Add(nodeReserved[reservedIndex]);
                    }

                    LogicalCpuDescription[] reservedArray = reservedCpus.Count == 0 ? Array.Empty<LogicalCpuDescription>() : reservedCpus.ToArray();
                    HashSet<int> reservedIds = new HashSet<int>(reservedArray.Length);

                    for (int reservedIndex = 0; reservedIndex < reservedArray.Length; reservedIndex++)
                        reservedIds.Add(reservedArray[reservedIndex].Id);

                    int totalCount = allCpus.Count;
                    int availableCount = totalCount - reservedArray.Length;
                    if (availableCount < 0)
                        availableCount = 0;

                    LogicalCpuDescription[] logicalCpus = availableCount == 0 ? Array.Empty<LogicalCpuDescription>() : new LogicalCpuDescription[availableCount];
                    int writeIndex = 0;

                    for (int cpuIndex = 0; cpuIndex < totalCount; cpuIndex++)
                    {
                        LogicalCpuDescription cpu = allCpus[cpuIndex];
                        if (reservedIds.Contains(cpu.Id))
                            continue;

                        if (writeIndex < logicalCpus.Length)
                            logicalCpus[writeIndex++] = cpu;
                    }

                    if (writeIndex != logicalCpus.Length)
                    {
                        LogicalCpuDescription[] resized = new LogicalCpuDescription[writeIndex];
                        for (int index = 0; index < writeIndex; index++)
                            resized[index] = logicalCpus[index];

                        logicalCpus = resized;
                    }

                    nodes.Add(BuildNodeConfigFromLogical(logicalCpus));
                }
                else
                {
                    for (int index = 0; index < topologyNodes.Count; index++)
                    {
                        NumaNodeDescription node = topologyNodes[index];
                        List<LogicalCpuDescription> nodeCpus = node.LogicalCpus;
                        int primaryCount = 0;

                        for (int cpuIndex = 0; cpuIndex < nodeCpus.Count; cpuIndex++)
                            if (nodeCpus[cpuIndex].Primary)
                                primaryCount++;

                        if (primaryCount < 2)
                            throw new InvalidOperationException("At least 2 CPU cores are required per NUMA node.");
                    }

                    nodes.Add(BuildNodeConfig(allCpus.ToArray()));
                }
            }
            else
            {
                for (int index = 0; index < topologyNodes.Count; index++)
                    nodes.Add(BuildNodeConfig(topologyNodes[index].LogicalCpus.ToArray()));
            }

            return new SchedulerConfig(nodes);
        }

        private static SchedulerNodeConfig BuildNodeConfig(LogicalCpuDescription[] allCpus)
        {
            int totalCount = allCpus.Length;

            if (totalCount == 0)
                throw new InvalidOperationException("No logical CPUs available for NUMA node.");

            bool hasHyperThreading = false;

            for (int index = 0; index < totalCount; index++)
            {
                if (allCpus[index].HyperThreading)
                {
                    hasHyperThreading = true;
                    break;
                }
            }

            LogicalCpuDescription[] logicalCpus;

            if (hasHyperThreading)
            {
                int primaryCount = 0;

                for (int index = 0; index < totalCount; index++)
                    if (allCpus[index].Primary)
                        primaryCount++;

                logicalCpus = primaryCount == 0 ? Array.Empty<LogicalCpuDescription>() : new LogicalCpuDescription[primaryCount];

                int logicalIndex = 0;

                for (int index = 0; index < totalCount; index++)
                {
                    LogicalCpuDescription cpu = allCpus[index];
                    if (cpu.Primary)
                        logicalCpus[logicalIndex++] = cpu;
                }
            }
            else
            {
                LogicalCpuDescription[] reservedCpus;
                bool[] reservedFlags;
                SelectReservedCpusForNoHyperThreading(allCpus, out reservedCpus, out reservedFlags);

                int availableCount = totalCount - reservedCpus.Length;
                logicalCpus = reservedCpus.Length == 0 ? allCpus : new LogicalCpuDescription[availableCount];

                if (reservedCpus.Length != 0)
                {
                    int writeIndex = 0;
                    for (int index = 0; index < totalCount; index++)
                    {
                        if (reservedFlags[index])
                            continue;

                        logicalCpus[writeIndex++] = allCpus[index];
                    }
                }
            }

            return BuildNodeConfigFromLogical(logicalCpus);
        }

        private static SchedulerNodeConfig BuildNodeConfigFromLogical(LogicalCpuDescription[] logicalCpus)
        {
            if (logicalCpus.Length < 2)
                throw new InvalidOperationException("At least 2 CPU cores are required per NUMA node.");

            int logicalCount = logicalCpus.Length;
            int preferredCount = 0;

            for (int index = 0; index < logicalCount; index++)
                if (logicalCpus[index].Primary && !logicalCpus[index].Efficiency)
                    preferredCount++;

            bool queueIsPrimary = preferredCount > 0;
            bool queueIsNonEfficiency = false;

            if (!queueIsPrimary)
            {
                for (int index = 0; index < logicalCount; index++)
                    if (!logicalCpus[index].Efficiency)
                        preferredCount++;

                queueIsNonEfficiency = preferredCount > 0;
            }

            LogicalCpuDescription[] queueCpus = new LogicalCpuDescription[logicalCount];
            bool[] queued = new bool[logicalCount];
            int queueIndex = 0;

            for (int index = 0; index < logicalCount; index++)
            {
                LogicalCpuDescription logical = logicalCpus[index];
                bool match = queueIsPrimary ? logical.Primary && !logical.Efficiency : queueIsNonEfficiency ? !logical.Efficiency : true;

                if (match)
                {
                    queueCpus[queueIndex++] = logical;
                    queued[index] = true;
                }
            }

            for (int index = 0; index < logicalCount; index++)
            {
                if (queued[index])
                    continue;

                queueCpus[queueIndex++] = logicalCpus[index];
            }

            if (queueIndex != logicalCount)
                throw new InvalidOperationException("Unable to allocate queue CPUs for NUMA node.");

            CpuIdSet timingCpu = new CpuIdSet(queueCpus[0].Id);
            CpuIdSet[] workerCpus = new CpuIdSet[logicalCount - 1];

            for (int index = 1; index < logicalCount; index++)
                workerCpus[index - 1] = new CpuIdSet(queueCpus[index].Id);

            return new SchedulerNodeConfig(timingCpu, workerCpus);
        }

        private static void SelectReservedCpusForNoHyperThreading(LogicalCpuDescription[] allCpus, out LogicalCpuDescription[] reservedCpus, out bool[] reservedFlags)
        {
            int totalCount = allCpus.Length;
            int reservedCount = totalCount / 8;
            if (reservedCount < 1)
                reservedCount = 1;

            if (reservedCount >= totalCount)
                reservedCount = totalCount - 1;

            if (reservedCount < 0)
                reservedCount = 0;

            reservedCpus = reservedCount == 0 ? Array.Empty<LogicalCpuDescription>() : new LogicalCpuDescription[reservedCount];
            reservedFlags = new bool[totalCount];
            int remaining = reservedCount;
            int reservedIndex = 0;

            for (int pass = 0; pass < 2 && remaining > 0; pass++)
            {
                for (int index = 0; index < totalCount; index++)
                {
                    if (remaining == 0)
                        break;

                    if (reservedFlags[index])
                        continue;

                    LogicalCpuDescription logical = allCpus[index];

                    if (pass == 0 && !logical.Efficiency)
                        continue;

                    reservedFlags[index] = true;
                    reservedCpus[reservedIndex++] = logical;
                    remaining--;
                }
            }
        }
    }
}
