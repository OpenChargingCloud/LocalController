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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Logins;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// DNS over OCPP through a local controller (white paper "DNS over OCPP",
    /// section 5.4 and test T8): a station below asks the controller with
    /// ResolveDNS, and the controller, without a name server of its own,
    /// asks its CSMS over its own line up - as one more ResolveDNS, under its
    /// own identity, with the station in "via".
    /// </summary>
    /// <remarks>
    /// A plain WebSocket client stands in for the station; a second local
    /// controller, answering as "CSMS" from a zone of its own, for the CSMS.
    /// </remarks>
    [TestFixture]
    public class DNSOverOCPPTests
    {

        #region Data

        private const String ThePassword     = "a-password-long-enough-for-ocpp";
        private const String UplinkPassword  = "the-controllers-password-at-its-csms";

        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        private String            upstreamDirectory    = default!;
        private String            downstreamDirectory  = default!;
        private LocalController?  upstream;
        private LocalController?  downstream;
        private IPPort            csmsPort;

        /// <summary>
        /// The ResolveDNS requests that reached the CSMS: the way they came, and their "via".
        /// </summary>
        private readonly ConcurrentQueue<(String Path, String[] Via)>  atTheCSMS  = new ();

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeTheDirectories()
        {

            upstreamDirectory    = TestControllers.TemporaryDirectory("dns-upstream");
            downstreamDirectory  = TestControllers.TemporaryDirectory("dns-downstream");

            Directory.CreateDirectory(upstreamDirectory);
            Directory.CreateDirectory(downstreamDirectory);

            atTheCSMS.Clear();

        }

        [TearDown]
        public async Task StopThem()
        {

            if (downstream is not null)
                await downstream.DisposeAsync();

            if (upstream is not null)
                await upstream.DisposeAsync();

            downstream  = null;
            upstream    = null;

            TestControllers.Remove(downstreamDirectory);
            TestControllers.Remove(upstreamDirectory);

        }

        #endregion

        #region (private) ACSMS() / AControllerBelowIt()

        private static JObject NoTimeServers
            => new (new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))));

        /// <summary>
        /// Something that answers as "CSMS": a controller of its own, whose
        /// resolver for the nodes below answers "station.internal" from a zone,
        /// and which keeps what it was asked.
        /// </summary>
        private async Task ACSMS()
        {

            upstream = await TestPorts.StartedOnFreshPorts(() => {

                var csms = TestControllers.New(
                               upstreamDirectory,
                               new JObject(
                                   new JProperty("nts",        NoTimeServers),
                                   new JProperty("dns",        JObject.Parse("""
                                                                   { "servers": [],
                                                                     "ocppResolver": { "enabled": true,
                                                                                       "zone": { "name": "station.internal", "records": [ "csms 300 IN A 10.10.0.9", "lc9 300 IN A 10.10.0.19" ] } } }
                                                                   """)),
                                   new JProperty("webSocketServer", new JObject(
                                       new JProperty("enabled",           true),
                                       new JProperty("address",           "127.0.0.1"),
                                       new JProperty("port",              (csmsPort = TestPorts.Free()).ToUInt16()),
                                       new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                       new JProperty("subprotocols",      new JArray("ocpp2.1", "ocpp2.0.1"))
                                   ))
                               )
                           );

                if (!csms.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("lc002"), UplinkPassword, null, I18NString.Create("The controller below"), out var error))
                    throw new InvalidOperationException($"The test's own upstream login was refused: {error}");

                csms.Node.OCPP.IN.AnycastIds.Add(NetworkingNode_Id.CSMS);

                // The controller below asks nothing over its line up before
                // its CSMS has accepted it (section 3.1).
                csms.Node.OCPP.IN.OnBootNotification += (timestamp, sender, connection, request, cancellationToken) =>
                    Task.FromResult(new protocols.OCPPv2_1.CSMS.BootNotificationResponse(request, protocols.OCPPv2_1.RegistrationStatus.Accepted, Timestamp.Now, TimeSpan.FromMinutes(5)));

                csms.Node.OCPP.IN.OnResolveDNSRequestReceived += (timestamp, sender, connection, request, cancellationToken) => {
                    atTheCSMS.Enqueue((request.NetworkPath.ToString(), [.. request.Via]));
                    return Task.CompletedTask;
                };

                return csms;

            });

        }

        /// <summary>
        /// The controller under test, with a station port and a login for one
        /// station, reporting to the CSMS above. Its resolver for the nodes
        /// below is on, and its only name server is its CSMS, over its line up.
        /// </summary>
        private async Task<LocalController> AControllerBelowIt()
        {

            downstream = await TestPorts.StartedOnFreshPorts(() => {

                var controller = TestControllers.New(
                                     downstreamDirectory,
                                     new JObject(
                                         new JProperty("nts",        NoTimeServers),
                                         new JProperty("dns",        JObject.Parse("""{ "servers": [], "ocppResolver": { "enabled": true } }""")),
                                         new JProperty("ocpp",       new JObject(new JProperty("nodeId", "lc002"))),
                                         new JProperty("csms",       new JObject(
                                                                         new JProperty("enabled",          true),
                                                                         new JProperty("url",              $"ws://127.0.0.1:{csmsPort}"),
                                                                         new JProperty("securityProfile",  1),
                                                                         new JProperty("nextHopNodeId",    "CSMS"),
                                                                         new JProperty("networkingMode",   "standard")
                                                                     )),
                                         new JProperty("webSocketServer", new JObject(
                                             new JProperty("enabled",           true),
                                             new JProperty("address",           "127.0.0.1"),
                                             new JProperty("port",              TestPorts.Free().ToUInt16()),
                                             new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                             new JProperty("subprotocols",      new JArray("ocpp2.1", "ocpp2.0.1"))
                                         ))
                                     )
                                 );

                if (!controller.TrySetUplinkPassword(User_Id.Parse("lc002"), UplinkPassword, out var loginError))
                    throw new InvalidOperationException($"The test's own credentials were refused: {loginError}");

                if (!controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("cs001"), ThePassword, null, I18NString.Create("A station"), out var error))
                    throw new InvalidOperationException($"The test's own station login was refused: {error}");

                return controller;

            });

            var watch = Stopwatch.StartNew();

            while (!downstream.CSMSConnected && watch.Elapsed < Patience)
                await Task.Delay(20);

            Assert.That(downstream.CSMSConnected, Is.True, "the controller did not connect to its CSMS");

            var uplink = downstream.Connections.Connections.Single(connection => connection.RemoteNodeId is null).Id;

            await downstream.SendBootNotifications();

            while (downstream.RegistrationStateOf(uplink) != "Accepted" && watch.Elapsed < Patience)
                await Task.Delay(20);

            Assert.That(downstream.RegistrationStateOf(uplink), Is.EqualTo("Accepted"), "the CSMS did not accept the controller");

            Assert.That(downstream.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                                 { "servers": [ { "id": "csms", "transport": "OCPP", "ocpp": { "connection": "{{uplink}}", "timeoutSeconds": 5 } } ],
                                                                   "maxRetries": 0 }
                                                                 """), out var dnsError),
                        Is.True, dnsError);

            return downstream;

        }

        #endregion

        #region (private) AStationAsks(Controller, Name, Via)

        private static Byte[] QueryFor(String Name)
        {
            using var stream = new MemoryStream();
            DNSPacket.Query(DNSServiceName.Parse(Name), 4096, true, DNSResourceRecordTypes.A).Serialize(stream, false, []);
            return stream.ToArray();
        }

        /// <summary>
        /// A station signed in at the controller with a password asks it for
        /// the address of the given name, as having come through the given
        /// nodes before: the frame it is answered with.
        /// </summary>
        private static Task<JArray> AStationAsks(LocalController Controller, String Name, params String[] Via)

            => AStationAsks("ocpp2.1", Controller, Name, Via);

        /// <summary>
        /// A station signed in at the controller with a password asks it for
        /// the address of the given name in the given subprotocol - over OCPP
        /// 2.0.1 as a DataTransfer -, as having come through the given nodes
        /// before: the frame it is answered with, a DataTransfer's as that of a
        /// ResolveDNS.
        /// </summary>
        private static async Task<JArray> AStationAsks(String Subprotocol, LocalController Controller, String Name, params String[] Via)
        {

            using var station = new ClientWebSocket();

            station.Options.AddSubProtocol(Subprotocol);
            station.Options.SetRequestHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"cs001:{ThePassword}")));

            await station.ConnectAsync(new Uri($"ws://127.0.0.1:{Controller.OCPPServerSettings.TCPPort}/cs001"), CancellationToken.None);

            var data    = new JObject(new JProperty("queries", new JArray(Convert.ToBase64String(QueryFor(Name)))),
                                      new JProperty("timeout", 6));

            if (Via.Length > 0)
                data.Add("via", new JArray(Via));

            var request = Subprotocol == "ocpp2.1"
                              ? new JArray(2, "asked-1", "ResolveDNS", data)
                              : new JArray(2, "asked-1", "DataTransfer", new JObject(
                                                new JProperty("vendorId",   "cloud.charging.open.dns"),
                                                new JProperty("messageId",  "ResolveDNS"),
                                                new JProperty("data",       data)
                                            ));

            await station.SendAsync(Encoding.UTF8.GetBytes(request.ToString(Newtonsoft.Json.Formatting.None)), WebSocketMessageType.Text, true, CancellationToken.None);

            using var patience  = new CancellationTokenSource(Patience);
            var buffer          = new Byte[1 << 16];

            while (true)
            {

                var text = new StringBuilder();
                WebSocketReceiveResult result;

                do
                {
                    result = await station.ReceiveAsync(buffer, patience.Token);
                    text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                }
                while (!result.EndOfMessage);

                var frame = JArray.Parse(text.ToString());

                // Whatever the controller asks by itself in between is not the answer.
                if (frame[1]?.Value<String>() != "asked-1")
                    continue;

                station.Abort();

                if (Subprotocol != "ocpp2.1" && frame[0]?.Value<Int32>() == 3)
                    frame[2] = frame[2]?["data"];

                return frame;

            }

        }

        /// <summary>
        /// The one DNS message of a ResolveDNS answer.
        /// </summary>
        private static DNSPacket TheAnswerIn(JArray Frame)
        {

            Assert.That(Frame[0].Value<Int32>(), Is.EqualTo(3), $"ResolveDNS was answered with an error: {Frame}");

            var answers = Frame[2]?["answers"] as JArray;

            Assert.That(answers, Has.Count.EqualTo(1), Frame.ToString());

            return DNSPacket.Parse(IPSocket.Zero, IPSocket.Zero, new MemoryStream(Convert.FromBase64String(answers![0].Value<String>()!)));

        }

        #endregion


        #region T8_AControllerWithoutANameServerOfItsOwnAsksItsCSMSWithTheStationInVia()

        /// <summary>
        /// T8: the controller has no name server but its CSMS, and asks it for
        /// the station - under its own identity, with the station in "via" -,
        /// and the station is told what the CSMS answered - over OCPP 2.0.1 as a
        /// DataTransfer, as over OCPP 2.1.
        /// </summary>
        [TestCase("ocpp2.1")]
        [TestCase("ocpp2.0.1")]
        public async Task T8_AControllerWithoutANameServerOfItsOwnAsksItsCSMSWithTheStationInVia(String Subprotocol)
        {

            await ACSMS();

            var controller  = await AControllerBelowIt();

            var answer      = TheAnswerIn(await AStationAsks(Subprotocol, controller, "csms.station.internal"));

            Assert.Multiple(() => {

                Assert.That(answer.ResponseCode,                                     Is.EqualTo(DNSResponseCodes.NoError));
                Assert.That(answer.AnswerRRs.OfType<A>().Select(a => a.IPv4Address.ToString()),
                                                                                     Is.EqualTo(new[] { "10.10.0.9" }));

                Assert.That(atTheCSMS,                                               Has.Count.EqualTo(1), "the CSMS was not asked exactly once");
                Assert.That(atTheCSMS.FirstOrDefault().Via,                          Is.EqualTo(new[] { "cs001" }));
                Assert.That(atTheCSMS.FirstOrDefault().Path,                         Does.Contain("lc002"),    "the controller did not ask under its own identity");
                Assert.That(atTheCSMS.FirstOrDefault().Path,                         Does.Not.Contain("cs001"), "the station's request was routed rather than asked anew");

            });

        }

        #endregion

        #region T8_QueriesThatCameThroughTheControllerAreAnsweredSERVFAIL()

        /// <summary>
        /// T8: a request whose "via" names the controller came round in a loop:
        /// SERVFAIL, and the CSMS is not asked.
        /// </summary>
        [Test]
        public async Task T8_QueriesThatCameThroughTheControllerAreAnsweredSERVFAIL()
        {

            await ACSMS();

            var controller  = await AControllerBelowIt();

            var answer      = TheAnswerIn(await AStationAsks(controller, "csms.station.internal", "lc002"));

            Assert.Multiple(() => {
                Assert.That(answer.ResponseCode,  Is.EqualTo(DNSResponseCodes.ServerFailure));
                Assert.That(atTheCSMS,            Is.Empty, "the CSMS was asked");
            });

        }

        #endregion

        #region T8_AFifthHopIsNotMade()

        /// <summary>
        /// T8: "via" holds four nodes at most. A request that came through two
        /// nodes before the station is asked onwards with all three of them; one
        /// that came through three would need a fifth hop: SERVFAIL, and the
        /// CSMS is not asked. Another name, which the controller has not in its
        /// cache from the first.
        /// </summary>
        [Test]
        public async Task T8_AFifthHopIsNotMade()
        {

            await ACSMS();

            var controller  = await AControllerBelowIt();

            var throughTwo   = TheAnswerIn(await AStationAsks(controller, "csms.station.internal", "n1", "n2"));
            var askedOnce    = atTheCSMS.ToArray();

            var throughThree = TheAnswerIn(await AStationAsks(controller, "lc9.station.internal",  "n1", "n2", "n3"));

            Assert.Multiple(() => {

                Assert.That(throughTwo.ResponseCode,      Is.EqualTo(DNSResponseCodes.NoError));
                Assert.That(askedOnce.Select(asked => asked.Via),
                                                          Is.EqualTo(new[] { new[] { "n1", "n2", "cs001" } }));

                Assert.That(throughThree.ResponseCode,    Is.EqualTo(DNSResponseCodes.ServerFailure));
                Assert.That(atTheCSMS,                    Has.Count.EqualTo(1), "the CSMS was asked for a fifth hop");

            });

        }

        #endregion

    }

}
