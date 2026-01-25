// #define BENCH_TWO_NODES

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NumaScheduler;

namespace Benchmark
{
    internal static class Program
    {
        private const int SchedulerCpuCount = 8;
        private const int ThreadPoolCpuCount = 8;

        private const int RootTasks = 1024;
        private const int MidTasksPerRoot = 256;
        private const int LeafTasksPerMid = 16;
        private const int WarmupRuns = 8;
        private const int MeasuredRuns = 16;
        private const int TimerCount = 262144;
        private const int TimerTicks = 16;
        private const int TimerIntervalMs = 50;
        private const int MemoryBufferSize = 65536;
        private const int MemoryIterationsPerWorker = 100000000;
        private const int MemoryWorkerCount = 8;

        private static readonly TimeSpan TimerInterval = TimeSpan.FromMilliseconds(TimerIntervalMs);

        private static readonly SendOrPostCallback RootSend = RootWorkItem;
        private static readonly SendOrPostCallback MidSend = MidWorkItem;
        private static readonly SendOrPostCallback LeafSend = LeafWorkItem;

        private static readonly WaitCallback RootWait = RootWorkItem;
        private static readonly WaitCallback MidWait = MidWorkItem;
        private static readonly WaitCallback LeafWait = LeafWorkItem;
        private static int _benchmarkNodeCursor;

        private static void Main(string[] args)
        {
            SchedulerConfig config;
            int schedulerCpuCount;

#if BENCH_TWO_NODES
            schedulerCpuCount = SchedulerCpuCount;

            CpuIdSet timingCpu0 = new CpuIdSet(28);
            CpuIdSet[] workerCpus0 = new CpuIdSet[3];
            workerCpus0[0] = new CpuIdSet(29);
            workerCpus0[1] = new CpuIdSet(30);
            workerCpus0[2] = new CpuIdSet(31);

            CpuIdSet timingCpu1 = new CpuIdSet(60);
            CpuIdSet[] workerCpus1 = new CpuIdSet[3];
            workerCpus1[0] = new CpuIdSet(61);
            workerCpus1[1] = new CpuIdSet(62);
            workerCpus1[2] = new CpuIdSet(63);

            SchedulerNodeConfig node0 = new SchedulerNodeConfig(timingCpu0, workerCpus0);
            SchedulerNodeConfig node1 = new SchedulerNodeConfig(timingCpu1, workerCpus1);

            List<SchedulerNodeConfig> nodes = new List<SchedulerNodeConfig>(2);
            nodes.Add(node0);
            nodes.Add(node1);

            config = SchedulerConfig.FromNodes(nodes);
#else
            schedulerCpuCount = SchedulerCpuCount;

            CpuIdSet timingCpu = new CpuIdSet();
            CpuIdSet[] workerCpus = new CpuIdSet[schedulerCpuCount - 1];

            for (int index = 0; index < workerCpus.Length; index++)
                workerCpus[index] = new CpuIdSet();

            SchedulerNodeConfig node = new SchedulerNodeConfig(timingCpu, workerCpus);
            List<SchedulerNodeConfig> nodes = new List<SchedulerNodeConfig>(1);
            nodes.Add(node);
            config = SchedulerConfig.FromNodes(nodes);
#endif

            int threadPoolCpuCount = ThreadPoolCpuCount;
            int minIo;
            int maxIo;

            ThreadPool.GetMinThreads(out _, out minIo);
            ThreadPool.GetMaxThreads(out _, out maxIo);

            if (!ThreadPool.SetMinThreads(threadPoolCpuCount, minIo) || !ThreadPool.SetMaxThreads(threadPoolCpuCount, maxIo))
                throw new InvalidOperationException($"Unable to set ThreadPool worker threads to {threadPoolCpuCount}.");

            Console.WriteLine();
            Console.WriteLine("==== ThreadPool vs NumaScheduler ====");

            RunBenchmark($"ThreadPool ({threadPoolCpuCount} workers)", EnqueueThreadPool);

            Scheduler.Initialize(config);

            RunBenchmark($"NumaScheduler ({schedulerCpuCount} CPUs)", EnqueueScheduler);

            RunTimerBenchmarks(schedulerCpuCount);
            RunMemoryBenchmarks(MemoryWorkerCount);
        }

        private static void RunBenchmark(string name, EnqueueDelegate enqueue)
        {
            long totalTasks = RootTasks + (long)RootTasks * MidTasksPerRoot + (long)RootTasks * MidTasksPerRoot * LeafTasksPerMid;
            Console.WriteLine(name);

            for (int warmup = 0; warmup < WarmupRuns; warmup++)
                ExecuteWorkload(enqueue, totalTasks, out long _);

            double totalMs = 0;
            for (int run = 1; run <= MeasuredRuns; run++)
            {
                double elapsedMs = ExecuteWorkload(enqueue, totalTasks, out long leafExecuted);
                totalMs += elapsedMs;
                Console.WriteLine($"  Run {run}: {elapsedMs:0.0} ms, leaf={leafExecuted}");
            }

            double average = totalMs / MeasuredRuns;
            Console.WriteLine($"  Avg: {average:0.0} ms");
        }

        private static void RunMemoryBenchmarks(int workerCount)
        {
            Console.WriteLine();
            Console.WriteLine("==== Memory Pool Benchmark ====");

            RunMemoryBenchmark($"ArrayPool ({workerCount} workers)", workerCount, ExecuteMemoryWorkloadThreadPool);
            RunMemoryBenchmark($"Scheduler Pool ({workerCount} workers)", workerCount, ExecuteMemoryWorkloadScheduler);
        }

        private static void RunMemoryBenchmark(string name, int workerCount, MemoryRunDelegate run)
        {
            Console.WriteLine(name);

            for (int warmup = 0; warmup < WarmupRuns; warmup++)
                ExecuteMemoryWorkload(run, workerCount, MemoryIterationsPerWorker, out long _);

            double totalMs = 0;
            for (int runIndex = 1; runIndex <= MeasuredRuns; runIndex++)
            {
                double elapsedMs = ExecuteMemoryWorkload(run, workerCount, MemoryIterationsPerWorker, out long operations);
                totalMs += elapsedMs;
                Console.WriteLine($"  Run {runIndex}: {elapsedMs:0.0} ms, ops={operations}");
            }

            double average = totalMs / MeasuredRuns;
            Console.WriteLine($"  Avg: {average:0.0} ms");
        }

        private static double ExecuteMemoryWorkload(MemoryRunDelegate run, int workerCount, int iterationsPerWorker, out long operations)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Stopwatch stopwatch = Stopwatch.StartNew();
            operations = run(workerCount, iterationsPerWorker);
            stopwatch.Stop();

            return stopwatch.Elapsed.TotalMilliseconds;
        }

        private static long ExecuteMemoryWorkloadThreadPool(int workerCount, int iterationsPerWorker)
        {
            ManualResetEventSlim done = new ManualResetEventSlim(false);
            MemoryBenchContext context = new MemoryBenchContext(iterationsPerWorker, workerCount, done);

            for (int index = 0; index < workerCount; index++)
                ThreadPool.UnsafeQueueUserWorkItem(MemoryThreadPoolWork, context);

            done.Wait();
            done.Dispose();
            return context.CompletedOps;
        }

        private static long ExecuteMemoryWorkloadScheduler(int workerCount, int iterationsPerWorker)
        {
            ManualResetEventSlim done = new ManualResetEventSlim(false);
            MemoryBenchContext context = new MemoryBenchContext(iterationsPerWorker, workerCount, done);

            for (int index = 0; index < workerCount; index++)
                SelectBenchmarkNode().Post(MemorySchedulerWork, context);

            done.Wait();
            done.Dispose();
            return context.CompletedOps;
        }

        private static void MemoryThreadPoolWork(object? state)
        {
            MemoryBenchContext context = (MemoryBenchContext)state!;
            SpinWait spin = new SpinWait();

            if (Interlocked.Increment(ref context.ReadyWorkers) == context.TotalWorkers)
                Volatile.Write(ref context.StartSignal, 1);

            while (Volatile.Read(ref context.StartSignal) == 0)
                spin.SpinOnce();

            for (int index = 0; index < context.Iterations; index++)
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(MemoryBufferSize);
                ArrayPool<byte>.Shared.Return(buffer, false);
            }

            Interlocked.Add(ref context.CompletedOps, context.Iterations);
            if (Interlocked.Decrement(ref context.RemainingWorkers) == 0)
                context.Done.Set();
        }

        private static void MemorySchedulerWork(object? state)
        {
            MemoryBenchContext context = (MemoryBenchContext)state!;
            Cpu cpu = Cpu.Current;
            SpinWait spin = new SpinWait();

            if (Interlocked.Increment(ref context.ReadyWorkers) == context.TotalWorkers)
                Volatile.Write(ref context.StartSignal, 1);

            while (Volatile.Read(ref context.StartSignal) == 0)
                spin.SpinOnce();

            for (int index = 0; index < context.Iterations; index++)
            {
                byte[] buffer = cpu.RentMemory64K();
                cpu.ReturnMemory64K(buffer);
            }

            Interlocked.Add(ref context.CompletedOps, context.Iterations);
            if (Interlocked.Decrement(ref context.RemainingWorkers) == 0)
                context.Done.Set();
        }

        private static void RunTimerBenchmarks(int schedulerCpuCount)
        {
            Console.WriteLine();
            Console.WriteLine("==== Timer Benchmark ====");

            RunTimerBenchmark($"ThreadPool Timers ({TimerCount} timers)", RunThreadPoolTimers);
            RunTimerBenchmark($"NumaScheduler Timers ({TimerCount} timers, {schedulerCpuCount} CPUs)", RunSchedulerTimers);
        }

        private static void RunTimerBenchmark(string name, TimerRunDelegate run)
        {
            Console.WriteLine(name);

            for (int warmup = 0; warmup < WarmupRuns; warmup++)
                ExecuteTimerWorkload(run, out long _);

            double totalMs = 0;
            for (int runIndex = 1; runIndex <= MeasuredRuns; runIndex++)
            {
                double elapsedMs = ExecuteTimerWorkload(run, out long leafExecuted);
                totalMs += elapsedMs;
                Console.WriteLine($"  Run {runIndex}: {elapsedMs:0.0} ms, leaf={leafExecuted}");
            }

            double average = totalMs / MeasuredRuns;
            Console.WriteLine($"  Avg: {average:0.0} ms");
        }

        private static double ExecuteTimerWorkload(TimerRunDelegate run, out long leafExecuted)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            Stopwatch stopwatch = Stopwatch.StartNew();
            leafExecuted = run();
            stopwatch.Stop();

            return stopwatch.Elapsed.TotalMilliseconds;
        }

        private static long RunThreadPoolTimers()
        {
            ManualResetEventSlim done = new ManualResetEventSlim(false);
            ThreadPoolTimerGroup group = new ThreadPoolTimerGroup(TimerCount, done);
            System.Threading.Timer[] timers = new System.Threading.Timer[TimerCount];

            for (int index = 0; index < TimerCount; index++)
            {
                ThreadPoolTimerState state = new ThreadPoolTimerState(TimerTicks, group);
                System.Threading.Timer timer = new System.Threading.Timer(ThreadPoolTimerTick, state, TimerIntervalMs, Timeout.Infinite);
                state.Timer = timer;
                timers[index] = timer;
            }

            done.Wait();

            for (int index = 0; index < timers.Length; index++)
            {
                System.Threading.Timer timer = timers[index];
                timer.Dispose();
            }

            done.Dispose();
            return group.LeafExecuted;
        }

        private static long RunSchedulerTimers()
        {
            ManualResetEventSlim done = new ManualResetEventSlim(false);
            SchedulerTimerGroup group = new SchedulerTimerGroup(TimerCount, done);

            for (int index = 0; index < TimerCount; index++)
            {
                NumaNode node = SelectBenchmarkNode();
                SchedulerTimerState state = new SchedulerTimerState(node, group);
                Task<Task> task = Scheduler.TaskFactory.StartNew(StartSchedulerTimerAsync, state, CancellationToken.None, TaskCreationOptions.DenyChildAttach, Scheduler.TaskScheduler);
                task.Unwrap();
            }

            done.Wait();
            done.Dispose();
            return group.LeafExecuted;
        }

        private static Task StartSchedulerTimerAsync(object? state)
        {
            SchedulerTimerState timerState = (SchedulerTimerState)state!;
            return RunSchedulerTimerLoopAsync(timerState.Node, timerState.Group);
        }

        private static async Task RunSchedulerTimerLoopAsync(NumaNode node, SchedulerTimerGroup group)
        {
            NumaScheduler.Timer timer = node.GetTimer();

            try
            {
                for (int index = 0; index < TimerTicks; index++)
                {
                    bool fired = await timer.Interval(TimerInterval);
                    if (!fired)
                        return;

                    Interlocked.Increment(ref group.LeafExecuted);
                }
            }
            finally
            {
                timer.Dispose();
                if (Interlocked.Decrement(ref group.RemainingTimers) == 0)
                    group.Done.Set();
            }
        }

        private static double ExecuteWorkload(EnqueueDelegate enqueue, long totalTasks, out long leafExecuted)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            ManualResetEventSlim done = new ManualResetEventSlim(false);
            BenchmarkContext context = new BenchmarkContext(MidTasksPerRoot, LeafTasksPerMid, totalTasks, enqueue, done);

            Stopwatch stopwatch = Stopwatch.StartNew();

            for (int index = 0; index < RootTasks; index++)
                enqueue(WorkStage.Root, context);

            done.Wait();
            stopwatch.Stop();

            leafExecuted = context.LeafExecuted;
            return stopwatch.Elapsed.TotalMilliseconds;
        }

        private static void RootWorkItem(object? state)
        {
            BenchmarkContext context = (BenchmarkContext)state!;

            for (int index = 0; index < context.MidTasksPerRoot; index++)
                context.Enqueue(WorkStage.Mid, context);

            SignalDone(context);
        }

        private static void MidWorkItem(object? state)
        {
            BenchmarkContext context = (BenchmarkContext)state!;

            for (int index = 0; index < context.LeafTasksPerMid; index++)
                context.Enqueue(WorkStage.Leaf, context);

            SignalDone(context);
        }

        private static void LeafWorkItem(object? state)
        {
            BenchmarkContext context = (BenchmarkContext)state!;
            Interlocked.Increment(ref context.LeafExecuted);
            SignalDone(context);
        }

        private static void SignalDone(BenchmarkContext context)
        {
            if (Interlocked.Decrement(ref context.Remaining) == 0)
                context.Done.Set();
        }

        private static void EnqueueScheduler(WorkStage stage, BenchmarkContext context)
        {
            SendOrPostCallback callback = stage == WorkStage.Root ? RootSend : stage == WorkStage.Mid ? MidSend : LeafSend;
            SelectBenchmarkNode().Post(callback, context);
        }

        private static void EnqueueThreadPool(WorkStage stage, BenchmarkContext context)
        {
            WaitCallback callback = stage == WorkStage.Root ? RootWait : stage == WorkStage.Mid ? MidWait : LeafWait;
            ThreadPool.UnsafeQueueUserWorkItem(callback, context);
        }

        private static void ThreadPoolTimerTick(object? state)
        {
            ThreadPoolTimerState timerState = (ThreadPoolTimerState)state!;
            int remaining = Interlocked.Decrement(ref timerState.RemainingTicks);
            if (remaining < 0)
                return;

            Interlocked.Increment(ref timerState.Group.LeafExecuted);

            System.Threading.Timer? timer = timerState.Timer;
            if (timer is null)
                return;

            if (remaining == 0)
            {
                timer.Dispose();
                if (Interlocked.Decrement(ref timerState.Group.RemainingTimers) == 0)
                    timerState.Group.Done.Set();
                return;
            }

            timer.Change(TimerIntervalMs, Timeout.Infinite);
        }

        private static NumaNode SelectBenchmarkNode()
        {
            IReadOnlyList<NumaNode> nodes = Scheduler.Nodes;
            int nodeCount = nodes.Count;

            if (nodeCount == 1)
                return nodes[0];

            int index = Interlocked.Increment(ref _benchmarkNodeCursor);

            if (nodeCount == 2)
                return (index & 1) == 0 ? nodes[0] : nodes[1];

            int slot = index % nodeCount;
            if (slot < 0)
                slot += nodeCount;

            return nodes[slot];
        }

        private enum WorkStage
        {
            Root,
            Mid,
            Leaf
        }

        private sealed class BenchmarkContext
        {
            public readonly int MidTasksPerRoot;
            public readonly int LeafTasksPerMid;
            public readonly ManualResetEventSlim Done;
            public readonly EnqueueDelegate Enqueue;
            public long Remaining;
            public long LeafExecuted;

            public BenchmarkContext(int midTasksPerRoot, int leafTasksPerMid, long totalTasks, EnqueueDelegate enqueue, ManualResetEventSlim done)
            {
                MidTasksPerRoot = midTasksPerRoot;
                LeafTasksPerMid = leafTasksPerMid;
                Remaining = totalTasks;
                Enqueue = enqueue;
                Done = done;
                LeafExecuted = 0;
            }
        }

        private delegate void EnqueueDelegate(WorkStage stage, BenchmarkContext context);
        private delegate long MemoryRunDelegate(int workerCount, int iterationsPerWorker);

        private sealed class MemoryBenchContext
        {
            public readonly int Iterations;
            public readonly int TotalWorkers;
            public readonly ManualResetEventSlim Done;
            public int RemainingWorkers;
            public long CompletedOps;
            public int ReadyWorkers;
            public int StartSignal;

            public MemoryBenchContext(int iterations, int totalWorkers, ManualResetEventSlim done)
            {
                Iterations = iterations;
                TotalWorkers = totalWorkers;
                Done = done;
                RemainingWorkers = totalWorkers;
                CompletedOps = 0;
                ReadyWorkers = 0;
                StartSignal = 0;
            }
        }

        private sealed class ThreadPoolTimerGroup
        {
            public readonly ManualResetEventSlim Done;
            public int RemainingTimers;
            public long LeafExecuted;

            public ThreadPoolTimerGroup(int totalTimers, ManualResetEventSlim done)
            {
                Done = done;
                RemainingTimers = totalTimers;
                LeafExecuted = 0;
            }
        }

        private sealed class ThreadPoolTimerState
        {
            public readonly ThreadPoolTimerGroup Group;
            public int RemainingTicks;
            public System.Threading.Timer? Timer;

            public ThreadPoolTimerState(int remainingTicks, ThreadPoolTimerGroup group)
            {
                Group = group;
                RemainingTicks = remainingTicks;
                Timer = null;
            }
        }

        private sealed class SchedulerTimerGroup
        {
            public readonly ManualResetEventSlim Done;
            public int RemainingTimers;
            public long LeafExecuted;

            public SchedulerTimerGroup(int totalTimers, ManualResetEventSlim done)
            {
                Done = done;
                RemainingTimers = totalTimers;
                LeafExecuted = 0;
            }
        }

        private sealed class SchedulerTimerState
        {
            public readonly NumaNode Node;
            public readonly SchedulerTimerGroup Group;

            public SchedulerTimerState(NumaNode node, SchedulerTimerGroup group)
            {
                Node = node;
                Group = group;
            }
        }

        private delegate long TimerRunDelegate();
    }
}
