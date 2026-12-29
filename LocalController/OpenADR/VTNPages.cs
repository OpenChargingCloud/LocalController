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

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

#endregion

namespace cloud.charging.open.LocalController.OpenADR
{

    /// <summary>
    /// Reading a list of the VTN page by page, whatever it is asked over.
    /// </summary>
    internal static class VTNPages
    {

        #region (static) ReadAll(What, Page)

        /// <summary>
        /// All of a list: page by page, until one has nothing new.
        /// </summary>
        /// <remarks>
        /// Not until one is shorter than asked for: a VTN may list less at once
        /// than it is asked for, and the limits on its other pages would be taken
        /// for withdrawn. Nor does one that knows no "skip", and lists the same
        /// every time, keep this going.
        /// </remarks>
        /// <param name="What">What is listed, for the problem: "events", "reports", ...</param>
        /// <param name="Page">The page that begins after the given number of objects.</param>
        public static async Task<IReadOnlyList<JObject>> ReadAll(String                                    What,
                                                                 Func<Int32, Task<IReadOnlyList<JObject>>>  Page)
        {

            const Int32 most  = VENClient.MaxPages * VENClient.PageSize;

            var all           = new List<JObject>();
            var seen          = new HashSet<String>(StringComparer.Ordinal);
            var skip          = 0;

            while (true)
            {

                var page    = await Page(skip).ConfigureAwait(false);
                var before  = all.Count;

                // One without an identification is told from another by all it says.
                all.AddRange(page.Where(json => seen.Add(json["id"]?.ToString() ?? json.ToString(Formatting.None))));

                if (all.Count == before)
                    return all;

                if (all.Count > most)
                    throw new VTNException($"The VTN listed more than {most} {What}; this local controller stopped reading there.");

                skip += page.Count;

            }

        }

        #endregion

    }

}
