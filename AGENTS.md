# AGENTS.md — LocalController

Guidelines for AI coding agents working in this repository. What a local
controller is, what it can be told and why it behaves as it does is in
[README.md](README.md); this file holds what is easy to get wrong.

## 1. What belongs here

One EV charging local controller: a `WWCPNode` with an OCPP node, a port for the
charging stations below it and a line up to the CSMS above. Only what is **the
local controller's own** is in this repository. Most of what looks as if it were
missing is shared with the other kinds of node:

| Looking for | It is in |
|---|---|
| Log, configuration file, accounts, roles, DNS, NTS, SSH server, command line, certificate store, `NodeHTTPAPI`, the pages every node has (`@node/...`) | [WWCP_Node](https://github.com/OpenChargingCloud/WWCP_Node) |
| The station port with its logins, groups and accepted chains, OCPP over SSH, the connections to a CSMS, messages held back, the OCPP device model (`@ocpp/...`) | [WWCP_OCPP](https://github.com/OpenChargingCloud/WWCP_OCPP), `WWCP_OCPP_Node` |
| HTTP, WebSocket, TLS, DNS, SSH | [Hermod](https://github.com/Vanaheimr/Hermod) |
| OpenADR 3 data structures and messages | [WWCP_OpenADR](https://github.com/OpenChargingCloud/WWCP_OpenADR) |

**Fix a defect where it is.** Something every node or every OCPP node does wrong
is not worked around here, and what a second kind of node will need is not
written here.

| Here | What |
|---|---|
| `LocalController/LocalController*.cs` | the controller, one partial class, one file per subject |
| `LocalController/Configuration/` | its sections of `configuration.json` |
| `LocalController/HTTPAPI/` | its routes below `/api/v1` |
| `LocalController/CommandLine/` | its commands at the prompt |
| `LocalController/OpenADR/` | the grid operator's limits, as a VEN |
| `LocalController/Frontend/` | its own pages; webpack bundles them with the shared ones |
| `interop/openleadr-rs/` | what `OpenLEADRTests` runs against |

## 2. Build

This repository is **not built alone**: its projects reference Hermod, Styx,
Norn, ChargyCore.NET, WWCP_Node, WWCP_OCPP and WWCP_OpenADR as directories
beside it (`../../<library>/...`). It has no solution and no workflow of its own.
Work in a checkout of
[LocalControllerCLI](https://github.com/OpenChargingCloud/LocalControllerCLI),
which pins all of them below `libs/`, builds them and runs these tests in its CI.

```sh
# in the root of LocalControllerCLI
dotnet build LocalControllerCLI.slnx --configuration Release
```

- The build runs `npm ci` and webpack and embeds the web interface into the
  assembly. `-p:SkipFrontendBuild=true` reuses what is in `Frontend/dist`.
- Every assembly is stamped with its commit, and with `-dirty` when `git status`
  reports anything, untracked files included.

## 3. Tests

```sh
dotnet test libs/LocalController/LocalControllerTests --configuration Release --no-build
(cd libs/LocalController/LocalController/Frontend && npm run typecheck && npm run typecheck:test && npm test)
```

- **`--no-build` tests the last build that succeeded.** After a failed build it
  is green for the old code. Check the build's result first.
- **A fix comes with a test that is red without it.** Take the fix out, see the
  test fail for the expected reason, put it back.
- **They never touch the network.** Build a controller with
  `TestControllers.New(...)` and start from `TestControllers.Offline`, which
  switches the time client off. Each gets a directory of its own.
- Ports come from the kit's `TestPorts`, never from a number in the test.
- What every node has to answer alike is tested once, in WWCP_Node's
  `NodeConformanceTests`, which `LocalControllerConformance` runs. Do not copy
  such a test here.
- Test what an action did, not only what it answered: a message to a station
  that is answered `Accepted` may have gone somewhere else.
- Await NUnit's asynchronous asserts; one that is not awaited passes silently.
- Do not assert on the text of an operating system error: it is localised.
- `OpenLEADRTests` are ignored unless `OPENLEADR_VTN_URL` is set, and need
  Docker: see [interop/openleadr-rs](interop/openleadr-rs/README.md). Say so when
  they were not run.
- `TestControllers.cs`, `TestCA.cs` and `StationPortCertificates.cs` are compiled
  into CSMSCLI's `InteropTests` as well. Changing their members breaks that
  build: tell whoever maintains it.

## 4. Changing what the controller can be told

- **The file first, then the running controller.** A change that was applied but
  not written down disappears at the next start without anybody noticing.
- A setting is reachable in the same way from the web page, the JSON API and,
  where there is one, the command - with the same permission.
- Every route asks for a permission. The controller's own resources and roles
  are in `LocalControllerAccess.cs`, what an OCPP action needs in
  `LocalControllerActionPermissions.cs`. A new resource changes what `*` covers
  and what the roles hold: run the whole suite, and update the tables in
  `README.md`.
- What the controller says it is in OCPP - node id, vendor, model, serial
  number - is deliberately not changeable while it runs.
- What an older version left behind is taken over at the first start and said in
  the log (`UplinkOfBeforeTests`, `ClientKeysOfBeforeTests`). Do not drop a
  field or a file without that.
- Say what happened, and who asked for it, in `Log`, with the tags its
  neighbours use - not on the console.

## 5. Security

- **No secret in the log, in an answer of the API, or on a command line.** The
  log goes into files that are kept, and to everybody holding `log:read`.
- Files holding secrets or personal data - who charged where, with which card -
  are for their owner alone. A directory is made with WWCP_Node's `OwnerOnly`
  and added to `OwnerOnlyStoreTests`; whatever new file a controller writes
  belongs into the `.gitignore` of LocalControllerCLI, where it is run.
- `configuration.json` holds no secrets: those have files of their own.
- The page is served with a strict Content-Security-Policy: no inline script or
  style, no `eval`, nothing loaded from elsewhere.
- In the frontend draw with `html` and `render` of `@node/view`, not with
  `innerHTML`: station names, log lines and certificates are other people's text.

## 6. Frontend

- Shared pages and helpers are imported as `@node/...` and `@ocpp/...` and belong
  to WWCP_Node and WWCP_OCPP. A change there reaches every kind of node.
- `npm test` here does not run WWCP_Node's own frontend tests. After a change of
  a shared file run them in `libs/WWCP_Node/Frontend`.
- No dots in names of directories below `dist/`: the path becomes the name of an
  embedded resource.
- TypeScript stays on 6.x until the maintainer decides otherwise.

## 7. Style

- C#: block-scoped namespaces, `#region` per member, BCL type names (`String`,
  `Boolean`, `UInt16`), aligned declarations, nullable reference types, the AGPL
  header at the top of every file. Match the file you are in.
- Comments and test names say what is so and why, in whole sentences.
- `SourceRulesTests` refuses a text that puts "a" or "an" before a name it
  interpolates.
- Code, comments, documentation, log and commit messages are in **English**.
  Talk to the maintainer in **German** unless asked otherwise.
- A change of behaviour changes `README.md` with it.

## 8. Git

- Commit and push only when the maintainer asks for it.
- Sign commits (`git commit -S`), name the paths explicitly, and never use
  `git add -A`, `--no-verify` or `--no-gpg-sign`.
- A commit message says what the controller does differently now.
- Push `master` to all three, in this order, and check each one's result:
  1. `https://github.com/OpenChargingCloud/LocalController.git`
  2. `ssh://git@git1.graphdefined.com:5001/OpenChargingCloud/LocalController.git`
  3. `ssh://git@git2.graphdefined.com:5002/OpenChargingCloud/LocalController.git`

  A submodule checkout knows only the first. A commit missing on one of them
  breaks clones and the CI of the repositories that pin it.
- A push here changes no product yet: LocalControllerCLI and the others that
  carry this repository pin a commit of it, and pin only what they tested.
