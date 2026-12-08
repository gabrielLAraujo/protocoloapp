using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ProtocoloApp.Api.Features.Files;
using ProtocoloApp.Api.Features.Plans;
using ProtocoloApp.Api.Features.Today;
using ProtocoloApp.IntegrationTests.Infra;
using ProtocoloApp.IntegrationTests.Plans;

namespace ProtocoloApp.IntegrationTests.Mcp;

/// <summary>The plan tools of the connector: read, draft, activate, cycle dates and the times of the day.</summary>
public sealed class McpPlanToolsTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    private static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime);

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The fictitious protocol with the first meal kept, a new meal, the compound dropped and the supplement kept.</summary>
    private const string NewProtocol = """
        {"phaseName":"Fase nova","updateDate":null,
         "meals":[
           {"key":"m1","label":"Refeição 1","items":[{"food":"Arroz","grams":120,"alternatives":[]}]},
           {"key":"m3","label":"Refeição 3","items":[{"food":"Ovos (3 un)","grams":null,"alternatives":[]}]}],
         "items":[
           {"key":"item_b","category":"supplement","name":"Suplemento B","doseText":"5 g","timing":"with_meal:m3","schedule":{"type":"daily"}}],
         "cardio":{"daily":true,"durationMin":30},
         "guidelines":[{"kind":"water_min_l","value":4}]}
        """;

    private const string NewWorkout = """
        {"rotation":{"type":"fixed_weekdays","map":{"mon":"a","tue":"off","wed":"a","thu":"off","fri":"a","sat":"off","sun":"off"}},
         "days":[
           {"key":"a","name":"Treino Novo","exercises":[
             {"key":"a1","name":"Agachamento Teste Mcp","sets":[{"repsMin":10,"repsMax":10},{"repsMin":10,"repsMax":10}]}]}]}
        """;

    private async Task<(PlanApi Api, HttpClient Mcp, string Token)> SetupAsync()
    {
        var api = await McpTestApi.UserWithProtocolAsync(factory);
        var token = await McpTestApi.MintTokenAsync(factory, api.UserId);
        return (api, factory.CreateClientWithOwnIp(), token);
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<Guid> SaveDraftAsync(HttpClient client, string token, string kind, string document, object? newExercises = null)
    {
        var arguments = new Dictionary<string, object?> { ["kind"] = kind, ["document"] = Json(document) };
        if (newExercises is not null)
            arguments["new_exercises"] = newExercises;
        var result = await McpTestApi.CallToolAsync(client, token, "save_plan_draft", arguments);
        Assert.False(McpTestApi.IsError(result), result.GetRawText());
        return McpTestApi.Structured(result).GetProperty("plan_id").GetGuid();
    }

    [Fact]
    public async Task Get_plan_returns_the_active_protocol_document()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var result = await McpTestApi.CallToolAsync(client, token, "get_plan", new { kind = "protocol" });

        Assert.False(McpTestApi.IsError(result), result.GetRawText());
        var data = McpTestApi.Structured(result);
        var plan = data.GetProperty("plan");
        Assert.Equal("active", plan.GetProperty("status").GetString());
        Assert.Equal("Fase teste", plan.GetProperty("document").GetProperty("phaseName").GetString());
        Assert.Equal(2, plan.GetProperty("document").GetProperty("meals").GetArrayLength());
        Assert.Equal(0, data.GetProperty("drafts").GetArrayLength());
    }

    [Fact]
    public async Task A_saved_and_activated_protocol_replaces_the_targets_of_the_day()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;
        var oldSource = await api.WithDbAsync(db => db.PlanVersions
            .Where(p => p.UserId == api.UserId && p.Status == PlanStatus.Active)
            .Select(p => p.SourceFileId)
            .SingleAsync());

        var saved = await McpTestApi.CallToolAsync(client, token, "save_plan_draft", new Dictionary<string, object?>
        {
            ["kind"] = "protocol",
            ["document"] = Json(NewProtocol),
        });

        Assert.False(McpTestApi.IsError(saved), saved.GetRawText());
        var draft = McpTestApi.Structured(saved);
        Assert.Equal("draft", draft.GetProperty("status").GetString());
        Assert.Empty(draft.GetProperty("problems").EnumerateObject());
        var added = draft.GetProperty("diff").GetProperty("added").EnumerateArray().Select(e => e.GetString()).ToList();
        var removed = draft.GetProperty("diff").GetProperty("removed").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("meals[m3]", added);
        Assert.Contains("items[item_a]", removed);
        var id = draft.GetProperty("plan_id").GetGuid();

        // Not active yet: the day still has the old compound.
        var before = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_day"));
        Assert.Contains(before.GetProperty("targets").EnumerateArray(), t => t.GetProperty("key").GetString() == "item_a");

        var activated = await McpTestApi.CallToolAsync(client, token, "activate_plan", new { plan_id = id });

        Assert.False(McpTestApi.IsError(activated), activated.GetRawText());
        Assert.Equal("active", McpTestApi.Structured(activated).GetProperty("status").GetString());
        var day = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_day"));
        var keys = day.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("key").GetString()).ToList();
        Assert.Contains("m3", keys);
        Assert.Contains("item_b", keys);
        Assert.DoesNotContain("item_a", keys);

        var rows = await api.WithDbAsync(db => db.PlanVersions.Where(p => p.UserId == api.UserId && p.Kind == PlanKind.Protocol).ToListAsync());
        Assert.Equal(PlanStatus.Archived, rows.Single(p => p.Id != id).Status);
        // A draft made by the connector points to the PDF of the version it replaces.
        Assert.Equal(oldSource, rows.Single(p => p.Id == id).SourceFileId);
    }

    [Fact]
    public async Task A_draft_with_problems_is_saved_but_not_activated()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;
        var broken = NewProtocol.Replace("\"category\":\"supplement\"", "\"category\":\"bogus\"", StringComparison.Ordinal);

        var saved = await McpTestApi.CallToolAsync(client, token, "save_plan_draft", new Dictionary<string, object?>
        {
            ["kind"] = "protocol",
            ["document"] = Json(broken),
        });

        Assert.False(McpTestApi.IsError(saved), saved.GetRawText());
        var draft = McpTestApi.Structured(saved);
        Assert.True(draft.GetProperty("problems").TryGetProperty("items[0].category", out _), draft.GetRawText());

        var activated = await McpTestApi.CallToolAsync(client, token, "activate_plan", new { plan_id = draft.GetProperty("plan_id").GetGuid() });

        Assert.True(McpTestApi.IsError(activated));
        Assert.Equal("invalid_plan", McpTestApi.Structured(activated).GetProperty("error").GetString());
        var active = await api.WithDbAsync(db => db.PlanVersions.SingleAsync(p => p.UserId == api.UserId && p.Status == PlanStatus.Active));
        Assert.NotEqual(draft.GetProperty("plan_id").GetGuid(), active.Id);
    }

    [Fact]
    public async Task A_draft_can_be_replaced_until_it_is_activated()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;
        var id = await SaveDraftAsync(client, token, "protocol", NewProtocol);

        var replaced = await McpTestApi.CallToolAsync(client, token, "save_plan_draft", new Dictionary<string, object?>
        {
            ["kind"] = "protocol",
            ["plan_id"] = id,
            ["document"] = Json(NewProtocol.Replace("Fase nova", "Fase revisada", StringComparison.Ordinal)),
        });
        Assert.False(McpTestApi.IsError(replaced), replaced.GetRawText());
        Assert.Equal(id, McpTestApi.Structured(replaced).GetProperty("plan_id").GetGuid());

        var read = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_plan", new { kind = "protocol", plan_id = id }));
        Assert.Equal("Fase revisada", read.GetProperty("plan").GetProperty("document").GetProperty("phaseName").GetString());

        Assert.False(McpTestApi.IsError(await McpTestApi.CallToolAsync(client, token, "activate_plan", new { plan_id = id })));
        var again = await McpTestApi.CallToolAsync(client, token, "save_plan_draft", new Dictionary<string, object?>
        {
            ["kind"] = "protocol",
            ["plan_id"] = id,
            ["document"] = Json(NewProtocol),
        });
        Assert.True(McpTestApi.IsError(again));
        Assert.Equal("not_a_draft", McpTestApi.Structured(again).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_workout_needs_a_version_to_start_from_and_then_creates_the_new_exercises()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var first = await McpTestApi.CallToolAsync(client, token, "save_plan_draft", new Dictionary<string, object?>
        {
            ["kind"] = "workout",
            ["document"] = Json(NewWorkout),
        });
        Assert.True(McpTestApi.IsError(first));
        Assert.Equal("no_base_version", McpTestApi.Structured(first).GetProperty("error").GetString());

        var fileId = await api.CreateFileAsync(FileKind.WorkoutPdf);
        var created = await api.CreateDraftAsync(fileId, PlanKind.Workout, PlanSamples.Workout);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using (var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync()))
            Assert.Equal(HttpStatusCode.OK, (await api.ActivateAsync(body.RootElement.GetProperty("planVersionId").GetGuid())).StatusCode);

        var id = await SaveDraftAsync(client, token, "workout", NewWorkout, new[] { new { name = "Agachamento Teste Mcp", group = "quads" } });
        var activated = await McpTestApi.CallToolAsync(client, token, "activate_plan", new { plan_id = id });

        Assert.False(McpTestApi.IsError(activated), activated.GetRawText());
        var exercise = await api.WithDbAsync(db => db.Exercises.SingleAsync(e => e.UserId == api.UserId && e.Name == "Agachamento Teste Mcp"));
        Assert.Equal(MuscleGroup.Quads, exercise.PrimaryMuscleGroup);
        var plan = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_plan", new { kind = "workout" })).GetProperty("plan");
        Assert.Equal("fixed_weekdays", plan.GetProperty("document").GetProperty("rotation").GetProperty("type").GetString());
        var linked = plan.GetProperty("document").GetProperty("days")[0].GetProperty("exercises")[0].GetProperty("exerciseId").GetGuid();
        Assert.Equal(exercise.Id, linked);
    }

    [Fact]
    public async Task Set_cycle_dates_moves_the_update_date_and_the_cycle()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;
        var newEnd = Today.AddMonths(2);

        var result = await McpTestApi.CallToolAsync(client, token, "set_cycle_dates", new { update_date = Iso(newEnd) });

        Assert.False(McpTestApi.IsError(result), result.GetRawText());
        var summary = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_cycle_summary"));
        Assert.Equal(Iso(newEnd), summary.GetProperty("update_date").GetString());
        var plan = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_plan", new { kind = "protocol" })).GetProperty("plan");
        Assert.Equal(Iso(newEnd), plan.GetProperty("document").GetProperty("updateDate").GetString());
    }

    [Fact]
    public async Task Set_schedule_writes_the_times_and_keeps_one_row_per_slot()
    {
        var (api, mcp, token) = await SetupAsync();
        using var owned = api;
        using var client = mcp;

        var first = await McpTestApi.CallToolAsync(client, token, "set_schedule", new
        {
            slots = new object[] { new { slot = "meal_m1", time = "07:30" } },
        });
        Assert.False(McpTestApi.IsError(first), first.GetRawText());

        var second = await McpTestApi.CallToolAsync(client, token, "set_schedule", new
        {
            slots = new object[] { new { slot = "meal_m1", day_type = "off", time = "08:15", reminder_enabled = false } },
        });
        Assert.False(McpTestApi.IsError(second), second.GetRawText());

        var rows = await api.WithDbAsync(db => db.ScheduleSlots.Where(s => s.UserId == api.UserId && s.Slot == "meal_m1" && s.DeletedAt == null).ToListAsync());
        Assert.Equal(2, rows.Count);
        var off = rows.Single(r => r.DayType == DayType.Off);
        Assert.Equal(new TimeOnly(8, 15), off.Time);
        Assert.False(off.ReminderEnabled);
        Assert.Equal(new TimeOnly(7, 30), rows.Single(r => r.DayType == DayType.Training).Time);

        var schedule = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_schedule"));
        Assert.Equal(2, schedule.GetProperty("slots").GetArrayLength());
        Assert.Contains(schedule.GetProperty("plan_slots").EnumerateArray(), s => s.GetProperty("slot").GetString() == "meal_m2");

        // No workout plan: the day uses the rest-day times.
        var day = McpTestApi.Structured(await McpTestApi.CallToolAsync(client, token, "get_day"));
        var meal = day.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("key").GetString() == "m1");
        Assert.Equal("08:15", meal.GetProperty("time").GetString());
    }
}
