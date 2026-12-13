using System.Text.Json;
using System.Text.Json.Nodes;
using Bever.Model;

namespace Bever.AspNetCore;

// Field paths through relationships ('Claim/Status'). A record carries the values of its paths under a
// server-only '_resolved' object (see BeverPathResolver); a one-segment path is the record's own field.
internal static class BeverPaths
{
    public const string ResolvedProperty = "_resolved";

    public static string Text(IReadOnlyList<string> segments) => string.Join('/', segments);

    public static JsonNode? Read(JsonObject record, IReadOnlyList<string> segments) =>
        segments.Count == 1
            ? record[JsonNamingPolicy.CamelCase.ConvertName(segments[0])]
            : (record[ResolvedProperty] as JsonObject)?[Text(segments)];

    public static JsonNode? Read(JsonObject record, string path) => Read(record, path.Split('/'));

    // Whether the record's path could be followed: false when a relationship on the way is empty or its record is gone.
    public static bool Reaches(JsonObject record, IReadOnlyList<string> segments) =>
        segments.Count == 1 || (record[ResolvedProperty] as JsonObject)?.ContainsKey(Text(segments)) == true;

    // The field a path ends at, following each relationship to its target entity.
    public static FieldModel? Field(BeverModel model, EntityModel entity, IReadOnlyList<string> segments)
    {
        var current = entity;
        for (var index = 0; ; index++)
        {
            var field = current.Fields.FirstOrDefault(candidate => candidate.Name == segments[index]);
            if (field is null || index == segments.Count - 1)
            {
                return field;
            }

            current = field.Type is { Kind: "Relationship", TargetKind: "Application", Targets.Count: 1 } type
                ? model.Entities.FirstOrDefault(candidate => candidate.Name == type.Targets[0])
                : null;
            if (current is null)
            {
                return null;
            }
        }
    }

    // The field paths a condition reads.
    public static IEnumerable<IReadOnlyList<string>> Of(ExpressionModel expression) =>
        expression.Kind == "Field" ? [expression.Path!.Segments] : expression.Operands.SelectMany(Of);
}
