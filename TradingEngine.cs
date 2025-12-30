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

            double safeEntry = Math.Round(activeSetup.EntryFrom, 5);
            string entryStr = safeEntry.ToString(CultureInfo.InvariantCulture);
            string currentPriceStr = Math.Round(currentPrice, 5).ToString(CultureInfo.InvariantCulture);

            // Tærskler: Guld 0.5 | Valuta 5 pips
            string threshold = plan.Symbol.Contains("XAU") ? "0.5 point" : "5 pips (0.00005)";

            string prompt = $@"
DU OVERVÅGER EN AKTIV HANDEL: {activeSetup.Id}
Symbol: {plan.Symbol} | Retning: {activeSetup.Direction}
Entry: {entryStr} | Nu: {currentPriceStr}
SL: {activeSetup.StopLoss} | TP: {activeSetup.TakeProfit1}

OPGAVE:
1. BREAK EVEN: Hvis profitten er over {threshold} og SL ikke er ved entry, så flyt SL til {entryStr}.
2. TRAILING: Hvis profitten vokser yderligere, flyt SL løbende for at låse profit.
3. TANKER: Skriv ALTID din korte ræsonnering i feltet 'overallSummary' (f.eks. ""Pris i profit, flytter SL til BE for at fjerne risiko"").
4. Returner den FULDE JSON.

NUVÆRENDE JSON:
{currentPlanJson}";

            string gptResponse = await chatSession.SendAsync(prompt);
            gptResponse = JsonHelper.NormalizeJson(gptResponse);

            if (JsonHelper.IsValidJson(gptResponse))
            {
                var updated = JsonHelper.DeserializeTradePlan(gptResponse);
                if (updated != null && updated.Setups.Any())
                {
                    // Sikrer 5 decimaler på det nye SL
                    updated.Setups[0].StopLoss = Math.Round(updated.Setups[0].StopLoss, 5);
                    return JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true });
                }
            }
            return currentPlanJson;
        }

        public static async Task<string> ValidateCandidateAsync(
            ChatClient chatClient,
            ChatSession chatSession,
            string candidateJson,
            string customInstructions = "")
        {
            if (string.IsNullOrWhiteSpace(candidateJson)) return "{\"setups\":[]}";

            string currentSymbol = "UNKNOWN";
            try
            {
                using var doc = JsonDocument.Parse(candidateJson);
                if (doc.RootElement.TryGetProperty("symbol", out var sym))
                    currentSymbol = sym.GetString() ?? "UNKNOWN";
            }
            catch { }

            string jsonExample = "{\"symbol\":\"" + currentSymbol + "\",\"overallSummary\":\"...\",\"setups\":[{\"id\":\"SETUP_1\",\"direction\":\"short\",\"entryFrom\":0.0,\"entryTo\":0.0,\"stopLoss\":0.0,\"takeProfit1\":0.0,\"status\":\"waiting\",\"action\":\"none\"}]}";

            string systemPrompt = $@"Du er en streng algoritme for {currentSymbol}. Returner KUN JSON. Udfyld altid overallSummary med din analyse. Format: {jsonExample}";

            var messages = new List<ChatMessage> {
                ChatMessage.CreateSystemMessage(systemPrompt),
                ChatMessage.CreateUserMessage(candidateJson)
            };

            ChatCompletion completion = await chatClient.CompleteChatAsync(messages);
            return JsonHelper.NormalizeJson(completion.Content[0].Text);
        }
    }
}