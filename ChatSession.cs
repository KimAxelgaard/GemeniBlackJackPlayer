using OpenAI.Chat;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Linq;

public class ChatSession
{
    private readonly ChatClient _client;
    private readonly string _historyPath;
    private readonly List<(string Role, string Content)> _history = new();

    public ChatSession(ChatClient client, string historyPath, string? systemPrompt = null)
    {
        _client = client;
        _historyPath = historyPath;

        // Indlæs historik fra fil (hvis den findes)
        LoadHistory();

        // Hvis der ingen historik er endnu, kan vi tilføje en system-prompt
        if (_history.Count == 0 && !string.IsNullOrWhiteSpace(systemPrompt))
        {
            _history.Add(("system", systemPrompt));
            SaveHistory();
        }
    }

    /// <summary>
    /// Sender et nyt user-input til modellen, opdaterer historik og returnerer svaret.
    /// </summary>
    public async Task<string> SendAsync(string userInput)
    {
        // Tilføj brugers besked til intern historik
        _history.Add(("user", userInput));

        // Konverter intern historik til ChatMessage-objekter
        var messages = new List<ChatMessage>();
        foreach (var (role, content) in _history)
        {
            messages.Add(CreateChatMessage(role, content));
        }

        // API-kald
        ChatCompletion completion = await _client.CompleteChatAsync(messages);

        // Saml alt tekst-indhold fra svaret
        string answer = string.Concat(
            completion.Content.Select(part => part.Text)
        );

        // Gem assistant-svaret i historikken
        _history.Add(("assistant", answer));
        SaveHistory();

        return answer;
    }

    private ChatMessage CreateChatMessage(string role, string content)
    {
        // Map vores egne "role"-strings til de rigtige SDK-typer
        return role switch
        {
            "system" => new SystemChatMessage(content),
            "assistant" => new AssistantChatMessage(content),
            _ => new UserChatMessage(content)   // default = user
        };
    }

    /// <summary>
    /// Henter en streng med persistente instruktioner (system prompt + bruger-beskeder), 
    /// som kan injiceres i andre prompts.
    /// </summary>
    public string GetPersistentInstructions()
    {
        var instructions = new System.Text.StringBuilder();

        // Tilføj alle brugerbeskeder ("user" role), da de er dine instruktioner
        var userMessages = _history.Where(h => h.Role == "user");

        if (!userMessages.Any())
        {
            return string.Empty;
        }

        instructions.AppendLine("Brugerdefinerede instruktioner til Trade Plan fra /assistant:");
        instructions.AppendLine("--------------------------------------------------");

        // Vi inkluderer IKKE system-prompten her, da den normalt er generel.
        // Kun bruger-instrukser bruges som Trade Plan påvirkning.
        foreach (var (_, content) in userMessages)
        {
            instructions.AppendLine($"Brugerinstruks: {content}");
        }

        instructions.AppendLine("--------------------------------------------------");

        return instructions.ToString();
    }

    #region Persistence (Load/Save)

    private class HistoryItem
    {
        public string Role { get; set; } = "";
        public string Content { get; set; } = "";
    }

    private void LoadHistory()
    {
        if (!File.Exists(_historyPath))
            return;

        try
        {
            string json = File.ReadAllText(_historyPath);
            var items = JsonSerializer.Deserialize<List<HistoryItem>>(json);
            if (items == null) return;

            _history.Clear();
            foreach (var item in items)
            {
                if (!string.IsNullOrWhiteSpace(item.Role) &&
                    !string.IsNullOrWhiteSpace(item.Content))
                {
                    _history.Add((item.Role, item.Content));
                }
            }
        }
        catch
        {
            // Hvis filen er korrupt, ignorerer vi bare og starter frisk
        }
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

            string json = JsonSerializer.Serialize(items, new JsonSerializerOptions
            {
                WriteIndented = true
            });

            File.WriteAllText(_historyPath, json);
        }
        catch
        {
            // Hvis vi ikke kan gemme, lader vi bare være – chatten kører stadig
        }
    }

    #endregion
}