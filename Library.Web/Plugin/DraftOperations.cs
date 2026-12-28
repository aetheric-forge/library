using System.Text;
using System.Text.Json;
using AethericForge.Runtime.Institutions.Abstractions.Models;
using AethericForge.Runtime.Institutions.Abstractions.Primitives;
using Access = System.Func<AethericForge.Runtime.Institutions.Abstractions.Primitives.QueryActor,
    System.Threading.CancellationToken, System.Threading.Tasks.Task<System.Guid[]>>;

namespace Library.Web.Plugin;

internal static class DraftOperations
{
    internal static readonly CapabilityDefinition List = new("drafts", "List drafts as author or current operator.");
    internal static readonly CapabilityDefinition Read = new("draft", "Read a draft as author or current operator.");
    internal static readonly CapabilityDefinition Create = new("create-draft", "Create a private Markdown draft.");
    internal static readonly CapabilityDefinition Revise = new("revise-draft", "Revise a private Markdown draft.");
    private const string Permission = "Library.AuthorOrOperator";
    private const string Limits = "Use a fresh UUID operationId per edit. Retry unchanged. Title up to 200 characters, Markdown up to 128 KiB, 64 revisions.";
    private static readonly ContractField Id = new("id", FieldType.String);
    private static readonly ContractField Revision = new("revision", FieldType.Integer);
    private static readonly ContractField Title = new("title", FieldType.String);
    private static readonly ContractField Body = new("body", FieldType.String);
    private static readonly ContractField Operation = new("operationId", FieldType.String);
    private static readonly ResultContract Saved = new("DraftSaved", [Id, Revision]);

    internal static readonly InstitutionQuery[] Queries =
    [
        new(new("library", List, OperationKind.Query, [new("offset", FieldType.Integer, false)],
            new("DraftHeader", [Id, Revision, Title], true), Permission, "draft", "Pages of 25. Zero-based offset.", Eligible), ListAsync),
        new(new("library", Read, OperationKind.Query, [Id], new("Draft", [Id, Revision, Title, Body]),
            Permission, "draft", "Current Markdown revision by UUID.", Eligible), ReadAsync)
    ];
    internal static readonly InstitutionCommand[] Commands =
    [
        new(new("library", Create, OperationKind.Command, [Operation, Title, Body], Saved, Permission, "draft", Limits, Eligible), SaveAsync),
        new(new("library", Revise, OperationKind.Command, [Id, Revision, Operation, Title, Body], Saved, Permission, "draft", Limits, Eligible), SaveAsync)
    ];

    private static async Task<string[]> Authors(IServiceProvider services, CapabilityRequest req, CancellationToken ct)
    {
        if (req.Institution != "library" || req.Permission != Permission ||
            req.Actor.ParticipantId == Guid.Empty || req.Actor.PrincipalId == Guid.Empty ||
            services.GetKeyedService<Access>("Library.DraftAuthors") is not { } access) return [];
        var ids = await access(req.Actor, ct);
        return ids.Contains(req.Actor.ParticipantId) ? ids.Select(id => id.ToString("D")).ToArray() : [];
    }

    private static async Task<bool> Eligible(IServiceProvider sp, CapabilityRequest req, CancellationToken ct) =>
        (await Authors(sp, req, ct)).Length > 0;

    private static readonly ApplicationFailure Missing = new("draft_unavailable");
    private static readonly ApplicationFailure Conflict = new("revision_changed", true);

    private static string? Uuid(JsonElement args, string key) =>
        Guid.TryParseExact(args.GetProperty(key).GetString(), "D", out var id) && id != Guid.Empty ? id.ToString("D") : null;

    private static async Task<object> ListAsync(IServiceProvider sp, CapabilityRequest req, CancellationToken ct)
    {
        var offset = req.Arguments!.Value.TryGetProperty("offset", out var start) ? start.GetInt64() : 0;
        if (offset is < 0 or > int.MaxValue) return new ApplicationFailure("invalid_offset");
        return await sp.GetRequiredService<DraftStore>().ListAsync(await Authors(sp, req, ct), (int)offset, ct);
    }

    private static async Task<object> ReadAsync(IServiceProvider sp, CapabilityRequest req, CancellationToken ct)
    {
        if (Uuid(req.Arguments!.Value, "id") is not { } id) return Missing;
        var draft = await sp.GetRequiredService<DraftStore>().ReadAsync(id, await Authors(sp, req, ct), ct);
        if (draft == null) return Missing;
        var edit = draft.History[^1];
        return new { id, draft.Revision, edit.Title, edit.Body };
    }

    private static async Task<object> SaveAsync(IServiceProvider sp, CapabilityRequest req, CancellationToken ct)
    {
        var args = req.Arguments!.Value;
        var title = args.GetProperty("title").GetString()!;
        var body = args.GetProperty("body").GetString()!;
        if (Uuid(args, "operationId") is not { } operation || string.IsNullOrWhiteSpace(title) ||
            title.Length > 200 || Encoding.UTF8.GetByteCount(body) > 131072)
            return new ApplicationFailure("invalid_edit");

        var authors = await Authors(sp, req, ct);
        if (authors.Length == 0) return Missing;
        var actor = req.Actor;
        var editor = actor.ParticipantId.ToString("D");
        var edit = new DraftEdit(operation, actor.PrincipalId.ToString("D"), editor, actor.Issuer, actor.Subject,
            actor.Client, actor.Correlation.ToString("D"), DateTime.UtcNow, title, body);
        var store = sp.GetRequiredService<DraftStore>();
        var create = req.Capability == "library.create-draft";
        // Scope create retries to the authenticated author, independent of the client correlation.
        var id = create ? new Guid(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(editor + "/" + operation)).AsSpan(0, 16)).ToString("D") : Uuid(args, "id");
        if (id == null) return Missing;
        var expected = create ? 0 : args.GetProperty("revision").GetInt64();
        if (!create && expected is < 1 or > Draft.MaxRevisions) return new ApplicationFailure("invalid_revision");

        if (create && await store.CreateAsync(new(id, editor, 1, [edit]), ct)) return new { id, revision = 1 };
        var draft = await store.ReadAsync(id, authors, ct);
        if (draft == null) return Missing;
        var index = Array.FindIndex(draft.History, e => e.Participant == editor && e.Operation == operation);
        if (index >= 0)
        {
            var original = draft.History[index];
            if (index != expected || original.Title != title || original.Body != body)
                return new ApplicationFailure("operation_reused", true);
            return new { id, revision = index + 1 };
        }
        if (create || expected != draft.Revision) return Conflict;
        if (expected == Draft.MaxRevisions) return new ApplicationFailure("revision_limit");
        if (!await store.AppendAsync(draft, edit, ct)) return Conflict;
        return new { id, revision = expected + 1 };
    }
}
