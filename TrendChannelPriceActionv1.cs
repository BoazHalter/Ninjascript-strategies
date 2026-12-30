#region Using declarations
using System;
using System.ComponentModel.DataAnnotations;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class TrendChannelPriceActionv1 : Strategy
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

        [NinjaScriptProperty]
        [Range(-40, 40)]
        [Display(Name = "Near-Miss Stop Offset Ticks (0 = BE)", Order = 4, GroupName = "Settings")]
        public int NearMissStopOffsetTicks { get; set; }

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Name                    = "TrendChannelPriceActionv1";
                Calculate               = Calculate.OnEachTick;
                IsUnmanaged             = true;
                BarsRequiredToTrade     = 2;
                RealtimeErrorHandling   = RealtimeErrorHandling.IgnoreAllErrors;
                EnableCsvLogging        = false;
                MaxInitialStopTicks     = 0;
                DailyProfitTargetUsd    = 250;
                NearMissStopOffsetTicks = 0;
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
                Log(string.Format("=== REALTIME READY — 1m+5s | Base={0} | FlatReset={1}b | RepeatPartial={2} @ +{3}t (Avg) | NearMiss<={4}t (Tighten={5}t) | MaxInitStop={6} | DailyPT={7} | FlipPause={8}L/{9}b | MaxPos={10} | Trail=+{11}t ===",
                    BaseQty, FlatStraddleMaxBars, PartialQty, ProfitTargetTicks, NearMissThresholdTicks, NearMissStopOffsetTicks,
                    MaxInitialStopTicks > 0 ? MaxInitialStopTicks + "t" : "WickOnly",
                    DailyProfitTargetUsd > 0 ? "$" + DailyProfitTargetUsd.ToString("F0") : "OFF",
                    MaxConsecutiveNoPartialLosses, FlipPauseBars, MaxPositionQty, SarTrailTriggerTicks));
            }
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
                    VerifyOpenPositionBrackets();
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
                    if (flipPauseRemainingBars > 0)
                    {
                        if (IsFirstTickOfBar)
                        {
                            flipPauseRemainingBars--;
                            Log(string.Format("FLIP PAUSE COOLDOWN -> {0} bar(s) remaining", flipPauseRemainingBars));

                            if (flipPauseRemainingBars == 0)
                            {
                                // Force clean flat state so the next tick immediately submits a fresh straddle
                                straddleSubmitted    = false;
                                waitingForFlatCancel = false;
                                flatStraddleBars     = 0;
                                openTrackedQty       = 0;
                                openWeightedCost     = 0;
                                entryAvgPrice        = 0;
                                straddleLongOrder    = null;
                                straddleShortOrder   = null;
                                Log("FLIP PAUSE COOLDOWN COMPLETE -> Ready to submit fresh flat straddle");
                            }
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
    }
}
