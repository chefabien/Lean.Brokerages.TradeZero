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
        // Except at night, when it is wrong every time (TradeZeroNavHours): Lean then keeps its own value, and a start
        // takes the last trusted one, saved on disk (TradeZeroNavStore), for its cash and, after warm-up, for its
        // portfolio value (Lean's price of a holding can differ from TradeZero's).
        //
        // Lean calls the hook on the algorithm thread at each step, before the scheduled events and the data, never
        // during warm-up nor in the 10 s after a fill. It must not block: it uses the account value already polled.

        /// <summary>Oldest account value brought into Lean</summary>
        internal static readonly TimeSpan NavSyncMaxAge = TimeSpan.FromSeconds(30);
        /// <summary>Largest change brought into Lean, as a fraction of its portfolio value</summary>
        internal const decimal NavSyncMaxChange = 0.10m;
        /// <summary>Changes above this fraction of Lean's portfolio value are logged</summary>
        internal const decimal NavSyncLoggedChange = 0.001m;

        /// <summary>The time of the account values (tests)</summary>
        internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
        /// <summary>The last trusted account value, on disk</summary>
        internal TradeZeroNavStore NavStore { get; set; } = new();

        private DateTime _navSyncedPnlUtc;
        private DateTime _navSyncLoggedSessionUtc;
        private bool _navSyncSkipReported;
        // the saved value a start outside the trusted time uses, until Lean's portfolio value equals it
        private decimal? _startNav;

        /// <summary>
        /// Whether an account value is waiting to be brought into Lean. Replaces Lean's daily sync.
        /// </summary>
        public override bool ShouldPerformCashSync(DateTime currentTimeUtc)
        {
            return IsConnected && (IsNavSyncDue(_account, currentTimeUtc) || IsStartNavDue(currentTimeUtc));
        }

        /// <summary>
        /// Adjusts Lean's cash so that its portfolio value equals TradeZero's account value, or the saved one at a start
        /// outside the trusted time
        /// </summary>
        /// <returns>Always true: Lean stops the algorithm after five failures in a row</returns>
        public override bool PerformCashSync(IAlgorithm algorithm, DateTime currentTimeUtc, Func<TimeSpan> getTimeSinceLastFill)
        {
            // one snapshot: a poll may replace it meanwhile, with a value that is not trusted
            var account = _account;
            if (IsNavSyncDue(account, currentTimeUtc))
            {
                SyncNav(algorithm, account);
            }
            else if (IsStartNavDue(currentTimeUtc))
            {
                var value = _startNav.Value;
                _startNav = null;
                BringIntoLean(algorithm, value, "saved", alwaysLog: true);
            }
            return true;
        }

        internal bool IsNavSyncDue(TradeZeroAccount account, DateTime utcNow)
        {
            return account.PnlUpdatedUtc > _navSyncedPnlUtc && utcNow - account.PnlUpdatedUtc <= NavSyncMaxAge
                && TradeZeroNavHours.IsTrusted(account.PnlUpdatedUtc);
        }

        private bool IsStartNavDue(DateTime utcNow)
        {
            // in the trusted time, the next account value is better
            return _startNav != null && !TradeZeroNavHours.IsTrusted(utcNow);
        }

        /// <summary>
        /// The account value Lean starts with: TradeZero's, or the saved one when TradeZero's cannot be trusted
        /// </summary>
        private decimal StartingAccountValue(decimal apiValue, out string source)
        {
            var now = UtcNow();
            _startNav = null;
            source = "TradeZero";
            if (TradeZeroNavHours.IsTrusted(now))
            {
                return apiValue;
            }
            if (!NavStore.Enabled)
            {
                Log.Trace("TradeZeroBrokerage: no /Storage: the account value TradeZero reports now, which may be wrong, is used until 04:15 ET");
                return apiValue;
            }
            if (!NavStore.TryLoad(_accountId, TradeZeroNavHours.LastSessionStartUtc(now), out var saved, out var savedUtc, out var reason))
            {
                OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "NavUnverified", string.Format(CultureInfo.InvariantCulture,
                    "No usable saved account value ({0}): TradeZero's, {1:0.00}, is used until the next 04:15 ET of a trading day. It may be wrong outside trading hours.",
                    reason, apiValue)));
                return apiValue;
            }
            Log.Trace(string.Format(CultureInfo.InvariantCulture,
                "TradeZeroBrokerage: starting with the account value saved at {0:yyyy-MM-dd HH:mm:ss} UTC, {1:0.00} (TradeZero reports {2:0.00}, not trusted now)",
                savedUtc, saved, apiValue));
            source = "saved";
            _startNav = saved;
            return saved;
        }

        /// <summary>
        /// Saves an account value read at this time, if it can be trusted. Never throws: it runs in the polling.
        /// </summary>
        private void SaveNav(decimal value, DateTime utc)
        {
            if (value > 0 && TradeZeroNavHours.IsTrusted(utc))
            {
                NavStore.Save(_accountId, value, utc);
            }
        }

        internal void SyncNav(IAlgorithm algorithm, TradeZeroAccount account)
        {
            _navSyncedPnlUtc = account.PnlUpdatedUtc;
            _startNav = null;

            // the first of each session is logged
            var session = TradeZeroNavHours.LastSessionStartUtc(account.PnlUpdatedUtc);
            if (BringIntoLean(algorithm, account.AccountValue, "TradeZero", alwaysLog: session != _navSyncLoggedSessionUtc))
            {
                _navSyncLoggedSessionUtc = session;
            }
        }

        /// <returns>False when the value is refused</returns>
        private bool BringIntoLean(IAlgorithm algorithm, decimal value, string source, bool alwaysLog)
        {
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
                    _apiLogger.LogEvent("lean", "nav sync skipped", new { accountValue = value, source, leanValue, reason = refusal });
                    OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, "NavSyncSkipped", string.Format(CultureInfo.InvariantCulture,
                        "Account value {0:0.00} ({3}) not brought into Lean, whose portfolio value is {1:0.00}: {2}.", value, leanValue, refusal, source)));
                }
                return false;
            }
            _navSyncSkipReported = false;

            if (delta != 0)
            {
                // added, not set: a fill may be applied meanwhile, on the callback thread
                algorithm.Portfolio.CashBook[Currencies.USD].AddAmount(delta);
            }
            if (alwaysLog || Math.Abs(delta) > NavSyncLoggedChange * Math.Abs(leanValue))
            {
                _apiLogger.LogEvent("lean", "nav sync", new { accountValue = value, source, leanValue, delta });
                Log.Trace(string.Format(CultureInfo.InvariantCulture,
                    "TradeZeroBrokerage: nav sync: portfolio value {0:0.00} -> {1:0.00} (cash {2:+0.00;-0.00;0.00}){3}", leanValue, value, delta,
                    source == "TradeZero" ? "" : $" ({source} value)"));
            }
            return true;
        }
    }
}
