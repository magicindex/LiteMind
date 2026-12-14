using System.Threading.Channels;

namespace LiteMind.Client.Core;

public sealed class ExecutionLogEntry
{
    public int Seq { get; set; }
    public DateTime Time { get; set; }
    public string Message { get; set; } = "";
}

/// <summary>后台批量上报单次执行，上传失败不会向任务执行方抛出。</summary>
public sealed class ExecutionReporter : IDisposable, IAsyncDisposable
{
    private const int BatchSize = 50;
    private const int MaxLogCount = 10000;
    private const int MaxMessageLength = 4000;
    private const int MaxAttempts = 3;
    private static readonly TimeSpan BatchInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FinishWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FinishAckGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DisposeWait = TimeSpan.FromSeconds(1);

    private readonly ServerClient _serverClient;
    private readonly string _projectId;
    private readonly string? _assignmentId;
    private readonly string _source;
    private readonly int _loops;
    private readonly Channel<ExecutionLogEntry?> _queue = Channel.CreateUnbounded<ExecutionLogEntry?>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false
    });
    private readonly CancellationTokenSource _workerCts = new();
    private readonly Task _worker;
    private readonly object _sync = new();
    private int _sequence;
    private bool _finishQueued;
    private bool _disposed;
    private string _finishStatus = "";
    private string? _finishError;
    private int _diagnosticSent;

    /// <summary>仅发送一次本地告警，调用方不应在回调中再次写入执行日志。</summary>
    public event Action<string>? Diagnostic;

    public string ExecutionId { get; } = Guid.NewGuid().ToString("N");

    public ExecutionReporter(ServerClient serverClient, string projectId, string? assignmentId, string source, int loops)
    {
        _serverClient = serverClient ?? throw new ArgumentNullException(nameof(serverClient));
        _projectId = projectId;
        _assignmentId = assignmentId;
        _source = source;
        _loops = loops;
        _worker = Task.Run(RunAsync);
    }

    /// <summary>只写入内存队列，不等待网络；完成或丢弃后不再接受日志。</summary>
    public void Log(string message)
    {
        lock (_sync)
        {
            if (_disposed || _finishQueued || _sequence >= MaxLogCount)
            {
                if (!_disposed && !_finishQueued && _sequence >= MaxLogCount)
                {
                    ReportDiagnostic("单次执行日志已达 10000 条，后续日志将被丢弃。");
                }
                return;
            }

            var text = message ?? "";
            if (text.Length > MaxMessageLength)
            {
                text = text.Substring(0, MaxMessageLength);
            }
            var entry = new ExecutionLogEntry
            {
                Seq = ++_sequence,
                Time = DateTime.UtcNow,
                Message = text
            };
            _queue.Writer.TryWrite(entry);
        }
    }

    /// <summary>首次调用确定完成状态并刷新剩余日志，后续调用只等待同一个后台任务。</summary>
    public async Task FinishAsync(string status, string? error)
    {
        lock (_sync)
        {
            if (!_disposed && !_finishQueued)
            {
                _finishQueued = true;
                _finishStatus = status;
                _finishError = error;
                _queue.Writer.TryWrite(null);
                _queue.Writer.TryComplete();
            }
        }

        await WaitForFinishAsync();
    }

    private async Task RunAsync()
    {
        try
        {
            // PUT 创建接口可幂等重试，后台启动时不依赖任务运行令牌。
            await SendWithRetryAsync("创建执行记录", ct =>
                _serverClient.StartExecutionAsync(ExecutionId, _projectId, _assignmentId, _source, _loops, ct));

            while (true)
            {
                var first = await _queue.Reader.ReadAsync(_workerCts.Token);
                if (first is null)
                {
                    await SendFinishAsync();
                    return;
                }

                var batch = new List<ExecutionLogEntry>(BatchSize) { first };
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_workerCts.Token))
                {
                    timeoutCts.CancelAfter(BatchInterval);
                    try
                    {
                        while (batch.Count < BatchSize)
                        {
                            var entry = await _queue.Reader.ReadAsync(timeoutCts.Token);
                            if (entry is null)
                            {
                                await SendBatchAsync(batch);
                                await SendFinishAsync();
                                return;
                            }
                            batch.Add(entry);
                        }
                    }
                    catch (OperationCanceledException) when (!_workerCts.IsCancellationRequested)
                    {
                        // 批量窗口到期，发送当前不足 50 条的日志。
                    }
                }

                await SendBatchAsync(batch);
            }
        }
        catch (OperationCanceledException) when (_workerCts.IsCancellationRequested)
        {
            // 收尾超时或释放对象时取消上传。
        }
        catch (ChannelClosedException)
        {
            // 未调用 Finish 就释放对象时直接退出。
        }
        catch (Exception ex)
        {
            ReportDiagnostic("执行上报后台任务已停止：" + ex.Message);
        }
    }

    private async Task SendBatchAsync(List<ExecutionLogEntry> batch)
    {
        if (batch.Count == 0)
        {
            return;
        }
        await SendWithRetryAsync("上传执行日志", ct =>
            _serverClient.AppendExecutionLogsAsync(ExecutionId, batch, ct));
    }

    private async Task SendFinishAsync()
    {
        await SendWithRetryAsync("提交执行完成状态", ct =>
            _serverClient.FinishExecutionAsync(ExecutionId, _finishStatus, _finishError, ct));
    }

    private async Task SendWithRetryAsync(string operation, Func<CancellationToken, Task> send)
    {
        var attempt = 0;
        while (true)
        {
            attempt++;
            try
            {
                await send(_workerCts.Token);
                return;
            }
            catch (OperationCanceledException) when (_workerCts.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (attempt >= MaxAttempts)
                {
                    // 原批次仍保留在 worker 内，网络恢复后继续，避免丢日志或跳过序号。
                    ReportDiagnostic($"{operation}失败，将在后台持续重试：{ex.Message}");
                }
            }

            // 有界指数退避；任务本身不等待网络，只有最终收尾最多等待 5 秒。
            var backoffAttempt = Math.Min(attempt, MaxAttempts);
            await Task.Delay(TimeSpan.FromMilliseconds(250 * (1 << (backoffAttempt - 1))), _workerCts.Token);
        }
    }

    private async Task WaitForFinishAsync()
    {
        if (_worker.IsCompleted)
        {
            return;
        }

        var completed = await Task.WhenAny(_worker, Task.Delay(FinishWait));
        if (completed != _worker)
        {
            // 收尾尚未确认（网络抖动 / 服务端重启）。这里不取消后台上传，
            // 让它继续重试；Dispose 时还会再给一段宽限期，避免任务永久卡在“执行中”。
            ReportDiagnostic("执行上报收尾较慢，后台将继续重试提交完成状态。");
        }
    }

    private void ReportDiagnostic(string message)
    {
        var handler = Diagnostic;
        if (handler is null || Interlocked.Exchange(ref _diagnosticSent, 1) != 0)
        {
            return;
        }
        try
        {
            handler(message);
        }
        catch
        {
            // 本地告警回调不能影响执行或后台收尾。
        }
    }

    private bool FinishPending
    {
        get { lock (_sync) { return _finishQueued; } }
    }

    private void MarkDisposed()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _queue.Writer.TryComplete();
        }
    }

    private void StopWorker()
    {
        MarkDisposed();
        _workerCts.Cancel();
    }

    public void Dispose()
    {
        var pending = FinishPending;
        MarkDisposed();
        if (pending && !_worker.IsCompleted)
        {
            // 收尾已排队但未确认：先给足宽限期等待提交成功，不主动取消，
            // 避免服务端重启 / 网络抖动导致任务永久卡在“执行中”。
            try { _worker.Wait(FinishAckGrace); } catch { }
            if (_worker.IsCompleted)
            {
                GC.SuppressFinalize(this);
                return;
            }
            // 宽限期后仍未提交成功：必须停掉后台重试，否则每次网络失败的执行都会
            // 留下一个永不退出、持续占用连接与内存的后台任务。
        }
        StopWorker();
        try
        {
            _worker.Wait(DisposeWait);
        }
        catch
        {
            // 后台异常已在 RunAsync 内消化，释放时不影响调用方。
        }
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        var pending = FinishPending;
        MarkDisposed();
        if (pending && !_worker.IsCompleted)
        {
            await Task.WhenAny(_worker, Task.Delay(FinishAckGrace));
            if (_worker.IsCompleted)
            {
                GC.SuppressFinalize(this);
                return;
            }
            // 宽限期后仍未提交成功：停止后台重试，释放连接与内存。
        }
        StopWorker();
        await Task.WhenAny(_worker, Task.Delay(DisposeWait));
        GC.SuppressFinalize(this);
    }
}
