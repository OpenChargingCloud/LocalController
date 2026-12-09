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

using System.Net;
using System.Security.Cryptography;

using Newtonsoft.Json.Linq;

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using cloud.charging.open.protocols.WWCP.Node.Logins;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// The key pins over the JSON API, as the web interface uses it: the
    /// server key made and shown, a next key announced and switched to, and
    /// key pins given to charging stations and taken away again.
    /// </summary>
    public class KeyPinAPITests : ALocalControllerTests
    {

        #region TheAPI_MakesServerKeys_AndWritesTheirWindows()

        /// <summary>
        /// The station port's server keys over the node's JSON API (Key Pins
        /// Specification 0.2, 9): one made and presented, a second made with a
        /// start ahead beside it - not refused, not presented - and presented
        /// once its start is written to a moment that has come. An end not
        /// after the start is 400, a key that is none of the port's 404.
        /// </summary>
        [Test]
        public async Task TheAPI_MakesServerKeys_AndWritesTheirWindows()
        {

            using var http = await SignedIn();

            // The station port's server keys are the node's: the listener
            // "ocpp" of its certificate store.
            var root       = "/api/v1/certificates/serverKeys/ocpp";
            var ahead      = DateTimeOffset.UtcNow.AddDays(1);

            var made       = await http.PostAsync(root, JSONBody());
            var madeJSON   = JObject.Parse(await made.Content.ReadAsStringAsync());

            Assert.That(made.StatusCode, Is.EqualTo(HttpStatusCode.Created), madeJSON.ToString());

            var firstPin   = madeJSON["key"]!.Value<String>("keyPin")!;

            var second     = await http.PostAsync(root, JSONBody(new JProperty("validFrom", ahead.ToString("o"))));
            var secondJSON = JObject.Parse(await second.Content.ReadAsStringAsync());
            var secondPin  = secondJSON["key"]?.Value<String>("keyPin") ?? "";

            var before     = await GetJSON(http, root);

            var backwards  = await http.PatchAsync($"{root}/{secondPin}", JSONBody(new JProperty("validUntil", ahead.AddHours(-1).ToString("o"))));
            var unknown    = await http.PatchAsync($"{root}/{new String('0', 64)}", JSONBody(new JProperty("validFrom", ahead.ToString("o"))));

            // After the start of the first key, to the second, and passed.
            var first      = Controller.Certificates.ServerKeys(StationPortCertificates.Listener).Single(key => key.KeyPin.ToHex() == firstPin);
            var come       = DateTimeOffset.FromUnixTimeSeconds(first.CreatedAt.ToUnixTimeSeconds() + 1);

            while (DateTimeOffset.UtcNow <= come)
                await Task.Delay(50);

            var started    = await http.PatchAsync($"{root}/{secondPin}", JSONBody(new JProperty("validFrom", come.ToString("o"))));
            var after      = JObject.Parse(await started.Content.ReadAsStringAsync());

            Assert.Multiple(() => {

                Assert.That(firstPin,                                                       Does.Match("^[0-9a-f]{64}$"));
                Assert.That(second.StatusCode,                                              Is.EqualTo(HttpStatusCode.Created), secondJSON.ToString());
                Assert.That(Controller.Certificates.ServerKeys(StationPortCertificates.Listener).Select(key => key.KeyPin.ToHex()),
                                                                                            Is.EquivalentTo(new[] { firstPin, secondPin }));

                Assert.That(before.Value<String>("presented"),                              Is.EqualTo(firstPin), "a key with a start ahead is presented");
                Assert.That(before["keyPins"]!.Values<String>(),                            Is.EqualTo(new[] { firstPin, secondPin }));
                Assert.That(before["keys"]!.OfType<JObject>().Single(key => key.Value<String>("keyPin") == secondPin).Value<String>("state"),
                                                                                            Is.EqualTo("ahead"));

                Assert.That(backwards.StatusCode,                                           Is.EqualTo(HttpStatusCode.BadRequest), "an end before the start was written");
                Assert.That(unknown.  StatusCode,                                           Is.EqualTo(HttpStatusCode.NotFound));

                Assert.That(started.StatusCode,                                             Is.EqualTo(HttpStatusCode.OK), after.ToString());
                Assert.That(after["serverKeys"]!.Value<String>("presented"),                Is.EqualTo(secondPin), "the key whose start came is not presented");
                Assert.That(after["serverKeys"]!["keyPins"]!.Values<String>(),              Is.EqualTo(new[] { secondPin, firstPin }), "the key before is not pinned any more, though nothing ended it");

            });

        }

        #endregion

        #region TheAPI_GivesAndTakesKeyPins()

        [Test]
        public async Task TheAPI_GivesAndTakesKeyPins()
        {

            using var http = await SignedIn();
            using var key  = ECDsa.Create(ECCurve.NamedCurves.nistP256);

            var pin      = KeyPin.FromKey(key);
            var root     = "/api/v1/configuration/ocpp-server/logins";

            var given    = await http.PostAsync($"{root}/cs001/keyPins", JSONBody(new JProperty("pin",    pin.ToHexWithColons()),
                                                                                   new JProperty("label",  "bay 1")));

            Assert.That(given.StatusCode, Is.EqualTo(HttpStatusCode.OK), await given.Content.ReadAsStringAsync());

            var stations = await GetJSON(http, root);
            var cs001    = stations["logins"]!.OfType<JObject>().Single(station => station.Value<String>("login") == "cs001");

            var shared   = await http.PostAsync($"{root}/cs002/keyPins", JSONBody(new JProperty("pin", pin.ToHex())));
            var bad      = await http.PostAsync($"{root}/cs002/keyPins", JSONBody(new JProperty("pin", "SHA256:47DEQpj8HBSa+/TImW+5JCeuQeRkm5NMpJWZG3hSuFU")));

            Assert.Multiple(() => {
                Assert.That(cs001.Value<Boolean>("hasKeyPin"),              Is.True);
                Assert.That(cs001["keyPins"]?[0]?.Value<String>("pin"),     Is.EqualTo(pin.ToHex()));
                Assert.That(cs001["keyPins"]?[0]?.Value<String>("label"),   Is.EqualTo("bay 1"));
                Assert.That(cs001["keyPins"]?[0]?.Value<String>("addedBy"), Is.Not.Null);
                Assert.That(shared.StatusCode,                              Is.EqualTo(HttpStatusCode.BadRequest), "one pin was given to two stations");
                Assert.That(bad.StatusCode,                                 Is.EqualTo(HttpStatusCode.BadRequest), "an SSH fingerprint was taken for a key pin");
            });

            var taken    = await http.DeleteAsync($"{root}/cs001/keyPins/{pin.ToHex()}");

            Assert.That(taken.StatusCode, Is.EqualTo(HttpStatusCode.OK), await taken.Content.ReadAsStringAsync());
            Assert.That(Controller.WebSocketLogins.TryGet(User_Id.Parse("cs001"), out var login) && !login.HasKeyPin, Is.True);

            var again    = await http.DeleteAsync($"{root}/cs001/keyPins/{pin.ToHex()}");

            Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        }

        #endregion

    }

}
