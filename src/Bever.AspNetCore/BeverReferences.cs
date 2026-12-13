using System.Text.Json;
using System.Text.Json.Nodes;
using Bever.Model;

namespace Bever.AspNetCore;

// Pickers, reference checks on save, and record labels. Read and Pick decide who sees which rows of an
// entity; a relationship field may only store a row its picker offers to the caller.
internal sealed class BeverReferences(BeverRuntime runtime, BeverAuthorizationEvaluator authorization, BeverPathResolver paths, IBeverIdentityStore identities)
{
    public const string LabelsProperty = "_labels";
    public const string PathsProperty = "_paths";
    public const string ActionsProperty = "_actions";

    // Read and every Pick of an entity: together they decide who may see its labels.
    public IReadOnlyList<BeverActionContext> SeeingActions(BeverEntityContext entity) =>
        runtime.Actions.Where(action => action.Entity == entity && action.Action is BeverEntityAction.Read or BeverEntityAction.Pick).ToList();

    // The named picker, otherwise the entity's default Pick, otherwise its Read.
    public BeverActionContext? ResolvePicker(BeverEntityContext entity, string? name)
    {
        var actions = SeeingActions(entity);
        return name is not null
            ? actions.FirstOrDefault(action => action.Action == BeverEntityAction.Pick && string.Equals(action.Model.Name, name, StringComparison.OrdinalIgnoreCase))
            : actions.FirstOrDefault(action => action is { Action: BeverEntityAction.Pick, Model.Name: null })
                ?? actions.FirstOrDefault(action => action.Action == BeverEntityAction.Read);
    }

    // 'current' exempts references left unchanged from the check; pass it only when the caller may read that record,
    // or resubmitting a stored ID would confirm it. 'only' limits the check to these fields.
    public async Task<IReadOnlyList<BeverEntityValidationError>> CheckAsync(BeverEntityContext entity, JsonObject values, JsonObject? current, CancellationToken cancellationToken, IReadOnlyCollection<string>? only = null)
    {
        var errors = new List<BeverEntityValidationError>();
        foreach (var field in entity.Model.Fields.Where(IsSingleTargetRelationship).Where(field => only?.Contains(field.Name) ?? true))
        {
            var name = BeverEntityRequestNormalizer.GetRequestFieldName(field);
            var id = StringValue(values[name]);
            if (id is null || id == StringValue(current?[name]) || await IsPickableAsync(field.Type!, id, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            // One message for missing, deleted, and unpickable rows, so saves never reveal which rows exist.
            errors.Add(new BeverEntityValidationError(name, "The selected record is unavailable."));
        }

        return errors;
    }

    // Every record a response returns: '_labels' for its references, '_paths' for the related values its presentation
    // shows, and '_actions' for what the caller may do with it now. Server-only resolved values are removed.
    public async Task DecorateAsync(BeverEntityContext entity, IReadOnlyList<JsonObject> records, CancellationToken cancellationToken)
    {
        await AddLabelsAsync(entity, records, cancellationToken).ConfigureAwait(false);
        var tables = paths.Snapshot(entity.Model, records);
        foreach (var record in records)
        {
            record.Remove(BeverPaths.ResolvedProperty);
        }

        await paths.ResolveAsync(entity.Model, records, paths.RequiredPaths(entity.Model), tables, cancellationToken).ConfigureAwait(false);
        await AddActionsAsync(entity, records, cancellationToken).ConfigureAwait(false);
        await AddPathsAsync(entity, records, tables, cancellationToken).ConfigureAwait(false);
        foreach (var record in records)
        {
            record.Remove(BeverPaths.ResolvedProperty);
        }
    }

    // Read, Update, Delete, and the transitions whose From state the record is in, when the caller's rules allow them.
    private async Task AddActionsAsync(BeverEntityContext entity, IReadOnlyList<JsonObject> records, CancellationToken cancellationToken)
    {
        var actions = runtime.Actions.Where(action => action.Entity == entity && action.Action is not (BeverEntityAction.Create or BeverEntityAction.Pick)).ToList();
        var allows = await authorization.RecordActionCheckerAsync(entity, actions, cancellationToken).ConfigureAwait(false);
        foreach (var record in records)
        {
            var names = new JsonArray();
            foreach (var action in actions.Where(action => allows(action, record) && InFromState(action, record)))
            {
                names.Add(action.Action == BeverEntityAction.Transition ? action.Model.Name : action.Action.ToString());
            }

            record[ActionsProperty] = names;
        }
    }

    private static bool InFromState(BeverActionContext action, JsonObject record) =>
        action.Model.Transition is not { } transition ||
        (BeverPaths.Read(record, transition.Field!.Segments) is JsonValue value && value.TryGetValue<string>(out var state) && transition.From.Contains(state));

    // A displayed related value is shown only when the caller may Read every record on its path; otherwise null.
    private async Task AddPathsAsync(BeverEntityContext entity, IReadOnlyList<JsonObject> records, BeverPathResolver.Tables tables, CancellationToken cancellationToken)
    {
        var shown = new[] { entity.Model.Presentation?.Listing, entity.Model.Presentation?.Details }
            .SelectMany(surface => surface?.Fields ?? [])
            .Where(path => path.Segments.Count > 1)
            .DistinctBy(path => BeverPaths.Text(path.Segments))
            .ToList();
        var readers = new Dictionary<EntityModel, (BeverAuthorizationDecision Decision, BeverRowScope? Scope)?>();
        foreach (var record in records)
        {
            var values = new JsonObject();
            foreach (var path in shown)
            {
                values[BeverPaths.Text(path.Segments)] = await VisibleValueAsync(entity.Model, record, path.Segments, tables, readers, cancellationToken).ConfigureAwait(false);
            }

            if (shown.Count > 0)
            {
                record[PathsProperty] = values;
            }
        }
    }

    private async Task<JsonNode?> VisibleValueAsync(EntityModel entity, JsonObject record, IReadOnlyList<string> path, BeverPathResolver.Tables tables, Dictionary<EntityModel, (BeverAuthorizationDecision Decision, BeverRowScope? Scope)?> readers, CancellationToken cancellationToken)
    {
        var current = (Entity: entity, Record: record);
        foreach (var hop in path.Take(path.Count - 1))
        {
            if (await paths.FollowAsync(current.Entity, current.Record, [hop], tables, cancellationToken).ConfigureAwait(false) is not { } next ||
                !await CanReadAsync(next.Entity, next.Record, tables, readers, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            current = next;
        }

        return current.Record[JsonNamingPolicy.CamelCase.ConvertName(path[^1])]?.DeepClone();
    }

    private async Task<bool> CanReadAsync(EntityModel entity, JsonObject record, BeverPathResolver.Tables tables, Dictionary<EntityModel, (BeverAuthorizationDecision Decision, BeverRowScope? Scope)?> readers, CancellationToken cancellationToken)
    {
        if (!readers.TryGetValue(entity, out var reader))
        {
            var read = runtime.Actions.FirstOrDefault(action => action.Entity.Model == entity && action.Action == BeverEntityAction.Read);
            reader = read is null ? null : await authorization.ResolveScopeAsync([read], cancellationToken).ConfigureAwait(false);
            readers[entity] = reader;
        }

        if (reader is not { Decision.Allowed: true } allowed)
        {
            return false;
        }

        if (allowed.Scope is null)
        {
            return true;
        }

        if (allowed.Scope.ReadsPaths && record[BeverPaths.ResolvedProperty] is null)
        {
            await paths.ResolveAsync(entity, [record], paths.RequiredPaths(entity), tables, cancellationToken).ConfigureAwait(false);
        }

        return allowed.Scope.Allows(record);
    }

    private async Task AddLabelsAsync(BeverEntityContext entity, IReadOnlyList<JsonObject> records, CancellationToken cancellationToken)
    {
        var labelsByField = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var field in entity.Model.Fields.Where(IsSingleTargetRelationship))
        {
            var name = BeverEntityRequestNormalizer.GetRequestFieldName(field);
            var ids = records.Select(record => StringValue(record[name])).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            labelsByField[name] = ids.Length == 0 ? [] : await LabelsAsync(field.Type!, ids, cancellationToken).ConfigureAwait(false);
        }

        foreach (var record in records)
        {
            var labels = new JsonObject();
            foreach (var (name, labelsById) in labelsByField)
            {
                if (StringValue(record[name]) is { } id)
                {
                    labels[name] = labelsById.TryGetValue(id, out var label) ? label : null;
                }
            }

            record[LabelsProperty] = labels;
        }
    }

    // Omitted RecordLabel: the first Text field, otherwise the first other non-Boolean label-eligible field. Never the ID.
    public static string LabelField(EntityModel entity) =>
        entity.Presentation?.RecordLabel is { Segments.Count: 1 } recordLabel
            ? recordLabel.Segments[0]
            : (entity.Fields.FirstOrDefault(field => field.Type is { Kind: "Primitive", Name: "Text" })
                ?? entity.Fields.FirstOrDefault(field => field.Type?.Kind is "Enum" or "State" ||
                    (field.Type?.Kind == "Primitive" && field.Type.Name is "Email" or "Phone" or "Url" or "Int" or "Decimal" or "Date" or "DateTime")))?.Name
                ?? string.Empty;

    private async Task<Dictionary<string, string>> LabelsAsync(FieldTypeModel type, string[] ids, CancellationToken cancellationToken)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        if (type.TargetKind == "SystemIdentity")
        {
            // Identity has no Read: reading the containing record is what lets the caller see the label.
            foreach (var item in await identities.HydrateAsync(ids, cancellationToken).ConfigureAwait(false))
            {
                labels[item.Id] = item.Label;
            }

            return labels;
        }

        var target = Target(type);
        var (decision, scope) = await authorization.ResolveScopeAsync(SeeingActions(target), cancellationToken).ConfigureAwait(false);
        if (!decision.Allowed)
        {
            return labels;
        }

        // Limitation: 500-ID chunks keep SQLite under its parameter limit; page lists before they get much larger.
        foreach (var chunk in ids.Chunk(500))
        {
            foreach (var item in await paths.HydrateAsync(new BeverLookupHydrationRequest(target, LabelField(target.Model), chunk, scope), cancellationToken).ConfigureAwait(false))
            {
                labels[item.Id] = item.Label;
            }
        }

        return labels;
    }

    // Every relationship an entity rule passes through ('Claim/Department/Limit') must lead to a record the caller may
    // pick, or the rule's outcome could reveal a value the caller cannot see. Reported on the field the path starts with,
    // with the same message as any unavailable reference. An empty step stops the walk: the rule reads nothing there.
    public async Task<IReadOnlyList<BeverEntityValidationError>> CheckRulePathsAsync(BeverEntityContext entity, JsonObject record, CancellationToken cancellationToken)
    {
        var errors = new List<BeverEntityValidationError>();
        var tables = new BeverPathResolver.Tables(paths);
        foreach (var path in entity.Model.Rules.SelectMany(rule => BeverPaths.Of(rule.Condition!)).Where(path => path.Count > 1).DistinctBy(BeverPaths.Text))
        {
            var name = JsonNamingPolicy.CamelCase.ConvertName(path[0]);
            if (errors.Any(error => error.Field == name))
            {
                continue;
            }

            var current = (Entity: entity.Model, Record: record);
            for (var index = 0; index < path.Count - 1; index++)
            {
                var field = current.Entity.Fields.First(candidate => candidate.Name == path[index]);
                if (StringValue(current.Record[JsonNamingPolicy.CamelCase.ConvertName(path[index])]) is not { } id)
                {
                    break;
                }

                if (!await IsPickableAsync(field.Type!, id, cancellationToken).ConfigureAwait(false))
                {
                    errors.Add(new BeverEntityValidationError(name, "The selected record is unavailable."));
                    break;
                }

                if (await paths.FollowAsync(current.Entity, current.Record, [path[index]], tables, cancellationToken).ConfigureAwait(false) is not { } next)
                {
                    break;
                }

                current = next;
            }
        }

        return errors;
    }

    private async Task<bool> IsPickableAsync(FieldTypeModel type, string id, CancellationToken cancellationToken)
    {
        if (type.TargetKind == "SystemIdentity")
        {
            return await identities.FindByIdAsync(id, cancellationToken).ConfigureAwait(false) is not null;
        }

        var target = Target(type);
        if (ResolvePicker(target, type.Picker) is not { } picker)
        {
            return false;
        }

        var (decision, scope) = await authorization.ResolveScopeAsync([picker], cancellationToken).ConfigureAwait(false);
        return decision.Allowed &&
            (await paths.HydrateAsync(new BeverLookupHydrationRequest(target, string.Empty, [id], scope), cancellationToken).ConfigureAwait(false)).Count > 0;
    }

    private BeverEntityContext Target(FieldTypeModel type) =>
        runtime.Entities.First(entity => entity.Model.Name == type.Targets[0]);

    private static bool IsSingleTargetRelationship(FieldModel field) =>
        field.Type is { Kind: "Relationship", Targets.Count: 1 };

    private static string? StringValue(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
