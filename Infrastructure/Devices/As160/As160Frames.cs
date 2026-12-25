using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Autosampler.Infrastructure.Devices.As160;

internal sealed record As160Segment(ushort Function, byte[] Data);
internal sealed record As160Frame(byte Sequence, byte Command, IReadOnlyList<As160Segment> Segments);
internal sealed record As160ReceivedFrame(byte[] Wire, As160Frame? Frame, string? Error);

internal static class As160Frames
{
    public const int BufferSize = 1024;
    internal const byte Marker = 0xFF;
    internal const byte Start = 0xFB;
    internal const byte End = 0xFE;
    internal const byte Escape = 0xFC;

    public static byte[] Request(byte sequence, ushort function, ReadOnlySpan<byte> data)
    {
        if (sequence == 0 || data.Length > byte.MaxValue)
            throw new ArgumentOutOfRangeException(sequence == 0 ? nameof(sequence) : nameof(data));

        var body = new byte[12 + data.Length];
        body[0] = 0x01;
        body[1] = 0xF1;
        body[2] = 0x01;
        body[3] = sequence;
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(5), (ushort)(3 + data.Length));
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(7), function);
        body[9] = (byte)data.Length;
        data.CopyTo(body.AsSpan(10));
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(body.Length - 2), Sum(body.AsSpan(0, body.Length - 2)));

        var wire = new List<byte>(body.Length + 4) { Marker, Start };
        foreach (var value in body)
        {
            if (IsReserved(value))
                wire.Add(Escape);
            wire.Add(value);
        }
        wire.Add(Marker);
        wire.Add(End);
        return wire.ToArray();
    }

    internal static bool IsReserved(byte value) => value is Marker or Start or End or Escape;

    internal static As160ReceivedFrame Decode(byte[] wire, ReadOnlySpan<byte> body)
    {
        As160ReceivedFrame Reject(string error) => new(wire, null, error);

        if (body.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(body[5..]) != body.Length - 9)
            return Reject("帧长度不符");
        var content = body[..^2];
        if (Sum(content) != BinaryPrimitives.ReadUInt16BigEndian(body[^2..]))
            return Reject("累加和不符");
        if (body[0] != 0x01 || body[1] != 0xF1 || body[2] != 0x03)
            return Reject("设备应答地址或帧类型不符");

        var segments = new List<As160Segment>();
        var data = content[7..];
        while (!data.IsEmpty)
        {
            if (data.Length < 3 || data.Length < 3 + data[2])
                return Reject("功能段长度不符");
            var length = data[2];
            segments.Add(new(BinaryPrimitives.ReadUInt16BigEndian(data), data.Slice(3, length).ToArray()));
            data = data[(3 + length)..];
        }
        return new(wire, new(body[3], body[4], segments), null);
    }

    private static ushort Sum(ReadOnlySpan<byte> bytes)
    {
        var value = 0;
        foreach (var item in bytes)
            value += item;
        return (ushort)(value & 0xFFFF);
    }
}

internal sealed class As160FrameReader
{
    private enum State { Search, Header, Body, Escaped, EndMarker }

    private readonly List<byte> _wire = new(As160Frames.BufferSize);
    private readonly List<byte> _body = new(As160Frames.BufferSize);
    private State _state;

    public IReadOnlyList<As160ReceivedFrame> Feed(ReadOnlySpan<byte> bytes)
    {
        var frames = new List<As160ReceivedFrame>();
        foreach (var value in bytes)
        {
            if (_state is State.Body or State.Escaped or State.EndMarker)
            {
                _wire.Add(value);
                if (_wire.Count > As160Frames.BufferSize)
                {
                    Reject("帧超过 1024 字节", value, frames);
                    continue;
                }
            }

            switch (_state)
            {
                case State.Search:
                    if (value == As160Frames.Marker)
                        _state = State.Header;
                    break;
                case State.Header:
                    if (value == As160Frames.Start)
                        Begin();
                    else if (value != As160Frames.Marker)
                        _state = State.Search;
                    break;
                case State.Body:
                    if (value == As160Frames.Escape)
                        _state = State.Escaped;
                    else if (value == As160Frames.Marker)
                        _state = State.EndMarker;
                    else if (value == As160Frames.Start && _wire[^2] == As160Frames.Marker)
                    {
                        frames.Add(new(_wire.ToArray(), null, "上一帧缺少帧尾"));
                        Begin();
                    }
                    else if (As160Frames.IsReserved(value))
                        Reject("帧体出现未转义的保留字节", value, frames);
                    else
                        _body.Add(value);
                    break;
                case State.Escaped:
                    if (As160Frames.IsReserved(value))
                    {
                        _body.Add(value);
                        _state = State.Body;
                    }
                    else
                        Reject("无效转义", value, frames);
                    break;
                case State.EndMarker:
                    if (value == As160Frames.End)
                    {
                        frames.Add(As160Frames.Decode(_wire.ToArray(), CollectionsMarshal.AsSpan(_body)));
                        _state = State.Search;
                    }
                    else if (value == As160Frames.Start)
                    {
                        frames.Add(new(_wire.ToArray(), null, "上一帧缺少帧尾"));
                        Begin();
                    }
                    else
                        Reject("无效帧尾", value, frames);
                    break;
            }
        }
        return frames;
    }

    private void Begin()
    {
        _wire.Clear();
        _body.Clear();
        _wire.Add(As160Frames.Marker);
        _wire.Add(As160Frames.Start);
        _state = State.Body;
    }

    private void Reject(string reason, byte last, List<As160ReceivedFrame> frames)
    {
        frames.Add(new(_wire.ToArray(), null, reason));
        _state = last == As160Frames.Marker ? State.Header : State.Search;
    }
}
