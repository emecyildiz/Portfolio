using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.EntityFrameworkCore;
using Portfolio.Data;
using Portfolio.Models.ExtraData;
using System.Text.Json;

namespace Portfolio.Services;

/// <summary>Current content ownership, not knowledge of a URL, authorizes uploaded files.</summary>
public sealed class UploadAccessPolicy(AppDbContext db, IConfiguration configuration)
{
    // Ownership must not vary with an attacker-controlled request Host header.
    private readonly string[] publicAuthorities = GetPublicAuthorities(configuration);
    private static readonly HashSet<string> OwnedTypes =
        ["project", "security_research", "homelab_post", "homelab_topology", "blog_post", "team_project"];
    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions().DisableHtml().Build();
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<bool> CanReadAsync(string path, CancellationToken ct)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // The upload writer's namespace is authoritative. A public link on another page
        // cannot make a private owner's file public, even after the media row is deleted.
        if (segments.Length >= 2 && OwnedTypes.Contains(segments[1].ToLowerInvariant()))
        {
            if (segments.Length != 4 || !int.TryParse(segments[2], out var id) || id <= 0)
                return false;
            var type = segments[1].ToLowerInvariant();
            var media = await db.Media.AsNoTracking()
                .Where(m => m.EntityType == type && m.EntityId == id).ToListAsync(ct);
            if (!media.Any(m => RefersTo(m.Url, path)))
                return false;
            if (!await IsPublicAsync(type, id, ct))
                return false;
            if (type != "homelab_topology")
                return true;
            var topology = await db.HomelabPosts.Where(h => h.Id == id)
                .Select(h => h.NetworkTopology).SingleOrDefaultAsync(ct);
            return TopologyRefersTo(topology, path);
        }

        if (string.Equals(path, "/uploads/cv/cv.pdf", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            var cv = await db.SiteSettings.OrderBy(s => s.Id).Select(s => s.CvFileUrl).FirstOrDefaultAsync(ct);
            return RefersTo(cv, path);
        }

        return await CanReadLegacyAsync(path, ct);
    }

    private async Task<bool> CanReadLegacyAsync(string path, CancellationToken ct)
    {
        // Read all ownership candidates, including restricted ones, in one projected
        // query. Do not prefilter by part of the URL: valid encoded, relative and
        // Markdown references can differ from the requested path on disk.
        var owners = new HashSet<(string Type, int Id)>();
        await foreach (var row in LegacyReferences().AsAsyncEnumerable().WithCancellation(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (!RefersTo(row.Url, path) && !RefersTo(row.DiagramUrl, path) &&
                !JsonRefersTo(row, path) && !MarkdownRefersTo(row.Markdown, path))
                continue;
            owners.Add((row.Type == "homelab_topology" ? "homelab_post" : row.Type, row.Id));
        }

        if (owners.Count == 0)
            return false;

        // Keep visibility in a separate, filtered statement. Adding it to the
        // unfiltered references query would let IgnoreQueryFilters affect it too.
        // Branches are unique per owner type and ID, so the count must equal the
        // entire owner set. A single private, deleted or unknown owner denies access.
        IQueryable<int>? visible = null;
        foreach (var group in owners.GroupBy(owner => owner.Type))
        {
            var ids = group.Select(owner => owner.Id).ToArray();
            IQueryable<int>? branch = group.Key switch
            {
                "project" => db.Projects.Where(p => ids.Contains(p.Id)).Select(p => p.Id),
                "security_research" => db.SecurityResearches.Where(p => ids.Contains(p.Id)).Select(p => p.Id),
                "homelab_post" => db.HomelabPosts.Where(p => ids.Contains(p.Id)).Select(p => p.Id),
                "blog_post" => db.BlogPosts.Where(p => ids.Contains(p.Id)).Select(p => p.Id),
                "team_project" => db.TeamProjects.Where(p => ids.Contains(p.Id)).Select(p => p.Id),
                "page" => db.Pages.Where(p => ids.Contains(p.Id)).Select(p => p.Id),
                "certificate" => db.Certificates.Where(p => ids.Contains(p.Id)).Select(p => p.Id),
                _ => null
            };
            if (branch is null)
                return false;
            visible = visible is null ? branch : visible.Concat(branch);
        }
        return visible is not null && await visible.CountAsync(ct) == owners.Count;
    }

    private bool JsonRefersTo(LegacyReference row, string path) =>
        row.Json is not null && (row.Type switch
        {
            "project" => RefersTo(GetSchematicUrl(row.Json), path),
            "homelab_post" => TopologyRefersTo(row.Json, path),
            _ => false
        });

    // Select only reference-bearing data, not the full entities.
    private sealed class LegacyReference
    {
        public required string Type { get; init; }
        public int Id { get; init; }
        public string? Url { get; init; }
        public string? Markdown { get; init; }
        public string? DiagramUrl { get; init; }
        public string? Json { get; init; }
    }

    // Start the UNION with its two actual JSONB operands. PostgreSQL resolves
    // pairs from left to right and can otherwise infer text for a NULL-only column.
    private IQueryable<LegacyReference> LegacyReferences() =>
        db.Projects.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.CoverImageUrl != null || p.Content != "" || p.ExtraData != null)
            .Select(p => new LegacyReference { Type = "project", Id = p.Id, Url = p.CoverImageUrl,
                Markdown = p.Content, DiagramUrl = null, Json = p.ExtraData })
        .Concat(db.HomelabPosts.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.CoverImageUrl != null || p.Content != "" || p.NetworkDiagramUrl != null || p.NetworkTopology != null)
            .Select(p => new LegacyReference { Type = "homelab_post", Id = p.Id, Url = p.CoverImageUrl,
                Markdown = p.Content, DiagramUrl = p.NetworkDiagramUrl, Json = p.NetworkTopology }))
        .Concat(db.Media.AsNoTracking().Where(m => m.Url != "")
            .Select(m => new LegacyReference { Type = m.EntityType, Id = m.EntityId, Url = m.Url,
                Markdown = null, DiagramUrl = null, Json = null }))
        .Concat(db.SecurityResearches.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.CoverImageUrl != null || p.Content != "")
            .Select(p => new LegacyReference { Type = "security_research", Id = p.Id, Url = p.CoverImageUrl,
                Markdown = p.Content, DiagramUrl = null, Json = null }))
        .Concat(db.BlogPosts.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.CoverImageUrl != null || p.Content != "")
            .Select(p => new LegacyReference { Type = "blog_post", Id = p.Id, Url = p.CoverImageUrl,
                Markdown = p.Content, DiagramUrl = null, Json = null }))
        .Concat(db.TeamProjects.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.CoverImageUrl != null || p.Content != "")
            .Select(p => new LegacyReference { Type = "team_project", Id = p.Id, Url = p.CoverImageUrl,
                Markdown = p.Content, DiagramUrl = null, Json = null }))
        .Concat(db.Pages.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.CoverImageUrl != null || p.Content != "")
            .Select(p => new LegacyReference { Type = "page", Id = p.Id, Url = p.CoverImageUrl,
                Markdown = p.Content, DiagramUrl = null, Json = null }))
        .Concat(db.Certificates.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.ImageUrl != null)
            .Select(p => new LegacyReference { Type = "certificate", Id = p.Id, Url = p.ImageUrl,
                Markdown = null, DiagramUrl = null, Json = null }));

    // Use the application's existing query filters: they include category visibility
    // and disclosure. Do not duplicate, cache, or bypass those rules here.
    private Task<bool> IsPublicAsync(string type, int id, CancellationToken ct) => type switch
    {
        "project" => db.Projects.AnyAsync(p => p.Id == id, ct),
        "security_research" => db.SecurityResearches.AnyAsync(p => p.Id == id, ct),
        "homelab_post" or "homelab_topology" => db.HomelabPosts.AnyAsync(p => p.Id == id, ct),
        "blog_post" => db.BlogPosts.AnyAsync(p => p.Id == id, ct),
        "team_project" => db.TeamProjects.AnyAsync(p => p.Id == id, ct),
        _ => Task.FromResult(false)
    };

    private static string? GetSchematicUrl(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<ElectronicsExtraData>(json, JsonOptions)?.SchematicUrl; }
        catch (JsonException) { return null; }
    }

    private bool TopologyRefersTo(string? json, string path) =>
        !string.IsNullOrEmpty(json) && NetworkTopologyJsonService.TryNormalize(json, out var topology, out _) &&
        topology?.Nodes.Any(n => RefersTo(n.IconUrl, path) || RefersTo(n.StandaloneImageUrl, path)) == true;

    private bool MarkdownRefersTo(string? markdown, string path) =>
        !string.IsNullOrEmpty(markdown) && Markdown.Parse(markdown, MarkdownPipeline)
            .Descendants<LinkInline>().Any(link => SafeUrlPolicy.IsSafeNavigationUrl(link.Url) && RefersTo(link.Url, path));

    private bool RefersTo(string? url, string path) =>
        UploadPath.TryNormalizeReference(url, publicAuthorities, out var reference) &&
        string.Equals(reference, path, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string[] GetPublicAuthorities(IConfiguration config)
    {
        var origins = config.GetSection("MediaStorage:PublicOrigins").Get<string[]>() ??
            ["https://emecworks.com", "https://www.emecworks.com"];
        return origins.Select(origin =>
        {
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
                throw new InvalidOperationException("MediaStorage:PublicOrigins must contain explicit HTTPS origins only.");
            return uri.Authority;
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}

public static class UploadPath
{
    public static bool IsUploadRequest(PathString path)
    {
        var value = path.Value ?? "";
        // Claim alternate separators/encodings too; they must not fall through to
        // Windows static-file interpretation without the upload guard.
        return value.TrimStart('/').StartsWith("uploads", StringComparison.OrdinalIgnoreCase) ||
               Uri.UnescapeDataString(value).Replace('\\', '/').TrimStart('/').StartsWith("uploads", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryNormalizeReference(string? url, IReadOnlyCollection<string> publicAuthorities, out string path)
    {
        path = "";
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048 || url.Contains('\\') || url.Any(char.IsControl)) return false;
        var value = url.Trim();
        Uri? uri;
        var isAbsolute = Uri.TryCreate(value, UriKind.Absolute, out var absolute);
        if (!value.StartsWith("//") && (value.StartsWith('/') || !isAbsolute))
        {
            // Public detail routes are one directory deep (/blog/{slug}, /pages/{slug},
            // etc.). Match the browser's resolution of ../uploads and dot segments.
            if (!Uri.TryCreate(new Uri("https://upload-reference.invalid/content/"), value, out uri)) return false;
        }
        else
        {
            uri = absolute;
            if (uri == null || (uri.Scheme != "https" && uri.Scheme != "http") ||
                uri.UserInfo.Length != 0 || !publicAuthorities.Contains(uri.Authority, StringComparer.OrdinalIgnoreCase)) return false;
        }
        path = Uri.UnescapeDataString(uri.AbsolutePath);
        return IsCanonicalPath(path);
    }

    public static bool IsCanonicalPath(string path) =>
        path.Length <= 2048 && path.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase) &&
        !path.Any(char.IsControl) && !path.Contains('\\') && !path.Contains('%') && !path.Contains(':') &&
        !path.Split('/').Skip(1).Any(s => s.Length == 0 || s is "." or ".." || s.EndsWith('.') || s.EndsWith(' '));
}
