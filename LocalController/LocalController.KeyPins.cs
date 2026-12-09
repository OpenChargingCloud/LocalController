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

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;

using OCPPv2_1    = cloud.charging.open.protocols.OCPPv2_1;
using OCPPv2_1_LC = cloud.charging.open.protocols.OCPPv2_1.LocalController;

using cloud.charging.open.protocols.OCPP.Node;
using cloud.charging.open.protocols.WWCP.Node.Certificates;

#endregion

namespace cloud.charging.open.LocalController
{

    /// <summary>
    /// The key pins of the station port as the CSMS sees them: EVQICtrlr[TLSServer] of this local
    /// controller's own Device Model (Key Pins Specification 0.2, sections 7.2 and 9; Achim,
    /// 2026-12-07) - the pins of every key that has not ended, the one presented now first, and each
    /// key's start, end and creation, its start and its end written by the CSMS.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The keys are the node's certificate store's - the server keys of the listener "ocpp", the
    /// station port - and nothing else's: every read asks the store, so that a key made, or a start or
    /// an end written, on the command line, the page or the JSON API is what the CSMS reads next, and
    /// the CSMS's write is the store's own <c>TrySetServerKeyWindow</c>, the path of
    /// "serverKeys window" and of PATCH /v1/certificates/serverKeys/ocpp/{key}. The Device Model holds
    /// no value of its own.
    /// </para>
    /// <para>
    /// A handshake presents the newest key that is already valid. Nothing is switched: a key whose start
    /// comes is presented from then on by itself, and a start or an end written takes effect at the next
    /// TLS handshake - nothing is closed or restarted, and a station connected with the key before stays
    /// connected. ActiveKeyPin, the key presented now, is read-only.
    /// </para>
    /// <para>
    /// Every change of the key presented that somebody made - a key made, a start or an end written -
    /// is told to the CSMS as the security event ReconfigurationOfSecurityParameters with both key pins:
    /// the CSMS is the one that hands the stations their pins, and has to hear of a change it did not
    /// ask for most of all.
    /// </para>
    /// <para>
    /// Only the CSMS writes: a SetVariables addressed to this controller that comes from a charging
    /// station connected to it is refused at the door, with everything else only the CSMS asks, see
    /// <see cref="CSMSOnlyActions"/>.
    /// Whether the CSMS's signer may change the keys ("certificates:edit") is not checked here, see
    /// <see cref="TLSServerKeys"/>.
    /// </para>
    /// </remarks>
    public partial class LocalController
    {

        #region (private) AttachKeyPins(Node)

        /// <summary>
        /// Give the node EVQICtrlr[TLSServer], read from and written through the station port's key
        /// store.
        /// </summary>
        /// <remarks>
        /// Before the store is made, which is fine: the component reads it at each request, and none
        /// arrives before the controller has started.
        /// </remarks>
        private void AttachKeyPins(OCPPv2_1_LC.TestLocalControllerNode Node)
        {

            // One of its kind: one made for an earlier node is not this controller's.
            Node.RemoveComponent(nameof(OCPPv2_1.EVQICtrlr), OCPPv2_1.EVQICtrlr.TLSServer);

            if (!Node.AddComponent(new OCPPv2_1.EVQICtrlr(new TLSServerKeys(this))))
                Log.Warning($"The OCPP node '{Node.Id}' did not take EVQICtrlr[{OCPPv2_1.EVQICtrlr.TLSServer}]: the CSMS cannot read the key pins of the station port.",
                            "ocpp", "tls");

        }

        #endregion

        #region (protected override) ServerKeySwitched(Before, After)

        /// <summary>
        /// Tell the CSMS that the station port presents another key now, because somebody made a key or
        /// wrote a start or an end: the security event ReconfigurationOfSecurityParameters, with the key
        /// pin before and the one now.
        /// </summary>
        /// <remarks>
        /// Queued by the node, and sent at once where the CSMS is connected. Not waited for: the change
        /// is done, and whoever made it - a command, a page, the CSMS's own SetVariables - is not held up
        /// by a CSMS that is slow to answer. Where the CSMS cannot be reached the event waits in the
        /// node's queue, and the log says what happened in any case. A key whose start comes by itself
        /// raises nothing: the CSMS wrote or read that start.
        /// </remarks>
        protected override void ServerKeySwitched(KeyPin?  Before,
                                                  KeyPin   After)
        {

            var techInfo = $"TLS server key switched: key pin {Before?.ToHex() ?? "none"} -> {After.ToHex()}";

            _ = Task.Run(async () => {
                    try
                    {
                        await lc01.QueueSecurityEventAsync(OCPPv2_1.SecurityEventType.ReconfigurationOfSecurityParameters, techInfo);
                    }
                    catch (Exception e)
                    {
                        Log.Warning($"The change of the server key presented to the key pin {After} could not be told to the CSMS: {e.Message}",
                                    "ocpp", "tls", "csms");
                    }
                });

        }

        #endregion


        #region (internal class) TLSServerKeys

        /// <summary>
        /// EVQICtrlr[TLSServer] over the server keys of the station port, the listener "ocpp" of the
        /// node's certificate store.
        /// </summary>
        /// <remarks>
        /// Internal for the tests, which hand it a key pin of another listener: nothing over OCPP
        /// names a listener.
        /// </remarks>
        internal sealed class TLSServerKeys(LocalController Controller) : OCPPv2_1.IEVQICtrlrSource,
                                                                          OCPPv2_1.ITLSServerKeyWindows
        {

            #region TLSServerVariables

            /// <summary>
            /// Those without an instance (Key Pins Specification 0.2, 7.2) - NextKeyPin of version 0.1 no
            /// more, and ActiveKeyPin read-only.
            /// </summary>
            public IEnumerable<String> TLSServerVariables

                => [ "KeyPins", "KeyCreated", "RawPublicKeys", "ActiveKeyPin" ];

            #endregion

            #region TLSServerValue(Variable)

            /// <summary>
            /// What the store says now. The key presented is the one presented at the next handshake, as
            /// "serverKeys" and the page show it - on a port that is not encrypted yet, the one presented
            /// from the next start: the newest server key of "ocpp" that is valid, or where the port has
            /// none, the key of whatever it presents - a certificate an authority issued for a key made
            /// here.
            /// </summary>
            public String? TLSServerValue(String Variable)
            {

                // Read as one list: the key presented first, then every key
                // that has not ended, so that a change in between cannot show
                // the one without the other.
                var pinned      = Controller.Certificates.PinnedServerKeys(OCPPServingNode.StationListener);
                var serverKey   = pinned.FirstOrDefault();
                var presented   = serverKey is null && Controller.StationCertificate is ListenerCertificate port
                                      ? port.Entry
                                      : null;

                var current     = serverKey?.KeyPin    ?? presented?.KeyPin;
                var createdAt   = serverKey?.CreatedAt ?? presented?.ImportedAt;

                return Variable switch {

                           // The one presented now first (Key Pins Specification, 7.2).
                           "KeyPins"        => serverKey is not null
                                                   ? String.Join(",", pinned.Select(key => key.KeyPin.ToHex()))
                                                   : current?.ToHex() ?? "",

                           "KeyCreated"     => createdAt?.ToISO8601(),
                           "ActiveKeyPin"   => current?.ToHex(),

                           // SslStream offers no raw public keys (paper, 10.3).
                           "RawPublicKeys"  => "Off",

                           _                => null

                       };

            }

            #endregion


            #region TLSServerKeys

            /// <summary>
            /// The key pins of every server key of the station port, ended ones among them.
            /// </summary>
            /// <remarks>
            /// Explicit: a member may not have the name of the class.
            /// </remarks>
            IEnumerable<KeyPin> OCPPv2_1.ITLSServerKeyWindows.TLSServerKeys

                => Controller.Certificates.ServerKeys(OCPPServingNode.StationListener).Select(key => key.KeyPin);

            #endregion

            #region TLSServerKeyValue(KeyPin, Variable)

            /// <summary>
            /// KeyValidFrom, KeyValidUntil or KeyCreated of one server key of the station port, in RFC 3339;
            /// "" for a start or an end it does not have; null for a key pin that is no key of the port.
            /// </summary>
            public String? TLSServerKeyValue(KeyPin  KeyPin,
                                             String  Variable)
            {

                var key = KeyOfThePort(KeyPin);

                if (key is null)
                    return null;

                return Variable switch {
                           "KeyValidFrom"   => key.ValidFrom?. ToISO8601() ?? "",
                           "KeyValidUntil"  => key.ValidUntil?.ToISO8601() ?? "",
                           "KeyCreated"     => key.CreatedAt.  ToISO8601(),
                           _                => null
                       };

            }

            #endregion

            #region SetKeyWindowAsync(KeyPin, Variable, Value, Request, CancellationToken)

            /// <summary>
            /// Write the start or the end of one server key of the station port - through the store, as
            /// "serverKeys window" and the page do.
            /// </summary>
            public Task<OCPPv2_1.StatusInfo?> SetKeyWindowAsync(KeyPin                              KeyPin,
                                                                String                              Variable,
                                                                DateTimeOffset?                     Value,
                                                                OCPPv2_1.CSMS.SetVariablesRequest?  Request,
                                                                CancellationToken                   CancellationToken)
            {

                // Who, as the page and the command line say it: whom the request
                // says it comes from, over the line up to the CSMS.
                var who    = Request is not null
                                 ? $"'{Controller.NameOfTheLine(Request.NetworkPath.Source)}'"
                                 : "The CSMS";

                var where  = $"'EVQICtrlr[TLSServer].{Variable}[{KeyPin.ToHex()}]'";

                if (RefusalOfTheRight(Request) is OCPPv2_1.StatusInfo refusal)
                    return Task.FromResult<OCPPv2_1.StatusInfo?>(refusal);

                var isStart = String.Equals(Variable, "KeyValidFrom",  StringComparison.OrdinalIgnoreCase);
                var isEnd   = String.Equals(Variable, "KeyValidUntil", StringComparison.OrdinalIgnoreCase);

                if (!isStart && !isEnd)
                    return Task.FromResult<OCPPv2_1.StatusInfo?>(
                               new OCPPv2_1.StatusInfo("UnknownVariable", $"{where} cannot be written: only KeyValidFrom and KeyValidUntil can.")
                           );

                // Only a key of the station port: the store knows the keys of
                // every listener, and nothing over OCPP names another one.
                if (KeyOfThePort(KeyPin) is null)
                    return Task.FromResult<OCPPv2_1.StatusInfo?>(
                               new OCPPv2_1.StatusInfo("UnknownVariable", $"{where}: the station port has no server key with that key pin.")
                           );

                if (Controller.Certificates.TrySetServerKeyWindow(KeyPin,
                                                                  SetValidFrom:   isStart,
                                                                  ValidFrom:      isStart ? Value : null,
                                                                  SetValidUntil:  isEnd,
                                                                  ValidUntil:     isEnd   ? Value : null,
                                                                  out var key,
                                                                  out var refusalOfTheStore,
                                                                  out var error))
                {

                    Controller.Log.Notice($"{who} wrote {where} over OCPP: the server key '{key.Id}' of the charging station server is valid {CertificateStore.WindowText(key)} now.",
                                          "ocpp", "tls", "csms");

                    return Task.FromResult<OCPPv2_1.StatusInfo?>(null);

                }

                Controller.Log.Warning($"{who} asked over OCPP to write {where}; nothing was written: {error}",
                                       "ocpp", "tls", "csms");

                return Task.FromResult<OCPPv2_1.StatusInfo?>(
                           new OCPPv2_1.StatusInfo(
                               refusalOfTheStore switch {
                                   ServerKeyRefusal.UnknownKey    => "UnknownVariable",
                                   ServerKeyRefusal.NoValidKey    => "NoValidKey",
                                   ServerKeyRefusal.InvalidValue  => "InvalidValue",
                                   _                              => "InternalError"
                               },
                               $"{where}: nothing was written: {error}"
                           )
                       );

            }

            #endregion

            #region (private) KeyOfThePort(KeyPin)

            /// <summary>
            /// The server key of the station port with the given key pin, or null.
            /// </summary>
            private ServerKey? KeyOfThePort(KeyPin KeyPin)

                => Controller.Certificates.ServerKeys(OCPPServingNode.StationListener).FirstOrDefault(key => key.KeyPin == KeyPin);

            #endregion

            #region (private static) RefusalOfTheRight(Request)

            /// <summary>
            /// Why the sender of the given request may not change the server keys - or null, where it may.
            /// </summary>
            /// <remarks>
            /// <para>
            /// Where the right to change them is to be checked, before the store is touched: a start or an
            /// end changes whom every station of the site trusts, a trust decision like a change of the
            /// certificate store, and is meant to need the right "certificates:edit" of the request's
            /// signer (white paper "Signed OCPP Messages and Signer Roles", Q12, phase 3 - messages to the
            /// local controller itself). Refused then with "NotAuthorized", as a request without that right.
            /// </para>
            /// <para>
            /// Checked before it gets here: the node's signature policy decides each entry of a
            /// SetVariables by the resource of its component, and EVQICtrlr is "certificates"
            /// (LocalController.SignaturePolicy.cs) - in the mode "Enforce" an entry whose signers may not
            /// "certificates:edit" is refused with "NotAuthorized" and never gets here. In the mode "Off",
            /// the default, every SetVariables that reaches this node over its line up to the CSMS may
            /// write - one from a station connected to it never gets here, see CSMSOnlyActions - and only
            /// a window that leaves the port a key valid now, which the store holds it to.
            /// </para>
            /// </remarks>
            private static OCPPv2_1.StatusInfo? RefusalOfTheRight(OCPPv2_1.CSMS.SetVariablesRequest? Request)

                => null;

            #endregion

        }

        #endregion

    }

}
