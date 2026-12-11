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

using System.Diagnostics.CodeAnalysis;

using Newtonsoft.Json.Linq;

using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.OCPP.Node.Serving;

#endregion

namespace cloud.charging.open.LocalController.Configuration
{

    /// <summary>
    /// What a local controller can be told in writing beyond what every node
    /// can: the sections of the configuration file that are its own.
    /// </summary>
    /// <remarks>
    /// One file rather than one per subject, because these settings are read
    /// together, changed together and backed up together - and because the
    /// question "what is this controller configured as" should have one answer
    /// that fits on a screen instead of a directory to go through. The
    /// sections every node has - "dns", "nts" and "certificates" - are in the
    /// same file and are the node's: <see cref="WWCPConfiguration"/> reads
    /// them from the same document, and passes these over.
    ///
    /// Every section is optional and so is every field inside it. A section
    /// that is absent is not a section set to nothing: it means the file has no
    /// opinion, and whatever the controller was handed at construction stands.
    /// A controller handed nothing either falls back to the system default. So
    /// the order is: system default, then what the constructor was given, then
    /// what this file says - each one only where it actually speaks.
    /// </remarks>
    /// <param name="OCPP">Who this local controller says it is when it speaks OCPP.</param>
    /// <param name="OCPPServer">The server the charging stations below it connect to.</param>
    /// <param name="CSMS">The charging station management system above it, and how it is connected to.</param>
    /// <param name="OpenADR">The OpenADR 3 VTN of the grid operator it is connected behind, and how it is asked for limits.</param>
    /// <param name="Meters">The meters it reads, each by its id.</param>
    public sealed record ControllerConfiguration(OCPPConfiguration?        OCPP         = null,
                                                 WebSocketServerConfiguration?  OCPPServer   = null,
                                                 CSMSConfiguration?        CSMS         = null,
                                                 OpenADRConfiguration?     OpenADR      = null,
                                                 MetersConfiguration?      Meters       = null)
    {

        #region Properties

        /// <summary>
        /// Whether this document says anything at all.
        /// </summary>
        public Boolean IsEmpty
            => OCPP is null && OCPPServer is null && CSMS is null && OpenADR is null && Meters is null;

        #endregion


        #region (static) TryParse(JSON, out Configuration, out Error)

        /// <summary>
        /// The whole document, or the one sentence that says what is wrong with it.
        /// </summary>
        /// <remarks>
        /// A section of the wrong kind is an error rather than a section
        /// skipped: <c>"dns": null</c> is a file that has nothing to say about
        /// DNS, but <c>"dns": "google"</c> is a file whose author believed they
        /// had configured something.
        ///
        /// Sections this does not know are passed over without a word: the
        /// node below reads its own from the same document, and a file written
        /// by a newer controller should still start an older one. The file
        /// keeps them either way - see
        /// <see cref="WWCPConfigFile.TryReplaceSection"/>.
        /// </remarks>
        public static Boolean TryParse(JObject                                          JSON,
                                       [NotNullWhen(true)]  out ControllerConfiguration? Configuration,
                                       [NotNullWhen(false)] out String?                  Error)
        {

            Configuration  = null;
            Error          = null;

            #region OCPP

            OCPPConfiguration? ocpp = null;

            if (JSON[OCPPConfiguration.SectionName] is JToken ocppToken && ocppToken.Type != JTokenType.Null)
            {

                if (ocppToken is not JObject ocppJSON)
                {
                    Error = $"'{OCPPConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!OCPPConfiguration.TryParse(ocppJSON, out ocpp, out Error))
                    return false;

            }

            #endregion

            #region OCPP server

            WebSocketServerConfiguration? ocppServer = null;

            if (JSON[WebSocketServerConfiguration.SectionName] is JToken ocppServerToken && ocppServerToken.Type != JTokenType.Null)
            {

                if (ocppServerToken is not JObject ocppServerJSON)
                {
                    Error = $"'{WebSocketServerConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!WebSocketServerConfiguration.TryParse(ocppServerJSON, out ocppServer, out Error, LocalController.LocalControllerKind.Noun))
                    return false;

            }

            #endregion

            #region CSMS

            CSMSConfiguration? csms = null;

            if (JSON[CSMSConfiguration.SectionName] is JToken csmsToken && csmsToken.Type != JTokenType.Null)
            {

                if (csmsToken is not JObject csmsJSON)
                {
                    Error = $"'{CSMSConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!CSMSConfiguration.TryParse(csmsJSON, out csms, out Error))
                    return false;

            }

            #endregion

            #region OpenADR

            OpenADRConfiguration? openADR = null;

            if (JSON[OpenADRConfiguration.SectionName] is JToken openADRToken && openADRToken.Type != JTokenType.Null)
            {

                if (openADRToken is not JObject openADRJSON)
                {
                    Error = $"'{OpenADRConfiguration.SectionName}' must be a JSON object.";
                    return false;
                }

                if (!OpenADRConfiguration.TryParse(openADRJSON, out openADR, out Error))
                    return false;

            }

            #endregion

            #region Meters

            MetersConfiguration? meters = null;

            if (JSON[MetersConfiguration.SectionName] is JToken metersToken && metersToken.Type != JTokenType.Null &&
                !MetersConfiguration.TryParse(metersToken, out meters, out Error))
                return false;

            #endregion

            Configuration = new ControllerConfiguration(ocpp, ocppServer, csms, openADR, meters);
            return true;

        }

        #endregion

        #region ToJSON()

        /// <summary>
        /// The document as it is written to the file.
        /// </summary>
        public JObject ToJSON()
        {

            var json = new JObject();

            if (OCPP is not null)
                json.Add(OCPPConfiguration.SectionName,  OCPP.ToJSON());

            if (OCPPServer is not null)
                json.Add(WebSocketServerConfiguration.SectionName, OCPPServer.ToJSON());

            if (CSMS is not null)
                json.Add(CSMSConfiguration.SectionName, CSMS.ToJSON());

            if (OpenADR is not null)
                json.Add(OpenADRConfiguration.SectionName, OpenADR.ToJSON());

            if (Meters is not null)
                json.Add(MetersConfiguration.SectionName, Meters.ToJSON());

            return json;

        }

        #endregion

        #region (override) ToString()

        public override String ToString()

            => IsEmpty
                   ? "nothing configured"
                   : String.Join(", ",
                         new[] {
                             OCPP       is not null ? OCPP.ToString()        : null,
                             OCPPServer is not null ? OCPPServer.ToString()  : null,
                             OpenADR    is not null ? OpenADR.ToString()     : null,
                             Meters     is not null ? Meters.ToString()      : null
                         }.Where(section => section is not null));

        #endregion

    }

}
