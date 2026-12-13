using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bever.AspNetCore;

public interface IBeverDatabaseProvider
{
    Task<IReadOnlyList<JsonObject>> ListAsync(BeverEntityContext entity, CancellationToken cancellationToken);

    Task<JsonObject?> GetAsync(BeverEntityContext entity, string id, CancellationToken cancellationToken);

    Task<JsonObject> CreateAsync(BeverEntityContext entity, JsonObject values, CancellationToken cancellationToken);

    Task<JsonObject?> PatchAsync(BeverEntityContext entity, string id, JsonObject values, CancellationToken cancellationToken);

    /// <summary>
    /// Patches the record only while it is unchanged since it was read (its <c>modifiedOn</c> still equals
    /// <paramref name="modifiedOn"/>), atomically, so a decision made on the stored record (a <c>When</c> condition, a
    /// transition's From state) cannot be applied to a record that changed meanwhile. Null when missing, deleted, or changed.
    /// </summary>
    Task<JsonObject?> PatchIfUnchangedAsync(BeverEntityContext entity, string id, string modifiedOn, JsonObject values, CancellationToken cancellationToken);

    /// <summary>Soft-deletes the record only while it is unchanged since it was read; false when missing, deleted, or changed.</summary>
    Task<bool> DeleteIfUnchangedAsync(BeverEntityContext entity, string id, string modifiedOn, string? actorId, CancellationToken cancellationToken);

    Task<bool> DeleteAsync(BeverEntityContext entity, string id, string? actorId, CancellationToken cancellationToken);

    Task<BeverLookupResult> LookupAsync(BeverLookupRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<BeverLookupItem>> HydrateLookupAsync(BeverLookupHydrationRequest request, CancellationToken cancellationToken);
}

public sealed record BeverLookupRequest(
    BeverEntityContext Entity,
    string LabelField,
    IReadOnlyList<string> SearchFields,
    string NormalizedSearch,
    int Limit,
    string? Cursor,
    BeverRowScope? Scope = null,
    string Picker = "");

public sealed record BeverLookupHydrationRequest(
    BeverEntityContext Entity,
    string LabelField,
    IReadOnlyList<string> Ids,
    BeverRowScope? Scope = null);

/// <summary>
/// Rows a caller may see when not all rows are visible: rows whose owner field holds the actor's
/// identity ID, rows granted by ID, and rows a conditional ('When') rule allows. A null scope means
/// every non-deleted row. The actor is null for a signed-out caller allowed only by conditional rules.
/// </summary>
public sealed record BeverRowScope(string? ActorId, IReadOnlyList<string> OwnerFields, IReadOnlyList<string> RecordIds, IReadOnlyList<BeverScopeCondition>? Conditions = null)
{
    public bool Allows(JsonObject record) =>
        OwnerFields.Any(field => HoldsActor(record, field)) ||
        (record["id"] is JsonValue id && id.TryGetValue<string>(out var recordId) && RecordIds.Contains(recordId, StringComparer.Ordinal)) ||
        (Conditions ?? []).Any(condition => (condition.OwnerField is null || HoldsActor(record, condition.OwnerField)) &&
            BeverEntityValidator.Evaluate(condition.Condition, condition.Model, condition.Entity, record) == true);

    /// <summary>Whether <see cref="Fields"/> names a path through a relationship, which only the runtime can resolve.</summary>
    public bool ReadsPaths => Fields.Any(name => name.Contains('/'));

    /// <summary>The fields <see cref="Allows"/> reads, which a provider must load for each row it filters.</summary>
    public IEnumerable<string> Fields =>
        OwnerFields.Concat((Conditions ?? []).SelectMany(condition => condition.Fields)).Distinct(StringComparer.Ordinal);

    // An owner field may be a path through relationships ('Claim/Employee'), read from the record's resolved values.
    private bool HoldsActor(JsonObject record, string field) =>
        ActorId is not null && BeverPaths.Read(record, field) is JsonValue value && value.TryGetValue<string>(out var owner) && owner == ActorId;
}

/// <summary>
/// A conditional rule in a row scope: rows where <see cref="Condition"/> holds and, when set, <see cref="OwnerField"/>
/// (a field or a path such as <c>Claim/Employee</c>) holds the actor.
/// </summary>
public sealed record BeverScopeCondition(Bever.Model.BeverModel Model, Bever.Model.EntityModel Entity, Bever.Model.ExpressionModel Condition, string? OwnerField)
{
    public IEnumerable<string> Fields =>
        BeverPaths.Of(Condition).Select(BeverPaths.Text).Concat(OwnerField is null ? [] : [OwnerField]);
}

public sealed record BeverLookupResult(IReadOnlyList<BeverLookupItem> Items, string? NextCursor);

public sealed record BeverLookupItem(string Id, string Label);
