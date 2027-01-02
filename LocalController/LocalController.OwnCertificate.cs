/*
 * Copyright (c) 2014-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using System.Diagnostics.CodeAnalysis;

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.Node.Connections;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.LocalController
{

    /// <summary>
    /// The certificate this controller shows its CSMS, asked for and brought over OCPP 2.1
    /// as a LocalControllerCertificate (white paper "Certificate Enrollment over OCPP",
    /// section 6.5).
    /// </summary>
    /// <remarks>
    /// <para>
    /// How it is asked for before it runs out, brought, shown and gone back from is what
    /// every node does - see OCPPServingNode.OwnCertificate.cs of WWCP_OCPP_Node, and
    /// OCPPServingNode.NameServerCertificates.cs for one that only its name servers are
    /// shown. Here is what is a local controller's own: its certificate type, that it is
    /// asked of the CSMS above and of no node below, and that a connection that names no
    /// certificate shows the one the section "csms" chooses for all of them.
    /// </para>
    /// <para>
    /// A certificate type of its own, and no ChargingStationCertificate where the CSMS does
    /// not know it: the CSMS decides which of its CAs vouches for a node that speaks for
    /// all the stations behind it. TriggerMessage of SignChargingStationCertificate asks
    /// for that of a charging station, and is not what this controller answers; its CSMS
    /// has it enroll one with EnrollCertificate.
    /// </para>
    /// </remarks>
    public partial class LocalController
    {

        #region (protected override) OwnCertificateType

        /// <summary>
        /// A local controller asks for the certificate it shows its CSMS as a
        /// LocalControllerCertificate.
        /// </summary>
        protected override OCPPv2_1.CertificateSigningUse? OwnCertificateType
            => OCPPv2_1.CertificateSigningUse.LocalControllerCertificate;

        #endregion

        #region (protected override) AsksForItsCertificateOver(Connection)

        /// <summary>
        /// The CSMS above signs the certificates of this controller, no node below it.
        /// </summary>
        protected override Boolean AsksForItsCertificateOver(ConnectionEntry Connection)
            => !IsBelow(Connection);

        #endregion

        #region (protected override) ShownCertificateOf(Connection)

        /// <summary>
        /// The TLS identity a connection names, or the one the section "csms" chooses for
        /// those that name none.
        /// </summary>
        protected override String? ShownCertificateOf(ConnectionEntry Connection)

            => Connection.CertificateId
                   ?? (csmsSettings.ChosenClientCertificate is String chosen
                           ? ChosenIdentity(chosen)?.Id
                           : null);

        #endregion

        #region (protected override) TryShowOn(Connection, CertificateId, StaysOn, out Error)

        /// <summary>
        /// Have a TLS identity shown on a connection from its next connect on: where the
        /// connection names none, by choosing it in the section "csms".
        /// </summary>
        /// <remarks>
        /// All connections that name none show the same. Where a new certificate got
        /// through on one of them and not on this one, this one names the certificate
        /// before from now on, and the others keep the new one.
        /// </remarks>
        protected override Boolean TryShowOn(ConnectionEntry                   Connection,
                                             String                            CertificateId,
                                             IReadOnlyCollection<String>       StaysOn,
                                             [NotNullWhen(false)] out String?  Error)
        {

            if (Connection.CertificateId is not null                 ||
                csmsSettings.ChosenClientCertificate is null         ||
                StaysOn.Any(id => Connections.CopyOf(id) is { CertificateId: null }))
            {
                return base.TryShowOn(Connection, CertificateId, StaysOn, out Error);
            }

            // Chosen already, for another connection that names none.
            if (ShownCertificateOf(Connection) == CertificateId)
            {
                Error = null;
                return true;
            }

            return TryUpdateCSMSConfiguration(new JObject(new JProperty("clientCertificate", CertificateId)), out Error);

        }

        #endregion

    }

}
