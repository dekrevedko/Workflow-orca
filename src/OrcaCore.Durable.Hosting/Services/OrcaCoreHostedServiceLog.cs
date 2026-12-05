using Microsoft.Extensions.Logging;

namespace OrcaCore.Hosting.Services;

internal static partial class OrcaCoreHostedServiceLog
{
    private const int ProcessingCycleFailedEventId = 1901;

    [LoggerMessage(
        EventId = ProcessingCycleFailedEventId,
        Level = LogLevel.Warning,
        Message = "OrcaCore hosted service {ServiceName} failed a processing cycle. Retrying after {FailureBackoff}.")]
    internal static partial void ProcessingCycleFailed(
        ILogger logger,
        string serviceName,
        TimeSpan failureBackoff,
        Exception exception);

    private const int DevelopmentOnlyProviderUsedEventId = 1902;

    [LoggerMessage(
        EventId = DevelopmentOnlyProviderUsedEventId,
        Level = LogLevel.Warning,
        Message = "OrcaCore durable provider {ProviderName} is for development and tests only. Restart durability is unsupported.")]
    internal static partial void DevelopmentOnlyProviderUsed(ILogger logger, string providerName);
}
