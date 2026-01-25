using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace NumaScheduler
{
    /// <summary>
    /// Static NUMA scheduler. Must be initialized once via Initialize or InitializeFromTopology before use.
    /// Scheduler usage before Initialize is forbidden and only guarded by Debug.Assert checks.
    /// </summary>
    public static class Scheduler
    {
        private static int _initState;
        private static IReadOnlyList<NumaNode>? _nodes;
        private static NumaTaskScheduler? _taskScheduler;
        private static TaskFactory? _taskFactory;

#if DEBUG
        internal static bool IsInitializedDebug => Volatile.Read(ref _initState) == 2;
#endif

        public static IReadOnlyList<NumaNode> Nodes
        {
            get
            {
#if DEBUG
                Debug.Assert(IsInitializedDebug, "Scheduler.Initialize must be called before use.");
#endif
                return _nodes!;
            }
        }

        public static NumaTaskScheduler TaskScheduler
        {
            get
            {
#if DEBUG
                Debug.Assert(IsInitializedDebug, "Scheduler.Initialize must be called before use.");
#endif
                return _taskScheduler!;
            }
        }

        /// <summary>
        /// TaskFactory that schedules onto this scheduler. ExecutionContext is not stripped for externally created tasks.
        /// To prevent flow, tasks must be created under ExecutionContext.SuppressFlow() (for example from scheduler callbacks).
        /// Scheduler.Initialize must be called before accessing this property.
        /// </summary>
        public static TaskFactory TaskFactory
        {
            get
            {
#if DEBUG
                Debug.Assert(IsInitializedDebug, "Scheduler.Initialize must be called before use.");
#endif
                return _taskFactory!;
            }
        }

        /// <summary>
        /// Initializes the scheduler with an explicit configuration. Must be called exactly once.
        /// </summary>
        /// <param name="config">Scheduler node configuration to use for this process.</param>
        public static void Initialize(SchedulerConfig config)
        {
            Initialize(config, SchedulerOptions.Default);
        }

        /// <summary>
        /// Initializes the scheduler with an explicit configuration. Must be called exactly once.
        /// </summary>
        /// <param name="config">Scheduler node configuration to use for this process.</param>
        /// <param name="options">Scheduler-wide options (memory pool settings, etc.).</param>
        public static void Initialize(SchedulerConfig config, SchedulerOptions options)
        {
            if (config is null)
                throw new ArgumentNullException(nameof(config));

            if (options is null)
                throw new ArgumentNullException(nameof(options));

            if (Interlocked.CompareExchange(ref _initState, 1, 0) != 0)
                throw new InvalidOperationException("Scheduler is already initialized.");

            List<NumaNode>? nodes = null;

            try
            {
                CpuMemoryPoolConfig poolConfig = options.MemoryPool;
                NativeCalls native = CreateNativeCalls();

                IReadOnlyList<SchedulerNodeConfig> configNodes = config.Nodes;
                nodes = new List<NumaNode>(configNodes.Count);

                for (int index = 0; index < configNodes.Count; index++)
                {
                    NumaNode node = BuildNode(configNodes[index], native, poolConfig);
                    nodes.Add(node);
                }

                for (int nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
                {
                    NumaNode node = nodes[nodeIndex];
                    IReadOnlyList<WorkerCpu> queueCpus = node.QueueCpus;

                    for (int index = 0; index < queueCpus.Count; index++)
                        queueCpus[index].Run();
                }

                for (int nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
                {
                    NumaNode node = nodes[nodeIndex];
                    IReadOnlyList<WorkerCpu> queueCpus = node.QueueCpus;

                    for (int index = 0; index < queueCpus.Count; index++)
                        queueCpus[index].WaitForStart();
                }

                NumaTaskScheduler taskScheduler = new NumaTaskScheduler();
                TaskFactory taskFactory = new TaskFactory(CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskContinuationOptions.None, taskScheduler);

                _nodes = nodes;
                _taskScheduler = taskScheduler;
                _taskFactory = taskFactory;

                Volatile.Write(ref _initState, 2);
            }
            catch
            {
                if (nodes is not null)
                    for (int nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
                    {
                        NumaNode node = nodes[nodeIndex];
                        IReadOnlyList<WorkerCpu> queueCpus = node.QueueCpus;
                        for (int cpuIndex = 0; cpuIndex < queueCpus.Count; cpuIndex++)
                            queueCpus[cpuIndex].CleanupInitializationFailure();
                    }

                Volatile.Write(ref _initState, 0);
                throw;
            }
        }

        /// <summary>
        /// Initializes the scheduler using the system NUMA topology.
        /// </summary>
        public static void InitializeFromTopology()
        {
            Initialize(SchedulerConfig.FromTopology(false), SchedulerOptions.Default);
        }

        /// <summary>
        /// Initializes the scheduler using the system NUMA topology, optionally ignoring NUMA boundaries.
        /// </summary>
        /// <param name="ignoreNuma">true to merge all CPUs into a virtual NUMA node; false to respect NUMA nodes.</param>
        public static void InitializeFromTopology(bool ignoreNuma)
        {
            Initialize(SchedulerConfig.FromTopology(ignoreNuma), SchedulerOptions.Default);
        }

        /// <summary>
        /// Initializes the scheduler using the system NUMA topology, optionally ignoring NUMA boundaries.
        /// </summary>
        /// <param name="ignoreNuma">true to merge all CPUs into a virtual NUMA node; false to respect NUMA nodes.</param>
        /// <param name="options">Scheduler-wide options (memory pool settings, etc.).</param>
        public static void InitializeFromTopology(bool ignoreNuma, SchedulerOptions options)
        {
            Initialize(SchedulerConfig.FromTopology(ignoreNuma), options);
        }

        /// <summary>
        /// Gathers the system NUMA topology (nodes, distances, CPU characteristics).
        /// </summary>
        /// <returns>A snapshot of the system NUMA topology.</returns>
        public static NumaTopology GatherTopology()
        {
            NativeCalls native = CreateNativeCalls();
            return native.GatherTopology();
        }

        /// <summary>
        /// Posts a short task without capturing or flowing ExecutionContext (AsyncLocal/Culture/etc.).
        /// The callback executes on scheduler threads with no restored ambient context.
        /// Exceptions thrown by the callback are caught and silently ignored.
        /// </summary>
        /// <param name="callback">Callback to execute on a scheduler thread.</param>
        /// <param name="state">Optional state passed to the callback.</param>
        public static void Post(SendOrPostCallback callback, object? state)
        {
#if DEBUG
            Debug.Assert(IsInitializedDebug, "Scheduler.Initialize must be called before use.");
#endif

            NumaNode node = SelectNode();
            node.Post(callback, state);
        }

        /// <summary>
        /// Posts a long task without capturing or flowing ExecutionContext (AsyncLocal/Culture/etc.).
        /// The callback executes on scheduler threads with no restored ambient context.
        /// Exceptions thrown by the callback are caught and silently ignored.
        /// </summary>
        /// <param name="callback">Callback to execute on a scheduler thread.</param>
        /// <param name="state">Optional state passed to the callback.</param>
        public static void PostLong(SendOrPostCallback callback, object? state)
        {
#if DEBUG
            Debug.Assert(IsInitializedDebug, "Scheduler.Initialize must be called before use.");
#endif

            IReadOnlyList<NumaNode> nodes = _nodes!;
            int nodeCount = nodes.Count;

            if (nodeCount == 1)
            {
                nodes[0].PostLong(callback, state);
                return;
            }

            int index0 = Random.Shared.Next(nodeCount);
            int index1 = Random.Shared.Next(nodeCount - 1);

            if (index1 >= index0)
                index1++;

            NumaNode node0 = nodes[index0];
            NumaNode node1 = nodes[index1];

            if (node0.PendingLongTasks <= node1.PendingLongTasks)
                node0.PostLong(callback, state);
            else
                node1.PostLong(callback, state);
        }

        /// <summary>
        /// Returns a node-local timer that does not flow ExecutionContext into scheduler threads.
        /// Continuations resume via the current SynchronizationContext when awaited.
        /// </summary>
        /// <returns>A timer bound to the selected NUMA node.</returns>
        public static Timer GetTimer()
        {
#if DEBUG
            Debug.Assert(IsInitializedDebug, "Scheduler.Initialize must be called before use.");
#endif

            NumaNode node = SelectNode();
            return node.GetTimer();
        }

        /// <summary>
        /// Creates a delay without capturing ExecutionContext and resumes via the current SynchronizationContext.
        /// </summary>
        /// <param name="delay">Delay duration. Zero or negative delays complete synchronously.</param>
        /// <returns>A ValueTask that completes when the delay elapses.</returns>
        public static ValueTask Delay(TimeSpan delay)
        {
#if DEBUG
            Debug.Assert(IsInitializedDebug, "Scheduler.Initialize must be called before use.");
#endif

            NumaNode node = SelectNode();
            return node.Delay(delay);
        }

        internal static void Post(Task task, NumaTaskScheduler scheduler)
        {
            NumaNode node = SelectNode();
            node.Post(task, scheduler);
        }

        private static NativeCalls CreateNativeCalls()
        {
            if (OperatingSystem.IsWindows())
                return new WindowsNativeCalls();

            if (OperatingSystem.IsLinux())
                return new LinuxNativeCalls();

            throw new PlatformNotSupportedException("Only Windows and Linux are supported.");
        }

        private static NumaNode BuildNode(SchedulerNodeConfig config, NativeCalls native, CpuMemoryPoolConfig poolConfig)
        {
            CpuIdSet timingSet = config.TimingCpu;
            IReadOnlyList<CpuIdSet> workerSets = config.WorkerCpus;
            int workerCount = workerSets.Count;
            int totalCount = workerCount + 1;

            if (totalCount < 2)
                throw new InvalidOperationException("At least 2 CPU instances are required per NUMA node.");

            WorkerCpu[] queueCpus = new WorkerCpu[totalCount];
            NumaNode node = new NumaNode(queueCpus);

            TimingCpu timingCpu = new TimingCpu(node, native, timingSet, poolConfig);
            queueCpus[0] = timingCpu;

            for (int index = 0; index < workerCount; index++)
                queueCpus[index + 1] = new WorkerCpu(node, native, workerSets[index], poolConfig);

            for (int index = 0; index < queueCpus.Length; index++)
                queueCpus[index].QueueIndex = index;

            for (int index = 0; index < queueCpus.Length; index++)
                node.TaskQueue.BindCpu(index, queueCpus[index]);

            for (int index = 0; index < queueCpus.Length; index++)
                queueCpus[index].InitializeThread();

            node.TimingCpu = timingCpu;

            return node;
        }

        private static NumaNode SelectNode()
        {
            IReadOnlyList<NumaNode> nodes = _nodes!;
            int nodeCount = nodes.Count;

            if (nodeCount == 1)
                return nodes[0];

            int index0 = Random.Shared.Next(nodeCount);
            int index1 = Random.Shared.Next(nodeCount - 1);

            if (index1 >= index0)
                index1++;

            NumaNode node0 = nodes[index0];
            NumaNode node1 = nodes[index1];

            if (node0.PendingShortTasks <= node1.PendingShortTasks)
                return node0;

            return node1;
        }

    }
}
