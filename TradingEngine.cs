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
        // 1) Runtime Justering (Break Even / Trailing SL / Nyheder)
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

            double safeEntry = Math.Round(activeSetup.EntryFrom, 5);
            string entryStr = safeEntry.ToString(CultureInfo.InvariantCulture);
            string currentPriceStr = Math.Round(currentPrice, 5).ToString(CultureInfo.InvariantCulture);

            string threshold = plan.Symbol.Contains("XAU") ? "0.5 point" : "5 pips (0.00005)";

            string prompt = $@"
DU OVERVÅGER EN AKTIV HANDEL: {activeSetup.Id}
Symbol: {plan.Symbol} | Retning: {activeSetup.Direction}
Entry: {entryStr} | Nu: {currentPriceStr}
SL: {activeSetup.StopLoss.ToString(CultureInfo.InvariantCulture)} | TP1: {activeSetup.TakeProfit1.ToString(CultureInfo.InvariantCulture)}

KOMMENDE NYHEDER:
{news}

OPGAVE:
1. BREAK EVEN: Hvis profitten er over {threshold} og SL ikke er ved entry, så flyt SL til {entryStr}. Sæt action til ""move_stop"".
2. TRAILING STOP: Hvis profitten vokser yderligere (over 1.5x {threshold}), så flyt SL løbende for at låse profit.
3. NYHEDER: Luk handlen (action: ""close""), hvis High Impact nyheder gør den for risikabel.
4. TANKER: Udfyld altid 'overallSummary' med din logik.
5. Returner den FULDE JSON-struktur og bevar alle talværdier (SL/TP) medmindre de skal ændres.";

            string gptResponse = await chatSession.SendAsync(prompt);
            gptResponse = JsonHelper.NormalizeJson(gptResponse);

            if (JsonHelper.IsValidJson(gptResponse))
            {
                var updated = JsonHelper.DeserializeTradePlan(gptResponse);
                if (updated != null && updated.Setups.Any())
                {
                    // Sikrer 5 decimaler på både SL og TP
                    var s = updated.Setups[0];
                    s.StopLoss = Math.Round(s.StopLoss, 5);
                    s.TakeProfit1 = Math.Round(s.TakeProfit1, 5);

                    return JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true });
                }
            }
            return currentPlanJson;
        }

        // =========================================================
        // 2) Validering af nye kandidater (Nu med krav om SL/TP)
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
            double rsi = 0;
            double stochastic = 0;

            try
            {
                using var doc = JsonDocument.Parse(candidateJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("symbol", out var sym)) currentSymbol = sym.GetString() ?? "UNKNOWN";
                if (root.TryGetProperty("rsi", out var rVal)) rsi = rVal.GetDouble();
                if (root.TryGetProperty("stochastic", out var sVal)) stochastic = sVal.GetDouble();
            }
            catch { }

            string news = NewsManager.GetNewsAsText();

            // Vi gør det klart for GPT at den skal udfylde tallene
            string systemPrompt = $@"Du er en professionel trading-algoritme for {currentSymbol}.
Du modtager data fra MT5: RSI: {rsi}, Stochastic: {stochastic}, Nyheder: {news}.

REGLER FOR GODKENDELSE:
1. OVEREXTENDED: Afvis LONG hvis RSI > 70/Stoch > 80. Afvis SHORT hvis RSI < 30/Stoch < 20.
2. NYHEDER: Afvis hvis High Impact nyheder er tæt på (60 min).
3. BEREGNING: Hvis du godkender, SKAL du beregne og indsætte logiske priser for 'stopLoss' og 'takeProfit1' baseret på teknisk analyse. De må IKKE være 0.
4. RISK/REWARD: Minimum RR skal være {MIN_RR}.

Returner KUN JSON. Udfyld alle felter i 'setups' med rigtige talværdier.";

            var messages = new List<ChatMessage> {
                ChatMessage.CreateSystemMessage(systemPrompt),
                ChatMessage.CreateUserMessage(candidateJson)
            };

            ChatCompletion completion = await chatClient.CompleteChatAsync(messages);
            string response = JsonHelper.NormalizeJson(completion.Content[0].Text);

            if (JsonHelper.IsValidJson(response))
            {
                var plan = JsonHelper.DeserializeTradePlan(response);
                if (plan != null && plan.Setups.Any())
                {
                    // Sikkerhedsafrunding af de nye forslag fra GPT
                    var s = plan.Setups[0];
                    s.StopLoss = Math.Round(s.StopLoss, 5);
                    s.TakeProfit1 = Math.Round(s.TakeProfit1, 5);
                    return JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
                }
            }

            return response;
        }
    }
}