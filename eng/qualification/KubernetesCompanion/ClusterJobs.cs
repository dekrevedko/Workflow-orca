using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class ClusterJobs(string context, string space)
{
    private const string Owner = "orca-companion";
    private const string OwnerLabel = "qualification.orcacore/owner";
    private const string OperationAnnotation = "qualification.orcacore/operation";
    private const string TokenAnnotation = "qualification.orcacore/protection";
    private const string ManifestAnnotation = "qualification.orcacore/manifest";
    private const string JobTokenLabel = "qualification.orcacore/protection";

    public async Task<JobIdentity> CreateOrObserveAsync(JobRequest request, string operation, string token,
        CancellationToken cancellation)
    {
        var name = $"orca-{Digest(operation)[..32]}";
        var podLabels = new Dictionary<string, string> { [OwnerLabel] = Owner, [JobTokenLabel] = Digest(token)[..32] };
        var specification = new
        {
            backoffLimit = 0,
            activeDeadlineSeconds = 240,
            template = new
            {
                metadata = new { labels = podLabels },
                spec = new
                {
                    restartPolicy = "Never", automountServiceAccountToken = false, terminationGracePeriodSeconds = 1,
                    securityContext = new { runAsNonRoot = true, runAsUser = 65532, seccompProfile = new { type = "RuntimeDefault" } },
                    containers = new[]
                    {
                        new
                        {
                            name = "work", image = "busybox:1.37.0", command = new[] { "sh", "-c", request.Name == "first" ? "sleep 180" : "sleep 5" },
                            securityContext = new { allowPrivilegeEscalation = false, readOnlyRootFilesystem = true,
                                capabilities = new { drop = new[] { "ALL" } } },
                            resources = new { requests = new { cpu = "10m", memory = "8Mi" },
                                limits = new { cpu = "100m", memory = "16Mi" } }
                        }
                    }
                }
            }
        };
        var hash = Digest(JsonSerializer.Serialize(specification));
        var desired = new
        {
            apiVersion = "batch/v1", kind = "Job",
            metadata = new
            {
                name, @namespace = space, labels = podLabels, annotations = new Dictionary<string, string>
                {
                    [OperationAnnotation] = operation, [TokenAnnotation] = token, [ManifestAnnotation] = hash
                }
            },
            spec = specification
        };
        var job = await GetAsync(name, cancellation);
        if (job is null)
        {
            var creation = await InvokeAsync(JsonSerializer.Serialize(desired), cancellation, "create", "-f", "-", "-o", "json");
            job = creation.ExitCode == 0 ? Parse(creation.Output) : await GetAsync(name, cancellation);
            if (job is null) throw new InvalidOperationException($"Could not create or observe Job: {creation.Error}");
        }
        var identity = Identity(job.Value);
        if (identity.OperationId != operation || identity.ManifestHash != hash || identity.ProtectionToken != token)
            throw new JobManifestConflict();
        return identity;
    }

    public async Task<IReadOnlyList<JobIdentity>> ListAsync(CancellationToken cancellation)
    {
        var result = await ReadAsync(cancellation, "get", "jobs", "-l", $"{OwnerLabel}={Owner}", "-o", "json");
        return result.GetProperty("items").EnumerateArray().Select(Identity).ToArray();
    }

    public async Task<JobIdentity?> GetSingleAsync(CancellationToken cancellation) =>
        (await ListAsync(cancellation)).SingleOrDefault();

    public async Task<bool> HasActivePodAsync(JobIdentity identity, CancellationToken cancellation) =>
        (await ListPodsAsync(cancellation)).Any(pod =>
            OwnedBy(pod, identity.Uid) && pod.GetProperty("status").GetProperty("phase").GetString() == "Running");

    public async Task<ObservedJobTerminal?> ObserveTerminalAsync(JobIdentity identity, CancellationToken cancellation)
    {
        var job = await GetAsync(identity.Name, cancellation);
        if (job is null || Identity(job.Value) != identity || TerminalCondition(job.Value) is not { } terminal)
            return null;

        // Match both UID ownership and the protection label. An unexpected Pod with the same
        // protection label is an unresolved owner even if the original Job is terminal.
        var label = Digest(identity.ProtectionToken)[..32];
        foreach (var pod in await ListPodsAsync(cancellation))
        {
            var owned = OwnedBy(pod, identity.Uid);
            var labelled = pod.GetProperty("metadata").TryGetProperty("labels", out var labels) &&
                labels.TryGetProperty(JobTokenLabel, out var observed) && observed.GetString() == label;
            if ((labelled && !owned) || (owned && pod.GetProperty("status").GetProperty("phase").GetString() is not ("Succeeded" or "Failed")))
                return null;
        }

        var sameToken = (await ListAsync(cancellation)).Where(item => item.ProtectionToken == identity.ProtectionToken);
        return sameToken.SequenceEqual([identity])
            ? new ObservedJobTerminal(Text(terminal, "type"), terminal.GetProperty("lastTransitionTime").GetDateTimeOffset())
            : null;
    }

    public async Task<bool> RequestStopAsync(JobIdentity identity, CancellationToken cancellation)
    {
        var patch = JsonSerializer.Serialize(new object[]
        {
            new { op = "test", path = "/metadata/uid", value = identity.Uid },
            new { op = "replace", path = "/spec/activeDeadlineSeconds", value = 1 }
        });
        var request = await InvokeAsync(null, cancellation, "patch", "job", identity.Name, "--type=json", "-p", patch);
        if (request.ExitCode == 0) return true;
        if (request.Error.Contains("request is invalid", StringComparison.OrdinalIgnoreCase)) return false;
        EnsureSuccess(request);
        return false;
    }

    public async Task WaitForCompletionAsync(JobIdentity identity, CancellationToken cancellation)
    {
        EnsureSuccess(await InvokeAsync(null, cancellation, "wait", "--for=condition=complete",
            $"job/{identity.Name}", "--timeout=30s"));
    }

    private async Task<JsonElement[]> ListPodsAsync(CancellationToken cancellation)
    {
        var result = await ReadAsync(cancellation, "get", "pods", "-o", "json");
        return result.GetProperty("items").EnumerateArray().ToArray();
    }

    private static bool OwnedBy(JsonElement pod, string uid) =>
        pod.GetProperty("metadata").TryGetProperty("ownerReferences", out var owners) &&
        owners.EnumerateArray().Any(owner => owner.GetProperty("uid").GetString() == uid &&
            owner.GetProperty("kind").GetString() == "Job");

    private static JsonElement? TerminalCondition(JsonElement job)
    {
        if (!job.TryGetProperty("status", out var status) || !status.TryGetProperty("conditions", out var conditions))
            return null;
        foreach (var condition in conditions.EnumerateArray())
            if (condition.GetProperty("status").GetString() == "True" &&
                condition.GetProperty("type").GetString() is "Complete" or "Failed")
                return condition;
        return null;
    }

    private static JobIdentity Identity(JsonElement job)
    {
        var metadata = job.GetProperty("metadata");
        var annotations = metadata.GetProperty("annotations");
        return new JobIdentity(Text(metadata, "name"), Text(metadata, "uid"), Text(annotations, OperationAnnotation),
            Text(annotations, TokenAnnotation), Text(annotations, ManifestAnnotation));
    }

    private static string Text(JsonElement element, string name) =>
        element.GetProperty(name).GetString() ?? throw new InvalidOperationException($"Missing Kubernetes field {name}.");

    private async Task<JsonElement?> GetAsync(string name, CancellationToken cancellation)
    {
        var result = await InvokeAsync(null, cancellation, "get", "job", name, "--ignore-not-found", "-o", "json");
        EnsureSuccess(result);
        return string.IsNullOrWhiteSpace(result.Output) ? null : Parse(result.Output);
    }

    private async Task<JsonElement> ReadAsync(CancellationToken cancellation, params string[] arguments)
    {
        var result = await InvokeAsync(null, cancellation, arguments);
        EnsureSuccess(result);
        return Parse(result.Output);
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static string Digest(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static void EnsureSuccess(CommandResult result)
    {
        if (result.ExitCode != 0) throw new InvalidOperationException($"Kubernetes API command returned {result.ExitCode}: {result.Error}");
    }

    private async Task<CommandResult> InvokeAsync(string? input, CancellationToken cancellation, params string[] arguments)
    {
        var start = new ProcessStartInfo("kubectl")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = input is not null
        };
        var requestTimeout = arguments[0] == "wait" ? "35s" : "8s";
        foreach (var argument in new[] { "--context", context, "--namespace", space, $"--request-timeout={requestTimeout}" })
            start.ArgumentList.Add(argument);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("kubectl did not start.");
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellation);
            var error = process.StandardError.ReadToEndAsync(cancellation);
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), cancellation);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(cancellation);
            return new CommandResult(process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private sealed record CommandResult(int ExitCode, string Output, string Error);
}

internal sealed record ObservedJobTerminal(string Condition, DateTimeOffset OccurredAt);

internal sealed class JobManifestConflict()
    : InvalidOperationException("The deterministic name belongs to a different Job specification or operation.");
