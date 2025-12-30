using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace OpenAiEATrader
{
    // Feedback fra MT5 EA (trade opened / closed)
    public class TradeFeedback
    {
        public string setupId { get; set; } = string.Empty;
        public string status { get; set; } = string.Empty; // active | closed
        public double price { get; set; }
    }

    /// <summary>
    /// HTTP API mellem MT5 EA og C# / GPT
    /// </summary>
    public class HttpPriceServer
    {
        private readonly string _prefix;

        private readonly Func<double, DateTime, Task> _onPriceReceived;
        private readonly Func<string> _getCurrentPlanJson;
        private readonly Func<Task<string>> _onManualRefresh;
        private readonly Func<string, Task<string>> _onChatReceived;
        private readonly Func<TradeFeedback, Task> _onTradeFeedbackReceived;

        // ⭐ VIGTIG: kandidat → GPT → TradePlan
        private readonly Func<string, Task<string>>? _onCandidateReceived;

        public HttpPriceServer(
            string prefix,
            Func<double, DateTime, Task> onPriceReceived,
            Func<string> getCurrentPlanJson,
            Func<Task<string>> onManualRefresh,
            Func<string, Task<string>> onChatReceived,
            Func<TradeFeedback, Task> onTradeFeedbackReceived,
            Func<string, Task<string>>? onCandidateReceived = null)
        {
            _prefix = prefix;
            _onPriceReceived = onPriceReceived;
            _getCurrentPlanJson = getCurrentPlanJson;
            _onManualRefresh = onManualRefresh;
            _onChatReceived = onChatReceived;
            _onTradeFeedbackReceived = onTradeFeedbackReceived;
            _onCandidateReceived = onCandidateReceived;
        }

        public async Task StartAsync()
        {
            var listener = new HttpListener();
            listener.Prefixes.Add(_prefix);
            listener.Start();

            Console.WriteLine($"HTTP Server started on: {_prefix}");

            while (true)
            {
                var ctx = await listener.GetContextAsync();
                _ = Task.Run(() => HandleRequestAsync(ctx));
            }
        }

        private static async Task<string> ReadBodyAsync(HttpListenerRequest request)
        {
            if (request.ContentLength64 <= 0) return string.Empty;

            using var reader = new StreamReader(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
            return (await reader.ReadToEndAsync()).Replace("\0", "").Trim();
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json ?? "");
            resp.StatusCode = statusCode;
            resp.ContentType = "application/json";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            resp.Close();
        }

        private static async Task WriteTextAsync(HttpListenerResponse resp, int statusCode, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text ?? "");
            resp.StatusCode = statusCode;
            resp.ContentType = "text/plain";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            resp.Close();
        }

        private async Task HandleRequestAsync(HttpListenerContext ctx)
        {
            HttpListenerRequest? request = null;

            try
            {
                request = ctx.Request;
                string path = request.Url?.AbsolutePath?.TrimEnd('/') ?? "";

                Console.WriteLine($"[HTTP INCOMING] {request.HttpMethod} {path}");

                // ---------------------------------------------------------
                // GET /tradeplan
                // ---------------------------------------------------------
                if (request.HttpMethod == "GET" && (path == "/tradeplan" || path == ""))
                {
                    string json = _getCurrentPlanJson?.Invoke() ?? "";
                    if (string.IsNullOrWhiteSpace(json) || json == "{}")
                        json = "{\"setups\":[]}";

                    await WriteJsonAsync(ctx.Response, 200, json);
                    return;
                }

                // ---------------------------------------------------------
                // GET /refresh (manual)
                // ---------------------------------------------------------
                if (request.HttpMethod == "GET" && path == "/refresh")
                {
                    string newJson = await _onManualRefresh();
                    await WriteJsonAsync(ctx.Response, 200, newJson);
                    return;
                }

                // ---------------------------------------------------------
                // POST /assistant (chat med GPT)
                // ---------------------------------------------------------
                if (request.HttpMethod == "POST" && path == "/assistant")
                {
                    string input = await ReadBodyAsync(request);
                    string reply = await _onChatReceived(input);
                    await WriteTextAsync(ctx.Response, 200, reply);
                    return;
                }

                // ---------------------------------------------------------
                // ⭐ POST /candidate  → HER SKER GODKENDELSE
                // ---------------------------------------------------------
                if (request.HttpMethod == "POST" && path == "/candidate")
                {
                    string candidateJson = await ReadBodyAsync(request);
                    if (_onCandidateReceived != null)
                    {
                        string newPlan = await _onCandidateReceived(candidateJson);
                        await WriteJsonAsync(ctx.Response, 200, newPlan);
                    }
                    else
                    {
                        await WriteTextAsync(ctx.Response, 200, "OK");
                    }
                    return;
                }

                // ---------------------------------------------------------
                // POST /trade_feedback
                // ---------------------------------------------------------
                if (request.HttpMethod == "POST" && path == "/trade_feedback")
                {
                    string body = await ReadBodyAsync(request);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        var fb = JsonSerializer.Deserialize<TradeFeedback>(body,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                        if (fb != null)
                            await _onTradeFeedbackReceived(fb);
                    }

                    await WriteTextAsync(ctx.Response, 200, "OK");
                    return;
                }

                // ---------------------------------------------------------
                // POST /calendar
                // ---------------------------------------------------------
                if (request.HttpMethod == "POST" && path == "/calendar")
                {
                    string json = await ReadBodyAsync(request);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var news = JsonSerializer.Deserialize<List<HighImpactNews>>(json,
                            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                        if (news != null)
                            NewsManager.SaveNews(news);
                    }

                    await WriteTextAsync(ctx.Response, 200, "OK");
                    return;
                }

                // ---------------------------------------------------------
                // POST /  (price tick – valgfrit)
                // ---------------------------------------------------------
                if (request.HttpMethod == "POST" && path == "")
                {
                    string body = await ReadBodyAsync(request);
                    using var doc = JsonDocument.Parse(body);
                    double price = doc.RootElement.GetProperty("price").GetDouble();
                    string time = doc.RootElement.GetProperty("time").GetString() ?? "";
                    DateTime dt = DateTime.Parse(time, CultureInfo.InvariantCulture);

                    await _onPriceReceived(price, dt);
                    await WriteTextAsync(ctx.Response, 200, "OK");
                    return;
                }

                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HTTP ERROR] {ex.Message}");
                try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
            }
        }
    }
}
