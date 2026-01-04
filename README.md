# OpenAiTrader

**OpenAiTrader** is a hybrid trading system that combines deterministic signal detection in MetaTrader 5 with AI-powered validation and trade management via OpenAI.  
It is designed as a **single-trade, high-probability** “gated” strategy (no grid), where **MT5 only executes when the C# + GPT backend returns a valid `TradePlan`.**

---

## 🏗 System Architecture

The system consists of two components communicating through a local HTTP server:

### 1) MetaTrader 5 Expert Advisor (Client)

The EA is the “muscle” — it handles chart logic, execution, and broker interaction.

**Core responsibilities**
- **Signal Detection (M1):** Scans for BUY/SELL candidates using:
  - **Strategy A:** MACD Cross + PSAR + RSI filter  
  - **Strategy B:** Momentum + PSAR confirmation
- **Candidate Transmission:** When a setup triggers, it sends a compact JSON snapshot to the server:  
  `POST /candidate`
- **Execution Loop:** The EA polls the server for the latest plan:  
  `GET /tradeplan`  
  Trades are only executed if the plan instructs it (`action="enter"`).
- **Live Monitoring:** While a trade is active, the EA pushes price updates for runtime plan management:  
  `POST /`
- **Feedback Loop:** Sends trade lifecycle status back to the server:  
  `POST /trade_feedback`  
  (e.g., when a trade becomes active, or is closed).

**Optional**
- **News:** The EA can push the MT5 high-impact calendar to the backend:  
  `POST /calendar`

---

### 2) C# Backend + GPT Integration (Server)

The C# console application is the “brain” — it hosts the HTTP server and bridges between MT5 and OpenAI.

**Core responsibilities**
- **Candidate Validation (Gating):**
  - Receives candidate snapshots from MT5.
  - Applies **hard filters** (e.g., overextended RSI/Stoch) before calling GPT.
  - Prompts GPT to return a structured `TradePlan` including:
    - `regime` (trend/range/breakout/transition/no_trade)
    - `strategyTag` (e.g., trend_pullback / mean_reversion / breakout_retest)
    - `confidence` (0..1)
    - Entry zone + SL + TP targets
- **Runtime Trade Management (“Copilot”):**
  - Receives price updates from MT5 while a trade is active.
  - Calls GPT only when price changed enough or time elapsed (token saver).
  - **Break Even:** moves SL to entry after a defined profit threshold.
  - **Trailing SL:** trails stop further as profit grows.
  - Can command trade closure on elevated risk (e.g., major news).

---

## ✅ TradePlan JSON Contract

All actions are driven by the `TradePlan` format.

Key fields inside `setups[0]`:
- `status`: `waiting` | `active` | `closed`
- `action`: `none` | `enter` | `move_stop` | `take_partial` | `close`
- `entryFrom`, `entryTo`, `stopLoss`, `takeProfit1`, `takeProfit2`
- `regime`, `strategyTag`, `confidence`
- `overallSummary` (always filled for explainability)

---

## 🧠 Health Monitor (per `strategyTag`)

The backend includes a **Health Monitor** that tracks performance per `strategyTag` and can **auto-disable** underperforming modules temporarily.

**What it does**
- Tracks last *N* closed trades (default **50**) per `(symbol + strategyTag)`
- Computes:
  - Expectancy in **R-multiples** (avg R)
  - Win rate, avg win R, avg loss R
  - Consecutive loss streak
- Auto-disables a strategyTag if:
  - **Expectancy** drops below threshold (with enough sample trades), or
  - **Max consecutive losses** is exceeded
- Disabled tags are respected in two ways:
  1. **Injected into GPT prompt** (“don’t choose disabled tags”)
  2. **Post-check enforcement**: if GPT still selects a disabled tag → forced `waiting/none`

**Health endpoint**
- `GET /health` → returns JSON snapshot of buckets + disabled states

---

## 🔌 HTTP Endpoints

| Endpoint | Method | Purpose |
|---|---:|---|
| `/tradeplan` | GET | EA polls current TradePlan |
| `/candidate` | POST | EA submits candidate snapshot |
| `/` | POST | EA sends price ticks while trade active |
| `/trade_feedback` | POST | EA reports active/closed events |
| `/calendar` | POST | EA sends high-impact news list (optional) |
| `/health` | GET | Health monitor snapshot |

---

## 🧠 Chat & Persistent Memory (ChatSession)

The backend maintains a persistent `ChatSession` stored in `chat_history.json`, allowing GPT to keep context across restarts.

### Send custom instructions (chat)
Use the backend chat endpoint (your server exposes this as `/assistant`).

**Example: Avoid trading Fridays after 12:00 UTC**
```bash
curl -X POST -H "Content-Type: text/plain" \
  -d "System Rule Update: From now on, do not approve any new candidates on Fridays after 12:00 UTC." \
  http://127.0.0.1:8080/assistant
```

**Example: Tighten approvals**
```bash
curl -X POST -H "Content-Type: text/plain" \
  -d "Update: Be more conservative. Only approve trades where M15 trend aligns perfectly with M1 trigger." \
  http://127.0.0.1:8080/assistant
```

These instructions are saved and will influence future decisions.

---

## 🚀 Workflow

1. **Scan:** MT5 detects an M1 technical setup.
2. **Gate:** EA sends candidate JSON to backend (`POST /candidate`).
   - **Rejected:** backend returns a plan with no entry (or empty setups). EA does nothing.
   - **Approved:** backend returns `status="waiting"` + `action="enter"` + entry/SL/TP levels.
3. **Entry:** EA triggers entry when price is within the GPT entry zone.
4. **Manage:** While trade is active:
   - EA sends price ticks (`POST /`)
   - backend updates plan via GPT (break-even / trailing / close)
   - EA applies updates (SL/TP modifications).
5. **Feedback:** EA sends lifecycle feedback (`POST /trade_feedback`) so Health Monitor can score strategyTags.

---

## ⚙️ Configuration

### MetaTrader 5 (EA)
- **Allow WebRequest:** Add `http://127.0.0.1:8080/` to:
  *Tools → Options → Expert Advisors → Allow WebRequest for listed URL*
- Key inputs:
  - `ServerURL` (must end with `/`)
  - `RefreshSeconds` (polling `/tradeplan`)
  - `PricePushSeconds` (price tick push interval while active)
  - Spread/news/no-trade window filters (optional)

### C# Application (`config.json`)
- `OpenAIApiKey`: Your OpenAI API key (or via `OPENAI_API_KEY` env var)
- `OpenAIModel`: Recommended `gpt-4o-mini` (fast + cost effective)
- `HttpPrefix`: Listener address (default `http://127.0.0.1:8080/`)
- `PriceChangeThreshold`: Minimum price change before calling GPT during runtime updates
- `Health`: health monitor settings:
  - `LookbackTrades` (default 50)
  - `MinTradesToEvaluate` (default 20)
  - `MinExpectancy`
  - `MaxConsecutiveLosses`
  - `DisableHours`

---

## 🧪 Quick Test

1. Start the C# server.
2. Verify endpoints:
   - `GET http://127.0.0.1:8080/tradeplan`
   - `GET http://127.0.0.1:8080/health`
3. Run the EA on XAUUSD M1 (or your symbol), allow WebRequest, and watch logs:
   - Candidate send → plan update → entry → runtime SL updates → trade feedback.
# GemeniBlackJackPlayer
