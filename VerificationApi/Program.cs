using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 3 * 1024 * 1024);
builder.Services.AddCors(options =>
{
    options.AddPolicy("GenuMe", policy =>
    {
        var origin = builder.Configuration["GENU_ALLOWED_ORIGIN"];
        if (!string.IsNullOrWhiteSpace(origin)) policy.WithOrigins(origin.TrimEnd('/'));
        policy.AllowAnyHeader().AllowAnyMethod();
    });
});
builder.Services.AddHttpClient("Didit", client => client.Timeout = TimeSpan.FromSeconds(45));

var app = builder.Build();
app.UseCors("GenuMe");

// Demo state is held in memory and is cleared when the Render service restarts.
var attempts = new ConcurrentDictionary<string, DiditAttempt>(StringComparer.Ordinal);
var verifications = new ConcurrentDictionary<string, Verification>(StringComparer.Ordinal);

app.MapGet("/", () => Results.Ok(new { status = "API is running" }));

app.MapPost("/didit/session", async (
    HttpRequest request,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    CancellationToken cancellationToken) =>
{
    RemoveExpiredEntries(attempts, verifications);
    var apiKey = configuration["DIDIT_API_KEY"];
    var workflowId = configuration["DIDIT_WORKFLOW_ID"];
    var callbackBase = configuration["DIDIT_CALLBACK_URL"];
    if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(workflowId) || string.IsNullOrWhiteSpace(callbackBase))
        return Results.Problem(title: "Didit Sandbox is not configured", detail: "Set DIDIT_API_KEY, DIDIT_WORKFLOW_ID, and DIDIT_CALLBACK_URL on the VerificationApi Render service.", statusCode: StatusCodes.Status503ServiceUnavailable);
    if (!Uri.TryCreate(callbackBase, UriKind.Absolute, out var callbackUri) || callbackUri.Scheme != Uri.UriSchemeHttps)
        return Results.Problem(title: "Didit callback configuration is invalid", statusCode: StatusCodes.Status503ServiceUnavailable);
    if (!request.HasFormContentType) return Results.BadRequest(new { message = "Upload a photo to start verification." });

    IFormCollection form;
    try { form = await request.ReadFormAsync(cancellationToken); }
    catch (InvalidDataException) { return Results.BadRequest(new { message = "The photo upload is too large or invalid." }); }
    var photo = form.Files.GetFile("photo");
    if (photo is null || photo.Length == 0 || photo.Length > 2 * 1024 * 1024)
        return Results.BadRequest(new { message = "Choose a photo no larger than 2 MB." });
    if (photo.ContentType is not ("image/jpeg" or "image/png" or "image/webp"))
        return Results.BadRequest(new { message = "Choose a JPG, PNG, or WebP photo." });
    if (!string.Equals(form["biometricConsent"], "true", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { message = "Consent is required before the photo is sent for face matching." });

    byte[] photoBytes;
    await using (var stream = new MemoryStream())
    {
        await photo.CopyToAsync(stream, cancellationToken);
        photoBytes = stream.ToArray();
    }

    var attemptId = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    var callbackBuilder = new UriBuilder(callbackUri);
    var existingQuery = callbackBuilder.Query.TrimStart('?');
    callbackBuilder.Query = string.IsNullOrEmpty(existingQuery)
        ? "attemptId=" + Uri.EscapeDataString(attemptId)
        : existingQuery + "&attemptId=" + Uri.EscapeDataString(attemptId);
    var sessionRequest = new
    {
        workflow_id = workflowId,
        portrait_image = Convert.ToBase64String(photoBytes),
        vendor_data = attemptId,
        callback = callbackBuilder.Uri.ToString(),
        language = "en",
        biometric_consent = new { given_at = DateTime.UtcNow, text_version = "genu-face-check-v1" }
    };

    using var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, "https://verification.didit.me/v3/session/");
    upstreamRequest.Headers.TryAddWithoutValidation("x-api-key", apiKey);
    upstreamRequest.Content = new StringContent(JsonSerializer.Serialize(sessionRequest), Encoding.UTF8, "application/json");
    try
    {
        var client = httpClientFactory.CreateClient("Didit");
        using var response = await client.SendAsync(upstreamRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var providerBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var providerDetail = string.Empty;
            try
            {
                using var errorJson = JsonDocument.Parse(providerBody);
                if (errorJson.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (errorJson.RootElement.TryGetProperty("detail", out var detailNode) && detailNode.ValueKind == JsonValueKind.String)
                        providerDetail = detailNode.GetString() ?? string.Empty;
                    else if (errorJson.RootElement.TryGetProperty("message", out var messageNode) && messageNode.ValueKind == JsonValueKind.String)
                        providerDetail = messageNode.GetString() ?? string.Empty;
                }
            }
            catch (JsonException) { }
            if (providerDetail.Length > 400) providerDetail = providerDetail[..400];
            if (string.IsNullOrWhiteSpace(providerDetail)) providerDetail = "Didit returned no error details.";
            return Results.Json(new { message = $"Didit rejected session creation (HTTP {(int)response.StatusCode}). {providerDetail}" }, statusCode: StatusCodes.Status502BadGateway);
        }
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!json.RootElement.TryGetProperty("session_id", out var sessionIdNode) ||
            !json.RootElement.TryGetProperty("url", out var urlNode) ||
            string.IsNullOrWhiteSpace(sessionIdNode.GetString()) ||
            !Uri.TryCreate(urlNode.GetString(), UriKind.Absolute, out var hostedUrl) || hostedUrl.Scheme != Uri.UriSchemeHttps)
            return Results.Json(new { message = "Didit returned an invalid session response." }, statusCode: StatusCodes.Status502BadGateway);
        attempts[attemptId] = new DiditAttempt { SessionId = sessionIdNode.GetString()!, ExpiresAt = DateTime.UtcNow.AddHours(1) };
        return Results.Ok(new { attemptId, url = hostedUrl.ToString() });
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Json(new { message = "Starting the Didit check timed out. Please try again." }, statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { message = "Could not contact Didit. Please try again." }, statusCode: StatusCodes.Status502BadGateway);
    }
    catch (JsonException)
    {
        return Results.Json(new { message = "Didit returned an unreadable session response." }, statusCode: StatusCodes.Status502BadGateway);
    }
});

app.MapPost("/didit/complete", async (
    DiditCompleteRequest request,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    CancellationToken cancellationToken) =>
{
    RemoveExpiredEntries(attempts, verifications);
    if (string.IsNullOrWhiteSpace(request.AttemptId) || !attempts.TryGetValue(request.AttemptId, out var attempt))
        return Results.BadRequest(new { message = "This verification session is missing or expired. Please start again." });
    if (attempt.ExpiresAt <= DateTime.UtcNow)
    {
        attempts.TryRemove(request.AttemptId, out _);
        return Results.BadRequest(new { message = "This verification session expired. Please start again." });
    }
    await attempt.Gate.WaitAsync(cancellationToken);
    try
    {
        if (attempt.SessionDeleted)
        {
            if (attempt.DecisionStatus == "Approved" && attempt.Code is not null && attempt.CodeExpiresAt > DateTime.UtcNow)
                return Results.Ok(new { status = "Approved", code = attempt.Code, expiresAt = attempt.CodeExpiresAt, deletionPending = false });
            return Results.Ok(new { status = attempt.DecisionStatus, code = (string?)null, deletionPending = false });
        }

        var apiKey = configuration["DIDIT_API_KEY"];
        if (string.IsNullOrWhiteSpace(apiKey))
            return Results.Problem(title: "Didit server configuration is missing", statusCode: StatusCodes.Status503ServiceUnavailable);

        var client = httpClientFactory.CreateClient("Didit");
        if (attempt.DecisionStatus is null)
        {
            using var decisionRequest = new HttpRequestMessage(HttpMethod.Get, $"https://verification.didit.me/v3/session/{Uri.EscapeDataString(attempt.SessionId)}/decision/");
            decisionRequest.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            using var decisionResponse = await client.SendAsync(decisionRequest, cancellationToken);
            if (!decisionResponse.IsSuccessStatusCode)
                return Results.Json(new { message = "The verification server could not retrieve the Didit result." }, statusCode: StatusCodes.Status502BadGateway);
            using var decisionJson = JsonDocument.Parse(await decisionResponse.Content.ReadAsStringAsync(cancellationToken));
            var returnedStatus = decisionJson.RootElement.TryGetProperty("status", out var statusNode) ? statusNode.GetString() : null;
            if (string.Equals(returnedStatus, "Approved", StringComparison.OrdinalIgnoreCase))
                attempt.DecisionStatus = "Approved";
            else if (string.Equals(returnedStatus, "Declined", StringComparison.OrdinalIgnoreCase))
                attempt.DecisionStatus = "Declined";
            else
                return Results.Json(new { status = returnedStatus ?? "In Progress", code = (string?)null, deletionPending = false }, statusCode: StatusCodes.Status202Accepted);
        }

        using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, $"https://verification.didit.me/v3/session/{Uri.EscapeDataString(attempt.SessionId)}/delete/");
        deleteRequest.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        deleteRequest.Content = new StringContent(JsonSerializer.Serialize(new { deletion_instruction = "privacy_erasure" }), Encoding.UTF8, "application/json");
        using var deleteResponse = await client.SendAsync(deleteRequest, cancellationToken);
        if (!deleteResponse.IsSuccessStatusCode && deleteResponse.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            app.Logger.LogWarning("Didit session deletion did not complete (HTTP {StatusCode}) for attempt {AttemptId}.", (int)deleteResponse.StatusCode, request.AttemptId);
            return Results.Json(new { status = attempt.DecisionStatus, code = (string?)null, deletionPending = true }, statusCode: StatusCodes.Status202Accepted);
        }

        app.Logger.LogInformation("Didit session deletion completed for attempt {AttemptId} with HTTP {StatusCode}.", request.AttemptId, (int)deleteResponse.StatusCode);
        attempt.SessionDeleted = true;
        attempt.SessionId = string.Empty;
        if (attempt.DecisionStatus == "Declined")
            return Results.Ok(new { status = "Declined", code = (string?)null, deletionPending = false });

        if (attempt.Code is null || attempt.CodeExpiresAt <= DateTime.UtcNow)
        {
            string code;
            Verification verification;
            do
            {
                code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
                verification = new Verification { Code = code, ExpiresAt = DateTime.UtcNow.AddMinutes(5) };
            }
            while (!verifications.TryAdd(code, verification));
            attempt.Code = code;
            attempt.CodeExpiresAt = verification.ExpiresAt;
        }
        return Results.Ok(new { status = "Approved", code = attempt.Code, expiresAt = attempt.CodeExpiresAt, deletionPending = false });
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        if (attempt.DecisionStatus is "Approved" or "Declined")
            return Results.Json(new { status = attempt.DecisionStatus, code = (string?)null, deletionPending = true }, statusCode: StatusCodes.Status202Accepted);
        return Results.Json(new { message = "Checking the Didit result timed out. Please try again." }, statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (HttpRequestException)
    {
        if (attempt.DecisionStatus is "Approved" or "Declined")
            return Results.Json(new { status = attempt.DecisionStatus, code = (string?)null, deletionPending = true }, statusCode: StatusCodes.Status202Accepted);
        return Results.Json(new { message = "Could not contact Didit to check the result." }, statusCode: StatusCodes.Status502BadGateway);
    }
    catch (JsonException)
    {
        return Results.Json(new { message = "Didit returned an unreadable decision." }, statusCode: StatusCodes.Status502BadGateway);
    }
    finally { attempt.Gate.Release(); }
});

app.MapPost("/checkCode", (CheckRequest request) =>
{
    RemoveExpiredEntries(attempts, verifications);
    var code = (request.Code ?? string.Empty).Trim();
    if (!verifications.TryGetValue(code, out var verification))
        return Results.Ok(new { valid = false, message = "Code not found, expired, or already used." });
    lock (verification.SyncRoot)
    {
        if (verification.ExpiresAt <= DateTime.UtcNow || verification.Verified)
        {
            verifications.TryRemove(code, out _);
            return Results.Ok(new { valid = false, message = "Code not found, expired, or already used." });
        }
        verification.Verified = true;
        verifications.TryRemove(code, out _);
        return Results.Ok(new { valid = true });
    }
});

app.Run();

static void RemoveExpiredEntries(ConcurrentDictionary<string, DiditAttempt> attempts, ConcurrentDictionary<string, Verification> verifications)
{
    var now = DateTime.UtcNow;
    foreach (var entry in attempts)
        if (entry.Value.ExpiresAt <= now) attempts.TryRemove(entry.Key, out _);
    foreach (var entry in verifications)
        if (entry.Value.ExpiresAt <= now) verifications.TryRemove(entry.Key, out _);
}

record DiditCompleteRequest(string AttemptId);
record CheckRequest(string? Code);

sealed class DiditAttempt
{
    public string SessionId { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    public string? Code { get; set; }
    public DateTime CodeExpiresAt { get; set; }
    public string? DecisionStatus { get; set; }
    public bool SessionDeleted { get; set; }
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

sealed class Verification
{
    public string Code { get; set; } = string.Empty;
    public bool Verified { get; set; }
    public DateTime ExpiresAt { get; set; }
    public object SyncRoot { get; } = new();
}

