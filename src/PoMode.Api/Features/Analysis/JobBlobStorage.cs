using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace PoMode.Api.Features.Analysis;

public enum BlobMirrorStatus { Disabled, Connected, Unreachable }

/// <summary>
/// Durable blob mirror for the job folder — real Azure Storage (via <c>Jobs:Storage:AccountUri</c>
/// and <see cref="DefaultAzureCredential"/>) in every environment. Local storage emulators (Azurite /
/// <c>UseDevelopmentStorage=true</c>) are explicitly refused. The local job folder stays the fast
/// working copy; every state/artifact write is mirrored here, and reads fall back to the mirror when
/// the local copy is gone (restart, new host). <c>Jobs:Storage:Mode</c> is <c>Auto</c> (default:
/// probe once at first use, run filesystem-only when unreachable) or <c>FileSystem</c> (mirror off).
/// </summary>
public sealed class JobBlobStorage(
    IConfiguration configuration,
    IHostEnvironment environment,
    ILogger<JobBlobStorage> logger)
{
    private static readonly string[] ForbiddenEmulatorMarkers =
    [
        "UseDevelopmentStorage",
        "devstoreaccount1",
        "azurite",
        "127.0.0.1:10000",
        "127.0.0.1:10001",
        "127.0.0.1:10002",
        "localhost:10000",
        "localhost:10001",
        "localhost:10002",
    ];

    /// <summary>Refuses any Azurite or local storage emulator configuration.</summary>
    public static void EnsureNotEmulator(IConfiguration configuration)
    {
        foreach (var key in new[] { "Jobs:Storage:AccountUri", "Jobs:Storage:ConnectionString" })
        {
            var value = configuration[key];
            if (IsEmulatorSetting(value))
            {
                throw new InvalidOperationException(
                    $"Storage emulator configuration in '{key}' is forbidden. Configure Jobs:Storage:AccountUri with a real Azure Storage account URL or set Jobs:Storage:Mode=FileSystem.");
            }
        }
    }

    public static bool IsEmulatorSetting(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && ForbiddenEmulatorMarkers.Any(marker => value.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private readonly object _gate = new();
    private Task<BlobContainerClient?>? _container;

    private string Mode => configuration["Jobs:Storage:Mode"] ?? "Auto";
    private string ContainerName => configuration["Jobs:Storage:Container"] is { Length: > 0 } name ? name : "pomode-jobs";
    private bool FileSystemOnly => string.Equals(Mode, "FileSystem", StringComparison.OrdinalIgnoreCase);

    public async Task MirrorFileAsync(string jobId, string fileName, string localPath, CancellationToken ct)
    {
        var container = await GetContainerAsync();
        if (container is null)
        {
            return;
        }
        try
        {
            await using var stream = File.OpenRead(localPath);
            await container.GetBlobClient($"{jobId}/{fileName}").UploadAsync(stream, overwrite: true, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The local folder is still authoritative — a mirror outage must never fail a job.
            logger.LogWarning(ex, "Could not mirror {File} for job {JobId} to blob storage.", fileName, jobId);
        }
    }

    public async Task MirrorDirectoryAsync(string jobId, string directory, CancellationToken ct)
    {
        var container = await GetContainerAsync();
        if (container is null)
        {
            return;
        }
        // Uploads are independent (and MirrorFileAsync swallows its own failures), so run them
        // concurrently — the job folder holds two ~40MB stem WAVs plus the input.
        await Task.WhenAll(Directory.EnumerateFiles(directory)
            .Where(file => Path.GetExtension(file) != ".tmp")
            .Select(file => MirrorFileAsync(jobId, Path.GetFileName(file), file, ct)));
    }

    public async Task<bool> TryDownloadToFileAsync(string jobId, string fileName, string localPath, CancellationToken ct)
    {
        var container = await GetContainerAsync();
        if (container is null)
        {
            return false;
        }
        var tempPath = localPath + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            await container.GetBlobClient($"{jobId}/{fileName}").DownloadToAsync(tempPath, ct);
            File.Move(tempPath, localPath, overwrite: true);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            try { File.Delete(tempPath); } catch (IOException) { }
            return false;
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(tempPath); } catch (IOException) { }
            throw;
        }
        catch (Exception ex)
        {
            try { File.Delete(tempPath); } catch (IOException) { }
            logger.LogWarning(ex, "Could not download {File} for job {JobId} from blob storage.", fileName, jobId);
            return false;
        }
    }

    public async Task<byte[]?> TryDownloadAsync(string jobId, string fileName, CancellationToken ct)
    {
        var container = await GetContainerAsync();
        if (container is null)
        {
            return null;
        }
        try
        {
            var response = await container.GetBlobClient($"{jobId}/{fileName}").DownloadContentAsync(ct);
            return response.Value.Content.ToArray();
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not download {File} for job {JobId} from blob storage.", fileName, jobId);
            return null;
        }
    }

    /// <summary>Deletes one blob. Synchronous because the purge sweeps are.</summary>
    public void DeleteBlob(string jobId, string fileName)
    {
        var task = GetContainerAsync();
        if (!task.IsCompletedSuccessfully || task.Result is not { } container)
        {
            return;
        }
        try
        {
            container.DeleteBlobIfExists($"{jobId}/{fileName}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete blob {File} for {JobId}.", fileName, jobId);
        }
    }

    /// <summary>Deletes every blob under the job's prefix. Synchronous because the purge sweep is.</summary>
    public void DeleteJobBlobs(string jobId)
    {
        var task = GetContainerAsync();
        if (!task.IsCompletedSuccessfully || task.Result is not { } container)
        {
            return; // not connected (or still probing) — the next sweep retries
        }
        try
        {
            foreach (var blob in container.GetBlobs(BlobTraits.None, BlobStates.None, $"{jobId}/", CancellationToken.None))
            {
                container.DeleteBlobIfExists(blob.Name);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not purge blobs for job {JobId}.", jobId);
        }
    }

    public async Task<BlobMirrorStatus> ProbeAsync(CancellationToken ct)
    {
        EnsureNotEmulator(configuration);
        if (FileSystemOnly || (string.IsNullOrWhiteSpace(configuration["Jobs:Storage:AccountUri"]) && !environment.IsProduction()))
        {
            return BlobMirrorStatus.Disabled;
        }
        var container = await GetContainerAsync();
        if (container is null)
        {
            return BlobMirrorStatus.Unreachable;
        }
        try
        {
            await container.GetPropertiesAsync(conditions: null, cancellationToken: ct);
            return BlobMirrorStatus.Connected;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Blob mirror probe failed.");
            return BlobMirrorStatus.Unreachable;
        }
    }

    private Task<BlobContainerClient?> GetContainerAsync()
    {
        lock (_gate)
        {
            return _container ??= ConnectAsync();
        }
    }

    private async Task<BlobContainerClient?> ConnectAsync()
    {
        EnsureNotEmulator(configuration);
        if (FileSystemOnly)
        {
            return null;
        }
        var accountUri = configuration["Jobs:Storage:AccountUri"];
        if (string.IsNullOrWhiteSpace(accountUri))
        {
            if (environment.IsProduction())
            {
                // Never silently degrade in Production: storage must come from Managed Identity there.
                throw new InvalidOperationException(
                    "Jobs:Storage:AccountUri must be configured in Production.");
            }
            return null;
        }
        try
        {
            var service = new BlobServiceClient(new Uri(accountUri), new DefaultAzureCredential());
            var container = service.GetBlobContainerClient(ContainerName);
            using var probeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await container.CreateIfNotExistsAsync(cancellationToken: probeTimeout.Token);
            logger.LogInformation("Job blob mirror connected to container '{Container}'.", ContainerName);
            return container;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Azure Blob storage unreachable — running filesystem-only. Verify Azure login (az login) or RBAC on Jobs:Storage:AccountUri, or set Jobs:Storage:Mode=FileSystem.");
            return null;
        }
    }
}
