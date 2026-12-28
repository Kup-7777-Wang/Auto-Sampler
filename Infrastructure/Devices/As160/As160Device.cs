using System.Buffers.Binary;
using System.Diagnostics;
using Autosampler.Application.Devices;
using Autosampler.Application.Dilution;
using Autosampler.Domain.Methods;

namespace Autosampler.Infrastructure.Devices.As160;

internal sealed record As160Timeouts(TimeSpan Query, TimeSpan Valve, TimeSpan Completion,
    TimeSpan StopAck, TimeSpan Recovery, TimeSpan StatusAge)
{
    public TimeSpan DilutionStep { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan ParameterSave { get; init; } = TimeSpan.FromSeconds(15);

    // The protocol does not specify deadlines. Keep them independent for bench tuning.
    public static As160Timeouts Default { get; } = new(TimeSpan.FromSeconds(4), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(4), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(5));
}

internal sealed partial class As160Device(string port, IAs160Transport transport, As160Timeouts timeouts,
    bool needsRecovery = false)
    : IInjectionExecutionDevice, IDilutionDevice, IAsyncDisposable
{
    private const byte Acknowledge = 0xFE;
    private const byte WashResult = 0x02;
    private const ushort DilutionFunction = 0x0016;
    private readonly As160Connection _connection = new(transport);
    private As160Exchange? _injection;
    private bool _washReceived;
    private const long MotionPending = -1;
    private long _recoverySince = needsRecovery ? Stopwatch.GetTimestamp() : 0;
    private long _handshakeStarted;

    public string Port { get; } = port;
    public Version? QueryVersion { get; private set; }
    public As160Status? Status => _connection.Status;
    public string? ConnectionError => _connection.Failure;
    public bool NeedsRecovery
    {
        get
        {
            var since = Volatile.Read(ref _recoverySince);
            // Idle only clears a failed/interrupted action after its outcome became uncertain.
            if (since > 0 && ConnectionError is null &&
                FreshStatus is { State: As160State.Idle } status && status.Timestamp > since)
                Interlocked.CompareExchange(ref _recoverySince, 0, since);
            return Volatile.Read(ref _recoverySince) != 0;
        }
    }
    public long ValveSwitchTimestamp { get; private set; }

    public As160Status? FreshStatus => Status is { } status &&
        status.Timestamp >= Volatile.Read(ref _handshakeStarted) &&
        Stopwatch.GetElapsedTime(status.Timestamp) <= timeouts.StatusAge ? status : null;

    public string[] RecentLog() => _connection.RecentLog();

    public async Task<Version> QueryVersionAsync(CancellationToken token)
    {
        // A passively received pre-handshake Idle is not permission to start a new run.
        Volatile.Write(ref _handshakeStarted, Stopwatch.GetTimestamp());
        using var exchange = await _connection.SendAsync(0xBBBB, [0x20, 0x0E], token).ConfigureAwait(false);
        Version? answer = null;
        await exchange.WaitAsync(message =>
        {
            if (message.ResultFor(Acknowledge) == 1)
                throw new InvalidOperationException("设备拒绝了版本查询。");
            if (message.Frame.Sequence != exchange.Sequence || message.Frame.Command != 0)
                return false;
            var data = message.Frame.Segments.FirstOrDefault(segment => segment.Function == 0xBBBB)?.Data;
            if (data is not [var major, var minor, var build])
                return false;
            answer = new(major, minor, build);
            return true;
        }, timeouts.Query, "版本查询超时，请检查串口和设备供电。", token).ConfigureAwait(false);
        return QueryVersion = answer!;
    }

    public async Task InitializeAsync(CancellationToken token)
    {
        await QueryVersionAsync(token).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (ConnectionError is { } error)
                throw new System.IO.IOException(error);
            if (FreshStatus is { IsFault: true })
                throw new InvalidOperationException("仪器报告异常，请检查仪器后重新连接。");
            if (FreshStatus is { State: As160State.Idle })
                return;
            if (Stopwatch.GetElapsedTime(started) >= timeouts.Recovery)
                throw new TimeoutException("等待仪器就绪超时，请检查仪器状态后重新连接。");
            await Task.Delay(200, token).ConfigureAwait(false);
        }
    }

    public string? StartProblem() => StartProblemCore() ?? (PendingParameterReview is { } review
        ? $"「{review.Parameter.Label}」尚未核对，请在设备调试中重新读取并确认。"
        : null);

    private string? StartProblemCore()
    {
        if (ConnectionError is { } failure)
            return failure;
        if (NeedsRecovery)
            return "上一条设备动作尚未确认结束，请先执行停止并等待恢复。";
        if (ParameterSavePending)
            return "设备参数保存结果尚未确认，请等待设备应答并重新读取。";
        if (QueryVersion is null)
            return "请在「连接设备」中完成仪器连接。";
        return FreshStatus is { State: As160State.Idle } ? null :
            "尚未收到当前设备的空闲状态，请检查设备并等待自检完成。";
    }

    public Task InjectUntilValveSwitchedAsync(InjectionRequest request, CancellationToken token) =>
        InjectUntilValveSwitchedAsync(request, token, null);

    public async Task InjectUntilValveSwitchedAsync(InjectionRequest request, CancellationToken token,
        Action? preWashCompleted)
    {
        token.ThrowIfCancellationRequested();
        if (StartProblem() is { } problem)
            throw new InvalidOperationException(problem);
        // Validate the whole injection before the first physical action, including a requested wash.
        var payload = SingleInjectionData(request);
        _washReceived = false;
        ValveSwitchTimestamp = 0;
        if (request.Method.RequiresPreWash)
        {
            // Keep the caller's context for the row status notification. The independent wash
            // exchange must complete (Action 02, then Idle) before the injection gets its own SN.
            await WashAsync(1, (float)request.Method.WashVolume, channelB: false, "进样前清洗", token);
            token.ThrowIfCancellationRequested();
            if (StartProblem() is { } afterWash)
                throw new InvalidOperationException(afterWash);
            preWashCompleted?.Invoke();
            token.ThrowIfCancellationRequested();
        }
        Volatile.Write(ref _recoverySince, MotionPending);
        As160Exchange? exchange = null;
        long sksTimestamp = 0;
        long nodeTimestamp = 0;
        try
        {
            exchange = await _connection.SendAsync(0x0001, payload, token).ConfigureAwait(false);
            _injection = exchange;
            await exchange.WaitAsync(message =>
            {
                if (message.ResultFor(Acknowledge) == 1)
                {
                    MarkMotionIdle();
                    throw new InvalidOperationException("设备拒绝进样。请检查设备状态和进样参数。");
                }

                CheckMotionStatus(message.Status);
                if (message.IsChromatogramNode)
                    nodeTimestamp = nodeTimestamp == 0 ? message.Timestamp : nodeTimestamp;
                if (message.Status is { } status)
                    sksTimestamp = status is { Sks: 1, State: not As160State.Idle } ? status.Timestamp : 0;
                UpdateWashResult(message);
                return nodeTimestamp != 0 && sksTimestamp != 0 &&
                    Stopwatch.GetElapsedTime(Math.Min(nodeTimestamp, sksTimestamp), Math.Max(nodeTimestamp, sksTimestamp))
                        <= timeouts.StatusAge;
            }, timeouts.Valve, "切阀确认超时，未同时收到跑谱图节点和进样阀状态。请停止并检查设备。", token)
                .ConfigureAwait(false);
            ValveSwitchTimestamp = nodeTimestamp;
        }
        catch
        {
            if (exchange is not null)
                ReleaseInjection(exchange);
            MarkMotionUnconfirmed();
            throw;
        }
    }

    public async Task WaitForInjectionCompletionAsync(CancellationToken token)
    {
        var exchange = _injection ?? throw new InvalidOperationException("未找到等待完成的进样请求。");
        try
        {
            await exchange.WaitAsync(message =>
            {
                CheckMotionStatus(message.Status);
                UpdateWashResult(message);
                return _washReceived && message.Status is { State: As160State.Idle };
            }, timeouts.Completion, "等待进样后清洗结果或设备空闲超时。请停止并检查设备。", token)
                .ConfigureAwait(false);
            MarkMotionIdle();
        }
        finally
        {
            ReleaseInjection(exchange);
            MarkMotionUnconfirmed();
        }
    }

    public async Task DiluteAsync(DilutionStep step, CancellationToken token)
    {
        if (StartProblem() is { } problem)
            throw new InvalidOperationException(problem);
        var data = SingleDilutionData(step);
        token.ThrowIfCancellationRequested();
        Volatile.Write(ref _recoverySince, MotionPending);
        try
        {
            using var exchange = await _connection.SendAsync(DilutionFunction, data, token).ConfigureAwait(false);
            var groupSucceeded = false;
            await exchange.WaitAsync(message =>
            {
                if (message.ResultFor(Acknowledge) == 1)
                {
                    MarkMotionIdle();
                    throw new InvalidOperationException("设备拒绝稀释。请检查设备状态和稀释参数。");
                }

                CheckMotionStatus(message.Status, "稀释");
                if (message.Status is { State: As160State.Idle })
                    return groupSucceeded;
                if (message.Frame.Command != 0x03 || message.Frame.Sequence != exchange.Sequence)
                    return false;

                var segment = message.Frame.Segments.FirstOrDefault(value => value.Function == 0);
                if (segment is null)
                    return false;
                if (segment.Data.Length != 8 ||
                    BinaryPrimitives.ReadSingleLittleEndian(segment.Data.AsSpan(4)) != 0f)
                    throw new InvalidOperationException("当前稀释组的设备结果格式或组号无效。");

                groupSucceeded = BinaryPrimitives.ReadSingleLittleEndian(segment.Data) switch
                {
                    0f => true,
                    1f => throw new InvalidOperationException("设备报告当前稀释组失败。"),
                    _ => throw new InvalidOperationException("设备返回了未知的稀释结果。")
                };
                return false;
            }, timeouts.DilutionStep, "稀释组未在规定时间内完成，请检查设备并执行「停止并恢复」。", token).ConfigureAwait(false);
            MarkMotionIdle();
        }
        finally
        {
            MarkMotionUnconfirmed();
        }
    }

    internal static byte[] SingleDilutionData(DilutionStep step)
    {
        var source = VialAddress(step.Source);
        var target = VialAddress(step.Destination);
        if (source == target)
            throw new ArgumentException("母液瓶与目标瓶不能相同。", nameof(step));
        if (step.MotherVolume <= 0 || step.DiluentVolume < 0 ||
            step.FinalVolume != 1000m || step.MotherVolume + step.DiluentVolume != step.FinalVolume)
            throw new ArgumentException("实际稀释须使用正数母液体积和非负稀释液体积，合计 1000 µL。", nameof(step));

        var data = new byte[24];
        BinaryPrimitives.WriteSingleLittleEndian(data, target.Tray);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(4), target.Vial);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(8), source.Tray);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(12), source.Vial);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(16), (float)step.MotherVolume);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(20), (float)step.DiluentVolume);
        return data;
    }

    public async Task StopAsync(CancellationToken token)
    {
        if (!NeedsRecovery)
            return;

        if (_injection is { } injection)
            ReleaseInjection(injection);
        Volatile.Write(ref _recoverySince, MotionPending);
        try
        {
            using var exchange = await _connection.SendAsync(0x000B, [], token).ConfigureAwait(false);
            await exchange.WaitAsync(message => message.ResultFor(Acknowledge) switch
            {
                0 => true,
                1 => throw new InvalidOperationException("设备拒绝停止命令。"),
                _ => false
            }, timeouts.StopAck, "设备未应答停止命令，请检查通信和仪器状态。", token).ConfigureAwait(false);
            await exchange.WaitAsync(message => message.Status is { State: As160State.Idle },
                timeouts.Recovery, "停止已受理，但尚未收到设备空闲状态。", token).ConfigureAwait(false);
            MarkMotionIdle();
        }
        finally
        {
            MarkMotionUnconfirmed();
        }
    }

    private void MarkMotionIdle() => Volatile.Write(ref _recoverySince, 0);

    private void MarkMotionUnconfirmed() =>
        Interlocked.CompareExchange(ref _recoverySince, Stopwatch.GetTimestamp(), MotionPending);

    internal static byte[] SingleInjectionData(InjectionRequest request)
    {
        if (!Enum.IsDefined(request.Method.Wash))
            throw new ArgumentException("无法识别洗针模式。", nameof(request));
        if (request.Method.PreWashError() is { } washError)
            throw new ArgumentOutOfRangeException(nameof(request), washError);
        if (request.Volume <= 0m)
            throw new ArgumentOutOfRangeException(nameof(request), "实际设备的进样量必须大于 0 µL。");
        var mode = request.Method.Injection switch
        {
            InjectionMode.FullLoop => (byte)0,
            InjectionMode.Partial => (byte)1,
            InjectionMode.Lossless => (byte)2,
            _ => throw new ArgumentException("无法识别进样模式。", nameof(request))
        };
        var (tray, vial) = VialAddress(request.Position);

        var excess = request.Method.Injection == InjectionMode.FullLoop
            ? request.Method.ExcessVolume ?? throw new ArgumentException("请填写满环过量体积。", nameof(request))
            : 0m;
        if (excess < 0m)
            throw new ArgumentOutOfRangeException(nameof(request), "过量体积不能小于 0 µL。");

        var data = new byte[15];
        data[0] = mode;
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(1), (float)excess);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(5), (float)request.Volume);
        data[13] = tray;
        data[14] = vial;
        return data;
    }

    private static (byte Tray, byte Vial) VialAddress(string position)
    {
        if (position.Length < 3 || position[1] != '-' || position[0] is not ('L' or 'R') ||
            !byte.TryParse(position.AsSpan(2), out var vial) || vial is < 1 or > 80)
            throw new ArgumentException("实际设备瓶位须为 L-1～L-80 或 R-1～R-80。", nameof(position));

        return (position[0] == 'L' ? (byte)0 : (byte)1, vial);
    }

    private static void CheckMotionStatus(As160Status? status, string operation = "进样")
    {
        if (status is { IsFault: true } or { State: As160State.SelfTest })
            throw new InvalidOperationException($"{operation}期间设备上报异常或中断状态 {(byte)status.State}。");
    }

    private void UpdateWashResult(As160Message message)
    {
        if (message.ResultFor(WashResult) is not { } result)
            return;
        if (result != 0)
            throw new InvalidOperationException("设备报告进样后自动清洗失败。");
        _washReceived = true;
    }

    private void ReleaseInjection(As160Exchange exchange)
    {
        if (ReferenceEquals(_injection, exchange))
            _injection = null;
        exchange.Dispose();
    }

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}
