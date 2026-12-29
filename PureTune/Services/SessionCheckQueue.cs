namespace CloudLitePlayer.Services;

// 在 UI 线程排队。合并唤醒和联网通知，请求途中再次联网则在完成后补一次。
internal sealed class SessionCheckQueue(Func<CancellationToken, Task> check, TimeSpan debounce) : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private Task _pending = Task.CompletedTask;
    private bool _running, _again;

    public Task RequestAsync()
    {
        if (_lifetime.IsCancellationRequested) return Task.CompletedTask;
        if (_running) _again = true;
        if (_pending.IsCompleted) _pending = RunAsync(_lifetime.Token);
        return _pending;
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            do
            {
                _again = false;
                await Task.Delay(debounce, token);
                token.ThrowIfCancellationRequested();
                _running = true;
                try { await check(token); }
                finally { _running = false; }
            }
            while (_again && !token.IsCancellationRequested);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
