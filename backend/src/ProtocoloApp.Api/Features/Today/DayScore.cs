using ProtocoloApp.Api.Features.Plans;

namespace ProtocoloApp.Api.Features.Today;

/// <summary>Done, partial and planned targets; <c>Ratio</c> = (done + 0.5 × partial) / planned, null when planned = 0.</summary>
public sealed record DayScoreResult(int Done, int Partial, int Planned)
{
    public double? Ratio => Planned == 0 ? null : (Done + 0.5 * Partial) / Planned;
}

/// <summary>
/// The day's score and diet rate, the server twin of the front's <c>dayScore</c> and <c>buildDayInfo</c>
/// (<c>frontend/src/domain/progress.ts</c>): both run the shared <c>fixtures/day-score-cases.json</c>.
/// </summary>
public static class DayScore
{
    /// <summary>The map key of a target: <c>type:key</c>, with the type in snake_case (the front's <c>targetId</c>).</summary>
    public static string TargetId(AdherenceTargetType type, string key) => $"{EnumText.ToText(type)}:{key}";

    /// <summary>
    /// The score over every target of the day. <paramref name="clock"/> null is a closed day (everything counts); otherwise
    /// it is today at that time and only what is marked or already due counts. An unmarked cardio is left out when the
    /// protocol makes cardio optional (sessions per week, not daily). Each deviation is one more planned target not done.
    /// A day without any plan (no protocol, no workout plan) scores nothing.
    /// </summary>
    public static DayScoreResult Score(
        DayPlan plan, IReadOnlyDictionary<string, AdherenceStatus> statuses, TimeOnly? clock, bool cardioOptional, int deviations)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(statuses);

        if (!HasPlan(plan))
            return new DayScoreResult(0, 0, 0);

        int done = 0, partial = 0, planned = 0;
        foreach (var target in plan.Targets)
        {
            AdherenceStatus? status = statuses.TryGetValue(TargetId(target.Type, target.Key), out var s) ? s : null;
            if (target.Type == AdherenceTargetType.Cardio && cardioOptional && status is null)
                continue;
            if (!CountsAsPlanned(target, status, clock))
                continue;
            planned++;
            if (status == AdherenceStatus.Done)
                done++;
            else if (status == AdherenceStatus.Partial)
                partial++;
        }

        return new DayScoreResult(done, partial, planned + Math.Max(0, deviations));
    }

    /// <summary>The diet rate: the meals (same counting as <see cref="Score"/>) plus the deviations, which count only when the day has a plan.</summary>
    public static DayScoreResult Diet(DayPlan plan, IReadOnlyDictionary<string, AdherenceStatus> statuses, TimeOnly? clock, int deviations)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(statuses);

        int done = 0, partial = 0, planned = 0;
        foreach (var target in plan.Targets.Where(t => t.Type == AdherenceTargetType.Meal))
        {
            AdherenceStatus? status = statuses.TryGetValue(TargetId(target.Type, target.Key), out var s) ? s : null;
            if (!CountsAsPlanned(target, status, clock))
                continue;
            planned++;
            if (status == AdherenceStatus.Done)
                done++;
            else if (status == AdherenceStatus.Partial)
                partial++;
        }

        return new DayScoreResult(done, partial, planned + (HasPlan(plan) ? Math.Max(0, deviations) : 0));
    }

    /// <summary>A day with neither a protocol nor a workout plan has nothing planned: its check-in targets alone do not count.</summary>
    private static bool HasPlan(DayPlan plan) =>
        plan.DayType != DayKind.None || plan.Targets.Any(t => t.Type != AdherenceTargetType.Checkin);

    private static bool CountsAsPlanned(DayTarget target, AdherenceStatus? status, TimeOnly? clock) =>
        clock is not { } now || status is not null || (target.Time is { } time && time <= now);
}
