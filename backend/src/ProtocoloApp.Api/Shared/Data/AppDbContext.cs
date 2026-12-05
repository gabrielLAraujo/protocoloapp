using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using ProtocoloApp.Api.Features.DailyCheckins;
using ProtocoloApp.Api.Features.DietDeviations;
using ProtocoloApp.Api.Features.ExerciseCatalog;
using ProtocoloApp.Api.Features.Files;
using ProtocoloApp.Api.Features.Integrations.Hevy;
using ProtocoloApp.Api.Features.OAuth;
using ProtocoloApp.Api.Features.Plans;
using ProtocoloApp.Api.Features.Push;
using ProtocoloApp.Api.Features.Today;
using ProtocoloApp.Api.Features.Updates;
using ProtocoloApp.Api.Features.Workouts;

namespace ProtocoloApp.Api.Shared.Data;

/// <summary>Application database: Identity, the refresh tokens and the synchronized entities. Features add their sets as they land.</summary>
public class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<DailyCheckin> DailyCheckins => Set<DailyCheckin>();

    public DbSet<FileRecord> Files => Set<FileRecord>();

    public DbSet<PlanVersion> PlanVersions => Set<PlanVersion>();

    public DbSet<Exercise> Exercises => Set<Exercise>();

    public DbSet<WorkoutSession> WorkoutSessions => Set<WorkoutSession>();

    public DbSet<SetLog> SetLogs => Set<SetLog>();

    public DbSet<ExerciseChange> ExerciseChanges => Set<ExerciseChange>();

    public DbSet<RotationOverride> RotationOverrides => Set<RotationOverride>();

    public DbSet<ScheduleSlot> ScheduleSlots => Set<ScheduleSlot>();

    public DbSet<AdherenceLog> AdherenceLogs => Set<AdherenceLog>();

    public DbSet<DietDeviation> DietDeviations => Set<DietDeviation>();

    public DbSet<AppSecret> AppSecrets => Set<AppSecret>();

    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();

    public DbSet<ReminderSend> ReminderSends => Set<ReminderSend>();

    public DbSet<CatalogExercise> CatalogExercises => Set<CatalogExercise>();

    public DbSet<QuestionnaireTemplate> QuestionnaireTemplates => Set<QuestionnaireTemplate>();

    public DbSet<UpdateCycle> UpdateCycles => Set<UpdateCycle>();

    public DbSet<HevyConnection> HevyConnections => Set<HevyConnection>();

    public DbSet<HevyExerciseLink> HevyExerciseLinks => Set<HevyExerciseLink>();

    public DbSet<OAuthClient> OAuthClients => Set<OAuthClient>();

    public DbSet<OAuthAuthorizationCode> OAuthAuthorizationCodes => Set<OAuthAuthorizationCode>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        base.OnModelCreating(builder);
        builder.HasSequence<long>(SyncVersion.SequenceName);
        builder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
