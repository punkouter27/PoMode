using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using PoMode.Api.Audio;
using PoMode.Api.Features.Analysis;
using PoMode.Api.Features.Auth;
using PoMode.Api.Platform;
using PoMode.Shared.Analysis;
using PoMode.Shared.Serialization;

namespace PoMode.Api.Features.VoiceSkill;

public static class VoiceSkillEndpoints
{
    /// <summary>A 5-note slow hum take is ~8–10 s of mono WAV (~850 KB); 10 MB leaves generous headroom.</summary>
    private const long MaxRecordingBytes = 10L * 1024 * 1024;

    public static IEndpointRouteBuilder MapVoiceSkill(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/voice-skill")
            .WithTags("VoiceSkill");

        group.MapGet("/challenge", (
            [FromQuery] VoiceSkillRange? range,
            [FromQuery] VoiceSkillDifficulty? difficulty,
            [FromQuery] int? seed) =>
        {
            var challenge = VoiceSkillGenerator.Generate(
                range ?? VoiceSkillRange.Medium,
                difficulty ?? VoiceSkillDifficulty.Easy,
                seed);
            return TypedResults.Ok(challenge);
        })
        .WithName("GetVoiceSkillChallenge")
        .WithSummary("Generates a slow 5-note vocal skill test phrase with varied half/whole rhythms.");

        group.MapGet("/history", async Task<Ok<VoiceSkillHistoryDto>> (
            HttpContext context,
            VoiceSkillHistoryStore history,
            CancellationToken ct) =>
        {
            var owner = PoUser.IdOf(context.User);
            return TypedResults.Ok(owner is null
                ? new VoiceSkillHistoryDto(0, null, null, null, [])
                : await history.GetHistoryAsync(owner, ct));
        })
        .RequireAuthorization()
        .WithName("GetVoiceSkillHistory")
        .WithSummary("Returns the caller's saved voice skill test history and personal bests.");

        group.MapPost("/evaluate", async Task<Results<Ok<VoiceSkillResultDto>, BadRequest<string>>> (
            HttpRequest request,
            VoiceSkillHistoryStore history,
            CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
            {
                return TypedResults.BadRequest("Expected a multipart form upload.");
            }

            IFormCollection form;
            try
            {
                form = await request.ReadFormAsync(ct);
            }
            catch (InvalidDataException)
            {
                return TypedResults.BadRequest("No recording uploaded.");
            }

            var file = form.Files.Count > 0 ? form.Files[0] : null;
            if (file is null || file.Length == 0)
            {
                return TypedResults.BadRequest("No recording uploaded.");
            }
            if (file.Length > MaxRecordingBytes)
            {
                return TypedResults.BadRequest("The recording is too large for a 5-note test.");
            }

            if (await AudioFormatValidator.ValidateAsync(file, ct) is { } rejection)
            {
                return TypedResults.BadRequest(rejection switch
                {
                    UploadRejection.TooLarge => "The recording exceeds the size limit.",
                    UploadRejection.UnsupportedFormat or UploadRejection.CannotConvert => "The recording must be .wav or .mp3 audio.",
                    _ => "The recording could not be read.",
                });
            }

            var targetsJson = form["targets"].ToString();
            if (string.IsNullOrWhiteSpace(targetsJson))
            {
                return TypedResults.BadRequest("Missing target notes for evaluation.");
            }

            List<VoiceSkillTargetNote>? targets;
            try
            {
                targets = JsonSerializer.Deserialize(targetsJson, PoModeJsonContext.Default.ListVoiceSkillTargetNote);
            }
            catch (JsonException)
            {
                return TypedResults.BadRequest("Target notes payload was malformed.");
            }

            if (targets is null || targets.Count is < 1 or > 12)
            {
                return TypedResults.BadRequest("Expected between 1 and 12 target notes.");
            }

            foreach (var note in targets)
            {
                if (note.MidiPitch is < 24 or > 108 || !double.IsFinite(note.StartSec) || note.StartSec < 0
                    || !double.IsFinite(note.DurationSec) || note.DurationSec <= 0.05 || note.DurationSec > 10.0)
                {
                    return TypedResults.BadRequest("One or more target notes have invalid pitch or timing.");
                }
            }

            var difficulty = Enum.TryParse<VoiceSkillDifficulty>(form["difficulty"].ToString(), ignoreCase: true, out var parsedDiff)
                ? parsedDiff
                : VoiceSkillDifficulty.Easy;
            var range = Enum.TryParse<VoiceSkillRange>(form["range"].ToString(), ignoreCase: true, out var parsedRange)
                ? parsedRange
                : VoiceSkillRange.Medium;

            var tempPath = Path.Combine(Path.GetTempPath(), $"pomode-vskill-{Guid.NewGuid():N}.wav");
            try
            {
                await using (var dest = File.Create(tempPath))
                {
                    await file.CopyToAsync(dest, ct);
                }

                var audio = AudioDecoder.Decode(tempPath);
                var result = await Task.Run(() => VoiceSkillEvaluator.Evaluate(audio, targets), ct);

                // Persist every attempt where singing was actually heard under the caller's initials.
                if (result.NotesHit > 0 && PoUser.IdOf(request.HttpContext.User) is { } owner)
                {
                    await history.RecordAsync(owner, difficulty, range, result, ct);
                }

                return TypedResults.Ok(result);
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or FormatException)
            {
                return TypedResults.BadRequest("Could not decode the uploaded audio recording.");
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Best-effort cleanup of temp file.
                }
            }
        })
        .RequireAuthorization()
        .RequireRateLimiting(PoRateLimits.UploadPolicy)
        .WithMetadata(new RequestSizeLimitAttribute(MaxRecordingBytes))
        .DisableAntiforgery()
        .WithName("EvaluateVoiceSkill")
        .WithSummary("Judges a hummed recording against the 5 slow target notes for pitch accuracy and timing, saving the score under the user's initials.");

        return app;
    }
}
