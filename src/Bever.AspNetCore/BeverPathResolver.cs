using System.Text.Json;
using System.Text.Json.Nodes;
using Bever.Model;

namespace Bever.AspNetCore;

// Resolves field paths through relationships ('Claim/Department/Head') for the server's own decisions: rules,
// When conditions, owner rules, row scope, ordering, and search. Resolution ignores what the caller may read
// and its values are never returned; '_resolved' is removed before a record leaves the server.
// Limitation: every hop loads the target entity's whole table once per call, like unpaged lists; join in the provider when lists get paging.
internal sealed class BeverPathResolver(BeverRuntime runtime, IBeverDatabaseProvider database)
{
    private readonly Dictionary<EntityModel, IReadOnlyList<string[]>> requiredPaths = [];

    public BeverModel Model => runtime.Model;

    internal BeverRuntime Runtime => runtime;

    internal IBeverDatabaseProvider Database => database;

    // Every path through a relationship that the runtime reads on records of this entity.
    public IReadOnlyList<string[]> RequiredPaths(EntityModel entity)
    {
        lock (requiredPaths)
        {
            if (requiredPaths.TryGetValue(entity, out var cached))
            {
                return cached;
            }
        }

        var actions = runtime.Model.Actions.Where(action => action.Entity == entity.Name).ToList();
        var paths = actions.SelectMany(action => action.Authorizations)
            .SelectMany(rule => (rule.Path is null ? [] : new[] { (IReadOnlyList<string>)rule.Path.Segments }).Concat(rule.Condition is null ? [] : BeverPaths.Of(rule.Condition)))
            .Concat(actions.Select(action => action.OrderBy?.Path?.Segments).OfType<IReadOnlyList<string>>())
            .Concat(actions.SelectMany(action => action.SearchBy ?? []).Select(path => (IReadOnlyList<string>)path.Segments))
            .Concat(entity.Rules.SelectMany(rule => BeverPaths.Of(rule.Condition!)))
            .Where(path => path.Count > 1)
            .DistinctBy(BeverPaths.Text)
            .Select(path => path.ToArray())
            .ToList();
        lock (requiredPaths)
        {
            requiredPaths[entity] = paths;
        }

        return paths;
    }

    // A path that returns to one of these records (a self-referencing parent) reads the record as given, the same
    // snapshot the caller authorizes and returns, never a version reloaded later.
    public Task ResolveAsync(BeverEntityContext entity, IReadOnlyList<JsonObject> records, CancellationToken cancellationToken) =>
        ResolveAsync(entity.Model, records, RequiredPaths(entity.Model), Snapshot(entity.Model, records), cancellationToken);

    internal Tables Snapshot(EntityModel entity, IReadOnlyList<JsonObject> records)
    {
        var tables = new Tables(this);
        foreach (var record in records)
        {
            tables.Override(entity, record);
        }

        return tables;
    }

    // A copy of a record (stored, or a request's values) that carries its resolved paths, for rules and authorization.
    public async Task<JsonObject> ResolvedCopyAsync(BeverEntityContext entity, JsonObject record, CancellationToken cancellationToken)
    {
        var copy = record.DeepClone().AsObject();
        copy.Remove(BeverPaths.ResolvedProperty);
        // A path that leads back to this record (a task's Parent being itself) reads the proposed values, not the stored ones.
        var tables = new Tables(this);
        tables.Override(entity.Model, copy);
        await ResolveAsync(entity.Model, [copy], RequiredPaths(entity.Model), tables, cancellationToken).ConfigureAwait(false);
        return copy;
    }

    internal async Task ResolveAsync(EntityModel entity, IReadOnlyList<JsonObject> records, IReadOnlyList<string[]> paths, Tables tables, CancellationToken cancellationToken)
    {
        if (paths.Count == 0)
        {
            return;
        }

        foreach (var record in records)
        {
            var resolved = record[BeverPaths.ResolvedProperty] as JsonObject ?? [];
            foreach (var path in paths)
            {
                var target = await FollowAsync(entity, record, path[..^1], tables, cancellationToken).ConfigureAwait(false);
                // A path that cannot be followed (an empty or deleted hop) is left out, which conditions read as unknown;
                // a followed path whose field is empty is present with null.
                if (target is null)
                {
                    resolved.Remove(BeverPaths.Text(path));
                }
                else
                {
                    resolved[BeverPaths.Text(path)] = target.Value.Record[JsonNamingPolicy.CamelCase.ConvertName(path[^1])]?.DeepClone();
                }
            }

            record[BeverPaths.ResolvedProperty] = resolved;
        }
    }

    // The record a chain of relationships leads to, or null when a hop is empty or its target is gone.
    internal async Task<(EntityModel Entity, JsonObject Record)?> FollowAsync(EntityModel entity, JsonObject record, IReadOnlyList<string> hops, Tables tables, CancellationToken cancellationToken)
    {
        var current = (Entity: entity, Record: record);
        foreach (var hop in hops)
        {
            var field = current.Entity.Fields.First(candidate => candidate.Name == hop);
            var target = runtime.Model.Entities.First(candidate => candidate.Name == field.Type!.Targets[0]);
            if (current.Record[JsonNamingPolicy.CamelCase.ConvertName(hop)] is not JsonValue value || !value.TryGetValue<string>(out var id) ||
                !(await tables.GetAsync(target, cancellationToken).ConfigureAwait(false)).TryGetValue(id, out var next))
            {
                return null;
            }

            current = (target, next);
        }

        return current;
    }

    // Lookups and hydration whose search fields or row scope read paths are filtered here, since a provider cannot resolve them.
    public async Task<BeverLookupResult> LookupAsync(BeverLookupRequest request, CancellationToken cancellationToken)
    {
        if (!request.SearchFields.Any(field => field.Contains('/')) && request.Scope?.ReadsPaths != true)
        {
            return await database.LookupAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return BeverLookupAlgorithms.Lookup(request, await ResolvedListAsync(request.Entity, cancellationToken).ConfigureAwait(false));
    }

    public async Task<IReadOnlyList<BeverLookupItem>> HydrateAsync(BeverLookupHydrationRequest request, CancellationToken cancellationToken)
    {
        if (request.Scope?.ReadsPaths != true)
        {
            return await database.HydrateLookupAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return BeverLookupAlgorithms.Hydrate(request, await ResolvedListAsync(request.Entity, cancellationToken).ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<JsonObject>> ResolvedListAsync(BeverEntityContext entity, CancellationToken cancellationToken)
    {
        var records = await database.ListAsync(entity, cancellationToken).ConfigureAwait(false);
        await ResolveAsync(entity, records, cancellationToken).ConfigureAwait(false);
        return records;
    }

    // Each related entity's live records by ID, loaded at most once per call.
    internal sealed class Tables(BeverPathResolver resolver)
    {
        private readonly Dictionary<string, Dictionary<string, JsonObject>> byEntity = new(StringComparer.Ordinal);
        private readonly List<(EntityModel Entity, JsonObject Record)> overrides = [];

        // A record that stands in for its stored version, such as the record being saved.
        public void Override(EntityModel entity, JsonObject record)
        {
            if (record["id"] is JsonValue)
            {
                overrides.Add((entity, record));
            }
        }

        public async Task<Dictionary<string, JsonObject>> GetAsync(EntityModel entity, CancellationToken cancellationToken)
        {
            if (!byEntity.TryGetValue(entity.Name, out var records))
            {
                var context = resolver.Runtime.Entities.First(candidate => candidate.Model == entity);
                records = (await resolver.Database.ListAsync(context, cancellationToken).ConfigureAwait(false))
                    .Where(record => record["id"] is JsonValue)
                    .ToDictionary(record => record["id"]!.GetValue<string>(), StringComparer.Ordinal);
                foreach (var (overridden, record) in overrides.Where(item => item.Entity.Name == entity.Name))
                {
                    records[record["id"]!.GetValue<string>()] = record;
                }

                byEntity[entity.Name] = records;
            }

            return records;
        }
    }
}
