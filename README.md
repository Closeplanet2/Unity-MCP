# Unity MCP

UnityMCP 0.1 provides a local MCP server that remains available while Unity is
offline or reloads, explicit project selection, durable operation receipts, and
library-owned providers. The Editor assembly is `Unity.MCP.Editor` and is
excluded from player builds. QA owns its tools and skill within
[UnityQA](../UnityQA/README.md#mcp-tools-and-agent-skill).

## Setup

Requires Node 22 or newer, Unity 6 or newer, and Newtonsoft JSON. This release was
compiled and tested with Unity 7000.0.0a21 on Windows; other editors/platforms have
not been validated. Install this package and import its Editor scripts. There is
no scene component to add. The listener starts automatically in an interactive
Editor and publishes `Library/UnityMCP/editor.json` with a random loopback port,
project identity, domain generation and local credential. Do not commit or share
that file. Deleting Library removes receipts and credentials.

From `Server~`, run `npm ci --ignore-scripts`. Start the MCP process with an
explicit project path:

```powershell
node '<installed-package>/Server~/src/index.js' --project '<Unity-project>'
```

Optional repeated `--discover-root <parent-folder>` flags allow discovery of
projects in those folders and their immediate children. Discovery never switches
the selected project. Launch a separate configured MCP server for another project.

Example project-local Codex configuration, replacing paths with actual locations:

```toml
[mcp_servers.unity-mcp]
command = "C:/Program Files/nodejs/node.exe"
args = ["C:/path/UnityMCP/Server~/src/index.js", "--project", "C:/path/UnityProject"]
```

This checkout uses a stable source path under Assets. For consumers using a Git
package in Unity's disposable PackageCache, copy/install the server and its pinned
lockfile into a stable tools directory before configuring its launch path. Do not
point a global client entry at an unrelated project's cache.

The server uses the official MCP SDK over stdio. Logs/errors use stderr. The
private Unity bridge uses one newline-delimited JSON request per authenticated
loopback TCP connection; it is not an additional MCP transport. Connections have
bounded deadlines and no persistent socket session to recover. Each request
rediscovers the endpoint, including token/port changes after reloads. The external
process initializes without waiting for Unity.

## Editor window

Open **Unity MCP > MCP Hub** in Unity.

The hub first runs the selected Node executable and verifies a stable version of
22 or newer. Missing, unlaunchable or older Node installations show only setup:
an official download link, executable picker and Check and continue button.
No hub tabs are exposed until validation succeeds. Checks are asynchronous;
changing Node returns to setup and every window/domain lifetime checks again.
The window does not silently install system software or change your client's launch
configuration. Install Node from the linked official site, then select it here.
The dashboard uses themed cards, plain-language status, quick navigation and
collapsed technical details. Selection has an accent indicator as well as bold text.

Available tabs:

- **Overview:** bridge status, project identity, start/stop controls and Node path.
  Stopping is refused while jobs are queued or running. Manual stop lasts until
  the next script reload; the external stdio process is managed by your MCP client.
- **Connections:** authenticated clients observed since the latest script reload,
  their reported name/PID, active requests, latest tool and owned queued/running
  operations. These are short-lived exchanges: “Idle (recently seen)” is an
  observation within ten seconds, not proof the client is still connected.
- **Libraries:** discovered providers, versions, tool descriptions and schemas.
- **Skills:** declared library instructions and project-local third-party skills,
  source paths and installation state. Local previews are labelled Installed locally.
  Install/update uses the existing installer and preserves locally edited skills.
  Discovery runs in a hidden, nonblocking Node helper with a 30-second timeout.
- **Operations:** retained receipts and results, with cancellation of queued work.
- **Console:** the latest 500 captured MCP activity messages and Unity logs, newest
  first, with search, severity/source filters and copyable details/stack traces.
  Clearing this view does not clear Unity's Console.

Console and client observations reset on script reload. The window captures logs
from this reload onward, not Unity's earlier history or the external MCP process's
stderr. Operation receipts remain on disk. Credentials and request arguments are
excluded from diagnostics; tool results and Unity messages may contain project data.
The window refreshes twice per second while the Editor main thread is available.
The tab and search bars reserve their full control height to prevent clipping.
Long text uses a full-width scrolling preview; the initial selected entry is
highlighted immediately. These fixes were inspected in the running Unity Editor,
including the installed Unity skill list and its instruction preview.
Skills actions and preview copy buttons reserve at least 28 pixels with spacing
between controls, avoiding the cramped default button rows. The revised controls
were visually verified in the live Editor after a successful compile.

## Tools and operation outcomes

| Tool | Behavior |
| --- | --- |
| `unity_mcp_health` | Actual connection check, selected project, editor PID/generation, readiness, main-thread heartbeat and queue count |
| `unity_mcp_list_projects` | Bounded discovery; endpoint advertisements are labelled, not presented as live verification |
| `unity_mcp_list_modules` | Provider catalog, versions, registration/schema errors and current health |
| `unity_mcp_get_operation` | Read a durable receipt using `operationId` |
| `unity_mcp_cancel_operation` | Cancel queued work; report whether cancellation applied |

Library tool calls return a receipt with `id` and `state`. Poll get-operation with
that ID until a terminal state. `completed.result` is the tool result; `failed`
contains an execution error. `cancelled` means the queued operation did not run.
`unknown` means a running operation lost its terminal receipt during a reload or
process interruption. Never treat a queued/running receipt as success.

A dropped submit response returns `OUTCOME_UNKNOWN` with its operation ID. Query
that receipt after reconnection; do not repeat writes blindly. A missing receipt
does not prove an operation did not run. IDs are deduplicated against stored tool
and argument fingerprints, with mismatched reuse rejected. This is not an
exactly-once guarantee across a crash between an edit and its receipt write.

Each domain starts a new generation. Previously queued work becomes cancelled;
previously running work becomes unknown; completed results remain retrievable.
Tools remain listed during transient disconnects, but submissions require a ready
editor. A stopped/missing editor does not remove health or discovery tools.

Limits: 16 concurrent network exchanges, 64 KiB requests, 1 MiB tool results, 64
queued operations, 512 retained receipts, and 24-hour retention. An operation's
queue deadline is two minutes from the MCP call. Deadline/cancellation does not
interrupt a synchronous Unity method already running. One job runs per editor
tick; long validation can temporarily block Unity's main thread. The background
listener can still return receipts and the last heartbeat during that work.

Authentication is local possession of the descriptor credential. This is intended
for trusted local users/plugins, not remote or hostile multi-user hosting. The
listener binds only IPv4 loopback, checks protocol/project/generation, and does not
expose arbitrary code execution or menu commands. Provider code is trusted Unity
Editor code and must validate its own inputs before side effects.

## Add a library provider

Create an `Editor/MCP` folder with its own Editor assembly inside the owning
library, referencing `Unity.MCP.Editor` and the owning library. Declare the MCP
dependency in that library's package.json. The core bridge must not reference
that library; runtime assemblies must not reference MCP. Supply a concrete public
parameterless `IUnityMcpModule`. Unity's TypeCache finds it on the next reload.

```csharp
using System.Collections.Generic;
using Unity.MCP.Editor;
using Newtonsoft.Json.Linq;

public sealed class MyLibraryMcp : IUnityMcpModule
{
    public string Id => "mylibrary";
    public string Version => "1.0.0";
    public IEnumerable<McpTool> GetTools()
    {
        yield return new McpTool("unity_mylibrary_status", "Describe library readiness.",
            JObject.Parse("{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}"),
            args => {
                if (args.HasValues) throw new McpFault("INVALID_ARGUMENT", "No arguments expected.");
                return new JObject { ["available"] = true };
            });
    }
}
```

Names use `unity_<module-id>_<operation>`. A module ID uses lowercase letters,
digits and underscores and starts with a letter. Describe real behavior, provide
an object JSON Schema, and validate again inside the C# handler. The Node server
validates schemas with Ajv before submission; it isolates invalid module schemas.
Duplicate IDs and broken constructors are reported without disabling healthy
providers. Registration is atomic per module. Catalog refreshes advertise MCP
tool-list changes; reconnect a client that does not refresh its tool list.

Handlers run on the main thread, return JSON-compatible data, and should not
serialize Unity object graphs. Use `readOnly: false` for edits, support Undo and
prefab recording, and document save behavior. Tools default to edit mode only;
set `allowPlayMode: true` only when their implementation supports it. This release
does not supply generic scene-editing tools or transaction rollback.

## Library-owned skills

Keep self-contained skills in the library package, for example
`AgentSkills~/unity-qa/SKILL.md`, and declare their folder paths in package.json:

```json
"unityMcp": { "skills": ["AgentSkills~/unity-qa"] }
```

The server discovers declared skills in immediate package folders under Assets,
Packages and Library/PackageCache, preferring Assets/embedded packages for duplicate
package names. It exposes them as `unity://skills/<name>` resources. These
resources do not automatically install agent skills. Discovery currently does
not traverse nested Assets package roots or external UPM local-package paths.

Install the declared skills explicitly into a consuming repository:

```powershell
node '<installed-package>/Server~/src/install-skills.js' '<Unity-project>'
```

An optional second argument selects another destination. The default is the
project's `.agents/skills`. The installer records hashes and package versions,
refuses edited/unowned conflicts and symlinked destinations, and reports stale
skills without deleting them. Version 0.1 copies only self-contained SKILL.md
files; supporting scripts/references are not bundled. It does not change global
skills or client configuration. Skills should inspect actual module versions and
preserve receipt/recovery semantics, not assume every tool is always installed.

## Validation

### Connection reliability review (27 November 2026)

Historical CoderGamester reports include
[timeout-driven reconnect cascades](https://github.com/CoderGamester/mcp-unity/issues/119)
and [the Node process exiting when Unity is absent](https://github.com/CoderGamester/mcp-unity/issues/95).
Issue 119 is closed and its maintainer reported a fix; these are historical failure
patterns, not claims that the current upstream release still has them. Without
the original failing session's logs, they cannot prove this project's exact cause.

| Failure pattern | UnityMCP behavior and evidence |
| --- | --- |
| Unity absent or temporarily unavailable | MCP initializes independently; health reports offline. Node tests cover offline → online → offline. |
| Domain reload or play transition | Each request reads the current endpoint. The same SDK client survived ten fresh reload cycles and play/stop with reload enabled and disabled in the latest isolated integration run. Earlier validation covered 100 cycles. |
| Request timeout destroys shared connection | No shared WebSocket exists. A deadline closes only its exchange; ambiguous submissions return an operation ID and are never replayed automatically. Node tests cover lost responses and silent peers. |
| Discovery file temporarily locked on Windows | Publication retries while the listener serves in-memory state; tested with a three-second file lock. |
| Listener unexpectedly stops accepting | Newly detected by the background accept loop and restarted from the Editor update loop. Fault injection stopped the real listener; the same MCP client recovered and retrieved a completed receipt. |
| Wrong project or stale credentials | Real listener tests reject wrong project, generation and token. |

The unexpected listener-stop case previously could leave a live-looking but
non-serving bridge; that gap is fixed. Recovery creates a new generation and uses
the existing cancelled/unknown receipt rules for interrupted work.
No server can guarantee it will never disconnect: process termination, OS sleep,
Unity crashes and storage failures still interrupt availability. This design
recovers when the Editor can run again; it cannot restart a killed external Node
process, which belongs to the MCP client. Main-thread work may pause during
compilation, modal dialogs or long synchronous handlers. Do not repeat uncertain
writes; inspect receipts. The latest tests are bounded regression tests, not a
multi-day soak or a claim about every operating system.

### Existing Unity skills worth adding

Research inspected the official
[Unity skill collection](https://github.com/Unity-Technologies/skills)
at commit `3e285ba9f31edd296d1da992d5d7cf1aa2f3ab7b`, including its license,
instructions and reference dependencies. The Skills tab links to this collection.
Fifteen selected official Unity skills are now installed project-locally in `.agents/skills`:
unity-cli, unity-pipeline, create-ui, create-xr, optimize-text-mesh-pro,
fix-3d-physics-collisions, project-auditor-fixes, unity-package-management,
optimize-audio, route-audio-to-mixer-groups, generate-editor-search-query,
localize-unity-project, initialize-ai-navigation, urp-postprocessing and build-gtk.
Their complete upstream folders, license notices and pinned provenance are retained.
They become available to the agent on its next turn. Together with unity-mcp
and unity-qa plus the seven community/Meta skills below, the hub discovers
twenty-four local skills. Unity CLI was updated to
1.1.0, and the project now declares Pipeline 1.0.1 and Project Auditor Rules 3.2.0.
Unity 7000.0.0a21 includes Project Auditor in the Editor; it needs the rules package,
not the legacy com.unity.project-auditor package. Pipeline's live C# evaluation
successfully returned the running Editor version. These prerequisites enable the
skills; they do not constitute a test of every content-editing recipe.
The live Code/ProjectSetting audit completed with 1,082 findings (1,054 Code and
28 ProjectSetting), saved to `TestResults/UnitySkillSetup/project-audit.csv`.
No findings were automatically repaired. The first scan recompiles project and
package assemblies and can occupy the Editor main thread for several minutes;
poll `diagnostics audit_status`, rather than submitting a duplicate scan.
Post-install verification also passed all eleven Node tests and the live
UnityMCP smoke check after reload. Final Pipeline status reported compilation
complete, `compilationFailed: false` and zero Unity Console errors. Existing
warnings remain; this setup task did not repair the project's audit findings.

The hub previews these as **Installed locally**, separately from library-owned
skills. Its install/update button manages library-owned skills only and does not
overwrite the third-party folders. Selected workflow considerations:

| Candidate | Suggested Unity owner | Integration considerations |
| --- | --- | --- |
| [create-ui](https://github.com/Unity-Technologies/skills/tree/main/skills/create-ui) | UI / editor tooling | UI Toolkit, uGUI and IMGUI; retain framework-specific references. |
| [create-xr](https://github.com/Unity-Technologies/skills/tree/main/skills/create-xr) | VR | XR setup and rig recipes; declares Unity 6000.1+, with device validation still required. |
| [optimize-text-mesh-pro](https://github.com/Unity-Technologies/skills/tree/main/skills/optimize-text-mesh-pro) | UI | Font fallback, rendering and memory; needs CLI/Pipeline commands. |
| [fix-3d-physics-collisions](https://github.com/Unity-Technologies/skills/tree/main/skills/fix-3d-physics-collisions) | QA or gameplay library | Unity 6000.3+; collision, trigger and raycast references. Repairs content, unlike our read-only QA skill. |
| [project-auditor-fixes](https://github.com/Unity-Technologies/skills/tree/main/skills/project-auditor-fixes) | QA | Requires Project Auditor and performs repairs; keep separate from static validation. |
| [optimize-audio](https://github.com/Unity-Technologies/skills/tree/main/skills/optimize-audio) / [route-audio-to-mixer-groups](https://github.com/Unity-Technologies/skills/tree/main/skills/route-audio-to-mixer-groups) | Owning audio module | Import and routing workflows with API references. |
| [generate-editor-search-query](https://github.com/Unity-Technologies/skills/tree/main/skills/generate-editor-search-query) | MCP/editor tooling | Query generation plus Search window control; needs CLI/Pipeline for the live action. |
| [unity-package-management](https://github.com/Unity-Technologies/skills/tree/main/skills/unity-package-management) | Project tooling | Package mutation workflow; not an MCP transport replacement. |

Most official candidates explicitly require unity-cli and unity-pipeline.
UnityMCP currently supplies neither their arbitrary C# execution tools nor
their CLI commands. Reusing them unchanged requires those prerequisites and the
whole referenced skill folder. Our installer currently copies only SKILL.md:
it must gain bounded recursive copying, per-file provenance/conflict checks and
relative-reference validation before distributing these bundles. Some upstream
metadata uses folded YAML descriptions, another case to support and test.
CLI installation should remain explicit and must not re-enable CoderGamester.

The official repository uses the
[Unity Companion License](https://github.com/Unity-Technologies/skills/blob/main/LICENSE.md),
not MIT. Preserve attribution/license and check its Unity-dependent distribution
conditions before vendoring. A community alternative,
[EremesNG unity-developer](https://github.com/EremesNG/skills/tree/master/skills/game-dev/unity-developer),
declares MIT and gives broad engineering guidance, but overlaps our repository
instructions; narrower Unity-maintained domain skills are the better first
candidates. This is an integration assessment, not runtime verification of those
third-party workflows. The official local installations above used the full-folder
skill installer; the Unity library installer still copies only self-contained
SKILL.md files and is not a distribution mechanism for these reference bundles.

### Additional skills and project compatibility (27 November 2026)

The seven local Unity projects received 47 new skill-folder installations, chosen
for their existing Editor versions. Each new folder contains the complete upstream
references, license and an `UPSTREAM.json` receipt with the pinned commit, original
file hashes and explicitly recorded local adaptations. Entrypoint compatibility
notes take precedence over newer upstream examples. No project Editor versions,
package manifests, scenes or player settings were changed by this installation.

| Projects | Added skills |
| --- | --- |
| All seven: Unity Calibration Game, UnityUnityLibrary, UnityUnityLibrary - Copy, CAT-7-VR, Cat7FullAI, UKPN-Polarity, UKPN-Polarity-SCORM | `unity-build-size`, `unity-build-pipeline`, `performance-optimization` |
| All except the SCORM project | `metavr-cli`, `hz-quest-verify-first`, `hz-vr-debug`, `hz-perfetto-debug` |
| UnityUnityLibrary (7000.0.0a21) | `build-gtk`; intended for new GTK work or an explicitly requested migration, not automatic replacement of the existing GraphView editor |
| UKPN-Polarity-SCORM (2022.3.62f2) | `optimize-web`, with a guarded WebOptimizer example and SCORM/LMS preservation guidance |

Community skills come from
[gamedev-skills](https://github.com/gamedev-skills/awesome-gamedev-agent-skills)
at `c6ca6c41c839b68319ffc08430b99ab768debc32`; Meta skills come from
[meta-quest/agentic-tools](https://github.com/meta-quest/agentic-tools)
at `3a8553d10a5a1bd1bf9beaaa950243fbbed3b9ea`. Meta CLI npm version 1.10.0
is installed on this workstation (binary reports 1.10.0.30.10). Its skill bundle
also includes the upstream CLI documentation that normally lives outside the
individual skill folder. On another machine use the skill's pinned install route.

Unity 2022 skills use Build Settings, BuildPlayerOptions and the matching Editor;
they exclude Unity 6 Build Profiles, Graph Toolkit, and Pipeline 1.0.1, which has
a Unity 6000.0 minimum. The SCORM Web helper excludes newer Wasm APIs under
preprocessor guards. It is an example, not an automatic settings change. The
Unity 6000.4 projects use the supported Build Profile route; Graph Toolkit is
installed only in the Unity 7 library project. Device skills preserve XRI/OpenXR
and do not require a migration to Meta Interaction SDK.

Validation: all 47 new folders passed the skill validator, reference-link checks
and retained-file hash checks. Read-only asset scans ran against all seven real
projects (Android for VR projects, WebGL for SCORM): 15,275 files, zero scan errors,
54 asset-size warnings. These are estimates, not shipped-build measurements.
An isolated Unity 2022.3.62f2 project compiled the adapted Web helper and checked
BuildPlayerOptions; an isolated Unity 6000.4.5f1 project checked Build Profiles.
Both executed successfully without building a player or applying settings.
Live Unity 7 C# evaluation verified build and Graph Toolkit types. Meta CLI version,
device discovery, profiling/log command discovery and public documentation search
passed; device discovery reported no connected headset. Full player builds,
headset performance capture and hosted LMS completion/resume remain untested.

Run `npm test` in Server~ for protocol/client, disconnect, deadline, identity,
provider and skill-installation tests. Python assertions live in
[test_unity_mcp.py](../../Tools/flow_tests/test_unity_mcp.py), invoking the
production registry, receipt store and QA provider through the existing QA probe
framework. Run the shared flow runner with `--filter 'UnityMcp*'`.

For an open main project, [prepare_mcp_validation.py](../../Tools/prepare_mcp_validation.py)
copies the relevant production sources into an isolated project under TestResults,
records source hashes and uses the locally installed Newtonsoft package. Run
that project's `Tools/run_flow_tests.py` with the project's Unity executable.
The opt-in `McpIntegrationHost` and `Server~/test/live-unity.js` validate real stdio
MCP calls and repeated domain reloads without modifying the interactive project.
The bridge is disabled in batch mode unless `-unityMcpEnableBatch` is supplied.

Current evidence: eleven Node tests pass, including third-party skill preservation.
The earlier ten Python/C# cases covered
client observations, bounded console retention, window tabs/search and the real
Node skill helper. The latest focused window suite adds the missing-Node gate and
version boundaries and reruns all six tabs/search and the Node helper.
Window checks inspect the UI Toolkit tree
in headless Unity. The latest three focused cases passed, and the live desktop
review checked the dashboard, tabs, skill list/preview and console after the layout fixes. The real SDK
client retrieved 11 QA rules, ran Project validation and retained results through
100 actual Unity compilation/domain reload cycles. Play/stop with domain reload
enabled and disabled passed, as did credential, project and generation rejection.
The measured cycles were roughly 0.8–2.1 seconds in the small isolated project,
not a latency guarantee for this larger project. A read-only smoke check also
passed in the actual project, including discovery of seven local projects and two
library skills. Project-category validation currently executes no registered rules;
it verifies dispatch/reporting, not scene correctness. Full scene/prefab validation,
player builds, long-duration resource monitoring and other platforms need further tests.

After relocating QA's integration into its library and removing CoderGamester from
this project's manifest/lock, the focused flow suite passed again. A subsequent
integration regression also held the Windows descriptor file open for three
seconds, verified the listener remained responsive without changing generation,
and repeated play-mode and reload checks. Discovery-file rename contention is
retried without stopping the listener. A stale main-thread heartbeat is reported
as unresponsive even if the network connection itself is healthy.
