using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace OpenAiEATrader
{
    public class TradePlan
    {
        [JsonPropertyName("symbol")]
        public string Symbol { get; set; } = string.Empty; // Initialiseret

        [JsonPropertyName("bias")]
        public string Bias { get; set; } = string.Empty; // Initialiseret

        [JsonPropertyName("overallSummary")]
        public string OverallSummary { get; set; } = string.Empty; // Initialiseret

        [JsonPropertyName("setups")]
        public List<TradeSetup> Setups { get; set; } = new();
    }

    public class TradeSetup
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty; // Initialiseret

        [JsonPropertyName("direction")]
        public string Direction { get; set; } = string.Empty;   // "long" | "short" // Initialiseret

        [JsonPropertyName("timeframe")]
        public string Timeframe { get; set; } = string.Empty; // Initialiseret

        [JsonPropertyName("regime")]
        public string Regime { get; set; } = string.Empty;   // "trend" | "range" | "breakout" | "transition" | "no_trade"

        [JsonPropertyName("strategyTag")]
        public string StrategyTag { get; set; } = string.Empty; // "trend_pullback" | "mean_reversion" | "breakout_retest" | ...

        [JsonPropertyName("confidence")]
        public double Confidence { get; set; }  // 0..1

        [JsonPropertyName("entryFrom")]
        public double EntryFrom { get; set; }

        [JsonPropertyName("entryTo")]
        public double EntryTo { get; set; }

        [JsonPropertyName("stopLoss")]
        public double StopLoss { get; set; }

        [JsonPropertyName("takeProfit1")]
        public double TakeProfit1 { get; set; }

        [JsonPropertyName("takeProfit2")]
        public double TakeProfit2 { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty; // Initialiseret
        // "waiting" | "active" | "closed"

        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty; // Initialiseret
        // "none" | "enter" | "move_stop" | "take_partial" | "close"

        [JsonPropertyName("rationale")]
        public string Rationale { get; set; } = string.Empty; // Initialiseret

        [JsonPropertyName("invalidation")]
        public string Invalidation { get; set; } = string.Empty; // Initialiseret

        // --- Ekstra hjælpermetoder du vil elske ---

        [JsonIgnore]
        public bool IsActive => Status.Equals("active", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool IsWaiting => Status.Equals("waiting", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool IsClosed => Status.Equals("closed", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool IsLong => Direction.Equals("long", StringComparison.OrdinalIgnoreCase);

        [JsonIgnore]
        public bool IsShort => Direction.Equals("short", StringComparison.OrdinalIgnoreCase);

    }
}