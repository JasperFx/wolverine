namespace Wolverine.Bobcat.EventModel.Tests.Clock6703;

// For Bug_6703_translation_with_a_raw_json_listener: the weekly clock's message, read as raw JSON, and what the translation
// records of it
public record WeekElapsed6703(Guid BookingWindow6703Id, int Week);
public record BookingWindowExtended6703(Guid BookingWindow6703Id, int Week);

public class BookingWindow6703
{
    public Guid Id { get; set; }
}

// The handler written after the first scaffold, included in a host only when a test says it is written
public static class WeekElapsed6703Handler
{
    public static BookingWindowExtended6703 Handle(WeekElapsed6703 command) => new(command.BookingWindow6703Id, command.Week);
}
