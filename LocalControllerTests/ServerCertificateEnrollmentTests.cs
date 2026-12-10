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

using System.Net.Security;
using System.Net.Sockets;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Certificates;

using CSMS = cloud.charging.open.LocalController.Tests.KeyPinsOverOCPPTests.CSMS;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// EnrollCertificate of a ServerCertificate for the station port (white paper
    /// "Certificate Enrollment over OCPP", section 6.2): the CSMS has the controller
    /// make a server key, the controller asks for its certificate in SignCertificate,
    /// and CertificateSigned brings it - over the controller's real uplink.
    /// </summary>
    /// <remarks>
    /// The controller 'lc003' has one server key on its station port and connects to a
    /// CSMS of the least kind (<see cref="KeyPinsOverOCPPTests.CSMS"/>), which takes the
    /// controller's signing requests where a test does not have it refuse one.
    /// </remarks>
    public class ServerCertificateEnrollmentTests
    {

        #region Data

        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        private const String ThePassword = "a-password-long-enough-for-ocpp";

        private String           directory   = default!;
        private CSMS             csms        = default!;
        private LocalController  controller  = default!;
        private IPPort           port;
        private IPPort           csmsPort;
        private KeyPin           currentPin  = default!;
        private Int32            refusals;

        private readonly ConcurrentQueue<String>  said       = [];
        private readonly List<IDisposable>        toDispose  = [];

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task StartAControllerWithOneKeyAndACSMS()
        {

            directory   = TestControllers.TemporaryDirectory("enroll-server");
            Directory.CreateDirectory(directory);

            said.Clear();
            refusals    = 0;

            // Before the controller is built: whether the port speaks TLS at all
            // is decided when it starts.
            currentPin  = StationPortCertificates.AServerKey(StationPortCertificates.StoreIn(directory)).KeyPin;

            csmsPort    = TestPorts.Free();
            csms        = new CSMS(csmsPort) {
                              Answers = action => action == "SignCertificate"
                                                      ? Interlocked.Decrement(ref refusals) >= 0
                                                            ? new JObject(new JProperty("status", "Rejected"))
                                                            : new JObject(new JProperty("status", "Accepted"))
                                                      : null
                          };

            controller  = await TestPorts.StartedOnFreshPorts(() => {

                              port   = TestPorts.Free();

                              var lc = TestControllers.New(
                                           directory,
                                           new JObject(
                                               new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),
                                               new JProperty("ocpp", new JObject(new JProperty("nodeId", "lc003"))),
                                               new JProperty("webSocketServer", new JObject(
                                                   new JProperty("enabled",               true),
                                                   new JProperty("address",               "127.0.0.1"),
                                                   new JProperty("port",                  port.ToUInt16()),
                                                   new JProperty("clientAuthentication",  new JArray("httpAuthOverTLS", "tlsClientCertificate"))
                                               )),
                                               new JProperty("csms", new JObject(
                                                   new JProperty("enabled",                true),
                                                   new JProperty("url",                    $"ws://127.0.0.1:{csmsPort}"),
                                                   new JProperty("securityProfile",        1),
                                                   new JProperty("networkingMode",         "standard"),
                                                   new JProperty("reconnectInitialDelay",  1),
                                                   new JProperty("reconnectMaxDelay",      2)
                                               ))
                                           )
                                       );

                              lc.Log.OnLogged += entry => said.Enqueue(entry.Message);

                              Assert.That(lc.TrySetUplinkPassword(User_Id.Parse("lc003"), ThePassword, out var loginError), Is.True, loginError);

                              return lc;

                          });

            await Until(() => controller.CSMSConnected && csms.Connections == 1, "connecting to the CSMS");

            Assert.That(controller.OCPPServerKeyPin, Is.EqualTo(currentPin), "the station port does not present its one key");

        }

        [TearDown]
        public async Task StopIt()
        {

            if (controller is not null)
                await controller.DisposeAsync();

            if (csms is not null)
                await csms.DisposeAsync();

            foreach (var disposable in toDispose)
                disposable.Dispose();

            toDispose.Clear();

            TestControllers.Remove(directory);

        }

        #endregion

        #region (private) Helpers

        private String Log
            => String.Join(Environment.NewLine, said);

        private async Task Until(Func<Boolean> Condition, String What, Func<String>? Otherwise = null)
        {

            var giveUp = DateTimeOffset.UtcNow + Guard;

            while (!Condition())
            {

                if (DateTimeOffset.UtcNow > giveUp)
                    Assert.Fail($"{What} did not happen within {Guard.TotalSeconds} s.{(Otherwise is not null ? " " + Otherwise() : "")}{Environment.NewLine}{Log}");

                await Task.Delay(20);

            }

        }

        /// <summary>
        /// Ask the controller itself, and give back the payload of its answer - or the
        /// frame of a CALLERROR as it came.
        /// </summary>
        private async Task<JObject> Asked(String Action, JObject Payload)
        {

            var answer = await csms.Ask(Action, Payload);

            return answer[0].Value<Int32>() == 3
                       ? (JObject) answer[2]
                       : new JObject(new JProperty("callError", answer));

        }

        private static JObject ServerExtension(JArray Listeners, params JProperty[] More)
        {

            var extension = new JObject(new JProperty("@context",   CertificateEnrollment.Server),
                                        new JProperty("critical",   true),
                                        new JProperty("listeners",  Listeners));

            foreach (var property in More)
                extension.Add(property);

            return extension;

        }

        private static JObject Enroll(Int32    RequestId,
                                      JObject? Extension,
                                      Boolean  WithNames        = true,
                                      String   CertificateType  = CertificateEnrollment.ServerCertificate)
        {

            var enroll = new JObject(new JProperty("requestId",        RequestId),
                                     new JProperty("certificateType",  CertificateType));

            if (WithNames)
                enroll.Add("subjectAltNames", new JObject(new JProperty("dnsNames",     new JArray("lc.example.org")),
                                                          new JProperty("ipAddresses",  new JArray("192.0.2.7"))));

            if (Extension is not null)
                enroll.Add("extensions", new JArray(Extension));

            return enroll;

        }

        private static String ReasonOf(JObject Answer)
            => Answer["statusInfo"]?["reasonCode"]?.Value<String>() ?? "";

        /// <summary>
        /// What a CA made in memory issues for a signing request - with what the
        /// request asked for, or without its extended key usage - and the CA.
        /// </summary>
        private String Issued(String CSR, Boolean AsAServer = true)
        {

            var caKey      = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            toDispose.Add(caKey);

            var caRequest  = new CertificateRequest("CN=Test CSMS server CA", caKey, HashAlgorithmName.SHA256);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));

            var ca         = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(5));
            toDispose.Add(ca);

            var request    = CertificateRequest.LoadSigningRequestPem(CSR, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);

            foreach (var extension in request.CertificateExtensions.ToArray())
                if (extension.Oid?.Value is not ("2.5.29.17" or "2.5.29.15") &&
                    !(AsAServer && extension.Oid?.Value == "2.5.29.37"))
                    request.CertificateExtensions.Remove(extension);

            using var issued = request.Create(ca.SubjectName,
                                              X509SignatureGenerator.CreateForECDsa(caKey),
                                              DateTimeOffset.UtcNow.AddMinutes(-5),
                                              DateTimeOffset.UtcNow.AddDays(200),
                                              Guid.NewGuid().ToByteArray());

            return issued.ExportCertificatePem() + "\n" + ca.ExportCertificatePem();

        }

        /// <summary>
        /// A certificate the CA issues for a key that is none of the controller's.
        /// </summary>
        private String IssuedForAnotherKey()
        {

            using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request     = new CertificateRequest("CN=lc.example.org", other, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.1") ], false));

            return Issued(request.CreateSigningRequestPem());

        }

        /// <summary>
        /// A certificate the CA issues for the controller's own key presented now -
        /// of the controller, and not the key an enrollment waits with.
        /// </summary>
        private String IssuedForTheCurrentKey()
        {

            Assert.That(controller.Certificates.TryCreateServerKeyRequest(currentPin,
                                                                          "lc.example.org",
                                                                          new CertificateRequestAsks(ReachableAs: [ "lc.example.org" ]),
                                                                          out var request,
                                                                          out var error),
                        Is.True, error);

            return Issued(request!.CSR);

        }

        private ServerKey? KeyOf(String? Id)
            => controller.Certificates.ServerKeys(StationPortCertificates.Listener).FirstOrDefault(key => key.Id == Id);

        private IEnumerable<ServerKey> Keys
            => controller.Certificates.ServerKeys(StationPortCertificates.Listener);

        /// <summary>
        /// The key pins of the station port, as the CSMS reads them:
        /// EVQICtrlr[TLSServer].KeyPins.
        /// </summary>
        private async Task<String> KeyPinsOverOCPP()
        {

            var answer = await Asked("GetVariables",
                                     new JObject(new JProperty("getVariableData", new JArray(
                                         new JObject(new JProperty("component", new JObject(new JProperty("name", "EVQICtrlr"), new JProperty("instance", "TLSServer"))),
                                                     new JProperty("variable",  new JObject(new JProperty("name", "KeyPins"))))))));

            return answer["getVariableResult"]?[0]?["attributeValue"]?.Value<String>() ?? "";

        }

        /// <summary>
        /// The key pin of the key the station port presents at a TLS handshake now.
        /// </summary>
        private async Task<KeyPin> PresentedAtAHandshake()
        {

            X509Certificate2? presented = null;

            using var tcp    = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", port.ToUInt16());

            await using var tls = new SslStream(tcp.GetStream(), false, (sender, certificate, chain, errors) => {
                                      presented = certificate is null ? null : new X509Certificate2(certificate);
                                      return true;
                                  });

            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                                                    TargetHost                      = "lc.example.org",
                                                    EnabledSslProtocols             = System.Security.Authentication.SslProtocols.Tls13 |
                                                                                      System.Security.Authentication.SslProtocols.Tls12,
                                                    CertificateRevocationCheckMode  = X509RevocationMode.NoCheck
                                                });

            Assert.That(presented, Is.Not.Null, "no certificate was presented");

            using (presented)
                return KeyPin.FromSubjectPublicKeyInfo(presented!.PublicKey.ExportSubjectPublicKeyInfo());

        }

        #endregion


        #region AServerCertificateIsEnrolled_AndPresentedOnceItsCertificateCame()

        /// <summary>
        /// The CSMS has the controller make a server key for its station port, with
        /// an end: the key is made at once with no start, its key pin is among those
        /// the CSMS reads for the port, and it is not presented; the signing request
        /// goes up with the request id of the EnrollCertificate, is signed with the
        /// key and names the server; the certificate CertificateSigned brings gives
        /// the key the end asked for and no start but when it was made - and the
        /// station port presents it at the next handshake.
        /// </summary>
        [Test]
        public async Task AServerCertificateIsEnrolled_AndPresentedOnceItsCertificateCame()
        {

            var end      = DateTimeOffset.UtcNow.AddDays(300);
            var endText  = end.ToString("yyyy-MM-ddTHH:mm:ssZ");

            var enrolled = await Asked("EnrollCertificate", Enroll(71, ServerExtension(new JArray("ocpp"),
                                                                                       new JProperty("ports",       new JArray(port.ToUInt16())),
                                                                                       new JProperty("validUntil",  endText))));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None) + Environment.NewLine + Log);

            var keyId    = enrolled["identityId"]?.Value<String>();
            var waiting  = KeyOf(keyId);
            var pins     = await KeyPinsOverOCPP();
            var shown    = await PresentedAtAHandshake();

            Assert.Multiple(() => {
                Assert.That(waiting,                                    Is.Not.Null, "no server key of the station port was made");
                Assert.That(waiting?.HasNoStartYet,                     Is.True,     "the key has a start before its certificate came");
                Assert.That(pins,                                       Does.Contain(waiting?.KeyPin.ToHex() ?? "?"), "the CSMS does not read the key's pin");
                Assert.That(controller.OCPPServerKeyPin,                Is.EqualTo(currentPin), "the key is presented in its carrier");
                Assert.That(shown,                                      Is.EqualTo(currentPin), "the key is presented in its carrier");
            });

            await Until(() => csms.Requests("SignCertificate").Length == 1, "asking for the certificate in SignCertificate");

            var asked    = (JObject) csms.Requests("SignCertificate")[0][3];
            var csr      = asked["csr"]!.Value<String>()!;
            var request  = CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
            var names    = request.CertificateExtensions.FirstOrDefault(extension => extension.Oid?.Value == "2.5.29.17");

            Assert.Multiple(() => {
                Assert.That(asked["requestId"]?.Value<Int32>(),           Is.EqualTo(71));
                Assert.That(asked["certificateType"]?.Value<String>(),    Is.EqualTo(CertificateEnrollment.ServerCertificate));
                Assert.That(KeyPin.FromSubjectPublicKeyInfo(request.PublicKey.ExportSubjectPublicKeyInfo()),
                                                                          Is.EqualTo(waiting!.KeyPin), "the request is not of the server key");
                Assert.That(request.SubjectName.Name,                     Does.Contain("lc.example.org"));
                Assert.That(names is null ? "" : new X509SubjectAlternativeNameExtension(names.RawData).EnumerateDnsNames().FirstOrDefault(),
                                                                          Is.EqualTo("lc.example.org"));
            });

            var signed   = await Asked("CertificateSigned", new JObject(new JProperty("certificateChain",  Issued(csr)),
                                                                        new JProperty("certificateType",   CertificateEnrollment.ServerCertificate),
                                                                        new JProperty("requestId",         71)));

            Assert.That(signed["status"]?.Value<String>(), Is.EqualTo("Accepted"), signed.ToString(Formatting.None) + Environment.NewLine + Log);

            var key      = KeyOf(keyId);

            Assert.Multiple(() => {
                Assert.That(key?.HasNoStartYet,                                         Is.False,  "the key got no start once its certificate came");
                Assert.That(key?.ValidFrom,                                             Is.Null,   "the key's start is not when it was made");
                Assert.That(key?.ValidUntil?.ToUnixTimeSeconds(),                       Is.EqualTo(DateTimeOffset.Parse(endText).ToUnixTimeSeconds()));
                Assert.That(controller.Certificates.IssuedFor(key!).Count,              Is.EqualTo(1));
                Assert.That(controller.Certificates.PresentedServerKey(StationPortCertificates.Listener)?.Id,
                                                                                        Is.EqualTo(keyId), "the port does not present the newest valid key");
                Assert.That(controller.OCPPConnecting.Enrollments.All,                  Is.Empty);
            });

            await Until(() => controller.OCPPServerKeyPin == key!.KeyPin, "presenting the enrolled key");

            Assert.That(await PresentedAtAHandshake(), Is.EqualTo(key!.KeyPin), "a handshake is not shown the enrolled key");

        }

        #endregion

        #region AServerCertificate_ForWhatTheControllerCannotServe_IsRefused()

        /// <summary>
        /// A ServerCertificate with no listener, with two, for a listener the
        /// controller has no server keys for, on a port the station port does not
        /// listen on, with no names, or with an end before its start, is refused
        /// with InvalidExtension; a certificate type the controller enrolls none of
        /// with UnknownCertificateType - and no key is made.
        /// </summary>
        [Test]
        public async Task AServerCertificate_ForWhatTheControllerCannotServe_IsRefused()
        {

            var noExtension  = await Asked("EnrollCertificate", Enroll(81, null));
            var two          = await Asked("EnrollCertificate", Enroll(82, ServerExtension(new JArray("ocpp", "https"))));
            var https        = await Asked("EnrollCertificate", Enroll(83, ServerExtension(new JArray("https"))));
            var otherPort    = await Asked("EnrollCertificate", Enroll(84, ServerExtension(new JArray("ocpp"), new JProperty("ports", new JArray(1)))));
            var noNames      = await Asked("EnrollCertificate", Enroll(85, ServerExtension(new JArray("ocpp")), WithNames: false));
            var backwards    = await Asked("EnrollCertificate", Enroll(86, ServerExtension(new JArray("ocpp"),
                                                                                           new JProperty("validFrom",   "2027-06-01T00:00:00Z"),
                                                                                           new JProperty("validUntil",  "2027-01-01T00:00:00Z"))));
            var notATime     = await Asked("EnrollCertificate", Enroll(87, ServerExtension(new JArray("ocpp"), new JProperty("validFrom", "soon"))));
            var station      = await Asked("EnrollCertificate", Enroll(88, null, CertificateType: CertificateEnrollment.ChargingStationCertificate));

            Assert.Multiple(() => {
                foreach (var answer in new[] { noExtension, two, https, otherPort, noNames, backwards, notATime })
                    Assert.That(ReasonOf(answer), Is.EqualTo(CertificateEnrollment.InvalidExtension), answer.ToString(Formatting.None));
                Assert.That(ReasonOf(station),                          Is.EqualTo(CertificateEnrollment.UnknownCertificateType), station.ToString(Formatting.None));
                Assert.That(Keys.Select(key => key.KeyPin),             Is.EqualTo(new[] { currentPin }), "a key was made for what was refused");
                Assert.That(controller.OCPPConnecting.Enrollments.All,  Is.Empty);
                Assert.That(csms.Requests("SignCertificate"),           Is.Empty);
            });

        }

        #endregion

        #region ACertificateThatIsNotTheKeys_IsRejected_AndARefusedSigningRequest_TakesTheKeyAway()

        /// <summary>
        /// A certificate without serverAuth is rejected with MissingExtension, one of
        /// another key - a stranger's, or the controller's own key presented now -
        /// with InvalidCertificate, one under a request id nobody waits
        /// with with UnknownRequest - and the key goes on waiting with no start; a
        /// signing request the CSMS refuses takes its key away again, and so does a
        /// second EnrollCertificate the first one's key.
        /// </summary>
        [Test]
        public async Task ACertificateThatIsNotTheKeys_IsRejected_AndARefusedSigningRequest_TakesTheKeyAway()
        {

            var enrolled = await Asked("EnrollCertificate", Enroll(91, ServerExtension(new JArray("ocpp"))));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None) + Environment.NewLine + Log);

            var keyId    = enrolled["identityId"]?.Value<String>();

            await Until(() => csms.Requests("SignCertificate").Length == 1, "asking for the certificate in SignCertificate");

            var csr      = csms.Requests("SignCertificate")[0][3]!["csr"]!.Value<String>()!;

            var noServer = await Asked("CertificateSigned", new JObject(new JProperty("certificateChain",  Issued(csr, AsAServer: false)),
                                                                        new JProperty("certificateType",   CertificateEnrollment.ServerCertificate),
                                                                        new JProperty("requestId",         91)));

            var another  = await Asked("CertificateSigned", new JObject(new JProperty("certificateChain",  IssuedForAnotherKey()),
                                                                        new JProperty("certificateType",   CertificateEnrollment.ServerCertificate),
                                                                        new JProperty("requestId",         91)));

            var current  = await Asked("CertificateSigned", new JObject(new JProperty("certificateChain",  IssuedForTheCurrentKey()),
                                                                        new JProperty("certificateType",   CertificateEnrollment.ServerCertificate),
                                                                        new JProperty("requestId",         91)));

            var unknown  = await Asked("CertificateSigned", new JObject(new JProperty("certificateChain",  Issued(csr)),
                                                                        new JProperty("certificateType",   CertificateEnrollment.ServerCertificate),
                                                                        new JProperty("requestId",         4711)));

            Assert.Multiple(() => {
                Assert.That(noServer["status"]?.Value<String>(),                Is.EqualTo("Rejected"));
                Assert.That(ReasonOf(noServer),                                 Is.EqualTo(CertificateEnrollment.MissingExtension));
                Assert.That(another["status"]?.Value<String>(),                 Is.EqualTo("Rejected"));
                Assert.That(ReasonOf(another),                                  Is.EqualTo("InvalidCertificate"));
                Assert.That(current["status"]?.Value<String>(),                 Is.EqualTo("Rejected"), "the certificate of another key of the controller was taken for the one enrolled");
                Assert.That(ReasonOf(current),                                  Is.EqualTo("InvalidCertificate"));
                Assert.That(unknown["status"]?.Value<String>(),                 Is.EqualTo("Rejected"));
                Assert.That(ReasonOf(unknown),                                  Is.EqualTo(CertificateEnrollment.UnknownRequest));
                Assert.That(KeyOf(keyId)?.HasNoStartYet,                        Is.True, "the key is gone, or has a start");
                Assert.That(controller.OCPPServerKeyPin,                        Is.EqualTo(currentPin));
                Assert.That(controller.OCPPConnecting.Enrollments.All,          Has.Count.EqualTo(1));
            });

            Interlocked.Exchange(ref refusals, 1);

            var again    = await Asked("EnrollCertificate", Enroll(92, ServerExtension(new JArray("ocpp"))));

            Assert.That(again["status"]?.Value<String>(), Is.EqualTo("Accepted"), again.ToString(Formatting.None) + Environment.NewLine + Log);

            await Until(() => csms.Requests("SignCertificate").Length == 2 &&
                              KeyOf(again["identityId"]?.Value<String>()) is null &&
                              controller.OCPPConnecting.Enrollments.All.Count == 0,
                        "letting go of the key whose signing request was refused, and of the one it replaced",
                        () => $"keys: {String.Join(", ", Keys.Select(key => key.Id))}; enrollments: {controller.OCPPConnecting.Enrollments.All.Count}");

            Assert.That(Keys.Select(key => key.KeyPin), Is.EqualTo(new[] { currentPin }), "the key replaced by the second request is still there");

        }

        #endregion

    }

}
