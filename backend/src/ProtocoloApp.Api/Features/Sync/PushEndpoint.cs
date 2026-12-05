using System.Security.Claims;
using FluentValidation;
using Microsoft.AspNetCore.Http.HttpResults;
using ProtocoloApp.Api.Features.Auth;

namespace ProtocoloApp.Api.Features.Sync;

/// <summary>
/// <c>POST /api/sync/push</c>: applies a batch of client changes, idempotently and one by one. A malformed batch is a 400;
/// otherwise every change gets its own result and a rejected change never undoes the others.
/// </summary>
/// <remarks>
/// Database failures other than constraint violations (connection lost, timeout) fail the whole request with 500: nothing
/// is committed and the client retries the batch, which is safe because replays come back <c>stale</c>.
/// </remarks>
public static class PushEndpoint
{
    /// <summary>How far ahead of the server clock a client timestamp may be.</summary>
    public static readonly TimeSpan MaxClockSkew = SyncPushService.MaxClockSkew;

    public static async Task<Results<Ok<SyncPushResponse>, ValidationProblem>> HandleAsync(
        SyncPushRequest? request,
        IValidator<SyncPushRequest> validator,
        ClaimsPrincipal principal,
        SyncPushService push,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(validator);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(push);

        if (request is null)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["Corpo da requisição inválido."] });

        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
            return TypedResults.ValidationProblem(validation.ToDictionary());

        var results = await push.ApplyAsync(principal.GetUserId(), request.Changes, ct);
        return TypedResults.Ok(new SyncPushResponse(results));
    }

    /// <inheritdoc cref="SyncPushService.Normalize"/>
    internal static DateTimeOffset Normalize(DateTimeOffset value) => SyncPushService.Normalize(value);
}

public sealed class SyncPushRequestValidator : AbstractValidator<SyncPushRequest>
{
    public const int MaxChanges = 500;
    public const int MaxEntityLength = 64;

    public SyncPushRequestValidator()
    {
        RuleFor(r => r.Changes)
            .NotNull().WithMessage("Informe a lista de mudanças.")
            .Must(c => c is null || c.Count <= MaxChanges).WithMessage($"No máximo {MaxChanges} mudanças por lote.");

        RuleForEach(r => r.Changes)
            .NotNull()
            .ChildRules(change =>
            {
                change.RuleFor(c => c.Entity).NotEmpty().MaximumLength(MaxEntityLength);
                change.RuleFor(c => c.Id).NotEmpty();
                change.RuleFor(c => c.Op).IsInEnum();
                change.RuleFor(c => c.ClientUpdatedAt).NotEqual(default(DateTimeOffset));
            });
    }
}
