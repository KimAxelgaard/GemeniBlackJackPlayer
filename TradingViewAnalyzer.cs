// TradingViewAnalyzer.cs (OPDATERET VERSION MED MT5 KALENDER)
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using OpenAI.Chat;
using System.ClientModel.Primitives;
using System.Linq;

namespace OpenAiEATrader
{
    public static class TradingViewAnalyzer
    {
        public static async Task<string> AnalyzeScreenshotsInMemoryAsync(
            ChatClient client,
            string symbol,
            IReadOnlyList<string> timeframes,
            IReadOnlyList<byte[]> screenshotBytes,
            string customInstructions) // FEJL RETTET: Tilføjet customInstructions parameter
        {
            if (client == null) throw new ArgumentNullException(nameof(client));
            if (timeframes == null) throw new ArgumentNullException(nameof(timeframes));
            if (screenshotBytes == null) throw new ArgumentNullException(nameof(screenshotBytes));

            int count = Math.Min(timeframes.Count, screenshotBytes.Count);
            if (count == 0)
                throw new ArgumentException("Ingen screenshots/timeframes at analysere.");

            // ---- 1) HENT NYHEDER FRA NEWSMANAGER (DATA FRA MT5) ----
            string currentNews = NewsManager.GetNewsAsText();

            // ---- 2) BUILD CONTENT PARTS ----
            var parts = new List<ChatMessageContentPart>();

            // JSON-output krav og instruktioner
            parts.Add(ChatMessageContentPart.CreateTextPart($@"
Du er en professionel daytrader.

*** VIGTIG INFORMATION OM ØKONOMISKE NYHEDER (Hentet fra MT5) ***
{currentNews}
*************************************************************

Du modtager {count} TradingView charts for {symbol}.
Du skal bruge MACD, RSI, Bollinger, POC, Volumen bars der viser køber/sælger interesse.
Du skal kigge efter trade-setup på 15 min chart og bruge buy/sell zoner og sammenhold med MACD, RSI, Bollinger m.m.
De trade-setup du laver skal du gå efter hurtige 10-15 pips TP setup, du må gerne beholde oprendelig SL i forhold til buy/sell zoner så vi undgår at ramme SL for hurtigt
Husk at kigge på 4H og Day charts for overordnet trend retning og undgå at sætte trades der går imod retningen.

Brug nyhederne ovenfor til at vurdere risikoen. Hvis der er en High-Impact nyhed tæt på (indenfor 60 min), skal du prioritere 'waiting' eller 'close' i din rationale.

*** VIGTIGT: BRUGERINSTRUKTIONER ***
{customInstructions}
***********************************

*** VIGTIGT: HANDLINGSLOGIK ***
1. Hvis du sætter action til ""enter"", SKAL status **FORBLIVE ""waiting""**. EA'en vil forsøge at eksekvere. (RETTET FRA 'active')
2. Hvis du sætter action til ""close"" eller ""take_partial"", skal du i den *samme* JSON-opdatering sætte action tilbage til **""none""** for at forhindre, at EA'en udfører handlingen igen i næste cyklus.
3. Hvis et setup er lukket (SL ramt eller manuelt lukket), sæt status til **""closed""**.
********************************

Analyser alle charts og RETURNÉR KUN ÉT JSON OBJEKT I DETTE FORMAT (ingen tekst før eller efter):

{{
  ""symbol"": ""{symbol}"",
  ""bias"": ""bullish"" | ""bearish"" | ""sideways"",
  ""overallSummary"": ""kort tekst"",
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
      ""invalidation"": ""string""
    }}
  ]
}}
"));

            // Screenshots + labels
            for (int i = 0; i < count; i++)
            {
                parts.Add(ChatMessageContentPart.CreateTextPart($"Timeframe: {timeframes[i]}"));
                parts.Add(ChatMessageContentPart.CreateImagePart(
                    BinaryData.FromBytes(screenshotBytes[i]),
                    imageBytesMediaType: "image/png"));
            }

            // ---- 3) BUILD MESSAGE ----
            var messages = new[]
            {
                ChatMessage.CreateUserMessage(parts)
            };

            // ---- 4) CALL GPT USING YOUR SDK ----
            ChatCompletion completion = await client.CompleteChatAsync(messages);

            // ---- 5) RETURN TEXT ----
            return completion.Content[0].Text;
        }
    }
}