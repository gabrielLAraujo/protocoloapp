using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ProtocoloApp.Api.Features.Plans;
using ProtocoloApp.Api.Features.Plans.Extraction;
using ProtocoloApp.Api.Features.Sync;
using ProtocoloApp.Api.Features.Today;
using ProtocoloApp.Api.Features.Updates;

namespace ProtocoloApp.Api.Features.Mcp;

/// <summary>
/// The plan tools: read the protocol or the workout plan, save a draft and activate it, change the cycle dates and the times
/// of the day. They reuse the rules of the review screen (<see cref="PlanEndpoints"/>) and of activation
/// (<see cref="PlanActivation"/>), so a plan saved here is the same as one reviewed in the app. A draft made here has no PDF
/// of its own: it points to the source file of the current version of the same kind.
/// </summary>
public static class McpPlanTools
{
    private const string DateFormat = "yyyy-MM-dd";

    private const string TimeFormat = "HH':'mm";

    private const int MaxDrafts = 10;

    private const int MaxChangesShown = 60;

    private const int MaxErrorsShown = 15;

    private const int MaxScheduleEntries = 40;

    private const int MaxNewExercises = 200;

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public static async Task<(string Summary, object Data)> GetPlanAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var kind = ReadKind(args);
        var planId = ReadId(args, "plan_id");
        var versions = context.Db.PlanVersions.AsNoTracking()
            .Where(p => p.UserId == context.UserId && p.DeletedAt == null && p.Kind == kind);

        var plan = planId is { } id
            ? await versions.SingleOrDefaultAsync(p => p.Id == id, ct) ?? throw NotFound(kind)
            : await versions.SingleOrDefaultAsync(p => p.Status == PlanStatus.Active, ct);

        var drafts = (await versions.Where(p => p.Status == PlanStatus.Draft)
                .OrderByDescending(p => p.CreatedAt)
                .Take(MaxDrafts)
                .Select(p => new { p.Id, p.CreatedAt })
                .ToListAsync(ct))
            .Select(d => new DraftView(d.Id, d.CreatedAt))
            .ToList();

        if (plan is null)
        {
            return (
                string.Create(PtBr, $"Nenhum {Noun(kind)} ativo. Rascunhos: {drafts.Count}."),
                new { kind = KindText(kind), plan = (PlanView?)null, problems = (object?)null, drafts });
        }

        IReadOnlyDictionary<string, string[]>? problems = plan.Status == PlanStatus.Draft
            ? PlanActivation.Validate(plan.Kind, plan.Document.RootElement)
            : null;
        var view = new PlanView(plan.Id, StatusText(plan.Status), plan.CreatedAt, plan.ActivatedAt, plan.Document.RootElement.Clone());
        var summary = Describe(plan);
        if (problems is { Count: > 0 })
            summary += string.Create(PtBr, $" {problems.Count} campo(s) a corrigir antes de ativar.");
        return (summary, new { kind = KindText(kind), plan = view, problems, drafts });
    }

    public static async Task<(string Summary, object Data)> SavePlanDraftAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var kind = ReadKind(args);
        var planId = ReadId(args, "plan_id");
        var document = args.Object("document")
            ?? throw new McpToolException(McpToolArgs.Code("document"), "Informe o documento inteiro do plano em document.");
        var suggestions = ReadSuggestions(args);

        var normalized = PlanEndpoints.Normalize(kind, document, out var readErrors)
            ?? throw new McpToolException("invalid_document", "O documento não pôde ser lido: " + DescribeErrors(readErrors) + ".");
        if (suggestions is not null)
        {
            var problems = PlanEndpoints.ValidateSuggestions(suggestions);
            if (problems.Count > 0)
                throw new McpToolException(McpToolArgs.Code("new_exercises"), "Exercícios novos inválidos: " + DescribeErrors(problems) + ".");
        }

        var db = context.Db;
        var userId = context.UserId;
        PlanVersion plan;
        bool created;
        await using (var transaction = await SyncWrites.BeginAsync(db, userId, ct))
        {
            if (planId is { } id)
            {
                plan = await db.PlanVersions.SingleOrDefaultAsync(p => p.Id == id && p.UserId == userId && p.DeletedAt == null && p.Kind == kind, ct)
                    ?? throw NotFound(kind);
                if (plan.Status != PlanStatus.Draft)
                    throw new McpToolException("not_a_draft", "Só um rascunho pode ser editado. Chame sem plan_id para criar um rascunho novo.");
                created = false;
            }
            else
            {
                // No PDF here: the draft points to the source file of the current version of the same kind.
                var sourceFileId = await db.PlanVersions.AsNoTracking()
                    .Where(p => p.UserId == userId && p.DeletedAt == null && p.Kind == kind)
                    .OrderByDescending(p => p.Status == PlanStatus.Active)
                    .ThenByDescending(p => p.CreatedAt)
                    .Select(p => (Guid?)p.SourceFileId)
                    .FirstOrDefaultAsync(ct)
                    ?? throw new McpToolException(
                        "no_base_version",
                        $"Ainda não há {Noun(kind)} no app para servir de base: importe o primeiro PDF pelo app.");
                plan = new PlanVersion
                {
                    Id = Guid.NewGuid(),
                    UserId = userId,
                    Kind = kind,
                    Status = PlanStatus.Draft,
                    SourceFileId = sourceFileId,
                    // No AI answer to keep: only where the draft came from.
                    RawExtraction = JsonDocument.Parse("""{"source":"mcp"}"""),
                };
                created = true;
            }

            var finalDocument = normalized;
            var newExercises = plan.NewExercises;
            if (kind == PlanKind.Workout)
            {
                // Normalized above, so it reads.
                PlanDocuments.TryRead<WorkoutDocument>(finalDocument, out var workout, out _);
                var known = await ExerciseLinking.LoadHintsAsync(db, userId, ct);
                var linked = await CatalogLinks.CleanAsync(db, ExerciseLinking.LinkExercises(workout!, known, []), ct);
                finalDocument = PlanDocuments.Serialize(linked);
                if (suggestions is not null)
                    newExercises = PlanMapping.WriteNewExercises(await CatalogLinks.CleanAsync(db, [.. ExerciseLinking.WithoutKnown(suggestions, known)], ct));
            }

            plan.Document = JsonDocument.Parse(finalDocument.GetRawText());
            plan.NewExercises = newExercises;
            plan.ExtractionError = null;
            if (!created)
            {
                db.Entry(plan).Property(p => p.Document).IsModified = true;
                db.Entry(plan).Property(p => p.NewExercises).IsModified = true;
            }

            await SyncWrites.StampAsync(db, plan, userId, context.Clock, ct);
            if (created)
                db.PlanVersions.Add(plan);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        var remaining = PlanActivation.Validate(kind, plan.Document.RootElement);
        var active = await db.PlanVersions.AsNoTracking()
            .SingleOrDefaultAsync(p => p.UserId == userId && p.Kind == kind && p.Status == PlanStatus.Active && p.DeletedAt == null, ct);
        var diff = PlanDiff.Compute(active?.Document.RootElement, plan.Document.RootElement);

        var summary = string.Create(
            PtBr,
            $"Rascunho do {Noun(kind)} {(created ? "criado" : "atualizado")} ({plan.Id}): {diff.Added.Count} adicionado(s), {diff.Removed.Count} removido(s), {diff.Changed.Count} valor(es) alterado(s) em relação ao ativo.");
        summary += remaining.Count > 0
            ? string.Create(PtBr, $" Falta corrigir {remaining.Count} campo(s) antes de ativar (ver problems).")
            : " Pronto para activate_plan.";

        return (summary, new
        {
            plan_id = plan.Id,
            kind = KindText(kind),
            status = StatusText(plan.Status),
            problems = remaining,
            diff = new DiffView(diff.Added, diff.Removed, diff.Changed.Count, [.. diff.Changed.Take(MaxChangesShown)]),
        });
    }

    public static async Task<(string Summary, object Data)> ActivatePlanAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var id = ReadId(args, "plan_id") ?? throw new McpToolException(McpToolArgs.Code("plan_id"), "Informe o plan_id do rascunho.");
        var cycleStart = ReadDate(args, "cycle_start");
        if (cycleStart is { } start && !PlanActivation.IsValidCycleStart(start, context.Now))
            throw new McpToolException(McpToolArgs.Code("cycle_start"), "Data de início do ciclo inválida.");

        var result = await PlanActivation.ActivateAsync(context.Db, context.Clock, context.UserId, id, cycleStart, ct);
        switch (result.Outcome)
        {
            case ActivationOutcome.Activated:
            case ActivationOutcome.AlreadyActive:
                var plan = result.Plan!;
                var activatedOn = plan.ActivatedAt is { } at
                    ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, context.Zone).DateTime)
                    : context.Today;
                var already = result.Outcome == ActivationOutcome.AlreadyActive;
                var summary = already
                    ? string.Create(PtBr, $"Este {Noun(plan.Kind)} já estava ativo (desde {activatedOn:dd/MM}).")
                    : string.Create(PtBr, $"{Capitalize(Noun(plan.Kind))} ativado a partir de {activatedOn:dd/MM}; a versão anterior foi arquivada.");
                return (summary, new { plan_id = plan.Id, kind = KindText(plan.Kind), status = StatusText(plan.Status), activated_on = activatedOn, already_active = already });
            case ActivationOutcome.NotFound:
                throw new McpToolException("not_found", "Versão do plano não encontrada.");
            case ActivationOutcome.NotADraft:
                throw new McpToolException("not_a_draft", "Esta versão já foi arquivada; salve um rascunho novo com save_plan_draft.");
            default:
                throw new McpToolException("invalid_plan", "O plano tem erros e não foi ativado: " + DescribeErrors(result.Errors) + ".");
        }
    }

    public static async Task<(string Summary, object Data)> SetCycleDatesAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        if (!args.Has("update_date") && !args.Has("billing_date"))
            throw new McpToolException(McpToolArgs.Code("update_date"), "Informe update_date e/ou billing_date.");
        var newUpdate = ReadDate(args, "update_date");
        var newBilling = ReadDate(args, "billing_date");
        if (newUpdate is { } u && !PlanActivation.IsValidDocumentDate(u, context.Now))
            throw new McpToolException(McpToolArgs.Code("update_date"), "Data de atualização inválida.");
        if (newBilling is { } b && !PlanActivation.IsValidDocumentDate(b, context.Now))
            throw new McpToolException(McpToolArgs.Code("billing_date"), "Data da mensalidade inválida.");

        var db = context.Db;
        var userId = context.UserId;
        await using var transaction = await SyncWrites.BeginAsync(db, userId, ct);
        var plan = await db.PlanVersions.SingleOrDefaultAsync(
                p => p.UserId == userId && p.Kind == PlanKind.Protocol && p.Status == PlanStatus.Active && p.DeletedAt == null,
                ct)
            ?? throw new McpToolException("no_active_plan", "Não há protocolo ativo.");
        if (!PlanDocuments.TryRead<ProtocolDocument>(plan.Document.RootElement, out var protocol, out _))
            throw new McpToolException("unreadable_plan", "O documento do protocolo não pôde ser lido.");

        // Omitted keeps the stored date; null clears it.
        var updateDate = args.Has("update_date") ? newUpdate : protocol!.UpdateDate;
        var billingDate = args.Has("billing_date") ? newBilling : protocol!.BillingDate;
        var updated = protocol! with { UpdateDate = updateDate, BillingDate = billingDate };
        plan.Document = JsonDocument.Parse(PlanDocuments.Serialize(updated).GetRawText());
        db.Entry(plan).Property(p => p.Document).IsModified = true;
        await SyncWrites.StampAsync(db, plan, userId, context.Clock, ct);
        await db.SaveChangesAsync(ct);
        // The cycle follows the update date (a null date keeps the cycle's end).
        await UpdateCycles.ApplyDatesAsync(db, plan, updateDate, context.Clock, ct);
        await transaction.CommitAsync(ct);

        var updateText = updateDate?.ToString("dd/MM/yyyy", PtBr) ?? "sem data";
        var billingText = billingDate?.ToString("dd/MM/yyyy", PtBr) ?? "sem data";
        var summary = $"Datas do protocolo: atualização {updateText}, mensalidade {billingText}.";
        return (summary, new { plan_id = plan.Id, update_date = updateDate, billing_date = billingDate });
    }

    public static async Task<(string Summary, object Data)> GetScheduleAsync(McpToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var rows = await context.Db.ScheduleSlots.AsNoTracking()
            .Where(s => s.UserId == context.UserId && s.DeletedAt == null)
            .ToListAsync(ct);
        var slots = rows
            .OrderBy(s => s.Slot, StringComparer.Ordinal)
            .ThenBy(s => s.DayType)
            .Select(ToView)
            .ToList();
        var planSlots = await PlanSlotsAsync(context, ct);
        var missing = planSlots.Count(p => !rows.Any(r => r.Slot == p.Slot));

        var summary = string.Create(PtBr, $"{slots.Count} horário(s) salvos.");
        if (missing > 0)
            summary += string.Create(PtBr, $" {missing} horário(s) do plano ativo ainda sem hora (ver plan_slots).");
        return (summary, new { slots, plan_slots = planSlots });
    }

    public static async Task<(string Summary, object Data)> SetScheduleAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var entries = args.Objects("slots");
        if (entries.Count is 0 or > MaxScheduleEntries)
            throw new McpToolException(McpToolArgs.Code("slots"), $"Informe de 1 a {MaxScheduleEntries} horários.");

        var existing = await context.Db.ScheduleSlots.AsNoTracking()
            .Where(s => s.UserId == context.UserId && s.DeletedAt == null)
            .ToListAsync(ct);

        var changes = new List<SyncChange>();
        var written = new List<SlotView>();
        var seen = new HashSet<(string, DayType)>();
        foreach (var raw in entries)
        {
            var entry = McpToolArgs.Of(raw);
            var slot = entry.String("slot", ScheduleSlot.MaxSlotLength);
            if (slot is null || !TodayPatterns.Key().IsMatch(slot))
                throw new McpToolException(McpToolArgs.Code("slot"), "slot inválido: use a chave do horário (ex.: meal_meal_1, cardio, workout).");

            DayType[] dayTypes = (entry.String("day_type", 16) ?? "both") switch
            {
                "training" => [DayType.Training],
                "off" => [DayType.Off],
                "both" => [DayType.Training, DayType.Off],
                _ => throw new McpToolException(McpToolArgs.Code("day_type"), "day_type precisa ser training, off ou both."),
            };

            var timeText = entry.String("time", 5);
            if (timeText is null || !TimeOnly.TryParseExact(timeText, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                throw new McpToolException(McpToolArgs.Code("time"), "Horário inválido: use HH:mm.");
            var reminder = entry.Bool("reminder_enabled");

            foreach (var dayType in dayTypes)
            {
                if (!seen.Add((slot, dayType)))
                    throw new McpToolException("duplicate_slot", $"O horário '{slot}' ({EnumText.ToText(dayType)}) aparece duas vezes.");

                var row = existing.FirstOrDefault(s => s.Slot == slot && s.DayType == dayType);
                var dayTypeText = EnumText.ToText(dayType);
                var hhmm = time.ToString(TimeFormat, CultureInfo.InvariantCulture);
                var enabled = reminder ?? row?.ReminderEnabled ?? true;
                var payload = new ScheduleSlotPayload { Slot = slot, DayType = dayTypeText, Time = hhmm, ReminderEnabled = enabled };
                // The live row of a (slot, day type) keeps its id: another id would be a sync conflict.
                changes.Add(McpWriteTools.Change(
                    ScheduleSlotSyncHandler.EntityName, row?.Id ?? Guid.CreateVersion7(), SyncOp.Upsert, SyncPayload.Write(payload), context.Now));
                written.Add(new SlotView(slot, dayTypeText, hhmm, enabled));
            }
        }

        await McpWriteTools.ApplyAtomicAsync(context, changes, ct);
        return (string.Create(PtBr, $"{written.Count} horário(s) gravados."), new { slots = written });
    }

    /// <summary>The slots the active protocol and the day use, with what each one times.</summary>
    private static async Task<List<SlotHint>> PlanSlotsAsync(McpToolContext context, CancellationToken ct)
    {
        var hints = new List<SlotHint>();
        var active = await context.Db.PlanVersions.AsNoTracking()
            .SingleOrDefaultAsync(
                p => p.UserId == context.UserId && p.Kind == PlanKind.Protocol && p.Status == PlanStatus.Active && p.DeletedAt == null,
                ct);
        if (active is not null && PlanDocuments.TryRead<ProtocolDocument>(active.Document.RootElement, out var protocol, out _))
        {
            foreach (var meal in protocol!.Meals ?? [])
            {
                if (meal is not null && !string.IsNullOrWhiteSpace(meal.Key))
                    hints.Add(new SlotHint($"meal_{meal.Key}", string.IsNullOrWhiteSpace(meal.Label) ? meal.Key : meal.Label));
            }

            var timed = (protocol.Items ?? [])
                .Where(i => i is not null && DayPlanner.TimingSlots.Contains(i.Timing, StringComparer.Ordinal))
                .GroupBy(i => i.Timing, StringComparer.Ordinal);
            foreach (var group in timed)
                hints.Add(new SlotHint(group.Key, string.Join(", ", group.Select(i => i.Name))));

            if (protocol.Cardio is { } cardio && (cardio.Daily == true || cardio.SessionsPerWeek > 0))
                hints.Add(new SlotHint(DayPlanner.CardioKey, "Cardio"));
        }

        hints.Add(new SlotHint(DayPlanner.WorkoutKey, "Treino"));
        hints.Add(new SlotHint(DayPlanner.CheckinMorningSlot, "Check-in da manhã"));
        hints.Add(new SlotHint(DayPlanner.CheckinEveningSlot, "Check-in da noite"));
        return hints;
    }

    private static PlanKind ReadKind(McpToolArgs args) => args.String("kind", 16) switch
    {
        "protocol" => PlanKind.Protocol,
        "workout" => PlanKind.Workout,
        _ => throw new McpToolException(McpToolArgs.Code("kind"), "kind precisa ser protocol ou workout."),
    };

    private static Guid? ReadId(McpToolArgs args, string name)
    {
        var text = args.String(name, 64);
        if (text is null)
            return null;
        return Guid.TryParse(text, out var id) ? id : throw new McpToolException(McpToolArgs.Code(name), $"'{name}' não é um id válido.");
    }

    private static DateOnly? ReadDate(McpToolArgs args, string name)
    {
        var text = args.String(name, 10);
        if (text is null)
            return null;
        return DateOnly.TryParseExact(text, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new McpToolException(McpToolArgs.Code(name), $"'{name}' inválida: use yyyy-MM-dd.");
    }

    /// <summary>The <c>new_exercises</c> argument (name and muscle group of exercises the catalog does not have); null when absent.</summary>
    private static List<NewExerciseSuggestion>? ReadSuggestions(McpToolArgs args)
    {
        if (!args.Has("new_exercises"))
            return null;
        var entries = args.Objects("new_exercises");
        if (entries.Count > MaxNewExercises)
            throw new McpToolException(McpToolArgs.Code("new_exercises"), $"No máximo {MaxNewExercises} exercícios novos.");

        var suggestions = new List<NewExerciseSuggestion>(entries.Count);
        foreach (var raw in entries)
        {
            var entry = McpToolArgs.Of(raw);
            var name = entry.String("name", Exercise.MaxNameLength)
                ?? throw new McpToolException(McpToolArgs.Code("new_exercises"), "Cada exercício novo precisa de name.");
            var groupText = entry.String("group", 32) ?? EnumText.ToText(MuscleGroup.Other);
            if (!EnumText.Values<MuscleGroup>().Contains(groupText, StringComparer.Ordinal))
            {
                throw new McpToolException(
                    McpToolArgs.Code("new_exercises"),
                    $"Grupo muscular '{groupText}' inválido. Use: {string.Join(", ", EnumText.Values<MuscleGroup>())}.");
            }

            suggestions.Add(new NewExerciseSuggestion(name, EnumText.Parse<MuscleGroup>(groupText)));
        }

        return suggestions;
    }

    private static string Describe(PlanVersion plan)
    {
        var status = StatusText(plan.Status) switch { "active" => "ativo", "draft" => "rascunho", _ => "arquivado" };
        if (plan.Kind == PlanKind.Protocol)
        {
            if (!PlanDocuments.TryRead<ProtocolDocument>(plan.Document.RootElement, out var protocol, out _))
                return string.Create(PtBr, $"Protocolo ({status}) com documento ilegível.");
            var cardio = protocol!.Cardio is { DurationMin: { } minutes } ? string.Create(PtBr, $", cardio de {minutes} min") : "";
            return string.Create(
                PtBr,
                $"Protocolo ({status}) '{protocol.PhaseName ?? "sem nome"}': {(protocol.Meals ?? []).Count} refeição(ões), {(protocol.Items ?? []).Count} item(ns){cardio}.");
        }

        if (!PlanDocuments.TryRead<WorkoutDocument>(plan.Document.RootElement, out var workout, out _))
            return string.Create(PtBr, $"Treino ({status}) com documento ilegível.");
        var days = (workout!.Days ?? []).Where(d => d is not null).Select(d => $"{d.Key} ({d.Name})").ToList();
        return string.Create(PtBr, $"Treino ({status}), rotação {workout.Rotation?.Type ?? "sem rotação"}: {string.Join("; ", days)}.");
    }

    private static string DescribeErrors(IEnumerable<KeyValuePair<string, string[]>> errors)
    {
        var list = errors.ToList();
        var shown = string.Join("; ", list.Take(MaxErrorsShown).Select(e => $"{e.Key}: {string.Join(" ", e.Value)}"));
        return list.Count > MaxErrorsShown ? string.Create(PtBr, $"{shown} (+{list.Count - MaxErrorsShown} outros)") : shown;
    }

    private static McpToolException NotFound(PlanKind kind) =>
        new("not_found", $"Versão de {Noun(kind)} não encontrada.");

    private static string Noun(PlanKind kind) => kind == PlanKind.Protocol ? "protocolo" : "treino";

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string KindText(PlanKind kind) => EnumText.ToText(kind);

    private static string StatusText(PlanStatus status) => EnumText.ToText(status);

    private static SlotView ToView(ScheduleSlot slot) =>
        new(slot.Slot, EnumText.ToText(slot.DayType), slot.Time.ToString(TimeFormat, CultureInfo.InvariantCulture), slot.ReminderEnabled);

    public sealed record PlanView(Guid Id, string Status, DateTimeOffset CreatedAt, DateTimeOffset? ActivatedAt, JsonElement Document);

    public sealed record DraftView(Guid Id, DateTimeOffset CreatedAt);

    public sealed record DiffView(IReadOnlyList<string> Added, IReadOnlyList<string> Removed, int ChangedCount, IReadOnlyList<PlanChange> Changed);

    public sealed record SlotView(string Slot, string DayType, string Time, bool ReminderEnabled);

    public sealed record SlotHint(string Slot, string Label);
}
