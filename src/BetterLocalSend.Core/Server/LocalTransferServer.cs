using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BetterLocalSend.Core.Models;
using BetterLocalSend.Core.Security;
using BetterLocalSend.Core.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace BetterLocalSend.Core.Server;

/// <summary>
/// Embedded Kestrel HTTPS server handling both P2P chunked transfers and the Web/QR Share UI.
/// </summary>
public sealed partial class LocalTransferServer : IAsyncDisposable
{
    private const int MaxChunkSizeBytes = 64 * 1024 * 1024;
    private const int HashBufferSize = 128 * 1024;
    private const string WebTokenCookieName = "bls_token";
    private const string WebAuthCookieName = "bls_auth";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdentifierRegex();

    private readonly SettingsService _settingsService;
    private readonly CertificateService _certificateService;
    private readonly ConcurrentDictionary<string, TransferSessionState> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WebAuthSession> _webAuthTokens = new(StringComparer.Ordinal);
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _destinationMoveLock = new();

    private WebApplication? _app;

    public LocalTransferServer(SettingsService settingsService, CertificateService certificateService)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _certificateService = certificateService ?? throw new ArgumentNullException(nameof(certificateService));
    }

    private sealed record WebAuthSession(string PinSnapshot, DateTimeOffset CreatedAt);
    private sealed record WebSharedFileItem(string Id, string RelativePath, string FullPath, long Size);
    private sealed record WebAuthRequest(string? Pin);

    public int BoundPort { get; private set; }
    public bool IsRunning => _app is not null;
    public WebShareConfig WebShare { get; } = new();

    public Func<IncomingTransferRequest, CancellationToken, Task<IncomingTransferDecision>>? OnIncomingTransferApprovalAsync { get; set; }

    public event Action<TransferSessionState>? SessionUpdated;
    public event Action<TransferHistoryItem>? TransferCompleted;

    public async Task StartAsync(int? portOverride = null, IPAddress? listenAddress = null, CancellationToken cancellationToken = default)
    {
        WebApplication app;
        lock (_lifecycleLock)
        {
            if (_app is not null)
            {
                return;
            }

            int port = portOverride ?? _settingsService.Current.Port;
            IPAddress bindAddress = listenAddress ?? IPAddress.Any;

            WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = []
            });

            builder.Logging.ClearProviders();
            builder.Logging.SetMinimumLevel(LogLevel.Warning);

            builder.Services.Configure<FormOptions>(options =>
            {
                options.MultipartBodyLengthLimit = long.MaxValue;
                options.ValueLengthLimit = int.MaxValue;
                options.MultipartHeadersLengthLimit = 64 * 1024;
            });

            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Limits.MaxRequestBodySize = null;
                kestrel.Listen(bindAddress, port, listenOptions =>
                {
                    listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                    listenOptions.UseHttps(_certificateService.Certificate);
                });
            });

            app = builder.Build();
            MapEndpoints(app);
            _app = app;
        }

        try
        {
            await app.StartAsync(cancellationToken).ConfigureAwait(false);

            IServerAddressesFeature? addressesFeature = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>();

            string? firstAddress = addressesFeature?.Addresses.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(firstAddress) && Uri.TryCreate(firstAddress, UriKind.Absolute, out Uri? uri))
            {
                BoundPort = uri.Port;
            }
            else
            {
                BoundPort = portOverride ?? _settingsService.Current.Port;
            }
        }
        catch
        {
            lock (_lifecycleLock)
            {
                _app = null;
                BoundPort = 0;
            }

            try
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore cleanup failure after failed start.
            }

            throw;
        }
    }

    public async Task StopAsync()
    {
        WebApplication? app;
        lock (_lifecycleLock)
        {
            app = _app;
            _app = null;
            BoundPort = 0;
        }

        // Shutdown hook: cancel all active/paused/pending sessions, drain writes, close handles, delete unfinished .bls.part files.
        foreach (KeyValuePair<string, TransferSessionState> kvp in _sessions.ToArray())
        {
            if (_sessions.TryRemove(kvp.Key, out TransferSessionState? session))
            {
                try
                {
                    session.CancellationTokenSource.Cancel();
                    await session.DrainWritesAndCloseHandlesAsync(TransferSessionStatus.Cancelled).ConfigureAwait(false);
                    session.CleanupTempFiles();
                    SessionUpdated?.Invoke(session);
                }
                catch
                {
                    // Continue tearing down remaining sessions.
                }
                finally
                {
                    session.Dispose();
                }
            }
        }

        _webAuthTokens.Clear();

        if (app is not null)
        {
            try
            {
                await app.StopAsync().ConfigureAwait(false);
            }
            finally
            {
                await app.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private void MapEndpoints(WebApplication app)
    {
        // P2P Endpoints
        app.MapPost("/api/v1/transfer/init", (Delegate)HandleTransferInitAsync);
        app.MapPut("/api/v1/transfer/{sessionId}/files/{fileId}/chunks/{chunkIndex:int}", (Delegate)HandlePutChunkAsync);
        app.MapGet("/api/v1/transfer/{sessionId}/status", (Delegate)HandleGetStatus);
        app.MapPost("/api/v1/transfer/{sessionId}/complete", (Delegate)HandleCompleteTransferAsync);
        app.MapDelete("/api/v1/transfer/{sessionId}", (Delegate)HandleDeleteSessionAsync);

        // Web Share Endpoints
        app.MapGet("/", (Delegate)HandleWebHome);
        app.MapPost("/api/v1/web/auth", (Delegate)HandleWebAuthAsync);
        app.MapGet("/api/v1/web/files", (Delegate)HandleWebListFiles);
        app.MapGet("/api/v1/web/download/{fileId}", (Delegate)HandleWebDownloadFile);
        app.MapGet("/api/v1/web/download-zip", HandleWebDownloadZipAsync);
        app.MapPost("/api/v1/web/upload", (Delegate)HandleWebUploadAsync);
    }

    private async Task<IResult> HandleTransferInitAsync(HttpContext context)
    {
        TransferInitRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<TransferInitRequest>(JsonOptions, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (JsonException ex)
        {
            return Results.BadRequest(new TransferInitResponse(false, false, null, $"Malformed JSON payload: {ex.Message}", false));
        }

        if (request?.Manifest is null)
        {
            return Results.BadRequest(new TransferInitResponse(false, false, null, "Manifest is required.", false));
        }

        TransferManifest manifest = request.Manifest;

        string sessionId = string.IsNullOrWhiteSpace(manifest.SessionId)
            ? Guid.NewGuid().ToString("N")
            : manifest.SessionId.Trim();

        if (!SafeIdentifierRegex().IsMatch(sessionId))
        {
            return Results.BadRequest(new TransferInitResponse(false, false, null, "Invalid SessionId format.", false));
        }

        if (_sessions.ContainsKey(sessionId))
        {
            return Results.BadRequest(new TransferInitResponse(false, false, null, $"SessionId '{sessionId}' is already registered.", false));
        }

        manifest.SessionId = sessionId;

        if (manifest.ChunkSize <= 0 || manifest.ChunkSize > MaxChunkSizeBytes)
        {
            return Results.BadRequest(new TransferInitResponse(false, false, null, $"ChunkSize must be between 1 and {MaxChunkSizeBytes} bytes.", false));
        }

        if (manifest.Files is null || manifest.Files.Count == 0)
        {
            return Results.BadRequest(new TransferInitResponse(false, false, null, "Manifest must contain at least one file.", false));
        }

        var seenFileIds = new HashSet<string>(StringComparer.Ordinal);
        long computedTotalBytes = 0;

        foreach (FileEntry file in manifest.Files)
        {
            if (file is null)
            {
                return Results.BadRequest(new TransferInitResponse(false, false, null, "Manifest contains a null file entry.", false));
            }

            if (string.IsNullOrWhiteSpace(file.FileId) || !SafeIdentifierRegex().IsMatch(file.FileId))
            {
                return Results.BadRequest(new TransferInitResponse(false, false, null, $"Invalid FileId '{file.FileId}'.", false));
            }

            if (!seenFileIds.Add(file.FileId))
            {
                return Results.BadRequest(new TransferInitResponse(false, false, null, $"Duplicate FileId '{file.FileId}'.", false));
            }

            if (!FileEntry.TryValidateRelativePath(file.RelativePath, out string normalizedPath, out string? pathError))
            {
                return Results.BadRequest(new TransferInitResponse(false, false, null, pathError ?? "Invalid relative path.", false));
            }

            file.RelativePath = normalizedPath;

            if (file.Size < 0)
            {
                return Results.BadRequest(new TransferInitResponse(false, false, null, $"Negative file size for '{file.RelativePath}'.", false));
            }

            long expectedChunksLong = file.Size == 0
                ? 1
                : (file.Size + manifest.ChunkSize - 1) / manifest.ChunkSize;

            if (expectedChunksLong > int.MaxValue || file.TotalChunks != (int)expectedChunksLong)
            {
                return Results.BadRequest(new TransferInitResponse(
                    false,
                    false,
                    null,
                    $"Invalid TotalChunks for '{file.RelativePath}'. Expected {expectedChunksLong}, got {file.TotalChunks}.",
                    false));
            }

            checked
            {
                computedTotalBytes += file.Size;
            }
        }

        if (manifest.TotalBytes != computedTotalBytes)
        {
            return Results.BadRequest(new TransferInitResponse(
                false,
                false,
                null,
                $"Manifest TotalBytes ({manifest.TotalBytes}) does not match sum of file sizes ({computedTotalBytes}).",
                false));
        }

        bool isTrusted = _settingsService.IsDeviceTrusted(manifest.SenderDeviceId);
        bool requirePin = _settingsService.Current.RequirePin;

        if (!isTrusted)
        {
            // Unconditional server-side PIN check before invoking any UI approval prompt.
            if (requirePin && !_settingsService.VerifyPin(request.Pin))
            {
                return Results.Json(
                    new TransferInitResponse(false, true, null, "Invalid or missing PIN.", false),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            if (OnIncomingTransferApprovalAsync is not null)
            {
                string remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? string.Empty;
                var approvalRequest = new IncomingTransferRequest(
                    manifest,
                    remoteIp,
                    manifest.SenderFingerprint,
                    false,
                    requirePin,
                    request.Pin);

                IncomingTransferDecision decision = await OnIncomingTransferApprovalAsync(approvalRequest, context.RequestAborted)
                    .ConfigureAwait(false);

                if (!decision.Accepted)
                {
                    return Results.Json(
                        new TransferInitResponse(false, false, null, decision.RejectReason ?? "Transfer rejected.", false),
                        statusCode: StatusCodes.Status403Forbidden);
                }

                if (decision.TrustDevice && !string.IsNullOrWhiteSpace(manifest.SenderDeviceId))
                {
                    _settingsService.TrustDevice(manifest.SenderDeviceId, manifest.SenderAlias, manifest.SenderFingerprint);
                    isTrusted = true;
                }
            }
        }

        string downloadDir = _settingsService.Current.DownloadDirectory;
        Directory.CreateDirectory(downloadDir);

        var session = new TransferSessionState(manifest, downloadDir)
        {
            SessionId = sessionId,
            Status = TransferSessionStatus.Active,
            IsTrustedSender = isTrusted
        };

        foreach (FileEntry file in manifest.Files)
        {
            session.TempPartPaths[file.FileId] = Path.Combine(downloadDir, $".{sessionId}_{file.FileId}.bls.part");
        }

        if (!_sessions.TryAdd(sessionId, session))
        {
            session.Dispose();
            return Results.BadRequest(new TransferInitResponse(false, false, null, $"SessionId '{sessionId}' conflict.", false));
        }

        SessionUpdated?.Invoke(session);
        return Results.Ok(new TransferInitResponse(true, false, sessionId, null, isTrusted));
    }

    private async Task<IResult> HandlePutChunkAsync(
        HttpContext context,
        string sessionId,
        string fileId,
        int chunkIndex)
    {
        if (!_sessions.TryGetValue(sessionId, out TransferSessionState? session))
        {
            return Results.NotFound(new { error = "Transfer session not found." });
        }

        if (session.Status is not (TransferSessionStatus.Active or TransferSessionStatus.Paused))
        {
            return Results.Conflict(new { error = $"Session '{sessionId}' is in state '{session.Status}'." });
        }

        FileEntry? file = session.Manifest.Files.FirstOrDefault(f => string.Equals(f.FileId, fileId, StringComparison.Ordinal));
        if (file is null)
        {
            return Results.NotFound(new { error = $"FileId '{fileId}' not found in session." });
        }

        if (chunkIndex < 0 || chunkIndex >= file.TotalChunks)
        {
            return Results.BadRequest(new { error = $"ChunkIndex {chunkIndex} out of range [0..{file.TotalChunks - 1}]." });
        }

        if (!context.Request.Headers.TryGetValue("X-Chunk-Sha256", out var shaHeaderValues) ||
            string.IsNullOrWhiteSpace(shaHeaderValues.ToString()))
        {
            return Results.BadRequest(new { error = "Missing X-Chunk-Sha256 header." });
        }

        string expectedChunkSha256 = CertificateService.NormalizeFingerprint(shaHeaderValues.ToString());

        int expectedLength = file.Size == 0
            ? 0
            : chunkIndex < file.TotalChunks - 1
                ? session.Manifest.ChunkSize
                : (int)(file.Size - (long)chunkIndex * session.Manifest.ChunkSize);

        if (context.Request.ContentLength.HasValue && context.Request.ContentLength.Value != expectedLength)
        {
            return Results.BadRequest(new { error = $"Content-Length mismatch. Expected {expectedLength}, got {context.Request.ContentLength.Value}." });
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, expectedLength + 1));
        try
        {
            int totalRead = 0;
            while (totalRead <= expectedLength)
            {
                int read = await context.Request.Body
                    .ReadAsync(buffer.AsMemory(totalRead, expectedLength + 1 - totalRead), context.RequestAborted)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
            }

            if (totalRead != expectedLength)
            {
                return Results.BadRequest(new { error = $"Chunk byte length mismatch. Expected {expectedLength}, received {totalRead}." });
            }

            string actualSha256 = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, expectedLength)));
            if (!string.Equals(actualSha256, expectedChunkSha256, StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "Chunk SHA-256 verification failed." });
            }

            if (!session.TryBeginWriteLease())
            {
                return Results.Conflict(new { error = "Session is completing or cancelled." });
            }

            try
            {
                SafeFileHandle handle = GetOrOpenPartHandle(session, fileId);
                if (expectedLength > 0)
                {
                    long offset = (long)chunkIndex * session.Manifest.ChunkSize;
                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, expectedLength), offset, context.RequestAborted)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                session.EndWriteLease();
            }

            session.TryMarkChunkCompleted(fileId, chunkIndex, expectedLength);
            SessionUpdated?.Invoke(session);
            return Results.Ok(new { received = expectedLength });
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private IResult HandleGetStatus(string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out TransferSessionState? session))
        {
            return Results.NotFound(new { error = "Transfer session not found." });
        }

        var completed = new Dictionary<string, int[]>(session.Manifest.Files.Count, StringComparer.Ordinal);
        foreach (FileEntry file in session.Manifest.Files)
        {
            completed[file.FileId] = session.GetCompletedChunkIndices(file.FileId);
        }

        return Results.Ok(new TransferStatusResponse(
            session.SessionId,
            session.Status.ToString(),
            completed,
            session.BytesTransferred));
    }

    private async Task<IResult> HandleCompleteTransferAsync(HttpContext context, string sessionId)
    {
        if (!_sessions.TryGetValue(sessionId, out TransferSessionState? session))
        {
            return Results.NotFound(new TransferCompleteResponse(false, new(), "Transfer session not found."));
        }

        if (!session.TryBeginCompleting(out TransferSessionStatus currentStatus, out bool allChunksCompleted))
        {
            if (currentStatus is TransferSessionStatus.Active or TransferSessionStatus.Paused && !allChunksCompleted)
            {
                return Results.BadRequest(new TransferCompleteResponse(false, new(), "Not all chunks have been uploaded."));
            }

            return Results.Conflict(new TransferCompleteResponse(false, new(), $"Transfer session is already in state '{currentStatus}'."));
        }

        await session.DrainWritesAndCloseHandlesAsync().ConfigureAwait(false);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(HashBufferSize);
        try
        {
            // Verify full SHA-256 of every file before moving from .bls.part
            foreach (FileEntry file in session.Manifest.Files)
            {
                if (!session.TempPartPaths.TryGetValue(file.FileId, out string? partPath) || !File.Exists(partPath))
                {
                    FailAndCleanupSession(session, $"Missing temporary part file for '{file.RelativePath}'.");
                    return Results.BadRequest(new TransferCompleteResponse(false, new(), $"Missing temporary part file for '{file.RelativePath}'."));
                }

                string computedSha256;
                using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                await using (var fs = new FileStream(
                    partPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    HashBufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    if (fs.Length != file.Size)
                    {
                        string sizeError = $"File size mismatch for '{file.RelativePath}'. Expected {file.Size}, got {fs.Length}.";
                        FailAndCleanupSession(session, sizeError);
                        return Results.BadRequest(new TransferCompleteResponse(false, new(), sizeError));
                    }

                    int read;
                    while ((read = await fs.ReadAsync(buffer.AsMemory(0, HashBufferSize), context.RequestAborted).ConfigureAwait(false)) > 0)
                    {
                        hasher.AppendData(buffer.AsSpan(0, read));
                    }

                    computedSha256 = Convert.ToHexString(hasher.GetHashAndReset());
                }

                string expectedSha256 = CertificateService.NormalizeFingerprint(file.FullSha256);
                if (string.IsNullOrEmpty(expectedSha256) ||
                    !string.Equals(computedSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    string shaError = $"Full SHA-256 verification failed for '{file.RelativePath}'.";
                    FailAndCleanupSession(session, shaError);
                    return Results.BadRequest(new TransferCompleteResponse(false, new(), shaError));
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        string destRootFull = Path.GetFullPath(session.DestinationDirectory);
        if (!destRootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            destRootFull += Path.DirectorySeparatorChar;
        }

        var savedFiles = new Dictionary<string, string>(session.Manifest.Files.Count, StringComparer.Ordinal);
        try
        {
            lock (_destinationMoveLock)
            {
                foreach (FileEntry file in session.Manifest.Files)
                {
                    string partPath = session.TempPartPaths[file.FileId];
                    string osRelativePath = file.ToOsRelativePath();
                    string rawTarget = Path.Combine(destRootFull, osRelativePath);
                    string fullTarget = Path.GetFullPath(rawTarget);
                    if (!fullTarget.StartsWith(destRootFull, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Resolved target path escaped destination directory: '{file.RelativePath}'.");
                    }

                    string? parentDir = Path.GetDirectoryName(fullTarget);
                    if (!string.IsNullOrEmpty(parentDir))
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    string finalPath = FileCollisionResolver.Resolve(fullTarget);
                    File.Move(partPath, finalPath, overwrite: false);
                    session.FinalPaths[file.FileId] = finalPath;
                    savedFiles[file.FileId] = finalPath;
                }
            }
        }
        catch (Exception ex)
        {
            FailAndCleanupSession(session, ex.Message);
            return Results.BadRequest(new TransferCompleteResponse(false, new(), ex.Message));
        }

        session.Status = TransferSessionStatus.Completed;
        _sessions.TryRemove(sessionId, out _);
        SessionUpdated?.Invoke(session);

        string summaryPath = savedFiles.Count == 1
            ? savedFiles.Values.First()
            : session.DestinationDirectory;

        TransferCompleted?.Invoke(new TransferHistoryItem(
            session.SessionId,
            session.Manifest.SenderAlias,
            session.Manifest.SenderDeviceId,
            TransferDirection.Receiving,
            session.Manifest.Files.Count,
            session.Manifest.TotalBytes,
            DateTimeOffset.UtcNow,
            Sha256Verified: true,
            Succeeded: true,
            SummaryPath: summaryPath));

        session.Dispose();
        return Results.Ok(new TransferCompleteResponse(true, savedFiles));
    }

    private async Task<IResult> HandleDeleteSessionAsync(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out TransferSessionState? session))
        {
            try
            {
                session.CancellationTokenSource.Cancel();
                await session.DrainWritesAndCloseHandlesAsync(TransferSessionStatus.Cancelled).ConfigureAwait(false);
                session.CleanupTempFiles();
                SessionUpdated?.Invoke(session);
            }
            finally
            {
                session.Dispose();
            }
        }

        return Results.Ok(new { deleted = true });
    }

    // ==================== Web Share Endpoints ====================

    private IResult HandleWebHome(HttpContext context)
    {
        if (!TryValidateWebToken(context, out IResult? failure))
        {
            return failure!;
        }

        if (context.Request.Query.TryGetValue("token", out var queryToken) &&
            !string.IsNullOrWhiteSpace(queryToken))
        {
            context.Response.Cookies.Append(
                WebTokenCookieName,
                queryToken.ToString(),
                new CookieOptions
                {
                    HttpOnly = true,
                    Secure = true,
                    SameSite = SameSiteMode.Strict,
                    Path = "/"
                });
        }

        bool requiresPin = !string.IsNullOrEmpty(WebShare.Pin);
        string modeStr = WebShare.Mode.ToString();
        string aliasEscaped = WebUtility.HtmlEncode(_settingsService.Current.Alias);
        string html = BuildWebShareHtml(aliasEscaped, requiresPin, modeStr);

        return Results.Content(html, "text/html; charset=utf-8");
    }

    private async Task<IResult> HandleWebAuthAsync(HttpContext context)
    {
        if (!TryValidateWebToken(context, out IResult? failure))
        {
            return failure!;
        }

        WebAuthRequest? request = null;
        try
        {
            request = await context.Request.ReadFromJsonAsync<WebAuthRequest>(JsonOptions, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "Invalid JSON." });
        }

        string expectedPin = WebShare.Pin ?? string.Empty;
        if (!string.IsNullOrEmpty(expectedPin))
        {
            string providedPin = request?.Pin ?? string.Empty;
            if (!FixedTimeEqualsUtf8(providedPin, expectedPin))
            {
                return Results.Json(new { error = "Invalid PIN." }, statusCode: StatusCodes.Status401Unauthorized);
            }
        }

        string authToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _webAuthTokens[authToken] = new WebAuthSession(expectedPin, DateTimeOffset.UtcNow);

        context.Response.Cookies.Append(
            WebAuthCookieName,
            authToken,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Strict,
                Path = "/"
            });

        return Results.Ok(new { authToken });
    }

    private IResult HandleWebListFiles(HttpContext context)
    {
        if (!TryAuthorizeWebDataRequest(context, out IResult? failure))
        {
            return failure!;
        }

        if (WebShare.Mode == WebShareMode.Upload)
        {
            return Results.Ok(Array.Empty<object>());
        }

        List<WebSharedFileItem> items = BuildWebSharedFileList();
        var payload = items.Select(i => new { id = i.Id, relativePath = i.RelativePath, size = i.Size });
        return Results.Ok(payload);
    }

    private IResult HandleWebDownloadFile(HttpContext context, string fileId)
    {
        if (!TryAuthorizeWebDataRequest(context, out IResult? failure))
        {
            return failure!;
        }

        if (WebShare.Mode == WebShareMode.Upload)
        {
            return Results.Json(new { error = "Download is disabled in Upload-only mode." }, statusCode: StatusCodes.Status403Forbidden);
        }

        List<WebSharedFileItem> items = BuildWebSharedFileList();
        WebSharedFileItem? match = items.FirstOrDefault(i => string.Equals(i.Id, fileId, StringComparison.OrdinalIgnoreCase));
        if (match is null || !File.Exists(match.FullPath))
        {
            return Results.NotFound(new { error = "Shared file not found." });
        }

        return Results.File(
            match.FullPath,
            "application/octet-stream",
            Path.GetFileName(match.FullPath),
            enableRangeProcessing: true);
    }

    private async Task HandleWebDownloadZipAsync(HttpContext context)
    {
        if (!TryAuthorizeWebDataRequest(context, out IResult? failure))
        {
            await failure!.ExecuteAsync(context).ConfigureAwait(false);
            return;
        }

        if (WebShare.Mode == WebShareMode.Upload)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Download is disabled in Upload-only mode." }, context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        List<WebSharedFileItem> sharedSnapshot = BuildWebSharedFileList();
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/zip";
        context.Response.Headers.ContentDisposition = "attachment; filename=\"LocalDrop-Share.zip\"";

        var pipe = new Pipe();
        CancellationToken ct = context.RequestAborted;

        Task writerTask = Task.Run(async () =>
        {
            Exception? error = null;
            try
            {
                await using Stream pipeStream = pipe.Writer.AsStream();
                using (var archive = new ZipArchive(pipeStream, ZipArchiveMode.Create, leaveOpen: false))
                {
                    foreach (WebSharedFileItem item in sharedSnapshot)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!File.Exists(item.FullPath))
                        {
                            continue;
                        }

                        ZipArchiveEntry entry = archive.CreateEntry(item.RelativePath, CompressionLevel.Fastest);
                        await using Stream entryStream = entry.Open();
                        await using var fs = new FileStream(
                            item.FullPath,
                            FileMode.Open,
                            FileAccess.Read,
                            FileShare.Read,
                            81920,
                            FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await fs.CopyToAsync(entryStream, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                await pipe.Writer.CompleteAsync(error).ConfigureAwait(false);
            }
        }, CancellationToken.None);

        try
        {
            await pipe.Reader.CopyToAsync(context.Response.Body, ct).ConfigureAwait(false);
        }
        finally
        {
            await pipe.Reader.CompleteAsync().ConfigureAwait(false);
            await writerTask.ConfigureAwait(false);
        }
    }

    private async Task<IResult> HandleWebUploadAsync(HttpContext context)
    {
        if (!TryAuthorizeWebDataRequest(context, out IResult? failure))
        {
            return failure!;
        }

        if (WebShare.Mode == WebShareMode.Download)
        {
            return Results.Json(new { error = "Upload is disabled in Download-only mode." }, statusCode: StatusCodes.Status403Forbidden);
        }

        string inboxDir = string.IsNullOrWhiteSpace(WebShare.InboxDirectory)
            ? _settingsService.Current.DownloadDirectory
            : WebShare.InboxDirectory;
        Directory.CreateDirectory(inboxDir);

        string inboxRootFull = Path.GetFullPath(inboxDir);
        if (!inboxRootFull.EndsWith(Path.DirectorySeparatorChar))
        {
            inboxRootFull += Path.DirectorySeparatorChar;
        }

        string? headerFileName = context.Request.Headers.TryGetValue("X-File-Name", out var headerValues)
            ? headerValues.ToString()
            : null;
        string? decodedHeaderName = string.IsNullOrWhiteSpace(headerFileName)
            ? null
            : Uri.UnescapeDataString(headerFileName);

        var savedFiles = new List<string>();
        long totalUploadedBytes = 0;

        if (context.Request.HasFormContentType)
        {
            IFormCollection form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
            if (form.Files.Count == 0)
            {
                return Results.BadRequest(new { error = "No files provided in multipart form." });
            }

            foreach (IFormFile formFile in form.Files)
            {
                string rawName = form.Files.Count == 1 && !string.IsNullOrWhiteSpace(decodedHeaderName)
                    ? decodedHeaderName
                    : formFile.FileName;

                if (!FileEntry.TryValidateRelativePath(rawName, out string normalizedRel, out string? pathError))
                {
                    return Results.BadRequest(new { error = pathError ?? "Invalid upload filename." });
                }

                string partPath = Path.Combine(inboxDir, $".web_{Guid.NewGuid():N}.bls.part");
                try
                {
                    await using (var fs = new FileStream(
                        partPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        81920,
                        FileOptions.Asynchronous))
                    {
                        await formFile.CopyToAsync(fs, context.RequestAborted).ConfigureAwait(false);
                        totalUploadedBytes += fs.Length;
                    }

                    string finalPath = MoveWebPartToFinal(inboxRootFull, normalizedRel, partPath);
                    savedFiles.Add(finalPath);
                }
                catch
                {
                    TryDeleteFile(partPath);
                    throw;
                }
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(decodedHeaderName))
            {
                return Results.BadRequest(new { error = "Missing X-File-Name header for raw upload." });
            }

            if (!FileEntry.TryValidateRelativePath(decodedHeaderName, out string normalizedRel, out string? pathError))
            {
                return Results.BadRequest(new { error = pathError ?? "Invalid upload filename." });
            }

            string partPath = Path.Combine(inboxDir, $".web_{Guid.NewGuid():N}.bls.part");
            try
            {
                await using (var fs = new FileStream(
                    partPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    81920,
                    FileOptions.Asynchronous))
                {
                    await context.Request.Body.CopyToAsync(fs, context.RequestAborted).ConfigureAwait(false);
                    totalUploadedBytes += fs.Length;
                }

                string finalPath = MoveWebPartToFinal(inboxRootFull, normalizedRel, partPath);
                savedFiles.Add(finalPath);
            }
            catch
            {
                TryDeleteFile(partPath);
                throw;
            }
        }

        string remoteIp = context.Connection.RemoteIpAddress?.ToString() ?? "Browser";
        string summaryPath = savedFiles.Count == 1 ? savedFiles[0] : inboxDir;

        TransferCompleted?.Invoke(new TransferHistoryItem(
            Guid.NewGuid().ToString("N"),
            $"Web ({remoteIp})",
            $"web:{remoteIp}",
            TransferDirection.Receiving,
            savedFiles.Count,
            totalUploadedBytes,
            DateTimeOffset.UtcNow,
            Sha256Verified: false,
            Succeeded: true,
            SummaryPath: summaryPath));

        return Results.Ok(new { uploaded = savedFiles.Count, files = savedFiles });
    }

    private string MoveWebPartToFinal(string inboxRootFull, string normalizedRel, string partPath)
    {
        lock (_destinationMoveLock)
        {
            string osRel = normalizedRel.Replace('/', Path.DirectorySeparatorChar);
            string rawTarget = Path.Combine(inboxRootFull, osRel);
            string fullTarget = Path.GetFullPath(rawTarget);
            if (!fullTarget.StartsWith(inboxRootFull, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Resolved upload path escaped inbox directory.");
            }

            string? parentDir = Path.GetDirectoryName(fullTarget);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            string finalPath = FileCollisionResolver.Resolve(fullTarget);
            File.Move(partPath, finalPath, overwrite: false);
            return finalPath;
        }
    }

    private bool TryValidateWebToken(HttpContext context, out IResult? failure)
    {
        if (!WebShare.IsActive)
        {
            failure = Results.Json(new { error = "Web Share is not active." }, statusCode: StatusCodes.Status403Forbidden);
            return false;
        }

        string expectedToken = WebShare.Token ?? string.Empty;
        if (string.IsNullOrEmpty(expectedToken))
        {
            failure = Results.Json(new { error = "Web Share token is not configured." }, statusCode: StatusCodes.Status401Unauthorized);
            return false;
        }

        string? providedToken = null;
        if (context.Request.Query.TryGetValue("token", out var queryVal) && !string.IsNullOrWhiteSpace(queryVal))
        {
            providedToken = queryVal.ToString();
        }
        else if (context.Request.Headers.TryGetValue("X-Web-Token", out var headerVal) && !string.IsNullOrWhiteSpace(headerVal))
        {
            providedToken = headerVal.ToString();
        }
        else if (context.Request.Cookies.TryGetValue(WebTokenCookieName, out string? cookieVal) && !string.IsNullOrWhiteSpace(cookieVal))
        {
            providedToken = cookieVal;
        }

        if (string.IsNullOrEmpty(providedToken) || !FixedTimeEqualsUtf8(providedToken, expectedToken))
        {
            failure = Results.Json(new { error = "Invalid or missing Web Share token." }, statusCode: StatusCodes.Status401Unauthorized);
            return false;
        }

        failure = null;
        return true;
    }

    private bool TryAuthorizeWebDataRequest(HttpContext context, out IResult? failure)
    {
        if (!TryValidateWebToken(context, out failure))
        {
            return false;
        }

        string expectedPin = WebShare.Pin ?? string.Empty;
        if (!string.IsNullOrEmpty(expectedPin))
        {
            string? authToken = null;
            if (context.Request.Headers.TryGetValue("X-Web-Auth", out var headerVal) && !string.IsNullOrWhiteSpace(headerVal))
            {
                authToken = headerVal.ToString();
            }
            else if (context.Request.Cookies.TryGetValue(WebAuthCookieName, out string? cookieVal) && !string.IsNullOrWhiteSpace(cookieVal))
            {
                authToken = cookieVal;
            }

            if (string.IsNullOrEmpty(authToken) ||
                !_webAuthTokens.TryGetValue(authToken, out WebAuthSession? authSession) ||
                !FixedTimeEqualsUtf8(authSession.PinSnapshot, expectedPin))
            {
                failure = Results.Json(new { error = "PIN authentication required." }, statusCode: StatusCodes.Status401Unauthorized);
                return false;
            }
        }

        failure = null;
        return true;
    }

    private List<WebSharedFileItem> BuildWebSharedFileList()
    {
        var result = new List<WebSharedFileItem>();
        var usedRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawPath in WebShare.SharedPaths.ToArray())
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            string fullPath = Path.GetFullPath(rawPath);
            if (File.Exists(fullPath))
            {
                string rel = FileEntry.ValidateAndNormalizeRelativePath(Path.GetFileName(fullPath));
                if (!usedRelativePaths.Add(rel))
                {
                    rel = MakeUniqueWebRelativePath(rel, usedRelativePaths);
                }

                long size = new FileInfo(fullPath).Length;
                string id = ComputeStableWebFileId(rel);
                result.Add(new WebSharedFileItem(id, rel, fullPath, size));
            }
            else if (Directory.Exists(fullPath))
            {
                string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rootName = Path.GetFileName(trimmed);
                if (string.IsNullOrWhiteSpace(rootName))
                {
                    rootName = "Shared";
                }

                foreach (string childFile in Directory.EnumerateFiles(trimmed, "*", SearchOption.AllDirectories))
                {
                    string subRel = Path.GetRelativePath(trimmed, childFile);
                    string rel = FileEntry.ValidateAndNormalizeRelativePath(Path.Combine(rootName, subRel));
                    if (!usedRelativePaths.Add(rel))
                    {
                        rel = MakeUniqueWebRelativePath(rel, usedRelativePaths);
                    }

                    long size = new FileInfo(childFile).Length;
                    string id = ComputeStableWebFileId(rel);
                    result.Add(new WebSharedFileItem(id, rel, childFile, size));
                }
            }
        }

        return result;
    }

    private static string MakeUniqueWebRelativePath(string normalizedPath, HashSet<string> usedPaths)
    {
        int lastSlash = normalizedPath.LastIndexOf('/');
        string dir = lastSlash >= 0 ? normalizedPath[..(lastSlash + 1)] : string.Empty;
        string fileName = lastSlash >= 0 ? normalizedPath[(lastSlash + 1)..] : normalizedPath;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);

        for (int i = 1; ; i++)
        {
            string candidate = $"{dir}{stem} ({i}){ext}";
            if (usedPaths.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string ComputeStableWebFileId(string normalizedRelativePath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedRelativePath));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    private static SafeFileHandle GetOrOpenPartHandle(TransferSessionState session, string fileId)
    {
        if (session.PartFileHandles.TryGetValue(fileId, out SafeFileHandle? existing))
        {
            return existing;
        }

        lock (session.PartFileHandles)
        {
            if (session.PartFileHandles.TryGetValue(fileId, out existing))
            {
                return existing;
            }

            string partPath = session.TempPartPaths[fileId];
            SafeFileHandle handle = File.OpenHandle(
                partPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.ReadWrite,
                FileOptions.Asynchronous);

            session.PartFileHandles[fileId] = handle;
            return handle;
        }
    }

    private void FailAndCleanupSession(TransferSessionState session, string errorMessage)
    {
        session.Status = TransferSessionStatus.Failed;
        session.CleanupTempFiles();
        _sessions.TryRemove(session.SessionId, out _);
        SessionUpdated?.Invoke(session);

        TransferCompleted?.Invoke(new TransferHistoryItem(
            session.SessionId,
            session.Manifest.SenderAlias,
            session.Manifest.SenderDeviceId,
            TransferDirection.Receiving,
            session.Manifest.Files.Count,
            session.Manifest.TotalBytes,
            DateTimeOffset.UtcNow,
            Sha256Verified: false,
            Succeeded: false,
            SummaryPath: session.DestinationDirectory,
            ErrorMessage: errorMessage));

        session.Dispose();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore temp cleanup failures.
        }
    }

    private static bool FixedTimeEqualsUtf8(string left, string right)
    {
        byte[] leftBytes = Encoding.UTF8.GetBytes(left);
        byte[] rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length &&
               CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    private static string BuildWebShareHtml(string hostAliasHtml, bool requiresPin, string mode)
    {
        string requiresPinLiteral = requiresPin ? "true" : "false";
        string modeLiteral = JsonSerializer.Serialize(mode);

        return $$"""
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1.0" />
<title>Local Drop — Web Share</title>
<style>
  :root {
    --bg: #0d1117;
    --card: #161b22;
    --card-2: #1f2631;
    --border: #30363d;
    --text: #e6edf3;
    --muted: #8b949e;
    --accent: #3b82f6;
    --accent-hover: #2563eb;
    --ok: #2ea043;
    --err: #f85149;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    padding: 24px 16px 48px;
    background: radial-gradient(circle at top right, #172338, var(--bg) 55%);
    color: var(--text);
    font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
    min-height: 100vh;
  }
  .container { max-width: 860px; margin: 0 auto; display: flex; flex-direction: column; gap: 18px; }
  .header {
    display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 12px;
    background: var(--card); border: 1px solid var(--border); border-radius: 14px; padding: 18px 20px;
  }
  .title { font-size: 1.25rem; font-weight: 700; margin: 0; }
  .subtitle { font-size: 0.88rem; color: var(--muted); margin-top: 4px; }
  .badge {
    font-size: 0.78rem; padding: 4px 10px; border-radius: 999px;
    background: rgba(59,130,246,0.16); color: #93c5fd; border: 1px solid rgba(59,130,246,0.35);
  }
  .card {
    background: var(--card); border: 1px solid var(--border); border-radius: 14px; padding: 20px;
  }
  .card-head { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 12px; margin-bottom: 14px; }
  .card-title { font-size: 1.05rem; font-weight: 600; margin: 0; }
  .btn {
    appearance: none; border: 1px solid var(--border); background: var(--card-2); color: var(--text);
    padding: 9px 14px; border-radius: 9px; font-size: 0.9rem; font-weight: 600; cursor: pointer;
    text-decoration: none; display: inline-flex; align-items: center; gap: 6px;
  }
  .btn:hover { border-color: #58a6ff; }
  .btn-primary { background: var(--accent); border-color: var(--accent); color: #fff; }
  .btn-primary:hover { background: var(--accent-hover); border-color: var(--accent-hover); }
  .file-list { display: flex; flex-direction: column; gap: 8px; }
  .file-row {
    display: flex; align-items: center; justify-content: space-between; gap: 12px;
    background: var(--card-2); border: 1px solid var(--border); border-radius: 10px; padding: 10px 14px;
  }
  .file-meta { min-width: 0; flex: 1; }
  .file-name { font-size: 0.92rem; font-weight: 500; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .file-size { font-size: 0.78rem; color: var(--muted); margin-top: 2px; }
  .drop-zone {
    border: 2px dashed #3d4858; border-radius: 12px; padding: 32px 20px; text-align: center;
    background: rgba(31,38,49,0.55); transition: border-color .15s, background .15s;
  }
  .drop-zone.dragover { border-color: var(--accent); background: rgba(59,130,246,0.12); }
  .drop-actions { margin-top: 14px; display: flex; justify-content: center; flex-wrap: wrap; gap: 10px; }
  .upload-queue { margin-top: 16px; display: flex; flex-direction: column; gap: 8px; }
  .progress-track { width: 100%; height: 6px; border-radius: 999px; background: #0d1117; overflow: hidden; margin-top: 6px; }
  .progress-fill { height: 100%; width: 0%; background: var(--accent); transition: width .1s linear; }
  .status-ok { color: #3fb950; }
  .status-err { color: var(--err); }
  .modal-backdrop {
    position: fixed; inset: 0; background: rgba(0,0,0,0.72); backdrop-filter: blur(4px);
    display: flex; align-items: center; justify-content: center; padding: 16px; z-index: 100;
  }
  .modal { width: 100%; max-width: 360px; background: var(--card); border: 1px solid var(--border); border-radius: 14px; padding: 22px; }
  .input {
    width: 100%; padding: 10px 12px; border-radius: 9px; border: 1px solid var(--border);
    background: var(--bg); color: var(--text); font-size: 1rem; margin: 12px 0;
  }
  .hidden { display: none !important; }
  .empty { color: var(--muted); font-size: 0.9rem; padding: 8px 0; }
</style>
</head>
<body>
<div class="container">
  <header class="header">
    <div>
      <h1 class="title">Local Drop Web Share</h1>
      <div class="subtitle">Host: <strong>{{hostAliasHtml}}</strong> &bull; HTTPS Encrypted</div>
    </div>
    <span class="badge" id="modeBadge">{{mode}}</span>
  </header>

  <section class="card hidden" id="downloadSection">
    <div class="card-head">
      <h2 class="card-title">Shared Files</h2>
      <div style="display:flex;gap:8px;flex-wrap:wrap;">
        <button class="btn" id="refreshBtn" type="button">Refresh</button>
        <a class="btn btn-primary hidden" id="zipBtn" href="#">Download All (.zip)</a>
      </div>
    </div>
    <div class="file-list" id="fileList"><div class="empty">Loading shared files...</div></div>
  </section>

  <section class="card hidden" id="uploadSection">
    <div class="card-head">
      <h2 class="card-title">Send Files to {{hostAliasHtml}}</h2>
    </div>
    <div class="drop-zone" id="dropZone">
      <div><strong>Drag &amp; drop files here</strong></div>
      <div class="subtitle">Multi-threaded concurrent upload queue (4 workers)</div>
      <div class="drop-actions">
        <label class="btn btn-primary">
          Select Files
          <input type="file" id="fileInput" multiple hidden />
        </label>
        <label class="btn">
          Select Folder
          <input type="file" id="folderInput" webkitdirectory directory multiple hidden />
        </label>
      </div>
    </div>
    <div class="upload-queue" id="uploadQueue"></div>
  </section>
</div>

<div class="modal-backdrop hidden" id="pinModal">
  <form class="modal" id="pinForm">
    <h2 class="card-title">PIN Required</h2>
    <div class="subtitle">Enter the session PIN shown on the host device.</div>
    <input class="input" type="password" id="pinInput" placeholder="Enter PIN" autocomplete="off" required />
    <div id="pinError" class="subtitle status-err hidden" style="margin-bottom:10px;"></div>
    <button class="btn btn-primary" type="submit" style="width:100%;justify-content:center;">Unlock</button>
  </form>
</div>

<script>
(() => {
  const REQUIRES_PIN = {{requiresPinLiteral}};
  const MODE = {{modeLiteral}};
  const params = new URLSearchParams(window.location.search);
  const TOKEN = params.get("token") || "";
  let authToken = "";

  const downloadSection = document.getElementById("downloadSection");
  const uploadSection = document.getElementById("uploadSection");
  const fileListEl = document.getElementById("fileList");
  const zipBtn = document.getElementById("zipBtn");
  const refreshBtn = document.getElementById("refreshBtn");
  const dropZone = document.getElementById("dropZone");
  const fileInput = document.getElementById("fileInput");
  const folderInput = document.getElementById("folderInput");
  const uploadQueueEl = document.getElementById("uploadQueue");
  const pinModal = document.getElementById("pinModal");
  const pinForm = document.getElementById("pinForm");
  const pinInput = document.getElementById("pinInput");
  const pinError = document.getElementById("pinError");

  if (MODE === "Download" || MODE === "Both") {
    downloadSection.classList.remove("hidden");
  }
  if (MODE === "Upload" || MODE === "Both") {
    uploadSection.classList.remove("hidden");
  }

  function authHeaders(extra = {}) {
    const h = { ...extra };
    if (TOKEN) h["X-Web-Token"] = TOKEN;
    if (authToken) h["X-Web-Auth"] = authToken;
    return h;
  }

  function withTokenUrl(path) {
    return TOKEN ? `${path}?token=${encodeURIComponent(TOKEN)}` : path;
  }

  function formatBytes(bytes) {
    if (bytes === 0) return "0 B";
    const units = ["B", "KB", "MB", "GB", "TB"];
    const i = Math.min(units.length - 1, Math.floor(Math.log(bytes) / Math.log(1024)));
    return `${(bytes / Math.pow(1024, i)).toFixed(i === 0 ? 0 : 1)} ${units[i]}`;
  }

  async function loadFiles() {
    if (MODE === "Upload") return;
    fileListEl.innerHTML = `<div class="empty">Loading shared files...</div>`;
    const resp = await fetch("/api/v1/web/files", { headers: authHeaders(), credentials: "same-origin" });
    if (resp.status === 401) {
      pinModal.classList.remove("hidden");
      return;
    }
    if (!resp.ok) {
      fileListEl.innerHTML = `<div class="empty status-err">Failed to load files (HTTP ${resp.status}).</div>`;
      return;
    }
    const items = await resp.json();
    if (!items || items.length === 0) {
      zipBtn.classList.add("hidden");
      fileListEl.innerHTML = `<div class="empty">No files currently shared.</div>`;
      return;
    }

    zipBtn.href = withTokenUrl("/api/v1/web/download-zip");
    zipBtn.classList.remove("hidden");
    fileListEl.innerHTML = "";
    for (const item of items) {
      const row = document.createElement("div");
      row.className = "file-row";

      const meta = document.createElement("div");
      meta.className = "file-meta";
      const nameEl = document.createElement("div");
      nameEl.className = "file-name";
      nameEl.textContent = item.relativePath;
      const sizeEl = document.createElement("div");
      sizeEl.className = "file-size";
      sizeEl.textContent = formatBytes(item.size);
      meta.appendChild(nameEl);
      meta.appendChild(sizeEl);

      const dl = document.createElement("a");
      dl.className = "btn";
      dl.href = withTokenUrl(`/api/v1/web/download/${encodeURIComponent(item.id)}`);
      dl.textContent = "Download";

      row.appendChild(meta);
      row.appendChild(dl);
      fileListEl.appendChild(row);
    }
  }

  pinForm.addEventListener("submit", async (e) => {
    e.preventDefault();
    pinError.classList.add("hidden");
    const resp = await fetch("/api/v1/web/auth", {
      method: "POST",
      headers: authHeaders({ "Content-Type": "application/json" }),
      credentials: "same-origin",
      body: JSON.stringify({ pin: pinInput.value })
    });
    if (!resp.ok) {
      pinError.textContent = "Invalid PIN. Please try again.";
      pinError.classList.remove("hidden");
      return;
    }
    const data = await resp.json();
    authToken = data.authToken || "";
    pinModal.classList.add("hidden");
    await loadFiles();
  });

  // Concurrent multi-threaded JS upload queue (4 parallel XHR workers)
  const pendingQueue = [];
  let activeWorkers = 0;
  const MAX_WORKERS = 4;

  function enqueueFiles(files) {
    for (const file of files) {
      const relName = file.webkitRelativePath && file.webkitRelativePath.length > 0
        ? file.webkitRelativePath
        : file.name;

      const row = document.createElement("div");
      row.className = "file-row";
      row.style.flexDirection = "column";
      row.style.alignItems = "stretch";

      const top = document.createElement("div");
      top.style.display = "flex";
      top.style.justifyContent = "space-between";
      top.style.gap = "12px";

      const nameEl = document.createElement("div");
      nameEl.className = "file-name";
      nameEl.textContent = `${relName} (${formatBytes(file.size)})`;

      const statusEl = document.createElement("div");
      statusEl.className = "file-size";
      statusEl.textContent = "Queued";

      const track = document.createElement("div");
      track.className = "progress-track";
      const fill = document.createElement("div");
      fill.className = "progress-fill";
      track.appendChild(fill);

      top.appendChild(nameEl);
      top.appendChild(statusEl);
      row.appendChild(top);
      row.appendChild(track);
      uploadQueueEl.prepend(row);

      pendingQueue.push({ file, relName, statusEl, fill });
    }
    pumpQueue();
  }

  function pumpQueue() {
    while (activeWorkers < MAX_WORKERS && pendingQueue.length > 0) {
      const job = pendingQueue.shift();
      activeWorkers++;
      uploadOne(job).finally(() => {
        activeWorkers--;
        pumpQueue();
      });
    }
  }

  function uploadOne(job) {
    return new Promise((resolve) => {
      const xhr = new XMLHttpRequest();
      xhr.open("POST", "/api/v1/web/upload", true);
      xhr.withCredentials = true;
      if (TOKEN) xhr.setRequestHeader("X-Web-Token", TOKEN);
      if (authToken) xhr.setRequestHeader("X-Web-Auth", authToken);
      xhr.setRequestHeader("X-File-Name", encodeURIComponent(job.relName));
      xhr.setRequestHeader("Content-Type", "application/octet-stream");

      xhr.upload.onprogress = (ev) => {
        if (ev.lengthComputable && ev.total > 0) {
          const pct = Math.round((ev.loaded / ev.total) * 100);
          job.fill.style.width = `${pct}%`;
          job.statusEl.textContent = `${pct}%`;
        }
      };

      xhr.onload = () => {
        if (xhr.status >= 200 && xhr.status < 300) {
          job.fill.style.width = "100%";
          job.fill.style.background = "#2ea043";
          job.statusEl.className = "file-size status-ok";
          job.statusEl.textContent = "Uploaded";
        } else if (xhr.status === 401) {
          job.statusEl.className = "file-size status-err";
          job.statusEl.textContent = "PIN required";
          pinModal.classList.remove("hidden");
        } else {
          job.fill.style.background = "#f85149";
          job.statusEl.className = "file-size status-err";
          job.statusEl.textContent = `Error ${xhr.status}`;
        }
        resolve();
      };

      xhr.onerror = () => {
        job.fill.style.background = "#f85149";
        job.statusEl.className = "file-size status-err";
        job.statusEl.textContent = "Network error";
        resolve();
      };

      xhr.send(job.file);
    });
  }

  dropZone.addEventListener("dragover", (e) => {
    e.preventDefault();
    dropZone.classList.add("dragover");
  });
  dropZone.addEventListener("dragleave", () => dropZone.classList.remove("dragover"));
  dropZone.addEventListener("drop", (e) => {
    e.preventDefault();
    dropZone.classList.remove("dragover");
    if (e.dataTransfer?.files?.length) {
      enqueueFiles(e.dataTransfer.files);
    }
  });
  fileInput.addEventListener("change", () => {
    if (fileInput.files?.length) enqueueFiles(fileInput.files);
    fileInput.value = "";
  });
  folderInput.addEventListener("change", () => {
    if (folderInput.files?.length) enqueueFiles(folderInput.files);
    folderInput.value = "";
  });
  refreshBtn.addEventListener("click", () => loadFiles());

  if (REQUIRES_PIN) {
    pinModal.classList.remove("hidden");
  } else {
    loadFiles();
  }
})();
</script>
</body>
</html>
""";
    }
}
