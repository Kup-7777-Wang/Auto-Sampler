using System.Buffers.Binary;
using System.Diagnostics;
using Autosampler.Application.Devices;
using Autosampler.Domain.Methods;

namespace Autosampler.Infrastructure.Devices.As160;

internal sealed record As160Timeouts(TimeSpan Query, TimeSpan Valve, TimeSpan Completion,
    TimeSpan StopAck, TimeSpan Recovery, TimeSpan StatusAge)
{
    // The protocol does not specify deadlines. Keep them independent for bench tuning.
    public static As160Timeouts Default { get; } = new(TimeSpan.FromSeconds(4), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(4), TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(5));
}

internal sealed class As160Device(string port, IAs160Transport transport, As160Timeouts timeouts,
    bool needsRecovery = false)
    : IInjectionExecutionDevice, IAsyncDisposable
{
    private const byte Acknowledge = 0xFE;
    private const byte WashResult = 0x02;
    private readonly As160Connection _connection = new(transport);
    private As160Exchange? _injection;
    private bool _washReceived;
    private volatile bool _needsRecovery = needsRecovery;

    public string Port { get; } = port;
    public Version? QueryVersion { get; private set; }
    public As160Status? Status => _connection.Status;
    public string? ConnectionError => _connection.Failure;
    public bool NeedsRecovery => _needsRecovery;
    public long ValveSwitchTimestamp { get; private set; }

    public As160Status? FreshStatus => Status is { } status &&
        Stopwatch.GetElapsedTime(status.Timestamp) <= timeouts.StatusAge ? status : null;

    public string[] RecentLog() => _connection.RecentLog();

    public async Task<Version> QueryVersionAsync(CancellationToken token)
    {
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

    public string? StartProblem()
    {
        if (ConnectionError is { } failure)
            return failure;
        if (NeedsRecovery)
            return "上一条设备动作尚未确认结束，请先执行停止并等待恢复。";
        if (QueryVersion is null)
            return "请先查询设备版本并等待自检完成。";
        return FreshStatus is { State: As160State.Idle } ? null :
            "尚未收到当前设备的空闲状态，请检查设备并等待自检完成。";
    }

    public async Task InjectUntilValveSwitchedAsync(InjectionRequest request, CancellationToken token)
    {
        if (StartProblem() is { } problem)
            throw new InvalidOperationException(problem);
        var payload = SingleInjectionData(request);
        _needsRecovery = true;
        _washReceived = false;
        ValveSwitchTimestamp = 0;
        var exchange = await _connection.SendAsync(0x0001, payload, token).ConfigureAwait(false);
        _injection = exchange;
        var confirmedSks = false;
        long nodeTimestamp = 0;
        try
        {
            await exchange.WaitAsync(message =>
            {
                if (message.ResultFor(Acknowledge) == 1)
                {
                    _needsRecovery = false;
                    throw new InvalidOperationException("设备拒绝进样。请检查设备状态和进样参数。");
                }

                CheckMotionStatus(message.Status);
                if (message.IsChromatogramNode)
                    nodeTimestamp = nodeTimestamp == 0 ? message.Timestamp : nodeTimestamp;
                if (message.Status is { Sks: 1, State: not As160State.Idle })
                    confirmedSks = true;
                UpdateWashResult(message);
                return nodeTimestamp != 0 && confirmedSks;
            }, timeouts.Valve, "切阀确认超时，未同时收到跑谱图节点和进样阀状态。请停止并检查设备。", token)
                .ConfigureAwait(false);
            ValveSwitchTimestamp = nodeTimestamp;
        }
        catch
        {
            ReleaseInjection(exchange);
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
            _needsRecovery = false;
        }
        finally
        {
            ReleaseInjection(exchange);
        }
    }

    public async Task StopAsync(CancellationToken token)
    {
        if (!NeedsRecovery)
            return;

        if (_injection is { } injection)
            ReleaseInjection(injection);
        using var exchange = await _connection.SendAsync(0x000B, [], token).ConfigureAwait(false);
        var selfTestSeen = false;
        await exchange.WaitAsync(message =>
        {
            selfTestSeen |= message.Status is { State: As160State.SelfTest };
            return message.ResultFor(Acknowledge) switch
            {
                0 => true,
                1 => throw new InvalidOperationException("设备拒绝停止命令。"),
                _ => false
            };
        }, timeouts.StopAck, "设备未应答停止命令，请检查通信和仪器状态。", token).ConfigureAwait(false);
        await exchange.WaitAsync(message =>
        {
            if (message.Status is { IsFault: true })
                throw new InvalidOperationException($"停止后设备上报异常状态 {(byte)message.Status.State}。");
            selfTestSeen |= message.Status is { State: As160State.SelfTest };
            return selfTestSeen && message.Status is { State: As160State.Idle };
        }, timeouts.Recovery, "停止已受理，但未确认设备重新自检并恢复空闲。", token).ConfigureAwait(false);
        _needsRecovery = false;
    }

    internal static byte[] SingleInjectionData(InjectionRequest request)
    {
        if (request.Volume <= 0m)
            throw new ArgumentOutOfRangeException(nameof(request), "实际设备的进样量必须大于 0 µL。");
        var mode = request.Method.Injection switch
        {
            InjectionMode.FullLoop => (byte)0,
            InjectionMode.Partial => (byte)1,
            InjectionMode.Lossless => (byte)2,
            _ => throw new ArgumentException("无法识别进样模式。", nameof(request))
        };
        if (request.Position.Length < 3 || request.Position[1] != '-' ||
            request.Position[0] is not ('L' or 'R') ||
            !byte.TryParse(request.Position.AsSpan(2), out var vial) || vial is < 1 or > 80)
            throw new ArgumentException("实际设备瓶位须为 L-1～L-80 或 R-1～R-80。", nameof(request));

        var excess = request.Method.Injection == InjectionMode.FullLoop
            ? request.Method.ExcessVolume ?? throw new ArgumentException("请填写满环过量体积。", nameof(request))
            : 0m;
        if (excess < 0m)
            throw new ArgumentOutOfRangeException(nameof(request), "过量体积不能小于 0 µL。");

        var data = new byte[15];
        data[0] = mode;
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(1), (float)excess);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(5), (float)request.Volume);
        data[13] = request.Position[0] == 'L' ? (byte)0 : (byte)1;
        data[14] = vial;
        return data;
    }

    private static void CheckMotionStatus(As160Status? status)
    {
        if (status is { IsFault: true } or { State: As160State.SelfTest })
            throw new InvalidOperationException($"进样期间设备上报异常或中断状态 {(byte)status.State}。");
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
