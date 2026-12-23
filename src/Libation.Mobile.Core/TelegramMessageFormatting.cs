using System.Globalization;
using System.Text.Json;

namespace Libation.Mobile.Core;

/// <summary>Reads TDLib formattedText values without losing entity offsets or link targets.</summary>
public static class TelegramFormattedTextParser
{
    private const int MaximumEntitiesPerMessage = 256;

    public static TelegramFormattedText Parse(JsonElement formattedText)
    {
        if (formattedText.ValueKind != JsonValueKind.Object)
            return new TelegramFormattedText(string.Empty, Array.Empty<TelegramTextEntity>());

        var text = formattedText.TryGetProperty("text", out var textValue) && textValue.ValueKind == JsonValueKind.String
            ? textValue.GetString() ?? string.Empty
            : string.Empty;
        if (text.Length == 0 || !formattedText.TryGetProperty("entities", out var values) || values.ValueKind != JsonValueKind.Array)
            return new TelegramFormattedText(text, Array.Empty<TelegramTextEntity>());

        var entities = new List<TelegramTextEntity>();
        foreach (var item in values.EnumerateArray().Take(MaximumEntitiesPerMessage))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var offset = ReadInt(item, "offset");
            var length = ReadInt(item, "length");
            if (offset < 0 || length <= 0 || offset > text.Length - length) continue;

            var typeValue = item.TryGetProperty("type", out var type) ? type : default;
            var kind = typeValue.ValueKind == JsonValueKind.Object
                && typeValue.TryGetProperty("@type", out var typeName)
                && typeName.ValueKind == JsonValueKind.String
                    ? typeName.GetString() ?? string.Empty
                    : string.Empty;
            if (kind.Length == 0) continue;

            entities.Add(new TelegramTextEntity(offset, length, kind, ReadArgument(typeValue, kind)));
        }

        return new TelegramFormattedText(text, entities.OrderBy(entity => entity.Offset).ThenBy(entity => entity.Length).ToArray());
    }

    private static int ReadInt(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var field)) return -1;
        if (field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var number)) return number;
        return field.ValueKind == JsonValueKind.String
            && int.TryParse(field.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
                ? number
                : -1;
    }

    private static string ReadArgument(JsonElement type, string kind)
    {
        var field = kind switch
        {
            "textEntityTypeTextUrl" => "url",
            "textEntityTypePreCode" => "language",
            "textEntityTypeMentionName" => "user_id",
            "textEntityTypeCustomEmoji" => "custom_emoji_id",
            _ => string.Empty
        };
        if (field.Length == 0 || !type.TryGetProperty(field, out var value)) return string.Empty;
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
    }
}
