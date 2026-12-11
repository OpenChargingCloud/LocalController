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
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;
using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.PKI;

using cloud.charging.open.protocols.OCPP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Modbus;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// A SunSpec meter served over Modbus/TLS on a port of this machine, as
    /// the meter at the grid connection point of a site would be.
    /// </summary>
    internal sealed class MeterOnTheBench : IAsyncDisposable
    {

        private readonly ModbusTlsFrontend        frontend;
        private readonly CancellationTokenSource  stopping;
        private readonly Task                     running;
        private readonly SunSpecMeterDevice       device;

        public IPPort              Port    { get; }

        public SunSpecMeterDevice  Device  => device;

        private MeterOnTheBench(SunSpecMeterDevice Device, ModbusTlsFrontend Frontend, CancellationTokenSource Stopping, Task Running, IPPort Port)
        {
            this.device    = Device;
            this.frontend  = Frontend;
            this.stopping  = Stopping;
            this.running   = Running;
            this.Port      = Port;
        }

        public static async Task<MeterOnTheBench> Start(String PKI, String SerialNumber)
        {

            // Not simulated: what it measures stays what it measured at its
            // start, unless a test advances it.
            var device    = new SunSpecMeterDevice(SerialNumber, SunSpecMeterMode.ImportOnly, runSimulation: false);

            var server    = ServerCertificateChain.Load(Path.Combine(PKI, "server.chain.crt"), Path.Combine(PKI, "server.key"));
            var root      = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(PKI, "ca.crt"));

            var frontend  = new ModbusTlsFrontend(
                                new ModbusTlsFrontendOptions(
                                    System.Net.IPAddress.Loopback, IPPort.Zero,
                                    ServerPfxPath:              null,
                                    ServerPfxPassword:          null,
                                    CaCertPath:                 null,
                                    HandshakeTimeout:           TimeSpan.FromSeconds(5),
                                    IdleTimeout:                TimeSpan.FromMinutes(1),
                                    WriteTimeout:               TimeSpan.FromSeconds(5),
                                    ServerCertificateSelector:  _ => server,
                                    ClientTrustAnchors:         () => [ root ]
                                ),
                                new SunSpecBackendFactory(device),
                                new AuthorizationPolicy(device)
                            );

            var stopping  = new CancellationTokenSource();
            var running   = Task.Run(() => frontend.RunAsync(stopping.Token));
            var bound     = await frontend.BoundEndPoint;

            return new MeterOnTheBench(device, frontend, stopping, running, IPPort.Parse((UInt16) bound.Port));

        }

        /// <summary>
        /// Take the PKI of a bench away again: its directory, and on Windows the
        /// CAs the meter's TLS context put into the user's intermediate store.
        /// </summary>
        public static void ForgetThePKI(String PKI)
        {

            // The meter's TLS context puts the CAs of this PKI into the user's
            // intermediate store, as Windows does for a chain it cannot build
            // by itself; a new PKI has new ones, so they are taken out again.
            if (OperatingSystem.IsWindows())
            {

                var theirs = new HashSet<String>(StringComparer.OrdinalIgnoreCase);

                foreach (var fileName in new[] { "ca.crt", "issuing-device-ca.crt", "issuing-clients-ca.crt" })
                    if (File.Exists(Path.Combine(PKI, fileName)))
                    {
                        using var authority = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(PKI, fileName));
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

            TestControllers.Remove(PKI);

        }

        public async ValueTask DisposeAsync()
        {

            stopping.Cancel();

            try { await running; } catch { }

            frontend.Dispose();
            device.Dispose();
            stopping.Dispose();

        }

    }


    /// <summary>
    /// The meters a local controller reads (white paper "Secure Modbus",
    /// section 9.7): an entry of "meters" per meter, by its id, read with the
    /// same code as a charging station reads the meter of an EVSE - and only
    /// to count.
    /// </summary>
    [TestFixture]
    public class MeterTests : ALocalControllerTests
    {

        #region Data

        private String           pki    = default!;
        private MeterOnTheBench  meter  = default!;

        #endregion

        #region The meter on the bench, once for the fixture

        [OneTimeSetUp]
        public async Task StartTheMeter()
        {

            pki    = TestControllers.TemporaryDirectory("meter-pki");

            await new ModbusPKI().BuildPKI(pki, "GridMeter01");

            meter  = await MeterOnTheBench.Start(pki, "GridMeter01");

        }

        [OneTimeTearDown]
        public async Task StopTheMeter()
        {

            if (meter is not null)
                await meter.DisposeAsync();

            MeterOnTheBench.ForgetThePKI(pki);

        }

        [SetUp]
        public void ReadQuickly()
        {
            Controller.MeterReadInterval   = TimeSpan.FromMilliseconds(100);
            Controller.MeterRetryInterval  = TimeSpan.FromMilliseconds(200);
        }

        #endregion

        #region (private) Helpers

        private String ImportIdentity(String Role)
        {

            using var leaf  = X509Certificate2.CreateFromPemFile(Path.Combine(pki, $"client-{Role}.crt"),
                                                                 Path.Combine(pki, $"client-{Role}.key"));

            var chain = new X509Certificate2Collection();
            chain.ImportFromPemFile(Path.Combine(pki, $"client-{Role}.chain.crt"));

            var bag = new X509Certificate2Collection { leaf };

            foreach (var certificate in chain)
                if (certificate.Thumbprint != leaf.Thumbprint)
                    bag.Add(certificate);

            Assert.That(Controller.Certificates.Import(bag.Export(X509ContentType.Pkcs12)!, CertificateKind.TLSIdentity, null, $"meter {Role}", out var entry, out var error),
                        Is.True, error);

            return entry!.Id;

        }

        private void ImportRoot()

            => Assert.That(Controller.Certificates.Import(File.ReadAllBytes(Path.Combine(pki, "ca.crt")), CertificateKind.TLSRoot, null, "meters' root",
                                                          [ LocalController.MeterCertificateUsage ], out _, out var error),
                           Is.True, error);

        private async Task<String> TheGridMeterIsRead(params JProperty[] More)
        {

            var readOnly = ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot();

            var json = new JObject(
                           new JProperty("id",          "grid-1"),
                           new JProperty("host",        "127.0.0.1"),
                           new JProperty("port",        meter.Port.ToUInt16()),
                           new JProperty("identities",  new JObject(new JProperty("read", readOnly))),
                           new JProperty("purpose",     "gridConnection")
                       );

            foreach (var property in More)
                json[property.Name] = property.Value;

            var (success, error, _) = await Controller.UpdateMeterConfiguration(json);

            Assert.That(success, Is.True, error);

            await Until(() => StateOf("grid-1") == "reading", () => "the meter was not read: " + StatusOf("grid-1"));

            return readOnly;

        }

        private JObject? StatusOf(String Id)

            => (Controller.MetersStatusJSON()["meters"] as JArray)!.
                   OfType<JObject>().
                   FirstOrDefault(entry => entry.Value<String>("id") == Id);

        private String? StateOf(String Id)
            => StatusOf(Id)?.Value<String>("state");

        private JArray? MetersInTheFile()

            => JObject.Parse(File.ReadAllText(Controller.ConfigFile.Path))["meters"] as JArray;

        private static ModbusQuery Query(String? Meter, UInt32? EVSE = null)

            => new (EVSE, 3, 40000, 2, null, null, null, null, false, null, "test", Meter);

        private static async Task Until(Func<Boolean> What, Func<String> Failure, Int32 Seconds = 15)
        {
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(Seconds);
            while (!What())
            {
                if (DateTime.UtcNow > until)
                    Assert.Fail(Failure());
                await Task.Delay(25);
            }
        }

        #endregion


        #region A meter is added, read, and kept by its id

        /// <summary>
        /// A meter added by its id is read at once, says what it measures under
        /// its id, and stands in the file under the same id with what it is
        /// read for - and with no identity to write with, as none was given.
        /// </summary>
        [Test]
        public async Task AMeterAddedByItsIdIsReadAndKeptUnderIt()
        {

            await TheGridMeterIsRead();

            var status  = StatusOf("grid-1")!;
            var entry   = MetersInTheFile()!.OfType<JObject>().Single();

            Assert.Multiple(() => {
                Assert.That(status.Properties().First().Name,                Is.EqualTo("id"));
                Assert.That(status["reading"]!.Value<String>("serialNumber"), Is.EqualTo("GridMeter01"));
                Assert.That(status.ContainsKey("evse"),                      Is.False);
                Assert.That(status.ContainsKey("signed"),                    Is.False);
                Assert.That(entry.Value<String>("id"),                       Is.EqualTo("grid-1"));
                Assert.That(entry.Value<String>("purpose"),                  Is.EqualTo("gridConnection"));
                Assert.That(entry["identities"]?["write"],                   Is.Null.Or.Property("Type").EqualTo(JTokenType.Null));
                Assert.That(Controller.MeterSettingsOf("GRID-1"),            Is.Not.Null, "an id is the same in any case");
            });

        }

        /// <summary>
        /// An entry without a host takes the meter out: it is read no more, and
        /// the file has no entry for it.
        /// </summary>
        [Test]
        public async Task AMeterWithoutAHostIsTakenOut()
        {

            await TheGridMeterIsRead();

            var (success, error, _) = await Controller.UpdateMeterConfiguration(new JObject(new JProperty("id", "grid-1")));

            Assert.That(success, Is.True, error);

            await Until(() => StatusOf("grid-1") is null, () => "the meter is still read: " + StatusOf("grid-1"));

            Assert.Multiple(() => {
                Assert.That(MetersInTheFile(),                Is.Empty);
                Assert.That(Controller.MeterReaders,          Is.Empty);
            });

        }

        /// <summary>
        /// A meter is named by an id, and a local controller has no EVSEs: an
        /// entry naming an EVSE, or an id with a dot, is refused.
        /// </summary>
        [TestCase("{ \"id\": \"grid-1\", \"evse\": 1, \"host\": \"127.0.0.1\" }",  "local controller has no EVSEs")]
        [TestCase("{ \"id\": \"grid-1\", \"tariffText\": \"x\", \"host\": \"127.0.0.1\" }", "local controller has no EVSEs")]
        [TestCase("{ \"id\": \"grid.1\", \"host\": \"127.0.0.1\" }",               "a meter's id is")]
        [TestCase("{ \"host\": \"127.0.0.1\" }",                                  "must name the meter")]
        [TestCase("{ \"id\": \"nowhere\" }",                                      "reads no meter 'nowhere'")]
        public async Task WhatIsNoMeterOfALocalControllerIsRefused(String JSON, String Refusal)
        {

            var (success, error, _) = await Controller.UpdateMeterConfiguration(JObject.Parse(JSON));

            Assert.Multiple(() => {
                Assert.That(success,  Is.False);
                Assert.That(error,    Does.Contain(Refusal));
            });

        }

        #endregion

        #region The Device Model has an instance per meter id

        /// <summary>
        /// ModbusTLSClientController has an instance per meter id, made when a
        /// meter is added and taken away when it is taken out; its variables
        /// say how the meter is read, as at a charging station.
        /// </summary>
        [Test]
        public async Task TheDeviceModelHasAnInstancePerMeterId()
        {

            String[] Instances()

                => [.. Controller.Node.GetComponentConfigs("ModbusTLSClientController").
                           Select(component => component.Instance).
                           OfType<String>().
                           Order()];

            OCPPv2_1.GetVariableResult Read(String? Instance, String Variable)

                => OCPPv2_1.DeviceModel.GetVariables(
                       [ new OCPPv2_1.GetVariableData(new OCPPv2_1.Component(Name: "ModbusTLSClientController", Instance: Instance), new OCPPv2_1.Variable(Name: Variable)) ],
                       (name, evse) => Controller.Node.GetComponentConfigs(name, evse)
                   ).Single();

            var before   = Instances();

            await TheGridMeterIsRead();

            var added    = Instances();
            var purpose  = Read("grid-1", "Purpose");

            var (success, error, _) = await Controller.UpdateMeterConfiguration(new JObject(new JProperty("id", "grid-1")));
            Assert.That(success, Is.True, error);

            var after    = Instances();

            Assert.Multiple(() => {
                Assert.That(before,                   Is.Empty);
                Assert.That(added,                    Is.EqualTo(new[] { "grid-1" }));
                Assert.That(purpose.AttributeStatus,  Is.EqualTo(OCPPv2_1.GetVariableStatus.Accepted), purpose.AttributeStatusInfo?.AdditionalInfo);
                Assert.That(purpose.AttributeValue,   Is.EqualTo("GridConnection"), "as an OCPP option, as at a station");
                Assert.That(after,                    Is.Empty);
            });

        }

        #endregion

        #region QueryModbus names a meter by its id only

        /// <summary>
        /// QueryModbus at a local controller names the meter by its id, in any
        /// case; an EVSE, or an id it does not read, is refused.
        /// </summary>
        [Test]
        public async Task QueryModbusNamesAMeterByItsIdOnly()
        {

            await TheGridMeterIsRead();

            var byId     = await Controller.QueryModbusAsync(Query("GRID-1"));
            var byEVSE   = await Controller.QueryModbusAsync(Query(null, 1));
            var unknown  = await Controller.QueryModbusAsync(Query("pv-1"));

            Assert.Multiple(() => {
                Assert.That(byId.RejectedWith,     Is.Null,                                  byId.Error);
                Assert.That(byId.Outcome,          Is.EqualTo("Answered"),                   byId.Error);
                Assert.That(byId.Registers,        Is.EqualTo(new UInt16[] { 0x5375, 0x6E53 }), "not \"SunS\"");
                Assert.That(byEVSE.RejectedWith,   Is.EqualTo(ModbusQueryRefusals.UnknownEVSE));
                Assert.That(unknown.RejectedWith,  Is.EqualTo(ModbusQueryRefusals.NoMeter));
                Assert.That(unknown.Error,         Does.Contain("grid-1"));
            });

        }

        #endregion

        #region Over the JSON API

        /// <summary>
        /// The page's routes: a meter saved, its configuration and its state
        /// by its id, and one Modbus request asked of it.
        /// </summary>
        [Test]
        public async Task ThePagesRoutesSpeakOfMetersByTheirIds()
        {

            var readOnly  = ImportIdentity(SunSpecRoles.ReadOnly);
            ImportRoot();

            using var http = await SignedIn();

            var saved     = await http.PutAsync("api/v1/configuration/meters",
                                                JSONBody(new JProperty("id",          "grid-1"),
                                                         new JProperty("host",        "127.0.0.1"),
                                                         new JProperty("port",        meter.Port.ToUInt16()),
                                                         new JProperty("identities",  new JObject(new JProperty("read", readOnly)))));

            Assert.That(saved.StatusCode, Is.EqualTo(HttpStatusCode.OK), await saved.Content.ReadAsStringAsync());

            await Until(() => StateOf("grid-1") == "reading", () => "the meter was not read: " + StatusOf("grid-1"));

            var configuration  = await GetJSON(http, "api/v1/configuration/meters");
            var status         = await GetJSON(http, "api/v1/status/meters");
            var asked          = await http.PostAsync("api/v1/meters/modbus",
                                                      JSONBody(new JProperty("meter",     "grid-1"),
                                                               new JProperty("function",  3),
                                                               new JProperty("address",   40000),
                                                               new JProperty("count",     2),
                                                               new JProperty("timeout",   5)));
            var answer         = JObject.Parse(await asked.Content.ReadAsStringAsync());

            Assert.Multiple(() => {
                Assert.That(configuration["meters"]![0]!.Value<String>("id"),  Is.EqualTo("grid-1"));
                Assert.That(configuration["meters"]![0]!.Value<String>("purpose"), Is.EqualTo("other"));
                Assert.That(configuration["defaults"]?.Value<Int32>("port"),   Is.EqualTo(802));
                Assert.That(status["meters"]![0]!.Value<String>("id"),         Is.EqualTo("grid-1"));
                Assert.That(asked.StatusCode,                                  Is.EqualTo(HttpStatusCode.OK), answer.ToString());
                Assert.That(answer.Value<String>("outcome"),                   Is.EqualTo("Answered"), answer.ToString());
            });

        }

        #endregion

    }


    /// <summary>
    /// The meters of the configuration file are read from the start.
    /// </summary>
    [TestFixture]
    public class MetersFromTheFileTests : ALocalControllerTests
    {

        protected override JObject Configuration
        {
            get
            {
                var configuration = (JObject) TestControllers.Offline.DeepClone();
                configuration["meters"] = new JArray(
                                              new JObject(
                                                  new JProperty("id",       "grid-1"),
                                                  new JProperty("host",     "127.0.0.1"),
                                                  new JProperty("port",     9),
                                                  new JProperty("purpose",  "gridConnection")
                                              ),
                                              new JObject(
                                                  new JProperty("id",       "pv-1"),
                                                  new JProperty("url",      "mbaps://127.0.0.1:9"),
                                                  new JProperty("purpose",  "generation")
                                              )
                                          );
                return configuration;
            }
        }

        /// <summary>
        /// Both meters of the file are to be read - and say so, though nobody
        /// answers on their port - by their ids, in the file's order.
        /// </summary>
        [Test]
        public void TheMetersOfTheFileAreReadFromTheStart()

            => Assert.Multiple(() => {
                   Assert.That(Controller.MetersFile.Meters.Select(meter => meter.Id),              Is.EqualTo(new[] { "grid-1", "pv-1" }));
                   Assert.That(Controller.MetersFile.Meters[1].Settings.Purpose,                   Is.EqualTo(MeterPurpose.Generation));
                   Assert.That((Controller.MetersStatusJSON()["meters"] as JArray)!.Select(meter => meter.Value<String>("id")),
                                                                                                   Is.EqualTo(new[] { "grid-1", "pv-1" }));
                   Assert.That(Controller.MeterReaders.Keys,                                       Is.EquivalentTo(new[] { "grid-1", "pv-1" }));
               });

        /// <summary>
        /// Two entries of one id are refused, in any case.
        /// </summary>
        [Test]
        public void TwoEntriesOfOneIdAreRefused()
        {

            var json = JArray.Parse("[ { \"id\": \"grid-1\", \"host\": \"a\" }, { \"id\": \"GRID-1\", \"host\": \"b\" } ]");

            Assert.Multiple(() => {
                Assert.That(cloud.charging.open.LocalController.Configuration.MetersConfiguration.TryParse(json, out _, out var error), Is.False);
                Assert.That(error, Does.Contain("an entry before it is already"));
            });

        }

    }

}
