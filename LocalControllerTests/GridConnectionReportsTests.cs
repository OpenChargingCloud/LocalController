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

using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.PKI;

using cloud.charging.open.protocols.OpenADRv3;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.LocalController.Configuration;
using cloud.charging.open.LocalController.OpenADR;

using OpenADRValueType = cloud.charging.open.protocols.OpenADRv3.ValueType;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// What the grid connection drew, measured by the meters of purpose
    /// "gridConnection", in the reports on the grid operator's events - per
    /// interval, and only where an event's report descriptors ask for it
    /// (white paper "Secure Modbus", section 9.7.3, decision 5).
    /// </summary>
    [TestFixture]
    public class GridConnectionReportsTests
    {

        #region Data

        private const String  VENName  = "lc-netzanschluss";
        private const String  Secret   = "sQ3-the-secret-the-grid-operator-gave";

        private String            pki         = default!;
        private MeterOnTheBench   meter       = default!;
        private String            directory   = default!;
        private FakeVTN           vtn         = default!;
        private LocalController?  controller;

        #endregion

        #region SetUp / TearDown

        [OneTimeSetUp]
        public async Task StartTheMeter()
        {

            pki    = TestControllers.TemporaryDirectory("grid-meter-pki");

            await new ModbusPKI().BuildPKI(pki, "GridMeter02");

            meter  = await MeterOnTheBench.Start(pki, "GridMeter02");

        }

        [OneTimeTearDown]
        public async Task StopTheMeter()
        {

            if (meter is not null)
                await meter.DisposeAsync();

            if (OperatingSystem.IsWindows())
            {

                var theirs = new HashSet<String>(StringComparer.OrdinalIgnoreCase);

                foreach (var fileName in new[] { "ca.crt", "issuing-device-ca.crt", "issuing-clients-ca.crt" })
                    if (File.Exists(Path.Combine(pki, fileName)))
                    {
                        using var authority = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(pki, fileName));
                        theirs.Add(authority.Thumbprint);
                    }

                try
                {
                    using var store = new X509Store(StoreName.CertificateAuthority, StoreLocation.CurrentUser);
                    store.Open(OpenFlags.ReadWrite);
                    foreach (var kept in store.Certificates)
                        if (theirs.Contains(kept.Thumbprint))
                            store.Remove(kept);
                }
                catch
                { }

            }

            TestControllers.Remove(pki);

        }

        [SetUp]
        public async Task StartAVTN()
        {
            directory  = TestControllers.TemporaryDirectory("grid-reports");
            vtn        = await FakeVTN.Started(VENName, Secret);
        }

        [TearDown]
        public async Task StopThem()
        {

            if (controller is not null)
                await controller.DisposeAsync();

            controller = null;

            await vtn.DisposeAsync();

            TestControllers.Remove(directory);

        }

        #endregion

        #region (private) Helpers

        private async Task<LocalController> AController()
        {

            Directory.CreateDirectory(directory);

            File.WriteAllText(Path.Combine(directory, VTNCredentials.DefaultFileName),
                              new JObject(new JProperty("clientSecret", Secret)).ToString());

            var configuration = TestControllers.Offline;

            configuration.Add(OpenADRConfiguration.SectionName, new JObject(
                new JProperty("enabled",    true),
                new JProperty("vtnURL",     vtn.VTNURL),
                new JProperty("clientID",   VENName),
                new JProperty("pollEvery",  3600)
            ));

            controller = await TestPorts.StartedOnFreshPorts(() => TestControllers.New(directory, configuration));

            controller.MeterReadInterval   = TimeSpan.FromMilliseconds(100);
            controller.MeterRetryInterval  = TimeSpan.FromMilliseconds(200);

            return controller;

        }

        private async Task TheGridMeterIsRead(LocalController Controller, String Purpose = "gridConnection")
        {

            using var leaf  = X509Certificate2.CreateFromPemFile(Path.Combine(pki, $"client-{SunSpecRoles.ReadOnly}.crt"),
                                                                 Path.Combine(pki, $"client-{SunSpecRoles.ReadOnly}.key"));

            var chain = new X509Certificate2Collection();
            chain.ImportFromPemFile(Path.Combine(pki, $"client-{SunSpecRoles.ReadOnly}.chain.crt"));

            var bag = new X509Certificate2Collection { leaf };
            foreach (var certificate in chain)
                if (certificate.Thumbprint != leaf.Thumbprint)
                    bag.Add(certificate);

            Assert.That(Controller.Certificates.Import(bag.Export(X509ContentType.Pkcs12)!, CertificateKind.TLSIdentity, null, "meter read-only", out var identity, out var error), Is.True, error);
            Assert.That(Controller.Certificates.Import(File.ReadAllBytes(Path.Combine(pki, "ca.crt")), CertificateKind.TLSRoot, null, "meters' root",
                                                       [ LocalController.MeterCertificateUsage ], out _, out error), Is.True, error);

            var (success, problem, _) = await Controller.UpdateMeterConfiguration(new JObject(
                                                  new JProperty("id",          "grid-1"),
                                                  new JProperty("host",        "127.0.0.1"),
                                                  new JProperty("port",        meter.Port.ToUInt16()),
                                                  new JProperty("identities",  new JObject(new JProperty("read", identity!.Id))),
                                                  new JProperty("purpose",     Purpose)
                                              ));

            Assert.That(success, Is.True, problem);

            await Until(() => Controller.MeterReaderOf("grid-1")?.Reading is not null, "the meter was not read");

        }

        /// <summary>
        /// An event of two intervals of two seconds each, from a moment from
        /// now, asking for the reports given.
        /// </summary>
        private String AnEventAsking(params JObject[] ReportDescriptors)
        {

            var id     = Event_Id.NewRandom;
            var start  = DateTimeOffset.UtcNow.AddSeconds(1);

            var json   = new Event(Object_Id.Parse(FakeVTN.ProgramID),
                                   [ new Interval(Interval_Id.Parse(0), [ new ValuesMap(OpenADRValueType.Parse("IMPORT_CAPACITY_LIMIT"), [ 40.0 ]) ]),
                                     new Interval(Interval_Id.Parse(1), [ new ValuesMap(OpenADRValueType.Parse("IMPORT_CAPACITY_LIMIT"), [ 30.0 ]) ]) ],
                                   Targets:             [ "ven:" + VENName ],
                                   PayloadDescriptors:  [ new EventPayloadDescriptor(PayloadType.Parse("IMPORT_CAPACITY_LIMIT"), UnitType.Parse("KW")) ],
                                   IntervalPeriod:      new IntervalPeriod(start, TimeSpan.FromSeconds(2)),
                                   Id:                  id,
                                   Created:             start,
                                   LastModification:    start).ToJSON();

            json["objectType"]         = "EVENT";
            json["reportDescriptors"]  = new JArray(ReportDescriptors);

            vtn.Add(json);

            return id.ToString();

        }

        private IEnumerable<JObject> MeasuredReportsOn(String EventId)

            => vtn.Reports.Where(report => report.Value<String>("eventID") == EventId &&
                                           (report.Value<String>("reportName") ?? "").StartsWith("Measured at the grid connection"));

        private static async Task Until(Func<Boolean> What, String Failure, Int32 Seconds = 20)
        {
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(Seconds);
            while (!What())
            {
                if (DateTime.UtcNow > until)
                    Assert.Fail(Failure);
                await Task.Delay(50);
            }
        }

        #endregion


        #region WhatTheGridConnectionDrewIsReportedPerIntervalWhereAsked()

        /// <summary>
        /// An event asking for USAGE in Wh and for DEMAND in W gets, once its
        /// last interval is over, a report of each with both intervals,
        /// measured at the grid connection - besides the report on what was
        /// received, which it gets as every event does.
        /// </summary>
        [Test]
        public async Task WhatTheGridConnectionDrewIsReportedPerIntervalWhereAsked()
        {

            var lc = await AController();

            await TheGridMeterIsRead(lc);

            // A minute of the site's load every tenth of a second: an interval
            // of two seconds has energy enough to be more than a rounding.
            using var counting = new CancellationTokenSource();
            var drawing        = Task.Run(async () => {
                                     while (!counting.IsCancellationRequested)
                                     {
                                         meter.Device.Advance(TimeSpan.FromMinutes(1));
                                         try { await Task.Delay(100, counting.Token); } catch (OperationCanceledException) { }
                                     }
                                 });

            var id = AnEventAsking(new JObject(new JProperty("payloadType", "USAGE"),  new JProperty("units", "WH")),
                                   new JObject(new JProperty("payloadType", "DEMAND"), new JProperty("units", "W")));

            Assert.That(await lc.PollOpenADR(), Is.Null);

            await Until(() => MeasuredReportsOn(id).Count() == 2,
                        "no two reports of what the grid connection drew: " + String.Join(" | ", vtn.Reports.Select(report => report.Value<String>("reportName"))));

            counting.Cancel();
            await drawing;

            var usage   = MeasuredReportsOn(id).Single(report => report["payloadDescriptors"]?[0]?.Value<String>("payloadType") == "USAGE");
            var demand  = MeasuredReportsOn(id).Single(report => report["payloadDescriptors"]?[0]?.Value<String>("payloadType") == "DEMAND");

            JArray IntervalsOf(JObject Report)
                => (Report["resources"]?[0]?["intervals"] as JArray)!;

            Assert.Multiple(() => {

                Assert.That(vtn.Reports.Count(report => report.Value<String>("eventID") == id), Is.EqualTo(3), "the report on what was received, and the two measured");

                Assert.That(usage["payloadDescriptors"]?[0]?.Value<String>("readingType"),  Is.EqualTo("DIRECT_READ"));
                Assert.That(usage["payloadDescriptors"]?[0]?.Value<String>("units"),        Is.EqualTo("WH"));
                Assert.That(IntervalsOf(usage).Select(interval => interval.Value<Int32>("id")), Is.EqualTo(new[] { 0, 1 }));
                Assert.That(IntervalsOf(usage).Select(interval => interval["payloads"]?[0]?["values"]?[0]?.Value<Double>() ?? -1),
                            Has.All.GreaterThan(0), "a simulated meter importing drew nothing");

                Assert.That(IntervalsOf(demand).Count,                                     Is.EqualTo(2));
                Assert.That(IntervalsOf(demand)[0]["payloads"]?[0]?.Value<String>("type"), Is.EqualTo("DEMAND"));
                Assert.That(IntervalsOf(demand)[0]["payloads"]?[0]?["values"]?[0]?.Value<Double>(), Is.GreaterThan(0));

            });

        }

        #endregion

        #region NothingMeasuredIsSentUnaskedOrWithoutAGridConnectionMeter()

        /// <summary>
        /// An event that asks for nothing measured, or for a forecast, gets no
        /// measured report; and where the meter is not of the grid connection,
        /// an event that asks gets none either.
        /// </summary>
        [Test]
        public async Task NothingMeasuredIsSentUnaskedOrWithoutAGridConnectionMeter()
        {

            var lc = await AController();

            await TheGridMeterIsRead(lc, Purpose: "generation");

            var unasked   = AnEventAsking();
            var forecast  = AnEventAsking(new JObject(new JProperty("payloadType", "USAGE"), new JProperty("historical", false)));
            var asked     = AnEventAsking(new JObject(new JProperty("payloadType", "USAGE")));

            Assert.That(await lc.PollOpenADR(), Is.Null);

            // Until the last interval of all three is over, and a poll after it.
            await Until(() => lc.MeasuredReports().Count == 0, "the measured reports are still due: " + String.Join(", ", lc.MeasuredReports()));

            Assert.That(await lc.PollOpenADR(), Is.Null);

            Assert.Multiple(() => {
                Assert.That(MeasuredReportsOn(unasked),   Is.Empty);
                Assert.That(MeasuredReportsOn(forecast),  Is.Empty);
                Assert.That(MeasuredReportsOn(asked),     Is.Empty, "a meter of a photovoltaic system is no grid connection");
                Assert.That(vtn.Reports.Select(report => report.Value<String>("eventID")),
                            Is.EquivalentTo(new[] { unasked, forecast, asked }), "the report on what was received, on each");
            });

        }

        #endregion

    }

}
