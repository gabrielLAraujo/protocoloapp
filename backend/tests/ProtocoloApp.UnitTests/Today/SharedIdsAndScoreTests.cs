using System.Globalization;
using System.Text.Json;
using ProtocoloApp.Api.Features.Plans;
using ProtocoloApp.Api.Features.Today;

namespace ProtocoloApp.UnitTests.Today;

/// <summary>Runs the shared <c>fixtures/id-cases.json</c> and <c>fixtures/day-score-cases.json</c> (the front runs the same files).</summary>
public sealed class SharedIdsAndScoreTests
{
    private const string TimeFormat = "HH':'mm";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private static readonly Lazy<IdCases> Ids = new(() => Read<IdCases>("id-cases.json"));

    private static readonly Lazy<ScoreFile> Scores = new(() => Read<ScoreFile>("day-score-cases.json"));

    public static TheoryData<string> ScoreCaseNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var c in Scores.Value.Cases)
                data.Add(c.Name);
            return data;
        }
    }

    [Fact]
    public void Checkin_ids_match_the_front()
    {
        Assert.NotEmpty(Ids.Value.Checkins);
        foreach (var c in Ids.Value.Checkins)
            Assert.Equal(c.Id, CheckinIds.For(c.UserId, DateOnly.Parse(c.Date, CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void Adherence_ids_match_the_front()
    {
        Assert.NotEmpty(Ids.Value.Adherence);
        foreach (var c in Ids.Value.Adherence)
            Assert.Equal(c.Id, AdherenceIds.For(c.UserId, DateOnly.Parse(c.Date, CultureInfo.InvariantCulture), c.TargetType, c.TargetKey));
    }

    [Fact]
    public void Score_fixture_has_uniquely_named_cases()
    {
        var names = Scores.Value.Cases.Select(c => c.Name).ToList();

        Assert.True(names.Count >= 8, $"Only {names.Count} cases.");
        Assert.Equal(names.Count, names.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [MemberData(nameof(ScoreCaseNames))]
    public void Scores_the_day_like_the_front(string name)
    {
        var c = Scores.Value.Cases.Single(x => x.Name == name);
        var plan = new DayPlan(
            EnumText.Parse<DayKind>(c.DayType),
            null,
            c.Targets.Select(t => new DayTarget(
                EnumText.Parse<AdherenceTargetType>(t.Type),
                t.Key,
                t.Key,
                null,
                t.Time is null ? null : TimeOnly.ParseExact(t.Time, TimeFormat, CultureInfo.InvariantCulture),
                false)).ToList());
        var statuses = c.Statuses.ToDictionary(kv => kv.Key, kv => EnumText.Parse<AdherenceStatus>(kv.Value), StringComparer.Ordinal);
        TimeOnly? clock = c.Clock is null ? null : TimeOnly.ParseExact(c.Clock, TimeFormat, CultureInfo.InvariantCulture);

        var score = DayScore.Score(plan, statuses, clock, c.CardioOptional, c.Deviations);
        var diet = DayScore.Diet(plan, statuses, clock, c.Deviations);

        Assert.Equal(c.Expected.Score.Done, score.Done);
        Assert.Equal(c.Expected.Score.Partial, score.Partial);
        Assert.Equal(c.Expected.Score.Planned, score.Planned);
        if (c.Expected.Score.Ratio is { } ratio)
            Assert.Equal(ratio, score.Ratio!.Value, 10);
        else
            Assert.Null(score.Ratio);
        Assert.Equal(c.Expected.Diet.Done, diet.Done);
        Assert.Equal(c.Expected.Diet.Partial, diet.Partial);
        Assert.Equal(c.Expected.Diet.Planned, diet.Planned);
    }

    private static T Read<T>(string file) =>
        JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)), Json)!;

    private sealed record IdCases(IReadOnlyList<CheckinCase> Checkins, IReadOnlyList<AdherenceCase> Adherence);

    private sealed record CheckinCase(Guid UserId, string Date, Guid Id);

    private sealed record AdherenceCase(Guid UserId, string Date, string TargetType, string TargetKey, Guid Id);

    private sealed record ScoreFile(IReadOnlyList<ScoreCase> Cases);

    private sealed record ScoreCase(
        string Name,
        string DayType,
        IReadOnlyList<ScoreTarget> Targets,
        IReadOnlyDictionary<string, string> Statuses,
        string? Clock,
        bool CardioOptional,
        int Deviations,
        ScoreExpected Expected);

    private sealed record ScoreTarget(string Type, string Key, string? Time);

    private sealed record ScoreExpected(ScoreValue Score, DietValue Diet);

    private sealed record ScoreValue(int Done, int Partial, int Planned, double? Ratio);

    private sealed record DietValue(int Done, int Partial, int Planned);
}
