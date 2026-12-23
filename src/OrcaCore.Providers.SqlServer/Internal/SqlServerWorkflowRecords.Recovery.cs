using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.WorkflowRecord;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowRecords
{
    internal async Task LoadRecoveryAsync(RecoveryRequest request, Guid? owner, CancellationToken token)
    {
        if (!request.Authorized) return;
        if (request.Page is not null)
        {
            // The first page reports global episode statistics as well as the filtered page.
            await LoadAsync("family='episode'", token).ConfigureAwait(false);
            return;
        }

        var keys = new List<(string Family, string Key)>();
        if (request.EpisodeId is { } episodeId) keys.Add(("episode", episodeId.ToString("D")));
        if (request.IsCommand) keys.Add(("receipt", request.RequestId.ToString("D")));
        await KeysAsync(keys, token).ConfigureAwait(false);
        if (!request.IsCommand || Family("receipt").Any() || Family("episode").SingleOrDefault() is not { } record)
            return;
        var episode = Parse<FailureEpisode>(record.Payload);
        if (episode.Target != owner) throw new InvalidDataException("Recovery target changed during reservation.");
        if (episode.Publication is { } publication)
        {
            await KeysAsync([("outbox", publication.ToString("D"))], token, forUpdate: true).ConfigureAwait(false);
            return;
        }

        await KeysAsync([("inbox", episode.EventId)], token).ConfigureAwait(false);
        if (owner is { } id)
        {
            // Admission capacity counts all pending copies for this one recipient.
            await LoadAsync("""
                instance_id=@id and (family in ('checkpoint','summary','subscription') or
                    family='target' and (state=0 or lane_digest=hashbytes('SHA2_256',@event)))
                """, token, new SqlParameter("@id", id), TextParameter("@event", episode.EventId)).ConfigureAwait(false);
        }
        await LoadDeliveryRoutesAsync(token).ConfigureAwait(false);
    }

    internal async Task LoadInboxFailureAsync(InboxRecordIdentity identity, Guid? owner, CancellationToken token)
    {
        var keys = new List<(string, string)> { ("inbox", identity.EventId.Value) };
        if (identity.TargetInstanceId is { } target)
            keys.Add(("target", Target(identity.EventId.Value, target.Value)));
        if (owner.HasValue) keys.Add(("summary", owner.Value.ToString("D")));
        await KeysAsync(keys, token).ConfigureAwait(false);
        if (Family("inbox").SingleOrDefault() is { } item &&
            Parse<InboxRecord>(item.Payload).Envelope?.Route.StartIdempotencyKey is { } start)
        {
            await KeysAsync([("intent", start)], token).ConfigureAwait(false);
            await LoadAsync($"""
                (family='inbox' and start_digest=hashbytes('SHA2_256',@start))
                or (family='episode' and instance_id is null and acceptance in (
                    select acceptance from {prefix}orcacore_workflow_records where family='inbox'
                        and start_digest=hashbytes('SHA2_256',@start)))
                """, token, TextParameter("@start", start)).ConfigureAwait(false);
        }
        await LoadDeliveryRoutesAsync(token).ConfigureAwait(false);
    }

    private Task LoadDeliveryRoutesAsync(CancellationToken token) =>
        KeysAsync(Family("inbox").Concat(Family("target")).Select(row => Parse<InboxRecord>(row.Payload))
            .Where(row => row.Route is not null).Select(row => ("route", Json(row.Route))), token);
}
