using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace NumaScheduler
{
    public readonly struct LongTaskAwaitable
    {
        private readonly NumaNode _node;

        internal LongTaskAwaitable(NumaNode node)
        {
            _node = node;
        }

        public LongTaskAwaiter GetAwaiter()
        {
            return new LongTaskAwaiter(_node);
        }
    }

    public readonly struct LongTaskAwaiter : ICriticalNotifyCompletion
    {
        private static readonly SendOrPostCallback _invokeContinuation = static state =>
        {
            Action continuation = (Action)state!;
            continuation();
        };

        private readonly NumaNode _node;

        internal LongTaskAwaiter(NumaNode node)
        {
            _node = node;
        }

        public bool IsCompleted
        {
            get { return false; }
        }

        public void OnCompleted(Action continuation)
        {
            UnsafeOnCompleted(continuation);
        }

        public void UnsafeOnCompleted(Action continuation)
        {
            _node.PostLong(_invokeContinuation, continuation);
        }

        public void GetResult()
        {
        }
    }
}
