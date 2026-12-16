namespace Wolverine.Bobcat.EventModel.Tests.Clinic;

// For Bug_6714_dcb_scaffold_gaps (Wolverine 7.2 rehearsal, HotelManagement take 2): a DCB model's shape, renamed. Suites
// are booked by lodgers; nothing lives on an aggregate's stream, every event is read by its tags

public readonly record struct SuiteNumber(int Value);
public readonly record struct LodgerEmail(string Value);
public readonly record struct StayId(Guid Value);

public record SuiteAdded(SuiteNumber SuiteNumber, string SuiteType);
public record LodgerRegistered(LodgerEmail Email, string Name);
public record SuiteCleaned(SuiteNumber SuiteNumber);

public record BookSuite(LodgerEmail Email, SuiteNumber SuiteNumber, DateOnly CheckIn, DateOnly CheckOut);
public record SuiteBooked(StayId StayId, SuiteNumber SuiteNumber, LodgerEmail Email, DateOnly CheckIn, DateOnly CheckOut);
public record SuiteVacated(StayId StayId, SuiteNumber SuiteNumber, LodgerEmail Email, DateTimeOffset VacatedAt);

// A stub declared ahead of the scaffold, with no Apply methods yet
public partial class BookSuiteDecision;

// The weekly window the maintainer rolls every suite behind through, and its to-do list
public record SuiteWindowOpened(DateOnly WeekOf);
public record RollSuite(SuiteNumber SuiteNumber, DateOnly FromNight, DateOnly ThroughNight);
public record SuiteRolled(SuiteNumber SuiteNumber, DateOnly FromNight, DateOnly ThroughNight);

public partial class RollSuiteDecision;

public class SuiteHorizon
{
    public Guid Id { get; set; }
    public DateOnly SeededThrough { get; set; }
}

// The commands that put the other events on the suite's, the lodger's and the stay's tags
public record AddSuite(SuiteNumber SuiteNumber, string SuiteType);
public record RegisterLodger(LodgerEmail Email, string Name);
public record CleanSuite(SuiteNumber SuiteNumber);
public record VacateSuite(StayId StayId, SuiteNumber SuiteNumber, LodgerEmail Email);
