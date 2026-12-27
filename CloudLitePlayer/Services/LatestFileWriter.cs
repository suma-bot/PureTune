namespace CloudLitePlayer.Services;

// One worker and one replaceable pending snapshot per file. Never wait in a playback callback.
internal sealed class LatestFileWriter
{
    private readonly object _gate = new();
    private Action? _next;
    private Task? _worker;
    private bool _closed;

    public void Post(Action write)
    {
        lock (_gate)
        {
            if (_closed) return;
            _next = write;
            _worker ??= Task.Run(Drain);
        }
    }

    private void Drain()
    {
        while (true)
        {
            Action? write;
            lock (_gate)
            {
                write = _next;
                if (write == null) { _worker = null; return; }
                _next = null;
            }
            try { write(); }
            catch (Exception error) { DiagnosticLogger.Warn("Cache", error.GetType().Name); }
        }
    }

    public void Finish()
    {
        Task? pending;
        lock (_gate) { _closed = true; pending = _worker; }
        pending?.GetAwaiter().GetResult();
    }
}
