using System.Diagnostics;
using System.IO;
using System.Threading.Channels;

namespace Autosampler.Infrastructure.Devices.As160;

internal enum As160State : byte
{
    Idle = 0, Washing = 1, Injecting = 2, TrayError = 3, EmptyVial = 4, SelfTest = 5,
    Busy = 6, MovingXY = 7, MovingZ = 8, SksWorking = 9, ValveWorking = 10, Diluting = 11, Error = 12
}

internal sealed record As160Status(As160State State, byte? Sks, long Timestamp)
{
    public bool IsFault => State is As160State.TrayError or As160State.EmptyVial or As160State.Error;
}

internal sealed record As160Message(As160Frame Frame, As160Status? Status, long Timestamp)
{
    public byte? ResultFor(byte action) => Frame.Sequence == 0 ? null : ReadResult(action);
    public byte? ParameterSaveResult => Frame.Sequence == 0 ? ReadResult(0x1D) : null;

    private byte? ReadResult(byte action)
    {
        if (Frame.Command != 0)
            return null;
        var result = Frame.Segments.FirstOrDefault(segment => segment.Function == 0 &&
            segment.Data.Length == 2 && segment.Data[1] == action);
        return result?.Data[0];
    }

    public bool IsChromatogramNode => Frame.Command == 2 &&
        Frame.Segments.Any(segment => segment.Function == 0 &&
            segment.Data is [0, 0]);
}

internal sealed class As160Connection : IAsyncDisposable
{
    private const int LogLimit = 80;
    private readonly object _sync = new();
    private readonly IAs160Transport _transport;
    private readonly CancellationTokenSource _stopReading = new();
    private readonly Task _readTask;
    private readonly Queue<string> _log = new();
    private As160Exchange? _active;
    private byte _sequence;
    private As160Status? _status;
    private long _lastParameterSaveAt;
    private IOException? _failure;
    private bool _disposed;

    public As160Connection(IAs160Transport transport)
    {
        _transport = transport;
        _readTask = Task.Run(ReadLoop);
    }

    public As160Status? Status { get { lock (_sync) return _status; } }
    public long LastParameterSaveAt => Volatile.Read(ref _lastParameterSaveAt);
    public string? Failure
    {
        get
        {
            lock (_sync)
                return _failure?.Message ?? (_disposed ? "串口已关闭。" : null);
        }
    }

    public string[] RecentLog()
    {
        lock (_sync)
            return _log.ToArray();
    }

    public async Task<As160Exchange> SendAsync(ushort function, byte[] arguments, CancellationToken token)
    {
        As160Exchange exchange;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failure is { } failure)
                throw failure;
            if (_active is not null)
                throw new InvalidOperationException("已有串口命令正在等待结果。");
            _sequence = _sequence == byte.MaxValue ? (byte)1 : (byte)(_sequence + 1);
            exchange = _active = new As160Exchange(this, _sequence);
        }

        try
        {
            var wire = As160Frames.Request(exchange.Sequence, function, arguments);
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                exchange.MarkSent();
                Log("TX", wire);
                _transport.Write(wire);
            }, token).ConfigureAwait(false);
            return exchange;
        }
        catch
        {
            exchange.Dispose();
            throw;
        }
    }

    internal void Release(As160Exchange exchange)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_active, exchange))
                _active = null;
        }
    }

    private void ReadLoop()
    {
        var buffer = new byte[As160Frames.BufferSize];
        var reader = new As160FrameReader();
        try
        {
            while (!_stopReading.IsCancellationRequested)
            {
                var count = _transport.Read(buffer);
                if (count == 0)
                    continue;
                foreach (var received in reader.Feed(buffer.AsSpan(0, count)))
                {
                    Log("RX", received.Wire, received.Error);
                    if (received.Frame is { } frame)
                        Dispatch(frame);
                }
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
        {
            lock (_sync)
            {
                _failure = new IOException($"串口接收已中断。{error.Message}", error);
                _active?.Complete(_failure);
            }
        }
    }

    private void Dispatch(As160Frame frame)
    {
        var now = Stopwatch.GetTimestamp();
        As160Status? status = null;
        if (frame.Sequence == 0 && frame.Command == 1)
        {
            var segment = frame.Segments.FirstOrDefault(value => value.Function == 0x1000 &&
                value.Data.Length is 1 or 2);
            if (segment is not null)
                status = new((As160State)segment.Data[0], segment.Data.Length == 2 ? segment.Data[1] : null, now);
        }

        var message = new As160Message(frame, status, now);
        lock (_sync)
        {
            if (status is not null)
                _status = status;
            if (message.ParameterSaveResult is not null)
                Volatile.Write(ref _lastParameterSaveAt, now);
            if (_active is { } exchange &&
                (frame.Sequence == exchange.Sequence || status is not null || message.ParameterSaveResult is not null))
                exchange.Publish(message);
        }
    }

    private void Log(string direction, byte[] wire, string? error = null)
    {
        var hex = BitConverter.ToString(wire).Replace('-', ' ');
        var entry = $"{DateTime.Now:HH:mm:ss.fff} {direction} {hex}" +
            (error is null ? "" : $"  [{error}]");
        lock (_sync)
        {
            if (_log.Count == LogLimit)
                _log.Dequeue();
            _log.Enqueue(entry);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _active?.Complete(new ObjectDisposedException(nameof(As160Connection)));
        }

        _stopReading.Cancel();
        try
        {
            await _readTask.ConfigureAwait(false);
        }
        finally
        {
            _stopReading.Dispose();
            await Task.Run(_transport.Dispose).ConfigureAwait(false);
        }
    }
}

internal sealed class As160Exchange(As160Connection owner, byte sequence) : IDisposable
{
    private readonly Channel<As160Message> _messages = Channel.CreateUnbounded<As160Message>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private long _sentAt;

    public byte Sequence { get; } = sequence;

    internal void MarkSent() => Volatile.Write(ref _sentAt, Stopwatch.GetTimestamp());

    internal void Publish(As160Message message)
    {
        var sentAt = Volatile.Read(ref _sentAt);
        if (sentAt != 0 && message.Timestamp >= sentAt)
            _messages.Writer.TryWrite(message);
    }

    internal void Complete(Exception? error = null) => _messages.Writer.TryComplete(error);

    public async Task WaitAsync(Func<As160Message, bool> done, TimeSpan timeout, string timeoutMessage,
        CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            while (!done(await _messages.Reader.ReadAsync(deadline.Token).ConfigureAwait(false)))
                deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException(timeoutMessage);
        }
        catch (ChannelClosedException error) when (error.InnerException is IOException failure)
        {
            throw failure;
        }
    }

    public void Dispose()
    {
        owner.Release(this);
        Complete();
    }
}
