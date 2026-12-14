namespace LiteMind.Client.Core;

/// <summary>
/// 线程安全的待显示日志有界缓冲区。
/// 生产者可任意快于 UI 消费者；容量满时丢弃最旧行并累计丢弃数，
/// 保证长时间循环任务中的待显示内存有固定上限。
/// </summary>
public sealed class BoundedLogBuffer
{
    private readonly object _sync = new();
    private readonly Queue<string> _pending = new();
    private readonly int _capacity;
    private int _dropped;

    public BoundedLogBuffer(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }
        _capacity = capacity;
    }

    public int PendingCount
    {
        get { lock (_sync) { return _pending.Count; } }
    }

    /// <summary>尚未通过 DrainTo 读取的累计丢弃行数。</summary>
    public int DroppedCount
    {
        get { lock (_sync) { return _dropped; } }
    }

    public void Add(string line)
    {
        lock (_sync)
        {
            if (_pending.Count >= _capacity)
            {
                _pending.Dequeue();
                _dropped++;
            }
            _pending.Enqueue(line);
        }
    }

    /// <summary>
    /// 按原顺序把当前全部待显示行转移到目标队列。
    /// 返回本次取出时一并带出的丢弃数；读取后内部丢弃计数清零。
    /// </summary>
    public int DrainTo(Queue<string> destination, out int drained)
    {
        lock (_sync)
        {
            drained = _pending.Count;
            while (_pending.Count > 0)
            {
                destination.Enqueue(_pending.Dequeue());
            }
            var dropped = _dropped;
            _dropped = 0;
            return dropped;
        }
    }
}
