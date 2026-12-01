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
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using QuantConnect.Brokerages.TradeZero.Api;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Tests.Brokerages;
using QuantConnect.Tests.Engine.DataFeeds;

namespace QuantConnect.Brokerages.TradeZero.Tests
{
    /// <summary>
    /// Lean's portfolio value kept equal to TradeZero's account value
    /// </summary>
    [TestFixture]
    public class TradeZeroNavSyncTests
    {
        private static readonly DateTime Now = new(2026, 11, 30, 11, 0, 0, DateTimeKind.Utc);

        private AlgorithmStub _algorithm;
        private TradeZeroBrokerage _brokerage;
        private List<BrokerageMessageEvent> _messages;

        private decimal Nav => _algorithm.Portfolio.TotalPortfolioValue;
        private decimal Cash => _algorithm.Portfolio.CashBook[Currencies.USD].Amount;

        [SetUp]
        public void SetUp()
        {
            TestSetup.EnsureInitialized();
            _algorithm = new AlgorithmStub();
            _algorithm.SetCash(1_016_443.85m);
            _messages = new List<BrokerageMessageEvent>();
            _brokerage = new TradeZeroBrokerage(new TradeZeroSettings { ApiKeyId = "key", ApiSecretKey = "secret" }, new OrderProvider(), _algorithm.Portfolio);
            _brokerage.Message += (_, message) => _messages.Add(message);
        }

        [TearDown]
        public void TearDown()
        {
            _brokerage.Dispose();
        }

        private Security Short(string ticker, int quantity, decimal average, decimal price)
        {
            var security = _algorithm.AddSecurity(TradeZeroHarness.Equity(ticker));
            security.SetMarketPrice(new QuantConnect.Data.Market.TradeBar(Now, security.Symbol, price, price, price, price, 100));
            security.Holdings.SetHoldings(average, -quantity);
            _algorithm.Portfolio.InvalidateTotalPortfolioValue();
            return security;
        }

        private static TradeZeroAccount Account(decimal value, DateTime? at = null)
        {
            return TradeZeroAccount.Empty().WithPnl(new TzPnl { AccountValue = value }, at ?? Now);
        }

        private List<BrokerageMessageEvent> Messages()
        {
            Assert.IsTrue(_brokerage.WaitForCallbacks(TimeSpan.FromSeconds(5)));
            return _messages;
        }

        [Test]
        public void PortfolioValueBecomesTheAccountValue()
        {
            // 2026-11-30 06:00 ET, with two of the shorts: Lean's cash 4,271.13 too low since 03:33
            Short("SPY", 8100, 1.21m, 1.01m);
            Short("AAPL", 3600, 3.03m, 2.60m);
            Assert.AreEqual(1_016_443.85m - 8181m - 9360m, Nav);

            _brokerage.SyncNav(_algorithm, Account(1_003_173.98m));

            Assert.AreEqual(1_003_173.98m, Nav);
            Assert.AreEqual(1_003_173.98m + 8181m + 9360m, Cash);
            Assert.IsEmpty(Messages());
        }

        [Test]
        public void PositionsAndPricesOfTheTwoSidesDoNotMatter()
        {
            // TradeZero's reply has no row for this short (no exposure, no P&L), and Lean prices it on its own
            var security = Short("AAPL", 3600, 3.03m, 2.60m);
            _brokerage.SyncNav(_algorithm, Account(996_949.85m));
            Assert.AreEqual(996_949.85m, Nav);

            // between two syncs the portfolio value follows Lean's price
            security.SetMarketPrice(new QuantConnect.Data.Market.TradeBar(Now, security.Symbol, 2.70m, 2.70m, 2.70m, 2.70m, 100));
            _algorithm.Portfolio.InvalidateTotalPortfolioValue();
            Assert.AreEqual(996_949.85m - 360m, Nav);

            _brokerage.SyncNav(_algorithm, Account(1_001_625.98m, Now.AddSeconds(5)));
            Assert.AreEqual(1_001_625.98m, Nav);
        }

        [Test]
        public void CashAddedByAFillIsKept()
        {
            _brokerage.SyncNav(_algorithm, Account(1_016_000m));
            // a fill: proceeds and position, the value unchanged
            _algorithm.Portfolio.CashBook[Currencies.USD].AddAmount(9_936m);
            Short("AAPL", 7200, 1.38m, 1.38m);
            Assert.AreEqual(1_016_000m, Nav);

            _brokerage.SyncNav(_algorithm, Account(1_016_000m, Now.AddSeconds(15)));
            Assert.AreEqual(1_016_000m, Nav);
            Assert.AreEqual(1_025_936m, Cash);
        }

        [Test]
        public void EachAccountValueIsUsedOnceAndWhileFresh()
        {
            var account = Account(1_010_000m);
            Assert.IsTrue(_brokerage.IsNavSyncDue(account, Now.AddSeconds(1)));
            Assert.IsTrue(_brokerage.IsNavSyncDue(account, Now + TradeZeroBrokerage.NavSyncMaxAge));
            Assert.IsFalse(_brokerage.IsNavSyncDue(account, Now + TradeZeroBrokerage.NavSyncMaxAge + TimeSpan.FromSeconds(1)));

            _brokerage.SyncNav(_algorithm, account);
            Assert.IsFalse(_brokerage.IsNavSyncDue(account, Now.AddSeconds(1)));
            Assert.IsTrue(_brokerage.IsNavSyncDue(Account(1_010_000m, Now.AddSeconds(5)), Now.AddSeconds(6)));
            // nothing polled yet
            Assert.IsFalse(_brokerage.IsNavSyncDue(TradeZeroAccount.Empty(), Now));
        }

        [TestCase(0)]
        [TestCase(-5)]
        [TestCase(900_000)] // 11.5% below
        [TestCase(1_130_000)] // 11.2% above
        public void UnusableAccountValueIsSkippedWithOneWarning(decimal value)
        {
            for (var i = 0; i < 3; i++)
            {
                _brokerage.SyncNav(_algorithm, Account(value, Now.AddSeconds(5 * i)));
            }
            Assert.AreEqual(1_016_443.85m, Cash);
            Assert.AreEqual("NavSyncSkipped", Messages().Single().Code);
            Assert.AreEqual(BrokerageMessageType.Warning, _messages[0].Type);
            // used up: not retried at each step
            Assert.IsFalse(_brokerage.IsNavSyncDue(Account(value, Now.AddSeconds(10)), Now.AddSeconds(11)));

            // a good value syncs, and the next bad one warns again
            _brokerage.SyncNav(_algorithm, Account(1_015_000m, Now.AddSeconds(20)));
            Assert.AreEqual(1_015_000m, Nav);
            _brokerage.SyncNav(_algorithm, Account(value, Now.AddSeconds(25)));
            Assert.AreEqual(1_015_000m, Nav);
            Assert.AreEqual(2, Messages().Count);
        }

        [Test]
        public void SkippingIsNotAFailureForLean()
        {
            // the account is empty before connecting: its value is 0
            Assert.IsTrue(_brokerage.PerformCashSync(_algorithm, Now, () => TimeSpan.FromMinutes(1)));
            Assert.AreEqual(1_016_443.85m, Cash);
        }

        [Test]
        public void NothingIsDueWhenNotConnected()
        {
            Assert.IsFalse(_brokerage.IsConnected);
            // past Lean's 07:45 daily sync, which the nav sync replaces
            Assert.IsFalse(_brokerage.ShouldPerformCashSync(DateTime.UtcNow.AddDays(1)));
        }

        [Test]
        public void FollowsThePolledAccountValue()
        {
            using var h = new TradeZeroHarness(connect: false);
            h.Brokerage.UtcNow = () => Now;
            h.Brokerage.Connect();
            h.Brokerage.PollOnce(force: true);
            Assert.IsTrue(h.Brokerage.ShouldPerformCashSync(Now));

            Assert.IsTrue(h.Brokerage.PerformCashSync(_algorithm, Now, () => TimeSpan.FromMinutes(1)));
            Assert.AreEqual(h.Brokerage.Account.AccountValue, Nav);
        }

        // ---------------------------------------------------------------- outside the trusted time

        private static DateTime Et(int year, int month, int day, int hour, int minute, int second = 0)
        {
            return new DateTime(year, month, day, hour, minute, second).ConvertToUtc(TimeZones.NewYork);
        }

        [Test]
        public void TheNightsAccountValuesAreNotBroughtIn()
        {
            // live, 2026-11-30: 108,515.41 in the evening, two wrong values after TradeZero's reset
            _algorithm.SetCash(108_515.41m);
            var night = new[]
            {
                (Et(2026, 11, 30, 21, 0, 27), 107_323.66m), (Et(2026, 12, 1, 0, 25, 3), 107_841.58m),
                (Et(2026, 12, 1, 4, 0, 3), 108_300.58m), (Et(2026, 12, 1, 4, 14, 59), 108_300m)
            };
            foreach (var (at, value) in night)
            {
                Assert.IsFalse(_brokerage.IsNavSyncDue(Account(value, at), at.AddSeconds(1)), $"{at}");
            }
            Assert.AreEqual(108_515.41m, Nav);

            var settled = Account(108_323.58m, Et(2026, 12, 1, 4, 15));
            Assert.IsTrue(_brokerage.IsNavSyncDue(settled, Et(2026, 12, 1, 4, 15, 1)));
            _brokerage.SyncNav(_algorithm, settled);
            Assert.AreEqual(108_323.58m, Nav);
        }

        [Test]
        public void TheTimeOfThePollCounts()
        {
            // read before 20:00, brought in after
            Assert.IsTrue(_brokerage.IsNavSyncDue(Account(1_010_000m, Et(2026, 11, 30, 19, 59, 58)), Et(2026, 11, 30, 20, 0, 1)));
            // read before 04:15, brought in after
            Assert.IsFalse(_brokerage.IsNavSyncDue(Account(1_010_000m, Et(2026, 11, 30, 4, 14, 58)), Et(2026, 11, 30, 4, 15, 1)));
        }

        // a short of 10 AAPL opened on tz-mock (proceeds at `price`), then the brokerage restarted at `at` with its store
        private static TradeZeroHarness RestartedWithAShort(TradeZeroNavStore store, Func<DateTime> clock, out decimal price)
        {
            string key;
            using (var first = new TradeZeroHarness("short_htb", connect: false))
            {
                key = first.Key;
                first.Brokerage.NavStore = new TradeZeroNavStore("/does-not-exist/tradezero");
                first.Brokerage.Connect();
                price = TzMock.Price(key, "AAPL");
                var order = new MarketOrder(TradeZeroHarness.Equity("AAPL"), -10, Now);
                Assert.IsTrue(first.Place(order));
                first.WaitForStatus(order, OrderStatus.Filled);
            }
            var h = new TradeZeroHarness(null, key: key, connect: false);
            h.Brokerage.UtcNow = clock;
            h.Brokerage.NavStore = store;
            h.Brokerage.Connect();
            return h;
        }

        private static TradeZeroNavStore TemporaryStore(out string root)
        {
            root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tz-nav-{Guid.NewGuid():N}");
            System.IO.Directory.CreateDirectory(root);
            return new TradeZeroNavStore(System.IO.Path.Combine(root, "tradezero"));
        }

        private static IEnumerable<TestCaseData> NightStarts()
        {
            yield return new TestCaseData(Et(2026, 11, 30, 20, 6), Et(2026, 11, 30, 19, 59, 55)).SetName("StartInTheEvening");
            yield return new TestCaseData(Et(2026, 12, 1, 3, 33), Et(2026, 11, 30, 19, 59, 55)).SetName("StartInTheNight");
            yield return new TestCaseData(Et(2026, 12, 1, 4, 14), Et(2026, 11, 30, 19, 59, 55)).SetName("StartBeforeTheValueSettled");
            yield return new TestCaseData(Et(2026, 11, 29, 20, 5), Et(2026, 11, 27, 19, 59, 55)).SetName("StartOnSunday");
        }

        [TestCaseSource(nameof(NightStarts))]
        public void AStartOutsideTheTrustedTimeUsesTheSavedValue(DateTime start, DateTime saved)
        {
            var store = TemporaryStore(out var root);
            try
            {
                var now = start;
                store.Save("OTHER", 1m, saved); // another account's file is not read
                using var h = RestartedWithAShort(store, () => now, out var price);
                store.Save(h.Brokerage.AccountId, 998_000m, saved);

                // cash = saved value - positions, so that Lean's value is the saved one
                Assert.AreEqual(998_000m + 10 * price, h.Brokerage.GetCashBalance().Single().Amount);
                Assert.IsFalse(h.Messages.Any(m => m.Code == "NavUnverified"));

                // after warm-up, Lean's value (it prices the short on its own) is brought to the saved one, once
                _algorithm.SetCash(1_005_000m);
                h.Brokerage.PollOnce(force: true);
                Assert.IsTrue(h.Brokerage.ShouldPerformCashSync(now));
                Assert.IsTrue(h.Brokerage.PerformCashSync(_algorithm, now, () => TimeSpan.FromMinutes(1)));
                Assert.AreEqual(998_000m, Nav);
                h.Brokerage.PollOnce(force: true);
                Assert.IsFalse(h.Brokerage.ShouldPerformCashSync(now));

                // the night's polls did not replace the saved value
                Assert.IsTrue(store.TryLoad(h.Brokerage.AccountId, DateTime.MinValue, out var kept, out _, out _));
                Assert.AreEqual(998_000m, kept);
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        [Test]
        public void WarmUpEndingInTheTrustedTimeTakesTheNewValue()
        {
            var store = TemporaryStore(out var root);
            try
            {
                var now = Et(2026, 12, 1, 4, 10);
                using var h = RestartedWithAShort(store, () => now, out _);
                store.Save(h.Brokerage.AccountId, 998_000m, Et(2026, 11, 30, 19, 59));
                h.Brokerage.GetCashBalance();

                now = Et(2026, 12, 1, 4, 18);
                h.Brokerage.PollOnce(force: true);
                Assert.IsTrue(h.Brokerage.ShouldPerformCashSync(now));
                h.Brokerage.PerformCashSync(_algorithm, now, () => TimeSpan.FromMinutes(1));
                Assert.AreEqual(h.Brokerage.Account.AccountValue, Nav);
                Assert.AreNotEqual(998_000m, Nav);

                // and the saved value is not used any more
                Assert.IsFalse(h.Brokerage.ShouldPerformCashSync(Et(2026, 12, 1, 20, 1)));
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        [Test]
        public void AStartInTheTrustedTimeIgnoresTheSavedValue()
        {
            var store = TemporaryStore(out var root);
            try
            {
                using var h = RestartedWithAShort(store, () => Now, out var price);
                store.Save(h.Brokerage.AccountId, 998_000m, Now.AddMinutes(-1));
                Assert.AreEqual(1_000_000m + 10 * price, h.Brokerage.GetCashBalance().Single().Amount);
                Assert.IsFalse(h.Messages.Any(m => m.Code == "NavUnverified"));
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        [Test]
        public void WithoutAUsableSavedValueTradeZerosIsUsedWithAWarning()
        {
            var store = TemporaryStore(out var root);
            try
            {
                var now = Et(2026, 11, 30, 20, 6);
                using var h = RestartedWithAShort(store, () => now, out var price);
                // last week's
                store.Save(h.Brokerage.AccountId, 998_000m, Et(2026, 11, 27, 19, 59));
                Assert.AreEqual(1_000_000m + 10 * price, h.Brokerage.GetCashBalance().Single().Amount);
                Assert.AreEqual(1, h.Messages.Count(m => m.Code == "NavUnverified" && m.Type == BrokerageMessageType.Warning));
                h.Brokerage.PollOnce(force: true);
                Assert.IsFalse(h.Brokerage.ShouldPerformCashSync(now));
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        [Test]
        public void WithoutStorageTradeZerosIsUsed()
        {
            var now = Et(2026, 11, 30, 20, 6);
            using var h = RestartedWithAShort(new TradeZeroNavStore("/does-not-exist/tradezero"), () => now, out var price);
            Assert.AreEqual(1_000_000m + 10 * price, h.Brokerage.GetCashBalance().Single().Amount);
            Assert.IsFalse(h.Messages.Any(m => m.Code == "NavUnverified"));
        }

        [Test]
        public void ThePollsSaveTrustedValuesOnly()
        {
            var store = TemporaryStore(out var root);
            try
            {
                var now = Et(2026, 12, 1, 4, 14, 50);
                using var h = new TradeZeroHarness(connect: false);
                h.Brokerage.UtcNow = () => now;
                h.Brokerage.NavStore = store;
                h.Brokerage.Connect();
                h.Brokerage.PollOnce(force: true);
                Assert.IsFalse(System.IO.File.Exists(store.FilePath(h.Brokerage.AccountId)));

                now = Et(2026, 12, 1, 4, 15);
                h.Brokerage.PollOnce(force: true);
                Assert.IsTrue(store.TryLoad(h.Brokerage.AccountId, now, out var value, out var savedUtc, out _));
                Assert.AreEqual(h.Brokerage.Account.AccountValue, value);
                Assert.AreEqual(now, savedUtc);
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }

        [Test]
        public void AFailedSaveIsNotAPollingFailure()
        {
            var store = TemporaryStore(out var root);
            try
            {
                // a file where the folder should be
                System.IO.File.WriteAllText(System.IO.Path.Combine(root, "tradezero"), "");
                using var h = new TradeZeroHarness(connect: false);
                h.Brokerage.UtcNow = () => Now;
                h.Brokerage.NavStore = store;
                h.Brokerage.Connect();
                for (var i = 0; i < 5; i++)
                {
                    h.Brokerage.PollOnce(force: true);
                }
                Assert.IsTrue(h.Brokerage.IsConnected);
                Assert.AreEqual(Now, h.Brokerage.Account.PnlUpdatedUtc);
            }
            finally
            {
                System.IO.Directory.Delete(root, true);
            }
        }
    }
}
