using System.Text.RegularExpressions;
using Microsoft.Extensions.Localization;

namespace ePriTrackerBackend.Localization
{
    /// <summary>
    /// Translates the "message" returned to the FE into the request language (Accept-Language); the key is the English sentence.
    /// Supports compound messages (e.g. "Event published successfully! (5 products)"): each sentence is translated, parts with numbers use the "({0} products)" pattern.
    /// Sentences without a translation (e.g. errors with raw platform data) stay in English.
    /// </summary>
    public static class MessageTranslator
    {
        // Split after sentence punctuation (. ! ?) + whitespace, or before the "(" of a trailing note
        private static readonly Regex SentenceBreak = new(@"(?<=[.!?])\s+(?=\S)|\s+(?=\()", RegexOptions.Compiled);
        private static readonly Regex Number = new(@"\d+", RegexOptions.Compiled);

        public static string Translate(IStringLocalizer localizer, string message)
        {
            if (localizer == null || string.IsNullOrWhiteSpace(message)) return message;

            if (TryTranslate(localizer, message, out var whole)) return whole;

            var parts = SentenceBreak.Split(message.Trim());
            if (parts.Length < 2) return message;

            bool any = false;
            for (int i = 0; i < parts.Length; i++)
            {
                if (TryTranslate(localizer, parts[i], out var translated))
                {
                    parts[i] = translated;
                    any = true;
                }
            }
            return any ? string.Join(" ", parts) : message;
        }

        private static bool TryTranslate(IStringLocalizer localizer, string text, out string translated)
        {
            var exact = localizer[text];
            if (!exact.ResourceNotFound)
            {
                translated = exact.Value;
                return true;
            }

            // Pattern with a number: "(5 products)" → key "({0} products)"
            var numbers = Number.Matches(text).Select(m => m.Value).ToArray();
            if (numbers.Length > 0)
            {
                int index = 0;
                string template = Number.Replace(text, _ => "{" + index++ + "}");
                var formatted = localizer[template, numbers];
                if (!formatted.ResourceNotFound)
                {
                    translated = formatted.Value;
                    return true;
                }
            }

            translated = text;
            return false;
        }
    }
}
