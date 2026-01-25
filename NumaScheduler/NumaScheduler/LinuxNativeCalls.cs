using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace NumaScheduler
{
    internal sealed class LinuxNativeCalls : NativeCalls
    {
        private const string SysNodeRoot = "/sys/devices/system/node";
        private const string SysCpuRoot = "/sys/devices/system/cpu";

        public override NumaTopology GatherTopology()
        {
            List<NumaNodeDescription> nodes = new List<NumaNodeDescription>();
            List<int> globalMemoryNodes = new List<int>();
            Dictionary<int, int[]> distancesByNode = new Dictionary<int, int[]>();
            HashSet<int> onlineCpuIds = ReadOnlineCpuIds();

            if (!Directory.Exists(SysNodeRoot))
            {
                nodes.Add(BuildSingleNodeDescription(onlineCpuIds));
            }
            else
            {
                string[] nodeDirectories = Directory.GetDirectories(SysNodeRoot, "node*");

                if (nodeDirectories.Length == 0)
                {
                    nodes.Add(BuildSingleNodeDescription(onlineCpuIds));
                }
                else
                {
                    for (int index = 0; index < nodeDirectories.Length; index++)
                    {
                        string nodeDirectory = nodeDirectories[index];
                        string nodeName = Path.GetFileName(nodeDirectory);
                        int nodeId = -1;

                        if (nodeName.StartsWith("node", StringComparison.Ordinal))
                            int.TryParse(nodeName.Substring(4), NumberStyles.Integer, CultureInfo.InvariantCulture, out nodeId);

                        if (nodeId < 0)
                            nodeId = nodes.Count;

                        string distancePath = Path.Combine(nodeDirectory, "distance");
                        if (File.Exists(distancePath))
                        {
                            string rawDistances = File.ReadAllText(distancePath).Trim();
                            if (rawDistances.Length > 0)
                            {
                                string[] segments = rawDistances.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                int[] distances = new int[segments.Length];
                                bool parsedAny = false;

                                for (int segmentIndex = 0; segmentIndex < segments.Length; segmentIndex++)
                                {
                                    string segment = segments[segmentIndex];
                                    int distance;
                                    if (int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out distance))
                                    {
                                        distances[segmentIndex] = distance;
                                        parsedAny = true;
                                    }
                                    else
                                        distances[segmentIndex] = -1;
                                }

                                if (parsedAny)
                                    distancesByNode[nodeId] = distances;
                            }
                        }

                        bool usedGlobalMemory;
                        NumaNodeDescription description = BuildNodeDescription(nodeDirectory, nodeId, onlineCpuIds, out usedGlobalMemory);

                        if (description.LogicalCpus.Count == 0)
                            continue;

                        nodes.Add(description);
                        if (usedGlobalMemory)
                            globalMemoryNodes.Add(nodes.Count - 1);
                    }
                }
            }

            if (nodes.Count == 0)
                nodes.Add(BuildSingleNodeDescription(onlineCpuIds));
            else if (globalMemoryNodes.Count > 0)
            {
                int totalNodeCount = nodes.Count;
                long totalMemory = ReadTotalMemory();
                long perNode = totalNodeCount > 0 ? totalMemory / totalNodeCount : totalMemory;

                for (int index = 0; index < globalMemoryNodes.Count; index++)
                {
                    int nodeIndex = globalMemoryNodes[index];
                    NumaNodeDescription existing = nodes[nodeIndex];
                    nodes[nodeIndex] = new NumaNodeDescription(existing.Id, existing.CpuName, existing.CpuBaseClock, perNode, existing.LogicalCpus);
                }
            }

            int nodeCount = nodes.Count;
            int[][] distancesMatrix = new int[nodeCount][];

            for (int rowIndex = 0; rowIndex < nodeCount; rowIndex++)
            {
                distancesMatrix[rowIndex] = new int[nodeCount];
                int[]? row;
                distancesByNode.TryGetValue(nodes[rowIndex].Id, out row);

                for (int colIndex = 0; colIndex < nodeCount; colIndex++)
                {
                    int distance = -1;

                    if (rowIndex == colIndex)
                        distance = 10;

                    if (row is not null)
                    {
                        int targetId = nodes[colIndex].Id;
                        if (targetId >= 0 && targetId < row.Length)
                            distance = row[targetId];
                    }

                    distancesMatrix[rowIndex][colIndex] = distance;
                }
            }

            return new NumaTopology(nodes, distancesMatrix);
        }

        private NumaNodeDescription BuildNodeDescription(string nodeDirectory, int nodeId, HashSet<int> onlineCpuIds, out bool usedGlobalMemory)
        {
            usedGlobalMemory = false;
            string cpuListPath = Path.Combine(nodeDirectory, "cpulist");
            List<int> cpuIds = new List<int>();

            if (File.Exists(cpuListPath))
            {
                string raw;

                try
                {
                    raw = File.ReadAllText(cpuListPath);
                }
                catch
                {
                    raw = string.Empty;
                }

                if (raw.Length > 0)
                {
                    string trimmed = raw.Trim();
                    if (trimmed.Length > 0)
                        cpuIds = ParseCpuList(trimmed);
                }
            }

            if (cpuIds.Count == 0)
                return new NumaNodeDescription(nodeId, "Unknown CPU", 0L, 0L, new List<LogicalCpuDescription>());

            List<int> nodeCpuIds = new List<int>(cpuIds.Count);
            for (int index = 0; index < cpuIds.Count; index++)
            {
                int cpuId = cpuIds[index];
                if (onlineCpuIds.Contains(cpuId))
                    nodeCpuIds.Add(cpuId);
            }

            if (nodeCpuIds.Count == 0)
                return new NumaNodeDescription(nodeId, "Unknown CPU", 0L, 0L, new List<LogicalCpuDescription>());

            int representative = nodeCpuIds[0];
            string cpuName = ReadCpuName(representative);
            long baseClock = ReadBaseClock(representative);
            long nodeRam = ReadNodeMemoryBytes(nodeDirectory);
            if (nodeRam <= 0)
            {
                nodeRam = 0;
                usedGlobalMemory = true;
            }

            List<LogicalCpuDescription> logicalCpus = new List<LogicalCpuDescription>(nodeCpuIds.Count);
            HashSet<int> processed = new HashSet<int>();
            HashSet<int> nodeCpuSet = new HashSet<int>(nodeCpuIds);

            for (int index = 0; index < nodeCpuIds.Count; index++)
            {
                int cpuId = nodeCpuIds[index];

                if (processed.Contains(cpuId))
                    continue;

                List<int> siblings = ReadThreadSiblingIds(cpuId);
                if (siblings.Count > 0)
                {
                    List<int> filteredSiblings = new List<int>(siblings.Count);

                    for (int siblingIndex = 0; siblingIndex < siblings.Count; siblingIndex++)
                    {
                        int siblingId = siblings[siblingIndex];
                        if (nodeCpuSet.Contains(siblingId))
                            filteredSiblings.Add(siblingId);
                    }

                    siblings = filteredSiblings;
                }

                bool efficiency = DetectEfficiency(cpuId);
                siblings.Sort();

                if (siblings.Count == 0)
                    siblings.Add(cpuId);

                bool hasSmt = siblings.Count > 1;
                int primaryId = siblings[0];

                if (processed.Add(primaryId))
                    logicalCpus.Add(new LogicalCpuDescription(primaryId, true, hasSmt, efficiency));

                for (int siblingIndex = 1; siblingIndex < siblings.Count; siblingIndex++)
                {
                    int siblingId = siblings[siblingIndex];

                    if (processed.Add(siblingId))
                        logicalCpus.Add(new LogicalCpuDescription(siblingId, false, hasSmt, efficiency));
                }
            }

            return new NumaNodeDescription(nodeId, cpuName, baseClock, nodeRam, logicalCpus);
        }

        private NumaNodeDescription BuildSingleNodeDescription(HashSet<int> onlineCpuIds)
        {
            List<int> cpuIds = new List<int>(onlineCpuIds);
            cpuIds.Sort();

            int representative = cpuIds.Count > 0 ? cpuIds[0] : 0;
            string cpuName = ReadCpuName(representative);
            long baseClock = ReadBaseClock(representative);
            long ramBytes = ReadTotalMemory();
            List<LogicalCpuDescription> logicalCpus = new List<LogicalCpuDescription>(cpuIds.Count);
            HashSet<int> processed = new HashSet<int>();

            for (int index = 0; index < cpuIds.Count; index++)
            {
                int id = cpuIds[index];
                if (processed.Contains(id))
                    continue;

                List<int> siblings = ReadThreadSiblingIds(id);
                if (siblings.Count > 0)
                {
                    List<int> filteredSiblings = new List<int>(siblings.Count);
                    for (int siblingIndex = 0; siblingIndex < siblings.Count; siblingIndex++)
                    {
                        int siblingId = siblings[siblingIndex];
                        if (onlineCpuIds.Contains(siblingId))
                            filteredSiblings.Add(siblingId);
                    }

                    siblings = filteredSiblings;
                }

                bool efficiency = DetectEfficiency(id);
                siblings.Sort();

                if (siblings.Count == 0)
                    siblings.Add(id);

                bool hasSmt = siblings.Count > 1;
                int primaryId = siblings[0];

                if (processed.Add(primaryId))
                    logicalCpus.Add(new LogicalCpuDescription(primaryId, true, hasSmt, efficiency));

                for (int siblingIndex = 1; siblingIndex < siblings.Count; siblingIndex++)
                {
                    int siblingId = siblings[siblingIndex];

                    if (processed.Add(siblingId))
                        logicalCpus.Add(new LogicalCpuDescription(siblingId, false, hasSmt, efficiency));
                }
            }

            return new NumaNodeDescription(0, cpuName, baseClock, ramBytes, logicalCpus);
        }

        private static bool DetectEfficiency(int cpuId)
        {
            string coreTypePath = Path.Combine(SysCpuRoot, $"cpu{cpuId}", "topology", "core_type");
            
            if (!File.Exists(coreTypePath))
                return false;

            string raw = File.ReadAllText(coreTypePath).Trim();

            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int coreType))
                return false;

            return coreType != 0;
        }

        private static string ReadCpuName(int cpuId)
        {
            string modelName = "Unknown CPU";
            string[] cpuInfoLines = File.ReadAllLines("/proc/cpuinfo");
            bool match = false;

            for (int i = 0; i < cpuInfoLines.Length; i++)
            {
                string line = cpuInfoLines[i];

                if (line.StartsWith("processor", StringComparison.Ordinal))
                {
                    string[] parts = line.Split(':', 2);

                    if (parts.Length == 2 && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedId))
                        match = parsedId == cpuId;
                }

                if (match && line.StartsWith("model name", StringComparison.Ordinal))
                {
                    int colonIndex = line.IndexOf(':');

                    if (colonIndex >= 0 && colonIndex + 1 < line.Length)
                    {
                        modelName = line.Substring(colonIndex + 1).Trim();
                        break;
                    }
                }
            }

            return modelName;
        }

        private static long ReadBaseClock(int cpuId)
        {
            string freqPath = Path.Combine(SysCpuRoot, $"cpu{cpuId}", "cpufreq", "cpuinfo_max_freq");
            if (File.Exists(freqPath))
            {
                string raw = File.ReadAllText(freqPath).Trim();

                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long kiloHertz))
                    return kiloHertz * 1000L;
            }

            string[] cpuInfoLines = File.ReadAllLines("/proc/cpuinfo");
            bool match = false;

            for (int i = 0; i < cpuInfoLines.Length; i++)
            {
                string line = cpuInfoLines[i];

                if (line.StartsWith("processor", StringComparison.Ordinal))
                {
                    string[] parts = line.Split(':', 2);

                    if (parts.Length == 2 && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedId))
                        match = parsedId == cpuId;
                }

                if (match && line.StartsWith("cpu MHz", StringComparison.Ordinal))
                {
                    int colonIndex = line.IndexOf(':');

                    if (colonIndex >= 0 && colonIndex + 1 < line.Length)
                    {
                        string mhzText = line.Substring(colonIndex + 1).Trim();

                        if (double.TryParse(mhzText, NumberStyles.Float, CultureInfo.InvariantCulture, out double mhz))
                            return (long)(mhz * 1_000_000.0);
                    }
                }
            }

            return 0L;
        }

        private static long ReadNodeMemoryBytes(string nodeDirectory)
        {
            string memInfoPath = Path.Combine(nodeDirectory, "meminfo");

            if (!File.Exists(memInfoPath))
                return 0L;

            string[] lines = File.ReadAllLines(memInfoPath);

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];

                if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                {
                    string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

                    if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long kiloBytes))
                        return kiloBytes * 1024L;
                }
            }

            return 0L;
        }

        private static long ReadTotalMemory()
        {
            string[] lines = File.ReadAllLines("/proc/meminfo");

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];

                if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                {
                    string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

                    if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long kiloBytes))
                        return kiloBytes * 1024L;
                }
            }

            return 0L;
        }

        private static List<int> ParseCpuList(string list)
        {
            List<int> cpuIds = new List<int>();
            string[] segments = list.Split(',', StringSplitOptions.RemoveEmptyEntries);

            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i].Trim();
                int dashIndex = segment.IndexOf('-');

                if (dashIndex >= 0)
                {
                    string startText = segment.Substring(0, dashIndex);
                    string endText = segment.Substring(dashIndex + 1);

                    if (!int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int start))
                        continue;

                    if (!int.TryParse(endText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int end))
                        continue;

                    if (end < start)
                        continue;

                    for (int id = start; id <= end; id++)
                        cpuIds.Add(id);
                }
                else if (segment.Length > 0)
                {
                    if (int.TryParse(segment, NumberStyles.Integer, CultureInfo.InvariantCulture, out int single))
                        cpuIds.Add(single);
                }
            }

            return cpuIds;
        }

        private static List<int> ReadThreadSiblingIds(int cpuId)
        {
            string path = Path.Combine(SysCpuRoot, $"cpu{cpuId}", "topology", "thread_siblings_list");
            List<int> cpuIds = new List<int>();

            if (!File.Exists(path))
            {
                cpuIds.Add(cpuId);
                return cpuIds;
            }

            string content;

            try
            {
                content = File.ReadAllText(path).Trim();
            }
            catch
            {
                cpuIds.Add(cpuId);
                return cpuIds;
            }

            if (content.Length == 0)
            {
                cpuIds.Add(cpuId);
                return cpuIds;
            }

            List<int> parsed = ParseCpuList(content);

            if (parsed.Count == 0)
                parsed.Add(cpuId);

            return parsed;
        }

        private static HashSet<int> ReadOnlineCpuIds()
        {
            List<int> onlineList = new List<int>();
            string onlinePath = Path.Combine(SysCpuRoot, "online");

            if (File.Exists(onlinePath))
            {
                try
                {
                    string raw = File.ReadAllText(onlinePath).Trim();
                    if (raw.Length > 0)
                        onlineList = ParseCpuList(raw);
                }
                catch
                {
                }
            }

            if (onlineList.Count == 0)
            {
                int processorCount = Environment.ProcessorCount;
                HashSet<int> fallback = new HashSet<int>(processorCount);

                for (int id = 0; id < processorCount; id++)
                    fallback.Add(id);

                return fallback;
            }

            HashSet<int> onlineSet = new HashSet<int>(onlineList);
            string presentPath = Path.Combine(SysCpuRoot, "present");

            if (File.Exists(presentPath))
            {
                try
                {
                    string raw = File.ReadAllText(presentPath).Trim();
                    if (raw.Length > 0)
                    {
                        List<int> presentList = ParseCpuList(raw);
                        if (presentList.Count > 0)
                        {
                            HashSet<int> presentSet = new HashSet<int>(presentList);
                            onlineSet.RemoveWhere(id => !presentSet.Contains(id));
                        }
                    }
                }
                catch
                {
                }
            }

            if (onlineSet.Count == 0)
            {
                int processorCount = Environment.ProcessorCount;
                HashSet<int> fallback = new HashSet<int>(processorCount);

                for (int id = 0; id < processorCount; id++)
                    fallback.Add(id);

                return fallback;
            }

            return onlineSet;
        }

        public override void BindThreadToCpus(CpuIdSet cpuSet)
        {
            ImmutableArray<int> ids = cpuSet.Ids;
            if (ids.Length == 0)
                return;

            HashSet<int> onlineCpuIds = ReadOnlineCpuIds();
            for (int index = 0; index < ids.Length; index++)
            {
                int cpuId = ids[index];
                if (!onlineCpuIds.Contains(cpuId))
                    throw new InvalidOperationException($"CPU ID {cpuId} is offline or unavailable.");
            }

            int maxId = ids[ids.Length - 1];
            int maskBytes = (maxId / 8) + 1;
            byte[] mask = new byte[maskBytes];

            for (int index = 0; index < ids.Length; index++)
            {
                int cpuId = ids[index];
                int byteIndex = cpuId / 8;
                int bit = cpuId % 8;
                mask[byteIndex] |= (byte)(1 << bit);
            }

            if (sched_setaffinity(0, mask.Length, mask) != 0)
            {
                int error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Failed to set thread affinity (mask bytes {mask.Length}, max cpu {maxId}). errno {error}.");
            }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int sched_setaffinity(int pid, int cpusetsize, byte[] mask);
    }
}
