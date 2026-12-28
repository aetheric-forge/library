using System.Security.Claims;

namespace Library.Web.Plugin;

internal sealed record DraftPreview(string Id, string Author, string Title, int Revision, DateTime Updated);
internal sealed record DraftSection(string Heading, string Empty, List<DraftPreview> Items, int Page, string Parameter);

internal sealed class BrowserDrafts(IServiceProvider services, DraftStore store)
{
    internal const int PageSize = 20;

    internal async Task<(Guid Caller, Dictionary<Guid, string> Authors)> ResolveAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var resolve = services.GetKeyedService<Func<ClaimsPrincipal, CancellationToken, Task<(Guid Caller, Dictionary<Guid, string> Authors)>>>("Library.BrowserAuthors");
        if (resolve == null) throw new InvalidOperationException("Missing Library browser policy.");
        var access = await resolve(user, ct);
        if (access.Caller == Guid.Empty || !access.Authors.ContainsKey(access.Caller))
            throw new UnauthorizedAccessException();
        return access;
    }

    internal async Task<DraftSection[]> ListAsync(Guid caller, Dictionary<Guid, string> authors,
        int mine, int agents, CancellationToken ct)
    {
        var others = authors.Keys.Where(id => id != caller).Select(id => id.ToString("D")).ToArray();
        return [
            new("Written by me", "You haven’t created any MCP drafts yet.",
                await store.PreviewsAsync([caller.ToString("D")], mine, ct), mine, "mine"),
            new("Written by agents I operate", "No drafts from agents you currently operate.",
                await store.PreviewsAsync(others, agents, ct), agents, "agents")
        ];
    }
}
