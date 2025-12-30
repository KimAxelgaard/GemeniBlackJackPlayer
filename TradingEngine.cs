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

            if (plan == null || !plan.Setups.Any(s => s.IsActive))
                return currentPlanJson;

            var activeSetup = plan.Setups.First(s => s.IsActive);
            string news = NewsManager.GetNewsAsText();

            // SIKKERHED: Vi afrunder priser til 5 decimaler for at undgå 'Invalid Stops'
            double safeEntry = Math.Round(activeSetup.EntryFrom, 5);
            string entryStr = safeEntry.ToString(CultureInfo.InvariantCulture);
            string currentPriceStr = Math.Round(currentPrice, 5).ToString(CultureInfo.InvariantCulture);

            // VI HÆVER TÆRSKLEN FOR AT UNDGÅ STOPLEVEL FEJL
            // Guld: 1.5 point | Valuta: 20 pips (0.00020)
            //string threshold = plan.Symbol.Contains("XAU") ? "1.5 point" : "20 pips (0.00020)";
            string threshold = plan.Symbol.Contains("XAU") ? "0.5 point" : "5 pips (0.00005)";

            string prompt = $@"
DU OVERVÅGER EN AKTIV HANDEL: {activeSetup.Id}
Symbol: {plan.Symbol} | Retning: {activeSetup.Direction}
Entry: {entryStr} | Nuværende Pris: {currentPriceStr}

OPGAVE:
1. Flyt KUN stopLoss til NØJAGTIGT {entryStr} (Break Even), hvis profitten er over {threshold}. 
   Dette er KRITISK for at overholde mæglerens 'StopLevel' (minimumsafstand).
2. Hvis profitten er mindre end {threshold}, så bibehold nuværende stopLoss og sæt action til ""none"".
3. Returner den FULDE JSON-struktur. Brug KUN tal i 'stopLoss'. Skriv ALDRIG tekst som ""entry_price"".

NUVÆRENDE JSON:
{currentPlanJson}";

            string gptResponse = await chatSession.SendAsync(prompt);
            gptResponse = JsonHelper.NormalizeJson(gptResponse);

            if (JsonHelper.IsValidJson(gptResponse))
            {
                var updated = JsonHelper.DeserializeTradePlan(gptResponse);
                if (updated != null && updated.Setups.Any())
                {
                    return JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true });
                }
            }

            return currentPlanJson;
        }

        // =========================================================
        // 2) Validering af nye kandidater
        // =========================================================
        public static async Task<string> ValidateCandidateAsync(
            ChatClient chatClient,
            ChatSession chatSession,
            string candidateJson,
            string customInstructions = "")
        {
            if (string.IsNullOrWhiteSpace(candidateJson))
                return "{\"setups\":[]}";

            string currentSymbol = "UNKNOWN";
            try
            {
                using var doc = JsonDocument.Parse(candidateJson);
                if (doc.RootElement.TryGetProperty("symbol", out var sym))
                    currentSymbol = sym.GetString() ?? "UNKNOWN";
            }
            catch { }

            string jsonExample = "{\"symbol\":\"" + currentSymbol + "\",\"setups\":[{\"id\":\"SETUP_1\",\"direction\":\"short\",\"entryFrom\":0.0,\"entryTo\":0.0,\"stopLoss\":0.0,\"takeProfit1\":0.0,\"status\":\"waiting\",\"action\":\"none\"}]}";

            string systemPrompt = $@"Du er en streng algoritme for {currentSymbol}. 
Returner KUN JSON i dette format: {jsonExample}";

            var messages = new List<ChatMessage> {
                ChatMessage.CreateSystemMessage(systemPrompt),
                ChatMessage.CreateUserMessage(candidateJson)
            };

            ChatCompletion completion = await chatClient.CompleteChatAsync(messages);
            return JsonHelper.NormalizeJson(completion.Content[0].Text);
        }
    }
}