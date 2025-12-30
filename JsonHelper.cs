using System;
using System.Text.Json;

namespace OpenAiEATrader
{
    public static class JsonHelper
    {
        /// <summary>
        /// Fjerner ```json ... ``` fences hvis GPT returnerer dem.
        /// </summary>
        public static string StripCodeFences(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var t = text.Trim();

            if (t.StartsWith("```"))
            {
                // Find første newline efter ``` eller ```json
                int firstNl = t.IndexOf('\n');
                if (firstNl >= 0) t = t.Substring(firstNl + 1);
                // Fjern sidste ```
                int lastFence = t.LastIndexOf("```", StringComparison.Ordinal);
                if (lastFence >= 0) t = t.Substring(0, lastFence);
            }

            return t.Trim();
        }

        /// <summary>
        /// Prøver at finde første komplette JSON-objekt i teksten (fra første '{' til matchende '}').
        /// </summary>
        public static bool TryExtractJsonObject(string text, out string json)
        {
            json = "";
            if (string.IsNullOrWhiteSpace(text)) return false;

            int start = text.IndexOf('{');
            if (start < 0) return false;

            int depth = 0;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        json = text.Substring(start, i - start + 1);
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Normaliserer en GPT-response til "rent" JSON (fjerner fences og ekstra tekst).
        /// </summary>
        public static string NormalizeJson(string text)
        {
            var t = StripCodeFences(text).Replace("\0", "").Trim();
            if (TryExtractJsonObject(t, out var core)) return core.Trim();
            return t;
        }

        public static bool IsValidJson(string text)
        {
            try
            {
                var t = NormalizeJson(text);
                if (string.IsNullOrWhiteSpace(t)) return false;
                using var _ = JsonDocument.Parse(t);
                return true;
            }
            catch { return false; }
        }

        /// <summary>
        /// Forsøger at deserialisere en TradePlan. Returnerer null hvis det fejler.
        /// </summary>
        public static TradePlan? DeserializeTradePlan(string json)
        {
            try
            {
                var t = NormalizeJson(json);
                if (string.IsNullOrWhiteSpace(t)) return null;

                return JsonSerializer.Deserialize<TradePlan>(t, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
            }
            catch
            {
                return null;
            }
        }
    }
}
