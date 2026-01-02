using OpenAI.Chat;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace OpenAiEATrader
{
    public static class TradingEngine
    {
        private const double MIN_RR = 1.20;
        private const double MIN_CONF = 0.60;

        private static string NormalizeDirection(string d)
        {
            d = (d ?? "").Trim().ToLowerInvariant();
            if (d == "buy") return "long";
            if (d == "sell") return "short";
            return d;
        }

        public static async Task<string> UpdatePlanAsync(
            ChatClient chatClient,
            ChatSession chatSession,
            string currentPlanJson,
            double currentPrice,
            DateTime dkTime,
            string customInstructions = "")
        {
            var plan = JsonHelper.DeserializeTradePlan(currentPlanJson);

            if (plan == null || plan.Setups == null || !plan.Setups.Any(s => s.IsActive))
                return currentPlanJson;

            var activeSetup = plan.Setups.First(s => s.IsActive);
            string news = NewsManager.GetNewsAsText();

            double safeEntry = Math.Round(activeSetup.EntryFrom, 5);
            string entryStr = safeEntry.ToString(CultureInfo.InvariantCulture);
            string currentPriceStr = Math.Round(currentPrice, 5).ToString(CultureInfo.InvariantCulture);
            activeSetup.Direction = NormalizeDirection(activeSetup.Direction);

            string threshold = plan.Symbol.Contains("XAU") ? "0.5 point" : "5 pips (0.00005)";

            string prompt = $@"
DU OVERVÅGER EN AKTIV HANDEL: {activeSetup.Id}
Symbol: {plan.Symbol} | Retning: {activeSetup.Direction}
Entry: {entryStr} | Nu: {currentPriceStr}
SL: {activeSetup.StopLoss.ToString(CultureInfo.InvariantCulture)} | TP1: {activeSetup.TakeProfit1.ToString(CultureInfo.InvariantCulture)}

KOMMENDE NYHEDER:
{news}

*** VIGTIGT: BRUGERINSTRUKTIONER (hvis sat) ***
{customInstructions}
*************************************************

OPGAVE:
1. BREAK EVEN: Hvis profitten er over {threshold} og SL ikke er ved entry, så flyt SL til {entryStr}. Sæt action til ""move_stop"".
2. TRAILING STOP: Hvis profitten vokser yderligere (over 1.5x {threshold}), så flyt SL løbende for at låse profit.
3. NYHEDER: Luk handlen (action: ""close""), hvis High Impact nyheder gør den for risikabel.
4. TANKER: Udfyld altid 'overallSummary' med din logik.
5. Returner den FULDE JSON-struktur og bevar alle talværdier (SL/TP) medmindre de skal ændres.
SVARFORMAT: Returner KUN JSON (ingen tekst før/efter).";

            string gptResponse = await chatSession.SendAsync(prompt);
            gptResponse = JsonHelper.NormalizeJson(gptResponse);

            if (!JsonHelper.IsValidJson(gptResponse))
                return currentPlanJson;

            var updated = JsonHelper.DeserializeTradePlan(gptResponse);
            if (updated == null || updated.Setups == null || updated.Setups.Count == 0)
                return currentPlanJson;

            var s = updated.Setups[0];

            if (s.StopLoss == 0 || s.TakeProfit1 == 0)
                return currentPlanJson;

            s.StopLoss = Math.Round(s.StopLoss, 5);
            s.TakeProfit1 = Math.Round(s.TakeProfit1, 5);
            s.TakeProfit2 = Math.Round(s.TakeProfit2, 5);
            s.EntryFrom = Math.Round(s.EntryFrom, 5);
            s.EntryTo = Math.Round(s.EntryTo, 5);

            return JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true });
        }

        public static async Task<string> ValidateCandidateAsync(
            ChatClient chatClient,
            ChatSession chatSession,
            string candidateJson,
            HealthMonitor? healthMonitor = null,
            string customInstructions = "")
        {
            if (string.IsNullOrWhiteSpace(candidateJson))
                return BuildEmptyPlanJson("UNKNOWN", "Ingen kandidat modtaget.");

            string symbol = "UNKNOWN";
            string direction = "";
            double rsi = 0.0;
            double stochastic = 0.0;

            int spreadPoints = 0;
            string sessionUtc = "";
            double erTf1 = 0.0;
            double atrPctTf1 = 0.0;

            try
            {
                using var doc = JsonDocument.Parse(candidateJson);
                var root = doc.RootElement;

                if (root.TryGetProperty("symbol", out var sym)) symbol = sym.GetString() ?? "UNKNOWN";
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
            catch
            {
                return BuildEmptyPlanJson("UNKNOWN", "Kandidat JSON kunne ikke parses.");
            }

            bool isLong = direction.Equals("long", StringComparison.OrdinalIgnoreCase) ||
                          direction.Equals("buy", StringComparison.OrdinalIgnoreCase);

            bool isShort = direction.Equals("short", StringComparison.OrdinalIgnoreCase) ||
                           direction.Equals("sell", StringComparison.OrdinalIgnoreCase);

            bool overextended =
                (isLong && (rsi > 70.0 || stochastic > 80.0)) ||
                (isShort && (rsi < 30.0 || stochastic < 20.0));

            if (overextended)
            {
                var plan = BuildNoTradePlan(
                    symbol: symbol,
                    direction: direction,
                    overallSummary: $"AFVIST (hard rule): overextended. RSI={rsi:0.0}, Stoch={stochastic:0.0}",
                    regime: "no_trade",
                    strategyTag: "overextended_filter",
                    confidence: 0.0
                );

                return JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
            }

            string news = NewsManager.GetNewsAsText();

            // ✅ Health: hvilke tags er disabled lige nu for symbolet?
            string disabledTagsLine = "";
            if (healthMonitor != null)
            {
                var disabled = healthMonitor.GetDisabledTagsForSymbol(symbol);
                if (disabled.Count > 0)
                    disabledTagsLine = string.Join(", ", disabled);
            }

            string systemPrompt = $@"
Du er en professionel trading-algoritme for {symbol}.

Du modtager en kandidat fra MT5 som JSON. JSON indeholder typisk:
- symbol, direction, rsi, stochastic, spread_points, m1{{...}}
- context{{ utc_time, utc_hour, session_utc, er_tf1, atrpct_tf1, tf1{{...}}, tf2{{...}} }}

KOMMENDE NYHEDER (fra MT5 kalender):
{news}

*** VIGTIGT: BRUGERINSTRUKTIONER (hvis sat) ***
{customInstructions}
*************************************************

KANDIDAT-OPSAMLING:
- direction={direction}
- RSI={rsi.ToString(CultureInfo.InvariantCulture)}
- Stoch={stochastic.ToString(CultureInfo.InvariantCulture)}
- spread_points={spreadPoints}
- session_utc={sessionUtc}
- er_tf1={erTf1.ToString(CultureInfo.InvariantCulture)}
- atrpct_tf1={atrPctTf1.ToString(CultureInfo.InvariantCulture)}

HEALTH MONITOR:
- Følgende strategyTag(s) er midlertidigt DEAKTIVERET for {symbol}:
{(string.IsNullOrWhiteSpace(disabledTagsLine) ? "- (ingen)" : "- " + disabledTagsLine)}
Vælg IKKE et deaktiveret strategyTag.

OPGAVE:
1) Klassificér regime:
   - regime: ""trend"" | ""range"" | ""breakout"" | ""transition"" | ""no_trade""
   - strategyTag: fx ""trend_pullback"" / ""mean_reversion"" / ""breakout_retest""
   - confidence: 0..1

2) Beslut om entry:
   - Hvis High Impact nyheder indenfor 60 min -> status=""waiting"", action=""none""
   - Hvis regime=""transition"" eller regime=""no_trade"" eller confidence < {MIN_CONF.ToString(CultureInfo.InvariantCulture)}
     -> status=""waiting"", action=""none""
   - Hvis du anbefaler entry -> action=""enter"", status=""waiting""

3) Hvis entry:
   - Udfyld entryFrom/entryTo/stopLoss/takeProfit1 (må IKKE være 0)
   - RR >= {MIN_RR.ToString(CultureInfo.InvariantCulture)}
   - takeProfit2 kan være 0

SVARFORMAT:
Returnér KUN et gyldigt TradePlan JSON (ingen tekst før/efter).";

            var messages = new List<ChatMessage>
            {
                ChatMessage.CreateSystemMessage(systemPrompt),
                ChatMessage.CreateUserMessage(candidateJson)
            };

            ChatCompletion completion = await chatClient.CompleteChatAsync(messages);
            string response = JsonHelper.NormalizeJson(completion.Content[0].Text);

            if (!JsonHelper.IsValidJson(response))
                return BuildEmptyPlanJson(symbol, "GPT returnerede ikke gyldigt JSON.");

            var planOut = JsonHelper.DeserializeTradePlan(response);
            if (planOut == null)
                return BuildEmptyPlanJson(symbol, "GPT returnerede ikke et TradePlan.");

            if (planOut.Setups == null || planOut.Setups.Count == 0)
            {
                // GPT afviser ofte ved at returnere tom/ingen setups -> gør det til et no-trade setup
                string summary = string.IsNullOrWhiteSpace(planOut.OverallSummary)
                    ? "GPT afviste kandidaten (ingen setups)."
                    : planOut.OverallSummary;

                var noTrade = BuildNoTradePlan(
                    symbol: symbol,
                    direction: direction,
                    overallSummary: summary,
                    regime: "no_trade",
                    strategyTag: "gpt_rejected",
                    confidence: 0.0
                );

                return JsonSerializer.Serialize(noTrade, new JsonSerializerOptions { WriteIndented = true });
            }

            var s0 = planOut.Setups[0];

            if (string.IsNullOrWhiteSpace(planOut.Symbol))
                planOut.Symbol = symbol;

            if (string.IsNullOrWhiteSpace(s0.Direction))
                s0.Direction = direction;

            if (string.IsNullOrWhiteSpace(s0.Status))
                s0.Status = "waiting";

            if (string.IsNullOrWhiteSpace(s0.Action))
                s0.Action = "none";

            // Regime validation
            string reg = (s0.Regime ?? "").Trim().ToLowerInvariant();
            bool regOk = reg == "trend" || reg == "range" || reg == "breakout" || reg == "transition" || reg == "no_trade";
            if (!regOk)
            {
                s0.Regime = "transition";
                s0.Confidence = 0.0;
            }

            // ✅ Health post-check: hvis GPT valgte disabled tag, så freeze
            if (healthMonitor != null && !string.IsNullOrWhiteSpace(s0.StrategyTag))
            {
                if (healthMonitor.IsStrategyDisabled(symbol, s0.StrategyTag))
                {
                    FreezeSetup(s0, $"HealthMonitor: strategyTag '{s0.StrategyTag}' er deaktiveret lige nu.");
                    s0.Regime = "no_trade";
                    planOut.OverallSummary = (planOut.OverallSummary ?? "") + $" | HealthMonitor: '{s0.StrategyTag}' disabled";
                }
            }

            // Hard freeze ved transition/no_trade/low confidence
            if (s0.Regime.Equals("transition", StringComparison.OrdinalIgnoreCase) ||
                s0.Regime.Equals("no_trade", StringComparison.OrdinalIgnoreCase) ||
                s0.Confidence < MIN_CONF)
            {
                s0.Action = "none";
                s0.Status = "waiting";
            }

            if (s0.Action.Equals("enter", StringComparison.OrdinalIgnoreCase))
            {
                if (s0.EntryTo == 0 && s0.EntryFrom != 0)
                    s0.EntryTo = s0.EntryFrom;

                bool hasNumbers = s0.EntryFrom != 0 && s0.EntryTo != 0 && s0.StopLoss != 0 && s0.TakeProfit1 != 0;
                bool okDir = s0.Direction.Equals("long", StringComparison.OrdinalIgnoreCase) ||
                             s0.Direction.Equals("short", StringComparison.OrdinalIgnoreCase) ||
                             s0.Direction.Equals("buy", StringComparison.OrdinalIgnoreCase) ||
                             s0.Direction.Equals("sell", StringComparison.OrdinalIgnoreCase);

                if (!hasNumbers || !okDir)
                {
                    FreezeSetup(s0, "Mangler priser/direction. Tvinger waiting/none.");
                }
                else
                {
                    double entryRef = s0.EntryFrom;
                    double risk = Math.Abs(entryRef - s0.StopLoss);
                    double reward = Math.Abs(s0.TakeProfit1 - entryRef);
                    double rr = (risk > 0) ? (reward / risk) : 0.0;

                    bool structureOk = true;
                    bool isL = s0.Direction.Equals("long", StringComparison.OrdinalIgnoreCase) || s0.Direction.Equals("buy", StringComparison.OrdinalIgnoreCase);
                    bool isS = s0.Direction.Equals("short", StringComparison.OrdinalIgnoreCase) || s0.Direction.Equals("sell", StringComparison.OrdinalIgnoreCase);

                    if (isL)
                    {
                        if (!(s0.StopLoss < entryRef && s0.TakeProfit1 > entryRef)) structureOk = false;
                    }
                    else if (isS)
                    {
                        if (!(s0.StopLoss > entryRef && s0.TakeProfit1 < entryRef)) structureOk = false;
                    }
                    else structureOk = false;

                    if (!structureOk || risk <= 0 || rr < MIN_RR)
                    {
                        FreezeSetup(s0, $"Invalid SL/TP eller RR for lav (RR={rr:0.00}). Tvinger waiting/none.");
                    }
                    else
                    {
                        s0.Status = "waiting";
                    }
                }
            }

            // Rounding
            s0.EntryFrom = Math.Round(s0.EntryFrom, 5);
            s0.EntryTo = Math.Round(s0.EntryTo, 5);
            s0.StopLoss = Math.Round(s0.StopLoss, 5);
            s0.TakeProfit1 = Math.Round(s0.TakeProfit1, 5);
            s0.TakeProfit2 = Math.Round(s0.TakeProfit2, 5);

            return JsonSerializer.Serialize(planOut, new JsonSerializerOptions { WriteIndented = true });
        }

        private static void FreezeSetup(TradeSetup s, string reason)
        {
            s.Action = "none";
            s.Status = "waiting";
            if (string.IsNullOrWhiteSpace(s.Regime)) s.Regime = "transition";
            s.Confidence = Math.Min(s.Confidence, 0.50);
            s.Rationale = string.IsNullOrWhiteSpace(s.Rationale) ? reason : (s.Rationale + " | " + reason);
        }

        private static string BuildEmptyPlanJson(string symbol, string summary)
        {
            var plan = new TradePlan
            {
                Symbol = symbol,
                Bias = "",
                OverallSummary = summary,
                Setups = new List<TradeSetup>()
            };

            return JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
        }

        private static TradePlan BuildNoTradePlan(
            string symbol,
            string direction,
            string overallSummary,
            string regime,
            string strategyTag,
            double confidence)
        {
            return new TradePlan
            {
                Symbol = symbol,
                Bias = "sideways",
                OverallSummary = overallSummary,
                Setups = new List<TradeSetup>
                {
                    new TradeSetup
                    {
                        Id = "SETUP_1",
                        Direction = direction,
                        Timeframe = "M1",
                        EntryFrom = 0.0,
                        EntryTo = 0.0,
                        StopLoss = 0.0,
                        TakeProfit1 = 0.0,
                        TakeProfit2 = 0.0,
                        Status = "waiting",
                        Action = "none",
                        Rationale = overallSummary,
                        Invalidation = "",
                        Regime = regime,
                        StrategyTag = strategyTag,
                        Confidence = confidence
                    }
                }
            };
        }
    }
}
