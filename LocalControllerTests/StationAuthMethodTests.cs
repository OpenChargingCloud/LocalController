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

using System.Net.WebSockets;
using System.Text;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.TOTP;
using TOTPGenerator = org.GraphDefined.Vanaheimr.Hermod.TOTPGenerator;

using cloud.charging.open.LocalController.OCPP;
using cloud.charging.open.protocols.OCPP.Node.Serving;
using cloud.charging.open.protocols.WWCP.Node.TestKit;
using cloud.charging.open.protocols.WWCP.Node.Logins;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// A charging station actually signing in with a one-time token, and a
    /// login group actually turning one away.
    /// </summary>
    /// <remarks>
    /// Over a real socket, because that is the only thing that shows the whole
    /// path: the Authorization header as a station would send it, Hermod's
    /// parser, the validator, the group and the store. Every piece of it is
    /// testable on its own and each of those tests can pass while the thing as
    /// a whole turns everybody away.
    /// </remarks>
    public class StationAuthMethodTests : ALocalControllerTests
    {

        #region Data

        private const String ThePassword  = "a-password-long-enough-for-ocpp";
        private const String TheSecret    = "a-shared-secret-long-enough";

        #endregion

        #region (override) Configuration

        protected override JObject Configuration

            => new (

                   new JProperty("nts",  new JObject(new JProperty("groups", new JObject(new JProperty("legal", new JObject(new JProperty("enabled", false))))))),

                   new JProperty("webSocketServer", new JObject(
                       new JProperty("enabled",           true),
                       new JProperty("address",           "127.0.0.1"),
                       new JProperty("port",              TestPorts.Free().ToUInt16()),
                       new JProperty("clientAuthentication",  new JArray("httpAuthWithoutTLS")),
                       new JProperty("subprotocols",      new JArray("ocpp2.1"))
                   ))

               );

        #endregion

        #region AStationThatIsTurnedAwayIsToldWhatThisServerTakes()

        /// <summary>
        /// The WWW-Authenticate of the 401 a station without credentials is
        /// answered with, or null where there is none.
        /// </summary>
        private async Task<String?> TheChallengeOfARefusal()
        {

            using var tcp = new System.Net.Sockets.TcpClient();

            await tcp.ConnectAsync(System.Net.IPAddress.Loopback, Int32.Parse(Controller.OCPPServerSettings.TCPPort!.Value.ToString()));

            var stream = tcp.GetStream();

            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                                        "GET / HTTP/1.1\r\n" +
                                       $"Host: 127.0.0.1:{Controller.OCPPServerSettings.TCPPort}\r\n" +
                                        "Connection: Upgrade\r\n" +
                                        "Upgrade: websocket\r\n" +
                                        "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
                                        "Sec-WebSocket-Version: 13\r\n" +
                                        "Sec-WebSocket-Protocol: ocpp2.1\r\n" +
                                        "\r\n"));

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var answer = new StringBuilder();
            var buffer = new Byte[4096];

            while (!answer.ToString().Contains("\r\n\r\n"))
            {

                var read = await stream.ReadAsync(buffer, timeout.Token);

                if (read == 0)
                    break;

                answer.Append(Encoding.ASCII.GetString(buffer, 0, read));

            }

            Assert.That(answer.ToString(), Does.StartWith("HTTP/1.1 401"));

            return answer.ToString().
                          Split("\r\n").
                          FirstOrDefault(line => line.StartsWith("WWW-Authenticate:", StringComparison.OrdinalIgnoreCase));

        }

        /// <summary>
        /// The 401 names what this server takes on this port - the schemes
        /// its enabled login groups allow for the security profile of the
        /// port - and nothing about who asked: both where a group takes a
        /// password and one a one-time token, the one where only one is
        /// taken, and none where nothing but a certificate is.
        /// </summary>
        [Test]
        public async Task AStationThatIsTurnedAwayIsToldWhatThisServerTakes()
        {

            void TheDefaultGroupTakes(Boolean Enabled, params AuthMethod[] Methods)
                => Assert.That(Controller.WebSocketLogins.TryAddOrUpdateGroup(WebSocketLoginGroup.DefaultId, "Default", Enabled, Methods, [ WebSocketClientAuthentication.HTTPAuthWithoutTLS, WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out var error),
                               Is.True, error);

            var asItIsMade      = await TheChallengeOfARefusal();

            TheDefaultGroupTakes(true, AuthMethod.TOTP);
            var tokensOnly      = await TheChallengeOfARefusal();

            TheDefaultGroupTakes(true, AuthMethod.Basic);
            var passwordsOnly   = await TheChallengeOfARefusal();

            TheDefaultGroupTakes(true, AuthMethod.Certificate);
            var certificates    = await TheChallengeOfARefusal();

            // What another group takes counts as well - where it is enabled,
            // and for the profile of this port, which is 1.
            Assert.That(Controller.WebSocketLogins.TryAddOrUpdateGroup("field", "Field test", true, [AuthMethod.TOTP], [ WebSocketClientAuthentication.HTTPAuthWithoutTLS, WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out var fieldError),
                        Is.True, fieldError);
            var anotherGroup    = await TheChallengeOfARefusal();

            Assert.That(Controller.WebSocketLogins.TryAddOrUpdateGroup("field", "Field test", true, [AuthMethod.TOTP], [ WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out fieldError),
                        Is.True, fieldError);
            var anotherProfile  = await TheChallengeOfARefusal();

            Assert.That(Controller.WebSocketLogins.TryAddOrUpdateGroup("field", "Field test", false, [AuthMethod.TOTP], [ WebSocketClientAuthentication.HTTPAuthWithoutTLS, WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out fieldError),
                        Is.True, fieldError);
            var switchedOff     = await TheChallengeOfARefusal();

            Assert.Multiple(() => {
                Assert.That(asItIsMade,      Is.EqualTo("WWW-Authenticate: Basic realm=\"OCPP\", charset=\"UTF-8\", TOTP realm=\"OCPP\""));
                Assert.That(tokensOnly,      Is.EqualTo("WWW-Authenticate: TOTP realm=\"OCPP\""));
                Assert.That(passwordsOnly,   Is.EqualTo("WWW-Authenticate: Basic realm=\"OCPP\", charset=\"UTF-8\""));
                Assert.That(certificates,    Is.Null,  "a server that takes certificates alone offered something else");
                Assert.That(anotherGroup,    Is.EqualTo("WWW-Authenticate: TOTP realm=\"OCPP\""));
                Assert.That(anotherProfile,  Is.Null,  "what a group takes on another security profile was offered on this port");
                Assert.That(switchedOff,     Is.Null,  "what a group that is switched off takes was offered");
            });

        }

        #endregion


        #region (private) Connect(Authorization) / BasicAuth(...) / TOTPAuth(...)

        /// <summary>
        /// One upgrade request with whatever Authorization header the test
        /// wants to try, and whether it got in.
        /// </summary>
        private async Task<(Boolean Connected, String? Why)> Connect(String? Authorization)
        {

            using var client = new ClientWebSocket();

            client.Options.AddSubProtocol("ocpp2.1");

            if (Authorization is not null)
                client.Options.SetRequestHeader("Authorization", Authorization);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            try
            {
                await client.ConnectAsync(
                          new Uri($"ws://127.0.0.1:{Controller.OCPPServerSettings.TCPPort}"),
                          timeout.Token
                      );
            }
            catch (Exception e)
            {
                return (false, e.Message);
            }

            // Whether the charging station got in was decided by the upgrade,
            // and it has just succeeded. How the socket is taken down again is
            // a different question: a station that says nothing afterwards can
            // be dropped by the server before the closing handshake finishes,
            // and reporting that as a refusal would fail a test for the one
            // thing it is not about.
            try
            {
                await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
            }
            catch (Exception)
            { }

            return (true, null);

        }

        private static String BasicAuth(String Id, String Password)

            => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Id}:{Password}"));

        /// <summary>
        /// The header a charging station sends, built the way Hermod builds it
        /// on the other side rather than by hand - what is being tested is the
        /// controller, not the test's idea of the format.
        /// </summary>
        private static String TOTPAuth(String           Id,
                                       String           SharedSecret   = TheSecret,
                                       DateTimeOffset?  When           = null)
        {

            var (token, _, _) = TOTPGenerator.GenerateTOTP(
                                    SharedSecret,
                                    TOTPSettings.DefaultValidityTime,
                                    TOTPSettings.DefaultLength,
                                    TOTPSettings.DefaultAlphabet,
                                    When ?? DateTimeOffset.UtcNow,
                                    null,
                                    TOTPHashAlgorithm.SHA256
                                );

            return HTTPTOTPAuthentication.Create(Id, token).HTTPText;

        }

        /// <summary>
        /// A charging station that may be let in with a one-time token, with
        /// everything at the default both ends agree on.
        /// </summary>
        private void GiveATokenTo(User_Id Id, String? Group = null)
        {

            if (!Controller.WebSocketLogins.TrySetTOTPAuthentication(Id, TheSecret, null, null, null, null, Group, null,
                                                     out var error))
            {
                throw new InvalidOperationException($"The test's own TOTP login was refused: {error}");
            }

        }

        #endregion


        #region AStationWithAOneTimeTokenGetsIn()

        [Test]
        public async Task AStationWithAOneTimeTokenGetsIn()
        {

            GiveATokenTo(User_Id.Parse("cs001"));

            var (connected, why) = await Connect(TOTPAuth("cs001"));

            Assert.That(connected, Is.True, why);

        }

        #endregion

        #region AWrongTokenIsTurnedAway()

        [Test]
        public async Task AWrongTokenIsTurnedAway()
        {

            GiveATokenTo(User_Id.Parse("cs001"));

            var (connected, _) = await Connect(TOTPAuth("cs001", SharedSecret: "a-completely-different-secret"));

            Assert.That(connected, Is.False);

        }

        #endregion

        #region ATokenFromAnHourAgoIsTurnedAway()

        [Test]
        public async Task ATokenFromAnHourAgoIsTurnedAway()
        {

            GiveATokenTo(User_Id.Parse("cs001"));

            var (connected, _) = await Connect(TOTPAuth("cs001", When: DateTimeOffset.UtcNow.AddHours(-1)));

            Assert.That(connected, Is.False,
                        "A token from an hour ago was accepted, which would make the whole exercise pointless.");

        }

        #endregion

        #region AStationNobodyGaveATokenToIsTurnedAway()

        [Test]
        public async Task AStationNobodyGaveATokenToIsTurnedAway()
        {

            var (connected, _) = await Connect(TOTPAuth("cs404"));

            Assert.That(connected, Is.False);

        }

        #endregion

        #region AStationWithOnlyAPasswordCannotUseAToken()

        [Test]
        public async Task AStationWithOnlyAPasswordCannotUseAToken()
        {

            Controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("cs001"), ThePassword, null, null, out _);

            var (connected, _) = await Connect(TOTPAuth("cs001"));

            Assert.That(connected, Is.False);

        }

        #endregion

        #region ATLSBoundTokenIsTurnedAwayBecauseItCannotBeChecked()

        /// <summary>
        /// A token bound to the TLS session needs TLS exporter material - and
        /// .NET does not offer that on an SslStream. A station whose login
        /// asks for the binding cannot be let in over HTTP/1.1, whatever it
        /// sends, and the refusal has to say what to change rather than look
        /// like a wrong token.
        /// </summary>
        [Test]
        public async Task ATLSBoundTokenIsTurnedAwayBecauseItCannotBeChecked()
        {

            GiveATokenTo(User_Id.Parse("cs001"));

            if (!Controller.WebSocketLogins.TrySetTOTPBinding(User_Id.Parse("cs001"), true, out var error))
                throw new InvalidOperationException($"The test's own TOTP binding was refused: {error}");

            var (connected, _) = await Connect(TOTPAuth("cs001"));

            Assert.That(connected, Is.False);

        }

        #endregion


        #region ALoginMayCarryBothAndEitherOneGetsItIn()

        /// <summary>
        /// A station being moved from a password to a token has to be able to
        /// use either while it is being moved.
        /// </summary>
        [Test]
        public async Task ALoginMayCarryBothAndEitherOneGetsItIn()
        {

            Controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("cs001"), ThePassword, null, null, out _);
            GiveATokenTo(User_Id.Parse("cs001"));

            var withAPassword = await Connect(BasicAuth("cs001", ThePassword));
            var withAToken    = await Connect(TOTPAuth("cs001"));

            Assert.Multiple(() => {
                Assert.That(withAPassword.Connected,  Is.True, withAPassword.Why);
                Assert.That(withAToken.Connected,     Is.True, withAToken.Why);
            });

        }

        #endregion

        #region TakingThePasswordAwayLeavesTheTokenWorking()

        [Test]
        public async Task TakingThePasswordAwayLeavesTheTokenWorking()
        {

            Controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("cs001"), ThePassword, null, null, out _);
            GiveATokenTo(User_Id.Parse("cs001"));

            Assert.That(Controller.WebSocketLogins.TryClearPassword(User_Id.Parse("cs001"), out var error), Is.True, error);

            var withAPassword = await Connect(BasicAuth("cs001", ThePassword));
            var withAToken    = await Connect(TOTPAuth("cs001"));

            Assert.Multiple(() => {
                Assert.That(withAPassword.Connected,  Is.False,
                            "The password was taken away and still let the charging station in.");
                Assert.That(withAToken.Connected,     Is.True, withAToken.Why);
            });

        }

        #endregion


        #region AGroupThatDoesNotAcceptTokensTurnsOneAway()

        [Test]
        public async Task AGroupThatDoesNotAcceptTokensTurnsOneAway()
        {

            Controller.WebSocketLogins.TryAddOrUpdateGroup(
                "passwords-only", "Passwords only", true, [AuthMethod.Basic], [ WebSocketClientAuthentication.HTTPAuthWithoutTLS, WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out _);

            GiveATokenTo(User_Id.Parse("cs001"), "passwords-only");

            var (connected, _) = await Connect(TOTPAuth("cs001"));

            Assert.That(connected, Is.False,
                        "The group does not accept one-time tokens and a correct one still got in.");

        }

        #endregion

        #region AGroupThatDoesNotAcceptPasswordsTurnsOneAway()

        [Test]
        public async Task AGroupThatDoesNotAcceptPasswordsTurnsOneAway()
        {

            Controller.WebSocketLogins.TryAddOrUpdateGroup(
                "tokens-only", "Tokens only", true, [AuthMethod.TOTP], [ WebSocketClientAuthentication.HTTPAuthWithoutTLS, WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out _);

            Controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("cs001"), ThePassword, "tokens-only", null, out _);

            var (connected, _) = await Connect(BasicAuth("cs001", ThePassword));

            Assert.That(connected, Is.False,
                        "The group does not accept passwords and the right password still got in.");

        }

        #endregion

        #region AGroupThatIsSwitchedOffTurnsItsMembersAway()

        /// <summary>
        /// The one move that stops a whole site.
        /// </summary>
        [Test]
        public async Task AGroupThatIsSwitchedOffTurnsItsMembersAway()
        {

            Controller.WebSocketLogins.TryAddOrUpdateGroup(
                "field", "Field test", true, [AuthMethod.Basic, AuthMethod.TOTP], [ WebSocketClientAuthentication.HTTPAuthWithoutTLS, WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out _);

            Controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("cs001"), ThePassword, "field", null, out _);
            GiveATokenTo(User_Id.Parse("cs002"), "field");

            var beforehand = await Connect(BasicAuth("cs001", ThePassword));

            Controller.WebSocketLogins.TryAddOrUpdateGroup(
                "field", "Field test", false, [AuthMethod.Basic, AuthMethod.TOTP], [ WebSocketClientAuthentication.HTTPAuthWithoutTLS, WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out _);

            var withAPassword = await Connect(BasicAuth("cs001", ThePassword));
            var withAToken    = await Connect(TOTPAuth("cs002"));

            Assert.Multiple(() => {
                Assert.That(beforehand.Connected,     Is.True, beforehand.Why);
                Assert.That(withAPassword.Connected,  Is.False, "A switched-off group still let a password in.");
                Assert.That(withAToken.Connected,     Is.False, "A switched-off group still let a token in.");
            });

        }

        #endregion

        #region AGroupThatDoesNotAcceptThisProfileTurnsItsMembersAway()

        /// <summary>
        /// This port is unencrypted, so everything on it is security profile 1.
        /// A group that only ever comes in over TLS has no business here.
        /// </summary>
        [Test]
        public async Task AGroupThatDoesNotAcceptThisProfileTurnsItsMembersAway()
        {

            Controller.WebSocketLogins.TryAddOrUpdateGroup(
                "encrypted-only", "Encrypted only", true, [AuthMethod.Basic, AuthMethod.TOTP], [ WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out _);

            Controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("cs001"), ThePassword, "encrypted-only", null, out _);

            var (connected, _) = await Connect(BasicAuth("cs001", ThePassword));

            Assert.That(connected, Is.False,
                        "A group that does not accept security profile 1 was let in on an unencrypted port.");

        }

        #endregion

        #region MovingALoginIntoAnotherGroupTakesEffectOnTheNextConnection()

        /// <summary>
        /// Not at the next start: a station that has just been shut out must be
        /// shut out now.
        /// </summary>
        [Test]
        public async Task MovingALoginIntoAnotherGroupTakesEffectOnTheNextConnection()
        {

            Controller.WebSocketLogins.TryAddOrUpdateGroup(
                "tokens-only", "Tokens only", true, [AuthMethod.TOTP], [ WebSocketClientAuthentication.HTTPAuthWithoutTLS, WebSocketClientAuthentication.HTTPAuthOverTLS, WebSocketClientAuthentication.TLSClientCertificate ], null, out _);

            Controller.WebSocketLogins.TrySetPasswordAuthentication(User_Id.Parse("cs001"), ThePassword, null, null, out _);

            var beforehand = await Connect(BasicAuth("cs001", ThePassword));

            Assert.That(Controller.WebSocketLogins.TrySetGroup(User_Id.Parse("cs001"), "tokens-only", out var error), Is.True, error);

            var afterwards = await Connect(BasicAuth("cs001", ThePassword));

            Assert.Multiple(() => {
                Assert.That(beforehand.Connected,  Is.True, beforehand.Why);
                Assert.That(afterwards.Connected,  Is.False, "The move did not take effect until the next start.");
            });

        }

        #endregion

    }

}
