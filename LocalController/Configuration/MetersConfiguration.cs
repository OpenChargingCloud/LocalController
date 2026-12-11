/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of LocalController <https://github.com/OpenChargingCloud/LocalController>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.Node.Modbus;

#endregion

namespace cloud.charging.open.LocalController.Configuration
{

    /// <summary>
    /// How one meter of this local controller is read: an entry of the section
    /// "meters", named by its id - <c>{ "id": "grid-1", "host": "10.0.0.5",
    /// "port": 802, "unit": 1, "identities": { "read": "…" }, "purpose":
    /// "gridConnection", … }</c> (white paper "Secure Modbus", section 9.7.1).
    /// </summary>
    /// <remarks>
    /// Everything but the id is said as a charging station says the meter of
    /// an EVSE, under the same names - see <see cref="MeterSettings"/>. A local
    /// controller has no sessions, so no tariff and no EVSE id; and it writes
    /// nothing to a meter by itself, so a meter has no identity to write with
    /// unless one is configured (section 9.7.3, decision 8).
    /// </remarks>
    /// <param name="Id">The meter's id: "grid-1".</param>
    /// <param name="Settings">How it is read.</param>
    public sealed record MeterConfiguration(String         Id,
                                            MeterSettings  Settings)
    {

        #region Data

        /// <summary>
        /// The longest a meter's id may be.
        /// </summary>
        public const Int32  MaxIdLength  = 36;

        /// <summary>
        /// What a meter's id is: a letter or digit, then letters, digits, "-"
        /// and "_" - no dot, which would cut "meters.&lt;id&gt;.url", the key
        /// of OCPP 1.6, in the wrong place.
        /// </summary>
        private static readonly Regex  IdPattern  = new ("^[A-Za-z0-9][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant);

        #endregion


        #region (static) TryReadId(JSON, Path, out Id, out Error)

        /// <summary>
        /// The id an entry is about.
        /// </summary>
        public static Boolean TryReadId(JObject                           JSON,
                                        String                            Path,
                                        [NotNullWhen(true)]  out String?  Id,
                                        [NotNullWhen(false)] out String?  Error)
        {

            Id    = null;
            Error = null;

            if (JSON["id"] is not JValue { Type: JTokenType.String } token ||
                token.Value<String>()!.Trim() is not { Length: > 0 } id)
            {
                Error = $"'{Path}.id' must name the meter: \"grid-1\".";
                return false;
            }

            if (!IsId(id))
            {
                Error = $"'{Path}.id' is '{id}', and a meter's id is a letter or a digit, then letters, digits, '-' and '_', {MaxIdLength} at most - not 'identities', which OCPP 1.6 says of all meters.";
                return false;
            }

            Id = id;
            return true;

        }

        /// <summary>
        /// Whether the given text is a meter's id.
        /// </summary>
        public static Boolean IsId(String Text)

            => Text.Length <= MaxIdLength &&
               IdPattern.IsMatch(Text) &&
               !String.Equals(Text, "identities", StringComparison.OrdinalIgnoreCase);

        #endregion

        #region (static) TryParse(JSON, Path, out Meter, out Error)

        /// <summary>
        /// One entry of the "meters" section, or of a page's change to one.
        /// </summary>
        /// <param name="JSON">The entry.</param>
        /// <param name="Path">Where it is, for the sentence of a refusal: "meters[0]".</param>
        /// <param name="Meter">How the meter is read; null where the entry has no host, which is no meter to read.</param>
        /// <param name="Error">Why it was refused.</param>
        public static Boolean TryParse(JObject                           JSON,
                                       String                            Path,
                                       out MeterConfiguration?           Meter,
                                       [NotNullWhen(false)] out String?  Error)
        {

            Meter = null;

            if (!TryReadId(JSON, Path, out var id, out Error))
                return false;

            foreach (var key in new[] { "evse", "tariffText", "evseId" })
                if (JSON[key] is JToken token && token.Type != JTokenType.Null)
                {
                    Error = $"'{Path}.{key}' is of the meter of an EVSE at a charging station: a local controller has no EVSEs and signs no sessions.";
                    return false;
                }

            // How it is read, as every kind of node says it (WWCP_Node).
            if (!MeterSettings.TryParse(JSON, Path, out var settings, out Error))
                return false;

            if (settings is not null)
                Meter = new MeterConfiguration(id, settings);

            return true;

        }

        #endregion


        #region ToJSON() / ToCompleteJSON()

        /// <summary>
        /// The entry as the file keeps it.
        /// </summary>
        public JObject ToJSON()
        {

            var json = new JObject(new JProperty("id", Id));

            Settings.WriteInto(json);

            return json;

        }

        /// <summary>
        /// The entry with what the file leaves out where it is the default -
        /// what it is read for and how long a reading counts - said all the
        /// same, so that saving it sets them.
        /// </summary>
        public JObject ToCompleteJSON()
        {

            var json = ToJSON();

            json["purpose"]        = Settings.Purpose.AsText();
            json["readingTimeout"] = Settings.ReadingTimeout is TimeSpan timeout
                                         ? (Int64) timeout.TotalSeconds
                                         : JValue.CreateNull();

            return json;

        }

        #endregion

        #region (override) ToString()

        public override String ToString()

            => $"{Id}: {Settings}";

        #endregion

    }


    /// <summary>
    /// The "meters" section: the meters this local controller reads, an entry
    /// for each, in the order they are shown - see <see cref="MeterConfiguration"/>.
    /// </summary>
    /// <param name="Meters">The meters.</param>
    public sealed record MetersConfiguration(IReadOnlyList<MeterConfiguration> Meters)
    {

        #region Data

        /// <summary>
        /// The section of the configuration file.
        /// </summary>
        public const String  SectionName  = "meters";

        /// <summary>
        /// The most meters one local controller reads.
        /// </summary>
        public const Int32   MaxMeters    = 32;

        /// <summary>
        /// No meter read.
        /// </summary>
        public static readonly MetersConfiguration  Empty = new ([]);

        #endregion


        #region (static) TryParse(JSON, out Meters, out Error)

        /// <summary>
        /// The section, or the one sentence that says what is wrong with it.
        /// </summary>
        public static Boolean TryParse(JToken                                         JSON,
                                       [NotNullWhen(true)]  out MetersConfiguration?  Meters,
                                       [NotNullWhen(false)] out String?               Error)
        {

            Meters = null;
            Error  = null;

            if (JSON is not JArray entries)
            {
                Error = $"'{SectionName}' must be a list: an entry for each meter this local controller reads.";
                return false;
            }

            if (entries.Count > MaxMeters)
            {
                Error = $"'{SectionName}' has {entries.Count} entries, and a local controller reads {MaxMeters} meters at most.";
                return false;
            }

            var meters = new List<MeterConfiguration>();

            for (var index = 0; index < entries.Count; index++)
            {

                var path = $"{SectionName}[{index}]";

                if (entries[index] is not JObject entry)
                {
                    Error = $"'{path}' must be an object.";
                    return false;
                }

                if (!MeterConfiguration.TryParse(entry, path, out var meter, out Error))
                    return false;

                if (meter is null)
                {
                    Error = $"'{path}' says no 'host' and no 'url', so there is no meter to read; leave the entry out.";
                    return false;
                }

                if (meters.Any(other => String.Equals(other.Id, meter.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    Error = $"'{path}' is the meter '{meter.Id}', which an entry before it is already; a meter's id is the same in any case, as OCPP names it.";
                    return false;
                }

                meters.Add(meter);

            }

            Meters = new MetersConfiguration(meters);
            return true;

        }

        #endregion

        #region MeterOf(Id) / With(Id, Meter)

        /// <summary>
        /// How the meter of the given id is read, where it is - the id in any case.
        /// </summary>
        public MeterConfiguration? MeterOf(String Id)

            => Meters.FirstOrDefault(meter => String.Equals(meter.Id, Id, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The same, with the meter of the given id read as given - or not at
        /// all: where it was, or else at the end.
        /// </summary>
        public MetersConfiguration With(String               Id,
                                        MeterConfiguration?  Meter)
        {

            var meters = Meters.ToList();
            var index  = meters.FindIndex(meter => String.Equals(meter.Id, Id, StringComparison.OrdinalIgnoreCase));

            if (Meter is null)
            {
                if (index >= 0)
                    meters.RemoveAt(index);
            }

            else if (index >= 0)
                meters[index] = Meter;

            else
                meters.Add(Meter);

            return new MetersConfiguration(meters);

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// The section as the file keeps it.
        /// </summary>
        public JArray ToJSON()

            => new (Meters.Select(meter => meter.ToJSON()));

        #endregion

        #region (override) ToString()

        public override String ToString()

            => $"{Meters.Count} meter(s) read";

        #endregion

    }

}
