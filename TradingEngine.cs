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

            // (valgfrit) lidt ekstra til prompt/debug
            string direction = "";
            int spreadPoints = 0;
            string sessionUtc = "";
            double erTf1 = 0.0;
            double atrPctTf1 = 0.0;

            try
            {
                using var doc = JsonDocument.Parse(candidateJson);
                var root = doc.RootElement;

                if (root.TryGetProperty("symbol", out var sym)) currentSymbol = sym.GetString() ?? "UNKNOWN";
                if (root.TryGetProperty("direction", out var dir)) direction = dir.GetString() ?? "";
                if (root.TryGetProperty("rsi", out var rVal)) rsi = rVal.GetDouble();
                if (root.TryGetProperty("stochastic", out var sVal)) stochastic = sVal.GetDouble();
                if (root.TryGetProperty("spread_points", out var sp)) spreadPoints = sp.GetInt32();

                if (root.TryGetProperty("context", out var ctx))
                {
                    if (ctx.TryGetProperty("session_utc", out var sess)) sessionUtc = sess.GetString() ?? "";
                    if (ctx.TryGetProperty("er_tf1", out var er)) erTf1 = er.GetDouble();
                    if (ctx.TryGetProperty("atrpct_tf1", out var ap)) atrPctTf1 = ap.GetDouble();
                }
            }
            catch { /* ignore */ }

            string news = NewsManager.GetNewsAsText();

            // Regime minimum confidence (kan senere gøres config)
            const double MIN_CONF = 0.60;

            // Ny system prompt: regime-aware + strategyTag + confidence + transition freeze
            string systemPrompt = $@"
Du er en professionel trading-algoritme for {currentSymbol}.

Du modtager en kandidat fra MT5 som JSON. JSON indeholder typisk:
- symbol, direction, rsi, stochastic, spread_points, m1{{...}}
- context{{ utc_time, utc_hour, session_utc, er_tf1, atrpct_tf1, tf1{{...}}, tf2{{...}} }}

KOMMENDE NYHEDER (fra MT5 kalender):
{news}

*** VIGTIGT: BRUGERINSTRUKTIONER (hvis sat) ***
{customInstructions}
*************************************************

OPGAVE:
1) Klassificér markedets regime ud fra JSON'en (særligt context):
   - regime: ""trend"" | ""range"" | ""breakout"" | ""transition"" | ""no_trade""
   - strategyTag: kort tag for taktik (fx ""trend_pullback"", ""mean_reversion"", ""breakout_retest"")
   - confidence: 0..1

2) Beslut om kandidaten må godkendes.
   REGLER:
   A) OVEREXTENDED (hard rule):
      - Afvis LONG hvis RSI > 70 eller Stochastic > 80
      - Afvis SHORT hvis RSI < 30 eller Stochastic < 20

   B) NYHEDER:
      - Hvis High Impact nyheder er tæt på (indenfor 60 min), så returnér status=""waiting"", action=""none"" (ingen entry).

   C) REGIME / CONFIDENCE:
      - Hvis regime=""transition"" ELLER confidence < {MIN_CONF.ToString(CultureInfo.InvariantCulture)}:
        returnér status=""waiting"", action=""none"" (ingen entry).
      - Hvis regime=""no_trade"": returnér status=""waiting"", action=""none"".

   D) GODKENDT ENTRY:
      - Hvis du anbefaler entry, så sæt action=""enter"" og status SKAL være ""waiting"" (EA vil forsøge at eksekvere).
      - Du SKAL beregne og udfylde logiske priser for entryFrom/entryTo/stopLoss/takeProfit1 (de må IKKE være 0).
      - Minimum Risk/Reward (RR) skal være {MIN_RR.ToString(CultureInfo.InvariantCulture)}.
      - takeProfit2 kan være 0 hvis ikke brugt.

SVARFORMAT:
Returnér KUN et gyldigt JSON-objekt i TradePlan-formatet (ingen tekst før/efter), med præcis disse felter:

{{
  ""symbol"": ""{currentSymbol}"",
  ""bias"": ""bullish"" | ""bearish"" | ""sideways"",
  ""overallSummary"": ""kort forklaring inkl. regime/strategy/confidence"",
  ""setups"": [
    {{
      ""id"": ""SETUP_1"",
      ""direction"": ""long"" | ""short"",
      ""timeframe"": ""string"",
      ""entryFrom"": 0.0,
      ""entryTo"": 0.0,
      ""stopLoss"": 0.0,
      ""takeProfit1"": 0.0,
      ""takeProfit2"": 0.0,
      ""status"": ""waiting"" | ""active"" | ""closed"",
      ""action"": ""none"" | ""enter"" | ""move_stop"" | ""take_partial"" | ""close"",
      ""rationale"": ""string"",
      ""invalidation"": ""string"",
      ""regime"": ""trend|range|breakout|transition|no_trade"",
      ""strategyTag"": ""string"",
      ""confidence"": 0.0
    }}
  ]
}}
";

            var messages = new List<ChatMessage> {
        ChatMessage.CreateSystemMessage(systemPrompt),
        ChatMessage.CreateUserMessage(candidateJson)
    };

            ChatCompletion completion = await chatClient.CompleteChatAsync(messages);
            string response = JsonHelper.NormalizeJson(completion.Content[0].Text);

            // 🔒 Safety: aldrig returnér non-JSON (ellers kan EA få junk i tradeplan.json)
            if (!JsonHelper.IsValidJson(response))
                return "{\"setups\":[]}";

            var plan = JsonHelper.DeserializeTradePlan(response);
            if (plan == null || plan.Setups == null || plan.Setups.Count == 0)
                return "{\"setups\":[]}";

            // Sikkerhedsafrunding af de nye forslag fra GPT
            var s = plan.Setups[0];
            s.EntryFrom = Math.Round(s.EntryFrom, 5);
            s.EntryTo = Math.Round(s.EntryTo, 5);
            s.StopLoss = Math.Round(s.StopLoss, 5);
            s.TakeProfit1 = Math.Round(s.TakeProfit1, 5);
            s.TakeProfit2 = Math.Round(s.TakeProfit2, 5);

            return JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
        }
    }
}