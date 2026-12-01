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
using System.IO;
using Newtonsoft.Json;
using QuantConnect.Logging;

namespace QuantConnect.Brokerages.TradeZero
{
    /// <summary>
    /// The last trusted account value, on disk: a start outside the trusted time (<see cref="TradeZeroNavHours"/>)
    /// reads it instead of TradeZero's
    /// </summary>
    internal class TradeZeroNavStore
    {
        /// <summary>
        /// Where the values are kept, one file per account: a folder of Lean's Object Store, which the launchers mount
        /// at /Storage and which outlives the runs. Nothing is kept where /Storage does not exist.
        /// </summary>
        internal const string Folder = "/Storage/tradezero";

        private readonly string _folder;
        private decimal _savedValue;
        private DateTime _savedSessionUtc;
        private bool _saveFailureReported;

        internal TradeZeroNavStore() : this(Folder)
        {
        }

        /// <summary>For tests</summary>
        internal TradeZeroNavStore(string folder)
        {
            _folder = folder;
        }

        /// <summary>False where /Storage does not exist</summary>
        internal bool Enabled => Directory.Exists(Path.GetDirectoryName(_folder));

        internal string FilePath(string account) => Path.Combine(_folder, $"state-{account}.json");

        /// <summary>
        /// Saves a trusted account value, when it changed or is the first of its session. Never throws.
        /// </summary>
        internal void Save(string account, decimal value, DateTime utc)
        {
            try
            {
                var session = TradeZeroNavHours.LastSessionStartUtc(utc);
                if (value == _savedValue && session == _savedSessionUtc || !Enabled)
                {
                    return;
                }
                Directory.CreateDirectory(_folder);
                var path = FilePath(account);
                // never a half-written file, whenever the process stops
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, JsonConvert.SerializeObject(new State { Account = account, AccountValue = value, SavedUtc = utc }));
                File.Move(temporary, path, overwrite: true);
                _savedValue = value;
                _savedSessionUtc = session;
                _saveFailureReported = false;
            }
            catch (Exception e)
            {
                if (!_saveFailureReported)
                {
                    _saveFailureReported = true;
                    Log.Error($"TradeZeroBrokerage: could not save the account value in {_folder}: {e.Message}");
                }
            }
        }

        /// <summary>
        /// Reads the saved account value. Never throws.
        /// </summary>
        /// <param name="account">The connected account</param>
        /// <param name="notBeforeUtc">Values saved before are too old</param>
        /// <param name="value">The saved value</param>
        /// <param name="savedUtc">When it was saved</param>
        /// <param name="reason">Why there is none, when false</param>
        internal bool TryLoad(string account, DateTime notBeforeUtc, out decimal value, out DateTime savedUtc, out string reason)
        {
            value = 0;
            savedUtc = default;
            try
            {
                var path = FilePath(account);
                if (!File.Exists(path))
                {
                    reason = $"{path} does not exist";
                    return false;
                }
                var state = JsonConvert.DeserializeObject<State>(File.ReadAllText(path));
                reason = state == null ? "it is empty"
                    : state.Account != account ? $"it is for account '{state.Account}'"
                    : state.AccountValue <= 0 ? "it is not positive"
                    : state.SavedUtc < notBeforeUtc ? $"it is from {state.SavedUtc:yyyy-MM-dd HH:mm:ss} UTC, before the last session"
                    : null;
                if (reason != null)
                {
                    return false;
                }
                value = state.AccountValue;
                savedUtc = state.SavedUtc;
                return true;
            }
            catch (Exception e)
            {
                reason = $"it cannot be read: {e.Message}";
                return false;
            }
        }

        private class State
        {
            [JsonProperty("account")] public string Account { get; set; }
            [JsonProperty("accountValue")] public decimal AccountValue { get; set; }
            [JsonProperty("savedUtc")] public DateTime SavedUtc { get; set; }
        }
    }
}
