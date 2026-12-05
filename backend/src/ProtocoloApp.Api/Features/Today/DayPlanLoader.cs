using Microsoft.EntityFrameworkCore;
using ProtocoloApp.Api.Features.Plans;
using ProtocoloApp.Api.Shared.Data;

namespace ProtocoloApp.Api.Features.Today;

/// <summary>
/// Loads what <see cref="DayPlanner"/> needs for one user and date (active protocol, workout versions, rotation overrides,
/// slot times) and which targets of that date are already logged. Read-only (<c>AsNoTracking</c>); nothing is logged.
/// Shared by the reminders and the MCP connector, so both see the same day as the app.
/// </summary>
public static class DayPlanLoader
{
    /// <summary>The plan of <paramref name="date"/>, with the rules of the app (dates of activation in <paramref name="zone"/>).</summary>
    public static async Task<DayPlan> LoadAsync(AppDbContext db, Guid userId, DateOnly date, TimeZoneInfo zone, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(zone);

        var (protocol, protocolActivatedOn, workouts, overrides, slots) = await LoadInputsAsync(db, userId, zone, ct);
        return DayPlanner.Build(date, protocol, workouts, overrides, slots, protocolActivatedOn);
    }

    /// <summary>The active protocol document (null when there is none or it is unreadable).</summary>
    public static async Task<ProtocolDocument?> LoadActiveProtocolAsync(AppDbContext db, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        var active = await db.PlanVersions.AsNoTracking()
            .Where(p => p.UserId == userId && p.DeletedAt == null && p.ActivatedAt != null
                && p.Kind == PlanKind.Protocol && p.Status == PlanStatus.Active)
            .OrderByDescending(p => p.ActivatedAt)
            .Select(p => p.Document)
            .FirstOrDefaultAsync(ct);
        return active is not null && PlanDocuments.TryRead<ProtocolDocument>(active.RootElement, out var document, out _) ? document : null;
    }

    /// <summary>
    /// The targets of <paramref name="date"/> that count as logged: every live adherence log, plus the check-in parts already
    /// saved in the day's check-in (see <see cref="AddCheckinPartsDoneAsync"/>).
    /// </summary>
    public static async Task<HashSet<(AdherenceTargetType Type, string Key)>> LoadLoggedTargetsAsync(
        AppDbContext db, Guid userId, DateOnly date, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        var logged = (await db.AdherenceLogs.AsNoTracking()
                .Where(a => a.UserId == userId && a.Date == date && a.DeletedAt == null)
                .Select(a => new { a.TargetType, a.TargetKey })
                .ToListAsync(ct))
            .Select(a => (a.TargetType, a.TargetKey))
            .ToHashSet();
        await AddCheckinPartsDoneAsync(db, userId, date, logged, ct);
        return logged;
    }

    /// <summary>
    /// A check-in target is done when it is logged, or when its part is already saved in the day's check-in (the app saves
    /// the part, its adherence log may not have reached the server yet). The legacy <c>checkin</c> log counts as the evening
    /// part; a full check-in row (saved before the split) counts as both parts.
    /// </summary>
    public static async Task AddCheckinPartsDoneAsync(
        AppDbContext db, Guid userId, DateOnly date, HashSet<(AdherenceTargetType Type, string Key)> logged, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logged);

        if (logged.Contains((AdherenceTargetType.Checkin, DayPlanner.LegacyCheckinKey)))
            logged.Add((AdherenceTargetType.Checkin, DayPlanner.CheckinEveningKey));

        var checkin = await db.DailyCheckins.AsNoTracking()
            .Where(c => c.UserId == userId && c.Date == date && c.DeletedAt == null)
            .Select(c => new
            {
                Morning = c.SleepQuality != null && c.EnergyWake != null && c.Bowel != null,
                Evening = c.EnergyDay != null && c.Anxiety != null && c.WaterL != null,
            })
            .FirstOrDefaultAsync(ct);
        if (checkin is null)
            return;
        if (checkin.Morning)
            logged.Add((AdherenceTargetType.Checkin, DayPlanner.CheckinMorningKey));
        if (checkin.Evening)
            logged.Add((AdherenceTargetType.Checkin, DayPlanner.CheckinEveningKey));
    }

    private static async Task<(
        ProtocolDocument? Protocol,
        DateOnly? ProtocolActivatedOn,
        List<WorkoutPlanAt> Workouts,
        List<RotationOverrideRow> Overrides,
        List<ScheduleSlotRow> Slots)> LoadInputsAsync(AppDbContext db, Guid userId, TimeZoneInfo zone, CancellationToken ct)
    {
        var versions = await db.PlanVersions.AsNoTracking()
            .Where(p => p.UserId == userId && p.DeletedAt == null && p.ActivatedAt != null)
            .Select(p => new { p.Kind, p.Status, p.ActivatedAt, p.Document })
            .ToListAsync(ct);

        ProtocolDocument? protocol = null;
        DateOnly? protocolActivatedOn = null;
        var active = versions.Where(v => v.Kind == PlanKind.Protocol && v.Status == PlanStatus.Active).OrderByDescending(v => v.ActivatedAt).FirstOrDefault();
        if (active is not null && PlanDocuments.TryRead<ProtocolDocument>(active.Document.RootElement, out var document, out _))
        {
            protocol = document;
            protocolActivatedOn = LocalDate(active.ActivatedAt!.Value, zone);
        }

        var workouts = new List<WorkoutPlanAt>();
        foreach (var v in versions.Where(v => v.Kind == PlanKind.Workout))
        {
            // Same as the client: an unreadable version is skipped, so the previous one keeps applying.
            if (!PlanDocuments.TryRead<WorkoutDocument>(v.Document.RootElement, out var workout, out _) || workout is null)
                continue;
            workouts.Add(new WorkoutPlanAt(v.ActivatedAt!.Value, LocalDate(v.ActivatedAt.Value, zone), workout.Rotation));
        }

        var overrides = (await db.RotationOverrides.AsNoTracking()
                .Where(o => o.UserId == userId && o.DeletedAt == null)
                .Select(o => new { o.Date, o.WorkoutDayKey })
                .ToListAsync(ct))
            .Select(o => new RotationOverrideRow(o.Date, o.WorkoutDayKey))
            .ToList();

        // None (no workout plan) uses the rest-day times, as DayPlanner does.
        var slots = (await db.ScheduleSlots.AsNoTracking()
                .Where(s => s.UserId == userId && s.DeletedAt == null)
                .Select(s => new { s.Slot, s.DayType, s.Time, s.ReminderEnabled })
                .ToListAsync(ct))
            .Select(s => new ScheduleSlotRow(s.Slot, s.DayType, s.Time, s.ReminderEnabled))
            .ToList();

        return (protocol, protocolActivatedOn, workouts, overrides, slots);
    }

    /// <summary>The local date of <paramref name="instant"/> in <paramref name="zone"/>.</summary>
    public static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
}
