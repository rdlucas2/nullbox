using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nullbox.Core.Pipeline;

/// <summary>A decision record in words, for people browsing what nullbox did.</summary>
public static class DecisionSummary
{
    /// <summary>
    /// The sender and subject from <see cref="DecisionRecord.StateJson"/>. Either is null when the rule set didn't send
    /// it to Jev.
    /// </summary>
    public static (string? From, string? Subject) Headers(string? stateJson)
        => Parse(stateJson) is JsonObject state ? (Text(state["from"]), Text(state["subject"])) : (null, null);

    /// <summary>
    /// Who a From header names: <c>"Kacsur, Mackenzie L" &lt;kacsurml@svsd.net&gt;</c> is <c>Kacsur, Mackenzie L</c>;
    /// without a display name, the address.
    /// </summary>
    public static string? SenderName(string? from)
    {
        var value = from?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        var open = value.LastIndexOf('<');
        if (open < 0 || !value.EndsWith('>'))
        {
            return value;
        }

        var name = value[..open].Trim().Trim('"').Trim();
        return name.Length > 0 ? name : value[(open + 1)..^1].Trim();
    }

    /// <summary>
    /// Jev's answers in short, in the rule set's question order: <c>category: promo 1.00</c> (a choice and its
    /// confidence), <c>from_a_person: 0.02</c> (a noul), <c>urgency: 0.79</c> (a score). Saved rules have none.
    /// </summary>
    public static IReadOnlyList<string> Reasons(string answersJson)
    {
        if (Parse(answersJson) is not JsonObject answers)
        {
            return [];
        }

        var reasons = new List<string>();
        foreach (var (question, node) in answers)
        {
            if (node is not JsonObject answer)
            {
                continue;
            }

            var reason = Text(answer["type"]) switch
            {
                "choice" when Text(answer["choice"]) is { } choice
                    => Number(answer["confidence"]) is { } confidence ? $"{choice} {Format(confidence)}" : choice,
                "noul" => Number(answer["noul"]) is { } noul ? Format(noul) : null,
                "score" => Number(answer["score"]) is { } score ? Format(score) : null,
                _ => null,
            };
            if (reason is not null)
            {
                reasons.Add($"{question}: {reason}");
            }
        }

        return reasons;
    }

    private static JsonNode? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static double? Number(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<double>(out var number) ? number : null;

    private static string Format(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);
}
