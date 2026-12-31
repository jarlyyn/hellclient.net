using Hellclient.World.Types;

namespace Hellclient.World.Infras.Components;

public class Queue
{
    private readonly object _timerLock = new();
    private bool _closed;
    public bool Pending { get; set; } = false;
    public List<Command> List { get; set; } = new();

    public PeriodicTimer? Timer { get; set; }

    public void StartTimer(TimeSpan interval, Action callback)
    {
        lock (_timerLock)
        {
            if (_closed || Timer != null)
            {
                return;
            }
            var timer = new PeriodicTimer(interval);
            Timer = timer;
            Task.Run(async () =>
            {
                while (await timer.WaitForNextTickAsync())
                {
                    callback();
                }
            });
        }
    }
    public void StopTimer()
    {
        lock (_timerLock)
        {
            Timer?.Dispose();
            Timer = null;
        }
    }

    public void Close()
    {
        lock (_timerLock)
        {
            _closed = true;
            Timer?.Dispose();
            Timer = null;
        }
    }
}
