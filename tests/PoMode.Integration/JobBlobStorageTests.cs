using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PoMode.Api.Features.Analysis;
using Xunit;
using Xunit.Abstractions;

namespace PoMode.Integration;

/// <summary>
/// Guards the blob mirror contract: local storage emulators are explicitly refused, and when
/// <c>POMODE_TEST_STORAGE_ACCOUNT_URI</c> points to a real Azure Storage account a mirrored file
/// downloads unchanged and a purge removes every blob under the job.
/// </summary>
public sealed class JobBlobStorageTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Emulator_settings_are_refused_and_real_azure_round_trip_works_when_configured()
    {
        foreach (var bad in new[] { "UseDevelopmentStorage=true", "http://127.0.0.1:10000/devstoreaccount1", "http://localhost:10002/devstoreaccount1" })
        {
            var badConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jobs:Storage:Mode"] = "Auto",
                ["Jobs:Storage:AccountUri"] = bad,
            }).Build();
            var badStorage = new JobBlobStorage(badConfig, new DevelopmentHost(), NullLogger<JobBlobStorage>.Instance);
            await Assert.ThrowsAsync<InvalidOperationException>(() => badStorage.ProbeAsync(CancellationToken.None));
        }

        var accountUri = Environment.GetEnvironmentVariable("POMODE_TEST_STORAGE_ACCOUNT_URI");
        if (string.IsNullOrWhiteSpace(accountUri))
        {
            output.WriteLine("POMODE_TEST_STORAGE_ACCOUNT_URI is not set; live Azure Blob round trip was skipped.");
            return;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jobs:Storage:Mode"] = "Auto",
            ["Jobs:Storage:AccountUri"] = accountUri,
            ["Jobs:Storage:Container"] = $"pomode-test-{Guid.NewGuid():N}",
        }).Build();
        var storage = new JobBlobStorage(configuration, new DevelopmentHost(), NullLogger<JobBlobStorage>.Instance);
        if (await storage.ProbeAsync(CancellationToken.None) != BlobMirrorStatus.Connected)
        {
            output.WriteLine("Configured Azure Storage account is unreachable; live Azure Blob round trip was skipped.");
            return;
        }

        var jobId = Guid.NewGuid().ToString("N");
        var bytes = Enumerable.Range(0, 4096).Select(i => (byte)(i * 7)).ToArray();
        var local = Path.Combine(Path.GetTempPath(), $"{jobId}.bin");
        await File.WriteAllBytesAsync(local, bytes);
        try
        {
            await storage.MirrorFileAsync(jobId, "result.json", local, CancellationToken.None);
            Assert.Equal(bytes, await storage.TryDownloadAsync(jobId, "result.json", CancellationToken.None));

            storage.DeleteJobBlobs(jobId);
            Assert.Null(await storage.TryDownloadAsync(jobId, "result.json", CancellationToken.None));
        }
        finally
        {
            File.Delete(local);
        }
    }

    private sealed class DevelopmentHost : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "PoMode.Integration";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
