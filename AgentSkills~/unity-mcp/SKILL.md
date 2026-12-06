---
name: unity-mcp
description: Discover the selected Unity project, diagnose UnityMCP connection state, and track library operations across editor reloads or long-running jobs.
---

Use `unity_mcp_health` to verify `selectedProject`, editor generation, `connected`, `responsive` and `state` before Unity operations. Project listings advertise endpoints; they do not switch the selected project or prove the editor is healthy. Each server is pinned to its launch-time `--project`.

Use `unity_mcp_list_modules` for installed tool names, module versions and registration errors. Temporary reloads keep known tool names visible, but execution requires a ready editor. Offline health remains available from the external MCP process.

Library tool calls return operation receipts. Poll `unity_mcp_get_operation` with the returned `id` until `completed`, `failed`, `cancelled` or `unknown`. A queued/running receipt is not success. Inspect `result` only on completion. Do not call the original tool again to poll.

If a submit loses its response, its error includes `operationId`; query that receipt after reconnection. `OUTCOME_UNKNOWN` and missing receipts do not establish that a mutation did not happen. Inspect resulting Unity state before considering another write. Receipts are retained for 24 hours, within a bounded capacity.

`unity_mcp_cancel_operation` cancels queued work only. Check `cancellationApplied`; a running synchronous Unity call cannot be interrupted. Deadlines prevent stale queued work from starting, not an already-running call from finishing.

An offline editor can reconnect after starting or reloading without restarting this MCP process. Authentication or project mismatches require checking the selected project and endpoint descriptor. Never select another project just because it is reachable.
