namespace NumaScheduler
{
    internal interface ITimerTarget
    {
        bool TryCreateTask(out NumaTask task);
    }
}
