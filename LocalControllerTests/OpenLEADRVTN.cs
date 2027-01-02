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

using System.Net;
using System.Net.Http.Headers;
using System.Text;

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

using NUnit.Framework;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// The reference VTN of OpenADR 3.1, openleadr-rs, seen from its business
    /// logic: what a grid operator does there - programs, events, VENs and
    /// their logins - and what it reads of the reports.
    /// </summary>
    /// <remarks>
    /// All of it as JSON written and read by hand, and none of it through the
    /// OpenADR library of this controller: a mistake that library makes both
    /// ways would otherwise be invisible here.
    /// </remarks>
    internal sealed class OpenLEADRVTN : IDisposable
    {

        #region Data

        /// <summary>
        /// The environment variable that says where the VTN is.
        /// </summary>
        public const String  URLVariable  = "OPENLEADR_VTN_URL";

        private readonly HttpClient    http;
        private readonly List<String>  toDelete  = [];

        #endregion

        #region Properties

        /// <summary>
        /// Where the VTN is, ending with a slash.
        /// </summary>
        public String  VTNURL     { get; }

        /// <summary>
        /// The program the events of this test are of.
        /// </summary>
        public String  ProgramID  { get; private set; } = "";

        #endregion

        #region Constructor(s)

        private OpenLEADRVTN(String VTNURL)
        {
            this.VTNURL  = VTNURL.TrimEnd('/') + "/";
            this.http    = new HttpClient {
                               BaseAddress  = new Uri(this.VTNURL),
                               Timeout      = TimeSpan.FromSeconds(20)
                           };
        }

        /// <summary>
        /// Signed in at the VTN, with a program of its own. The test is ignored
        /// where nobody says where a VTN is - and fails where it is said, but
        /// none answers.
        /// </summary>
        public static async Task<OpenLEADRVTN> SignedIn()
        {

            var url = Environment.GetEnvironmentVariable(URLVariable);

            if (String.IsNullOrWhiteSpace(url))
                Assert.Ignore($"No openleadr-rs to test against: start interop/openleadr-rs/docker-compose.yml and set {URLVariable}, see the README there.");

            var vtn = new OpenLEADRVTN(url!);

            try
            {

                var (status, answer) = await vtn.Token("bl-client", "bl-client");

                Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"The business logic could not sign in: {answer}");

                vtn.http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", answer?.Value<String>("access_token"));

                vtn.ProgramID = await vtn.Create("programs", new JObject(
                                    new JProperty("objectType",   "PROGRAM"),
                                    new JProperty("programName",  $"grid-limits-{Guid.NewGuid():N}")
                                ));

                return vtn;

            }
            catch
            {
                vtn.Dispose();
                throw;
            }

        }

        #endregion


        #region AddVEN(Name, Secret, params Targets)

        /// <summary>
        /// A VEN with a login of its own: its client ID is its name.
        /// </summary>
        public async Task AddVEN(String           Name,
                                 String           Secret,
                                 params String[]  Targets)
        {

            var user = await Create("users", new JObject(
                           new JProperty("reference",  Name),
                           new JProperty("scope",      new JArray("read_targets", "read_ven_objects", "write_reports_ven"))
                       ));

            var (status, answer) = await Send(HttpMethod.Post, $"users/{user}", new JObject(
                                       new JProperty("client_id",      Name),
                                       new JProperty("client_secret",  Secret)
                                   ));

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"The VEN '{Name}' got no login: {answer}");

            await Create("vens", new JObject(
                new JProperty("objectType",  "BL_VEN_REQUEST"),
                new JProperty("clientID",    Name),
                new JProperty("venName",     Name),
                new JProperty("targets",     new JArray(Targets))
            ));

        }

        #endregion

        #region Limit(Kind, KW, Start, Duration, Target, Name = null)

        /// <summary>
        /// A limit in kW, as an event of one interval.
        /// </summary>
        public JObject Limit(String          Kind,
                             Double          KW,
                             DateTimeOffset  Start,
                             TimeSpan        Duration,
                             String          Target,
                             String?         Name  = null)

            => new (
                   new JProperty("objectType",          "EVENT"),
                   new JProperty("programID",           ProgramID),
                   new JProperty("eventName",           Name ?? "A limit"),
                   new JProperty("targets",             new JArray(Target)),
                   new JProperty("payloadDescriptors",  new JArray(new JObject(
                       new JProperty("objectType",   "EVENT_PAYLOAD_DESCRIPTOR"),
                       new JProperty("payloadType",  Kind),
                       new JProperty("units",        "KW")
                   ))),
                   new JProperty("intervalPeriod",      Period(Start, Duration)),
                   new JProperty("intervals",           new JArray(Interval(0, Kind, KW)))
               );

        public static JObject Period(DateTimeOffset Start, TimeSpan Duration)

            => new (
                   new JProperty("start",     Start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ")),
                   new JProperty("duration",  System.Xml.XmlConvert.ToString(Duration))
               );

        public static JObject Interval(Int32 Id, String Kind, Double Value)

            => new (
                   new JProperty("id",        Id),
                   new JProperty("payloads",  new JArray(new JObject(
                       new JProperty("type",    Kind),
                       new JProperty("values",  new JArray(Value))
                   )))
               );

        #endregion

        #region Create(Path, JSON) / Update(Path, JSON) / Delete(Path)

        /// <summary>
        /// Make an object, and take it away again when the test is over; its
        /// identification.
        /// </summary>
        public async Task<String> Create(String Path, JObject JSON)
        {

            var (status, answer) = await Send(HttpMethod.Post, Path, JSON);

            Assert.That(status, Is.EqualTo(HttpStatusCode.Created), $"POST {Path}: {answer}");

            var id = answer?.Value<String>("id") ?? throw new AssertionException($"POST {Path} answered no id: {answer}");

            toDelete.Add($"{Path}/{id}");

            return id;

        }

        public async Task Update(String Path, JObject JSON)
        {
            var (status, answer) = await Send(HttpMethod.Put, Path, JSON);
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"PUT {Path}: {answer}");
        }

        public async Task Delete(String Path)
        {
            var (status, answer) = await Send(HttpMethod.Delete, Path);
            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"DELETE {Path}: {answer}");
            toDelete.Remove(Path);
        }

        #endregion

        #region ReportsOn(EventId)

        /// <summary>
        /// The reports on an event, as the grid operator reads them.
        /// </summary>
        public async Task<IReadOnlyList<JObject>> ReportsOn(String EventId)
        {

            var (status, answer) = await Send(HttpMethod.Get, $"reports?eventID={EventId}");

            Assert.That(status, Is.EqualTo(HttpStatusCode.OK), $"GET reports: {answer}");

            return [ .. ((JArray) answer!).Cast<JObject>() ];

        }

        #endregion

        #region Withdraw(EventId)

        /// <summary>
        /// Withdraw an event: first the reports on it, and then the event; see
        /// OpenLEADRTests.KeepsAnEventThatWasReportedOn.
        /// </summary>
        public async Task Withdraw(String EventId)
        {

            foreach (var report in await ReportsOn(EventId))
                await Delete($"reports/{report.Value<String>("id")}");

            await Delete($"events/{EventId}");

        }

        #endregion

        #region Token(ClientID, Secret)

        /// <summary>
        /// Ask for a token, the client ID and the secret as they are in HTTP
        /// Basic, and not form-encoded before as RFC 6749 has it.
        /// </summary>
        public async Task<(HttpStatusCode Status, JToken? Answer)> Token(String ClientID, String Secret)
        {

            using var request = new HttpRequestMessage(HttpMethod.Post, "auth/token") {
                                    Content = new FormUrlEncodedContent([ new KeyValuePair<String, String>("grant_type", "client_credentials") ])
                                };

            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ClientID}:{Secret}")));

            return await Send(request);

        }

        #endregion

        #region Send(Method, Path, JSON = null)

        public async Task<(HttpStatusCode Status, JToken? Answer)> Send(HttpMethod Method, String Path, JObject? JSON = null)
        {

            using var request = new HttpRequestMessage(Method, Path);

            if (JSON is not null)
                request.Content = new StringContent(JSON.ToString(Formatting.None), Encoding.UTF8, "application/json");

            return await Send(request);

        }

        private async Task<(HttpStatusCode Status, JToken? Answer)> Send(HttpRequestMessage Request)
        {

            using var response  = await http.SendAsync(Request);
            var       text      = await response.Content.ReadAsStringAsync();

            try
            {
                return (response.StatusCode, text.Length > 0 ? JToken.Parse(text) : null);
            }
            catch (JsonException)
            {
                return (response.StatusCode, new JValue(text));
            }

        }

        #endregion

        #region CleanUp() / Dispose()

        /// <summary>
        /// Take away what this test made, the last thing first.
        /// </summary>
        public async Task CleanUp()
        {
            foreach (var path in Enumerable.Reverse(toDelete).ToArray())
            {
                if (path.StartsWith("events/", StringComparison.Ordinal))
                    await Withdraw(path["events/".Length..]);
                else
                    await Send(HttpMethod.Delete, path);
            }
        }

        public void Dispose()
            => http.Dispose();

        #endregion

    }

}
