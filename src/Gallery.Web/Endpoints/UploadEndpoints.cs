using Gallery.Core.Services;
using Microsoft.AspNetCore.Http.Features;

namespace Gallery.Web.Endpoints;

/// <summary>Uploading photos, videos and audio into the upload folder (see <see cref="UploadService"/>). Admins only.</summary>
public static class UploadEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/upload").RequireAuthorization("Admin");

        g.MapGet("", (UploadService uploads) => Results.Ok(new
        {
            enabled = uploads.Folder is not null,
            folder = uploads.Folder,
            problem = uploads.Folder is { } folder ? uploads.CheckFolder(folder) : null, // shown before anything is sent
            byMonth = uploads.ByMonth,
            extensions = UploadService.Extensions,
        }));

        // One file per request, its bytes as the body. The name comes in X-File-Name (URL-encoded) and the file's time
        // on the device in X-File-Modified (ms since 1970). A form on another site can't send these headers, so this
        // can't be triggered from elsewhere with the admin's cookie.
        g.MapPost("", async (HttpContext ctx, UploadService uploads, ActivityMonitor activity, CancellationToken ct) =>
        {
            if (ctx.Request.Headers["X-File-Name"].ToString() is not { Length: > 0 } encoded) return Results.BadRequest("X-File-Name is missing");
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null; // videos can be large
            DateTime? modified = long.TryParse(ctx.Request.Headers["X-File-Modified"], out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime : null;
            UploadResult r;
            try { r = await uploads.SaveAsync(Uri.UnescapeDataString(encoded), ctx.Request.Body, modified, ct, ctx.Request.ContentLength); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { r = new("failed", Message: ex.Message); }
            activity.Seen(); // a long upload counts as use until it ends, not just when it started
            if (r.Status != "failed") return Results.Ok(r);
            // Take in the rest of the file before answering. A browser still sending it may not read an early answer:
            // Safari, for one, reports a lost connection instead of the reason.
            try { await ctx.Request.Body.CopyToAsync(Stream.Null, ct); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
            return Results.BadRequest(r.Message);
        });
    }

    /// <summary>
    /// Logs each upload request as it reaches the server and, if it isn't accepted, what it was told. Runs before
    /// sign-in and routing, which turn requests away without logging. A browser still sending a file may report only
    /// a lost connection when it is answered early, so the server's log is the place to see why.
    /// </summary>
    public static async Task LogRequestAsync(HttpContext ctx, RequestDelegate next)
    {
        var log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Gallery.Web.Upload");
        var name = Uri.UnescapeDataString(ctx.Request.Headers["X-File-Name"].ToString()) is { Length: > 0 } n ? n : "(no X-File-Name)";
        log.LogInformation("Receiving {Name} ({Length} bytes, {Protocol}) from {Remote}",
            name, ctx.Request.ContentLength?.ToString("N0") ?? "?", ctx.Request.Protocol, ctx.Connection.RemoteIpAddress);
        try { await next(ctx); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Upload of {Name} failed with an error", name);
            throw;
        }
        if (ctx.RequestAborted.IsCancellationRequested) log.LogWarning("Upload of {Name}: the browser closed the connection", name);
        else if (ctx.Response.StatusCode >= 300) log.LogWarning("Upload of {Name} was answered {Status}", name, ctx.Response.StatusCode);
    }
}
