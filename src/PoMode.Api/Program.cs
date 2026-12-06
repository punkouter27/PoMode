using System.IO.Compression;
using FluentValidation;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.StaticFiles;
using PoMode.Api.Platform;
using PoMode.Shared.Validation;
using PoMode.Api.Features.Account;
using PoMode.Api.Features.Analysis;
using PoMode.Api.Features.Auth;
using PoMode.Api.Features.BeatTracking;
using PoMode.Api.Features.ChordJams;
using PoMode.Api.Features.ChordRecognition;
using PoMode.Api.Features.ChordShapes;
using PoMode.Api.Features.Demo;
using PoMode.Api.Features.Diagnostics;
using PoMode.Api.Features.Export;
using PoMode.Api.Features.Library;
using PoMode.Api.Features.Lyrics;
using PoMode.Api.Features.ModalAnalysis;
using PoMode.Api.Features.ModalMelodies;
using PoMode.Api.Features.PitchTracking;
using PoMode.Api.Features.Push;
using PoMode.Api.Features.SongIdentity;
using PoMode.Api.Features.SongLoop;
using PoMode.Api.Features.SongStatistics;
using PoMode.Api.Features.Separation;
using PoMode.Api.Features.SoundSearch;
using PoMode.Api.Features.SongStructure;
using PoMode.Api.Features.VoiceProfile;
using PoMode.Api.Features.VoiceSkill;
using PoMode.Api.Features.Uploads;
using PoMode.Api.Infrastructure;
using PoMode.Api.Infrastructure.Models;
using PoMode.Api.Pipeline;
using PoMode.Shared.Account;
using PoMode.Shared.Analysis;
using PoMode.Shared.Serialization;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

if (builder.Environment.IsEnvironment("Test"))
{
    builder.WebHost.UseStaticWebAssets();
}

// Validators registered by type, not by assembly scanning, so trimming can never drop one.
builder.Services.AddScoped<IValidator<SongQuestionRequest>, SongQuestionRequestValidator>();
builder.Services.AddScoped<IValidator<ModeLabDescriptionRequest>, ModeLabDescriptionRequestValidator>();
builder.Services.AddScoped<IValidator<ModalMelodyRequest>, ModalMelodyRequestValidator>();
builder.Services.AddScoped<IValidator<InitialsRequest>, InitialsRequestValidator>();

// Keep the global Kestrel body limit small so JSON endpoints cannot buffer 100 MB payloads in RAM;
// audio upload routes explicitly raise the limit for their own requests.
builder.WebHost.ConfigureKestrel(options =>
    options.Limits.MaxRequestBodySize = 2L * 1024 * 1024);

// Compress JSON/text/MIDI API responses with Brotli/Gzip to reduce Azure F1 egress bandwidth.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["audio/midi"]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

var secretSource = SecretsBootstrap.Configure(builder);
builder.Services.AddSingleton(secretSource);

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, PoModeJsonContext.Default));

// Guest cookie sessions in every environment; FakeAuth headers in Development and Test only.
builder.AddPoAuthentication();
builder.AddPoTelemetry();
// App Service terminates TLS in front of Kestrel. Without the forwarded scheme every request looks
// like http://, and the Secure session cookie and HSTS would be wrong.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

builder.Services.AddOpenApi();
builder.Services.AddHttpClient();
// Admission control for the two costly things here: queueing an analysis and running a language
// model. Deliberately not global — see PoRateLimits.
builder.Services.AddPoRateLimiting(builder.Configuration);
// Configure a generous timeout for large ONNX model downloads (up to ~362 MB for RMVPE).
builder.Services.AddHttpClient(nameof(ModelRegistry), client =>
    client.Timeout = TimeSpan.FromMinutes(10));
builder.Services.AddSingleton<ModelRegistry>();
builder.Services.AddSingleton<HardwareProbe>();
builder.Services.AddSingleton<DiagnosticsService>();
builder.Services.AddSingleton<DiagReportCache>();
builder.Services.AddSingleton<ExternalServiceProbes>();
builder.Services.AddHealthChecks()
    .AddCheck<JobStorageHealthCheck>("job-storage");

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<JobBlobStorage>();
builder.Services.AddSingleton<JobStore>();
builder.Services.AddSingleton<JobQueue>();
builder.Services.AddSingleton<AnalysisIntake>();
builder.Services.AddSingleton<JobRerun>();
builder.Services.AddSingleton<EtaEstimator>();
builder.Services.AddSingleton<JobCancellationRegistry>();
builder.Services.AddSingleton<IStemSeparator, OnnxStemSeparator>();
// After HTDemucs on purpose: same rank, so registration order keeps HTDemucs the default.
builder.Services.AddSingleton<IStemSeparator, MdxStemSeparator>();
builder.Services.AddSingleton<IStemSeparator, ClientDelegatedStemSeparator>();
// The Fake* placeholders exist only for Development and Test suites; Production never lists them
// (owner rule: never mock data). With no real separator the planner skips separation instead
// (ExecutionPlanner.NoSeparatorExecutor) and every later stage reads the upload itself.
var withFakes = !builder.Environment.IsProduction();
if (withFakes)
{
    builder.Services.AddSingleton<IStemSeparator, FakeStemSeparator>();
}
// RMVPE and Basic Pitch share a rank (both local models), so registration order decides the default:
// RMVPE first, on the accuracy numbers in test-reports/model-accuracy.html. Basic Pitch still transcribes the backing stem.
builder.Services.AddSingleton<IPitchTracker, RmvpePitchTracker>();
builder.Services.AddSingleton<OnnxPitchTracker>();
builder.Services.AddSingleton<IPitchTracker>(sp => sp.GetRequiredService<OnnxPitchTracker>());
builder.Services.AddSingleton<IPitchTracker, ClientDelegatedPitchTracker>();
builder.Services.AddSingleton<IPitchTracker, YinPitchTracker>();
if (withFakes)
{
    builder.Services.AddSingleton<IPitchTracker, FakePitchTracker>();
}
// ChordMini before Chroma so it wins their shared local rank, on the numbers: 99% vs 40% of frames
// on the demo vamp, a tie on the plain triad pad (test-reports/model-accuracy.html).
builder.Services.AddSingleton<IChordRecognizer, ChordMiniChordRecognizer>();
builder.Services.AddSingleton<IChordRecognizer, ChromaChordRecognizer>();
builder.Services.AddSingleton<IChordRecognizer, ViterbiChordRecognizer>();
if (withFakes)
{
    builder.Services.AddSingleton<IChordRecognizer, FakeChordRecognizer>();
}
builder.Services.AddSingleton<IBeatTracker, BeatThisBeatTracker>();
builder.Services.AddSingleton<IBeatTracker, DspBeatTracker>();
builder.Services.AddSingleton<ArtifactModalAnalyzer>();
builder.Services.AddSingleton<ModalMelodyGenerator>();
builder.Services.AddSingleton<HumTakeSeeder>();
builder.Services.AddSingleton<JamTakeSeeder>();
builder.Services.AddSingleton<VoiceProfileService>();
builder.Services.AddSingleton<VoiceSkillHistoryStore>();
builder.Services.AddSingleton<HumTakeHistory>();
builder.Services.AddSingleton<ISongInterpreter, OllamaSongInterpreter>();
builder.Services.AddSingleton<ISongInterpreter, AzureOpenAiSongInterpreter>();
builder.Services.AddSingleton<ISongInterpreter, TemplateSongInterpreter>();
builder.Services.AddSingleton<InterpreterStats>();
builder.Services.AddSingleton<ModeLabDescriber>();
builder.Services.AddSingleton<SongInterpreterSelector>();
builder.Services.AddSingleton<ClientWorkRegistry<IReadOnlyList<PoMode.Shared.Analysis.NoteEvent>>>();
builder.Services.AddSingleton<ClientWorkRegistry<ClientStems>>();
builder.Services.AddSingleton<ExecutionPlanner>();
builder.Services.AddSingleton<IAnalysisNotifier, SignalRAnalysisNotifier>();
// The notice for a closed tab: Web Push to the job's owner when it finishes. Off unless a VAPID pair
// is configured (Development generates a throwaway one) — see PushSettings.
builder.Services.AddSingleton(sp => PushSettings.Resolve(
    builder.Configuration, builder.Environment, sp.GetRequiredService<ILogger<PushSettings>>()));
builder.Services.AddSingleton<PushSubscriptionStore>();
builder.Services.AddSingleton<WebPushOutcomeNotifier>();
builder.Services.AddSingleton<LyricsTranscriber>();
// What a finished song is (its tags, else AcoustID) and its published lyrics (LRCLIB), both in
// aftercare, and the songs that share its chord loop (Hooktheory), asked from the song page. The two
// with accounts are off until their keys are in Key Vault.
const string userAgent = "PoMode (+https://github.com/punkouter27/PoMode)";
builder.Services.AddSingleton<AcoustIdClient>();
builder.Services.AddSingleton<SongIdentifier>();
builder.Services.AddSingleton<LrclibClient>();
builder.Services.AddSingleton<HooktheoryClient>();
builder.Services.AddHttpClient(AcoustIdClient.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
});
builder.Services.AddHttpClient(LrclibClient.HttpClientName, client =>
{
    client.BaseAddress = LrclibClient.BaseAddress;
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
});
builder.Services.AddHttpClient(HooktheoryClient.HttpClientName, client =>
{
    client.BaseAddress = HooktheoryClient.BaseAddress;
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
});
// /diag's live reachability checks of the services above (and the model hosts), each capped by its own budget.
builder.Services.AddHttpClient(ExternalServiceProbes.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
});
builder.Services.AddSingleton<JobAftercare>();
builder.Services.AddHostedService(services => services.GetRequiredService<JobAftercare>());
// Search by sound: CLAP embeds each finished song in the background, and the library asks in words.
builder.Services.AddSingleton<ClapEncoder>();
builder.Services.AddSingleton<SoundIndexer>();
builder.Services.AddHostedService(services => services.GetRequiredService<SoundIndexer>());
builder.Services.AddSingleton<IJobOutcomeNotifier, OutcomeFanOut>();
// Bounded: a push service that hangs must not hold the worker slot for HttpClient's default 100s.
builder.Services.AddHttpClient(WebPushOutcomeNotifier.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddSingleton<AnalysisPipeline>();
builder.Services.AddHostedService<AnalysisWorker>();
builder.Services.AddHostedService<JobRecoveryService>();
builder.Services.AddHostedService<JobCleanupService>();
// The first-run demo: one real pipeline run into a template, then a file copy per new library.
builder.Services.AddSingleton<DemoLibrary>();
builder.Services.AddHostedService<DemoTemplateService>();
builder.Services.AddSingleton<ResumableUploads>();
builder.Services.AddHostedService<ResumableUploadCleanupService>();
builder.Services.AddHostedService<ModelWarmupService>();
builder.Services.AddSignalR();
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(
    options => options.MultipartBodyLengthLimit = AudioFormatValidator.MaxBytes);

var app = builder.Build();

// Refuse any Azurite / local storage emulator configuration in every environment.
JobBlobStorage.EnsureNotEmulator(app.Configuration);

// Fail the deploy's health gate rather than the first job: without the account the blob mirror throws
// on first use (JobBlobStorage), long after the slot has been swapped in. FileSystem mode needs none.
if (app.Environment.IsProduction()
    && !string.Equals(app.Configuration["Jobs:Storage:Mode"], "FileSystem", StringComparison.OrdinalIgnoreCase)
    && string.IsNullOrEmpty(app.Configuration["Jobs:Storage:AccountUri"]))
{
    throw new InvalidOperationException("Missing required Production configuration: Jobs:Storage:AccountUri");
}

if (secretSource.FellBack)
{
    app.Logger.LogWarning("Key Vault unreachable — secrets are coming from environment variables this run.");
}
// Resolved now rather than on the first job to finish, so a missing or malformed key pair (or the
// Development fallback to a throwaway one) is in the startup log where someone will read it.
app.Services.GetRequiredService<PushSettings>();

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Test"))
{
    app.UseHsts();
}
// On every response, static files included. Script files and modules come from this origin only
// (script-src-elem): every browser runtime (onnxruntime, WebLLM) is pinned in ModelCatalog and
// served from /web-runtime, and index.html has no inline <script>. script-src-attr allows inline event
// attributes because Radzen renders them (onclick="Radzen.togglePopup(this, '<id>')").
// 'wasm-unsafe-eval' covers WebAssembly compilation (Blazor WASM, onnxruntime-web); blob: is for model workers.
// The commit this build came from (PoPlatform.Commit), so a deploy can prove which build is
// answering: CI checks /health/live for X-Commit equal to the pushed sha.
var commit = PoPlatform.Commit;
const string ContentSecurityPolicy =
    "default-src 'self'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval' blob:; script-src-elem 'self' blob:; script-src-attr 'unsafe-inline'; "
    + "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; media-src 'self' blob:; "
    + "connect-src 'self' ws: wss: https: blob: data:; form-action 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'";
// Scalar's Development UI boots from an inline <script>, so /scalar relaxes script-src-elem only in Dev/Test.
const string ScalarDevContentSecurityPolicy =
    "default-src 'self'; script-src 'self' 'unsafe-inline' 'wasm-unsafe-eval' blob:; script-src-elem 'self' 'unsafe-inline' blob:; script-src-attr 'unsafe-inline'; "
    + "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; media-src 'self' blob:; "
    + "connect-src 'self' ws: wss: https: blob: data:; form-action 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'";
var allowScalarUi = app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Test");
app.Use((context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Commit"] = commit;
    headers.XContentTypeOptions = "nosniff";
    headers.ContentSecurityPolicy = allowScalarUi && context.Request.Path.StartsWithSegments("/scalar")
        ? ScalarDevContentSecurityPolicy
        : ContentSecurityPolicy;
    headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    headers["Permissions-Policy"] = "camera=(), geolocation=(), payment=()";
    return next();
});
app.UseResponseCompression();
app.UseBlazorFrameworkFiles();
// .webmanifest is not in every ASP.NET Core content-type table, and a manifest served as
// application/octet-stream is ignored by the browser without an error anyone would notice — the app
// simply stops being installable. Mapped explicitly rather than left to the default provider.
var contentTypes = new FileExtensionContentTypeProvider();
contentTypes.Mappings[".webmanifest"] = "application/manifest+json";

app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypes,
    OnPrepareResponse = served =>
    {
        // The app's own scripts and styles carry no fingerprint in their URL, so a browser left to its
        // own heuristics will keep serving a copy from before the last deploy. That is how a page ends
        // up calling into a JS module that no longer matches the C# beside it, and the symptom is an
        // exported function the page swears does not exist. "no-cache" still lets the browser store
        // the file; it just has to revalidate first, so an unchanged one costs a 304 and nothing more.
        // The fingerprinted framework files come through UseBlazorFrameworkFiles and are not touched.
        var name = served.File.Name;
        if (name.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
        {
            served.Context.Response.Headers.CacheControl = "no-cache";
        }
    },
});

app.UseLegacySessionCookie();
app.UseAuthentication();
app.UseAuthorization();
// Partitioned by client IP (see PoRateLimits); placed after auth so unauthenticated noise is rejected first.
app.UseRateLimiter();

// The API reference is a development aid; Production does not advertise its surface.
if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Test"))
{
    app.MapOpenApi();
    app.MapScalarApiReference(); // serves /scalar
}
// Liveness runs no checks (is the process serving requests at all); readiness runs them all.
// Replaced this app's bespoke liveness payload with the shared one: three apps each
// answered /health/live in a different shape, so nothing could poll them uniformly.
app.MapPoLiveness();
app.MapHealthChecks("/health/ready");
app.MapDiagnostics();

app.MapAuth();
app.MapAnalysis();
app.MapResumableUploads();
app.MapLibrary();
app.MapSoundSearch();
app.MapWebRuntime();
app.MapModalMelodies();
app.MapMidiExport();
app.MapSongStats();
app.MapChordShapes();
app.MapChordJams();
app.MapVoiceProfile();
app.MapVoiceSkill();
app.MapSongStructure();
app.MapSongLoop();
app.MapPush();
app.MapAccount();
app.MapHub<AnalysisHub>("/hubs/analysis");

// The share target's fallback. Normally the service worker answers this POST and never lets it
// reach the server; this exists for the case where it is not controlling the page yet — a first
// visit, or a browser that dropped the registration. Redirecting is the honest response: the file is
// not recoverable here, but the user lands in the app rather than on a blank 200.
app.MapPost("/share-target", () => Results.Redirect("/"))
    .DisableAntiforgery()
    .ExcludeFromDescription();

app.MapFallbackToFile("index.html");

app.Run();

public partial class Program;
