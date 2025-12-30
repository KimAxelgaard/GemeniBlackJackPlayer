//+------------------------------------------------------------------+
//| GPT_Gated_Trader.mq5                                             |
//| Purpose: Run an M1 trigger strategy, but ONLY execute trades      |
//|          when your C# + GPT returns an approved TradePlan.        |
//|                                                                  |
//| Architecture                                                     |
//|  - EA detects M1 BUY/SELL candidate (MACD+PSAR+RSI OR Momentum)   |
//|  - EA sends a compact "candidate snapshot" to C# (POST /candidate)|
//|  - EA polls TradePlan from C# (GET /tradeplan)                    |
//|  - EA executes/managed trades ONLY via TradePlan actions          |
//|                                                                  |
//| Dependencies                                                     |
//|  - json.mqh (your JSONParser/JSONValue)                           |
//|  - MT5: allow WebRequest for http://127.0.0.1:8080 in Options     |
//+------------------------------------------------------------------+
#property strict

#include <Trade\Trade.mqh>
#include <json.mqh>

//-------------------------
// Inputs: Server / Exec
//-------------------------
input string ServerURL       = "http://127.0.0.1:8080/";  // must end with /
input int    RefreshSeconds  = 15;                        // GET /tradeplan polling
input double LotSize         = 0.01;
input int    Slippage        = 50;                        // points
input long   MagicNumber     = 987654;

//-------------------------
// Inputs: Price push to C# (only while trade is active)
//-------------------------
input bool SendPriceWhileInTrade = true;
input int  PricePushSeconds      = 20;   // send POST / every N seconds while position is open

//-------------------------
// Inputs: Strategy (M1 trigger)
//-------------------------
input int      MACDFast      = 12;
input int      MACDSlow      = 26;
input int      MACDSignal    = 9;
input double   PSARStep      = 0.01;
input double   PSARMax       = 0.10;

input int      RSIPeriod     = 14;
input double   RsiTrigger    = 55.0;

input int      MomentumPeriod   = 14;
input double   MomentumTrigger  = 120.0;

//-------------------------
// Inputs: Higher TF context (for GPT)
//-------------------------
input ENUM_TIMEFRAMES ContextTF1 = PERIOD_M15;
input ENUM_TIMEFRAMES ContextTF2 = PERIOD_H1;
input int             EMAFast    = 50;
input int             EMASlow    = 200;
input int             ATRPeriod  = 14;

//-------------------------
// Inputs: Filters
//-------------------------
input bool UseSpreadFilter    = true;
input int  MaxSpreadPoints    = 40;

input bool UseNewsFilter              = true; // block when high-impact news ~1 hour ahead
input int  NewsFreezeBeforeMinutes    = 60;
input int  NewsFreezeAfterMinutes     = 30;   // not used on EA side (server can use it), here we only block before

//-------------------------
// Inputs: No-trade windows (UTC)  "HH:MM-HH:MM,HH:MM-HH:MM"
//-------------------------
input bool   UseNoTradeWindows = true;
input string NoTrade_Mon = "06:00-09:00,13:00-14:30";
input string NoTrade_Tue = "06:00-09:00,13:00-14:30";
input string NoTrade_Wed = "06:00-09:00,13:00-14:30";
input string NoTrade_Thu = "06:00-09:00,13:00-14:30";
input string NoTrade_Fri = "06:00-09:00,13:00-14:30,20:00-23:59";
input string NoTrade_Sat = "00:00-23:59";
input string NoTrade_Sun = "00:00-23:59";

//-------------------------
// Inputs: Candidate sending control
//-------------------------
input int CandidateCooldownSeconds = 20;  // minimum time between candidate POSTs
input bool SendCalendarHourly = false;    // optional: POST /calendar once per hour

//-------------------------
// Globals
//-------------------------
CTrade trade;

datetime g_lastPricePush = 0;
datetime g_lastPlanPoll  = 0;

string   g_rootUrl      = "";
string   g_lastPlanJson = "";
datetime g_lastPlanFetch= 0;

datetime g_lastBarTimeM1 = 0;
datetime g_lastCandidateSent = 0;
string   g_lastCandidateKey  = "";

datetime g_lastCalendarFetch = 0;

// Indicator handles (M1)
int hMACD = INVALID_HANDLE;
int hRSI  = INVALID_HANDLE;
int hMOM  = INVALID_HANDLE;
int hSAR  = INVALID_HANDLE;
int hATR1 = INVALID_HANDLE;

// Context TF handles
int hEMA1_fast = INVALID_HANDLE;
int hEMA1_slow = INVALID_HANDLE;
int hRSI1      = INVALID_HANDLE;
int hATR1_ctx  = INVALID_HANDLE;

int hEMA2_fast = INVALID_HANDLE;
int hEMA2_slow = INVALID_HANDLE;
int hRSI2      = INVALID_HANDLE;
int hATR2_ctx  = INVALID_HANDLE;

// Buffers (CHANGED: dynamic arrays to allow ArraySetAsSeries)
double macdMain[];
double macdSignalArr[];
double rsiArr[];
double momArr[];
double sarArr[];
double atrArr[];

bool SendPriceUpdateToServer()
{
   // Server expects: { "price": ..., "time": "yyyy.MM.dd HH:mm:ss" }  (it accepts both . and -)
   double mid = (SymbolInfoDouble(_Symbol, SYMBOL_BID) + SymbolInfoDouble(_Symbol, SYMBOL_ASK)) * 0.5;
   string t   = TimeToString(TimeTradeServer(), TIME_DATE|TIME_SECONDS);

   string j = "{";
   j += "\"price\":" + DoubleToString(mid, _Digits) + ",";
   j += "\"time\":\"" + t + "\"";
   j += "}";

   // POST /  => in our HttpPostJson, use empty path
   return HttpPostJson("", j, 5000);
}

//+------------------------------------------------------------------+
//| Utility: ensure root URL ends with "/"                            |
//+------------------------------------------------------------------+
string NormalizeRootUrl(string url)
{
   string u = url;
   if(StringLen(u) == 0) return u;
   if(StringSubstr(u, StringLen(u)-1) != "/") u += "/";
   return u;
}

//+------------------------------------------------------------------+
//| Utility: safe WebRequest POST JSON                                |
//+------------------------------------------------------------------+
bool HttpPostJson(const string path, const string json, int timeout_ms=10000)
{
   string fullUrl = g_rootUrl + path;

   string headers_in = "Content-Type: application/json\r\n";
   uchar body[];
   StringToCharArray(json, body, 0, StringLen(json));

   uchar result[];
   string headers_out;

   int status = WebRequest("POST", fullUrl, headers_in, timeout_ms, body, result, headers_out);
   if(status == 200) return true;

   PrintFormat("❌ POST %s failed: status=%d", fullUrl, status);
   return false;
}

//+------------------------------------------------------------------+
//| Utility: safe WebRequest GET                                      |
//+------------------------------------------------------------------+
string HttpGet(const string path, int timeout_ms=5000)
{
   string fullUrl = g_rootUrl + path;

   uchar data[];
   uchar result[];
   string headers_out;

   int status = WebRequest("GET", fullUrl, NULL, timeout_ms, data, result, headers_out);
   if(status != 200)
   {
      // do not spam too hard
      if(status != 404)
        PrintFormat("❌ GET %s failed: status=%d", fullUrl, status);
      return "";
   }
   return CharArrayToString(result);
}

//+------------------------------------------------------------------+
//| Position helpers                                                  |
//+------------------------------------------------------------------+
bool HasActiveTrade()
{
   for(int i = PositionsTotal()-1; i >= 0; i--)
   {
      ulong ticket = PositionGetTicket(i);
      if(!PositionSelectByTicket(ticket)) continue;

      if(PositionGetString(POSITION_SYMBOL) != _Symbol) continue;
      if((long)PositionGetInteger(POSITION_MAGIC) != MagicNumber) continue;

      return true;
   }
   return false;
}

bool SelectPositionByComment(const string setupId)
{
   for(int i = PositionsTotal()-1; i >= 0; i--)
   {
      ulong ticket = PositionGetTicket(i);
      if(!PositionSelectByTicket(ticket)) continue;

      if(PositionGetString(POSITION_SYMBOL) != _Symbol) continue;
      if((long)PositionGetInteger(POSITION_MAGIC) != MagicNumber) continue;

      string comment = PositionGetString(POSITION_COMMENT);
      if(comment == setupId) return true;
   }
   return false;
}

//+------------------------------------------------------------------+
//| No-trade windows (UTC)                                            |
//+------------------------------------------------------------------+
bool IsInTimeRange(const string range, datetime utcTime)
{
   if(range == "") return false;

   string parts[];
   if(StringSplit(range, '-', parts) != 2) return false;

   int sh = (int)StringToInteger(StringSubstr(parts[0], 0, 2));
   int sm = (int)StringToInteger(StringSubstr(parts[0], 3, 2));
   int eh = (int)StringToInteger(StringSubstr(parts[1], 0, 2));
   int em = (int)StringToInteger(StringSubstr(parts[1], 3, 2));

   int startMin = sh*60 + sm;
   int endMin   = eh*60 + em;

   MqlDateTime tt;
   TimeToStruct(utcTime, tt);
   int nowMin = tt.hour*60 + tt.min;

   if(startMin <= endMin)
      return (nowMin >= startMin && nowMin <= endMin);

   // crosses midnight
   return (nowMin >= startMin || nowMin <= endMin);
}

string GetNoTradeScheduleForToday(datetime utcTime)
{
   MqlDateTime tt;
   TimeToStruct(utcTime, tt);

   switch(tt.day_of_week) // 0=Sun..6=Sat
   {
      case 1: return NoTrade_Mon;
      case 2: return NoTrade_Tue;
      case 3: return NoTrade_Wed;
      case 4: return NoTrade_Thu;
      case 5: return NoTrade_Fri;
      case 6: return NoTrade_Sat;
      case 0: return NoTrade_Sun;
   }
   return "";
}

bool TradingAllowedNow()
{
   if(!UseNoTradeWindows) return true;

   datetime utc_now = TimeGMT();
   string schedule = GetNoTradeScheduleForToday(utc_now);
   if(schedule == "") return true;

   string windows[];
   int n = StringSplit(schedule, ',', windows);
   if(n <= 0) return true;

   for(int i=0;i<n;i++)
   {
      string w = windows[i];
      StringTrimLeft(w);
      StringTrimRight(w);
      if(w == "") continue;

      if(IsInTimeRange(w, utc_now))
         return false;
   }
   return true;
}

//+------------------------------------------------------------------+
//| News filter: block if HIGH impact is ~NewsFreezeBeforeMinutes ahead |
//| Uses MT5 economic calendar directly.                             |
//+------------------------------------------------------------------+
bool IsHighImpactNewsSoon()
{
   if(!UseNewsFilter) return false;

   datetime now = TimeTradeServer();
   datetime trigger_min = now + NewsFreezeBeforeMinutes*60;
   datetime trigger_max = trigger_min + 90; // 1.5 min tolerance

   MqlCalendarValue values[];
   MqlCalendarEvent ev;

   if(!CalendarValueHistory(values, now, trigger_max))
      return false;

   for(int i=0;i<ArraySize(values);i++)
   {
      datetime t = values[i].time;
      if(t < trigger_min || t > trigger_max) continue;

      if(!CalendarEventById(values[i].event_id, ev)) continue;
      if(ev.importance != CALENDAR_IMPORTANCE_HIGH) continue;

      PrintFormat("🔔 Blocking: HIGH impact news soon: %s at %s",
                  ev.name, TimeToString(t, TIME_DATE|TIME_MINUTES));
      return true;
   }
   return false;
}

//+------------------------------------------------------------------+
//| Levels & context helpers                                          |
//+------------------------------------------------------------------+
double GetD1High(int shift) { return iHigh(_Symbol, PERIOD_D1, shift); }
double GetD1Low (int shift) { return iLow (_Symbol, PERIOD_D1, shift); }

double NearestRoundLevel(double price)
{
   // For XAUUSD, a 10-dollar round is usually meaningful.
   // If you want 5 instead, change 10.0 -> 5.0
   double step = 10.0;
   double k = MathRound(price / step);
   return k * step;
}

bool GetContextTF(ENUM_TIMEFRAMES tf,
                  int hEmaFast, int hEmaSlow, int hRsi, int hAtr,
                  double &closePrev,
                  double &emaFastPrev, double &emaSlowPrev,
                  double &rsiPrev, double &atrPrev,
                  bool &priceAboveEmaSlow, bool &emaFastAboveEmaSlow)
{
   closePrev = iClose(_Symbol, tf, 1);
   if(closePrev == 0.0) return false;

   // CHANGED: b1 dynamic (fixes ArraySetAsSeries warning)
   double b1[];
   ArrayResize(b1, 2);
   ArraySetAsSeries(b1, true);

   if(CopyBuffer(hEmaFast, 0, 0, 2, b1) < 2) return false;
   emaFastPrev = b1[1];

   if(CopyBuffer(hEmaSlow, 0, 0, 2, b1) < 2) return false;
   emaSlowPrev = b1[1];

   if(CopyBuffer(hRsi, 0, 0, 2, b1) < 2) return false;
   rsiPrev = b1[1];

   if(CopyBuffer(hAtr, 0, 0, 2, b1) < 2) return false;
   atrPrev = b1[1];

   priceAboveEmaSlow = (closePrev > emaSlowPrev);
   emaFastAboveEmaSlow = (emaFastPrev > emaSlowPrev);
   return true;
}

void GetSwingHL(ENUM_TIMEFRAMES tf, int lookbackBars, double &swingHigh, double &swingLow)
{
   swingHigh = 0.0;
   swingLow  = 0.0;
   int bars = Bars(_Symbol, tf);
   if(bars < lookbackBars + 5) return;

   swingHigh = -DBL_MAX;
   swingLow  = DBL_MAX;

   for(int i=1; i<=lookbackBars; i++)
   {
      double h = iHigh(_Symbol, tf, i);
      double l = iLow(_Symbol, tf, i);
      if(h > swingHigh) swingHigh = h;
      if(l < swingLow)  swingLow  = l;
   }
}

//+------------------------------------------------------------------+
//| Candidate snapshot JSON                                           |
//+------------------------------------------------------------------+
string BuildCandidateJson(const string direction, const string trigger_reason)
{
   double bid = SymbolInfoDouble(_Symbol, SYMBOL_BID);
   double ask = SymbolInfoDouble(_Symbol, SYMBOL_ASK);
   long spreadPts = SymbolInfoInteger(_Symbol, SYMBOL_SPREAD);

   datetime utc_now = TimeGMT();
   string timeStr = TimeToString(utc_now, TIME_DATE|TIME_SECONDS);

   // M1 indicators (we use last closed bar = index 1)
   double rsiPrev = rsiArr[1];
   double momPrev = momArr[1];
   double macdMainPrev = macdMain[1];
   double macdSigPrev  = macdSignalArr[1];
   double macdHistPrev = macdMainPrev - macdSigPrev;

   double sarPrev = sarArr[0];
   double closePrev = iClose(_Symbol, PERIOD_M1, 1);

   string psarState = (sarPrev < closePrev ? "bull" : "bear");

   double atrM1 = atrArr[1];

   // Context TF1
   double c1Close, c1EmaF, c1EmaS, c1Rsi, c1Atr;
   bool c1PriceAbove, c1EmaAlign;

   // Context TF2
   double c2Close, c2EmaF, c2EmaS, c2Rsi, c2Atr;
   bool c2PriceAbove, c2EmaAlign;

   bool ok1 = GetContextTF(ContextTF1, hEMA1_fast, hEMA1_slow, hRSI1, hATR1_ctx,
                           c1Close, c1EmaF, c1EmaS, c1Rsi, c1Atr, c1PriceAbove, c1EmaAlign);
   bool ok2 = GetContextTF(ContextTF2, hEMA2_fast, hEMA2_slow, hRSI2, hATR2_ctx,
                           c2Close, c2EmaF, c2EmaS, c2Rsi, c2Atr, c2PriceAbove, c2EmaAlign);

   // Levels
   double prevHigh = GetD1High(1);
   double prevLow  = GetD1Low(1);
   double dayHigh  = GetD1High(0);
   double dayLow   = GetD1Low(0);

   double roundLvl = NearestRoundLevel((bid+ask)*0.5);
   double distRound = (atrM1 > 0.0 ? MathAbs(((bid+ask)*0.5) - roundLvl)/atrM1 : 0.0);

   double swingH, swingL;
   GetSwingHL(ContextTF1, 20, swingH, swingL);

   // Risk-ish info (lightweight)
   double equity = AccountInfoDouble(ACCOUNT_EQUITY);

   bool tradeAllowed = TradingAllowedNow();
   bool newsBlocking = IsHighImpactNewsSoon();

   // NOTE: escape quotes in trigger_reason if needed (we keep it simple)
   string jr = trigger_reason;
   StringReplace(jr, "\"", "'");

   // Build JSON (compact, predictable)
   string j = "{";
   j += "\"symbol\":\"" + _Symbol + "\",";
   j += "\"time_utc\":\"" + timeStr + "\",";
   j += "\"direction\":\"" + direction + "\",";
   j += "\"trigger_reason\":\"" + jr + "\",";
   j += "\"bid\":" + DoubleToString(bid, _Digits) + ",";
   j += "\"ask\":" + DoubleToString(ask, _Digits) + ",";
   j += "\"spread_points\":" + IntegerToString((int)spreadPts) + ",";
   j += "\"equity\":" + DoubleToString(equity, 2) + ",";
   j += "\"filters\":{";
   j += "\"trading_allowed_now\":" + string(tradeAllowed ? "true":"false") + ",";
   j += "\"news_blocking_now\":" + string(newsBlocking ? "true":"false");
   j += "},";

   j += "\"m1\":{";
   j += "\"close_prev\":" + DoubleToString(closePrev, _Digits) + ",";
   j += "\"rsi_prev\":" + DoubleToString(rsiPrev, 2) + ",";
   j += "\"momentum_prev\":" + DoubleToString(momPrev, 2) + ",";
   j += "\"macd_main_prev\":" + DoubleToString(macdMainPrev, 6) + ",";
   j += "\"macd_signal_prev\":" + DoubleToString(macdSigPrev, 6) + ",";
   j += "\"macd_hist_prev\":" + DoubleToString(macdHistPrev, 6) + ",";
   j += "\"psar_value\":" + DoubleToString(sarPrev, _Digits) + ",";
   j += "\"psar_state\":\"" + psarState + "\",";
   j += "\"atr14\":" + DoubleToString(atrM1, _Digits);
   j += "},";

   j += "\"context\":{";
   j += "\"tf1\":\"" + EnumToString(ContextTF1) + "\",";
   j += "\"tf2\":\"" + EnumToString(ContextTF2) + "\",";

   j += "\"tf1_state\":{";
   j += "\"ok\":" + string(ok1 ? "true":"false") + ",";
   j += "\"close_prev\":" + DoubleToString(c1Close, _Digits) + ",";
   j += "\"ema_fast\":" + DoubleToString(c1EmaF, _Digits) + ",";
   j += "\"ema_slow\":" + DoubleToString(c1EmaS, _Digits) + ",";
   j += "\"rsi\":" + DoubleToString(c1Rsi, 2) + ",";
   j += "\"atr14\":" + DoubleToString(c1Atr, _Digits) + ",";
   j += "\"price_above_ema_slow\":" + string(c1PriceAbove ? "true":"false") + ",";
   j += "\"ema_fast_above_ema_slow\":" + string(c1EmaAlign ? "true":"false") + ",";
   j += "\"swing_high\":" + DoubleToString(swingH, _Digits) + ",";
   j += "\"swing_low\":" + DoubleToString(swingL, _Digits);
   j += "},";

   j += "\"tf2_state\":{";
   j += "\"ok\":" + string(ok2 ? "true":"false") + ",";
   j += "\"close_prev\":" + DoubleToString(c2Close, _Digits) + ",";
   j += "\"ema_fast\":" + DoubleToString(c2EmaF, _Digits) + ",";
   j += "\"ema_slow\":" + DoubleToString(c2EmaS, _Digits) + ",";
   j += "\"rsi\":" + DoubleToString(c2Rsi, 2) + ",";
   j += "\"atr14\":" + DoubleToString(c2Atr, _Digits) + ",";
   j += "\"price_above_ema_slow\":" + string(c2PriceAbove ? "true":"false") + ",";
   j += "\"ema_fast_above_ema_slow\":" + string(c2EmaAlign ? "true":"false");
   j += "}";
   j += "},";

   j += "\"levels\":{";
   j += "\"prev_day_high\":" + DoubleToString(prevHigh, _Digits) + ",";
   j += "\"prev_day_low\":"  + DoubleToString(prevLow,  _Digits) + ",";
   j += "\"day_high\":"      + DoubleToString(dayHigh,  _Digits) + ",";
   j += "\"day_low\":"       + DoubleToString(dayLow,   _Digits) + ",";
   j += "\"round_level\":"   + DoubleToString(roundLvl, 2) + ",";
   j += "\"dist_to_round_atr\":" + DoubleToString(distRound, 3);
   j += "}";

   j += "}";

   return j;
}

//+------------------------------------------------------------------+
//| TradePlan processing (same pattern as your working executor)      |
//+------------------------------------------------------------------+
bool SetFillingMode(MqlTradeRequest &req)
{
   int mode = (int)SymbolInfoInteger(_Symbol, SYMBOL_FILLING_MODE);
   if(mode == SYMBOL_FILLING_FOK)      req.type_filling = ORDER_FILLING_FOK;
   else if(mode == SYMBOL_FILLING_IOC) req.type_filling = ORDER_FILLING_IOC;
   else                               req.type_filling = ORDER_FILLING_FOK;
   return true;
}

bool SendTradeFeedback(const string setupId, const string status, double price)
{
   string data = "{\"setupId\":\"" + setupId + "\",\"status\":\"" + status + "\",\"price\":" + DoubleToString(price, _Digits) + "}";
   StringTrimRight(data);
   return HttpPostJson("trade_feedback", data, 10000);
}

bool OpenBuy_Market(double lots, double sl_price, double tp_price, const string setupId)
{
   MqlTradeRequest req; MqlTradeResult res;
   ZeroMemory(req); ZeroMemory(res);

   double price = SymbolInfoDouble(_Symbol, SYMBOL_ASK);

   req.action    = TRADE_ACTION_DEAL;
   req.symbol    = _Symbol;
   req.volume    = lots;
   req.type      = ORDER_TYPE_BUY;
   req.price     = price;
   req.deviation = Slippage;
   req.type_time = ORDER_TIME_GTC;
   req.magic     = MagicNumber;
   req.comment   = setupId;

   if(sl_price > 0) req.sl = NormalizeDouble(sl_price, _Digits);
   if(tp_price > 0) req.tp = NormalizeDouble(tp_price, _Digits);

   SetFillingMode(req);

   bool sent = OrderSend(req, res);
   bool ok   = (sent && res.retcode == TRADE_RETCODE_DONE);

   if(!ok)
   {
      PrintFormat("❌ BUY failed: retcode=%d (%s) price=%.5f sl=%.5f tp=%.5f",
                  res.retcode, res.comment, price, req.sl, req.tp);
      return false;
   }

   SendTradeFeedback(setupId, "active", price);
   return true;
}

bool OpenSell_Market(double lots, double sl_price, double tp_price, const string setupId)
{
   MqlTradeRequest req; MqlTradeResult res;
   ZeroMemory(req); ZeroMemory(res);

   double price = SymbolInfoDouble(_Symbol, SYMBOL_BID);

   req.action    = TRADE_ACTION_DEAL;
   req.symbol    = _Symbol;
   req.volume    = lots;
   req.type      = ORDER_TYPE_SELL;
   req.price     = price;
   req.deviation = Slippage;
   req.type_time = ORDER_TIME_GTC;
   req.magic     = MagicNumber;
   req.comment   = setupId;

   if(sl_price > 0) req.sl = NormalizeDouble(sl_price, _Digits);
   if(tp_price > 0) req.tp = NormalizeDouble(tp_price, _Digits);

   SetFillingMode(req);

   bool sent = OrderSend(req, res);
   bool ok   = (sent && res.retcode == TRADE_RETCODE_DONE);

   if(!ok)
   {
      PrintFormat("❌ SELL failed: retcode=%d (%s) price=%.5f sl=%.5f tp=%.5f",
                  res.retcode, res.comment, price, req.sl, req.tp);
      return false;
   }

   SendTradeFeedback(setupId, "active", price);
   return true;
}

//+------------------------------------------------------------------+
//| ManagePosition: Håndterer Stop Loss, Take Profit og Lukning      |
//+------------------------------------------------------------------+
void ManagePosition(const string setupId, const string action, double sl, double tp1, double tp2)
{
   if(!SelectPositionByComment(setupId)) return;

   double currentSl = PositionGetDouble(POSITION_SL);
   double currentTp = PositionGetDouble(POSITION_TP);
   double bid = SymbolInfoDouble(_Symbol, SYMBOL_BID);
   double ask = SymbolInfoDouble(_Symbol, SYMBOL_ASK);
   
   // Hent mæglerens minimumsafstand i points
   int stopLevel = (int)SymbolInfoInteger(_Symbol, SYMBOL_TRADE_STOPS_LEVEL);
   double minDistance = stopLevel * _Point;

   double targetSl = NormalizeDouble(sl, _Digits);
   double targetTp = NormalizeDouble(tp1, _Digits);

   // SIKKERHED: Tjek om SL er for tæt på prisen
   if(PositionGetInteger(POSITION_TYPE) == POSITION_TYPE_SELL)
   {
      // I en SELL skal SL være mindst 'minDistance' OVER ask-prisen
      if(targetSl > 0 && targetSl < ask + minDistance) {
         Print("⚠ SL for tæt på pris (StopLevel). Skipper modify.");
         return; 
      }
   }
   else // BUY
   {
      // I en BUY skal SL være mindst 'minDistance' UNDER bid-prisen
      if(targetSl > 0 && targetSl > bid - minDistance) {
         Print("⚠ SL for tæt på pris (StopLevel). Skipper modify.");
         return;
      }
   }

   if(targetSl > 0 && (MathAbs(targetSl - currentSl) > _Point))
   {
      if(trade.PositionModify(_Symbol, targetSl, targetTp))
         Print("✅ SL opdateret.");
      else
         Print("❌ Modify fejl: ", trade.ResultRetcode(), " SL=", targetSl);
   }
}

void CheckEntry(const string setupId, const string direction, double entryFrom, double entryTo, double sl, double tp)
{
   if(SelectPositionByComment(setupId)) return;

   double bid = SymbolInfoDouble(_Symbol, SYMBOL_BID);
   double ask = SymbolInfoDouble(_Symbol, SYMBOL_ASK);
   double mid = (bid + ask) * 0.5;

   entryFrom = NormalizeDouble(entryFrom, _Digits);
   entryTo   = NormalizeDouble(entryTo,   _Digits);

   if(mid < entryFrom || mid > entryTo) return;

   Print("🔔 ENTRY TRIGGERED for Setup ", setupId, " (", direction, ").");

   if(direction == "long")
      OpenBuy_Market(LotSize, sl, tp, setupId);
   else if(direction == "short")
      OpenSell_Market(LotSize, sl, tp, setupId);
}

void ProcessTradePlan(const string json)
{
   JSONParser parser;
   JSONValue *root = parser.Parse(json);
   if(root == NULL) return;
   if(!root.IsObject()) { delete root; return; }

   JSONValue *setups = root.Get("setups");
   if(setups == NULL || !setups.IsArray()) { delete root; return; }

   int setupsCount = setups.ArraySize();
   if(setupsCount <= 0) { delete root; return; }

   for(int i=0;i<setupsCount;i++)
   {
      JSONValue *setup = setups.ArrayGet(i);
      if(setup == NULL || !setup.IsObject()) continue;

      string setupId="", status="", direction="", action="";
      setup.GetString("id", setupId);
      setup.GetString("status", status);
      setup.GetString("direction", direction);
      setup.GetString("action", action);

      double entryFrom=0.0, entryTo=0.0, sl=0.0, tp1=0.0, tp2=0.0;
      setup.GetDouble("entryFrom", entryFrom);
      setup.GetDouble("entryTo", entryTo);
      setup.GetDouble("stopLoss", sl);
      setup.GetDouble("takeProfit1", tp1);
      setup.GetDouble("takeProfit2", tp2);

      if(status == "active")
      {
         ManagePosition(setupId, action, sl, tp1, tp2);
         continue;
      }

      if(status == "waiting")
      {
         // for entry we use TP1 as main TP
         CheckEntry(setupId, direction, entryFrom, entryTo, sl, tp1);
         continue;
      }

      if(status == "closed")
      {
         if(SelectPositionByComment(setupId))
         {
            if(trade.PositionClose(_Symbol))
               Print("✅ Position ", setupId, ": Closed by plan (STATUS: closed).");
            else
               Print("❌ Close by plan failed: ", trade.ResultRetcode(), " / ", trade.ResultComment());
         }
      }
   }

   delete root;
}

//+------------------------------------------------------------------+
//| Optional: Calendar push (hourly)                                 |
//+------------------------------------------------------------------+
void SendCalendarUpdate()
{
   if(!SendCalendarHourly) return;

   if(g_lastCalendarFetch != 0 && (TimeCurrent() - g_lastCalendarFetch) < 3600)
      return;

   MqlCalendarValue values[];
   MqlCalendarEvent ev;

   datetime from = TimeCurrent();
   datetime to   = from + 7*24*60*60;

   if(!CalendarValueHistory(values, from, to))
      return;

   string json = "[";
   int count = 0;

   for(int i=0;i<ArraySize(values);i++)
   {
      if(!CalendarEventById(values[i].event_id, ev)) continue;
      if(ev.importance != CALENDAR_IMPORTANCE_HIGH) continue;

      if(count > 0) json += ",";
      json += "{\"Time\":\"" + TimeToString(values[i].time, TIME_DATE|TIME_MINUTES) + "\",";
      json += "\"Event\":\"" + ev.name + "\",";
      json += "\"Currency\":\"HIGH\"}";
      count++;
   }
   json += "]";

   if(HttpPostJson("calendar", json, 10000))
   {
      PrintFormat("✅ Calendar sent (%d high-impact events).", count);
      g_lastCalendarFetch = TimeCurrent();
   }
}

//+------------------------------------------------------------------+
//| Strategy: detect candidate on NEW M1 bar                         |
//+------------------------------------------------------------------+
bool UpdateM1Indicators()
{
   // CHANGED: removed ArraySetAsSeries calls here (now done once in OnInit)

   if(CopyBuffer(hMACD, 0, 0, 2, macdMain) < 2) return false;
   if(CopyBuffer(hMACD, 1, 0, 2, macdSignalArr) < 2) return false;

   if(CopyBuffer(hRSI, 0, 0, 2, rsiArr) < 2) return false;
   if(CopyBuffer(hMOM, 0, 0, 2, momArr) < 2) return false;

   // SAR: we copy from bar 1 only (last closed)
   if(CopyBuffer(hSAR, 0, 1, 1, sarArr) < 1) return false;

   if(CopyBuffer(hATR1, 0, 0, 2, atrArr) < 2) return false;

   return true;
}

bool SpreadOk()
{
   if(!UseSpreadFilter) return true;
   int spread = (int)SymbolInfoInteger(_Symbol, SYMBOL_SPREAD);
   return (spread <= MaxSpreadPoints);
}

void TrySendCandidateAndRefreshPlan(const string direction, const string reason)
{
   // candidate spam protection
   datetime now = TimeCurrent();
   if(g_lastCandidateSent != 0 && (now - g_lastCandidateSent) < CandidateCooldownSeconds)
      return;

   // key prevents duplicates within same bar/time
   datetime barTime = (datetime)iTime(_Symbol, PERIOD_M1, 1);
   string key = direction + "_" + IntegerToString((int)barTime);
   if(key == g_lastCandidateKey) return;

   // Filters on EA side (hard block)
   if(!TradingAllowedNow()) return;
   if(!SpreadOk()) return;
   if(IsHighImpactNewsSoon()) return;

   // Send candidate snapshot
   string payload = BuildCandidateJson(direction, reason);
   if(!HttpPostJson("candidate", payload, 10000))
      return;

   g_lastCandidateSent = now;
   g_lastCandidateKey  = key;

   PrintFormat("📨 Candidate sent: %s (%s)", direction, reason);

   // Pull updated plan immediately
   string plan = HttpGet("tradeplan", 5000);
   if(plan != "" && plan != g_lastPlanJson)
   {
      g_lastPlanJson = plan;
      g_lastPlanFetch = TimeCurrent();
      Print("🔄 Updated TradePlan received after candidate.");
      ProcessTradePlan(g_lastPlanJson);
   }
}

//+------------------------------------------------------------------+
//| Timer: poll tradeplan (for management)                           |
//+------------------------------------------------------------------+
//+------------------------------------------------------------------+
//| Timer: poll tradeplan (for management)                           |
//+------------------------------------------------------------------+
void OnTimer()
{
   SendCalendarUpdate();

   datetime now = TimeCurrent();

   // 1) SIKKERHEDS-CHECK: Hvis vi har en plan der siger 'active', 
   // men positionen er væk i MT5, så send feedback med det samme!
   if(g_lastPlanJson != "")
   {
      JSONParser parser;
      JSONValue *root = parser.Parse(g_lastPlanJson);
      if(root != NULL && root.IsObject())
      {
         JSONValue *setups = root.Get("setups");
         if(setups != NULL && setups.IsArray() && setups.ArraySize() > 0)
         {
            JSONValue *setup = setups.ArrayGet(0);
            string setupId="", status="";
            setup.GetString("id", setupId);
            setup.GetString("status", status);

            if(status == "active" && !SelectPositionByComment(setupId))
            {
               Print("🚨 Position for ", setupId, " er forsvundet. Sender 'closed' feedback.");
               SendTradeFeedback(setupId, "closed", SymbolInfoDouble(_Symbol, SYMBOL_BID));
               g_lastPlanJson = ""; // Nulstil lokalt så vi ikke spammer
            }
         }
         delete root;
      }
   }

   // 2) Poll tradeplan (Eksisterende logik)
   if(g_lastPlanPoll == 0 || (now - g_lastPlanPoll) >= RefreshSeconds)
   {
      g_lastPlanPoll = now;
      string plan = HttpGet("tradeplan", 5000);
      if(plan != "" && plan != g_lastPlanJson)
      {
         g_lastPlanJson = plan;
         g_lastPlanFetch = now;
         Print("🔄 Updated TradePlan received.");
      }
   }

   // 3) Push price (Eksisterende logik)
   if(SendPriceWhileInTrade && HasActiveTrade())
   {
      if(g_lastPricePush == 0 || (now - g_lastPricePush) >= PricePushSeconds)
      {
         g_lastPricePush = now;
         SendPriceUpdateToServer();
      }
   }
}

//+------------------------------------------------------------------+
//| Trade transaction: Denne SKAL være en top-level funktion         |
//+------------------------------------------------------------------+
void OnTradeTransaction(const MqlTradeTransaction& trans,
                        const MqlTradeRequest& request,
                        const MqlTradeResult& result)
{
   // Vi lytter kun på deals (faktiske handler)
   if(trans.type != TRADE_TRANSACTION_DEAL_ADD) return;

   // Vi tjekker om det er en "OUT" deal (altså en lukning)
   if(HistoryDealSelect(trans.deal))
   {
      long entry = HistoryDealGetInteger(trans.deal, DEAL_ENTRY);
      if(entry == DEAL_ENTRY_OUT || entry == DEAL_ENTRY_OUT_BY)
      {
         string setupId = HistoryDealGetString(trans.deal, DEAL_COMMENT);
         if(StringFind(setupId, "SETUP_") >= 0)
         {
            double closePrice = HistoryDealGetDouble(trans.deal, DEAL_PRICE);
            Print("🚨 Handel lukket bekræftet: ", setupId);
            SendTradeFeedback(setupId, "closed", closePrice);
         }
      }
   }
}


//+------------------------------------------------------------------+
//| Init / Deinit / Tick                                             |
//+------------------------------------------------------------------+
int OnInit()
{
   g_rootUrl = NormalizeRootUrl(ServerURL);

   trade.SetExpertMagicNumber(MagicNumber);
   trade.SetDeviationInPoints((ulong)Slippage);

   // Create indicator handles (M1)
   hMACD = iMACD(_Symbol, PERIOD_M1, MACDFast, MACDSlow, MACDSignal, PRICE_CLOSE);
   hRSI  = iRSI(_Symbol, PERIOD_M1, RSIPeriod, PRICE_CLOSE);
   hMOM  = iMomentum(_Symbol, PERIOD_M1, MomentumPeriod, PRICE_CLOSE);
   hSAR  = iSAR(_Symbol, PERIOD_M1, PSARStep, PSARMax);
   hATR1 = iATR(_Symbol, PERIOD_M1, ATRPeriod);

   if(hMACD==INVALID_HANDLE || hRSI==INVALID_HANDLE || hMOM==INVALID_HANDLE || hSAR==INVALID_HANDLE || hATR1==INVALID_HANDLE)
   {
      Print("❌ Failed to create M1 indicator handles.");
      return INIT_FAILED;
   }

   // Context TF1
   hEMA1_fast = iMA(_Symbol, ContextTF1, EMAFast, 0, MODE_EMA, PRICE_CLOSE);
   hEMA1_slow = iMA(_Symbol, ContextTF1, EMASlow, 0, MODE_EMA, PRICE_CLOSE);
   hRSI1      = iRSI(_Symbol, ContextTF1, RSIPeriod, PRICE_CLOSE);
   hATR1_ctx  = iATR(_Symbol, ContextTF1, ATRPeriod);

   // Context TF2
   hEMA2_fast = iMA(_Symbol, ContextTF2, EMAFast, 0, MODE_EMA, PRICE_CLOSE);
   hEMA2_slow = iMA(_Symbol, ContextTF2, EMASlow, 0, MODE_EMA, PRICE_CLOSE);
   hRSI2      = iRSI(_Symbol, ContextTF2, RSIPeriod, PRICE_CLOSE);
   hATR2_ctx  = iATR(_Symbol, ContextTF2, ATRPeriod);

   if(hEMA1_fast==INVALID_HANDLE || hEMA1_slow==INVALID_HANDLE || hRSI1==INVALID_HANDLE || hATR1_ctx==INVALID_HANDLE ||
      hEMA2_fast==INVALID_HANDLE || hEMA2_slow==INVALID_HANDLE || hRSI2==INVALID_HANDLE || hATR2_ctx==INVALID_HANDLE)
   {
      Print("❌ Failed to create context TF indicator handles.");
      return INIT_FAILED;
   }

   // CHANGED: allocate + set series on global buffers (fixes warnings 790-795)
   ArrayResize(macdMain, 2);
   ArrayResize(macdSignalArr, 2);
   ArrayResize(rsiArr, 2);
   ArrayResize(momArr, 2);
   ArrayResize(sarArr, 1);
   ArrayResize(atrArr, 2);

   ArraySetAsSeries(macdMain, true);
   ArraySetAsSeries(macdSignalArr, true);
   ArraySetAsSeries(rsiArr, true);
   ArraySetAsSeries(momArr, true);
   ArraySetAsSeries(sarArr, true);
   ArraySetAsSeries(atrArr, true);

   // Prime bar time
   g_lastBarTimeM1 = (datetime)iTime(_Symbol, PERIOD_M1, 0);

   //EventSetTimer(MathMax(5, RefreshSeconds)); // avoid 0/too low
   EventSetTimer(1);  // 1-sec heartbeat, we throttle actions ourselves
   g_lastPlanPoll  = 0;
   g_lastPricePush = 0;

   Print("✅ GPT_Gated_Trader started. RootURL=", g_rootUrl);

   // Optional: initial calendar push
   SendCalendarUpdate();

   return INIT_SUCCEEDED;
}

void OnDeinit(const int reason)
{
   EventKillTimer();

   // release handles
   if(hMACD!=INVALID_HANDLE) IndicatorRelease(hMACD);
   if(hRSI!=INVALID_HANDLE)  IndicatorRelease(hRSI);
   if(hMOM!=INVALID_HANDLE)  IndicatorRelease(hMOM);
   if(hSAR!=INVALID_HANDLE)  IndicatorRelease(hSAR);
   if(hATR1!=INVALID_HANDLE) IndicatorRelease(hATR1);

   if(hEMA1_fast!=INVALID_HANDLE) IndicatorRelease(hEMA1_fast);
   if(hEMA1_slow!=INVALID_HANDLE) IndicatorRelease(hEMA1_slow);
   if(hRSI1!=INVALID_HANDLE)      IndicatorRelease(hRSI1);
   if(hATR1_ctx!=INVALID_HANDLE)  IndicatorRelease(hATR1_ctx);

   if(hEMA2_fast!=INVALID_HANDLE) IndicatorRelease(hEMA2_fast);
   if(hEMA2_slow!=INVALID_HANDLE) IndicatorRelease(hEMA2_slow);
   if(hRSI2!=INVALID_HANDLE)      IndicatorRelease(hRSI2);
   if(hATR2_ctx!=INVALID_HANDLE)  IndicatorRelease(hATR2_ctx);
}

void OnTick()
{
   // 1) Always process the latest plan on tick (fast reaction)
   if(g_lastPlanJson != "")
      ProcessTradePlan(g_lastPlanJson);

   // 2) Only look for NEW M1 bar triggers when we have no active position for this EA
   if(HasActiveTrade())
      return;

   datetime bar0 = (datetime)iTime(_Symbol, PERIOD_M1, 0);
   if(bar0 == 0) return;

   if(bar0 == g_lastBarTimeM1)
      return; // not a new bar

   // new bar formed
   g_lastBarTimeM1 = bar0;

   // Update indicator buffers
   if(!UpdateM1Indicators())
      return;

   // M1 trigger evaluation on last closed bar (index 1)
   double rsiPrev = rsiArr[1];
   double momPrev = momArr[1];

   bool momBull = (momPrev > MomentumTrigger);
   bool momBear = (momPrev < MomentumTrigger);

   // MACD cross using [1] and [0] (previous close and current forming)
   // To be consistent with bar-close logic, we’ll use [1] vs [0] as in your EA.
   bool macdCrossUp   = (macdMain[1] < macdSignalArr[1] && macdMain[0] > macdSignalArr[0]);
   bool macdCrossDown = (macdMain[1] > macdSignalArr[1] && macdMain[0] < macdSignalArr[0]);

   double closePrev = iClose(_Symbol, PERIOD_M1, 1);
   double sarPrev   = sarArr[0];

   bool psarBull = (sarPrev < closePrev);
   bool psarBear = (sarPrev > closePrev);

   // Apply core filters before even sending
   if(!TradingAllowedNow()) return;
   if(!SpreadOk()) return;
   if(IsHighImpactNewsSoon()) return;

   // BUY candidate
   if((psarBull && macdCrossUp && rsiPrev > RsiTrigger) || (momBull && psarBull))
   {
      string reason = (psarBull && macdCrossUp && rsiPrev > RsiTrigger)
                      ? "M1 MACD cross UP + PSAR bull + RSI>trigger"
                      : "M1 Momentum bull + PSAR bull";

      TrySendCandidateAndRefreshPlan("BUY", reason);
      return;
   }

   // SELL candidate
   if((psarBear && macdCrossDown && rsiPrev < RsiTrigger) || (momBear && psarBear))
   {
      string reason = (psarBear && macdCrossDown && rsiPrev < RsiTrigger)
                      ? "M1 MACD cross DOWN + PSAR bear + RSI<trigger"
                      : "M1 Momentum bear + PSAR bear";

      TrySendCandidateAndRefreshPlan("SELL", reason);
      return;
   }
}
