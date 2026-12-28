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

using System.Globalization;
using System.Security.Cryptography.X509Certificates;

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.PKI;
using org.GraphDefined.Vanaheimr.Hermod.SunSpecModbusTLS.Common;

using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;

using cloud.charging.open.protocols.OCPP;
using cloud.charging.open.protocols.OCPP.Node;
using cloud.charging.open.protocols.OCPP.Node.Serving;

using cloud.charging.open.LocalController.Configuration;

using OCPPv2_1    = cloud.charging.open.protocols.OCPPv2_1;
using OCPPv2_1_LC = cloud.charging.open.protocols.OCPPv2_1.LocalController;

#endregion

namespace cloud.charging.open.LocalController
{

    /// <summary>
    /// EnrollCertificate (white paper "Certificate Enrollment over OCPP", sections 6
    /// and 7.2): the CSMS has this controller make a server key for its station port,
    /// the client certificate its meters are read with over Modbus/TLS, the one it
    /// shows its CSMS, or the one its name servers are shown, and the controller asks
    /// for its certificate in SignCertificate with the request id of the
    /// EnrollCertificate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A ModbusTLSClientCertificate names the meters that take it by their ids, in
    /// "meters" of the extension "modbus-tls": a local controller has no EVSEs. The
    /// key waits among the store's signing requests; once its certificate has come
    /// and is valid, the meters take it as their ReadIdentity, WriteIdentity, or both
    /// (white paper "Secure Modbus", sections 9.4 and 9.7).
    /// </para>
    /// <para>
    /// A server key is made at once with no start, so that its key pin is among those
    /// of the station port from the start (EVQICtrlr[TLSServer].KeyPins) and the
    /// CSMS can hand it to the stations before it is presented. Once CertificateSigned
    /// has brought its certificate, it takes the start and the end of the extension
    /// "server", and is presented from its start on where it is the newest key valid
    /// then (Key Pins Specification 0.2, section 9). Nothing else is switched, ended
    /// or taken out.
    /// </para>
    /// <para>
    /// What every node checks alike - the type, the critical extensions, the
    /// subject - the bridge of WWCP_OCPP_Node has checked before. A key waits for
    /// its certificate at most seven days, one per listener, among the enrollments
    /// of <see cref="OCPPConnecting.Enrollments"/>. This controller speaks OCPP 2.1
    /// alone upwards: its signing requests go over that.
    /// </para>
    /// <para>
    /// The LocalControllerCertificate it shows its CSMS and the DNSClientCertificate its
    /// name servers are shown are enrolled as every node enrolls them - see
    /// OCPPServingNode.Enrollment.cs and OCPPServingNode.NameServerCertificates.cs of
    /// WWCP_OCPP_Node -, and asked for by the controller itself as well before they run
    /// out - see LocalController.OwnCertificate.cs.
    /// </para>
    /// </remarks>
    public partial class LocalController : ICertificateEnrollmentNode
    {

        #region Properties

        /// <summary>
        /// The certificate types this controller makes keys for: the client
        /// certificates it shows its CSMS, its meters and its name servers, and server
        /// keys of its station port.
        /// </summary>
        public IReadOnlyList<String> EnrollableCertificateTypes { get; }

            = [
                  CertificateEnrollment.LocalControllerCertificate,
                  CertificateEnrollment.ModbusTLSClientCertificate,
                  CertificateEnrollment.ServerCertificate,
                  CertificateEnrollment.DNSClientCertificate
              ];

        /// <summary>
        /// The key algorithms this controller makes keys of: those of its
        /// certificate store.
        /// </summary>
        public IReadOnlyList<String> EnrollableKeyAlgorithms
            => [.. KeyAlgorithm.All.Select(algorithm => algorithm.Id)];

        /// <summary>
        /// The JSON-LD contexts of the extensions this controller understands.
        /// </summary>
        public IReadOnlyList<String> EnrollmentExtensions { get; }

            = [
                  CertificateEnrollment.KeyStorage,
                  CertificateEnrollment.KeyUsage,
                  CertificateEnrollment.ModbusTLS,
                  CertificateEnrollment.Server,
                  CertificateEnrollment.NameServer
              ];

        #endregion


        #region UnderstandsExtension(CertificateType, Context)

        /// <summary>
        /// Whether this controller understands the extension of the given
        /// context for the given certificate type.
        /// </summary>
        public Boolean UnderstandsExtension(String  CertificateType,
                                            String  Context)

            => Context switch {
                   CertificateEnrollment.KeyStorage  => EnrollableCertificateTypes.Contains(CertificateType),
                   CertificateEnrollment.KeyUsage    => EnrollableCertificateTypes.Contains(CertificateType),
                   CertificateEnrollment.ModbusTLS   => CertificateType == CertificateEnrollment.ModbusTLSClientCertificate,
                   CertificateEnrollment.Server      => CertificateType == CertificateEnrollment.ServerCertificate,
                   CertificateEnrollment.NameServer  => CertificateType == CertificateEnrollment.DNSClientCertificate,
                   _                                 => false
               };

        #endregion

        #region EnrollCertificateAsync(Ask, CancellationToken = default)

        /// <summary>
        /// Make the key a CSMS asks for, and have its signing request follow.
        /// </summary>
        public Task<CertificateEnrollmentResult> EnrollCertificateAsync(CertificateEnrollmentAsk  Ask,
                                                                        CancellationToken         CancellationToken   = default)
        {

            LetGoOfExpiredEnrollments();

            var storage = Ask.Extension(CertificateEnrollment.KeyStorage)?.Text("secureElement");

            if (storage is not null and not ("required" or "preferred" or "none"))
                return Refused(CertificateEnrollment.InvalidExtension,
                               $"'{storage}' is not how a key is kept: secureElement is required, preferred or none.");

            if (storage == "required")
                return Refused(CertificateEnrollment.NoSecureKeyStorage,
                               "This local controller has no secure element: its keys are kept in its certificate store.");

            return Ask.CertificateType switch {
                       CertificateEnrollment.LocalControllerCertificate  => Task.FromResult(EnrollItsOwnCertificate    (Ask)),
                       CertificateEnrollment.ModbusTLSClientCertificate  => Task.FromResult(EnrollMeterCertificate     (Ask)),
                       CertificateEnrollment.ServerCertificate           => Task.FromResult(EnrollServerCertificate    (Ask)),
                       CertificateEnrollment.DNSClientCertificate        => Task.FromResult(EnrollNameServerCertificate(Ask)),
                       _                                                 => Refused(CertificateEnrollment.UnknownCertificateType,
                                                                                    $"This local controller enrolls no {Ask.CertificateType}.")
                   };

        }

        private static Task<CertificateEnrollmentResult> Refused(String ReasonCode, String Why)
            => Task.FromResult(CertificateEnrollmentResult.Reject(ReasonCode, Why));

        #endregion


        #region (private) EnrollMeterCertificate(Ask)

        /// <summary>
        /// A client certificate with a SunSpec role for the meters this controller
        /// reads over Modbus/TLS (white paper "Secure Modbus", sections 9.4 and 9.7):
        /// once its certificate comes, the meters the extension names by their ids
        /// take it as their ReadIdentity, WriteIdentity, or both.
        /// </summary>
        private CertificateEnrollmentResult EnrollMeterCertificate(CertificateEnrollmentAsk Ask)
        {

            if (Ask.Extension(CertificateEnrollment.ModbusTLS) is not EnrollmentExtension modbus)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"A ModbusTLSClientCertificate says its SunSpec role in the extension '{CertificateEnrollment.ModbusTLS}'.");

            var role = modbus.Text("role");

            // "ReadOnly" as the white paper's example writes it, "ReadOnlySunSpec"
            // as the role extension does.
            if (role is not null && !SunSpecRoles.IsMandatoryRole(role) && SunSpecRoles.IsMandatoryRole(role + "SunSpec"))
                role += "SunSpec";

            if (!SunSpecRoles.IsMandatoryRole(role))
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"'{role}' is none of the SunSpec roles a meter knows: {String.Join(", ", SunSpecRoles.AllMandatory)}.");

            var use = modbus.Text("use") ?? "read";

            if (use is not ("read" or "write" or "both"))
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"'{use}' is not what a meter uses an identity for: read, write or both.");

            // A local controller has no EVSEs: an empty list of them says nothing.
            if (modbus.Properties["evses"] is JToken evses &&
                !(evses is JArray none && none.Count == 0))
            {
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "A local controller has no EVSEs: it names the meters that take the certificate by their ids, in 'meters'.");
            }

            if (modbus.Texts("meters") is not IReadOnlyList<String> ids)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "The meters of a ModbusTLSClientCertificate at a local controller are an array of their ids.");

            var meters = new SortedSet<String>(StringComparer.Ordinal);

            foreach (var id in ids)
            {

                if (metersFile.MeterOf(id) is not MeterConfiguration meter)
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                              $"This local controller reads no meter '{id}'.");

                meters.Add(meter.Id);

            }

            if (!TryAlgorithm(Ask, out var algorithm, out var refused) ||
                !TryKeyUsages(Ask, out var keyUsages, out var extendedKeyUsages, out refused))
                return refused!;

            if (Ask.Replaces is CertificateHash hash && IdentityOf(hash, CertificateKind.TLSIdentity) is null)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificate,
                                                          $"This local controller has no TLS identity of serial number {hash.SerialNumber}.");

            var target  = $"meters:{String.Join(",", meters)}:{use}";

            if (!OCPPConnecting.Enrollments.CanTake(Ask.CertificateType, target))
                return TooMany();

            var subject = Ask.Subject is CertificateSubject asked && !asked.IsEmpty
                              ? DistinguishedName(asked)
                              : $"{lc01.Id}-meter";

            if (!Certificates.TryCreateRequest(CertificateKind.TLSIdentity,
                                               subject,
                                               algorithm,
                                               new CertificateRequestAsks(CSRTemplate.ModbusTLSId, role, keyUsages, extendedKeyUsages),
                                               null,
                                               $"Modbus/TLS {role} (EnrollCertificate {Ask.RequestId})",
                                               out var request,
                                               out var error,
                                               out var notSaved))
            {
                return CertificateEnrollmentResult.Reject(notSaved ? "InternalError" : CertificateEnrollment.InvalidExtension,
                                                          $"No key could be made for '{subject}': {error}");
            }

            if (!KeepWaiting(Ask, target, request.Id))
            {
                Certificates.TryRemoveRequest(request.Id, out _, out _);
                return TooMany();
            }

            SendLater(Ask, () => SendSigningRequest(Ask, request.CSR));

            Log.Notice($"The CSMS had this local controller make the key {request.Id} of a Modbus/TLS client certificate with the role {role} by EnrollCertificate {Ask.RequestId}" +
                       (meters.Count > 0 ? $": the meters {String.Join(", ", meters)} take it to {use} once it comes." : "."),
                       "ocpp", "certificates", "modbus", "security");

            return CertificateEnrollmentResult.Accept(request.Id);

        }

        #endregion

        #region (private) MetersTake(Pending, IdentityId, NotBefore)

        /// <summary>
        /// The meters a ModbusTLSClientCertificate names take its identity, once it
        /// is valid, to read, to write, or both - each where it is still read.
        /// </summary>
        private async Task MetersTake(PendingEnrollment  Pending,
                                      String             IdentityId,
                                      DateTimeOffset     NotBefore)
        {

            var modbus = Pending.Ask.Extension(CertificateEnrollment.ModbusTLS);
            var ids    = modbus?.Texts("meters") ?? [];
            var use    = modbus?.Text("use") ?? "read";

            if (ids.Count == 0)
                return;

            var wait = NotBefore - TimeProvider.GetUtcNow();

            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, TimeProvider);

            var values = new Dictionary<String, String>(StringComparer.OrdinalIgnoreCase);

            if (use is "read"  or "both") values["ReadIdentity"]  = IdentityId;
            if (use is "write" or "both") values["WriteIdentity"] = IdentityId;

            var origin = ChangeOrigin.OCPP("CSMS");

            foreach (var id in ids)
            {

                var (success, notTaken) = await SetMeterVariablesAsync(metersFile.MeterOf(id)?.Id ?? id, values, origin, CancellationToken.None);

                if (success)
                    Log.Notice($"The meter '{id}' {(use == "both" ? "reads and writes" : use + "s")} as '{IdentityId}', enrolled by EnrollCertificate {Pending.RequestId}.",
                               "ocpp", "certificates", "modbus", "security");
                else
                    Log.Warning($"The meter '{id}' could not take the identity '{IdentityId}' enrolled by EnrollCertificate {Pending.RequestId}: {notTaken}",
                                "ocpp", "certificates", "modbus", "security");

            }

        }

        #endregion


        #region (private) EnrollServerCertificate(Ask)

        /// <summary>
        /// A server certificate for the station port, the listener "ocpp": a new
        /// server key beside the keys it has, with no start until its certificate
        /// has come, and then the start and the end of the extension "server".
        /// </summary>
        /// <remarks>
        /// The key is made at once, in a carrier certificate, so that its key pin
        /// is among those of the station port from the start; it is presented only
        /// once its certificate is here, from its start on, where it is the newest
        /// key valid then. A port with no key valid would otherwise present the
        /// carrier, which a station that checks names against its roots refuses.
        /// </remarks>
        private CertificateEnrollmentResult EnrollServerCertificate(CertificateEnrollmentAsk Ask)
        {

            if (Ask.Extension(CertificateEnrollment.Server) is not EnrollmentExtension server)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"A ServerCertificate names the listener that shows it in the extension '{CertificateEnrollment.Server}': ocpp, the station port.");

            if (server.Texts("listeners") is not IReadOnlyList<String> listeners || listeners.Count != 1)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "This local controller takes one listener per ServerCertificate - ocpp: a server key belongs to one listener.");

            if (listeners[0] != "ocpp")
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"This local controller has no listener '{listeners[0]}' with server keys: ocpp, its station port.");

            if (StationPort is not OCPPStationServer door)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "The station port of this local controller is not open: no station would be shown the key.");

            var port = (door.Settings.TCPPort ?? door.Setup.DefaultTCPPort).ToUInt16();

            if (server.Properties["ports"] is not null)
            {

                if (server.Integers("ports") is not IReadOnlyList<Int64> ports)
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                              "The ports of a ServerCertificate are an array of numbers.");

                if (ports.Any(one => one != port))
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                              $"The station port of this local controller has the one port {port}.");

            }

            if (!TryWindowOf(Ask, out var validFrom, out var validUntil, out var refused) ||
                !TryAlgorithm(Ask, out var algorithm, out refused) ||
                !TryKeyUsages(Ask, out var keyUsages, out var extendedKeyUsages, out refused))
                return refused!;

            var names = (Ask.SubjectAltNames?.DNSNames ?? []).Concat(Ask.SubjectAltNames?.IPAddresses ?? []).ToArray();

            if (names.Length == 0)
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          "A ServerCertificate names what the server is reachable as in subjectAltNames: a station checks the name it dialled against them.");

            if (Ask.Replaces is CertificateHash hash)
            {

                if (IdentityOf(hash, CertificateKind.TLSServerIdentity) is not CertificateEntry replaced)
                    return CertificateEnrollmentResult.Reject(CertificateEnrollment.UnknownCertificate,
                                                              $"This local controller has no TLS server identity of serial number {hash.SerialNumber}.");

                // A server key is not replaced (section 6.2): the one named
                // only says what kind of key the new one is.
                algorithm ??= KeyAlgorithmOf(replaced);

            }

            var target = $"server:{StationListener}";

            if (!OCPPConnecting.Enrollments.CanTake(Ask.CertificateType, target))
                return TooMany();

            var subject = Ask.Subject is CertificateSubject asked && !asked.IsEmpty
                              ? DistinguishedName(asked)
                              : names[0];

            if (!Certificates.TryCreateServerKey(StationListener, algorithm, ServerKey.NoStartYet, null, out var key, out var error, out var notSaved))
                return CertificateEnrollmentResult.Reject(notSaved ? "InternalError" : CertificateEnrollment.KeyAlgorithmNotSupported,
                                                          $"No key could be made for the station port: {error}");

            if (!Certificates.TryCreateServerKeyRequest(key.KeyPin,
                                                        subject,
                                                        new CertificateRequestAsks(null, null, keyUsages, extendedKeyUsages, names),
                                                        out var request,
                                                        out error))
            {
                Certificates.Remove(key.CarrierId, out _);
                return CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                          $"No signing request could be made for '{subject}': {error}");
            }

            if (!KeepWaiting(Ask, target, key.Id))
            {
                Certificates.Remove(key.CarrierId, out _);
                return TooMany();
            }

            SendLater(Ask, () => SendSigningRequest(Ask, request.CSR));

            Log.Notice($"The CSMS had this local controller make the server key '{key.Id}' with the key pin {key.KeyPin.ToHex()} for its station port by EnrollCertificate {Ask.RequestId}, " +
                       $"for {String.Join(", ", names)}: it is presented once its certificate has come, {WindowText(validFrom, validUntil)}.",
                       "ocpp", "certificates", "tls", "security");

            return CertificateEnrollmentResult.Accept(key.Id);

        }

        /// <summary>
        /// The start and the end of a ServerCertificate, as its extension
        /// "server" gives them - each null where it gives none.
        /// </summary>
        private Boolean TryWindowOf(CertificateEnrollmentAsk          Ask,
                                    out DateTimeOffset?               ValidFrom,
                                    out DateTimeOffset?               ValidUntil,
                                    out CertificateEnrollmentResult?  Refused)
        {

            ValidFrom   = null;
            ValidUntil  = null;
            Refused     = null;

            var server = Ask.Extension(CertificateEnrollment.Server);

            foreach (var (name, isStart) in new[] { ("validFrom", true), ("validUntil", false) })
            {

                if (server?.Properties[name] is not JToken token || token.Type == JTokenType.Null)
                    continue;

                if (ServerKeyMoment(token) is not DateTimeOffset moment)
                {
                    Refused = CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension,
                                                                 $"'{token}' is no {name}: a date and a time in RFC 3339, such as 2027-01-01T00:00:00Z.");
                    return false;
                }

                if (isStart) ValidFrom  = moment;
                else         ValidUntil = moment;

            }

            if (!ServerKey.TryCheckWindow(ValidFrom, ValidUntil, TimeProvider.GetUtcNow(), out var error))
            {
                Refused = CertificateEnrollmentResult.Reject(CertificateEnrollment.InvalidExtension, error);
                return false;
            }

            return true;

        }

        private static DateTimeOffset? ServerKeyMoment(JToken Token)

            => Token.Type == JTokenType.Date
                   ? Token.ToObject<DateTimeOffset>()
                   : Token.Type == JTokenType.String &&
                     Token.Value<String>() is String text &&
                     text.Contains('T', StringComparison.OrdinalIgnoreCase) &&
                     DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                       ? parsed
                       : null;

        private static String WindowText(DateTimeOffset? ValidFrom, DateTimeOffset? ValidUntil)

            => (ValidFrom  is DateTimeOffset from  ? $"from {from:o}"   : "from then") +
               (ValidUntil is DateTimeOffset until ? $" until {until:o}" : ", with no end");

        #endregion

        #region (private) ServerCertificateCame(Pending, Identity)

        /// <summary>
        /// The certificate of an enrolled server key is here: the key takes the
        /// start and the end the CSMS asked for, and is presented from its start
        /// on where it is the newest key valid then.
        /// </summary>
        private void ServerCertificateCame(PendingEnrollment  Pending,
                                           CertificateEntry?  Identity)
        {

            var key = Certificates.ServerKeys(StationListener).
                                   FirstOrDefault(one => one.Id == Pending.KeyId);

            if (key is null)
            {
                Log.Warning($"The server key '{Pending.KeyId}' of EnrollCertificate {Pending.RequestId} is gone: its certificate is kept, and presented by nothing.",
                            "ocpp", "certificates", "tls", "security");
                return;
            }

            TryWindowOf(Pending.Ask, out var validFrom, out var validUntil, out _);

            if (!Certificates.TrySetServerKeyWindow(key.KeyPin, true, validFrom, true, validUntil, out var changed, out _, out var error))
            {
                Log.Warning($"The server key '{key.Id}' of EnrollCertificate {Pending.RequestId} has its certificate, and could not be given its start and end: {error} It waits with no start.",
                            "ocpp", "certificates", "tls", "security");
                return;
            }

            var presented = Certificates.PresentedServerKey(key.Listener)?.KeyPin == key.KeyPin;

            Log.Notice($"The server key '{key.Id}' of EnrollCertificate {Pending.RequestId} has its certificate{(Identity is not null ? $" '{Identity.Id}'" : "")} " +
                       $"and is valid {CertificateStore.WindowText(changed)}" +
                       (presented ? ": the station port presents it from the next handshake on." : "."),
                       "ocpp", "certificates", "tls", "security");

        }

        #endregion

        #region (protected override) ForgetEnrolledKey(Pending)

        /// <summary>
        /// Let go of the key of an enrollment that gets no certificate: its signing
        /// request, or the server key that waits with no start. One that has its
        /// start is kept.
        /// </summary>
        protected override void ForgetEnrolledKey(PendingEnrollment Pending)
        {

            if (Pending.CertificateType != CertificateEnrollment.ServerCertificate)
            {
                base.ForgetEnrolledKey(Pending);
                return;
            }

            var key = Certificates.ServerKeys(StationListener).
                                   FirstOrDefault(one => one.Id == Pending.KeyId && one.HasNoStartYet);

            if (key is not null)
                Certificates.Remove(key.CarrierId, out _);

        }

        #endregion


        #region (protected override) EnrolledCertificateSigned(Request, Pending)

        /// <summary>
        /// CertificateSigned brings the certificate of a key the CSMS had this
        /// controller make: taken where it is for that key and carries what was
        /// asked for - the SunSpec role of a meter's, serverAuth for a server
        /// key's, clientAuth for a name server's -, and put to use.
        /// </summary>
        protected override OCPPv2_1.CS.CertificateSignedResponse EnrolledCertificateSigned(OCPPv2_1.CSMS.CertificateSignedRequest  Request,
                                                                                           PendingEnrollment                       Pending)
        {

            OCPPv2_1.CS.CertificateSignedResponse Rejected(String ReasonCode, String Why)
            {
                Log.Warning($"A CertificateSigned for EnrollCertificate {Pending.RequestId} was rejected ({ReasonCode}): {Why}", "ocpp", "certificates", "security");
                return new OCPPv2_1.CS.CertificateSignedResponse(Request,
                                                                 OCPPv2_1.CertificateSignedStatus.Rejected,
                                                                 new OCPPv2_1.StatusInfo(ReasonCode, Why.Length > 1024 ? Why[..1024] : Why));
            }

            if (Request.CertificateType is OCPPv2_1.CertificateSigningUse type && type.ToString() != Pending.CertificateType)
                return Rejected(CertificateEnrollment.UnknownRequest,
                                $"The request {Pending.RequestId} waits for a {Pending.CertificateType}, not for a {type}.");

            var chain = Request.CertificateChain.Select(certificate => certificate.Parsed).ToArray();

            if (chain.Length == 0 || chain.Any(certificate => certificate is null))
                return Rejected("InvalidCertificate", "The certificate chain holds something that is no PEM encoded X.509 certificate.");

            var leaf = chain[0]!;

            if (Pending.CertificateType == CertificateEnrollment.ModbusTLSClientCertificate)
                return MeterCertificateSigned(Request, Pending, chain!, Rejected);

            if (Pending.CertificateType == CertificateEnrollment.DNSClientCertificate)
                return NameServerCertificateEnrolled(Request, Pending, chain!, Rejected);

            if (!leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(usage => usage.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.1")))
                return Rejected(CertificateEnrollment.MissingExtension,
                                "The certificate does not say it is a TLS server's (serverAuth), and a ServerCertificate was asked for.");

            var leafKeyId = KeyPin.FromSubjectPublicKeyInfo(leaf.PublicKey.ExportSubjectPublicKeyInfo()).ToHex()[..CertificateEntry.IdLength];

            if (leafKeyId != Pending.KeyId)
                return Rejected("InvalidCertificate",
                                $"The certificate is not that of the server key {Pending.KeyId} the request {Pending.RequestId} waits with.");

            // A server key's certificate renews its carrier, and answers no request.
            if (!Certificates.TryAnswerRequest(String.Join("\n", chain.Select(certificate => certificate!.ExportCertificatePem())),
                                               out var identity,
                                               out _,
                                               out var warnings,
                                               out var error,
                                               out var notSaved))
            {
                return Rejected(notSaved ? "InternalError" : "InvalidCertificate", error ?? "The certificate was not taken.");
            }

            OCPPConnecting.Enrollments.Remove(Pending);

            ServerCertificateCame(Pending, identity);

            if (warnings.Count > 0)
                Log.Notice($"The certificate of the server key {Pending.KeyId} of EnrollCertificate {Pending.RequestId}: {String.Join(" ", warnings)}",
                           "ocpp", "certificates", "security");

            return new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Accepted);

        }

        /// <summary>
        /// The certificate of a meter's key: with the SunSpec role asked for, and of
        /// the key the request waits with - then the meters named take it.
        /// </summary>
        private OCPPv2_1.CS.CertificateSignedResponse MeterCertificateSigned(OCPPv2_1.CSMS.CertificateSignedRequest                       Request,
                                                                             PendingEnrollment                                            Pending,
                                                                             X509Certificate2[]                                           Chain,
                                                                             Func<String, String, OCPPv2_1.CS.CertificateSignedResponse>  Rejected)
        {

            if (Pending.Ask.Extension(CertificateEnrollment.ModbusTLS)?.Text("role") is String asked)
            {

                var role = RoleExtractor.TryExtractRole(Chain[0]);

                if (role != asked && role != asked + "SunSpec")
                    return Rejected(CertificateEnrollment.MissingExtension,
                                    $"The certificate carries {(role is null ? "no SunSpec role" : $"the SunSpec role {role}")}, and the role {asked} was asked for.");

            }

            if (!Certificates.TryAnswerRequest(String.Join("\n", Chain.Select(certificate => certificate.ExportCertificatePem())),
                                               out var identity,
                                               out var keyId,
                                               out var warnings,
                                               out var error,
                                               out var notSaved))
            {
                return Rejected(notSaved ? "InternalError" : "InvalidCertificate", error ?? "The certificate was not taken.");
            }

            if (keyId != Pending.KeyId)
                return Rejected("InvalidCertificate",
                                $"The certificate is not that of the key {Pending.KeyId} the request {Pending.RequestId} waits with" +
                                (keyId is not null ? $", but of the key {keyId}, which keeps it." : "."));

            OCPPConnecting.Enrollments.Remove(Pending);

            if (identity is null)
            {
                Log.Warning($"CertificateSigned brought the certificate of the key {keyId} enrolled by EnrollCertificate {Pending.RequestId}, which this local controller cannot show: {String.Join(" ", warnings)}",
                            "ocpp", "certificates", "modbus", "security");
                return new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Accepted);
            }

            Log.Notice($"CertificateSigned brought the certificate of the key {keyId} enrolled by EnrollCertificate {Pending.RequestId}: the identity '{identity.Id}'" +
                       (warnings.Count > 0 ? $" ({String.Join(" ", warnings)})" : "") + ".",
                       "ocpp", "certificates", "modbus", "security");

            var shown = identity.Id;
            var from  = identity.NotBefore;

            _ = Task.Run(() => MetersTake(Pending, shown, from), CancellationToken.None);

            return new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Accepted);

        }

        /// <summary>
        /// The certificate of a key for name servers: a TLS client's, and of the key the
        /// request waits with - then the name servers it is for are shown it.
        /// </summary>
        private OCPPv2_1.CS.CertificateSignedResponse NameServerCertificateEnrolled(OCPPv2_1.CSMS.CertificateSignedRequest                       Request,
                                                                                    PendingEnrollment                                            Pending,
                                                                                    X509Certificate2[]                                           Chain,
                                                                                    Func<String, String, OCPPv2_1.CS.CertificateSignedResponse>  Rejected)
        {

            if (IsNoTLSClients(Chain[0]))
                return Rejected(CertificateEnrollment.MissingExtension,
                                $"The certificate does not say it is a TLS client's (clientAuth), and a {Pending.CertificateType} was asked for.");

            if (!Certificates.TryAnswerRequest(String.Join("\n", Chain.Select(certificate => certificate.ExportCertificatePem())),
                                               out var identity,
                                               out var keyId,
                                               out var warnings,
                                               out var error,
                                               out var notSaved))
            {
                return Rejected(notSaved ? "InternalError" : "InvalidCertificate", error ?? "The certificate was not taken.");
            }

            if (keyId != Pending.KeyId)
                return Rejected("InvalidCertificate",
                                $"The certificate is not that of the key {Pending.KeyId} the request {Pending.RequestId} waits with" +
                                (keyId is not null ? $", but of the key {keyId}, which keeps it." : "."));

            OCPPConnecting.Enrollments.Remove(Pending);

            if (identity is null)
            {
                Log.Warning($"CertificateSigned brought the certificate of the key {keyId} enrolled by EnrollCertificate {Pending.RequestId}, which this local controller cannot show: {String.Join(" ", warnings)}",
                            "ocpp", "certificates", "dns", "security");
                return new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Accepted);
            }

            Log.Notice($"CertificateSigned brought the certificate of the key {keyId} enrolled by EnrollCertificate {Pending.RequestId}: the identity '{identity.Id}'" +
                       (warnings.Count > 0 ? $" ({String.Join(" ", warnings)})" : "") + ".",
                       "ocpp", "certificates", "dns", "security");

            NameServersTake(Pending, identity);

            return new OCPPv2_1.CS.CertificateSignedResponse(Request, OCPPv2_1.CertificateSignedStatus.Accepted);

        }

        #endregion

    }

}
