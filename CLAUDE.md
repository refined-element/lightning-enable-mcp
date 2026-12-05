# CLAUDE.md — Lightning Enable MCP

## Project Overview

Part of **Lightning Enable — infrastructure for agent commerce over Lightning.**

Open-source (MIT) MCP server for AI agent Lightning payments. See the main repo at `F:\lightning-enable` for full context.

**Publishing:** Bump the version in ALL SIX files in the SAME commit, then push to main:
1. `dotnet/src/LightningEnable.Mcp/LightningEnable.Mcp.csproj` — `<Version>`
2. `python/lightning-enable-mcp/pyproject.toml` — `version`
3. `server.json` — `.version`, **both** `.packages[].version` (nuget + pypi), **and** the Docker image pin in `.packages[2].identifier` (`docker.io/refinedelement/lightning-enable-mcp:<version>`)
4. `mcpb/manifest.json` — `.version`
5. `mcpb/pyproject.toml` — `version` **and** the `lightning-enable-mcp==<version>` dependency pin
6. `dotnet/src/LightningEnable.Mcp/Services/UserAgent.cs` — `FallbackVersion` (the last-resort User-Agent version, used only if the assembly has no version). `UserAgentTests` fails the .NET suite on drift; `publish-mcp.yml` does not check it.

`publish-mcp.yml`'s verify-versions job checks the first five and fails the whole publish on any drift (2.0.3 was caught this way).

`server.json` is committed source-of-truth for the MCP Registry entry — it is NOT rewritten at publish time. `publish-mcp.yml` **verifies** it matches the release version and **fails the registry publish on any drift**, so a partial bump (e.g. csproj/pyproject bumped but `server.json` left stale) is caught before it strands registry.modelcontextprotocol.io on an old version. `server.json`'s `description` must be ≤100 chars (also enforced by MCP Registry and CI validation).

## Approval channel (out-of-band confirmation)

Over-threshold payments require a human-relayed confirmation code. The code is the
**operator's**, never the model's — it must never appear in a tool result on any channel, and
a payment is never approved because its notification could not be delivered (a delivery
failure REFUSES the payment and withdraws the minted code).

This is an operator confirmation aid on a trusted local host, **not** an independent approval
boundary: an agent whose host can read the server's console, logs, approval file, or webhook
sink can read the code. Guards: at most 3 outstanding codes (`MaxPendingConfirmations`); 5
consecutive invalid verify/consume attempts revoke every pending code
(`MaxFailedConfirmationAttempts`); TTL `confirmation.ttlSeconds` /
`LIGHTNING_ENABLE_CONFIRMATION_TTL_SECONDS`, default 120, clamped 30-900 (300-600 suits
`webhook`/`file`). `verify_confirmation_code` never echoes the code or destination.

Where the code goes is configurable, because stderr is only out-of-band when a human is
watching the console:

| `confirmation.channel` | Behaviour |
|------------------------|-----------|
| `stderr` (default) | Print the code to the server console. The historical local behaviour, unchanged. |
| `refuse` | Refuse over-threshold payments. **No pending confirmation is created at all.** |
| `webhook` | POST the pending confirmation to `confirmation.webhookUrl`, signed `X-LightningEnable-Signature: t=…,v1=…` (HMAC-SHA256 over `{t}.{body}`) with `confirmation.webhookSecret`. Goes through the SSRF-guarded client; never follows redirects; a 3xx or non-2xx is a delivery failure. |
| `file` | Append the same JSON line to `confirmation.filePath` (default `~/.lightning-enable/confirmations.jsonl`), 0600 on POSIX. |

Precedence: `LIGHTNING_ENABLE_CONFIRMATION_CHANNEL` > `confirmation.channel` > auto. Auto
keeps `stderr` unless stdin is not a TTY **and** `LIGHTNING_ENABLE_HOSTED=1`, which selects
`refuse`; a non-TTY stdin alone only earns a one-line startup warning (stdio MCP servers
always have a piped stdin). An unparseable channel name fails closed to `refuse`.

Key files — the two ports mirror each other and must stay in sync:
- .NET: `Models/ConfirmationSettings.cs`, `Models/ConfirmationRequest.cs`,
  `Services/ConfirmationChannelResolver.cs`, `Services/ConfirmationChannels.cs`,
  `Services/ConfirmationChannelFactory.cs`, `BudgetService.RequestConfirmationAsync`.
- Python: `confirmation_channel.py`, `config.ConfirmationSettings`,
  `BudgetService.request_confirmation`.

Payment tools MUST call `RequestConfirmationAsync` / `request_confirmation` rather than
minting a code themselves — that single entry point is what enforces the refuse path and the
fail-closed cancel.

## x402 over Lightning (buyer side)

`access_l402_resource` (and every other caller of the shared paid-HTTP client) pays x402 v2
`exact`/`lnbtc` challenges. Spec: x402-foundation/x402 `specs/schemes/exact/scheme_exact_lnbtc.md`
plus `specs/transports-v2/http.md`.

- **Selection order is load-bearing:** L402 > MPP (modern > legacy) > x402. x402 runs only when
  `WWW-Authenticate` has no usable L402/MPP challenge AND the 402 carries `PAYMENT-REQUIRED`;
  otherwise the pre-existing error/flow is unchanged byte for byte. Only mainnet
  (`lnbtc:000000000019d6689c085ae165831e93`) and the `http:1` binding are paid; testnet and
  `mcp:1` are refused, never treated as another profile.
- **Every check runs before the wallet** (`X402Lnbtc.SelectOffer` / `x402_lnbtc.select_offer`):
  the request hash is computed from the request exactly as sent (URL as sent, caller + default
  headers, content headers, Host, body bytes) and must equal both `extra.requestHash` and the
  invoice's signed description hash; signer must be `payTo`; msat amount, currency, expiry and
  clock checks. Error reasons are the spec's stable strings.
- **Money path is shared with L402:** same reservation, wallet seam (receipt + idempotency
  decorators), cooldown, history and tool-level budget/confirmation. Budget amount = msat
  rounded UP. OpenNode is refused before paying. The preimage must hash to the invoice's
  payment hash before any `PAYMENT-SIGNATURE` is built (uppercase hex is normalized).
- **Never pays twice:** one wallet call per fetch; a failed paid retry returns the settled amount
  and the `PAYMENT-SIGNATURE` value (`l402Token`) with `protocol: "x402"`.
- **Once the wallet reports success, no path may read as unpaid.** Everything after the wallet
  call runs inside a guard (`HandleX402ChallengeAsync` / `_fetch_x402`) that turns any exception
  into the already-paid result; `ParsePaymentResponse` / `parse_payment_response` never throw;
  `accepted` echoes the chosen `accepts[]` element's ORIGINAL JSON text in both ports (pinned by
  `shared/x402-lnbtc-echo-cases.json`; numbers outside the double range are refused before
  paying); a history-recorder failure never stops
  delivery. A paid redirect says the credential is valid only for the original URL.
- **Refused before paying:** bindings naming `cookie` or a transport-managed header
  (`UnreproducibleBoundHeaders` / `UNREPRODUCIBLE_BOUND_HEADERS`, including the tracing headers
  `traceparent`/`tracestate`/`baggage`/`request-id`; both clients keep cookie jars
  for L402/MPP, so a 402 can set a cookie the retry then sends), and non-ASCII request URLs.
  Caps in both ports: PAYMENT-REQUIRED 64 KiB, PAYMENT-RESPONSE 16 KiB, JSON depth 64.
  `shared/x402-lnbtc-strictness-cases.json` pins the parity cases.
- Key files: .NET `Services/X402/` (`X402Lnbtc`, `Bolt11Strict`, `X402Json`) +
  `L402HttpClient.HandleX402ChallengeAsync`; Python `x402_lnbtc.py` + `L402Client._fetch_x402`.
- Shared fixtures in `shared/`: `x402-exact-lnbtc-vectors.json` (verbatim from x402 PR #3727,
  `fixture_version` 1 — refresh when the spec merges them), `x402-lnbtc-client-hostile-cases.json`,
  `x402-bitrefill-challenge.json` (read-only live capture; nothing was paid).

## Bug Fix Workflow

When a bug is reported, do NOT immediately start trying to fix it. Follow this process:
1. **Write a failing test first** — Reproduce the bug with a test that proves it fails
2. **Fix the bug** — Use subagents to implement the fix
3. **Prove the fix** — Show the test now passes

## Engineering Standards

Inherited from Lightning Enable — these apply to all ecosystem properties.

1. **User-facing error messages:** Never return blank/empty responses on failure. Always provide descriptive error context.
2. **Graceful error handling:** Handle all errors gracefully. Never let unhandled exceptions crash the process or leak stack traces.
3. **Never log sensitive data:** Never log API keys, wallet credentials, macaroons, preimages, or NWC connection strings. Use safe identifiers only.
4. **Secret key exposure:** If any credentials are potentially leaked (in logs, responses, git history), flag to the user IMMEDIATELY.
5. **Enterprise scale:** Flag any patterns that won't scale to hundreds of thousands of concurrent users.
