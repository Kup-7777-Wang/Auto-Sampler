using System.Globalization;

namespace Autosampler.Application.Common;

public static class SequenceInput
{
    public static bool TryNumber(string text, out decimal value) =>
        decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out value);

    public static string Number(decimal value) => value.ToString("0.############################",
        CultureInfo.InvariantCulture);

    public static bool TryAcquisitionSeconds(string text, out int seconds)
    {
        seconds = 0;
        if (!TryNumber(text, out var minutes) || minutes < 0 || minutes > int.MaxValue / 60m + 1m)
            return false;

        var roundedSeconds = decimal.Round(minutes * 60m, 0, MidpointRounding.AwayFromZero);
        if (roundedSeconds > int.MaxValue)
            return false;

        seconds = (int)roundedSeconds;
        return true;
    }

    public static string MinutesFromLegacyTime(string text) =>
        TryLegacyTime(text, out var seconds) ? Number(decimal.Round(seconds / 60m, 4)) : text;

    private static bool TryLegacyTime(string text, out int seconds)
    {
        seconds = 0;
        var parts = text.Trim().Split(':');
        if (parts.Length == 1)
            return TryInteger(parts[0], out seconds);
        if (parts.Length is < 2 or > 3)
            return false;

        long total = 0;
        for (var index = 0; index < parts.Length; index++)
        {
            if (!TryInteger(parts[index], out var part) || (index > 0 && part >= 60))
                return false;
            total = total * 60 + part;
        }
        if (total > int.MaxValue)
            return false;
        seconds = (int)total;
        return true;
    }

    private static bool TryInteger(string value, out int result) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);

    public static string Time(int seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }
}
