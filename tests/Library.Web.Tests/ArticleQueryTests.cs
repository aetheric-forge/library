using System.Text.Json;
using AethericForge.Runtime.Institutions.Abstractions.Primitives;
using AethericForge.Runtime.Models.Authorities;
using AethericForge.Runtime.Models.Library.Articles;
using AethericForge.Runtime.Providers.Knowledge.InMemory;
using AethericForge.Runtime.Services.Knowledge;
using AethericForge.Runtime.Services.Library;
using Library.Web.Plugin;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public class ArticleQueryTests
{
    private static readonly QueryActor Actor = new(Guid.NewGuid(), Guid.NewGuid(), "issuer", "subject", "client", Guid.NewGuid());
    private static readonly ArticleAgent Writer = new() { DisplayName = "Editor" };
    private static readonly IInstitutionQueries Module = new LibraryWebFactory();
    private static readonly InstitutionQuery Search = Module.Queries.Single(q => q.Contract.Definition.Name == "search");
    private static readonly InstitutionQuery Read = Module.Queries.Single(q => q.Contract.Definition.Name == "read");

    private static CapabilityRequest Request(InstitutionQuery query, object? input = null) =>
        new(Actor, "library", "library." + query.Contract.Definition.Name, OperationKind.Query,
            query.Contract.Permission, input == null ? null : JsonSerializer.SerializeToElement(input));

    [Fact]
    public async Task Published_queries_require_participation_and_drafts_require_a_policy()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        foreach (var command in Module.Commands)
            Assert.False(await command.Contract.AuthorizeAsync(services, new(Actor, "library", "library." + command.Contract.Definition.Name,
                OperationKind.Command, command.Contract.Permission, null), default));
        foreach (var query in new[] { Search, Read })
        {
            var request = Request(query);
            var authorize = query.Contract.AuthorizeAsync;
            Assert.True(await authorize(services, request, default));
            Assert.False(await authorize(services, request with { Institution = "world-forge" }, default));
            Assert.False(await authorize(services, request with { Actor = Actor with { ParticipantId = Guid.Empty } }, default));
        }
    }

    [Theory]
    [InlineData(ArticleVisibility.Campus, true)]
    [InlineData(ArticleVisibility.Public, true)]
    [InlineData(ArticleVisibility.Private, false)]
    [InlineData(ArticleVisibility.Unlisted, false)]
    public async Task Visibility_is_rechecked_on_each_call(ArticleVisibility visibility, bool exposed)
    {
        var knowledge = new KnowledgeService([new InMemoryKnowledgeProvider("ForgeCampus")],
            new Team<AethericForge.Runtime.Abstractions.Interfaces.Knowledge.Services.ICuratorClerk>([]));
        var options = new ArticleLibraryOptions { KnowledgeScheme = "ForgeCampus", Authority = new() { Id = "forge-library", Name = "Library" } };
        var library = new ArticleLibrary(knowledge, options);
        using var services = new ServiceCollection().AddSingleton<IArticleLibrary>(library).BuildServiceProvider();
        var article = await library.CreateAsync(new Article {
            Identity = new() { Title = "Sample", Slug = "sample" },
            Publication = new() { Visibility = visibility },
            Content = new() { Body = "Article text", Notes = [new() { Text = "Internal" }] },
            Provenance = new() { Authority = options.Authority, CreatedBy = Writer, UpdatedBy = Writer }
        });
        var id = article.Identity.CanonicalId;
        async Task Check(bool visible)
        {
            var page = JsonSerializer.SerializeToElement(await Search.ReadAsync(services, Request(Search, new { text = "SAMP" }), default), JsonSerializerOptions.Web);
            var result = await Read.ReadAsync(services, Request(Read, new { id }), default);
            if (!visible)
            {
                Assert.Equal(0, page.GetArrayLength());
                Assert.Equal(new ApplicationFailure("article_unavailable"), result);
                return;
            }
            Assert.Equal(id, Assert.Single(page.EnumerateArray()).GetProperty("id").GetGuid());
            var body = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web);
            Assert.Equal("Article text", body.GetProperty("body").GetString());
            Assert.DoesNotContain("Internal", body.GetRawText());
            Assert.DoesNotContain("Editor", body.GetRawText());
        }
        await Check(false);
        foreach (var state in new[] { ArticlePublicationState.InReview, ArticlePublicationState.Approved,
            ArticlePublicationState.Published, ArticlePublicationState.Withdrawn })
        {
            await library.TransitionAsync(id, state, Writer);
            await Check(exposed && state == ArticlePublicationState.Published);
        }
        Assert.Equal(new ApplicationFailure("article_unavailable"),
            await Read.ReadAsync(services, Request(Read, new { id = Guid.NewGuid() }), default));
        Assert.Equal(new ApplicationFailure("invalid_search"),
            await Search.ReadAsync(services, Request(Search, new { offset = -1 }), default));
    }
}
