using OpenAI.Chat;
using System;
using System.Globalization;
using System.IO;
using System.Linq; // VIGTIGT: Denne manglede måske i din version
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

        // Token-besparelse variabler
        private static double _lastGptEvaluatedPrice = 0.0;
        private static DateTime _lastGptCallTime = DateTime.MinValue;
        //private const double PriceChangeThreshold = 0.50; // Flyt på 0.5 point (5 pips på guld) før nyt kald

        private static ChatClient _chatClient = null!;
        private static ChatSession _chatSession = null!;
        private static AppConfig _cfg = null!;

        private static async Task Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            _cfg = LoadOrCreateConfig();

            var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? _cfg.OpenAIApiKey;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                Console.WriteLine("Fejl: OpenAI API Key mangler i config eller miljøvariable.");
                return;
            }

            _chatClient = new ChatClient(_cfg.OpenAIModel, apiKey);
            _chatSession = new ChatSession(_chatClient, ChatHistoryFile, _cfg.SystemPrompt);

            if (File.Exists(TradePlanFile))
                _currentPlanJson = File.ReadAllText(TradePlanFile);

            var server = new HttpPriceServer(
                _cfg.HttpPrefix,
                onPriceReceived: OnPriceReceived, // Denne er nu non-blocking
                getCurrentPlanJson: () => { lock (_planLock) return _currentPlanJson; },
                onManualRefresh: async () => "Refreshed",
                onChatReceived: async (msg) => await _chatSession.SendAsync(msg),
                onTradeFeedbackReceived: OnTradeFeedback,
                onCandidateReceived: OnCandidateReceived
            );

            Console.WriteLine($"[Server] Lytter på {_cfg.HttpPrefix}");
            await server.StartAsync();
        }

        // --- Logikken til prisopdatering (POST / fra EA) ---
        // ÆNDRET: Denne metode returnerer nu straks, mens GPT arbejder i baggrunden
        private static Task OnPriceReceived(double price, DateTime time)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    double change = Math.Abs(price - _lastGptEvaluatedPrice);
                    bool timeElapsed = (DateTime.Now - _lastGptCallTime).TotalMinutes > 5;

                    if (change < _cfg.PriceChangeThreshold && !timeElapsed)
                    {
                        return;
                    }

                    string planSnapshot;
                    lock (_planLock) planSnapshot = _currentPlanJson;

                    var newPlanJson = await TradingEngine.UpdatePlanAsync(
                        _chatClient,
                        _chatSession,
                        planSnapshot,
                        price,
                        time,
                        _cfg.CustomInstructionsPlanUpdate ?? ""
                    );

                    if (newPlanJson != planSnapshot)
                    {
                        // --- SIKKERHEDS-CHECK START ---
                        var currentPlan = JsonHelper.DeserializeTradePlan(planSnapshot);
                        var newPlan = JsonHelper.DeserializeTradePlan(newPlanJson);

                        bool hadActiveTrade = currentPlan != null && currentPlan.Setups.Any(s => s.IsActive);
                        bool newIsInvalid = newPlan == null || newPlan.Setups.Count == 0;

                        // Hvis vi havde en aktiv handel, men den nye plan er tom eller korrupt:
                        if (hadActiveTrade && newIsInvalid)
                        {
                            Console.ForegroundColor = ConsoleColor.Red;
                            Console.WriteLine($"[Sikkerhed] GPT forsøgte at slette en AKTIV handel. Handling afvist.");
                            Console.ResetColor();
                            return; // Stop her, gem ikke den tomme plan!
                        }
                        // --- SIKKERHEDS-CHECK SLUT ---

                        _lastGptEvaluatedPrice = price;
                        _lastGptCallTime = DateTime.Now;

                        lock (_planLock)
                        {
                            _currentPlanJson = newPlanJson;
                            File.WriteAllText(TradePlanFile, _currentPlanJson);
                        }
                        Console.WriteLine($"[Runtime] GPT opdaterede TradePlan ved pris {price}");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Background Error] Fejl i GPT update: {ex.Message}");
                }
            });

            return Task.CompletedTask;
        }

        private static async Task<string> OnCandidateReceived(string json)
        {
            Console.WriteLine("\n[EA] Ny kandidat modtaget. Sender til GPT...");
            var newPlanJson = await TradingEngine.ValidateCandidateAsync(_chatClient, _chatSession, json, _cfg.SystemPrompt ?? "");

            lock (_planLock)
            {
                // 1. Analyser den NYE plan (fra GPT)
                var newPlan = JsonHelper.DeserializeTradePlan(newPlanJson);
                bool newHasSetup = newPlan != null && newPlan.Setups.Count > 0;

                // 2. Analyser den NUVÆRENDE plan (i filen)
                var currentPlan = JsonHelper.DeserializeTradePlan(_currentPlanJson);
                bool currentIsWaiting = currentPlan != null &&
                                        currentPlan.Setups.Any(s => s.Status.Equals("waiting", StringComparison.OrdinalIgnoreCase));

                // 3. BESKYTTELSES-LOGIK:
                // Hvis vi allerede har en handel, der venter på at blive samlet op af EA ("waiting"),
                // og GPT bare har sendt en afvisning (tom liste) nu...
                // SÅ BEHOLD DEN GAMLE PLAN! Ellers sletter vi signalet før EA ser det.
                if (currentIsWaiting && !newHasSetup)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine($"[System] IGNORERER NY AFVISNING. Beholder eksisterende 'waiting' setup: {currentPlan?.Setups[0].Id}");
                    Console.ResetColor();

                    // Returner den gamle plan til EA'en (hvis den venter på svar på POST requesten)
                    // Men vigtigst: Vi rører ikke filen tradeplan.json!
                    return _currentPlanJson;
                }

                // Ellers: Vis hvad GPT tænkte
                try
                {
                    if (newPlan != null)
                    {
                        Console.ForegroundColor = ConsoleColor.Cyan;
                        Console.WriteLine($"[GPT Tanker] {newPlan.OverallSummary}");

                        if (newHasSetup)
                        {
                            Console.ForegroundColor = ConsoleColor.Green;
                            Console.WriteLine($"[GPT] GODKENDT! Oprettet setup: {newPlan.Setups[0].Id}");
                        }
                        else
                        {
                            Console.ForegroundColor = ConsoleColor.Yellow;
                            Console.WriteLine($"[GPT] AFVIST. Ingen setups oprettet.");
                        }
                        Console.ResetColor();
                    }
                }
                catch { }

                // Gem den nye plan
                _currentPlanJson = newPlanJson;
                File.WriteAllText(TradePlanFile, _currentPlanJson);
            }
            return newPlanJson;
        }

        private static Task OnTradeFeedback(TradeFeedback fb)
        {
            Console.WriteLine($"[EA Feedback] Setup {fb.setupId} er nu {fb.status} ved {fb.price}");

            lock (_planLock)
            {
                var plan = JsonHelper.DeserializeTradePlan(_currentPlanJson);
                if (plan != null)
                {
                    if (fb.status.Equals("closed", StringComparison.OrdinalIgnoreCase))
                    {
                        // AGGRESSIV RETTELSE:
                        // Vi fjerner ALLE setups der enten matcher ID'et ELLER allerede er markeret som closed.
                        // Dette sikrer at listen bliver 100% tom: []
                        plan.Setups.RemoveAll(s =>
                            s.Id.Equals(fb.setupId, StringComparison.OrdinalIgnoreCase) ||
                            s.Status.Equals("closed", StringComparison.OrdinalIgnoreCase)
                        );

                        Console.WriteLine($"[System] TradePlan ryddet op. Alle lukkede setups fjernet.");
                    }
                    else
                    {
                        // Opdater status (f.eks. til "active") hvis den ikke er lukket
                        var setup = plan.Setups.FirstOrDefault(s => s.Id.Equals(fb.setupId, StringComparison.OrdinalIgnoreCase));
                        if (setup != null) setup.Status = fb.status;
                    }

                    // Gem den opdaterede (og potentielt tomme) plan
                    _currentPlanJson = JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(TradePlanFile, _currentPlanJson);
                }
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

            // NY: Standard er 0.50 (Guld), men kan overskrives i JSON
            public double PriceChangeThreshold { get; set; } = 0.50;
        }
    }
}