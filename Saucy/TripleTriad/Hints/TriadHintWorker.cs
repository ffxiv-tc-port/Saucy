using System;
using System.Threading.Tasks;
namespace Saucy.TripleTriad.Hints;

/// <summary>
/// 提示用的背景求解器：同時最多一件在跑，只留最新的一件；<see cref="Invalidate"/> 或新的 <see cref="Submit"/> 之後，舊工作的結果一律丟掉。
/// 工作在執行緒池上跑，只准碰交給它的複本（不碰原生指標、遊戲狀態、設定與服務）；例外在這裡接住，
/// 和結果一樣由框架執行緒用 <see cref="TryTake"/> 取走。
/// </summary>
internal sealed class TriadHintWorker<TResult> where TResult : class
{
    private readonly object sync = new();
    private HintJob? pending;
    private TResult? result;
    private Exception? error;
    private bool running;
    private volatile int generation;

    internal sealed class HintJob(TriadHintWorker<TResult> owner, int generation, Action<HintJob> work)
    {
        internal readonly int Generation = generation;
        internal readonly Action<HintJob> Work = work;

        public bool IsStale => owner.generation != Generation;

        /// <summary>可以呼叫多次（先交出牌、再補對手落點）；過期的工作呼叫沒有效果。</summary>
        public void Publish(TResult value)
        {
            lock (owner.sync)
            {
                if (!IsStale)
                {
                    owner.result = value;
                }
            }
        }
    }

    /// <summary>目前這一代的工作還沒跑完。</summary>
    public bool IsBusy { get; private set; }

    public void Submit(Action<HintJob> work)
    {
        lock (sync)
        {
            Invalidate();
            pending = new(this, generation, work);
            IsBusy = true;
            if (running)
            {
                return;
            }

            running = true;
        }

        _ = Task.Run(Loop);
    }

    public void Invalidate()
    {
        lock (sync)
        {
            generation++;
            pending = null;
            result = null;
            error = null;
            IsBusy = false;
        }
    }

    public bool TryTake(out TResult? value, out Exception? failure)
    {
        lock (sync)
        {
            (value, failure) = (result, error);
            result = null;
            error = null;
            return value != null || failure != null;
        }
    }

    private void Loop()
    {
        while (true)
        {
            HintJob job;
            lock (sync)
            {
                if (pending == null)
                {
                    running = false;
                    return;
                }

                job = pending;
                pending = null;
            }

            Exception? failure = null;
            try
            {
                job.Work(job);
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            lock (sync)
            {
                if (!job.IsStale)
                {
                    error = failure;
                    IsBusy = false;
                }
            }
        }
    }
}
