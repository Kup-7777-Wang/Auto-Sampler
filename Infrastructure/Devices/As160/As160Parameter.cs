using System.Buffers.Binary;
using System.Globalization;
using System.IO;

namespace Autosampler.Infrastructure.Devices.As160;

internal enum As160ParameterKind { Number, PositiveVolume, Coordinates, PumpSpeed, Version }

internal sealed record As160Parameter(ushort Selector, string Label, As160ParameterKind Kind)
{
    public static IReadOnlyList<As160Parameter> All { get; } =
    [
        new(0x0003, "取样针高度", As160ParameterKind.Number),
        new(0x0004, "注射泵体积", As160ParameterKind.PositiveVolume),
        new(0x0005, "单通道定量环体积", As160ParameterKind.PositiveVolume),
        new(0x0006, "单通道吸样管体积", As160ParameterKind.PositiveVolume),
        new(0x0007, "L 盘首点校准", As160ParameterKind.Coordinates),
        new(0x0008, "R 盘首点校准", As160ParameterKind.Coordinates),
        new(0x0009, "清洗位校准", As160ParameterKind.Coordinates),
        new(0x000A, "泵速度", As160ParameterKind.PumpSpeed),
        new(0x000F, "A 通道吸样管体积", As160ParameterKind.PositiveVolume),
        new(0x0010, "A 通道定量环体积", As160ParameterKind.PositiveVolume),
        new(0x0011, "B 通道吸样管体积", As160ParameterKind.PositiveVolume),
        new(0x0012, "B 通道定量环体积", As160ParameterKind.PositiveVolume),
        new(0x200E, "进样器版本", As160ParameterKind.Version),
        new(0x200F, "触发板版本", As160ParameterKind.Version)
    ];

    public bool IsCalibration => Kind == As160ParameterKind.Coordinates;
    public bool Writable => Kind != As160ParameterKind.Version;
    public int Length => IsCalibration ? 8 : Writable ? 4 : 3;

    public byte[] Encode(string value, string second)
    {
        if (!Writable)
            throw new InvalidOperationException("该参数只能读取。");
        if (Kind == As160ParameterKind.PumpSpeed)
        {
            if (!uint.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var speed) || speed == 0)
                throw new ArgumentException("泵速度须为 1～4294967295 的整数。");
            var data = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(data, speed);
            return data;
        }

        var first = ParseFloat(value, IsCalibration ? "校准参数 1" : Label, Kind == As160ParameterKind.PositiveVolume);
        return IsCalibration ? EncodeFloats(first, ParseFloat(second, "校准参数 2")) : EncodeFloats(first);
    }

    public string Format(byte[] data)
    {
        if (data.Length != Length)
            throw new InvalidDataException($"「{Label}」应答长度无效。");
        return Kind switch
        {
            As160ParameterKind.Version => string.Join(".", data),
            As160ParameterKind.PumpSpeed => BinaryPrimitives.ReadUInt32LittleEndian(data).ToString(CultureInfo.InvariantCulture),
            As160ParameterKind.Coordinates => $"{FormatFloat(BinaryPrimitives.ReadSingleLittleEndian(data))}, " +
                FormatFloat(BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(4))),
            _ => FormatFloat(BinaryPrimitives.ReadSingleLittleEndian(data))
        };
    }

    public static float ParseFloat(string text, string field, bool positive = false)
    {
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !float.IsFinite(value) || positive && value <= 0)
            throw new ArgumentException(positive ? $"「{field}」须为大于 0 的有限数值。" : $"「{field}」须为有限数值。");
        return value;
    }

    public static string FormatFloat(float value)
    {
        if (!float.IsFinite(value))
            throw new InvalidDataException("设备返回了无效的数值。");
        return value.ToString("G9", CultureInfo.InvariantCulture);
    }

    public static byte[] EncodeFloats(params float[] values)
    {
        var data = new byte[values.Length * 4];
        for (var index = 0; index < values.Length; index++)
            BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(index * 4), values[index]);
        return data;
    }
}
