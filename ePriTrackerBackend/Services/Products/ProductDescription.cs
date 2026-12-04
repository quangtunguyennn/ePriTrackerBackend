using Ganss.Xss;

namespace ePriTrackerBackend.Services.Products
{
    /// <summary>
    /// Descriptions from platforms are HTML and the FE renders them with dangerouslySetInnerHTML → they must be sanitized before saving
    /// (removes script, on*=, javascript:, forms...). style/class/id are removed too so descriptions of every platform look the same with the FE's CSS.
    /// </summary>
    public static class ProductDescription
    {
        // HtmlSanitizer is thread-safe to share as long as its configuration does not change after creation
        private static readonly HtmlSanitizer Sanitizer = CreateSanitizer();

        public static string Sanitize(string html)
            => string.IsNullOrWhiteSpace(html) ? "" : Sanitizer.Sanitize(html).Trim();

        private static HtmlSanitizer CreateSanitizer()
        {
            var sanitizer = new HtmlSanitizer(); // by default href/src only accept http/https
            foreach (var attribute in new[] { "style", "class", "id" }) sanitizer.AllowedAttributes.Remove(attribute);
            foreach (var tag in new[] { "form", "input", "button", "select", "option", "textarea", "label" }) sanitizer.AllowedTags.Remove(tag);
            return sanitizer;
        }
    }
}
