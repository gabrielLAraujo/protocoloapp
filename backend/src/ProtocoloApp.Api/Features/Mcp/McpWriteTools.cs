using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ProtocoloApp.Api.Features.DailyCheckins;
using ProtocoloApp.Api.Features.DietDeviations;
using ProtocoloApp.Api.Features.Plans;
using ProtocoloApp.Api.Features.Sync;
using ProtocoloApp.Api.Features.Today;

namespace ProtocoloApp.Api.Features.Mcp;

/// <summary>
/// The write tools. Each builds the same sync changes a device would push (same ids, same payloads) and applies them with
/// <see cref="SyncPushService"/>, so the server rules hold and the devices get the rows by pull. A check-in and its mark go
/// in one atomic batch, as the app saves them in one transaction.
/// </summary>
public static class McpWriteTools
{
    private const string TimeFormat = "HH':'mm";

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private static readonly string[] Statuses = ["done", "partial", "missed", "clear"];

    public static async Task<(string Summary, object Data)> MarkTargetsAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var date = McpTools.ResolveDate(context, args);
        var marks = args.Objects("marks");
        if (marks.Count is 0 or > 30)
            throw new McpToolException(McpToolArgs.Code("marks"), "Informe de 1 a 30 marcas.");

        var plan = await DayPlanLoader.LoadAsync(context.Db, context.UserId, date, context.Zone, ct);
        var changes = new List<SyncChange>(marks.Count);
        var described = new List<(string Type, string Key, string Status)>(marks.Count);
        foreach (var raw in marks)
        {
            var mark = McpToolArgs.Of(raw);
            var type = mark.String("target_type", 32);
            var key = mark.String("target_key", AdherenceLog.MaxKeyLength);
            var status = mark.String("status", 16);
            var reason = mark.String("reason", AdherenceLog.MaxReasonLength);
            var note = mark.String("note", AdherenceLog.MaxNoteLength);

            if (type is not ("meal" or "protocol_item"))
                throw new McpToolException(
                    "unknown_target",
                    "Só refeições (meal) e itens do protocolo (protocol_item) se marcam aqui. Cardio: log_cardio; check-in: save_morning_checkin/save_evening_checkin; treino: vem do Hevy.");
            if (status is null || !Statuses.Contains(status))
                throw new McpToolException(McpToolArgs.Code("status"), "status precisa ser done, partial, missed ou clear.");

            var targetType = EnumText.Parse<AdherenceTargetType>(type);
            if (key is null || !plan.Targets.Any(t => t.Type == targetType && t.Key == key))
            {
                var valid = string.Join(", ", plan.Targets.Where(t => t.Type == targetType).Select(t => $"{t.Key} ({t.Label})"));
                throw new McpToolException(
                    "unknown_target",
                    $"'{key}' não é um {(targetType == AdherenceTargetType.Meal ? "refeição" : "item do protocolo")} de {McpTools.DayLabel(date)}. Chaves válidas: {(valid.Length == 0 ? "nenhuma" : valid)}.");
            }

            if (reason is not null && (status is "done" or "clear" || !AdherenceLog.IsReasonAllowed(reason, targetType)))
                throw new McpToolException("invalid_reason", "Motivo inválido: só com partial ou missed, e ran_out só para item do protocolo.");

            changes.Add(AdherenceChange(context, date, targetType, key, status, reason, note));
            described.Add((type, key, status));
        }

        var results = await context.Push.ApplyAsync(context.UserId, changes, ct);
        var outcome = results.Select((r, i) => new MarkResult(
            described[i].Type, described[i].Key, described[i].Status, Text(r.Status), r.Errors)).ToList();
        var applied = outcome.Count(o => o.Result != "rejected");
        var summary = string.Create(PtBr, $"{McpTools.DayLabel(date)}: {applied} de {outcome.Count} marcas gravadas.");
        if (outcome.Any(o => o.Result == "rejected"))
            summary += " Algumas foram recusadas (ver errors).";
        return (summary, new { date, marks = outcome });
    }

    public static async Task<(string Summary, object Data)> SaveMorningCheckinAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var date = McpTools.ResolveDate(context, args);
        var stored = await StoredCheckinAsync(context, date, ct);
        var bowelText = args.String("bowel", 16);
        if (bowelText is not null && !BowelText.IsValid(bowelText))
            throw new McpToolException(McpToolArgs.Code("bowel"), "bowel precisa ser normal, loose ou constipated.");

        var payload = new DailyCheckinPayload
        {
            Date = date,
            Parts = [CheckinPart.Morning],
            SleepQuality = args.Has("sleep_quality") ? args.Int("sleep_quality") : stored?.SleepQuality,
            EnergyWake = args.Has("energy_wake") ? args.Int("energy_wake") : stored?.EnergyWake,
            Bowel = args.Has("bowel") ? bowelText : stored?.Bowel is { } b ? BowelText.ToText(b) : null,
            WeightKg = args.Has("weight_kg") ? args.Decimal("weight_kg") : stored?.WeightKg,
        };

        var missing = new List<string>();
        if (payload.SleepQuality is null)
            missing.Add("sleep_quality (sono)");
        if (payload.EnergyWake is null)
            missing.Add("energy_wake (disposição ao acordar)");
        if (payload.Bowel is null)
            missing.Add("bowel (intestino)");
        if (missing.Count > 0)
            throw new McpToolException(McpToolArgs.Code(missing[0].Split(' ')[0]), "O check-in da manhã precisa de: " + string.Join(", ", missing) + ".");

        await ApplyAtomicAsync(
            context,
            [
                CheckinChange(context, date, payload),
                AdherenceChange(context, date, AdherenceTargetType.Checkin, DayPlanner.CheckinMorningKey, "done", null, null),
            ],
            ct);

        var summary = string.Create(PtBr, $"Check-in da manhã de {McpTools.DayLabel(date)} salvo");
        if (payload.WeightKg is { } kg)
            summary += string.Create(PtBr, $" (peso {kg:0.##} kg)");
        return (summary + ".", new { date, saved = "morning", morning = MorningOf(payload) });
    }

    public static async Task<(string Summary, object Data)> SaveEveningCheckinAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var date = McpTools.ResolveDate(context, args);
        var stored = await StoredCheckinAsync(context, date, ct);
        var payload = new DailyCheckinPayload
        {
            Date = date,
            Parts = [CheckinPart.Evening],
            EnergyDay = args.Has("energy_day") ? args.Int("energy_day") : stored?.EnergyDay,
            Anxiety = args.Has("anxiety") ? args.Int("anxiety") : stored?.Anxiety,
            WaterL = args.Has("water_l") ? args.Decimal("water_l") : stored?.WaterL,
            Stress = args.Has("stress") ? args.Int("stress") : stored?.Stress,
            Mood = args.Has("mood") ? args.Int("mood") : stored?.Mood,
            Note = args.Has("note") ? args.String("note", DailyCheckin.MaxNoteLength) : stored?.Note,
        };

        var complete = payload.EnergyDay is not null || payload.Anxiety is not null;
        if (complete)
        {
            var missing = new List<string>();
            if (payload.EnergyDay is null)
                missing.Add("energy_day (disposição no dia)");
            if (payload.Anxiety is null)
                missing.Add("anxiety (ansiedade)");
            if (payload.WaterL is null)
                missing.Add("water_l (água)");
            if (missing.Count > 0)
                throw new McpToolException(McpToolArgs.Code(missing[0].Split(' ')[0]), "O check-in da noite completo precisa de: " + string.Join(", ", missing) + ".");
        }
        else if (payload.WaterL is null && payload.Note is null && payload.Stress is null && payload.Mood is null)
        {
            throw new McpToolException(McpToolArgs.Code("water_l"), "Nada para salvar no check-in da noite.");
        }

        // Water or a note alone is the partial evening the app logs during the day: no mark until the scores come.
        List<SyncChange> changes = [CheckinChange(context, date, payload)];
        if (complete)
            changes.Add(AdherenceChange(context, date, AdherenceTargetType.Checkin, DayPlanner.CheckinEveningKey, "done", null, null));
        await ApplyAtomicAsync(context, changes, ct);

        var summary = complete
            ? string.Create(PtBr, $"Check-in da noite de {McpTools.DayLabel(date)} salvo")
            : string.Create(PtBr, $"Check-in da noite de {McpTools.DayLabel(date)} atualizado (parcial)");
        if (payload.WaterL is { } water)
            summary += string.Create(PtBr, $"; água {water:0.##} L");
        return (summary + ".", new
        {
            date,
            saved = complete ? "evening" : "evening_partial",
            evening = new McpReadTools.EveningView(payload.EnergyDay, payload.Anxiety, payload.WaterL, payload.Stress, payload.Mood, payload.Note),
        });
    }

    public static async Task<(string Summary, object Data)> LogCardioAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var date = McpTools.ResolveDate(context, args);
        var status = args.String("status", 16);
        if (status is null || !Statuses.Contains(status))
            throw new McpToolException(McpToolArgs.Code("status"), "status precisa ser done, partial, missed ou clear.");
        var reason = args.String("reason", AdherenceLog.MaxReasonLength);
        if (reason is not null && (status is "done" or "clear" || !AdherenceLog.IsReasonAllowed(reason, AdherenceTargetType.Cardio)))
            throw new McpToolException("invalid_reason", "Motivo inválido: só com partial ou missed.");
        var note = args.String("note", AdherenceLog.MaxNoteLength);

        var plan = await DayPlanLoader.LoadAsync(context.Db, context.UserId, date, context.Zone, ct);
        if (!plan.Targets.Any(t => t.Type == AdherenceTargetType.Cardio))
            throw new McpToolException("unknown_target", $"O protocolo não tem cardio em {McpTools.DayLabel(date)}.");

        // setCardio: the mark, then (unless partial) the cardio part of the check-in.
        List<SyncChange> changes = [AdherenceChange(context, date, AdherenceTargetType.Cardio, DayPlanner.CardioKey, status, reason, note)];
        int? minutes = null;
        if (status != "partial")
        {
            var stored = await StoredCheckinAsync(context, date, ct);
            bool? done = status switch { "done" => true, "missed" => false, _ => null };
            var kept = stored?.CardioDone == true ? stored.CardioMinutes : null;
            minutes = done == true ? (args.Has("minutes") ? args.Int("minutes") : kept) : null;
            var unchanged = stored is not null && stored.CardioDone == done && stored.CardioMinutes == minutes;
            if (!(stored is null && done is null) && !unchanged)
            {
                changes.Add(CheckinChange(context, date, new DailyCheckinPayload
                {
                    Date = date,
                    Parts = [CheckinPart.Cardio],
                    CardioDone = done,
                    CardioMinutes = minutes,
                }));
            }
        }

        await ApplyAtomicAsync(context, changes, ct);

        var label = status switch { "done" => "feito", "partial" => "parcial", "missed" => "não feito", _ => "sem marca" };
        var summary = string.Create(PtBr, $"Cardio de {McpTools.DayLabel(date)}: {label}");
        if (minutes is { } m)
            summary += string.Create(PtBr, $" ({m} min)");
        return (summary + ".", new { date, status, minutes });
    }

    public static async Task<(string Summary, object Data)> AddDietDeviationAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var date = McpTools.ResolveDate(context, args);
        var description = args.String("description", DietDeviation.MaxDescriptionLength)
            ?? throw new McpToolException(McpToolArgs.Code("description"), "Informe o que foi comido.");
        var mealKey = args.String("meal_key", DietDeviation.MaxKeyLength);
        var time = args.String("time", 5);
        var quantity = args.String("quantity", DietDeviation.MaxQuantityLength);
        if (time is not null && !TimeOnly.TryParseExact(time, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new McpToolException(McpToolArgs.Code("time"), "Horário inválido: use HH:mm.");

        if (mealKey is not null)
        {
            var plan = await DayPlanLoader.LoadAsync(context.Db, context.UserId, date, context.Zone, ct);
            if (!plan.Targets.Any(t => t.Type == AdherenceTargetType.Meal && t.Key == mealKey))
            {
                var valid = string.Join(", ", plan.Targets.Where(t => t.Type == AdherenceTargetType.Meal).Select(t => $"{t.Key} ({t.Label})"));
                throw new McpToolException("unknown_target", $"'{mealKey}' não é uma refeição de {McpTools.DayLabel(date)}. Refeições: {(valid.Length == 0 ? "nenhuma" : valid)}.");
            }
        }

        var id = Guid.CreateVersion7();
        var payload = new DietDeviationPayload { Date = date, MealKey = mealKey, Time = time, Description = description, Quantity = quantity };
        await ApplyAtomicAsync(context, [Change(DietDeviationSyncHandler.EntityName, id, SyncOp.Upsert, SyncPayload.Write(payload), context.Now)], ct);

        return (string.Create(PtBr, $"Desvio registrado em {McpTools.DayLabel(date)}: {description}."), new { date, id });
    }

    public static async Task<(string Summary, object Data)> RemoveDietDeviationAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var text = args.String("id", 64);
        if (!Guid.TryParse(text, out var id))
            throw new McpToolException(McpToolArgs.Code("id"), "Id inválido.");

        var exists = await context.Db.DietDeviations.AsNoTracking()
            .AnyAsync(d => d.Id == id && d.UserId == context.UserId && d.DeletedAt == null, ct);
        if (!exists)
            throw new McpToolException("not_found", "Desvio não encontrado.");

        await ApplyAtomicAsync(context, [Change(DietDeviationSyncHandler.EntityName, id, SyncOp.Delete, null, context.Now)], ct);
        return ("Desvio apagado.", new { id, deleted = true });
    }

    private static Task<DailyCheckin?> StoredCheckinAsync(McpToolContext context, DateOnly date, CancellationToken ct) =>
        context.Db.DailyCheckins.AsNoTracking()
            .Where(c => c.UserId == context.UserId && c.Date == date && c.DeletedAt == null)
            .FirstOrDefaultAsync(ct);

    private static SyncChange CheckinChange(McpToolContext context, DateOnly date, DailyCheckinPayload payload) =>
        Change(DailyCheckinSyncHandler.EntityName, CheckinIds.For(context.UserId, date), SyncOp.Upsert, SyncPayload.Write(payload), context.Now);

    private static SyncChange AdherenceChange(
        McpToolContext context, DateOnly date, AdherenceTargetType type, string key, string status, string? reason, string? note)
    {
        var typeText = EnumText.ToText(type);
        var id = AdherenceIds.For(context.UserId, date, typeText, key);
        if (status == "clear")
            return Change(AdherenceLogSyncHandler.EntityName, id, SyncOp.Delete, null, context.Now);

        var payload = new AdherenceLogPayload { Date = date, TargetType = typeText, TargetKey = key, Status = status, Reason = reason, Note = note };
        return Change(AdherenceLogSyncHandler.EntityName, id, SyncOp.Upsert, SyncPayload.Write(payload), context.Now);
    }

    internal static SyncChange Change(string entity, Guid id, SyncOp op, JsonElement? payload, DateTimeOffset at) => new(entity, id, op, payload, at);

    /// <summary>All or nothing; a rejected change becomes a rule error with the sync code.</summary>
    internal static async Task ApplyAtomicAsync(McpToolContext context, IReadOnlyList<SyncChange> changes, CancellationToken ct)
    {
        var results = await context.Push.ApplyAsync(context.UserId, changes, ct, atomic: true);
        var rejected = results.FirstOrDefault(r => r.Status == SyncResultStatus.Rejected);
        if (rejected is not null)
        {
            var code = rejected.Errors is { Count: > 0 } errors ? errors[0] : "rejected";
            throw new McpToolException($"rejected:{code}", "O ProtocoloApp recusou o registro: " + code + ".");
        }
    }

    private static string Text(SyncResultStatus status) => status switch
    {
        SyncResultStatus.Applied => "applied",
        SyncResultStatus.Stale => "stale",
        _ => "rejected",
    };

    private static McpReadTools.MorningView MorningOf(DailyCheckinPayload payload) =>
        new(payload.SleepQuality, payload.EnergyWake, payload.Bowel, payload.WeightKg);

    private sealed record MarkResult(string TargetType, string TargetKey, string Status, string Result, IReadOnlyList<string>? Errors);
}
