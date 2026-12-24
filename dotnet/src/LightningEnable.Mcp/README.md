<!-- mcp-name: io.github.refined-element/lightning-enable-mcp -->

# Lightning Enable MCP Server

[![NuGet downloads](https://img.shields.io/nuget/dt/LightningEnable.Mcp?label=NuGet%20downloads&logo=nuget)](https://www.nuget.org/packages/LightningEnable.Mcp)
[![Docker pulls](https://img.shields.io/docker/pulls/refinedelement/lightning-enable-mcp?label=Docker%20pulls&logo=docker&logoColor=white)](https://hub.docker.com/r/refinedelement/lightning-enable-mcp)

## Monetize your own API — 30-day free trial

Agents pay your API per request over Lightning — flat subscription at $49/mo, and you keep 100% of every sat.

- **[Start free trial](https://api.lightningenable.com/Checkout?plan=individual&utm_source=nuget&utm_medium=registry&utm_campaign=gtm-aug-2026)** — 30 days, no charge today
- **[Fast Lane](https://docs.lightningenable.com/getting-started/activate-with-lightning?utm_source=nuget&utm_medium=registry&utm_campaign=gtm-aug-2026)** — pay 100 sats over Lightning, no card
- **[Pricing](https://lightningenable.com/pricing?utm_source=nuget&utm_medium=registry&utm_campaign=gtm-aug-2026)**

Or sign up without leaving your agent: call the `create_lightning_enable_account` tool.

A Model Context Protocol (MCP) server that enables AI agents to make Lightning Network payments. Wallet, invoice, L402, budget, and API-discovery tools work out of the box with just a wallet (free, no subscription). Producer tools (`create_l402_challenge`, `verify_l402_payment`) and Agent Service Agreement tools for agent-to-agent commerce over Nostr unlock with an [Agentic Commerce subscription](https://lightningenable.com) ($49/mo) and `LIGHTNING_ENABLE_API_KEY`. One out-of-the-box tool, `create_lightning_enable_account`, self-provisions that API key — an agent with a wallet pays a ~100-sat activation fee and unlocks the subscription tools on the spot. See the [MCP Complete Guide](https://docs.lightningenable.com/products/l402-microtransactions/mcp-complete-guide) for the full tool list.

## Overview

This MCP server provides tools for AI agents (like Claude) to:

- **Pay Lightning invoices** — Send payments to any BOLT11 invoice
- **Manage payment budgets** — Set per-request and per-session spending limits
- **Track payment history** — Review all payments made during a session
- **Check wallet balance** — Monitor your connected Lightning wallet
- **Discover APIs** — Search the L402 API registry by keyword/category, or fetch a specific API's manifest
- **Access L402-protected APIs** — Automatically pay L402, MPP, and x402 (Lightning) challenges for seamless API access
- **Create invoices** — Generate BOLT11 invoices to receive payments
- **Exchange currency** — Convert between USD and BTC (Strike)
- **Send on-chain** — Send on-chain Bitcoin payments (Strike, LND)
- **Sell services (L402 Producer)** — Create L402 payment challenges and verify payments, turning your agent into a full commerce participant that can both buy and sell

## Installation

### As a .NET global tool

```bash
dotnet tool install -g LightningEnable.Mcp
```

### Python (pip or uvx)

```bash
pip install lightning-enable-mcp
# Or use uvx for no-install execution:
uvx lightning-enable-mcp
```

### Docker

```bash
docker pull refinedelement/lightning-enable-mcp:latest
```

### From source

```bash
git clone https://github.com/refined-element/lightning-enable-mcp
cd lightning-enable-mcp/dotnet
dotnet build src/LightningEnable.Mcp
```

## Configuration

### Environment Variables

| Variable | Required | Default | Description |
|----------|----------|---------|-------------|
| `STRIKE_API_KEY` | If using Strike | - | Strike API key |
| `OPENNODE_API_KEY` | If using OpenNode | - | OpenNode API key |
| `OPENNODE_ENVIRONMENT` | No | production | `production` or `dev` for testnet |
| `NWC_CONNECTION_STRING` | If using NWC | - | Nostr Wallet Connect URI |
| `LND_REST_HOST` | If using LND | - | LND REST API host |
| `LND_MACAROON_HEX` | If using LND | - | LND admin macaroon in hex |
| `LND_TLS_CERT_PATH` | No | - | Path to the node's `tls.cert` (PEM or DER). Pins TLS to exactly that certificate — use it for self-signed LND certs. Wins over `LND_SKIP_TLS_VERIFY`. |
| `LND_SKIP_TLS_VERIFY` | No | false | `true` disables TLS verification for the LND REST host (logs a warning). Prefer `LND_TLS_CERT_PATH`. |
| `LND_FEE_LIMIT_SATS` | No | 5% of amount, min 2 | Routing-fee ceiling per LND payment. |
| `LND_PAYMENT_TIMEOUT_SECONDS` | No | 25 | Per-payment bound; a stalled payment surfaces as *pending* (never retried automatically). |
| `LIGHTNING_ENABLE_API_KEY` | For producer tools | - | API key for `create_l402_challenge` and `verify_l402_payment`. Requires Agentic Commerce subscription. |
| `LIGHTNING_ENABLE_ATTESTATION_KEY` | No | generated | Reviewer key for `agent_services` `review` (64 hex characters or `nsec1...`). Unset: the server creates `~/.lightning-enable/attestation-key`, owner-only. Not a wallet key; a new key is a new reviewer identity. |
| `AGENT_RELAY_URL` | No | `wss://agents.lightningenable.com` | Nostr relay that `review` publishes to and `reviews` reads from (`wss://` only). |

Configure one wallet provider. If multiple are set, priority order is: LND > NWC > Strike > OpenNode.

### Wallet Options

#### Option 1: Strike (Recommended)

Best for users who want USD balance management, BTC price tracking, and easy on/off ramps. Supports L402 (returns preimage).

1. Create an account at https://strike.me
2. Get your API key from https://dashboard.strike.me
3. Fund your account with BTC

```bash
export STRIKE_API_KEY="your-api-key"
```

#### Option 2: LND (Best for L402)

Run your own Lightning node for full control. LND always returns preimage — L402 is guaranteed to work.

```bash
export LND_REST_HOST="localhost:8080"
export LND_MACAROON_HEX="your-admin-macaroon-in-hex"
```

#### Option 3: Nostr Wallet Connect (NWC)

NWC connects to your Lightning wallet via the Nostr protocol. L402 compatibility depends on the wallet:

- **CoinOS** (https://coinos.io) — Free, L402 works
- **CLINK** (https://clink.tools) — Nostr-native, L402 works
- **Alby Hub** (https://albyhub.com) — Self-hosted, L402 verified

**Recommended: one-click connect, no string to copy.** With the server running and no wallet set in the environment, ask your agent to run `setup_wallet` with `action="connect"`. It generates the NWC key on your machine and returns an approval link for Alby Hub (`hubUrl` for a self-hosted hub) or, with `wallet="nwa"`, a `nostr+walletauth://` link for a mobile wallet such as Alby Go. Approve it in the wallet (default daily budget 10,000 sats, `dailyBudgetSats` to change it), then run `setup_wallet` with `action="status"` and `waitSeconds=60`. The connection is verified and saved to `~/.lightning-enable/config.json`; the wallet secret never appears in the chat or any tool result.

**Manual route:** for a wallet without connect links, set the connection string yourself in the server's environment (or in your MCP client's config, as below) and restart the server. Don't paste it into a chat: an agent never needs to see it, and it shouldn't ask you for it. (`setup_wallet`'s `nwcConnectionString` argument still works for direct configuration, but anything typed into a chat stays in the conversation.)

```bash
export NWC_CONNECTION_STRING="nostr+walletconnect://<pubkey>?relay=<relay-url>&secret=<secret>"
```

#### Option 4: OpenNode (Direct Payments Only)

Use your OpenNode account to pay invoices. **Does not return preimage — cannot be used for L402.**

```bash
export OPENNODE_API_KEY="your-api-key"
export OPENNODE_ENVIRONMENT="dev"  # Use testnet for testing
```

## Claude Desktop Integration

Add to your Claude Desktop configuration file:

**Windows:** `%APPDATA%\Claude\claude_desktop_config.json`
**macOS:** `~/Library/Application Support/Claude/claude_desktop_config.json`
**Linux:** `~/.config/claude/claude_desktop_config.json`

The examples below run the `lightning-enable-mcp` command that `dotnet tool install -g LightningEnable.Mcp` puts on your `PATH`. If Claude Desktop can't find it, set `command` to the full path: `"C:\\Users\\<you>\\.dotnet\\tools\\lightning-enable-mcp.exe"` on Windows (JSON needs the doubled backslashes), `/Users/<you>/.dotnet/tools/lightning-enable-mcp` on macOS, or `/home/<you>/.dotnet/tools/lightning-enable-mcp` on Linux. The config file doesn't expand environment variables such as `%USERPROFILE%` or `$HOME`.

**Using Strike:**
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

**Using NWC (CoinOS/CLINK):**
```json
{
  "mcpServers": {
    "lightning-enable": {
      "command": "lightning-enable-mcp",
      "env": {
        "NWC_CONNECTION_STRING": "nostr+walletconnect://your-pubkey?relay=wss://relay.getalby.com/v1&secret=your-secret"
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
      "command": "lightning-enable-mcp",
      "env": {
        "LND_REST_HOST": "localhost:8080",
        "LND_MACAROON_HEX": "your-admin-macaroon-in-hex"
      }
    }
  }
}
```

## Available Tools

The canonical inventory is the [Tools table in the root README](https://github.com/refined-element/lightning-enable-mcp#tools), pinned to the code by the tool-inventory guard tests; some tools take an `action` argument. Set `LIGHTNING_ENABLE_TOOL_PROFILE=lite` for a minimal surface, or `full` to also advertise the pre-consolidation names.

> Some sections below still use pre-consolidation tool names (`get_payment_history`, `configure_budget`, `get_btc_price`, …). They all still work as deprecated aliases; the [old name → new call table](https://github.com/refined-element/lightning-enable-mcp#old-name--new-call) gives the replacement for each.

**Deprecated aliases** (accepted but unadvertised, forward to the new tool, removed in v3.0.0): `confirm_payment` → `verify_confirmation_code`; `check_wallet_balance` and `get_all_balances` → `get_balance`.

### create_lightning_enable_account

Self-bootstrapping signup: activate a Lightning Enable account with a tiny Lightning payment (~100 sats) and create a merchant API key. Requires **NO** Lightning Enable API key (it *creates* one) — only a connected wallet. Above-threshold activation fees require a human-supplied confirmation code (same out-of-band flow as `pay_l402_challenge`).

The API key is stored on the machine running the MCP server and is **never returned in the tool result**. It goes into `~/.lightning-enable/config.json` as `lightningEnableApiKey` when that slot is empty or already holds this key, so the producer/ASA tools unlock on the next restart. If another account's key is already configured (in the file or in `LIGHTNING_ENABLE_API_KEY`), that key is left alone and the new one is saved owner-only to `account-<merchantId>.key` beside the config file (`account-unknown-<random>.key` when the server sends no merchant id). A key file that already holds a different key, a directory at that name, or a file the server can't read is never replaced: the new key goes to the same name with a random suffix. If the config file itself can't be updated (for example it isn't valid JSON), it's left as it was and the key goes to a key file; `config.error` and `apiKeyNote` say the config file couldn't be updated and why, never that another key is configured. `apiKeyStorage` always carries `written`, `location`, `path`, `active`, `host` and `error` (null when there is none) and says where the key went and whether it is active; the `config` block omits `error` when there is none. If a person needs the key itself, they open that file on that machine themselves; the agent doesn't read it.

Before paying, the tool refuses with `storage_not_durable` when the server runs in a container or hosted deployment (`LIGHTNING_ENABLE_CONTAINER=1` or `LIGHTNING_ENABLE_HOSTED=1`) without `LIGHTNING_ENABLE_PERSISTENT_STORAGE=1`, and with `storage_not_writable` when the config directory can't hold an owner-only file. Nothing is paid in either case. If the account is created but the key can't be saved anywhere, the result is `api_key_not_saved` with `paid: true`, `accountCreated: true`, and a dashboard recovery: sign in with the signup email, open **Settings**, and regenerate the key. Don't pay again. If the server answers a paid activation with a 2xx that carries no API key, the result is `api_key_not_returned` (`stage: key_storage`, `paid: true`, `accountCreated: true`, `retryable: false`, `phase: paid`, `apiKeyStorage` with `written: false` and `location: none`) with `recovery: { method: "dashboard", dashboardUrl, paymentHash, instructions }`; nothing is stored. A 2xx without a key where nothing was paid (by this call or a saved signup) is an ordinary error with `paid: false` and no `phase`. If the server answers a paid activation with an error, the error text is redacted before it reaches the result or the logs (see the redaction paragraph under `sell_url`).

**A signup never requests or pays a second invoice.** The tool keeps a record of a signup in progress, `signup/signup-<hash>.json` beside the config file (owner-only; `<hash>` is the first 16 hex characters of SHA-256 over the API base URL, then `|`, then the email). Both parts are normalized the same way in both servers, touching ASCII only: space, tab, CR and LF are trimmed, only `A`-`Z` are lowercased, the URL loses its trailing `/` and has its scheme and host lowercased (the path is kept as written), and `LIGHTNING_ENABLE_API_URL` is trimmed before the blank or `${...}` placeholder check. The Python server writes and reads the same file. The saved state is read before the wallet check, so a paid signup finishes, and a finished one answers, even with no wallet configured. It moves through four phases, each saved before the step it protects:

- `challenge`: the 402's invoice and macaroon, saved before any payment. A later call reuses an unexpired invoice instead of requesting a new one. Only a `challenge` whose invoice has expired is dropped (the wallet never saw it).
- `paying`: saved just before the wallet is asked. A `paying` state is never deleted, replaced or treated as expired, never stepped back by a later call (only the call that moved it there steps it back, when it was refused before the wallet was asked), and no new invoice is ever requested for it. A later call first asks the wallet about the saved payment hash when the wallet can answer (only LND can, through its router's payment tracking, asked with the hash as padded base64url; Strike, OpenNode and NWC can't, so for them this step is skipped; the lookup has not been verified against a live node): settled with a preimage that matches the hash moves the state to `paid` and the saved token is retried, paying nothing; a payment the wallet reports as neither settled nor failed answers `payment_state_unknown`; a failed or never-sent payment falls through to the ledger rule. The call then reads the operation ledger file from disk (not a copy cached in the process, so a payment another server process recorded counts; see [The operation ledger](#the-operation-ledger)): only when that read succeeds and shows the saved invoice was never submitted, and that invoice hasn't expired, does the call pay that same invoice, staying `paying` until the wallet answers. Every other case, a ledger that can't be read included, answers `payment_state_unknown` (`paid: "unknown"`, `retryable: false`) and pays nothing; its `detail` is one fixed sentence naming why (the wallet reported neither settled nor failed, the ledger records the invoice, the ledger can't be read, no ledger is available, the saved invoice expired, or this call asked the wallet and got no clear outcome), never text from the wallet. That answer doesn't promise that calling again finishes for free: with no preimage saved, a later call can't redeem the payment unless the wallet confirms it. Its recovery says to check the wallet's history for the payment hash and contact support, and that the tool never requests or pays a new invoice for this signup, submits the saved invoice again only under the rule above (a settled invoice cannot be paid twice), and finishes only if the payment can be confirmed. A call refused before the wallet is asked (the budget, the ledger record that can't be saved, or, for a state this call moved from `challenge`, a ledger that can't be read) answers `payment_refused` (`paid: false`, `paidThisCall: false`, `retryable: true`) without consulting the ledger when the call itself moved the state from `challenge`: the state goes back to `challenge` (the wallet never saw the invoice, so it is reused while valid and replaced once it expires). A state that was already `paying` when the call began stays `paying`: the next call pays the same saved invoice while it is valid. When the wallet reports the payment settled, the config directory must be writable (not necessarily durable) before the saved token is sent. If a `paying` state that the ledger allows to be paid meets the storage refusal (`storage_not_writable` or `storage_not_durable` with `paid: "unknown"`, `paidThisCall: false`, `retryable: true` and no recovery block), the message says this call paid and sent nothing, the saved invoice may have reached the wallet, and the next call asks the wallet or the ledger, submits the saved invoice again only under the rule above (a settled invoice cannot be paid twice) and finishes only if the payment can be confirmed; `sell_url` says the same for a claim. An invoice above `maxSats` is refused while the state is still `challenge`.
- `paid`: the preimage, saved before the retry request. A later call retries with the saved token and pays nothing. Before sending it, a state whose recorded or pending key fingerprint (`keySha256` or `pendingKeySha256`) is found on disk (the config slot or the recorded key file) is finished locally: it becomes `done` with the key fields recorded and `pendingKeySha256` cleared, and the answer is `already_activated` with that key's storage; nothing is sent. A `done` state never keeps `pendingKeySha256`. If the preimage can't be saved, the retry is still sent with the token held in memory: the answer keeps its usual error code and adds a `stateNote` saying the proof of payment couldn't be saved, and an answer that would have promised a retry is `payment_state_unknown` instead (`paid: true`, `retryable: false`, support recovery with the payment hash), because a later call can't resume from the file.
- `done`: the server answered with a key (stored or not), or said the account already exists. The invoice, macaroon and preimage are removed; later calls answer `already_activated` (`alreadyActivated: true`, `paid: true`, `paidThisCall: false`) without sending anything. Its `apiKeyStorage` describes a stored key only while the recorded fingerprint is still found at the recorded path; otherwise it is the no-key form (`error: already_activated`, `retryable: false`, dashboard recovery).

After a payment, a 409 `merchant_exists` answers `merchant_exists` (`paid: true`, `retryable: false`, dashboard recovery) and finishes the signup, unless this signup's own key (its recorded or pending fingerprint) is already on disk: then the answer is `already_activated` with that key's storage. Any other 409 is `signup_refused` and the state stays paid; a 401 answers `invalid_l402_token` (dashboard recovery when resuming a saved payment, else support with the payment hash); a 429 or 5xx answer is `signup_incomplete` and a transport failure is `network_error` (both `paid: true`, `retryable: true`, the state stays paid); a redirect is `unexpected_redirect`, any other refusal `signup_refused`, and a 2xx that isn't JSON `invalid_response`. Before anything is paid, the errors are `signup_rejected` (an HTTP error), `signup_no_key` (a 2xx without a key), `network_error` (no answer) and `payment_refused` (the wallet or budget refused before paying), all with `paid: false`; the error code is stable and the explanation is in `message`. Each result carries `paidThisCall`: `true` only when this call's payment succeeded, `"unknown"` only on the call that asked the wallet and couldn't learn the outcome, `false` on every other call (every resumed call included). The file is never returned in a result and the tool never suggests deleting it. One call works on a signup at a time, across server processes too, using the same lock as `sell_url`: a second call answers `signup_busy` (`stage: signup_lock`, `retryable: true`, `paid: "unknown"`, `paidThisCall: false`), and if the lock file can't be created the answer comes from the saved state with `signup_lock_failed`. A different email or API URL is a separate signup.

When a paid retry fails, `recovery.retryDeadlineNote` says how long the server accepts the paid token. When the signup's 402 states `tokenExpiresAt` (newer servers), the tool saves it in the signup state and gives that deadline in `retryDeadlineNote`, `recovery.tokenExpiresAt` and every retry instruction ("expired at" once that time has passed, never "until" a past time); otherwise it says "for a limited time after the challenge (about an hour on current servers)" and prints no timestamp (`recovery.tokenExpiresAt` is `null`). The 402's `expiresAt` is the invoice's deadline and is never given as this deadline.

On every paid answer of both this tool and `sell_url`, `retryable` is `true` only when calling again with the same arguments can make progress, and the recovery block's shape follows it: a retryable answer carries the retry block (`paymentSpent`, `paymentHash`, `stateFile`, `tokenExpiresAt`, `retryDeadlineNote`, `instructions`); a final one carries `{ method, paymentHash, instructions }`, plus `dashboardUrl` only when the method is `dashboard`. `payment_state_unknown` and `payment_unproven` are final (support, with the payment hash).

The success answer's `merchantId` is the server's value as sent, a JSON number on current servers (earlier versions returned it as a string).

#### The operation ledger

Every payment the server sends goes through one record file, `operations.jsonl` beside the config file (it rotates to `operations.jsonl.1`). It is what lets a resumed signup or claim tell whether its saved invoice ever reached the wallet:

- **Write:** the `submitted` record is appended and flushed to disk before the wallet is asked. If that append fails, the wallet is not called: the call answers `payment_refused` (`paid: false`, `paidThisCall: false`, `retryable: true`) naming the ledger file in `ledgerFile`; a signup or claim this call moved from `challenge` goes back to `challenge`, and one already `paying` stays `paying`. `pay_invoice` answers `errorCode: "LEDGER_WRITE_FAILED"`, and `send_onchain` returns `Submitted: false` with the same code.
- **Read:** "never submitted" needs a read that succeeds and finds no record. A missing file counts as empty, and so does a torn last line (the `submitted` line is flushed before the wallet is asked, so a torn one means the wallet never was). A read that fails (another process holding the file without sharing it, permissions, an I/O error) or a complete line naming the payment that can't be decoded or whose state isn't one of the recorded state names means the state is unknown: nothing is paid, and `pay_invoice` answers `errorCode: "LEDGER_UNREADABLE"`.
- **Appends:** each line is appended atomically across processes of either server (on Windows through a handle opened for appending only; on Linux and macOS with `O_APPEND`), in one write, then flushed to disk; no lock is taken for an append. Readers open the file shared, so an append never stops a read.
- **Rotation:** rotation to `operations.jsonl.1` is serialized across processes by a lock file, `operations.jsonl.lock`, and the size is checked again under it; if the lock can't be taken quickly, rotation waits for a later append and the record is still appended. A failed move keeps the previous generation; nothing is deleted first. A read takes the live file first, then `operations.jsonl.1`, and reads again if the live file changed in between (a record in the live file wins).
- **Limit:** deleting the ledger file removes this protection: a `paying` state would then submit its same saved invoice once more. A settled invoice cannot be paid twice (the receiving node refuses it), so this cannot cost a second fee.

**Parameters:**
- `email` (required): Email address to register the account under
- `maxSats`: Maximum sats to pay for activation (fee is ~100 sats). Default: 1000
- `confirmationNonce`: Human-relayed confirmation code (only for an above-threshold fee)

**Returns:** `{ success, merchantId, email, planTier, subscriptionStatus, trialEndsAt, dashboardUrl, activation, apiKeyStorage: { written, location, path, active, host, error }, config: { written, path, key, error }, apiKeyNote, message }`. Earlier versions also returned `apiKey`. The key now stays in the file named by `apiKeyStorage.path` on the server's machine: a person opens that file themselves if they need the value, and the agent doesn't read it into the conversation.

### l402_producer action=sell_url: where the key goes, and the retry window

`sell_url` stores the new account's API key the same way as `create_lightning_enable_account` (config slot when free, else `claim-<proxyId>.key` beside the config file, or `claim-unknown-<random>.key` without a proxy id; a key file holding a different key, or a directory at that name, is never replaced; a key the server rotates on a replay replaces this claim's own earlier key where it was stored, its config slot or its own key file, and `apiKeyStorage.replacedRotatedKey` is `true`) and never returns it; `apiKeyStorage` says where it went. It runs the same storage checks before requesting an invoice (`storage_not_durable`, `storage_not_writable`); the quote, and a claim that is already paid, are never refused this way.

A claim's `paying` phase follows the signup's rule: a claim resumed in `paying` is never stepped back or given a new invoice; an LND wallet is asked about the payment hash first (settled moves the claim to `paid` and, once the config directory is found writable, redeems it without paying; neither settled nor failed answers `payment_state_unknown`); it pays its saved invoice only when the ledger file, read from disk, is read successfully and shows that invoice was never submitted and it hasn't expired, and otherwise answers `payment_state_unknown` (with `paidThisCall` and the same fixed `detail` sentences as the signup). A claim refused before the wallet is asked answers `payment_refused` with `retryable: true`. A failure after the preimage was saved is `sell_url_failed` with `retryable: true` and the retry block; `merchant_exists` after payment is final (`retryable: false`, `{ method: "support", paymentHash, instructions }`). When a rotated key goes to a key file because the configured key couldn't be recognised as this claim's earlier key, `apiKeyNote` says that if the configured key is this claim's earlier key, it no longer works.

If the claim is paid but the key can't be saved (`api_key_not_saved`), fix the location and call `sell_url` again with exactly the same arguments, promptly: the server accepts the paid token only until it expires. When the claim's 402 states `tokenExpiresAt` (newer servers), the tool saves it in the claim state and gives that deadline in `retryDeadlineNote`, the recovery block's `tokenExpiresAt` and every retry instruction; otherwise it says "for a limited time after the challenge (about an hour on current servers)" and prints no timestamp. The 402's `expiresAt` is the invoice's deadline, never this one. After the window the server refuses the replay (`invalid_l402_token`): the payment is not lost and the account and endpoint may already exist, but the key can't be re-issued through the tool. Then sign in to the dashboard with the claim's recovery email and regenerate the key, or, with no recovery email, write to support@lightningenable.com with the payment hash. Don't pay again or start a new claim for the same URL.

One claim is worked on by one call at a time, across server processes too: a lock file beside the claim's state file is held around the whole resume, pay, redeem, and store sequence. The holder refreshes the lock's modification time every 60 seconds and stops on release, on an error, or on cancellation; a lock that hasn't been refreshed for ten minutes belongs to a stopped process and is taken over. Leftover `.stale-*` files older than that are removed after a later takeover (an ordinary acquire doesn't list the directory). The refresh runs on its own thread, so a busy process can't delay it, and a refresh that fails for a moment is retried on the next beat. A second call for the same claim waits up to 10 seconds, then answers `claim_busy` (`stage: claim_lock`, `retryable: true`, `paid: "unknown"`, `paidThisCall: false`) without requesting or paying anything; its message says a lock left by a stopped process expires after ten minutes. If the lock file can't be created at all, a claim already finished answers as already claimed, a claim with no saved state gets the `storage_not_writable` refusal, and any other saved claim answers `claim_lock_failed` (`retryable: true`, `paidThisCall: false`, `paid` true, false or `"unknown"` from the saved state, plus the paid-claim `recovery` block when paid); nothing is requested or paid.

The saved claim state records only the last key actually written, in `keyLocation`, `keyPath` and `keySha256`, and a key about to be stored as `pendingKeySha256`: it's written before the key write and cleared once the write is recorded. On a replay that rotates the key, a stored key whose fingerprint matches either one is this claim's own and is replaced by the rotated key (`replacedRotatedKey: true`); a key that matches neither is never replaced. There are no other key fields, and a claim started by the Python server resumes here (and the other way round). Recovery text says the saved claim state lets the tool finish the claim without paying, and not to open, edit or share it. A key received after payment is always stored, even when the claim's state file can't be updated: the result is then a success with a `stateNote` saying the key is stored and not to call `sell_url` again unless the stored key is lost (a replay would rotate it). A replay the server answers without a key is a success only when `keySha256` is recorded, matches the key on disk and no `pendingKeySha256` is set: its `apiKeyStorage` describes the stored key and its `apiKeyNote` says it was stored earlier. Otherwise the answer is `api_key_not_returned`. If the server's answer to a paid claim carries no API key and none was stored before, the result is `api_key_not_returned` (`paid: true`, `accountCreated: true`, `retryable: false`) with `recovery: { method, paymentHash, instructions }` (plus `dashboardUrl` when the method is `dashboard`, that is, with a recovery email); the claim isn't marked finished.

Redaction covers tool results, error text and log records on every post-payment path of both tools, success and error alike, and works in exactly three ways. (1) The issued API key (also without its trailing `=`), and every value of 12 characters or more found under a credential-like member name (`apiKey`, `*secret*`, `*token*`, `macaroon`, `preimage`, `password`, `credential`), is replaced with `[REDACTED]` wherever it appears: raw, JSON-escaped (`\u002B`, `\u002b`, `\u002F`, `\/`, `\u003D`) or URL-encoded. (2) Anything else shaped like a merchant key, 43 base64 characters followed by its `=` padding, is replaced too, also when it is JSON-escaped or URL-encoded with that padding; each string is checked after JSON decoding, one by one, before the result is serialized. (3) Credential-like members are dropped from anything copied from a server error body. A value under a credential-like name that is an ISO 8601 timestamp (for example `tokenExpiresAt`) isn't treated as sensitive: it is neither registered nor dropped. Nothing else is redacted: a key-shaped value that isn't the issued key and isn't under a credential-like name is recognised only with its padding, so the same value without `=`, directly after a `/`, or run together with other letters, digits or base64 characters is left as it is. That keeps the ownership-verification token, file paths, proxy ids, URLs, payment hashes and invoices intact. One addition, for these two tools only: every string copied from a server error body into a result (`detail`, `message`, the server's error code, and every member of a copied `problem` object, at any depth, whatever its name) also gets an unanchored pass for the key shape (43 base64 characters and `=`, even run together with other characters) and the credential-prefix patterns (`Bearer`, `sk_live_`, `sk_test_`, `shpat_`, `le_live_`, `le_test_`); other tools' error text doesn't get it. A credential-like member counts as a timestamp only when it is exactly `YYYY-MM-DDTHH:MM:SS`, optional fractional seconds, then `Z` or `+hh:mm`/`-hh:mm`, in ASCII digits with nothing around it. The verification block of the claim answer (`verification.token` and its instructions) is shown once, as the server sent it, and the `verification-<proxyId>.json` file is written unredacted: nothing written to a file is passed through redaction. Truncation happens after redaction, so no key prefix survives a cut.

Writes to the config file take a short lock shared with the Python server. The owner-only temporary file is prepared before the lock is taken, and a waiter polls every 1 to 2 milliseconds, so a waiter isn't starved by a holder that re-takes the lock quickly.

### renew_lightning_enable_subscription

Pay for your own Agentic Commerce plan over Lightning: buys or extends 30 days for the account behind the configured `LIGHTNING_ENABLE_API_KEY`. The server sets a fixed price in sats and answers with an L402 challenge; the tool pays it and retries with the credential (the API key is sent on both requests and never appears in a tool result). Requires the API key and a preimage-capable wallet. Above-threshold renewals require a human-supplied confirmation code (same out-of-band flow as `pay_l402_challenge`). If a payment is taken but the server answers a temporary 503 (`renewal_unavailable` or `renewal_contended`: nothing was credited yet), the result says `retryable: true` with `retryAfterSeconds`, and the paid credential is kept owner-only under `~/.lightning-enable/renewal/` (the result names the file in `credentialFile`): the next call resends that same credential to the same URL and does not pay a new invoice (the server credits each payment at most once). The saved credential is removed only when the server credits it or refuses it with an error code that means it can never be credited (`invalid_authorization`, `business_plan_contact_support`, `not_eligible`); if the file cannot be removed, the result says so and names it. A rate limit (429), timeout (408), redirect, 5xx, or transport failure keeps it and stays retryable; `stripe_subscription_active`, `account_disabled`, or a rejected API key keeps it and says what to fix first; `invalid_l402_token` keeps it until it expires (the server refused it for now: it may have expired, been credited already, or the price owed may have changed) and calling again resends it without paying; any other refusal keeps it and says so. While a saved credential exists, the tool never pays a new invoice: a file it cannot read, or a renewal directory it cannot list, stops the call and names the path. A saved credential lives until its macaroon's `expires` caveat (stored in the file as `expiresAt`), or 30 days after saving when no expiry can be read; after that it is moved aside to `*.expired` with the payment hash for support, and the next call renews normally. If a payment is taken and the renewal fails any other way, the result carries `activation.paid: true` and a do-not-retry warning with the payment hash for support.

**Parameters:**
- `maxSats`: Maximum sats to pay; the renewal is refused before payment if the quoted price is higher. Default: 50000
- `confirmationNonce`: Human-relayed confirmation code (only for an above-threshold renewal)

**Returns:** `{ success, receipt_written, currentPeriodEnd, paidSats, paymentHash, alreadyCredited, planTier, activation, message }`. Errors carry `error`, `errorCode` (the server's code, such as `stripe_subscription_active`), `statusCode`, and `activation`.

### pay_invoice

Pay a Lightning invoice directly and get the preimage as proof of payment.

**Parameters:**
- `invoice` (required): BOLT11 Lightning invoice string to pay
- `maxSats`: Maximum sats allowed to pay. Default: 1000

**Returns:**
- `success`: Boolean indicating payment success
- `preimage`: Hex preimage proving payment (if successful)
- `error`: Error message (if failed)

**SECURITY WARNING:** This tool spends real Bitcoin. Always:
- Use a dedicated wallet with limited funds
- Set appropriate budget limits
- Review payment history regularly

### get_balance

Gets the connected wallet's balance. Supersedes `check_wallet_balance` and `get_all_balances`.

**Parameters:** None

**Returns:** A single superset shape — the scalar balance (`wallet.balanceSats` / `wallet.balanceMsat`), a `balances[]` array (all currencies for Strike; a single BTC entry otherwise), the session spending summary, and budget remaining.

### get_receipts

Reads the durable, append-only payment receipt log at `~/.lightning-enable/receipts.jsonl`. **Every payment through any tool** — `pay_invoice`, L402 flows, agent settlements, on-chain sends — appends exactly one `payment_receipt` line (kind `invoice`/`l402`/`onchain`, amount, wallet, status `settled`/`pending`, derived `paymentHash`, optional context + spend policy, session spend, and how to revoke the wallet). Older `l402_payment_receipt` lines (pre-seam schema with an `endpoint` field) remain readable from the same file. Unlike `get_payment_history` (in-memory, this session only), receipts persist across sessions — the audit + "pull the plug" record. Receipts never contain secrets (no preimage, BOLT11 invoice, macaroon, or connection string); `paymentHash` is SHA256 of the preimage, never the preimage itself. Every value-moving tool result also carries `receipt_written: true|false` so a failed receipt write is visible, never silent.

**Parameters:**
- `limit`: Maximum number of recent receipts to return (1-200). Default: 20

**Returns:** `{ success, count, totalSatsInView, logFile, receipts, note }` — the recent receipts plus a spend total and the log-file path.

### get_payment_history

Lists recent payments made in the session.

**Parameters:**
- `limit`: Maximum payments to return. Default: 10

**Returns:** List of payments with URL, amount, timestamp, and status

### get_budget_status

View current budget configuration and session spending (read-only).

**Parameters:** None

**Returns:** Budget tiers, limits, and current session spending

### configure_budget

Tightens the session spending limits. **Tighten-only:** an agent can only LOWER its
caps — it can never raise them above the operator's `~/.lightning-enable/config.json`
limits (or an existing tighter runtime cap). To raise limits, the operator edits the
config file. This prevents a prompt-injected agent from loosening its own caps and
then draining the wallet.

**Parameters:**
- `perRequest`: Max sats per single request. Default: 1000
- `perSession`: Max total sats for the session. Default: 10000

### create_invoice

Create a Lightning invoice to receive payments.

**Parameters:**
- `amountSats` (required): Amount in satoshis
- `memo`: Description for the invoice
- `expirySecs`: Invoice expiry in seconds. Default: 3600

### check_invoice_status

Check if a previously created invoice has been paid.

**Parameters:**
- `invoiceId` (required): Invoice ID from create_invoice

### access_l402_resource

Fetches a URL with `GET` or `HEAD`, automatically paying any L402, MPP, or x402 (Lightning) challenge. Requires a wallet that returns preimage (Strike, LND, CoinOS, CLINK, Alby Hub).

**Supported 402 protocols.** The tool pays classic L402 (`WWW-Authenticate: L402`), MPP (`WWW-Authenticate: Payment`, legacy and draft-00), and x402 version 2 over Lightning (the [`exact` scheme on `lnbtc`](https://github.com/x402-foundation/x402/blob/main/specs/schemes/exact/scheme_exact_lnbtc.md), offered in a `PAYMENT-REQUIRED` header). x402 is used only when the 402 has no usable L402 or MPP challenge, so an endpoint that offers both is paid over L402 as before. Only Lightning mainnet (`lnbtc:000000000019d6689c085ae165831e93`) is paid; x402 options on other networks are ignored.

Before an x402 invoice is paid, the server checks that it is signed by the seller's `payTo` key, that its amount equals the quoted `amount` (in millisatoshis, rounded up to whole sats for `maxSats` and the budget), that its expiry equals `maxTimeoutSeconds` and it has not expired, and that its description hash commits to this exact request (method, URL, body, and the headers the seller binds), computed locally. Any mismatch refuses the payment and names the reason. OpenNode cannot return a preimage, so x402 payments are refused before paying with it. After paying, the request is sent again with a `PAYMENT-SIGNATURE` header; the result adds `protocol: "x402"`, `scheme`, `network`, and the seller's `paymentResponse`. If the paid request fails, the result says the payment settled and returns the `PAYMENT-SIGNATURE` value as `l402Token`, so you can retry without paying again.

This tool is read-only by design: the URL and method are chosen by the agent, so state-changing methods (`POST`, `PUT`, `PATCH`, `DELETE`) are refused before any request is sent and before any payment is made. The same rule is enforced inside the shared L402 HTTP client, so no tool can bypass it. Method matching ignores case and surrounding whitespace, so `" post "` is refused the same way as `POST`.

**Parameters:**
- `url` (required): The URL to fetch
- `method`: HTTP method, `GET` or `HEAD` only. Default: GET
- `headers`: Optional headers as JSON object
- `body`: Optional request body (usually omit; only GET/HEAD are allowed)
- `maxSats`: Maximum sats to pay. Default: 1000

### test_l402_payment

Self-tests the wallet by paying the public 1-sat L402 test endpoint (`/l402/test/ping`) end to end. Proves the wallet is connected, returns a preimage, and can complete an L402 payment — the one-line answer to "is my wallet actually working?". Costs about 1 satoshi. Returns a plain verdict (`passed` / `needs_confirmation` / `inconclusive` / `failed` with a reason code). If your budget config requires confirmation for this amount, re-run with `confirmationNonce` set to the code the server prints to its console.

**Parameters:**
- `confirmationNonce`: Confirmation code from the server console, if a prior call returned `test="needs_confirmation"`. Omit on the first call.

### pay_l402_challenge

Manually pays an L402 invoice when you have the macaroon and invoice separately.

**Parameters:**
- `invoice` (required): BOLT11 invoice string
- `macaroon` (required): Base64-encoded macaroon
- `maxSats`: Maximum sats to pay. Default: 1000

**Returns:** L402 token for use in Authorization header

### get_btc_price (Strike only)

Get the current Bitcoin price in USD.

### exchange_currency (Strike only)

Convert between USD and BTC within your Strike wallet.

### send_onchain (Strike, LND)

Send an on-chain Bitcoin payment to a Bitcoin address.

**Parameters:**
- `address` (required): Mainnet Bitcoin address
- `amountSats` (required): Amount in satoshis
- `confirmationNonce`: Human-relayed confirmation code. Always required to send; omit on the first call to request one.
- `intentId`: Optional idempotency scope. Omit for normal use. Supply a new value only when you intentionally need to pay the same address the same amount again; a repeat with the same address, amount, and `intentId` is reported as status, never re-sent.

A repeat of a send that is already submitted, pending, settled, or unknown returns `errorCode: "ALREADY_SUBMITTED"` with the recorded status before any confirmation code is requested or consumed. A send whose outcome could not be confirmed returns `errorCode: "OUTCOME_UNKNOWN"` and keeps its budget reserved.

### create_l402_challenge (Agentic Commerce)

Create an L402 payment challenge to charge another agent or user for accessing a resource. Returns a Lightning invoice and macaroon that the payer must pay before you grant access.

**Requires:** `LIGHTNING_ENABLE_API_KEY` with an Agentic Commerce subscription ($49/mo).

**Parameters:**
- `resource` (required): Resource identifier — URL, service name, or description of what you're charging for
- `priceSats` (required): Price in satoshis to charge
- `description`: Description shown on the Lightning invoice

**Returns:**
- `challenge.invoice`: BOLT11 Lightning invoice for the payer
- `challenge.macaroon`: Base64-encoded macaroon
- `challenge.paymentHash`: Payment hash for tracking
- `challenge.expiresAt`: Invoice expiration time
- `instructions`: Instructions for the payer and verification steps

### verify_l402_payment (Agentic Commerce)

Verify an L402 token (macaroon + preimage) to confirm payment was made. Use this after receiving an L402 token from a payer to validate they paid before granting access.

**Requires:** `LIGHTNING_ENABLE_API_KEY` with an Agentic Commerce subscription ($49/mo).

**Parameters:**
- `macaroon` (required): Base64-encoded macaroon from the L402 token
- `preimage` (required): Hex-encoded preimage (proof of payment)

**Returns:**
- `valid`: Boolean — whether the payment is verified
- `resource`: The resource identifier the payment was for

See [AI Spending Security](https://docs.lightningenable.com/products/l402-microtransactions/ai-spending-security) for full security guidance.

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

## Usage Examples

### Paying a Lightning Invoice

```
You: Pay this Lightning invoice: lnbc100n1p3...

Claude: I'll pay that invoice for you.
[Calls pay_invoice with invoice="lnbc100n1p3..."]

Payment successful! Here's the preimage as proof of payment: abc123...
```

### L402 API Access

```
You: Use access_l402_resource to fetch data from https://api.paywall.example.com/data

Claude: I'll fetch that URL with L402 payment support.
[Calls access_l402_resource with url="https://api.paywall.example.com/data"]

The request required a payment of 50 sats which was automatically paid.
Here's the response: ...
```

### Selling a Service (L402 Producer Flow)

With the producer tools, your agent can charge other agents for services — making it a full commerce participant that can both buy and sell.

```
Agent B: I need weather data for New York.

Agent A (seller): I'll create a payment challenge for that.
[Calls create_l402_challenge with resource="weather/new-york", priceSats=10, description="NYC weather data"]

Here's your invoice — pay 10 sats to get the data:
  Invoice: lnbc100n1p3...
  Macaroon: AgELbGl...

Agent B: [Pays the invoice using pay_invoice or pay_l402_challenge, gets preimage]
Here's my L402 token: AgELbGl...:abc123def...

Agent A: Let me verify that payment.
[Calls verify_l402_payment with macaroon="AgELbGl...", preimage="abc123def..."]

Payment verified! Here's your weather data: Temperature: 72°F, Humidity: 45%...
```

This enables agent-to-agent commerce: any agent with an Agentic Commerce subscription can create paywalls, and any agent with a Lightning wallet can pay them.

### Setting Budget Limits

If `config.json` becomes unreadable after startup (for example, half-written or not valid JSON) and the server reloads it, the limits, session settings and confirmation timeout loaded before are kept, and one warning naming the file (never its contents) is written to stderr each time. A config file removed after startup is treated the same way, and no default file is created. Wallet credentials, the Lightning Enable API key and the confirmation channel are read once at startup and aren't affected by a reload.

```
You: Configure the budget to allow max 500 sats per request and 5000 sats total

Claude: I'll configure those budget limits.
[Calls configure_budget with perRequest=500, perSession=5000]

Budget configured:
- Max per request: 500 sats
- Max per session: 5000 sats
- Currently spent: 0 sats
```

## Security Considerations

1. **Protect your wallet credentials**: NWC strings, API keys, and macaroons grant access to your wallet
2. **Set appropriate budget limits**: Start with low limits and increase as needed. Above the auto-approve threshold a payment needs a confirmation code from the operator, and the first payment of each server session always needs one, whatever the amount, unless `session.requireApprovalForFirstPayment` is `false`; the result's `confirmationReason` (`first_payment` or `above_threshold`) says which rule applied
3. **Review payment history**: Check what payments are being made
4. **Use a dedicated wallet**: Never use your main wallet or business funds for AI agents

## Troubleshooting

### "No wallet configured"
Set one of: `STRIKE_API_KEY`, `LND_REST_HOST` + `LND_MACAROON_HEX`, `NWC_CONNECTION_STRING`, or `OPENNODE_API_KEY`.

### "Budget check failed"
The requested payment exceeds your configured limits. Use `configure_budget` or `get_budget_status` to check.

### "Payment failed"
Check:
- Wallet has sufficient balance
- Invoice hasn't expired
- Wallet connection is working

### "L402 payment succeeded but access failed"
Your wallet doesn't return preimage. Switch to LND, Strike, CoinOS, or CLINK.

## Development

### Building from source

```bash
cd lightning-enable-mcp/dotnet
dotnet build src/LightningEnable.Mcp
```

### Dependencies

On `net8.0` and `net9.0` the package references `System.Text.Json` 10.0.16 directly, the lowest version with the fixes for GHSA-jhxf-6qff-p2jg and GHSA-mr7c-36pq-2g89 (NU1903): `Microsoft.Extensions.Hosting` and `ModelContextProtocol` otherwise bring in 10.0.1. `net10.0` uses the copy in the shared framework.

### Running tests

```bash
dotnet test tests/LightningEnable.Mcp.Tests
```

### Publishing

```bash
cd dotnet/src/LightningEnable.Mcp
# Clear any prior packed artifacts BEFORE packing, so the wildcard push
# below targets only this build's output. `dotnet pack -o` writes the new
# .nupkg in but does NOT clear pre-existing files — the rm step is what
# makes the push deterministic.
rm -f ./artifacts/*.nupkg
dotnet pack -c Release -o ./artifacts
dotnet nuget push ./artifacts/LightningEnable.Mcp.*.nupkg --source nuget.org
```

## Support

If something's broken or not working, email support@lightningenable.com — a real person reads it. For general questions, join the Discord: https://discord.gg/rX7NxHY8vx.
Bug reports and feature requests: open an issue on this repo.

To support this project, you can tip any amount at [lightningenable.com/#support](https://www.lightningenable.com/#support). Tipping is optional, and nothing in the server depends on it.
If you ask, your agent can pay the L402 tip endpoint `https://www.lightningenable.com/api/tip?sats=N` (21 to 1,000,000 sats) with `access_l402_resource` under your normal budget and confirmation rules. The server never suggests a tip on its own.

## License

MIT License - see [LICENSE](../../LICENSE) for details.

## Related Projects

- [L402-Requests (Python)](https://github.com/refined-element/l402-requests) - Auto-paying L402 HTTP client for Python
- [L402-Requests (.NET)](https://github.com/refined-element/l402-dotnet) - Auto-paying L402 HTTP client for .NET
- [Lightning Enable API](https://api.lightningenable.com) - L402-protected API server
- [Lightning Enable Store](https://store.lightningenable.com) - Live L402 commerce demo
- [Lightning Enable Docs](https://docs.lightningenable.com) - Full documentation
- [Model Context Protocol](https://github.com/modelcontextprotocol) - MCP specification
- [Nostr Wallet Connect](https://github.com/nostr-protocol/nips/blob/master/47.md) - NIP-47 specification
