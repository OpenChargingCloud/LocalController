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
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Hermod.WebSocket;

using cloud.charging.open.protocols.WWCP.Node.TestKit;

using cloud.charging.open.LocalController.OCPP;
using cloud.charging.open.protocols.OCPP.Node.Serving;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Certificates;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// The key pins of the station port as the CSMS sees them, and each key's start and end as the
    /// CSMS writes them: EVQICtrlr[TLSServer] of the local controller's own Device Model (Key Pins
    /// Specification 0.2, sections 7.2, 9 and 10.3), over the controller's real uplink and real station
    /// connections.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The controller 'lc002' has a server key valid from when it was made and a key whose start lies a
    /// day ahead, connects to a CSMS and lets the stations cs001 and cs002 in by the key pins of their
    /// own keys over wss://. The stations pin the controller by both of its pins, as the CSMS would have
    /// given them before a rollover.
    /// </para>
    /// <para>
    /// The CSMS is of the least kind: a Hermod WebSocket server that answers what the controller sends
    /// and sends the frames a test writes, as they go over the wire. A request addressed to the
    /// controller itself is a plain OCPP frame, the controller's uplink being a standard one; a request
    /// for a station behind it carries its destination, in the frame of the overlay network.
    /// </para>
    /// </remarks>
    public class KeyPinsOverOCPPTests
    {

        #region (class) CSMS

        /// <summary>
        /// A CSMS of the least kind: it takes every request of the controller and answers it with what
        /// is least, keeps what it was sent, and asks the controller what a test tells it to.
        /// </summary>
        internal sealed class CSMS : IAsyncDisposable
        {

            private readonly ConcurrentQueue<JArray>                                received  = new();
            private readonly ConcurrentDictionary<String, TaskCompletionSource<JArray>>  waiting   = new();
            private          Int32                                                   lastId;

            public WebSocketServer  Server  { get; }

            public CSMS(IPPort Port)
            {

                Server = new WebSocketServer(
                             HTTPPort:               Port,
                             RequireAuthentication:  false,
                             SecWebSocketProtocols:  [ "ocpp2.1" ],
                             DisableWebSocketPings:  true
                         );

                Server.OnTextMessageReceived += async (timestamp, server, connection, frame, eventTrackingId, text, cancellationToken) => {

                    var message = Frame(text);

                    received.Enqueue(message);

                    switch (message[0].Value<Int32>())
                    {

                        // A request of the controller's.
                        case 2:
                            var action = message[2].Value<String>() ?? "";
                            await Server.SendTextMessage(connection, new JArray(3, message[1], Answers?.Invoke(action) ?? AnswerTo(action)).ToString(Formatting.None));
                            break;

                        // An answer to one of this CSMS's own.
                        case 3:
                        case 4:
                            if (waiting.TryRemove(message[1].Value<String>() ?? "", out var answer))
                                answer.TrySetResult(message);
                            break;

                    }

                };

                // Not before it hears what comes in: a controller that is calling already sends
                // its first request at once, and one nobody took is neither kept nor answered.
                Server.Start().GetAwaiter().GetResult();

            }

            private static JObject AnswerTo(String Action)

                => Action switch {

                       "BootNotification"  => new JObject(
                                                  new JProperty("status",       "Accepted"),
                                                  new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o")),
                                                  new JProperty("interval",     300)
                                              ),

                       "Heartbeat"         => new JObject(
                                                  new JProperty("currentTime",  DateTimeOffset.UtcNow.ToString("o"))
                                              ),

                       _                   => new JObject()

                   };

            /// <summary>
            /// What it answers a request of the given action with where a test wants
            /// more than the least - null to answer the least.
            /// </summary>
            public Func<String, JObject?>?  Answers  { get; set; }

            /// <summary>
            /// How many connections it has.
            /// </summary>
            public Int32 Connections
                => Server.WebSocketConnections.Count();

            /// <summary>
            /// Send the controller a request and wait for its answer: addressed to the controller itself
            /// where no destination is given, in a plain OCPP frame - or to the given destination behind
            /// it, in the frame of the overlay network, which carries the destination and where the
            /// request comes from.
            /// </summary>
            public async Task<JArray> Ask(String   Action,
                                          JObject  Payload,
                                          String?  Destination   = null)
            {

                var id      = $"csms-{Interlocked.Increment(ref lastId)}";
                var answer  = new TaskCompletionSource<JArray>(TaskCreationOptions.RunContinuationsAsynchronously);

                waiting[id] = answer;

                var frame   = Destination is null
                                  ? new JArray(2, id, Action, Payload)
                                  : new JArray(2, Destination, "CSMS", id, Action, Payload);

                await Server.SendTextMessage(Server.WebSocketConnections.Single(), frame.ToString(Formatting.None));

                if (await Task.WhenAny(answer.Task, Task.Delay(Guard)) != answer.Task)
                    Assert.Fail($"The controller did not answer {Action} {id}.");

                return await answer.Task;

            }

            /// <summary>
            /// The answer to a request of the given id that reached this CSMS without being asked for
            /// here, if any.
            /// </summary>
            public JArray? AnswerOf(String RequestId)
                => received.FirstOrDefault(message => message[0].Value<Int32>() is 3 or 4 &&
                                                      message[1].Value<String>() == RequestId);

            /// <summary>
            /// The requests of the given action the controller sent so far.
            /// </summary>
            public JArray[] Requests(String Action)
                => [.. received.Where(message => message[0].Value<Int32>() == 2 &&
                                                 message[2].Value<String>() == Action)];

            /// <summary>
            /// The first request of the given action whose payload is what is looked for, once there is
            /// one or the given time has passed.
            /// </summary>
            public async Task<JArray?> SentRequest(String                 Action,
                                                   Func<JObject, Boolean>  Wanted,
                                                   TimeSpan               Patience)
            {

                var giveUp = DateTimeOffset.UtcNow + Patience;

                do
                {

                    if (Requests(Action).FirstOrDefault(message => message[3] is JObject payload && Wanted(payload)) is JArray found)
                        return found;

                    await Task.Delay(20);

                }
                while (DateTimeOffset.UtcNow < giveUp);

                return null;

            }

            public ValueTask DisposeAsync()
                => Server.DisposeAsync();

        }

        #endregion

        #region (static) Frame(Text)

        /// <summary>
        /// A frame as it was sent: the dates in it as the strings they were, which Json.NET would
        /// otherwise read as dates and write back in another format.
        /// </summary>
        internal static JArray Frame(String Text)
        {

            using var reader = new JsonTextReader(new StringReader(Text)) { DateParseHandling = DateParseHandling.None };

            return JArray.Load(reader);

        }

        #endregion

        #region Data

        private static readonly TimeSpan Guard            = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan EventPatience    = TimeSpan.FromSeconds(10);

        /// <summary>
        /// How long a security event that should not come is waited for.
        /// </summary>
        private static readonly TimeSpan NoEventPatience  = TimeSpan.FromSeconds(1.5);

        private const String ThePassword = "a-password-long-enough-for-ocpp";

        private String           directory   = default!;
        private CSMS             csms        = default!;
        private LocalController  controller  = default!;
        private IPPort           port;
        private IPPort           csmsPort;
        private Boolean          pinned;

        private KeyPin           currentPin  = default!;
        private KeyPin           nextPin     = default!;
        private DateTimeOffset   nextStart;

        private ECDsa            cs001Key    = default!;
        private ECDsa            cs002Key    = default!;

        private readonly ConcurrentQueue<String>           said          = [];
        private readonly ConcurrentQueue<(String, JArray)>  stationsGot   = [];
        private readonly List<IDisposable>                  made          = [];
        private readonly List<WebSocketClient>              clients       = [];

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public async Task StartAControllerWithTwoKeysAndACSMS()
        {

            directory = TestControllers.TemporaryDirectory("keypins-ocpp");
            Directory.CreateDirectory(directory);

            said.       Clear();
            stationsGot.Clear();

            cs001Key  = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            cs002Key  = ECDsa.Create(ECCurve.NamedCurves.nistP256);

            #region The server key and one whose start lies ahead, made before anything starts

            // Before the controller is built, because whether the port speaks
            // TLS at all is decided when it starts.
            // The server keys of the station port, the listener "ocpp" of the
            // node's store.
            var keys     = StationPortCertificates.StoreIn(directory);

            currentPin   = StationPortCertificates.AServerKey(keys).KeyPin;

            // To the second, as the CSMS reads and writes it.
            nextStart    = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds());

            Assert.That(keys.TryCreateServerKey(StationPortCertificates.Listener, null, nextStart, null, out var next, out var nextError), Is.True, nextError);

            nextPin      = next!.KeyPin;

            #endregion

            csmsPort      = TestPorts.Free();

            csms          = new CSMS(csmsPort);

            pinned        = false;

            controller    = await StartTheController();

            var giveUp = DateTimeOffset.UtcNow + Guard;

            while (DateTimeOffset.UtcNow < giveUp && !(controller.CSMSConnected && csms.Connections == 1))
                await Task.Delay(50);

            Assert.Multiple(() => {
                Assert.That(controller.CSMSConnected,  Is.True, Log);
                Assert.That(csms.Connections,          Is.EqualTo(1));
                Assert.That(controller.OCPPServerTLS,  Is.True, "a controller with a server key is not encrypted");
            });

        }

        #region (private) StartTheController()

        /// <summary>
        /// Start the controller 'lc002' in the directory of the test, with its CSMS at the port of the
        /// test - whether a CSMS listens there or not.
        /// </summary>
        private Task<LocalController> StartTheController()

            => TestPorts.StartedOnFreshPorts(() => {

                port      = TestPorts.Free();

                var lc    = TestControllers.New(
                                directory,
                                new JObject(

                                    new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),
                                    new JProperty("ocpp", new JObject(new JProperty("nodeId", "lc002"))),

                                    new JProperty("webSocketServer", new JObject(
                                        new JProperty("enabled",           true),
                                        new JProperty("address",           "127.0.0.1"),
                                        new JProperty("port",              port.ToUInt16()),
                                        new JProperty("clientAuthentication",  new JArray("httpAuthOverTLS", "tlsClientCertificate"))
                                    )),

                                    new JProperty("csms", new JObject(
                                        new JProperty("enabled",                true),
                                        new JProperty("url",                    $"ws://127.0.0.1:{csmsPort}"),
                                        new JProperty("securityProfile",        1),
                                        // The CSMS here speaks the plain OCPP frame alone.
                                        new JProperty("networkingMode",         "standard"),
                                        new JProperty("reconnectInitialDelay",  1),
                                        new JProperty("reconnectMaxDelay",      2)
                                    ))

                                )
                            );

                lc.Log.OnLogged += entry => said.Enqueue(entry.Message);

                Assert.That(lc.TrySetUplinkPassword(User_Id.Parse("lc002"), ThePassword, out var loginError), Is.True, loginError);

                // The key pins are kept in the logins file of the directory, which a
                // start given up on for a taken port leaves behind: a second attempt
                // reads them back, and would be told they are there already.
                if (!pinned)
                {
                    Assert.That(lc.WebSocketLogins.TryAddKeyPin(User_Id.Parse("cs001"), KeyPin.FromKey(cs001Key).ToHex(), "bay 1", null, null, null, out _, out var error1), Is.True, error1);
                    Assert.That(lc.WebSocketLogins.TryAddKeyPin(User_Id.Parse("cs002"), KeyPin.FromKey(cs002Key).ToHex(), "bay 2", null, null, null, out _, out var error2), Is.True, error2);
                    pinned = true;
                }

                return lc;

            });

        #endregion

        [TearDown]
        public async Task StopIt()
        {

            foreach (var client in clients)
            {
                try
                {
                    await client.DisposeAsync();
                }
                catch
                { }
            }

            clients.Clear();

            if (controller is not null)
                await controller.DisposeAsync();

            if (csms is not null)
                await csms.DisposeAsync();

            foreach (var disposable in made)
                disposable.Dispose();

            made.Clear();

            cs001Key?.Dispose();
            cs002Key?.Dispose();

            TestControllers.Remove(directory);

        }

        #endregion


        #region (private) Certificate(Key, CommonName)

        /// <summary>
        /// A self-signed client certificate for the given key, as a station without a certificate
        /// authority has one.
        /// </summary>
        private X509Certificate2 Certificate(ECDsa   Key,
                                             String  CommonName)
        {

            var request = new CertificateRequest($"CN={CommonName}", Key, HashAlgorithmName.SHA256);

            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([ new Oid("1.3.6.1.5.5.7.3.2") ], false));

            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

            // SChannel wants a key it can find again: out to PKCS#12 and back.
            var usable = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx, "x"), "x", X509KeyStorageFlags.UserKeySet);

            made.Add(usable);

            return usable;

        }

        #endregion

        #region (private) Connect(Station, Key, params Pins)

        /// <summary>
        /// A charging station connecting to its path over wss://, checking the controller by the given
        /// key pins alone - what it was answered, and which key the controller presented. It answers
        /// what the controller forwards to it as a station without EVQICtrlr does.
        /// </summary>
        private async Task<(WebSocketClient Client, HTTPStatusCode? Status, KeyPinValidation[] Validations)> Connect(String           Station,
                                                                                                                     ECDsa            Key,
                                                                                                                     params KeyPin[]  Pins)
        {

            var told         = new ConcurrentQueue<KeyPinValidation>();
            var certificate  = Certificate(Key, "station.invalid");

            var client       = new WebSocketClient(
                                   URL.Parse($"wss://127.0.0.1:{port}/{Station}"),
                                   SecWebSocketProtocols:       [ "ocpp2.1" ],
                                   RemoteCertificateValidator:  KeyPinValidator.ForServerCertificates<IWebSocketClient>(
                                                                    KeyPinPolicy.PinnedTo(Pins),
                                                                    told.Enqueue
                                                                ),
                                   LocalCertificateSelector:    (sender, targetHost, localCertificates, remoteCertificate, acceptableIssuers) => certificate,
                                   ClientCertificates:          [ certificate ],
                                   DisableWebSocketPings:       true,
                                   ConnectTimeout:              TimeSpan.FromSeconds(10)
                               );

            clients.Add(client);

            client.OnTextMessageReceived += async (timestamp, sender, connection, frame, eventTrackingId, text, cancellationToken) => {

                var message = Frame(text);

                stationsGot.Enqueue((Station, message));

                if (message.Count == 4 && message[0].Value<Int32>() == 2 && message[3] is JObject payload)
                    await sender.SendTextMessage(new JArray(3, message[1], StationAnswerTo(message[2].Value<String>() ?? "", payload)).ToString(Formatting.None));

            };

            try
            {

                var connect = client.Connect();

                if (await Task.WhenAny(connect, Task.Delay(Guard)) != connect)
                    Assert.Fail("Connect() did not return.");

                var (_, response) = await connect;

                return (client, response?.HTTPStatusCode, [.. told]);

            }
            catch (Exception)
            {
                // Refused during the handshake: no answer at all, which is not
                // a 101 either.
                return (client, null, [.. told]);
            }

        }

        /// <summary>
        /// What a station that has no EVQICtrlr answers: SetVariables of it is an unknown component.
        /// </summary>
        private static JObject StationAnswerTo(String   Action,
                                               JObject  Payload)

            => Action == "SetVariables"
                   ? new JObject(
                         new JProperty("setVariableResult", new JArray(
                             (Payload["setVariableData"] as JArray ?? []).OfType<JObject>().Select(data => new JObject(
                                 new JProperty("attributeStatus",  "UnknownComponent"),
                                 new JProperty("component",        data["component"]),
                                 new JProperty("variable",         data["variable"])
                             ))
                         ))
                     )
                   : new JObject();

        #endregion

        #region (private) StillUp(Client)

        /// <summary>
        /// Whether the given station's connection still carries frames both ways: a ping, answered.
        /// </summary>
        private static async Task<Boolean> StillUp(WebSocketClient Client)
        {

            var payload  = RandomNumberGenerator.GetBytes(8);
            var pong     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Task OnPong(DateTimeOffset timestamp, WebSocketClient client, WebSocketClientConnection connection, WebSocketFrame frame, EventTracking_Id eventTrackingId, Byte[] message, CancellationToken cancellationToken)
            {
                if (message.AsSpan().SequenceEqual(payload))
                    pong.TrySetResult();
                return Task.CompletedTask;
            }

            Client.OnPongMessageReceived += OnPong;

            try
            {

                await Client.SendWebSocketFrame(WebSocketFrame.Ping(payload, WebSocketFrame.Fin.Final, WebSocketFrame.MaskStatus.On, RandomNumberGenerator.GetBytes(4)));

                return await Task.WhenAny(pong.Task, Task.Delay(TimeSpan.FromSeconds(10))) == pong.Task;

            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                Client.OnPongMessageReceived -= OnPong;
            }

        }

        #endregion

        #region (private) GetTLSServer() / GetKeyWindows(Pins) / SetKeyWindow(Variable, Pin, Value, Destination = null)

        /// <summary>
        /// GetVariables of every variable of EVQICtrlr[TLSServer] without an instance, and of NextKeyPin
        /// of version 0.1, from the controller itself: variable name to (status, value).
        /// </summary>
        private async Task<Dictionary<String, (String? Status, String? Value)>> GetTLSServer()
        {

            var answer = await csms.Ask(
                                   "GetVariables",
                                   new JObject(
                                       new JProperty("getVariableData", new JArray(
                                           new[] { "KeyPins", "NextKeyPin", "KeyCreated", "RawPublicKeys", "ActiveKeyPin" }.Select(variable => new JObject(
                                               new JProperty("component", EVQICtrlrTLSServer),
                                               new JProperty("variable",  new JObject(new JProperty("name", variable)))
                                           ))
                                       ))
                                   )
                               );

            Assert.That(answer[0].Value<Int32>(), Is.EqualTo(3), answer.ToString(Formatting.None));

            return (answer[2]?["getVariableResult"] as JArray ?? []).
                       OfType<JObject>().
                       ToDictionary(result => result["variable"]?["name"]?.Value<String>() ?? "",
                                    result => (result["attributeStatus"]?.Value<String>(),
                                               result["attributeValue"]?. Value<String>()));

        }

        /// <summary>
        /// GetVariables of KeyValidFrom, KeyValidUntil and KeyCreated of each of the given key pins, from
        /// the controller itself: "variable[pin]" to (status, value).
        /// </summary>
        private async Task<Dictionary<String, (String? Status, String? Value)>> GetKeyWindows(params KeyPin[] Pins)
        {

            var answer = await csms.Ask(
                                   "GetVariables",
                                   new JObject(
                                       new JProperty("getVariableData", new JArray(
                                           Pins.SelectMany(pin => new[] { "KeyValidFrom", "KeyValidUntil", "KeyCreated" }.Select(variable => new JObject(
                                               new JProperty("component", EVQICtrlrTLSServer),
                                               new JProperty("variable",  new JObject(new JProperty("name",     variable),
                                                                                      new JProperty("instance", pin.ToHex())))
                                           )))
                                       ))
                                   )
                               );

            Assert.That(answer[0].Value<Int32>(), Is.EqualTo(3), answer.ToString(Formatting.None));

            return (answer[2]?["getVariableResult"] as JArray ?? []).
                       OfType<JObject>().
                       ToDictionary(result => $"{result["variable"]?["name"]?.Value<String>()}[{result["variable"]?["instance"]?.Value<String>()}]",
                                    result => (result["attributeStatus"]?.Value<String>(),
                                               result["attributeValue"]?. Value<String>()));

        }

        /// <summary>
        /// SetVariables of EVQICtrlr[TLSServer].Variable[Pin] - KeyValidFrom or KeyValidUntil of a key, or
        /// ActiveKeyPin without a pin - to the given value: the result's status, reason code and
        /// additional info.
        /// </summary>
        private async Task<(String? Status, String? Reason, String? Info)> SetKeyWindow(String   Variable,
                                                                                      KeyPin?  Pin,
                                                                                      String   Value,
                                                                                      String?  Destination   = null)
        {

            var answer = await csms.Ask("SetVariables", KeyWindowPayload(Variable, Pin, Value), Destination);

            Assert.That(answer[0].Value<Int32>(), Is.EqualTo(3), answer.ToString(Formatting.None));

            var result = (answer[2]?["setVariableResult"] as JArray)?.OfType<JObject>().Single();

            return (result?["attributeStatus"]?.Value<String>(),
                    result?["attributeStatusInfo"]?["reasonCode"]?.    Value<String>(),
                    result?["attributeStatusInfo"]?["additionalInfo"]?.Value<String>());

        }

        /// <summary>
        /// The payload of a SetVariables of EVQICtrlr[TLSServer].Variable[Pin] to the given value.
        /// </summary>
        private static JObject KeyWindowPayload(String   Variable,
                                                KeyPin?  Pin,
                                                String   Value)

            => new (
                   new JProperty("setVariableData", new JArray(
                       new JObject(
                           new JProperty("attributeValue",  Value),
                           new JProperty("component",       EVQICtrlrTLSServer),
                           new JProperty("variable",        Pin is null
                                                                ? new JObject(new JProperty("name", Variable))
                                                                : new JObject(new JProperty("name", Variable), new JProperty("instance", Pin.ToHex())))
                       )
                   ))
               );

        private static JObject EVQICtrlrTLSServer
            => new (new JProperty("name", "EVQICtrlr"), new JProperty("instance", "TLSServer"));

        /// <summary>
        /// A moment as the CSMS writes it: RFC 3339 in UTC, to the second.
        /// </summary>
        private static String RFC3339(DateTimeOffset Moment)
            => Moment.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");

        /// <summary>
        /// A moment that has passed, and is after the start of the key presented now - to the second,
        /// as the CSMS writes it: a start written there makes a key the newest one valid, an end written
        /// there ends the key presented now.
        /// </summary>
        private async Task<DateTimeOffset> AMomentThatHasCome()
        {

            var moment = DateTimeOffset.FromUnixTimeSeconds(KeyOf(currentPin).CreatedAt.ToUnixTimeSeconds() + 1);

            while (DateTimeOffset.UtcNow <= moment)
                await Task.Delay(50);

            return moment;

        }

        /// <summary>
        /// The window of a server key of the station port, as the store holds it now.
        /// </summary>
        private ServerKey KeyOf(KeyPin Pin)
            => controller.Certificates.ServerKeys(StationPortCertificates.Listener).Single(key => key.KeyPin == Pin);

        /// <summary>
        /// The answer to a station's own request of the given id, once there is one or the guard has
        /// passed - wherever the controller sent it: to the station, or to whom the request said it came
        /// from.
        /// </summary>
        private async Task<JArray?> AnswerTo(String RequestId)
        {

            var giveUp = DateTimeOffset.UtcNow + Guard;

            do
            {

                var answer = stationsGot.FirstOrDefault(got => got.Item2[0].Value<Int32>() is 3 or 4 &&
                                                               got.Item2[1].Value<String>() == RequestId).Item2
                                 ?? csms.AnswerOf(RequestId);

                if (answer is not null)
                    return answer;

                await Task.Delay(20);

            }
            while (DateTimeOffset.UtcNow < giveUp);

            return null;

        }

        #endregion

        #region (private) KeySwitchEvents(Within) / Registered / Log / APin()

        /// <summary>
        /// The security events ReconfigurationOfSecurityParameters the CSMS got, once there is one or the
        /// given time has passed.
        /// </summary>
        private async Task<String[]> KeySwitchEvents(TimeSpan Within)
        {

            await csms.SentRequest("SecurityEventNotification",
                                   payload => payload["type"]?.Value<String>() == "ReconfigurationOfSecurityParameters",
                                   Within);

            return [.. csms.Requests("SecurityEventNotification").
                            Select(request => request[3] as JObject).
                            Where (payload => payload?["type"]?.Value<String>() == "ReconfigurationOfSecurityParameters").
                            Select(payload => payload?["techInfo"]?.Value<String>() ?? "")];

        }

        /// <summary>
        /// The charging stations the station port has a connection of now.
        /// </summary>
        private String[] Registered
            => [ .. controller.StationServer!.ConnectedNetworkingNodeIds.Select(id => id.ToString()).Order() ];

        /// <summary>
        /// What the controller said, for the message of an assertion.
        /// </summary>
        private String Log
            => String.Join(Environment.NewLine, said);

        private static KeyPin APin()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            return KeyPin.FromKey(key);
        }

        #endregion


        #region GetVariables_TheCSMSReadsTheKeyPinsAndEachKeysWindow()

        /// <summary>
        /// The CSMS reads the pins it hands the stations ahead of a rollover: the key presented now
        /// first, then the key whose start lies ahead; which key is presented, when it was made, and that
        /// no raw public keys are offered - NextKeyPin of version 0.1 no more. And per key its start, its
        /// end and when it was made: "" for a start or an end it does not have, nothing for a pin that is
        /// no key of the port (Key Pins Specification 0.2, 7.2).
        /// </summary>
        [Test]
        public async Task GetVariables_TheCSMSReadsTheKeyPinsAndEachKeysWindow()
        {

            var tlsServer  = await GetTLSServer();
            var windows    = await GetKeyWindows(currentPin, nextPin, APin());
            var current    = KeyOf(currentPin);
            var next       = KeyOf(nextPin);

            Assert.Multiple(() => {

                Assert.That(tlsServer["KeyPins"].      Value,                  Is.EqualTo($"{currentPin.ToHex()},{nextPin.ToHex()}"));
                Assert.That(tlsServer["ActiveKeyPin"]. Value,                  Is.EqualTo(currentPin.ToHex()));
                Assert.That(tlsServer["KeyCreated"].   Value,                  Is.EqualTo(current.CreatedAt.ToISO8601()));
                Assert.That(tlsServer["RawPublicKeys"].Value,                  Is.EqualTo("Off"));
                Assert.That(tlsServer.Where(result => result.Key != "NextKeyPin").Select(result => result.Value.Status),
                                                                               Is.All.EqualTo("Accepted"), String.Join(", ", tlsServer));
                Assert.That(tlsServer["NextKeyPin"].   Status,                 Is.EqualTo("UnknownVariable"), "NextKeyPin of version 0.1 is still answered");

                Assert.That(windows[$"KeyValidFrom[{currentPin.ToHex()}]"].  Value,  Is.Empty);
                Assert.That(windows[$"KeyValidUntil[{currentPin.ToHex()}]"]. Value,  Is.Empty);
                Assert.That(windows[$"KeyCreated[{currentPin.ToHex()}]"].    Value,  Is.EqualTo(current.CreatedAt.ToISO8601()));
                Assert.That(windows[$"KeyValidFrom[{nextPin.ToHex()}]"].     Value,  Is.EqualTo(nextStart.ToISO8601()));
                Assert.That(windows[$"KeyValidUntil[{nextPin.ToHex()}]"].    Value,  Is.Empty);
                Assert.That(windows[$"KeyCreated[{nextPin.ToHex()}]"].       Value,  Is.EqualTo(next.CreatedAt.ToISO8601()));
                Assert.That(windows.Where(result => !result.Key.Contains(currentPin.ToHex()) && !result.Key.Contains(nextPin.ToHex())).Select(result => result.Value.Status),
                                                                                     Has.None.EqualTo("Accepted"), "a pin that is no key of the port was answered");

            });

        }

        #endregion

        #region ASecurityEventOfTheControllerItself_IsToldOnce()

        /// <summary>
        /// A security event of the controller itself, on no connection of its own - a key of its SSH
        /// client rotated, say - is told to the CSMS once. The node asks it of every version of OCPP
        /// it may speak, and a local controller speaks 2.1 alone: told by its 2.1 node for each of
        /// them, the CSMS would have it twice. A second event is the mark that the first was sent
        /// in full: the controller's queue keeps the order.
        /// </summary>
        [Test]
        public async Task ASecurityEventOfTheControllerItself_IsToldOnce()
        {

            controller.SshSecurityEvent(null, "ReconfigurationOfSecurityParameters", "the first of the controller's own");
            controller.SshSecurityEvent(null, "ReconfigurationOfSecurityParameters", "the second of the controller's own");

            var second = await csms.SentRequest("SecurityEventNotification",
                                                payload => payload["techInfo"]?.Value<String>() == "the second of the controller's own",
                                                TimeSpan.FromSeconds(15));

            Assert.That(second, Is.Not.Null, "The CSMS was told of the second event" + Environment.NewLine + Log);

            var told = csms.Requests("SecurityEventNotification").
                            Select(request => (request[3] as JObject)?["techInfo"]?.Value<String>()).
                            Where (techInfo => techInfo == "the first of the controller's own").
                            Count();

            Assert.That(told, Is.EqualTo(1), "How often the CSMS was told of the first event");

        }

        #endregion

        #region ASecurityEventWhileTheCSMSIsAway_IsToldOnceItIsBack()

        /// <summary>
        /// What happens while the CSMS is out of reach is kept, and told once it is back: the controller
        /// sends what waited as soon as it is connected again - once, and without being asked to register.
        /// </summary>
        [Test]
        public async Task ASecurityEventWhileTheCSMSIsAway_IsToldOnceItIsBack()
        {

            await csms.DisposeAsync();

            var giveUp = DateTimeOffset.UtcNow + Guard;

            while (DateTimeOffset.UtcNow < giveUp && controller.CSMSConnected)
                await Task.Delay(50);

            Assert.That(controller.CSMSConnected, Is.False, "The controller saw the CSMS go" + Environment.NewLine + Log);

            controller.SshSecurityEvent(null, "ReconfigurationOfSecurityParameters", "while the CSMS was away");

            csms = new CSMS(csmsPort);

            var told = await csms.SentRequest("SecurityEventNotification",
                                              payload => payload["techInfo"]?.Value<String>() == "while the CSMS was away",
                                              Guard);

            Assert.That(told, Is.Not.Null, "The CSMS was told, once it was back; it got: " + String.Join(", ", csms.Requests("BootNotification").Length + " boot", csms.Requests("SecurityEventNotification").Length + " security") + Environment.NewLine + Log);

            Assert.That(csms.Requests("SecurityEventNotification").
                             Count(request => (request[3] as JObject)?["techInfo"]?.Value<String>() == "while the CSMS was away"),
                        Is.EqualTo(1),
                        "How often the CSMS was told");

        }

        #endregion

        #region ASecurityEventBeforeTheCSMSIsThere_IsToldOnceItAcceptsTheController()

        /// <summary>
        /// What happens before the CSMS is in reach is kept, and told once the CSMS has accepted the
        /// controller - once. The controller starts while no CSMS listens yet, and is asked to register,
        /// as after a reboot.
        /// </summary>
        [Test]
        public async Task ASecurityEventBeforeTheCSMSIsThere_IsToldOnceItAcceptsTheController()
        {

            await controller.DisposeAsync();
            await csms.      DisposeAsync();

            controller = await StartTheController();

            Assert.That(controller.CSMSConnected, Is.False, "No CSMS listens yet" + Environment.NewLine + Log);

            controller.SshSecurityEvent(null, "ReconfigurationOfSecurityParameters", "before the CSMS was there");

            // Registering is asked for, as after a reboot - sent once the CSMS is in reach.
            _ = controller.SendBootNotifications();

            csms = new CSMS(csmsPort);

            var told = await csms.SentRequest("SecurityEventNotification",
                                              payload => payload["techInfo"]?.Value<String>() == "before the CSMS was there",
                                              Guard);

            Assert.That(told, Is.Not.Null, "The CSMS was told, once it accepted the controller" + Environment.NewLine + Log);

            Assert.That(csms.Requests("SecurityEventNotification").
                             Count(request => (request[3] as JObject)?["techInfo"]?.Value<String>() == "before the CSMS was there"),
                        Is.EqualTo(1),
                        "How often the CSMS was told");

        }

        #endregion

        #region SetVariables_AStartThatHasCome_PresentsTheKeyWithoutDroppingAStation()

        /// <summary>
        /// The rollover itself (Key Pins Specification 0.2, 10.3). The CSMS writes KeyValidFrom of the key
        /// whose start lay ahead to a moment that has come: accepted, and the station port presents that
        /// key from the next handshake on, as the newest key valid - to a station that connects now, which
        /// sees the new pin, and is refused where it pinned only the old one. A station connected before
        /// stays connected. The CSMS is told by a security event with both pins, the log says who wrote
        /// what, and the CSMS reads the new key as the one presented, the old one still pinned: nothing
        /// ended it. A later start again is the way back.
        /// </summary>
        [Test]
        public async Task SetVariables_AStartThatHasCome_PresentsTheKeyWithoutDroppingAStation()
        {

            var (cs001, cs001Status, cs001Saw) = await Connect("cs001", cs001Key, currentPin, nextPin);

            Assert.Multiple(() => {
                Assert.That(cs001Status,                           Is.EqualTo(HTTPStatusCode.SwitchingProtocols), Log);
                Assert.That(cs001Saw.Select(result => result.Pin), Has.All.EqualTo(currentPin), "before its start the key is presented");
            });

            var written                           = await SetKeyWindow("KeyValidFrom", nextPin, RFC3339(await AMomentThatHasCome()));

            var stillUp                           = await StillUp(cs001);

            var (cs002, cs002Status, cs002Saw)    = await Connect("cs002", cs002Key, currentPin, nextPin);
            var (_,     oldOnlyStatus, _)         = await Connect("cs002", cs002Key, currentPin);

            var events                            = await KeySwitchEvents(EventPatience);
            var tlsServer                         = await GetTLSServer();

            Assert.Multiple(() => {

                Assert.That(written.Status,                             Is.EqualTo("Accepted"), written.Info);
                Assert.That(StationPortCertificates.CurrentPin(controller),
                                                                        Is.EqualTo(nextPin),    "the key whose start came is not presented");

                Assert.That(stillUp,                                    Is.True,                "the station connected before was dropped");
                Assert.That(cs001.Connected,                            Is.True,                "the station connected before was dropped");
                Assert.That(Registered,                                 Has.Member("cs001"),    "the station connected before was dropped");

                Assert.That(cs002Status,                                Is.EqualTo(HTTPStatusCode.SwitchingProtocols), Log);
                Assert.That(cs002Saw.Select(result => result.Pin),      Has.All.EqualTo(nextPin), "a new connection does not see the new key");
                Assert.That(oldOnlyStatus,                              Is.Not.EqualTo(HTTPStatusCode.SwitchingProtocols), "a station that pinned only the old key was let in");

                Assert.That(events,                                     Has.Length.EqualTo(1),  "the CSMS was not told of the change exactly once");
                Assert.That(events.FirstOrDefault() ?? "",              Does.Contain(currentPin.ToHex()).And.Contain(nextPin.ToHex()));
                Assert.That(said,                                       Has.Some.Contains($"'CSMS' wrote 'EVQICtrlr[TLSServer].KeyValidFrom[{nextPin.ToHex()}]' over OCPP"));

                Assert.That(tlsServer["KeyPins"].     Value,            Is.EqualTo($"{nextPin.ToHex()},{currentPin.ToHex()}"));
                Assert.That(tlsServer["ActiveKeyPin"].Value,            Is.EqualTo(nextPin.ToHex()));

            });

            var back    = await SetKeyWindow("KeyValidFrom", nextPin, RFC3339(nextStart));

            Assert.Multiple(() => {
                Assert.That(back.Status,                                Is.EqualTo("Accepted"), back.Info);
                Assert.That(StationPortCertificates.CurrentPin(controller),
                                                                        Is.EqualTo(currentPin), "a later start is no way back");
            });

        }

        #endregion

        #region SetVariables_ActiveKeyPin_IsReadOnly()

        /// <summary>
        /// The switch of version 0.1 is gone: ActiveKeyPin is read-only, the pin of the key whose start
        /// lies ahead is refused there, and nothing is changed or reported.
        /// </summary>
        [Test]
        public async Task SetVariables_ActiveKeyPin_IsReadOnly()
        {

            var result  = await SetKeyWindow("ActiveKeyPin", null, nextPin.ToHex());
            var events  = await KeySwitchEvents(NoEventPatience);

            Assert.Multiple(() => {
                Assert.That(result.Status,                                       Is.Not.EqualTo("Accepted"), result.Info);
                Assert.That(StationPortCertificates.CurrentPin(controller),    Is.EqualTo(currentPin));
                Assert.That(KeyOf(nextPin).ValidFrom,                            Is.EqualTo(nextStart));
                Assert.That(events,                                              Is.Empty);
            });

        }

        #endregion

        #region SetVariables_TheWindowAKeyHas_IsAcceptedAndChangesNothing()

        /// <summary>
        /// The write is idempotent: a start or an end a key has already - a CSMS repeating its write after a
        /// lost response - is accepted, and nothing is changed or reported.
        /// </summary>
        [Test]
        public async Task SetVariables_TheWindowAKeyHas_IsAcceptedAndChangesNothing()
        {

            var start   = await SetKeyWindow("KeyValidFrom",  nextPin,    RFC3339(nextStart));
            var noEnd   = await SetKeyWindow("KeyValidUntil", currentPin, "");
            var events  = await KeySwitchEvents(NoEventPatience);

            Assert.Multiple(() => {
                Assert.That(start.Status,                                        Is.EqualTo("Accepted"), start.Info);
                Assert.That(noEnd.Status,                                        Is.EqualTo("Accepted"), noEnd.Info);
                Assert.That(StationPortCertificates.CurrentPin(controller),    Is.EqualTo(currentPin));
                Assert.That(KeyOf(nextPin).   ValidFrom,                         Is.EqualTo(nextStart));
                Assert.That(KeyOf(currentPin).ValidUntil,                        Is.Null);
                Assert.That(events,                                              Is.Empty, "a change was reported where nothing changed");
            });

        }

        #endregion

        #region SetVariables_AnEndNotAfterTheStart_IsInvalidValue()

        /// <summary>
        /// An end not after the key's start is refused with "InvalidValue"; nothing is changed or reported.
        /// </summary>
        [Test]
        public async Task SetVariables_AnEndNotAfterTheStart_IsInvalidValue()
        {

            var result  = await SetKeyWindow("KeyValidUntil", nextPin, RFC3339(nextStart.AddHours(-1)));
            var events  = await KeySwitchEvents(NoEventPatience);

            Assert.Multiple(() => {
                Assert.That(result.Status,                                       Is.EqualTo("Rejected"));
                Assert.That(result.Reason,                                       Is.EqualTo("InvalidValue"), result.Info);
                Assert.That(KeyOf(nextPin).ValidUntil,                           Is.Null);
                Assert.That(StationPortCertificates.CurrentPin(controller),    Is.EqualTo(currentPin));
                Assert.That(events,                                              Is.Empty);
            });

        }

        #endregion

        #region SetVariables_AnEndThatLeavesNoKeyValid_IsNoValidKey()

        /// <summary>
        /// An end that has come, of the only key valid now - the other one's start still lies ahead - would
        /// leave every station refused: "NoValidKey", and the key stays presented. The same end once the
        /// other key's start has come is accepted.
        /// </summary>
        [Test]
        public async Task SetVariables_AnEndThatLeavesNoKeyValid_IsNoValidKey()
        {

            var ended   = RFC3339(await AMomentThatHasCome());

            var refused = await SetKeyWindow("KeyValidUntil", currentPin, ended);

            Assert.Multiple(() => {
                Assert.That(refused.Status,                                      Is.EqualTo("Rejected"));
                Assert.That(refused.Reason,                                      Is.EqualTo("NoValidKey"), refused.Info);
                Assert.That(KeyOf(currentPin).ValidUntil,                        Is.Null);
                Assert.That(StationPortCertificates.CurrentPin(controller),    Is.EqualTo(currentPin));
            });

            var started = await SetKeyWindow("KeyValidFrom",  nextPin,    ended);
            var taken   = await SetKeyWindow("KeyValidUntil", currentPin, ended);

            Assert.Multiple(() => {
                Assert.That(started.Status,                                      Is.EqualTo("Accepted"), started.Info);
                Assert.That(taken.  Status,                                      Is.EqualTo("Accepted"), taken.Info);
                Assert.That(KeyOf(currentPin).HasEndedAt(DateTimeOffset.UtcNow), Is.True);
                Assert.That(StationPortCertificates.CurrentPin(controller),    Is.EqualTo(nextPin));
            });

        }

        #endregion

        #region SetVariables_APinThatIsNoKeyOfThePort_IsUnknownVariable()

        /// <summary>
        /// A key pin that is no key of the station port - no key at all, or a key of another listener of
        /// the same store, which nothing over OCPP names - is "UnknownVariable", and the other listener's
        /// key keeps its window.
        /// </summary>
        [Test]
        public async Task SetVariables_APinThatIsNoKeyOfThePort_IsUnknownVariable()
        {

            Assert.That(controller.Certificates.TryCreateServerKey("anotherone", null, null, null, out var otherKey, out var createError),
                        Is.True, createError);

            var none    = await SetKeyWindow("KeyValidFrom", APin(),           RFC3339(nextStart));
            var other   = await SetKeyWindow("KeyValidFrom", otherKey!.KeyPin, RFC3339(nextStart));
            var events  = await KeySwitchEvents(NoEventPatience);

            Assert.Multiple(() => {
                Assert.That(none. Status,                                        Is.EqualTo("UnknownVariable"), none.Info);
                Assert.That(other.Status,                                        Is.EqualTo("UnknownVariable"), other.Info);
                Assert.That(controller.Certificates.ServerKeys("anotherone").Single().ValidFrom,
                                                                                 Is.Null, "the key of another listener was written");
                Assert.That(StationPortCertificates.CurrentPin(controller),    Is.EqualTo(currentPin));
                Assert.That(events,                                              Is.Empty);
            });

        }

        #endregion

        #region TheSource_WritesNoKeyOfAnotherListener()

        /// <summary>
        /// Over OCPP a pin that is no key of the station port never reaches the source: EVQICtrlr knows
        /// only the pins the source lists. The source holds itself to the station port all the same, for
        /// whoever hands it a pin: a key of another listener of the same store is "UnknownVariable", and
        /// keeps its window.
        /// </summary>
        [Test]
        public async Task TheSource_WritesNoKeyOfAnotherListener()
        {

            Assert.That(controller.Certificates.TryCreateServerKey("anotherone", null, null, null, out var otherKey, out var createError),
                        Is.True, createError);

            OCPPv2_1.ITLSServerKeyWindows source = new LocalController.TLSServerKeys(controller);

            var result = await source.SetKeyWindowAsync(otherKey!.KeyPin, "KeyValidFrom", nextStart, null, CancellationToken.None);

            Assert.Multiple(() => {
                Assert.That(result?.ReasonCode,                                  Is.EqualTo("UnknownVariable"), result?.AdditionalInfo);
                Assert.That(controller.Certificates.ServerKeys("anotherone").Single().ValidFrom,
                                                                                 Is.Null, "the key of another listener was written");
                Assert.That(source.TLSServerKeys,                                Has.No.Member(otherKey.KeyPin));
            });

        }

        #endregion

        #region SetVariables_ForTheStationBehind_IsForwardedAndChangesNothing()

        /// <summary>
        /// The same write addressed to a station behind the controller is the station's: forwarded to
        /// it, answered by it, and the controller's own keys stay as they were.
        /// </summary>
        [Test]
        public async Task SetVariables_ForTheStationBehind_IsForwardedAndChangesNothing()
        {

            var (cs001, status, _) = await Connect("cs001", cs001Key, currentPin, nextPin);

            Assert.That(status, Is.EqualTo(HTTPStatusCode.SwitchingProtocols), Log);

            var result  = await SetKeyWindow("KeyValidFrom", nextPin, RFC3339(await AMomentThatHasCome()), Destination: "cs001");
            var events  = await KeySwitchEvents(NoEventPatience);

            var atStation = stationsGot.Where(got => got.Item1 == "cs001" &&
                                                     got.Item2[0].Value<Int32>() == 2 &&
                                                     got.Item2[2].Value<String>() == "SetVariables").ToArray();

            Assert.Multiple(() => {
                Assert.That(atStation,                                           Has.Length.EqualTo(1), "the station did not get the request");
                Assert.That(result.Status,                                       Is.EqualTo("UnknownComponent"), "the answer is not the station's");
                Assert.That(StationPortCertificates.CurrentPin(controller),    Is.EqualTo(currentPin), "the controller's key was changed by a request for a station");
                Assert.That(KeyOf(nextPin).ValidFrom,                            Is.EqualTo(nextStart));
                Assert.That(events,                                              Is.Empty);
            });

        }

        #endregion

        #region SetVariables_FromAStation_IsRefused()

        /// <summary>
        /// A station on the station port that addresses the controller itself, in the frame of the
        /// overlay network, cannot change the keys every station of the site pins - neither as itself nor
        /// calling itself the CSMS, which that frame lets it write: refused at the door with a
        /// SecurityError, and nothing is changed or reported.
        /// </summary>
        [Test]
        public async Task SetVariables_FromAStation_IsRefused()
        {

            var (cs001, status, _) = await Connect("cs001", cs001Key, currentPin, nextPin);

            Assert.That(status, Is.EqualTo(HTTPStatusCode.SwitchingProtocols), Log);

            var now = RFC3339(await AMomentThatHasCome());

            await cs001.SendTextMessage(new JArray(2, "lc002", "cs001", "station-1", "SetVariables", KeyWindowPayload("KeyValidFrom", nextPin, now)).ToString(Formatting.None));
            await cs001.SendTextMessage(new JArray(2, "lc002", "CSMS",  "station-2", "SetVariables", KeyWindowPayload("KeyValidFrom", nextPin, now)).ToString(Formatting.None));

            var asItself  = await AnswerTo("station-1");
            var asCSMS    = await AnswerTo("station-2");
            var events    = await KeySwitchEvents(NoEventPatience);

            Assert.Multiple(() => {

                Assert.That(asItself?[0].Value<Int32>(),                         Is.EqualTo(4), $"a station's write of the controller's KeyValidFrom was not refused: {asItself?.ToString(Formatting.None)}");
                Assert.That(asItself?[2].Value<String>(),                        Is.EqualTo("SecurityError"));
                Assert.That(asCSMS?  [0].Value<Int32>(),                         Is.EqualTo(4), $"a station calling itself the CSMS was not refused: {asCSMS?.ToString(Formatting.None)}");
                Assert.That(asCSMS?  [2].Value<String>(),                        Is.EqualTo("SecurityError"));

                Assert.That(StationPortCertificates.CurrentPin(controller),    Is.EqualTo(currentPin), "a station changed the controller's key");
                Assert.That(KeyOf(nextPin).ValidFrom,                            Is.EqualTo(nextStart));
                Assert.That(events,                                              Is.Empty);

            });

        }

        #endregion

        #region AStartWrittenOnTheCommandLine_IsToldToTheCSMS()

        /// <summary>
        /// A change of the key presented the CSMS did not ask for - a start written on the command line,
        /// as "serverKeys window" writes it - is told to it all the same: the stations' pins are the
        /// CSMS's to hand out.
        /// </summary>
        [Test]
        public async Task AStartWrittenOnTheCommandLine_IsToldToTheCSMS()
        {

            Assert.That(controller.Certificates.TrySetServerKeyWindow(nextPin, true, await AMomentThatHasCome(), false, null, out _, out _, out var error),
                        Is.True, error);

            var events = await KeySwitchEvents(EventPatience);

            Assert.Multiple(() => {
                Assert.That(events,                          Has.Length.EqualTo(1), "the CSMS was not told of the change");
                Assert.That(events.FirstOrDefault() ?? "",   Is.EqualTo($"TLS server key switched: key pin {currentPin.ToHex()} -> {nextPin.ToHex()}"));
            });

        }

        #endregion

        #region AStartThatComes_PresentsTheKeyByItself_AndTellsNothing()

        /// <summary>
        /// Nothing switches: a key whose start comes is presented from then on by itself, as the newest
        /// key valid, and no security event is sent for it - the CSMS wrote or read that start.
        /// </summary>
        [Test]
        public async Task AStartThatComes_PresentsTheKeyByItself_AndTellsNothing()
        {

            var start = DateTimeOffset.UtcNow.AddSeconds(2);

            Assert.That(controller.Certificates.TrySetServerKeyWindow(nextPin, true, start, false, null, out _, out _, out var error),
                        Is.True, error);

            Assert.That(StationPortCertificates.CurrentPin(controller), Is.EqualTo(currentPin), "presented before its start");

            var giveUp = DateTimeOffset.UtcNow + Guard;

            while (DateTimeOffset.UtcNow < giveUp && StationPortCertificates.CurrentPin(controller) != nextPin)
                await Task.Delay(50);

            var (_, status, saw) = await Connect("cs002", cs002Key, currentPin, nextPin);
            var events           = await KeySwitchEvents(NoEventPatience);

            Assert.Multiple(() => {
                Assert.That(StationPortCertificates.CurrentPin(controller), Is.EqualTo(nextPin), "the key whose start came is not presented");
                Assert.That(status,                                         Is.EqualTo(HTTPStatusCode.SwitchingProtocols), Log);
                Assert.That(saw.Select(result => result.Pin),               Has.All.EqualTo(nextPin));
                Assert.That(events,                                         Is.Empty, "a start that came by itself was reported");
            });

        }

        #endregion

    }

}
