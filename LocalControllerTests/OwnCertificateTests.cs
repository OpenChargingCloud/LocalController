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
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.PKI;
using org.GraphDefined.Vanaheimr.Hermod.TCP;
using org.GraphDefined.Vanaheimr.Hermod.WebSocket;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// The certificate a local controller shows its CSMS, asked for by the controller before
    /// it runs out, or enrolled by its CSMS, as a LocalControllerCertificate (white paper
    /// "Certificate Enrollment over OCPP", section 6.5) - and the one that only its name
    /// servers are shown, as a DNSClientCertificate (section 6.4).
    /// </summary>
    /// <remarks>
    /// A Hermod WebSocket server stands in for the CSMS, over wss:// with a certificate of a
    /// CA made in memory, asking every client for a certificate and writing down which one it
    /// was shown.
    /// </remarks>
    [TestFixture]
    public class OwnCertificateTests
    {

        #region (class) CSMS

        /// <summary>
        /// A CSMS of the least kind that asks for a client certificate, sends requests of its
        /// own, and may turn a certificate away.
        /// </summary>
        private sealed class CSMS : IAsyncDisposable
        {

            private readonly ConcurrentQueue<JArray>     received  = new ();
            private readonly ConcurrentQueue<String>     shown     = new ();
            private volatile WebSocketServerConnection?  latest;

            public WebSocketServer  Server                 { get; }
            public IPPort           Port                   { get; }

            /// <summary>
            /// The serial number of a client certificate it turns away.
            /// </summary>
            public volatile String? TurnsAway;

            /// <summary>
            /// What it says to SignCertificate.
            /// </summary>
            public volatile String  SignCertificateStatus  = "Accepted";

            public CSMS(X509Certificate2 Certificate)
            {

                Port   = TestPorts.Free();

                Server = new WebSocketServer(HTTPPort:                    Port,
                                             RequireAuthentication:       false,
                                             ServerCertificateSelector:   (tcpServer, tcpClient) => Certificate,
                                             ClientCertificateValidator:  (sender, certificate, chain, tlsServer, policyErrors) => {

                                                                              if (certificate is null)
                                                                                  return TLSValidationResult.Failed("No client certificate was shown.");

                                                                              if (certificate.SerialNumber == TurnsAway)
                                                                                  return TLSValidationResult.Failed("This certificate is not let in.");

                                                                              shown.Enqueue(certificate.SerialNumber);

                                                                              return TLSValidationResult.Success();

                                                                          },
                                             ClientCertificateRequired:   true,
                                             SecWebSocketProtocols:       [ "ocpp2.1" ],
                                             DisableWebSocketPings:       true,
                                             AutoStart:                   true);

                Server.OnNewWebSocketConnection += (timestamp, server, connection, eventTrackingId, sharedSubprotocols, selectedSubprotocol, cancellationToken) => {
                    latest = connection;
                    return Task.CompletedTask;
                };

                Server.OnTextMessageReceived += async (timestamp, server, connection, frame, eventTrackingId, text, cancellationToken) => {

                    var message = KeyPinsOverOCPPTests.Frame(text);

                    latest = connection;

                    received.Enqueue(message);

                    if (message[0].Value<Int32>() != 2)
                        return;

                    await Server.SendTextMessage(connection,
                                                 new JArray(3, message[1], message[2].Value<String>() switch {

                                                     "BootNotification"  => new JObject(
                                                                                new JProperty("status",       "Accepted"),
                                                                                new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o")),
                                                                                new JProperty("interval",     300)
                                                                            ),

                                                     "Heartbeat"         => new JObject(
                                                                                new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o"))
                                                                            ),

                                                     "SignCertificate"   => new JObject(
                                                                                new JProperty("status",       SignCertificateStatus)
                                                                            ),

                                                     _                   => new JObject()

                                                 }).ToString(Formatting.None));

                };

            }

            /// <summary>
            /// The serial numbers of the client certificates it let in, in the order of their
            /// handshakes.
            /// </summary>
            public String[] Shown
                => [.. shown];

            public JArray[] Requests(String Action)
                => [.. received.Where(message => message[0].Value<Int32>() == 2 && message[2].Value<String>() == Action)];

            /// <summary>
            /// What it was asked to sign, as the given type.
            /// </summary>
            public JObject[] Asked(String Type)
                => [.. Requests("SignCertificate").Select(request => (JObject) request[3]).Where(asked => asked["certificateType"]?.Value<String>() == Type)];

            /// <summary>
            /// Send a request over the controller's latest connection, and wait for what it answers.
            /// </summary>
            public async Task<JObject> Ask(String Action, JObject Payload)
            {

                var id = Guid.NewGuid().ToString("N");

                Assert.That(latest, Is.Not.Null, "No controller is connected to this CSMS.");

                await Server.SendTextMessage(latest!, new JArray(2, id, Action, Payload).ToString(Formatting.None));

                var until = DateTimeOffset.UtcNow + Guard;

                while (DateTimeOffset.UtcNow < until)
                {

                    if (received.FirstOrDefault(message => message[0].Value<Int32>() != 2 && message[1].Value<String>() == id) is JArray answer)
                        return answer[0].Value<Int32>() == 3
                                   ? (JObject) answer[2]
                                   : new JObject(new JProperty("callError", answer));

                    await Task.Delay(20);

                }

                Assert.Fail($"The controller did not answer {Action}.");
                return [];

            }

            /// <summary>
            /// Hang up on whoever is connected.
            /// </summary>
            public async Task Drop()
            {
                foreach (var connection in Server.WebSocketConnections.ToArray())
                    await connection.Close();
            }

            public ValueTask DisposeAsync()
                => Server.DisposeAsync();

        }

        #endregion

        #region Data

        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        private const String LocalControllerCertificate  = CertificateEnrollment.LocalControllerCertificate;
        private const String DNSClientCertificate        = CertificateEnrollment.DNSClientCertificate;

        private readonly ConcurrentQueue<String>   said          = [];
        private readonly List<X509Certificate2>    certificates  = [];
        private readonly List<IAsyncDisposable>    disposing     = [];

        private String             directory  = default!;
        private X509Certificate2   ca         = default!;
        private CSMS               csms       = default!;
        private LocalController    controller = default!;

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void ACSMSAndAController()
        {

            said.Clear();

            directory   = TestControllers.TemporaryDirectory("own-certificate");
            Directory.CreateDirectory(directory);

            ca          = ACA($"Site CA {Guid.NewGuid():N}");
            csms        = ACSMS();
            controller  = Controller();

        }

        [TearDown]
        public async Task StopThem()
        {

            await controller.DisposeAsync();
            await csms.DisposeAsync();

            foreach (var one in Enumerable.Reverse(disposing))
                await one.DisposeAsync();

            foreach (var certificate in certificates)
                certificate.Dispose();

            ca.Dispose();

            disposing.   Clear();
            certificates.Clear();

            TestControllers.Remove(directory);

        }

        #endregion

        #region (private) Helpers

        #region Certificates

        private X509Certificate2 ACA(String Name)
        {

            using var key  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request    = new CertificateRequest($"CN={Name}", key, HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));

            var made       = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(5));

            return made;

        }

        /// <summary>
        /// A server certificate of the site's CA for this machine, with its key.
        /// </summary>
        private X509Certificate2 AServerCertificate(String Name)
        {

            using var key   = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request     = new CertificateRequest($"CN={Name}", key, HashAlgorithmName.SHA256);
            var names       = new SubjectAlternativeNameBuilder();

            names.AddIpAddress(System.Net.IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], false));

            using var issued   = request.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), Guid.NewGuid().ToByteArray());
            using var withKey  = issued.CopyWithPrivateKey(key);

            var certificate    = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);

            certificates.Add(certificate);

            return certificate;

        }

        /// <summary>
        /// What the site's CA makes of a signing request.
        /// </summary>
        private X509Certificate2 Issued(String CSR, Int32 Days = 365)
        {

            var request      = CertificateRequest.LoadSigningRequestPem(CSR, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);

            using var caKey  = ca.GetECDsaPrivateKey()!;

            var certificate  = request.Create(ca.SubjectName,
                                              X509SignatureGenerator.CreateForECDsa(caKey),
                                              DateTimeOffset.UtcNow.AddDays(-1),
                                              DateTimeOffset.UtcNow.AddDays(Days),
                                              Guid.NewGuid().ToByteArray());

            certificates.Add(certificate);

            return certificate;

        }

        private static String IdOf(X509Certificate2 Certificate)
            => CertificateEntry.ThumbprintOf(Certificate)[..CertificateEntry.IdLength];

        /// <summary>
        /// An identity of the controller: a key made on it, with a certificate of the site's CA.
        /// </summary>
        private (String Id, X509Certificate2 Certificate) AnIdentity(Int32 Days = 365)
        {

            Assert.That(controller.Certificates.TryCreateRequest(CertificateKind.TLSIdentity, "lc005", null, null, null, null, out var request, out var error, out _),
                        Is.True, error);

            var certificate = Issued(request!.CSR, Days);

            Assert.That(controller.Certificates.TryAnswerRequest(certificate.ExportCertificatePem(), out var identity, out _, out _, out error, out _),
                        Is.True, error);

            Assert.That(identity?.Id, Is.EqualTo(IdOf(certificate)));

            return (identity!.Id, certificate);

        }

        private static JObject Signed(X509Certificate2 Certificate, String? Type, Int32? RequestId = null)
        {

            var signed = new JObject(new JProperty("certificateChain", Certificate.ExportCertificatePem()));

            if (Type is not null)
                signed.Add("certificateType", Type);

            if (RequestId is not null)
                signed.Add("requestId", RequestId);

            return signed;

        }

        #endregion

        #region The controller and its connections

        private CSMS ACSMS()
            => new (AServerCertificate("csms.example.org"));

        /// <summary>
        /// A controller that is not started yet, and believes the site's CA.
        /// </summary>
        private LocalController Controller()
        {

            var made = TestControllers.New(
                           directory,
                           new JObject(
                               new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),
                               new JProperty("ocpp", new JObject(new JProperty("nodeId", "lc005"))),
                               new JProperty("csms", new JObject(
                                   new JProperty("enabled",                true),
                                   new JProperty("networkingMode",         "standard"),
                                   new JProperty("reconnectInitialDelay",  1),
                                   new JProperty("reconnectMaxDelay",      2)
                               ))
                           )
                       );

            made.Log.OnLogged += entry => said.Enqueue(entry.Message);

            Assert.That(made.Certificates.Import(Encoding.ASCII.GetBytes(ca.ExportCertificatePem()), CertificateKind.TLSRoot, null, "The site's CA", null, out _, out var error),
                        Is.True, error);

            return made;

        }

        /// <summary>
        /// A connection to a CSMS: showing the given identity, or what the section "csms" says.
        /// </summary>
        private String AConnection(CSMS To, String? CertificateId = null, String? Below = null)
        {

            Assert.That(controller.Connections.TryAddConnection(I18NString.Create("The CSMS"),
                                                                URL.Parse($"wss://127.0.0.1:{To.Port}/lc005"),
                                                                "CSMS", true, null, CertificateId,
                                                                out var id, out var error,
                                                                RemoteNodeId: Below),
                        Is.True, error);

            return id!;

        }

        /// <summary>
        /// The section "csms" names the identity shown where a connection names none.
        /// </summary>
        private void ShownByDefault(String CertificateId)
            => Assert.That(controller.TryUpdateCSMSConfiguration(new JObject(new JProperty("clientCertificate", CertificateId)), out var error), Is.True, error);

        private String? Default
            => (JObject.Parse(ConfigurationText())["csms"] as JObject)?["clientCertificate"]?.Value<String>();

        /// <summary>
        /// The configuration file as it is now. On Windows it cannot be opened in the moment
        /// the controller puts a new one in its place, so it is tried again for a while.
        /// </summary>
        private String ConfigurationText()
        {

            var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);

            while (true)
            {
                try
                {
                    return File.ReadAllText(controller.ConfigFile.Path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException &&
                                          DateTimeOffset.UtcNow < until)
                {
                    Thread.Sleep(20);
                }
            }

        }

        private String? NamedBy(String Connection)
            => controller.Connections.CopyOf(Connection)?.CertificateId;

        private async Task Start(TimeSpan? GetsThroughWithin = null)
        {

            controller.SwitchesToANewCertificateAfter    = TimeSpan.FromMilliseconds(200);
            controller.ANewCertificateGetsThroughWithin  = GetsThroughWithin ?? TimeSpan.FromSeconds(15);

            await controller.Start();

        }

        private Boolean IsConnected(String Connection)
            => controller.ConnectionStates.TryGetValue(Connection, out var state) && state.Status == ConnectionStatus.Connected;

        /// <summary>
        /// Connected over one connection that shows an identity good for the given number of
        /// days: named by the connection, or by the section "csms".
        /// </summary>
        private async Task<(String Connection, String Id, X509Certificate2 Certificate)> Connected(Boolean    ByTheConnection,
                                                                                                   Int32      Days                = 365,
                                                                                                   TimeSpan?  GetsThroughWithin   = null)
        {

            var (id, certificate) = AnIdentity(Days);

            if (!ByTheConnection)
                ShownByDefault(id);

            var connection = AConnection(csms, ByTheConnection ? id : null);

            await Start(GetsThroughWithin);

            await Until(() => IsConnected(connection) && csms.Shown.Length > 0, "Connecting");

            Assert.That(csms.Shown.Last(), Is.EqualTo(certificate.SerialNumber));

            return (connection, id, certificate);

        }

        private IEnumerable<String> WaitingKeys
            => controller.Certificates.Requests.Select(request => request.Id);

        #endregion

        #region Until(Condition, What)

        private async Task Until(Func<Boolean> Condition, String What, Func<String>? Otherwise = null)
        {

            var until = DateTimeOffset.UtcNow + Guard;

            while (!Condition())
            {

                if (DateTimeOffset.UtcNow > until)
                    Assert.Fail($"{What} did not happen within {Guard.TotalSeconds} s.{(Otherwise is not null ? " " + Otherwise() : "")}{Environment.NewLine}{String.Join(Environment.NewLine, said)}");

                await Task.Delay(20);

            }

        }

        #endregion

        #endregion


        #region ACertificateThatRunsOut_IsAskedForAsTheControllers_AndShown(ByTheConnection)

        /// <summary>
        /// It runs out within thirty days: once the controller connects, it asks for the next one
        /// as a LocalControllerCertificate, under the name it has. The connection that is up
        /// stays up, and shows the new one once it dropped - whether it names its certificate
        /// itself or shows the one of the section "csms", which names the new one then.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [CancelAfter(120000)]
        public async Task ACertificateThatRunsOut_IsAskedForAsTheControllers_AndShown(Boolean ByTheConnection, CancellationToken CancellationToken)
        {

            var (connection, before, _) = await Connected(ByTheConnection, Days: 10);

            await Until(() => csms.Asked(LocalControllerCertificate).Length == 1, "Asking for the next certificate");

            var upSince  = controller.ConnectionStates[connection].Since;
            var csr      = csms.Asked(LocalControllerCertificate)[0]["csr"]!.Value<String>()!;
            var next     = Issued(csr);

            Assert.That(next.GetNameInfo(X509NameType.SimpleName, false), Is.EqualTo("lc005"));

            var answer   = await csms.Ask("CertificateSigned", Signed(next, LocalControllerCertificate));

            Assert.That(answer["status"]?.Value<String>(), Is.EqualTo("Accepted"), answer.ToString(Formatting.None));

            await Until(() => (ByTheConnection ? NamedBy(connection) : Default) == IdOf(next), "Being switched to the new certificate", () => $"{NamedBy(connection)} / {Default}");

            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

            Assert.Multiple(() => {
                Assert.That(IsConnected(connection),                         Is.True,               "the new certificate cost the connection that was up");
                Assert.That(controller.ConnectionStates[connection].Since,   Is.EqualTo(upSince),   "the connection that was up was made anew");
                Assert.That(csms.Shown,                                      Has.Length.EqualTo(1));
            });

            await csms.Drop();

            await Until(() => IsConnected(connection) && csms.Shown.Last() == next.SerialNumber, "Being connected again with the new certificate");

            Assert.Multiple(() => {
                Assert.That(NamedBy(connection),                                                               Is.EqualTo(ByTheConnection ? IdOf(next) : null));
                Assert.That(Default,                                                                           Is.EqualTo(ByTheConnection ? null : IdOf(next)));
                Assert.That(controller.Certificates.ByKind(CertificateKind.TLSIdentity).Select(one => one.Id),  Does.Contain(before), "the identity before is gone, and with it the way back");
                Assert.That(csms.Requests("SignCertificate"),                                                  Has.Length.EqualTo(1), "asked for more than once");
                Assert.That(WaitingKeys,                                                                       Is.Empty);
            });

        }

        #endregion

        #region AnotherCertificateChosenInTheSection_IsShownFromTheNextConnectOn()

        /// <summary>
        /// Somebody chooses another certificate in the section "csms": the connection that is up
        /// stays up, and where it drops it is made again with that one - not with the one it was
        /// first made with.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task AnotherCertificateChosenInTheSection_IsShownFromTheNextConnectOn(CancellationToken CancellationToken)
        {

            var (connection, _, _)  = await Connected(false);
            var (other, chosen)     = AnIdentity();
            var upSince             = controller.ConnectionStates[connection].Since;

            ShownByDefault(other);

            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

            Assert.That(controller.ConnectionStates[connection].Since, Is.EqualTo(upSince), "the connection that was up was made anew");

            await csms.Drop();

            await Until(() => IsConnected(connection) && csms.Shown.Last() == chosen.SerialNumber, "Being connected again with the certificate chosen");

        }

        #endregion

        #region ACertificateTheCSMSDoesNotLetIn_IsLeftForTheOneBefore(ByTheConnection)

        /// <summary>
        /// The CSMS signs a certificate and does not let it in: the controller goes back to the
        /// one it had, where that one was named.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        [CancelAfter(120000)]
        public async Task ACertificateTheCSMSDoesNotLetIn_IsLeftForTheOneBefore(Boolean ByTheConnection, CancellationToken CancellationToken)
        {

            var (connection, before, certificate) = await Connected(ByTheConnection, Days: 10, GetsThroughWithin: TimeSpan.FromSeconds(3));

            await Until(() => csms.Asked(LocalControllerCertificate).Length == 1, "Asking for the next certificate");

            var next = Issued(csms.Asked(LocalControllerCertificate)[0]["csr"]!.Value<String>()!);

            csms.TurnsAway = next.SerialNumber;

            await csms.Ask("CertificateSigned", Signed(next, LocalControllerCertificate));

            await Until(() => (ByTheConnection ? NamedBy(connection) : Default) == IdOf(next), "Being switched to the new certificate");

            await csms.Drop();

            await Until(() => (ByTheConnection ? NamedBy(connection) : Default) == before && IsConnected(connection) && csms.Shown.Length > 1,
                        "Going back to the certificate that worked", () => $"{NamedBy(connection)} / {Default}");

            Assert.Multiple(() => {
                Assert.That(csms.Shown.Last(),     Is.EqualTo(certificate.SerialNumber));
                Assert.That(NamedBy(connection),   Is.EqualTo(ByTheConnection ? before : null));
            });

        }

        #endregion

        #region WhereOneOfTwoCSMSLetsItIn_TheOtherConnectionNamesTheOneBefore()

        /// <summary>
        /// Two connections show the certificate of the section "csms". The CSMS of one lets the
        /// new one in, and the other's does not: the section names the new one, and the other
        /// connection names the one before from then on.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task WhereOneOfTwoCSMSLetsItIn_TheOtherConnectionNamesTheOneBefore(CancellationToken CancellationToken)
        {

            var second            = ACSMS();
            disposing.Add(second);

            var (before, _)       = AnIdentity();

            ShownByDefault(before);

            var one               = AConnection(csms);
            var other             = AConnection(second);

            await Start(TimeSpan.FromSeconds(8));

            await Until(() => IsConnected(one) && IsConnected(other), "Connecting to both");

            var (accepted, why)   = await controller.AskForItsOwnCertificate("a test asked for it");

            Assert.That(accepted, Is.True, why);

            // Whichever of the two it is asked of.
            var asked             = new[] { csms, second }.Single(server => server.Asked(LocalControllerCertificate).Length == 1);
            var next              = Issued(asked.Asked(LocalControllerCertificate)[0]["csr"]!.Value<String>()!);

            second.TurnsAway      = next.SerialNumber;

            Assert.That((await asked.Ask("CertificateSigned", Signed(next, LocalControllerCertificate)))["status"]?.Value<String>(), Is.EqualTo("Accepted"));

            await Until(() => Default == IdOf(next), "The section naming the new certificate");

            await csms.  Drop();
            await second.Drop();

            await Until(() => IsConnected(one) && csms.Shown.Last() == next.SerialNumber, "The first CSMS being shown the new one");
            await Until(() => NamedBy(other) == before && IsConnected(other),             "The other connection naming the one before", () => $"{NamedBy(other)} / {Default}");

            Assert.Multiple(() => {
                Assert.That(Default,        Is.EqualTo(IdOf(next)), "the connection that got through lost the new certificate");
                Assert.That(NamedBy(one),   Is.Null);
            });

        }

        #endregion

        #region ACSMSThatKnowsNoSuchType_CostsNothing()

        /// <summary>
        /// The CSMS says no to a LocalControllerCertificate: it is asked for as nothing else, the
        /// key made for it is gone again, and what is shown stays.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task ACSMSThatKnowsNoSuchType_CostsNothing(CancellationToken CancellationToken)
        {

            csms.SignCertificateStatus = "Rejected";

            var (connection, before, _) = await Connected(false, Days: 10);

            await Until(() => csms.Requests("SignCertificate").Length == 1 && !WaitingKeys.Any(), "Letting go of the key once the CSMS refused it");

            await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken);

            Assert.Multiple(() => {
                Assert.That(csms.Asked(LocalControllerCertificate),   Has.Length.EqualTo(1));
                Assert.That(csms.Requests("SignCertificate"),         Has.Length.EqualTo(1), "asked for as something else as well");
                Assert.That(Default,                                  Is.EqualTo(before));
                Assert.That(IsConnected(connection),                  Is.True);
                Assert.That(said,                                     Has.Some.Contains($"SignCertificate of a {LocalControllerCertificate}"));
            });

        }

        #endregion

        #region ANodeBelow_IsNotAskedToSign()

        /// <summary>
        /// The connection leads to a node below this controller: that one is not asked to sign
        /// its certificate, however soon it runs out.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task ANodeBelow_IsNotAskedToSign(CancellationToken CancellationToken)
        {

            var (id, _)     = AnIdentity(Days: 10);
            var connection  = AConnection(csms, id, Below: "lc006");

            await Start();

            await Until(() => IsConnected(connection), "Connecting to the node below");

            controller.CertificatesAreLookedAtEvery = TimeSpan.FromMilliseconds(100);

            await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken);

            var (accepted, why) = await controller.AskForItsOwnCertificate("a test asked for it");

            Assert.Multiple(() => {
                Assert.That(csms.Requests("SignCertificate"),  Is.Empty);
                Assert.That(accepted,                          Is.False);
                Assert.That(why,                               Does.StartWith("This local controller makes no wss:// connection"));
            });

        }

        #endregion

        #region EnrollCertificate_GivesTheControllerItsNextCertificate()

        /// <summary>
        /// The CSMS has the controller make the key: asked for under the number of its
        /// EnrollCertificate, and shown once it came. A ChargingStationCertificate it enrolls
        /// none.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task EnrollCertificate_GivesTheControllerItsNextCertificate(CancellationToken CancellationToken)
        {

            var (connection, _, _) = await Connected(false);

            var asAStation  = await csms.Ask("EnrollCertificate", new JObject(new JProperty("requestId", 70), new JProperty("certificateType", CertificateEnrollment.ChargingStationCertificate)));
            var enrolled    = await csms.Ask("EnrollCertificate", new JObject(new JProperty("requestId", 71), new JProperty("certificateType", LocalControllerCertificate)));

            Assert.Multiple(() => {
                Assert.That(asAStation["statusInfo"]?["reasonCode"]?.Value<String>(),  Is.EqualTo(CertificateEnrollment.UnknownCertificateType), asAStation.ToString(Formatting.None));
                Assert.That(enrolled  ["status"]?.Value<String>(),                     Is.EqualTo("Accepted"),                                   enrolled.  ToString(Formatting.None));
            });

            await Until(() => csms.Asked(LocalControllerCertificate).Length == 1, "Asking for the enrolled certificate");

            var asked       = csms.Asked(LocalControllerCertificate)[0];

            Assert.That(asked["requestId"]?.Value<Int32>(), Is.EqualTo(71));

            var next        = Issued(asked["csr"]!.Value<String>()!);
            var answer      = await csms.Ask("CertificateSigned", Signed(next, LocalControllerCertificate, 71));

            Assert.That(answer["status"]?.Value<String>(), Is.EqualTo("Accepted"), answer.ToString(Formatting.None));

            await Until(() => Default == IdOf(next), "Being switched to the enrolled certificate");

            await csms.Drop();

            await Until(() => IsConnected(connection) && csms.Shown.Last() == next.SerialNumber, "Being connected again with the enrolled certificate");

            Assert.That(controller.OCPPConnecting.Enrollments.All, Is.Empty);

        }

        #endregion

        #region ACertificateUnderTheNumberOfAnEnrollment_IsTakenForWhatItIs()

        /// <summary>
        /// The controller asked for its next certificate, and the CSMS has it make a key for its
        /// name servers under the same number: each certificate is taken for what it is.
        /// </summary>
        [Test]
        [CancelAfter(120000)]
        public async Task ACertificateUnderTheNumberOfAnEnrollment_IsTakenForWhatItIs(CancellationToken CancellationToken)
        {

            Assert.That(controller.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                                           { "servers": [ { "address": "127.0.0.1", "port": {{TestPorts.Free()}}, "transport": "TLS" } ] }
                                                                           """),
                                                             out var error),
                        Is.True, error);

            await Connected(false, Days: 10);

            await Until(() => csms.Asked(LocalControllerCertificate).Length == 1, "Asking for the next certificate");

            var own       = csms.Asked(LocalControllerCertificate)[0];
            var number    = own["requestId"]!.Value<Int32>();

            var enrolled  = await csms.Ask("EnrollCertificate", new JObject(
                                                                    new JProperty("requestId",        number),
                                                                    new JProperty("certificateType",  DNSClientCertificate),
                                                                    new JProperty("extensions",       new JArray(new JObject(
                                                                        new JProperty("@context",  CertificateEnrollment.NameServer),
                                                                        new JProperty("critical",  true),
                                                                        new JProperty("servers",   new JArray("dns-1"))
                                                                    )))
                                                                ));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            await Until(() => csms.Asked(DNSClientCertificate).Length == 1, "Asking for the certificate of the name server");

            var next      = Issued(own["csr"]!.Value<String>()!);
            var servers   = Issued(csms.Asked(DNSClientCertificate)[0]["csr"]!.Value<String>()!);

            var first     = await csms.Ask("CertificateSigned", Signed(next,     LocalControllerCertificate,  number));
            var second    = await csms.Ask("CertificateSigned", Signed(servers,  DNSClientCertificate,        number));

            Assert.Multiple(() => {
                Assert.That(first ["status"]?.Value<String>(),  Is.EqualTo("Accepted"), first. ToString(Formatting.None));
                Assert.That(second["status"]?.Value<String>(),  Is.EqualTo("Accepted"), second.ToString(Formatting.None));
            });

            await Until(() => Default == IdOf(next), "Being switched to the new certificate");

        }

        #endregion

        #region ANameServersCertificate_IsRenewedAndEnrolled(Enrolled)

        /// <summary>
        /// The controller asks a name server over TLS, which it shows a certificate no connection
        /// shows: the controller asks for the next one before it runs out, or its CSMS has it
        /// make one - a DNSClientCertificate either way - and the name server is shown it.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        [CancelAfter(120000)]
        public async Task ANameServersCertificate_IsRenewedAndEnrolled(Boolean Enrolled, CancellationToken CancellationToken)
        {

            var (shown, old)   = AnIdentity(Enrolled ? 365 : 10);
            var (above, port)  = await ANameServerOverTLS();

            LetIn(above, old);

            Assert.That(controller.TryUpdateDNSConfiguration(JObject.Parse($$"""
                                                                           { "servers": [ { "address": "127.0.0.1", "port": {{port}}, "transport": "TLS", "certificateId": "{{shown}}" } ] }
                                                                           """),
                                                             out var error),
                        Is.True, error);

            var (connection, own, _) = await Connected(false);

            if (Enrolled)
            {

                var enrolled = await csms.Ask("EnrollCertificate", new JObject(
                                                                       new JProperty("requestId",        81),
                                                                       new JProperty("certificateType",  DNSClientCertificate),
                                                                       new JProperty("extensions",       new JArray(new JObject(
                                                                           new JProperty("@context",  CertificateEnrollment.NameServer),
                                                                           new JProperty("critical",  true),
                                                                           new JProperty("servers",   new JArray("dns-1"))
                                                                       )))
                                                                   ));

                Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            }

            await Until(() => csms.Asked(DNSClientCertificate).Length == 1, "Asking for the next certificate of the name server");

            var next    = Issued(csms.Asked(DNSClientCertificate)[0]["csr"]!.Value<String>()!);

            LetIn(above, next);

            var answer  = await csms.Ask("CertificateSigned", Signed(next, DNSClientCertificate, Enrolled ? 81 : null));

            Assert.That(answer["status"]?.Value<String>(), Is.EqualTo("Accepted"), answer.ToString(Formatting.None));

            await Until(() => controller.NameServerClientCertificateOf(controller.DNSServers[0]) == IdOf(next),
                        "Showing the name server the new certificate",
                        () => $"It is shown {controller.NameServerClientCertificateOf(controller.DNSServers[0])}.");

            Assert.That(above.WebSocketLogins.TryRemoveKeyPin(User_Id.Parse("lc005"), KeyPin.FromCertificate(old).ToCurl(), out error), Is.True, error);

            var answers = (await controller.DNSClient.Query(DNSServiceName.Parse("csms.example.org."), [ DNSResourceRecordTypes.A ], ForceUpdate: true)).Answers;

            Assert.Multiple(() => {
                Assert.That(answers.OfType<A>(),                                 Is.Not.Empty, "the new certificate is not what it is shown");
                Assert.That(Default,                                             Is.EqualTo(own), "the connection shows the name server's certificate");
                Assert.That(IsConnected(connection),                             Is.True);
                Assert.That(csms.Requests("SignCertificate"),                    Has.Length.EqualTo(1));
                Assert.That(WaitingKeys,                                         Is.Empty);
            });

        }

        /// <summary>
        /// Another local controller, which serves DNS over TLS to those whose client certificate
        /// a login of its names, and knows "csms.example.org".
        /// </summary>
        private async Task<(LocalController Node, IPPort Port)> ANameServerOverTLS()
        {

            var zone    = new InMemoryDNSZone().Add(new A(DNSServiceName.Parse("csms.example.org."), DNSQueryClasses.IN, TimeSpan.FromSeconds(1), IPv4Address.Localhost));

            var server  = new DNSServer(new AuthoritativeDNSRequestHandler(zone),
                                        new DNSServerOptions {
                                            UDPUnicastSocket    = new IPSocket(IPv4Address.Localhost, IPPort.Zero),
                                            EnableUDPMulticast  = false,
                                            EnableTCPUnicast    = false
                                        });

            await server.Start();
            disposing.Add(new Stopping(server));

            var shows   = AServerCertificate("lc.example.org");
            var at      = Path.Combine(directory, "above");
            var port    = IPPort.Zero;

            var node    = await TestPorts.StartedOnFreshPorts(() => {

                              port      = TestPorts.Free();

                              TestControllers.Remove(at);

                              var made  = TestControllers.New(at, JObject.Parse($$"""
                                                                                {
                                                                                  "nts": { "groups": { "legal": { "enabled": false } } },
                                                                                  "dns": { "servers": [ { "address": "127.0.0.1", "port": {{server.ActiveUDPUnicastSocket!.Value.Port}} } ],
                                                                                           "tls":     { "enabled": true, "port": {{port}} } }
                                                                                }
                                                                                """));

                              Assert.That(made.Certificates.Import(shows.Export(X509ContentType.Pkcs12), CertificateKind.TLSServerIdentity, null, "dns-tls", out _, out var refused),
                                          Is.True, refused);

                              return made;

                          });

            disposing.Add(node);

            Assert.That(node.DNSOverTLSServedOn, Is.EqualTo(port), node.DNSOverTLSProblem);

            return (node, port);

        }

        private static void LetIn(LocalController Above, X509Certificate2 Certificate)
            => Assert.That(Above.WebSocketLogins.TryAddKeyPin(User_Id.Parse("lc005"), KeyPin.FromCertificate(Certificate).ToCurl(), null, null, I18NString.Create("tests"), null, out _, out var error),
                           Is.True, error);

        private sealed class Stopping(DNSServer Server) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
                => await Server.Stop();
        }

        #endregion

    }

}
