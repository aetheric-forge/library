using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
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

    [MongoFact]
    public async Task Browser_separates_my_drafts_and_agents_and_rechecks_direct_links()
    {
        var db = new MongoClient("mongodb://127.0.0.1:27017/?directConnection=true&serverSelectionTimeoutMS=6000")
            .GetDatabase("test_library_" + Guid.NewGuid().ToString("N"));
        var store = new DraftStore(db);
        var me = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var assigned = true;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(store);
        services.AddScoped<BrowserDrafts>();
        services.AddKeyedSingleton<Func<ClaimsPrincipal, CancellationToken, Task<(Guid Caller, Dictionary<Guid, string> Authors)>>>(
            "Library.BrowserAuthors", (_, _) =>
            {
                var authors = new Dictionary<Guid, string> { [me] = "Operator" };
                if (assigned) authors[agent] = "Athena";
                return Task.FromResult((me, authors));
            });
        await using var provider = services.BuildServiceProvider();
        async Task<Guid> Create(Guid author, string title)
        {
            var id = Guid.NewGuid();
            var edit = new DraftEdit("op", "principal", author.ToString(), "issuer", "sub", null, "correlation",
                DateTime.UtcNow, title, "Private <script>alert(1)</script>");
            Assert.True(await store.CreateAsync(new(id.ToString(), author.ToString(), 1, [edit]), default));
            return id;
        }
        var mine = await Create(me, "Field notes");
        var theirs = await Create(agent, "The Purpose of the Library");
        var hidden = await Create(Guid.NewGuid(), "Unrelated title");
        var current = await store.ReadAsync(theirs.ToString(), [agent.ToString()], default);
        Assert.True(await store.AppendAsync(current!, current!.History[0] with
            { Title = "Revised by operator", Participant = me.ToString() }, default));

        async Task<string> Render(Guid? id = null)
        {
            await using var scope = provider.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            await using var renderer = new HtmlRenderer(sp, sp.GetRequiredService<ILoggerFactory>());
            var context = new DefaultHttpContext { RequestServices = sp };
            return await renderer.Dispatcher.InvokeAsync(async () =>
            {
                RenderFragment page = builder =>
                {
                    builder.OpenComponent<Library.Web.Pages.MyDrafts>(0);
                    builder.AddAttribute(1, "DraftId", id);
                    builder.CloseComponent();
                };
                var result = await renderer.RenderComponentAsync<CascadingValue<HttpContext>>(
                    ParameterView.FromDictionary(new Dictionary<string, object?>
                    {
                        ["Value"] = context, ["ChildContent"] = page, ["IsFixed"] = true
                    }));
                Assert.Equal("private, no-store", context.Response.Headers.CacheControl.ToString());
                var html = result.ToHtmlString();
                Assert.DoesNotContain("<script>", html);
                return System.Net.WebUtility.HtmlDecode(html);
            });
        }

        var list = await Render();
        var groups = list.Split("Written by agents I operate");
        Assert.Equal(2, groups.Length);
        Assert.Contains("Written by me", groups[0]);
        Assert.Contains("Field notes", groups[0]);
        Assert.DoesNotContain("Revised by operator", groups[0]);
        Assert.Contains("Agent · Athena", groups[1]);
        Assert.Contains("Revised by operator", groups[1]);
        Assert.DoesNotContain("Unrelated title", list);
        Assert.DoesNotContain("alert(1)", list);
        Assert.Contains("Written by you", await Render(mine));
        var reader = await Render(theirs);
        Assert.Contains("Agent · Athena", reader);
        Assert.Contains("Revision 2", reader);
        Assert.Contains("Private <script>alert(1)</script>", reader);
        assigned = false;
        Assert.DoesNotContain("Revised by operator", await Render());
        Assert.Equal(await Render(hidden), await Render(theirs));
        Assert.Contains("This draft is unavailable", await Render(theirs));
    }
}
