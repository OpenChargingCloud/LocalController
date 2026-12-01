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

using NUnit.Framework;

using org.GraphDefined.Vanaheimr.Hermod.HTTP;

using cloud.charging.open.protocols.WWCP.Node.TestKit;

#endregion

namespace cloud.charging.open.LocalController.Tests
{

    /// <summary>
    /// Nothing of the local controller is made below the program: under
    /// systemd the program lies read-only in /opt/localcontrollercli
    /// (ProtectSystem=strict), and a directory made there at the start ends
    /// the start with "Read-only file system".
    /// </summary>
    public class ProgramDirectoryTests
    {

        #region NothingOfTheControllerIsMadeBelowTheProgram()

        /// <summary>
        /// A local controller that starts makes no directory below the
        /// program - where Hermod's HTTP API makes "default" for its log files
        /// when it is not told where they go - and its web interface and JSON
        /// API keep their log files elsewhere.
        /// </summary>
        [Test]
        public async Task NothingOfTheControllerIsMadeBelowTheProgram()
        {

            var program = Path.GetFullPath(AppContext.BaseDirectory);

            // Left behind, empty, by a test run of a controller before the fix:
            // a directory that is there already cannot be seen being made.
            var stray   = Path.Combine(program, AHTTPAPIBase.DefaultHTTPAPI_LoggingPath);

            if (Directory.Exists(stray))
            {
                try
                {
                    Directory.Delete(stray, recursive: false);
                }
                catch (IOException)
                {
                    Assert.Inconclusive($"{stray} is there and not empty, so it cannot be seen whether the controller makes it.");
                }
            }

            var before    = Directory.GetDirectories(program, "*", SearchOption.AllDirectories).ToHashSet();
            var directory = TestControllers.TemporaryDirectory("below-the-program");

            try
            {

                await using var controller = await TestPorts.StartedOnFreshPorts(() => TestControllers.New(directory, TestControllers.Offline));

                var made = Directory.GetDirectories(program, "*", SearchOption.AllDirectories).
                                     Where (path => !before.Contains(path)).
                                     Select(path => Path.GetRelativePath(program, path)).
                                     ToArray();

                Assert.Multiple(() => {

                    Assert.That(made,                                           Is.Empty, "Made below the program.");

                    Assert.That(controller.API.LoggingPath,                     Does.Not.StartWith(program));
                    Assert.That(controller.WebInterface?.LoggingPath ?? "",     Does.Not.StartWith(program));

                });

            }
            finally
            {
                TestControllers.Remove(directory);
            }

        }

        #endregion

    }

}
