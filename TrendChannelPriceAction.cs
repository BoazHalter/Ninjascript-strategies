#region Using declarations
using System;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.IO;
using System.Text;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
    public class TrendChannelPriceAction : Strategy
    {
        private const int  BaseQty                       = 3;     // Initial entry size per direction
        private const int  PartialQty                    = 2;     // Take 2 contracts off at profit target
        private const int  AddOnQty                      = 2;     // Re-add 2 contracts after partial fills
        private const int  BreakoutOffsetTicks           = 2;     // BO StopLimit offset beyond current 1m high/low
        private const int  FlatStraddleMaxBars           = 3;     // Cancel & re-submit initial flat straddle after 3 candles
        private const int  SarFlipQty                    = 6;     // Fixed SAR size when SyncSarToOpenQty = false
        private const bool SyncSarToOpenQty              = true;  // true = always flip to clean BaseQty (3)
        private const int  MaxPositionQty                = 6;     // Hard cap on open position size
        private const int  ProfitTargetTicks             = 21;    // +5.25 pts partial target (off new average entry)
        private const int  SarTrailTriggerTicks          = 25;    // Activate trailing SAR at +25 ticks (+6.25 pts)
        private const int  NearMissThresholdTicks        = 4;     // Flag near-miss if price comes within 4 ticks of partial PT
        private const int  MaxConsecutiveNoPartialLosses = 2;     // Pause flipping after 2 consecutive no-partial losing SAR flips
        private const int  FlipPauseBars                 = 3;     // Bars to stay flat during chop cooldown

        private Order straddleLongOrder      = null;
        private Order straddleShortOrder     = null;
        private Order activeTargetOrder      = null;
        private Order activePullbackOrder    = null;
        private Order activeBoOrder          = null;

        private bool   straddleSubmitted     = false;
        private bool   waitingForFlatCancel  = false;
        private int    flatStraddleBars      = 0;
        private bool   sarTrailActive        = false;
        private bool   longRetryUsed         = false;
        private bool   shortRetryUsed        = false;
        private bool   sarRetryUsed          = false;
        private bool   targetRetryUsed       = false;
        private double entryAvgPrice         = 0;

        // Chop cooldown & partial tracking
        private int  consecutiveNoPartialLosses = 0;
        private int  flipPauseRemainingBars     = 0;
        private bool currentTradeHitPartial     = false;
        private bool skipNextFlipAfterClose     = false;
        private bool oversizeTrimSent           = false;

        // Daily profit target tracking
        private DateTime currentTradingDate = DateTime.MinValue;
        private double   dailyRealizedUsd   = 0;
        private bool     dailyTargetHit     = false;
        private bool     dailyFlattenSent   = false;

        // Near-miss partial tracking
        private double minDistToTargetTicks = double.MaxValue;
        private int    nearMissCount        = 0;
        private bool   inNearMissZone       = false;

        // Telemetry
        private readonly object logLock = new object();
        private string csvFilePath = string.Empty;
        private int tradeCounter = 0;
        private DateTime tradeStartTime;
        private string tradeDirection = string.Empty;
        private double tradeRealizedPts = 0;
        private double openWeightedCost = 0;
        private int openTrackedQty = 0;
        private string lastExitOrderName = string.Empty;

        [NinjaScriptProperty]
        [Display(Name = "Enable CSV Logging", Order = 1, GroupName = "Settings")]
        public bool EnableCsvLogging { get; set; }

        [NinjaScriptProperty]
        [Range(0, 400)]
        [Display(Name = "Max Initial Stop Ticks (0 = Wick Only)", Order = 2, GroupName = "Settings")]
        public int MaxInitialStopTicks { get; set; }

        [NinjaScriptProperty]
        [Range(0, 100000)]
        [Display(Name = "Daily Profit Target USD (0 = Disabled)", Order = 3, GroupName = "Settings")]
        public double DailyProfitTargetUsd { get; set; }

        private string AcctTag
        {
            get { return Account != null ? Account.Name : "NoAcct"; }
        }

        private void Log(string msg)
        {
            DateTime ts = (State == State.Realtime && CurrentBars != null && CurrentBars.Length > 1 && CurrentBars[1] >= 0)
                ? Times[1][0]
                : DateTime.Now;

            Print(string.Format("[{0:HH:mm:ss.fff}] [{1}] {2}", ts, AcctTag, msg));
        }

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name                  = "TrendChannelPriceAction";
                Calculate             = Calculate.OnEachTick;
                IsUnmanaged           = true;
                BarsRequiredToTrade   = 2;
                RealtimeErrorHandling = RealtimeErrorHandling.IgnoreAllErrors;
                EnableCsvLogging      = true;
                MaxInitialStopTicks   = 0;
                DailyProfitTargetUsd  = 250;
            }
            else if (State == State.Configure)
            {
                AddDataSeries(BarsPeriodType.Second, 5);
            }
            else if (State == State.DataLoaded && EnableCsvLogging)
            {
                InitializeCsvLog();
            }
            else if (State == State.Realtime)
            {
                Log(string.Format("=== REALTIME READY — 1m+5s | Base={0} | FlatReset={1}b | RepeatPartial={2} @ +{3}t (Avg) | NearMiss<={4}t | MaxInitStop={5} | DailyPT={6} | FlipPause={7}L/{8}b | MaxPos={9} | Trail=+{10}t ===",
                    BaseQty, FlatStraddleMaxBars, PartialQty, ProfitTargetTicks, NearMissThresholdTicks,
                    MaxInitialStopTicks > 0 ? MaxInitialStopTicks + "t" : "WickOnly",
                    DailyProfitTargetUsd > 0 ? "$" + DailyProfitTargetUsd.ToString("F0") : "OFF",
                    MaxConsecutiveNoPartialLosses, FlipPauseBars, MaxPositionQty, SarTrailTriggerTicks));
            }
        }

        private int GetActualAbsPositionQty()
        {
            return Position != null && Position.MarketPosition != MarketPosition.Flat
                ? Math.Abs(Position.Quantity)
                : 0;
        }

        private int GetTargetSarQty(int absOpenQty)
        {
            return SyncSarToOpenQty ? absOpenQty + BaseQty : SarFlipQty;
        }

        private int GetTargetSarQty()
        {
            int actualQty = GetActualAbsPositionQty();
            return GetTargetSarQty(actualQty > 0 ? actualQty : Math.Abs(openTrackedQty));
        }

        private Order FindActiveOrderByName(string orderName)
        {
            if (Account == null) return null;
            foreach (Order o in Account.Orders)
            {
                if (o != null && o.Name == orderName && IsOrderActive(o))
                    return o;
            }
            return null;
        }

        private void CheckNewTradingDay(DateTime barTime)
        {
            if (currentTradingDate != barTime.Date)
            {
                currentTradingDate = barTime.Date;
                dailyRealizedUsd   = 0;
                dailyTargetHit     = false;
                dailyFlattenSent   = false;
                Log(string.Format("NEW TRADING DAY {0:yyyy-MM-dd} -> Daily PnL reset to $0.00", currentTradingDate));
            }
        }

        private void CheckDailyProfitTarget()
        {
            if (DailyProfitTargetUsd <= 0 || dailyTargetHit)
                return;

            double pointValue    = Instrument.MasterInstrument.PointValue;
            double openRealUsd   = tradeRealizedPts * pointValue;
            double unrealizedUsd = 0;

            if (openTrackedQty != 0 && entryAvgPrice > 0)
            {
                double currentPx = CurrentBars[1] >= 0 ? Closes[1][0] : Closes[0][0];
                double openPts   = openTrackedQty > 0
                    ? (currentPx - entryAvgPrice) * Math.Abs(openTrackedQty)
                    : (entryAvgPrice - currentPx) * Math.Abs(openTrackedQty);
                unrealizedUsd = openPts * pointValue;
            }

            double totalDailyUsd = dailyRealizedUsd + openRealUsd + unrealizedUsd;

            if (totalDailyUsd >= DailyProfitTargetUsd)
            {
                dailyTargetHit = true;
                Log(string.Format("DAILY PROFIT TARGET REACHED (Total=${0:F2} [Realized=${1:F2} + OpenReal=${2:F2} + Unreal=${3:F2}] >= ${4:F2}) -> Cancelling & flattening all positions",
                    totalDailyUsd, dailyRealizedUsd, openRealUsd, unrealizedUsd, DailyProfitTargetUsd));

                CancelAllStrategyOrders();

                int actualQty = GetActualAbsPositionQty();
                if (actualQty > 0 && !dailyFlattenSent)
                {
                    dailyFlattenSent = true;
                    OrderAction closeAction = Position.MarketPosition == MarketPosition.Long ? OrderAction.Sell : OrderAction.BuyToCover;
                    SubmitOrderUnmanaged(0, closeAction, OrderType.Market, actualQty, 0, 0, "", "DailyPT_Flatten");
                    Log(string.Format("FLATTENING OPEN POSITION -> {0} x{1} (Market)", closeAction, actualQty));
                }
            }
        }

        private void CancelAllStrategyOrders()
        {
            CancelAllWorkingByName("StraddleLong");
            CancelAllWorkingByName("StraddleShort");
            CancelAllWorkingByName("TargetLong");
            CancelAllWorkingByName("TargetShort");
            CancelAllWorkingByName("AddOnPB_Long");
            CancelAllWorkingByName("AddOnPB_Short");
            CancelAllWorkingByName("AddOnBO_Long");
            CancelAllWorkingByName("AddOnBO_Short");
        }

        protected override void OnBarUpdate()
        {
            if (State != State.Realtime || CurrentBars[0] < 2)
                return;

            if (BarsInProgress == 1)
            {
                CheckDailyProfitTarget();
                if (!dailyTargetHit)
                {
                    ManageTrailingSar();
                    TrackPartialNearMiss();
                }
                return;
            }

            if (BarsInProgress == 0)
            {
                CheckNewTradingDay(Times[0][0]);
                CheckDailyProfitTarget();

                if (dailyTargetHit)
                {
                    if (Position.MarketPosition == MarketPosition.Flat)
                        CancelAllStrategyOrders();
                    return;
                }

                if (Position.MarketPosition == MarketPosition.Flat)
                {
                    // Chop cooldown: stay flat for FlipPauseBars after consecutive no-partial losing flips
                    if (flipPauseRemainingBars > 0)
                    {
                        if (IsFirstTickOfBar)
                        {
                            flipPauseRemainingBars--;
                            Log(string.Format("FLIP PAUSE COOLDOWN -> {0} bar(s) remaining", flipPauseRemainingBars));
                        }
                        return;
                    }

                    if (waitingForFlatCancel)
                    {
                        if (!IsOrderActive(straddleLongOrder) && !IsOrderActive(straddleShortOrder))
                        {
                            waitingForFlatCancel = false;
                            straddleSubmitted    = false;
                            flatStraddleBars     = 0;
                        }
                        else
                        {
                            return;
                        }
                    }

                    if (straddleSubmitted && IsFirstTickOfBar)
                    {
                        flatStraddleBars++;
                        if (flatStraddleBars >= FlatStraddleMaxBars)
                        {
                            Log(string.Format("FLAT STRADDLE TIMEOUT ({0} bars) -> Cancelling & re-submitting fresh straddle", flatStraddleBars));
                            CancelAllWorkingByName("StraddleLong");
                            CancelAllWorkingByName("StraddleShort");
                            waitingForFlatCancel = true;
                            return;
                        }
                    }

                    if (!straddleSubmitted)
                    {
                        longRetryUsed    = false;
                        shortRetryUsed   = false;
                        flatStraddleBars = 0;

                        double currentPx = CurrentBars[1] >= 0 ? Closes[1][0] : Closes[0][0];
                        double longPx    = Instrument.MasterInstrument.RoundToTickSize(Highs[0][1] + TickSize);
                        double shortPx   = Instrument.MasterInstrument.RoundToTickSize(Lows[0][1] - TickSize);

                        CancelAllWorkingByName("StraddleLong");
                        CancelAllWorkingByName("StraddleShort");

                        SubmitStraddleLeg(true,  BaseQty, longPx,  currentPx, false);
                        SubmitStraddleLeg(false, BaseQty, shortPx, currentPx, false);

                        straddleSubmitted = true;
                    }
                }
            }
        }

        private void TrackPartialNearMiss()
        {
            if (Position.MarketPosition == MarketPosition.Flat || !IsOrderActive(activeTargetOrder))
                return;

            double targetPx  = activeTargetOrder.LimitPrice;
            double currentPx = Closes[1][0];
            bool   isLong    = Position.MarketPosition == MarketPosition.Long;

            double distTicks = isLong
                ? (targetPx - currentPx) / TickSize
                : (currentPx - targetPx) / TickSize;

            if (distTicks < minDistToTargetTicks && distTicks > 0)
                minDistToTargetTicks = distTicks;

            if (distTicks > 0 && distTicks <= NearMissThresholdTicks)
            {
                if (!inNearMissZone)
                {
                    inNearMissZone = true;
                    nearMissCount++;
                    Log(string.Format("NEAR-MISS PARTIAL #{0} | Trade #{1} {2} | Mkt={3:F2} vs PT={4:F2} ({5:F1} ticks away)",
                        nearMissCount, tradeCounter, tradeDirection, currentPx, targetPx, distTicks));
                }
            }
            else if (distTicks > NearMissThresholdTicks + 2)
            {
                inNearMissZone = false;
            }
        }

        private void ResetNearMissTracking()
        {
            minDistToTargetTicks = double.MaxValue;
            nearMissCount        = 0;
            inNearMissZone       = false;
        }

        private void SubmitStraddleLeg(bool isLong, int qty, double targetPx, double currentPx, bool forceLimit)
        {
            if (isLong)
            {
                if (!forceLimit && targetPx > currentPx + TickSize)
                {
                    double limitPx = Instrument.MasterInstrument.RoundToTickSize(targetPx + TickSize);
                    straddleLongOrder = SubmitOrderUnmanaged(0, OrderAction.Buy, OrderType.StopLimit, qty, limitPx, targetPx, "", "StraddleLong");
                    Log(string.Format("SUBMITTING LONG (StopLimit) | x{0} {1:F2}/{2:F2} (Mkt={3:F2})",
                        qty, targetPx, limitPx, currentPx));
                }
                else
                {
                    double limitPx = targetPx < currentPx ? targetPx : Instrument.MasterInstrument.RoundToTickSize(currentPx - TickSize);
                    straddleLongOrder = SubmitOrderUnmanaged(0, OrderAction.Buy, OrderType.Limit, qty, limitPx, 0, "", "StraddleLong");
                    Log(string.Format("SUBMITTING LONG (Limit) | x{0} {1:F2} (Mkt={2:F2})",
                        qty, limitPx, currentPx));
                }
            }
            else
            {
                if (!forceLimit && targetPx < currentPx - TickSize)
                {
                    double limitPx = Instrument.MasterInstrument.RoundToTickSize(targetPx - TickSize);
                    straddleShortOrder = SubmitOrderUnmanaged(0, OrderAction.SellShort, OrderType.StopLimit, qty, limitPx, targetPx, "", "StraddleShort");
                    Log(string.Format("SUBMITTING SHORT (StopLimit) | x{0} {1:F2}/{2:F2} (Mkt={3:F2})",
                        qty, targetPx, limitPx, currentPx));
                }
                else
                {
                    double limitPx = targetPx > currentPx ? targetPx : Instrument.MasterInstrument.RoundToTickSize(currentPx + TickSize);
                    straddleShortOrder = SubmitOrderUnmanaged(0, OrderAction.SellShort, OrderType.Limit, qty, limitPx, 0, "", "StraddleShort");
                    Log(string.Format("SUBMITTING SHORT (Limit) | x{0} {1:F2} (Mkt={2:F2})",
                        qty, limitPx, currentPx));
                }
            }
        }

        private void ManageTrailingSar()
        {
            if (Position.MarketPosition == MarketPosition.Flat || entryAvgPrice <= 0)
                return;

            bool isLong = Position.MarketPosition == MarketPosition.Long;

            if (SyncSarToOpenQty && !dailyTargetHit)
                EnsureOppositeOrderIsSarFlip(isLong);

            double currentPx = Closes[1][0];
            double openTicks = isLong
                ? (currentPx - entryAvgPrice) / TickSize
                : (entryAvgPrice - currentPx) / TickSize;

            if (!sarTrailActive && openTicks >= SarTrailTriggerTicks)
            {
                sarTrailActive = true;
                Log(string.Format("TRAILING SAR ACTIVATED (5s) | Trade #{0} {1} | Open={2:F0} ticks",
                    tradeCounter, tradeDirection, openTicks));
            }

            if (!sarTrailActive)
                return;

            int sarQty = GetTargetSarQty();

            if (isLong)
            {
                Order shortOrd = FindActiveOrderByName("StraddleShort");
                if (shortOrd != null)
                {
                    double candidateStop  = Instrument.MasterInstrument.RoundToTickSize(Lows[0][1] - TickSize);
                    double candidateLimit = Instrument.MasterInstrument.RoundToTickSize(candidateStop - TickSize);

                    if (candidateStop > shortOrd.StopPrice + (TickSize * 0.5) && candidateStop < currentPx - TickSize)
                    {
                        ChangeOrder(shortOrd, sarQty, candidateLimit, candidateStop);
                        straddleShortOrder = shortOrd;
                        Log(string.Format("SAR TRAIL UP (5s) -> StraddleShort x{0} @ {1:F2}/{2:F2} (1m Low[1]={3:F2})",
                            sarQty, candidateStop, candidateLimit, Lows[0][1]));
                    }
                }
            }
            else
            {
                Order longOrd = FindActiveOrderByName("StraddleLong");
                if (longOrd != null)
                {
                    double candidateStop  = Instrument.MasterInstrument.RoundToTickSize(Highs[0][1] + TickSize);
                    double candidateLimit = Instrument.MasterInstrument.RoundToTickSize(candidateStop + TickSize);

                    if (candidateStop < longOrd.StopPrice - (TickSize * 0.5) && candidateStop > currentPx + TickSize)
                    {
                        ChangeOrder(longOrd, sarQty, candidateLimit, candidateStop);
                        straddleLongOrder = longOrd;
                        Log(string.Format("SAR TRAIL DOWN (5s) -> StraddleLong x{0} @ {1:F2}/{2:F2} (1m High[1]={3:F2})",
                            sarQty, candidateStop, candidateLimit, Highs[0][1]));
                    }
                }
            }
        }

        private double ApplyMaxInitialStop(bool currentlyLong, double rawStop)
        {
            if (MaxInitialStopTicks <= 0 || entryAvgPrice <= 0)
                return rawStop;

            if (currentlyLong)
            {
                double maxStop = Instrument.MasterInstrument.RoundToTickSize(entryAvgPrice - (MaxInitialStopTicks * TickSize));
                return Math.Max(rawStop, maxStop);
            }
            else
            {
                double maxStop = Instrument.MasterInstrument.RoundToTickSize(entryAvgPrice + (MaxInitialStopTicks * TickSize));
                return Math.Min(rawStop, maxStop);
            }
        }

        protected override void OnOrderUpdate(Order order, double limitPrice, double stopPrice,
            int quantity, int filled, double averageFillPrice, OrderState orderState,
            DateTime time, ErrorCode error, string nativeError)
        {
            if (orderState == OrderState.Rejected || orderState == OrderState.Cancelled)
                Log(string.Format("ORDER UPDATE | {0} | State={1} | Qty={2} | Stop={3:F2} Lim={4:F2} | Err={5} | {6}",
                    order.Name, orderState, quantity, stopPrice, limitPrice, error, nativeError));

            if (dailyTargetHit || orderState != OrderState.Rejected)
                return;

            double currentPx = CurrentBars[1] >= 0 ? Closes[1][0] : Closes[0][0];

            // 1. Flat initial straddle rejections -> retry once as Limit
            if (Position.MarketPosition == MarketPosition.Flat)
            {
                if (order.Name == "StraddleLong" && !longRetryUsed)
                {
                    longRetryUsed = true;
                    double retryPx = Instrument.MasterInstrument.RoundToTickSize(Highs[0][1] + TickSize);
                    Log("RETRYING StraddleLong as Limit after rejection...");
                    CancelAllWorkingByName("StraddleLong");
                    SubmitStraddleLeg(true, BaseQty, retryPx, currentPx, true);
                }
                else if (order.Name == "StraddleShort" && !shortRetryUsed)
                {
                    shortRetryUsed = true;
                    double retryPx = Instrument.MasterInstrument.RoundToTickSize(Lows[0][1] - TickSize);
                    Log("RETRYING StraddleShort as Limit after rejection...");
                    CancelAllWorkingByName("StraddleShort");
                    SubmitStraddleLeg(false, BaseQty, retryPx, currentPx, true);
                }
                return;
            }

            // 2. In-position SAR flip rejections -> retry once at a valid StopLimit or Market fallback
            bool isLong = Position.MarketPosition == MarketPosition.Long;
            int actualQty = GetActualAbsPositionQty();
            int sarQty = GetTargetSarQty(actualQty > 0 ? actualQty : Math.Abs(openTrackedQty));

            if ((order.Name == "StraddleShort" && isLong) || (order.Name == "StraddleLong" && !isLong))
            {
                if (!sarRetryUsed && actualQty > 0)
                {
                    sarRetryUsed = true;
                    CancelAllWorkingByName(order.Name);

                    bool pastStop = isLong ? currentPx <= stopPrice : currentPx >= stopPrice;
                    if (pastStop)
                    {
                        OrderAction flipAction = isLong ? OrderAction.SellShort : OrderAction.Buy;
                        Order retryOrd = SubmitOrderUnmanaged(0, flipAction, OrderType.Market, sarQty, 0, 0, "", order.Name);
                        if (isLong) straddleShortOrder = retryOrd;
                        else        straddleLongOrder  = retryOrd;
                        Log(string.Format("SAR REJECTED (past stop) -> Retrying {0} x{1} as MARKET (Mkt={2:F2}, RejStop={3:F2})",
                            order.Name, sarQty, currentPx, stopPrice));
                    }
                    else
                    {
                        double safeStop = isLong
                            ? Instrument.MasterInstrument.RoundToTickSize(Math.Min(stopPrice, currentPx - TickSize))
                            : Instrument.MasterInstrument.RoundToTickSize(Math.Max(stopPrice, currentPx + TickSize));
                        double safeLim = Instrument.MasterInstrument.RoundToTickSize(
                            isLong ? safeStop - TickSize : safeStop + TickSize);
                        OrderAction flipAction = isLong ? OrderAction.SellShort : OrderAction.Buy;
                        Order retryOrd = SubmitOrderUnmanaged(0, flipAction, OrderType.StopLimit, sarQty, safeLim, safeStop, "", order.Name);
                        if (isLong) straddleShortOrder = retryOrd;
                        else        straddleLongOrder  = retryOrd;
                        Log(string.Format("SAR REJECTED -> Retrying {0} x{1} as StopLimit @ {2:F2}/{3:F2} (Mkt={4:F2})",
                            order.Name, sarQty, safeStop, safeLim, currentPx));
                    }
                }
                return;
            }

            // 3. Partial Target rejections -> retry once at current market +/- 1 tick
            if ((order.Name == "TargetLong" && isLong) || (order.Name == "TargetShort" && !isLong))
            {
                if (!targetRetryUsed && actualQty > 0)
                {
                    targetRetryUsed = true;
                    int targetQty = Math.Min(PartialQty, actualQty);
                    OrderAction exitAction = isLong ? OrderAction.Sell : OrderAction.BuyToCover;
                    double retryLim = Instrument.MasterInstrument.RoundToTickSize(
                        isLong ? currentPx + TickSize : currentPx - TickSize);

                    CancelAllWorkingByName(order.Name);
                    activeTargetOrder = SubmitOrderUnmanaged(0, exitAction, OrderType.Limit, targetQty, retryLim, 0, "", order.Name);
                    Log(string.Format("TARGET REJECTED -> Retrying {0} x{1} as Limit @ {2:F2} (Mkt={3:F2})",
                        order.Name, targetQty, retryLim, currentPx));
                }
            }
        }

        protected override void OnExecutionUpdate(Execution execution, string executionId,
            double price, int quantity, MarketPosition marketPosition, string orderId, DateTime time)
        {
            if (execution.Order == null ||
                (execution.Order.OrderState != OrderState.Filled &&
                 execution.Order.OrderState != OrderState.PartFilled))
                return;

            string ordName = execution.Order.Name;
            bool isBuyFill = (execution.Order.OrderAction == OrderAction.Buy || execution.Order.OrderAction == OrderAction.BuyToCover);
            int signedFill = isBuyFill ? quantity : -quantity;

            if (openTrackedQty == 0)
            {
                if (dailyTargetHit)
                    return;

                waitingForFlatCancel = false;
                flatStraddleBars     = 0;
                OpenNewTrade(time, isBuyFill, price, quantity);
                EnsureOppositeOrderIsSarFlip(isBuyFill);
            }
            else if (Math.Sign(signedFill) == Math.Sign(openTrackedQty))
            {
                openWeightedCost += price * quantity;
                openTrackedQty   += signedFill;
                entryAvgPrice     = openWeightedCost / Math.Abs(openTrackedQty);
                Log(string.Format("ADD-ON FILLED ({0} x{1}) @ {2:F2} | OpenQty={3} | NewAvg={4:F2}",
                    ordName, quantity, price, Math.Abs(openTrackedQty), entryAvgPrice));

                if (Math.Abs(openTrackedQty) > MaxPositionQty && !oversizeTrimSent)
                {
                    int excessQty = Math.Abs(openTrackedQty) - BaseQty;
                    if (excessQty > 0)
                    {
                        oversizeTrimSent = true;
                        OrderAction trimAction = openTrackedQty > 0 ? OrderAction.Sell : OrderAction.BuyToCover;
                        SubmitOrderUnmanaged(0, trimAction, OrderType.Market, excessQty, 0, 0, "", "OversizeTrim");
                        Log(string.Format("OVERSIZE GUARD TRIGGERED -> OpenQty={0} > Max={1} | Submitting Market trim x{2} back to Base={3}",
                            Math.Abs(openTrackedQty), MaxPositionQty, excessQty, BaseQty));
                    }
                }

                if (ordName.Contains("AddOnPB"))
                    CancelIfWorking(activeBoOrder);
                else if (ordName.Contains("AddOnBO"))
                    CancelIfWorking(activePullbackOrder);

                if (IsOrderActive(activeTargetOrder) && activeTargetOrder.Quantity < PartialQty && Math.Abs(openTrackedQty) >= PartialQty)
                {
                    ChangeOrder(activeTargetOrder, PartialQty, activeTargetOrder.LimitPrice, 0);
                    Log(string.Format("TARGET RESIZED -> {0} x{1} @ {2:F2}",
                        activeTargetOrder.Name, PartialQty, activeTargetOrder.LimitPrice));
                }

                if (!dailyTargetHit && ordName.Contains("AddOn") && ProfitTargetTicks > 0 && PartialQty > 0
                    && !IsOrderActive(activeTargetOrder) && Math.Abs(openTrackedQty) >= PartialQty)
                {
                    bool isLong = openTrackedQty > 0;
                    OrderAction exitAction = isLong ? OrderAction.Sell : OrderAction.BuyToCover;
                    double targetPx = Instrument.MasterInstrument.RoundToTickSize(
                        isLong ? entryAvgPrice + (ProfitTargetTicks * TickSize) : entryAvgPrice - (ProfitTargetTicks * TickSize));

                    ResetNearMissTracking();
                    activeTargetOrder = SubmitOrderUnmanaged(0, exitAction, OrderType.Limit, PartialQty, targetPx, 0, "",
                        isLong ? "TargetLong" : "TargetShort");

                    Log(string.Format("REPEAT PARTIAL ARMED -> {0} x{1} @ {2:F2} (+{3}t off NewAvg {4:F2})",
                        activeTargetOrder.Name, PartialQty, targetPx, ProfitTargetTicks, entryAvgPrice));
                }

                if (SyncSarToOpenQty && !dailyTargetHit && execution.Order.OrderState == OrderState.Filled)
                    EnsureOppositeOrderIsSarFlip(openTrackedQty > 0);
            }
            else
            {
                int absOpen = Math.Abs(openTrackedQty);
                int closedQty = Math.Min(absOpen, quantity);
                double avgEntry = openWeightedCost / absOpen;
                double closedPts = openTrackedQty > 0 ? (price - avgEntry) * closedQty : (avgEntry - price) * closedQty;
                tradeRealizedPts += closedPts;
                lastExitOrderName = ordName;

                if (ordName.Contains("Target"))
                    currentTradeHitPartial = true;

                int remainingFlipQty = quantity - closedQty;
                openTrackedQty = (openTrackedQty > 0 ? openTrackedQty - closedQty : openTrackedQty + closedQty);
                openWeightedCost = avgEntry * Math.Abs(openTrackedQty);

                if (openTrackedQty != 0)
                {
                    bool currentlyLong = openTrackedQty > 0;
                    int absRemaining = Math.Abs(openTrackedQty);
                    int sarQty = GetTargetSarQty(absRemaining);

                    if (absRemaining <= MaxPositionQty)
                        oversizeTrimSent = false;

                    if (SyncSarToOpenQty && !dailyTargetHit &&
                        !ordName.Contains("Straddle") &&
                        !ordName.Contains("OversizeTrim") &&
                        !ordName.Contains("DailyPT_Flatten") &&
                        !ordName.Contains("Cooldown_Flatten"))
                    {
                        EnsureOppositeOrderIsSarFlip(currentlyLong);
                    }

                    Log(string.Format("PARTIAL FILLED ({0} x{1}) @ {2:F2} | {3} left open | SAR=x{4}",
                        ordName, quantity, price, absRemaining, sarQty));

                    if (!dailyTargetHit && ordName.Contains("Target") && absRemaining + AddOnQty <= MaxPositionQty)
                    {
                        double currentPx = price;

                        if (currentlyLong)
                        {
                            double pbPrice = Instrument.MasterInstrument.RoundToTickSize(Highs[0][1] + TickSize);
                            if (!IsOrderActive(activePullbackOrder) && pbPrice < currentPx - TickSize)
                            {
                                activePullbackOrder = SubmitOrderUnmanaged(0, OrderAction.Buy, OrderType.Limit, AddOnQty, pbPrice, 0, "", "AddOnPB_Long");
                                Log(string.Format("ADD-ON PB ARMED (Limit) -> AddOnPB_Long x{0} @ {1:F2} (Fill={2:F2})", AddOnQty, pbPrice, currentPx));
                            }

                            double boStop  = Instrument.MasterInstrument.RoundToTickSize(Highs[0][0] + (BreakoutOffsetTicks * TickSize));
                            double boLimit = Instrument.MasterInstrument.RoundToTickSize(boStop + TickSize);
                            if (!IsOrderActive(activeBoOrder) && boStop > currentPx + TickSize)
                            {
                                activeBoOrder = SubmitOrderUnmanaged(0, OrderAction.Buy, OrderType.StopLimit, AddOnQty, boLimit, boStop, "", "AddOnBO_Long");
                                Log(string.Format("ADD-ON BO ARMED (StopLimit) -> AddOnBO_Long x{0} @ {1:F2}/{2:F2} (CurHigh={3:F2})", AddOnQty, boStop, boLimit, Highs[0][0]));
                            }
                        }
                        else
                        {
                            double pbPrice = Instrument.MasterInstrument.RoundToTickSize(Lows[0][1] - TickSize);
                            if (!IsOrderActive(activePullbackOrder) && pbPrice > currentPx + TickSize)
                            {
                                activePullbackOrder = SubmitOrderUnmanaged(0, OrderAction.SellShort, OrderType.Limit, AddOnQty, pbPrice, 0, "", "AddOnPB_Short");
                                Log(string.Format("ADD-ON PB ARMED (Limit) -> AddOnPB_Short x{0} @ {1:F2} (Fill={2:F2})", AddOnQty, pbPrice, currentPx));
                            }

                            double boStop  = Instrument.MasterInstrument.RoundToTickSize(Lows[0][0] - (BreakoutOffsetTicks * TickSize));
                            double boLimit = Instrument.MasterInstrument.RoundToTickSize(boStop - TickSize);
                            if (!IsOrderActive(activeBoOrder) && boStop < currentPx - TickSize)
                            {
                                activeBoOrder = SubmitOrderUnmanaged(0, OrderAction.SellShort, OrderType.StopLimit, AddOnQty, boLimit, boStop, "", "AddOnBO_Short");
                                Log(string.Format("ADD-ON BO ARMED (StopLimit) -> AddOnBO_Short x{0} @ {1:F2}/{2:F2} (CurLow={3:F2})", AddOnQty, boStop, boLimit, Lows[0][0]));
                            }
                        }
                    }
                }
                else
                {
                    CloseCurrentTrade(time, price);

                    if (dailyTargetHit || skipNextFlipAfterClose)
                    {
                        skipNextFlipAfterClose = false;
                        CancelAllStrategyOrders();

                        if (remainingFlipQty > 0)
                        {
                            OrderAction flattenAction = isBuyFill ? OrderAction.Sell : OrderAction.BuyToCover;
                            SubmitOrderUnmanaged(0, flattenAction, OrderType.Market, remainingFlipQty, 0, 0, "", "Cooldown_Flatten");
                            Log(string.Format("COOLDOWN/DAILY-PT FLATTEN -> Closing {0} remaining flip contracts via {1} Market",
                                remainingFlipQty, flattenAction));
                        }

                        straddleSubmitted    = false;
                        waitingForFlatCancel = false;
                        flatStraddleBars     = 0;
                    }
                    else if (remainingFlipQty > 0)
                    {
                        OpenNewTrade(time, isBuyFill, price, remainingFlipQty);
                        EnsureOppositeOrderIsSarFlip(isBuyFill);
                    }
                    else if (!ordName.Contains("Straddle"))
                    {
                        CancelAllWorkingByName("StraddleLong");
                        CancelAllWorkingByName("StraddleShort");
                        straddleSubmitted    = false;
                        waitingForFlatCancel = false;
                        flatStraddleBars     = 0;
                    }
                }
            }
        }

        private void OpenNewTrade(DateTime time, bool isLong, double price, int qty)
        {
            tradeCounter++;
            tradeStartTime         = time;
            tradeDirection         = isLong ? "Long" : "Short";
            tradeRealizedPts       = 0;
            openWeightedCost       = price * qty;
            openTrackedQty         = isLong ? qty : -qty;
            entryAvgPrice          = price;
            sarTrailActive         = false;
            sarRetryUsed           = false;
            targetRetryUsed        = false;
            currentTradeHitPartial = false;
            oversizeTrimSent       = false;
            ResetNearMissTracking();

            CancelAllWorkingByName("TargetLong");
            CancelAllWorkingByName("TargetShort");
            CancelAllWorkingByName("AddOnPB_Long");
            CancelAllWorkingByName("AddOnPB_Short");
            CancelAllWorkingByName("AddOnBO_Long");
            CancelAllWorkingByName("AddOnBO_Short");

            if (ProfitTargetTicks > 0 && PartialQty > 0)
            {
                int targetQty = Math.Min(PartialQty, qty);
                OrderAction exitAction = isLong ? OrderAction.Sell : OrderAction.BuyToCover;
                double targetPx = Instrument.MasterInstrument.RoundToTickSize(
                    isLong ? price + (ProfitTargetTicks * TickSize) : price - (ProfitTargetTicks * TickSize));

                activeTargetOrder = SubmitOrderUnmanaged(0, exitAction, OrderType.Limit, targetQty, targetPx, 0, "",
                    isLong ? "TargetLong" : "TargetShort");

                Log(string.Format("TRADE #{0} {1} x{2} OPEN @ {3:F2} | Partial PT={4:F2} (x{5}, +{6}t) | SAR=x{7}",
                    tradeCounter, tradeDirection, qty, price, targetPx, targetQty, ProfitTargetTicks, GetTargetSarQty(qty)));
            }
        }

        private void EnsureOppositeOrderIsSarFlip(bool currentlyLong)
        {
            int actualQty = GetActualAbsPositionQty();
            int refQty = actualQty > 0 ? actualQty : Math.Abs(openTrackedQty);
            if (refQty == 0) return;

            int sarQty = GetTargetSarQty(refQty);
            string targetName = currentlyLong ? "StraddleShort" : "StraddleLong";
            Order existing = FindActiveOrderByName(targetName);

            if (existing != null)
            {
                if (existing.Quantity != sarQty)
                {
                    ChangeOrder(existing, sarQty, existing.LimitPrice, existing.StopPrice);
                    Log(string.Format("SAR SYNCED -> {0} x{1} (ActualPos={2}) @ {3:F2}/{4:F2}",
                        targetName, sarQty, refQty, existing.StopPrice, existing.LimitPrice));
                }

                if (currentlyLong) straddleShortOrder = existing;
                else               straddleLongOrder  = existing;
            }
            else
            {
                double rawStop = currentlyLong
                    ? Instrument.MasterInstrument.RoundToTickSize(Lows[0][1] - TickSize)
                    : Instrument.MasterInstrument.RoundToTickSize(Highs[0][1] + TickSize);
                double stopPx  = ApplyMaxInitialStop(currentlyLong, rawStop);
                double limitPx = Instrument.MasterInstrument.RoundToTickSize(
                    currentlyLong ? stopPx - TickSize : stopPx + TickSize);

                OrderAction action = currentlyLong ? OrderAction.SellShort : OrderAction.Buy;
                Order newOrder = SubmitOrderUnmanaged(0, action, OrderType.StopLimit, sarQty, limitPx, stopPx, "", targetName);

                if (currentlyLong) straddleShortOrder = newOrder;
                else               straddleLongOrder  = newOrder;

                Log(string.Format("SAR RE-SUBMITTED -> {0} x{1} (ActualPos={2}) @ {3:F2}/{4:F2}",
                    targetName, sarQty, refQty, stopPx, limitPx));
            }
        }

        private void CloseCurrentTrade(DateTime time, double price)
        {
            double grossUsd = tradeRealizedPts * Instrument.MasterInstrument.PointValue;
            dailyRealizedUsd += grossUsd;

            string missInfo = nearMissCount > 0
                ? string.Format(" | NearMisses={0} (Closest={1:F1}t)", nearMissCount, minDistToTargetTicks)
                : "";
            Log(string.Format("TRADE #{0} {1} CLOSED ({2}) | PnL={3:F2} pts (${4:F2}) | DailyPnL=${5:F2}{6}",
                tradeCounter, tradeDirection, lastExitOrderName, tradeRealizedPts, grossUsd, dailyRealizedUsd, missInfo));

            if (DailyProfitTargetUsd > 0 && dailyRealizedUsd >= DailyProfitTargetUsd && !dailyTargetHit)
            {
                dailyTargetHit = true;
                Log(string.Format("DAILY PROFIT TARGET REACHED (${0:F2} >= ${1:F2}) -> Stopping new entries for the day",
                    dailyRealizedUsd, DailyProfitTargetUsd));
                CancelAllStrategyOrders();
            }

            if (!currentTradeHitPartial && tradeRealizedPts < 0 && lastExitOrderName.Contains("Straddle"))
            {
                consecutiveNoPartialLosses++;
                Log(string.Format("NO-PARTIAL LOSS STREAK: {0}/{1}", consecutiveNoPartialLosses, MaxConsecutiveNoPartialLosses));

                if (consecutiveNoPartialLosses >= MaxConsecutiveNoPartialLosses)
                {
                    flipPauseRemainingBars     = FlipPauseBars;
                    skipNextFlipAfterClose     = true;
                    consecutiveNoPartialLosses = 0;
                    Log(string.Format("CHOP COOLDOWN ACTIVATED -> Pausing flips for {0} bars", FlipPauseBars));
                }
            }
            else if (currentTradeHitPartial || tradeRealizedPts > 0)
            {
                consecutiveNoPartialLosses = 0;
            }

            WriteCsvRow(time, tradeCounter, tradeDirection, lastExitOrderName, price, tradeRealizedPts, grossUsd);
            CancelAllWorkingByName("TargetLong");
            CancelAllWorkingByName("TargetShort");
            CancelAllWorkingByName("AddOnPB_Long");
            CancelAllWorkingByName("AddOnPB_Short");
            CancelAllWorkingByName("AddOnBO_Long");
            CancelAllWorkingByName("AddOnBO_Short");
            entryAvgPrice    = 0;
            sarTrailActive   = false;
            oversizeTrimSent = false;
            ResetNearMissTracking();
        }

        private void CancelAllWorkingByName(string orderName)
        {
            if (Account == null) return;
            foreach (Order o in Account.Orders)
            {
                if (o != null && o.Name == orderName && IsOrderActive(o))
                    CancelOrder(o);
            }
        }

        private bool IsOrderActive(Order o)
        {
            return o != null && (
                o.OrderState == OrderState.Working ||
                o.OrderState == OrderState.Accepted ||
                o.OrderState == OrderState.Submitted ||
                o.OrderState == OrderState.PartFilled ||
                o.OrderState == OrderState.ChangePending ||
                o.OrderState == OrderState.TriggerPending);
        }

        private void CancelIfWorking(Order o)
        {
            if (IsOrderActive(o))
                CancelOrder(o);
        }

        private void InitializeCsvLog()
        {
            try
            {
                string traceDir = Path.Combine(NinjaTrader.Core.Globals.UserDataDir, "trace");
                if (!Directory.Exists(traceDir))
                    Directory.CreateDirectory(traceDir);
                string fileName = string.Format("TrendChannel_{0}_{1}_{2:yyyy-MM-dd_HHmmss}.csv",
                    Instrument.MasterInstrument.Name.Replace(" ", "_"),
                    AcctTag.Replace(" ", "_"),
                    DateTime.Now);
                csvFilePath = Path.Combine(traceDir, fileName);
                lock (logLock)
                {
                    File.WriteAllText(csvFilePath, "Timestamp,Account,TradeNum,Direction,ExitReason,ExitPrice,GrossPnL_Pts,GrossPnL_USD" + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch (Exception ex) { Log("CSV init error: " + ex.Message); }
        }

        private void WriteCsvRow(DateTime ts, int tradeNum, string dir, string exitReason, double price, double pnlPts, double pnlUsd)
        {
            if (!EnableCsvLogging || string.IsNullOrEmpty(csvFilePath)) return;
            try
            {
                string row = string.Format(CultureInfo.InvariantCulture,
                    "{0:yyyy-MM-dd HH:mm:ss},{1},{2},{3},{4},{5:F2},{6:F2},{7:F2}",
                    ts, AcctTag, tradeNum, dir, exitReason, price, pnlPts, pnlUsd);
                lock (logLock) { File.AppendAllText(csvFilePath, row + Environment.NewLine, Encoding.UTF8); }
            }
            catch (Exception ex) { Log("CSV write error: " + ex.Message); }
        }
    }
}
