# Protocol

How the server speaks MCP: versions, transports, push and deviations. For using it, see the [client guide](clients.md).

## Protocol eras

The era is chosen per request by `EraSelector`:
- **Modern**, protocol revision `2026-07-28`: stateless, no `initialize`, per-request `_meta`,
  `server/discover`, `subscriptions/listen`.
- **Legacy**, `2025-03-26`, `2025-06-18`, `2025-11-25`: `initialize` handshake, standalone `GET` SSE stream,
  `notifications/message`.
- Selection rules, in order:
  1. A request whose `params._meta` has `io.modelcontextprotocol/protocolVersion` is modern. Over HTTP the
     `MCP-Protocol-Version` header must equal it, `Mcp-Method` must equal the method, and for `tools/call`
     (`name`) and `resources/read` (`uri`) `Mcp-Name` must equal the body value (plain or `=?base64?...?=`).
     A missing or different header gives HTTP 400 / `-32020`. A version other than `2026-07-28` gives
     400 / `-32022`.
  2. `MCP-Protocol-Version: 2026-07-28` without that `_meta` key gives 400 / `-32020`.
  3. Anything else is legacy. If the header is present it must be a legacy version (else 400 / `-32022`).
     **A request with neither marker is treated as legacy `2025-03-26`** (no `outputSchema`, no
     `structuredContent`). Over stdio, the version negotiated by `initialize` is used instead.
- Notifications and JSON-RPC responses are never era-validated: they get `202 Accepted` with an empty body.
- An unknown method is HTTP 404 / `-32601` in the modern era and HTTP 200 with the error in the legacy era.

## Transports, resource and capabilities

- **Transports:** stdio (newline-delimited JSON), HTTP over TCP, HTTP over a Unix domain socket. The HTTP
  endpoint is `/mcp`. The HTTP layer is hand-written (one request per connection, `Connection: close`).
- **Resource:** `sysmon://health` (`application/json`): the same payload as the `health` tool.
- **Capabilities:** modern `server/discover` advertises `tools` and `resources.subscribe: true` (the closest match
  for `subscriptions/listen`). Legacy `initialize` advertises `tools`, `resources` (empty) and `logging`.
  Both carry `instructions` text that tells the agent to call `health` first.

- **Tool results** are JSON in `text` content, plus `structuredContent` for the modern era and legacy `2025-06-18`/`2025-11-25`.
  A failing tool returns `isError: true`, never a crash. All arguments and fields: [tools guide](tools.md).

## Push

- **Push** (on every change of the effective status):
  - Modern: `subscriptions/listen` with `resourceSubscriptions: ["sysmon://health"]` returns an acknowledgement and
    then `notifications/resources/updated`. Over HTTP it is an SSE stream with a keepalive comment every 15 s;
    over stdio the messages are lines. On SIGTERM the listen request completes gracefully. Other filter entries
    are not honored, and `notifications/cancelled` ends a listen over stdio.
  - Legacy over HTTP: `GET /mcp` with `Accept: text/event-stream` sends the current status first, then
    `notifications/message` (`logger: "sysmon"`, `data: {status, reasons}`).
  - Legacy over stdio: after a successful `initialize`, the same `notifications/message` lines are written to stdout.
- **Limits on push:** at most 32 subscribers, each with a queue of 16 messages. A subscriber whose queue is full is
  dropped, so a slow client never blocks the loop. A new subscriber over the cap gets HTTP 503
  (`Retry-After: 1`) or, over stdio, a JSON-RPC error.

## Spec deviations

Deviations from [`sysmon-mcp-agent-prompt.md`](../sysmon-mcp-agent-prompt.md) and from the MCP specification, or points the
specification leaves open:

- **`resources.subscribe` instead of a `subscriptions` capability.** The `2026-07-28` `ServerCapabilities` has no
  `subscriptions` key, so modern `server/discover` advertises `resources: {subscribe: true}`. The legacy `initialize`
  result keeps `resources: {}`, because legacy `resources/subscribe` is not implemented.
- **No JSON-RPC batches.** The legacy revision `2025-03-26` says a server must accept a batch (a JSON array of messages); the
  next revision removed batching. This server answers a batch with `-32600` in every era. No client seen so far sends one.
- **Notifications are accepted without modern headers.** A notification POST (any era) is never validated and gets `202`.
- **`Last-Event-ID` is ignored.** A reconnecting legacy `GET` stream starts with the current status. There is no replay.
- **Legacy push over stdio.** After `initialize` on stdio, `notifications/message` lines are pushed on stdout without
  a separate stream (stdio has no `GET`). Legacy sessions exist only there.
- **`status` is the worse of two values** (fresh sample and monitor state), see [Health assessment](health.md#health-assessment).
- **A request with neither era marker is legacy `2025-03-26`**, and `initialize` with no version header is not special.
- **`logging/setLevel` and `ping`** are accepted in the legacy era and do nothing.
- **List-changed flags in `subscriptions/listen` are never honored** (the tool and resource lists are static).
- **Stretch goal not implemented:** pushing on an earlyoom kill (the journal is followed only to serve the `earlyoom` tool; see [How it works](development.md#how-it-works)).
- **No `-aot` runtime-deps tag:** the Dockerfile uses `10.0-noble-chiseled` because `10.0-noble-chiseled-aot` does not exist.
- **Version string:** `--version` includes `+<commit>` in a git checkout.
- Verified on a test VM and with Claude Code, Copilot CLI and Codex CLI: see [Deployment](deployment.md) and [Observed client behavior](clients.md).
