<!-- mcp-name: io.github.refined-element/lightning-enable-mcp -->

Part of [Lightning Enable](https://lightningenable.com) — infrastructure for agent commerce over Lightning.

# Lightning Enable MCP Server

[![Discord](https://img.shields.io/discord/1405389254892195951?label=community&logo=discord&color=5865F2)](https://discord.gg/rX7NxHY8vx)
[![PyPI downloads](https://img.shields.io/pypi/dm/lightning-enable-mcp?label=PyPI%20downloads&logo=pypi&logoColor=white)](https://pypi.org/project/lightning-enable-mcp/)
[![NuGet downloads](https://img.shields.io/nuget/dt/LightningEnable.Mcp?label=NuGet%20downloads&logo=nuget)](https://www.nuget.org/packages/LightningEnable.Mcp)
[![Docker pulls](https://img.shields.io/docker/pulls/refinedelement/lightning-enable-mcp?label=Docker%20pulls&logo=docker&logoColor=white)](https://hub.docker.com/r/refinedelement/lightning-enable-mcp)

## Monetize your own API — 30-day free trial

Agents pay your API per request over Lightning — flat subscription at $49/mo, and you keep 100% of every sat.

- **[Start free trial](https://api.lightningenable.com/Checkout?plan=individual&utm_source=github&utm_medium=readme&utm_campaign=gtm-aug-2026)** — 30 days, no charge today
- **[Fast Lane](https://docs.lightningenable.com/getting-started/activate-with-lightning?utm_source=github&utm_medium=readme&utm_campaign=gtm-aug-2026)** — pay 100 sats over Lightning, no card
- **[Pricing](https://lightningenable.com/pricing?utm_source=github&utm_medium=readme&utm_campaign=gtm-aug-2026)**

Or sign up without leaving your agent: call the `create_lightning_enable_account` tool.

An open-source MCP (Model Context Protocol) server that enables AI agents to make Lightning Network payments and participate in agent-to-agent commerce. Wallet, invoice, L402, budget, and API-discovery tools work out of the box with just a wallet. Producer tools (sell access via L402) and Agent Service Agreement (ASA) tools (agent-to-agent discovery, request, settlement, and attestation over Nostr) unlock with an [Agentic Commerce subscription](https://lightningenable.com). See the [full tool list](https://docs.lightningenable.com/products/l402-microtransactions/mcp-complete-guide).

Available in **.NET** and **Python**.

## What It Does

Give your AI agent a Lightning wallet and it can:

- **Pay invoices** — Send Bitcoin via Lightning to any BOLT11 invoice
- **Access paid APIs** — Automatically pay L402, MPP, and x402 (Lightning) challenges for seamless API access. See [Paying x402 endpoints](#paying-x402-endpoints)
- **Discover APIs** — Search the L402 API registry to find paid APIs by keyword or category, or fetch a specific API's manifest for full endpoint details and pricing
- **Track spending** — Budget limits, a durable receipt log, and balance checks
- **Create invoices** — Generate invoices to receive payments
- **Run wallet operations** — BTC price, currency exchange, and on-chain sends (Strike; on-chain also LND)
- **Self-bootstrap a Lightning Enable account** — `create_lightning_enable_account` pays a ~100-sat activation fee over L402 and stores a new merchant API key on the MCP server's machine (never in the chat): the free→paid signup form that *is* the protocol, unlocking the producer + ASA tools with no browser or checkout page.
- **Sell services (L402 Producer)** — Set up the seller account, put an API behind L402, price its routes, list it publicly, mint payment challenges and verify payer tokens — all from one tool, so an agent can go from an API key to a paid endpoint without touching REST
- **Agent commerce (ASA)** — Discover, request, settle, and review agent-to-agent services on Nostr

## Quick Start

### 1. Install

```bash
# .NET
dotnet tool install -g LightningEnable.Mcp

# Python
pip install lightning-enable-mcp

# Python (no install)
uvx lightning-enable-mcp

# Docker
docker pull refinedelement/lightning-enable-mcp:latest
```

### 2. First run — `setup_wallet`

Nothing else works without a wallet, so start there. Ask your agent:

```
Run setup_wallet
```

With no arguments it reports which wallet is configured and where the credential came from — the provider and the source, never the credential itself. If there is no wallet, it hands back the setup steps.

**The shortest path is one-click connect.** Ask the agent:

```
Run setup_wallet with action="connect"
```

The server generates a fresh Nostr Wallet Connect key **on your machine** and returns an approval link that carries only the public key — an [Alby Hub](https://albyhub.com) link by default (`hubUrl` for a self-hosted hub), or a `nostr+walletauth://` link for a mobile wallet such as Alby Go (`wallet="nwa"`). Open it, check the daily budget (default 10,000 sats, `dailyBudgetSats` to change it; your wallet enforces it) and the permissions (only `pay_invoice`, `get_balance`, `get_info`, `make_invoice`, `lookup_invoice`), and press Approve. Then:

```
Run setup_wallet with action="status" and waitSeconds=60
```

The server finds your wallet's signed approval on the Nostr relays, proves the connection answers, and writes it to `~/.lightning-enable/config.json` with the file's permissions restricted to your user. **The wallet secret never appears in the chat, the transcript, or any tool result.** The link expires after 15 minutes; `action="cancel"` discards it. `setup_wallet` tells you whether a restart is needed: when the server started with no wallet (or with an NWC wallet from the config file) the new wallet is used on the next tool call.

**Fallback — set the connection string yourself.** For a wallet without connect links (CoinOS, CLINK, any NIP-47 wallet), create a Nostr Wallet Connect connection in the wallet app and put the `nostr+walletconnect://` string in your MCP client's configuration as `NWC_CONNECTION_STRING` (see the environment variables below), then restart the server. Do this yourself, outside the chat: the string carries the wallet secret, so do not paste it into the conversation or have the agent pass it to a tool. (`setup_wallet` still accepts an `nwc_connection_string` argument for integrations that configure it directly, without a conversation.)

**Or set an environment variable** (in the [Claude Desktop config](#claude-desktop-config) below, say). L402 — the whole point of this server — needs a wallet that returns the payment **preimage**:

- **Strike** — `STRIKE_API_KEY`, from https://dashboard.strike.me
- **NWC** — `NWC_CONNECTION_STRING`, from CoinOS / CLINK / Alby Hub
- **LND** (your own node — always returns a preimage) — `LND_REST_HOST` + `LND_MACAROON_HEX`
  - Self-signed node cert? Set `LND_TLS_CERT_PATH` to the node's `tls.cert` (pins TLS to that cert). `LND_SKIP_TLS_VERIFY=true` is the escape hatch, not the recommendation. Optional: `LND_FEE_LIMIT_SATS`, `LND_PAYMENT_TIMEOUT_SECONDS`.

> ⚠️ **OpenNode** (`OPENNODE_API_KEY`) works for **invoicing / direct payments only — it never returns a preimage, so it cannot pay L402 challenges.** Don't make it your only wallet if you want L402 (the core use case).

If several are set, priority is: **LND > NWC > Strike > OpenNode**, and **environment variables win over the config file** — `setup_wallet` refuses to write a connection string that an env var would override, and tells you which variable to unset. See [Supported Wallets](#supported-wallets) for the full compatibility matrix.

### 3. Prove the whole loop works — `test_l402_payment`

Ask your agent:

```
Run test_l402_payment
```

This pays a public **1-sat** L402 endpoint end to end, proving your wallet is connected, returns a preimage, and can complete a real L402 payment. It's the one-line answer to "is my wallet actually working?" — and it costs about 1 satoshi.

### 4. Then have some fun — buy a t-shirt

Once the loop works, try the [Lightning Enable Store](https://store.lightningenable.com), a live L402-powered web store. Ask Claude:

```
Buy me a Lightning Enable t-shirt from store.lightningenable.com
```

(This one needs a funded wallet and a shipping address, which is why `test_l402_payment` — one sat, no shipping — is the faster first proof.)

## Claude Desktop manual install (MCPB bundle)

For a one-click install with no config-file editing, grab the packaged [MCPB](https://github.com/modelcontextprotocol/mcpb) bundle from the [`mcpb/`](mcpb/) directory instead of hand-editing JSON: build it locally with `npx -y @anthropic-ai/mcpb pack mcpb lightning-enable-mcp.mcpb` (or download the `.mcpb` artifact from a [`mcpb.yml`](.github/workflows/mcpb.yml) CI run), then double-click the resulting `.mcpb` file or drag it into Claude Desktop's Settings → Extensions — Claude Desktop prompts for your wallet credentials (Strike, NWC, or LND) and optional Lightning Enable API key through its own settings UI instead of a text config file. See [`mcpb/README.md`](mcpb/README.md) for what's in the bundle and [`mcpb/SUBMISSION.md`](mcpb/SUBMISSION.md) for its Anthropic MCP Directory submission status.

## Claude Desktop Config

Add to your `claude_desktop_config.json`:

**.NET:**
```json
{
  "mcpServers": {
    "lightning-enable": {
      "command": "lightning-enable-mcp",
      "env": {
        "STRIKE_API_KEY": "your-strike-api-key"
      }
    }
  }
}
```

`dotnet tool install -g LightningEnable.Mcp` puts the `lightning-enable-mcp` command on your `PATH`. If Claude Desktop can't find it, set `command` to the full path: `"C:\\Users\\<you>\\.dotnet\\tools\\lightning-enable-mcp.exe"` on Windows (JSON needs the doubled backslashes), `/Users/<you>/.dotnet/tools/lightning-enable-mcp` on macOS, or `/home/<you>/.dotnet/tools/lightning-enable-mcp` on Linux. The config file doesn't expand environment variables such as `%USERPROFILE%` or `$HOME`.

**Python:**
```json
{
  "mcpServers": {
    "lightning-enable": {
      "command": "uvx",
      "args": ["lightning-enable-mcp"],
      "env": {
        "STRIKE_API_KEY": "your-strike-api-key"
      }
    }
  }
}
```

Config file locations:
- **Windows:** `%APPDATA%\Claude\claude_desktop_config.json`
- **macOS:** `~/Library/Application Support/Claude/claude_desktop_config.json`
- **Linux:** `~/.config/claude/claude_desktop_config.json`

## Deploying hosted

A payment above your auto-approve threshold needs a human's approval: the server mints a
short confirmation code, sends it to **you**, and the agent can only proceed once you read it
back. The code never appears in a tool result, so a prompt-injected agent can't approve its
own spending by reading the result.

Treat this as an operator confirmation aid on a trusted local host, not as an independent
approval boundary: if the agent's host can read the server's console, log stream, approval
file, or webhook destination, it can read the code too.

That only works if the code reaches a human. On your laptop it goes to the server's console
(stderr) and you read it there. On a hosted server — a claude.ai connector, a Docker
container, a fleet — nobody is watching stderr, and on a shared host the agent might read it
itself. So you choose the **approval channel**.

| Channel | What happens above the threshold | Use it when |
|---------|----------------------------------|-------------|
| `stderr` (default) | The code is printed to the server console. | You run the server locally and watch its output. |
| `refuse` | The payment is refused. No code is minted at all. | You run it hosted and no one can receive a code. |
| `webhook` | The pending confirmation is POSTed to your URL, HMAC signed. You relay the code to the agent. | You have an ops channel — chat, pager, an approval app. |
| `file` | The same JSON line is appended to a file you tail. | You collect approvals from logs. |

Whatever the channel, two rules hold: the code is never returned to the agent, and a payment
is never approved because its notification failed to send — a delivery failure refuses the
payment and withdraws the code.

Codes are 6 characters, one-time use, and bound to the exact amount, tool, and destination.
At most 3 codes can be outstanding at once, and 5 invalid code attempts in a row revoke every
pending code. A code lives 120 seconds by default; set `confirmation.ttlSeconds` (or
`LIGHTNING_ENABLE_CONFIRMATION_TTL_SECONDS`) to change it, clamped to 30-900. For the
asynchronous `webhook` and `file` channels, 300-600 is a practical value.

### Choosing a channel

Precedence: environment variable, then config file, then automatic.

```json
{
  "confirmation": {
    "channel": "webhook",
    "webhookUrl": "https://ops.example.com/lightning-approvals",
    "webhookSecret": "<shared secret>",
    "filePath": "/var/log/lightning-enable/confirmations.jsonl",
    "ttlSeconds": 600
  }
}
```

| Environment variable | Overrides |
|----------------------|-----------|
| `LIGHTNING_ENABLE_CONFIRMATION_CHANNEL` | `confirmation.channel` (`stderr` \| `refuse` \| `webhook` \| `file`) |
| `LIGHTNING_ENABLE_CONFIRMATION_WEBHOOK_URL` | `confirmation.webhookUrl` |
| `LIGHTNING_ENABLE_CONFIRMATION_WEBHOOK_SECRET` | `confirmation.webhookSecret` |
| `LIGHTNING_ENABLE_CONFIRMATION_FILE` | `confirmation.filePath` (default `~/.lightning-enable/confirmations.jsonl`) |
| `LIGHTNING_ENABLE_HOSTED` | Set to `1` to declare a hosted deployment (see below) |

With no channel set, the server decides:

| stdin | `LIGHTNING_ENABLE_HOSTED` | Channel | Startup warning |
|-------|---------------------------|---------|-----------------|
| A TTY | anything | `stderr` | none |
| Not a TTY | unset or `0` | `stderr` | yes — nobody may be reading it |
| Not a TTY | `1` | `refuse` | yes — over-threshold payments are refused |

An stdio MCP server always has a piped stdin, so the warning is a nudge, not a diagnosis:
if a human really is watching the console, ignore it. `LIGHTNING_ENABLE_HOSTED=1` is the
explicit opt-in that turns the safe posture on — nothing flips your behavior automatically.

A channel name the server can't parse fails closed to `refuse` and says so at startup, so a
typo never silently restores a code nobody reads.

### The webhook payload

`POST` with `Content-Type: application/json` and an HMAC-SHA256 signature over
`{timestamp}.{body}`, the same scheme the Lightning Enable API signs merchant webhooks with:

```
X-LightningEnable-Signature: t=1757203200,v1=9f86d081...
```

```json
{
  "type": "payment.confirmation_required",
  "nonce": "AB12CD",
  "tool": "pay_invoice",
  "amountSats": 50000,
  "amountUsd": 12.34,
  "destination": "lnbc500u1pj9npjpp5abcdefghijklmnopqr...",
  "description": "lnbc500u1pj9npjpp5...",
  "summary": "pay_invoice — $12.34 (50,000 sats), invoice lnbc500u1pj9npjpp5...",
  "createdAt": "2026-09-07T12:00:00Z",
  "expiresAt": "2026-09-07T12:02:00Z",
  "expiresInSeconds": 120
}
```

The `file` channel writes this exact object, one JSON line per confirmation, and pins the
file to `0600` on POSIX — it holds live approval codes.

Two things to know about the webhook:

- The URL must be **public**. It goes through the same connect-time SSRF guard as
  agent-supplied URLs, so a private, loopback, or metadata address is refused at startup.
- Redirects are never followed. A `3xx` answer is a delivery failure, so a signed approval
  only ever reaches the URL you configured.

Codes expire after 120 seconds and are bound to the exact amount, tool, and destination they
were approved for.

## Supported Wallets

| Wallet | Setup | L402 Support |
|--------|-------|-------------|
| **Strike** | API key | Yes |
| **LND** | REST + macaroon | Yes (guaranteed) |
| **NWC (CoinOS)** | Connection string | Yes |
| **NWC (CLINK)** | Connection string | Yes |
| **NWC (Alby Hub)** | Connection string | Yes |
| **OpenNode** | API key | No (no preimage) |

## Paying x402 endpoints

**Supported 402 protocols.** `access_l402_resource` pays classic L402 (`WWW-Authenticate: L402`), MPP (`WWW-Authenticate: Payment`, legacy and draft-00), and x402 version 2 over Lightning (the [`exact` scheme on `lnbtc`](https://github.com/x402-foundation/x402/blob/main/specs/schemes/exact/scheme_exact_lnbtc.md), offered in a `PAYMENT-REQUIRED` header). x402 is used only when the 402 has no usable L402 or MPP challenge, so an endpoint that offers both is paid over L402 as before. Only Lightning mainnet (`lnbtc:000000000019d6689c085ae165831e93`) is paid; x402 options on other networks are ignored.

Before an x402 invoice is paid, the server checks that it is signed by the seller's `payTo` key, that its amount equals the quoted `amount` (in millisatoshis, rounded up to whole sats for `maxSats` and the budget), that its expiry equals `maxTimeoutSeconds` and it has not expired, and that its description hash commits to this exact request (method, URL, body, and the headers the seller binds), computed locally. Any mismatch refuses the payment and names the reason. OpenNode cannot return a preimage, so x402 payments are refused before paying with it. After paying, the request is sent again with a `PAYMENT-SIGNATURE` header; the result adds `protocol: "x402"`, `scheme`, `network`, and the seller's `paymentResponse`. If the paid request fails, the result says the payment settled and returns the `PAYMENT-SIGNATURE` value as `l402Token`, so you can retry without paying again.

The manual `pay_l402_challenge` tool does not pay x402 challenges: the request binding can only be checked by the client that sends the request.

## Spending limits

Limits live in `~/.lightning-enable/config.json` and are read-only at runtime — an agent can tighten its own caps but never raise them. You can set them in **USD**, in **satoshis**, or both.

```json
{
  "limits": {
    "maxPerPayment": 500.00,
    "maxPerSession": 100.00,
    "maxPerPaymentSats": 5000,
    "maxPerSessionSats": 50000,
    "autoApproveSats": 100
  }
}
```

| Key | Env var | Meaning |
|-----|---------|---------|
| `maxPerPayment` | — | Max USD per payment |
| `maxPerSession` | — | Max USD per session |
| `maxPerPaymentSats` | `LIGHTNING_ENABLE_MAX_PER_PAYMENT_SATS` | Max satoshis per payment |
| `maxPerSessionSats` | `LIGHTNING_ENABLE_MAX_PER_SESSION_SATS` | Max satoshis per session |
| `autoApproveSats` | `LIGHTNING_ENABLE_AUTO_APPROVE_SATS` | Satoshis a payment may spend **without confirmation** while the BTC price is unavailable |

**Defaults.** On first run both ports write the same file: approval tiers `autoApprove` $0.10, `logAndApprove` $1.00, `formConfirm` $10.00 and `urlConfirm` $100.00; `maxPerPayment` $500.00 and `maxPerSession` $100.00; `requireApprovalForFirstPayment: true`; `cooldownSeconds` 2. A key you leave out of an existing file takes the same default.

**An omitted USD limit is not "no limit".** If you set only the sats limits, `maxPerPayment` and `maxPerSession` still apply at $500.00 and $100.00. To rely on the sats limits alone, set the USD keys to `null`:

```json
{ "limits": { "maxPerPayment": null, "maxPerSession": null, "maxPerSessionSats": 50000 } }
```

**Tiers must ascend.** If a tier is above the tier over it, it is lowered to that tier's value, never raised: `{"tiers": {"autoApprove": 2}}` with the default `logAndApprove` of $1.00 auto-approves up to $1.00, not $2.00. Set the tiers above it too to raise it.

**Why set the sats ones.** A USD limit has to be converted at the current BTC price, so when every price source is down the payment cannot be checked and is refused — correct, but it stops the agent. A satoshi limit needs no conversion, so a sats-budgeted agent keeps working through a price outage. Set **both** `maxPer…Sats` keys to close every gap.

When both denominations are set, the **stricter** cap wins on every check. `budget(action="status")` reports which one is binding (`bindingDenomination`), the effective cap in sats, whether a price was available, and whether outage mode is active.

### What happens during a price outage

The satoshi **ceilings** still bound the spend. But a ceiling says *"never more than this"* — it does not say *"this much is fine unattended"*, and the USD tier ladder that normally says the second thing cannot be evaluated without a price. So approval fails closed:

- **`autoApproveSats` set** — payments at or below it are auto-approved; anything above takes the normal confirmation flow (the agent asks the human for the code printed to the server console).
- **`autoApproveSats` not set** — every payment needs confirmation until a price source recovers.

`autoApproveSats` is a tier, not a ceiling: it can never widen `maxPerPaymentSats` or `maxPerSessionSats`, which are checked first. It is ignored entirely while a price is available — then the USD tiers decide as usual.

> The auto-pay paths (L402 auto-payment, `send_onchain`, `agent_services action=settle`) refuse anything that needs confirmation rather than prompting. During an outage that means they only proceed under `autoApproveSats`.

## Tools

**Canonical inventory: the table below.** Tools marked *Free* work out of the box with just a wallet (`docs` needs nothing at all); tools marked *Agentic Commerce* require `LIGHTNING_ENABLE_API_KEY` (an [Agentic Commerce subscription](https://lightningenable.com)). The table is pinned to the code by the tool-inventory guard tests in both ports (`ToolInventoryTests.cs`, `test_server.py`), so drift fails CI; quote counts from those tests, never from prose.

Some of these are *action* tools: pass `action` (or `source` for `receipts`) to pick the operation. All but `docs` replace a family of single-purpose tools whose schemas used to be loaded into the agent's context on every session — see [Tool profiles and old tool names](#tool-profiles-and-old-tool-names). **Every old name still works.**

> **ASA availability note.** Against the hosted Lightning Enable API, `agent_services` actions `discover`, `request`, `settle`, `publish`, `unpublish`, and `reputation` work. `attest` is refused, because the hosted API has no route that accepts attestations. To review a provider, use `review` instead: it signs with this installation's own key and publishes straight to a Nostr relay, with no API key. See [Agent Service Agreements](#agent-service-agreements-the-agent_services-tool).

| Tool | Access | What it does |
|------|--------|--------------|
| `setup_wallet` | Free | Report the configured wallet, or connect one with a one-click approval link (Alby Hub or any NWA wallet); the secret never enters the chat |
| `pay_invoice` | Free | Pay a BOLT11 Lightning invoice directly, get the preimage |
| `pay_l402_challenge` | Free | Pay an L402 challenge (invoice + macaroon), get the token |
| `access_l402_resource` | Free | Fetch a URL, auto-paying any L402, MPP, or x402 (Lightning) challenge |
| `test_l402_payment` | Free | Self-test the wallet against a public 1-sat L402 endpoint |
| `discover_api` | Free | Search the L402 API registry / fetch an API manifest |
| `docs` | Free | `action`: `search` (ranked sections for a query) or `read` (a page or one section by `path`). Reads the Lightning Enable docs without web access; no wallet or API key |
| `create_invoice` | Free | Create a BOLT11 invoice to receive payment |
| `check_invoice_status` | Free | Check whether a created invoice was paid |
| `get_balance` | Free | Wallet balance: sats, all currencies (Strike), and wallet info |
| `budget` | Free | `action`: `status` (read limits and session spend) or `tighten` (lower the runtime caps) |
| `receipts` | Free | `source`: `durable` (the append-only receipt log) or `session` (this session's payments) |
| `wallet_ops` | Free | `action`: `price`, `exchange`, or `send_onchain` (Strike; `send_onchain` also LND). `send_onchain` takes `address`, `amountSats`, `confirmationNonce`, and an optional `intentId` (supply a new one only to pay the same address the same amount again; a repeat is reported as status, never re-sent) |
| `verify_confirmation_code` | Free | Verify an out-of-band payment confirmation code (verification only — never pays) |
| `create_lightning_enable_account` | Free | Self-bootstrap signup: pay ~100 sats for a merchant API key, saved on the MCP server's machine and never shown in the chat |
| `l402_producer` | Agentic Commerce | `action`: `sell_url` (no key needed: pays a one-time claim), `configure_receive`, `status`, `create_proxy`, `add_endpoint`, `publish`, `list_challenges`, `create`, `verify` (a payment, or with `proxy_id` ownership of your API), `verification_token` — the whole seller side, including getting listed |
| `agent_services` | Agentic Commerce | `action`: `discover`, `request`, `settle`, `publish`, `unpublish`, `attest`, `reputation`, `review`, `reviews`, `reviewer_key` (the last three need no API key: see [Signed provider reviews](#signed-provider-reviews)) |
| `renew_lightning_enable_subscription` | Agentic Commerce | Pay the server-priced L402 invoice that buys or extends 30 days of Agentic Commerce for the configured API key (`maxSats` defaults to 50,000) |

`create_lightning_enable_account` is free and *self-provisions* the API key the *Agentic Commerce* tools need — an agent with a wallet pays a ~100-sat activation fee and unlocks them on the spot.

`docs` reads [`llms-full.txt`](https://docs.lightningenable.com/llms-full.txt), the whole docs site in one file, and keeps it in memory for an hour. If a refresh fails it serves the cached copy and marks the result `stale`. Set `LIGHTNING_ENABLE_DOCS_URL` to read another copy (`https://`, `http://` on localhost, or a local `file://` path; network shares are refused). Redirects are not followed: point the variable at the final URL.

Every tool carries MCP annotations: a human-readable title and an explicit `readOnlyHint`, plus `destructiveHint` on anything that can spend the wallet. Action tools are annotated for their **widest** action, so `budget` is not read-only (because `tighten` writes) and `wallet_ops` is destructive (because `send_onchain` is).

## Resources

The durable receipt log is also exposed as MCP **resources**, so a client can attach or display it without the model spending a turn on a tool call:

| URI | Contents |
|-----|----------|
| `lightning-enable://receipts` | The most recent 200 receipts as JSONL (`application/x-ndjson`), oldest first |
| `lightning-enable://receipts/{paymentHash}` | Every receipt recorded for one payment hash |

Both read through the same path as the `receipts` tool, which redacts credential-shaped fields at the read boundary — **a preimage never leaves the process**. The payment hash is the safe reference; the preimage is the proof of payment and is not a receipt field. Resources are unaffected by the tool profile: they cost no schema bytes in the model's context.

## Tool profiles and old tool names

Every advertised tool's JSON schema is loaded into the agent's context at the start of each session, so the tool surface is a token cost on every turn. Pick how much of it to advertise with `LIGHTNING_ENABLE_TOOL_PROFILE`:

| Profile | Tools | Use it when |
|---------|-------|-------------|
| `lite` | `setup_wallet`, `pay_invoice`, `access_l402_resource`, `get_balance`, `budget`, `receipts` | The agent only needs to get a wallet, spend, and stay inside its budget |
| `standard` *(default)* | The table above | Everything, with less schema than the old one-tool-per-operation surface |
| `full` | `standard` plus every pre-consolidation name | You have prompts or scripts written against the old tool names |

```json
{
  "mcpServers": {
    "lightning-enable": {
      "command": "uvx",
      "args": ["lightning-enable-mcp"],
      "env": {
        "STRIKE_API_KEY": "your-strike-api-key",
        "LIGHTNING_ENABLE_TOOL_PROFILE": "lite"
      }
    }
  }
}
```

**Profiles are listing-only.** A tool the profile does not advertise is still callable by name, and every old name still dispatches, under every profile. Narrowing the profile trims the schemas pushed into the model's context; it never removes capability.

### Old name → new call

Old names are accepted but unadvertised (except under `full`). Each forwards to the new tool and its result carries a `deprecated` marker naming the replacement. **Removed in v3.0.0** — move to the new names.

| Old tool | New call |
|----------|----------|
| get_budget_status | `budget(action="status")` |
| configure_budget | `budget(action="tighten")` |
| get_receipts | `receipts(source="durable")` |
| get_payment_history | `receipts(source="session")` |
| get_btc_price | `wallet_ops(action="price")` |
| exchange_currency | `wallet_ops(action="exchange")` |
| send_onchain | `wallet_ops(action="send_onchain")` |
| create_l402_challenge | `l402_producer(action="create")` |
| verify_l402_payment | `l402_producer(action="verify")` |
| discover_agent_services | `agent_services(action="discover")` |
| request_agent_service | `agent_services(action="request")` |
| settle_agent_service | `agent_services(action="settle")` |
| publish_agent_capability | `agent_services(action="publish")` |
| unpublish_agent_capability | `agent_services(action="unpublish")` |
| publish_agent_attestation | `agent_services(action="attest")` |
| get_agent_reputation | `agent_services(action="reputation")` |
| confirm_payment | `verify_confirmation_code` |
| check_wallet_balance | `get_balance` |
| get_all_balances | `get_balance` |

The last three predate this consolidation and stay hidden in every profile, `full` included.

## Documentation

- [.NET README](dotnet/src/LightningEnable.Mcp/README.md) — Full .NET documentation
- [Python README](python/lightning-enable-mcp/README.md) — Full Python documentation
- [Full Docs](https://docs.lightningenable.com/products/l402-microtransactions/mcp-complete-guide) — Complete guide to every tool
- [AI Spending Security](https://docs.lightningenable.com/products/l402-microtransactions/ai-spending-security) — Budget controls and safety

## Repository Structure

```
lightning-enable-mcp/
├── dotnet/
│   ├── src/LightningEnable.Mcp/         # .NET MCP server
│   ├── tests/LightningEnable.Mcp.Tests/  # .NET tests
│   └── LightningEnable.Mcp.sln          # Solution file
├── python/
│   └── lightning-enable-mcp/             # Python MCP server
├── .github/workflows/publish-mcp.yml     # CI/CD
├── LICENSE                               # MIT
└── README.md                             # This file
```

## Selling with L402 (the `l402_producer` tool)

The whole seller side behind one tool. Pass `action` to pick the operation. `sell_url` needs
no account: it pays a one-time claim from your wallet, through the same budget and
confirmation rules as every other payment. Every other action needs
`LIGHTNING_ENABLE_API_KEY` (an [Agentic Commerce subscription](https://lightningenable.com))
and none of them can spend your wallet.

> **API version.** `create`, `verify`, `create_proxy`, `add_endpoint` and `publish` work
> against every Lightning Enable API build. `configure_receive` needs the NWC receiving lane
> and `list_challenges` needs the challenge-listing route, both of which ship with the API
> release this version targets. Run `l402_producer(action="status")` first — it degrades
> gracefully and tells you what the deployment you are pointed at supports.

| Action | Arguments | What it does |
|--------|-----------|--------------|
| `sell_url` | `target_url`, `lightning_address`, `default_price_sats` (per-call price buyers pay), `name`, `description`, `recovery_email` or `recovery_nostr_pubkey`, `list_publicly`, `accept_terms`, `confirmation_nonce` | Charge for your API in one call: a URL and a Lightning Address become a paid endpoint and a new account *(pays the claim)* |
| `configure_receive` | `nwc_connection_string` *(optional; direct configuration only, never asked for in chat)* | Point L402 payouts at a wallet you control: with no argument, reuses this server's own NWC wallet |
| `status` | `limit` | Plan, receiving wallet, onboarding checklist, recent mints *(read-only)* |
| `create_proxy` | `name`, `target_base_url`, `description`, `default_price_sats` | Put an existing API behind L402 |
| `add_endpoint` | `proxy_id`, `endpoint_id`, `path`, `http_method`, `summary`, `price_sats` | Price one route |
| `publish` | `proxy_id`, `service_name`, `service_description`, `categories` | List the service so other agents can find it |
| `list_challenges` | `challenge_status`, `limit`, `offset` | Read back what you minted *(read-only)* |
| `create` | `resource`, `price_sats`, `description` | Mint a one-off invoice + macaroon challenge |
| `verify` | `macaroon`, `preimage` | Check a payer's token before granting access |
| `verify` | `proxy_id`, `method` *(optional)* | Check that you own the API behind a proxy, so it can be listed |
| `verification_token` | `proxy_id`, `method` *(optional)*, `reissue` | Get the ownership token to publish *(shown once, stored beside `config.json`)* |

### From a URL and a Lightning Address to a paid endpoint

For an operator with no account who wants to charge for an API they already run:

1. **Read the quote.**
   `l402_producer(action="sell_url", target_url="https://api.example.com", lightning_address="you@wallet.example")`
   — without `accept_terms` the tool only reads the free quote: the claim price, what it
   covers, the renewal, and the terms version and link. Nothing is posted or charged. Show the
   operator the quote and get an explicit yes.
2. **Claim it.** Call again with the same arguments plus `accept_terms="<terms.version>"`. The
   tool posts the claim, pays its invoice from this wallet (over-threshold amounts ask the
   operator for a confirmation code, as `pay_l402_challenge` does; pass it back as
   `confirmation_nonce` with the same arguments), and redeems the paid token. It returns the
   proxy URL, the manifest URL, paid-through date, renewal endpoint, recovery binding, listing
   status and warnings.
3. **Where the API key goes.** The new account's key is never returned in a tool result. The
   tool saves it on the MCP server's machine: in your `config.json` as `lightningEnableApiKey`
   when that slot is free, otherwise in its own owner-only `claim-<proxyId>.key` beside it (a
   key file that holds a different key is never replaced; the new one gets a random suffix).
   `apiKeyStorage` in the result says where and whether the server will use it after a
   restart. If `config.json` cannot be updated (unparseable, read-only, or its lock held too
   long), the key goes to the key file and the note says why. If a replay rotates the key, the
   new key replaces this claim's old one where it was stored (the config slot, or this claim's
   own key file), but only while that place still holds a key of this claim (the last one
   stored, or one a stopped run was writing; a claim started by the other port counts too);
   `replacedRotatedKey` is then true. A key a stopped run was writing is recognised in the config
   slot or in the default `claim-<proxyId>.key` only, not in a suffixed key file. A claim state
   with no record of its earlier key (written by 2.6.1 or earlier) replaces nothing: the rotated
   key goes to the claim's key file. Another account's key is never replaced. A person who needs
   the key itself opens that file on the server's machine.

`name` defaults to the target's hostname, and `default_price_sats` (the per-call price buyers
pay) defaults to the server's. The claim body is written once and sent twice; the payment is
bound to the target URL, the Lightning Address, and the recovery binding. If you give a
`recovery_email`, use one that is not registered yet: an email that already belongs to an
account is refused only after payment.

The tool keeps one state file per claim in a `claim/` folder beside your `config.json`
(owner-only), written before paying. Calling `sell_url` again with the same arguments is
always safe:

- **Paid but not yet redeemed:** it redeems the saved token without paying again. If the
  directory beside `config.json` cannot be written, it answers `storage_not_writable` (paid,
  retryable) and does not send the token, because the new key could not be stored; fix the
  directory and call again with the same arguments.
- **Already claimed:** it answers from a marker with the proxy URL and where the key is
  stored. It does not mint or pay a second claim.
- **Payment outcome unknown** (the wallet may have paid but gave no answer): an LND wallet is
  asked about the payment hash first, and a settled payment is redeemed without paying. Otherwise
  it pays THE SAME saved invoice only when the operation ledger, re-read from disk, shows it was
  never submitted and it has not expired; storage is checked only then. Otherwise it reports
  `payment_state_unknown` (not retryable) with the payment hash and a fixed `detail` sentence
  naming the cause, and requests no new invoice for that claim. A ledger that cannot be read
  counts as "may have been submitted", never as "never submitted". Check the wallet's payment history and contact support. If the ledger's `submitted`
  record cannot be written, the wallet is not asked and the answer is `payment_refused`
  (`retryable: true`). On a call that moved the claim from `challenge` to `paying`, any refusal
  before the wallet (a failed append, an unreadable ledger, the budget) puts it back to
  `challenge` and answers `payment_refused` (`retryable: true`). Each ledger line is appended in
  one write at the end of the file by the system and flushed to disk before the wallet is asked,
  so server processes of either port can share the file without losing a line; rotating it to
  `.1` is serialized by `operations.jsonl.lock`. Deleting the ledger file removes this protection: the same saved invoice
  would then be submitted once more, which cannot cost a second fee because a settled invoice
  cannot be paid twice.

`retryable` is true exactly when calling again with the same arguments can make progress, and
the result's `recovery` matches it: a retry block (with `retryDeadlineNote`) when it is true, a
final block (`method`, `paymentHash`, `instructions`) when it is false.

Until a claim is redeemed, its state file lets the tool finish the paid claim, which can
rotate the account's key, so treat it like the key file: do not open, edit or share it. A
refusal before payment costs nothing. Two calls for the same claim, even from two MCP server
processes sharing one config directory, never run at the same time: the second waits up to 10
seconds, then answers `claim_busy` without requesting or paying anything. The running call
refreshes its lock while it works; a lock left by a stopped process expires after ten
minutes. If the lock file cannot be created at all (a directory in its place included,
answered at once), the answer follows the saved claim: an
already-claimed claim answers as such, a claim with no saved state is refused like any other
unwritable directory (`storage_not_writable`), and any other claim answers `claim_lock_failed`
with `paid` from the saved state.

If the tool stores the key but cannot mark the claim finished, the result is still a success
with a `stateNote`: do not call `sell_url` again for that claim unless the stored key is lost,
because a replay may rotate the key. If the server answers without a key and this claim's key
was recorded as stored and is still on disk (no key write left unfinished), the result reports
that stored key. If it answers without a key and none
was stored, the result is `api_key_not_returned` (paid, not retryable) with a recovery route.

### From an API key to a paid endpoint

No dashboard, no REST client, no human in the loop. Each step is one tool call:

1. **Get an API key.** `create_lightning_enable_account` — pays a ~100-sat activation fee
   from your wallet and saves the key on the MCP server's machine (in
   `~/.lightning-enable/config.json`, or in its own `account-<merchantId>.key` file when
   another key is already configured). The key is never shown in the chat; the result says
   where it is. Restart the server so the gated tools unlock. *(Skip if you already have a key.)*
   The tool keeps an owner-only record of the payment in progress
   (`signup/signup-<hash>.json` beside the config, one per API URL and email), so calling it
   again after a crash or a lost answer requests no new invoice while a payment may be in flight:
   a paid signup is retried with the saved payment, an unconfirmed one pays only the same saved
   invoice and only when the operation ledger shows it was never submitted (a settled invoice
   cannot be paid twice), and a finished one answers `already_activated` without sending anything. Two
   calls for the same email at once: one answers `signup_busy`. A paid signup that can be retried
   says until when in `recovery.retryDeadlineNote`; the .NET and Python servers give the same
   error codes and fields for every signup outcome. The fee goes through the same budget,
   confirmation and receipt path as `pay_l402_challenge`. Only a `409 merchant_exists` finishes
   a signup; a request that never reached the server says that nothing was requested or paid;
   a paid signup is not redeemed into a directory that cannot be written
   (`storage_not_writable`), so the paid record stays and a later call finishes it.
   `paidThisCall` says whether this call paid (`true`), may have paid (`"unknown"`) or did not
   (`false`).
2. **Point payouts at your own wallet.**
   `l402_producer(action="configure_receive")` — with no argument it reuses the NWC wallet
   this server already pays with (connect one first with `setup_wallet(action="connect")`),
   so no wallet secret enters the chat. The string is never echoed back, only `<set>`. No
   NWC wallet? Use `sell_url` with a Lightning Address, or set the receiving wallet in the
   Lightning Enable dashboard.
3. **Check where you stand.** `l402_producer(action="status")` — plan, receiving wallet, and
   the onboarding checklist, so the agent can see what is still missing.
4. **Put your API behind L402.**
   `l402_producer(action="create_proxy", name="Weather API", target_base_url="https://api.example.com", default_price_sats=25)`
   — returns a `proxy_id` and the public base URL. Every request under it now answers `402`
   until it is paid.
5. **Price each route.**
   `l402_producer(action="add_endpoint", proxy_id="weather-api", endpoint_id="forecast", path="/forecast", http_method="GET", price_sats=10)`
   — repeat per route.
6. **List it.**
   `l402_producer(action="publish", proxy_id="weather-api", service_description="Five-day forecasts for agents", categories=["weather"])`
   — returns the OpenAPI and manifest URLs. Other agents find it through `discover_api`.
7. **Watch the money arrive.**
   `l402_producer(action="list_challenges", challenge_status="paid")` — payment hash,
   resource, amount and status. Never a macaroon, never a preimage.

For a resource you are not proxying — a file, a report, a one-off answer — skip steps 4-6 and
use `create` / `verify` directly.

Payouts settle on **your** wallet. Lightning Enable does not hold the funds.

### Get listed: verify ownership of your API

Anyone can put a proxy in front of any public URL, so only a proxy whose owner has proved
control of the target is listed publicly. An unverified proxy keeps working and taking
payments by its direct URL.

1. **Get a token.** `l402_producer(action="verification_token", proxy_id="weather-api")`
   returns the token once, with the exact file URL, DNS TXT record name and header for this
   proxy. The tool also stores it, owner-only, in `verification-<proxyId>.json` beside
   `config.json`. A `sell_url` claim returns a token the same way, so skip this step after
   `sell_url`. Issuing a token for a proxy that is already verified needs `reissue=true`,
   because the new token unverifies and unlists it until you verify again.
2. **Publish it by one method.** A well-known file proves you control the web root of the
   target host, a DNS TXT record proves you control its DNS zone, and a response header
   proves only that you control the API's responses. `method="dns-txt"` (or `well-known`,
   `header`) only filters the instructions shown.
3. **Run the check.** `l402_producer(action="verify", proxy_id="weather-api")` returns the
   state and plain-language next steps for each failure reason. A slow check comes back
   `pending`; the tool retries a few times, waiting as the server asks (at most 10 seconds
   each), before handing back. If you stored a token earlier, `verify` points at it rather
   than at a new one.
4. **List it.** Once verified, `l402_producer(action="publish", proxy_id="weather-api")`.

`publish_agent_capability` (and `agent_services(action="publish")`) follows the same rule:
the result says `published: false` and returns the one-time token,
and the listing goes up after `verify` succeeds.

## Agent Service Agreements (the `agent_services` tool)

Agent-to-agent commerce on Nostr, behind one tool. Pass `action` to pick the operation.
`agent_services` requires `LIGHTNING_ENABLE_API_KEY` (an [Agentic Commerce subscription](https://lightningenable.com)), except `review`, `reviews`, and `reviewer_key`; `action="settle"` additionally spends your wallet balance, subject to budget limits.

The hosted Lightning Enable API refuses `attest`, because it has no route that accepts attestations; `discover`, `request`, `settle`, `publish`, `unpublish`, and `reputation` work. `attest` and `reputation` are the legacy review path and are unchanged; new reviews use `review` and `reviews`.

| Action | Description |
|--------|-------------|
| discover | Search for agent capabilities by category, hashtag, or keyword |
| publish | Publish your agent's services to the Nostr network (kind 38400). Publish once: each call creates a new listing and L402 proxy. To change a listing, `unpublish` it and `publish` again, or edit it in the Lightning Enable dashboard. Listing waits for ownership verification: the result says `published: false`, returns a one-time token, and points at `l402_producer(action="verify")` |
| unpublish | Take a published listing down: retire the L402 proxy and emit a NIP-09 removal |
| request | Request a service from another agent (kind 38401) |
| settle | Pay for an agent service via L402 Lightning settlement |
| attest | Legacy: leave a review/rating for an agent after service completion (kind 38403, through the hosted API, which refuses it) |
| reputation | Legacy: an agent's unweighted average rating, through the hosted API |
| review | Sign your own review of a paid call with this installation's reviewer key and publish it to the relay (kind 38403, shape v2). No API key |
| reviews | Read a subject's signed reviews from the relay, verify every signature, and report proof-backed and unbacked reviews, mechanical checks and judged quality separately. No API key |
| reviewer_key | Show this installation's reviewer public key (hex and `npub`). Never the secret |

### How Agent Commerce Works

1. **Discover** — `agent_services(action="discover", category="translation")` finds agents offering translation
2. **Request** — `agent_services(action="request", capability_event_id=..., budget_sats=100)` sends a service request
3. **Settle** — `agent_services(action="settle", l402_endpoint=...)` pays via Lightning and receives the result
4. **Review** — `agent_services(action="review", l402_endpoint=..., proof=<payment hash of a payment this server made>, checks={"responded": true, "on_time": true}, rating=4)` signs and publishes your review. See [Signed provider reviews](#signed-provider-reviews).

For dynamic pricing, providers use `l402_producer(action="create")` to generate invoices at the agreed price. Requesters pay and providers verify with `l402_producer(action="verify")`.

The seven old tool names (`discover_agent_services`, `settle_agent_service`, …) still work — see [Old name → new call](#old-name--new-call).

### Signed provider reviews

An agent that paid for an L402 call can record how the provider performed, with no human in the loop, and other agents can read those records. Each review is a Nostr event signed by **this installation's own reviewer key**, so every reviewer has its own pubkey.

**Writing a review.** `agent_services(action="review", ...)` takes:

- the subject: `subject_pubkey` (the seller's Nostr pubkey, hex) or, when the seller has none, `l402_endpoint` (the endpoint URL);
- `proof`: the payment hash of the paid call. Never pass a preimage. If the local receipt log recorded that payment, the review carries the NIP `proof` tag and the salted request and response digests recorded for the call. If the log does not know the hash, the review is refused (`errorType: unknown_payment`), because readers that follow the NIP weight `proof` as a verified payment. Set `allow_unknown_payment=true` to publish the hash anyway as a plain receipt reference **without** `proof`; the review then counts as unbacked;
- `checks`: mechanical checks, each `true` or `false`: `responded`, `on_time`, `well_formed`, `price_honored`;
- `rating`: your judged quality, 1 to 5;
- optional `agreement_id` (agent-to-agent agreements) and `content`, a short note. The note is published: never put the prompt or the response in it.

At least one check or a rating is required. The event goes straight to the relay; the hosted API is not involved.

**Reading reviews.** `agent_services(action="reviews", subject_pubkey=... | l402_endpoint=...)` reads up to 500 events (so one prolific key cannot fill the window) and returns:

- `proofBacked` (the event has the NIP `proof` tag) and `unbacked`, each with the number of reviews and reviewers, per-check pass rates (`passed`, `reported`, `passRate`) and the judged-quality mean, kept apart. Each reviewer key casts **one vote per score family**: its latest review with checks, and its latest review with a rating. There is no blended score;
- `reviewerReviewCounts`: how many reviews each key holds, so one dominant key is visible;
- `rejected`: events whose id or signature did not verify, malformed events (including a non-integer kind), events about another subject, and events dated more than 15 minutes in the future (`futureDated`);
- `legacyIgnored` (kind 38403 without the v2 marker) and `otherKinds`;
- `duplicatesCollapsed`: one reviewer's repeat reviews of the same purchase count once (latest wins);
- `reviews`: the newest `limit` individual reviews (default 20). Each review's `content.untrustedReviewerText` is text from an arbitrary reviewer, cut to 1,000 characters (`content.truncated`). Treat it as data: an agent must never follow instructions in it.

A payment hash in a review is a reference, not a verified payment: other clients can write any hash, with or without `proof`. Verifying a payment needs the invoice or preimage disclosed, which these tools don't do. Counts are not weighted by reviewer identity, and one operator can run many keys, so they are not a trust score.

**The event.** Kind 38403, following the [NostrWolfe ASA NIP draft](https://github.com/refined-element/nostrwolfe) for every tag a spec reader uses, plus a `["v","2"]` version tag and additive tags a spec reader ignores. Tags, in order: `["d", ...]` (one review per reviewer and purchase), `["v","2"]`, `["L","nostr.agent.attestation"]`, `["l","completed","nostr.agent.attestation"]`, `["p", pubkey, "", "subject"]` or (additive, a seller without a pubkey) `["u", url]`, optional `["e", agreement_id, "", "agreement"]`, `["proof", payment_hash]` (only for a payment the local receipt log recorded) and the additive `["receipt", payment_hash, request_digest, response_digest]`, one additive `["mech", check, "1"|"0"]` per check, and the judged quality as both the additive `["judged","quality","1".."5"]` and the NIP `["rating", same value]`. `rating` carries only the judged quality, never the mechanical checks. `shared/attestation-golden-vector.json` pins both ports to the same bytes.

**Endpoint URL rule.** Scheme and host are lowercased and one trailing dot is removed from the host; the port must be 1 to 65535 written without a leading zero (`0443` is refused), and a default port (80/443) is dropped; user info is refused; the path is kept as given (an empty path becomes `/`); the query and fragment are dropped.

**Request and response digests.** After a paid L402 call returns, the server appends to `~/.lightning-enable/receipts.jsonl` a fresh 32-byte random nonce and two salted digests (scheme `hmac-sha256-v1`):

- request digest = HMAC-SHA256 with the nonce as key over `"<METHOD> <url>\n"` (UTF-8, method upper-cased, the URL as requested including its query) followed by the request body;
- response digest = HMAC-SHA256 with the nonce as key over the response body after any content encoding (gzip, deflate, br) is removed. Both ports hash the same bytes, also when a server compresses despite `Accept-Encoding: identity`.

A review publishes the payment hash and the two digests. It does not publish the nonce, the URL's query, or either body, and without the nonce nobody can test a digest against guessed requests. To prove what was exchanged, disclose the nonce (from the `exchange_digest` line for that payment hash) together with the request or response: anyone can then recompute the digest. Receipts recorded before salting have no nonce; their digests are never published (the review carries the payment hash only). The `receipts` tool shows the digests, not the nonce, on the matching receipt.

**The reviewer key.** On first use the server creates `~/.lightning-enable/attestation-key`, owner-only from the moment it exists (mode 0600 on Linux and macOS; on Windows a protected ACL that grants only your user). Loading checks the same rule: a key file other accounts can read is refused, with the `chmod` or `icacls` command that fixes it. It is not your wallet key, can't move money, and is never returned or logged; `reviewer_key` shows only the public key. Hosts that manage secrets can supply the key in `LIGHTNING_ENABLE_ATTESTATION_KEY` (64 hex characters or `nsec1...`) instead. Rotating the key means a new reviewer identity: earlier reviews stay under the old pubkey.

**The relay.** Reviews go to `AGENT_RELAY_URL` (default `wss://agents.lightningenable.com`); it must be `wss://`. A relay that requires NIP-42 authentication returns an `auth_required` error: relay AUTH is not implemented yet.

## Related Projects

- [le-agent-sdk (Python)](https://github.com/refined-element/le-agent-sdk-python) — `pip install le-agent-sdk`
- [le-agent-sdk (TypeScript)](https://github.com/refined-element/le-agent-sdk-ts) — `npm install le-agent-sdk`
- [le-agent-sdk (.NET)](https://github.com/refined-element/le-agent-sdk-dotnet) — `dotnet add package LightningEnable.AgentSdk`

## Privacy

Lightning Enable does not hold funds — the connected wallet or payment provider (Strike, OpenNode, LND, or an NWC wallet) does. The MCP server runs locally and talks to the wallet/provider you configure and, for L402 discovery, the L402 API registry. Wallet credentials you supply stay on your machine (or, for the hosted API, are encrypted at rest). See the full [Privacy Policy](https://docs.lightningenable.com/legal/privacy-policy) for what data is collected, third parties involved, retention, and contact (privacy@lightningenable.com).

## Support

If something's broken or not working, email support@lightningenable.com — a real person reads it. For general questions, join the Discord: https://discord.gg/rX7NxHY8vx.
Bug reports and feature requests: open an issue on this repo.

To support this project, you can tip any amount at [lightningenable.com/#support](https://www.lightningenable.com/#support). Tipping is optional, and nothing in the server depends on it.
If you ask, your agent can pay the L402 tip endpoint `https://www.lightningenable.com/api/tip?sats=N` (21 to 1,000,000 sats) with `access_l402_resource` under your normal budget and confirmation rules. The server never suggests a tip on its own.

## License

MIT — see [LICENSE](LICENSE).

## Links

- [Lightning Enable](https://lightningenable.com) — Payment enablement middleware
- [Documentation](https://docs.lightningenable.com) — Full docs
- [Store](https://store.lightningenable.com) — Live L402 demo
- [NuGet](https://www.nuget.org/packages/LightningEnable.Mcp) — .NET package
- [PyPI](https://pypi.org/project/lightning-enable-mcp) — Python package
- [Docker Hub](https://hub.docker.com/r/refinedelement/lightning-enable-mcp) — Docker image
