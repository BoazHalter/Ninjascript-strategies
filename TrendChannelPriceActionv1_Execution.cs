#region Using declarations
using System;
using System.Collections.Generic;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class TrendChannelPriceActionv1 : Strategy
    {
        private DateTime lastSarSubmitTime = DateTime.MinValue;
        private DateTime lastSarSyncTime   = DateTime.MinValue;
        private int      lastSarSyncQty    = -1;
        private string   lastSarSyncName   = string.Empty;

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

        private List<Order> FindAllActiveOrdersByName(string orderName)
        {
            var list = new List<Order>();
            if (Account == null) return list;
            foreach (Order o in Account.Orders)
            {
                if (o != null && o.Name == orderName && IsOrderActive(o))
                    list.Add(o);
            }
            return list;
        }

        private Order FindActiveOrderByName(string orderName)
        {
            var all = FindAllActiveOrdersByName(orderName);
            return all.Count > 0 ? all[all.Count - 1] : null;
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
            lastSarSyncQty         = -1;
            lastSarSyncName        = string.Empty;
            lastSarSyncTime        = DateTime.MinValue;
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
            List<Order> activeOrders = FindAllActiveOrdersByName(targetName);

            // Cancel any duplicate orders, keep only the newest one
            if (activeOrders.Count > 1)
            {
                for (int i = 0; i < activeOrders.Count - 1; i++)
                {
                    CancelOrder(activeOrders[i]);
                    Log(string.Format("SAR DEDUP -> Cancelled duplicate {0} x{1} @ {2:F2}",
                        targetName, activeOrders[i].Quantity, activeOrders[i].StopPrice));
                }
            }

            Order existing = activeOrders.Count > 0 ? activeOrders[activeOrders.Count - 1] : null;

            if (existing != null)
            {
                bool alreadySyncedRecently = (targetName == lastSarSyncName &&
                                              sarQty == lastSarSyncQty &&
                                              (DateTime.Now - lastSarSyncTime).TotalMilliseconds < 500);

                if (existing.Quantity != sarQty && !alreadySyncedRecently)
                {
                    lastSarSyncName = targetName;
                    lastSarSyncQty  = sarQty;
                    lastSarSyncTime = DateTime.Now;

                    ChangeOrder(existing, sarQty, existing.LimitPrice, existing.StopPrice);
                    Log(string.Format("SAR SYNCED -> {0} x{1} (ActualPos={2}) @ {3:F2}/{4:F2}",
                        targetName, sarQty, refQty, existing.StopPrice, existing.LimitPrice));
                }

                if (currentlyLong) straddleShortOrder = existing;
                else               straddleLongOrder  = existing;
            }
            else
            {
                // Throttle re-submission so in-flight orders don't stack duplicates within 500ms
                if ((DateTime.Now - lastSarSubmitTime).TotalMilliseconds < 500)
                    return;

                lastSarSubmitTime = DateTime.Now;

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
            lastSarSyncQty   = -1;
            lastSarSyncName  = string.Empty;
            lastSarSyncTime  = DateTime.MinValue;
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
                o.OrderState == OrderState.ChangeSubmitted ||
                o.OrderState == OrderState.TriggerPending);
        }

        private void CancelIfWorking(Order o)
        {
            if (IsOrderActive(o))
                CancelOrder(o);
        }
    }
}
