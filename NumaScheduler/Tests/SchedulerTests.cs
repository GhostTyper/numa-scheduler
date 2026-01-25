using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NumaScheduler;

[assembly: DoNotParallelize]

namespace NumaScheduler.Tests
{
    [TestClass]
    public sealed class SchedulerTests
    {
        private static int _initialized;
        private NumaNode? _node;

        [TestInitialize]
        public void TestInitialize()
        {
            if (Interlocked.CompareExchange(ref _initialized, 1, 0) == 0)
            {
                CpuIdSet timingCpu = new CpuIdSet();
                CpuIdSet[] workerCpus = new CpuIdSet[7];

                for (int index = 0; index < workerCpus.Length; index++)
                    workerCpus[index] = new CpuIdSet();

                SchedulerNodeConfig node = new SchedulerNodeConfig(timingCpu, workerCpus);
                List<SchedulerNodeConfig> nodes = new List<SchedulerNodeConfig>(1);
                nodes.Add(node);

                SchedulerConfig config = SchedulerConfig.FromNodes(nodes);
                Scheduler.Initialize(config);
            }

            _node = Scheduler.Nodes[0];
        }

        [TestCleanup]
        public void TestCleanup()
        {
            _node = null;
        }

        [TestMethod]
        public void Scheduler_StartsEightTasksWithinWindow()
        {
            int taskCount = 8;
            long[] startTicks = new long[taskCount];
            CountdownEvent started = new CountdownEvent(taskCount);
            CountdownEvent completed = new CountdownEvent(taskCount);
            long baseTicks = Stopwatch.GetTimestamp();

            for (int index = 0; index < taskCount; index++)
            {
                int taskIndex = index;
                Scheduler.Post(state =>
                {
                    long tick = Stopwatch.GetTimestamp();
                    startTicks[taskIndex] = tick;

                    double ms = (tick - baseTicks) * 1000.0 / Stopwatch.Frequency;
                    Console.WriteLine($"Task {taskIndex} started at {ms:0.000} ms");

                    started.Signal();
                    Thread.Sleep(1000);
                    completed.Signal();
                }, null);
            }

            if (!started.Wait(TimeSpan.FromSeconds(2)))
                Assert.Fail("Tasks did not start within 2 seconds.");

            long minTick = long.MaxValue;
            long maxTick = 0;

            for (int index = 0; index < taskCount; index++)
            {
                long tick = startTicks[index];
                if (tick == 0)
                    Assert.Fail($"Task {index} did not record a start time.");

                if (tick < minTick)
                    minTick = tick;

                if (tick > maxTick)
                    maxTick = tick;
            }

            double spreadMs = (maxTick - minTick) * 1000.0 / Stopwatch.Frequency;
            if (spreadMs > 50.0)
                Assert.Fail($"Start time spread was {spreadMs:0.000} ms.");

            if (!completed.Wait(TimeSpan.FromSeconds(5)))
                Assert.Fail("Tasks did not complete within 5 seconds.");
        }


        [TestMethod]
        public void TimerInterval_ThrowsOnZeroOrNegativeInterval()
        {
            NumaNode node = _node ?? throw new InvalidOperationException("Scheduler node not initialized.");
            NumaScheduler.Timer timer = node.GetTimer();

            try
            {
                try
                {
                    _ = timer.Interval(TimeSpan.Zero);
                    Assert.Fail("Expected ArgumentOutOfRangeException for zero interval.");
                }
                catch (ArgumentOutOfRangeException)
                {
                }

                try
                {
                    _ = timer.Interval(TimeSpan.FromMilliseconds(-1));
                    Assert.Fail("Expected ArgumentOutOfRangeException for negative interval.");
                }
                catch (ArgumentOutOfRangeException)
                {
                }
            }
            finally
            {
                timer.Dispose();
            }
        }

        [TestMethod]
        public void TimerInterval_ThrowsWhenPendingIntervalExists()
        {
            NumaNode node = _node ?? throw new InvalidOperationException("Scheduler node not initialized.");
            NumaScheduler.Timer timer = node.GetTimer();
            TimeSpan period = TimeSpan.FromSeconds(5);

            try
            {
                ValueTask<bool> pending = timer.Interval(period);
                try
                {
                    _ = timer.Interval(period);
                    Assert.Fail("Expected InvalidOperationException for pending interval.");
                }
                catch (InvalidOperationException)
                {
                }

                _ = pending;
            }
            finally
            {
                timer.Dispose();
            }
        }

        [TestMethod]
        public async Task Delay_ZeroOrNegativeReturnsCompleted()
        {
            NumaNode node = _node ?? throw new InvalidOperationException("Scheduler node not initialized.");

            ValueTask zero = node.Delay(TimeSpan.Zero);
            ValueTask negative = node.Delay(TimeSpan.FromMilliseconds(-1));

            await zero;
            await negative;
        }


        [TestMethod]
        public async Task LongTaskAwaitable_QueuesLongThenShort()
        {
            NumaNode node = _node ?? throw new InvalidOperationException("Scheduler node not initialized.");

            TaskCompletionSource<bool> completed = new TaskCompletionSource<bool>();
            TaskCompletionSource<string?> error = new TaskCompletionSource<string?>();

            Scheduler.Post(async state =>
            {
                string? message = null;

                try
                {
                    if (Cpu.Current.IsLongRunning)
                        message = "Expected short-running before ToLongTask.";

                    await node.ToLongTask();

                    if (!Cpu.Current.IsLongRunning && message is null)
                        message = "Expected long-running after ToLongTask.";

                    await Task.Yield();

                    if (Cpu.Current.IsLongRunning && message is null)
                        message = "Expected short-running after Task.Yield.";
                }
                catch (Exception ex)
                {
                    message = ex.ToString();
                }

                error.TrySetResult(message);
                completed.TrySetResult(true);
            }, null);

            bool done = await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if (!done)
                Assert.Fail("Long/short status check did not complete.");

            if (await error.Task is string failure)
                Assert.Fail(failure);
        }

        [TestMethod]
        public async Task Timer_DisposeReturnsFalseForPendingInterval()
        {
            NumaNode node = _node ?? throw new InvalidOperationException("Scheduler node not initialized.");
            NumaScheduler.Timer timer = node.GetTimer();

            ValueTask<bool> pending = timer.Interval(TimeSpan.FromSeconds(5));
            timer.Dispose();

            bool result = await pending;
            if (result)
                Assert.Fail("Expected false after timer disposal.");
        }

        [TestMethod]
        public void Timer_DisposeIsIdempotent()
        {
            NumaNode node = _node ?? throw new InvalidOperationException("Scheduler node not initialized.");
            NumaScheduler.Timer timer = node.GetTimer();

            timer.Dispose();
            timer.Dispose();
        }

        [TestMethod]
        public async Task Timer_DisposeThenIntervalReturnsFalse()
        {
            NumaNode node = _node ?? throw new InvalidOperationException("Scheduler node not initialized.");
            NumaScheduler.Timer timer = node.GetTimer();

            timer.Dispose();

            if (await timer.Interval(TimeSpan.FromMilliseconds(1)))
                Assert.Fail("Expected false after timer disposal.");
        }

        [TestMethod]
        public async Task Timer_IntervalCanBeRescheduledAfterCompletion()
        {
            NumaNode node = _node ?? throw new InvalidOperationException("Scheduler node not initialized.");
            NumaScheduler.Timer timer = node.GetTimer();
            TimeSpan period = TimeSpan.FromMilliseconds(10);

            try
            {
                if (!await timer.Interval(period).AsTask().WaitAsync(TimeSpan.FromSeconds(2)))
                    Assert.Fail("Expected first timer tick to return true.");

                if (!await timer.Interval(period).AsTask().WaitAsync(TimeSpan.FromSeconds(2)))
                    Assert.Fail("Expected second timer tick to return true.");
            }
            finally
            {
                timer.Dispose();
            }
        }

        [TestMethod]
        public async Task Timer_OverdueIntervalFiresImmediately()
        {
            NumaNode node = _node ?? throw new InvalidOperationException("Scheduler node not initialized.");
            NumaScheduler.Timer timer = node.GetTimer();
            TimeSpan period = TimeSpan.FromMilliseconds(500);

            try
            {
                if (!await timer.Interval(period).AsTask().WaitAsync(TimeSpan.FromSeconds(2)))
                    Assert.Fail("Expected first timer tick to return true.");

                Thread.Sleep(TimeSpan.FromSeconds(2));

                long start = Stopwatch.GetTimestamp();
                if (!await timer.Interval(period).AsTask().WaitAsync(TimeSpan.FromSeconds(2)))
                    Assert.Fail("Expected overdue timer tick to return true.");

                double elapsedMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs > 300.0)
                    Assert.Fail($"Expected overdue timer tick to fire quickly, took {elapsedMs:0.0} ms.");
            }
            finally
            {
                timer.Dispose();
            }
        }


    }
}
