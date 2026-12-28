using AethericForge.Runtime.Institutions.Abstractions.Primitives;
using Library.Web.Plugin;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using System.Text.Json;
using Xunit;

public class DraftTests
{
    private sealed class MongoFactAttribute : FactAttribute
    {
        public MongoFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("LIBRARY_TEST_MONGO") != "1")
                Skip = "Requires disposable loopback MongoDB. Set LIBRARY_TEST_MONGO=1.";
        }
    }

    [MongoFact]
    public async Task Drafts_follow_current_access_and_preserve_edits_under_contention()
    {
        var db = new MongoClient("mongodb://127.0.0.1:27017/?directConnection=true&serverSelectionTimeoutMS=6000")
            .GetDatabase("test_library_" + Guid.NewGuid().ToString("N"));
        var author = new QueryActor(Guid.NewGuid(), Guid.NewGuid(), "issuer", "author", "client", Guid.NewGuid());
        var editor = new QueryActor(Guid.NewGuid(), Guid.NewGuid(), "issuer", "operator", "client", Guid.NewGuid());
        bool assigned = false;
        var services = new ServiceCollection();
        services.AddSingleton(new DraftStore(db));
        services.AddKeyedSingleton<Func<QueryActor, CancellationToken, Task<Guid[]>>>("Library.DraftAuthors",
            (actor, _) => Task.FromResult(assigned && actor == editor
                ? new[] { editor.ParticipantId, author.ParticipantId } : new[] { actor.ParticipantId }));
        using var provider = services.BuildServiceProvider();
        IInstitutionQueries module = new LibraryWebFactory();
        async Task<JsonElement> Call(QueryActor actor, string name, object input)
        {
            var query = module.Queries.SingleOrDefault(q => q.Contract.Definition.Name == name);
            var command = module.Commands.SingleOrDefault(c => c.Contract.Definition.Name == name);
            var contract = query?.Contract ?? command!.Contract;
            var request = new CapabilityRequest(actor, "library", "library." + name, contract.Kind,
                contract.Permission, JsonSerializer.SerializeToElement(input));
            Assert.True(await contract.AuthorizeAsync(provider, request, default));
            var handler = query?.ReadAsync ?? command!.ExecuteAsync;
            return JsonSerializer.SerializeToElement(await handler(provider, request, default), JsonSerializerOptions.Web);
        }

        var create = new { operationId = Guid.NewGuid(), title = "Original", body = "Secret" };
        var first = await Call(author, "create-draft", create);
        var id = first.GetProperty("id").GetString();
        Assert.Equal(id, (await Call(author, "create-draft", create)).GetProperty("id").GetString());
        Assert.Equal("operation_reused", (await Call(author, "create-draft", create with { body = "Changed" })).GetProperty("code").GetString());
        Assert.Equal("Secret", (await Call(author, "draft", new { id })).GetProperty("body").GetString());
        Assert.Empty((await Call(editor, "drafts", new {})).EnumerateArray());
        var edit = new { id, revision = 1, operationId = Guid.NewGuid(), title = "New", body = "New text" };
        Assert.Equal("draft_unavailable", (await Call(editor, "draft", new { id })).GetProperty("code").GetString());
        Assert.Equal("draft_unavailable", (await Call(editor, "revise-draft", edit)).GetProperty("code").GetString());
        assigned = true;
        Assert.Single((await Call(editor, "drafts", new {})).EnumerateArray());
        var variants = new[] { edit, edit with { operationId = Guid.NewGuid(), body = "Other" } };
        var results = await Task.WhenAll(variants.Select(v => Call(editor, "revise-draft", v)));
        Assert.Single(results.Where(r => r.TryGetProperty("code", out var c) && c.GetString() == "revision_changed"));
        var winner = variants[Array.FindIndex(results, r => r.TryGetProperty("revision", out _))];
        Assert.Equal(2, (await Call(editor, "revise-draft", winner)).GetProperty("revision").GetInt32());
        Assert.Equal(winner.body, (await Call(author, "draft", new { id })).GetProperty("body").GetString());
        Assert.Equal("New", (await Call(editor, "drafts", new {}))[0].GetProperty("title").GetString());
        assigned = false;
        Assert.Equal("draft_unavailable", (await Call(editor, "draft", new { id })).GetProperty("code").GetString());
        var record = await provider.GetRequiredService<DraftStore>().ReadAsync(id!, [author.ParticipantId.ToString()], default);
        Assert.Equal(author.ParticipantId.ToString(), record!.Author);
        Assert.Equal(2, record.History.Length);
        Assert.Equal(editor.PrincipalId.ToString(), record.History[1].Principal);
    }
}
