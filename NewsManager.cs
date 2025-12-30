using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace OpenAiEATrader
{
    // Modellen for nyhederne fra MT5
    public class HighImpactNews
    {
        public string Time { get; set; } = "";
        public string Event { get; set; } = "";
        public string Currency { get; set; } = "";
    }

    public static class NewsManager
    {
        private const string NewsFile = "news.json";

        /// <summary>
        /// Gemmer listen af nyheder modtaget fra MT5 til news.json
        /// </summary>
        public static void SaveNews(List<HighImpactNews> news)
        {
            try
            {
                string json = JsonSerializer.Serialize(news, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(NewsFile, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[NewsManager Error] Kunne ikke gemme nyheder: {ex.Message}");
            }
        }

        /// <summary>
        /// Returnerer en læsbar tekst-oversigt over nyhederne til brug i GPT prompten
        /// </summary>
        public static string GetNewsAsText()
        {
            if (!File.Exists(NewsFile))
                return "Ingen nyhedsdata tilgængelig fra MT5 endnu.";

            try
            {
                string json = File.ReadAllText(NewsFile);
                var news = JsonSerializer.Deserialize<List<HighImpactNews>>(json);

                if (news == null || news.Count == 0)
                    return "Der er ingen High Impact nyheder planlagt i den nærmeste fremtid.";

                var newsStrings = news.Select(n => $"- kl. {n.Time}: {n.Event} (Impact: {n.Currency})");
                return "Kommende High Impact Nyheder (fra MT5 Kalender):\n" + string.Join("\n", newsStrings);
            }
            catch (Exception ex)
            {
                return $"Fejl ved læsning af nyhedsdata: {ex.Message}";
            }
        }
    }
}