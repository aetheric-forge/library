using MongoDB.Driver;

namespace Library.Web.Plugin;

internal sealed record DraftEdit(string Operation, string Principal, string Participant,
    string Issuer, string Subject, string? Client, string Correlation, DateTime At, string Title, string Body);

internal sealed record Draft(string Id, string Author, int Revision, DraftEdit[] History)
{
    public const int MaxRevisions = 64;
}

internal sealed class DraftStore(IMongoDatabase database)
{
    private readonly IMongoCollection<Draft> drafts = database.GetCollection<Draft>("library_mcp_drafts");

    internal async Task<List<DraftPreview>> PreviewsAsync(string[] authors, int page, CancellationToken ct)
    {
        if (authors.Length == 0) return [];
        return await drafts.Aggregate().Match(d => authors.Contains(d.Author))
            .Project(d => new DraftPreview(d.Id, d.Author, d.History[d.Revision - 1].Title,
                d.Revision, d.History[d.Revision - 1].At))
            .SortByDescending(d => d.Updated).ThenBy(d => d.Id)
            .Skip((page - 1) * BrowserDrafts.PageSize).Limit(BrowserDrafts.PageSize + 1).ToListAsync(ct);
    }

    public Task<List<DraftHeader>> ListAsync(string[] authors, int offset, CancellationToken ct) =>
        drafts.Find(d => authors.Contains(d.Author)).SortBy(d => d.Id).Skip(offset).Limit(25)
            .Project(d => new DraftHeader(d.Id, d.Revision, d.History[d.Revision - 1].Title)).ToListAsync(ct);

    public async Task<Draft?> ReadAsync(string id, string[] authors, CancellationToken ct) =>
        await drafts.Find(d => d.Id == id && authors.Contains(d.Author)).FirstOrDefaultAsync(ct);

    public async Task<bool> CreateAsync(Draft draft, CancellationToken ct)
    {
        try
        {
            await drafts.InsertOneAsync(draft, cancellationToken: ct);
            return true;
        }
        catch (MongoWriteException e) when (e.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    public async Task<bool> AppendAsync(Draft current, DraftEdit edit, CancellationToken ct)
    {
        var result = await drafts.UpdateOneAsync(d => d.Id == current.Id && d.Author == current.Author &&
            d.Revision == current.Revision, Builders<Draft>.Update.Push(d => d.History, edit)
                .Inc(d => d.Revision, 1), cancellationToken: ct);
        return result.ModifiedCount == 1;
    }
}

internal sealed record DraftHeader(string Id, int Revision, string Title);
