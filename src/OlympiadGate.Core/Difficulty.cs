using System.Text.Json;

namespace OlympiadGate.Core;

public static class Difficulty
{
    public const int Unset = 0;
    public const int Easy = 1;
    public const int Medium = 2;
    public const int Hard = 3;

    public static string Caption(int level) => level switch
    {
        Easy => "лёгкая",
        Medium => "средняя",
        Hard => "тяжёлая",
        _ => ""
    };

    public static bool TryRead(JsonElement element, out int level)
    {
        level = Unset;
        if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var number))
        {
            level = number;
            return number is >= Unset and <= Hard;
        }

        if (element.ValueKind != JsonValueKind.String)
            return false;

        var text = (element.GetString() ?? "").Trim().ToLowerInvariant();
        if (int.TryParse(text, out var parsed))
        {
            level = parsed;
            return parsed is >= Unset and <= Hard;
        }

        level = text switch
        {
            "лёгкий" or "легкий" or "лёгкая" or "легкая" => Easy,
            "средний" or "средняя" => Medium,
            "сложный" or "сложная" or "тяжёлый" or "тяжелый" or "тяжёлая" or "тяжелая" => Hard,
            _ => -1
        };
        return level is >= Easy and <= Hard;
    }
}
