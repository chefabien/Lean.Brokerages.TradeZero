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
using QuantConnect.Securities;

namespace QuantConnect.Brokerages.TradeZero
{
    /// <summary>
    /// When TradeZero's account value can be trusted: 04:15 to 20:00 ET, on NYSE trading days
    /// </summary>
    /// <remarks>
    /// The account value is the start-of-day equity plus the day's P&amp;L. TradeZero's nightly reset (two API outages,
    /// 20:45 to 21:00 and 23:59 to 00:25 ET on 2026-11-30) leaves a stale equity, then stale previous closes, until
    /// pre-market: $1,192 too low on live, $16,900 on paper. Both were right again at 04:00:04, but for a position
    /// missing from /pnl until 04:01:05.
    /// </remarks>
    internal static class TradeZeroNavHours
    {
        /// <summary>Start of the trusted time (ET): pre-market opens at 04:00, the account value gets time to settle</summary>
        internal static readonly TimeSpan Start = new(4, 15, 0);
        /// <summary>End of the trusted time (ET). Fixed, early closes included: the post-market must not stop the syncs.</summary>
        internal static readonly TimeSpan End = new(20, 0, 0);

        // days only: the hours are the ones above. Lean caches the database.
        private static SecurityExchangeHours Exchange =>
            MarketHoursDatabase.FromDataFolder().GetEntry(Market.USA, (string)null, SecurityType.Equity).ExchangeHours;

        /// <summary>
        /// Whether an account value read at this time can be trusted
        /// </summary>
        internal static bool IsTrusted(DateTime utc)
        {
            var local = utc.ConvertFromUtc(TimeZones.NewYork);
            return local.TimeOfDay >= Start && local.TimeOfDay < End && Exchange.IsDateOpen(local.Date);
        }

        /// <summary>
        /// When the current trusted time started, or the last one when the time is not trusted (UTC)
        /// </summary>
        internal static DateTime LastSessionStartUtc(DateTime utc)
        {
            var local = utc.ConvertFromUtc(TimeZones.NewYork);
            var exchange = Exchange;
            var day = local.TimeOfDay >= Start && exchange.IsDateOpen(local.Date)
                ? local.Date
                : exchange.GetPreviousTradingDay(local.Date);
            return (day + Start).ConvertToUtc(TimeZones.NewYork);
        }
    }
}
