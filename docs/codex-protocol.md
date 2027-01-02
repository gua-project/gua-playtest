# Codex protocol conversion

`CodexProtocolBackend` converts the App Server JSONL exchange into completed
bytes, typed backend status and optional token usage. A backend instance belongs
to one Run: it initializes one connection/thread and starts one turn per unique
decision request. `CodexPlannerAdapter` in CLI composition implements the existing
`IPlanner<PlannerInputDocument, PlannerReply>` port. Runner owns proposal adoption,
budgets, clocks, monitoring, input release and game dispatch. Neither project
references the other's implementation; no Core or Decision schema changes are
required. Usage is available on `CodexReply`, not invented as zero or added to the
Runner exchange.

The CLI sums these per-turn deltas for the local `run --json` result
(`details.codexUsage`). It reports `inputTokens`, `outputTokens` and `totalTokens`
only if every budgeted decision has a measurement. No requests, missing replies,
unknown usage or overflow yield null. A measured failure still contributes usage.
This diagnostic does not change the verdict, Trace, billing limits or dispatch.

When token notifications are present, usage is the delta from the pre-turn
cumulative high-water counters, so all model responses in that turn contribute
and repeated snapshots do not double count. Counters come from `tokenUsage.total`,
not `last` (the latest model response), following the
[0.150.1 protocol implementation](https://github.com/openai/codex/blob/rust-v0.150.1/codex-rs/protocol/src/protocol.rs).
When a response omits usage, App Server 0.150.1 can repeat the preceding
thread total. If a turn ends without an increase, including when no notification
arrives, its usage stays null. Later cumulative totals cannot separate the
missing turn's consumption from the next turn, so later usage stays null too.
A repeated snapshot followed by a measured increase in the same turn is fine.
Context-full zero-breakdown/synthetic-total resets and snapshots with opposing
cumulative component changes (including equal/decreasing totals) leave current
and subsequent usage unavailable. Synthetic totals
are not measured token charges; an unknown epoch cannot regain known usage.

The [isolated provider](#isolated-app-server) owns the process, stdio and
credential reference outside the converter. The generic unconfigured
`CodexPlanner<TInput,TDecision>` still refuses invocation. Replay, validate and
report have no dependency on a Codex installation or login.

## Exchange and limits

The host supplies only the existing public `PlannerInputDocument`, an output
schema, a redaction function and explicit finite frame/message/time limits.
Redaction traverses decoded JSON string values before serializing the user data
message. Sensitive property names are refused. No observation text becomes a
developer/system instruction. Host policy must identify the required secret
values; the converter does not discover secrets or assume that arbitrary text or
screenshots are safe. Trace persistence still requires its independent redaction.

For [shared checkpoint labels](scenario-checkpoints.md), redaction can suppress
an entire string. The converter drops entries whose ID changes or whose name
no longer meets the label constraints. It preserves display order and omits
`checkpoints` if no entries remain.

Frames are strict UTF-8, bounded JSON objects with duplicate keys refused at all
depths. Request IDs and thread/turn IDs correlate the exchange. Stream fragments,
reasoning and intermediate messages are never adopted. Only one final assistant
message in the matching `turn/completed` notification can return bytes; its
Run/request/observation correlation must match. Secret-bearing decoded output is
refused, rather than edited into a different action. Runner still validates the
complete proposal against its pinned schemas and current authority.
An absent items view defaults to `full`. Live 0.150.1 completion notices usually
carry `summary` items; those cannot supply a proposal on their own. The converter
hydrates the final item from an identical, correlated canonical `item/completed`
event held in bounded memory. Missing canonical output is a connection failure;
changed summary text is refused. Asynchronous deliveries and not-loaded views
cannot supply proposals. This preserves ephemeral threads: 0.150.1 rejects
`thread/read(includeTurns)` for ephemeral threads, and the converter does not
enable persisted history to work around that restriction.

Before sending Planner input, the thread-start response must confirm an ephemeral
thread with a complete pinned ThreadStartResponse/Thread shape, approval policy
`never`, and effective `readOnly` sandbox with network
access false (including the schema default when omitted). Broader, missing or
malformed effective restrictions close the converter as a connection failure.
The fresh thread must be idle and its cliVersion must agree with the initialized
0.150.1 version. An unusable status or contradictory version closes the converter
as a connection failure before input; equivalent thread-start notices are checked
as well. These response checks do not prove OS enforcement or close OPEN-09.

Start responses and turn-start notices validate the required Turn fields and
in-progress status before and after RPC responses. Thread/status notices use the
same thread/shape checks in both paths, and all item/turn stream notices require
matching thread and turn IDs even when their fragments are discarded.
Empty/null/whitespace method names refuse output. Every terminal item is checked against the pinned 0.150.1
ThreadItem schema before failure classification, including non-assistant items.
Canonical item completion envelopes require the pinned integer completedAtMs
timestamp before caching/hydration, both before and after the start response.
A non-null Turn error is permitted only on failed status; completed/interrupted
or in-progress turns with errors are contradictory and refuse output.
Optional TurnError details use its pinned CodexErrorInfo union; malformed details
are invalid output, while known backend failures retain safe typed status.
The derived schemas are embedded for offline evaluation; their Apache-2.0 notice
is carried into build and package output.

Known lifecycle notices can precede start responses, but their thread/turn
identities must match that exchange. Subsequent correlated item/usage/completion
events, including correlated retry error notices, are buffered until the matching
start response is verified, then replayed
in order. Paired account rate-limit telemetry is consumed within message/frame/
deadline limits and never contributes a proposal. Retry notices are validated
before and after the response; they do not cause client resends. A correlated
`willRetry:false` error persists through the exchange and requires failed terminal
status and a semantically identical completion error payload. The latest
non-retryable error replaces earlier terminal evidence; retry telemetry cannot
erase it. Correlated `model/rerouted` notices require pinned fields/reason and
are buffered before the response and validated again after response correlation.
The same bounded, schema-validated correlation applies to nonexperimental
`rawResponse/completed`, `rawResponseItem/completed`, `model/verification` and
`model/safetyBuffering/updated` telemetry. Raw response usage never substitutes
for cumulative thread usage, and raw response items never hydrate a proposal.
Their pinned schemas are copied unchanged and evaluated offline; interpreting
these notices grants no model, hook, tool or game capabilities.
Nonfatal `deprecationNotice`, `guardianWarning` and `configWarning` notices are
validated offline with unchanged pinned schemas and consumed before/after thread
and turn start responses within existing bounds. Guardian targets must match the
known/announced thread. These notices neither change configuration nor authorize
capabilities, and their raw contents are not returned in the backend reply.
Codex `hook/*` lifecycle notices instead refuse the exchange with
ConnectionFailure before or after RPC responses and permanently close the
converter. Inherited hook execution is not accepted under OPEN-09. This refusal
cannot prevent execution already performed by upstream; it is no OS isolation
proof. It does not modify the separate bounded Runner initial-observation hook. Pinned nonfatal `warning` notices
require a string message and, when present/non-null, the current thread ID. Global
or correlated warnings are consumed before/after RPC responses within frame,
message and deadline bounds and grant no output authority. Aggregate
pre-response events and canonical output each consume at most
the configured frame-byte limit, in addition to message and deadline bounds.

Server capability requests, duplicate response IDs, malformed frames, wrong
correlation, invalid usage and exceeded bounds close the connection's converter.
Disconnection returns a connection failure; usage-limit completion returns a
usage-limit status without server error text. There are no automatic resends.
After cancellation, timeout or protocol failure the instance cannot consume
another request. Awaited transport tasks have a finite timeout even if their
asynchronous implementation ignores cancellation; late faults are observed but
late results are discarded. Transport methods must return promptly, and the host
must dispose/interrupt its owned connection. This converter does not create or
terminate a process and does not certify a noncooperative transport's cleanup.
Concurrent decisions never share a reader. The lifetime request-ID set is capped
at 10,000; per-decision message bounds include setup/handshake messages. A transport
must cap a frame before allocating it, not only after this converter receives it.

## Version and isolation investigation

The converter targets `codex-cli 0.150.1` and uses its nonexperimental fields.
Use `codex app-server generate-json-schema` to inspect the selected binary's
actual contract. Protocol compatibility alone does not establish a supported OS
matrix or real provider acceptance.
The initialize response must advertise `0.150.1` in its leading user-agent
product before the converter sends `initialized` or starts a thread. Missing
or incompatible version evidence returns a connection failure.
After confirming the version, the initialize result must also include the pinned
string fields `codexHome`, `platformFamily` and `platformOs`. Missing or malformed
initialize evidence is refused before sending `initialized` or opening a thread.

The 0.150.1 `InitializeParams` has `capabilities.experimentalApi`.
`PermissionProfileListParams/Response` and the `permissionProfile/list` request
exist; their response lists profile IDs and `allowed` flags. Generated
nonexperimental `ThreadStartParams` has legacy `sandbox` and free-form `config`.
Generating with `--experimental` reveals its named `permissions` property,
explicitly incompatible with `sandbox`. Thus 0.150.1 does expose profile selection
to experimental clients; absence from the default schema is not evidence that
the binary lacks it. Both generated variants' `TurnStartParams` `readOnly` policy
have `networkAccess`, without read roots. Profile configuration, effective
restrictions, inherited tools and actual Windows enforcement still need separate
verification. This converter does not enable experimental profile selection.

Current [App Server documentation](https://developers.openai.com/codex/app-server/)
describes named profiles for beta clients; [permissions documentation](https://developers.openai.com/codex/permissions/)
distinguishes profiles from legacy sandbox settings. These current descriptions
must be checked against the chosen binary; a schema field alone does not prove
OS enforcement. The absence of read roots in the turn policy alone also does not
prove that external isolation is the only solution.

## Isolated App Server

A trusted host can create one `CodexAppServer` per Run. It must own the binary
path, model ID, deadline, public projection, redaction policy and both consents.
Do not take those settings or the key from scenario or observation text.

```csharp
await using var server = await CodexAppServer.OpenAsync(runId, absoluteCodexBinary,
    modelId, new CodexProtocolLimits(1048576, 512, TimeSpan.FromSeconds(30)),
    redact, allowExternalApi, acceptCharges, cancellationToken);
var planner = new CodexPlannerAdapter(server);
```

The host resolves only `CODEX_API_KEY` from its own environment.
Actual inference transmits redacted data to OpenAI and can incur charges.
Do not embed the key in a Plan, arguments, artifact or child environment.
Opening stages a private, hash-checked copy and completes the bounded initialize
and ephemeral thread checks before returning. Use the adapter as the host's
`IPreparationPlannerCheck`. It checks local readiness and credential presence
without a model request. Only a decision can contact the model. Even on direct
calls the provider checks a detached snapshot before opening a turn. It requires
a Player capture, matching session epochs and unique action IDs, and rejects
private actions. Runner and the provider check read and action counts against
`maxObservationNodes`, and the serialized UTF-8 size of each of the observation
and definition documents against `maxObservationBytes`. The provider checks
the redacted projection again before writing to stdio. Changing a Run, request
or observation ID, a feedback code or its related request ID aborts the
exchange before the turn starts. The host owns allowed reads, effective
limits and redaction of game and user secrets.

The provider independently rejects a model argument containing the credential
and checks decoded JSON keys and values before sending the projection. The
bridge rechecks the current credential before the HTTP request. It buffers
the [Responses event stream](https://developers.openai.com/api/docs/guides/streaming-responses/)
up to 4 MiB and waits for its end before sending any response body to the
isolated process. The turn deadline and cancellation still apply. A request or
current credential reflected in the stream, decoded JSON or joined text deltas
is rejected. Interleaved [text deltas](https://developers.openai.com/api/reference/resources/responses/streaming-events)
are also checked per event type, item ID, output index and content or summary
index, even if the stream ends before a final message. The host checks the
final decision independently and drops the
request key reference on permit revocation. Neither the key nor
the model's raw response belongs in Trace. The first turn
includes the setup messages in its message budget. A budget with fewer than
two remaining messages cannot cover both the turn-start response and completion,
so preparation fails before any turn is sent. Actual turns may need more messages.
Cancellation interrupts an identified turn with a bounded `turn/interrupt` attempt. The owner
then terminates its process, revokes the model request and removes the private
socket and copy. An interruption failure cannot replace the caller cancellation.
Keep any explicit disposal error separate from the primary Run result.

The only launch profile targets x86-64 Linux and the native musl `codex` from
`@openai/codex@0.150.1-linux-x64` (SHA-256
`abf1bb1643a79f73aa78ee627e111e02d4f8c98f25813a0cf6ce277709664386`).
No updater, automatic download or fallback to a host Codex profile exists.
The OS, supervisor, private temporary directory and installed system runtime
are trusted. This requires working unprivileged user namespaces, executable
temporary storage, `/usr/bin/bwrap` and Ubuntu's Python 3.14 system layout.
A missing prerequisite, wrong executable, failed child startup or unsupported
platform fails at open or first decision. No unrestricted retry is available.

- Bubblewrap isolates mounts, PID, user, network, IPC and UTS namespaces, drops
  capabilities and disables nested user namespaces. Only the checked executable,
  Python runtime and required system libraries, a private socket, minimal devices,
  fresh home and temporary storage are visible. The empty work directory is
  read-only. A single executable link replaces any need for procfs. No project,
  save, home configuration, host IPC endpoint, Gua port or desktop is mounted.
- A loopback relay in that namespace serves only POST /v1/responses. Its private
  socket can claim one permit per turn. The host checks the current redacted user
  text and schema and reconstructs a new request to the fixed OpenAI Responses
  endpoint using the [pinned custom provider](https://github.com/openai/codex/blob/rust-v0.150.1/codex-rs/model-provider-info/src/lib.rs).
  Only this turn's public projection goes to the model. History, model overrides,
  headers, tool definitions, previous response IDs and instructions from the
  client are discarded. Ambient tracing headers are disabled. The host uses fixed instructions, no tools, no proxy
  or redirects, store disabled and at most 2,048 output tokens. The relay and
  response stream have separate 4 MiB bounds. HTTP 429 returns UsageLimit.
  Server errors and raw diagnostics stay out of results.
- The strict output schema allows a single UI click or focus by ID, a duration
  wait or a finish report. Core validation and a subset check run on the returned
  decision. Runner still owns permissions, fresh targets, budgets, clocks,
  observation correlation, dispatch, terminal verdicts and input cleanup. The
  existing decision code and Run/request/observation references supply compact
  diagnostics. No reasoning text is required or saved by the provider.

### Reproduce the isolated probe

Use the measured Ubuntu 26.04 x64 layout, the separately installed native
binary and the .NET SDK from `global.json`. Run these commands at the repository
root. The last command additionally requires a Godot 4.7 .NET editor for Linux
x64 and the Godot .NET SDK packages. Replace the example paths.

```bash
unset CODEX_API_KEY OPENAI_API_KEY PLAYTEST_FIXTURE_DESCRIPTOR PLAYTEST_FIXTURE_NETWORK_KEY
export GUA_CODEX_TEST_BINARY=/absolute/path/to/codex
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet test tests/Gua.Playtest.Foundation.Tests -c Release --no-build --filter FullyQualifiedName~LinuxCodexTests
bash scripts/test-codex-godot.sh /absolute/path/to/Godot_v4.7-stable_mono_linux.x86_64
```

The tests replace the upstream HTTP handler and use a dummy key. No model
request leaves the host. An absent binary setting or another OS skips the
opt-in tests. Supplying a wrong path, wrong digest or unusable sandbox on
Linux fails the probe. The Godot script requires both game tests to pass
and rejects a skipped or missing result.

[LinuxCodexTests](../tests/Gua.Playtest.Foundation.Tests/LinuxCodexTests.cs) exercises
stdio, multiple turns, redaction, usage, interruption, typed upstream errors
and denial of unauthorized model requests.
[LinuxCodexGameTests](../tests/Gua.Playtest.Foundation.Tests/LinuxCodexGameTests.cs)
starts an actual Player using the .NET fixture by default or the staged Godot
project via the script. The host reads Player snapshots on the live endpoint
before and after a separate Python probe using the same bubblewrap profile.
The probe cannot connect to that endpoint or open the source, game assembly,
private configuration or game journal for reading or writing. It also checks
synthetic save and answer files, environment and a host Unix socket.

The isolated Codex process uses the real App Server stdio protocol. Only the
host supplies a server to the internal Player UI adapter. A disallowed click produces
`PermissionDenied` feedback. An allowed button absent from the current scene
produces `TargetInvalid`. The other button remains eligible when the host
uniquely confirms its visibility and enabled state on both the proposed and
current trees. A stale capture or gap blocks the click. Approval produces one
guarded request, one purchase and 45 remaining coins. Trace correlates the
decisions and observation with the dispatch. A second Run returns an otherwise
valid click after cancellation and produces no game request. Both Runs check
the model input and saved artifacts independently for synthetic secrets.

Measured on Ubuntu 26.04 x64 under WSL2 with bubblewrap 0.11.1, Python 3.14.4,
Gua 1.5.5 and Godot 4.7 .NET headless. This checks the Linux host integration
with local model responses. OPEN-09/11 remain open for external inference,
further engines, native release builds and other platforms. Windows and
macOS reject this provider. The [distribution guide](distribution/README.md)
documents the Linux x64 CLI opt-in. Direct and named games use the same Codex launch checks. A local game may store the executable and model, while explicit approval for external requests and charges is required for each Run. Only the Codex provider with an
explicit executable, model and both consents starts the server. The host verifies
the launched Player image and its loopback listener using procfs. This is not a
sandbox for the game. Replay and offline commands never start the server.

## Contract evidence

`CodexProtocolTests` uses an in-memory fake protocol transport, not a model or game.
It checks PLANNER-008's thread/turn conversion, PLANNER-009/FILE-006's pre-send
secret handling and safe failure results, PLANNER-007/010's cancellation/late-result
closure and failure classification, and BOUND-004/START-007's refusal of an
unconfigured provider. Existing `PlannerGateTests` own completed-proposal adoption and
release-before-backend-cancellation. Existing persistence tests own save-time
redaction. Byte/frame/message/deadline bounds are explicit; no clock or scoring
rule is replaced. PLANNER-008/009, PACK-004, FIX-006 and OPEN-09/11 still
require release-specific checks. Do not infer model or game acceptance from
protocol, package or isolated process results.

The complete pinned item/started envelope (including its ThreadItem and int64
startedAtMs) is validated before buffering and after the response. Recorded final
canonical items must match terminal item identity and content in full and summary
views; additional canonical final items refuse the proposal. Full views without
any canonical notice retain their existing direct terminal-evidence path.
Inherited mcpServer/* lifecycle notices, like hook/*, consistently refuse
ConnectionFailure before/after responses and close the converter. Refusal does
not disable or prevent upstream MCP startup/execution and proves no OS isolation.
