using AethericForge.Runtime.Institutions.Abstractions.Models;
using AethericForge.Runtime.Institutions.Abstractions.Primitives;
using AethericForge.Runtime.Models.Library.Articles;
using AethericForge.Runtime.Services.Library;

namespace Library.Web.Plugin;

internal static class ArticleQueries
{
    internal static readonly CapabilityDefinition Search = new("search", "Search published article titles.");
    internal static readonly CapabilityDefinition Read = new("read", "Read a published article by canonical ID.");
    private const string Permission = "Library.Participant";
    private static readonly ContractField[] Summary =
        [new("id", FieldType.String), new("title", FieldType.String), new("revision", FieldType.Integer)];

    internal static readonly IReadOnlyCollection<InstitutionQuery> All =
    [
        new(new("library", Search, OperationKind.Query,
            [new("text", FieldType.String, false), new("offset", FieldType.Integer, false)],
            new("ArticleSummary", Summary, Many: true), Permission, "library",
            "Campus and public publications only. Up to 25 results, zero-based offset, 200 character search.",
            Eligible), SearchAsync),
        new(new("library", Read, OperationKind.Query, [new("id", FieldType.String)],
            new("Article", [.. Summary, new("body", FieldType.String), new("format", FieldType.String)]),
            Permission, "library", "Campus and public publications only. Supply a canonical GUID.", Eligible), ReadAsync)
    ];

    // Campus resolves active participation for this institution on each RPC.
    private static Task<bool> Eligible(IServiceProvider services, CapabilityRequest request, CancellationToken ct) =>
        Task.FromResult(request.Institution == "library" && request.Kind == OperationKind.Query &&
            request.Permission == Permission && request.Capability is "library.search" or "library.read" &&
            request.Actor.ParticipantId != Guid.Empty && request.Actor.PrincipalId != Guid.Empty);

    private static bool Visible(Article article) => article.Publication is
        { State: ArticlePublicationState.Published, Visibility: ArticleVisibility.Campus or ArticleVisibility.Public };

    private static async Task<object> SearchAsync(IServiceProvider services, CapabilityRequest request, CancellationToken ct)
    {
        var args = request.Arguments!.Value;
        var text = args.TryGetProperty("text", out var term) ? term.GetString()! : "";
        var offset = args.TryGetProperty("offset", out var start) ? start.GetInt64() : 0;
        if (text.Length > 200 || offset is < 0 or > int.MaxValue)
            return new ApplicationFailure("invalid_search");
        var articles = await services.GetRequiredService<IArticleLibrary>().ListAsync(ct);
        return articles.Where(Visible)
            .Where(a => a.Identity.Title.Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Identity.Title, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Identity.CanonicalId)
            .Skip((int)offset).Take(25)
            .Select(a => new { id = a.Identity.CanonicalId, a.Identity.Title, a.Publication.Revision }).ToArray();
    }

    private static async Task<object> ReadAsync(IServiceProvider services, CapabilityRequest request, CancellationToken ct)
    {
        if (!Guid.TryParseExact(request.Arguments!.Value.GetProperty("id").GetString(), "D", out var id) || id == Guid.Empty)
            return new ApplicationFailure("invalid_id");
        var article = await services.GetRequiredService<IArticleLibrary>().GetAsync(id, ct);
        if (article is null || !Visible(article)) return new ApplicationFailure("article_unavailable");
        return new { id, article.Identity.Title, article.Publication.Revision, article.Content.Body,
            format = article.Content.BodyFormat };
    }
}
