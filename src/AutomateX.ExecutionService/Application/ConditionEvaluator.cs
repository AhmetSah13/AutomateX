using System.Globalization;
using System.Text.Json;
using AutomateX.ExecutionService.Domain;

namespace AutomateX.ExecutionService.Application;

/// <summary>
/// Evaluates one comparison. Fields are dotted paths: <c>trigger.order.total</c> or
/// <c>steps.1.statusCode</c>; a path without either prefix reads the trigger payload.
/// </summary>
public static class ConditionEvaluator
{
    public static bool IsMet(StepCondition condition, Execution execution)
    {
        var actual = Resolve(condition.Field, execution);
        return condition.Operator switch
        {
            ConditionOperator.Exists => actual is not null,
            ConditionOperator.EqualTo => AreEqual(actual, condition.Value),
            ConditionOperator.NotEqualTo => !AreEqual(actual, condition.Value),
            ConditionOperator.GreaterThan => CompareNumbers(actual, condition.Value) > 0,
            ConditionOperator.LessThan => CompareNumbers(actual, condition.Value) < 0,
            _ => throw new ArgumentOutOfRangeException(nameof(condition)),
        };
    }

    private static bool AreEqual(string? actual, string? expected) =>
        CompareNumbers(actual, expected) is { } comparison
            ? comparison == 0
            : string.Equals(actual, expected, StringComparison.Ordinal);

    /// <summary>Null when either side is missing or not a number, which makes every ordering comparison false.</summary>
    private static int? CompareNumbers(string? left, string? right) =>
        decimal.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
        && decimal.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out var b)
            ? a.CompareTo(b)
            : null;

    private static string? Resolve(string field, Execution execution)
    {
        var path = field.Split('.');
        return path switch
        {
            ["trigger", .. var rest] => Read(execution.TriggerPayload, rest),
            ["steps", var order, .. var rest] => Read(
                execution.Steps.SingleOrDefault(s => s.Order.ToString(CultureInfo.InvariantCulture) == order)?.Output, rest),
            _ => Read(execution.TriggerPayload, path),
        };
    }

    private static string? Read(string? json, string[] path)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        var element = document.RootElement;
        foreach (var segment in path)
        {
            if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(segment, out var property))
            {
                element = property;
            }
            else if (element.ValueKind == JsonValueKind.Array
                && int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                && index < element.GetArrayLength())
            {
                element = element[index];
            }
            else
            {
                return null;
            }
        }

        return element.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => element.GetString(),
            _ => element.GetRawText(),
        };
    }
}
