using System.Text.Json.Serialization;

public class BlackjackDecision
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = ""; // "hit", "stand", etc.

    // Gemini returnerer koordinater i procent (0-100) af billedets størrelse
    [JsonPropertyName("clickX")]
    public double ClickX { get; set; }

    [JsonPropertyName("clickY")]
    public double ClickY { get; set; }

    [JsonPropertyName("rationale")]
    public string Rationale { get; set; } = "";

    [JsonPropertyName("currentCount")]
    public int CurrentCount { get; set; }
}
