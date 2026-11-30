/*
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using System;
using System.Globalization;
using QuantConnect.Interfaces;
using QuantConnect.Logging;

namespace QuantConnect.Brokerages.TradeZero
{
    public partial class TradeZeroBrokerage
    {
        // Lean's cash is computed once, at connect, and again by Lean's daily sync (07:45 ET, not on the day of a
        // start): a wrong /pnl reply then (2026-11-30: a stale previous close, and a position missing) leaves Lean's
        // portfolio value wrong for the whole run. Every new account value is brought into Lean instead, through the
        // hook of that daily sync: the cash is adjusted so that Lean's portfolio value equals TradeZero's, right or
        // wrong. Comparing totals needs neither positions nor prices, and an opening fill one side has and the other
        // not yet hardly changes it.
        //
        // Lean calls the hook on the algorithm thread at each step, before the scheduled events and the data, never
        // during warm-up nor in the 10 s after a fill. It must not block: it uses the account value already polled.

        /// <summary>Oldest account value brought into Lean</summary>
        internal static readonly TimeSpan NavSyncMaxAge = TimeSpan.FromSeconds(30);
        /// <summary>Largest change brought into Lean, as a fraction of its portfolio value</summary>
        internal const decimal NavSyncMaxChange = 0.10m;
        /// <summary>Changes above this fraction of Lean's portfolio value are logged</summary>
        internal const decimal NavSyncLoggedChange = 0.001m;

        private DateTime _navSyncedPnlUtc;
        private bool _navSynced;
        private bool _navSyncSkipReported;

        /// <summary>
        /// Whether a new account value is waiting to be brought into Lean. Replaces Lean's daily sync.
        /// </summary>
        public override bool ShouldPerformCashSync(DateTime currentTimeUtc)
        {
            return IsConnected && IsNavSyncDue(_account, currentTimeUtc);
        }

        /// <summary>
        /// Adjusts Lean's cash so that its portfolio value equals TradeZero's account value
        /// </summary>
        /// <returns>Always true: Lean stops the algorithm after five failures in a row</returns>
        public override bool PerformCashSync(IAlgorithm algorithm, DateTime currentTimeUtc, Func<TimeSpan> getTimeSinceLastFill)
        {
            SyncNav(algorithm, _account);
            return true;
        }

        internal bool IsNavSyncDue(TradeZeroAccount account, DateTime utcNow)
        {
            return account.PnlUpdatedUtc > _navSyncedPnlUtc && utcNow - account.PnlUpdatedUtc <= NavSyncMaxAge;
        }

        internal void SyncNav(IAlgorithm algorithm, TradeZeroAccount account)
        {
            _navSyncedPnlUtc = account.PnlUpdatedUtc;

            var value = account.AccountValue;
            var leanValue = algorithm.Portfolio.TotalPortfolioValue;
            var delta = value - leanValue;
            // a field missing from the reply reads as 0
            var refusal = value <= 0 ? "it is not positive"
                : Math.Abs(delta) > NavSyncMaxChange * Math.Abs(leanValue) ? $"it is more than {NavSyncMaxChange * 100:0}% away (restart the algorithm after a large deposit or withdrawal)"
                : null;
            if (refusal != null)
            {
                if (!_navSyncSkipReported)
                {
                    _navSyncSkipReported = true;
                    _apiLogger.LogEvent("lean", "nav sync skipped", new { accountValue = value, leanValue, reason = refusal });
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "NavSyncSkipped", string.Format(CultureInfo.InvariantCulture,
                        "TradeZero's account value {0:0.00} not brought into Lean, whose portfolio value is {1:0.00}: {2}.", value, leanValue, refusal)));
                }
                return;
            }
            _navSyncSkipReported = false;

            if (delta != 0)
            {
                // added, not set: a fill may be applied meanwhile, on the callback thread
                algorithm.Portfolio.CashBook[Currencies.USD].AddAmount(delta);
            }
            if (!_navSynced || Math.Abs(delta) > NavSyncLoggedChange * Math.Abs(leanValue))
            {
                _apiLogger.LogEvent("lean", "nav sync", new { accountValue = value, leanValue, delta });
                Log.Trace(string.Format(CultureInfo.InvariantCulture,
                    "TradeZeroBrokerage: nav sync: portfolio value {0:0.00} -> {1:0.00} (cash {2:+0.00;-0.00;0.00})", leanValue, value, delta));
            }
            _navSynced = true;
        }
    }
}
