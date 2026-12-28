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

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.PKI;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Certificates;

using CSMS = cloud.charging.open.LocalController.Tests.KeyPinsOverOCPPTests.CSMS;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// EnrollCertificate of a ModbusTLSClientCertificate at a local controller
    /// (white paper "Certificate Enrollment over OCPP", sections 6.2 and 7.2, and
    /// "Secure Modbus", sections 9.4 and 9.7): the CSMS has the controller make the
    /// key its meters are read with, names the meters by their ids, signs what the
    /// controller asks in SignCertificate under the request id of the
    /// EnrollCertificate, and the meters read with it once it comes - over the
    /// controller's real uplink, from a meter on the bench.
    /// </summary>
    [TestFixture]
    public class MeterEnrollmentTests
    {

        #region Data

        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

        private const String ThePassword = "a-password-long-enough-for-ocpp";

        private String           pki         = default!;
        private MeterOnTheBench  meter       = default!;

        private String           directory   = default!;
        private CSMS             csms        = default!;
        private LocalController  controller  = default!;
        private IPPort           csmsPort;
        private Boolean          refuseSigningRequests;

        private readonly ConcurrentQueue<String>  said  = [];

        #endregion

        #region The meter on the bench, once for the fixture

        [OneTimeSetUp]
        public async Task StartTheMeter()
        {

            pki    = TestControllers.TemporaryDirectory("enroll-meter-pki");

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

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task StartAControllerAndACSMS()
        {

            directory              = TestControllers.TemporaryDirectory("enroll-meter");
            Directory.CreateDirectory(directory);

            said.Clear();
            refuseSigningRequests  = false;

            csmsPort               = TestPorts.Free();
            csms                   = new CSMS(csmsPort) {
                                         Answers = action => action == "SignCertificate"
                                                                 ? new JObject(new JProperty("status", refuseSigningRequests ? "Rejected" : "Accepted"))
                                                                 : null
                                     };

            controller             = await TestPorts.StartedOnFreshPorts(() => {

                                         var lc = TestControllers.New(
                                                      directory,
                                                      new JObject(
                                                          new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),
                                                          new JProperty("ocpp", new JObject(new JProperty("nodeId", "lc004"))),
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

                                         Assert.That(lc.TrySetUplinkPassword(User_Id.Parse("lc004"), ThePassword, out var loginError), Is.True, loginError);

                                         return lc;

                                     });

            controller.MeterReadInterval   = TimeSpan.FromMilliseconds(100);
            controller.MeterRetryInterval  = TimeSpan.FromMilliseconds(200);

            await Until(() => controller.CSMSConnected && csms.Connections == 1, "connecting to the CSMS");

        }

        [TearDown]
        public async Task StopIt()
        {

            if (controller is not null)
                await controller.DisposeAsync();

            if (csms is not null)
                await csms.DisposeAsync();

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

        /// <summary>
        /// The meter of the bench, under the given id, with the meters' root and no
        /// identity to read with: it waits for one.
        /// </summary>
        private async Task TheMeterWithoutAnIdentity(String Id = "grid-1")
        {

            Assert.That(controller.Certificates.Import(File.ReadAllBytes(Path.Combine(pki, "ca.crt")), CertificateKind.TLSRoot, null, "meters' root",
                                                       [ LocalController.MeterCertificateUsage ], out _, out var importError),
                        Is.True, importError);

            var (success, error, _) = await controller.UpdateMeterConfiguration(new JObject(
                                                                                    new JProperty("id",       Id),
                                                                                    new JProperty("host",     "127.0.0.1"),
                                                                                    new JProperty("port",     meter.Port.ToUInt16()),
                                                                                    new JProperty("purpose",  "gridConnection")
                                                                                ));

            Assert.That(success, Is.True, error);

            Assert.That(controller.MetersFile.MeterOf(Id), Is.Not.Null);

        }

        private static JObject ModbusExtension(String Role, String Use, JArray? Meters, JArray? EVSEs = null)
        {

            var extension = new JObject(new JProperty("@context",  CertificateEnrollment.ModbusTLS),
                                        new JProperty("critical",  true),
                                        new JProperty("role",      Role),
                                        new JProperty("use",       Use));

            if (Meters is not null)
                extension.Add("meters", Meters);

            if (EVSEs is not null)
                extension.Add("evses", EVSEs);

            return extension;

        }

        private static JObject Enroll(Int32   RequestId,
                                      String  CertificateType,
                                      params JObject[] Extensions)

            => new (
                   new JProperty("requestId",        RequestId),
                   new JProperty("certificateType",  CertificateType),
                   new JProperty("extensions",       new JArray(Extensions))
               );

        private static JObject Enroll(Int32 RequestId, params JObject[] Extensions)
            => Enroll(RequestId, CertificateEnrollment.ModbusTLSClientCertificate, Extensions);

        private static String ReasonOf(JObject Answer)
            => Answer["statusInfo"]?["reasonCode"]?.Value<String>() ?? "";

        /// <summary>
        /// What the CA of the bench's PKI that issues the clients makes of a signing
        /// request - with the role extension the request carries, or without - and
        /// that CA, as a CA hands a chain back.
        /// </summary>
        private String IssuedForTheMeters(String CSR, Boolean WithItsExtensions = true)
        {

            using var issuer   = X509Certificate2.CreateFromPemFile(Path.Combine(pki, "issuing-clients-ca.crt"),
                                                                    Path.Combine(pki, "issuing-clients-ca.key"));

            var request        = CertificateRequest.LoadSigningRequestPem(CSR,
                                                                          HashAlgorithmName.SHA256,
                                                                          WithItsExtensions
                                                                              ? CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions
                                                                              : CertificateRequestLoadOptions.Default);

            using var ecdsa    = issuer.GetECDsaPrivateKey();
            using var rsa      = ecdsa is null ? issuer.GetRSAPrivateKey() : null;

            var generator      = ecdsa is not null
                                     ? X509SignatureGenerator.CreateForECDsa(ecdsa)
                                     : X509SignatureGenerator.CreateForRSA(rsa!, RSASignaturePadding.Pkcs1);

            var notAfter       = new DateTimeOffset(issuer.NotAfter.ToUniversalTime(), TimeSpan.Zero);
            var wanted         = DateTimeOffset.UtcNow.AddDays(200);

            using var issued   = request.Create(issuer.SubjectName,
                                                generator,
                                                DateTimeOffset.UtcNow.AddMinutes(-5),
                                                wanted < notAfter ? wanted : notAfter,
                                                Guid.NewGuid().ToByteArray());

            return issued.ExportCertificatePem() + "\n" + issuer.ExportCertificatePem();

        }

        private JObject? StatusOf(String Id)

            => (controller.MetersStatusJSON()["meters"] as JArray)!.
                   OfType<JObject>().
                   FirstOrDefault(entry => entry.Value<String>("id") == Id);

        private String? StateOf(String Id)
            => StatusOf(Id)?.Value<String>("state");

        private JObject? EntryInTheFile(String Id)

            => (JObject.Parse(File.ReadAllText(controller.ConfigFile.Path))["meters"] as JArray)?.
                   OfType<JObject>().
                   FirstOrDefault(entry => entry.Value<String>("id") == Id);

        private IEnumerable<String> WaitingKeys
            => controller.Certificates.Requests.Select(request => request.Id);

        #endregion


        #region AMetersCertificateIsEnrolled_AndTheMeterIsReadWithIt()

        /// <summary>
        /// The CSMS has the controller make a key with the role ReadOnly for its meter
        /// 'grid-1', which is read with nothing yet: the controller asks for its
        /// certificate in SignCertificate under the request id, and the meter is read
        /// with the certificate CertificateSigned brings, which its entry keeps.
        /// </summary>
        [Test]
        public async Task AMetersCertificateIsEnrolled_AndTheMeterIsReadWithIt()
        {

            await TheMeterWithoutAnIdentity();

            var enrolled = await Asked("EnrollCertificate", Enroll(41, ModbusExtension("ReadOnly", "read", new JArray("GRID-1"))));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            var keyId    = enrolled["identityId"]?.Value<String>();

            await Until(() => csms.Requests("SignCertificate").Length == 1, "asking for the certificate in SignCertificate");

            var asked    = (JObject) csms.Requests("SignCertificate")[0][3];

            Assert.Multiple(() => {
                Assert.That(keyId,                                         Is.Not.Null.And.Not.Empty);
                Assert.That(WaitingKeys,                                   Does.Contain(keyId),  "the key does not wait among the signing requests of the store");
                Assert.That(asked["requestId"]?.Value<Int32>(),            Is.EqualTo(41));
                Assert.That(asked["certificateType"]?.Value<String>(),     Is.EqualTo(CertificateEnrollment.ModbusTLSClientCertificate));
                Assert.That(asked["csr"]?.Value<String>(),                 Does.Contain("BEGIN CERTIFICATE REQUEST"));
                Assert.That(StateOf("grid-1"),                             Is.Not.EqualTo("reading"), "the meter is read with no identity");
            });

            var signed   = await Asked("CertificateSigned", new JObject(
                                                                new JProperty("certificateChain",  IssuedForTheMeters(asked["csr"]!.Value<String>()!)),
                                                                new JProperty("certificateType",   CertificateEnrollment.ModbusTLSClientCertificate),
                                                                new JProperty("requestId",         41)
                                                            ));

            Assert.That(signed["status"]?.Value<String>(), Is.EqualTo("Accepted"), signed.ToString(Formatting.None));

            await Until(() => StateOf("grid-1") == "reading" && EntryInTheFile("grid-1")?["identities"]?["read"]?.Type == JTokenType.String,
                        "reading the meter with the enrolled certificate",
                        () => StatusOf("grid-1") + " " + EntryInTheFile("grid-1"));

            var identity = EntryInTheFile("grid-1")?["identities"]?["read"]?.Value<String>();

            Assert.Multiple(() => {
                Assert.That(controller.Certificates.ByKind(CertificateKind.TLSIdentity).Select(entry => entry.Id),  Does.Contain(identity));
                Assert.That(WaitingKeys,                                                                         Does.Not.Contain(keyId), "the key still waits for its certificate");
                Assert.That(controller.OCPPConnecting.Enrollments.All,                                           Is.Empty);
                Assert.That(EntryInTheFile("grid-1")?["identities"]?["write"]?.Type ?? JTokenType.Null,          Is.EqualTo(JTokenType.Null), "the meter writes with a certificate enrolled to read");
                Assert.That(StatusOf("grid-1")?["reading"]?.Value<String>("serialNumber"),                       Is.EqualTo("GridMeter01"));
            });

        }

        #endregion

        #region ACertificateWithoutTheRoleAskedFor_IsRejected_AndTheKeyWaits()

        /// <summary>
        /// A certificate that does not carry the role the key was enrolled for - a CA
        /// that does not copy the role extension - is rejected with MissingExtension,
        /// and the key goes on waiting for one that does.
        /// </summary>
        [Test]
        public async Task ACertificateWithoutTheRoleAskedFor_IsRejected_AndTheKeyWaits()
        {

            await TheMeterWithoutAnIdentity();

            var enrolled = await Asked("EnrollCertificate", Enroll(42, ModbusExtension("ReadOnly", "read", new JArray("grid-1"))));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            await Until(() => csms.Requests("SignCertificate").Length == 1, "asking for the certificate in SignCertificate");

            var csr      = csms.Requests("SignCertificate")[0][3]!["csr"]!.Value<String>()!;

            var signed   = await Asked("CertificateSigned", new JObject(
                                                                new JProperty("certificateChain",  IssuedForTheMeters(csr, WithItsExtensions: false)),
                                                                new JProperty("certificateType",   CertificateEnrollment.ModbusTLSClientCertificate),
                                                                new JProperty("requestId",         42)
                                                            ));

            var unknown  = await Asked("CertificateSigned", new JObject(
                                                                new JProperty("certificateChain",  IssuedForTheMeters(csr)),
                                                                new JProperty("certificateType",   CertificateEnrollment.ModbusTLSClientCertificate),
                                                                new JProperty("requestId",         43)
                                                            ));

            Assert.Multiple(() => {
                Assert.That(signed["status"]?.Value<String>(),            Is.EqualTo("Rejected"));
                Assert.That(ReasonOf(signed),                             Is.EqualTo(CertificateEnrollment.MissingExtension));
                Assert.That(unknown["status"]?.Value<String>(),           Is.EqualTo("Rejected"), "a certificate under a request id no key waits with was taken");
                Assert.That(WaitingKeys,                                  Does.Contain(enrolled["identityId"]!.Value<String>()));
                Assert.That(controller.OCPPConnecting.Enrollments.All,    Has.Count.EqualTo(1));
                Assert.That(EntryInTheFile("grid-1")?["identities"]?["read"]?.Type ?? JTokenType.Null, Is.EqualTo(JTokenType.Null));
            });

        }

        #endregion

        #region WhatTheMetersCannotTake_IsRefused()

        /// <summary>
        /// A key for a meter this controller does not read, for EVSEs it has not, for
        /// meters named by something other than their ids, for a role no meter knows, for a use that is neither
        /// read nor write, or that is to be kept in a secure element it has not, is not
        /// made - nor one of a certificate type it does not enroll.
        /// </summary>
        [Test]
        public async Task WhatTheMetersCannotTake_IsRefused()
        {

            await TheMeterWithoutAnIdentity();

            var secureElement = new JObject(new JProperty("@context",       CertificateEnrollment.KeyStorage),
                                            new JProperty("secureElement",  "required"));

            var noMeter      = await Asked("EnrollCertificate", Enroll(1, ModbusExtension("ReadOnly",   "read",  new JArray("grid-2"))));
            var evses        = await Asked("EnrollCertificate", Enroll(2, ModbusExtension("ReadOnly",   "read",  new JArray("grid-1"), new JArray(1))));
            var notIds       = await Asked("EnrollCertificate", Enroll(3, ModbusExtension("ReadOnly",   "read",  new JArray(1))));
            var noRole       = await Asked("EnrollCertificate", Enroll(4, ModbusExtension("Superuser",  "read",  new JArray("grid-1"))));
            var noUse        = await Asked("EnrollCertificate", Enroll(5, ModbusExtension("ReadOnly",   "erase", new JArray("grid-1"))));
            var noElement    = await Asked("EnrollCertificate", Enroll(6, ModbusExtension("ReadOnly",   "read",  new JArray("grid-1")), secureElement));
            var noExtension  = await Asked("EnrollCertificate", Enroll(7));
            var noType       = await Asked("EnrollCertificate", Enroll(8, CertificateEnrollment.ChargingStationCertificate));

            Assert.Multiple(() => {
                Assert.That(ReasonOf(noMeter),      Is.EqualTo(CertificateEnrollment.InvalidExtension),        noMeter.    ToString(Formatting.None));
                Assert.That(ReasonOf(evses),        Is.EqualTo(CertificateEnrollment.InvalidExtension),        evses.      ToString(Formatting.None));
                Assert.That(ReasonOf(notIds),       Is.EqualTo(CertificateEnrollment.InvalidExtension),        notIds.     ToString(Formatting.None));
                Assert.That(ReasonOf(noRole),       Is.EqualTo(CertificateEnrollment.InvalidExtension),        noRole.     ToString(Formatting.None));
                Assert.That(ReasonOf(noUse),        Is.EqualTo(CertificateEnrollment.InvalidExtension),        noUse.      ToString(Formatting.None));
                Assert.That(ReasonOf(noElement),    Is.EqualTo(CertificateEnrollment.NoSecureKeyStorage),      noElement.  ToString(Formatting.None));
                Assert.That(ReasonOf(noExtension),  Is.EqualTo(CertificateEnrollment.InvalidExtension),        noExtension.ToString(Formatting.None));
                Assert.That(ReasonOf(noType),       Is.EqualTo(CertificateEnrollment.UnknownCertificateType),  noType.     ToString(Formatting.None));
                Assert.That(WaitingKeys,                                Is.Empty,  "a key was made for what was refused");
                Assert.That(controller.OCPPConnecting.Enrollments.All,  Is.Empty);
                Assert.That(csms.Requests("SignCertificate"),           Is.Empty);
            });

        }

        #endregion

        #region AKeyForNoMeterYet_IsMade_AndAnEmptyListOfEVSEsSaysNothing()

        /// <summary>
        /// An empty list of meters - or none - makes a key no meter takes yet - it is there for
        /// a meter's entry to name -, and an empty list of EVSEs says nothing.
        /// </summary>
        [Test]
        public async Task AKeyForNoMeterYet_IsMade_AndAnEmptyListOfEVSEsSaysNothing()
        {

            var enrolled = await Asked("EnrollCertificate", Enroll(51, ModbusExtension("GridServiceSunSpec", "both", new JArray(), new JArray())));
            var noList   = await Asked("EnrollCertificate", Enroll(52, ModbusExtension("ReadOnly",           "read", null)));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));
            Assert.That(noList  ["status"]?.Value<String>(), Is.EqualTo("Accepted"), noList.  ToString(Formatting.None));

            await Until(() => csms.Requests("SignCertificate").Length == 2, "asking for the certificates in SignCertificate");

            Assert.That(WaitingKeys, Does.Contain(enrolled["identityId"]!.Value<String>()).And.Contain(noList["identityId"]!.Value<String>()));

        }

        #endregion

        #region ARefusedSigningRequest_TakesTheKeyAway()

        /// <summary>
        /// A signing request the CSMS does not take takes the key made for it away
        /// again: nothing waits for a certificate that will not come.
        /// </summary>
        [Test]
        public async Task ARefusedSigningRequest_TakesTheKeyAway()
        {

            await TheMeterWithoutAnIdentity();

            refuseSigningRequests = true;

            var enrolled = await Asked("EnrollCertificate", Enroll(61, ModbusExtension("ReadOnly", "read", new JArray("grid-1"))));

            Assert.That(enrolled["status"]?.Value<String>(), Is.EqualTo("Accepted"), enrolled.ToString(Formatting.None));

            await Until(() => csms.Requests("SignCertificate").Length == 1 &&
                              controller.OCPPConnecting.Enrollments.All.Count == 0 &&
                              !WaitingKeys.Contains(enrolled["identityId"]!.Value<String>()),
                        "letting go of the key of a refused signing request",
                        () => $"waiting keys: {String.Join(", ", WaitingKeys)}; enrollments: {controller.OCPPConnecting.Enrollments.All.Count}");

        }

        #endregion

        #region WhatTheControllerMakes_IsReadInSecurityCtrlr()

        /// <summary>
        /// What the controller makes by EnrollCertificate is read in SecurityCtrlr
        /// (white paper "Certificate Enrollment over OCPP", section 7.4).
        /// </summary>
        [Test]
        public async Task WhatTheControllerMakes_IsReadInSecurityCtrlr()
        {

            async Task<String?> Read(String Variable)
            {

                var answer = await Asked("GetVariables",
                                         new JObject(new JProperty("getVariableData", new JArray(
                                             new JObject(new JProperty("component", new JObject(new JProperty("name", "SecurityCtrlr"))),
                                                         new JProperty("variable",  new JObject(new JProperty("name", Variable))))))));

                return answer["getVariableResult"]?[0]?["attributeValue"]?.Value<String>();

            }

            var types       = await Read("EnrollableCertificateTypes");
            var extensions  = await Read("EnrollmentExtensions");

            Assert.Multiple(() => {
                Assert.That(types?.Split(','),       Is.EquivalentTo(new[] { "LocalControllerCertificate", "ModbusTLSClientCertificate", "ServerCertificate", "DNSClientCertificate" }));
                Assert.That(extensions?.Split(','),  Does.Contain(CertificateEnrollment.ModbusTLS).And.Contain(CertificateEnrollment.Server));
            });

        }

        #endregion

    }

}
