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

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.Mail;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Server;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Logins;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// GetDNSSubscriptions and TestDNSPush asked of a local controller by its CSMS (white
    /// paper "DNS Push in Operation", chapter 5; test criteria O18 and O19): what the
    /// controller holds at its name server over SSH, what its push proxy holds upstream for
    /// those who subscribe at it, with how many subscribers, and a probe subscribed to and
    /// changed, told to the CSMS as Subscribed, then Completed.
    /// </summary>
    /// <remarks>
    /// A second local controller stands in for the CSMS. The controller under test serves
    /// DNS Push to its SSH logins, so its own names are held through its push proxy as well:
    /// one subscriber, itself.
    /// </remarks>
    [TestFixture]
    public class DNSPushTestTests
    {

        #region Data

        private const String UplinkPassword  = "the-controllers-password-at-its-csms";

        private static readonly TimeSpan        Patience    = TimeSpan.FromSeconds(30);
        private static readonly ISshHostKey     hostKey     = SshHostKey.GenerateEd25519();
        private static readonly ISshHostKey     nodeKey     = SshHostKey.GenerateEd25519();
        private static readonly String          print       = SshFingerprint.Sha256(hostKey.PublicKeyBlob);
        private static readonly DNSServiceName  Host00      = DNSServiceName.Parse("host00.example.org.");
        private static readonly DNSServiceName  Probe       = DNSServiceName.Parse("7f3a.push-test.example.org.");

        private String                          upstreamDirectory    = default!;
        private String                          downstreamDirectory  = default!;
        private LocalController?                upstream;
        private LocalController?                downstream;
        private IPPort                          csmsPort;
        private InMemoryDNSZone?                zone;
        private readonly List<IAsyncDisposable> disposing            = [];

        private readonly ConcurrentQueue<protocols.OCPPv2_1.CS.NotifyDNSPushTestResultRequest>  told  = new ();

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task ANameServerACSMSAndAControllerBelowIt()
        {

            upstreamDirectory    = TestControllers.TemporaryDirectory("dns-push-csms");
            downstreamDirectory  = TestControllers.TemporaryDirectory("dns-push-lc");

            Directory.CreateDirectory(upstreamDirectory);
            Directory.CreateDirectory(downstreamDirectory);

            told.Clear();

            var nameServerPort = await NameServer();

            await ACSMS();
            await AControllerBelowIt(nameServerPort);

        }

        [TearDown]
        public async Task StopThem()
        {

            if (downstream is not null)
                await downstream.DisposeAsync();

            if (upstream is not null)
                await upstream.DisposeAsync();

            foreach (var disposable in Enumerable.Reverse(disposing))
            {
                try { await disposable.DisposeAsync(); } catch (Exception) { }
            }

            disposing.Clear();

            downstream  = null;
            upstream    = null;

            TestControllers.Remove(downstreamDirectory);
            TestControllers.Remove(upstreamDirectory);

        }

        #endregion

        #region (private) NameServer() / ACSMS() / AControllerBelowIt(NameServerPort)

        private static JObject NoTimeServers
            => new (new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))));

        /// <summary>
        /// A name server of "example.org" behind an SSH server, with DNS Push, which lets the
        /// controller's key in: host00, and the probe with TXT "t1".
        /// </summary>
        private async Task<IPPort> NameServer()
        {

            zone = new InMemoryDNSZone().
                       Add(new SOA(
                               DomainName.        Parse("example.org."),
                               DNSQueryClasses.IN,
                               TimeSpan.          FromSeconds(300),
                               DomainName.        Parse("ns.example.org."),
                               SimpleEMailAddress.Parse("hostmaster@example.org"),
                               1,
                               TimeSpan.          FromSeconds(3600),
                               TimeSpan.          FromSeconds(600),
                               TimeSpan.          FromSeconds(86400),
                               TimeSpan.          FromSeconds(300)
                           )).
                       Add(new A  (Host00, DNSQueryClasses.IN, TimeSpan.FromSeconds(300), IPv4Address.Parse("192.0.2.100"))).
                       Add(new TXT(Probe,  DNSQueryClasses.IN, TimeSpan.FromSeconds(300), "t1"));

            var dns  = new DNSServer(new AuthoritativeDNSRequestHandler(zone),
                                     new DNSServerOptions {
                                         EnableUDPUnicast    = false,
                                         EnableUDPMulticast  = false,
                                         EnableTCPUnicast    = false,
                                         EnableDNSPush       = true
                                     });

            var ssh  = new SshServer(new SshServerOptions {
                           HostKeys       = [ hostKey ],
                           Authenticator  = SshUserAuthenticator.ForAuthorizedKeys(nodeKey.PublicKeyBlob),
                           Subsystems     = (session, name, ct) => ValueTask.FromResult<SshSubsystemHandler?>(
                                                name == DNSServer.SSHSubsystemName
                                                    ? dns.ServeSSHSubsystemAsync
                                                    : null
                                            )
                       });

            await ssh.StartAsync(new IPSocket(IPv4Address.Localhost, IPPort.Auto));
            disposing.Add(ssh);

            return ssh.LocalEndPoint.Port;

        }

        /// <summary>
        /// Something that answers as "CSMS": a controller of its own, which accepts the one
        /// below and keeps what it is told of a DNS Push test.
        /// </summary>
        private async Task ACSMS()
        {

            upstream = await TestPorts.StartedOnFreshPorts(() => {

                var csms = TestControllers.New(
                               upstreamDirectory,
                               new JObject(
                                   new JProperty("nts",        NoTimeServers),
                                   new JProperty("dns",        JObject.Parse("""{ "servers": [] }""")),
                                   new JProperty("webSocketServer", new JObject(
                                       new JProperty("enabled",               true),
                                       new JProperty("address",               "127.0.0.1"),
                                       new JProperty("port",                  (csmsPort = TestPorts.Free()).ToUInt16()),
                                       new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                       new JProperty("subprotocols",          new JArray("ocpp2.1"))
                                   ))
                               )
                           );

                if (!csms.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("lc002"), UplinkPassword, null, I18NString.Create("The controller below"), out var error))
                    throw new InvalidOperationException($"The test's own upstream login was refused: {error}");

                csms.Node.OCPP.IN.AnycastIds.Add(NetworkingNode_Id.CSMS);

                csms.Node.OCPP.IN.OnBootNotification += (timestamp, sender, connection, request, cancellationToken) =>
                    Task.FromResult(new protocols.OCPPv2_1.CSMS.BootNotificationResponse(request, protocols.OCPPv2_1.RegistrationStatus.Accepted, Timestamp.Now, TimeSpan.FromMinutes(5)));

                csms.Node.OCPP.IN.OnNotifyDNSPushTestResultRequestReceived += (timestamp, sender, connection, request, cancellationToken) => {
                    told.Enqueue(request);
                    return Task.CompletedTask;
                };

                return csms;

            });

        }

        /// <summary>
        /// The controller under test, reporting to the CSMS above: its name server the one over
        /// SSH, subscribed at for host00, and DNS Push served to its SSH logins - so that host00
        /// is held through its push proxy.
        /// </summary>
        private async Task AControllerBelowIt(IPPort NameServerPort)
        {

            Directory.CreateDirectory(Path.Combine(downstreamDirectory, WWCPNode.DefaultSSHDirectory));
            await SshKeyGenerator.WriteKeyPairAsync(nodeKey, Path.Combine(downstreamDirectory, WWCPNode.DefaultSSHDirectory, WWCPNode.DNSSSHClientKeyFileName));

            downstream = await TestPorts.StartedOnFreshPorts(() => {

                var controller = TestControllers.New(
                                     downstreamDirectory,
                                     new JObject(
                                         new JProperty("nts",   NoTimeServers),
                                         new JProperty("dns",   JObject.Parse($$"""
                                                                    { "servers": [ { "id": "dns-1", "address": "127.0.0.1", "port": {{NameServerPort}}, "transport": "SSH", "push": true,
                                                                                     "ssh": { "hostKeyPins": [ "{{print}}" ] } } ],
                                                                      "queryTimeoutSeconds": 5, "maxRetries": 0, "pushNames": [ "host00.example.org/A" ], "push": { "enabled": true } }
                                                                    """)),
                                         new JProperty("ssh",   new JObject(
                                                                    new JProperty("enabled",  true),
                                                                    new JProperty("port",     TestPorts.Free().ToUInt16()),
                                                                    new JProperty("dns",      new JObject(new JProperty("enabled", true)))
                                                                )),
                                         new JProperty("ocpp",  new JObject(new JProperty("nodeId", "lc002"))),
                                         new JProperty("csms",  new JObject(
                                                                    new JProperty("enabled",          true),
                                                                    new JProperty("url",              $"ws://127.0.0.1:{csmsPort}"),
                                                                    new JProperty("securityProfile",  1),
                                                                    new JProperty("nextHopNodeId",    "CSMS"),
                                                                    new JProperty("networkingMode",   "standard")
                                                                ))
                                     )
                                 );

                if (!controller.TrySetUplinkPassword(User_Id.Parse("lc002"), UplinkPassword, out var loginError))
                    throw new InvalidOperationException($"The test's own credentials were refused: {loginError}");

                return controller;

            });

            Assert.That(await Within(() => downstream.CSMSConnected), Is.True, "the controller did not connect to its CSMS");

            var uplink = downstream.Connections.Connections.Single(connection => connection.RemoteNodeId is null).Id;

            await downstream.SendBootNotifications();

            Assert.That(await Within(() => downstream.RegistrationStateOf(uplink) == "Accepted"), Is.True, "the CSMS did not accept the controller");

            Assert.That(await Within(() => downstream.DNSSubscriptions()["proxied"] is JArray { Count: 1 } proxied &&
                                           proxied[0]!.Value<String>("upstream") == "Subscribed"),
                        Is.True, $"host00 not held through the push proxy: {downstream.DNSSubscriptions()}");

        }

        private static SourceRouting TheController
            => SourceRouting.To(NetworkingNode_Id.Parse("lc002"));

        private static async Task<Boolean> Within(Func<Boolean> Condition)
        {

            var watch = Stopwatch.StartNew();

            while (!Condition())
            {
                if (watch.Elapsed > Patience)
                    return false;
                await Task.Delay(20);
            }

            return true;

        }

        #endregion


        #region O18_TheCSMSAsks_WhatTheControllerHoldsForOthers

        /// <summary>
        /// O18: GetDNSSubscriptions of the controller - host00 held upstream through its push
        /// proxy, Subscribed at dns-1, by one subscriber; and as a subscription of its own,
        /// Subscribed through the proxy.
        /// </summary>
        [Test]
        public async Task O18_TheCSMSAsks_WhatTheControllerHoldsForOthers()
        {

            var response = await upstream!.Node.OCPP.OUT.GetDNSSubscriptions(
                                     new protocols.OCPPv2_1.CSMS.GetDNSSubscriptionsRequest(TheController)
                                 );

            Assert.That(response.Status, Is.EqualTo(protocols.OCPPv2_1.GenericStatus.Accepted), response.StatusInfo?.ToString());

            var proxied = response.Proxied.Single();
            var own     = response.Subscriptions.Single(subscription => subscription.Name == "host00.example.org");

            Assert.Multiple(() => {
                Assert.That(proxied.Name,         Is.EqualTo("host00.example.org"));
                Assert.That(proxied.Type,         Is.EqualTo("A"));
                Assert.That(proxied.Upstream,     Is.EqualTo("Subscribed"));
                Assert.That(proxied.Subscribers,  Is.EqualTo(1), "the controller itself");
                Assert.That(own.State,            Is.EqualTo("Subscribed"));
                Assert.That(own.ServerId,         Is.EqualTo("dns-1"));
            });

        }

        #endregion

        #region O19_AProbeThroughTheController_IsToldToTheCSMS

        /// <summary>
        /// O19 of a local controller: TestDNSPush Accepted at once; Subscribed with "t1", the
        /// probe changed, and Completed with Received - both told to the CSMS that asked.
        /// </summary>
        [Test]
        public async Task O19_AProbeThroughTheController_IsToldToTheCSMS()
        {

            var response = await upstream!.Node.OCPP.OUT.TestDNSPush(
                                     new protocols.OCPPv2_1.CSMS.TestDNSPushRequest(TheController, 7, Probe.FullName.TrimEnd('.'), "\"t2\"", Timeout: TimeSpan.FromSeconds(20))
                                 );

            Assert.That(response.Status, Is.EqualTo(protocols.OCPPv2_1.GenericStatus.Accepted), response.StatusInfo?.ToString());

            Assert.That(await Within(() => told.Count >= 1), Is.True, "no Subscribed");

            Assert.Multiple(() => {
                Assert.That(told.First().TestRequestId,                                 Is.EqualTo(7));
                Assert.That(told.First().Stage,                                         Is.EqualTo("Subscribed"));
                Assert.That(told.First().Records.Select(record => record.Value),        Is.EqualTo(new[] { "\"t1\"" }));
            });

            zone!.Set(new TXT(Probe, DNSQueryClasses.IN, TimeSpan.FromSeconds(300), "t2"));

            Assert.That(await Within(() => told.Count >= 2), Is.True, "no Completed");

            Assert.Multiple(() => {
                Assert.That(told.Last().Stage,                                          Is.EqualTo("Completed"));
                Assert.That(told.Last().Outcome,                                        Is.EqualTo("Received"));
                Assert.That(told.Last().Records.Select(record => record.Value),         Is.EqualTo(new[] { "\"t2\"" }));
            });

        }

        #endregion

    }

}
