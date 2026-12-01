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

using System.Net.WebSockets;
using System.Text;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod.SSH;
using org.GraphDefined.Vanaheimr.Hermod.SSH.Client;

using cloud.charging.open.protocols.WWCP;
using cloud.charging.open.protocols.WWCP.NetworkingNode;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Logins;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.OCPP.Node;
using cloud.charging.open.protocols.OCPP;

using OCPPv2_1 = cloud.charging.open.protocols.OCPPv2_1;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// What a login may do once it is in (Node-Connections-Concept.md, section 3.4, round 2b): a
    /// charging station on the station port is held to the rights profile its login has over OCPP -
    /// in what it asks of the controller, in what it asks the controller to send on, and in what the
    /// controller sends it -, over a WebSocket as over SSH. A login without one has "full".
    /// </summary>
    /// <remarks>
    /// A plain WebSocket client and a plain SSH message client rather than charging stations of the
    /// OCPP library, as in StationRequestGateTests: what is tested is what the controller lets through.
    /// </remarks>
    public class LoginRightsOverOCPPTests : ALocalControllerTests
    {

        #region Data

        private const String ThePassword = "a-password-long-enough-for-ocpp";
        private const String Subsystem   = "ocpp@open.charging.cloud";

        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

        private readonly ISshHostKey cs001Key = SshHostKey.GenerateEd25519();

        private static readonly JObject AnAuthorize = new (
                                                          new JProperty("idToken", new JObject(
                                                              new JProperty("idToken", "AABBCCDD"),
                                                              new JProperty("type",    "ISO14443")
                                                          ))
                                                      );

        private Int32 lastId;

        #endregion

        #region (override) Configuration

        /// <summary>
        /// A controller whose station server is switched on, with passwords, and OCPP-over-SSH with it.
        /// </summary>
        protected override JObject Configuration
        {
            get
            {

                var configuration = TestControllers.Offline;

                configuration["webSocketServer"] = new JObject(
                                                  new JProperty("enabled",               true),
                                                  new JProperty("address",               "127.0.0.1"),
                                                  new JProperty("port",                  TestPorts.Free().ToUInt16()),
                                                  new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                                  new JProperty("subprotocols",          new JArray("ocpp2.1")),
                                                  new JProperty("ssh",                   new JObject(
                                                      new JProperty("enabled",           true)
                                                  ))
                                              );

                configuration["ssh"]        = new JObject(
                                                  new JProperty("enabled",               true),
                                                  new JProperty("port",                  TestPorts.Free().ToUInt16())
                                              );

                return configuration;

            }
        }

        #endregion

        #region (private) helpers

        private void Give(String Login, String? Profile)
        {
            if (!Controller.WebSocketLogins.Logins.Any(login => login.Login == User_Id.Parse(Login)))
                Assert.That(Controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(Login), ThePassword, null, null, out var notMade), Is.True, notMade);

            Assert.That(Controller.WebSocketLogins.TrySetRights(User_Id.Parse(Login), ConnectionUse.OCPP, Profile, out var error, out _),
                        Is.True, error);
        }

        /// <summary>
        /// A request in the frame of the overlay network, sent as the given node to the given one.
        /// </summary>
        private (String Id, String Text) Frame(String   To,
                                               String   From,
                                               String   Action,
                                               JObject  Payload)
        {

            var id = $"station-{Interlocked.Increment(ref lastId)}";

            return (id, new JArray(2, To, From, id, Action, Payload).ToString(Formatting.None));

        }

        private (String Id, String Text) ToTheController(String Action, JObject Payload)
            => Frame(Controller.Node.Id.ToString(), "cs001", Action, Payload);

        private (String Id, String Text) ToTheCSMS(String Action, JObject Payload)
            => Frame("CSMS", "cs001", Action, Payload);

        private static void IsRefusedByTheRights(JArray? Answer, String Profile, String What, String ErrorCode = "SecurityError")
        {

            Assert.That(Answer,                                  Is.Not.Null,                 $"{What}: no answer at all");
            Assert.That(Answer![0].Value<Int32>(),               Is.EqualTo(4),               $"{What} was not refused: {Answer.ToString(Formatting.None)}");
            Assert.That(Answer[2].Value<String>(),               Is.EqualTo(ErrorCode),       What);
            Assert.That(Answer[3].Value<String>(),               Does.Contain($"rights profile '{Profile}'"), What);

        }

        private static void IsNotRefusedByTheRights(JArray? Answer, String What)
        {

            Assert.That(Answer,                                  Is.Not.Null,                 $"{What}: no answer at all");

            if (Answer![0].Value<Int32>() == 4)
                Assert.That(Answer[3].Value<String>() ?? "",     Does.Not.Contain("rights profile"), $"{What} was refused by the rights: {Answer.ToString(Formatting.None)}");

        }

        #endregion

        #region (private) A station over a WebSocket

        /// <summary>
        /// A station on the station port over ws://, signed in with its password, whose frames are read
        /// all the time: waiting for one that does not come does not abort the WebSocket, as a cancelled
        /// receive would.
        /// </summary>
        private sealed class Station : IDisposable
        {

            private readonly ClientWebSocket                                 socket;
            private readonly System.Threading.Channels.Channel<JArray>       frames  = System.Threading.Channels.Channel.CreateUnbounded<JArray>();
            private readonly CancellationTokenSource                         stop    = new ();

            public Station(ClientWebSocket Socket)
            {
                socket = Socket;
                _      = Task.Run(Read);
            }

            private async Task Read()
            {

                var buffer = new Byte[64 * 1024];

                try
                {
                    while (true)
                    {

                        using var message = new MemoryStream();

                        WebSocketReceiveResult result;

                        do
                        {
                            result = await socket.ReceiveAsync(buffer, stop.Token);
                            message.Write(buffer, 0, result.Count);
                        }
                        while (!result.EndOfMessage);

                        if (result.MessageType == WebSocketMessageType.Close)
                            break;

                        frames.Writer.TryWrite(JArray.Parse(Encoding.UTF8.GetString(message.ToArray())));

                    }
                }
                catch (Exception)
                { }

                frames.Writer.TryComplete();

            }

            /// <summary>
            /// The next frame the controller sends that satisfies the given test - or null within the given time.
            /// </summary>
            public async Task<JArray?> Next(Func<JArray, Boolean> Wanted, TimeSpan Within)
            {

                using var timeout = new CancellationTokenSource(Within);

                try
                {
                    while (true)
                    {
                        var frame = await frames.Reader.ReadAsync(timeout.Token);
                        if (Wanted(frame))
                            return frame;
                    }
                }
                catch (Exception)
                {
                    return null;
                }

            }

            /// <summary>
            /// Send the given frame and read the answer to it - skipping whatever else the controller sends.
            /// </summary>
            public async Task<JArray?> Ask((String Id, String Text) Frame)
            {

                using var timeout = new CancellationTokenSource(Guard);

                await socket.SendAsync(Encoding.UTF8.GetBytes(Frame.Text), WebSocketMessageType.Text, true, timeout.Token);

                return await Next(answer => answer[0].Value<Int32>() is 3 or 4 && answer[1].Value<String>() == Frame.Id, Guard);

            }

            public void Dispose()
            {
                stop.Cancel();
                socket.Dispose();
                stop.Dispose();
            }

        }

        private async Task<Station> ConnectOverWebSocket(String Login)
        {

            Assert.That(Controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(Login), ThePassword, null, null, out var error), Is.True, error);

            var client = new ClientWebSocket();

            client.Options.AddSubProtocol("ocpp2.1");
            client.Options.SetRequestHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Login}:{ThePassword}")));

            using var timeout = new CancellationTokenSource(Guard);

            await client.ConnectAsync(new Uri($"ws://127.0.0.1:{Controller.OCPPServerSettings.TCPPort}/{Login}"), timeout.Token);

            return new Station(client);

        }

        private static Task<JArray?> Ask(Station Station, (String Id, String Text) Frame)
            => Station.Ask(Frame);

        private static Task<JArray?> Next(Station Station, Func<JArray, Boolean> Wanted, TimeSpan Within)
            => Station.Next(Wanted, Within);

        #endregion



        #region TheStationPort_BringsTheProfilesOfOCPP()

        /// <summary>
        /// The station port writes the profiles OCPP brings into the file of the logins: "readOnly" and
        /// "support", beside "full".
        /// </summary>
        [Test]
        public void TheStationPort_BringsTheProfilesOfOCPP()
        {

            Assert.Multiple(() => {
                Assert.That(Controller.WebSocketLogins.GetRightsProfile(ConnectionUse.OCPP, "readOnly")?.Inbound, Is.EqualTo(OCPPActionPermissions.ReadOnly.Inbound));
                Assert.That(Controller.WebSocketLogins.GetRightsProfile(ConnectionUse.OCPP, "support")?.Outbound, Is.EqualTo(OCPPActionPermissions.Support.Outbound));
            });

        }

        #endregion

        #region AReadOnlyLogin_MayNotAskWhatChangesSomething()

        /// <summary>
        /// A station whose login is read only asks the controller itself to authorize a token: refused
        /// with a SecurityError that names the profile and what is lacking. A heartbeat, which reads, is
        /// not refused by the rights - and with "full" again neither is the Authorize.
        /// </summary>
        [Test]
        public async Task AReadOnlyLogin_MayNotAskWhatChangesSomething()
        {

            Give("cs001", "readOnly");

            using var cs001     = await ConnectOverWebSocket("cs001");

            var authorize       = await Ask(cs001, ToTheController("Authorize", AnAuthorize));
            var heartbeat       = await Ask(cs001, ToTheController("Heartbeat", new JObject()));

            Give("cs001", null);

            var authorizeFull   = await Ask(cs001, ToTheController("Authorize", AnAuthorize));

            Assert.Multiple(() => {
                IsRefusedByTheRights   (authorize,      "readOnly", "Authorize of a read-only login");
                Assert.That            (authorize![3].Value<String>(), Does.Contain("session:run"));
                IsNotRefusedByTheRights(heartbeat,      "Heartbeat of a read-only login");
                IsNotRefusedByTheRights(authorizeFull,  "Authorize of a login with full rights");
            });

        }

        #endregion

        #region AReadOnlyLogin_MayNotHaveSomethingSentOn()

        /// <summary>
        /// What a read-only station asks the controller to send on to the CSMS is held to its rights as
        /// what it asks of the controller itself: an Authorize is refused, not sent on.
        /// </summary>
        [Test]
        public async Task AReadOnlyLogin_MayNotHaveSomethingSentOn()
        {

            Give("cs001", "readOnly");

            using var cs001     = await ConnectOverWebSocket("cs001");

            var authorize       = await Ask(cs001, ToTheCSMS("Authorize", AnAuthorize));

            Give("cs001", null);

            var authorizeFull   = await Ask(cs001, ToTheCSMS("Authorize", AnAuthorize));

            Assert.Multiple(() => {
                IsRefusedByTheRights   (authorize,      "readOnly", "Authorize sent on for a read-only login", "Filtered");
                Assert.That            (authorize![3].Value<String>(), Does.Contain("is not sent on"));
                IsNotRefusedByTheRights(authorizeFull,  "Authorize sent on for a login with full rights");
            });

        }

        #endregion

        #region WhatALoginMayNotBeSent_StaysWithTheController()

        /// <summary>
        /// The controller resets a station: one whose login is read only is not sent the Reset, and the
        /// controller is told why; one with the support profile is sent a Reset once idle.
        /// </summary>
        [Test]
        public async Task WhatALoginMayNotBeSent_StaysWithTheController()
        {

            Give("cs001", "readOnly");

            using var cs001  = await ConnectOverWebSocket("cs001");

            // The station port knows the station once it has said something.
            IsNotRefusedByTheRights(await Ask(cs001, ToTheController("Heartbeat", new JObject())), "Heartbeat");

            Task<OCPPv2_1.CS.ResetResponse> Reset()

                => Controller.Node.OCPP.OUT.Reset(
                       new OCPPv2_1.CSMS.ResetRequest(
                           Destination:  SourceRouting.To(NetworkingNode_Id.Parse("cs001")),
                           ResetType:    OCPPv2_1.ResetType.OnIdle
                       )
                   );

            static Boolean IsAReset(JArray frame)
                => frame[0].Value<Int32>() == 2 && frame.Any(element => element.Type == JTokenType.String && element.Value<String>() == "Reset");

            var keptBack     = await Reset();
            var notReceived  = await Next(cs001, IsAReset, TimeSpan.FromSeconds(1));

            Give("cs001", "support");

            _                = Reset();
            var received     = await Next(cs001, IsAReset, Guard);

            Assert.Multiple(() => {
                Assert.That(keptBack.Result.ResultCode,   Is.Not.EqualTo(ResultCode.OK));
                Assert.That(keptBack.Result.Description,  Does.Contain("rights profile 'readOnly'"));
                Assert.That(notReceived,                  Is.Null, "A read-only login was sent a Reset.");
                Assert.That(received,                     Is.Not.Null, "A support login was not sent a Reset once idle.");
            });

        }

        #endregion

        #region OverSSH_TheLoginIsWhomTheStationSignedInAs()

        /// <summary>
        /// Over SSH the login is the user the station signed in as, with its key: read only, its Authorize
        /// is refused alike.
        /// </summary>
        [Test]
        public async Task OverSSH_TheLoginIsWhomTheStationSignedInAs()
        {

            Assert.That(Controller.TryAddStationSSHKey(User_Id.Parse("cs001"), SshPublicKey.FromHostKey(cs001Key).ToAuthorizedKeyLine(), "test", null, null, "tests", out _, out var keyError, out _),
                        Is.True, keyError);

            Give("cs001", "readOnly");

            var client = new SshMessageClient(new SshMessageClientOptions {
                                                  Host          = "127.0.0.1",
                                                  Port          = Controller.SSHPort!.Value,
                                                  Ssh           = new SSHClientOptions {
                                                                      Username       = User_Id.Parse("cs001"),
                                                                      VerifyHostKey  = blob => Controller.SSHHostKey == $"ssh-ed25519 {SshFingerprint.Sha256(blob)}",
                                                                      Credentials    = [ cs001Key ]
                                                                  },
                                                  Subsystem     = Subsystem,
                                                  Subprotocols  = [ "ocpp2.1" ]
                                              });

            var frame    = ToTheController("Authorize", AnAuthorize);
            var answered = new TaskCompletionSource<JArray>(TaskCreationOptions.RunContinuationsAsynchronously);

            client.OnTextMessageReceived += (timestamp, sender, connection, text, ct) => {

                var answer = JArray.Parse(text);

                if (answer[0].Value<Int32>() is 3 or 4 && answer[1].Value<String>() == frame.Id)
                    answered.TrySetResult(answer);

                return Task.CompletedTask;

            };

            var connection = await client.ConnectAsync().WaitAsync(Guard);

            try
            {

                await connection.SendTextMessage(frame.Text);

                var answer = await Task.WhenAny(answered.Task, Task.Delay(Guard)) == answered.Task
                                 ? await answered.Task
                                 : null;

                IsRefusedByTheRights(answer, "readOnly", "Authorize of a read-only login over SSH");

            }
            finally
            {
                await connection.Close(org.GraphDefined.Vanaheimr.Hermod.Messaging.MessageCloseCode.NormalClosure, "done");
            }

        }

        #endregion

    }

}
