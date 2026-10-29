using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

// The browser app calls this API. CORS is not authentication; verification decisions
// are enforced below using FaceTec's server response, not a browser-supplied pass flag.
builder.Services.AddCors(options =>
{
    options.AddPolicy("BrowserClients", policy =>
    {
        policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod();
    });
});

builder.Services.AddHttpClient("FaceTec", client =>
{
    client.Timeout = TimeSpan.FromMinutes(2);
});

var app = builder.Build();
app.UseCors("BrowserClients");

// These stores are in memory for this demo. Render restarts clear outstanding attempts/codes.
var attempts = new ConcurrentDictionary<string, LivenessAttempt>(StringComparer.Ordinal);
var verifications = new ConcurrentDictionary<string, Verification>(StringComparer.Ordinal);

app.MapGet("/", () => Results.Ok(new { status = "API is running" }));

// Person A starts an attempt before FaceTec opens. Render creates the attempt ID.
app.MapPost("/startVerificationAttempt", () =>
{
    RemoveExpiredEntries(attempts, verifications);

    var attemptId = Guid.NewGuid().ToString("N");
    var attempt = new LivenessAttempt
    {
        AttemptId = attemptId,
        ExpiresAt = DateTime.UtcNow.AddMinutes(10)
    };
    attempts[attemptId] = attempt;

    return Results.Ok(new
    {
        attemptId = attempt.AttemptId,
        expiresAt = attempt.ExpiresAt
    });
});

// Proxy FaceTec Browser SDK request blobs through Render, rather than letting the
// browser call FaceTec's Testing API directly. Only the server records livenessProven.
app.MapPost("/facetec/process-request", async (
    HttpContext context,
    FaceTecProcessRequest request,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.RequestBlob))
    {
        return Results.BadRequest(new { message = "FaceTec requestBlob is required." });
    }

    LivenessAttempt? attempt = null;
    if (!string.IsNullOrWhiteSpace(request.AttemptId))
    {
        if (!attempts.TryGetValue(request.AttemptId, out attempt) || attempt.ExpiresAt <= DateTime.UtcNow)
        {
            return Results.BadRequest(new { message = "This verification attempt is missing or expired. Press Verify to start again." });
        }
    }

    var deviceKey = configuration["FACETEC_DEVICE_KEY"];
    if (string.IsNullOrWhiteSpace(deviceKey))
    {
        return Results.Problem(
            title: "FaceTec server configuration is missing",
            detail: "Set the FACETEC_DEVICE_KEY environment variable on the Render API service.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var testingApiHeader = context.Request.Headers["X-Testing-API-Header"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(testingApiHeader))
    {
        return Results.BadRequest(new { message = "FaceTec Testing API header is missing. Refresh the page and try again." });
    }

    // Defaults to FaceTec's Testing API for this demo. A production integration should
    // use the FaceTec endpoint and credentials assigned for the customer-managed setup.
    var faceTecEndpoint = configuration["FACETEC_API_ENDPOINT"]
        ?? "https://api.facetec.com/api/v4/biometrics/process-request";

    using var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, faceTecEndpoint);
    upstreamRequest.Headers.TryAddWithoutValidation("X-Device-Key", deviceKey);
    upstreamRequest.Headers.TryAddWithoutValidation("X-Testing-API-Header", testingApiHeader);
    upstreamRequest.Content = new StringContent(
        JsonSerializer.Serialize(new { requestBlob = request.RequestBlob }),
        Encoding.UTF8,
        "application/json");

    HttpResponseMessage upstreamResponse;
    string responseBody;
    try
    {
        var client = httpClientFactory.CreateClient("FaceTec");
        upstreamResponse = await client.SendAsync(upstreamRequest, cancellationToken);
        using (upstreamResponse)
        {
            responseBody = await upstreamResponse.Content.ReadAsStringAsync(cancellationToken);
            if (!upstreamResponse.IsSuccessStatusCode)
            {
                // Do not log biometric request/response contents. Return a generic error to the browser.
                return Results.Json(
                    new { message = "FaceTec could not process the session request. Please try again." },
                    statusCode: StatusCodes.Status502BadGateway);
            }
        }
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Results.Json(new { message = "The FaceTec request timed out. Please try again." }, statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (HttpRequestException)
    {
        return Results.Json(new { message = "Could not contact the FaceTec service. Please try again." }, statusCode: StatusCodes.Status502BadGateway);
    }

    // FaceTec's server response may include result.livenessProven. Only this server-side
    // response is trusted; client-supplied success flags are never accepted.
    if (attempt is not null)
    {
        try
        {
            using var json = JsonDocument.Parse(responseBody);
            if (json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty("result", out var result) &&
                result.ValueKind == JsonValueKind.Object &&
                result.TryGetProperty("livenessProven", out var livenessProven) &&
                (livenessProven.ValueKind == JsonValueKind.True || livenessProven.ValueKind == JsonValueKind.False))
            {
                lock (attempt.SyncRoot)
                {
                    if (!attempt.CodeCreated && attempt.ExpiresAt > DateTime.UtcNow)
                    {
                        attempt.LivenessVerdictReceived = true;
                        attempt.LivenessProven = livenessProven.GetBoolean();
                    }
                }
            }
        }
        catch (JsonException)
        {
            return Results.Json(new { message = "FaceTec returned an unreadable response." }, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    // Return FaceTec's response exactly as the Browser SDK expects it, including responseBlob.
    return Results.Content(responseBody, "application/json", Encoding.UTF8, StatusCodes.Status200OK);
});

// This endpoint requires an attempt which FaceTec's server has marked as livenessProven.
// Calling /createVerification directly is no longer enough to get a code.
app.MapPost("/createVerification", (CreateVerificationRequest request) =>
{
    RemoveExpiredEntries(attempts, verifications);

    if (string.IsNullOrWhiteSpace(request.AttemptId) || !attempts.TryGetValue(request.AttemptId, out var attempt))
    {
        return Results.BadRequest(new
        {
            valid = false,
            message = "Verification attempt not found or expired. Please complete FaceTec liveness first."
        });
    }

    lock (attempt.SyncRoot)
    {
        if (attempt.ExpiresAt <= DateTime.UtcNow)
        {
            attempts.TryRemove(request.AttemptId, out _);
            return Results.BadRequest(new { valid = false, message = "Verification attempt expired. Please try again." });
        }

        if (attempt.CodeCreated)
        {
            return Results.Conflict(new { valid = false, message = "A code has already been created for this attempt." });
        }

        if (!attempt.LivenessVerdictReceived || !attempt.LivenessProven)
        {
            return Results.BadRequest(new
            {
                valid = false,
                message = "FaceTec has not confirmed a successful liveness check. No code was created. Please try again."
            });
        }

        string code;
        Verification verification;
        do
        {
            code = RandomNumberGenerator.GetInt32(100000, 1000000).ToString();
            verification = new Verification
            {
                Code = code,
                ExpiresAt = DateTime.UtcNow.AddMinutes(5)
            };
        }
        while (!verifications.TryAdd(code, verification));

        attempt.CodeCreated = true;

        return Results.Ok(new
        {
            verification.Code,
            verification.ExpiresAt
        });
    }
});

app.MapPost("/checkCode", (CheckRequest request) =>
{
    RemoveExpiredEntries(attempts, verifications);

    var code = (request.Code ?? string.Empty).Trim();
    if (!verifications.TryGetValue(code, out var verification))
    {
        return Results.Ok(new { valid = false, message = "Code not found, expired, or already used." });
    }

    lock (verification.SyncRoot)
    {
        if (verification.ExpiresAt <= DateTime.UtcNow || verification.Verified)
        {
            verifications.TryRemove(code, out _);
            return Results.Ok(new { valid = false, message = "Code not found, expired, or already used." });
        }

        verification.Verified = true;
        verifications.TryRemove(code, out _); // A verification code is one-time use.
        return Results.Ok(new { valid = true });
    }
});

app.Run();

static void RemoveExpiredEntries(
    ConcurrentDictionary<string, LivenessAttempt> attempts,
    ConcurrentDictionary<string, Verification> verifications)
{
    var now = DateTime.UtcNow;
    foreach (var entry in attempts)
    {
        if (entry.Value.ExpiresAt <= now)
            attempts.TryRemove(entry.Key, out _);
    }
    foreach (var entry in verifications)
    {
        if (entry.Value.ExpiresAt <= now)
            verifications.TryRemove(entry.Key, out _);
    }
}

record FaceTecProcessRequest(string RequestBlob, string? AttemptId);
record CreateVerificationRequest(string AttemptId);
record CheckRequest(string? Code);

sealed class LivenessAttempt
{
    public string AttemptId { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    public bool LivenessVerdictReceived { get; set; }
    public bool LivenessProven { get; set; }
    public bool CodeCreated { get; set; }
    public object SyncRoot { get; } = new();
}

sealed class Verification
{
    public string Code { get; set; } = string.Empty;
    public bool Verified { get; set; }
    public DateTime ExpiresAt { get; set; }
    public object SyncRoot { get; } = new();
}
