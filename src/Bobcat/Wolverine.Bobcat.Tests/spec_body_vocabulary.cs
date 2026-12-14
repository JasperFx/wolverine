using System.Reflection;
using Bobcat;
using Bobcat.CritterStack;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using Wolverine.Bobcat.Tests.ConsistencyBoundaries;

// GH-6022: the vocabulary declares [EventModelAct(ActKind)] and [EventModelOutcome] (Bobcat 1.2.2, JasperFx/bobcat#861),
// so the SpecificationBody Bobcat's generator derives for a projected spec states its refusals, its consistency
// boundary, its scheduled messages and its time steps. The specs below are [Fact(Explicit = true)]: they exist to
// be compiled, the body is read from the descriptor the generator emitted into this build, and a null service
// provider never runs.

namespace Wolverine.Bobcat.Tests.SpecBodies.Trials
{
    public record StartTrial(Guid Id);
    public record ExtendTrial(Guid Id, int Days);
    public record TrialStarted(Guid Id);
    public record TrialExpired(Guid Id);
    public record TrialReminder(Guid Id);
    public record TrialEnded(Guid Id);
    public record TrialNoticed(Guid Id);
    public class Trial { public Guid Id { get; set; } }
    public class TrialAlreadyEndedException : Exception;
}

namespace Wolverine.Bobcat.Tests.SpecBodies.Specs
{
    using Trials;

    [BobcatFeature("Trials")]
    public class trial_specs : WolverineSpec
    {
        public trial_specs() : base((IServiceProvider)null!) { }

        [Fact(Explicit = true), BobcatSlice(SliceName = "Extending an ended trial")]
        public async Task an_ended_trial_cannot_be_extended()
        {
            var id = Guid.NewGuid();
            await GivenEvents<Trial>(id, new TrialStarted(id));

            await WhenReceived(new ExtendTrial(id, 30));

            ThenRefusedWith("The trial has ended", 30, "days");
            ThenNoEvents();
        }

        [Fact(Explicit = true), BobcatSlice(SliceName = "ExtendTrialByNothing")]
        public async Task a_trial_is_not_extended_by_nothing()
        {
            await WhenReceived(new ExtendTrial(Guid.NewGuid(), 0));

            ThenValidationFails("'Days' must be greater than '0'.");
        }

        [Fact(Explicit = true), BobcatSlice(SliceName = "ExtendEndedTrial")]
        public async Task an_ended_trial_refuses_with_its_own_exception()
        {
            await WhenReceived(new ExtendTrial(Guid.NewGuid(), 30));

            ThenRefusedWith("The trial has ended");
            ThenRefusedWith<TrialAlreadyEndedException>();
        }

        [Fact(Explicit = true), BobcatSlice(SliceName = "TrialExpiry")]
        public async Task a_trial_expires_when_its_time_is_up()
        {
            var id = Guid.NewGuid();
            await WhenReceived(new StartTrial(id));
            ThenMessageScheduled<TrialExpired>(TimeSpan.FromDays(14));

            await WhenTimePasses(TimeSpan.FromDays(14));

            ThenMessageSent<TrialEnded>();
        }

        [Fact(Explicit = true), BobcatSlice(SliceName = "TrialReminders")]
        public async Task the_scheduled_reminder_is_sent()
        {
            var id = Guid.NewGuid();
            await WhenReceived(new StartTrial(id));
            ThenMessageScheduled(new TrialReminder(id));
            ThenMessagesScheduled(typeof(TrialExpired), typeof(TrialReminder));

            await WhenScheduledMessagesAreExecuted();

            ThenMessageSent<TrialNoticed>();
        }

        [Fact(Explicit = true), BobcatSlice(SliceName = "TrialNotices")]
        public async Task a_published_notice_is_handled()
        {
            await WhenPublished(new TrialNoticed(Guid.Empty));
        }

        [Fact(Explicit = true), BobcatSlice(SliceName = "Claiming a badge")]
        public async Task a_badge_is_claimed_within_the_conference()
        {
            var theConference = new ConferenceId(Guid.NewGuid());
            var theAttendee = new AttendeeId("ATT-1");

            await WhenReceived(new ClaimBadge(theConference, theAttendee));

            ThenTheConsistencyBoundaryIs(EventTagQuery.For(theConference).AndEventsOfType<BadgeClaimed, BadgeRevoked>());
            ThenAConcurrentEventWouldConflict<BadgeClaimed>(theConference, new AttendeeId("ATT-99"));
            ThenAConcurrentEventWouldConflict(Specify<BadgeRevoked>().Tagged(theConference));
            ThenAConcurrentEventWouldNotConflict<SessionProposed>(theConference);
        }

        [Fact(Explicit = true), BobcatSlice(SliceName = "ClaimBadgeForALedger")]
        public async Task a_badge_is_claimed_against_the_ledgers_boundary()
        {
            var theConference = new ConferenceId(Guid.NewGuid());

            await WhenReceived(new ClaimBadge(theConference, new AttendeeId("ATT-1")));

            ThenTheConsistencyBoundaryIs<BadgeLedger>(EventTagQuery.For(theConference));
            ThenAConcurrentEventWouldNotConflict(Specify<SessionProposed>().Tagged(theConference));
        }
    }

    [BobcatFeature("Trials on the store alone")]
    public class store_only_trial_specs : CritterStackSpec
    {
        public store_only_trial_specs() : base((IServiceProvider)null!) { }

        [Fact(Explicit = true), BobcatSlice(SliceName = "TrialClock")]
        public async Task the_clock_runs_past_the_trial()
        {
            var id = Guid.NewGuid();
            await GivenEvents<Trial>(id, new TrialStarted(id));

            WhenTheClockAdvancesBy(TimeSpan.FromDays(15));

            ThenNoEvents();
        }

        [Fact(Explicit = true), BobcatSlice(SliceName = "TrialTime")]
        public async Task time_passes_on_the_store_alone()
        {
            var id = Guid.NewGuid();
            await GivenEvents<Trial>(id, new TrialStarted(id));

            WhenTimePasses(TimeSpan.FromHours(36));
        }
    }
}

namespace Wolverine.Bobcat.Tests.SpecBodies
{
    /// <summary>
    /// GH-6022: a projected spec's generated body, read from the descriptor Bobcat's generator emitted into this
    /// build -- the same one <c>describe-event-model --specs</c> and a monitor read.
    /// </summary>
    public class SpecBodyTests
    {
        private static SpecificationBody bodyOf(string slice)
            => GeneratedEventModel.For(typeof(SpecBodyTests).Assembly)!.Slices.Single(x => x.Name == slice)
                .Specifications.ShouldHaveSingleItem().Body.ShouldNotBeNull();

        [Fact]
        public void a_refusal_reaches_the_body_with_its_reason_and_the_constants_it_mentions()
        {
            var body = bodyOf("Extending an ended trial");

            body.Act.ShouldNotBeNull().Kind.ShouldBe(SpecificationActKind.MessageReceived);
            body.Refuses.ShouldBeTrue();

            var refusal = body.Outcomes[0];
            refusal.Kind.ShouldBe(SpecificationOutcomeKind.Refusal);
            refusal.RefusalKind.ShouldBe(SpecificationRefusalKind.Refused);
            refusal.Reason.ShouldBe("The trial has ended");
            refusal.Mentioned.ShouldBe(["30", "days"]);

            body.Outcomes[1].Kind.ShouldBe(SpecificationOutcomeKind.NothingEmitted);
            body.Outcomes.Count.ShouldBe(2);
        }

        [Fact]
        public void a_validation_failure_is_a_refusal_of_the_validation_kind()
        {
            var refusal = bodyOf("ExtendTrialByNothing").Outcomes.ShouldHaveSingleItem();

            refusal.Kind.ShouldBe(SpecificationOutcomeKind.Refusal);
            refusal.RefusalKind.ShouldBe(SpecificationRefusalKind.Validation);
            refusal.Reason.ShouldBe("'Days' must be greater than '0'.");
        }

        [Fact]
        public void a_refusal_by_exception_type_is_a_refusal_with_no_reason()
        {
            var outcomes = bodyOf("ExtendEndedTrial").Outcomes;

            outcomes.Select(x => x.Kind).ShouldBe([SpecificationOutcomeKind.Refusal, SpecificationOutcomeKind.Refusal]);
            outcomes[0].Reason.ShouldBe("The trial has ended");
            outcomes[0].Mentioned.ShouldBeEmpty();

            // ThenRefusedWith<TException>() has no reason to give: the kind is stated, the slot is left empty
            outcomes[1].Reason.ShouldBeNull();
            outcomes[1].RefusalKind.ShouldBe(SpecificationRefusalKind.Refused);
        }

        [Fact]
        public void time_passing_is_the_act_and_carries_the_span_as_the_spec_wrote_it()
        {
            var body = bodyOf("TrialExpiry");

            var act = body.Act.ShouldNotBeNull();
            act.Kind.ShouldBe(SpecificationActKind.TimeAdvances);

            // A TimeSpan is never a compile-time constant, so the generator writes the argument's source text
            act.By.ShouldBe("TimeSpan.FromDays(14)");
            act.Subject.ShouldBeNull();

            body.Outcomes.Select(x => (x.Kind, x.Subject, x.Scheduled)).ShouldBe([
                (SpecificationOutcomeKind.MessageCaused, "TrialExpired", true),
                (SpecificationOutcomeKind.MessageCaused, "TrialEnded", false)
            ]);
        }

        [Fact]
        public void a_spec_whose_act_is_time_passing_names_no_command_on_its_slice()
        {
            // The last act is the slice's, and time passing sends no command: the message that started the trial
            // arranged the spec, as an earlier WhenReceived always has
            var slice = GeneratedEventModel.For(typeof(SpecBodyTests).Assembly)!.Slices.Single(x => x.Name == "TrialExpiry");

            slice.CommandType.ShouldBeNull();
            slice.PublishedMessages.Select(x => x.Name).ShouldBe(["TrialExpired", "TrialEnded"]);
        }

        [Fact]
        public void executing_the_scheduled_messages_is_the_act_and_every_scheduled_step_reads_as_scheduled()
        {
            var body = bodyOf("TrialReminders");

            body.Act.ShouldNotBeNull().Kind.ShouldBe(SpecificationActKind.ScheduledMessagesExecute);
            body.Outcomes.Select(x => (x.Kind, x.Subject, x.Scheduled)).ShouldBe([
                (SpecificationOutcomeKind.MessageCaused, "TrialReminder", true),
                (SpecificationOutcomeKind.MessageCaused, "TrialExpired", true),
                (SpecificationOutcomeKind.MessageCaused, "TrialReminder", true),
                (SpecificationOutcomeKind.MessageCaused, "TrialNoticed", false)
            ]);
        }

        [Fact]
        public void a_published_message_is_a_message_published_and_still_the_slices_command()
        {
            var act = bodyOf("TrialNotices").Act.ShouldNotBeNull();

            act.Kind.ShouldBe(SpecificationActKind.MessagePublished);
            act.Subject.ShouldBe("TrialNoticed");

            GeneratedEventModel.For(typeof(SpecBodyTests).Assembly)!.Slices.Single(x => x.Name == "TrialNotices")
                .CommandType.ShouldNotBeNull().Name.ShouldBe("TrialNoticed");
        }

        [Fact]
        public void a_consistency_boundary_folds_the_events_that_would_and_would_not_conflict()
        {
            var body = bodyOf("Claiming a badge");

            body.Act.ShouldNotBeNull().Subject.ShouldBe("ClaimBadge");

            var boundary = body.Outcomes.ShouldHaveSingleItem();
            boundary.Kind.ShouldBe(SpecificationOutcomeKind.BoundaryExpectation);

            // An EventTagQuery built in the spec is not a constant, so the boundary is stated without its query text
            boundary.Query.ShouldBeNull();
            boundary.Conflicting.ShouldBe(["BadgeClaimed", "BadgeRevoked"]);
            boundary.NotConflicting.ShouldBe(["SessionProposed"]);
        }

        [Fact]
        public void the_boundary_of_a_named_model_is_stated_the_same_way()
        {
            var boundary = bodyOf("ClaimBadgeForALedger").Outcomes.ShouldHaveSingleItem();

            boundary.Kind.ShouldBe(SpecificationOutcomeKind.BoundaryExpectation);
            boundary.Conflicting.ShouldBeEmpty();
            boundary.NotConflicting.ShouldBe(["SessionProposed"]);
        }

        [Fact]
        public void the_store_only_clock_steps_are_time_advancing_too()
        {
            var clock = bodyOf("TrialClock");
            clock.Act.ShouldNotBeNull().Kind.ShouldBe(SpecificationActKind.TimeAdvances);
            clock.Act.By.ShouldBe("TimeSpan.FromDays(15)");
            clock.GivenEvents.ShouldHaveSingleItem().Event.ShouldBe("TrialStarted");
            clock.Outcomes.ShouldHaveSingleItem().Kind.ShouldBe(SpecificationOutcomeKind.NothingEmitted);

            var time = bodyOf("TrialTime").Act.ShouldNotBeNull();
            time.Kind.ShouldBe(SpecificationActKind.TimeAdvances);
            time.By.ShouldBe("TimeSpan.FromHours(36)");
        }
    }

    /// <summary>
    /// GH-6022: where <c>[EventModelAct(ActKind)]</c> and <c>[EventModelOutcome]</c> sit on the vocabulary. Both are
    /// read from metadata off the method a spec calls, so a forwarding wrapper on a <c>*Spec</c> class that lacks
    /// what its scenario method declares silently drops the step from every body written against it.
    /// </summary>
    public class SpecBodyAttributeTests
    {
        private static readonly (Type Scenario, string Signature, string Declared)[] placements =
        [
            // ---- CritterStackScenario: the store-only vocabulary
            (typeof(CritterStackScenario), "WhenTheClockAdvancesBy(TimeSpan)", "act TimeAdvances from duration"),
            (typeof(CritterStackScenario), "WhenTimePasses(TimeSpan)", "act TimeAdvances from duration"),
            (typeof(CritterStackScenario), "ThenNoEvents()", "outcome NothingEmitted"),
            // GH-6556: an automation's "then: nothing", its cascade included
            (typeof(CritterStackScenario), "ThenNothingCaused()", "outcome NothingEmitted"),
            (typeof(CritterStackScenario), "ThenRefusedWith(String)", "outcome Refusal from reason"),
            (typeof(CritterStackScenario), "ThenRefusedWith(String, Object[])", "outcome Refusal from reason mentioning mentioning"),
            (typeof(CritterStackScenario), "ThenRefusedWith<TException>(Object)", "outcome Refusal"),
            (typeof(CritterStackScenario), "ThenValidationFails(String)", "outcome ValidationRefusal from reason"),

            // ---- WolverineScenario: messages, time through the pipeline, the consistency boundary
            (typeof(WolverineScenario), "WhenPublished(Object, Func`2, DeliveryOptions)", "act MessagePublished"),
            (typeof(WolverineScenario), "WhenScheduledMessagesAreExecuted(Nullable`1, Boolean)", "act ScheduledMessagesExecute"),
            (typeof(WolverineScenario), "WhenTimePasses(TimeSpan, Nullable`1, Boolean)", "act TimeAdvances from duration"),
            (typeof(WolverineScenario), "ThenTheConsistencyBoundaryIs(EventTagQuery)", "outcome BoundaryExpectation from expected"),
            (typeof(WolverineScenario), "ThenTheConsistencyBoundaryIs<TModel>(EventTagQuery)", "outcome BoundaryExpectation from expected"),
            (typeof(WolverineScenario), "ThenAConcurrentEventWouldConflict(Object)", "outcome WouldConflict from event"),
            (typeof(WolverineScenario), "ThenAConcurrentEventWouldConflict<TEvent>(Object[])", "outcome WouldConflict from TEvent"),
            (typeof(WolverineScenario), "ThenAConcurrentEventWouldNotConflict(Object)", "outcome WouldNotConflict from event"),
            (typeof(WolverineScenario), "ThenAConcurrentEventWouldNotConflict<TEvent>(Object[])", "outcome WouldNotConflict from TEvent"),
            (typeof(WolverineScenario), "ThenMessageScheduled<T>(Nullable`1)", "outcome MessageScheduled"),
            (typeof(WolverineScenario), "ThenMessageScheduled(Object)", "outcome MessageScheduled"),
            (typeof(WolverineScenario), "ThenMessagesScheduled(Object[])", "outcome MessageScheduled")
        ];

        public static TheoryData<Type, string, string> Placements
        {
            get
            {
                var rows = new TheoryData<Type, string, string>();
                foreach (var (scenario, signature, declared) in placements) rows.Add(scenario, signature, declared);
                return rows;
            }
        }

        [Theory, MemberData(nameof(Placements))]
        public void the_scenario_method_declares_its_act_kind_or_outcome(Type scenario, string signature, string expected)
        {
            var declared = declarations(scenario);

            declared.Keys.ShouldContain(signature);
            declared[signature].ShouldBe(expected, $"{scenario.Name}.{signature}");
        }

        [Theory]
        [InlineData(typeof(CritterStackScenario))]
        [InlineData(typeof(WolverineScenario))]
        public void no_other_scenario_method_declares_an_act_kind_or_an_outcome(Type scenario)
        {
            // A new placement gets a row above, so what the body says of a step is always a decision someone made
            var pinned = placements.Where(x => x.Scenario == scenario).Select(x => x.Signature).Order().ToArray();

            declarations(scenario).Keys.Order().ToArray().ShouldBe(pinned);
        }

        [Theory]
        [InlineData(typeof(CritterStackScenario), typeof(CritterStackSpec))]
        [InlineData(typeof(WolverineScenario), typeof(WolverineSpec))]
        public void every_spec_twin_declares_the_act_kind_or_outcome_of_the_scenario_method_it_forwards_to(Type scenario, Type spec)
        {
            var onScenario = declarations(scenario);
            var onSpec = declarations(spec);

            // A wrapper that hides or forwards is another method: the generator reads only what the spec calls
            foreach (var (signature, declared) in onScenario)
            {
                onSpec.ContainsKey(signature).ShouldBeTrue($"{spec.Name} has no twin of {scenario.Name}.{signature} declaring '{declared}'");
                onSpec[signature].ShouldBe(declared, $"{spec.Name}.{signature}");
            }

            // ... and a wrapper never says what its scenario method does not
            onSpec.Keys.Except(onScenario.Keys).ShouldBeEmpty();
        }

        [Fact]
        public void the_marker_acts_keep_no_kind_so_their_body_leaves_the_act_unsaid()
        {
            foreach (var type in new[] { typeof(CritterStackScenario), typeof(CritterStackSpec) })
            {
                type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Where(m => m.GetCustomAttribute<EventModelActAttribute>(false) is { Kind: null })
                    .Select(m => m.Name).Distinct().Order().ToArray()
                    .ShouldBe(["WhenActing", "WhenActingOn"], type.Name);
            }
        }

        [Fact]
        public void every_from_and_mentioning_names_a_parameter_of_its_method()
        {
            foreach (var type in new[] { typeof(CritterStackScenario), typeof(CritterStackSpec), typeof(WolverineScenario), typeof(WolverineSpec) })
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var names = method.GetParameters().Select(x => x.Name)
                    .Concat(method.IsGenericMethod ? method.GetGenericArguments().Select(x => x.Name) : []).ToArray();

                string?[] named =
                [
                    method.GetCustomAttribute<EventModelActAttribute>(false)?.From,
                    method.GetCustomAttribute<EventModelOutcomeAttribute>(false)?.From,
                    method.GetCustomAttribute<EventModelOutcomeAttribute>(false)?.Mentioning
                ];

                foreach (var name in named.Where(x => x is not null))
                    names.Contains(name).ShouldBeTrue($"{type.Name}.{method.Name} names '{name}', which is not one of its parameters");
            }
        }

        // signature => what the method itself declares; an inherited attribute is the declaring method's, never this one's
        private static Dictionary<string, string> declarations(Type type)
            => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Select(m => (Method: m, Declared: declarationOf(m)))
                .Where(x => x.Declared is not null)
                .ToDictionary(x => signatureOf(x.Method), x => x.Declared!);

        private static string? declarationOf(MethodInfo method)
        {
            if (method.GetCustomAttribute<EventModelOutcomeAttribute>(false) is { } outcome)
            {
                return $"outcome {outcome.Kind}"
                       + (outcome.From is null ? "" : $" from {outcome.From}")
                       + (outcome.Mentioning is null ? "" : $" mentioning {outcome.Mentioning}");
            }

            return method.GetCustomAttribute<EventModelActAttribute>(false) is { Kind: { } kind } act
                ? $"act {kind}" + (act.From is null ? "" : $" from {act.From}")
                : null;
        }

        private static string signatureOf(MethodInfo method)
        {
            var generic = method.IsGenericMethod ? $"<{string.Join(", ", method.GetGenericArguments().Select(x => x.Name))}>" : "";
            return $"{method.Name}{generic}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name))})";
        }
    }
}
