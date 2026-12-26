using System.Text.Json;

namespace Vyatgu.Time.Infrastructure;

public static class AiResponseFormat
{
    // GigaChat's native schema contract differs from OpenAI's json_object mode.
    // Mutation payloads still pass the same domain validation and confirmation boundary.
    private static readonly JsonElement GigaChatFormat = JsonSerializer.Deserialize<JsonElement>("""
        {
          "type": "json_schema",
          "schema": {
            "type": "object",
            "properties": {
              "text": { "type": "string" },
              "change": {
                "type": ["object", "null"],
                "properties": {
                  "action": {
                    "type": "string",
                    "enum": ["task.upsert", "task.delete", "event.upsert", "event.delete", "event.occurrence", "note.upsert", "note.delete", "preferences.set", "plan.build", "feed.set", "feed.test"]
                  }
                },
                "additionalProperties": true
              },
              "query": {
                "type": ["object", "null"],
                "properties": {
                  "action": {
                    "type": "string",
                    "enum": ["free", "calendar", "statistics", "conflicts", "estimate", "notes", "adaptation", "campus", "web", "subscriptions"]
                  }
                },
                "additionalProperties": true
              }
            },
            "required": ["text", "change", "query"],
            "additionalProperties": false
          },
          "strict": true
        }
        """);

    public static object Create(AiProvider provider) => provider switch
    {
        AiProvider.OpenAiCompatible => new { type = "json_object" },
        AiProvider.GigaChat => GigaChatFormat,
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };
}
