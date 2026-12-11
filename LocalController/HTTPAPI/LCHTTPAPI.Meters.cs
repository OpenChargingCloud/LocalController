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

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.WWCP.Node.Modbus;
using cloud.charging.open.protocols.WWCP.Node.Web;
using cloud.charging.open.protocols.OCPP.Node;

using cloud.charging.open.LocalController.Configuration;

#endregion

namespace cloud.charging.open.LocalController
{

    /// <summary>
    /// The meters this local controller reads (white paper "Secure Modbus",
    /// section 9.7): how each is read, what each measures, and asking one.
    /// </summary>
    public partial class LCHTTPAPI
    {

        #region (private) RegisterMeterRoutes()

        private void RegisterMeterRoutes()
        {

            AddHandler(HTTPPath.Root + "v1/configuration/meters",  GetMeterConfiguration,  HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/configuration/meters",  PutMeterConfiguration,  HTTPMethod.PUT);
            AddHandler(HTTPPath.Root + "v1/status/meters",         GetMeterStates,         HTTPMethod.GET);
            AddHandler(HTTPPath.Root + "v1/meters/modbus",         PostModbusRequest,      HTTPMethod.POST);

            // What the meters measure, on an event of its own: news every
            // second, on the stream every page already follows.
            Controller.MetersChanged += json => Publish("meters", json);

        }

        #endregion


        #region (private) GetMeterConfiguration(Request) / PutMeterConfiguration(Request)

        /// <summary>
        /// GET /api/v1/configuration/meters: how each meter is read, and the
        /// identities of the store it can be shown.
        /// </summary>
        private Task<HTTPResponse> GetMeterConfiguration(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LocalControllerAccess.Meters), false, out _, out var refused))
                return Task.FromResult(refused);

            return Task.FromResult(
                       JSONResponse(Request, HTTPStatusCode.OK, Controller.MetersConfigurationJSON())
                   );

        }

        /// <summary>
        /// PUT /api/v1/configuration/meters with {"id", "host", "port", "unit",
        /// "identities", "purpose", "readingTimeout", and what the meter's
        /// certificate is held to}: add a meter or change how one is read, and
        /// read it so at once; without a host or a URL, stop reading it.
        /// </summary>
        private async Task<HTTPResponse> PutMeterConfiguration(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Edit(LocalControllerAccess.Meters), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var errorResponse))
                return errorResponse;

            Log.Info($"'{user.Id}' is changing how a meter is read.", "meter", "config", "web");

            var (success, error, notSaved) = await Controller.UpdateMeterConfiguration(json, Request.CancellationToken, ChangeOrigin.Web(user.Id.ToString()));

            if (!success)
                return NotChanged(Request, HTTPStatusCode.BadRequest, error ?? "How the meter is read could not be changed.", notSaved);

            return JSONResponse(Request, HTTPStatusCode.OK, Controller.MetersConfigurationJSON());

        }

        #endregion

        #region (private) GetMeterStates(Request)

        /// <summary>
        /// GET /api/v1/status/meters: how each meter is going right now, and
        /// what it measures; every change after that reaches a page as a
        /// "meters" event on the stream.
        /// </summary>
        private Task<HTTPResponse> GetMeterStates(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LocalControllerAccess.Meters), false, out _, out var refused))
                return Task.FromResult(refused);

            return Task.FromResult(
                       JSONResponse(Request, HTTPStatusCode.OK, Controller.MetersStatusJSON())
                   );

        }

        #endregion

        #region (private) PostModbusRequest(Request)

        /// <summary>
        /// POST /api/v1/meters/modbus with {"meter", "function", "address",
        /// "count" | "value" | "values"}: ask a meter one Modbus request, as the
        /// identity this controller is to it for what the request does, and say
        /// what came back.
        /// </summary>
        /// <remarks>
        /// <para>
        /// With any of "unit", "identity", "credentials", "newConnection" or
        /// "timeout" in the body, it is a QueryModbus (white paper "QueryModbus"),
        /// naming the meter by "meter" only: answered as OCPP answers it, with
        /// "status" and, where nothing was sent, "reasonCode" - 404 for
        /// UnknownEVSE and NoMeter, 409 for Busy and NotConnected, 403 for
        /// WriteRoleRequired, 400 for the rest.
        /// </para>
        /// <para>
        /// A read at the permission that reads the meters, a write at the one
        /// that runs them: a register written is a meter changed.
        /// </para>
        /// </remarks>
        private async Task<HTTPResponse> PostModbusRequest(HTTPRequest Request)
        {

            if (!TryAuthorize(Request, Permission.Read(LocalControllerAccess.Meters), true, out var user, out var refused))
                return refused;

            if (!TryParseJSONObject(Request, out var json, out var errorResponse))
                return errorResponse;

            if (OCPPServingNode.ModbusQueryKeys.Any(key => json.ContainsKey(key)))
            {

                if (!OCPPServingNode.TryReadModbusQuery(json, $"web:{user.Id}", out var query, out var unreadable))
                    return JSONResponse(Request, HTTPStatusCode.BadRequest, new JObject(new JProperty("error", unreadable)));

                if (query.Function is ModbusRequest.WriteSingleRegister or ModbusRequest.WriteMultipleRegisters &&
                    !TryAuthorize(Request, Permission.Run(LocalControllerAccess.Meters), true, out _, out refused))
                    return refused;

                var result = await Controller.QueryModbusAsync(query, Request.CancellationToken);

                return JSONResponse(Request,
                                    result.RejectedWith switch {
                                        null                                                                     => HTTPStatusCode.OK,
                                        ModbusQueryRefusals.UnknownEVSE  or ModbusQueryRefusals.NoMeter          => HTTPStatusCode.NotFound,
                                        ModbusQueryRefusals.Busy         or ModbusQueryRefusals.NotConnected     => HTTPStatusCode.Conflict,
                                        ModbusQueryRefusals.WriteRoleRequired                                    => HTTPStatusCode.Forbidden,
                                        _                                                                        => HTTPStatusCode.BadRequest
                                    },
                                    OCPPServingNode.ModbusQueryJSON(result));

            }

            if (!MeterConfiguration.TryReadId(json, "modbus", out var id, out var error) ||
                !ModbusRequest.TryParse(json, out var modbus, out error))
                return JSONResponse(Request, HTTPStatusCode.BadRequest, new JObject(new JProperty("error", error)));

            if (modbus.Operation == ModbusOperation.Write &&
                !TryAuthorize(Request, Permission.Run(LocalControllerAccess.Meters), true, out _, out refused))
                return refused;

            if (Controller.AskMeter(id, modbus, Request.CancellationToken) is not Task<JObject> asking)
                return JSONResponse(Request, HTTPStatusCode.NotFound,
                                    new JObject(new JProperty("error", $"No meter '{id}' is read here, so there is nothing to ask.")));

            if (modbus.Operation == ModbusOperation.Write)
                Log.Notice($"'{user.Id}' asks the meter '{id}': {modbus}.", "meter", "modbus", "web");

            return JSONResponse(Request, HTTPStatusCode.OK, await asking);

        }

        #endregion

    }

}
