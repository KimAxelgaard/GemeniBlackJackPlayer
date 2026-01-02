using OpenAI.Chat;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace OpenAiEATrader
{
    internal class Program
    {
        private const string ConfigFile = "config.json";
        private const string TradePlanFile = "tradeplan.json";
        private const string ChatHistoryFile = "chat_history.json";

        private static readonly object _planLock = new();
        private static string _currentPlanJson = "{\"setups\":[]}";

        private static double _lastGptEvaluatedPrice = 0.0;
        private static DateTime _lastGptCallTime = DateTime.MinValue;

        private static ChatClient _chatClient = null!;
        private static ChatSession _chatSession = null!;
        private static AppConfig _cfg = null!;
        private static HealthMonitor _health = null!;

        private static async Task Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            _cfg = LoadOrCreateConfig();

            _health = new HealthMonitor(_cfg.Health);

            var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? _cfg.OpenAIApiKey;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                Console.WriteLine("Fejl: OpenAI API Key mangler.");
                return;
            }

            _chatClient = new ChatClient(_cfg.OpenAIModel, apiKey);
            _chatSession = new ChatSession(_chatClient, ChatHistoryFile, _cfg.SystemPrompt);

            if (File.Exists(TradePlanFile))
                _currentPlanJson = File.ReadAllText(TradePlanFile);

            var server = new HttpPriceServer(
                _cfg.HttpPrefix,
                onPriceReceived: OnPriceReceived,
                getCurrentPlanJson: () => { lock (_planLock) return _currentPlanJson; },
                onManualRefresh: async () => "Refreshed",
                onChatReceived: async (msg) => await _chatSession.SendAsync(msg),
                onTradeFeedbackReceived: OnTradeFeedback,
                onCandidateReceived: OnCandidateReceived,
                getHealthJson: () => _health.GetSnapshotJson()
            );

            Console.WriteLine($"[Server] Lytter på {_cfg.HttpPrefix}");
            Console.WriteLine($"[Health] Endpoint: {_cfg.HttpPrefix.TrimEnd('/')}/health");
            await server.StartAsync();
        }

        private static Task OnPriceReceived(double price, DateTime time)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    double change = Math.Abs(price - _lastGptEvaluatedPrice);
                    bool timeElapsed = (DateTime.Now - _lastGptCallTime).TotalMinutes > 5;

                    if (change < _cfg.PriceChangeThreshold && !timeElapsed) return;

                    string planSnapshot;
                    lock (_planLock) planSnapshot = _currentPlanJson;

                    var newPlanJson = await TradingEngine.UpdatePlanAsync(
                        _chatClient, _chatSession, planSnapshot, price, time, _cfg.CustomInstructionsPlanUpdate ?? ""
                    );

                    if (newPlanJson != planSnapshot)
                    {
                        var newPlan = JsonHelper.DeserializeTradePlan(newPlanJson);

                        if (newPlan != null && !string.IsNullOrEmpty(newPlan.OverallSummary))
                        {
                            Console.ForegroundColor = ConsoleColor.Cyan;
                            Console.WriteLine($"[GPT Tanker - Update] {newPlan.OverallSummary}");
                            Console.ResetColor();
                        }

                        var currentPlan = JsonHelper.DeserializeTradePlan(planSnapshot);
                        if (currentPlan != null && currentPlan.Setups.Any(s => s.IsActive) && (newPlan == null || newPlan.Setups.Count == 0))
                        {
                            Console.ForegroundColor = ConsoleColor.Red;
                            Console.WriteLine("[Sikkerhed] GPT forsøgte at slette en AKTIV handel. Afvist.");
                            Console.ResetColor();
                            return;
                        }

                        _lastGptEvaluatedPrice = price;
                        _lastGptCallTime = DateTime.Now;

                        lock (_planLock)
                        {
                            _currentPlanJson = newPlanJson;
                            File.WriteAllText(TradePlanFile, _currentPlanJson);
                        }
                        Console.WriteLine($"[Runtime] Plan opdateret ved {price}");
                    }
                }
                catch (Exception ex) { Console.WriteLine($"[Error] {ex.Message}"); }
            });
            return Task.CompletedTask;
        }

        private static async Task<string> OnCandidateReceived(string json)
        {
            Console.WriteLine("\n[EA] Ny kandidat modtaget...");

            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("rsi", out var r))
                    Console.WriteLine($"[Data] RSI: {r.GetDouble():0.00}");
                if (doc.RootElement.TryGetProperty("stochastic", out var s))
                    Console.WriteLine($"[Data] Stoch: {s.GetDouble():0.00}");
            }
            catch { /* ignore */ }

            var newPlanJson = await TradingEngine.ValidateCandidateAsync(
                _chatClient, _chatSession, json, healthMonitor: _health, customInstructions: _cfg.CustomInstructionsCandidate ?? ""
            );

            lock (_planLock)
            {
                var newPlan = JsonHelper.DeserializeTradePlan(newPlanJson);
                if (newPlan != null)
                {
                    Console.ForegroundColor = ConsoleColor.Cyan;
                    Console.WriteLine($"[GPT Tanker] {newPlan.OverallSummary}");
                    Console.ResetColor();

                    if (newPlan.Setups?.Any() == true)
                    {
                        var s0 = newPlan.Setups[0];
                        Console.WriteLine($"[Plan] regime={s0.Regime} tag={s0.StrategyTag} conf={s0.Confidence:0.00} action={s0.Action} status={s0.Status}");
                    }
                }

                _currentPlanJson = newPlanJson;
                File.WriteAllText(TradePlanFile, _currentPlanJson);
            }

            return newPlanJson;
        }

        private static Task OnTradeFeedback(TradeFeedback fb)
        {
            lock (_planLock)
            {
                var plan = JsonHelper.DeserializeTradePlan(_currentPlanJson);
                if (plan == null) return Task.CompletedTask;

                var setup = plan.Setups.FirstOrDefault(s => s.Id.Equals(fb.setupId, StringComparison.OrdinalIgnoreCase));

                if (fb.status.Equals("active", StringComparison.OrdinalIgnoreCase))
                {
                    if (setup != null)
                    {
                        // ✅ Record open for health monitor
                        _health.RecordOpen(
                            setupId: fb.setupId,
                            symbol: plan.Symbol,
                            strategyTag: setup.StrategyTag,
                            direction: setup.Direction,
                            entryPrice: fb.price,
                            stopLossAtEntry: setup.StopLoss
                        );

                        setup.Status = "active";
                        Console.WriteLine($"[System] Handel AKTIV: {fb.setupId} tag={setup.StrategyTag} entry={fb.price}");
                    }
                    else
                    {
                        Console.WriteLine($"[Warn] active feedback men setup ikke fundet: {fb.setupId}");
                    }
                }
                else if (fb.status.Equals("closed", StringComparison.OrdinalIgnoreCase))
                {
                    // ✅ Record close for health monitor (beregner R og evt disable)
                    _health.RecordClose(fb.setupId, fb.price);

                    plan.Setups.RemoveAll(s => s.Id.Equals(fb.setupId, StringComparison.OrdinalIgnoreCase) ||
                                               s.Status.Equals("closed", StringComparison.OrdinalIgnoreCase));

                    Console.WriteLine($"[System] Handel LUKKET og FJERNET: {fb.setupId} close={fb.price}");
                }
                else
                {
                    if (setup != null) setup.Status = fb.status;
                }

                _currentPlanJson = JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(TradePlanFile, _currentPlanJson);
            }

            return Task.CompletedTask;
        }

        private static AppConfig LoadOrCreateConfig()
        {
            if (!File.Exists(ConfigFile))
            {
                var cfg = new AppConfig();
                File.WriteAllText(ConfigFile, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
                return cfg;
            }
            return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigFile)) ?? new AppConfig();
        }

        public class AppConfig
        {
            public string HttpPrefix { get; set; } = "http://127.0.0.1:8080/";
            public string OpenAIModel { get; set; } = "gpt-4o-mini";
            public string OpenAIApiKey { get; set; } = "";

            public string? SystemPrompt { get; set; } = "Du er en trading-assistent...";
            public string? CustomInstructionsPlanUpdate { get; set; } = "";
            public string? CustomInstructionsCandidate { get; set; } = "";

            public double PriceChangeThreshold { get; set; } = 0.50;

            // ✅ Health config (skrives i config.json)
            public HealthConfig Health { get; set; } = new HealthConfig();
        }
    }
}
