using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Projects.Api.Domain;

namespace Projects.Api.Workspaces.Validation;

internal static partial class WorkflowRules
{
    private static void Owner(JsonObject input, JsonObject row, string label)
    {
        row["owner"] = Text(input, "owner", label, 180);
        CopyOwnerId(input, row);
    }

    private static void CopyOwnerId(JsonObject input, JsonObject row)
    {
        var id = Text(input, "ownerUserId", "User ID", 100, required: false);
        if (id.Length > 0) row["ownerUserId"] = id;
    }

    private static bool AnyChanged(JsonObject row, JsonObject previous, params string[] keys) =>
        keys.Any(key => !JsonNode.DeepEquals(row[key], previous[key]));

    private static IReadOnlyList<JsonObject> Records(IReadOnlyDictionary<string, List<JsonObject>> workspace, string module) =>
        workspace.TryGetValue(module, out var records) ? records : [];

    private static JsonObject? Find(IReadOnlyDictionary<string, List<JsonObject>> workspace, string module, string id) =>
        id.Length == 0 ? null : Records(workspace, module).FirstOrDefault(row => String(row, "id") == id);

    private static string String(JsonObject? row, string key) =>
        row?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text ?? "" : "";

    private static string Text(JsonObject row, string key, string label, int maximum, bool required = true)
    {
        if (row[key] is not null && (row[key] is not JsonValue value || !value.TryGetValue<string>(out _)))
            throw Invalid($"{label} must be text.");
        var text = String(row, key).Trim();
        if (required && text.Length == 0) throw Invalid($"Enter {label.ToLowerInvariant()}.");
        if (text.Length > maximum) throw Invalid($"{label} must be {maximum} characters or fewer.");
        return text;
    }

    private static string Choice(JsonObject row, string key, string label, params string[] options)
    {
        var choice = Text(row, key, label, 100);
        if (!options.Contains(choice, StringComparer.Ordinal)) throw Invalid($"Choose a valid {label.ToLowerInvariant()}.");
        return choice;
    }

    private static string Date(JsonObject row, string key = "date", string label = "Date", bool required = true)
    {
        var date = Text(row, key, label, 10, required);
        if (date.Length > 0 && !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw Invalid($"{label} must be a valid date.");
        return date;
    }

    private static decimal Number(JsonObject row, string key, string label, decimal minimum, decimal maximum)
    {
        var node = row[key];
        if (node?.GetValueKind() != JsonValueKind.Number ||
            !decimal.TryParse(node.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
            number < minimum || number > maximum)
            throw Invalid($"{label} must be a number from {minimum.ToString(CultureInfo.InvariantCulture)} to {maximum.ToString(CultureInfo.InvariantCulture)}.");
        return number;
    }

    private static decimal Money(JsonObject row, string key, string label)
    {
        var amount = Number(row, key, label, 0, 999_999_999_999.99m);
        if (decimal.Round(amount, 2) != amount) throw Invalid($"{label} allows up to two decimal places.");
        return amount;
    }

    private static ApiFault Invalid(string message) => new(400, message);
    private static ApiFault Forbidden(string message) => new(403, message);
    private static ApiFault Conflict(string message) => new(409, message);
}
