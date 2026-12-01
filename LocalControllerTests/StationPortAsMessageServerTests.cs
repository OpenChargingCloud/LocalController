/*
 * Copyright (c) 2014-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of WWCP LocalController <https://github.com/OpenChargingCloud/LocalController>
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using cloud.charging.open.protocols.OCPP.Node.Serving;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Connections;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// The station port is a message server of OCPP, kept by the node
    /// (Node-Connections-Concept.md, round 1): a server per version behind one
    /// port, the door, the TLS of the port and the changes while it runs are
    /// the InboundServer's - and what the section says reaches it.
    /// </summary>
    public class StationPortAsMessageServerTests : ALocalControllerTests
    {

        #region (override) Configuration

        /// <summary>
        /// A controller whose station port listens, unencrypted.
        /// </summary>
        protected override JObject Configuration

            => new (

                   new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),

                   new JProperty("webSocketServer", new JObject(
                       new JProperty("enabled",               true),
                       new JProperty("address",               "127.0.0.1"),
                       new JProperty("port",                  TestPorts.Free().ToUInt16()),
                       new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                       new JProperty("maxConnections",        50)
                   ))

               );

        #endregion


        #region TheStationPort_IsAMessageServerOfOCPP()

        /// <summary>
        /// The station port is a message server of OCPP: its server of OCPP 2.1
        /// is the one that listens, its stores are the controller's, and it runs
        /// as the controller says it does.
        /// </summary>
        [Test]
        public void TheStationPort_IsAMessageServerOfOCPP()
        {

            var port = Controller.StationPort;

            Assert.That(port, Is.Not.Null, "The controller has no station port.");

            Assert.Multiple(() => {

                Assert.That(port!.Use,                          Is.EqualTo(ConnectionUse.OCPP));
                Assert.That(port.Running,                       Is.True);
                Assert.That(port.Running,                       Is.EqualTo(Controller.OCPPServerRunning));
                Assert.That(port.ServerOf("2.1"),               Is.SameAs(Controller.StationServer));
                Assert.That(port.ServerOf("1.6"),               Is.Null, "A local controller speaks OCPP 2.1 alone.");
                Assert.That(port.Logins,                        Is.SameAs(Controller.WebSocketLogins));
                Assert.That(port.ClientTrust,                   Is.SameAs(Controller.ClientTrust));
                Assert.That(port.SignIns,                       Is.SameAs(Controller.StationSignIns));
                Assert.That(port.Settings.MaxConnections,       Is.EqualTo(50));

            });

        }

        #endregion

        #region AChangeOfTheSection_ReachesTheStationPort()

        /// <summary>
        /// What the section is changed to reaches the station port: what is
        /// asked at every sign-in at once, what is decided when the port is
        /// opened at the next start - and said so.
        /// </summary>
        [Test]
        public void AChangeOfTheSection_ReachesTheStationPort()
        {

            var changed = Controller.TryUpdateOCPPServerConfiguration(
                              new JObject(
                                  new JProperty("maxConnections", 7),
                                  new JProperty("logging",        new JObject(new JProperty("authentication", false)))
                              ),
                              out var error
                          );

            Assert.That(changed, Is.True, error);

            var port = Controller.StationPort!;

            Assert.Multiple(() => {

                Assert.That(port.Settings.Logging?.Authentication,  Is.False, "The logging of the sign-ins did not reach the station port.");
                Assert.That(port.Configured.MaxConnections,         Is.EqualTo(7));
                Assert.That(port.Settings.MaxConnections,           Is.EqualTo(50), "The most connections are decided when the port is opened.");

                Assert.That(Controller.OCPPServerConfigurationJSON()["state"]?["waitingForARestart"]?.Values<String>(),
                            Has.Member("maxConnections"));

            });

        }

        #endregion

        #region UnencryptedByChoice_IsSaid()

        /// <summary>
        /// A station port that has a certificate to present, and is unencrypted
        /// because security profile 1 alone is allowed, says so at its start.
        /// </summary>
        [Test]
        public void UnencryptedByChoice_IsSaid()
        {

            Assert.That(Controller.Certificates.TryCreateServerKey(StationPortCertificates.Listener, null, AsNext: false, out _, out var keyError), Is.True, keyError);
            Assert.That(Controller.OCPPServerHasCertificate, Is.True, "The controller has nothing to present.");

            var since = DateTimeOffset.UtcNow;

            // Opened anew, with a key to present and profile 1 alone allowed.
            Assert.That(Controller.TryUpdateOCPPServerConfiguration(new JObject(new JProperty("enabled", false)), out var error), Is.True, error);
            Assert.That(Controller.TryUpdateOCPPServerConfiguration(new JObject(new JProperty("enabled", true)),  out error),     Is.True, error);

            Assert.Multiple(() => {
                Assert.That(Controller.OCPPServerRunning,  Is.True);
                Assert.That(Controller.OCPPServerTLS,      Is.False);
                Assert.That(Controller.Log.Recent(1000).Any(entry => entry.Timestamp >= since &&
                                                                     entry.Message.Contains("(security profile 1) is allowed, so the charging station port is unencrypted")),
                            Is.True, "That the port is unencrypted by choice was not said.");
            });

        }

        #endregion

        #region AChangeThroughTheNode_IsWhatOCPPReads()

        /// <summary>
        /// A change of the station port as every message server is changed - by
        /// the node, as its JSON API and its page change it (round 4) - is what
        /// OCPP reads of its server: one section, kept by the port.
        /// </summary>
        [Test]
        public async Task AChangeThroughTheNode_IsWhatOCPPReads()
        {

            var change = await Controller.TryUpdateMessageServer(
                                   Controller.StationPort!,
                                   new JObject(new JProperty("logging", new JObject(new JProperty("pings", true))))
                               );

            Assert.That(change.Changed, Is.True, change.Error);

            Assert.Multiple(() => {
                Assert.That(Controller.OCPPServerSettings.Logging?.Pings,                    Is.True, "OCPP did not read what the node changed.");
                Assert.That(Controller.OCPPServerConfigurationJSON()["logging"]?["pings"]?.Value<Boolean>(),  Is.True);
            });

        }

        #endregion

        #region TheStationPort_IsSaidAsEveryMessageServer()

        /// <summary>
        /// The charging station server is said as every message server is - its
        /// protocol, its section, who is connected - and what OCPP says of it
        /// beside is still there: where the stations reach it over SSH, and how
        /// many have a key.
        /// </summary>
        [Test]
        public void TheStationPort_IsSaidAsEveryMessageServer()
        {

            var json = Controller.OCPPServerConfigurationJSON();

            Assert.Multiple(() => {

                Assert.That(json["protocol"]?.Value<String>(),                        Is.EqualTo("OCPP"));
                Assert.That(json["section"]?. Value<String>(),                        Is.EqualTo("webSocketServer"));
                Assert.That(json["connected"],                                        Is.InstanceOf<JArray>());
                Assert.That(json["maxConnections"]?.Value<Int32>(),                   Is.EqualTo(50));

                Assert.That(json["ssh"]?["state"]?["stationsWithAKey"]?.Value<Int32>(),  Is.EqualTo(0));
                Assert.That(json["ssh"]?["state"]?.Value<JObject>()?.ContainsKey("url"),  Is.True);
                Assert.That(json["file"]?.Value<String>(),                            Is.EqualTo(Controller.ConfigFile.Path));

            });

        }

        #endregion

        #region ATLSOnlyChangeWithoutACertificate_IsRefusedInOCPPsWords()

        /// <summary>
        /// A change that leaves only ways in over TLS, while there is nothing to
        /// present, is refused - by the node as well - in OCPP's words: its
        /// security profiles 2 and 3.
        /// </summary>
        [Test]
        public async Task ATLSOnlyChangeWithoutACertificate_IsRefusedInOCPPsWords()
        {

            Assert.That(Controller.OCPPServerHasCertificate, Is.False, "The controller has something to present.");

            var change = await Controller.TryUpdateMessageServer(
                                   Controller.StationPort!,
                                   new JObject(new JProperty("clientAuthentication", new JArray("tlsClientCertificate")))
                               );

            Assert.Multiple(() => {
                Assert.That(change.Changed,  Is.False);
                Assert.That(change.Error,    Does.Contain("security profiles 2 and 3"));
            });

        }

        #endregion

        #region SwitchedOff_TheStationPortStops()

        /// <summary>
        /// Switched off, the station port stops listening - and switched on
        /// again, it listens again.
        /// </summary>
        [Test]
        public void SwitchedOff_TheStationPortStops()
        {

            Assert.That(Controller.TryUpdateOCPPServerConfiguration(new JObject(new JProperty("enabled", false)), out var error), Is.True, error);

            Assert.Multiple(() => {
                Assert.That(Controller.StationPort!.Running,  Is.False);
                Assert.That(Controller.OCPPServerRunning,     Is.False);
            });

            Assert.That(Controller.TryUpdateOCPPServerConfiguration(new JObject(new JProperty("enabled", true)),  out error), Is.True, error);

            Assert.That(Controller.StationPort!.Running,      Is.True);

        }

        #endregion

    }

}
