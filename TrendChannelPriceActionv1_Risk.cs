#region Using declarations
using System;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class TrendChannelPriceActionv1 : Strategy
    {
        private const int DailyPtLimitOffsetTicks = 3; // Place DailyPT_Flatten Limit 3 ticks favorable
        private const int NearMissStopOffsetTicks = 0; // 0 = exact breakeven, -4 = 4t risk buffer, +2 = lock +2t profit
        private DateTime lastBracketRepairTime = DateTime.MinValue;
        private bool nearMissTightenApplied = false;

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
            double openRealUsd   = 0;
            double unrealizedUsd = 0;
            double currentPx     = CurrentBars[1] >= 0 ? Closes[1][0] : Closes[0][0];

            // Only include open-trade realized/unrealized PnL while a trade is actually open
            if (openTrackedQty != 0)
            {
                openRealUsd = tradeRealizedPts * pointValue;

                if (entryAvgPrice > 0)
                {
                    double openPts = openTrackedQty > 0
                        ? (currentPx - entryAvgPrice) * Math.Abs(openTrackedQty)
                        : (entryAvgPrice - currentPx) * Math.Abs(openTrackedQty);
                    unrealizedUsd = openPts * pointValue;
                }
            }

            double totalDailyUsd = dailyRealizedUsd + openRealUsd + unrealizedUsd;

            if (totalDailyUsd >= DailyProfitTargetUsd)
            {
                dailyTargetHit = true;
                Log(string.Format("DAILY PROFIT TARGET REACHED (Total=${0:F2} [Realized=${1:F2} + OpenReal=${2:F2} + Unreal=${3:F2}] >= ${4:F2}) -> Cancelling & closing with Limit",
                    totalDailyUsd, dailyRealizedUsd, openRealUsd, unrealizedUsd, DailyProfitTargetUsd));

                CancelAllStrategyOrders();

                int actualQty = GetActualAbsPositionQty();
                if (actualQty > 0 && !dailyFlattenSent)
                {
                    dailyFlattenSent = true;
                    bool isLong = Position.MarketPosition == MarketPosition.Long;
                    OrderAction closeAction = isLong ? OrderAction.Sell : OrderAction.BuyToCover;
                    double limitPx = Instrument.MasterInstrument.RoundToTickSize(
                        isLong
                            ? currentPx + (DailyPtLimitOffsetTicks * TickSize)
                            : currentPx - (DailyPtLimitOffsetTicks * TickSize));

                    SubmitOrderUnmanaged(0, closeAction, OrderType.Limit, actualQty, limitPx, 0, "", "DailyPT_Flatten");
                    Log(string.Format("CLOSING OPEN POSITION (LIMIT +{0}t fav) -> {1} x{2} @ {3:F2} (Mkt={4:F2})",
                        DailyPtLimitOffsetTicks, closeAction, actualQty, limitPx, currentPx));
                }
            }
        }

        private void VerifyOpenPositionBrackets()
        {
            if (Position == null || Position.MarketPosition == MarketPosition.Flat)
                return;

            // Prevent spamming repairs while orders are still transitioning
            if ((DateTime.Now - lastBracketRepairTime).TotalMilliseconds < 1000)
                return;

            bool isLong = Position.MarketPosition == MarketPosition.Long;
            int actualQty = GetActualAbsPositionQty();
            if (actualQty == 0)
                return;

            // Recover average price if lost (e.g., strategy restart / reconnect)
            if (entryAvgPrice <= 0 && Position.AveragePrice > 0)
            {
                entryAvgPrice    = Position.AveragePrice;
                openTrackedQty   = isLong ? actualQty : -actualQty;
                openWeightedCost = entryAvgPrice * actualQty;
                Log(string.Format("BRACKET WATCHDOG -> Recovered EntryAvg={0:F2} for {1} x{2}",
                    entryAvgPrice, isLong ? "Long" : "Short", actualQty));
            }

            // 1. Check SAR / Stop bracket
            string sarName = isLong ? "StraddleShort" : "StraddleLong";
            if (FindActiveOrderByName(sarName) == null)
            {
                lastBracketRepairTime = DateTime.Now;
                Log(string.Format("BRACKET WATCHDOG -> Missing {0} for open {1} x{2}, rebuilding SAR...",
                    sarName, isLong ? "Long" : "Short", actualQty));
                EnsureOppositeOrderIsSarFlip(isLong);
            }

            // 2. Check Partial Target bracket
            if (ProfitTargetTicks > 0 && PartialQty > 0 && entryAvgPrice > 0 && actualQty >= PartialQty)
            {
                string targetName = isLong ? "TargetLong" : "TargetShort";
                if (FindActiveOrderByName(targetName) == null)
                {
                    lastBracketRepairTime = DateTime.Now;
                    int targetQty = Math.Min(PartialQty, actualQty);
                    OrderAction exitAction = isLong ? OrderAction.Sell : OrderAction.BuyToCover;
                    double targetPx = Instrument.MasterInstrument.RoundToTickSize(
                        isLong ? entryAvgPrice + (ProfitTargetTicks * TickSize) : entryAvgPrice - (ProfitTargetTicks * TickSize));

                    ResetNearMissTracking();
                    activeTargetOrder = SubmitOrderUnmanaged(0, exitAction, OrderType.Limit, targetQty, targetPx, 0, "", targetName);
                    Log(string.Format("BRACKET WATCHDOG -> Missing {0}, re-armed x{1} @ {2:F2} (+{3}t off Avg {4:F2})",
                        targetName, targetQty, targetPx, ProfitTargetTicks, entryAvgPrice));
                }
            }
        }

        private void ManageTrailingSar()
        {
            if (Position.MarketPosition == MarketPosition.Flat || entryAvgPrice <= 0)
            {
                nearMissTightenApplied = false;
                return;
            }

            bool isLong = Position.MarketPosition == MarketPosition.Long;

            if (SyncSarToOpenQty && !dailyTargetHit)
                EnsureOppositeOrderIsSarFlip(isLong);

            double currentPx = Closes[1][0];
            int sarQty = GetTargetSarQty();

            // 1. Reset tighten flag whenever a new leg clears nearMissCount
            if (nearMissCount == 0)
                nearMissTightenApplied = false;

            // 2. Early Stop-Tightening Trigger: Near-Miss (+17t / <= 4t from PT)
            if (nearMissCount > 0 && !nearMissTightenApplied)
            {
                if (isLong)
                {
                    Order shortOrd = FindActiveOrderByName("StraddleShort");
                    if (shortOrd != null)
                    {
                        double tightenStop  = Instrument.MasterInstrument.RoundToTickSize(entryAvgPrice + (NearMissStopOffsetTicks * TickSize));
                        double tightenLimit = Instrument.MasterInstrument.RoundToTickSize(tightenStop - TickSize);

                        if (tightenStop > shortOrd.StopPrice + (TickSize * 0.5) && tightenStop < currentPx - TickSize)
                        {
                            ChangeOrder(shortOrd, sarQty, tightenLimit, tightenStop);
                            straddleShortOrder = shortOrd;
                            nearMissTightenApplied = true;
                            Log(string.Format("NEAR-MISS TIGHTEN (5s) -> StraddleShort x{0} @ {1:F2}/{2:F2} (Avg={3:F2}, Offset={4}t)",
                                sarQty, tightenStop, tightenLimit, entryAvgPrice, NearMissStopOffsetTicks));
                        }
                    }
                }
                else
                {
                    Order longOrd = FindActiveOrderByName("StraddleLong");
                    if (longOrd != null)
                    {
                        double tightenStop  = Instrument.MasterInstrument.RoundToTickSize(entryAvgPrice - (NearMissStopOffsetTicks * TickSize));
                        double tightenLimit = Instrument.MasterInstrument.RoundToTickSize(tightenStop + TickSize);

                        if (tightenStop < longOrd.StopPrice - (TickSize * 0.5) && tightenStop > currentPx + TickSize)
                        {
                            ChangeOrder(longOrd, sarQty, tightenLimit, tightenStop);
                            straddleLongOrder = longOrd;
                            nearMissTightenApplied = true;
                            Log(string.Format("NEAR-MISS TIGHTEN (5s) -> StraddleLong x{0} @ {1:F2}/{2:F2} (Avg={3:F2}, Offset={4}t)",
                                sarQty, tightenStop, tightenLimit, entryAvgPrice, NearMissStopOffsetTicks));
                        }
                    }
                }
            }

            // 3. Standard Trailing SAR (+25t trigger + previous 1m bar wick)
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
    }
}
