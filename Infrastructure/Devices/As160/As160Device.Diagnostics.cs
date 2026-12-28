using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;

namespace Autosampler.Infrastructure.Devices.As160;

internal sealed partial class As160Device
{
    private static readonly As160Parameter InstrumentVersionParameter =
        As160Parameter.All.Single(parameter => parameter.Selector == 0x200E);
    private static readonly As160Parameter TriggerBoardVersionParameter =
        As160Parameter.All.Single(parameter => parameter.Selector == 0x200F);
    private long _awaitingSaveSince;
    private string? _diagnosticInstrumentVersion;

    internal sealed record ParameterReview(As160Parameter Parameter, string Expected, string? Readback = null);
    private volatile ParameterReview? _pendingParameterReview;
    public ParameterReview? PendingParameterReview => _pendingParameterReview;

    // Reopening a port cannot prove that the earlier write was applied.
    internal void CarryOverReview(As160Device previous)
    {
        if (string.Equals(previous.Port, Port, StringComparison.OrdinalIgnoreCase) && previous.PendingParameterReview is { } review)
            _pendingParameterReview = review with { Readback = null };
    }

    internal bool AcceptReviewedValue(ParameterReview review)
    {
        if (review.Readback is null || StartProblemCore() is not null || !ReferenceEquals(_pendingParameterReview, review))
            return false;
        _pendingParameterReview = null;
        return true;
    }

    public string? InstrumentVersion => _diagnosticInstrumentVersion ?? QueryVersion?.ToString();
    public string? TriggerBoardVersion { get; private set; }

    public async Task ReadInstrumentVersionAsync(CancellationToken token) =>
        _diagnosticInstrumentVersion = await ReadParameterAsync(InstrumentVersionParameter, token).ConfigureAwait(false);

    public async Task ReadTriggerBoardVersionAsync(CancellationToken token) =>
        TriggerBoardVersion = await ReadParameterAsync(TriggerBoardVersionParameter, token).ConfigureAwait(false);

    public async Task TryReadTriggerBoardVersionAsync(CancellationToken token)
    {
        try
        {
            await ReadTriggerBoardVersionAsync(token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is TimeoutException or InvalidDataException or InvalidOperationException)
        {
            // Connection readiness depends on the instrument handshake. The board version can be retried in diagnostics.
        }
    }

    public bool ParameterSavePending
    {
        get
        {
            var since = Volatile.Read(ref _awaitingSaveSince);
            return since != 0 && _connection.LastParameterSaveAt <= since;
        }
    }

    public async Task<string> ReadParameterAsync(As160Parameter parameter, CancellationToken token)
    {
        var review = PendingParameterReview;
        var value = parameter.Format(await ReadParameterBytesAsync(parameter, token).ConfigureAwait(false));
        if (review is not null && review.Parameter == parameter && ReferenceEquals(review, PendingParameterReview))
            _pendingParameterReview = review with { Readback = value };
        return value;
    }

    public async Task<float[]> ReadDualChannelAsync(CancellationToken token)
    {
        var data = await ReadDiagnosticAsync(0xAAAA, [], 0, 16, token).ConfigureAwait(false);
        var values = new float[4];
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(index * 4));
            if (!float.IsFinite(values[index]))
                throw new InvalidDataException("双通道概览包含无效数值。");
        }
        return values;
    }

    private Task<byte[]> ReadParameterBytesAsync(As160Parameter parameter, CancellationToken token) =>
        ReadDiagnosticAsync(0xBBBB, [(byte)(parameter.Selector >> 8), (byte)parameter.Selector],
            0xBBBB, parameter.Length, token);

    private async Task<byte[]> ReadDiagnosticAsync(ushort function, byte[] args, ushort resultFunction,
        int length, CancellationToken token)
    {
        if (ParameterSavePending || NeedsRecovery)
            throw new InvalidOperationException("请等待设备停止并确认保存结果后再读取。");
        using var exchange = await _connection.SendAsync(function, args, token).ConfigureAwait(false);
        byte[]? data = null;
        await exchange.WaitAsync(message =>
        {
            Reject(message, "读取");
            if (message.Frame.Command != 0 || message.Frame.Sequence != exchange.Sequence)
                return false;

            var segment = message.Frame.Segments.FirstOrDefault(item => item.Function == resultFunction);
            if (segment is null)
                return false;
            if (segment.Data.Length != length)
                throw new InvalidDataException("参数应答长度与协议不符。");
            data = segment.Data;
            return true;
        }, timeouts.Query, "读取设备参数超时。", token).ConfigureAwait(false);
        return data!;
    }

    public async Task<string> WriteParameterAsync(As160Parameter parameter, string value, string second,
        CancellationToken token)
    {
        var payload = parameter.Encode(value, second);
        RequireDiagnosticIdle();
        token.ThrowIfCancellationRequested();

        // Save completion is a broadcast with SN=0. Serialize writes until it arrives.
        _pendingParameterReview = new(parameter, parameter.Format(payload));
        Volatile.Write(ref _awaitingSaveSince, Stopwatch.GetTimestamp());
        if (parameter.IsCalibration)
            Volatile.Write(ref _recoverySince, MotionPending);

        try
        {
            using var exchange = await _connection.SendAsync(parameter.Selector, payload, token).ConfigureAwait(false);
            var accepted = parameter.IsCalibration;
            var xyDone = !parameter.IsCalibration;
            var zDone = !parameter.IsCalibration;
            var idle = !parameter.IsCalibration;
            byte? saved = null;

            await exchange.WaitAsync(message =>
            {
                if (message.ResultFor(Acknowledge) == 1)
                {
                    Volatile.Write(ref _awaitingSaveSince, 0);
                    _pendingParameterReview = null;
                    if (parameter.IsCalibration)
                        MarkMotionIdle();
                    throw new InvalidOperationException("设备拒绝写入参数。");
                }
                accepted |= message.ResultFor(Acknowledge) == 0;
                saved = message.ParameterSaveResult ?? saved;

                if (parameter.IsCalibration)
                {
                    CheckMotionStatus(message.Status, "校准");
                    xyDone |= CompletedAction(message, 0, "校准 XY 定位");
                    zDone |= CompletedAction(message, 0x27, "校准 Z 定位");
                    if (message.Status is { } status)
                        idle = xyDone && zDone && status.State == As160State.Idle;
                }

                if (accepted && saved is not null && saved != 0)
                    throw new InvalidOperationException("设备报告参数保存失败。");
                return accepted && saved == 0 && idle;
            }, parameter.IsCalibration ? timeouts.Completion : timeouts.ParameterSave,
                "设备保存或校准结果未确认，请读取设备当前参数。", token).ConfigureAwait(false);

            Volatile.Write(ref _awaitingSaveSince, 0);
            if (parameter.IsCalibration)
                MarkMotionIdle();
        }
        finally
        {
            if (parameter.IsCalibration)
                MarkMotionUnconfirmed();
        }

        string actual;
        try
        {
            actual = parameter.Format(await ReadParameterBytesAsync(parameter, token).ConfigureAwait(false));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException or InvalidOperationException)
        {
            throw new InvalidOperationException($"设备已报告保存成功，但读回未确认。{error.Message}", error);
        }
        if (actual != parameter.Format(payload))
            throw new InvalidDataException($"设备已报告保存成功，但读回值为 {actual}，与写入值不一致。");
        _pendingParameterReview = null;
        return actual;
    }

    public Task MoveTrayAsync(bool eject, CancellationToken token) =>
        RunDiagnosticMotionAsync(0x000D, [(byte)(eject ? 1 : 0)], eject ? (byte)0x0D : (byte)0x1A,
            eject ? "出仓" : "进仓", token);

    public Task CleanAsync(string cycles, string volume, bool channelB, CancellationToken token) =>
        WashAsync(As160Parameter.ParseFloat(cycles, "清洗次数", positive: true),
            As160Parameter.ParseFloat(volume, "单次体积", positive: true), channelB, "清洗", token);

    private Task WashAsync(float cycles, float volume, bool channelB, string label, CancellationToken token) =>
        RunDiagnosticMotionAsync(0x0002, As160Parameter.EncodeFloats(cycles, volume, channelB ? 1 : 0),
            WashResult, label, token);

    public Task DrawAsync(string volume, CancellationToken token) =>
        RunDiagnosticMotionAsync(0x0014,
            As160Parameter.EncodeFloats(As160Parameter.ParseFloat(volume, "吸液体积", positive: true)), 0x14, "吸液", token);

    public Task SelectSksAsync(bool channelB, CancellationToken token) =>
        RunDiagnosticMotionAsync(0x0013, [(byte)(channelB ? 2 : 1)], channelB ? (byte)0x24 : (byte)0x23,
            "SKS 通道切换", token);

    public Task SelfTestAsync(CancellationToken token) =>
        RunDiagnosticMotionAsync(0x000C, [], Acknowledge, "自检", token);

    public async Task SetTriggerModeAsync(bool external, CancellationToken token)
    {
        RequireDiagnosticIdle();
        using var exchange = await _connection.SendAsync(0x1001, As160Parameter.EncodeFloats(external ? 1 : 0), token)
            .ConfigureAwait(false);
        await exchange.WaitAsync(message => CompletedAction(message, Acknowledge, "设置触发模式"), timeouts.Query,
            "设备未应答触发模式设置。", token).ConfigureAwait(false);
    }

    private async Task RunDiagnosticMotionAsync(ushort function, byte[] args, byte action, string label,
        CancellationToken token)
    {
        RequireDiagnosticIdle();
        token.ThrowIfCancellationRequested();
        Volatile.Write(ref _recoverySince, MotionPending);
        try
        {
            using var exchange = await _connection.SendAsync(function, args, token).ConfigureAwait(false);
            var completed = false;
            await exchange.WaitAsync(message =>
            {
                if (message.ResultFor(Acknowledge) == 1)
                {
                    MarkMotionIdle();
                    throw new InvalidOperationException($"设备拒绝{label}。");
                }

                if (function != 0x000C || message.Status is { IsFault: true })
                    CheckMotionStatus(message.Status, label);
                completed |= CompletedAction(message, action, label);
                return completed && message.Status is { State: As160State.Idle };
            }, timeouts.Completion, $"未确认{label}完成或设备恢复空闲。", token).ConfigureAwait(false);
            MarkMotionIdle();
        }
        finally
        {
            MarkMotionUnconfirmed();
        }
    }

    private void RequireDiagnosticIdle()
    {
        if (StartProblem() is { } problem)
            throw new InvalidOperationException(problem);
    }

    private static void Reject(As160Message message, string label)
    {
        if (message.ResultFor(Acknowledge) == 1)
            throw new InvalidOperationException($"设备拒绝{label}。");
    }

    private static bool CompletedAction(As160Message message, byte action, string label) =>
        message.ResultFor(action) switch
        {
            null => false,
            0 => true,
            _ => throw new InvalidOperationException($"设备报告{label}失败。")
        };
}
