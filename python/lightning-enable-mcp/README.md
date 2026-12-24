<!-- mcp-name: io.github.refined-element/lightning-enable-mcp -->

# Lightning Enable MCP Server (Python)

[![PyPI downloads](https://img.shields.io/pypi/dm/lightning-enable-mcp?label=PyPI%20downloads&logo=pypi&logoColor=white)](https://pypi.org/project/lightning-enable-mcp/)
[![Docker pulls](https://img.shields.io/docker/pulls/refinedelement/lightning-enable-mcp?label=Docker%20pulls&logo=docker&logoColor=white)](https://hub.docker.com/r/refinedelement/lightning-enable-mcp)

## Monetize your own API — 30-day free trial

Agents pay your API per request over Lightning — flat subscription at $49/mo, and you keep 100% of every sat.

- **[Start free trial](https://api.lightningenable.com/Checkout?plan=individual&utm_source=pypi&utm_medium=registry&utm_campaign=gtm-aug-2026)** — 30 days, no charge today
- **[Fast Lane](https://docs.lightningenable.com/getting-started/activate-with-lightning?utm_source=pypi&utm_medium=registry&utm_campaign=gtm-aug-2026)** — pay 100 sats over Lightning, no card
- **[Pricing](https://lightningenable.com/pricing?utm_source=pypi&utm_medium=registry&utm_campaign=gtm-aug-2026)**

Or sign up without leaving your agent: call the `create_lightning_enable_account` tool.

An MCP (Model Context Protocol) server that enables AI agents to make Lightning Network payments. Wallet, invoice, L402, budget, and API-discovery tools work **out of the box** with just a wallet (free, no subscription). Producer tools (`create_l402_challenge`, `verify_l402_payment`) and Agent Service Agreement (ASA) tools for agent-to-agent commerce over Nostr **unlock with an [Agentic Commerce subscription](https://lightningenable.com)** ($49/mo) and `LIGHTNING_ENABLE_API_KEY`. One of the out-of-the-box tools, `create_lightning_enable_account`, even *self-provisions* that API key: an agent with a wallet can pay a ~100-sat activation fee and unlock the subscription tools on the spot. See the [MCP Complete Guide](https://docs.lightningenable.com/products/l402-microtransactions/mcp-complete-guide) for the full tool list.

## Overview

Lightning Enable MCP provides tools for AI agents (like Claude) to:

- **Pay Lightning invoices** — Send payments to any BOLT11 invoice
- **Discover APIs** — Search the L402 API registry by keyword/category, or fetch a specific API's manifest
- **Access L402-protected APIs** — Automatically handle L402, MPP, and x402 (Lightning) payment challenges
- **Control spending** — Set per-request and session budgets
- **Track payments** — View payment history and wallet balance
- **Sell services (L402 Producer)** — Create L402 payment challenges and verify payments, enabling agents to be full commerce participants that both buy and sell

## Installation

### Using pip

```bash
pip install lightning-enable-mcp
```

The base install works on **every platform, including Windows**, with no compiler toolchain — and that now includes **NWC wallets** (Nostr Wallet Connect: CoinOS, CLINK, Alby Hub). The Schnorr/ECDH crypto NWC needs comes from `coincurve`, which ships prebuilt wheels for Linux, macOS, and Windows, so it installs as a normal base dependency with nothing to compile.

> The old `[nwc]` extra (which pulled in the `secp256k1` C-extension, with no Windows wheel) is no longer required. `pip install lightning-enable-mcp[nwc]` still resolves for back-compat, but the extra is now empty — the base install already covers NWC.

### Using uvx (recommended for Claude Desktop)

No installation needed — uvx handles it automatically.

### Using Docker

```bash
docker pull refinedelement/lightning-enable-mcp:latest
```

The image sets `LIGHTNING_ENABLE_CONTAINER=1`. A container's disk is gone when it exits, so
the two tools that create an account and its API key (`create_lightning_enable_account` and
`l402_producer(action="sell_url")`) refuse before paying (`storage_not_durable`) until you
mount a volume at `/home/mcpuser/.lightning-enable` and declare it:

```bash
docker run --rm -i \
  -v lightning-enable-config:/home/mcpuser/.lightning-enable \
  -e LIGHTNING_ENABLE_PERSISTENT_STORAGE=1 \
  refinedelement/lightning-enable-mcp:latest
```

`docker-compose.yml` mounts the named volume `lightning-enable-config` there and sets
`LIGHTNING_ENABLE_PERSISTENT_STORAGE=1` for you.

## Configuration

### Environment Variables

| Variable | Required | Default | Description |
|----------|----------|---------|-------------|
| `STRIKE_API_KEY` | If using Strike | - | Strike API key |
| `NWC_CONNECTION_STRING` | If using NWC | - | Nostr Wallet Connect URI |
| `OPENNODE_API_KEY` | If using OpenNode | - | OpenNode API key |
| `OPENNODE_ENVIRONMENT` | No | production | `production` or `dev` for testnet |
| `LND_REST_HOST` | If using LND | - | LND REST API host |
| `LND_MACAROON_HEX` | If using LND | - | LND admin macaroon in hex |
| `LND_TLS_CERT_PATH` | No | - | Path to the node's `tls.cert` (PEM or DER). Pins TLS to exactly that certificate — use it for self-signed LND certs. Wins over `LND_SKIP_TLS_VERIFY`. |
| `LND_SKIP_TLS_VERIFY` | No | false | `true` disables TLS verification for the LND REST host (logs a warning). Prefer `LND_TLS_CERT_PATH`. |
| `LND_FEE_LIMIT_SATS` | No | 5% of amount, min 2 | Routing-fee ceiling per LND payment. |
| `LND_PAYMENT_TIMEOUT_SECONDS` | No | 25 | Per-payment bound; a stalled payment surfaces as *pending* (never retried automatically). |
| `LIGHTNING_ENABLE_API_KEY` | For producer + ASA publish/request tools | - | Unlocks the producer tools and the ASA request/publish tools. Requires an Agentic Commerce subscription. (ASA discovery, settlement, and reputation reads work without it.) |
| `LIGHTNING_ENABLE_ATTESTATION_KEY` | No | generated | Reviewer key for `agent_services` `review` (64 hex characters or `nsec1...`). Unset: the server creates `~/.lightning-enable/attestation-key`, owner-only. Not a wallet key; a new key is a new reviewer identity. |
| `AGENT_RELAY_URL` | No | `wss://agents.lightningenable.com` | Nostr relay that `review` publishes to and `reviews` reads from (`wss://` only). |
| `LIGHTNING_ENABLE_CONTAINER` | No | - | `1` marks a container (the Docker image sets it). With it, or with `LIGHTNING_ENABLE_HOSTED=1`, the account-creating tools refuse before paying unless `LIGHTNING_ENABLE_PERSISTENT_STORAGE=1` is also set. |
| `LIGHTNING_ENABLE_PERSISTENT_STORAGE` | No | - | `1` declares that `~/.lightning-enable` is on storage that survives a restart (a mounted volume). |

Spending limits are a **single source of truth: `BudgetService`**, configured by USD-denominated approval tiers in `~/.lightning-enable/config.json`. These tiers drive the out-of-band confirmation flow. An agent can additionally **tighten** the runtime per-request / per-session sats caps via the `configure_budget` tool (tighten-only — it can never raise a limit above the config file). See `configure_budget` and `get_budget_status` below.

Configure one wallet provider. If multiple are set, priority order is: LND > NWC > Strike > OpenNode.

### Quickest start: one-click wallet connection (recommended)

No environment variable and no copy-pasting a secret. Start the server with no wallet configured and ask your agent to connect one:

1. The agent calls `setup_wallet` with `action="connect"`. The server generates the wallet-connection key **on your machine** and returns a one-click approval link that carries only the public key:
   - `wallet="alby_hub"` (default): an Alby Hub link (`https://my.albyhub.com/apps/new?...`; pass `hub_url` for a self-hosted hub).
   - `wallet="nwa"`: a `nostr+walletauth://` link for Nostr Wallet Auth wallets such as Alby Go.
2. Open the link, check the daily budget (default 10,000 sats, set with `daily_budget_sats`) and the permissions, and press **Approve**/**Connect** in your wallet. The wallet enforces the budget.
3. The agent calls `setup_wallet` with `action="status"` and `wait_seconds=60`. The server finds the wallet's signed approval on the relays, checks that the wallet answers, and saves the connection to `~/.lightning-enable/config.json` (permissions restricted to your user).
4. Restart the MCP server, then run `test_l402_payment` to confirm it can pay end to end (~1 sat).

The wallet secret is never shown in the conversation, so it does not end up in the model's context, the chat transcript, or the AI provider's logs. The request expires after 15 minutes; `action="cancel"` discards it. Environment variables still win over the config file, so connect is refused while an environment variable selects a wallet.

For a wallet without connect links, set `NWC_CONNECTION_STRING` (below) in your MCP client's configuration yourself and restart the server. Do it outside the chat: the string carries the wallet secret, so do not paste it into the conversation or ask the agent to pass it to a tool. `setup_wallet` still accepts `nwc_connection_string` for integrations that configure it directly, without a conversation.

### Wallet Options

#### Option 1: Strike (Recommended)

Best for USD balance management and easy on/off ramps. Supports L402 (returns preimage).

1. Create an account at https://strike.me
2. Get your API key from https://dashboard.strike.me
3. Fund your account with BTC

```bash
export STRIKE_API_KEY="your-api-key"
```

#### Option 2: LND (Best for L402)

Run your own Lightning node. LND always returns preimage — L402 is guaranteed to work.

```bash
export LND_REST_HOST="localhost:8080"
export LND_MACAROON_HEX="your-admin-macaroon-in-hex"
```

#### Option 3: Nostr Wallet Connect (NWC)

NWC connects to your Lightning wallet via the Nostr protocol. For Alby Hub, Alby Go and other NWA wallets, prefer the [one-click connection](#quickest-start-one-click-wallet-connection-recommended) above; set the variable below only for wallets without connect links. L402 compatibility depends on the wallet:

- **CoinOS** (https://coinos.io) — Free, L402 works
- **CLINK** (https://clink.tools) — Nostr-native, L402 works
- **Alby Hub** (https://albyhub.com) — Self-hosted, L402 verified

```bash
export NWC_CONNECTION_STRING="nostr+walletconnect://<pubkey>?relay=<relay-url>&secret=<secret>"
```

#### Option 4: OpenNode (Direct Payments Only)

Use your OpenNode account to pay invoices. **Does not return preimage — cannot be used for L402.**

```bash
export OPENNODE_API_KEY="your-api-key"
export OPENNODE_ENVIRONMENT="dev"  # Use testnet for testing
```

### Claude Desktop Configuration

Add to your Claude Desktop config (`claude_desktop_config.json`):

**Using uvx (recommended):**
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

**Using LND:**
```json
{
  "mcpServers": {
    "lightning-enable": {
      "command": "uvx",
      "args": ["lightning-enable-mcp"],
      "env": {
        "LND_REST_HOST": "localhost:8080",
        "LND_MACAROON_HEX": "your-admin-macaroon-in-hex"
      }
    }
  }
}
```

**Using NWC:**
```json
{
  "mcpServers": {
    "lightning-enable": {
      "command": "uvx",
      "args": ["lightning-enable-mcp"],
      "env": {
        "NWC_CONNECTION_STRING": "nostr+walletconnect://your-pubkey?relay=wss://relay.getalby.com/v1&secret=your-secret"
      }
    }
  }
}
```

Or if installed via pip, replace `"command": "uvx", "args": ["lightning-enable-mcp"]` with just `"command": "lightning-enable-mcp"`.

**Using Docker:**
```json
{
  "mcpServers": {
    "lightning-enable": {
      "command": "docker",
      "args": [
        "run", "--rm", "-i",
        "-e", "NWC_CONNECTION_STRING",
        "-v", "/Users/you/.lightning-enable:/home/mcpuser/.lightning-enable",
        "refinedelement/lightning-enable-mcp:latest"
      ],
      "env": {
        "NWC_CONNECTION_STRING": "nostr+walletconnect://..."
      }
    }
  }
}
```

`docker run` doesn't pass your environment into the container on its own. Each `-e NAME` with no value forwards that one variable from the `env` block, so add an `-e` pair for every variable you set there (for example `"-e", "STRIKE_API_KEY"` or `"-e", "LIGHTNING_ENABLE_API_KEY"`).

The `-v` mount shares your `~/.lightning-enable` folder (spending limits, API key, and receipt log) with the container. Add `"-e", "LIGHTNING_ENABLE_PERSISTENT_STORAGE"` and `"LIGHTNING_ENABLE_PERSISTENT_STORAGE": "1"` to the `env` block to declare that mount; without it, `create_lightning_enable_account` and `sell_url` refuse before paying, because a key saved inside a container with no volume is lost when it exits. Replace `/Users/you` with your home directory; the config file doesn't expand `~`. Without the mount, the server runs on defaults and forgets its receipts when the container exits. The container runs as a non-root user (`mcpuser`), so on Linux that user must be able to read the mounted folder.

## Available Tools

> **The complete, canonical tool list is the [Tools table in the root README](https://github.com/refined-element/lightning-enable-mcp#tools).** It marks which tools work out of the box (just a wallet) and which require `LIGHTNING_ENABLE_API_KEY` (an [Agentic Commerce subscription](https://lightningenable.com)), and is pinned to the code by guard tests in both ports, so it never drifts from what the server actually registers. Some tools take an `action` argument; set `LIGHTNING_ENABLE_TOOL_PROFILE=lite` for a minimal surface, or `full` to also advertise the pre-consolidation names. The sections below document a **selected subset** in detail; they are not the full inventory.
>
> Some of them still use pre-consolidation tool names (`get_payment_history`, `configure_budget`, `get_btc_price`, …). They all still work as deprecated aliases; the [old name → new call table](https://github.com/refined-element/lightning-enable-mcp#old-name--new-call) gives the replacement for each.
>
> **Deprecated aliases** (accepted but unadvertised, forward to the new tool, removed in v3.0.0): `confirm_payment` → `verify_confirmation_code`; `check_wallet_balance` and `get_all_balances` → `get_balance`.

### setup_wallet

Report the wallet this server pays from, or connect one. Call it with no arguments first.

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `action` | string | No | `status` | `status` (report, or check a pending connection), `connect` (start a one-click connection), `cancel` (discard a pending connection) |
| `wallet` | string | No | `alby_hub` | `connect` only: `alby_hub` (Alby Hub approval link) or `nwa` (`nostr+walletauth://` link for NWA wallets such as Alby Go) |
| `hub_url` | string | No | `https://my.albyhub.com` | `connect` with `alby_hub` only: a self-hosted hub. `https://`, or `http://` for a hub on this machine or the local network |
| `relay_url` | string | No | - | `connect` only: an extra `wss://` relay to watch (the first relay in an NWA link) |
| `daily_budget_sats` | integer | No | 10000 | `connect` only: daily spending budget the wallet enforces (1 to 10,000,000) |
| `wait_seconds` | integer | No | 0 | `status` only: wait up to this long (max 120) for your wallet's approval |
| `nwc_connection_string` | string | No | - | Direct configuration only (integrations without a conversation). Visible in chat: an agent never asks a person for it. People set `NWC_CONNECTION_STRING` themselves instead |

**Returns:** for `connect`, `status: "pending"` with `approvalUrl` (Alby Hub) or `walletAuthUri` (NWA), `appPubkey`, `requestedPermissions`, `dailyBudgetSats`, `expiresAt`, `instructions` and `nextStep`. For `status` while a connection is pending: `pending` (the same link again), `expired`, `failed` (more than one wallet answered, or the wallet could not be reached; nothing saved), or the saved wallet (`saved`, `wallet`, `walletAlias`, `relay`, `methods`, `permittedMethods`, `balanceSats`, `canPayL402`, `connectedVia`, `configFile`). For `cancel`, `cancelled`. The wallet secret is never returned.

### create_lightning_enable_account

Self-bootstrapping signup: activate a Lightning Enable account with a tiny Lightning payment (~100 sats). Requires **NO** Lightning Enable API key (it *creates* one) — only a connected wallet. The new merchant API key is **saved on the machine running the MCP server and never returned in the result**: it goes into `~/.lightning-enable/config.json` (`lightningEnableApiKey`, existing keys preserved) when that slot is empty, so the producer/ASA tools unlock on the next restart; when another key is already configured (in the config or in `LIGHTNING_ENABLE_API_KEY`) it goes to its own owner-only `account-<merchantId>.key` (`account-unknown-<random>.key` if the server returned no merchant id) beside the config instead and the older key is left alone. If `config.json` cannot be updated (unparseable, read-only, or its lock held too long) the key goes to that key file too, and `apiKeyNote` says the config could not be updated and why. A paid signup answered without a key is `api_key_not_returned` (`paid: true`, `retryable: false`, `phase: "paid"`, `apiKeyStorage` with `written: false`, dashboard `recovery` with the payment hash); do not run the tool again. A key file that already holds a different key is never replaced: the new key gets a random suffix (`account-<merchantId>-<random>.key`). `apiKeyStorage.active` is true when the server will use the key after a restart: with `LIGHTNING_ENABLE_API_KEY` set, only when it holds this same key; without it, only for the config slot while it still holds the key. If a person needs the key itself, they open that file themselves; the agent is not told to read it. Above-threshold activation fees require an out-of-band confirmation code, exactly like `pay_l402_challenge`.

Before paying, the tool refuses with `storage_not_durable` in a container or hosted deployment without `LIGHTNING_ENABLE_PERSISTENT_STORAGE=1`, and with `storage_not_writable` when it cannot create a file in the config directory. Both carry `paid: false`, `retryable: true`, the `directory` that was checked and `host: "mcp_server"`.

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `email` | string | Yes | - | Email address to register the account under |
| `max_sats` | integer | No | 1000 | Maximum sats to pay for activation (fee is ~100 sats) |
| `confirmation_nonce` | string | No | - | Human-relayed confirmation code (only for an above-threshold fee) |

**Returns:** `{ success, receipt_written, merchantId, email, planTier, subscriptionStatus, trialEndsAt, dashboardUrl, activation, apiKeyStorage, config, apiKeyNote, message }`. There is no `apiKey` field. `apiKeyStorage` is `{ written, location, path, active, host, error }`: `written` is true only after the file was written, restricted to its owner and read back; `location` is `config`, `key_file` or `none`; `path` is on the MCP server's machine (`host: "mcp_server"`); `active` says whether the server will use the key after a restart. `config { written, path, key }` is kept for compatibility (`key` is the field name, never the value).

If the payment went through but the key could not be saved anywhere, the result is `success: false`, `error: "api_key_not_saved"`, `stage: "key_storage"`, `paid: true`, `accountCreated: true`, `retryable: false`, with `recovery { method: "dashboard", dashboardUrl, paymentHash, instructions }`: sign in to the dashboard with the signup email, open Settings and regenerate the API key. Do not pay again.

**No new invoice while a signup's payment may be in flight (`signupState`).** The tool keeps an owner-only record of the payment in progress, `signup/signup-<hash>.json` beside the config (one per API URL and email; the same file the .NET port writes), through the same writer as every credential file; it is never shown in a result. The phase only moves forward: `challenge` (the invoice is saved before any payment, and a later call reuses it while it is unexpired), `paying` (saved just before the wallet is asked), `paid` (the preimage is saved before the retry request), `done` (the key is stored, or the server answered that the account exists; invoice, macaroon and preimage are removed). Calling again with the same email:

- `paid`: retries the signup with the saved payment and pays nothing (stage `signup_retry`). A 2xx with a key stores it; a 409 `merchant_exists` answers `merchant_exists` (`paid: true`, `retryable: false`, dashboard recovery) and the record becomes `done`; a 401 answers `invalid_l402_token` (`retryable: false`; support recovery with the payment hash on the call that paid, dashboard recovery on a resumed record); a 429 or 5xx is `signup_incomplete` and no answer is `network_error` (`retryable: true`, call again with the same email promptly); a non-JSON 2xx is `invalid_response` (`retryable: true`); a redirect is `unexpected_redirect` and any other refusal `signup_refused` (support recovery). Retryable answers carry `recovery {paymentSpent, paymentHash, stateFile, tokenExpiresAt, retryDeadlineNote, instructions}`. The server accepts the paid token only until its deadline: when the signup 402 states it (`tokenExpiresAt`), the record saves it and `recovery.retryDeadlineNote` names that time; from a server that does not send it, the note says "only for a limited time after the challenge (about an hour on current servers)", with no timestamp. The invoice's expiry is never given as this deadline.
- `paying`: the record is never deleted, replaced or stepped back, and no new invoice is requested. In order: (1) when the wallet can report on the payment hash (LND only, in both ports; the hash goes as padded base64url, and connecting counts inside a 10-second bound), it is asked first: a settled payment whose preimage hashes to the payment hash moves the record to `paid` and the signup is retried without paying (`sell_url` does the same for a claim); (2) the tool re-reads the operation ledger from disk and pays THE SAME saved invoice only when that read succeeds, finds no record of it, and the invoice has not expired (a missing ledger file, or a torn last line, is no record; a complete line naming this payment that cannot be read as a record, or any other read failure, proves nothing); (3) only when it is about to pay or to redeem, storage is checked (redeeming a settled payment needs a writable directory, not persistent storage). In every other case it answers `payment_state_unknown` (`paid: "unknown"`, `paidThisCall: false`, `retryable: false`, recovery `{method: "support", paymentHash, instructions}`): its `detail` is one fixed sentence naming the cause, never wallet text. Check the wallet's history for the payment hash and contact support; calling again requests no new invoice, and finishes only if the payment can be confirmed. With no wallet configured the answer is also `payment_state_unknown`. A resumed `paying` record refused by the budget before the wallet is asked answers `payment_refused` (`retryable: true`; the next call pays the same saved invoice). A client that cannot be told to pay the saved invoice never pays for it. If the ledger's `submitted` record cannot be written, the wallet is not asked: `payment_refused` (`paid: false`, `retryable: true`, `ledgerFile`). On a call that moved the record from `challenge` to `paying`, any refusal before the wallet (a failed append, an unreadable ledger, the budget) puts it back to `challenge` and answers `payment_refused` (`retryable: true`); a resumed `paying` record stays `paying`. Each ledger line is appended in one write at the end of the file by the system (Windows: a handle with append access only; POSIX: `O_APPEND`) and flushed to disk before the wallet is asked, so server processes of either port can share the file without losing a line; rotating it to `.1` is serialized by `operations.jsonl.lock`, and a read takes the file's own records first. Every payment tool reads the ledger from disk before the wallet call and does not pay when it cannot be read (`pay_invoice`, `pay_l402_challenge` and `send_onchain` answer `errorCode` `LEDGER_UNREADABLE`, or `LEDGER_WRITE_FAILED` for a failed append). Deleting the ledger file removes this protection: the same saved invoice would then be submitted once more, which cannot cost a second fee because a settled invoice cannot be paid twice. On the call that asked the wallet, a pending payment or a missing preimage is `payment_unproven` (`paid: true`, `paidThisCall: "unknown"`) and any other wallet failure `payment_state_unknown` (`paidThisCall: "unknown"`).

Before anything is paid, failures carry a stable `error` with the text in `message`: `network_error` or `signup_rejected` or `signup_no_key` (stage `signup_request`), `payment_refused` (stage `payment`), all with `paid: false` and `paidThisCall: false`. Every scenario in the shared reference set gets the same error code, stage, member names and value types as in the .NET port. `retryable` is true exactly when calling again with the same email can move the signup forward, and the recovery block matches it: the retry block (`paymentSpent`, `stateFile`, `retryDeadlineNote`, ...) with `retryable: true`, the final block `{method, paymentHash, instructions}` (plus `dashboardUrl` for the dashboard method) with `retryable: false`. A paid record whose recorded key is already in the config slot or the recorded key file is finished without a request (`already_activated`). Every string copied from a server error body into a result is scrubbed for key shapes and credential prefixes before it is cut to length.
- `done`: `already_activated`, with `apiKeyStorage` for the stored key; nothing is sent.

One call per email runs at a time, across MCP server processes too (`signup-<hash>.json.lock`, the claim lock's protocol): a call that cannot get it within 10 seconds answers `signup_busy` (`retryable: true`, `paid: "unknown"`, `paidThisCall: false`). If the lock cannot be created at all, the saved record answers (`already_activated`, the storage refusal when there is none, otherwise `signup_lock_failed` with `paid` from the record). Starting over on purpose means a person removes the record file; the tool never suggests it for a paid signup.

### l402_producer action=sell_url: the API key

`sell_url` stores the new account's API key the same way (config slot when free, else `claim-<proxyId>.key`, or `claim-unknown-<random>.key` without a proxy id) and never returns it. The key is written before anything else that can fail after the server's answer, so a key the server returned is never discarded. One claim runs at a time, even across MCP server processes sharing the config directory: a lock file beside the claim's state file (`claim/sell-<hash>.json.lock`) is held around the whole resume, pay, redeem and store sequence, and a call that cannot get it within 10 seconds answers `claim_busy` (`retryable: true`, `paid: "unknown"`, `paidThisCall: false`) without requesting or paying anything. The running call refreshes the lock every 60 seconds, and a lock left by a stopped process expires after ten minutes. If the lock file cannot be created at all (a directory in its place included, answered at once), an already-claimed claim answers as such, a claim with no saved state gets `storage_not_writable`, and any other claim answers `claim_lock_failed` with `paid` from the saved state (`true`, `false` or `"unknown"`) and, when paid, the recovery block. A rotated key replaces this claim's earlier key where it was stored (config slot or this claim's own key file) only while that place still holds a key of this claim: the last one stored (`keySha256`) or one a stopped run was writing (`pendingKeySha256`, recorded before every key write), so a claim either port started resumes in the other (`replacedRotatedKey: true`). A replay without a key reports the stored key only when the state records it (`keySha256`), it is still on disk and no key write was left unfinished; otherwise it is `api_key_not_returned`. A call cancelled while the key is being stored finishes the store before it releases the claim lock. The ownership-verification token is shown once and stored exactly as issued. If the key is stored but the claim cannot be marked finished, the result is a success with `stateNote`: do not call `sell_url` again for that claim unless the stored key is lost. A 200 that carries no API key, when none was stored for the claim before, answers `api_key_not_returned` (`paid: true`, `retryable: false`, the claim stays paid) with a `recovery` route like the one below. Its results carry `apiKeyStorage` with the same fields plus `replacedRotatedKey`. A quote or success for a claim with neither `recovery_email` nor `recovery_nostr_pubkey` carries `recoveryWarning`: the stored file is then the account's only copy of its credential. If the key cannot be saved after payment, the claim stays open (`api_key_not_saved`, `paid: true`, `retryable: true`, `keyRecovery`); calling `sell_url` again with the same arguments replays the paid claim without paying and stores the rotated key. That retry works only until the paid claim token's deadline, so fix the location and call again promptly. When the server states the deadline with the challenge (`tokenExpiresAt` in the 402), the claim state saves it and `keyRecovery.tokenExpiresAt`, `keyRecovery.retryDeadlineNote` and the messages name that time; from a server that does not send it, `keyRecovery.tokenExpiresAt` is `null` and the note says "only for a limited time after the challenge (about an hour on current servers)", with the time the challenge arrived when the claim state recorded it. The invoice's expiry is never given as this deadline. Every other recovery result of a paid claim carries the same `retryDeadlineNote`. A rotated key replaces only a key this claim recorded (`keySha256`, or `pendingKeySha256` in the config slot or the default `claim-<proxyId>.key`); a claim state with neither (2.6.1 or earlier) replaces nothing, and the rotated key goes to the claim's key file.

Once the paid token is no longer accepted, the replay is refused with `invalid_l402_token` (`paid: true`, `retryable: false`) and the key cannot be re-issued through this tool. The result's `recovery` names the route: `method: "dashboard"` with `dashboardUrl` when the claim had a `recovery_email` (sign in with that email, open Settings, regenerate the API key), or `method: "support"` without one (write to support@lightningenable.com with `paymentHash`). Do not pay again and do not start a new claim for the same URL. The same storage preflight runs before anything is minted or paid. A claim that is already paid finishes even in a container without persistent storage, but it is not redeemed into a directory that cannot be written: that answers `storage_not_writable` (`paid: true`, `paidThisCall: false`, `retryable: true`, the recovery block), the token is not sent and the claim stays paid, so calling again with the same arguments after fixing the directory finishes it.

### renew_lightning_enable_subscription

Pay for your own Agentic Commerce plan over Lightning: buys or extends 30 days for the account behind the configured `LIGHTNING_ENABLE_API_KEY`. The server sets a fixed price in sats and answers with an L402 challenge; the tool pays it and retries with the credential (the API key is sent on both requests and never appears in a tool result). Requires the API key and a preimage-capable wallet. Above-threshold renewals require a human-supplied confirmation code (same out-of-band flow as `pay_l402_challenge`). If a payment is taken but the server answers a temporary 503 (`renewal_unavailable` or `renewal_contended`: nothing was credited yet), the result says `retryable: true` with `retryAfterSeconds`, and the paid credential is kept owner-only under `~/.lightning-enable/renewal/` (the result names the file in `credentialFile`): the next call resends that same credential to the same URL and does not pay a new invoice (the server credits each payment at most once). The saved credential is removed only when the server credits it or refuses it with an error code that means it can never be credited (`invalid_authorization`, `business_plan_contact_support`, `not_eligible`); if the file cannot be removed, the result says so and names it. A rate limit (429), timeout (408), redirect, 5xx, or transport failure keeps it and stays retryable; `stripe_subscription_active`, `account_disabled`, or a rejected API key keeps it and says what to fix first; `invalid_l402_token` keeps it until it expires (the server refused it for now: it may have expired, been credited already, or the price owed may have changed) and calling again resends it without paying; any other refusal keeps it and says so. While a saved credential exists, the tool never pays a new invoice: a file it cannot read, or a renewal directory it cannot list, stops the call and names the path. A saved credential lives until its macaroon's `expires` caveat (stored in the file as `expiresAt`), or 30 days after saving when no expiry can be read; after that it is moved aside to `*.expired` with the payment hash for support, and the next call renews normally. If a payment is taken and the renewal fails any other way, the result carries `activation.paid: true` and a do-not-retry warning with the payment hash for support.

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `max_sats` | integer | No | 50000 | Maximum sats to pay; the renewal is refused before payment if the quoted price is higher |
| `confirmation_nonce` | string | No | - | Human-relayed confirmation code (only for an above-threshold renewal) |

**Returns:** `{ success, receipt_written, currentPeriodEnd, paidSats, paymentHash, alreadyCredited, planTier, activation, message }`. Errors carry `error`, `errorCode` (the server's code, such as `stripe_subscription_active`), `statusCode`, and `activation`.

### pay_invoice

Pay a Lightning invoice directly and get the preimage as proof of payment.

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `invoice` | string | Yes | - | BOLT11 Lightning invoice string to pay |
| `max_sats` | integer | No | 1000 | Maximum sats allowed to pay |

**Returns:** JSON with `success`, `preimage` (proof of payment), and `message`

### access_l402_resource

Fetch a URL with automatic L402, MPP, and x402 (Lightning) payment handling. Requires a wallet that returns preimage (Strike, LND, CoinOS, CLINK, Alby Hub).

**Supported 402 protocols.** The tool pays classic L402 (`WWW-Authenticate: L402`), MPP (`WWW-Authenticate: Payment`, legacy and draft-00), and x402 version 2 over Lightning (the [`exact` scheme on `lnbtc`](https://github.com/x402-foundation/x402/blob/main/specs/schemes/exact/scheme_exact_lnbtc.md), offered in a `PAYMENT-REQUIRED` header). x402 is used only when the 402 has no usable L402 or MPP challenge, so an endpoint that offers both is paid over L402 as before. Only Lightning mainnet (`lnbtc:000000000019d6689c085ae165831e93`) is paid; x402 options on other networks are ignored.

Before an x402 invoice is paid, the server checks that it is signed by the seller's `payTo` key, that its amount equals the quoted `amount` (in millisatoshis, rounded up to whole sats for `maxSats` and the budget), that its expiry equals `maxTimeoutSeconds` and it has not expired, and that its description hash commits to this exact request (method, URL, body, and the headers the seller binds), computed locally. Any mismatch refuses the payment and names the reason. OpenNode cannot return a preimage, so x402 payments are refused before paying with it. After paying, the request is sent again with a `PAYMENT-SIGNATURE` header; the result adds `protocol: "x402"`, `scheme`, `network`, and the seller's `paymentResponse`. If the paid request fails, the result says the payment settled and returns the `PAYMENT-SIGNATURE` value as `l402Token`, so you can retry without paying again.

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `url` | string | Yes | - | The URL to fetch |
| `method` | string | No | GET | HTTP method: `GET` or `HEAD` only. Paid HTTP is read-only; other methods are refused before any request or payment |
| `headers` | object | No | {} | Additional request headers |
| `body` | string | No | - | Optional request body (rarely needed for GET/HEAD) |
| `max_sats` | integer | No | 1000 | Maximum sats to pay for this request |

**Returns:** Response body text or error message

### pay_l402_challenge

Manually pay an L402 invoice and get the authorization token.

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `invoice` | string | Yes | - | BOLT11 invoice string |
| `macaroon` | string | Yes | - | Base64-encoded macaroon from L402 challenge |
| `max_sats` | integer | No | 1000 | Maximum sats allowed for this payment |

**Returns:** L402 token in format `macaroon:preimage` for use in Authorization header

### get_balance

Get the connected wallet's balance. Supersedes `check_wallet_balance` and `get_all_balances`.

**Parameters:** None

**Returns:** A single superset shape — the sats balance (`balance_sats` / `balance_btc`), an optional `wallet_info` block (NWC `get_info`), a `balances[]` array (multi-currency for Strike, a single BTC entry otherwise), and the session spend summary.

### send_onchain

Send an on-chain Bitcoin payment (Strike or LND). On-chain sends are irreversible, so every send requires a human-relayed confirmation code. A repeat call with the same address and amount reports the prior payment's status (`errorCode: "ALREADY_SUBMITTED"`, `duplicate: true`) instead of sending again.

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `address` | string | Yes | - | Mainnet Bitcoin address to send to |
| `amount_sats` | integer | Yes | - | Amount to send in satoshis |
| `confirmation_nonce` | string | No | - | Human-relayed confirmation code |
| `intent_id` | string | No | - | Optional idempotency scope. Omit for normal use. Supply a new value only when you intentionally need to pay the same address the same amount again; a repeat with the same address, amount, and `intent_id` is reported as status, never re-sent. |

**Returns:** JSON with `success`, `state`, `paymentId`, `provider`, and `payment` details. A `PENDING` send is a success and includes a `note`; an ambiguous outcome returns `errorCode: "OUTCOME_UNKNOWN"` with a `warning`.

### get_payment_history

List recent payments made during this session.

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `limit` | integer | No | 10 | Maximum number of payments to return |
| `since` | string | No | - | ISO timestamp to filter payments from |

**Returns:** List of payments with url, amount, timestamp, and status

### configure_budget

Tighten the runtime sats spending caps on `BudgetService`. **Tighten-only:** an agent can
only LOWER its per-request / per-session caps — it can never raise them above the operator's
`~/.lightning-enable/config.json` limits (converted USD→sats) or an existing tighter runtime
cap. To raise limits, the operator edits the config file. This prevents a prompt-injected
agent from loosening its own caps and then draining the wallet.

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `per_request` | integer | No | 1000 | Maximum sats per individual request (cannot exceed the runtime cap above) |
| `per_session` | integer | No | 10000 | Maximum total sats for the session (cannot exceed the runtime cap above) |

**Returns:** Confirmation of the (tightened) new limits

### get_budget_status

View current budget configuration and session spending (read-only).

**Parameters:** None

**Returns:** Budget tiers, limits, and current session spending

### create_l402_challenge (Agentic Commerce)

Create an L402 payment challenge to charge another agent or user for accessing a resource. Returns a Lightning invoice and macaroon that the payer must pay before you grant access.

**Requires:** `LIGHTNING_ENABLE_API_KEY` with an Agentic Commerce subscription ($49/mo).

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `resource` | string | Yes | - | Resource identifier — URL, service name, or description |
| `price_sats` | integer | Yes | - | Price in satoshis to charge |
| `description` | string | No | - | Description shown on the Lightning invoice |

**Returns:** JSON with `challenge` (invoice, macaroon, paymentHash, expiresAt), resource, priceSats, and instructions for the payer.

### verify_l402_payment (Agentic Commerce)

Verify an L402 token (macaroon + preimage) to confirm payment was made. Use this after receiving an L402 token from a payer to validate they paid before granting access.

**Requires:** `LIGHTNING_ENABLE_API_KEY` with an Agentic Commerce subscription ($49/mo).

| Name | Type | Required | Default | Description |
|------|------|----------|---------|-------------|
| `macaroon` | string | Yes | - | Base64-encoded macaroon from the L402 token |
| `preimage` | string | Yes | - | Hex-encoded preimage (proof of payment) |

**Returns:** JSON with `valid` (boolean) and `resource` (the resource identifier the payment was for).

## L402 Producer Flow (Agent-to-Agent Commerce)

The producer tools enable agents to sell services, not just buy them. This makes agents full commerce participants in the L402 ecosystem.

**Flow:**
1. **Seller agent** calls `create_l402_challenge` with a resource name and price
2. **Seller agent** shares the Lightning invoice with the buyer
3. **Buyer agent** pays the invoice (using `pay_invoice` or `pay_l402_challenge`) and gets a preimage
4. **Buyer agent** sends the L402 token (macaroon + preimage) back to the seller
5. **Seller agent** calls `verify_l402_payment` to confirm payment
6. **Seller agent** grants access to the resource

**Example:**
```
Agent B: I need weather data for New York.

Agent A (seller): I'll create a payment challenge for that.
[Calls create_l402_challenge with resource="weather/new-york", price_sats=10]

Here's your invoice — pay 10 sats to get the data:
  Invoice: lnbc100n1p3...
  Macaroon: AgELbGl...

Agent B: [Pays the invoice, gets preimage]
Here's my L402 token: AgELbGl...:abc123def...

Agent A: Let me verify that payment.
[Calls verify_l402_payment with macaroon="AgELbGl...", preimage="abc123def..."]

Payment verified! Here's your weather data: Temperature: 72F, Humidity: 45%...
```

## L402 Wallet Compatibility

L402 requires the payment preimage to create credentials. Not all wallets return it:

| Wallet | Returns Preimage | L402 Works |
|--------|-----------------|------------|
| **LND** | Always | Yes |
| **Strike** | Yes | Yes |
| **CoinOS (NWC)** | Yes | Yes |
| **CLINK (NWC)** | Yes | Yes |
| **Alby (NWC)** | Yes | Yes |
| **OpenNode** | No | No |
| **Primal (NWC)** | No | No |

## Try It: Lightning Enable Store

The [Lightning Enable Store](https://store.lightningenable.com) is a live L402-powered web store where AI agents can purchase physical merchandise using Bitcoin Lightning payments.

```
Ask Claude: "Buy me a Lightning Enable t-shirt from store.lightningenable.com"
```

The store demonstrates the full L402 flow: browse catalog, checkout (get 402), pay invoice, claim with L402 credential.

## How L402 Works

L402 (formerly LSAT) is a protocol for API monetization using Lightning Network:

1. Client requests a resource
2. Server returns `402 Payment Required` with a `WWW-Authenticate` header containing a macaroon and BOLT11 invoice
3. Client pays the invoice, receiving a preimage
4. Client retries the request with `Authorization: L402 <macaroon>:<preimage>`
5. Server validates and returns the resource

This MCP server handles steps 2-5 automatically when you use `access_l402_resource`.

## Security Considerations

- **Out-of-band confirmation**: Payments that fall in a confirmation tier (above the
  auto-approve and log-and-approve thresholds) require human confirmation; payments in the
  log-and-approve band proceed but are logged. When confirmation is required, the server
  prints a confirmation code to its **console / stderr** —
  where the human operator can see it — and **never** returns the code in a tool result.
  The agent must ask the **human** for the code, then re-call the original payment tool with
  its `confirmation_nonce` parameter to proceed. (The separate `verify_confirmation_code` tool only
  *verifies* a code — it does not execute the payment.) This closes a self-approval hole: a prompt-injected
  agent cannot read or generate its own confirmation code from a tool result. It is an operator
  confirmation aid on a trusted local host, not an independent approval boundary. Codes are bound
  to the exact amount, tool, and destination approved, so they can't be reused across a different
  payment. The first payment of each server session always needs a code, whatever the amount,
  unless `session.requireApprovalForFirstPayment` is `false`; the result's `confirmationReason`
  (`first_payment` or `above_threshold`) says which rule applied. At most 3 codes can be outstanding, 5 invalid attempts in a row revoke every pending
  code, and codes live 120 seconds by default (`confirmation.ttlSeconds`, clamped to 30-900). Applies to
  `pay_invoice`, `access_l402_resource`, `pay_l402_challenge`, and `settle_agent_service`.
  `send_onchain` always requires confirmation because it is irreversible, and fails closed if
  no budget service is configured.
  - **Threat-model assumption:** this rests on the AI runtime not being able to read the
    server's console/stderr or centralized logs (the common setup — the client launches the
    server as a subprocess whose stderr the model never sees). If the agent shares a shell/host
    with the server and can read its logs, run the server somewhere it can't (separate
    user/host/container).
- **Budget Limits**: Spending limits live in one place — `BudgetService`, configured by the
  USD approval tiers in `~/.lightning-enable/config.json` (these drive the confirmation flow
  and fail closed if the BTC price feed is unavailable). An agent can `configure_budget` to
  *tighten* the runtime sats caps but can never raise them above the config-file limits.
- **Wallet Credentials**: Keep your NWC connection string, API keys, and macaroons secure. Prefer `setup_wallet` with `action="connect"`: it generates the NWC key locally and never puts the secret in the conversation
- **Session Isolation**: Each server instance maintains its own budget and payment history
- **Invoice Verification**: The server verifies invoice amounts before paying
- **Dedicated Wallet**: Never use your main wallet or business funds for AI agents

## Development

### Setup

```bash
git clone https://github.com/refined-element/lightning-enable-mcp
cd lightning-enable-mcp/python/lightning-enable-mcp
pip install -e ".[dev]"
```

### Running Tests

```bash
pytest
```

### Type Checking

```bash
mypy src/lightning_enable_mcp
```

### Linting

```bash
ruff check src/
ruff format src/
```

## Architecture

```
lightning_enable_mcp/
├── server.py          # Main MCP server and tool registration
├── l402_client.py     # L402 protocol implementation
├── nwc_wallet.py      # Nostr Wallet Connect client
├── budget.py          # Spending limit management
└── tools/
    ├── access_resource.py       # access_l402_resource tool
    ├── pay_challenge.py         # pay_l402_challenge tool
    ├── create_l402_challenge.py # create_l402_challenge tool (producer)
    ├── verify_l402_payment.py   # verify_l402_payment tool (producer)
    ├── get_balance.py           # get_balance tool
    └── budget.py                # configure_budget, get_payment_history tools
```

## License

MIT License - see [LICENSE](LICENSE) for details.

## Support

If something's broken or not working, email support@lightningenable.com — a real person reads it. For general questions, join the Discord: https://discord.gg/rX7NxHY8vx.
Bug reports and feature requests: open an issue on this repo (https://github.com/refined-element/lightning-enable-mcp/issues).

To support this project, you can tip any amount at [lightningenable.com/#support](https://www.lightningenable.com/#support). Tipping is optional, and nothing in the server depends on it.
If you ask, your agent can pay the L402 tip endpoint `https://www.lightningenable.com/api/tip?sats=N` (21 to 1,000,000 sats) with `access_l402_resource` under your normal budget and confirmation rules. The server never suggests a tip on its own.

- **Documentation**: https://docs.lightningenable.com

## Related Projects

- [Lightning Enable API](https://api.lightningenable.com) - L402-protected API server
- [Lightning Enable Store](https://store.lightningenable.com) - Live L402 commerce demo
- [Lightning Enable Docs](https://docs.lightningenable.com) - Full documentation
- [MCP Specification](https://modelcontextprotocol.io) - Model Context Protocol
- [NIP-47](https://github.com/nostr-protocol/nips/blob/master/47.md) - Nostr Wallet Connect
