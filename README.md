# numa-scheduler

In hindsight, I probably should have called this project a "NUMA-aware ThreadPool". The implementation goes beyond a
custom `TaskScheduler`: it is a pinned-thread execution environment with its own scheduling, timers, and
`SynchronizationContext` integration.

### AI & Proof-of-Concept Disclaimer

This project (and this README) were created with the help of AI/LLMs.

This repository is a pure proof-of-concept. It explores an aggressive, NUMA-aware scheduling model and includes
components that are intentionally not general-purpose (for example: per-CPU memory pools with very large fixed-size
buffers). Most projects should *not* copy these ideas verbatim; they are primarily here to experiment, measure, and
reason about trade-offs.

### What This Project Is

`numa-scheduler` is an experimental, high-performance NUMA-aware thread pool / scheduler for C# targeting Windows and
Linux.

At a high level:

- It starts a static, process-wide scheduler (singleton) exactly once (`Scheduler.Initialize*`). There is no shutdown.
- Threads are bound to logical CPUs (CPU sets) and grouped into NUMA nodes.
- Each NUMA node has one dedicated *timing CPU* (short tasks + timers) and N *worker CPUs* (short + long tasks).
- Short tasks are the "normal" unit of work (posted callbacks and async continuations).
- Long tasks are queued separately and can be opted into explicitly (e.g. `await node.ToLongTask()`), then return to the
  short-task queue at the next `await`.
- `TaskScheduler` + `SynchronizationContext` integration is provided to make async/await practical.

### Why NUMA-awareness matters

On modern multi-socket / chiplet systems, the machine is not "uniform": core-to-core latency varies depending on where
those cores live (same locality vs. remote locality). `latency.png` shows the core-to-core latency (in nanoseconds) on
the benchmark system and highlights that some core pairs are significantly more expensive than others.

When a general-purpose thread pool freely migrates work across threads/cores, NUMA-sensitive workloads can end up paying
for remote cache transfers and remote memory access more often than necessary. A NUMA-aware scheduler (or a NUMA-aware
thread pool) tries to reduce that by pinning threads, keeping async continuations local where possible, and grouping
work by NUMA node.

![Core-to-core latency on the benchmark system (ns)](latency.png)

Non-goals / constraints (by design):

- No dedicated per-CPU work-stealing deques; worker CPUs pull from the node's queues (one short queue per CPU plus a
  node-wide long-task queue).
- No blocking waits on scheduler threads (`Wait`/`Result`/`GetAwaiter().GetResult()` can deadlock).
- `SynchronizationContext.Send` is intentionally not supported (non-blocking design).
- Each configured NUMA node must have at least two CPU instances (1 timing CPU + >= 1 worker CPU), otherwise
  initialization throws.
- The callback-based API (`Post`, `PostLong`, timers, delays) does **not** capture or flow `ExecutionContext`
  (AsyncLocal/Culture/etc.).
- For `Task`-based scheduling (`TaskScheduler` / `TaskFactory`), `ExecutionContext` is not stripped.
  - To prevent flow, create tasks under `ExecutionContext.SuppressFlow()` (for example from scheduler callbacks).
  - Tasks created externally may still carry `ExecutionContext` (expected/documented behavior).
- `NumaSynchronizationContext` must only be active on scheduler threads. Do not set it manually on other threads.

### Benchmarks

Benchmarks are hard. Microbenchmarks can exaggerate effects, and results depend heavily on firmware/BIOS settings, OS
versions, power management, virtualization, and the workload's memory-access pattern.

Some practical notes from my testing/experience:

- Bare metal with correct BIOS settings can behave excellent for NUMA workloads.
- VMs on VMware can work well for NUMA too.
- Proxmox (in my experience) can have major issues passing a correct NUMA topology through to VMs.
- These numbers were measured on bare-metal hardware: a dual AMD EPYC 9375F system.
- Linux `kernel.numa_balancing` did not produce a meaningful difference for these benchmarks.

### NUMA-aware (threads pinned to logical CPUs)

| Benchmark | .NET ThreadPool (avg) | NumaScheduler (avg) | Speedup |
|---|---:|---:|---:|
| Work (8 workers / 8 CPUs) | 9625.9 ms | 1540.4 ms | 6.25x |
| Timers (262,144 timers, 8 CPUs) | 9053.1 ms | 3185.4 ms | 2.84x |
| Memory pool (800,000,000 ops, 8 workers) | 426.9 ms | 448.0 ms | 0.95x |

### Ignoring NUMA (single virtual node)

| Benchmark | .NET ThreadPool (avg) | NumaScheduler (avg) | Speedup |
|---|---:|---:|---:|
| Work (8 workers / 8 CPUs) | 10256.9 ms | 3507.0 ms | 2.92x |
| Timers (262,144 timers, 8 CPUs) | 7846.4 ms | 7455.7 ms | 1.05x |
| Memory pool (800,000,000 ops, 8 workers) | 426.0 ms | 451.2 ms | 0.94x |

Why this scheduler *can* be more efficient (depending on the workload and configuration):

- No `ExecutionContext` capture/restore on the callback-based hot paths (less overhead; fewer hidden allocations).
- CPU affinity reduces migrations and can improve cache locality (especially for NUMA-heavy access patterns).
- A dedicated timing CPU + explicit short/long queues avoids some interference patterns common with mixed workloads.

### Usage Examples

### Initialize and inspect topology

```csharp
using System;
using NumaScheduler;

public static class Program
{
    public static void Main()
    {
        NumaTopology topology = Scheduler.GatherTopology();
        Console.WriteLine(topology);

        Scheduler.InitializeFromTopology(ignoreNuma: false);
    }
}
```

### Post short and long work (no ExecutionContext flow)

```csharp
using System;
using NumaScheduler;

public static class Examples
{
    public static void EnqueueWork()
    {
        Scheduler.Post(static state =>
        {
            Cpu cpu = Cpu.Current;
            Console.WriteLine($"Short task on CPU set size: {cpu.CpuSet.Count}.");
        }, state: null);

        Scheduler.PostLong(static state =>
        {
            Cpu cpu = Cpu.Current;
            Console.WriteLine($"Long task on CPU set size: {cpu.CpuSet.Count}.");
        }, state: null);
    }
}
```

### Switch an async method to the long-task queue

```csharp
using System;
using System.Threading.Tasks;
using NumaScheduler;

public static class Examples
{
    public static async Task DoMixedWorkAsync(NumaNode node)
    {
        // Run a continuation as a long task on this node.
        await node.ToLongTask();

        // CPU-heavy work here...

        // The next await resumes via the current SynchronizationContext (short-task queue).
        await node.Delay(TimeSpan.FromMilliseconds(1));
    }
}
```

### Timers and delays (timer fires are enqueued as short tasks)

```csharp
using System;
using System.Threading.Tasks;
using NumaScheduler;

public static class Examples
{
    public static async Task PeriodicAsync(NumaNode node)
    {
        using (Timer timer = node.GetTimer())
            while (await timer.Interval(TimeSpan.FromMilliseconds(10)))
            {
                // Runs as a short task on the node (can run on the timing CPU).
            }
    }
}
```

### TaskScheduler / TaskFactory (use SuppressFlow for "no flow")

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using NumaScheduler;

public static class Examples
{
    public static Task StartTaskWithoutFlow()
    {
        using (AsyncFlowControl flow = ExecutionContext.SuppressFlow())
        {
            return Scheduler.TaskFactory.StartNew(static () =>
            {
                // This task itself has no captured ExecutionContext.
            });
        }
    }
}
```
