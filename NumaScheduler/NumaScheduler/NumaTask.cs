using System.Threading;
using System.Threading.Tasks;

namespace NumaScheduler
{
    public readonly struct NumaTask
    {
        public readonly SendOrPostCallback? Callback;
        public readonly object? State;
        public readonly Task? ScheduledTask;
        public readonly NumaTaskScheduler? TaskScheduler;

        public NumaTask(SendOrPostCallback callback, object? state)
        {
            Callback = callback;
            State = state;
            ScheduledTask = null;
            TaskScheduler = null;
        }

        public NumaTask(Task task, NumaTaskScheduler scheduler)
        {
            Callback = null;
            State = null;
            ScheduledTask = task;
            TaskScheduler = scheduler;
        }
    }
}
