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
using System.IO;
using NUnit.Framework;

namespace QuantConnect.Brokerages.TradeZero.Tests
{
    /// <summary>
    /// When TradeZero's account value is trusted, and the last trusted one on disk
    /// </summary>
    [TestFixture]
    public class TradeZeroNavStoreTests
    {
        private const string Account = "TZ1";
        private static readonly DateTime Saved = Utc("2026-11-30 19:59:55");

        private string _root;
        private TradeZeroNavStore _store;

        [SetUp]
        public void SetUp()
        {
            TestSetup.EnsureInitialized();
            _root = Path.Combine(Path.GetTempPath(), $"tz-nav-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_root);
            _store = new TradeZeroNavStore(Path.Combine(_root, "tradezero"));
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(_root, true);
        }

        // New York time
        private static DateTime Utc(string newYork)
        {
            return DateTime.ParseExact(newYork, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture).ConvertToUtc(TimeZones.NewYork);
        }

        private bool TryLoad(out decimal value, out string reason)
        {
            return _store.TryLoad(Account, TradeZeroNavHours.LastSessionStartUtc(Utc("2026-11-30 20:06:00")), out value, out _, out reason);
        }

        [TestCase("2026-12-01 03:59:59", false)]
        [TestCase("2026-12-01 04:00:00", false)]
        [TestCase("2026-12-01 04:14:59", false)]
        [TestCase("2026-12-01 04:15:00", true)]
        [TestCase("2026-12-01 19:59:59", true)]
        [TestCase("2026-12-01 20:00:00", false)]
        [TestCase("2026-12-01 00:25:00", false)]
        [TestCase("2026-11-28 12:00:00", false)] // Saturday
        [TestCase("2026-11-29 20:05:00", false)] // Sunday
        [TestCase("2026-11-26 12:00:00", false)] // Thanksgiving
        [TestCase("2026-11-27 18:00:00", true)] // closes at 13:00: the post-market counts
        [TestCase("2026-07-06 04:14:59", false)] // summer time
        [TestCase("2026-07-06 04:15:00", true)]
        [TestCase("2026-07-06 19:59:59", true)]
        public void TrustedTime(string newYork, bool trusted)
        {
            Assert.AreEqual(trusted, TradeZeroNavHours.IsTrusted(Utc(newYork)));
        }

        [TestCase("2026-12-01 12:00:00", "2026-12-01 04:15:00")]
        [TestCase("2026-12-01 21:00:00", "2026-12-01 04:15:00")]
        [TestCase("2026-12-01 04:14:59", "2026-11-30 04:15:00")]
        [TestCase("2026-11-30 03:33:00", "2026-11-27 04:15:00")] // Monday, before the session
        [TestCase("2026-11-29 20:05:00", "2026-11-27 04:15:00")] // Sunday
        [TestCase("2026-11-26 22:00:00", "2026-11-25 04:15:00")] // Thanksgiving
        public void LastSessionStart(string newYork, string expected)
        {
            Assert.AreEqual(Utc(expected), TradeZeroNavHours.LastSessionStartUtc(Utc(newYork)));
        }

        [Test]
        public void TheFolderIsFixed()
        {
            Assert.AreEqual("/Storage/tradezero", TradeZeroNavStore.Folder);
            Assert.AreEqual("/Storage/tradezero/state-TZ1.json", new TradeZeroNavStore().FilePath(Account));
        }

        [Test]
        public void SavedValueIsReadBack()
        {
            _store.Save(Account, 108_515.41m, Saved);
            Assert.IsTrue(new TradeZeroNavStore(Path.Combine(_root, "tradezero"))
                .TryLoad(Account, Utc("2026-11-30 04:15:00"), out var value, out var savedUtc, out var reason));
            Assert.AreEqual(108_515.41m, value);
            Assert.AreEqual(Saved, savedUtc);
            Assert.AreEqual(DateTimeKind.Utc, savedUtc.Kind);
            Assert.IsNull(reason);
            Assert.AreEqual(new[] { _store.FilePath(Account) }, Directory.GetFiles(Path.Combine(_root, "tradezero")));
        }

        [Test]
        public void AnUnchangedValueIsSavedOncePerSession()
        {
            void SavedAt(DateTime at, DateTime expected)
            {
                _store.Save(Account, 100m, at);
                Assert.IsTrue(_store.TryLoad(Account, DateTime.MinValue, out _, out var savedUtc, out _));
                Assert.AreEqual(expected, savedUtc);
            }
            var monday = Utc("2026-11-30 10:00:00");
            SavedAt(monday, monday);
            SavedAt(monday.AddHours(1), monday);
            var tuesday = Utc("2026-12-01 04:15:00");
            SavedAt(tuesday, tuesday);

            _store.Save(Account, 101m, tuesday.AddSeconds(5));
            Assert.IsTrue(_store.TryLoad(Account, DateTime.MinValue, out var value, out _, out _));
            Assert.AreEqual(101m, value);
        }

        [Test]
        public void NothingIsCreatedWithoutStorage()
        {
            var missing = Path.Combine(_root, "Storage");
            var store = new TradeZeroNavStore(Path.Combine(missing, "tradezero"));
            store.Save(Account, 100m, Saved);
            Assert.IsFalse(store.Enabled);
            Assert.IsFalse(Directory.Exists(missing));
        }

        [Test]
        public void AFailedSaveIsTriedAgain()
        {
            var blocker = Path.Combine(_root, "tradezero");
            File.WriteAllText(blocker, "");
            Assert.DoesNotThrow(() => _store.Save(Account, 100m, Saved));
            File.Delete(blocker);
            _store.Save(Account, 100m, Saved);
            Assert.IsTrue(TryLoad(out var value, out _));
            Assert.AreEqual(100m, value);
        }

        [TestCase(null, "does not exist")]
        [TestCase("", "empty")]
        [TestCase("{not json", "cannot be read")]
        [TestCase("{\"account\":\"TZ2\",\"accountValue\":100,\"savedUtc\":\"2026-12-01T00:59:55Z\"}", "account 'TZ2'")]
        [TestCase("{\"account\":\"TZ1\",\"accountValue\":0,\"savedUtc\":\"2026-12-01T00:59:55Z\"}", "not positive")]
        [TestCase("{\"account\":\"TZ1\",\"accountValue\":100}", "before the last session")]
        [TestCase("{\"account\":\"TZ1\",\"accountValue\":100,\"savedUtc\":\"2026-11-28T00:59:55Z\"}", "before the last session")]
        public void UnusableFile(string content, string expected)
        {
            if (content != null)
            {
                Directory.CreateDirectory(Path.Combine(_root, "tradezero"));
                File.WriteAllText(_store.FilePath(Account), content);
            }
            Assert.IsFalse(TryLoad(out var value, out var reason));
            Assert.AreEqual(0m, value);
            StringAssert.Contains(expected, reason);
        }
    }
}
