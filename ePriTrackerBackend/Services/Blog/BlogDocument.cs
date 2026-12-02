using System.Text.Json;
using System.Text.RegularExpressions;
using ePriTrackerBackend.Services.Suggestions;

namespace ePriTrackerBackend.Services.Blog;

public sealed record BlogDocument(string Title, string Slug, string Excerpt, string Language,
    string Category, string TagsJson, string CoverJson, string BlocksJson);

public sealed class BlogValidationException : Exception
{
    public Dictionary<string, string[]> Errors { get; }
    public BlogValidationException(Dictionary<string, string[]> errors) : base("Invalid blog document") => Errors = errors;
}

public static class BlogDocumentValidator
{
    public static BlogDocument Validate(JsonElement root)
    {
        var errors = new Dictionary<string, string[]>();
        void Error(string path, string message) => errors[path] = new[] { message };
        bool Object(JsonElement value, string path)
        {
            if (value.ValueKind == JsonValueKind.Object) return true;
            Error(path, "Must be an object.");
            return false;
        }
        JsonElement Get(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;
        string Text(JsonElement value, string path, int max, bool required = true)
        {
            if (!required && value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
            if (value.ValueKind != JsonValueKind.String)
            {
                Error(path, "Must be a string.");
                return null;
            }
            var text = value.GetString();
            if ((required && string.IsNullOrWhiteSpace(text)) || text.Length > max)
                Error(path, $"Must {(required ? "not be empty and " : "")}be at most {max} characters.");
            return text;
        }
        void Fields(JsonElement value, string path, params string[] allowed)
        {
            if (value.ValueKind != JsonValueKind.Object) return;
            var seen = new HashSet<string>();
            foreach (var prop in value.EnumerateObject())
            {
                var key = string.IsNullOrEmpty(path) ? prop.Name : $"{path}.{prop.Name}";
                if (!allowed.Contains(prop.Name) || !seen.Add(prop.Name))
                    Error(key, "Unknown or duplicate field.");
            }
        }
        void Image(JsonElement image, string path, bool block)
        {
            if (!Object(image, path)) return;
            Fields(image, path, block ? new[] { "type", "url", "alt", "caption" } : new[] { "url", "alt" });
            var url = Text(Get(image, "url"), $"{path}.url", 2048);
            if (url != null && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                                uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) ||
                                !string.IsNullOrEmpty(uri.UserInfo)))
                Error($"{path}.url", "Must be an absolute HTTPS URL.");
            Text(Get(image, "alt"), $"{path}.alt", 500);
            if (block) Text(Get(image, "caption"), $"{path}.caption", 2000, false);
        }

        if (!Object(root, "$")) throw new BlogValidationException(errors);
        Fields(root, "", "schemaVersion", "language", "title", "slug", "excerpt", "category", "tags", "coverImage", "blocks", "status");
        var version = Get(root, "schemaVersion");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != 1)
            Error("schemaVersion", "Must be the integer 1.");
        var language = Text(Get(root, "language"), "language", 2);
        if (language != null && language != "vi" && language != "en") Error("language", "Must be vi or en.");
        var title = Text(Get(root, "title"), "title", 200);
        var excerpt = Text(Get(root, "excerpt"), "excerpt", 500);
        var category = Text(Get(root, "category"), "category", 100);
        var slugInput = Text(Get(root, "slug"), "slug", 200, false);
        var slug = NormalizeSlug(string.IsNullOrWhiteSpace(slugInput) ? title : slugInput);
        if (string.IsNullOrEmpty(slug) || slug.Length > 200) Error("slug", "Cannot produce a valid slug of at most 200 characters.");

        var tags = new List<string>();
        var tagsValue = Get(root, "tags");
        if (tagsValue.ValueKind != JsonValueKind.Undefined)
        {
            if (tagsValue.ValueKind != JsonValueKind.Array) Error("tags", "Must be an array.");
            else
            {
                if (tagsValue.GetArrayLength() > 30) Error("tags", "At most 30 tags are allowed.");
                var i = 0;
                foreach (var item in tagsValue.EnumerateArray())
                {
                    var tag = Text(item, $"tags[{i++}]", 50);
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        tag = Regex.Replace(tag.Trim(), @"\s+", " ");
                        if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) tags.Add(tag);
                    }
                }
            }
        }
        var cover = Get(root, "coverImage");
        if (cover.ValueKind != JsonValueKind.Undefined && cover.ValueKind != JsonValueKind.Null) Image(cover, "coverImage", false);
        var blocks = Get(root, "blocks");
        if (blocks.ValueKind != JsonValueKind.Array) Error("blocks", "Must be an array.");
        else
        {
            if (blocks.GetArrayLength() is < 1 or > 200) Error("blocks", "Must contain between 1 and 200 blocks.");
            var i = 0;
            foreach (var block in blocks.EnumerateArray())
            {
                var path = $"blocks[{i++}]";
                if (!Object(block, path)) continue;
                var type = Text(Get(block, "type"), $"{path}.type", 20);
                switch (type)
                {
                    case "heading":
                        Fields(block, path, "type", "level", "text");
                        var level = Get(block, "level");
                        if (level.ValueKind != JsonValueKind.Number || !level.TryGetInt32(out var l) || (l != 2 && l != 3))
                            Error($"{path}.level", "Must be 2 or 3.");
                        Text(Get(block, "text"), $"{path}.text", 500);
                        break;
                    case "paragraph":
                    case "quote":
                        Fields(block, path, type == "quote" ? new[] { "type", "text", "attribution" } : new[] { "type", "text" });
                        Text(Get(block, "text"), $"{path}.text", 10000);
                        if (type == "quote") Text(Get(block, "attribution"), $"{path}.attribution", 500, false);
                        break;
                    case "image":
                        Image(block, path, true);
                        break;
                    case "code":
                        Fields(block, path, "type", "code", "language");
                        Text(Get(block, "code"), $"{path}.code", 20000);
                        Text(Get(block, "language"), $"{path}.language", 50, false);
                        break;
                    case "list":
                        Fields(block, path, "type", "style", "items");
                        var style = Text(Get(block, "style"), $"{path}.style", 10);
                        if (style != "ordered" && style != "unordered") Error($"{path}.style", "Must be ordered or unordered.");
                        var items = Get(block, "items");
                        if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is < 1 or > 100)
                            Error($"{path}.items", "Must be an array of 1 to 100 strings.");
                        else
                        {
                            var n = 0;
                            foreach (var item in items.EnumerateArray()) Text(item, $"{path}.items[{n++}]", 2000);
                        }
                        break;
                    default:
                        Error($"{path}.type", "Unsupported block type.");
                        break;
                }
            }
        }
        if (errors.Count != 0) throw new BlogValidationException(errors);
        return new BlogDocument(title.Trim(), slug, excerpt.Trim(), language, category.Trim(),
            JsonSerializer.Serialize(tags), cover.ValueKind == JsonValueKind.Object ? cover.GetRawText() : null, blocks.GetRawText());
    }

    public static string NormalizeSlug(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = VietnameseText.RemoveDiacritics(value).ToLowerInvariant();
        return Regex.Replace(Regex.Replace(text, @"[^a-z0-9]+", "-"), @"^-+|-+$", "");
    }
}
