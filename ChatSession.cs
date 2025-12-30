using OpenAI.Chat;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.IO;

public class ChatSession
{
    private readonly ChatClient _client;
    private readonly string _historyPath;
    private readonly List<(string Role, string Content)> _history = new();

    // NYT: Max antal beskeder vi vil gemme (for at undgå Context Length Exceeded)
    private const int MAX_HISTORY_ITEMS = 20;

    public ChatSession(ChatClient client, string historyPath, string? systemPrompt = null)
    {
        _client = client;
        _historyPath = historyPath;

        LoadHistory();

        if (_history.Count == 0 && !string.IsNullOrWhiteSpace(systemPrompt))
        {
            _history.Add(("system", systemPrompt));
            SaveHistory();
        }
    }

    public async Task<string> SendAsync(string userInput)
    {
        _history.Add(("user", userInput));

        // RENSNING: Hvis historikken er for lang, fjerner vi de ældste (men beholder system prompten i bunden)
        if (_history.Count > MAX_HISTORY_ITEMS)
        {
            var systemPrompt = _history.FirstOrDefault(h => h.Role == "system");
            // Vi tager de nyeste beskeder
            var recent = _history.Skip(_history.Count - MAX_HISTORY_ITEMS).ToList();

            _history.Clear();
            // Genindsæt system prompt hvis den findes
            if (systemPrompt.Content != null) _history.Add(systemPrompt);
            _history.AddRange(recent.Where(r => r.Role != "system"));
        }

        var messages = new List<ChatMessage>();
        foreach (var (role, content) in _history)
        {
            messages.Add(CreateChatMessage(role, content));
        }

        ChatCompletion completion = await _client.CompleteChatAsync(messages);
        string responseText = completion.Content[0].Text;

        _history.Add(("assistant", responseText));
        SaveHistory();

        return responseText;
    }

    private ChatMessage CreateChatMessage(string role, string content)
    {
        return role.ToLower() switch
        {
            "system" => ChatMessage.CreateSystemMessage(content),
            "assistant" => ChatMessage.CreateAssistantMessage(content),
            _ => ChatMessage.CreateUserMessage(content),
        };
    }

    public class HistoryItem
    {
        public string Role { get; set; } = "";
        public string Content { get; set; } = "";
    }

    private void LoadHistory()
    {
        if (!File.Exists(_historyPath)) return;

        try
        {
            string json = File.ReadAllText(_historyPath);
            var items = JsonSerializer.Deserialize<List<HistoryItem>>(json);
            if (items == null) return;

            _history.Clear();
            foreach (var item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.Role) && !string.IsNullOrWhiteSpace(item.Content))
                {
                    _history.Add((item.Role, item.Content));
                }
            }
        }
        catch { }
    }

    private void SaveHistory()
    {
        try
        {
            var items = _history.Select(h => new HistoryItem
            {
                Role = h.Role,
                Content = h.Content
            }).ToList();

            string json = JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_historyPath, json);
        }
        catch { }
    }
}