using PoMode.Api.Infrastructure;
using PoMode.Api.Infrastructure.Models;

namespace PoMode.Api.Features.Diagnostics;

public sealed record ModelStatus(string Key, bool Available, long SizeBytes);

public sealed record HardwareReport(
    bool IsAzureHosted,
    IReadOnlyList<ModelStatus> Models);

/// <summary>Runtime capability probe feeding /diag and (in later phases) executor availability.</summary>
public sealed class HardwareProbe(ModelRegistry modelRegistry)
{
    public Task<HardwareReport> ProbeAsync(CancellationToken ct)
    {
        var isAzure = EnvironmentDetector.IsAzureHosted();
        var models = modelRegistry.StatusFor(ModelCatalog.All);
        return Task.FromResult(new HardwareReport(isAzure, models));
    }
}
