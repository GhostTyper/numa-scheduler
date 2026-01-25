using System.Collections.Generic;
using System.Text;

namespace NumaScheduler
{
    public sealed class NumaTopology
    {
        public readonly IReadOnlyList<NumaNodeDescription> Nodes;
        public readonly int[][] Distances;

        public NumaTopology(IReadOnlyList<NumaNodeDescription> nodes, int[][] distances)
        {
            Nodes = nodes;
            Distances = distances;
        }

        public override string ToString()
        {
            StringBuilder builder = new StringBuilder(256);
            builder.AppendLine("+ NUMA TOPOLOGY");

            IReadOnlyList<NumaNodeDescription> nodes = Nodes;

            for (int nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
            {
                NumaNodeDescription node = nodes[nodeIndex];
                bool lastNode = nodeIndex == nodes.Count - 1;

                builder.Append("+- Node ");
                builder.Append(node.Id);
                builder.Append(": ");
                builder.Append(node.CpuName);
                builder.Append(" @ ");
                builder.Append(FormatFrequency(node.CpuBaseClock));
                builder.Append(", RAM ");
                builder.Append(FormatBytes(node.RamBytes));
                builder.AppendLine();

                string childIndent = lastNode ? "   " : "|  ";
                IReadOnlyList<LogicalCpuDescription> logicalCpus = node.LogicalCpus;

                for (int cpuIndex = 0; cpuIndex < logicalCpus.Count; cpuIndex++)
                {
                    LogicalCpuDescription cpu = logicalCpus[cpuIndex];

                    builder.Append(childIndent);
                    builder.Append("+- CPU ");
                    builder.Append(cpu.Id);

                    if (cpu.Primary)
                        builder.Append(" PRIMARY");
                    else
                        builder.Append(" SECONDARY");

                    if (cpu.HyperThreading)
                        builder.Append(" HT");
                    else
                        builder.Append(" NON-HT");

                    if (cpu.Efficiency)
                        builder.Append(" EFFICIENCY CORE");
                    else
                        builder.Append(" PERFORMANCE CORE");

                    builder.AppendLine(".");
                }
            }

            int[][] distances = Distances;
            if (distances.Length > 0 && nodes.Count > 1)
            {
                builder.AppendLine("+ DISTANCES");
                builder.Append("   ");

                for (int headerIndex = 0; headerIndex < nodes.Count; headerIndex++)
                {
                    builder.Append(nodes[headerIndex].Id);
                    builder.Append(' ');
                }

                builder.AppendLine();

                for (int rowIndex = 0; rowIndex < nodes.Count; rowIndex++)
                {
                    builder.Append("   ");
                    builder.Append(nodes[rowIndex].Id);
                    builder.Append(": ");

                    int[] row = distances[rowIndex];

                    for (int colIndex = 0; colIndex < nodes.Count; colIndex++)
                    {
                        int distance = row[colIndex];
                        if (distance < 0)
                            builder.Append("? ");
                        else
                        {
                            builder.Append(distance);
                            builder.Append(' ');
                        }
                    }

                    builder.AppendLine();
                }
            }

            return builder.ToString();
        }

        private static string FormatFrequency(long hertz)
        {
            if (hertz < 0)
                return "Unknown Speed";

            if (hertz < 1000)
                return $"{hertz} Hz";

            if (hertz < 1000000)
                return $"{hertz / 1000.0:0.0} KHz";

            if (hertz < 1000000000)
                return $"{hertz / 1000000.0:0.0} MHz";

            if (hertz < 1000000000000)
                return $"{hertz / 1000000000.0:0.0} GHz";

            if (hertz < 1000000000000000)
                return $"{hertz / 1000000000000.0:0.0} THz";

            if (hertz < 1000000000000000000)
                return $"{hertz / 1000000000000000.0:0.0} PHz";

            return $"{hertz / 1000000000000000000.0:0.0} EHz";
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 0)
                return "Unknown Bytes";

            if (bytes < 1024)
                return $"{bytes} Bytes";

            if (bytes < 1048576)
                return $"{bytes / 1024.0:0.0} KiB";

            if (bytes < 1073741824)
                return $"{bytes / 1048576.0:0.0} MiB";

            if (bytes < 1099511627776)
                return $"{bytes / 1073741824.0:0.0} GiB";

            if (bytes < 1125899906842624)
                return $"{bytes / 1099511627776.0:0.0} TiB";

            if (bytes < 1152921504606846976)
                return $"{bytes / 1125899906842624.0:0.0} PiB";

            return $"{bytes / 1152921504606846976.0:0.0} EiB";
        }
    }
}
