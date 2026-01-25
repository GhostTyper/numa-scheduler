using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace NumaScheduler
{
    [SupportedOSPlatform("windows")]
    internal sealed class WindowsNativeCalls : NativeCalls
    {
        public override NumaTopology GatherTopology()
        {
            if (IntPtr.Size == 4)
                throw new PlatformNotSupportedException("Windows x86 is not supported because topology parsing relies on 64-bit native layouts.");

            Dictionary<int, LogicalCpuInfo> classification = ClassifyLogicalCpus();
            List<NumaNodeDescription> nodes = new List<NumaNodeDescription>();

            string cpuName = ReadCpuName();
            long baseClock = ReadBaseClock();

            List<NumaNodeAffinity> numaNodes = new List<NumaNodeAffinity>();
            Dictionary<int, NumaNodeAffinity> nodeLookup = new Dictionary<int, NumaNodeAffinity>();
            int length = 0;
            GetLogicalProcessorInformationEx(LOGICAL_PROCESSOR_RELATIONSHIP.RelationNumaNode, IntPtr.Zero, ref length);

            if (length > 0)
            {
                IntPtr buffer = Marshal.AllocHGlobal(length);

                try
                {
                    if (GetLogicalProcessorInformationEx(LOGICAL_PROCESSOR_RELATIONSHIP.RelationNumaNode, buffer, ref length))
                    {
                        int offset = 0;
                        while (offset < length)
                        {
                            IntPtr record = buffer + offset;
                            LOGICAL_PROCESSOR_RELATIONSHIP relationship = (LOGICAL_PROCESSOR_RELATIONSHIP)Marshal.ReadInt32(record);
                            int size = Marshal.ReadInt32(record, 4);

                            if (relationship == LOGICAL_PROCESSOR_RELATIONSHIP.RelationNumaNode)
                            {
                                IntPtr nodePtr = record + 8;
                                NUMA_NODE_RELATIONSHIP node = Marshal.PtrToStructure<NUMA_NODE_RELATIONSHIP>(nodePtr);
                                int nodeId = (int)node.NodeNumber;

                                if (!nodeLookup.TryGetValue(nodeId, out NumaNodeAffinity? entry))
                                {
                                    entry = new NumaNodeAffinity(nodeId);
                                    nodeLookup.Add(nodeId, entry);
                                    numaNodes.Add(entry);
                                }

                                entry.GroupMasks.Add(node.GroupMask);
                            }

                            if (size <= 0)
                                break;

                            offset += size;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            if (numaNodes.Count > 0)
            {
                for (int index = 0; index < numaNodes.Count; index++)
                {
                    NumaNodeAffinity node = numaNodes[index];
                    NumaNodeDescription description = BuildNodeDescription(node.NodeId, cpuName, baseClock, ReadNodeAvailableMemory((uint)node.NodeId), node.GroupMasks, classification);
                    if (description.LogicalCpus.Count == 0)
                        continue;

                    nodes.Add(description);
                }
            }
            else
            {
                uint highestNode;
                bool hasNodes = GetNumaHighestNodeNumber(out highestNode);

                if (hasNodes)
                {
                    for (uint nodeIndex = 0; nodeIndex <= highestNode; nodeIndex++)
                    {
                        GROUP_AFFINITY affinity = new GROUP_AFFINITY();
                        bool success = GetNumaNodeProcessorMaskEx((ushort)nodeIndex, ref affinity);
                        if (!success)
                            continue;

                        List<GROUP_AFFINITY> groupMasks = new List<GROUP_AFFINITY>(1);
                        groupMasks.Add(affinity);

                        NumaNodeDescription description = BuildNodeDescription((int)nodeIndex, cpuName, baseClock, ReadNodeAvailableMemory(nodeIndex), groupMasks, classification);
                        if (description.LogicalCpus.Count == 0)
                            continue;

                        nodes.Add(description);
                    }
                }
            }

            if (nodes.Count == 0)
            {
                int processorCount = Environment.ProcessorCount;
                long ramBytes = ReadTotalMemory();
                List<LogicalCpuDescription> logicalCpus = new List<LogicalCpuDescription>(processorCount);

                for (int id = 0; id < processorCount; id++)
                    logicalCpus.Add(CreateLogicalCpuDescription(id, classification));

                NumaNodeDescription description = new NumaNodeDescription(0, cpuName, baseClock, ramBytes, logicalCpus);
                nodes.Add(description);
            }

            int nodeCount = nodes.Count;
            int[][] distances = new int[nodeCount][];

            for (int rowIndex = 0; rowIndex < nodeCount; rowIndex++)
            {
                distances[rowIndex] = new int[nodeCount];

                for (int colIndex = 0; colIndex < nodeCount; colIndex++)
                {
                    int distance = -1;

                    if (nodeCount == 1)
                        distance = 10;
                    else
                    {
                        uint raw;
                        if (GetNumaNodeDistance((ushort)nodes[rowIndex].Id, (ushort)nodes[colIndex].Id, out raw))
                            distance = (int)raw;
                    }

                    distances[rowIndex][colIndex] = distance;
                }
            }

            return new NumaTopology(nodes, distances);
        }

        private NumaNodeDescription BuildNodeDescription(int nodeId, string cpuName, long baseClock, long ramBytes, IReadOnlyList<GROUP_AFFINITY> affinities, Dictionary<int, LogicalCpuInfo> classification)
        {
            List<LogicalCpuDescription> logicalCpus = new List<LogicalCpuDescription>();
            HashSet<int> used = new HashSet<int>();

            for (int affinityIndex = 0; affinityIndex < affinities.Count; affinityIndex++)
            {
                GROUP_AFFINITY affinity = affinities[affinityIndex];
                ulong mask = affinity.Mask;
                ushort group = affinity.Group;

                for (int bit = 0; bit < 64; bit++)
                {
                    ulong flag = 1UL << bit;

                    if ((mask & flag) == 0)
                        continue;

                    int cpuId = (group * 64) + bit;
                    if (used.Add(cpuId))
                        logicalCpus.Add(CreateLogicalCpuDescription(cpuId, classification));
                }
            }

            return new NumaNodeDescription(nodeId, cpuName, baseClock, ramBytes, logicalCpus);
        }

        public override void BindThreadToCpus(CpuIdSet cpuSet)
        {
            ImmutableArray<int> ids = cpuSet.Ids;
            if (ids.Length == 0)
                return;

            int firstId = ids[0];
            ushort group = (ushort)(firstId / 64);
            ulong mask = 0UL;

            for (int index = 0; index < ids.Length; index++)
            {
                int cpuId = ids[index];
                ushort cpuGroup = (ushort)(cpuId / 64);

                if (cpuGroup != group)
                    throw new InvalidOperationException("CPU ID set spans multiple processor groups; Windows requires a single group per thread.");

                int bit = cpuId % 64;
                mask |= 1UL << bit;
            }

            GROUP_AFFINITY affinity = new GROUP_AFFINITY();
            affinity.Group = group;
            affinity.Mask = mask;

            if (!SetThreadGroupAffinity(GetCurrentThread(), ref affinity, IntPtr.Zero))
            {
                int error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Failed to set thread affinity (group {group}, mask 0x{mask:X}). Win32 error {error}.");
            }
        }

        private static Dictionary<int, LogicalCpuInfo> ClassifyLogicalCpus()
        {
            Dictionary<int, LogicalCpuInfo> classification = new Dictionary<int, LogicalCpuInfo>();
            int length = 0;

            GetLogicalProcessorInformationEx(LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore, IntPtr.Zero, ref length);

            if (length == 0)
                return classification;

            IntPtr buffer = Marshal.AllocHGlobal(length);

            try
            {
                if (!GetLogicalProcessorInformationEx(LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore, buffer, ref length))
                    return classification;

                int offset = 0;
                int affinitySize = Marshal.SizeOf<GROUP_AFFINITY>();

                while (offset < length)
                {
                    IntPtr record = buffer + offset;
                    LOGICAL_PROCESSOR_RELATIONSHIP relationship = (LOGICAL_PROCESSOR_RELATIONSHIP)Marshal.ReadInt32(record);
                    int size = Marshal.ReadInt32(record, 4);

                    if (relationship == LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore)
                    {
                        byte efficiencyClass = Marshal.ReadByte(record, 9);
                        ushort groupCount = (ushort)Marshal.ReadInt16(record, 30);
                        int groupMaskOffset = 32;

                        for (int groupIndex = 0; groupIndex < groupCount; groupIndex++)
                        {
                            int affinityOffset = groupMaskOffset + (groupIndex * affinitySize);
                            ulong mask = (ulong)Marshal.ReadInt64(record, affinityOffset);
                            ushort group = (ushort)Marshal.ReadInt16(record, affinityOffset + 8);
                            List<int> cpuIds = new List<int>(4);

                            for (int bit = 0; bit < 64; bit++)
                            {
                                ulong flag = 1UL << bit;

                                if ((mask & flag) == 0UL)
                                    continue;

                                int cpuId = (group * 64) + bit;

                                if (!cpuIds.Contains(cpuId))
                                    cpuIds.Add(cpuId);
                            }

                            if (cpuIds.Count == 0)
                                continue;

                            cpuIds.Sort();

                            bool efficiency = efficiencyClass > 0;

                            if (cpuIds.Count > 0)
                            {
                                bool hasSmt = cpuIds.Count > 1;
                                int primaryId = cpuIds[0];

                                if (!classification.ContainsKey(primaryId))
                                    classification.Add(primaryId, new LogicalCpuInfo(true, hasSmt, efficiency));

                                for (int idIndex = 1; idIndex < cpuIds.Count; idIndex++)
                                {
                                    int secondaryId = cpuIds[idIndex];

                                    if (!classification.ContainsKey(secondaryId))
                                        classification.Add(secondaryId, new LogicalCpuInfo(false, hasSmt, efficiency));
                                }
                            }
                        }
                    }

                    if (size <= 0)
                        break;

                    offset += size;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            return classification;
        }

        private static LogicalCpuDescription CreateLogicalCpuDescription(int cpuId, Dictionary<int, LogicalCpuInfo> classification)
        {
            LogicalCpuInfo info;

            if (!classification.TryGetValue(cpuId, out info))
                info = new LogicalCpuInfo(true, false, false);

            return new LogicalCpuDescription(cpuId, info.Primary, info.HyperThreading, info.Efficiency);
        }

        private static long ReadNodeAvailableMemory(uint node)
        {
            ulong available;

            if (GetNumaAvailableMemoryNodeEx((ushort)node, out available) && available > 0UL)
                return (long)available;

            long total = ReadTotalMemory();
            if (total > 0L)
                return total;

            return 0L;
        }

        private static string ReadCpuName()
        {
            try
            {
                RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                if (baseKey.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0") is RegistryKey cpuKey)
                    if (cpuKey.GetValue("ProcessorNameString") is string text && text.Length > 0)
                        return text;
            }
            catch
            {
                // Ignore and fall back.
            }

            return "Unknown CPU";
        }

        private static long ReadBaseClock()
        {
            try
            {
                RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                if (baseKey.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0") is RegistryKey cpuKey)
                    if (cpuKey.GetValue("~MHz") is object value)
                    {
                        int mhz = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                        return mhz * 1_000_000L;
                    }
            }
            catch
            {
                // Ignore and fall back.
            }

            return 0L;
        }

        private static long ReadTotalMemory()
        {
            ulong installedKiloBytes;
            bool hasInstalled = GetPhysicallyInstalledSystemMemory(out installedKiloBytes);

            if (hasInstalled && installedKiloBytes > 0UL)
                return (long)(installedKiloBytes * 1024UL);

            MEMORYSTATUSEX status = new MEMORYSTATUSEX();
            status.Length = (uint)Marshal.SizeOf<MEMORYSTATUSEX>();

            if (!GlobalMemoryStatusEx(ref status))
                return 0L;

            return (long)status.TotalPhys;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNumaHighestNodeNumber(out uint highestNodeNumber);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNumaNodeProcessorMaskEx(ushort node, ref GROUP_AFFINITY processorMask);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNumaNodeDistance(ushort nodeNumber, ushort nodeNumber2, out uint distance);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNumaAvailableMemoryNodeEx(ushort node, out ulong availableBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetLogicalProcessorInformationEx(LOGICAL_PROCESSOR_RELATIONSHIP relationship, IntPtr buffer, ref int returnedLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetPhysicallyInstalledSystemMemory(out ulong totalMemoryInKiloBytes);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadGroupAffinity(IntPtr hThread, ref GROUP_AFFINITY GroupAffinity, IntPtr PreviousGroupAffinity);
    }

    internal readonly struct LogicalCpuInfo
    {
        public readonly bool Primary;
        public readonly bool HyperThreading;
        public readonly bool Efficiency;

        public LogicalCpuInfo(bool primary, bool hyperThreading, bool efficiency)
        {
            Primary = primary;
            HyperThreading = hyperThreading;
            Efficiency = efficiency;
        }
    }

    internal enum LOGICAL_PROCESSOR_RELATIONSHIP
    {
        RelationProcessorCore = 0,
        RelationNumaNode = 1,
        RelationCache = 2,
        RelationProcessorPackage = 3,
        RelationGroup = 4,
        RelationAll = 0xffff
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GROUP_AFFINITY
    {
        public ulong Mask;
        public ushort Group;
        private readonly ushort Reserved1;
        private readonly ushort Reserved2;
        private readonly ushort Reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NUMA_NODE_RELATIONSHIP
    {
        public uint NodeNumber;
        public GROUP_AFFINITY GroupMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MEMORYSTATUSEX
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    internal sealed class NumaNodeAffinity
    {
        public readonly int NodeId;
        public readonly List<GROUP_AFFINITY> GroupMasks;

        public NumaNodeAffinity(int nodeId)
        {
            NodeId = nodeId;
            GroupMasks = new List<GROUP_AFFINITY>();
        }
    }
}
