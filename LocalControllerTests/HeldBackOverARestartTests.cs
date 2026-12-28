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
using System.Net.WebSockets;
using System.Text;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;

using cloud.charging.open.protocols.OCPP.Node.Serving;
using cloud.charging.open.protocols.WWCP.Node.TestKit;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// What a charging station sent of a charging session while the CSMS was not connected, and the
    /// controller restarted before it was: still held back, and sent to the CSMS once it is there.
    /// </summary>
    /// <remarks>
    /// The controller answers the station that it was taken, so the station does not send it again: held
    /// back in memory alone, the charging session would be gone with the controller that took it.
    /// </remarks>
    public class HeldBackOverARestartTests
    {

        #region Data

        private const           String    ControllerId   = "lc002";
        private const           String    StationId      = "cs001";
        private const           String    ThePassword    = "a-password-long-enough-for-ocpp";

        private static readonly TimeSpan  Guard          = TimeSpan.FromSeconds(30);

        private readonly ConcurrentQueue<String>  said  = [];

        private String      directory   = default!;
        private ClosedPort  csmsPort    = default!;

        private String Log
            => String.Join(Environment.NewLine, said);

        private String BufferDirectory
            => Path.Combine(directory, HeldBackMessages.DefaultDirectoryName);

        #endregion

        #region SetUp / TearDown

        [SetUp]
        public void MakeADirectoryAndAPortWithoutACSMS()
        {
            said.Clear();
            directory  = TestControllers.TemporaryDirectory("held-back");
            csmsPort   = new ClosedPort();
        }

        [TearDown]
        public void RemoveThem()
        {
            csmsPort.Dispose();
            TestControllers.Remove(directory);
        }

        #endregion

        #region (private) AController(FirstStart)

        /// <summary>
        /// A controller on the test's directory, started: it reports to a CSMS on the test's port, and
        /// lets the charging station in with a password.
        /// </summary>
        /// <param name="FirstStart">Whether it is told what it and the station sign in with - which a second one on the directory reads there.</param>
        private Task<LocalController> AController(Boolean FirstStart)

            => TestPorts.StartedOnFreshPorts(() => {

                   var configuration = TestControllers.Offline;

                   configuration["ocpp"]             = new JObject(
                                                           new JProperty("nodeId",                ControllerId)
                                                       );

                   configuration["webSocketServer"]  = new JObject(
                                                           new JProperty("enabled",               true),
                                                           new JProperty("address",               "127.0.0.1"),
                                                           new JProperty("port",                  TestPorts.Free().ToUInt16()),
                                                           new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                                                           new JProperty("subprotocols",          new JArray("ocpp2.1"))
                                                       );

                   configuration["csms"]             = new JObject(
                                                           new JProperty("enabled",                true),
                                                           new JProperty("url",                    $"ws://127.0.0.1:{csmsPort}"),
                                                           new JProperty("securityProfile",        1),
                                                           new JProperty("reconnectInitialDelay",  1),
                                                           new JProperty("reconnectMaxDelay",      2)
                                                       );

                   var controller = TestControllers.New(directory, configuration);

                   controller.Log.OnLogged += entry => said.Enqueue(entry.Message);

                   if (FirstStart)
                   {

                       Assert.That(controller.TrySetUplinkPassword(User_Id.Parse(ControllerId), ThePassword, out var error1),
                                   Is.True, error1);

                       Assert.That(controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse(StationId), ThePassword, null, null, out var error2),
                                   Is.True, error2);

                   }

                   return controller;

               });

        #endregion

        #region (private static) TheStationSends(Controller, params Payloads)

        /// <summary>
        /// The charging station signs in, sends the given TransactionEvents one after another and hangs
        /// up: the answers it got.
        /// </summary>
        private static async Task<JArray[]> TheStationSends(LocalController   Controller,
                                                            params JObject[]  Payloads)
        {

            using var timeout  = new CancellationTokenSource(Guard);
            using var station  = new ClientWebSocket();

            station.Options.AddSubProtocol("ocpp2.1");
            station.Options.SetRequestHeader("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{StationId}:{ThePassword}")));

            await station.ConnectAsync(new Uri($"ws://127.0.0.1:{Controller.OCPPServerSettings.TCPPort}/{StationId}"), timeout.Token);

            var answers  = new List<JArray>();
            var buffer   = new Byte[64 * 1024];

            for (var i = 0; i < Payloads.Length; i++)
            {

                var id = $"tx-{i + 1}";

                await station.SendAsync(Encoding.UTF8.GetBytes(new JArray(2, id, "TransactionEvent", Payloads[i]).ToString(Formatting.None)),
                                        WebSocketMessageType.Text, true, timeout.Token);

                while (answers.Count == i)
                {

                    using var message = new MemoryStream();

                    WebSocketReceiveResult result;

                    do
                    {
                        result = await station.ReceiveAsync(buffer, timeout.Token);
                        message.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text), "the controller hung up on the station");

                    var answer = KeyPinsOverOCPPTests.Frame(Encoding.UTF8.GetString(message.ToArray()));

                    // Whatever else the controller sends is not what is waited for.
                    if (answer[0].Value<Int32>() is 3 or 4 && answer[1].Value<String>() == id)
                        answers.Add(answer);

                }

            }

            return [.. answers];

        }

        #endregion

        #region (private static) APartOfTheSession(EventType, TriggerReason, SeqNo)

        private static JObject APartOfTheSession(String  EventType,
                                                 String  TriggerReason,
                                                 Int32   SeqNo)

            => new (
                   new JProperty("eventType",        EventType),
                   new JProperty("timestamp",        $"2026-12-28T12:00:0{SeqNo}Z"),
                   new JProperty("triggerReason",    TriggerReason),
                   new JProperty("seqNo",            SeqNo),
                   new JProperty("transactionInfo",  new JObject(
                       new JProperty("transactionId",  "session-4711")
                   ))
               );

        #endregion


        #region WhatTheStationWasToldIsTaken_ReachesTheCSMS_AfterARestart()

        /// <summary>
        /// Two parts of a charging session, sent while there is no CSMS, and answered; the controller
        /// stopped, and another one started on its directory, still without a CSMS: both are held back.
        /// Then the CSMS is there, and gets both, as the station sent them and in their order - and
        /// nothing is held back any more, nor left on disk.
        /// </summary>
        [Test]
        public async Task WhatTheStationWasToldIsTaken_ReachesTheCSMS_AfterARestart()
        {

            var updated  = APartOfTheSession("Updated", "MeterValuePeriodic", 1);
            var ended    = APartOfTheSession("Ended",   "StopAuthorized",     2);

            await using (var before = await AController(FirstStart: true))
            {

                var answers = await TheStationSends(before, updated, ended);

                Assert.Multiple(() => {
                    Assert.That(answers.Select(answer => answer[0].Value<Int32>()),  Is.EqualTo(new[] { 3, 3 }), $"the station was not told both are taken.{Environment.NewLine}{Log}");
                    Assert.That(before.CSMSConnected,                                Is.False, "there is a CSMS");
                    Assert.That(before.HeldBack.Count,                               Is.EqualTo(2), Log);
                });

            }

            await using var after = await AController(FirstStart: false);

            Assert.Multiple(() => {
                Assert.That(after.CSMSConnected,   Is.False, "there is a CSMS");
                Assert.That(after.HeldBack.Count,  Is.EqualTo(2), $"what the station was told is taken is gone after the restart.{Environment.NewLine}{Log}");
            });

            csmsPort.HandOver();

            await using var csms = new CSMSNetworkingModeTests.CSMS(csmsPort.Number, Overlay: false);

            var giveUp = DateTimeOffset.UtcNow + Guard;

            while (DateTimeOffset.UtcNow < giveUp && after.HeldBack.Count > 0)
                await Task.Delay(50);

            var got = csms.Requests("TransactionEvent");

            Assert.Multiple(() => {

                Assert.That(got.Select(message => CSMSNetworkingModeTests.PayloadOf(message)?.ToString(Formatting.None)),
                            Is.EqualTo(new[] { updated.ToString(Formatting.None), ended.ToString(Formatting.None) }),
                            $"the CSMS did not get what the station sent, in its order.{Environment.NewLine}{Log}");

                Assert.That(after.HeldBack.Count,                       Is.Zero,  "what was sent is still held back");
                Assert.That(Directory.EnumerateFiles(BufferDirectory),  Is.Empty, "what was sent is still on disk");

            });

        }

        #endregion

    }

}
