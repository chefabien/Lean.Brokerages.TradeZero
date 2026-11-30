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
            using var h = new TradeZeroHarness();
            h.Brokerage.PollOnce(force: true);
            Assert.IsTrue(h.Brokerage.ShouldPerformCashSync(DateTime.UtcNow));

            Assert.IsTrue(h.Brokerage.PerformCashSync(_algorithm, DateTime.UtcNow, () => TimeSpan.FromMinutes(1)));
            Assert.AreEqual(h.Brokerage.Account.AccountValue, Nav);
        }
    }
}
