using Shouldly;
using Wolverine.Actors;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
///     Turns the actor registry on for a message store compliance host
/// </summary>
public static class ActorStoreComplianceExtensions
{
    /// <summary>
    ///     The actor registry and reminder tables of the main message store, as <c>opts.UseActors()</c> turns them on.
    ///     Every message store compliance host calls this, because every message store keeps an actor registry
    /// </summary>
    public static WolverineOptions EnableActorStoreForCompliance(this WolverineOptions options)
    {
        options.Durability.EnableActors = true;
        return options;
    }
}

// The contract of IActorStore, which every main message store implements: the actor registry and the reminders
// (GH-6951, GH-6952, GH-6954). Each test works on actor types and tenants of its own, so the tests share a store
// without clearing it
public abstract partial class MessageStoreCompliance
{
    /// <summary>
    ///     Whether this message store keeps an actor registry, so the <c>actors_*</c> tests run against it. Every
    ///     message store Wolverine ships does, so this is true by default. A store of your own that does not support
    ///     actors (the JSON file sample store in ExtendingWolverine is one) overrides it to false, and every
    ///     <c>actors_*</c> test is reported as skipped for it instead of failing
    /// </summary>
    public virtual bool SupportsActorRegistry => true;

    private IActorStore theActors
    {
        get
        {
            Assert.SkipUnless(SupportsActorRegistry,
                $"{GetType().Name} says its message store keeps no actor registry (SupportsActorRegistry is false)");

            var actors = thePersistence.Actors;
            actors.Enabled.ShouldBeTrue(
                $"{thePersistence.GetType().Name} keeps no actor registry. Every main message store Wolverine ships keeps one: turn it on in BuildCleanHost() with opts.EnableActorStoreForCompliance(), or override SupportsActorRegistry to false for a store without actor support");
            return actors;
        }
    }

    private static readonly DateTimeOffset Nine = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);

    private static string newAlias(string name) => $"{name}-{Guid.NewGuid():N}"[..20];

    private static ActorRecord actorRecord(string alias, string id, long hash = 0, string? tenant = null,
        ActorStatus status = ActorStatus.Active, DateTimeOffset? at = null)
    {
        var time = at ?? Nine;
        return new ActorRecord
        {
            Uri = tenant == null ? $"actor://{alias}/{id}" : $"actor://{alias}/{tenant}/{id}",
            Alias = alias,
            Id = id,
            TenantId = tenant,
            Status = status,
            PlacementHash = hash,
            Created = time,
            LastActivity = time
        };
    }

    private static ActorReminder reminderFor(ActorRecord actor, string name, DateTimeOffset due,
        TimeSpan? interval = null, string? cron = null) => new()
    {
        ActorUri = actor.Uri,
        Name = name,
        Alias = actor.Alias,
        TenantId = actor.TenantId,
        PlacementHash = actor.PlacementHash,
        MessageType = "poll-device",
        Body = """{"DeviceId":"a","Note":"it's \"quoted\""}""",
        NextDue = due,
        Interval = interval,
        Cron = cron
    };

    [Fact]
    public async Task actors_registering_an_actor_records_every_field()
    {
        var alias = newAlias("device");
        var record = actorRecord(alias, "a", hash: 1234567890123, tenant: "tenant-a") with
        {
            Created = Nine.AddMinutes(-5)
        };

        (await theActors.RegisterAsync(record, CancellationToken.None)).ShouldBeTrue();

        var found = await theActors.FindAsync(record.Uri, CancellationToken.None);
        found.ShouldNotBeNull();
        found.Uri.ShouldBe(record.Uri);
        found.Alias.ShouldBe(alias);
        found.Id.ShouldBe("a");
        found.TenantId.ShouldBe("tenant-a");
        found.Status.ShouldBe(ActorStatus.Active);
        found.PlacementHash.ShouldBe(1234567890123);
        found.Declared.ShouldBeFalse();
        found.Created.ShouldBe(Nine.AddMinutes(-5));
        found.LastActivity.ShouldBe(Nine);
        found.KeepUntil.ShouldBeNull();
        found.PausedReason.ShouldBeNull();
    }

    [Fact]
    public async Task actors_an_unknown_actor_is_not_found()
    {
        (await theActors.FindAsync($"actor://{newAlias("nobody")}/x", CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task actors_registering_again_makes_the_actor_active_and_moves_its_last_activity()
    {
        var record = actorRecord(newAlias("device"), "a");
        await theActors.RegisterAsync(record, CancellationToken.None);
        await theActors.SetStatusAsync(record.Uri, ActorStatus.Passivated, Nine.AddMinutes(1), CancellationToken.None);

        (await theActors.RegisterAsync(record with { LastActivity = Nine.AddMinutes(2) }, CancellationToken.None))
            .ShouldBeFalse();

        var found = await theActors.FindAsync(record.Uri, CancellationToken.None);
        found!.Status.ShouldBe(ActorStatus.Active);
        found.LastActivity.ShouldBe(Nine.AddMinutes(2));
        found.Created.ShouldBe(Nine);
    }

    [Fact]
    public async Task actors_registering_does_not_bring_back_a_completed_declared_actor_or_resume_a_paused_one()
    {
        var alias = newAlias("device");
        var declared = actorRecord(alias, "declared");
        await theActors.DeclareAsync(declared, CancellationToken.None);
        await theActors.CompleteAsync(declared.Uri, Nine.AddMinutes(1), null, CancellationToken.None);

        var paused = actorRecord(alias, "paused");
        await theActors.RegisterAsync(paused, CancellationToken.None);
        await theActors.PauseAsync(paused.Uri, "maintenance", Nine.AddMinutes(1), CancellationToken.None);

        (await theActors.RegisterAsync(declared, CancellationToken.None)).ShouldBeFalse();
        (await theActors.RegisterAsync(paused, CancellationToken.None)).ShouldBeFalse();

        (await theActors.FindAsync(declared.Uri, CancellationToken.None))!.Status.ShouldBe(ActorStatus.Completed);
        (await theActors.FindAsync(paused.Uri, CancellationToken.None))!.Status.ShouldBe(ActorStatus.Paused);
    }

    [Fact]
    public async Task actors_a_declared_actor_is_inserted_by_one_caller_only()
    {
        var record = actorRecord(newAlias("ledger"), "main");

        (await theActors.DeclareAsync(record, CancellationToken.None)).ShouldBeTrue();
        (await theActors.DeclareAsync(record, CancellationToken.None)).ShouldBeFalse();

        var found = await theActors.FindAsync(record.Uri, CancellationToken.None);
        found!.Declared.ShouldBeTrue();
        found.Status.ShouldBe(ActorStatus.Active);
    }

    [Fact]
    public async Task actors_a_slot_loads_only_its_own_actors_of_its_aliases_with_one_status()
    {
        var alias = newAlias("device");
        var other = newAlias("truck");
        for (var hash = 0; hash < 10; hash++)
        {
            await theActors.RegisterAsync(actorRecord(alias, $"d{hash}", hash), CancellationToken.None);
            await theActors.RegisterAsync(actorRecord(other, $"t{hash}", hash), CancellationToken.None);
        }

        await theActors.SetStatusAsync($"actor://{alias}/d5", ActorStatus.Passivated, Nine, CancellationToken.None);

        var active = await theActors.LoadSlotAsync([alias], 1, 4, ActorStatus.Active, CancellationToken.None);
        active.Select(x => x.Id).ShouldBe(["d1", "d9"]);

        var passivated = await theActors.LoadSlotAsync([alias], 1, 4, ActorStatus.Passivated, CancellationToken.None);
        passivated.Select(x => x.Id).ShouldBe(["d5"]);

        var both = await theActors.LoadSlotAsync([alias, other], 3, 4, ActorStatus.Active, CancellationToken.None);
        both.Select(x => x.Id).OrderBy(x => x).ShouldBe(["d3", "d7", "t3", "t7"]);

        (await theActors.LoadSlotAsync([], 1, 4, ActorStatus.Active, CancellationToken.None)).ShouldBeEmpty();
    }

    // GH-6944
    [Fact]
    public async Task actors_a_slot_loads_its_most_recently_active_actors_up_to_a_limit()
    {
        var alias = newAlias("device");
        var other = newAlias("truck");

        // Slot 1 of 4: d1, d5, d9, d13, d17, last active in the order d9, d1, d17, d5, d13
        string[] order = ["d9", "d1", "d17", "d5", "d13"];
        for (var hash = 1; hash <= 17; hash += 4)
        {
            await theActors.RegisterAsync(actorRecord(alias, $"d{hash}", hash), CancellationToken.None);
            await theActors.RegisterAsync(actorRecord(other, $"t{hash}", hash), CancellationToken.None);
        }

        for (var i = 0; i < order.Length; i++)
        {
            await theActors.SetStatusAsync($"actor://{alias}/{order[i]}", ActorStatus.Active, Nine.AddMinutes(i),
                CancellationToken.None);
        }

        var recent = await theActors.LoadMostRecentInSlotAsync([alias], 1, 4, ActorStatus.Active, 3, CancellationToken.None);
        recent.Select(x => x.Id).ShouldBe(["d13", "d5", "d17"]);

        (await theActors.LoadMostRecentInSlotAsync([alias], 1, 4, ActorStatus.Active, 50, CancellationToken.None))
            .Count.ShouldBe(5);
        (await theActors.LoadMostRecentInSlotAsync([alias], 1, 4, ActorStatus.Passivated, 3, CancellationToken.None))
            .ShouldBeEmpty();
        (await theActors.LoadMostRecentInSlotAsync([], 1, 4, ActorStatus.Active, 3, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task actors_a_slot_finds_actors_with_large_placement_hashes()
    {
        var alias = newAlias("device");
        const long hash = int.MaxValue + 7L;
        await theActors.RegisterAsync(actorRecord(alias, "big", hash), CancellationToken.None);

        var slot = (int)(hash % 12);
        (await theActors.LoadSlotAsync([alias], slot, 12, ActorStatus.Active, CancellationToken.None))
            .Select(x => x.Id).ShouldBe(["big"]);
        (await theActors.LoadSlotAsync([alias], (slot + 1) % 12, 12, ActorStatus.Active, CancellationToken.None))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task actors_setting_a_status_leaves_completed_and_paused_actors_alone()
    {
        var alias = newAlias("device");
        var active = actorRecord(alias, "active");
        var paused = actorRecord(alias, "paused");
        var completed = actorRecord(alias, "completed");
        foreach (var record in new[] { active, paused })
        {
            await theActors.RegisterAsync(record, CancellationToken.None);
        }

        await theActors.DeclareAsync(completed, CancellationToken.None);
        await theActors.PauseAsync(paused.Uri, "held", Nine, CancellationToken.None);
        await theActors.CompleteAsync(completed.Uri, Nine, null, CancellationToken.None);

        foreach (var record in new[] { active, paused, completed })
        {
            await theActors.SetStatusAsync(record.Uri, ActorStatus.Passivated, Nine.AddMinutes(3), CancellationToken.None);
        }

        var found = await theActors.FindAsync(active.Uri, CancellationToken.None);
        found!.Status.ShouldBe(ActorStatus.Passivated);
        found.LastActivity.ShouldBe(Nine.AddMinutes(3));
        (await theActors.FindAsync(paused.Uri, CancellationToken.None))!.Status.ShouldBe(ActorStatus.Paused);
        (await theActors.FindAsync(completed.Uri, CancellationToken.None))!.Status.ShouldBe(ActorStatus.Completed);
    }

    [Fact]
    public async Task actors_pausing_and_resuming_an_actor()
    {
        var alias = newAlias("device");
        var record = actorRecord(alias, "a");
        await theActors.RegisterAsync(record, CancellationToken.None);

        (await theActors.ResumeAsync(record.Uri, Nine, CancellationToken.None)).ShouldBeFalse();
        (await theActors.PauseAsync(record.Uri, "maintenance", Nine.AddMinutes(1), CancellationToken.None)).ShouldBeTrue();

        var paused = await theActors.FindAsync(record.Uri, CancellationToken.None);
        paused!.Status.ShouldBe(ActorStatus.Paused);
        paused.PausedReason.ShouldBe("maintenance");
        paused.LastActivity.ShouldBe(Nine.AddMinutes(1));

        (await theActors.ResumeAsync(record.Uri, Nine.AddMinutes(2), CancellationToken.None)).ShouldBeTrue();

        var resumed = await theActors.FindAsync(record.Uri, CancellationToken.None);
        resumed!.Status.ShouldBe(ActorStatus.Active);
        resumed.PausedReason.ShouldBeNull();
        resumed.LastActivity.ShouldBe(Nine.AddMinutes(2));
    }

    [Fact]
    public async Task actors_an_unknown_or_completed_actor_cannot_be_paused()
    {
        var completed = actorRecord(newAlias("device"), "done");
        await theActors.DeclareAsync(completed, CancellationToken.None);
        await theActors.CompleteAsync(completed.Uri, Nine, null, CancellationToken.None);

        (await theActors.PauseAsync($"actor://{newAlias("nobody")}/x", "why", Nine, CancellationToken.None)).ShouldBeFalse();
        (await theActors.PauseAsync(completed.Uri, "why", Nine, CancellationToken.None)).ShouldBeFalse();
        (await theActors.FindAsync(completed.Uri, CancellationToken.None))!.Status.ShouldBe(ActorStatus.Completed);
    }

    [Fact]
    public async Task actors_completing_an_actor_deletes_its_row_and_its_reminders()
    {
        var record = actorRecord(newAlias("device"), "a");
        await theActors.RegisterAsync(record, CancellationToken.None);
        await theActors.ApplyReminderChangesAsync([ActorReminderChange.Replace(reminderFor(record, "poll", Nine))],
            CancellationToken.None);

        await theActors.CompleteAsync(record.Uri, Nine.AddMinutes(1), null, CancellationToken.None);

        (await theActors.FindAsync(record.Uri, CancellationToken.None)).ShouldBeNull();
        (await theActors.RemindersForAsync(record.Uri, CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task actors_a_completed_declared_actor_keeps_its_row()
    {
        var record = actorRecord(newAlias("ledger"), "main");
        await theActors.DeclareAsync(record, CancellationToken.None);
        await theActors.PauseAsync(record.Uri, "held", Nine, CancellationToken.None);

        await theActors.CompleteAsync(record.Uri, Nine.AddMinutes(1), null, CancellationToken.None);

        var found = await theActors.FindAsync(record.Uri, CancellationToken.None);
        found!.Status.ShouldBe(ActorStatus.Completed);
        found.Declared.ShouldBeTrue();
        found.LastActivity.ShouldBe(Nine.AddMinutes(1));
        found.KeepUntil.ShouldBeNull();
        found.PausedReason.ShouldBeNull();
    }

    [Fact]
    public async Task actors_a_completed_actor_is_kept_until_its_retention_runs_out_then_purged()
    {
        var alias = newAlias("order");
        var kept = actorRecord(alias, "kept", hash: 6);
        var otherSlot = actorRecord(alias, "other-slot", hash: 7);
        var declared = actorRecord(alias, "declared", hash: 10);
        await theActors.RegisterAsync(kept, CancellationToken.None);
        await theActors.RegisterAsync(otherSlot, CancellationToken.None);
        await theActors.DeclareAsync(declared, CancellationToken.None);

        foreach (var record in new[] { kept, otherSlot, declared })
        {
            await theActors.CompleteAsync(record.Uri, Nine, Nine.AddDays(30), CancellationToken.None);
        }

        var found = await theActors.FindAsync(kept.Uri, CancellationToken.None);
        found!.Status.ShouldBe(ActorStatus.Completed);
        found.KeepUntil.ShouldBe(Nine.AddDays(30));

        // Slot 2 of 4 holds hashes 6 and 10
        (await theActors.PurgeCompletedAsync([alias], 2, 4, Nine.AddDays(29), CancellationToken.None)).ShouldBe(0);
        (await theActors.PurgeCompletedAsync([alias], 2, 4, Nine.AddDays(31), CancellationToken.None)).ShouldBe(1);

        (await theActors.FindAsync(kept.Uri, CancellationToken.None)).ShouldBeNull();
        (await theActors.FindAsync(otherSlot.Uri, CancellationToken.None)).ShouldNotBeNull();
        (await theActors.FindAsync(declared.Uri, CancellationToken.None)).ShouldNotBeNull();
        (await theActors.PurgeCompletedAsync([], 2, 4, Nine.AddDays(31), CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task actors_a_query_filters_by_type_tenant_status_and_a_literal_id_prefix()
    {
        var alias = newAlias("device");
        var tenant = newAlias("tenant");
        await theActors.RegisterAsync(actorRecord(alias, "pump-1", tenant: tenant), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "pump-2", tenant: tenant), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "pump-3"), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "pumpX9"), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "pump_9"), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "pump%9"), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "valve-1"), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(newAlias("truck"), "pump-1"), CancellationToken.None);
        await theActors.SetStatusAsync($"actor://{alias}/pump-3", ActorStatus.Passivated, Nine, CancellationToken.None);

        async Task<string[]> idsOf(ActorQuery query) =>
            (await theActors.QueryAsync(query with { Alias = alias }, CancellationToken.None)).Actors
            .Select(x => x.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        (await idsOf(new ActorQuery())).Length.ShouldBe(7);
        (await idsOf(new ActorQuery { TenantId = tenant })).ShouldBe(["pump-1", "pump-2"]);
        (await idsOf(new ActorQuery { Status = ActorStatus.Passivated })).ShouldBe(["pump-3"]);
        (await idsOf(new ActorQuery { IdPrefix = "pump-" })).ShouldBe(["pump-1", "pump-2", "pump-3"]);
        (await idsOf(new ActorQuery { IdPrefix = "pump_" })).ShouldBe(["pump_9"]);
        (await idsOf(new ActorQuery { IdPrefix = "pump%" })).ShouldBe(["pump%9"]);
        (await idsOf(new ActorQuery { IdPrefix = "valve", Status = ActorStatus.Active })).ShouldBe(["valve-1"]);
    }

    [Fact]
    public async Task actors_a_query_reads_a_page_at_a_time_with_the_total()
    {
        var alias = newAlias("device");
        for (var i = 1; i <= 5; i++)
        {
            await theActors.RegisterAsync(actorRecord(alias, $"d{i}"), CancellationToken.None);
        }

        var first = await theActors.QueryAsync(new ActorQuery { Alias = alias, PageSize = 2 }, CancellationToken.None);
        first.TotalCount.ShouldBe(5);
        first.PageNumber.ShouldBe(1);
        first.PageSize.ShouldBe(2);
        first.Actors.Select(x => x.Id).ShouldBe(["d1", "d2"]);

        var last = await theActors.QueryAsync(new ActorQuery { Alias = alias, PageSize = 2, PageNumber = 3 },
            CancellationToken.None);
        last.TotalCount.ShouldBe(5);
        last.Actors.Select(x => x.Id).ShouldBe(["d5"]);

        var past = await theActors.QueryAsync(new ActorQuery { Alias = alias, PageSize = 2, PageNumber = 4 },
            CancellationToken.None);
        past.TotalCount.ShouldBe(5);
        past.Actors.ShouldBeEmpty();
    }

    [Fact]
    public async Task actors_a_query_orders_by_last_activity_with_the_identity_breaking_ties()
    {
        var alias = newAlias("device");
        await theActors.RegisterAsync(actorRecord(alias, "c", at: Nine), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "a", at: Nine.AddMinutes(5)), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "b", at: Nine), CancellationToken.None);

        async Task<string[]> idsBy(ActorQueryOrder order) =>
            (await theActors.QueryAsync(new ActorQuery { Alias = alias, OrderBy = order }, CancellationToken.None))
            .Actors.Select(x => x.Id).ToArray();

        (await idsBy(ActorQueryOrder.Uri)).ShouldBe(["a", "b", "c"]);
        (await idsBy(ActorQueryOrder.LastActivityAscending)).ShouldBe(["b", "c", "a"]);
        (await idsBy(ActorQueryOrder.LastActivityDescending)).ShouldBe(["a", "b", "c"]);
    }

    [Fact]
    public async Task actors_deleting_a_tenant_removes_its_actors_and_reminders_only()
    {
        var alias = newAlias("device");
        var tenant = newAlias("tenant");
        var other = newAlias("tenant");
        var mine1 = actorRecord(alias, "a", tenant: tenant);
        var mine2 = actorRecord(alias, "b", tenant: tenant);
        var theirs = actorRecord(alias, "a", tenant: other);
        foreach (var record in new[] { mine1, mine2, theirs })
        {
            await theActors.RegisterAsync(record, CancellationToken.None);
            await theActors.ApplyReminderChangesAsync([ActorReminderChange.Replace(reminderFor(record, "poll", Nine))],
                CancellationToken.None);
        }

        (await theActors.DeleteTenantAsync(tenant, CancellationToken.None)).ShouldBe(2);

        (await theActors.FindAsync(mine1.Uri, CancellationToken.None)).ShouldBeNull();
        (await theActors.FindAsync(mine2.Uri, CancellationToken.None)).ShouldBeNull();
        (await theActors.RemindersForAsync(mine1.Uri, CancellationToken.None)).ShouldBeEmpty();
        (await theActors.FindAsync(theirs.Uri, CancellationToken.None)).ShouldNotBeNull();
        (await theActors.RemindersForAsync(theirs.Uri, CancellationToken.None)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task actors_deleting_one_actor_removes_its_row_whatever_its_status()
    {
        var record = actorRecord(newAlias("device"), "a");
        await theActors.DeclareAsync(record, CancellationToken.None);
        await theActors.CompleteAsync(record.Uri, Nine, null, CancellationToken.None);

        await theActors.DeleteAsync(record.Uri, CancellationToken.None);

        (await theActors.FindAsync(record.Uri, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task actors_counting_by_type_and_status_for_every_tenant_or_one()
    {
        var device = newAlias("device");
        var truck = newAlias("truck");
        var tenant = newAlias("tenant");
        await theActors.RegisterAsync(actorRecord(device, "a", tenant: tenant), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(device, "b", tenant: tenant), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(device, "c"), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(truck, "a"), CancellationToken.None);
        await theActors.SetStatusAsync($"actor://{device}/c", ActorStatus.Passivated, Nine, CancellationToken.None);

        var all = (await theActors.CountAsync(null, CancellationToken.None))
            .Where(x => x.Alias == device || x.Alias == truck).OrderBy(x => x.Alias).ThenBy(x => x.Status).ToArray();
        all.ShouldBe([
            new ActorCount(device, ActorStatus.Active, 2),
            new ActorCount(device, ActorStatus.Passivated, 1),
            new ActorCount(truck, ActorStatus.Active, 1)
        ]);

        (await theActors.CountAsync(tenant, CancellationToken.None))
            .ShouldBe([new ActorCount(device, ActorStatus.Active, 2)]);
    }

    [Fact]
    public async Task actors_counting_by_slot()
    {
        var alias = newAlias("device");
        var tenant = newAlias("tenant");
        await theActors.RegisterAsync(actorRecord(alias, "a", hash: 1), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "b", hash: 5), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(alias, "c", hash: 2, tenant: tenant), CancellationToken.None);
        await theActors.RegisterAsync(actorRecord(newAlias("truck"), "a", hash: 1), CancellationToken.None);

        var counts = (await theActors.CountBySlotAsync([alias], 4, null, CancellationToken.None))
            .OrderBy(x => x.Slot).Select(x => (x.Alias, x.Slot, x.Status, x.Count)).ToArray();
        counts.ShouldBe([(alias, 1, ActorStatus.Active, 2L), (alias, 2, ActorStatus.Active, 1L)]);

        (await theActors.CountBySlotAsync([alias], 4, tenant, CancellationToken.None))
            .Select(x => (x.Alias, x.Slot, x.Status, x.Count))
            .ShouldBe([(alias, 2, ActorStatus.Active, 1L)]);

        (await theActors.CountBySlotAsync([], 4, null, CancellationToken.None)).ShouldBeEmpty();
    }

    // GH-6946
    [Fact]
    public async Task actors_the_layout_of_a_topology_is_recorded_and_replaced()
    {
        theActors.ShouldBeAssignableTo<IActorLayoutStore>("every message store keeps the layout of its actor topologies");
        var layouts = (IActorLayoutStore)theActors;
        var topology = newAlias("topology");

        (await layouts.LoadLayoutAsync(topology, CancellationToken.None)).ShouldBeNull();

        var eight = new ActorLayout
        {
            Topology = topology, SlotCount = 8, Placement = "device=identity;meter=tenant", Recorded = Nine
        };
        await layouts.SaveLayoutAsync(eight, CancellationToken.None);
        (await layouts.LoadLayoutAsync(topology, CancellationToken.None)).ShouldBe(eight);

        var twelve = eight with { SlotCount = 12, Placement = "device=identity", Recorded = Nine.AddHours(1) };
        await layouts.SaveLayoutAsync(twelve, CancellationToken.None);
        (await layouts.LoadLayoutAsync(topology, CancellationToken.None)).ShouldBe(twelve);

        // Another topology is apart
        (await layouts.LoadLayoutAsync(newAlias("topology"), CancellationToken.None)).ShouldBeNull();
    }

    // GH-6948
    [Fact]
    public async Task actors_a_reminder_keeps_its_policy_and_how_many_times_it_fired()
    {
        var record = actorRecord(newAlias("device"), "a", hash: 3);
        var policy = new ActorReminderPolicy
        {
            Missed = MissedReminders.Skip,
            Until = Nine.AddDays(30),
            Times = 100,
            Jitter = TimeSpan.FromSeconds(30),
            DeliverWithin = TimeSpan.FromMinutes(15)
        };

        var poll = reminderFor(record, "poll", Nine.AddMinutes(5), interval: TimeSpan.FromMinutes(5)) with
        {
            Policy = policy, Fired = 7
        };
        var plain = reminderFor(record, "warn", Nine.AddHours(1));
        var counted = reminderFor(record, "tick", Nine.AddHours(2), interval: TimeSpan.FromHours(1)) with { Fired = 2 };

        await theActors.ApplyReminderChangesAsync(
            [ActorReminderChange.Replace(poll), ActorReminderChange.Replace(plain), ActorReminderChange.Replace(counted)],
            CancellationToken.None);

        var saved = await theActors.RemindersForAsync(record.Uri, CancellationToken.None);
        saved.Single(x => x.Name == "poll").ShouldBe(poll);
        saved.Single(x => x.Name == "warn").Policy.ShouldBeNull();
        saved.Single(x => x.Name == "warn").Fired.ShouldBe(0);
        saved.Single(x => x.Name == "tick").ShouldBe(counted);

        // A slot reads them back the same way
        var slot = (int)(record.PlacementHash % 4);
        (await theActors.LoadRemindersAsync([record.Alias], slot, 4, CancellationToken.None))
            .Single(x => x.Name == "poll").ShouldBe(poll);

        // Replacing it keeps the new count
        var next = poll with { NextDue = Nine.AddMinutes(10), Fired = 8 };
        await theActors.ApplyReminderChangesAsync([ActorReminderChange.Replace(next)], CancellationToken.None);
        (await theActors.RemindersForAsync(record.Uri, CancellationToken.None)).Single(x => x.Name == "poll").ShouldBe(next);
    }

    [Fact]
    public async Task actors_a_reminder_is_saved_replaced_and_deleted_by_name()
    {
        var record = actorRecord(newAlias("device"), "a", hash: 3, tenant: "tenant-a");
        var once = reminderFor(record, "warn", Nine.AddHours(1));
        var every = reminderFor(record, "poll", Nine.AddMinutes(5), interval: TimeSpan.FromMinutes(5));
        var cron = reminderFor(record, "nightly", Nine.AddHours(15), cron: "0 0 * * *");

        await theActors.ApplyReminderChangesAsync(
            [ActorReminderChange.Replace(once), ActorReminderChange.Replace(every), ActorReminderChange.Replace(cron)],
            CancellationToken.None);

        var saved = await theActors.RemindersForAsync(record.Uri, CancellationToken.None);
        saved.Select(x => x.Name).ShouldBe(["nightly", "poll", "warn"]);
        saved.Single(x => x.Name == "warn").ShouldBe(once);
        saved.Single(x => x.Name == "poll").ShouldBe(every);
        saved.Single(x => x.Name == "nightly").ShouldBe(cron);

        var moved = every with { NextDue = Nine.AddMinutes(10), Interval = TimeSpan.FromMinutes(10) };
        await theActors.ApplyReminderChangesAsync(
            [ActorReminderChange.Replace(moved), ActorReminderChange.Delete(record.Uri, "warn")],
            CancellationToken.None);

        var after = await theActors.RemindersForAsync(record.Uri, CancellationToken.None);
        after.Select(x => x.Name).ShouldBe(["nightly", "poll"]);
        after.Single(x => x.Name == "poll").ShouldBe(moved);
    }

    // Two nodes can own a slot for a short time, and each delivers a due reminder from its own memory. Only the one whose
    // change finds the reminder where it was delivered from may move it on
    [Theory]
    [InlineData(0)]
    [InlineData(123.4567)] // the stores keep fewer decimals of a second than .NET, MySQL none
    public async Task actors_a_reminder_still_at_the_delivered_occurrence_is_moved_on_and_deleted(double milliseconds)
    {
        var record = actorRecord(newAlias("device"), "a", hash: 3);
        var due = Nine.AddMilliseconds(milliseconds);
        var every = reminderFor(record, "poll", due, interval: TimeSpan.FromMinutes(5));
        var once = reminderFor(record, "warn", due);
        await theActors.ApplyReminderChangesAsync([ActorReminderChange.Replace(every), ActorReminderChange.Replace(once)],
            CancellationToken.None);

        var next = every with { NextDue = Nine.AddMinutes(5), Fired = 1 };
        await theActors.ApplyReminderChangesAsync(
            [ActorReminderChange.Replace(next) with { IfStillDueAt = due }], CancellationToken.None);
        await theActors.ApplyReminderChangesAsync(
            [ActorReminderChange.Delete(record.Uri, "warn") with { IfStillDueAt = due }], CancellationToken.None);

        (await theActors.RemindersForAsync(record.Uri, CancellationToken.None)).ShouldBe([next]);
    }

    [Fact]
    public async Task actors_a_reminder_that_was_fired_replaced_or_deleted_elsewhere_is_left_alone()
    {
        var record = actorRecord(newAlias("device"), "a", hash: 3);
        var movedOn = reminderFor(record, "poll", Nine.AddMinutes(5), interval: TimeSpan.FromMinutes(5));
        await theActors.ApplyReminderChangesAsync([ActorReminderChange.Replace(movedOn)], CancellationToken.None);

        // Delivered at nine by a node that did not know it had been moved on
        ActorReminderChange[] stale =
        [
            ActorReminderChange.Replace(movedOn with { NextDue = Nine.AddMinutes(6) }) with { IfStillDueAt = Nine },
            ActorReminderChange.Delete(record.Uri, "poll") with { IfStillDueAt = Nine },
            ActorReminderChange.Replace(reminderFor(record, "gone", Nine.AddMinutes(6))) with { IfStillDueAt = Nine },
            ActorReminderChange.Delete(record.Uri, "gone") with { IfStillDueAt = Nine }
        ];

        foreach (var change in stale)
        {
            // Nothing else in the same call is written either
            var other = ActorReminderChange.Replace(reminderFor(record, "other", Nine.AddHours(1)));
            var refused = await Should.ThrowAsync<StaleActorReminderException>(() =>
                theActors.ApplyReminderChangesAsync([other, change], CancellationToken.None));

            refused.ActorUri.ShouldBe(record.Uri);
            refused.ReminderName.ShouldBe(change.Name);
            refused.Due.ShouldBe(Nine);
        }

        (await theActors.RemindersForAsync(record.Uri, CancellationToken.None)).ShouldBe([movedOn]);
    }

    // What a slot holds is compared with what the store reads back, so a store has to say how much it rounds
    [Fact]
    public async Task actors_a_due_time_is_read_back_within_the_stores_own_tolerance()
    {
        var record = actorRecord(newAlias("device"), "a", hash: 3);
        DateTimeOffset[] due = [Nine.AddTicks(4_321_987), Nine.AddTicks(5_000_000), Nine.AddTicks(9_999_999)];
        await theActors.ApplyReminderChangesAsync(
            due.Select((x, i) => ActorReminderChange.Replace(reminderFor(record, $"poll-{i}", x))).ToArray(),
            CancellationToken.None);

        var stored = (await theActors.RemindersForAsync(record.Uri, CancellationToken.None)).OrderBy(x => x.Name).ToArray();

        stored.Length.ShouldBe(3);
        for (var i = 0; i < due.Length; i++)
        {
            (stored[i].NextDue - due[i]).Duration().ShouldBeLessThanOrEqualTo(theActors.ReminderDueTolerance);
        }
    }

    [Fact]
    public async Task actors_a_slot_loads_only_its_own_reminders_of_its_aliases()
    {
        var alias = newAlias("device");
        var other = newAlias("truck");
        var inSlot = actorRecord(alias, "a", hash: 5);
        var elsewhere = actorRecord(alias, "b", hash: 6);
        var otherType = actorRecord(other, "a", hash: 5);
        foreach (var record in new[] { inSlot, elsewhere, otherType })
        {
            await theActors.ApplyReminderChangesAsync([ActorReminderChange.Replace(reminderFor(record, "poll", Nine))],
                CancellationToken.None);
        }

        (await theActors.LoadRemindersAsync([alias], 1, 4, CancellationToken.None))
            .Select(x => x.ActorUri).ShouldBe([inSlot.Uri]);
        (await theActors.LoadRemindersAsync([alias, other], 1, 4, CancellationToken.None))
            .Select(x => x.ActorUri).OrderBy(x => x).ShouldBe(new[] { inSlot.Uri, otherType.Uri }.OrderBy(x => x));
        (await theActors.LoadRemindersAsync([], 1, 4, CancellationToken.None)).ShouldBeEmpty();
    }

    // GH-7121. The owner of a slot reads only the reminders due soon again, and takes one it holds that is due by then and
    // does not come back as deleted
    [Fact]
    public async Task actors_a_slot_reads_only_its_own_reminders_due_by_a_time()
    {
        var alias = newAlias("device");
        var other = newAlias("truck");
        var inSlot = actorRecord(alias, "a", hash: 5);
        var elsewhere = actorRecord(alias, "b", hash: 6);
        var otherType = actorRecord(other, "a", hash: 5);

        await theActors.ApplyReminderChangesAsync([
            ActorReminderChange.Replace(reminderFor(inSlot, "overdue", Nine.AddDays(-3))),
            ActorReminderChange.Replace(reminderFor(inSlot, "due", Nine)),
            ActorReminderChange.Replace(reminderFor(inSlot, "at-the-time", Nine.AddMinutes(2))),
            ActorReminderChange.Replace(reminderFor(inSlot, "later", Nine.AddMinutes(2).AddSeconds(2))),
            ActorReminderChange.Replace(reminderFor(inSlot, "next-week", Nine.AddDays(7))),
            ActorReminderChange.Replace(reminderFor(elsewhere, "due", Nine)),
            ActorReminderChange.Replace(reminderFor(otherType, "due", Nine))
        ], CancellationToken.None);

        (await theActors.LoadRemindersDueByAsync([alias], 1, 4, Nine.AddMinutes(2), CancellationToken.None))
            .Select(x => x.Name).Order().ShouldBe(["at-the-time", "due", "overdue"]);

        (await theActors.LoadRemindersDueByAsync([alias, other], 1, 4, Nine.AddMinutes(2), CancellationToken.None))
            .Select(x => $"{x.Alias == other}:{x.Name}").Order()
            .ShouldBe(["False:at-the-time", "False:due", "False:overdue", "True:due"]);

        (await theActors.LoadRemindersDueByAsync([], 1, 4, Nine.AddMinutes(2), CancellationToken.None)).ShouldBeEmpty();

        // Every field comes back, as it does from the read of all of them
        var all = await theActors.LoadRemindersAsync([alias], 1, 4, CancellationToken.None);
        (await theActors.LoadRemindersDueByAsync([alias], 1, 4, Nine.AddDays(30), CancellationToken.None))
            .OrderBy(x => x.Name).ShouldBe(all.OrderBy(x => x.Name));
    }

    // A due time is kept with the offset it was written with by some stores, which then must not compare times as text
    [Fact]
    public async Task actors_a_due_time_written_with_another_offset_is_compared_as_an_instant()
    {
        var record = actorRecord(newAlias("device"), "a", hash: 1);
        var east = TimeSpan.FromHours(5);
        var west = TimeSpan.FromHours(-5);

        await theActors.ApplyReminderChangesAsync([
            // 14:01 in the east is 09:01 UTC: due
            ActorReminderChange.Replace(reminderFor(record, "east", Nine.AddMinutes(1).ToOffset(east))),

            // 05:00 in the west is 10:00 UTC: not due yet, though it reads earlier than 09:02
            ActorReminderChange.Replace(reminderFor(record, "west", Nine.AddHours(1).ToOffset(west)))
        ], CancellationToken.None);

        (await theActors.LoadRemindersDueByAsync([record.Alias], 1, 4, Nine.AddMinutes(2), CancellationToken.None))
            .Select(x => x.Name).ShouldBe(["east"]);
        (await theActors.LoadRemindersDueByAsync([record.Alias], 1, 4, Nine.AddMinutes(2).ToOffset(west),
            CancellationToken.None)).Select(x => x.Name).ShouldBe(["east"]);
    }

    [Fact]
    public async Task actors_inserting_reminders_if_absent_leaves_an_existing_one_alone()
    {
        var record = actorRecord(newAlias("device"), "a");
        var existing = reminderFor(record, "poll", Nine.AddMinutes(1));
        await theActors.ApplyReminderChangesAsync([ActorReminderChange.Replace(existing)], CancellationToken.None);

        await theActors.InsertRemindersIfAbsentAsync(
            [existing with { NextDue = Nine.AddDays(1) }, reminderFor(record, "warn", Nine.AddHours(2))],
            CancellationToken.None);

        var saved = await theActors.RemindersForAsync(record.Uri, CancellationToken.None);
        saved.Select(x => x.Name).ShouldBe(["poll", "warn"]);
        saved.Single(x => x.Name == "poll").NextDue.ShouldBe(Nine.AddMinutes(1));
    }
}
