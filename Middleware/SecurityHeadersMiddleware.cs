using System.Security.Cryptography;

namespace Portfolio.Middleware;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class AllowTurnstileCspAttribute : Attribute { }

public sealed class SecurityHeadersMiddleware
{
    private readonly RequestDelegate _next;
    private readonly PathString _adminPrefix;
    private readonly bool _turnstileEnabled;
    private static readonly object NonceKey = new();

    public SecurityHeadersMiddleware(
        RequestDelegate next,
        string adminPath,
        bool turnstileEnabled)
    {
        _next = next;
        _adminPrefix = new PathString($"/{adminPath}");
        _turnstileEnabled = turnstileEnabled;
    }

    internal static string RequireNonce(HttpContext context) =>
        context.Items[NonceKey] as string
        ?? throw new InvalidOperationException("The security headers middleware must run before rendering a nonce-protected script.");

    public Task InvokeAsync(HttpContext context)
    {
        // Preserve the nonce during status-page re-execution of the same request.
        if (!context.Items.ContainsKey(NonceKey))
            context.Items[NonceKey] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

        var isAdminRequest = context.Request.Path.StartsWithSegments(
            _adminPrefix,
            StringComparison.OrdinalIgnoreCase);

        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;

            // Endpoint selection has completed by the time response headers are sent.
            var allowsTurnstile = _turnstileEnabled && !isAdminRequest &&
                context.GetEndpoint()?.Metadata.GetMetadata<AllowTurnstileCspAttribute>() is not null;
            headers.ContentSecurityPolicy = BuildContentSecurityPolicy(RequireNonce(context), allowsTurnstile);
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["X-XSS-Protection"] = "0";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers["Permissions-Policy"] = "geolocation=(), camera=(), microphone=()";
            headers["X-Permitted-Cross-Domain-Policies"] = "none";

            // HTML embeds a one-time nonce. Do not permit caches to reuse it or pair
            // an earlier document with a new CSP. Static assets keep their policy.
            if (context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
                headers.CacheControl = "private, no-store";

            if (isAdminRequest)
            {
                headers.CacheControl = "no-store, no-cache, must-revalidate";
                headers.Pragma = "no-cache";
                headers.Expires = "0";
                headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
            }

            return Task.CompletedTask;
        });

        return _next(context);
    }

    private static string BuildContentSecurityPolicy(string nonce, bool turnstileEnabled)
    {
        var turnstileOrigin = turnstileEnabled
            ? " https://challenges.cloudflare.com"
            : string.Empty;

        return
            "default-src 'self'; " +
            "base-uri 'none'; " +
            $"connect-src 'self'{turnstileOrigin}; " +
            "font-src 'self'; " +
            "form-action 'self'; " +
            "frame-ancestors 'none'; " +
            $"frame-src {(turnstileEnabled ? "https://challenges.cloudflare.com" : "'none'")}; " +
            "img-src 'self' https: data:; " +
            "object-src 'none'; " +
            $"script-src 'self' 'nonce-{nonce}'{turnstileOrigin}; " +
            "script-src-attr 'none'; " +
            "style-src 'self' 'unsafe-inline'";
    }
}

public static class SecurityHeadersMiddlewareExtensions
{
    public static IApplicationBuilder UsePortfolioSecurityHeaders(
        this IApplicationBuilder app,
        string adminPath,
        bool turnstileEnabled)
    {
        return app.UseMiddleware<SecurityHeadersMiddleware>(
            adminPath,
            turnstileEnabled);
    }
}
