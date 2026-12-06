using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ProtocoloApp.Api.Features.Today;
using ProtocoloApp.IntegrationTests.Infra;
using ProtocoloApp.IntegrationTests.Sync;

namespace ProtocoloApp.IntegrationTests.Mcp;

public sealed class McpToolsTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    private static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime);

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private async Task<(Plans.PlanApi Api, HttpClient Mcp, string Token)> SetupAsync()
    {
        var api = await McpTestApi.UserWithProtocolAsync(factory);
        var token = await McpTestApi.MintTokenAsync(factory, api.UserId);
        return (api, factory.CreateClientWithOwnIp(), token);
    }

    [Fact]
    public async Task Get_day_lists_the_targets_with_categories_and_pending_status()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "get_day");

        Assert.False(McpTestApi.IsError(result), result.GetRawText());
        var day = McpTestApi.Structured(result);
        Assert.Equal(Iso(Today), day.GetProperty("date").GetString());
        var targets = day.GetProperty("targets").EnumerateArray().ToList();
        Assert.Contains(targets, t => t.GetProperty("type").GetString() == "meal" && t.GetProperty("key").GetString() == "m1");
        var compound = targets.Single(t => t.GetProperty("key").GetString() == "item_a");
        Assert.Equal("compound", compound.GetProperty("category").GetString());
        Assert.Equal("pending", compound.GetProperty("status").GetString());
        Assert.Contains(targets, t => t.GetProperty("type").GetString() == "cardio");
    }

    [Fact]
    public async Task Mark_targets_writes_the_device_ids_and_get_day_reflects_them()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "mark_targets", new
        {
            marks = new object[]
            {
                new { target_type = "meal", target_key = "m1", status = "done" },
                new { target_type = "protocol_item", target_key = "item_a", status = "missed", reason = "ran_out" },
            },
        });

        Assert.False(McpTestApi.IsError(result), result.GetRawText());
        var records = await SyncApi.PullAllAsync(api.Client);
        var m1 = records.Single(r => r.Entity == "adherence_log" && r.Id == AdherenceIds.For(api.UserId, Today, "meal", "m1"));
        Assert.Equal("done", m1.Payload!.Value.GetProperty("status").GetString());
        var item = records.Single(r => r.Entity == "adherence_log" && r.Id == AdherenceIds.For(api.UserId, Today, "protocol_item", "item_a"));
        Assert.Equal("ran_out", item.Payload!.Value.GetProperty("reason").GetString());

        var day = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_day"));
        var targets = day.GetProperty("targets").EnumerateArray().ToList();
        Assert.Equal("done", targets.Single(t => t.GetProperty("key").GetString() == "m1").GetProperty("status").GetString());
        Assert.Equal("missed", targets.Single(t => t.GetProperty("key").GetString() == "item_a").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Unknown_key_is_a_rule_error_listing_the_valid_keys()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "mark_targets", new
        {
            marks = new object[] { new { target_type = "meal", target_key = "nao_existe", status = "done" } },
        });

        Assert.True(McpTestApi.IsError(result));
        Assert.Equal("unknown_target", McpTestApi.Structured(result).GetProperty("error").GetString());
        Assert.Contains("m1", result.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Future_date_is_refused()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "get_day", new { date = Iso(Today.AddDays(2)) });

        Assert.True(McpTestApi.IsError(result));
        Assert.Equal("future_date", McpTestApi.Structured(result).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Morning_checkin_saves_the_part_and_its_mark_with_the_device_ids()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "save_morning_checkin", new
        {
            sleep_quality = 4,
            energy_wake = 3,
            bowel = "normal",
            weight_kg = 80.4,
        });

        Assert.False(McpTestApi.IsError(result), result.GetRawText());
        var records = await SyncApi.PullAllAsync(api.Client);
        var checkin = records.Single(r => r.Entity == "daily_checkin" && r.Id == CheckinIds.For(api.UserId, Today));
        Assert.Equal(4, checkin.Payload!.Value.GetProperty("sleep_quality").GetInt32());
        Assert.Equal(80.4m, checkin.Payload!.Value.GetProperty("weight_kg").GetDecimal());
        Assert.Contains(records, r => r.Entity == "adherence_log" && r.Id == AdherenceIds.For(api.UserId, Today, "checkin", "checkin_morning"));
    }

    [Fact]
    public async Task Morning_checkin_without_the_required_fields_saves_nothing()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "save_morning_checkin", new { weight_kg = 80.4 });

        Assert.True(McpTestApi.IsError(result));
        var count = await api.WithDbAsync(db => db.DailyCheckins.CountAsync(c => c.UserId == api.UserId));
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task Evening_water_only_is_partial_and_later_water_keeps_the_scores_and_note()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var full = await McpTestApi.CallToolAsync(client, token, "save_evening_checkin", new
        {
            energy_day = 4,
            anxiety = 2,
            water_l = 2.0,
            note = "Dia tranquilo.",
        });
        Assert.False(McpTestApi.IsError(full), full.GetRawText());

        var water = await McpTestApi.CallToolAsync(client, token, "save_evening_checkin", new { water_l = 3.5 });
        Assert.False(McpTestApi.IsError(water), water.GetRawText());

        var stored = await api.WithDbAsync(db => db.DailyCheckins.AsNoTracking().SingleAsync(c => c.UserId == api.UserId));
        Assert.Equal(4, stored.EnergyDay);
        Assert.Equal(2, stored.Anxiety);
        Assert.Equal(3.5m, stored.WaterL);
        Assert.Equal("Dia tranquilo.", stored.Note);
    }

    [Fact]
    public async Task Evening_water_alone_does_not_mark_the_evening_checkin()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "save_evening_checkin", new { water_l = 1.5 });

        Assert.False(McpTestApi.IsError(result), result.GetRawText());
        var marked = await api.WithDbAsync(db => db.AdherenceLogs.AnyAsync(a => a.UserId == api.UserId && a.TargetKey == DayPlanner.CheckinEveningKey));
        Assert.False(marked);
    }

    [Fact]
    public async Task Cardio_done_marks_it_and_records_the_minutes_on_the_checkin()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "log_cardio", new { status = "done", minutes = 30 });

        Assert.False(McpTestApi.IsError(result), result.GetRawText());
        var stored = await api.WithDbAsync(db => db.DailyCheckins.AsNoTracking().SingleAsync(c => c.UserId == api.UserId));
        Assert.True(stored.CardioDone);
        Assert.Equal(30, stored.CardioMinutes);
        var mark = await api.WithDbAsync(db => db.AdherenceLogs.AsNoTracking().SingleAsync(a => a.UserId == api.UserId && a.TargetKey == DayPlanner.CardioKey));
        Assert.Equal(AdherenceStatus.Done, mark.Status);
    }

    [Fact]
    public async Task Deviation_is_added_counted_and_removed()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var added = await McpTestApi.CallToolAsync(client, token, "add_diet_deviation", new { description = "Fatia de bolo", quantity = "1 fatia", time = "15:30" });
        Assert.False(McpTestApi.IsError(added), added.GetRawText());
        var id = McpTestApi.Structured(added).GetProperty("id").GetString();

        var day = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_day"));
        Assert.Equal(id, Assert.Single(day.GetProperty("deviations").EnumerateArray()).GetProperty("id").GetString());

        var removed = await McpTestApi.CallToolAsync(client, token, "remove_diet_deviation", new { id });
        Assert.False(McpTestApi.IsError(removed), removed.GetRawText());
        var live = await api.WithDbAsync(db => db.DietDeviations.CountAsync(d => d.UserId == api.UserId && d.DeletedAt == null));
        Assert.Equal(0, live);
    }

    [Fact]
    public async Task Cycle_summary_reports_the_open_cycle()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "get_cycle_summary");

        Assert.False(McpTestApi.IsError(result), result.GetRawText());
        var cycle = McpTestApi.Structured(result);
        Assert.Equal("open", cycle.GetProperty("status").GetString());
        Assert.Equal("2099-12-31", cycle.GetProperty("update_date").GetString());
        Assert.Equal("Fase teste", cycle.GetProperty("phase_name").GetString());
    }

    [Fact]
    public async Task Rejected_part_of_an_atomic_write_leaves_nothing_behind()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        // 400 kg is outside the payload limits: the check-in is rejected, so its mark must not stay either.
        var result = await McpTestApi.CallToolAsync(client, token, "save_morning_checkin", new
        {
            sleep_quality = 4,
            energy_wake = 3,
            bowel = "normal",
            weight_kg = 400,
        });

        Assert.True(McpTestApi.IsError(result));
        Assert.StartsWith("rejected:", McpTestApi.Structured(result).GetProperty("error").GetString(), StringComparison.Ordinal);
        var marks = await api.WithDbAsync(db => db.AdherenceLogs.CountAsync(a => a.UserId == api.UserId));
        Assert.Equal(0, marks);
    }
}
