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

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.Modbus;

using cloud.charging.open.LocalController.Configuration;

#endregion

namespace cloud.charging.open.LocalController
{

    /// <summary>
    /// The meters this local controller reads (white paper "Secure Modbus",
    /// section 9.7): the meter at the grid connection point of the site, a
    /// photovoltaic system or storage behind it, a sub-meter of a group of
    /// stations - each named by an id, "grid-1", and read only to count.
    /// </summary>
    /// <remarks>
    /// <para>
    /// They are read as every node reads its meters (WWCPNode.NodeMeters.cs in
    /// WWCP_Node): where, whom they are believed to be and whom this controller
    /// is to them is said as a charging station says it of the meter of an
    /// EVSE, under the same names; what a pin learned on first use, or a
    /// change of it by hand, comes to is the same, and so is ModbusTLSClientController
    /// with an instance per meter id, the keys of OCPP 1.6 and QueryModbus,
    /// which names a meter here by its id only (OCPPServingNode.MeterComponents.cs
    /// and OCPPServingNode.MeterQueries.cs in WWCP_OCPP_Node).
    /// </para>
    /// <para>
    /// A local controller writes nothing to its meters by itself: a meter has
    /// no identity to write with unless one is configured (section 9.7.3,
    /// decision 8). What its "gridConnection" meters measure goes into the
    /// reports on the grid operator's events where they ask for it - see
    /// LocalController.OpenADR.cs.
    /// </para>
    /// </remarks>
    public partial class LocalController
    {

        #region Data

        private MetersConfiguration  metersFile  = MetersConfiguration.Empty;
        private ITimer?              meterWatch;
        private Boolean              metersAreRead;

        #endregion

        #region Properties

        /// <summary>
        /// How each meter is configured to be read.
        /// </summary>
        public MetersConfiguration MetersFile
            => metersFile;

        #endregion


        #region What the controller says of its meters (WWCPNode.NodeMeters.cs)

        /// <summary>
        /// The meters of the section "meters", in its order.
        /// </summary>
        protected override IReadOnlyList<(String Id, MeterSettings Settings)> ConfiguredMeters()

            => [.. metersFile.Meters.Select(meter => (meter.Id, meter.Settings))];

        protected override String AboutMeter(String Id)
            => $"Meter '{Id}'";

        protected override String TheMeter(String Id)
            => $"the meter '{Id}'";

        /// <summary>
        /// A pin learned on first use goes into the meter's entry of the
        /// "meters" section, as a pin somebody typed would.
        /// </summary>
        protected override Boolean TryKeepMeterPins(String       Id,
                                                    ServerPins   Pins,
                                                    out String?  Error)
        {

            if (metersFile.MeterOf(Id) is not MeterConfiguration meter)
            {
                Error = $"This local controller reads no meter '{Id}'.";
                return false;
            }

            var changed = metersFile.With(Id, meter with { Settings = meter.Settings with { Pins = Pins } });

            if (!ConfigFile.TryReplaceSection(MetersConfiguration.SectionName, changed.ToJSON(), out Error))
                return false;

            metersFile = changed;
            return true;

        }

        /// <summary>
        /// A meter as a CSMS set it is saved as the page saves its entry,
        /// saying what it is read for and how long a reading counts, so that
        /// they are set.
        /// </summary>
        protected override Task<(Boolean Success, String? Error, Boolean NotSaved)> SaveMeterSettingsAsync(String             Id,
                                                                                                          MeterSettings?     Settings,
                                                                                                          String             Origin,
                                                                                                          CancellationToken  CancellationToken)

            => UpdateMeterConfiguration(Settings is null
                                            ? new JObject(new JProperty("id", Id))
                                            : new MeterConfiguration(Id, Settings).ToCompleteJSON(),
                                        CancellationToken,
                                        Origin);

        #endregion


        #region MetersConfigurationJSON()

        /// <summary>
        /// How each meter is read - where, whom it is believed to be and what
        /// it was last believed with, whom this controller is to it to read and
        /// to write, what it is read for and how long its reading counts - and
        /// the identities of the store it can be shown.
        /// </summary>
        public JObject MetersConfigurationJSON()

            => new (
                   new JProperty("meters",      new JArray(metersFile.Meters.Select(meter => {

                                                    var json = MeterEntryJSON(meter.Settings);

                                                    json.AddFirst(new JProperty("id", meter.Id));

                                                    return json;

                                                }))),
                   new JProperty("identities",  MeterIdentitiesJSON()),
                   new JProperty("usage",       MeterCertificateUsage),
                   new JProperty("defaults",    MeterDefaultsJSON()),
                   new JProperty("maxMeters",   MetersConfiguration.MaxMeters),
                   new JProperty("running",     metersAreRead),
                   new JProperty("file",        ConfigFile.Path)
               );

        #endregion

        #region UpdateMeterConfiguration(JSON, CancellationToken = default, Origin = null)

        /// <summary>
        /// Add a meter, change how one is read, or stop reading one - {"id":
        /// "grid-1", "host": …, "port": …, "unit": …, "identities": { "read":
        /// …, "write": … }, "purpose": …, "readingTimeout": …, and what its
        /// certificate is held to} - and put it into effect at once; an entry
        /// without a host or a URL reads the meter nowhere, and takes it out.
        /// </summary>
        /// <remarks>
        /// What its certificate is held to is taken as a page saved it - see
        /// <see cref="ServerPins.TryAfterAPageSaved"/>: a pin learned while the
        /// page was open stays, unless the page took away what it showed. The
        /// meter is read anew where it is read another way now; the other
        /// meters are not touched.
        /// </remarks>
        /// <param name="Origin">Who made the change - see ChangeOrigin -, or null where nobody said. A change of what the meter's certificate is held to that a CSMS did not make itself is told to it as ReconfigurationOfSecurityParameters (white paper "Secure Modbus", section 9.1).</param>
        /// <returns>Whether it was changed; why not; and whether that was the configuration file's doing.</returns>
        public async Task<(Boolean Success, String? Error, Boolean NotSaved)> UpdateMeterConfiguration(JObject            JSON,
                                                                                                       CancellationToken  CancellationToken   = default,
                                                                                                       String?            Origin              = null)
        {

            var path = MetersConfiguration.SectionName;

            if (!MeterConfiguration.TryParse(JSON, path, out var sent, out var error))
                return (false, error, false);

            MeterConfiguration.TryReadId(JSON, path, out var id, out _);

            if (!TryCheckMeterEntry(JSON, path, sent?.Settings, out var shown, out var hasShown, out error))
                return (false, error, false);

            Boolean added;
            Boolean removed;

            await reconfigureLock.WaitAsync(CancellationToken);

            try
            {

                if (!ConfigFile.TryLoadDocument(out var document, out error))
                    return (false, error, true);

                var inTheFile = MetersConfiguration.Empty;

                if (document[MetersConfiguration.SectionName] is JToken section && section.Type != JTokenType.Null &&
                    !MetersConfiguration.TryParse(section, out inTheFile, out error))
                    return (false, error, true);

                var before = inTheFile.MeterOf(id!);

                if (sent is null && before is null)
                    return (false, $"This local controller reads no meter '{id}', so there is none to stop reading.", false);

                if (sent is not null && before is null && inTheFile.Meters.Count >= MetersConfiguration.MaxMeters)
                    return (false, $"This local controller reads {MetersConfiguration.MaxMeters} meters already, and no more.", false);

                if (!TryMeterSettingsAfterASave(JSON, path, sent?.Settings, before?.Settings, hasShown, shown, out var settings, out error))
                    return (false, error, false);

                // The id as it was first written, in its case.
                var meterId  = before?.Id ?? id!;
                var changed  = settings is null ? null : new MeterConfiguration(meterId, settings);
                var file     = inTheFile.With(meterId, changed);

                if (!ConfigFile.TryReplaceSection(MetersConfiguration.SectionName, file.ToJSON(), out error))
                    return (false, error, true);

                // What the meter saved is held to now is the change of whoever
                // saved it; what another one is held to now was changed by hand
                // in the file, which this save takes over - see
                // WWCPNode.MeterPinChanges.cs in WWCP_Node.
                MetersConfigured(() => metersFile = file,
                                 changedMeter => String.Equals(changedMeter, meterId, StringComparison.OrdinalIgnoreCase)
                                                     ? Origin
                                                     : ChangeOrigin.File);

                added    = before is null;
                removed  = changed is null;

                Log.Notice(changed is null
                               ? $"{AboutMeter(meterId)} is read nowhere now."
                               : $"{AboutMeter(meterId)} is read as {changed.Settings} now.",
                           "meter", "config");

            }
            finally
            {
                reconfigureLock.Release();
            }

            await FollowTheMeters();

            // A meter that is new, or gone, is an instance of
            // ModbusTLSClientController more, or less.
            if (added || removed)
                AttachTheMeterComponents(lc01);

            return (true, null, false);

        }

        #endregion


        #region (private) StartReadingTheMeters() / StopReadingTheMeters()

        /// <summary>
        /// Begin reading every meter, each in a loop of its own, and tell who
        /// follows them what they measure once a second.
        /// </summary>
        private void StartReadingTheMeters()
        {

            StartMeters();

            metersAreRead  = true;

            // And what the grid connection draws, into the intervals of the
            // grid operator's events that ask for it; see
            // LocalController.OpenADRMeasured.cs.
            meterWatch     = TimeProvider.CreateTimer(_ => {
                                                          ReportMeterChanges();
                                                          NoteTheGridConnection();
                                                      },
                                                      null,
                                                      TimeSpan.FromSeconds(1),
                                                      TimeSpan.FromSeconds(1));

        }

        /// <summary>
        /// Stop reading every meter.
        /// </summary>
        private async Task StopReadingTheMeters()
        {

            meterWatch?.Dispose();
            meterWatch     = null;

            metersAreRead  = false;

            await EndTheMeters();

        }

        #endregion

    }

}
