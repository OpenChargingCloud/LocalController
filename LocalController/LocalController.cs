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

using Newtonsoft.Json.Linq;

using org.GraphDefined.Vanaheimr.Illias;
using org.GraphDefined.Vanaheimr.Hermod;
using org.GraphDefined.Vanaheimr.Hermod.DNS;
using org.GraphDefined.Vanaheimr.Hermod.HTTP;
using org.GraphDefined.Vanaheimr.Norn.NTS;

using cloud.charging.open.protocols.WWCP.NetworkingNode;

using OCPPv2_1_LC = cloud.charging.open.protocols.OCPPv2_1.LocalController;

using cloud.charging.open.protocols.WWCP.Node;
using cloud.charging.open.protocols.OCPP.Node;
using cloud.charging.open.protocols.WWCP.Node.Connections;
using cloud.charging.open.protocols.WWCP.Node.Logging;
using cloud.charging.open.protocols.WWCP.Node.Certificates;
using cloud.charging.open.protocols.WWCP.Node.Configuration;
using cloud.charging.open.protocols.WWCP.Node.SecureShell;

using cloud.charging.open.LocalController.Configuration;
using cloud.charging.open.LocalController.CommandLine;
using cloud.charging.open.LocalController.Web;
using cloud.charging.open.protocols.OCPP.Node.Serving;

#endregion

namespace cloud.charging.open.LocalController
{

    /// <summary>
    /// One local controller: the OCPP node it speaks through, the server its
    /// charging stations connect to, the line up to its CSMS, the JSON API at
    /// "/api" and the web interface at "/".
    /// </summary>
    /// <remarks>
    /// The web interface is a bundle of HTML, CSS and JavaScript built by
    /// webpack from Frontend/ and embedded into this assembly, so that the
    /// controller is one file to deploy and needs nothing installed beside it.
    /// The browser and the controller talk over the JSON API and one
    /// Server-Sent Events stream; nothing is rendered on the server.
    ///
    /// A local controller sits between a CSMS above it and the charging
    /// stations below, and is normally the only thing in a car park with a
    /// keyboard within reach of it. That is what this web interface is for: it
    /// is the one place where somebody can see what the box is doing without
    /// having a back end to ask.
    ///
    /// Everything around that - the log, the configuration file, name
    /// resolution and the time, the accounts, and the HTTP server with the web
    /// interface behind it - is the <see cref="WWCPNode"/> below, which a
    /// vehicle and a charging station are built on as well. What is here is
    /// what makes one of those a local controller.
    /// </remarks>
    public partial class LocalController : OCPPServingNode
    {

        #region Data

        /// <summary>
        /// The manifest resource prefix of the embedded frontend bundle
        /// (see the EmbedFrontend target of LocalController.csproj).
        /// </summary>
        public const String  HTTPRoot            = "cloud.charging.open.LocalController.HTTPRoot.";

        /// <summary>
        /// The TCP port the web interface listens on, unless another is given.
        /// </summary>
        /// <remarks>
        /// Next to the ports an OpenChargingCloud charging station uses (2348,
        /// 2349) and not one of them: a local controller and a station are
        /// often tried out on the same bench, and two web interfaces fighting
        /// over one socket is a confusing way to find that out. The node below
        /// has a port of its own for a node of no particular kind, and this one
        /// is handed to it rather than left to it.
        /// </remarks>
        public static new readonly IPPort  DefaultHTTPPort  = IPPort.Parse(2350);

        /// <summary>
        /// What a local controller is to the node below it: what it calls
        /// itself in everything it says, the tag of its own entries, its
        /// product, the one organization of its accounts and what its log
        /// files are called. Known before one is made, for what -h shows.
        /// </summary>
        public static readonly NodeKind  LocalControllerKind  = new (
                                                                    Name:           "local controller",
                                                                    Tag:            "lc",
                                                                    Product:        "LocalController",

                                                                    // What the accounts of every local
                                                                    // controller that has ever run are in:
                                                                    // written into the accounts file at its
                                                                    // first start and read back at every
                                                                    // start since, so it is this and
                                                                    // nothing else.
                                                                    Organization:   "LocalController",

                                                                    LogFilePrefix:  "localcontroller"
                                                                );

        /// <summary>
        /// The kinds of certificate a local controller's store keeps.
        /// </summary>
        /// <remarks>
        /// TLS's kinds of the node's store, and none of ISO 15118's, which are
        /// a vehicle's: the roots a server this controller connects to may
        /// chain to - a time server, a name server, the CSMS - the certificates
        /// of such servers, kept to hold one to by its fingerprint, and what
        /// this controller presents in TLS itself. What its station port
        /// presents is a TLS server identity as well, told the listener
        /// "ocpp" - one an authority issued, or the carrier of a server key the
        /// stations pin, see OCPPServingNode.StationCertificate; which chains it
        /// accepts from charging stations stays in the store of its own it has
        /// always had, ocpp-client-trust. Who its web interface is, where that is served
        /// over HTTPS from the store - "web": { "tls": { "certificate":
        /// "store" } }, or --https - is a TLS server identity: kept whether
        /// or not HTTPS is served yet, as a charging station keeps it, so
        /// that its key can be made here before anything is switched over.
        /// The issuing CAs because a CSMS that connects to this controller may sign
        /// in with a certificate of a CA below a root and show it alone: the
        /// CAs between are kept here to build its chain with, and are believed
        /// nothing by themselves - see WWCPNode.Accepting.
        /// </remarks>
        public static readonly IReadOnlyList<CertificateKind>  CertificateKinds  = [
                                                                                     CertificateKind.TLSRoot,
                                                                                     CertificateKind.TLSServer,
                                                                                     CertificateKind.TLSIdentity,
                                                                                     CertificateKind.TLSServerIdentity,
                                                                                     CertificateKind.TLSIntermediate
                                                                                 ];

        /// <summary>
        /// What a line the libraries below write has to contain to be tagged,
        /// and with what: the table the debug bridge of a local controller
        /// reads by.
        /// </summary>
        /// <remarks>
        /// What a local controller overhears is mostly OCPP going past it in
        /// both directions, so the table leans that way: which side a line is
        /// about - the CSMS above or a charging station below - is worth more
        /// here than which layer it came from. None of the vehicle's ISO 15118
        /// and SLAC, which a controller never hears.
        /// </remarks>
        public static readonly IReadOnlyList<(String Needle, String Tag)> TraceTags = [
            ("ocpp",               "ocpp"),
            ("bootnotification",   "ocpp"),
            ("heartbeat",          "ocpp"),
            ("websocket",          "websocket"),
            ("http",               "http"),
            ("tls",                "tls"),
            ("certificate",        "tls"),
            ("dns",                "dns"),
            ("nts",                "nts"),
            ("ntp",                "nts"),
            ("csms",               "csms"),
            ("charging station",   "station"),
            ("chargingstation",    "station"),
            ("chargebox",          "station"),
            ("routing",            "routing"),
            ("forward",            "routing")
        ];

        private readonly  OCPPv2_1_LC.TestLocalControllerNode  lc01;

        #endregion

        #region Properties

        /// <summary>
        /// Who this local controller says it is when it speaks OCPP.
        /// </summary>
        /// <remarks>
        /// As it was read at the start. Unlike the name servers and the time
        /// server this is not changeable while running - see
        /// <see cref="OCPPConfiguration"/> for why an identification is a
        /// different kind of setting from an address.
        /// </remarks>
        public OCPPConfiguration      OCPP                   { get; }

        /// <summary>
        /// The OCPP 2.1 local controller node this controller speaks through.
        /// </summary>
        public OCPPv2_1_LC.TestLocalControllerNode  Node
            => lc01;

        /// <summary>
        /// The JSON API at "/api/".
        /// </summary>
        public LCHTTPAPI              API                    { get; }

        #endregion

        #region Constructor(s)

        /// <summary>
        /// Create a local controller with a web interface in front of it.
        /// Nothing listens yet: <see cref="WWCPNode.Start"/> does.
        /// </summary>
        /// <param name="DNSClient">The DNS client used by everything below.</param>
        /// <param name="NTSClient">The time client.</param>
        /// <param name="HTTPServer">An HTTP server to register within, or null to make one.</param>
        /// <param name="BasePath">What everything of this controller sits below; the root by default. Something else only where several of these programs share one HTTP server.</param>
        /// <param name="HTTPRootPath">The root path of the JSON API, "/api" below <paramref name="BasePath"/> by default.</param>
        /// <param name="ExtAPI">An HTTPExt API to sign in against, or null for one of this controller's own. Handing one in is what makes one sign-in open several of these programs at once.</param>
        /// <param name="HTTPHostname">The address to listen on; the loopback address by default.</param>
        /// <param name="HTTPPort">The TCP port to listen on.</param>
        /// <param name="AccountsPath">The directory the accounts live in between starts; "accounts" beside the process by default.</param>
        /// <param name="ConfigFile">Where everything this controller can be told in writing lives: one file, whose sections the node below and the controller each read for themselves; "configuration.json" beside the process by default.</param>
        /// <param name="OCPP">Who this controller says it is in OCPP, unless the configuration file says otherwise.</param>
        /// <param name="Frontend">Where the web interface comes from; the bundle embedded in this assembly by default.</param>
        /// <param name="CertificatesPath">The directory the certificate store lives in between starts; what the configuration file says, or "certificates" beside it, by default.</param>
        /// <param name="Log">The event log; a new one by default.</param>
        /// <param name="LogToConsole">Whether the event log is also written to the console.</param>
        /// <param name="ConsoleLogLevel">What the console shows of it.</param>
        /// <param name="LogPath">The directory the log files are written to, or null to write none.</param>
        /// <param name="BridgeDebugLog">Whether what the libraries below write with DebugX ends up in the log.</param>
        /// <param name="TimeProvider">Where this controller reads the time; the system clock by default.</param>
        /// <param name="SSH">What the program says about serving the command line over SSH; nothing by default - see SSHSettings.</param>
        /// <param name="Web">What the program says of HTTPS and of the reverse proxies in front - --https, --https-cert, --redirect-port and --trusted-proxy - over the "web" section of the configuration file; nothing by default, and then the file alone says it.</param>
        public LocalController(DNSClient?             DNSClient          = null,
                               NTSClient?             NTSClient          = null,
                               HTTPServer?            HTTPServer         = null,
                               HTTPPath?              BasePath           = null,
                               HTTPPath?              HTTPRootPath       = null,
                               HTTPExtAPI?            ExtAPI             = null,
                               IPAddress?            HTTPHostname       = null,
                               IPPort?                HTTPPort           = null,
                               String?                AccountsPath       = null,
                               WWCPConfigFile?        ConfigFile         = null,
                               OCPPConfiguration?     OCPP               = null,
                               IStaticContentSource?  Frontend           = null,
                               String?                CertificatesPath   = null,
                               EventLog?              Log                = null,
                               Boolean                LogToConsole       = true,
                               LogLevel               ConsoleLogLevel    = LogLevel.Info,
                               String?                LogPath            = null,
                               Boolean                BridgeDebugLog     = true,
                               TimeProvider?          TimeProvider       = null,
                               SSHSettings?           SSH                = null,
                               WebConfiguration?      Web                = null)

            : base(Kind:               LocalControllerKind,
                   Version:            typeof(LocalController).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                   HTTPPort:           HTTPPort ?? DefaultHTTPPort,
                   HTTPHostname:       HTTPHostname,
                   HTTPServer:         HTTPServer,
                   BasePath:           BasePath,
                   HTTPRootPath:       HTTPRootPath,
                   ExtAPI:             ExtAPI,
                   AccountsPath:       AccountsPath,
                   Resources:          LocalControllerAccess.Resources,
                   RoleDefinitions:    LocalControllerAccess.Roles,
                   ConfigFile:         ConfigFile,
                   DNSClient:          DNSClient,
                   NTSClient:          NTSClient,
                   Frontend:           Frontend ?? new EmbeddedContentSource(HTTPRoot, typeof(LocalController).Assembly),
                   CertificatesPath:   CertificatesPath,
                   CertificateKinds:   CertificateKinds,

                   // Who the controller is to a CSMS it connects to may be made
                   // here: a key, a signing request, and the certificate
                   // that comes back for it. The key never leaves. And
                   // who its own web interface is, as a charging station
                   // does it: a key made here need not be carried to the
                   // controller. And what the charging station port
                   // presents, a TLS server identity told "ocpp", which
                   // every serving node makes keys for - see
                   // OCPPServingNode.
                   CertificateRequestKinds: [ CertificateKind.TLSIdentity, CertificateKind.TLSServerIdentity ],

                   Log:                Log,
                   LogToConsole:       LogToConsole,
                   ConsoleLogLevel:    ConsoleLogLevel,
                   LogPath:            LogPath,
                   BridgeDebugLog:     BridgeDebugLog,
                   TraceTags:          TraceTags,
                   TimeProvider:       TimeProvider,
                   SSH:                SSH,
                   Web:                Web)

        {

            #region What the configuration file says about a local controller

            // Its own sections of the document the node below has already
            // read: the ones that reading passed over are the ones this is
            // for.
            if (!ControllerConfiguration.TryParse(ConfigurationDocument, out var configuration, out var problem))
                throw new InvalidOperationException($"'{this.ConfigFile.Path}': {problem} Repair or remove '{this.ConfigFile.Path}' and start again.");

            if (!configuration.IsEmpty)
                this.Log.Info($"Local controller configuration from '{this.ConfigFile.Path}': {configuration}.", "config");

            #endregion

            #region Who this local controller says it is

            this.OCPP = configuration.OCPP
                            ?? OCPP
                            ?? new OCPPConfiguration();

            #endregion

            #region The JSON API

            this.Log.Info(
                OwnsExtAPI
                    ? $"The accounts of this local controller are in '{this.ExtAPI.DatabaseFileName}', its HTTPExt API at '{this.ExtAPI.RootPath}'."
                    : $"This local controller signs in against accounts it shares, at '{this.ExtAPI.RootPath}'.",
                "web", "http"
            );

            // The JSON API at "/api", beside the web interface the node below
            // has already put at "/". The more specific of the two, so that an
            // unknown /api path never reaches the single-page-application
            // stub.
            this.API           = new LCHTTPAPI(
                                     HTTPServer:  this.HTTPServer,
                                     Controller:  this,
                                     ExtAPI:      this.ExtAPI,
                                     Log:         this.Log,
                                     APIPath:     this.HTTPRootPath,
                                     Version:     Version
                                 );

            #endregion

            #region The OCPP node

            // What OCPP shows of the name servers and the time servers follows
            // this node from now on, whichever OCPP node is given it below.
            // What this controller connects to, what it proves itself with there
            // and whom it believes: the stores a charging station has, beside
            // the configuration file as everything else it was given. Before
            // anything that asks for them - the device model asks which name
            // servers share a connection over SSH while it is configured.
            BuildConnectionStores();

            deviceModelBridge = NewDeviceModelBridge();

            lc01 = BuildOCPPNode(this.OCPP);

            // What only the CSMS asks - InstallSSHKey, SetVariables, Reset and the
            // like - over the controller's line up to it, and from no station; and
            // what a station sends on, up to the CSMS in its own name, and to no
            // other station.
            AttachRequestGate(lc01);
            AttachForwardingGate(lc01);

            AttachSSHKeyMessages(lc01);
            AttachSignaturePolicy(lc01);

            // EVQICtrlr[TLSServer]: the key pins of the station port for the
            // CSMS to read, and each key's start and end for it to write.
            AttachKeyPins(lc01);

            // EnrollCertificate of a ServerCertificate: a server key of the
            // station port the CSMS has this controller make, and its
            // certificate by CertificateSigned (white paper "Certificate
            // Enrollment over OCPP", section 6.2). And that of any other key
            // this controller made, the one it shows its CSMS among them.
            lc01.OnCertificateSignedByOwner = CertificateSigned;

            // The cards of the stations are the CSMS's to decide on: sent on,
            // and not answered by the node's own list of stations.
            BuildAuthorization();

            // The name servers and the time servers, as a charging station shows
            // them: DNSClientController, ClockCtrlr, NTPController and theirs.
            deviceModelBridge.Configure(lc01);

            // ResolveDNS from the stations below, over the station port:
            // answered by "dns.ocppResolver", which is off unless switched on -
            // from its zone, or asked of this controller's own name servers,
            // its CSMS over the line up among them, under its own identity
            // with the station in "via" - and refused over a connection this
            // controller dialled itself (white paper "DNS over OCPP", sections
            // 3.1, 5 and 5.4).
            OCPPConnecting.ServeResolveDNS(lc01);

            // "this." and not for tidiness: the parameters of this constructor
            // shadow the properties of the same name, and the "Log" parameter
            // is null whenever the caller did not bring an event log of its own.
            this.Log.Info($"OCPP 2.1 local controller '{lc01.Id}' is set up as {lc01.VendorName} {lc01.Model}.", "ocpp");

            #endregion

            #region The server the charging stations connect to

            // After the node, because it is attached to it, and after the
            // configuration file, because what it listens on is written there.
            // Nothing listens yet: Start() does.
            BuildOCPPServer(configuration.OCPPServer);

            // OCPPServerController: that server, for the CSMS to read and to
            // write as the page does - "stations", see ResourceOfComponent.
            AttachOCPPServerController(lc01);

            // StationLoginController and StationLoginGroupController: the
            // charging stations that may sign in there and their groups, as
            // the page lists them - "stations" as well.
            AttachStationLoginControllers(lc01);

            // ModbusTLSClientController: an instance per meter this controller
            // reads, by its id (white paper "Secure Modbus", section 9.7) -
            // "meters", see ResourceOfComponent. Attached again whenever a
            // meter is added or taken out; see LocalController.Meters.cs.
            metersFile = configuration.Meters ?? MetersConfiguration.Empty;
            AttachTheMeterComponents(lc01);

            // And the line upwards. Nothing is connected yet either, for the
            // same reason: Start() does.
            BuildCSMSConnection(configuration.CSMS);

            // TLSClientController of the line up to the CSMS, and its pin sets.
            AttachUplinkDeviceModel(lc01);

            // And the grid operator's VTN. Nothing is asked yet: Start() does.
            BuildOpenADRConnection(configuration.OpenADR);

            #endregion

            #region What somebody signed in over SSH gets

            // A local controller's command line, with its commands beside the
            // node's - whichever program runs this controller, and not only
            // LocalControllerCLI. Before the node starts, as the node asks; a
            // program with a command line of its own sets another after this.
            CommandLines = (terminal, caller) => new ControllerCLI(this, terminal, caller);

            #endregion

        }

        #endregion


        #region (protected override) OnListening()

        /// <summary>
        /// The port the charging stations connect to, beside the web
        /// interface's.
        /// </summary>
        /// <remarks>
        /// Taken here, once the node below has its own port and before it
        /// calls itself started, so that a controller whose stations cannot
        /// reach it does not say that it is listening. A port that cannot be
        /// had is said as a <see cref="PortUnavailableException"/> naming the
        /// station server; the node lets go of the web interface's port again
        /// on the way out.
        /// </remarks>
        protected override async Task OnListening()
        {

            await StartOCPPServer();

            // A tool speaking OCPP to this controller over its SSH server,
            // where the file says so - see OCPPServingNode.Commissioning.cs.
            StartCommissioning();

        }

        #endregion

        #region (protected override) OnStarted()

        /// <summary>
        /// What a local controller says and does once it is up: where its API
        /// is, and then the line up to its CSMS.
        /// </summary>
        protected override async Task OnStarted()
        {

            Log.Info($"The JSON API is at {APIURL}v1/status", "web", "http");

            // Each in a loop of its own: a meter that does not answer holds up
            // nothing either.
            StartReadingTheMeters();

            // Asked in the background, so that a grid operator that does not
            // answer holds up nothing - neither the start nor the CSMS.
            StartOpenADR();

            // After the port below and the web interface, so that a controller
            // whose backend is unreachable is still a controller its charging
            // stations can reach - and one whoever is watching the Logs page
            // sees connecting. A CSMS that does not answer is logged, not
            // fatal.
            await ConnectCSMS();

            // A line may stand for longer than the certificate it was made with is
            // good for - see OCPPServingNode.NameServerCertificates.cs of
            // WWCP_OCPP_Node.
            StartLookingAtCertificates();

        }

        #endregion

        #region (protected override) OnStopping()

        /// <summary>
        /// End what this controller holds open before the server stops.
        /// </summary>
        /// <remarks>
        /// The CSMS, hung up before the station port is closed: a station that
        /// is still connected has somewhere for its last messages to go. The
        /// event streams of the JSON API are not among what this ends - the
        /// node ends them itself before it asks this, as it does for every
        /// kind of node.
        /// </remarks>
        protected override async Task OnStopping()
        {

            StopLookingAtCertificates();

            await StopOpenADR();

            await StopReadingTheMeters();

            await DisconnectCSMS();

            StopCommissioning("the local controller is stopping");

            await StopOCPPServer();

        }

        #endregion


        #region ConfigurationJSON()

        /// <summary>
        /// What this local controller is made of, as the Configuration page of
        /// the web interface reads it: what the node below says of itself, and
        /// on top the controller, its OCPP identity, its station server and the
        /// assemblies it was built from.
        /// </summary>
        public override JObject ConfigurationJSON()
        {

            var json = base.ConfigurationJSON();

            // First, because it is the card the page leads with.
            json.AddFirst(new JProperty("controller", new JObject(
                              new JProperty("version",        Version),
                              new JProperty("createdAt",      CreatedAt.ToString("o")),
                              new JProperty("machine",        Environment.MachineName),
                              new JProperty("runtime",        Environment.Version.ToString()),
                              new JProperty("os",             Environment.OSVersion.ToString())
                          )));

            json.Add(new JProperty("ocpp",       new JObject(
                         new JProperty("version",          "2.1"),
                         new JProperty("role",             "Local Controller"),
                         new JProperty("id",               lc01.Id.ToString()),
                         new JProperty("vendor",           lc01.VendorName),
                         new JProperty("model",            lc01.Model),
                         new JProperty("serialNumber",     lc01.SerialNumber),
                         new JProperty("softwareVersion",  lc01.SoftwareVersion),
                         new JProperty("file",             ConfigFile.Path)
                     )));

            json.Add(new JProperty("stationServer", StationServerJSON()));

            return json;

        }

        #endregion


        #region (private) BuildOCPPNode(Configuration)

        /// <summary>
        /// The OCPP 2.1 node this local controller speaks through.
        /// </summary>
        /// <remarks>
        /// Every HTTP API the node brings of its own is switched off: this
        /// controller has one HTTP server, on one port, and a second one
        /// appearing on a port nobody chose would be a door into the same
        /// process that the sign-in in front of this one does not guard.
        ///
        /// Nothing is connected here. Building the node and connecting to a CSMS are
        /// two different things, and the second one is not something a
        /// constructor should do on the way past.
        /// </remarks>
        private OCPPv2_1_LC.TestLocalControllerNode BuildOCPPNode(OCPPConfiguration Configuration)

            => new (

                   Id:                             NetworkingNode_Id.Parse(Configuration.NodeId     ?? OCPPConfiguration.DefaultNodeId),
                   VendorName:                     Configuration.VendorName                         ?? OCPPConfiguration.DefaultVendorName,
                   Model:                          Configuration.Model                              ?? OCPPConfiguration.DefaultModel,
                   SerialNumber:                   Configuration.SerialNumber,
                   SoftwareVersion:                Configuration.SoftwareVersion                    ?? Version,
                   Modem:                          null,
                   Description:                    I18NString.Empty,

                   HTTPAPI_Disabled:               true,
                   HTTPAPI_EventLoggingDisabled:   true,
                   HTTPDownloadAPI_Disabled:       true,
                   HTTPUploadAPI_Disabled:         true,
                   WebAPI_Disabled:                true,
                   NTSServer_Disabled:             true,

                   ControlWebSocketServer:         null,

                   DisableSendHeartbeats:          true,
                   DisableMaintenanceTasks:        true,

                   DNSClient:                      DNSClient

               );

        #endregion

    }

}
