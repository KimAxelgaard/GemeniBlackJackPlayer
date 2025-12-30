using OpenAI.Chat;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace OpenAiEATrader
{
    public static class TradingEngine
    {
        private const double MIN_RR = 1.20;

        // =========================================================
        // 1) Runtime Justering (Break Even / Trailing SL)
        // =========================================================
        public static async Task<string> UpdatePlanAsync(
            ChatClient chatClient,
            ChatSession chatSession,
            string currentPlanJson,
            double currentPrice,
            DateTime dkTime,
            string customInstructions = "")
        {
            var plan = JsonHelper.DeserializeTradePlan(currentPlanJson);

            // Sikkerhed: Hvis ingen plan eller ingen aktive handler, returner uændret
            if (plan == null || !plan.Setups.Any(s => s.IsActive))
                return currentPlanJson;

            var activeSetup = plan.Setups.First(s => s.IsActive);
            string news = NewsManager.GetNewsAsText();

            // Vi runder entry-prisen til 5 decimaler for at sikre kompatibilitet med MT5 (især på Forex)
            double safeEntry = Math.Round(activeSetup.EntryFrom, 5);
            string entryStr = safeEntry.ToString(CultureInfo.InvariantCulture);

            // Vi skærer det ud i pap for GPT her for at undgå tekst-svar som "entry_price"
            string prompt = $@"
DU OVERVÅGER EN AKTIV HANDEL: {activeSetup.Id}
Symbol: {plan.Symbol}
Retning: {activeSetup.Direction}
Entry Pris: {entryStr}
Nuværende Pris: {currentPrice.ToString(CultureInfo.InvariantCulture)}
Tid (DK): {dkTime:yyyy-MM-dd HH:mm:ss}

NYHEDER:
{news}

DIN OPGAVE:
1. Hvis prisen er i profit med 0.50 point eller mere (for guld) / passende pips for valuta:
   Sæt 'stopLoss' til NØJAGTIGT {entryStr} (Break Even).
   Sæt 'action' til ""move_stop"".
2. Hvis prisen bevæger sig yderligere i profit, trail 'stopLoss' med passende afstand.
3. VIGTIGT: Brug KUN tal i 'stopLoss'. Skriv ALDRIG tekst som ""entry_price"".
4. Returner den FULDE JSON-struktur med alle setups, præcis som modtaget men med dine rettelser.

NUVÆRENDE JSON (Ret i denne og returner den):
{currentPlanJson}

Ekstra instrukser: {customInstructions}";

            string gptResponse = await chatSession.SendAsync(prompt);
            gptResponse = JsonHelper.NormalizeJson(gptResponse);

            if (JsonHelper.IsValidJson(gptResponse))
            {
                var updated = JsonHelper.DeserializeTradePlan(gptResponse);
                // Vi gemmer kun hvis den returnerede en gyldig liste med setups for at undgå at slette aktive handler
                if (updated != null && updated.Setups.Any())
                {
                    return JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true });
                }
            }

            return currentPlanJson;
        }

        // =========================================================
        // 2) Validering af nye kandidater (Indgang)
        // =========================================================
        public static async Task<string> ValidateCandidateAsync(
            ChatClient chatClient,
            ChatSession chatSession,
            string candidateJson,
            string customInstructions = "")
        {
            if (string.IsNullOrWhiteSpace(candidateJson))
                return EmptyPlanJson("Tom kandidat modtaget");

            // UDTRÆK SYMBOL DYNAMISK FRA KANDIDATEN
            string currentSymbol = "UNKNOWN";
            try
            {
                using var doc = JsonDocument.Parse(candidateJson);
                // EA'en sender typisk { "symbol": "..." } eller { "TradePlan": { "symbol": "..." } }
                if (doc.RootElement.TryGetProperty("symbol", out var sym))
                    currentSymbol = sym.GetString() ?? "UNKNOWN";
                else if (doc.RootElement.TryGetProperty("TradePlan", out var tp) && tp.TryGetProperty("symbol", out var sym2))
                    currentSymbol = sym2.GetString() ?? "UNKNOWN";
            }
            catch { }

            // Vi bygger eksemplet med det korrekte symbol så GPT ved hvad den analyserer
            string jsonExample = @"{
  ""symbol"": """ + currentSymbol + @""",
  ""overallSummary"": ""Kort begrundelse her..."",
  ""setups"": [
    {
      ""id"": ""SETUP_SELL_1"",
      ""direction"": ""short"",
      ""entryFrom"": 0.0,
      ""entryTo"": 0.0,
      ""stopLoss"": 0.0,
      ""takeProfit1"": 0.0,
      ""status"": ""waiting"",
      ""action"": ""none""
    }
  ]
}";

            string systemPrompt = $@"Du er en streng trading-algoritme (MT5 Backend) for {currentSymbol}.

DIN OPGAVE:
Analyser den indsendte markedskandidat.
1. Hvis den er dårlig: Returner JSON med en tom 'setups' liste [].
2. Hvis den er god: Returner JSON med ét setup i 'setups' listen.

VIGTIGT OM FORMAT:
Du må IKKE pakke JSON ind i markdown (som ```json).
Du SKAL bruge nøjagtigt nedenstående struktur og returnere symbolet '{currentSymbol}':

EKSEMPEL PÅ OUTPUT:
{jsonExample}

Instrukser: {customInstructions}";

            var messages = new List<ChatMessage>
            {
                ChatMessage.CreateSystemMessage(systemPrompt),
                ChatMessage.CreateUserMessage(candidateJson)
            };

            ChatCompletion completion = await chatClient.CompleteChatAsync(messages);
            string response = completion.Content[0].Text;

            return JsonHelper.NormalizeJson(response);
        }

        private static string EmptyPlanJson(string reason)
            => "{\"setups\":[], \"overallSummary\":\"" + reason + "\"}";
    }
}