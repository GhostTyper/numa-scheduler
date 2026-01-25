using System;
using System.Collections.Immutable;

namespace NumaScheduler
{
    public sealed class CpuIdSet
    {
        public readonly ImmutableArray<int> Ids;

        public CpuIdSet(params int[] ids)
        {
            if (ids.Length == 0)
            {
                Ids = ImmutableArray<int>.Empty;
                return;
            }

            int[] copy = new int[ids.Length];

            for (int index = 0; index < ids.Length; index++)
            {
                int id = ids[index];
                if (id < 0)
                    throw new ArgumentOutOfRangeException(nameof(ids), "CPU IDs must be non-negative.");

                copy[index] = id;
            }

            Array.Sort(copy);

            for (int index = 1; index < copy.Length; index++)
            {
                if (copy[index] == copy[index - 1])
                    throw new ArgumentException("CPU ID set contains duplicates.", nameof(ids));
            }

            Ids = ImmutableArray.Create<int>(copy);
        }

        public int Count => Ids.Length;

        public bool IsBound => Ids.Length > 0;
    }
}
