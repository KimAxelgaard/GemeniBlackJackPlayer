Here is a polished and professional `README.md` based on your project details and the code we have worked on.

I have structured it to clearly separate the responsibilities of the EA (Client) and the C# Application (Server), while accurately describing the new runtime management logic.

---

# OpenAiTrader

**OpenAiTrader** is a hybrid trading system that combines algorithmic signal detection with AI-powered validation and trade management. It acts as a GPT-controlled evolution of a "Replica" strategy, stripping away grid-trading logic in favor of a single, high-probability trade approach managed by OpenAI's GPT models.

## 🏗 System Architecture

The system consists of two distinct components communicating via a local HTTP server:

### 1. MetaTrader 5 Expert Advisor (Client)

The EA acts as the "muscle" of the operation. It handles technical analysis on the M1 timeframe and execution.

* **Signal Detection:** Scans the M1 chart for BUY/SELL candidates using two strategies:
* Strategy A: MACD Cross + PSAR + RSI.
* Strategy B: Momentum + PSAR.


* **Candidate Transmission:** When a signal is found, it sends a compact JSON snapshot of the market state to the C# server (`POST /candidate`).
* **Execution Loop:** The EA constantly polls the server (`GET /tradeplan`) for instructions. It only executes trades when a valid `TradePlan` is returned by the AI.
* **Live Monitoring:** Once a trade is active, the EA pushes price updates to the server every 20 seconds (`POST /`) to allow for real-time management.
* **Feedback:** Sends trade status updates (Entry, Close, TP/SL hits) back to the server.

### 2. C# Backend & GPT Integration (Server)

The C# console application acts as the "brain." It hosts a local HTTP server and bridges the gap between MT5 and OpenAI API.

* **Validation Logic:** Receives the candidate snapshot and prompts GPT to analyze it against higher timeframes (Context) and high-impact news events.
* **Trade Planning:** If approved, GPT generates a structured `TradePlan` (JSON) containing specific Entry Range, Stop Loss (SL), and Take Profit (TP) levels.
* **Runtime Management (The "Copilot"):**
* Receives price feeds every 20 seconds from the active trade.
* Checks if the price has moved significantly to save API tokens.
* **Break Even Logic:** If the trade moves **5 pips ITM** (In The Money), it commands the EA to move SL to Break Even.
* **Trailing Stop:** If the trade continues into profit, it dynamically trails the SL in ~5 pip steps to lock in gains.



## 🚀 Workflow

1. **Scanning:** MT5 detects a technical setup on the M1 chart.
2. **Gating:** The setup is sent to the C# backend. GPT evaluates the setup logic, market structure (Higher TF), and News events.
* *Rejected:* Returns an empty plan. EA does nothing.
* *Approved:* Returns a `waiting` plan with entry parameters.


3. **Entry:** EA detects price within the AI's entry zone and executes the trade. Status updates to `active`.
4. **Management:**
* MT5 sends current price ticks to C#.
* C# asks GPT: *"Current price is X. Update the plan."*
* GPT responds: *"Move SL to Y"* (Break Even or Trailing).
* MT5 receives the update and modifies the order on the broker server.



## ⚙️ Configuration

### MetaTrader 5

* **Allow WebRequest:** Add `http://127.0.0.1:8080/` to the allowed URLs in *Tools > Options > Expert Advisors*.
* **Inputs:**
* `ServerURL`: Localhost address.
* `PricePushSeconds`: Frequency of AI checks during active trades (Default: 20s).



### C# Application (`config.json`)

* `OpenAIApiKey`: Your OpenAI API key.
* `OpenAIModel`: Recommended `gpt-4o-mini` for speed and cost efficiency.
* `HttpPrefix`: Listener address (Default: `http://127.0.0.1:8080/`).

## 🛡 Features & Safety

* **Token Optimization:** The C# engine calculates price distance before calling GPT. If the price hasn't moved significantly (e.g., < 0.5 points on Gold), the API call is skipped to save costs.
* **News Filter:** Built-in integration with MT5 Calendar to block trades before High Impact news.
* **Non-Blocking Server:** Uses asynchronous threading (`Fire-and-Forget`) for price updates to prevent EA timeouts (Error 1001) during AI processing.

## ⚠️ Disclaimer

*Trading Forex and CFDs involves significant risk. This software is for educational and experimental purposes only. Use at your own risk.*
