using System.Globalization;

namespace Wolverine.Bobcat.EventModel;

/// <summary>
/// GH-6714. A date or time from a model's example as the C# a specification states it with: a constructor,
/// <c>new DateOnly(2026, 8, 1)</c>, never <c>DateOnly.Parse("2026-08-01")</c>. <c>bobcat preview</c> reads a constructor
/// of literals as a value and shows a <c>Parse</c> call as code, so in the HotelManagement rehearsal switching took the
/// suite from 45% to 71% of its steps read as sentences. Each returns null for text that is not one, or that a
/// constructor cannot say exactly (a fraction of a millisecond), and the caller keeps its own fallback.
/// </summary>
internal static class DateLiterals
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary><c>new DateOnly(2026, 8, 1)</c>.</summary>
    public static string? DateOnlyOf(string text)
        => DateOnly.TryParse(text.Trim(), Invariant, DateTimeStyles.None, out var date) ? Of(date) : null;

    /// <summary><c>new DateOnly(2026, 8, 1)</c>.</summary>
    public static string Of(DateOnly date) => $"new DateOnly({date.Year}, {date.Month}, {date.Day})";

    /// <summary>
    /// <c>new DateTimeOffset(2026, 9, 12, 9, 15, 0, TimeSpan.Zero)</c>, with the milliseconds when there are some; text with
    /// no offset is read as UTC, as the specifications' clock reads it.
    /// </summary>
    public static string? DateTimeOffsetOf(string text)
        => DateTimeOffset.TryParse(text.Trim(), Invariant, DateTimeStyles.AssumeUniversal, out var at) ? Of(at) : null;

    /// <inheritdoc cref="DateTimeOffsetOf"/>
    public static string? Of(DateTimeOffset at)
    {
        if (time(at.TimeOfDay) is not { } clock) return null;

        var offset = at.Offset switch
        {
            { Ticks: 0 } => "TimeSpan.Zero",
            { Seconds: 0, Minutes: 0 } whole => $"TimeSpan.FromHours({whole.Hours})",
            { Seconds: 0 } span => $"new TimeSpan({span.Hours}, {span.Minutes}, 0)",
            _ => null
        };

        return offset is null ? null : $"new DateTimeOffset({at.Year}, {at.Month}, {at.Day}, {clock}, {offset})";
    }

    /// <summary>
    /// <c>new DateTime(2026, 8, 1)</c> for a date, <c>new DateTime(2026, 8, 1, 9, 30, 0)</c> with a time of day, and
    /// <c>DateTimeKind.Utc</c> after it when the text says UTC (<c>Z</c>). Text with any other offset is left to the caller.
    /// </summary>
    public static string? DateTimeOf(string text)
    {
        var trimmed = text.Trim();
        if (!DateTime.TryParse(trimmed, Invariant, DateTimeStyles.RoundtripKind, out var at) || at.Kind == DateTimeKind.Local) return null;

        var kind = at.Kind == DateTimeKind.Utc ? ", DateTimeKind.Utc" : "";
        if (at.TimeOfDay == TimeSpan.Zero && kind.Length == 0) return $"new DateTime({at.Year}, {at.Month}, {at.Day})";

        return time(at.TimeOfDay) is { } clock ? $"new DateTime({at.Year}, {at.Month}, {at.Day}, {clock}{kind})" : null;
    }

    /// <summary><c>new TimeOnly(11, 0)</c>, with the seconds and milliseconds when there are some.</summary>
    public static string? TimeOnlyOf(string text)
    {
        if (!TimeOnly.TryParse(text.Trim(), Invariant, DateTimeStyles.None, out var time)) return null;
        if (time.Ticks % TimeSpan.TicksPerMillisecond != 0) return null;

        return (time.Second, time.Millisecond) switch
        {
            (0, 0) => $"new TimeOnly({time.Hour}, {time.Minute})",
            (_, 0) => $"new TimeOnly({time.Hour}, {time.Minute}, {time.Second})",
            _ => $"new TimeOnly({time.Hour}, {time.Minute}, {time.Second}, {time.Millisecond})"
        };
    }

    // "9, 15, 0" or "9, 15, 0, 250": the time-of-day arguments the constructors take; null below a millisecond
    private static string? time(TimeSpan time)
    {
        if (time.Ticks % TimeSpan.TicksPerMillisecond != 0) return null;
        var clock = $"{time.Hours}, {time.Minutes}, {time.Seconds}";
        return time.Milliseconds == 0 ? clock : $"{clock}, {time.Milliseconds}";
    }
}
