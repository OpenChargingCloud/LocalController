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

using System.Net;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.LocalController.Configuration;
using cloud.charging.open.LocalController.OpenADR;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// This local controller as a VEN of a VTN nobody here wrote: openleadr-rs,
    /// the reference implementation of OpenADR 3.1.
    /// </summary>
    /// <remarks>
    /// Ignored unless OPENLEADR_VTN_URL says where one is; how to start one is
    /// in interop/openleadr-rs/README.md.
    /// </remarks>
    [Category("OpenLEADR")]
    public class OpenLEADRTests
    {

        #region Data

        private const String  Import  = GridLimit.ImportCapacityLimit;
        private const String  Export  = GridLimit.ExportCapacityLimit;

        // Letters and digits only; see TheSecretIsNotFormDecoded.
        private const String  Secret  = "aSecretOfLettersAndDigits42";

        private String            directory  = default!;
        private String            venName    = default!;
        private OpenLEADRVTN      vtn        = default!;
        private LocalController?  controller;

        /// <summary>
        /// The target the grid operator granted this VEN.
        /// </summary>
        private String Mine
            => "ven_" + venName;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task SignInAtTheVTN()
        {

            controller  = null;
            directory   = TestControllers.TemporaryDirectory("openleadr");
            venName     = $"lc-{Guid.NewGuid().ToString("N")[..12]}";
            vtn         = await OpenLEADRVTN.SignedIn();

            await vtn.AddVEN(venName, Secret, Mine);

        }

        [TearDown]
        public async Task StopThem()
        {

            if (controller is not null)
                await controller.DisposeAsync();

            // Null where the set-up ignored the test.
            if (vtn is not null)
            {
                await vtn.CleanUp();
                vtn.Dispose();
            }

            vtn = null!;

            TestControllers.Remove(directory);

        }

        #endregion

        #region (private) AController(Secret = Secret)

        /// <summary>
        /// A local controller that asks the VTN at its start, and then only when
        /// a test asks it to.
        /// </summary>
        private async Task<LocalController> AController(String Secret = OpenLEADRTests.Secret)
        {

            Directory.CreateDirectory(directory);

            File.WriteAllText(Path.Combine(directory, VTNCredentials.DefaultFileName),
                              new JObject(new JProperty("clientSecret", Secret)).ToString());

            var configuration = TestControllers.Offline;

            configuration.Add(OpenADRConfiguration.SectionName, new JObject(
                new JProperty("enabled",    true),
                new JProperty("vtnURL",     vtn.VTNURL),
                new JProperty("clientID",   venName),
                new JProperty("pollEvery",  3600)
            ));

            controller = await TestPorts.StartedOnFreshPorts(() => TestControllers.New(directory, configuration));

            return controller;

        }

        private static IEnumerable<String> EventsOf(LocalController Controller)
            => Controller.GridLimits.Select(limit => limit.EventId.ToString()).Distinct();

        #endregion


        #region SignsInWhereTheVTNSays()

        /// <summary>
        /// The token URL is the one the VTN names, and its token is taken - and a
        /// wrong secret is refused, in the VTN's words.
        /// </summary>
        [Test]
        public async Task SignsInWhereTheVTNSays()
        {

            var lc       = await AController(Secret: "notTheSecret");
            var problem  = await lc.PollOpenADR();

            Assert.Multiple(() => {
                Assert.That(problem,             Does.Contain("invalid_client"));
                Assert.That(lc.OpenADRSignedIn,  Is.False);
            });

            Assert.That(lc.OpenADRLogin.TrySetSecret(Secret, out var error), Is.True, error);
            await lc.RestartOpenADR();

            Assert.That(await lc.PollOpenADR(), Is.Null);

            Assert.Multiple(() => {
                Assert.That(lc.OpenADRSignedIn,        Is.True);
                Assert.That(lc.OpenADRToken.TokenURL,  Is.EqualTo(new Uri(vtn.VTNURL + "auth/token")));
                Assert.That(lc.OpenADRToken.Expires,   Is.GreaterThan(DateTimeOffset.UtcNow));
            });

        }

        #endregion

        #region ReadsTheLimitsMeantForItAlone()

        /// <summary>
        /// The limits targeted at this VEN are read, the lowest in force holds,
        /// and one targeted at another VEN is not seen.
        /// </summary>
        [Test]
        public async Task ReadsTheLimitsMeantForItAlone()
        {

            var now      = DateTimeOffset.UtcNow;
            var hour     = TimeSpan.FromHours(1);

            var import44 = await vtn.Create("events", vtn.Limit(Import, 44, now.AddMinutes(-5), hour, Mine, "Engpass Nord"));
            var import30 = await vtn.Create("events", vtn.Limit(Import, 30, now.AddMinutes(-1), hour, Mine));
            var later    = await vtn.Create("events", vtn.Limit(Import, 10, now.AddHours(2),    hour, Mine));
            var export   = await vtn.Create("events", vtn.Limit(Export,  0, now.AddMinutes(-5), hour, Mine));
            var foreign  = await vtn.Create("events", vtn.Limit(Import,  1, now.AddMinutes(-5), hour, "ven_somebody-else"));

            var lc       = await AController();

            Assert.That(await lc.PollOpenADR(), Is.Null);

            Assert.Multiple(() => {
                Assert.That(EventsOf(lc),           Is.EquivalentTo(new[] { import44, import30, later, export }));
                Assert.That(EventsOf(lc),           Has.None.EqualTo(foreign));
                Assert.That(lc.ImportLimitNow?.KW,  Is.EqualTo(30));
                Assert.That(lc.ExportLimitNow?.KW,  Is.EqualTo(0));
            });

            var first = lc.GridLimits.Single(limit => limit.EventId.ToString() == import44);

            Assert.Multiple(() => {
                Assert.That(first.EventName,          Is.EqualTo("Engpass Nord"));
                Assert.That(first.End - first.Start,  Is.EqualTo(hour));
                Assert.That(first.Start,              Is.EqualTo(now.AddMinutes(-5)).Within(TimeSpan.FromSeconds(1)));
            });

        }

        #endregion

        #region ReadsEveryIntervalInItsUnit()

        /// <summary>
        /// Several intervals, one after the other, given in W, of an event with
        /// a priority that asks for a report.
        /// </summary>
        [Test]
        public async Task ReadsEveryIntervalInItsUnit()
        {

            var now    = DateTimeOffset.UtcNow;
            var limit  = vtn.Limit(Import, 0, now.AddMinutes(-5), TimeSpan.FromMinutes(15), Mine);

            limit["payloadDescriptors"]![0]!["units"]  = "W";
            limit["priority"]                          = 0;
            limit["reportDescriptors"]                 = new JArray(new JObject(new JProperty("payloadType", "USAGE"), new JProperty("units", "KWH")));
            limit["intervals"]                         = new JArray(OpenLEADRVTN.Interval(0, Import, 50000),
                                                                    OpenLEADRVTN.Interval(1, Import, 25000.5),
                                                                    OpenLEADRVTN.Interval(2, Import, 0));

            await vtn.Create("events", limit);

            var lc     = await AController();

            Assert.That(await lc.PollOpenADR(), Is.Null);

            var limits = lc.GridLimits.OrderBy(limit => limit.Interval).ToArray();

            Assert.That(limits.Select(limit => limit.KW), Is.EqualTo(new[] { 50, 25.0005, 0 }));

            Assert.Multiple(() => {
                Assert.That(limits[1].Start,       Is.EqualTo(limits[0].End));
                Assert.That(limits[2].Start,       Is.EqualTo(limits[1].End));
                Assert.That(limits[0].Priority,    Is.EqualTo(0));
                Assert.That(lc.ImportLimitNow?.KW, Is.EqualTo(50));
            });

        }

        #endregion

        #region ReportsOnAnEventOnceEvenAfterARestart()

        /// <summary>
        /// The VTN takes the report, and the grid operator reads in it what this
        /// controller took from the event - once, however often it asks, and
        /// after a restart, too.
        /// </summary>
        [Test]
        public async Task ReportsOnAnEventOnceEvenAfterARestart()
        {

            var id = await vtn.Create("events", vtn.Limit(Import, 11, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromHours(1), Mine));

            var lc = await AController();

            Assert.That(await lc.PollOpenADR(), Is.Null);
            Assert.That(await lc.PollOpenADR(), Is.Null);

            await lc.DisposeAsync();
            controller = null;

            lc = await AController();

            Assert.That(await lc.PollOpenADR(), Is.Null);

            var reports = await vtn.ReportsOn(id);

            Assert.That(reports, Has.Count.EqualTo(1));

            var payload = reports[0]["resources"]?[0]?["intervals"]?[0]?["payloads"]?[0];

            Assert.Multiple(() => {
                Assert.That(reports[0].Value<String>("clientID"),      Is.EqualTo(venName));
                Assert.That(reports[0].Value<String>("clientName"),    Is.EqualTo(venName));
                Assert.That(payload?.Value<String>("type"),            Is.EqualTo(Import));
                Assert.That(payload?["values"]?[0]?.Value<Double>(),   Is.EqualTo(11));
            });

        }

        #endregion

        #region AChangedLimitIsTakenAndAWithdrawnOneIsGone()

        [Test]
        public async Task AChangedLimitIsTakenAndAWithdrawnOneIsGone()
        {

            var start  = DateTimeOffset.UtcNow.AddMinutes(-1);
            var id     = await vtn.Create("events", vtn.Limit(Import, 40, start, TimeSpan.FromHours(1), Mine));

            var lc     = await AController();

            Assert.That(await lc.PollOpenADR(), Is.Null);
            Assert.That(lc.ImportLimitNow?.KW, Is.EqualTo(40));

            await vtn.Update($"events/{id}", vtn.Limit(Import, 4, start, TimeSpan.FromHours(1), Mine));

            Assert.That(await lc.PollOpenADR(), Is.Null);
            Assert.That(lc.ImportLimitNow?.KW, Is.EqualTo(4));

            await vtn.Withdraw(id);

            Assert.That(await lc.PollOpenADR(), Is.Null);
            Assert.That(lc.GridLimits, Is.Empty);

        }

        #endregion

        #region ReadsMoreThanOnePage()

        /// <summary>
        /// More events than a page has, which this VTN refuses to make longer
        /// than fifty.
        /// </summary>
        [Test]
        public async Task ReadsMoreThanOnePage()
        {

            var start  = DateTimeOffset.UtcNow.AddMinutes(-1);
            var ids    = new List<String>();

            for (var i = 0; i < VENClient.PageSize + 5; i++)
                ids.Add(await vtn.Create("events", vtn.Limit(Import, 100 + i, start, TimeSpan.FromHours(1), Mine)));

            var lc     = await AController();

            Assert.That(await lc.PollOpenADR(), Is.Null);
            Assert.That(EventsOf(lc), Is.EquivalentTo(ids));

        }

        #endregion


        // Where openleadr-rs is not as the specification has it. Each test says
        // what it does today, so that the day it changes is noticed; what each
        // means for a grid operator is in interop/openleadr-rs/README.md.

        #region ListsEventsThatAreOver()

        /// <summary>
        /// It does not know "?active=true", and lists an event that is over. This
        /// controller reads it - it reports on it - and does not take its limit
        /// for one that holds.
        /// </summary>
        [Test]
        public async Task ListsEventsThatAreOver()
        {

            var id = await vtn.Create("events", vtn.Limit(Import, 5, DateTimeOffset.UtcNow.AddDays(-7), TimeSpan.FromHours(1), Mine));

            var (_, listed) = await vtn.Send(HttpMethod.Get, $"events?active=true&programID={vtn.ProgramID}");

            var lc = await AController();

            Assert.That(await lc.PollOpenADR(), Is.Null);

            var reports = await vtn.ReportsOn(id);

            Assert.Multiple(() => {
                Assert.That(reports,                                           Has.Count.EqualTo(1), "the event was not read at all");
                Assert.That(listed?.Select(json => json.Value<String>("id")),  Is.EqualTo(new[] { id }), "openleadr-rs knows ?active=true now");
                Assert.That(lc.GridLimits,                                     Is.Empty);
                Assert.That(lc.ImportLimitNow,                                 Is.Null);
            });

        }

        #endregion

        #region KeepsAnEventThatWasReportedOn()

        /// <summary>
        /// It does not delete an event there is a report on, but answers 409. This
        /// controller reports on every event as soon as it reads it, so that a
        /// grid operator has to delete its report before it can withdraw a limit.
        /// </summary>
        [Test]
        public async Task KeepsAnEventThatWasReportedOn()
        {

            var id           = await vtn.Create("events", vtn.Limit(Import, 5, DateTimeOffset.UtcNow.AddMinutes(-1), TimeSpan.FromHours(1), Mine));
            var lc           = await AController();

            Assert.That(await lc.PollOpenADR(), Is.Null);
            Assert.That(await vtn.ReportsOn(id), Has.Count.EqualTo(1));

            var (status, _)  = await vtn.Send(HttpMethod.Delete, $"events/{id}");

            Assert.That(status, Is.EqualTo(HttpStatusCode.Conflict), "openleadr-rs deletes an event with a report on it now");

        }

        #endregion

        #region LeavesOutTheObjectTypeOfAPayloadDescriptor()

        /// <summary>
        /// It answers the payload descriptors of an event without the objectType
        /// the specification requires, and was given. That such an event is read
        /// all the same is what every other test here rests on.
        /// </summary>
        [Test]
        public async Task LeavesOutTheObjectTypeOfAPayloadDescriptor()
        {

            var id              = await vtn.Create("events", vtn.Limit(Import, 5, DateTimeOffset.UtcNow, TimeSpan.FromHours(1), Mine));
            var (_, gridEvent)  = await vtn.Send(HttpMethod.Get, $"events/{id}");

            Assert.Multiple(() => {
                Assert.That(gridEvent?["payloadDescriptors"]?[0]?.Value<String>("payloadType"),  Is.EqualTo(Import));
                Assert.That(gridEvent?["payloadDescriptors"]?[0]?["objectType"],                 Is.Null, "openleadr-rs says the objectType now");
            });

        }

        #endregion

        #region RefusesATargetWithAColon()

        /// <summary>
        /// A target is any text of 1 to 128 characters, and here only letters,
        /// digits, "_" and "-": the targets our own VTN grants, "ven:...", cannot
        /// be used here.
        /// </summary>
        [Test]
        public async Task RefusesATargetWithAColon()
        {

            var (status, _) = await vtn.Send(HttpMethod.Post, "events",
                                             vtn.Limit(Import, 5, DateTimeOffset.UtcNow, TimeSpan.FromHours(1), "ven:" + venName));

            Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), "openleadr-rs takes a target with a colon now");

        }

        #endregion

        #region TheSecretIsNotFormDecoded()

        /// <summary>
        /// A client secret in HTTP Basic is form-encoded first (RFC 6749, 2.3.1),
        /// as this controller does. This VTN takes it as it comes, so a secret
        /// with anything but letters, digits, "-", ".", "_" and "~" in it does
        /// not sign in.
        /// </summary>
        [Test]
        public async Task TheSecretIsNotFormDecoded()
        {

            const String special = "with+and/and=";

            venName += "-special";
            await vtn.AddVEN(venName, special, Mine);

            var lc           = await AController(Secret: special);
            var problem      = await lc.PollOpenADR();
            var (asItIs, _)  = await vtn.Token(venName, special);

            Assert.Multiple(() => {
                Assert.That(asItIs,   Is.EqualTo(HttpStatusCode.OK));
                Assert.That(problem,  Does.Contain("invalid_client"), "openleadr-rs decodes the secret now");
            });

        }

        #endregion

    }

}
