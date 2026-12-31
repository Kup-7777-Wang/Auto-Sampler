using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Channels;
using Autosampler.Application.Devices;
using Autosampler.Application.Dilution;
using Autosampler.Application.Injection;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Methods;
using Autosampler.Domain.Sequences;
using Autosampler.Infrastructure.Devices;
using Autosampler.Infrastructure.Devices.As160;

var fixtures = new (string Name, Func<Task> Test)[]
{
    ("文档示例、保留字节转义、粘包、拆包和错误帧恢复", Framing),
    ("单通道三种模式、µL、左右盘和固件默认后洗", Payload),
    ("进样批量添加与前洗校验", InjectionBatchChecks.RunAsync),
    ("进样和稀释序列粘贴 Excel 样品名称", SampleNamePasteChecks.RunAsync),
    ("版本查询 SN、等待自检和状态过期", Handshake),
    ("连接后自动查询版本并等待设备就绪", Initialize),
    ("自动识别逐口监听，跳过占用、无效状态和错 SN，锁定后等新空闲", AutoIdentify),
    ("串口枚举异常及热插拔，控制重试频率，兼容缺少触发板版本", AutoHotPlug),
    ("自动识别优先上次串口，取消监听或版本查询时释放端口", AutoCancel),
    ("跑谱图和 SKS 双确认、清洗/空闲后才执行下一针", Sequence),
    ("四种洗针模式逐针执行，前洗和固件后洗各自核对 SN、结果和空闲", PreWashSequence),
    ("前洗体积、进样量和瓶号在首次设备动作前校验，兼容旧方法读取", PreWashValidation),
    ("前洗拒绝、失败、自检或超时均不进样、不重试、不派发下一针", PreWashFailure),
    ("取消前洗时停止并恢复，前洗已完成时取消也不得进样", PreWashStop),
    ("误报跑谱图加设备异常不会开始采集", FalseNode),
    ("失败 ACK 停止派发，不重复发送", Rejected),
    ("清洗失败停在当前针并保留恢复状态", WashFailure),
    ("超时不重发，停止 ACK 后等待新的空闲上报", TimeoutAndRecovery),
    ("等待切阀时取消，只发送一次停止命令", () => OperatorStop(duringAcquisition: false)),
    ("采集期间取消，先释放当前请求再发送停止命令", () => OperatorStop(duringAcquisition: true)),
    ("通信中断不会继续派发", LinkFailure),
    ("复位后新的空闲上报清除待恢复，不直接重发动作", ResetRecovery),
    ("资源清理阶段只取消本机等待，进样和稀释均不额外发停止命令", ShutdownWithoutStop),
    ("原模拟设备仍可执行", Simulation),
    ("失败的当前行记录为已尝试，续跑只执行下一条", ResumeAfterFailure),
    ("续跑位置随行的插入删除变化，重新载入后重置", ResumeAcrossEdits),
    ("复制行保留配置，重新初始化进度和计算结果", CopySequenceRows),
    ("0016 目标瓶在前、母液瓶在后，六个 float32 小端字段", DilutionPayload),
    ("一级、二级与跨行级联逐组下发，等待同 SN 结果和空闲", DilutionSequence),
    ("稀释预校验拒绝母液超量及未勾选批次", DilutionValidation),
    ("稀释失败、错误组号或超时都会截断后续稀释", DilutionFailures),
    ("稀释立即拒绝后不发送后续组", DilutionRejected),
    ("稀释排空阶段可停止，等待停止应答和自检空闲", DilutionStop),
    ("单组稀释 30 分钟时限同时覆盖结果和排空", DilutionDeadline),
    ("调试参数查询按 SN 和数据类型解码", DiagnosticRead),
    ("写入等待受理和异步保存结果，再读取核对", DiagnosticWrite),
    ("保存超时保留待确认，旧结果不会被下一条写入误用", DiagnosticSaveTimeout),
    ("校准等待 XY、Z、保存和空闲", DiagnosticCalibration),
    ("进仓与出仓匹配各自的动作结果", DiagnosticTray),
    ("自检、清洗、吸液、SKS、触发模式组包与结果", DiagnosticActions)
};
foreach (var (name, test) in fixtures)
{
    await test().WaitAsync(TimeSpan.FromSeconds(12));
    Console.WriteLine($"PASS {name}");
}
Console.WriteLine($"{fixtures.Length} checks passed; no physical serial ports opened.");

static Task Framing()
{
    var query = Convert.FromHexString("FFFB01F10101000005BBBB02200E029FFFFE");
    Check(As160Frames.Request(1, 0xBBBB, [0x20, 0x0E]).SequenceEqual(query), "version request differs from the protocol");
    var version = Convert.FromHexString("FFFB01F10301000006BBBB030102000278FFFE");
    var escapedAck = Convert.FromHexString("FFFB01F1030200000500000200FCFE01FCFCFFFE");
    var bad = version.ToArray();
    bad[15] ^= 1;
    var special = Reply(0xFC, 0xFF, 0xFBFE, [0xFC, 0xFF, 0xFE, 0xFB]);
    var bytes = new byte[] { 0x38, 0xFF, 0x48, 0xFF, 0xFF }.Concat(bad).Concat(version)
        .Concat(escapedAck).Concat(special).ToArray();
    var decoder = new As160FrameReader();
    var records = new List<As160ReceivedFrame>();
    // Split at every wire boundary, including inside the markers and escapes.
    foreach (var item in bytes)
        records.AddRange(decoder.Feed([item]));
    Check(records.Count == 4 && records[0].Frame is null, "bad checksum was not isolated");
    Check(records[1].Frame?.Segments.Single() is { Function: 0xBBBB, Data: [1, 2, 0] }, "version frame");
    Check(records[2].Frame?.Segments.Single().Data is [0, 0xFE], "escaped response");
    Check(records[3].Frame?.Segments.Single() is { Function: 0xFBFE, Data: [0xFC, 0xFF, 0xFE, 0xFB] }, "reserved bytes");
    Check(new As160FrameReader().Feed([.. version, .. escapedAck]).Count == 2, "concatenated responses");
    var damaged = new As160FrameReader().Feed([0xFF, 0xFB, 1, 0xFC, .. version]);
    Check(damaged.Count == 2 && damaged[1].Frame?.Sequence == 1, "recover from a truncated escape before next frame");
    return Task.CompletedTask;
}

static Task Payload()
{
    var request = Request();
    var bytes = As160Device.SingleInjectionData(request);
    Check(bytes.Length == 15 && bytes[0] == 0 && bytes[13] == 1 && bytes[14] == 80, "full-loop position");
    Check(BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(1)) == 0.75f &&
        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(5)) == 25.5f, "little endian µL");
    Check(bytes.AsSpan(9, 4).SequenceEqual(new byte[4]), "reserved bytes were not zero");
    foreach (var wash in Enum.GetValues<WashMode>())
    {
        var edited = request with { Method = request.Method with { Wash = wash, WashVolume = 125.5m } };
        Check(bytes.SequenceEqual(As160Device.SingleInjectionData(edited)), "saved wash settings must not change the single-channel command");
    }
    foreach (var (mode, code) in new[] { (InjectionMode.Partial, 1), (InjectionMode.Lossless, 2) })
    {
        var other = As160Device.SingleInjectionData(request with
        {
            Position = "L-1",
            Method = request.Method with { Injection = mode, Wash = WashMode.BeforeAndAfter, WashVolume = 42 }
        });
        Check(other[0] == code && other[13] == 0 && other[14] == 1, "partial/lossless mode");
        Check(BinaryPrimitives.ReadSingleLittleEndian(other.AsSpan(1)) == 0, "excess volume only applies to full loop");
    }
    return Throws<ArgumentOutOfRangeException>(() =>
        Task.FromResult(As160Device.SingleInjectionData(request with { Volume = 0 })));
}

static As160Discovery Discovery(Func<string[]> names, Func<string, IAs160Transport> open) =>
    new(names, open, Limits() with { Query = TimeSpan.FromMilliseconds(600) },
        TimeSpan.FromMilliseconds(240), TimeSpan.FromMilliseconds(50), TimeSpan.FromMinutes(1));

static async Task AutoIdentify()
{
    var silent = new FakeSerial();
    var wrong = new FakeSerial();
    var actual = new FakeSerial();
    var opened = new ConcurrentQueue<string>();
    silent.Push(Status((As160State)99, 0));
    silent.Push(Status(As160State.Idle, 9));
    var damaged = Status(As160State.Idle, 0);
    damaged[^3] ^= 1;
    silent.Push(damaged);
    wrong.Push(Status(As160State.SelfTest, 0));
    actual.Push(Status(As160State.Idle, 0));

    var discovery = Discovery(() => ["COM10", "COM3", "COM1", "COM2", "COM11", "com2"], port =>
    {
        opened.Enqueue(port);
        return port switch
        {
            "COM1" => throw new UnauthorizedAccessException("port in use"),
            "COM2" => silent,
            "COM3" when silent.Disposed => wrong,
            "COM10" when wrong.Disposed => actual,
            _ => throw new Exception("unexpected or overlapping port probe")
        };
    });
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(7));
    var search = discovery.FindAsync(null, stop.Token);
    var sn = await ExpectRequest(wrong, 0xBBBB, [0x20, 0x0E]);
    wrong.Push(Reply((byte)(sn + 1), 0, 0xBBBB, [1, 2, 3]));
    wrong.Push(Reply(sn, 0, 0xBBBB, [1, 2]));
    wrong.Push(Reply(sn, 1, 0xBBBB, [1, 2, 3]));
    var deviceSn = await ExpectRequest(actual, 0xBBBB, [0x20, 0x0E]);
    actual.Push(Reply(deviceSn, 0, 0xBBBB, [2, 0, 3]));
    var boardSn = await ExpectRequest(actual, 0xBBBB, [0x20, 0x0F]);
    actual.Push(Reply(boardSn, 0, 0xBBBB, [1, 0, 0]));
    await using var device = await search;
    Check(silent.WriteCount == 0 && wrong.WriteCount == 1 && actual.WriteCount == 2, "non-protocol write or stray action");
    Check(opened.SequenceEqual(["COM1", "COM2", "COM3", "COM10"]), "did not stop at the first identified port");
    Check(device.Port == "COM10" && device.QueryVersion == new Version(2, 0, 3) &&
        device.TriggerBoardVersion == "1.0.0" && !actual.Disposed, "wrong port or versions");
    Check(device.StartProblem() is not null, "idle received before handshake allowed a run");
    actual.Push(Status(As160State.SelfTest, 0));
    await Until(() => device.FreshStatus?.State == As160State.SelfTest, "self-test indication");
    Check(device.StartProblem() is not null, "self-test did not block motion");
    actual.Push(Status(As160State.Idle, 0));
    await Until(() => device.StartProblem() is null, "automatic connection ready");
}

static async Task AutoHotPlug()
{
    var attempts = 0;
    var opens = 0;
    var actual = new FakeSerial();
    actual.Push(Status(As160State.SelfTest, 0));
    var discovery = Discovery(() => Interlocked.Increment(ref attempts) switch
    {
        1 => throw new IOException("enumeration unavailable"),
        2 => [],
        3 => ["COM9"],
        _ => ["COM9", "COM12"]
    }, port =>
    {
        Interlocked.Increment(ref opens);
        return port == "COM9" ? throw new IOException("unavailable") : actual;
    });
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var search = discovery.FindAsync(null, stop.Token);
    var sn = await ExpectRequest(actual, 0xBBBB, [0x20, 0x0E]);
    actual.Push(Reply(sn, 0, 0xBBBB, [1, 0, 0]));
    actual.Push(Status(As160State.Idle, 0));
    await ExpectRequest(actual, 0xBBBB, [0x20, 0x0F]);
    await using var device = await search;
    Check(device.Port == "COM12" && opens == 2 && device.TriggerBoardVersion is null &&
        device.StartProblem() is null, "hot plug, cooldown, or optional trigger version");
}

static async Task AutoCancel()
{
    foreach (var waitForReply in new[] { false, true })
    {
        var serial = new FakeSerial();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (waitForReply) serial.Push(Status(As160State.Idle, 0));
        var discovery = Discovery(() => ["COM2", "COM10"], port =>
        {
            Check(port == "COM10", "last verified port lost priority");
            opened.TrySetResult();
            return serial;
        });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var search = discovery.FindAsync("COM10", stop.Token);
        await opened.Task;
        if (waitForReply)
            await ExpectRequest(serial, 0xBBBB, [0x20, 0x0E]);
        stop.Cancel();
        await Throws<OperationCanceledException>(() => search);
        Check(serial.Disposed && serial.WriteCount == (waitForReply ? 1 : 0), "port leaked after cancellation");
    }
}

static async Task Handshake()
{
    var serial = new FakeSerial();
    var defaults = Limits() with { StatusAge = TimeSpan.FromMilliseconds(160) };
    await using var device = NewDevice(serial, defaults);
    var query = device.QueryVersionAsync(CancellationToken.None);
    var write = await serial.NextWrite();
    var sn = CheckRequest(write, 0xBBBB);
    serial.Push(Reply((byte)(sn + 1), 0, 0xBBBB, [7, 7, 7]));
    serial.Push(Status(As160State.SelfTest, 0));
    serial.Push(Reply(sn, 0, 0xBBBB, [1, 2, 0]));
    Check(await query == new Version(1, 2, 0), "wrong SN matched the query");
    Check(device.StartProblem() is not null, "self-test must block motion");
    await Throws<InvalidOperationException>(() => device.InjectUntilValveSwitchedAsync(Request(), CancellationToken.None));
    Check(serial.WriteCount == 1, "motion was sent during self-test");
    serial.Push(Status(As160State.Idle, 0));
    await Until(() => device.StartProblem() is null, "ready after self-test");
    await Until(() => device.StartProblem() is not null, "stale status blocks motion");
}

static async Task Initialize()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    var initialize = device.InitializeAsync(CancellationToken.None);
    var sn = CheckRequest(await serial.NextWrite(), 0xBBBB);
    serial.Push(Status(As160State.SelfTest, 0));
    serial.Push(Reply(sn, 0, 0xBBBB, [1, 2, 0]));
    await Until(() => device.QueryVersion is not null, "version received");
    Check(!initialize.IsCompleted && device.StartProblem() is not null, "version alone did not finish initialization");
    serial.Push(Status(As160State.Idle, 0));
    await initialize;
    Check(device.StartProblem() is null && serial.WriteCount == 1, "connection sent a motion command");

    var faultedSerial = new FakeSerial();
    await using var faultedDevice = NewDevice(faultedSerial);
    var faulted = faultedDevice.InitializeAsync(CancellationToken.None);
    var faultSn = CheckRequest(await faultedSerial.NextWrite(), 0xBBBB);
    faultedSerial.Push(Status(As160State.Error, 0));
    faultedSerial.Push(Reply(faultSn, 0, 0xBBBB, [1, 2, 0]));
    await Throws<InvalidOperationException>(() => faulted);
    Check(faultedDevice.StartProblem() is not null, "faulted device became ready");
}

static async Task Sequence()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var first = new InjectionRow();
    var second = new InjectionRow();
    var run = new InjectionSequenceRunner(device).RunAsync(
        [new(first, Request(), 0), new(second, Request(), 0)], CancellationToken.None);
    var firstSn = CheckRequest(await serial.NextWrite(), 0x0001);
    serial.Push(Reply(firstSn, 2, 0, [0, 0]));
    serial.Push(Status(As160State.Injecting, 0));
    await Until(() => device.Status is { State: As160State.Injecting, Sks: 0 }, "load status");
    Check(first.Status == "等待切阀", "Cmd=02 alone started acquisition");
    serial.Push(Status(As160State.Injecting, 1));
    await Until(() => first.Status == "等待设备完成", "confirmed acquisition and physical completion required");
    serial.Push(Reply((byte)(firstSn + 1), 0, 0, [0, 2]));
    serial.Push(Status(As160State.Idle, 0));
    await Until(() => device.Status is { State: As160State.Idle }, "idle status received");
    Check(serial.WriteCount == 2 && !run.IsCompleted, "wrong SN or idle alone advanced the sequence");
    serial.Push(Reply(firstSn, 0, 0, [0, 2]));
    serial.Push(Status(As160State.Idle, 0));
    var secondSn = CheckRequest(await serial.NextWrite(), 0x0001);
    Check(secondSn != firstSn && first.Status == "已完成", "next request advanced before completion");
    serial.Push(Status(As160State.Injecting, 1));
    serial.Push(Reply(secondSn, 2, 0, [0, 0]));
    serial.Push(Reply(secondSn, 0, 0, [0, 2]));
    serial.Push(Status(As160State.Idle, 0));
    await run;
    Check(second.Status == "已完成" && !device.NeedsRecovery, "sequence never completed");
}

static InjectionRequest WithWash(WashMode wash, decimal volume = 125.5m)
{
    var request = Request();
    return request with { Method = request.Method with { Wash = wash, WashVolume = volume } };
}

static async Task PreWashSequence()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var jobs = Enum.GetValues<WashMode>().Select(mode => new InjectionJob(new InjectionRow(), WithWash(mode), 0)).ToArray();
    var run = new InjectionSequenceRunner(device).RunAsync(jobs, CancellationToken.None);
    foreach (var job in jobs)
    {
        var preWash = job.Request.Method.Wash is WashMode.Before or WashMode.BeforeAndAfter;
        byte washSn = 0;
        if (preWash)
        {
            washSn = await ExpectRequest(serial, 0x0002, Convert.FromHexString("0000803F0000FB4200000000"));
            Check(job.Row.Status == "进样前清洗" && job.Row.Progress == 0 && device.ValveSwitchTimestamp == 0,
                "pre-wash entered acquisition");
            var before = serial.WriteCount;
            serial.Push(Status(As160State.Washing, 0));
            serial.Push(Reply((byte)(washSn - 1), 0, 0, [0, 2]));
            serial.Push(Reply(washSn, 0, 0, [0, 0xFE]));
            serial.Push(Status(As160State.Idle, 0));
            serial.Push(Reply(washSn, 0, 0, [0, 2]));
            serial.Push(Status(As160State.Washing, 1));
            await Until(() => device.Status is { State: As160State.Washing, Sks: 1 }, "pre-wash status");
            await Task.Delay(30);
            Check(job.Row.Status == "进样前清洗" && serial.WriteCount == before,
                "wrong SN, ACK, or idle before the wash result allowed injection");
            serial.Push(Status(As160State.Idle, 0));
        }
        var injectionSn = await ExpectRequest(serial, 0x0001, As160Device.SingleInjectionData(job.Request));
        Check(injectionSn != washSn && job.Row.Status == "等待切阀", "wrong injection SN or stage");
        serial.Push(Reply(injectionSn, 2, 0, [0, 0]));
        serial.Push(Status(As160State.Injecting, 1));
        await Until(() => job.Row.Status == "等待设备完成", "acquisition after the valve switch");
        if (preWash)
        {
            serial.Push(Reply(washSn, 0, 0, [0, 2]));
            serial.Push(Status(As160State.Idle, 0));
            await Until(() => device.Status?.State == As160State.Idle, "idle before post-wash");
            await Task.Delay(30);
            Check(job.Row.Status == "等待设备完成", "late pre-wash result completed the firmware post-wash");
        }
        serial.Push(Reply(injectionSn, 0, 0, [0, 2]));
        serial.Push(Status(As160State.Idle, 0));
    }
    await run;
    Check(serial.WriteCount == 7 && jobs.All(job => job.Row.Status == "已完成") && !device.NeedsRecovery,
        "expected one query, four injections and two independent pre-washes");
}

static async Task PreWashValidation()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    foreach (var mode in new[] { WashMode.Before, WashMode.BeforeAndAfter })
    {
        var old = WithWash(mode, 0);
        Check(old.Method.FindValidationError() is null && old.Method.PreWashError() is not null,
            "legacy zero-volume methods must be readable but require correction before execution");
        await Throws<ArgumentOutOfRangeException>(() => device.InjectUntilValveSwitchedAsync(old, CancellationToken.None));
        await Throws<ArgumentOutOfRangeException>(() =>
            device.InjectUntilValveSwitchedAsync(WithWash(mode, -1), CancellationToken.None));
        await Throws<ArgumentOutOfRangeException>(() =>
            device.InjectUntilValveSwitchedAsync(WithWash(mode) with { Volume = 0 }, CancellationToken.None));
        await Throws<ArgumentException>(() =>
            device.InjectUntilValveSwitchedAsync(WithWash(mode) with { Position = "R-81" }, CancellationToken.None));
    }
    Check(serial.WriteCount == 1 && !device.NeedsRecovery, "invalid injection triggered a physical action");

    // The ordinary hardware entry point must also wash when called outside the sequence runner.
    var direct = device.InjectUntilValveSwitchedAsync(WithWash(WashMode.Before, 10), CancellationToken.None);
    var wash = await ExpectRequest(serial, 0x0002, Convert.FromHexString("0000803F0000204100000000"));
    serial.Push(Reply(wash, 0, 0, [1, 0xFE]));
    await Throws<InvalidOperationException>(() => direct);
    Check(serial.WriteCount == 2 && !device.NeedsRecovery, "direct injection ignored pre-wash rejection");
}

static async Task PreWashFailure()
{
    foreach (var scenario in new[] { "rejected", "failed", "self-test", "no-result", "no-idle" })
    {
        var serial = new FakeSerial();
        await using var device = NewDevice(serial, Limits() with { Completion = TimeSpan.FromMilliseconds(300) });
        await Ready(device, serial);
        var first = new InjectionRow();
        var second = new InjectionRow();
        var run = new InjectionSequenceRunner(device).RunAsync(
            [new(first, WithWash(WashMode.Before), 0), new(second, Request(), 0)], CancellationToken.None);
        var sn = CheckRequest(await serial.NextWrite(), 0x0002);
        serial.Push(scenario switch
        {
            "rejected" => Reply(sn, 0, 0, [1, 0xFE]),
            "failed" => Reply(sn, 0, 0, [1, 2]),
            "self-test" => Status(As160State.SelfTest, 0),
            "no-result" => Status(As160State.Idle, 0),
            _ => Reply(sn, 0, 0, [0, 2]) // No subsequent Idle.
        });
        if (scenario is "no-result" or "no-idle")
            await Throws<TimeoutException>(() => run);
        else
            await Throws<InvalidOperationException>(() => run);
        Check(serial.WriteCount == 2 && first.Status == "进样前清洗" && first.Progress == 0,
            $"{scenario}: attempted an injection or retried a wash");
        Check(device.NeedsRecovery == (scenario != "rejected"), $"{scenario}: wrong pre-wash recovery state");
    }
}

static async Task PreWashStop()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var request = WithWash(WashMode.BeforeAndAfter);
    using var canceled = new CancellationTokenSource();
    var run = new InjectionSequenceRunner(device).RunAsync([new(new InjectionRow(), request, 0)], canceled.Token);
    CheckRequest(await serial.NextWrite(), 0x0002);
    canceled.Cancel();
    var stop = CheckRequest(await serial.NextWrite(), 0x000B);
    serial.Push(Reply(stop, 0, 0, [0, 0xFE]));
    serial.Push(Status(As160State.Idle, 0));
    await Throws<OperationCanceledException>(() => run);
    Check(!device.NeedsRecovery && serial.WriteCount == 3, "cancel during pre-wash must stop exactly once");

    using var atBoundary = new CancellationTokenSource();
    var direct = device.InjectUntilValveSwitchedAsync(request, atBoundary.Token, atBoundary.Cancel);
    var wash = CheckRequest(await serial.NextWrite(), 0x0002);
    serial.Push(Reply(wash, 0, 0, [0, 2]));
    serial.Push(Status(As160State.Idle, 0));
    await Throws<OperationCanceledException>(() => direct);
    Check(!device.NeedsRecovery && serial.WriteCount == 4, "cancellation at the wash/injection boundary sent another command");
}

static async Task FalseNode()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var row = new InjectionRow();
    var run = new InjectionSequenceRunner(device).RunAsync([new(row, Request(), 0)], CancellationToken.None);
    var sn = CheckRequest(await serial.NextWrite(), 1);
    serial.Push(Reply(sn, 2, 0, [0, 0]));
    serial.Push(Reply(0, 1, 0x1000, [4])); // Empty-vial report may omit SKS.
    await Throws<InvalidOperationException>(() => run);
    Check(row.Status == "等待切阀" && row.Progress == 0 && device.NeedsRecovery, "false node triggered progress");
    Check(serial.WriteCount == 2, "a failed action was retried");
}

static async Task Rejected()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var inject = device.InjectUntilValveSwitchedAsync(Request(), CancellationToken.None);
    var sn = CheckRequest(await serial.NextWrite(), 1);
    serial.Push(Reply(sn, 0, 0, [1, 0xFE]));
    await Throws<InvalidOperationException>(() => inject);
    Check(!device.NeedsRecovery && serial.WriteCount == 2, "rejected action started or was retried");
}

static async Task WashFailure()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var row = new InjectionRow();
    var run = new InjectionSequenceRunner(device).RunAsync([new(row, Request(), 20)], CancellationToken.None);
    var sn = CheckRequest(await serial.NextWrite(), 1);
    serial.Push(Status(As160State.Injecting, 1));
    serial.Push(Reply(sn, 2, 0, [0, 0]));
    await Until(() => row.Status == "采集中", "acquisition starts");
    serial.Push(Reply(sn, 0, 0, [1, 2]));
    await Throws<InvalidOperationException>(() => run.WaitAsync(TimeSpan.FromSeconds(2)));
    Check(device.NeedsRecovery && serial.WriteCount == 2, "failed cleaning should require recovery");
}

static async Task TimeoutAndRecovery()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial, Limits() with { Valve = TimeSpan.FromMilliseconds(220) });
    await Ready(device, serial);
    var inject = device.InjectUntilValveSwitchedAsync(Request(), CancellationToken.None);
    CheckRequest(await serial.NextWrite(), 1);
    await Throws<TimeoutException>(() => inject);
    Check(device.NeedsRecovery && serial.WriteCount == 2, "timed-out injection was resent");
    var stop = device.StopAsync(CancellationToken.None);
    var sn = CheckRequest(await serial.NextWrite(), 0x000B);
    serial.Push(Status(As160State.Idle, 0));
    serial.Push(Reply(sn, 0, 0, [0, 0xFE]));
    await Task.Delay(55);
    Check(!stop.IsCompleted && device.NeedsRecovery, "ACK or pre-ACK idle was enough to release recovery");
    serial.Push(Status(As160State.Idle, 0));
    await stop;
    Check(device.StartProblem() is null && serial.WriteCount == 3, "failed to restore idle");
}

static async Task ResetRecovery()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial, Limits() with { Valve = TimeSpan.FromMilliseconds(170) });
    await Ready(device, serial);
    var inject = device.InjectUntilValveSwitchedAsync(Request(), CancellationToken.None);
    CheckRequest(await serial.NextWrite(), 1);
    var oldTimestamp = device.Status!.Timestamp;
    serial.Push(Status(As160State.Idle, 0));
    await Until(() => device.Status!.Timestamp > oldTimestamp, "idle reported before timeout");
    await Throws<TimeoutException>(() => inject);
    Check(device.NeedsRecovery && device.StartProblem() is not null, "idle before the failure cleared recovery");
    serial.Push(Status(As160State.SelfTest, 0));
    await Until(() => device.Status is { State: As160State.SelfTest }, "manual reset");
    Check(device.NeedsRecovery, "self-test alone marked the device ready");
    serial.Push(Status(As160State.Idle, 0));
    await Until(() => device.StartProblem() is null, "manual reset followed by idle clears recovery");
    Check(serial.WriteCount == 2, "reset detection transmitted a motion command");
}

static async Task ShutdownWithoutStop()
{
    foreach (var dilution in new[] { false, true })
    {
        var serial = new FakeSerial();
        await using var device = NewDevice(serial);
        await Ready(device, serial);
        using var closing = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);

        var run = dilution
            ? new DilutionSequenceRunner(device).RunAsync(DilutionJobs(DoubleDilution()), linked.Token, (_, _) => { }, closing.Token)
            : new InjectionSequenceRunner(device).RunAsync([new(new InjectionRow(), Request(), 30)], linked.Token, null, closing.Token);
        CheckRequest(await serial.NextWrite(), dilution ? (ushort)0x0016 : (ushort)1);
        closing.Cancel();
        await Throws<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(2)));
        Check(serial.WriteCount == 2, "shutdown sent hardware stop or another motion command");
    }
}

static async Task OperatorStop(bool duringAcquisition)
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    using var canceled = new CancellationTokenSource();
    var row = new InjectionRow();
    var run = new InjectionSequenceRunner(device).RunAsync([new(row, Request(), 30)], canceled.Token);
    var injectSn = CheckRequest(await serial.NextWrite(), 1);
    if (duringAcquisition)
    {
        serial.Push(Status(As160State.Injecting, 1));
        serial.Push(Reply(injectSn, 2, 0, [0, 0]));
        await Until(() => row.Status == "采集中", "waiting for active acquisition");
    }
    canceled.Cancel();
    var sn = CheckRequest(await serial.NextWrite(), 0x000B);
    serial.Push(Reply(sn, 0, 0, [0, 0xFE]));
    serial.Push(Status(As160State.SelfTest, 0));
    serial.Push(Status(As160State.Idle, 0));
    await Throws<OperationCanceledException>(() => run);
    Check(serial.WriteCount == 3 && !device.NeedsRecovery, "operator stop not confirmed");
}

static async Task LinkFailure()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var run = device.InjectUntilValveSwitchedAsync(Request(), CancellationToken.None);
    CheckRequest(await serial.NextWrite(), 1);
    serial.Broken = true;
    await Throws<IOException>(() => run);
    Check(device.NeedsRecovery && device.ConnectionError is not null, "lost link lost recovery requirement");
}

static async Task Simulation()
{
    var row = new InjectionRow();
    var runner = new InjectionSequenceRunner(new SimulatedInjectionDevice());
    await runner.RunAsync([new(row, Request() with { Volume = 0 }, 0)], CancellationToken.None);
    Check(row.Status == "已完成" && row.Progress == 100, "simulation regression");
}

static async Task ResumeAfterFailure()
{
    var device = new FailsSecondInjection();
    var runner = new InjectionSequenceRunner(device);
    var cursor = new InjectionRunCursor();
    var rows = new[] { new InjectionRow { Position = "L-1" }, new InjectionRow { Position = "L-2" },
        new InjectionRow { Position = "L-3" } };
    var jobs = rows.Select(row => new InjectionJob(row, Request() with { Position = row.Position }, 0)).ToArray();
    var attempted = new List<InjectionRow>();

    void Record(InjectionRow row)
    {
        attempted.Add(row);
        cursor.RecordAttempt(Array.IndexOf(rows, row));
    }

    await Throws<InvalidOperationException>(() => runner.RunAsync(jobs, CancellationToken.None, Record));
    Check(cursor.NextIndex == 2 && attempted.SequenceEqual(rows.Take(2)), "exception lost the failed row's cursor");
    Check(rows[0].Status == "已完成" && rows[2].Status == "待处理", "future row started too soon");

    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    await Throws<OperationCanceledException>(() => runner.RunAsync(jobs[cursor.NextIndex..], canceled.Token, Record));
    Check(cursor.NextIndex == 2, "cancellation before the next row consumed a job");

    await runner.RunAsync(jobs[cursor.NextIndex..], CancellationToken.None, Record);
    Check(cursor.NextIndex == jobs.Length && device.Positions.SequenceEqual(rows.Select(row => row.Position)),
        "an already attempted row was sent again");
}

static Task ResumeAcrossEdits()
{
    var cursor = new InjectionRunCursor();
    var realCursor = new InjectionRunCursor();
    var rows = new ObservableCollection<string>(["A", "B", "C"]);
    rows.CollectionChanged += (_, change) => { cursor.Update(change); realCursor.Update(change); };
    cursor.RecordAttempt(1);
    Check(realCursor.NextIndex == 0 && rows[cursor.NextIndex] == "C", "simulation affected the real sequence");
    rows.Insert(0, "before");
    Check(rows[cursor.NextIndex] == "C", "insertion before the cursor shifted the next row");
    rows.Remove("B");
    Check(rows[cursor.NextIndex] == "C", "deletion of an attempted row skipped the next row");
    rows.Insert(cursor.NextIndex, "next copy");
    Check(rows[cursor.NextIndex] == "next copy", "insertion at the cursor should be run next");
    rows.Clear();
    Check(cursor.NextIndex == 0 && realCursor.NextIndex == 0, "new sequence did not reset the cursor");
    return Task.CompletedTask;
}

static Task CopySequenceRows()
{
    var injection = new InjectionRow { Number = 8, Enabled = false, Name = "sample", Volume = "12.5",
        Position = "R-7", Method = Request().Method, AcquisitionTime = "2.5", Status = "已完成",
        Progress = 100, TimeProgress = "02:30 / 02:30" };
    var injectionCopy = injection.CopyConfiguration();
    Check(!ReferenceEquals(injection, injectionCopy) && injectionCopy.Name == injection.Name &&
        injectionCopy.Enabled == injection.Enabled && injectionCopy.Volume == injection.Volume &&
        injectionCopy.Position == injection.Position && injectionCopy.Method == injection.Method &&
        injectionCopy.AcquisitionTime == injection.AcquisitionTime, "injection parameters lost during copy");
    Check(injectionCopy.Number == 0 && injectionCopy.Progress == 0 && injectionCopy.TimeProgress == "—" &&
        injectionCopy.Status == "待处理", "completed state copied to the new injection");

    var dilution = new DilutionRow { Number = 3, Name = "dilution", Enabled = false, Factor = "500",
        Source = "L-2", Intermediate = "R-5", Destination = "R-6", Status = "已计算",
        DestinationAssignment = BottleAssignment.Automatic, IntermediateAssignment = BottleAssignment.Automatic,
        Configuration = new(DilutionLevel.Double, "已计算") };
    var dilutionCopy = dilution.CopyConfiguration();
    Check(dilutionCopy.Name == dilution.Name && dilutionCopy.Enabled == dilution.Enabled &&
        dilutionCopy.Factor == dilution.Factor && dilutionCopy.Source == dilution.Source &&
        dilutionCopy.Intermediate == dilution.Intermediate && dilutionCopy.Destination == dilution.Destination,
        "dilution parameters lost during copy");
    Check(dilutionCopy.Configuration.Level == DilutionLevel.Unset &&
        dilutionCopy.DestinationAssignment == BottleAssignment.Manual &&
        dilutionCopy.IntermediateAssignment == BottleAssignment.Manual,
        "copied vial positions should stay as entered");
    var fresh = dilution.CopyForNewBottles();
    Check(fresh.Source == dilution.Source && fresh.Factor == dilution.Factor &&
        fresh.Name == dilution.Name && fresh.Enabled == dilution.Enabled &&
        fresh.Intermediate == "" && fresh.Destination == "" && fresh.Status == "待处理",
        "a new dilution must not reuse the original output bottles");
    Check(dilution.Intermediate == "R-5" && dilution.Destination == "R-6" &&
        dilution.DestinationAssignment == BottleAssignment.Automatic,
        "copying must leave the original bottles intact");
    return Task.CompletedTask;
}

static Task DilutionPayload()
{
    var step = new DilutionStep(1, "L-79", "R-34", 80, 12.5m, 987.5m, 1000);
    Check(ReadVolumes(As160Device.SingleDilutionData(step)).SequenceEqual(new float[] { 1, 34, 0, 79, 12.5f, 987.5f }),
        "wrong 0016 argument order or encoding");
    return Throws<ArgumentException>(() =>
        Task.FromResult(As160Device.SingleDilutionData(step with { MotherVolume = 0 })));
}

static async Task DilutionSequence()
{
    var rows = new[]
    {
        new DilutionRow { Number = 1, Source = "L-1", Factor = "500", Intermediate = "R-1", Destination = "R-2" },
        new DilutionRow { Number = 2, Source = "R-2", Factor = "2", Destination = "L-2" }
    };
    var jobs = DilutionJobs(rows);
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var started = new List<(int Row, int Stage)>();
    var run = new DilutionSequenceRunner(device).RunAsync(jobs, CancellationToken.None,
        (job, step) => started.Add((job.Row.Number, step.Stage)));

    var first = await serial.NextWrite();
    var firstSn = CheckDilutionWrite(first, [1, 1, 0, 1, 10, 990]);
    serial.Push(Status(As160State.Diluting, 0));
    serial.Push(DilutionResult((byte)(firstSn + 1)));
    serial.Push(Status(As160State.Idle, 0));
    await Until(() => device.Status is { State: As160State.Idle }, "status before valid dilution result");
    Check(serial.WriteCount == 2 && !run.IsCompleted, "acknowledged wrong SN or early idle");
    await Throws<InvalidOperationException>(() => device.InjectUntilValveSwitchedAsync(Request(), CancellationToken.None));

    serial.Push(DilutionResult(firstSn));
    serial.Push(Status(As160State.Diluting, 0));
    await Until(() => device.Status is { State: As160State.Diluting }, "device emptying after stage one");
    Check(serial.WriteCount == 2 && !run.IsCompleted, "started next group during emptying");
    serial.Push(Status(As160State.Idle, 0));
    var secondSn = CheckDilutionWrite(await serial.NextWrite(), [1, 2, 1, 1, 200, 800]);
    Check(secondSn != firstSn, "wrong stage-two SN");
    serial.Push(DilutionResult(secondSn));
    serial.Push(Status(As160State.Idle, 0));
    var thirdSn = CheckDilutionWrite(await serial.NextWrite(), [0, 2, 1, 2, 500, 500]);
    Check(rows[0].Status == "已完成" && thirdSn != secondSn, "dependent row started before dilution finished");
    serial.Push(DilutionResult(thirdSn));
    serial.Push(Status(As160State.Idle, 0));
    await run;

    Check(started.SequenceEqual(new[] { (1, 1), (1, 2), (2, 1) }) &&
        rows[1].Status == "已完成" && !device.NeedsRecovery, "dilution execution order or completion state");
}

static async Task DilutionValidation()
{
    var rows = new[]
    {
        new DilutionRow { Number = 1, Source = "L-1", Factor = "1", Destination = "R-1" },
        new DilutionRow { Number = 2, Source = "L-1", Factor = "1", Destination = "R-2" }
    };
    await Throws<InvalidOperationException>(() => Task.FromResult(DilutionJobs(rows)));
    rows[0].Enabled = rows[1].Enabled = false;
    await Throws<InvalidOperationException>(() => Task.FromResult(DilutionJobs(rows)));
}

static async Task DilutionFailures()
{
    foreach (var test in new (Func<byte, byte[]>? Result, bool Timeout)[]
    {
        (sn => DilutionResult(sn, 1), false),
        (sn => DilutionResult(sn, group: 1), false),
        (sn => Reply(sn, 3, 0, [0]), false),
        (null, true)
    })
    {
        var serial = new FakeSerial();
        var timeouts = test.Timeout ? Limits() with { DilutionStep = TimeSpan.FromMilliseconds(250) } : Limits();
        await using var device = NewDevice(serial, timeouts);
        await Ready(device, serial);
        var rows = DoubleDilution();
        var run = new DilutionSequenceRunner(device).RunAsync(DilutionJobs(rows), CancellationToken.None, (_, _) => { });
        var sn = CheckRequest(await serial.NextWrite(), 0x0016);
        if (test.Result is { } result)
            serial.Push(result(sn));
        if (test.Timeout)
            await Throws<TimeoutException>(() => run);
        else
            await Throws<InvalidOperationException>(() => run);
        Check(device.NeedsRecovery && serial.WriteCount == 2 && rows[0].Status != "已完成",
            "a failed or unconfirmed group was resent or advanced");
    }
}

static async Task DilutionRejected()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var jobs = DilutionJobs(DoubleDilution());
    var run = new DilutionSequenceRunner(device).RunAsync(jobs, CancellationToken.None, (_, _) => { });
    var sn = CheckRequest(await serial.NextWrite(), 0x0016);
    serial.Push(Reply(sn, 0, 0, [1, 0xFE]));
    await Throws<InvalidOperationException>(() => run);
    Check(serial.WriteCount == 2 && !device.NeedsRecovery, "rejected dilation action was retried");
}

static async Task DilutionStop()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    using var canceled = new CancellationTokenSource();
    var run = new DilutionSequenceRunner(device).RunAsync(DilutionJobs(DoubleDilution()), canceled.Token, (_, _) => { });
    var groupSn = CheckRequest(await serial.NextWrite(), 0x0016);
    serial.Push(DilutionResult(groupSn));
    serial.Push(Status(As160State.Diluting, 0));
    await Until(() => device.Status is { State: As160State.Diluting }, "dilution waiting for idle");
    canceled.Cancel();
    var stopSn = CheckRequest(await serial.NextWrite(), 0x000B);
    serial.Push(Reply(stopSn, 0, 0, [0, 0xFE]));
    serial.Push(Status(As160State.SelfTest, 0));
    serial.Push(Status(As160State.Idle, 0));
    await Throws<OperationCanceledException>(() => run);
    Check(serial.WriteCount == 3 && !device.NeedsRecovery, "dilution stop did not complete recovery");
}

static async Task DilutionDeadline()
{
    Check(As160Timeouts.Default.DilutionStep == TimeSpan.FromMinutes(30), "unexpected dilution timeout");
    var serial = new FakeSerial();
    await using var device = NewDevice(serial, Limits() with
    {
        DilutionStep = TimeSpan.FromMilliseconds(350),
        Completion = TimeSpan.FromSeconds(5)
    });
    await Ready(device, serial);
    var jobs = DilutionJobs(DoubleDilution());
    var run = new DilutionSequenceRunner(device).RunAsync(jobs, CancellationToken.None, (_, _) => { });
    var sn = CheckRequest(await serial.NextWrite(), 0x0016);
    serial.Push(DilutionResult(sn));
    serial.Push(Status(As160State.Diluting, 0));
    await Throws<TimeoutException>(() => run);
    Check(device.NeedsRecovery && serial.WriteCount == 2, "missing idle used a separate timeout or advanced");
}

static async Task DiagnosticRead()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);

    foreach (var example in new (ushort Selector, byte[] Data, string Expected)[]
    {
        (0x0003, As160Parameter.EncodeFloats(-1.5f), "-1.5"),
        (0x0009, As160Parameter.EncodeFloats(2.5f, -3f), "2.5, -3"),
        (0x000A, [0x78, 0x56, 0x34, 0x12], "305419896"),
        (0x200F, [1, 0, 0], "1.0.0")
    })
    {
        var task = device.ReadParameterAsync(Parameter(example.Selector), CancellationToken.None);
        var sn = await ExpectRequest(serial, 0xBBBB, [(byte)(example.Selector >> 8), (byte)example.Selector]);
        serial.Push(Reply((byte)(sn + 1), 0, 0xBBBB, [0, 0]));
        serial.Push(Reply(0, 0, 0, [0, 0x1D]));
        serial.Push(Reply(sn, 0, 0xBBBB, example.Data));
        Check(await task == example.Expected, "readback decoding");
    }

    var combined = device.ReadDualChannelAsync(CancellationToken.None);
    var dualSn = await ExpectRequest(serial, 0xAAAA, []);
    var bigEndian = new byte[16];
    float[] values = [10.5f, 20, 120, 30];
    for (var index = 0; index < values.Length; index++)
        BinaryPrimitives.WriteSingleBigEndian(bigEndian.AsSpan(index * 4), values[index]);
    serial.Push(Reply(dualSn, 0, 0, bigEndian));
    Check((await combined).SequenceEqual(values), "AAAA must use big-endian float32");
}

static async Task DiagnosticWrite()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var pump = Parameter(0x000A);
    var write = device.WriteParameterAsync(pump, "305419896", "", CancellationToken.None);
    var sn = await ExpectRequest(serial, 0x000A, [0x78, 0x56, 0x34, 0x12]);
    serial.Push(Reply(sn, 0, 0, [0, 0xFE]));
    serial.Push(Reply(sn, 0, 0, [0, 0x1D]));
    await Task.Delay(45);
    Check(!write.IsCompleted && serial.WriteCount == 2, "ACK or wrong SN save counted as completion");
    serial.Push(Reply(0, 0, 0, [0, 0x1D]));
    var read = await ExpectRequest(serial, 0xBBBB, [0, 0x0A]);
    serial.Push(Reply(read, 0, 0xBBBB, [0x78, 0x56, 0x34, 0x12]));
    Check(await write == "305419896" && !device.ParameterSavePending && device.PendingParameterReview is null, "save or readback");
    await Throws<ArgumentException>(() => device.WriteParameterAsync(pump, "0", "", CancellationToken.None));
    await Throws<InvalidOperationException>(() => device.WriteParameterAsync(Parameter(0x200F), "1", "", CancellationToken.None));

    var volume = Parameter(0x0004);
    var mismatch = device.WriteParameterAsync(volume, "10", "", CancellationToken.None);
    var volumeSn = await ExpectRequest(serial, 4, As160Parameter.EncodeFloats(10));
    serial.Push(Reply(0, 0, 0, [0, 0x1D]));
    serial.Push(Reply(volumeSn, 0, 0, [0, 0xFE]));
    var readSn = await ExpectRequest(serial, 0xBBBB, [0, 4]);
    serial.Push(Reply(readSn, 0, 0xBBBB, As160Parameter.EncodeFloats(11)));
    await Throws<InvalidDataException>(() => mismatch);
    var review = device.PendingParameterReview ?? throw new InvalidOperationException("mismatch was forgotten");
    Check(review.Parameter == volume && review.Expected == "10" && !device.AcceptReviewedValue(review),
        "mismatched write was cleared without a fresh read");
    await Throws<InvalidOperationException>(() => device.DrawAsync("1", CancellationToken.None));
    await Throws<InvalidOperationException>(() => device.WriteParameterAsync(volume, "10", "", CancellationToken.None));
    var verify = device.ReadParameterAsync(volume, CancellationToken.None);
    var verifySn = await ExpectRequest(serial, 0xBBBB, [0, 4]);
    serial.Push(Reply(verifySn, 0, 0xBBBB, As160Parameter.EncodeFloats(11)));
    Check(await verify == "11" && device.StartProblem() is not null && !device.AcceptReviewedValue(review) &&
        device.PendingParameterReview is { Readback: "11" } current && device.AcceptReviewedValue(current) &&
        device.StartProblem() is null, "mismatch must be explicitly reviewed after reading the current value");

    var rejectedSave = device.WriteParameterAsync(volume, "10", "", CancellationToken.None);
    var rejectSn = await ExpectRequest(serial, 4, As160Parameter.EncodeFloats(10));
    serial.Push(Reply(rejectSn, 0, 0, [0, 0xFE]));
    serial.Push(Reply(0, 0, 0, [1, 0x1D]));
    await Throws<InvalidOperationException>(() => rejectedSave);
    Check(serial.WriteCount == 7 && device.StartProblem() is not null, "failed save was retried or ignored");

    var replacement = new FakeSerial();
    await using var reopened = NewDevice(replacement);
    reopened.CarryOverReview(device);
    var reconnect = reopened.InitializeAsync(CancellationToken.None);
    var versionSn = await ExpectRequest(replacement, 0xBBBB, [0x20, 0x0E]);
    replacement.Push(Reply(versionSn, 0, 0xBBBB, [1, 2, 0]));
    replacement.Push(Status(As160State.Idle, 0));
    await reconnect;
    Check(reopened.PendingParameterReview is { Expected: "10", Readback: null } && reopened.StartProblem() is not null,
        "reconnecting allowed unresolved settings to be ignored");
    await Throws<InvalidOperationException>(() => reopened.MoveTrayAsync(true, CancellationToken.None));
    Check(replacement.WriteCount == 1, "reconnecting unlocked motion before reading the parameter");
}

static async Task DiagnosticSaveTimeout()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial, Limits() with { ParameterSave = TimeSpan.FromMilliseconds(210) });
    await Ready(device, serial);
    var volume = Parameter(0x0004);
    var write = device.WriteParameterAsync(volume, "15", "", CancellationToken.None);
    var sn = await ExpectRequest(serial, 4, As160Parameter.EncodeFloats(15));
    serial.Push(Reply(sn, 0, 0, [0, 0xFE]));
    await Throws<TimeoutException>(() => write);
    Check(device.ParameterSavePending && device.StartProblem() is not null, "unknown save state was discarded");
    await Throws<InvalidOperationException>(() => device.InjectUntilValveSwitchedAsync(Request(), CancellationToken.None));
    await Throws<InvalidOperationException>(() => device.ReadParameterAsync(volume, CancellationToken.None));
    await Throws<InvalidOperationException>(() => device.WriteParameterAsync(volume, "16", "", CancellationToken.None));
    Check(serial.WriteCount == 2, "a second write was sent with outstanding save");
    serial.Push(Reply(0, 0, 0, [0, 0x1D]));
    await Until(() => !device.ParameterSavePending, "delayed save arrived");
    Check(device.StartProblem() is not null, "delayed save was accepted without verification");
    var verify = device.ReadParameterAsync(volume, CancellationToken.None);
    var verifySn = await ExpectRequest(serial, 0xBBBB, [0, 4]);
    serial.Push(Reply(verifySn, 0, 0xBBBB, As160Parameter.EncodeFloats(15)));
    Check(await verify == "15" && device.PendingParameterReview is { Readback: "15" } current &&
        device.AcceptReviewedValue(current), "failed to review a delayed save");
    var next = device.WriteParameterAsync(volume, "16", "", CancellationToken.None);
    var nextSn = await ExpectRequest(serial, 4, As160Parameter.EncodeFloats(16));
    serial.Push(Reply(nextSn, 0, 0, [1, 0xFE]));
    await Throws<InvalidOperationException>(() => next);
    Check(!device.ParameterSavePending && device.StartProblem() is null, "definitive rejection prevents unnecessary lockout");
}

static async Task DiagnosticCalibration()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var calibration = device.WriteParameterAsync(Parameter(7), "2.5", "-3", CancellationToken.None);
    var sn = await ExpectRequest(serial, 7, As160Parameter.EncodeFloats(2.5f, -3));
    serial.Push(Reply(0, 0, 0, [0, 0x1D]));
    serial.Push(Reply(sn, 0, 0, [0, 0x27]));
    serial.Push(Status(As160State.Idle, 0));
    await Task.Delay(45);
    Check(!calibration.IsCompleted && serial.WriteCount == 2, "completed a calibration without XY result");
    serial.Push(Reply(sn, 0, 0, [0, 0]));
    serial.Push(Status(As160State.Idle, 0));
    var read = await ExpectRequest(serial, 0xBBBB, [0, 7]);
    serial.Push(Reply(read, 0, 0xBBBB, As160Parameter.EncodeFloats(2.5f, -3)));
    Check(await calibration == "2.5, -3" && !device.NeedsRecovery, "calibration did not settle");
}

static async Task DiagnosticTray()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    foreach (var eject in new[] { false, true })
    {
        var motion = device.MoveTrayAsync(eject, CancellationToken.None);
        var sn = await ExpectRequest(serial, 0x000D, [(byte)(eject ? 1 : 0)]);
        serial.Push(Reply((byte)(sn + 1), 0, 0, [0, eject ? (byte)0x0D : (byte)0x1A]));
        serial.Push(Reply(sn, 0, 0, [0, eject ? (byte)0x1A : (byte)0x0D]));
        serial.Push(Status(As160State.Idle, 0));
        await Task.Delay(40);
        Check(!motion.IsCompleted, "wrong motion action or SN completed tray command");
        serial.Push(Reply(sn, 0, 0, [0, eject ? (byte)0x0D : (byte)0x1A]));
        serial.Push(Status(As160State.Idle, 0));
        await motion;
    }

    var failure = device.MoveTrayAsync(true, CancellationToken.None);
    var failedSn = await ExpectRequest(serial, 0x000D, [1]);
    serial.Push(Reply(failedSn, 0, 0, [1, 0x0D]));
    await Throws<InvalidOperationException>(() => failure);
    Check(device.NeedsRecovery && serial.WriteCount == 4, "motion failure was retried or ignored");
}

static async Task DiagnosticActions()
{
    var serial = new FakeSerial();
    await using var device = NewDevice(serial);
    await Ready(device, serial);
    var cases = new (ushort Function, byte[] Data, byte Action, Func<Task> Run)[]
    {
        (0x000C, [], 0xFE, () => device.SelfTestAsync(CancellationToken.None)),
        (0x0002, As160Parameter.EncodeFloats(2, 25, 1), 2, () => device.CleanAsync("2", "25", true, CancellationToken.None)),
        (0x0014, As160Parameter.EncodeFloats(20), 0x14, () => device.DrawAsync("20", CancellationToken.None)),
        (0x0013, [1], 0x23, () => device.SelectSksAsync(false, CancellationToken.None)),
        (0x0013, [2], 0x24, () => device.SelectSksAsync(true, CancellationToken.None)),
        (0x1001, As160Parameter.EncodeFloats(1), 0xFE, () => device.SetTriggerModeAsync(true, CancellationToken.None))
    };
    foreach (var step in cases)
    {
        var run = step.Run();
        var sn = await ExpectRequest(serial, step.Function, step.Data);
        if (step.Function == 0x000C)
            serial.Push(Status(As160State.SelfTest, 0));
        serial.Push(Reply(sn, 0, 0, [0, step.Action]));
        if (step.Function != 0x1001)
            serial.Push(Status(As160State.Idle, 0));
        await run;
    }
    await Throws<ArgumentException>(() => device.DrawAsync("NaN", CancellationToken.None));
    Check(serial.WriteCount == 1 + cases.Length, "invalid volume reached the serial port");
}

static As160Parameter Parameter(ushort code) => As160Parameter.All.Single(parameter => parameter.Selector == code);

static async Task<byte> ExpectRequest(FakeSerial serial, ushort function, byte[] payload)
{
    var wire = await serial.NextWrite();
    var sn = CheckRequest(wire, function);
    var body = ReadWireBody(wire);
    Check(body[9] == payload.Length && body[10..^2].SequenceEqual(payload), $"payload of 0x{function:X4}");
    return sn;
}

static DilutionRow[] DoubleDilution() =>
    [new() { Number = 1, Source = "L-1", Factor = "500", Intermediate = "R-1", Destination = "R-2" }];

static IReadOnlyList<DilutionJob> DilutionJobs(DilutionRow[] rows)
{
    var planner = new DilutionPlanner(InstrumentProfile.Ic160);
    return DilutionSequenceRunner.CreateJobs(rows, planner.Create(rows, new HashSet<string>(), calculated: true));
}

static byte[] DilutionResult(byte sn, float result = 0, float group = 0)
{
    var data = new byte[8];
    BinaryPrimitives.WriteSingleLittleEndian(data, result);
    BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(4), group);
    return Reply(sn, 3, 0, data);
}

static float[] ReadVolumes(byte[] data) => Enumerable.Range(0, 6)
    .Select(index => BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(index * 4))).ToArray();

static byte CheckDilutionWrite(byte[] wire, float[] fields)
{
    var body = ReadWireBody(wire);
    Check(body[9] == 24 && ReadVolumes(body[10..34]).SequenceEqual(fields), "0016 group does not match validated plan");
    return CheckRequest(wire, 0x0016);
}

static As160Device NewDevice(FakeSerial serial, As160Timeouts? limits = null) =>
    new("mock", serial, limits ?? Limits());

static As160Timeouts Limits() => new(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3),
    TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));

static InjectionRequest Request() =>
    new("R-80", 25.5m, new(Guid.NewGuid(), "Test", WashMode.None, 0, InjectionMode.FullLoop, 0.75m));

static async Task Ready(As160Device device, FakeSerial serial)
{
    var operation = device.QueryVersionAsync(CancellationToken.None);
    var sn = CheckRequest(await serial.NextWrite(), 0xBBBB);
    serial.Push(Reply(sn, 0, 0xBBBB, [1, 2, 0]));
    serial.Push(Status(As160State.Idle, 0));
    await operation;
    await Until(() => device.StartProblem() is null, "open and idle");
}

static byte CheckRequest(byte[] wire, ushort function)
{
    var body = ReadWireBody(wire);
    Check(body[2] == 1 && body[3] != 0 && body[7] == (byte)(function >> 8) &&
        body[8] == (byte)function, $"expected request 0x{function:X4}");
    return body[3];
}

static byte[] ReadWireBody(byte[] wire)
{
    var body = new List<byte>();
    for (var index = 2; index < wire.Length - 2; index++)
    {
        if (wire[index] == 0xFC)
            index++;
        body.Add(wire[index]);
    }
    return body.ToArray();
}

static byte[] Status(As160State state, byte sks) => Reply(0, 1, 0x1000, [(byte)state, sks]);

static byte[] Reply(byte sn, byte command, ushort function, byte[] data)
{
    byte[] body = [1, 0xF1, 3, sn, command, 0, (byte)(3 + data.Length),
        (byte)(function >> 8), (byte)function, (byte)data.Length, .. data];
    var sum = body.Sum(value => (int)value);
    var frame = new List<byte> { 0xFF, 0xFB };
    foreach (var value in body.Concat([(byte)(sum >> 8), (byte)sum]))
    {
        if (value is 0xFB or 0xFC or 0xFE or 0xFF)
            frame.Add(0xFC);
        frame.Add(value);
    }
    frame.AddRange([0xFF, 0xFE]);
    return frame.ToArray();
}

static async Task Until(Func<bool> ready, string description)
{
    for (var attempt = 0; attempt < 200; attempt++)
    {
        if (ready())
            return;
        await Task.Delay(10);
    }
    throw new InvalidOperationException($"Timed out: {description}");
}

static void Check(bool ok, string description)
{
    if (!ok)
        throw new InvalidOperationException(description);
}

static async Task Throws<T>(Func<Task> action) where T : Exception
{
    try
    {
        await action();
    }
    catch (T)
    {
        return;
    }
    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}

internal sealed class FailsSecondInjection : IInjectionDevice
{
    public List<string> Positions { get; } = [];

    public Task InjectUntilValveSwitchedAsync(InjectionRequest request, CancellationToken token)
    {
        Positions.Add(request.Position);
        return Positions.Count == 2 ? Task.FromException(new InvalidOperationException("test fault")) : Task.CompletedTask;
    }
}

internal sealed class FakeSerial : IAs160Transport
{
    private readonly BlockingCollection<byte[]> _receive = new();
    private readonly Channel<byte[]> _send = Channel.CreateUnbounded<byte[]>();
    private int _writeCount;
    public int WriteCount => Volatile.Read(ref _writeCount);
    public volatile bool Broken;
    public volatile bool Disposed;

    public void Push(byte[] bytes) => _receive.Add(bytes);

    public int Read(byte[] buffer)
    {
        if (Broken)
            throw new IOException("test unplug");
        if (!_receive.TryTake(out var bytes, 20))
            return 0;
        bytes.CopyTo(buffer, 0);
        return bytes.Length;
    }

    public void Write(byte[] bytes)
    {
        Interlocked.Increment(ref _writeCount);
        _send.Writer.TryWrite(bytes);
    }

    public Task<byte[]> NextWrite() =>
        _send.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));

    public void Dispose()
    {
        _receive.Dispose();
        _send.Writer.TryComplete();
        Disposed = true;
    }
}
