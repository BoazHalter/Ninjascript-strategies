#region Using declarations
using System;
using System.Globalization;
using System.IO;
using System.Text;
using NinjaTrader.Cbi;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.Strategies
{
    public partial class TrendChannelPriceActionv1 : Strategy
    {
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
