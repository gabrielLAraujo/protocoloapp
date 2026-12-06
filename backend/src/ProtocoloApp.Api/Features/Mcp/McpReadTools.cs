using System.Globalization;
using Microsoft.EntityFrameworkCore;
using ProtocoloApp.Api.Features.DailyCheckins;
using ProtocoloApp.Api.Features.DietDeviations;
using ProtocoloApp.Api.Features.Plans;
using ProtocoloApp.Api.Features.Today;
using ProtocoloApp.Api.Features.Updates;
using ProtocoloApp.Api.Features.Updates.Metrics;
using ProtocoloApp.Api.Features.Workouts;

namespace ProtocoloApp.Api.Features.Mcp;

/// <summary><c>get_day</c> and <c>get_cycle_summary</c>: read-only, with the same rules as the app's Hoje and Resumo.</summary>
public static class McpReadTools
{
    private const string TimeFormat = "HH':'mm";

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    public static async Task<(string Summary, object Data)> GetDayAsync(McpToolContext context, McpToolArgs args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(args);

        var date = McpTools.ResolveDate(context, args);
        var day = await DayView.LoadAsync(context, date, ct);

        var targets = day.Plan.Targets.Select(t =>
        {
            var (status, log) = day.StatusOf(t);
            return new DayTargetView(
                EnumText.ToText(t.Type),
                t.Key,
                t.Label,
                t.Type == AdherenceTargetType.ProtocolItem ? day.CategoryOf(t.Key) : null,
                t.Time?.ToString(TimeFormat, CultureInfo.InvariantCulture),
                status is { } s ? EnumText.ToText(s) : "pending",
                log?.Reason,
                log?.Note);
        }).ToList();

        var checkin = day.Checkin;
        var view = new DayView.Result(
            date,
            EnumText.ToText(day.Plan.DayType),
            day.Plan.WorkoutDayKey,
            targets,
            new CheckinView(
                checkin is { SleepQuality: { } sleep, EnergyWake: { } wake, Bowel: { } bowel }
                    ? new MorningView(sleep, wake, BowelText.ToText(bowel), checkin.WeightKg)
                    : checkin?.WeightKg is { } weight ? new MorningView(null, null, null, weight) : null,
                checkin is null || (checkin.EnergyDay is null && checkin.Anxiety is null && checkin.WaterL is null && checkin.Note is null
                    && checkin.Stress is null && checkin.Mood is null)
                    ? null
                    : new EveningView(checkin.EnergyDay, checkin.Anxiety, checkin.WaterL, checkin.Stress, checkin.Mood, checkin.Note),
                checkin?.CardioDone is { } cardioDone ? new CardioView(cardioDone, checkin.CardioMinutes) : null),
            day.Deviations.Select(d => new DeviationView(
                d.Id, d.MealKey, d.Time?.ToString(TimeFormat, CultureInfo.InvariantCulture), d.Description, d.Quantity)).ToList(),
            Pct(day.Diet.Ratio),
            Pct(day.Score.Ratio));

        var done = targets.Count(t => t.Status == "done");
        var summary = string.Create(PtBr, $"{McpTools.DayLabel(date)}: {done} de {targets.Count} alvos feitos");
        if (view.DietAdherencePct is { } diet)
            summary += string.Create(PtBr, $"; dieta {diet:0.#}%");
        if (view.DayProgressPct is { } progress)
            summary += string.Create(PtBr, $"; progresso do dia {progress:0.#}%");
        return (summary + ".", view);
    }

    public static async Task<(string Summary, object Data)> GetCycleSummaryAsync(McpToolContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var db = context.Db;
        // A protocol activated before the cycles existed gets its cycle now (idempotent; the reminders do the same).
        await UpdateCycles.EnsureForActiveProtocolAsync(db, context.UserId, context.Clock, ct);
        db.ChangeTracker.Clear();
        var cycle = await db.UpdateCycles.AsNoTracking()
            .Where(c => c.UserId == context.UserId && c.DeletedAt == null)
            .OrderBy(c => c.Status == UpdateCycleStatus.Sent)
            .ThenByDescending(c => c.PeriodStart)
            .FirstOrDefaultAsync(ct);
        if (cycle is null)
            return ("Nenhum protocolo ativo com data de atualização.", new { status = "no_protocol" });

        var metrics = await UpdateMetricsLoader.LoadAsync(db, context.UserId, cycle.Id, context.Clock, context.Zone, ct);
        if (metrics is null)
            return ("Nenhum protocolo ativo com data de atualização.", new { status = "no_protocol" });

        var document = await db.PlanVersions.AsNoTracking()
            .Where(p => p.Id == cycle.ProtocolVersionId && p.UserId == context.UserId)
            .Select(p => p.Document)
            .FirstOrDefaultAsync(ct);
        var phase = document is not null && PlanDocuments.TryRead<ProtocolDocument>(document.RootElement, out var protocol, out _)
            ? protocol?.PhaseName
            : null;

        var today = context.Today;
        var errorPct = metrics.DietErrorPct.Cycle.ErrorPct;
        var result = new CycleView(
            cycle.Status == UpdateCycleStatus.Sent ? "sent" : "open",
            phase,
            cycle.PeriodStart,
            cycle.PeriodEnd,
            cycle.PeriodEnd.DayNumber - today.DayNumber,
            errorPct is { } e ? 100 - e : null,
            errorPct,
            metrics.MissedWorkouts.Done,
            metrics.MissedWorkouts.Planned,
            metrics.MissedCardio.Done,
            metrics.MissedCardio.Planned,
            metrics.ItemsUsed.Select(i => new ItemUseView(i.Name, i.Category, i.Done, i.Partial, i.Planned)).ToList(),
            metrics.ItemsMissed.Select(i => new ItemMissView(i.Name, i.Category, i.Missed)).ToList(),
            metrics.DietDeviations.Count,
            metrics.Weight.Start?.Kg,
            metrics.Weight.End?.Kg,
            metrics.Weight.DeltaKg);

        var summary = string.Create(
            PtBr,
            $"Ciclo de {cycle.PeriodStart:dd/MM} a {cycle.PeriodEnd:dd/MM}; faltam {result.DaysToUpdate} dias; treinos {result.WorkoutsDone}/{result.WorkoutsPlanned}");
        if (result.DietAdherencePct is { } adherence)
            summary += string.Create(PtBr, $"; dieta {adherence}%");
        return (summary + ".", result);
    }

    private static double? Pct(double? ratio) => ratio is { } r ? Math.Round(r * 100, 1) : null;

    public sealed record DayTargetView(string Type, string Key, string Label, string? Category, string? Time, string Status, string? Reason, string? Note);

    public sealed record MorningView(int? SleepQuality, int? EnergyWake, string? Bowel, decimal? WeightKg);

    public sealed record EveningView(int? EnergyDay, int? Anxiety, decimal? WaterL, int? Stress, int? Mood, string? Note);

    public sealed record CardioView(bool Done, int? Minutes);

    public sealed record CheckinView(MorningView? Morning, EveningView? Evening, CardioView? Cardio);

    public sealed record DeviationView(Guid Id, string? MealKey, string? Time, string Description, string? Quantity);

    public sealed record ItemUseView(string Name, string? Category, int Done, int Partial, int Planned);

    public sealed record ItemMissView(string Name, string? Category, int Missed);

    public sealed record CycleView(
        string Status,
        string? PhaseName,
        DateOnly CycleStart,
        DateOnly UpdateDate,
        int DaysToUpdate,
        int? DietAdherencePct,
        int? DietErrorPct,
        int WorkoutsDone,
        int WorkoutsPlanned,
        int CardioDone,
        int CardioPlanned,
        IReadOnlyList<ItemUseView> ProtocolItemsUsed,
        IReadOnlyList<ItemMissView> ProtocolItemsMissed,
        int DietDeviations,
        decimal? WeightFirstKg,
        decimal? WeightLastKg,
        decimal? WeightDeltaKg);
}

/// <summary>
/// One day as the app shows it: the plan, the marks, the check-in, the deviations, and the status of each target
/// (the twin of the front's <c>resolveTargetStatus</c>: a workout session with a working set or a saved check-in part
/// makes the target done; cardio done on the check-in makes an unmarked cardio done).
/// </summary>
public sealed class DayView
{
    private readonly Dictionary<(AdherenceTargetType, string), AdherenceLog> _logs;
    private readonly Dictionary<string, string> _categories;
    private readonly bool _workedOut;

    private DayView(
        DateOnly date,
        DayPlan plan,
        IReadOnlyList<AdherenceLog> logs,
        DailyCheckin? checkin,
        IReadOnlyList<DietDeviation> deviations,
        ProtocolDocument? protocol,
        bool workedOut,
        TimeOnly? clock)
    {
        Date = date;
        Plan = plan;
        Checkin = checkin;
        Deviations = deviations;
        Protocol = protocol;
        _workedOut = workedOut;
        _logs = logs.GroupBy(l => (l.TargetType, l.TargetKey)).ToDictionary(g => g.Key, g => g.First());
        _categories = (protocol?.Items ?? []).GroupBy(i => i.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Category, StringComparer.Ordinal);

        var statuses = new Dictionary<string, AdherenceStatus>(StringComparer.Ordinal);
        foreach (var target in plan.Targets)
        {
            if (StatusOf(target).Status is { } status)
                statuses[DayScore.TargetId(target.Type, target.Key)] = status;
        }

        var cardioOptional = protocol?.Cardio is { } cardio && cardio.Daily != true;
        Score = DayScore.Score(plan, statuses, clock, cardioOptional, deviations.Count);
        Diet = DayScore.Diet(plan, statuses, clock, deviations.Count);
    }

    public DateOnly Date { get; }

    public DayPlan Plan { get; }

    public DailyCheckin? Checkin { get; }

    public IReadOnlyList<DietDeviation> Deviations { get; }

    public ProtocolDocument? Protocol { get; }

    public DayScoreResult Score { get; }

    public DayScoreResult Diet { get; }

    public bool MorningSaved => Checkin is { SleepQuality: not null, EnergyWake: not null, Bowel: not null };

    public bool EveningSaved => Checkin is { EnergyDay: not null, Anxiety: not null, WaterL: not null };

    public static async Task<DayView> LoadAsync(McpToolContext context, DateOnly date, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        var db = context.Db;
        var userId = context.UserId;
        var plan = await DayPlanLoader.LoadAsync(db, userId, date, context.Zone, ct);
        var protocol = await DayPlanLoader.LoadActiveProtocolAsync(db, userId, ct);
        var logs = await db.AdherenceLogs.AsNoTracking()
            .Where(l => l.UserId == userId && l.Date == date && l.DeletedAt == null)
            .ToListAsync(ct);
        var checkin = await db.DailyCheckins.AsNoTracking()
            .Where(c => c.UserId == userId && c.Date == date && c.DeletedAt == null)
            .FirstOrDefaultAsync(ct);
        var deviations = await db.DietDeviations.AsNoTracking()
            .Where(d => d.UserId == userId && d.Date == date && d.DeletedAt == null)
            .OrderBy(d => d.CreatedAt)
            .ToListAsync(ct);
        var sessionIds = await db.WorkoutSessions.AsNoTracking()
            .Where(s => s.UserId == userId && s.Date == date && s.DeletedAt == null)
            .Select(s => s.Id)
            .ToListAsync(ct);
        // A live session, finished or not, with a live working (non-warm-up) set: the app's rule.
        var workedOut = sessionIds.Count > 0 && await db.SetLogs.AsNoTracking()
            .AnyAsync(s => s.UserId == userId && s.DeletedAt == null && sessionIds.Contains(s.SessionId) && s.Kind != SetKind.Warmup, ct);

        TimeOnly? clock = date == context.Today ? context.LocalTime : null;
        return new DayView(date, plan, logs, checkin, deviations, protocol, workedOut, clock);
    }

    /// <summary>The status of a target and its mark (the legacy <c>checkin</c> mark stands for the evening part).</summary>
    public (AdherenceStatus? Status, AdherenceLog? Log) StatusOf(DayTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var log = _logs.GetValueOrDefault((target.Type, target.Key));
        if (log is null && target.Type == AdherenceTargetType.Checkin && target.Key == DayPlanner.CheckinEveningKey)
            log = _logs.GetValueOrDefault((AdherenceTargetType.Checkin, DayPlanner.LegacyCheckinKey));

        AdherenceStatus? status = log?.Status;
        if (target.Type == AdherenceTargetType.Workout && _workedOut)
            status = AdherenceStatus.Done;
        if (target.Type == AdherenceTargetType.Checkin
            && ((target.Key == DayPlanner.CheckinMorningKey && MorningSaved) || (target.Key == DayPlanner.CheckinEveningKey && EveningSaved)))
            status = AdherenceStatus.Done;
        if (target.Type == AdherenceTargetType.Cardio && status is null && Checkin?.CardioDone == true)
            status = AdherenceStatus.Done;
        return (status, log);
    }

    public string? CategoryOf(string key) => _categories.GetValueOrDefault(key);

    public sealed record Result(
        DateOnly Date,
        string DayType,
        string? WorkoutDayKey,
        IReadOnlyList<McpReadTools.DayTargetView> Targets,
        McpReadTools.CheckinView Checkin,
        IReadOnlyList<McpReadTools.DeviationView> Deviations,
        double? DietAdherencePct,
        double? DayProgressPct);
}
