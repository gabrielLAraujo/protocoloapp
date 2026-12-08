using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ProtocoloApp.Api.Features.Auth;
using ProtocoloApp.Api.Features.Push;
using ProtocoloApp.Api.Features.Sync;
using ProtocoloApp.Api.Shared.Data;

namespace ProtocoloApp.Api.Features.Mcp;

/// <summary>
/// The MCP handlers: <c>tools/list</c> returns <see cref="McpToolCatalog.All"/>; <c>tools/call</c> runs the tool for the
/// authenticated user. Rule errors come back as <c>isError</c> with a code and a pt-BR message. The log keeps only the tool
/// name, the outcome and the duration: never arguments nor results.
/// </summary>
public static class McpTools
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = false,
    };

    public static ValueTask<ListToolsResult> ListAsync(RequestContext<ListToolsRequestParams> request, CancellationToken ct) =>
        ValueTask.FromResult(new ListToolsResult { Tools = McpToolCatalog.All });

    public static async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var services = request.Services ?? throw new InvalidOperationException("No request services.");
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(McpTools));
        var name = request.Params?.Name ?? "";
        var known = McpToolCatalog.All.Any(t => t.Name == name);
        var stopwatch = Stopwatch.StartNew();
        var outcome = "ok";
        try
        {
            if (!known)
                throw new McpToolException("unknown_tool", "Ferramenta desconhecida.");
            if (request.User is null)
                throw new McpToolException("unauthenticated", "Sem usuário autenticado.");

            var context = new McpToolContext(
                services.GetRequiredService<AppDbContext>(),
                services.GetRequiredService<SyncPushService>(),
                services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<IZoneProvider>().Zone,
                services.GetRequiredService<IOptions<McpOptions>>().Value,
                request.User.GetUserId());
            var args = new McpToolArgs(request.Params?.Arguments);

            var (summary, data) = name switch
            {
                McpToolCatalog.GetDay => await McpReadTools.GetDayAsync(context, args, ct),
                McpToolCatalog.GetCycleSummary => await McpReadTools.GetCycleSummaryAsync(context, ct),
                McpToolCatalog.MarkTargets => await McpWriteTools.MarkTargetsAsync(context, args, ct),
                McpToolCatalog.SaveMorningCheckin => await McpWriteTools.SaveMorningCheckinAsync(context, args, ct),
                McpToolCatalog.SaveEveningCheckin => await McpWriteTools.SaveEveningCheckinAsync(context, args, ct),
                McpToolCatalog.LogCardio => await McpWriteTools.LogCardioAsync(context, args, ct),
                McpToolCatalog.AddDietDeviation => await McpWriteTools.AddDietDeviationAsync(context, args, ct),
                McpToolCatalog.RemoveDietDeviation => await McpWriteTools.RemoveDietDeviationAsync(context, args, ct),
                McpToolCatalog.GetPlan => await McpPlanTools.GetPlanAsync(context, args, ct),
                McpToolCatalog.SavePlanDraft => await McpPlanTools.SavePlanDraftAsync(context, args, ct),
                McpToolCatalog.ActivatePlan => await McpPlanTools.ActivatePlanAsync(context, args, ct),
                McpToolCatalog.SetCycleDates => await McpPlanTools.SetCycleDatesAsync(context, args, ct),
                McpToolCatalog.GetSchedule => await McpPlanTools.GetScheduleAsync(context, ct),
                McpToolCatalog.SetSchedule => await McpPlanTools.SetScheduleAsync(context, args, ct),
                _ => throw new McpToolException("unknown_tool", "Ferramenta desconhecida."),
            };

            var structured = JsonSerializer.SerializeToElement(data, Json);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = summary + "\n" + structured.GetRawText() }],
                StructuredContent = structured,
            };
        }
        catch (McpToolException ex)
        {
            outcome = "rule_error";
            var structured = JsonSerializer.SerializeToElement(new { error = ex.Code, message = ex.Message }, Json);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = $"{ex.Message} ({ex.Code})" }],
                StructuredContent = structured,
                IsError = true,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            outcome = "failed";
            // Only the type: messages of database errors may carry values.
            logger.LogError("MCP tool {Tool} failed: {Error}.", known ? name : "unknown", ex.GetType().Name);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = "Erro inesperado no ProtocoloApp. Tente de novo." }],
                IsError = true,
            };
        }
        finally
        {
            logger.LogInformation(
                "MCP tool {Tool}: {Outcome} in {ElapsedMs} ms.",
                known ? name : "unknown",
                outcome,
                stopwatch.ElapsedMilliseconds);
        }
    }

    /// <summary>The date of the call: <c>date</c> (yyyy-MM-dd) or today, never in the future nor too far back.</summary>
    internal static DateOnly ResolveDate(McpToolContext context, McpToolArgs args)
    {
        var today = context.Today;
        var text = args.String("date", 10);
        if (text is null)
            return today;

        if (!DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new McpToolException(McpToolArgs.Code("date"), "Data inválida: use yyyy-MM-dd.");
        if (date > today)
            throw new McpToolException("future_date", "Não dá para registrar uma data futura.");
        if (today.DayNumber - date.DayNumber > context.Options.MaxDaysBack)
            throw new McpToolException("too_old", $"Só dá para mexer nos últimos {context.Options.MaxDaysBack} dias pelo Claude; use o app.");
        return date;
    }

    internal static string DayLabel(DateOnly date) =>
        date.ToString("dd/MM (ddd)", CultureInfo.GetCultureInfo("pt-BR"));
}

/// <summary>What a tool needs: the request's database and sync writer, the clock and zone, the options and the user.</summary>
public sealed record McpToolContext(
    AppDbContext Db, SyncPushService Push, TimeProvider Clock, TimeZoneInfo Zone, McpOptions Options, Guid UserId)
{
    public DateTimeOffset Now => Clock.GetUtcNow();

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, Zone).DateTime);

    public TimeOnly LocalTime => TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(Now, Zone).DateTime);
}
