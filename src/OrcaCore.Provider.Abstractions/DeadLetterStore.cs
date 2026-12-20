using System.Security.Cryptography;
using System.Text;

namespace OrcaCore.Abstractions.Providers;

// The application store is the scope. Authentication, authorization and transport verification
// run before opening the provider transaction. No request field can supply its own grants.
internal sealed class DeadLetterStore(IDeadLetterBackend backend, IDeadLetterAuthorization? authorization)
    : IWorkflowDeadLetterStore
{
    public async Task<DeadLetterPage> QueryAsync(DeadLetterQuery query, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var request = await AuthorizeAsync(DeadLetterPermission.Metadata, null, token).ConfigureAwait(false);
        var valid = query.Limit is > 0 and <= 100 && query.Reason?.Length is not > 128 &&
            query.EventId?.Length is not > 1024 && query.Version is not <= 0 &&
            (!query.Direction.HasValue || Enum.IsDefined(query.Direction.Value)) &&
            (!query.Status.HasValue || Enum.IsDefined(query.Status.Value));
        var cursor = ParseCursor(request, query);
        if (query.Cursor is not null && cursor is null) valid = false;
        var page = new RecoveryPage(query.Limit, query.Direction, query.Status, query.Reason, query.Version,
            query.Target, query.EventId, cursor?.Time, cursor?.Id);
        var response = await ExecuteAsync(request with { Page = page, Authorized = valid && request.Authorized }, token)
            .ConfigureAwait(false);
        var records = response.Items ?? [];
        return new(records.Take(query.Limit).ToArray(), records.Length > query.Limit
            ? Cursor(request, query, records[query.Limit - 1].FailedAt, records[query.Limit - 1].Id) : null);
    }

    public async Task<DeadLetter?> GetAsync(Guid episodeId, bool includeProtected = false, CancellationToken token = default)
    {
        var permission = includeProtected ? DeadLetterPermission.Metadata | DeadLetterPermission.Protected
            : DeadLetterPermission.Metadata;
        var request = await AuthorizeAsync(permission, episodeId, token).ConfigureAwait(false);
        var result = await ExecuteAsync(request with { Protected = includeProtected }, token).ConfigureAwait(false);
        return result.Items?.SingleOrDefault();
    }

    public Task<DeadLetterResult> RedriveAsync(DeadLetterCommand command, CancellationToken token = default) =>
        ActAsync(command, true, token);

    public Task<DeadLetterResult> ResolveAsync(DeadLetterCommand command, CancellationToken token = default) =>
        ActAsync(command, false, token);

    private async Task<DeadLetterResult> ActAsync(DeadLetterCommand command, bool redrive, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(command);
        var request = await AuthorizeAsync(redrive ? DeadLetterPermission.Redrive : DeadLetterPermission.Resolve,
            command.EpisodeId, token).ConfigureAwait(false);
        var valid = command.Store == request.Scope && command.EpisodeId != Guid.Empty && command.RequestId != Guid.Empty &&
            command.ExpectedRevision > 0 && command.Generation >= 0 && Safe(command.Reason, 512) && Safe(command.DeliveryId, 96);
        var response = await backend.ExecuteRecoveryAsync(request with
        {
            RequestId = command.RequestId, Redrive = redrive, Command = command,
            Authorized = request.Authorized && valid
        }, token).ConfigureAwait(false);
        return response.Result;
    }

    private static bool Safe(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum && !value.Any(char.IsControl);

    private async Task<RecoveryRequest> AuthorizeAsync(DeadLetterPermission permission, Guid? episode, CancellationToken token)
    {
        var catalog = (IWorkflowContractCatalog)backend;
        await catalog.InitializeAsync(token).ConfigureAwait(false);
        var store = catalog.Incarnation;
        var access = authorization is null ? null :
            await authorization.AuthorizeAsync(store, permission, episode, token).ConfigureAwait(false);
        var actor = Safe(access?.Actor, 128) ? access!.Actor : null;
        return new(Guid.CreateVersion7(), episode, store, actor ?? "anonymous",
            actor is not null && access?.Store == store && store != Guid.Empty &&
            (access.Permissions & permission) == permission, false, false, null, null, access?.Resend);
    }

    private async Task<RecoveryResponse> ExecuteAsync(RecoveryRequest request, CancellationToken token)
    {
        var result = await backend.ExecuteRecoveryAsync(request, token).ConfigureAwait(false);
        if (result.Result.Outcome == DeadLetterOutcome.Denied)
            throw new UnauthorizedAccessException("Access to the requested dead-letter view is denied.");
        foreach (var stat in result.Statistics)
            RecoveryLedger.Observe(stat.Direction, stat.Status, stat.Count, stat.Oldest, stat.Observed, stat.Reason);
        return result;
    }

    // A cursor is an ordering coordinate, never an authorization token. Bind its checksum
    // to the original scope, filters and principal, including retries on another host.
    private static string Cursor(RecoveryRequest request, DeadLetterQuery query, DateTimeOffset time, Guid id)
    {
        var key = FormattableString.Invariant($"{time.UtcTicks:X16}{id:N}");
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        output.Write(request.Scope.ToByteArray());
        output.Write(request.Actor);
        output.Write((int?)query.Direction ?? -1);
        output.Write((int?)query.Status ?? -1);
        output.Write(query.Reason ?? "");
        output.Write(query.EventId ?? "");
        output.Write(query.Version ?? 0);
        output.Write(query.Target?.ToString("N") ?? "");
        output.Write(key);
        output.Flush();
        return key + Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static (DateTimeOffset Time, Guid Id)? ParseCursor(RecoveryRequest request, DeadLetterQuery query)
    {
        if (query.Cursor is not { Length: 112 } text ||
            !long.TryParse(text.AsSpan(0, 16), System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var ticks) ||
            ticks < 0 || ticks > DateTimeOffset.MaxValue.Ticks ||
            !Guid.TryParseExact(text.AsSpan(16, 32), "N", out var id)) return null;
        var time = new DateTimeOffset(ticks, TimeSpan.Zero);
        return Cursor(request, query, time, id) == text ? (time, id) : null;
    }
}
