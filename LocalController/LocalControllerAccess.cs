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

using cloud.charging.open.protocols.WWCP.Node.Web;

#endregion

namespace cloud.charging.open.LocalController
{

    /// <summary>
    /// What a local controller adds to the resources every node has, and the
    /// role of whoever runs the site it stands on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The node brings the viewer, who may look at everything, the support,
    /// who sees what is going on and restarts the controller once it is idle,
    /// and the administrators, who may do everything - the certificates included,
    /// which is the one resource nobody else may edit here: somebody who can
    /// add a certificate authority can let in a charging station that nobody
    /// issued a password to, and who this controller is and whom it believes
    /// is decided twice in the life of the box.
    /// </para>
    /// <para>
    /// One thing in the store is no such decision, and is its "run": making a
    /// key the controller connects to its CSMS with, bringing the certificate that
    /// came back for it, and taking a key back that still waits for one.
    /// Whoever runs the site keeps its lines up, and does that as well.
    /// </para>
    /// <para>
    /// The configuration file may add roles to these and say differently what
    /// one of them may do - see the node's "roles" section. What is written
    /// here is what a local controller is when its file says nothing.
    /// </para>
    /// </remarks>
    public static class LocalControllerAccess
    {

        #region Resources

        /// <summary>
        /// The line up to the charging station management system: where it
        /// goes, how it is connected, and what this controller signs in with.
        /// </summary>
        public const String  CSMS      = "csms";

        /// <summary>
        /// The server the charging stations connect to, and which of them may:
        /// its port, the security profiles it accepts, what it logs, the names
        /// it is reachable as - and the charging station logins and their
        /// groups.
        /// </summary>
        /// <remarks>
        /// The logins with the server rather than a resource of their own: a
        /// port nobody may come through is the same as no port, and one
        /// question to whoever runs the site is what the page asks.
        /// </remarks>
        public const String  Stations  = "stations";

        /// <summary>
        /// The grid operator's OpenADR 3 VTN this controller reads its limits
        /// from: where it is, the client ID and secret it signs in with, and
        /// asking it now.
        /// </summary>
        public const String  OpenADR   = "openadr";

        /// <summary>
        /// The meters this controller reads (white paper "Secure Modbus",
        /// section 9.7): read, how each is read and what it measures; edited,
        /// a meter added, changed or taken out; run, a register written by
        /// hand. The administrators', unless the file gives it to a role: the
        /// meter at the grid connection point is what load management and the
        /// grid operator's reports will be told, so pointing it elsewhere is
        /// commissioning, not day-to-day operation.
        /// </summary>
        public const String  Meters    = "meters";

        /// <summary>
        /// Commissioning over SSH, a tool speaking OCPP to this controller on
        /// its own SSH server: read, whether it is served and where; edited,
        /// switched on or off; run, the tool let in. The administrators',
        /// unless the file gives it to a role: whoever speaks OCPP to a
        /// controller may tell it nearly anything its CSMS may.
        /// </summary>
        public const String  Commissioning  = cloud.charging.open.protocols.OCPP.Node.OCPPServingNode.CommissioningResource;

        /// <summary>
        /// All five.
        /// </summary>
        public static readonly IReadOnlyList<String>  Resources = [ CSMS, Stations, OpenADR, Meters, Commissioning ];

        #endregion

        #region Roles

        /// <summary>
        /// Whoever runs the site: may point this controller at other name and
        /// time servers and ask whether they work, may change the line up to
        /// the CSMS and the grid operator's VTN, and adds and takes out charging
        /// stations. It makes the keys the lines up to the CSMS hold up and
        /// brings the certificates that come back for them - and is not let
        /// at the certificates beyond that: whom this controller believes,
        /// and who it is to its charging stations, is the system
        /// administrator's to say.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Day-to-day operation. A local controller in a car park is reached by
        /// whoever runs the site long before it is reached by whoever installed
        /// it, and a name server that moved, or a charging station that was
        /// replaced, is theirs to put right.
        /// </para>
        /// <para>
        /// Restarts and firmware rollouts are the everyday business of the
        /// operator's CSMS too, and what the CSMS signs for this controller is
        /// signed by a role of it (white paper "Signed OCPP Messages and Signer
        /// Roles", section 5.3, Q12): so the CPO restarts it, once it is idle
        /// and at once, has it send a message and report its state again, and
        /// installs its firmware.
        /// </para>
        /// </remarks>
        public static readonly Role  CPO    = new ("cpo",
                                                   [ Permission.Read(Permission.AnyResource),
                                                     Permission.Edit(NodeResources.DNS),
                                                     Permission.Run (NodeResources.DNS),
                                                     Permission.Edit(NodeResources.NTS),
                                                     Permission.Run (NodeResources.NTS),
                                                     Permission.Edit(CSMS),
                                                     Permission.Run (NodeResources.Certificates),
                                                     Permission.Edit(Stations),
                                                     Permission.Edit(OpenADR),
                                                     Permission.Run (OpenADR),
                                                     Permission.Run (NodeResources.Node),
                                                     Permission.Run (NodeResources.Reset),
                                                     Permission.Run (NodeResources.ResetImmediate),
                                                     Permission.Run (NodeResources.State),
                                                     Permission.Edit(NodeResources.Firmware) ],
                                                   "runs the site: its name and time servers, the line up to the CSMS and the keys it connects with, the grid operator's VTN and the charging stations - and restarts the controller and installs its firmware");

        /// <summary>
        /// The one role a local controller adds to the node's.
        /// </summary>
        public static readonly IReadOnlyList<Role>  Roles = [ CPO ];

        #endregion

    }

}
