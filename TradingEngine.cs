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
        private const double MAX_ENTRY_RANGE_REL = 0.005;

        // =========================================================
        // 1) Runtime Justering (Trailing SL / Break Even)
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

            string news = NewsManager.GetNewsAsText();

            string prompt = $@"
NUVÆRENDE PRISOPDATERING:
Pris: {currentPrice.ToString(CultureInfo.InvariantCulture)}
Tid (DK): {dkTime:yyyy-MM-dd HH:mm:ss}

NYHEDER:
{news}

OPGAVE:
Du overvåger nu en AKTIV handel. 
1. Hvis prisen er i profit med ca. 5 pips (0.50 point på XAUUSD), flyt 'stopLoss' til entry-prisen (Break Even).
2. Hvis prisen bevæger sig yderligere i profit, skal du traile 'stopLoss' så den følger prisen med ca. 5-10 pips afstand.
3. Hvis du ændrer Stop Loss, skal du sætte 'action' til ""move_stop"".
4. Hvis du mener positionen skal lukkes helt pga. prisudvikling/nyheder, sæt 'action' til ""close"".

Returner den fulde TradePlan JSON i samme format som inputtet.
";

            string gptResponse = await chatSession.SendAsync(prompt);

            if (JsonHelper.IsValidJson(gptResponse))
            {
                var updated = JsonHelper.DeserializeTradePlan(gptResponse);
                if (updated != null)
                {
                    return JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true });
                }
            }

            return currentPlanJson;
        }

        // =========================================================
        // 2) Validering af nye kandidater (STRICT FORMAT)
        // =========================================================
        public static async Task<string> ValidateCandidateAsync(
            ChatClient chatClient,
            ChatSession chatSession,
            string candidateJson,
            string customInstructions = "")
        {
            if (string.IsNullOrWhiteSpace(candidateJson))
                return EmptyPlanJson("Tom kandidat modtaget");

            // Vi giver GPT et konkret eksempel som den SKAL kopiere strukturen fra
            string jsonExample = @"{
  ""symbol"": ""XAUUSD"",
  ""overallSummary"": ""Kort begrundelse her..."",
  ""setups"": [
    {
      ""id"": ""SETUP_SELL_1"",
      ""direction"": ""short"",
      ""entryFrom"": 2000.50,
      ""entryTo"": 2000.00,
      ""stopLoss"": 2005.00,
      ""takeProfit1"": 1990.00,
      ""takeProfit2"": 0.0,
      ""status"": ""waiting"",
      ""action"": ""none""
    }
  ]
}";

            string systemPrompt = $@"Du er en streng trading-algoritme (MT5 Backend).

DIN OPGAVE:
Analyser den indsendte markedskandidat.
1. Hvis den er dårlig (mod trend, nyheder, dårlig RR): Returner JSON med en tom 'setups' liste [].
2. Hvis den er god: Returner JSON med ét setup i 'setups' listen.

VIGTIGT OM FORMAT:
Du må IKKE pakke JSON ind i 'TradePlan' eller markdown.
Du SKAL bruge nøjagtigt nedenstående struktur:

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

            // Debug: Vis hvad GPT faktisk svarede, hvis det går galt
            // Console.WriteLine($"RAW GPT: {response}");

            return JsonHelper.NormalizeJson(response);
        }

        private static string EmptyPlanJson(string reason)
            => "{\"setups\":[], \"overallSummary\":\"" + reason + "\"}";
    }
}

