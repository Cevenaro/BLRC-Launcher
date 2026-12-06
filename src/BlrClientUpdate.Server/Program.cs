using System.Text.Json;
using BlrClientUpdate.Protocol;
using BlrClientUpdate.Server.Configuration;
using BlrClientUpdate.Server.Security;
using BlrClientUpdate.Server.Storage;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;

var app = Program.BuildServerApp(args);
app.Run();

internal enum RequestSurface
{
    Admin,
    Public,
    Unknown
}

internal sealed class DualPortKestrelSetup(ServerOptions options) : IConfigureOptions<KestrelServerOptions>
{
    internal const string SurfaceConnectionItemKey = "blr.request_surface";

    public void Configure(KestrelServerOptions kestrel)
    {
        kestrel.AddServerHeader = false;
        kestrel.Limits.MaxRequestBodySize = ServerOptions.DefaultMaxJsonBodyBytes;

        if (options.SinglePortTestMode)
        {
            return;
        }

        var bindAddress = options.ResolveBindAddress();
        kestrel.Listen(bindAddress, options.AdminPort, listenOptions =>
        {
            listenOptions.Use(next => connectionContext =>
            {
                connectionContext.Items[SurfaceConnectionItemKey] = RequestSurface.Admin;
                return next(connectionContext);
            });
        });

        if (options.PublicPort != options.AdminPort || options.PublicPort == 0)
        {
            kestrel.Listen(bindAddress, options.PublicPort, listenOptions =>
            {
                listenOptions.Use(next => connectionContext =>
                {
                    connectionContext.Items[SurfaceConnectionItemKey] = RequestSurface.Public;
                    return next(connectionContext);
                });
            });
        }
    }
}

public partial class Program
{
    public static WebApplication BuildServerApp(
        string[] args,
        IReadOnlyDictionary<string, string?>? configOverrides = null,
        string? contentRootPath = null)
    {
        WebApplicationBuilder builder = contentRootPath is null
            ? WebApplication.CreateBuilder(args)
            : WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                ContentRootPath = contentRootPath,
                WebRootPath = Path.Combine(contentRootPath, "wwwroot")
            });

        if (configOverrides is not null)
        {
            builder.Configuration.AddInMemoryCollection(configOverrides);
        }

        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNamingPolicy = ProtocolJson.Options.PropertyNamingPolicy;
            json.SerializerOptions.WriteIndented = ProtocolJson.Options.WriteIndented;
            json.SerializerOptions.Encoder = ProtocolJson.Options.Encoder;
            json.SerializerOptions.DefaultIgnoreCondition = ProtocolJson.Options.DefaultIgnoreCondition;
            json.SerializerOptions.AllowTrailingCommas = ProtocolJson.Options.AllowTrailingCommas;
            json.SerializerOptions.ReadCommentHandling = ProtocolJson.Options.ReadCommentHandling;
            json.SerializerOptions.Converters.Clear();
            foreach (var converter in ProtocolJson.Options.Converters)
            {
                json.SerializerOptions.Converters.Add(converter);
            }
        });

        builder.Services.AddSingleton<ServerOptions>(sp =>
            ServerOptions.FromConfiguration(
                sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<IWebHostEnvironment>()));

        builder.Services.AddSingleton<IConfigureOptions<KestrelServerOptions>, DualPortKestrelSetup>();
        builder.Services.AddSingleton<SlidingRateLimiter>();
        builder.Services.AddSingleton<ServerStore>();

        var app = builder.Build();

        var serverOptions = app.Services.GetRequiredService<ServerOptions>();
        var serverStore = app.Services.GetRequiredService<ServerStore>();
        var rateLimiter = app.Services.GetRequiredService<SlidingRateLimiter>();
        bool isInMemoryTestHost = app.Services.GetService<IServer>()?.GetType().FullName?.Contains("TestHost", StringComparison.Ordinal) == true;

        serverStore.Initialize();

        // Global error & port-surface isolation middleware.
        app.Use(async (context, next) =>
        {
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";

            RequestSurface surface = ResolveSurface(context, serverOptions, isInMemoryTestHost);
            if (surface == RequestSurface.Unknown)
            {
                await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "not found");
                return;
            }

            try
            {
                if (surface == RequestSurface.Public)
                {
                    await HandlePublicSurfaceAsync(context, serverOptions, serverStore, rateLimiter);
                    return;
                }

                // Strictly enforce raw-socket IP allowlist on the Admin surface (never trust forwarded headers).
                if (!serverOptions.IsAdminIpAllowed(context.Connection.RemoteIpAddress))
                {
                    await WriteJsonErrorAsync(context, StatusCodes.Status403Forbidden, "forbidden");
                    return;
                }

                if (HttpMethods.IsPut(context.Request.Method) &&
                    (context.Request.Path.Value?.StartsWith("/api/admin/blobs/", StringComparison.Ordinal) ?? false) &&
                    context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } earlyMaxBody)
                {
                    earlyMaxBody.MaxRequestBodySize = ServerOptions.MaxBlobUploadBytes;
                }

                // Admin surface security headers
                context.Response.Headers["X-Frame-Options"] = "DENY";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                context.Response.Headers["Content-Security-Policy"] =
                    "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";

                await next(context);
            }
            catch (ServerApiException apiEx)
            {
                if (!context.Response.HasStarted)
                {
                    await WriteJsonErrorAsync(context, apiEx.StatusCode, apiEx.Message, apiEx.ErrorCode);
                }
            }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException badReqEx)
            {
                if (!context.Response.HasStarted)
                {
                    string code = badReqEx.StatusCode == StatusCodes.Status413PayloadTooLarge
                        ? "payload_too_large"
                        : "bad_request";
                    await WriteJsonErrorAsync(context, badReqEx.StatusCode, badReqEx.Message, code);
                }
            }
            catch (JsonException jsonEx)
            {
                if (!context.Response.HasStarted)
                {
                    await WriteJsonErrorAsync(
                        context,
                        StatusCodes.Status400BadRequest,
                        $"Malformed JSON request body: {jsonEx.Message}",
                        "invalid_json");
                }
            }
        });

        // Serve embedded MUM-CP-style Admin Web UI on the Admin surface only.
        app.UseDefaultFiles();
        app.UseStaticFiles();

        // Also expose read-only /v1/* routes on Admin/TestServer surface so single-client tests and admin previews work.
        app.MapGet("/v1/health", (HttpContext context, ServerStore store) =>
            ServePublicHealthAsync(context, store));

        app.MapGet("/v1/manifest", (HttpContext context, ServerStore store) =>
            ServePublicManifestAsync(context, store));

        app.MapGet("/v1/blobs/{sha256}", (string sha256, HttpContext context, ServerStore store) =>
            ServePublicBlobAsync(context, store, sha256));

        // -----------------------------------------------------------------------------
        // Admin Authentication Endpoints (Open on Admin port :5020)
        // -----------------------------------------------------------------------------

        RouteGroupBuilder adminApi = app.MapGroup("/api/admin");

        adminApi.MapGet("/auth/status", (HttpContext context, ServerStore store) =>
        {
            AuthenticatedActor? actor = store.AuthenticateRequest(context);
            return Results.Json(store.GetAuthStatus(actor), ProtocolJson.Options);
        });

        adminApi.MapPost("/auth/setup", async (
            SetupOwnerRequest request,
            HttpContext context,
            ServerOptions options,
            ServerStore store,
            SlidingRateLimiter limiter) =>
        {
            string clientIp = ResolveAdminClientIp(context);
            if (!limiter.TryAcquire("auth", clientIp, options.AuthRateLimitPerMinute, out int retryAfter))
            {
                context.Response.Headers.RetryAfter = retryAfter.ToString();
                await WriteJsonErrorAsync(context, StatusCodes.Status429TooManyRequests, "Too many authentication attempts. Try again shortly.", "rate_limited");
                return;
            }

            (AuthStatusResponse status, string sessionSecret) = store.SetupOwner(request, clientIp);
            AppendSessionCookie(context, sessionSecret);
            await WriteJsonAsync(context, StatusCodes.Status200OK, status);
        });

        adminApi.MapPost("/auth/login", async (
            LoginRequest request,
            HttpContext context,
            ServerOptions options,
            ServerStore store,
            SlidingRateLimiter limiter) =>
        {
            string clientIp = ResolveAdminClientIp(context);
            if (!limiter.TryAcquire("auth", clientIp, options.AuthRateLimitPerMinute, out int retryAfter))
            {
                context.Response.Headers.RetryAfter = retryAfter.ToString();
                await WriteJsonErrorAsync(context, StatusCodes.Status429TooManyRequests, "Too many login attempts. Try again shortly.", "rate_limited");
                return;
            }

            (AuthStatusResponse status, string sessionSecret) = store.Login(request, clientIp);
            AppendSessionCookie(context, sessionSecret);
            await WriteJsonAsync(context, StatusCodes.Status200OK, status);
        });

        adminApi.MapPost("/auth/logout", (HttpContext context, ServerStore store) =>
        {
            string clientIp = ResolveAdminClientIp(context);
            context.Request.Cookies.TryGetValue(ServerOptions.SessionCookieName, out string? rawCookie);
            store.Logout(rawCookie, clientIp);
            DeleteSessionCookie(context);
            return Results.Json(new { ok = true }, ProtocolJson.Options);
        });

        // -----------------------------------------------------------------------------
        // Protected Publisher & Release Endpoints (Session Cookie OR Bearer Token)
        // -----------------------------------------------------------------------------

        adminApi.MapGet("/overview", (HttpContext context, ServerStore store) =>
        {
            _ = RequireReadActor(context, store);
            return Results.Json(store.GetOverview(), ProtocolJson.Options);
        });

        adminApi.MapPost("/blobs/missing", (MissingBlobsRequest request, HttpContext context, ServerStore store) =>
        {
            _ = RequireReadActor(context, store);
            return Results.Json(store.FindMissingBlobs(request), ProtocolJson.Options);
        });

        adminApi.MapPut("/blobs/{sha256}", async (
            string sha256,
            HttpContext context,
            ServerStore store,
            CancellationToken cancellationToken) =>
        {
            _ = RequirePublishActor(context, store);

            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } maxBodyFeature)
            {
                maxBodyFeature.MaxRequestBodySize = ServerOptions.MaxBlobUploadBytes;
            }

            BlobUploadResult result = await store.StoreBlobStreamAsync(sha256, context.Request.Body, cancellationToken);
            return Results.Json(result, ProtocolJson.Options);
        }).WithMetadata(new RequestSizeLimitAttribute(ServerOptions.MaxBlobUploadBytes));

        adminApi.MapPost("/releases/preview", (PreviewReleaseRequest request, HttpContext context, ServerStore store) =>
        {
            _ = RequirePublishActor(context, store);
            return Results.Json(store.CreateReleasePreview(request), ProtocolJson.Options);
        });

        adminApi.MapGet("/releases", (HttpContext context, ServerStore store) =>
        {
            _ = RequireReadActor(context, store);
            return Results.Json(store.GetReleases(), ProtocolJson.Options);
        });

        adminApi.MapGet("/releases/{version}", (string version, HttpContext context, ServerStore store) =>
        {
            _ = RequireReadActor(context, store);
            return Results.Json(store.GetReleaseDetail(version), ProtocolJson.Options);
        });

        adminApi.MapPost("/releases", (
            PublishReleaseRequest request,
            HttpContext context,
            ServerStore store) =>
        {
            AuthenticatedActor actor = RequirePublishActor(context, store);
            string clientIp = ResolveAdminClientIp(context);
            ReleaseDetailDto detail = store.PublishRelease(request, actor, clientIp);
            return Results.Json(detail, ProtocolJson.Options);
        });

        adminApi.MapPost("/releases/active", (
            SetActiveReleaseRequest request,
            HttpContext context,
            ServerStore store) =>
        {
            AuthenticatedActor actor = RequirePublishActor(context, store);
            string clientIp = ResolveAdminClientIp(context);
            ReleaseSummaryDto summary = store.SetActiveRelease(request, actor, clientIp);
            return Results.Json(summary, ProtocolJson.Options);
        });

        // -----------------------------------------------------------------------------
        // Owner Session / Admin-Scoped Token Endpoints
        // -----------------------------------------------------------------------------

        adminApi.MapGet("/publishers", (HttpContext context, ServerStore store) =>
        {
            _ = RequireAdminActor(context, store);
            return Results.Json(store.GetPublishers(), ProtocolJson.Options);
        });

        adminApi.MapPost("/publishers", (
            RegisterPublisherRequest request,
            HttpContext context,
            ServerStore store) =>
        {
            AuthenticatedActor actor = RequireAdminActor(context, store);
            string clientIp = ResolveAdminClientIp(context);
            PublisherDto created = store.RegisterPublisher(request, actor, clientIp);
            return Results.Json(created, ProtocolJson.Options);
        });

        adminApi.MapDelete("/publishers/{id}", (
            string id,
            HttpContext context,
            ServerStore store) =>
        {
            AuthenticatedActor actor = RequireAdminActor(context, store);
            string clientIp = ResolveAdminClientIp(context);
            PublisherDto revoked = store.RevokePublisher(id, actor, clientIp);
            return Results.Json(revoked, ProtocolJson.Options);
        });

        adminApi.MapGet("/tokens", (HttpContext context, ServerStore store) =>
        {
            _ = RequireAdminActor(context, store);
            return Results.Json(store.GetTokens(), ProtocolJson.Options);
        });

        adminApi.MapPost("/tokens", (
            CreateTokenRequest request,
            HttpContext context,
            ServerStore store) =>
        {
            AuthenticatedActor actor = RequireAdminActor(context, store);
            string clientIp = ResolveAdminClientIp(context);
            CreateTokenResponse created = store.CreateToken(request, actor, clientIp);
            return Results.Json(created, ProtocolJson.Options);
        });

        adminApi.MapDelete("/tokens/{id}", (
            string id,
            HttpContext context,
            ServerStore store) =>
        {
            AuthenticatedActor actor = RequireAdminActor(context, store);
            string clientIp = ResolveAdminClientIp(context);
            TokenSummaryDto revoked = store.RevokeToken(id, actor, clientIp);
            return Results.Json(revoked, ProtocolJson.Options);
        });

        adminApi.MapGet("/audit", (int? limit, HttpContext context, ServerStore store) =>
        {
            _ = RequireAdminActor(context, store);
            return Results.Json(store.GetAuditEntries(limit ?? 200), ProtocolJson.Options);
        });

        // Fallback on Admin surface: JSON 404 for unknown /api/* or /v1/* routes, SPA index.html for browser routes.
        app.MapFallback(async context =>
        {
            string path = context.Request.Path.Value ?? "/";
            if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/api", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "/v1", StringComparison.OrdinalIgnoreCase) ||
                !HttpMethods.IsGet(context.Request.Method))
            {
                await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "not found");
                return;
            }

            string indexPath = Path.Combine(app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot"), "index.html");
            if (File.Exists(indexPath))
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.SendFileAsync(indexPath, context.RequestAborted);
                return;
            }

            await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "not found");
        });

        return app;
    }

    private static string ResolveAdminClientIp(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } remoteIp
            ? ServerOptions.NormalizeIpAddress(remoteIp).ToString()
            : "local";

    private static RequestSurface ResolveSurface(HttpContext context, ServerOptions options, bool isInMemoryTestHost)
    {
        bool isTestTransport = options.SinglePortTestMode || isInMemoryTestHost;

        if (isTestTransport)
        {
            string? headerSurface = context.Request.Headers[ServerOptions.TestSurfaceHeaderName].FirstOrDefault();
            if (string.Equals(headerSurface, "public", StringComparison.OrdinalIgnoreCase))
            {
                return RequestSurface.Public;
            }

            if (string.Equals(headerSurface, "admin", StringComparison.OrdinalIgnoreCase))
            {
                return RequestSurface.Admin;
            }

            if (options.PublicPort != options.AdminPort &&
                (context.Connection.LocalPort == options.PublicPort || context.Request.Host.Port == options.PublicPort))
            {
                return RequestSurface.Public;
            }

            return RequestSurface.Admin;
        }

        if (context.Features.Get<IConnectionItemsFeature>()?.Items.TryGetValue(
                DualPortKestrelSetup.SurfaceConnectionItemKey,
                out object? tagged) == true &&
            tagged is RequestSurface taggedSurface)
        {
            return taggedSurface;
        }

        int localPort = context.Connection.LocalPort;
        if (localPort == options.PublicPort)
        {
            return RequestSurface.Public;
        }

        if (localPort == options.AdminPort)
        {
            return RequestSurface.Admin;
        }

        return RequestSurface.Unknown;
    }

    private static async Task HandlePublicSurfaceAsync(
        HttpContext context,
        ServerOptions options,
        ServerStore store,
        SlidingRateLimiter limiter)
    {
        string path = context.Request.Path.Value ?? "/";

        if (path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, "/v1", StringComparison.OrdinalIgnoreCase))
        {
            string clientIp = SlidingRateLimiter.ResolveClientIp(context, options.TrustedProxies);
            if (!limiter.TryAcquire("public", clientIp, options.PublicRateLimitPerMinute, out int retryAfter))
            {
                context.Response.Headers.RetryAfter = retryAfter.ToString();
                await WriteJsonErrorAsync(context, StatusCodes.Status429TooManyRequests, "rate limit exceeded", "rate_limited");
                return;
            }
        }

        // Strictly allow ONLY GET on the 3 public endpoints; everything else returns uniform 404 {"error":"not found"}.
        if (!HttpMethods.IsGet(context.Request.Method))
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "not found");
            return;
        }

        if (string.Equals(path, "/v1/health", StringComparison.Ordinal))
        {
            await ServePublicHealthAsync(context, store);
            return;
        }

        if (string.Equals(path, "/v1/manifest", StringComparison.Ordinal))
        {
            await ServePublicManifestAsync(context, store);
            return;
        }

        const string blobsPrefix = "/v1/blobs/";
        if (path.StartsWith(blobsPrefix, StringComparison.Ordinal) && path.Length > blobsPrefix.Length)
        {
            string remainder = path[blobsPrefix.Length..];
            if (!remainder.Contains('/'))
            {
                string sha256 = Uri.UnescapeDataString(remainder);
                await ServePublicBlobAsync(context, store, sha256);
                return;
            }
        }

        await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "not found");
    }

    private static Task ServePublicHealthAsync(HttpContext context, ServerStore store)
    {
        var payload = new PublicHealthResponse("ok", store.GetActiveVersion());
        return WriteJsonAsync(context, StatusCodes.Status200OK, payload);
    }

    private static Task ServePublicManifestAsync(HttpContext context, ServerStore store)
    {
        string? requestedVersion = context.Request.Query["version"].FirstOrDefault();
        SignedReleaseEnvelope? envelope = store.GetPublishedEnvelope(requestedVersion);
        if (envelope is null)
        {
            string message = string.IsNullOrWhiteSpace(requestedVersion)
                ? "No active client release is published."
                : $"Release '{requestedVersion}' not found.";
            return WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, message, "release_not_found");
        }

        context.Response.Headers.CacheControl = "no-cache";
        return WriteJsonAsync(context, StatusCodes.Status200OK, envelope);
    }

    private static async Task ServePublicBlobAsync(HttpContext context, ServerStore store, string sha256)
    {
        (FileStream Stream, long Length)? opened = store.TryOpenPublishedBlob(sha256);
        if (opened is null)
        {
            await WriteJsonErrorAsync(context, StatusCodes.Status404NotFound, "Blob not found.", "blob_not_found");
            return;
        }

        (FileStream stream, long length) = opened.Value;
        await using (stream)
        {
            string etag = $"\"{sha256}\"";
            context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            context.Response.Headers.ETag = etag;

            if (context.Request.Headers.IfNoneMatch.Any(tag => string.Equals(tag?.Trim(), etag, StringComparison.Ordinal)))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = length;
            await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    private static AuthenticatedActor RequireReadActor(HttpContext context, ServerStore store)
    {
        AuthenticatedActor? actor = store.AuthenticateRequest(context);
        if (actor is null)
        {
            throw new ServerApiException(StatusCodes.Status401Unauthorized, "Authentication required.", "unauthorized");
        }

        if (!actor.CanRead)
        {
            throw new ServerApiException(StatusCodes.Status403Forbidden, "Insufficient permissions.", "forbidden");
        }

        return actor;
    }

    private static AuthenticatedActor RequirePublishActor(HttpContext context, ServerStore store)
    {
        AuthenticatedActor? actor = store.AuthenticateRequest(context);
        if (actor is null)
        {
            throw new ServerApiException(StatusCodes.Status401Unauthorized, "Authentication required.", "unauthorized");
        }

        if (!actor.CanPublish)
        {
            throw new ServerApiException(StatusCodes.Status403Forbidden, "Publish permission is required.", "forbidden");
        }

        return actor;
    }

    private static AuthenticatedActor RequireAdminActor(HttpContext context, ServerStore store)
    {
        AuthenticatedActor? actor = store.AuthenticateRequest(context);
        if (actor is null)
        {
            throw new ServerApiException(StatusCodes.Status401Unauthorized, "Authentication required.", "unauthorized");
        }

        if (!actor.IsAdminOrOwner)
        {
            throw new ServerApiException(StatusCodes.Status403Forbidden, "Owner session or admin token scope is required.", "forbidden");
        }

        return actor;
    }

    private static void AppendSessionCookie(HttpContext context, string sessionSecret)
    {
        context.Response.Cookies.Append(
            ServerOptions.SessionCookieName,
            sessionSecret,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = context.Request.IsHttps,
                Path = "/",
                MaxAge = TimeSpan.FromDays(14),
                IsEssential = true
            });
    }

    private static void DeleteSessionCookie(HttpContext context)
    {
        context.Response.Cookies.Delete(
            ServerOptions.SessionCookieName,
            new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Secure = context.Request.IsHttps,
                Path = "/"
            });
    }

    private static Task WriteJsonAsync<T>(HttpContext context, int statusCode, T payload)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        return JsonSerializer.SerializeAsync(context.Response.Body, payload, ProtocolJson.Options, context.RequestAborted);
    }

    private static Task WriteJsonErrorAsync(HttpContext context, int statusCode, string error, string? code = null)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        if (code is null)
        {
            var minimal = new Dictionary<string, string>(1) { ["error"] = error };
            return JsonSerializer.SerializeAsync(context.Response.Body, minimal, ProtocolJson.Options, context.RequestAborted);
        }

        return JsonSerializer.SerializeAsync(
            context.Response.Body,
            new ApiErrorResponse(error, code),
            ProtocolJson.Options,
            context.RequestAborted);
    }
}
