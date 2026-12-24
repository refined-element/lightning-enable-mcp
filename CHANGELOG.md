# Changelog

All notable changes to the Lightning Enable MCP server are documented here.
Versions apply to both ports (NuGet: `LightningEnable.Mcp`, PyPI: `lightning-enable-mcp`).

## [Unreleased]

## [2.7.1] - 2026-12-24

### Fixed

- **A confirmation demanded by the first-payment rule now says so (both ports, #154).** With the
  default configuration (`session.requireApprovalForFirstPayment: true`) the first payment of a
  server session needs a confirmation code whatever the amount, but the tool result and the console
  line said the payment was "above the auto-approve threshold" and printed a payment under one cent
  as "$0.00". The budget check now reports why a code is needed, and `pay_invoice`,
  `pay_l402_challenge`, `access_l402_resource`, `create_lightning_enable_account`,
  `renew_lightning_enable_subscription` (and Python's `settle_agent_service`) word the message and
  the console line from it: "... is the first payment of this session, which always needs
  confirmation (session.requireApprovalForFirstPayment)", or "... is above the auto-approve
  threshold". Their `requiresConfirmation` results carry a new field, `confirmationReason`
  (`first_payment` or `above_threshold`), which `l402_producer(action="sell_url")` and
  `test_l402_payment` pass through. In these messages an amount under one cent reads "under $0.01";
  numeric fields such as `maxUsd` are unchanged. When a confirmation is required has not changed.

## [2.7.0] - 2026-12-24

### Changed (breaking for anything that read `apiKey`)

- **The new merchant API key is no longer returned in any tool result.** `create_lightning_enable_account`
  and `l402_producer(action="sell_url")` save the key on the machine running the MCP server and report
  where it went. The key is not returned in tool results, and the Python server redacts it from its own
  log records on these paths (the .NET port writes no log records on these paths). This is transcript
  hygiene, not a sandbox: an agent that can read files on the server's machine can still open the key
  file. The `apiKey` field is removed from every result on every path (success, replay,
  already-claimed, key-not-saved).
  - **New field `apiKeyStorage`:** `{ written, location, path, active, host, error }`. `location` is
    `config` (the `lightningEnableApiKey` slot in `~/.lightning-enable/config.json`), `key_file` or
    `none`; `path` is absolute on the MCP server's machine (`host: "mcp_server"`), or `null` when nothing
    was written; `written` is true only after the file was written owner-only and read back; `active`
    says whether the server will use the key after a restart. `sell_url` adds `replacedRotatedKey`.
    Signup keeps `config { written, path, key }` (`key` is the field name, never the value).
  - **Where the key goes:** the config slot when it is empty or already holds the same key; otherwise
    its own owner-only file beside the config, `account-<merchantId>.key` (signup) or
    `claim-<proxyId>.key` (sell_url). The id is lowercased, every character outside `a-z0-9-` becomes
    `-`, and it is cut to 64 characters; with no id the name is `account-unknown-<random>.key` or
    `claim-unknown-<random>.key`. A key file that already holds a different key is never replaced: the
    new key goes to the same name with a random suffix (`claim-<proxyId>-<random>.key`). A
    `LIGHTNING_ENABLE_API_KEY` in the environment counts as another account's key. A different key is
    never overwritten. **Signup used to overwrite the config's key; it no longer does.** When the
    config slot is free (or holds the same key) but `config.json` cannot be updated (unparseable,
    read-only, or its lock not acquired in time), the key goes to the key file and the note says the
    config could not be updated and why, and the signup `message` says the same ("This server keeps
    using the API key it already has" only when the slot really holds a different key);
    "Another API key is already configured" is said only when the slot really holds a different key. A rotated `sell_url` key replaces this claim's own earlier key
    where it was stored, in the config slot or in this claim's own key file, only while that place
    still holds the old key (recognised by its fingerprint); `replacedRotatedKey` is then true.
  - **`active`, the same rule in both ports:** true when the server will use the stored key after a
    restart. With `LIGHTNING_ENABLE_API_KEY` set, only when it equals the stored key (in the config slot
    or a key file). Without it, only for the config slot while it still holds that key. For a claim
    stored before fingerprints were recorded, a config-slot key is active unless a different
    environment key is set.
  - **Migration:** a script or agent that used `result.apiKey` gets no key from the result any more.
    `apiKeyStorage.path` and `apiKeyStorage.active` say where the key was saved and whether the server
    will use it; a person who needs the key itself opens that file on the MCP server's machine, and
    `apiKeyNote` does not tell the agent to read it. The `sell_url` `verification.token` is unchanged.
- **Storage preflight before paying (both tools).** Before any invoice is minted or paid, the tools refuse
  with `storage_not_durable` when `LIGHTNING_ENABLE_CONTAINER=1` or `LIGHTNING_ENABLE_HOSTED=1` is set
  without `LIGHTNING_ENABLE_PERSISTENT_STORAGE=1`, and with `storage_not_writable` when a probe file
  cannot be created in the config directory. Both carry `stage: "preflight"`, `paid: false`,
  `retryable: true` and a `message`. The `sell_url` quote and an already-claimed claim are never
  refused. **A saved paid state (a paid `sell_url` claim or a paid signup) is never refused for
  `storage_not_durable`: it finishes. It is refused, and its token is not sent, when the config
  directory (or the claim or signup state directory) cannot be written:** `storage_not_writable` with
  `paid: true`, `paidThisCall: false`, `retryable: true` and the retryable recovery block, because
  the key the server would issue could not be stored. The state stays paid, so calling again with
  the same arguments once the directory is writable finishes it without paying again (both ports). **The Docker image now sets `LIGHTNING_ENABLE_CONTAINER=1`**:
  `docker-compose.yml` sets `LIGHTNING_ENABLE_PERSISTENT_STORAGE=1` with its named volume, and a
  `docker run` needs `-v lightning-enable-config:/home/mcpuser/.lightning-enable -e
  LIGHTNING_ENABLE_PERSISTENT_STORAGE=1` to create an account.
- **Key not saved after payment.** `sell_url`: `success: false`, `error: "api_key_not_saved"`,
  `stage: "key_storage"`, `paid: true`, `accountCreated: true`, `retryable: true`, `keyRecovery`; the claim
  stays paid, and calling again with the same arguments replays it without paying and stores the rotated
  key. **That retry works only for a limited time:** until the token deadline the server states with
  the challenge, so fix the location and call again promptly. When the 402 carries `tokenExpiresAt`,
  the claim state saves it (new optional field `tokenExpiresAt`, same name in both ports) and
  `keyRecovery.tokenExpiresAt`, `keyRecovery.retryDeadlineNote` and every retry promise name that time.
  From a server that does not send it, `keyRecovery.tokenExpiresAt` is `null` (it used to carry the
  invoice's expiry, which is never the token's deadline) and the wording is "only for a limited time
  after the challenge (about an hour on current servers)", with no timestamp. Signup (which tries the
  fallback file first): the same fields with `retryable: false` and
  `recovery { method: "dashboard", dashboardUrl, instructions }` (sign in with the signup email,
  Settings, regenerate the key). Do not pay again.
- **Paid `sell_url` claims: no open-ended retry, and a route once the token is gone.** Every retry
  block of a paid claim (`api_key_not_saved`, `sell_url_failed` and other retryable phase-2 failures
  with `paid: true`) carries the same `retryDeadlineNote`
  (the server's `tokenExpiresAt` when the 402 stated it, else the limited-time wording; it names the
  time the challenge arrived, which the claim state now records as `challengedAt`, when known). The claim stays `paid` after that refusal:
  each later call replays once and gets the same answer. A claim in phase `paid` whose replay the server refuses
  with `invalid_l402_token` no longer answers "a new claim is a new payment": it keeps `paid: true`,
  `retryable: false` and the server's `error`, says the paid token is no longer accepted so the key
  cannot be re-issued through this tool, and adds `recovery { method, dashboardUrl?, paymentHash,
  instructions }`: `dashboard` (sign in with the claim's recovery email, Settings, regenerate the API
  key) when the claim had `recovery_email`, else `support` (write to support@lightningenable.com with the
  payment hash). Do not pay again and do not start a new claim for the same URL. An
  `invalid_l402_token` before payment is unchanged.
- **Parity details (both ports):** `apiKeyStorage.active` is true when `LIGHTNING_ENABLE_API_KEY`
  equals the stored key (only a different value makes it false); `config.json.lock` is removed on
  release only while it still holds this process's own token; a signup answer without a merchant id
  stores its key in `account-unknown-<random>.key`; the `sell_url` redeemed marker keeps the key's
  SHA-256 so an already-claimed answer can report `active`; both preflight refusals carry `directory`
  and `host: "mcp_server"`.
- **One claim at a time, across processes (`sell_url`).** The whole resume, pay, redeem and store
  sequence of one claim runs under a lock file beside its state file, `claim/sell-<hash>.json.lock`
  (same protocol as `config.json.lock`; 10 s to acquire, taken over after 600 s stale). The holder
  refreshes the lock file every 60 seconds while it works, so a long payment is never taken over; a
  lock left by a stopped process expires after ten minutes. Two MCP server processes sharing one
  config directory no longer both replay a paid claim (each replay rotated the key, which could leave a
  dead key stored). A call that cannot get the lock in time answers `claim_busy` (`stage:
  "claim_lock"`, `retryable: true`, `paid: "unknown"`, `paidThisCall: false`, `message`; no lock file
  path) and requests and pays nothing. A lock file that cannot be created at all (a directory in its
  place included, answered at once: it never expires) answers by the saved
  claim: an already-claimed claim answers as such, no saved state answers `storage_not_writable`, and
  anything else answers `claim_lock_failed` (`stage: "claim_lock"`, `retryable: true`, `paidThisCall:
  false`, `paid` true, false or `"unknown"` from the saved state, and the paid-claim recovery block
  when paid).
- **A key the server returned is never discarded (`sell_url`).** The key is written before anything
  else that can fail after the 200. If the claim state cannot be marked finished afterwards, the result
  is still a success that reports where the key was stored, with a `stateNote` saying not to call
  `sell_url` again for that claim unless the stored key is lost (a replay may rotate the key).
- **One claim-state format for both ports (`sell_url`).** In the claim state file, `keyLocation`,
  `keyPath` and `keySha256` describe only the last key actually written for the claim, never a plan or
  a failed write. `pendingKeySha256` is written before each key write and cleared once the write is
  recorded, so a run that stops between the write and the state save leaves a key the claim still
  recognises: on a replay, a key matching `keySha256` or `pendingKeySha256` (in the config slot or the
  claim's own key file) is this claim's own and is replaced by the rotated key, never any other key.
  The claim's own key file is the one `keyLocation`/`keyPath` record, or, for a key a stopped run was
  writing, the default `claim-<proxyId>.key` only (a suffixed file holding a pending key is not
  recognised; the rotated key then gets a new file and nothing is replaced). A state with neither
  `keySha256` nor `pendingKeySha256` (written by 2.6.1 or earlier, whose `keyLocation` was a plan)
  authorizes replacing nothing: a rotated key goes to the claim's key file, with a note saying the
  earlier key could not be recognised. (Before this, such a state let a rotated key overwrite whatever
  key the config slot held by then, another account's included.) No other key-tracking fields are
  written, and a save keeps all four. A claim started by one port can be resumed by the other.
- **A replay without a key after this claim's key was stored (`sell_url`)** is a success that reports
  the stored key (`written: true`, its location, path and `active`) when the state has `keySha256`,
  it matches what is on disk and no `pendingKeySha256` is recorded, with a note that it was stored
  earlier. Otherwise the answer is `api_key_not_returned`.
- **`api_key_not_returned` (both tools).** `sell_url`: a 200 for a claim sent without an API key that
  carries no `apiKey`, when no key was stored for the claim before, is no longer a success: `success:
  false`, `error: "api_key_not_returned"`, `stage: "key_storage"`, `paid: true`, `accountCreated: true`,
  `retryable: false`, `phase: "paid"`, and `recovery { method, dashboardUrl?, paymentHash, instructions }`
  (dashboard with the claim's recovery email, else support); no top-level `paymentHash`. The claim stays
  `paid` with its token. It no longer says the claim was made with an existing account's key, which this
  tool never sends. Signup: a paid activation answered 2xx without a key is the same error with `paid:
  true`, `retryable: false`, `phase: "paid"`, `apiKeyStorage` (`written: false`, `location: "none"`), a
  dashboard `recovery` with the paid invoice's payment hash, and a `warning` not to run the tool
  again.
- **Paid phase-2 failures no longer say "Nothing was invoiced".** After payment, a transient failure
  says the payment was made, not to pay again, and to call again promptly. Recovery text no longer
  says what the saved claim state holds: it says the saved state lets the tool finish the paid claim,
  and not to open, edit or share it.
- **`recoveryWarning`** on the `sell_url` quote and success when the claim has neither
  `recovery_email` nor `recovery_nostr_pubkey`: the stored file is then the account's only copy of its
  credential. `recoveryEmailWarning` is unchanged.
- **Wallet guidance no longer asks a person to paste an NWC connection string in chat.** The preferred
  route is `setup_wallet(action="connect")`; the manual route is the person setting
  `NWC_CONNECTION_STRING` in the server's configuration themselves. The `nwc_connection_string`
  arguments of `setup_wallet` and `configure_receive` still work, described as direct configuration that
  an agent never asks a person for. `configure_receive` refusals now point at secret-free routes
  (reuse the server's own NWC wallet, `sell_url` with a Lightning Address, or the dashboard).

- **`create_lightning_enable_account` pays through the standard L402 challenge path (both ports).**
  The activation invoice goes through the same budget check, auto-approve threshold, out-of-band
  confirmation (`requiresConfirmation`, then the same arguments plus `confirmation_nonce` /
  `confirmationNonce`), spend reservation and payment receipts as `pay_l402_challenge`.
- **`paidThisCall` on every signup answer (both ports).** `true` only when this call's wallet payment
  succeeded; `"unknown"` when this call asked the wallet and the outcome is not proven; `false`
  otherwise (nothing paid, or the payment was made by an earlier call). `paid` says whether the fee
  for this email is paid at all.
- **`create_lightning_enable_account` keeps a pending-payment record (`signupState`).** A crash or a
  lost response after the activation invoice was paid used to make the natural re-run pay a second fee
  and get 409 `merchant_exists`. The signup now keeps one owner-only file per API URL and email,
  `signup/signup-<hash>.json` beside the config (hash: first 16 hex of SHA-256 over the API base URL,
  no trailing slash, scheme and host lower-cased, `|`, the trimmed lower-cased email), written through
  the one credential writer and never returned. Its phase only moves forward: `challenge` (invoice and
  macaroon saved before any payment; a later call reuses an unexpired invoice), `paying` (written just
  before the wallet is asked), `paid` (preimage saved before the retry request), `done` (key stored, or
  the server answered that the account exists; invoice, macaroon and preimage removed). A later call
  for `paid` retries with the saved token and pays nothing; for `paying` see "Never paid twice" below;
  for `done` it answers `already_activated` with `apiKeyStorage` for the stored
  key and sends nothing. The paid retry answers (stage `signup_retry`): 2xx with a key stores it
  (phase `done`); 2xx without a key is `api_key_not_returned` (phase stays `paid`); a 2xx that is not
  JSON is `invalid_response` (`retryable: true`); only a 409 whose error code is `merchant_exists`
  finishes a signup: `success: false`, `paid: true`, `retryable: false`, dashboard recovery, phase
  `done` (a 409 with any other code is `signup_refused` and the phase stays `paid`); 401 is `invalid_l402_token`
  (`retryable: false`; recovery `support` with the payment hash on the call that paid, `dashboard` on
  a resumed paid state, phase stays `paid`); a 429 or 5xx is `signup_incomplete` and a transport
  failure is `network_error` (`retryable: true`, call again with the same email promptly, phase stays
  `paid`); a 3xx is `unexpected_redirect` and any other refusal is `signup_refused` (support recovery,
  the server's own text in `detail`). Every retryable paid answer carries the claim's recovery block
  `recovery {paymentSpent, paymentHash, stateFile, tokenExpiresAt, retryDeadlineNote, instructions}`;
  final ones carry `recovery {method, dashboardUrl (dashboard only), paymentHash, instructions}`. The
  wallet reporting the payment pending or returning no preimage is `payment_unproven` (`paid: true`,
  `paidThisCall: "unknown"`); a wallet failure after the `paying` phase is written is
  `payment_state_unknown` with `paidThisCall: "unknown"` (a resumed `paying` state answers it with
  `paidThisCall: false`). Key storage follows the claim's rules (`pendingKeySha256` before the write,
  `key*` only for a key actually written). One call per API URL and email at a time, across processes
  too: `signup/signup-<hash>.json.lock`, the claim lock's protocol and timings; not acquired in 10
  seconds answers `signup_busy` (`stage: "signup_lock"`, `retryable: true`, `paid: "unknown"`,
  `paidThisCall: false`); a lock that cannot be created is answered from the saved state (`done`:
  `already_activated`; none: the preflight refusal or `storage_not_writable`, stage `preflight`;
  otherwise `signup_lock_failed` with `paid` from the state, `"unknown"` when it cannot be read). An
  unreadable state answers `signup_state_unreadable` (stage `signup_state`, with `stateFile`). A paid
  state is finished even in a container without persistent storage (the key is written and named);
  a directory where nothing can be written still refuses it (`storage_not_writable`, see the storage
  preflight above), so the token stays redeemable once the storage is fixed. A signup whose first
  request never reached the server (`network_error`, stage `signup_request`) says that nothing was
  requested or paid, and gives no advice about a wallet payment that might still settle. Starting over on purpose means a person removes the state file; the tool never
  suggests it for a paid signup. Retry promises in signup results follow the same rule as
  `sell_url`: when the signup 402 carries `tokenExpiresAt`, the state saves it (optional field
  `tokenExpiresAt`, stored as `yyyy-MM-ddTHH:mm:ssZ`; every ISO 8601 UTC form is read) and
  `retryDeadlineNote` names that time; from a server that does not send it, the wording is "only for
  a limited time after the challenge (about an hour on current servers)", with no timestamp. The
  invoice's `expiresAt` is never given as the deadline. Both ports answer every signup scenario in
  the shared reference set with the same error code, stage, member names and value types (`signupState.resultParity`); every answer
  carries `paidThisCall`. Python: the server passes the wallet's operation ledger to the tool.
- **Signup result codes callers will see change (from 2.6.1).** In both ports the `error` member of a
  failed signup used to carry free text (.NET put free text in `error` on every signup failure, with
  `statusCode`); it is now a stable name with the text in `message`, the same in both ports. The
  member renames after payment below name the Python port's 2.6.1 members. Before payment, the `error`
  member used to carry free text; it is now a stable name, with the text in `message`, plus `stage`,
  `statusCode`, `paid: false`, `paidThisCall: false` and `activation {paid: false, amountSats: 0}`:
  no answer to the first request is `network_error` (stage `signup_request`), an HTTP error is
  `signup_rejected` (stage `signup_request`), a 2xx without a key is `signup_no_key` (stage
  `signup_request`), and a wallet or budget refusal before paying is `payment_refused` (stage
  `payment`). After payment: a redirect is `unexpected_redirect` (was free text), a non-JSON 2xx is
  `invalid_response` (was free text), another refusal is `signup_refused` (was the server's code or
  `http_<status>`), the paid-answer stage is `signup_retry` (was `signup`), the HTTP status member is
  `httpStatus` (was `status`), and `retryDeadlineNote` moved from the top level into `recovery`.
  `api_key_not_saved` no longer repeats `planTier`, `subscriptionStatus`, `trialEndsAt` and
  `dashboardUrl` (its `recovery` gained `paymentHash`); the successful `already_activated` no longer
  carries `retryable` (the failing one, with no stored key, carries `retryable: false`).
- **Timestamps are not secrets (both ports, both tools).** A server member whose name matches the sensitive
  pattern but whose value is an ISO 8601 timestamp (`tokenExpiresAt`) is neither registered for
  literal redaction nor dropped from a copied body, so a deadline printed later in the same call is
  no longer turned into the redaction marker. Any other string under such a name is still registered.
- **Server error text gets a glued-key pass (both ports, these two tools only).** Every string that
  `create_lightning_enable_account` or `sell_url` copies from a server ERROR body into a result
  (`detail`, `message`, every member of a copied problem object whatever its name, and the
  server's own `error` code when `sell_url` copies it; a known code is unchanged) is also
  scrubbed for the key shape (43 base64 characters and `=`) with no boundary on either side, and for
  the credential prefixes (`Bearer`, `sk_live_`, `sk_test_`, `shpat_`, `le_live_`, `le_test_`), so
  both ports print the same value. The whole body is scrubbed first and only then cut to length. Success
  bodies, other tools' error text, the verification block, file paths, ids and hashes do not get
  this pass.
- **No new invoice for a signup or claim whose payment may be in flight (both ports).** A signup or
  claim in phase `paying` is never deleted, replaced, treated as expired or stepped back, and no new
  invoice is requested for it. In order, a later call: (1) asks the wallet about the payment hash
  when the wallet can answer (LND only, in both ports, through its payment-tracking route with the
  hash as padded base64url, connecting included in a 10-second bound): a settled payment whose
  preimage hashes to the payment hash moves the state to `paid`; a failed payment, one the node
  never sent, or a wallet that cannot answer (Strike, OpenNode, NWC, an LND node without the route)
  falls back to (2); anything else is `payment_state_unknown`; (2) re-reads the operation ledger
  from disk (the file first; this process's own record only when the file has none) and submits THE SAME saved invoice again only when that read
  succeeds, finds no record of it, and the invoice has not expired. A missing ledger file, or a torn
  last line (no newline after it: the `submitted` line is written before the wallet is called, so a
  torn line means the wallet was never asked), is no record; a complete line that names this
  payment but cannot be read as a record, or any other read failure (another process holding the
  file without sharing, permissions), is `payment_state_unknown`; a complete unreadable line naming
  another payment is skipped; (3) only when
  it is about to pay or to redeem, checks storage (a settled payment about to be redeemed needs a
  writable directory, not persistent storage). A call that will neither pay nor redeem never
  answers a storage refusal. Python: with no wallet configured, a `paying` state answers
  `payment_state_unknown`, not "no wallet" (.NET answers "no wallet" when the ledger would allow
  paying the saved invoice). A resumed `paying` state refused by the budget before the
  wallet is asked answers `payment_refused` (`paid: false`, `retryable: true`; the next call pays
  the same saved invoice). A client that cannot be told to pay the saved invoice never pays for a
  `paying` state. `payment_state_unknown` and `payment_unproven` are final answers
  (`retryable: false`) whose recovery is `{method: "support", paymentHash, instructions}`: check the
  wallet's payment history for the hash and contact support; calling again requests no new invoice,
  and finishes only if the payment can be confirmed. They carry no retry block or
  `retryDeadlineNote` (with no preimage saved, a retry cannot redeem). The limit: deleting the
  operation ledger file removes this protection, and a `paying` state would then submit its same
  saved invoice once more. A settled invoice cannot be paid twice (the receiving node refuses it),
  so this cannot cost a second fee.
- **The operation ledger fails closed (both ports).** Reading: before an invoice or on-chain send
  is handed to the wallet, the ledger is read from disk (another server process may have paid it),
  and a ledger that cannot be read (by the rule above) stops the payment: the wallet is not asked.
  Writing: the `submitted` record is appended and flushed to disk before the wallet is asked; when
  that append fails the wallet is not called. In `create_lightning_enable_account` and `sell_url`,
  a refusal before the wallet on a call that moved the signup or claim from `challenge` to
  `paying` (a failed append, an unreadable ledger, the budget) puts it back to `challenge` and
  answers `payment_refused` (`paid: false`, `paidThisCall: false`, `retryable: true`, and
  `ledgerFile` for a ledger failure; the claim's `payment_refused` is retryable like the
  signup's), with a hint that the saved invoice is reused while it is valid and replaced after
  it expires (the wallet never saw it); the ledger is not consulted for that answer. A call that resumed a `paying` state
  keeps it `paying`: a failed append or a budget refusal is `payment_refused`, and an unreadable
  ledger is `payment_state_unknown`. `pay_invoice`, `pay_l402_challenge` and `send_onchain` answer an error
  with `errorCode: "LEDGER_WRITE_FAILED"` or `"LEDGER_UNREADABLE"` (Python also sends `reason`,
  `paidThisCall: false`, `retryable: true` and `ledgerFile`) and release the budget reservation;
  tools that pay through the L402 client (`access_l402_resource`, the renewal) answer their unpaid
  failure with a message saying nothing was paid. Appends are atomic across processes of either
  port: each line is one write at the end of the file by the system (Windows: a handle with append
  access only; POSIX: `O_APPEND`), flushed to disk. Rotation is serialized across processes by
  `operations.jsonl.lock` (waited for up to 2 seconds; a busy lock skips rotation this time and the append goes ahead; the
  size is checked again under the lock), moves the file over the previous generation in one step
  and never deletes it first; a failed rotation keeps both generations. Readers read the live file
  first, then `.1`, and read again when a rotation moved the live file during the read (at most 5
  reads; still changing is unreadable); a reader does not block a rotation. A complete line
  naming the payment whose state is unknown, empty or not a string is unreadable, never "no
  record".
- **Stale-lock takeover guard (both ports).** A lock file (`config.json.lock`, the signup and
  claim locks, `operations.jsonl.lock`) judged stale is taken over only by the process that
  creates `{lock}.takeover` exclusively. Under that guard it judges again (still stale by its
  modification time, still the exact bytes it read), then renames the lock away, compares the
  renamed bytes and deletes it. Before, a delayed taker could rename a fresh lock another taker
  had just created, and a third waiter could get in, so two holders were inside. The guard is
  released only while it holds the taker's own bytes; a guard older than 10 seconds is removed
  the same way (renamed, compared, put back if it changed), and that attempt does not take the
  lock.
- **`payment_state_unknown` at the payment step says why, in fixed words (both ports, both
  tools).** Its `detail` is one fixed sentence per cause, never text from the wallet, the server or
  an exception: the wallet lookup was unclear; this call's payment had no clear outcome; the ledger
  records the saved invoice as submitted; the ledger could not be read; no ledger is available; the
  saved invoice has expired; or the call stopped unexpectedly at the payment step. The claim's
  answer now carries `paidThisCall` like the signup's: `"unknown"` only on the call that handed the
  invoice to the wallet, `false` on every other call (Python: `"unknown"` after an unexpected stop
  in the signup, where it cannot tell). A paid claim refused with `invalid_l402_token` carries
  `redeemAttempts` like the other phase-2 answers.
- **`retryable` means a same-argument call can make progress (both tools).** It is true exactly when
  calling again with the same arguments can move the signup or claim forward, and the recovery block
  always matches it: the retry block (`paymentSpent`, `stateFile`, `retryDeadlineNote`, ...) with
  `retryable: true`, the final block `{method, paymentHash, instructions}` (plus `dashboardUrl` for the
  dashboard method only) with `retryable: false`. `sell_url_failed` after the preimage was saved is now
  retryable; a paid `invalid_lightning_address` or `invalid_target_url` (which a retry re-checks) is
  retryable; `merchant_exists` after payment carries the final support block.
- **The signup finishes from what is on disk (both ports).** A paid state whose recorded key
  (`keySha256`, or the `pendingKeySha256` of a write that may have finished) is found in the config
  slot or the recorded key file is finished locally before any request: the state becomes `done` and
  the answer is `already_activated` with that storage. A 409 `merchant_exists` with such a key on disk
  answers the same. `already_activated` reports a stored key only when it is at the recorded path now.
  A 2xx with a key that could not be stored still finishes the signup (`done`). A `done` state never
  keeps `pendingKeySha256`.
- **Proof of payment that could not be saved (both ports).** The retry is still sent with the token
  held in memory. If the answer would have asked for a retry, it becomes `payment_state_unknown`
  (final, support recovery) with a `stateNote`: a later call cannot resume from the file and pays
  nothing.
- **The signup state file name is ASCII-normalized (both ports).** Only space, tab, CR and LF are
  trimmed and only A-Z is lowercased in the email and the API URL (trailing `/` removed, scheme and
  host lowercased, path kept); `LIGHTNING_ENABLE_API_URL` is trimmed before the placeholder check. A
  name with non-ASCII case or whitespace may hash differently than before.
- **An expired token deadline is worded as expired.** A `tokenExpiresAt` already in the past is
  given as "expired at X", never "until X", in `retryDeadlineNote` and the retry sentences. With no
  stated deadline, the note says "about an hour on current servers, set by the server", and the
  claim note puts the challenge time (whole seconds with `Z`) inside that same parenthesis.
- **Smaller fixes.** The saved macaroon and preimage are redacted as literals as soon as a state is
  loaded or saved (a server echoing them is redacted). A lock heartbeat that fails once is retried on
  the next beat. A timestamp is exempt from secret registration only when it has exactly the
  `YYYY-MM-DDTHH:MM:SS[.fraction](Z|±hh:mm)` shape with ASCII digits. Python: a signup state path
  whose parent is a file is treated as no state on POSIX too. Python: the LND wallet can report on
  an outgoing payment by its hash (used only by the `paying` rule above, in both tools).
- **Wire details.** .NET: a signup's `merchantId` is the server's number, no longer a string. Python:
  a successful signup's `activation.amountSats` is always a number (`0` where it used to be
  `null`).
- **A config file that becomes unreadable after startup no longer loosens anything (both ports).**
  Reloading the configuration (after a wallet is saved) used to fall back to the defaults when
  `config.json` had become unparseable, not an object, or missing, dropping the spending limits loaded
  at startup. A reload now keeps the configuration loaded last (its spending limits, session limits
  and confirmation settings) and logs one warning that names the file, never its contents.
- **State and config objects no longer print secrets (both ports).** .NET: records holding a
  secret no longer print it in their text form (`ToString()`). Python: the `repr()` and `str()` of
  the signup and claim state, the wallet and confirmation settings, the LND, NWC, Strike and
  OpenNode configs, the L402/MPP challenge and token objects and the x402 offer leave out the
  macaroon, preimage, invoice, API key, NWC secret and webhook secret.
- **Python: small parity fixes.** The signup email is trimmed of ASCII whitespace only before it is
  validated and hashed (a trailing no-break space is an invalid email, as in .NET). A key file is
  read with a leading byte order mark removed before its fingerprint is taken.
- **Python 3.10: timestamps read the same as on newer Pythons.** Before 3.11,
  `datetime.fromisoformat` takes only 3 or 6 fractional digits and no `Z`, so on 3.10 a
  timestamp with another fractional length (the server and the .NET port can write 1 to 7) was
  unreadable. A signup or claim then showed no `tokenExpiresAt` (and no "expired at" wording),
  a saved claim invoice of unreadable age was treated as expired and not paid, and an MPP
  challenge was treated as expired and refused. Every timestamp on these paths (the signup and
  claim state, the token deadline, the invoice and MPP challenge expiry, the renewal's saved
  credential) is now parsed by one strict pattern (`YYYY-MM-DDTHH:MM:SS`, any fractional length,
  `Z` or an offset), the same on every supported Python. An MPP `expires` outside that pattern is
  treated as expired (never paid) on every version; an MPP `expires` with no offset is read as UTC.
- **An unconfirmed payment refused for storage no longer promises a free retry (both ports).** When
  a signup or claim whose payment may have been made (no proof of payment saved) is refused by the
  storage check, the answer is the ordinary `storage_not_writable` / `storage_not_durable` refusal
  with `paid: "unknown"`, `paidThisCall: false`, `retryable: true` and no recovery block. Its message
  says the next call asks the wallet (when the wallet can answer) or the operation ledger about the
  payment, never pays it a second time, and finishes only if the payment can be confirmed.

### Security

- **.NET package: System.Text.Json pinned to 10.0.16 on net8.0 and net9.0** for GHSA-jhxf-6qff-p2jg
  and GHSA-mr7c-36pq-2g89. The Python package is not affected.

### Fixed

- **`sell_url` never finalizes a paid claim before its API key is saved.** When the key could not be
  written, the claim used to be marked redeemed anyway, dropping its token, so the result was the key's
  only copy and the claim could not be replayed. The claim now stays `paid` and a retry replays it.
- **One writer for credential files.** The config, the NWC connection, key files and claim state are
  written through one helper: a temp file restricted to the owner while still empty, fsync, atomic
  rename, read-back check. Writes to `config.json` take one cross-process lock (`config.json.lock`,
  10 s to acquire, taken over after 30 s stale). A stale lock is taken over by an atomic rename, so
  only one waiter takes it; every wait checks its deadline and sleeps a short, jittered interval; a
  lock file that cannot be created ends in an error naming the directory instead of waiting forever
  (Python spun forever on Windows). Python: the temporary file is created and restricted before
  `config.json.lock` is taken, so the lock is held only for the read, write and rename (a writer that
  wrote again at once kept other waiters out for seconds), and lock waits and permission changes run
  off the event loop; a call cancelled while a received key is being stored waits for the store and
  the state save to finish before it releases the claim lock. Python: the directories these files go in are created owner-only
  (0700 on POSIX; on Windows a grant to the current user's SID, which file grants now use too instead
  of the `USERNAME` text), and the storage preflight reads its probe file back before trusting the
  directory.
- **`config.json` with a UTF-8 byte-order mark** is read (it was refused or ignored), and is never
  written with one.
- **An unparseable or non-object `config.json` is never replaced.** Saving an NWC connection used to
  overwrite a config that was not a JSON object; it now refuses and says why.
- **No credential in results or logs:** real merchant keys are base64 of 32 bytes with no prefix, which
  the old `le_live_` pattern never matched. On every result built after a payment may have been made,
  both tools now register every string found under a sensitive member name (`apiKey`, `*secret*`,
  `*token*`, `macaroon`, `preimage`, `password`, `credential`) for redaction (values of 12 characters or
  more), drop those members from anything copied from a server error body, scrub every server-derived
  string of anything shaped like a merchant key, and redact before truncating. The scope is the same
  in both ports and has exactly three parts: the issued key and every registered value are removed
  wherever they appear, raw, JSON-escaped (`\u002B`, `\u002F`, `\/`, `\u003D`) or URL-encoded; a
  value with the shape of a merchant key (43 base64 characters and `=`) is removed on the decoded
  text and in its JSON-escaped or URL-encoded form with its padding; sensitive members are dropped
  from copied server error bodies. The shape is matched after any character that is not a base64
  character (after `\` and `%` too, as in a Windows path), and after a JSON escape such as `\u0022`
  in raw text. A registered value is also matched with `\uXXXX` escapes in either hex case for any
  character (ASP.NET writes `\u003C`, `\u0026`, `\u00E9`), and the issued key is also matched
  without its `=` padding. Known limit: a key-shaped value that is not the issued key and is not under
  a sensitive member name is recognised only in those padded forms (not without its `=`), and glued
  to other base64 characters only in server error text (see the glued-key pass). The reverse also holds: any value with exactly a key's shape (43 base64
  characters and `=`), such as a base64 SHA-256 digest, is redacted; no field these tools return on a
  normal path carries one. The verification block gets literal redaction only (the issued key is
  removed from it wherever it appears; the shape pattern is never applied to it). A failed request after payment (the signup's paid retry
  included) keeps its whole response body for this step: the body is parsed and the patterns run on
  the decoded text, and only then is the text cut. Ownership-verification tokens, file paths, proxy
  ids, URLs, payment hashes and invoices are never redacted, and nothing written to a file is passed
  through redaction: the `sell_url` verification token is shown once and stored exactly as issued.
  Python log records are rewritten only when their text carries one of these values.
  `configure_receive` and `setup_wallet` scrub the wallet secret (any letter case, and any `secret=`
  value) before truncating, and `configure_receive` no longer logs the exception's traceback.
  Also: the signup error path no longer echoes `server`, the logged
  exception is scrubbed, every literal key value is redacted from results and log records on these
  paths, and `setup_wallet` no longer repeats a wallet probe error that quotes the connection string.

## [2.6.1] - 2026-12-17

### Fixed

- **`renew_lightning_enable_subscription` keeps a paid credential through a temporary 503 (.NET and
  Python).** When the API answers a paid renewal credential with 503 `renewal_unavailable` (it could
  not read the renewal price) or `renewal_contended`, nothing was credited and the same credential is
  credited at most once on a retry. The tool used to report this as paid-but-failed ("do not re-run,
  contact support"), which left the payment uncredited until support stepped in. It now says
  `retryable: true` with `retryAfterSeconds`, saves the credential owner-only under
  `~/.lightning-enable/renewal/` (named in `credentialFile`), and the next call resends that
  credential to the same URL (no wallet involved, no new invoice, no budget gate) instead of paying
  again. There is still no automatic retry inside a call.
  - On the resend, the credential is removed only when the server credits it or answers an error code
    that means it can never be credited (400 `invalid_authorization`, 409
    `business_plan_contact_support`, 409 `not_eligible`). A 408, 425, 429, 3xx (never followed),
    5xx, unconfirmed 2xx, or transport failure keeps it and stays retryable, honouring `Retry-After`
    (clamped to 1-60 seconds). 409 `stripe_subscription_active`, 403 `account_disabled`, and a
    rejected API key keep it and say what to fix first. 401 `invalid_l402_token` keeps it until it
    expires and is not auto-retryable: the server refused it for now (it may have expired, been
    credited already, or the price owed may have changed since it was paid, in which case the same
    credential can be credited later); calling again resends it without paying, and moving the file
    aside lets you pay a new invoice. A 402 or any other 4xx keeps it and says the answer was
    unexpected or unrecognized.
  - While a saved credential exists the tool never pays: a file that exists but cannot be read or
    parsed stops the call and names the file, a renewal directory that exists but cannot be listed
    (for example, permission denied) stops the call and names the directory, and a save never
    overwrites a file holding a different payment (the new one is written beside it, named by its
    payment hash, and resent in turn).
  - A saved credential lives until its macaroon's `expires` caveat, which is read when it is saved
    and stored in the file as `expiresAt`; when no expiry can be read (including files saved before
    `expiresAt` existed, whose macaroon is read on load), it lives 30 days after saving, the
    server's longest token life. An hour after that it is moved aside to `*.expired` (with the
    payment hash for support) instead of being resent; the next call renews normally. Messages about
    a kept credential say how long it stays usable and how to start over.
  - When a saved credential file cannot be removed (after a credit or a terminal refusal) or moved
    aside (after it expires), the result says the file is still there, names it, and says what the
    next call will do; after a credit it says the renewal was credited and the file must be removed
    by hand.
  - The credential file is created owner-only from the start (0600, directory tightened to 0700 on
    POSIX), through a unique temp file per write; if the restriction cannot be applied, the save
    fails and the old do-not-re-run result is returned.
  - Both ports normalize `LIGHTNING_ENABLE_API_URL` the same way (whitespace and trailing slashes
    trimmed; an unexpanded `${...}` placeholder means production) and compute the same file name.
    Numbers in .NET messages no longer depend on the machine's culture.
  Unpaid 503s that mean "try again shortly" (`renewal_unavailable`, `renewal_contended`,
  `challenge_persist_failed`, `upstream_unavailable`) now also say `retryable: true` and that nothing
  was charged.

## [2.6.0] - 2026-12-16

### Added

- **One-click wallet connection in `setup_wallet` (.NET and Python).** `action="connect"` generates the
  Nostr Wallet Connect client key locally and returns an approval link that carries only the
  public key: an Alby Hub `/apps/new` link (`hubUrl` for a self-hosted hub; `http://` only for
  localhost, `*.local` or a private/link-local IP) or, with `wallet="nwa"`, a Nostr Wallet Auth
  `nostr+walletauth://` URI for mobile wallets such as Alby Go. It requests only the methods this
  server uses (`pay_invoice get_balance get_info make_invoice lookup_invoice`) with a daily budget
  (`dailyBudgetSats`, default 10,000, sent as msat). `action="status"` (the default; `waitSeconds`
  0-120 to wait) finds the wallet's kind 13194 info event on the relays, accepts it only with a
  valid id and signature, the right `p` tag and a fresh `created_at`, refuses outright when more
  than one wallet answers, proves the connection with the existing probe and saves it with the
  existing config write. `action="cancel"` discards the pending connection; it also expires after
  15 minutes. The secret lives only in memory until it is saved and never appears in a tool result.
  An environment-selected wallet still refuses, as with the paste path. When the server started
  with no wallet or with NWC, the result says no restart is needed (`restartRequired: false`),
  which is checked against a freshly resolved wallet, not assumed. The Python server selects its
  wallet at startup, so it always reports `restartRequired: true`. Python parameter names are
  snake_case (`hub_url`, `relay_url`, `daily_budget_sats`, `wait_seconds`). `setup_wallet` is now
  annotated as non-idempotent and open-world (connect and status talk to Nostr relays).
  The connected result includes the wallet's `walletPubkey` and a `confirmWithUser` instruction:
  any key that sees the approval link's public key could answer first, so the agent confirms the
  wallet name and balance with the user. Connect is refused while `NWC_CONNECTION_STRING` is set
  in the environment (it would shadow the saved connection), and a cancel or new connect during an
  in-flight status check saves nothing.

### Changed

- **`setup_wallet` recommends one-click connect.** The no-wallet report lists it first; pasting a
  connection string (`nwcConnectionString`) is now the fallback for wallets without connect links,
  and its results carry a `security` note that the string passed through the chat (the former
  storage note moved to `storage`). A pasted string combined with `action="connect"` or `"cancel"`
  is refused.

### Fixed

- **`get_balance` no longer reports 0 sats limits before the first payment when the limits
  are set in USD, both ports ([#142](https://github.com/refined-element/lightning-enable-mcp/issues/142)).**
  The `session` block's `maxPerRequestSats`, `maxPerSessionSats` and `remainingBudgetSats`
  were read from a USD-to-sats cache that only a payment fills, so a fresh session showed 0
  (.NET) or omitted the caps (Python), which reads as "no budget". They are now computed when
  `get_balance` runs, as the strictest of the USD limit (converted at the current BTC price),
  the sats limit and any `budget action=tighten` cap, with a bounded (5 s) price lookup;
  `remainingBudgetSats` is that session cap minus settled spend and in-flight reservations,
  so it equals the largest payment the budget gate will reserve. If
  the price is unavailable, or no limit is configured, the field is `null` and the new
  `satsEquivalentNote` says why; it is never 0 for an unknown limit, and a price failure
  never fails `get_balance`. Added fields (existing names unchanged): `currency`,
  `maxPerPaymentUsd`, `maxPerSessionUsd`, `spentUsd`, `remainingSessionUsd`,
  `satsEquivalentNote`; the Python `session` block also gains `maxPerRequestSats` and
  `maxPerSessionSats`, which .NET already had. Reporting only: enforcement is unchanged, and
  `get_balance` does not prime the budget gate's price cache.

## [2.5.0] - 2026-12-05

### Added

- **x402 over Lightning in `access_l402_resource`, both ports.** A 402 that carries no usable
  L402 or MPP challenge but offers x402 version 2 `exact` on `lnbtc` (mainnet) in a
  `PAYMENT-REQUIRED` header is now paid in the same tool call. No new tool, no new argument.
  Before paying, the client runs every check in the spec's Client Payment Construction section:
  strict BOLT11 decode, invoice signed by `payTo` (the `n` field or key recovery), amount equal
  to the quoted millisatoshis, currency prefix, expiry equal to `maxTimeoutSeconds`, creation
  time and expiry against the clock (60-second skew), and the `http:1` request binding: the
  invoice's description hash and `extra.requestHash` must both equal the SHA-256 of the RFC 8785
  (JCS) binding object the client builds from the request it sends. The payment uses the same
  budget, confirmation, reservation, receipt and history path as an L402 payment of the same
  size, with the msat amount rounded up to whole sats; OpenNode is refused before paying. The
  request is replayed with `PAYMENT-SIGNATURE`; the result adds `protocol: "x402"`, `scheme`,
  `network` and the parsed `PAYMENT-RESPONSE`. A failed paid retry reports the settled payment
  and returns the `PAYMENT-SIGNATURE` value so the agent can retry without paying again. L402
  and MPP endpoints, including ones that also offer x402, behave exactly as before. Testnet,
  `mcp:1` bindings and the manual `pay_l402_challenge` tool are not supported for x402. Both
  ports run the spec's shared vectors (`shared/x402-exact-lnbtc-vectors.json`).
  Also refused before paying: a binding that names `cookie` or a transport-managed header
  (`connection`, `transfer-encoding`, ...), whose value on the paid retry the client cannot
  guarantee (including tracing headers such as `traceparent`), and a non-ASCII request URL
  (use the punycode host). `accepted` echoes the seller's original JSON text in both ports. Once
  the wallet reports a
  payment, no outcome (hostile `PAYMENT-RESPONSE`, body-read failure, recorder failure) reads
  as unpaid.

### Fixed

- **A paid result never becomes an error over display-only steps, both ports.** A BTC price
  outage after payment no longer turns `access_l402_resource`, `pay_l402_challenge` or
  `pay_invoice` into `success: false` (in .NET `pay_invoice` it also released the committed
  reservation); the USD figure is omitted instead. Python likewise ignores a failure to read
  session totals or write the success history entry after payment.
- **NWC: automatic NIP-04 / NIP-44 v2 fallback, both ports.** With `NWC_ENCRYPTION` unset
  (auto), a read-only request that gets no reply under the advertised scheme is retried once
  under the other, and the scheme the wallet answers is kept for the session. This fixes
  wallets whose INFO event advertises one scheme but answer only the other. `pay_invoice` is
  never sent under two schemes: if no scheme is verified yet, a read-only `get_info` finds it
  first, and the payment goes out once. If the wallet stops answering a scheme it answered
  earlier, the payment is not retried, and the error says it may still settle.
- **NWC: no-response errors say what they mean.** If neither scheme gets a reply, the error
  says this is not an encryption mismatch and that the wallet is offline or the connection
  was revoked. It no longer suggests changing `NWC_ENCRYPTION`. A pinned scheme that gets no
  reply says to unset the pin.

## [2.4.0] - 2026-11-14

### Added

- **Client-signed provider reviews on `agent_services`, both ports (#133).** Three new actions
  that need no API key and no wallet:
  - `review` signs a kind 38403 event with a `["v","2"]` version tag using this installation's
    own reviewer key and publishes it straight to the relay (`AGENT_RELAY_URL`, default
    `wss://agents.lightningenable.com`). Subject `["p", pubkey]` or, for a seller without one,
    `["u", normalized URL]`; receipt reference `["receipt", payment_hash, request_sha256,
    response_sha256]` (never a preimage); one `["mech", check, "1"|"0"]` per mechanical check
    (`responded`, `on_time`, `well_formed`, `price_honored`); optional
    `["judged","quality","1".."5"]`. Aligned with the NostrWolfe ASA NIP
    draft: the NIP's `L`/`l` labels, `["p", pubkey, "", "subject"]`, `["e", id, "", "agreement"]`,
    `["proof", payment_hash]` and `["rating", <judged quality>]` are emitted too, so spec readers
    see a normal attestation; the receipt, `mech`, `judged`, `u` and `v` tags are additive. It reuses the verb's existing
    arguments (`subject_pubkey`, `l402_endpoint`, `proof` as the payment hash, `rating` as the
    judged quality, `content`, `agreement_id`) plus one new argument, `checks`.
  - `reviews` reads a subject's reviews from the relay, verifies each event's id and signature,
    drops tampered ones, collapses one reviewer's repeat reviews of a purchase (latest wins),
    and reports proof-backed and unbacked reviews, mechanical pass rates and the judged mean
    separately. No blended score; the result says a payment hash is a reference, not a
    verified payment.
  - `reviewer_key` returns the reviewer public key (hex and `npub`).
- **Reviewer key.** Generated on first use at `~/.lightning-enable/attestation-key`, owner-only
  from creation (mode 0600; on Windows a protected ACL granting only the current user), or
  supplied in `LIGHTNING_ENABLE_ATTESTATION_KEY`. It is not the wallet key and is never returned
  or logged. A new key is a new reviewer identity.
- **Salted request/response digests on receipts.** After a paid L402 call returns, the server
  appends a fresh 32-byte nonce and two HMAC-SHA256 digests (nonce as key; request: `"<METHOD>
  <url>\n"` plus the body; response: the body after content decoding, in both ports) to
  `receipts.jsonl`. Bodies are never stored. `review` publishes the digests, never the nonce, so a
  published digest can't be tested against guessed requests; disclosing the nonce proves it.
  Unsalted records are never published. The `receipts` tool shows the digests on the matching
  receipt.
- `shared/attestation-golden-vector.json` pins both ports to the same event bytes, id and
  signature, the URL normalization rule and the digest definitions.

### Changed

- The Nostr event id, signing and verification helpers moved to one shared utility per port
  (`NostrEvents.cs`, `nostr_event.py`); the NWC wallet uses it, with the same bytes on the wire.
- Relays that require NIP-42 AUTH return a typed `auth_required` error; relay AUTH is not
  implemented yet.
- The standard-profile schema budget guard was raised (.NET 0.89 → 0.915, Python 0.85 → 0.87)
  for the three new actions.
- `attest` and `reputation` (and the `publish_agent_attestation` / `get_agent_reputation`
  aliases) are unchanged and now described as the legacy review path.
- **NWC event serialization (.NET), a behavior change in the wallet path.** The shared NIP-01
  serializer writes emoji and other non-BMP characters, DEL, U+2028 and U+FEFF raw and other
  control characters as lowercase `\u00xx`, matching Python and `JSON.stringify`. The old inline
  `UnsafeRelaxedJsonEscaping` code escaped several of these, so event ids for such content
  differed from other clients. NWC traffic itself is ASCII (hex tags, base64 ciphertext), whose
  bytes are unchanged; a test pins each character.

### Security

- `review` writes the NIP `proof` tag only for a payment hash the local receipt log recorded. An
  unknown hash is refused (`unknown_payment`) unless `allow_unknown_payment=true`, which publishes
  the receipt reference without `proof` and reports the review as unbacked. Reads count a review
  as proof-backed only when it carries `proof`, and still say it is a reference.
- `reviews` resists one key crowding out others: it fetches up to 500 events, gives each reviewer
  key one vote per score family, reports `reviewerReviewCounts`, and rejects events dated more than
  15 minutes ahead (`futureDated`).
- Review text from the relay is cut to 1,000 characters and returned as
  `content.untrustedReviewerText` with a note that it must not be followed as instructions; other
  reviewer-controlled values (the agreement id) are passed on only when well-formed.
- Hardening: a non-integer kind such as `38403.0` is malformed in both ports; event ids are
  lowercased before deduplication; other kinds are counted as `otherKinds`, not legacy; a deeply
  nested relay frame is skipped instead of ending the query (Python); URL ports must be 1-65535
  without a leading zero, and one trailing dot is removed from the host; an existing reviewer key
  file that other accounts can read is refused, with the command that fixes it.

## [2.3.1] - 2026-11-09

### Added

- **Ownership verification on `l402_producer`, both ports.** `verify` with `proxy_id` (and no
  macaroon or preimage) runs `POST /api/proxy/{proxyId}/verify` and returns the state, what
  each method (well-known file, DNS TXT, response header) proves, and plain-language next
  steps for each failure reason. A `pending` check is polled up to 4 times, honoring
  `retryAfterSeconds` capped at 10 seconds. New action `verification_token` issues the token
  (`POST .../verification/token`), returns it once with the instructions, and stores it
  owner-only in `verification-<proxyId>.json` beside `config.json`; for a proxy already
  verified by a live method it needs `reissue=true`, because a new token unverifies and
  unlists it. `method` (`well-known`, `dns-txt`, `header`) only filters the instructions.
  Errors carry a stable `errorCode`: `verification_token_required`, `unauthorized`,
  `proxy_not_found`, `feature_not_enabled` (a bare 404 from a server without the routes),
  `rate_limited` (with `retryAfterSeconds`), and more. Contract pinned in
  `shared/l402-producer-verify.json`.
- **`sell_url` passes the claim's `verification` block through**: the ownership token once,
  with the instructions and verify route, stored beside `config.json` like the API key so
  `verify` can point at it instead of a new token.

### Fixed

- **`publish_agent_capability` no longer reports an unlisted capability as published.** The
  server now answers `published: false`, `reason: "ownership_verification_required"` and a
  one-time `verification` token when it creates a capability. Both ports say so plainly, return
  the token with a storage note, and point at `l402_producer(action="verify")`; a
  `published: true` (or older) response keeps the old success result.
- **`l402_producer(action="publish")`** adds a hint pointing at `verification_token` and
  `verify` when the server refuses with `ownership_verification_required`.

## [2.3.0] - 2026-11-09

### Added

- **`l402_producer(action="sell_url")`, both ports.** Charge for an API in one call: a target
  URL plus a Lightning Address become a paid L402 endpoint and a new Lightning Enable account,
  through the producer claim endpoint (`GET`/`POST /api/producer/claim`). No API key needed.
  Without `accept_terms` (`acceptTerms` in .NET) equal to the quote's `terms.version`, the tool
  only returns the free quote (claim price, what it covers, renewal, terms version and link,
  and the server's `pricingNote` and `bodyRule` verbatim) and posts nothing. With a
  `recovery_email`, the quote warns that an already-registered email is refused only after
  payment. With it, the tool posts phase 1, pays the
  402 through the `pay_l402_challenge` path (same budget check, auto-approve threshold,
  out-of-band confirmation via `RequestConfirmationAsync` / `request_confirmation`, spend
  reservation and receipts; the 402's `priceSats` is the ceiling, and an invoice above the
  quote is refused before paying), then redeems with the byte-identical body and
  `Authorization: L402`. Over-threshold claims return `requiresConfirmation`; call again with
  the same arguments plus `confirmation_nonce` / `confirmationNonce`. `name` defaults to the
  target's hostname. Arguments: `target_url` (https only), `lightning_address`,
  `default_price_sats` (the per-call price buyers pay, the same argument `create_proxy` uses),
  `name`, `description`, `recovery_email` or `recovery_nostr_pubkey`, `list_publicly`. With no
  wallet that can pay (`IWalletService.IsConfigured` in .NET), the tool refuses before minting.
  - **Result:** proxy URL, manifest and OpenAPI URLs, proxy id, receive lane, paid-through
    date, renewal endpoint, recovery binding, listing status, and the server's warnings word
    for word. The macaroon and preimage never appear in a result.
  - **API key, once.** Stored where `create_lightning_enable_account` stores keys
    (`~/.lightning-enable/config.json`, `lightningEnableApiKey`, owner-only) when that slot and
    `LIGHTNING_ENABLE_API_KEY` are empty; otherwise in `~/.lightning-enable/claim-<proxyId>.key`
    (owner-only, restricted before the key is written), never overwriting another account's
    key. The result names the file. A replay carrying `keyRotated: true` and a fresh key
    replaces this claim's earlier key where that one was stored, and the note says the returned
    key is now the only valid one.
  - **Errors.** Every claim code maps to an operator-facing message and a `retryable` flag
    (spec §3.2 plus `claim_body_mismatch`, `plan_limit_reached`,
    `receive_lane_already_configured`, `payment_provider_busy`, `payment_provider_rejected`,
    `connect_not_available`, and a bare 404 as `feature_not_enabled`). A refusal before payment
    costs nothing and says so. `merchant_exists` after payment says not to change the arguments
    and to contact support with the payment hash.
  - **After payment.** Phase 2 is retried up to 4 attempts on transient failures (honouring
    `Retry-After`, capped at 10 seconds), with the same body and token. On giving up, the
    result carries `paid: true` and recovery instructions: the payment hash and the path of the
    saved claim file, never its secrets.
  - **State and crash safety.** One owner-only file per exact body,
    `claim/sell-<hash>.json` beside `config.json`. Its phase only moves forward: `challenge`
    (saved before paying), `paying`, `paid` (preimage saved right after payment), then
    `redeemed`, a secret-free marker with the proxy URL and where the key is stored. Calling
    `sell_url` again with the same arguments redeems a saved token without paying again, or
    answers "already claimed" from the marker. Calls for the same body are serialized, and a
    save never moves the file backwards.
  - **Money safety.** "Nothing was charged" is reported only for refusals known to happen
    before the wallet is asked (budget deny, the ceiling, an invalid or amountless invoice, a
    confirmation request, a rejected code, a refusing channel), and only when the operation
    ledger has no record of the invoice. Any other failure after the wallet may have been
    asked returns `payment_state_unknown` with `paid: "unknown"` and the payment hash; the tool
    never pays that claim again, and only a `challenge` file the wallet never saw can expire.
    An exception after payment reports `paid: true` or `"unknown"` with recovery instructions.
  - **Canonical body.** Both ports serialize the claim body identically (fixed key order,
    compact, UTF-8, no HTML escaping), so the bytes sent and the state file name agree across
    ports.
  - The shared fixture `shared/l402-producer-sell-url.json` pins the `l402_producer` argument
    list, the action enum, the error table and a canonical-body test vector for both ports.

### Changed

- **`l402_producer` is now annotated `destructiveHint: true`**, because `sell_url` can spend
  the wallet. Its description now leads with "charge for your API or monetize an endpoint".
  The schema-size guards were raised to fit the new arguments (.NET 0.83 to 0.88, Python 0.79
  to 0.84 of the pre-consolidation payload).

## [2.2.0] - 2026-11-04

### Added

- **`docs` tool, both ports.** Lets an agent search and read the Lightning Enable
  documentation without web access. `action: "search"` takes `query` and an optional
  `limit` (default 5, max 20) and returns ranked sections as `{title, path, url, section,
  snippet}`; `action: "read"` takes `path` (for example `/nwc-setup/account-setup`, a full
  docs URL also works) and an optional `section` (heading text) and returns that page or
  section as text, capped at 12,000 UTF-8 bytes with a `truncated` flag, the public URL and
  the page's section list. The source is `https://docs.lightningenable.com/llms-full.txt`,
  fetched once and cached in memory for an hour; if a refresh fails the cached copy is
  served with `stale: true`, and with nothing cached the error names the URL. Set
  `LIGHTNING_ENABLE_DOCS_URL` to use another copy (`https://`, `http://` on localhost, or a
  local `file://` path; network shares are refused). Redirects are not followed, and a
  failed first load is retried after a minute rather than on every call. No wallet and no
  API key needed. Ranking is plain term frequency over each
  section's title and body, with title matches weighted 5x. Advertised in the `standard`
  and `full` profiles, not `lite`; annotated read-only, idempotent and open-world. Both
  ports assert on the same golden results in `shared/docs/`.

### Changed

- **Python: first-run budget defaults now match the .NET port.** On first run the Python
  server wrote `~/.lightning-enable/config.json` with tiers `autoApprove` $1.00,
  `logAndApprove` $5.00, `formConfirm` $25.00 and `requireApprovalForFirstPayment: false`,
  looser than the .NET port's $0.10 / $1.00 / $10.00 with first-payment approval on. Both
  ports now write the .NET set: `autoApprove` $0.10, `logAndApprove` $1.00, `formConfirm`
  $10.00, `urlConfirm` $100.00, `maxPerPayment` $500.00, `maxPerSession` $100.00,
  `requireApprovalForFirstPayment: true`, `cooldownSeconds` 2. Only a newly created config
  file is affected; an existing `config.json` is read as it is. The values live in
  `shared/first-run-budget-defaults.json`, which a test in each suite reads, so the ports
  cannot drift again.

- **Both ports: keys missing from an existing `config.json` now fall back to the same
  conservative set.** Behaviour change for partial config files. A tier or session key the
  file omits used to fall back to `autoApprove` $1.00, `logAndApprove` $5.00, `formConfirm`
  $25.00 and `requireApprovalForFirstPayment: false` in both ports; it now falls back to the
  first-run values above ($0.10 / $1.00 / $10.00, first-payment approval on). A file that
  sets only some tiers can now fail the ascending-order check (for example `autoApprove: 5`
  with no `logAndApprove`); the .NET port then resets the whole tier ladder to these
  defaults and the Python port logs a warning, as each did before. In the Python port an omitted `limits.maxPerPayment` or `limits.maxPerSession`
  used to mean **no limit**; it now takes $500.00 / $100.00, as the .NET port always did.
  An explicit `null` still means no limit in both ports, so an operator who sets only the
  sats limits and wants no USD cap must write `"maxPerPayment": null, "maxPerSession": null`.
  To keep the old behaviour, write the values you want into `config.json` explicitly.
- **Both ports: an out-of-order tier ladder is clamped down, never reset.** Walking from
  `urlConfirm` down, a tier above the tier over it is lowered to that tier's value; no tier is
  ever raised. Before, .NET reset the whole ladder to the defaults (which could loosen a tier:
  `{"formConfirm": 0.5}` became $10.00) and Python only warned and kept the values (so
  `{"tiers": {"autoApprove": 2}}` auto-approved a $1.50 payment above the $1.00
  `logAndApprove`). Now `{"autoApprove": 2}` gives $1.00 / $1.00, `{"logAndApprove": 20}`
  gives `logAndApprove` $10.00, and `{"formConfirm": 0.5}` gives `logAndApprove` $0.50.
  Pinned in both suites by `shared/partial-tier-fixtures.json`.
- **Python: a non-positive `maxPerPayment` / `maxPerSession` or a `cooldownSeconds` outside
  0-60 now resets to the default with a warning**, as the .NET port already did. Before,
  Python warned and kept the value.

> **Docker and hosted deployments: check your approval setup before upgrading.** The Docker
> image creates an empty `~/.lightning-enable` directory, so a container without a mounted
> config volume writes a fresh `config.json` on every start and gets these defaults:
> first-payment approval ON, a $0.10 auto-approve tier and a $1.00 log-and-approve tier, so
> anything above $1.00 needs a human confirmation code. With `LIGHTNING_ENABLE_HOSTED=1` and
> no approval channel configured, the channel resolves to `refuse`: the first payment of a
> session needs approval, is refused, and the session never records a payment, so **no
> payment can succeed** until you change the config. The auto-pay paths (L402 auto-payment,
> `send_onchain`, `agent_services action=settle`) never prompt, so on any channel they refuse
> a session's first payment under these defaults. Mount a persistent config volume at
> `/home/mcpuser/.lightning-enable` with the tiers you want (set
> `session.requireApprovalForFirstPayment` to `false` for unattended use), or configure an
> approval channel (`confirmation.channel` `webhook` or `file`). Both ports now print a
> startup warning to stderr in exactly this state (`LIGHTNING_ENABLE_HOSTED=1`, no approval
> channel configured so the channel resolves to `refuse`, and
> `requireApprovalForFirstPayment` true) saying that no payment can be made and naming these
> three fixes. It is printed once, when the server starts, whether or not a wallet is
> configured; to evaluate it, the Python server now loads `config.json` at startup (creating
> the default file on a first run), as the .NET server already did, rather than on the
> first tool call.

## [2.1.1] — 2026-10-22

### Changed

- **Build and release pipeline hardening, no functional change to either port.** Every CI job
  that installs with pip first runs a hash-pinned bootstrap (pip 26.2.2, certifi 2026.10.19
  verified by SHA256 and installed from the verified wheel, never through the runner's
  pre-installed pip), and the Docker image is rebuilt from a digest-pinned `python:3.12-slim`
  with the same bootstrap, installs exactly the release version it is tagged with, and verifies
  its installers at build time and again at runtime as the unprivileged user. Images published
  before 2.1.1 carry the base image's older pip; the server never runs pip at runtime, so this
  only affects how the image was built. Part of the 2026-10-22 eMudhra CA / installer
  remediation. Note: pip 26.x trusts TLS through the OS trust store by default, so which CAs a
  Linux build trusts follows the runner or base image, not the certifi bundle.

## [2.1.0] — 2026-10-11

### Added

- **`renew_lightning_enable_subscription` tool, both ports.** Pays the L402 challenge from
  `POST /api/merchant/subscription/renew` to buy or extend 30 days of the Agentic Commerce
  plan for the merchant account behind the configured API key. It needs
  `LIGHTNING_ENABLE_API_KEY` and a wallet that returns a preimage, and it refuses a missing
  or blank key before any invoice is minted. The server sets the price and the period; the
  tool only caps what it will pay (`maxSats` / `max_sats`). Above the auto-approve threshold
  the payment needs a human confirmation code, delivered out of band and bound to this tool
  and the renew URL; the code never appears in a tool result. If a payment was taken but
  the call then failed, the result reports `activation.paid`, the payment hash (never the
  preimage), and a warning not to re-run the tool and to contact
  support@lightningenable.com. The configured key is redacted from every error, log line,
  and result.
- .NET: `IL402HttpClient.PostFirstPartyAuthenticatedAsync`, a first-party POST with the same
  origin gate as `PostFirstPartyAsync` that sends the merchant API key as `X-Api-Key` on
  both the initial request and the paid L402 retry (a blank key is refused before anything
  is sent), and `ILightningEnableApiService.ApiKey` (null when unconfigured).
- Python: a read-only `LightningEnableApiClient.api_key` property.
- Python server now performs the same best-effort startup version check as the .NET server
  (stderr only).

### Changed

- The `standard` profile now advertises 17 tools: 14 that need no Lightning Enable API key
  and 3 gated on `LIGHTNING_ENABLE_API_KEY`. The `full` profile advertises 33.
- .NET: `create_lightning_enable_account` and `renew_lightning_enable_subscription` share an
  internal `FirstPartyPaymentGate` (approval check, confirmation nonce, MCP elicitation, and
  confirmation-channel dispatch). `create_lightning_enable_account` results are unchanged
  apart from the fixes below.
- User-Agent now carries the package version (`LightningEnable-MCP/<version>`), so
  server-side analytics can attribute traffic. The Python port sends
  `LightningEnable-MCP-Python/<version>` to the Lightning Enable API. Both ports' L402
  clients now send it too, on the initial request and on the paid retry; a `User-Agent`
  passed in the caller's custom headers still takes precedence.

### Fixed

- Pin `bitstring<5`: bitstring 5.0 removed `ConstBitStream`, which `bolt11` still imports,
  breaking fresh installs on Python 3.11+.
- .NET: when `create_lightning_enable_account` or `renew_lightning_enable_subscription`
  throws after the wallet recorded a payment, the result now reports `activation.paid` with
  a warning not to re-run the tool and to contact support@lightningenable.com, instead of a
  plain error that invited a second payment.
- .NET: the L402 client no longer loses a settled payment when the paid retry fails in
  transport (timeout, connection reset, or cancellation). It used to return a result with
  no paid amount, so `create_lightning_enable_account` and
  `renew_lightning_enable_subscription` said nothing was charged. The client now returns
  the paid amount and credential with a "do not pay again" error, which also covers
  `access_l402_resource` and `settle_agent_service`. Both first-party tools also count a
  recorded wallet receipt as a payment when no amount came back, word a failure with no
  HTTP status as a transport or wallet error instead of a refusal, and replace the
  paid-redirect advice to retry with the token (these tools never return it) with a
  do-not-pay-again message.
- Python: when `create_lightning_enable_account` raises after the wallet recorded a payment
  but the error carries no paid amount, the result now reports `activation.paid` with a
  warning not to re-run the tool, as `renew_lightning_enable_subscription` already did.
  Both tools also replace the paid-redirect "call this tool again with that URL" advice with
  a do-not-pay-again message.

## [2.0.5] — 2026-09-25

### Security

- The durable operation ledger (`~/.lightning-enable/operations.jsonl`) is shared by both
  ports, but each port persisted state names in its own spelling (`Submitted` vs
  `submitted`, `FailedNoFunds` vs `failed_no_funds`) and silently skipped the other's lines.
  A send submitted from one flavor was therefore invisible to the other and could be
  re-sent by it. Both parsers now accept both spellings; writes are unchanged so older
  releases keep reading their own lines.
- Python: the consolidated `wallet_ops` tool now exposes `send_onchain`'s `intent_id`
  parameter (already exposed by .NET).

## [2.0.4] — 2026-09-25

### Security

- .NET `send_onchain` no longer treats a lost response as "no funds moved". Previously a
  timeout, cancellation, or transport error after the Strike quote was executed released the
  budget, wrote no receipt, and let a retry (with a fresh confirmation code) create and execute
  a second quote — a double send of irreversible funds. Now:
  - The wallet result carries `Submitted` (the money-moving call was issued) and keeps the
    payment and quote ids. A lost response after execute is `Submitted`, `state: UNKNOWN`. A
    poll that runs out of time after a successful execute is `state: PENDING`, not a failure.
    Only an error before execute (or a provider-reported `FAILED`) proves no funds moved. LND
    on-chain sends follow the same rule.
  - `send_onchain` is keyed in the durable operation ledger by
    `SHA256("onchain:" + address + ":" + amountSats [+ ":" + intentId])`. While an earlier send
    for the same key is submitted, pending, unknown, or settled, the wallet's send is never
    called again, even after a restart or with a new confirmation code. The ledger is checked
    before the budget check and the confirmation gate, so a blocked retry mints and consumes no
    code and reserves no budget. It refreshes the provider status once (Strike
    `GET /v1/payments/{id}`) and returns `errorCode: "ALREADY_SUBMITTED"` with the recorded
    payment id and `statusLookup`. The wallet layer repeats the check atomically after
    reservation to close races. A new optional `intentId` parameter lets an agent
    intentionally pay the same address the same amount again; a blank `intentId` is the same
    as omitting it. The duplicate error code `DUPLICATE_SUBMISSION` is now `ALREADY_SUBMITTED`
    (Lightning invoice duplicates too), and an ambiguous outcome is `OUTCOME_UNKNOWN`.
  - Pending and ambiguous sends retain the budget (principal plus known fee, else fee headroom)
    and write a pending receipt. The response includes `state`, `paymentId`, `receipt_written`,
    and a `warning` that the send may have executed and must not be retried blindly. Plain
    failures now carry the same check-before-retrying warning as the Python port.
- Python: `send_onchain` is now idempotent and pending-aware after submission. Previously,
  any failure or exception, including a timeout or cancellation after the Strike quote was
  executed, was treated as "no funds moved": the budget reservation was released, no receipt
  was written, and a retry with a fresh confirmation code created a new quote and executed
  again, which could double-send irreversible funds.
  - On-chain wallet results carry `submitted` (true once the execute call was issued) and
    keep `payment_id` / `quote_id` whenever known. A timeout, transport error, or 5xx after
    execute returns `state="UNKNOWN"`. A poll that times out after a successful execute
    returns `state="PENDING"` as a success, not a failure. LND reports a read timeout after
    the send was issued as `UNKNOWN`; a connection failure is still a pre-submit failure.
  - The operation ledger now covers on-chain sends, keyed by
    `sha256("onchain:" + normalized_address + ":" + amount_sats)`, and adds an `unknown`
    state. A second send for the same address and amount while the prior one is
    `submitted`, `pending`, `unknown`, or `settled` never calls the wallet. It refreshes the
    status through the new `StrikeWallet.get_onchain_payment_status` (`GET /v1/payments/{id}`)
    or refuses and names the recorded payment ID. Only a recorded `failed` state allows a
    fresh send. The ledger survives restarts.
  - `send_onchain` takes an optional `intent_id`. It scopes the operation ID
    (`... + ":" + intent_id.strip()`; blank is the same as omitted), so you can pay the same
    address the same amount again on purpose with a new `intent_id`. A repeat with the same
    `intent_id` is blocked. Every real send still needs a fresh confirmation code.
  - A blocked retry returns `errorCode: "ALREADY_SUBMITTED"`, `duplicate: true`, `provider`,
    `statusLookup`, and `receipt_written: false`. It never mints or consumes a confirmation
    code, never reserves budget, and never calls the wallet. An ambiguous outcome always
    returns `errorCode: "OUTCOME_UNKNOWN"` with `provider`, `quoteId`, `txId`, and
    `amountSats`. A `PENDING` success adds a `note` not to send again. Response texts match
    the .NET port.
  - For submitted outcomes, including a cancellation after submission, the tool now commits
    the budget reservation (principal plus the known fee, or plus the fee headroom when the
    fee is unknown) and writes a pending receipt. It releases the reservation only when
    failure before submission is proven.

## [2.0.3] — 2026-09-25

### Security

- Generic paid HTTP (`access_l402_resource`, `settle_agent_service`) is now GET/HEAD only in
  both ports. The 402 → pay → retry flow replays the request against a caller-chosen URL, so
  state-changing methods (POST/PUT/PATCH/DELETE) are refused before any request, budget
  reservation, or wallet call. The rule is enforced inside the shared L402 client as well as
  at the tool layer; method casing and whitespace cannot bypass it. The first-party account
  bootstrap POST uses an explicit internal path pinned to the configured API origin.
- .NET payment history no longer retains the BOLT11 invoice, preimage, or L402 token, and
  stores URLs with userinfo, query and fragment stripped. A truncated payment-hash reference
  replaces raw proofs. The immediate payment result still returns the preimage where the
  protocol requires it.
- `settle_agent_service` in both ports no longer accepts plain `http://` to localhost "for
  development". HTTPS is required for every settlement endpoint, and the tool runs the same
  SSRF preflight as `access_l402_resource` (loopback, RFC 1918, link-local and cloud
  metadata, CGNAT, IPv4-mapped IPv6, `*.internal` / `*.localhost`, trailing-dot hosts, and
  inet_aton-style numeric hosts such as `2130706433` or `0x7f000001` are refused before any
  request, budget check, or wallet call). The Python connect-time pin in `ssrf_transport`
  remains the authoritative gate against DNS rebinding. There is no allowlist or environment
  escape hatch.

## [2.0.2] — 2026-09-23

### Security

- .NET BOLT11 amount decoder replaced with a checksum-verifying bech32 decoder. The previous
  parser read whole-BTC invoices (e.g. 1 BTC) and amountless invoices as 1 sat, so budget and
  approval checks could pass while the wallet paid the encoded amount. Python was not affected.

## [2.0.1] — 2026-09-11

### Fixed

- **`LND_TLS_CERT_PATH` was ignored by the Python server.** The variable is documented for
  both ports and honored by .NET, but the Python LND client only read `LND_SKIP_TLS_VERIFY`,
  so pointing `LND_TLS_CERT_PATH` at the node's own self-signed `tls.cert` still failed
  every request with `[SSL: CERTIFICATE_VERIFY_FAILED] self-signed certificate`. The 2.0.0
  notes claimed this was wired; it was not. The Python client now builds its httpx client
  from `lnd_wallet.build_tls_verify`, mirroring the .NET `BuildServerCertificateValidator`:
  `LND_TLS_CERT_PATH` pins exactly that certificate (PEM or DER, no system CAs, hostname
  check off because the pin already fixes the identity); `LND_SKIP_TLS_VERIFY=true` still
  turns verification off with a stderr warning; pinning wins when both are set; a missing
  or unreadable path fails at connect time with an error naming `LND_TLS_CERT_PATH` and the
  path instead of an opaque TLS failure on the first request. Verified against a mainnet
  LND v0.21.3-beta over stdio: `get_balance` succeeds with the cert pinned and returns the
  descriptive error with a wrong path. No .NET code change; the version bump is shared.

## [2.0.0] — 2026-09-10

**Breaking-by-policy.** Nothing here removes a capability, but the tool-surface
consolidation is significant enough to ship as a major: the advertised surface is now
**16 tools in `standard`** (six single-purpose tools folded into five `action` verbs),
**6 in `lite`**, **32 in `full`**. Every pre-consolidation tool name, plus the three v1
aliases (`confirm_payment`, `check_wallet_balance`, `get_all_balances`), still works as a
deprecated alias — the owner has deferred alias removal to **v3.0.0** (originally
targeted for this release; see Deprecated below). Also new: sats-denominated budget
limits, a configurable out-of-band confirmation channel (`stderr` / `refuse` / `webhook`
/ `file`), several new env/config keys (`LIGHTNING_ENABLE_TOOL_PROFILE`,
`LIGHTNING_ENABLE_CONFIRMATION_CHANNEL` and friends, the `limits.*Sats` budget keys),
`setup_wallet`, six new `l402_producer` seller-setup actions, and the durable receipt log
exposed as MCP resources (`lightning-enable://receipts`).

### Changed

- **Tool surface consolidated: 26 advertised tools → 15, in both ports** (16 once
  `setup_wallet` is counted — see Added). Every advertised
  tool's JSON schema is loaded into the agent's context at the start of each session, so the
  tool surface was a token cost on every turn. Sixteen single-purpose tools are now five
  `action` verbs:

  | New call | Replaces |
  |----------|----------|
  | `budget(action="status"\|"tighten")` | `get_budget_status`, `configure_budget` |
  | `receipts(source="durable"\|"session")` | `get_receipts`, `get_payment_history` |
  | `wallet_ops(action="price"\|"exchange"\|"send_onchain")` | `get_btc_price`, `exchange_currency`, `send_onchain` |
  | `l402_producer(action="create"\|"verify")` | `create_l402_challenge`, `verify_l402_payment` |
  | `agent_services(action="discover"\|"request"\|"settle"\|"publish"\|"unpublish"\|"attest"\|"reputation")` | the seven ASA tools |

  Together with tightened descriptions this cuts the advertised schema payload by ~40%
  (Python 17,926 → 10,626 bytes; .NET 17,864 → 10,864 bytes) — measured on the 16-tool
  surface as consolidated, i.e. after `setup_wallet` was added below and before the six
  seller-setup actions were added to `l402_producer`. With those, the shipped `standard`
  surface is 12,475 bytes (Python) / 12,910 bytes (.NET) — still ~30% under the old
  26-tool payload, and still 16 tools.

  **No behaviour changed.** Each action dispatches into the same handler the old tool called,
  so budget checks, out-of-band confirmation (including `send_onchain` always requiring a
  code), the receipt seam and the SSRF guards are the same code reached by a different name.
  `check_invoice_status` was deliberately NOT folded into `create_invoice`: reading a status
  and minting an invoice are different side-effect classes.

- **Descriptions tightened across the retained tools.** Same meaning, fewer tokens; the
  out-of-band confirmation rule (the code is printed to the server console, never returned in
  a tool result — ask the human) is kept verbatim everywhere it applies.

### Added

- **The seller side is now fully tool-driven: six new `l402_producer` actions, both ports.**
  `create` and `verify` handle one challenge each, but everything that has to happen *before*
  either is worth calling was raw REST an agent could not reach. An agent with an API key can
  now go from nothing to a monetized endpoint receiving payments on the merchant's own
  wallet without leaving the tool surface:

  | Action | Arguments | What it does |
  |--------|-----------|--------------|
  | `configure_receive` | `nwc_connection_string` (optional) | Stores the receiving wallet (`PUT /api/merchant/nwc-connection`), then switches the account to it (`PUT /api/merchant/payment-provider`) |
  | `status` | `limit` | Plan, receiving wallet, onboarding checklist and the most recent mints (read-only) |
  | `create_proxy` | `name`, `target_base_url`, `description`, `default_price_sats` | Puts an upstream API behind L402; returns the public base URL |
  | `add_endpoint` | `proxy_id`, `endpoint_id`, `path`, `http_method`, `summary`, `price_sats` | Prices one route and adds it to the manifest |
  | `publish` | `proxy_id`, `service_name`, `service_description`, `categories` | Enables the manifest and lists it publicly; returns the OpenAPI and manifest URLs |
  | `list_challenges` | `challenge_status`, `limit`, `offset` | Reads back what was minted (read-only) |

  Argument names follow each port's convention, as they already did: `price_sats` in Python,
  `priceSats` in .NET. The filter on `list_challenges` is `challenge_status`, not `status`,
  because `status` is an action name.

  **Same tool, new actions — the advertised inventory is unchanged at 16.** `create` and
  `verify` are untouched, and both deprecated aliases (`create_l402_challenge`,
  `verify_l402_payment`) still forward exactly as before.

  **API version.** `create_proxy`, `add_endpoint` and `publish` work against every Lightning
  Enable API build. `configure_receive` needs the NWC receiving lane
  (`PUT /api/merchant/nwc-connection`, provider `nwc`) and `list_challenges` needs
  `GET /api/l402/challenges`, both of which ship with the API release this version targets.
  `status` degrades gracefully — it reports what the deployment it reached could answer.

  `configure_receive` with no argument reuses the wallet this MCP server itself pays with,
  but **only when that wallet is an NWC wallet** — an LND / Strike / OpenNode server is
  refused with a message naming its wallet rather than sent a credential that cannot serve
  as a receiving connection. The connection string is validated locally before it goes on
  the wire, and **never comes back**: every result reports `nwcConnectionString: <set>`, and
  the result JSON is scrubbed of the string (in both its raw and JSON-escaped spellings) in
  case an upstream error body quoted it.

  Errors surface the Lightning Enable API's own members. It answers in RFC 9457
  `application/problem+json` with `type`/`title`/`detail` alongside the legacy
  `error`/`message`, so a failure carries the prose to act on (`"Plan 'free' caps proxy
  configs at 1"`) *and* the stable slug to branch on (`errorCode: plan_proxy_limit`), plus
  per-field `validationErrors` when the API rejects a body. The API key never appears in a
  result. `list_challenges` and `status` copy an allowlist of challenge fields, so a
  macaroon or preimage cannot ride along — the payment hash is the correlation handle.

  This is ~1.9KB (Python) / ~1.3KB (.NET) of extra schema, so both ports' schema-size guards
  were raised (0.60 → 0.75 and 0.65 → 0.78 of the pre-consolidation payload). That is the
  trade the guard exists to make visible: six capabilities folded into an existing verb, with
  ~1KB of headroom left before it fails again.

- **`setup_wallet` — NWC-first wallet onboarding, both ports.** Nothing else in the tool
  surface works without a wallet, and an agent had no way to discover that or fix it: the
  only signal was a stderr warning at startup and a "wallet not configured" string on
  whatever tool it happened to call. Advertised in the `standard` AND `lite` profiles,
  because an agent needs it before anything else.

  With no arguments it reports which wallet is configured and where the credential came
  from — the provider and the source, **never the credential** — or, when there is none,
  the guided path: paste an NWC connection string, or set the LND/Strike env vars, with the
  exact `config.json` shape to write by hand.

  With `nwc_connection_string` it parses the string, refuses if an environment variable
  already selects a wallet (env beats config, so writing the file would be a silent no-op),
  probes the live wallet through the existing NWC client under a 10-second budget, and only
  then writes `wallets.nwcConnectionString` — merged into the existing document so the
  operator's limits and any unknown keys survive, with the same 0600 / `icacls` hardening as
  first-run config creation. It reports the wallet's declared methods and balance; a
  saved-but-dead credential would otherwise fail later, at a payment, where it is far more
  expensive to diagnose.

  The advertised inventory is now **16 tools = 14 free + 2 API-key-gated** (`lite` 6,
  `full` 32).

- **Sats-denominated budget limits: `limits.maxPerPaymentSats` /
  `limits.maxPerSessionSats` / `limits.autoApproveSats`, both ports** (env:
  `LIGHTNING_ENABLE_MAX_PER_PAYMENT_SATS` / `LIGHTNING_ENABLE_MAX_PER_SESSION_SATS` /
  `LIGHTNING_ENABLE_AUTO_APPROVE_SATS`). Spending limits were USD-only, so every budget
  check needed a BTC price; three price sources being down is rare but real, and when it
  happens the check cannot be evaluated and the payment is refused — correct, but it stops
  the agent dead on a fault that has nothing to do with its budget.

  A sats limit is enforced directly, with **no conversion and no price-feed dependency**. A
  USD-only budget still fails closed exactly as before. With both denominations set, the
  **stricter** cap wins on every check — USD is converted only when the feed is available;
  when it is not, the sats caps carry the budget alone. Every gate (approval check, atomic
  reservation, tighten) resolves the same three-way most-restrictive-wins across
  USD-converted, sats, and the runtime tighten cap; tighten-only semantics are unchanged and
  now also apply against a sats config cap.

  `budget(action="status")` reports the effective cap in sats, which configured limit
  produced it, the binding denomination (`usd` / `sats` / `runtime` / `none`), whether a
  price was available, `autoApproveSats`, whether outage mode is active, and one sentence on
  what is and is not in force.

  **Approval during an outage fails closed.** The sats ceilings still bound the spend, but a
  ceiling says "never more than this" — not "this much is fine unattended", which is what the
  unevaluable USD tier ladder normally says. So `limits.autoApproveSats` states that second
  thing explicitly, in satoshis: at or below it a payment is auto-approved; above it, or when
  it is unset, the payment takes the normal confirmation flow. `LOG_AND_APPROVE` is never
  returned on this path. `autoApproveSats` is a tier, not a ceiling — it is checked after the
  sats ceilings, the runtime tighten caps, the first-payment setting and the cooldown, so it
  can never widen any of them — and it is ignored entirely while a price is available. The
  auto-pay paths (L402 auto-payment, `send_onchain`, `agent_services action=settle`) refuse
  anything needing confirmation rather than prompting, so during an outage they proceed only
  under `autoApproveSats`.

- **The durable receipt log as MCP resources, both ports.** `lightning-enable://receipts`
  (the most recent 200 receipts as JSONL, `application/x-ndjson`) and
  `lightning-enable://receipts/{paymentHash}`. A tool call is the agent deciding to look; a
  resource is something a client can attach, watch, or show a human without the model
  spending a turn on it — and the spend log is exactly that kind of artifact. The `receipts`
  tool is unchanged, and resources are unaffected by the tool profile: they cost no schema
  bytes in the model's context.

  Redaction now happens at the **read boundary**, so the tool and both resources are covered
  by one pass. Receipts never carry a preimage by construction, but the log is a plain file
  on the operator's disk — a hand-edit or a future writer could put one there, and by then
  it is one read away from a model's context. Credential-shaped fields (preimage, secret,
  macaroon, connection string, api key, …) are matched by property name, case-insensitively,
  and their value is replaced with `[REDACTED]` so a reader can see the field was withheld.
  The payment hash is deliberately not in that set: it is the safe reference the log is
  keyed on.

- **`LIGHTNING_ENABLE_TOOL_PROFILE` (`lite` | `standard` | `full`), both ports.** Chooses how
  much of the surface `tools/list` advertises: `lite` = 6 tools (`setup_wallet`,
  `pay_invoice`, `access_l402_resource`, `get_balance`, `budget`, `receipts`); `standard`
  (the default) = the 16 tools above; `full` = those plus every pre-consolidation name, for
  prompts and scripts written against the old surface. An unset or unrecognized value resolves to
  `standard` (unrecognized also warns) — never to an empty surface.

  **Profiles are listing-only.** A tool the profile does not advertise is still callable by
  name in every profile; narrowing the profile trims what the model has to read, never what
  the agent can do.

- **A configurable approval channel for over-threshold payments, both ports.** The
  confirmation code was always printed to the server's stderr — right for a local server with
  a human at the terminal, wrong for a hosted one (a claude.ai connector, Docker, a fleet),
  where nobody reads stderr and, on a shared host, the agent might. `confirmation.channel` in
  `~/.lightning-enable/config.json` (or `LIGHTNING_ENABLE_CONFIRMATION_CHANNEL`) now selects
  where the code goes:

  | Channel | Behaviour |
  |---------|-----------|
  | `stderr` | Print to the server console. The default; unchanged. |
  | `refuse` | Refuse over-threshold payments outright. **No code is minted at all.** |
  | `webhook` | POST the pending confirmation to `confirmation.webhookUrl`, signed `X-LightningEnable-Signature: t=…,v1=…` (HMAC-SHA256 over `{t}.{body}`) with `confirmation.webhookSecret`. |
  | `file` | Append the same JSON line to `confirmation.filePath` (default `~/.lightning-enable/confirmations.jsonl`), 0600 on POSIX. |

  The webhook goes through the same connect-time SSRF guard as agent-supplied URLs (so the
  URL must be public) and **never** follows redirects — a `3xx` is a delivery failure, so a
  signed approval can only reach the URL you configured.

  **Two invariants hold on every channel.** The code is never returned in a tool result, and
  a payment is never approved because its notification could not be delivered — a delivery
  failure REFUSES the payment and withdraws the minted code. The `refuse` channel creates no
  pending confirmation at all, and its tool result says so rather than telling the agent to
  go ask a human for a code that does not exist.

- **Hosted auto-detection.** With no channel configured and stdin not a TTY, the server logs a
  one-line startup warning naming the risk, and defaults to `refuse` only when
  `LIGHTNING_ENABLE_HOSTED=1` — an explicit opt-in, so nothing flips behaviour on its own.
  Otherwise it keeps `stderr`. A channel name the server can't parse fails closed to `refuse`
  and says so at startup. Webhook and file settings also read from
  `LIGHTNING_ENABLE_CONFIRMATION_WEBHOOK_URL` / `_SECRET` and `LIGHTNING_ENABLE_CONFIRMATION_FILE`,
  for deployments with no config file. See "Deploying hosted" in the README.

- **MCP tool annotations on every advertised tool, both ports.** A human-readable `title` and
  an explicit `readOnlyHint` on all of them, `destructiveHint` on everything that can spend the
  wallet (`pay_invoice`, `access_l402_resource`, `pay_l402_challenge`, `test_l402_payment`,
  `create_lightning_enable_account`, `wallet_ops`, `agent_services`), and `idempotentHint` on
  `budget`. Action tools are annotated for their **widest** action: `budget` is not read-only
  because `tighten` writes, and `wallet_ops` is destructive because `send_onchain` is.

### Fixed

- **A dropped connection mid-payment was reported as a retryable failure (LND, both
  runtimes).** Once the node had answered 2xx on `POST /v2/router/send` it may already
  have accepted the payment, but a transport error while reading the streamed frames
  (connection reset, torn chunk, read timeout) was wrapped as "Failed to connect to LND"
  / `HTTP_ERROR` / `EXCEPTION` — a *retryable* failure that invited a second payment of
  the same invoice. After a 2xx, any read error now surfaces as **pending** with the
  invoice payment hash as the tracking id (`PaymentPendingError` in Python,
  `NwcPaymentResult.Pending` in .NET), never as failed or succeeded. Errors before any
  response still map to the plain connection failure, because nothing was submitted.
  Also added the missing routing-fee tests (5% ceil, 2-sat floor, `LND_FEE_LIMIT_SATS`
  override honored, `0`/negative/non-numeric override ignored) in both runtimes, and an
  unreadable `LND_TLS_CERT_PATH` now fails with a clear configuration error naming the
  path instead of an unhandled exception at handler creation (.NET).
- **Every LND payment failed with a 404 (Python).** The client paid through
  `POST /v1/channels/transactions` — the `lnrpc.SendPaymentSync` route, which LND has
  REMOVED. A current node answers it with `404 {"code":5,"message":"Not Found"}` and never
  creates a payment, so an agent with a working LND wallet could read its balance but
  could not pay anything, and the node showed no attempt to explain why. Verified against
  LND v0.21.3-beta. Payments now go through `POST /v2/router/send`
  (`routerrpc.SendPaymentV2`) and read its streamed payment frames; the old route is kept
  as a fallback for pre-`routerrpc` nodes and tried only on a 404, which proves nothing
  was submitted and so cannot double-pay. Three things came with the new route: a
  routing-fee ceiling is always sent (`SendPaymentV2` reads the default `0` as
  "zero-fee routes only", which silently fails most payments — default is 5% of the
  invoice, overridable with `LND_FEE_LIMIT_SATS`); the read is bounded node-side *and*
  client-side, so a stalled payment stream surfaces as a non-retryable "pending" instead
  of hanging the agent (`LND_PAYMENT_TIMEOUT_SECONDS`, default 25s); and the all-zero
  preimage LND returns when no proof exists is rejected by name, since it is 64 valid hex
  characters and the format check alone accepted it as L402 proof of payment.
  **Fixed in .NET the same way (next entry).**

- **Every LND payment failed with a 404 (.NET).** `LndWalletService.PayInvoiceAsync` posted to
  the same removed `/v1/channels/transactions` route. It now pays through
  `POST /v2/router/send` and reads the newline-delimited `{"result": <lnrpc.Payment>}` stream
  until a terminal status, keeping the legacy route only as a 404 fallback (never on any
  other error: the route then exists and may already have taken the payment). Same
  funds-safety set as Python: `fee_limit_sat` is always sent (5% of the invoice, floor 2 sats,
  `LND_FEE_LIMIT_SATS` override); the read is bounded node-side (`timeout_seconds`) and
  client-side (`LND_PAYMENT_TIMEOUT_SECONDS`, default 25s), and a stall reports as
  non-retryable pending rather than a failure that invites a double-pay; the all-zero
  preimage is rejected by name; a non-`SUCCEEDED` terminal frame reports pending. Also wired
  the documented-but-unimplemented TLS options on the LND client: `LND_TLS_CERT_PATH` pins the
  node's own `tls.cert` (anything else is rejected) and `LND_SKIP_TLS_VERIFY=true` turns
  verification off with a stderr warning (dev only). Verified end to end against a mainnet
  LND v0.21.3-beta with the cert pinned: a 3-sat L402 invoice settles with a preimage in 2.0s
  and the replayed `Authorization: L402` clears the challenge.

- **An all-digit NWC wallet pubkey could never connect (.NET).** The 64-hex wallet pubkey in
  a `nostr+walletconnect://` string is not a hostname, but it was read through `System.Uri`,
  which applies host rules to it: an all-digit pubkey (a legal x-only key — rare, but a
  wallet can mint one) parses as a malformed IPv4 literal and is rejected outright. The same
  check was lossy in the other direction, accepting any host-shaped 64-character value, so a
  non-hex "pubkey" only failed later at key derivation. Parsing now splits scheme, authority
  and query by hand and validates the pubkey directly, as the Lightning Enable API does. (The
  Python port was unaffected.)

- **Agent-facing hints named the pre-consolidation tools.** Result messages still told agents
  to call `settle_agent_service(...)`, `check get_budget_status`, `use verify_l402_payment`,
  `set via configure_budget`. Those names still dispatch, so nothing was broken — the agent
  was just steered onto the deprecated path, came back with a deprecation marker, and paid a
  round trip for it. Every such hint now names the current call (`agent_services
  action=settle`, `budget action=status`, `l402_producer action=verify`, `budget
  action=tighten`), in both ports, with a drift guard in each so they cannot regress. The
  deprecation aliases themselves are untouched.

### Deprecated

- **The 16 pre-consolidation tool names.** They remain accepted and dispatch to their
  replacement, and every result carries `deprecated: { replaced_by, use, removal }` naming the
  new call (for example `budget(action="status")`). They are unadvertised unless
  `LIGHTNING_ENABLE_TOOL_PROFILE=full`. **Removed in v3.0.0.** The three v1 aliases
  (`confirm_payment`, `check_wallet_balance`, `get_all_balances`) are unchanged and stay hidden
  in every profile.

## [1.24.0]

### Added

- **MPP draft-00 client support (draft-httpauth-payment-00 + draft-lightning-charge-00), both ports.**
  Modern `Payment` challenges — `id`/`realm`/`method`/`intent`/`request`/`expires` plus optional
  `digest`/`description`/`opaque`, with the invoice inside the base64url `request` param — are now
  parsed (superset headers carrying legacy `invoice=`/`amount=`/`currency=` params included), and
  answered on the retry with the modern single-use `Authorization: Payment <base64url(JSON)>`
  credential: a byte-exact echo of every received challenge param plus the lowercase-hex preimage.
  Within the `Payment` scheme the modern profile is preferred over the legacy profile; the existing
  L402-vs-Payment preference is unchanged, and legacy `Payment` + L402/LSAT behavior is untouched.
  Client-side safety checks run before any payment: expired challenges are refused, `intent` must be
  `charge`, `currency` (when present) must be `sat`, and the declared amount must agree with the
  invoice. The `Payment-Receipt` response header is parsed tolerantly and surfaced in
  `access_l402_resource` results (`paymentReceipt` — payment hash only, never the preimage), and
  `pay_l402_challenge` accepts the raw challenge via a new optional `challengeHeader` (.NET) /
  `challenge_header` (Python) argument, returning the single-use credential. Modern credentials are
  never cached or replayed.

### Fixed

- **NWC multi-relay failover (parity with `L402Requests` 0.8.1).** 1.23.2 fixed the comma-joined-relay
  crash by selecting the first valid relay; this completes it: the client now retains ALL advertised relays,
  validates each `ws://`/`wss://` URI up front, and **fails over** across them at connect — a dead first
  relay disposes its half-open socket and the next relay is tried, surfacing an error only once every relay
  is exhausted. Wired into both connect sites (the pay/send path and the NIP-47 INFO-event fetch). Single-relay
  behavior is byte-for-byte unchanged. (`.NET` port only; Python/JS were unaffected.)

## [1.23.2]

### Fixed

- **Multi-relay NWC connection strings (Alby Hub etc.).** A `nostr+walletconnect://`
  string advertising more than one `relay=` param was mishandled: `HttpUtility.ParseQueryString`'s
  indexer comma-joins duplicate keys, producing an invalid `wss://a,wss://b` URI that threw
  when the wallet connected — so `pay_invoice` (and every L402 payment routed through an NWC
  wallet) failed. The .NET port now selects the first valid advertised relay. (The Python/JS
  ports were unaffected.)

## [1.23.1]

### Security

- **Connect-time SSRF pinning on the Python HTTP path (MCP-03).** Outbound requests in
  `l402_client` and `discover_api` now go through an SSRF-safe `httpcore` backend that
  re-validates every resolved IP at connect time and pins the connection to the
  validated address. This closes a DNS-rebinding (TOCTOU) window where a hostname could
  pass an up-front validation check and then resolve to a private/reserved address at
  connect. TLS/SNI is preserved (`verify=True`), and the resolver fails closed if it
  raises. (The .NET port was already connection-pinned via `SocketsHttpHandler`.)

## [1.23.0]

### Added

- **Atomic spend reservations across the payment path (both ports).** The
  check-then-pay-then-record spending-cap flow is replaced with a
  reserve → pay → commit/release lifecycle, so concurrent payments can no longer race
  past the per-request / per-session caps (a TOCTOU that let two in-flight payments each
  pass the check before either recorded). Backed by a durable operation ledger
  (`operations.jsonl`) with idempotency keys so a retried or interrupted payment settles
  at most once.

## [1.22.0]

### Added

- **A durable receipt on every payment method (both ports).** Previously only
  `access_l402_resource` wrote to `~/.lightning-enable/receipts.jsonl` — a payment made
  via `pay_invoice`, `pay_l402_challenge`, `settle_agent_service`, `send_onchain`, or
  `create_lightning_enable_account` left no durable record. Payments are now receipted
  at the wallet seam (a `ReceiptRecordingWallet` decorator on the resolved wallet), so
  every payment — including any future payment tool — leaves exactly one receipt line.
- **`receipt_written: true|false` on every value-moving tool result**, so a failed
  receipt write is visible instead of silent. `null` on results where nothing was paid.
- **Generalized receipt schema.** New lines are `type: "payment_receipt"` with
  `kind` (`invoice` | `l402` | `onchain`), `status` (`settled` | `pending` — pending
  funds are committed and counted by the budget, so they are receipted), a derived
  `paymentHash` (SHA256 of the preimage — never the preimage, BOLT11, or macaroon),
  optional `context`/`policy`, and `feeSats`/`txId` for on-chain sends. Old
  `l402_payment_receipt` lines in the same file remain readable; no migration.

### Changed

- On-chain receipts carry policy `confirm` (every on-chain send passes the
  human-confirmation gate), and `send_onchain` failure results now warn that a
  network/timeout failure may hide an executed send — check the provider before
  retrying an irreversible payment.

### Fixed

- **`create_lightning_enable_account` no longer double-counts the activation fee.**
  The tool recorded budget spend + payment history on top of the L402 client's own
  single-source-of-truth recording, so every Fast Lane activation debited the
  session budget twice and wrote two history entries.

## [1.21.1]

### Fixed

- **Never log preimage bytes.** `StrikePaymentProvider` (an internal `ILightningPaymentProvider`
  implementation) logged the first 8 characters of a settled payment preimage to stderr; it now
  logs only that a preimage was received, matching every other provider. No behavior change.

## [1.21.0]

### Added

- **In-product trial hint on gated tools.** Tools that require `LIGHTNING_ENABLE_API_KEY`
  (`create_l402_challenge`, `verify_l402_payment`, capability publish/unpublish,
  `request_agent_service`, attestations) now append a one-line signup pointer to their
  not-configured error: a 30-day free-trial checkout link plus a mention of the in-MCP
  `create_lightning_enable_account` tool. Identical string in both ports; behavior for
  configured users is unchanged; free-by-design tools (settle/discovery/reputation) untouched.
- **README funnel.** Root, PyPI, and NuGet READMEs lead with a "Monetize your own API —
  30-day free trial" section (UTM-tagged links) and download badges.

## [1.20.1]

### Fixed

- **Pin the `mcp` SDK to `<2.0.0`.** The dependency was unbounded (`mcp>=1.0.0`),
  so the just-released `mcp` 2.0.0 (a breaking major) was pulled on fresh installs
  and broke the server's `Server` API usage (and the test suite). The code targets
  and is verified against `mcp` 1.x; migration to 2.x is tracked separately.

## [1.20.0]

### Changed

- **`publish_agent_capability` now works on the hosted API.** The
  `POST /api/agents/capabilities` endpoint is live (ungated `AsaMarketplace`
  feature) and creates a publicly-listed L402 proxy that publishes a real,
  platform-signed kind 38400 listing via the manifest/Nostr pipeline. Provide
  `target_url`. Removed the "backend not yet enabled" caveat.
- **`get_agent_reputation` now works on the hosted API.** It reads kind 38403
  attestations off the relay via `GET /api/agents/attestations` and returns the
  average rating plus individual reviews. Note added that ratings are un-weighted
  on-relay data — apply proof/Web-of-Trust weighting before trusting them.
- **`request_agent_service` caveat removed.** The `/api/agents/requests` endpoint
  is live (ungated) and persists the service request.

### Not yet available

- **`publish_agent_attestation`** still returns an error and is intentionally
  disabled: the platform holds a single signing key, so a platform-signed review
  would share one pubkey across all reviewers (worthless for reputation). It
  stays disabled until per-agent, client-side signing exists. Reading reputation
  works today.

## [1.19.0]

### Changed

- **`unpublish_agent_capability` now targets the ungated L402 proxy pipeline**
  (`POST /api/proxy/{proxyId}/unpublish`) instead of the agent-capabilities
  backend, so it actually works for the marketplace listings created via the
  proxy/dashboard path. Params simplified to `service_id` (the listing's d-tag /
  proxy id) + optional `reason` (dropped `pubkey` and `mode`).
- **Honest availability notes** added to the agent-to-agent coordination tools
  (`publish_agent_capability`, `request_agent_service`, `publish_agent_attestation`,
  `get_agent_reputation`) and the README: those use the agent capability backend,
  which is not yet enabled on the hosted API, so calls there currently error.
  L402/producer, `discover_agent_services`, `settle_agent_service`, and
  `unpublish_agent_capability` work against the hosted API today.

## [1.18.0]

### Added

- **`unpublish_agent_capability`** (both ports) — take a published capability down
  (NIP-A5 listing lifecycle). In `remove` mode the backend soft-retires the L402
  proxy and publishes a NIP-09 `kind:5` deletion plus a `status=removed` 38400
  replacement, so other agents stop seeing a dead listing. Requires
  `LIGHTNING_ENABLE_API_KEY`. The advertised tool surface grows **25 → 26** (9
  API-key tools: 2 producer + 7 ASA).

## [1.17.0]

Tool-surface consolidation. The advertised tool surface drops from **26 to 25**
(**18 → 17 free**, 8 gated unchanged). No payment or L402 logic changed — this is a
tool-surface-only change. The three renamed/merged tools keep their **old names as
accepted-but-unadvertised forwarding aliases** for one minor cycle (removed in
**v3.0.0**); an alias still dispatches, forwards to the new tool, and its result carries
a `deprecated: { replaced_by, removal: "v3.0.0" }` marker.

### Changed

- **`confirm_payment` → `verify_confirmation_code`** (both ports). The tool only ever
  *verified* a confirmation code — it never moved money — so it is renamed to say so.
  Old name still works as a hidden alias.
- **`check_wallet_balance` + `get_all_balances` → `get_balance`** (both ports). A single
  tool returns the **superset** of what both returned — the scalar sats balance (plus
  `balanceMsat` on the .NET NWC path), the NWC `wallet_info` block (Python), a `balances[]`
  array (multi-currency for Strike, a single BTC entry otherwise), and the session spend
  summary — dropping nothing either old tool returned. Both old names still work as hidden
  aliases.

### Fixed

- **`verify_confirmation_code` (was `confirm_payment`) no longer implies money moved.**
  On a valid code the .NET port returned `"Payment of $X confirmed"`, which reads as a
  completed payment. Both ports now return `"Code verified — NOTHING HAS BEEN PAID. To
  execute, call <tool> again with confirmation_nonce=<code>."`, plus `valid: true`,
  `amount_sats`, and `tool`.
- **Stale confirmation parameter descriptions.** The `confirmationNonce` parameters on
  `access_l402_resource`, `pay_invoice`, and `pay_l402_challenge` (.NET) pointed at the
  old `confirm_payment` tool; they now describe the out-of-band, human-relayed console
  code.

### Migration

- Replace `confirm_payment` with `verify_confirmation_code`, and `check_wallet_balance` /
  `get_all_balances` with `get_balance`. The old names keep working (with a `deprecated`
  marker in the response) until they are removed in **v3.0.0**. `get_balance` is a strict
  superset, so existing fields your code read still appear.

## [1.16.0] — 2026-07-17

Payment-correctness fixes. **Upgrade recommended** if you pay invoices through
OpenNode, Strike, or Coinos.

### Fixed

- **OpenNode payments reported a fabricated preimage (an internal withdrawal ID) as proof
  of payment — upgrade recommended.** (Python) The OpenNode wallet returned the withdrawal
  ID whenever no preimage was available, and `pay_invoice` published it to the agent as
  `preimage`, the field L402 treats as proof of payment. The resulting
  `L402 <macaroon>:<withdrawal-id>` header is always rejected by the server: money spent,
  no access, and a payment record that falsely claimed a valid preimage. A settled payment
  with no preimage is now reported as a success **with `preimage: null`**, a `trackingId`,
  and an explicit warning that it cannot authenticate. The same fabrication in the Strike
  wallet (which returned the Strike payment ID) is fixed the same way.

- **In-flight payments were reported as completed successfully.** (Both ports) A `pending`
  or `processing` OpenNode payment — normal for a slow Lightning route — was reported as
  `success: true, "Payment successful"` for a payment that could still **fail**, so agents
  proceeded believing they had paid. Pending is now its own outcome: `success: false`,
  `status: "pending"`, with a tracking ID to poll, and an explicit instruction not to retry
  (retrying risks paying twice). It still counts against the session budget, because the
  funds are committed.

- **Values that are not preimages are no longer accepted as proof of payment.** (Both ports)
  Preimages are now validated (64-character hex) at every wallet boundary — OpenNode, Strike,
  NWC, and LND, in both ports. This closes a case in the .NET NWC wallet, which detected a
  UUID instead of a preimage (the known Coinos internal-transfer bug), logged a warning, and
  then returned it to the agent anyway. It also closes two boundaries that checked less than
  they appeared to: the Python NWC wallet validated that every character was a hex *digit*
  but never the *length*, so a short value like `deadbeef` passed; and both LND wallets
  (Python and .NET) decoded whatever arrived and published it unchecked, on the assumption
  that LND always returns a real preimage. A settled payment whose "preimage" fails this
  check is reported as a success **without** a preimage (the funds are gone — calling it a
  failure would invite a retry that pays twice), never as proof.

- **A zero or malformed price in an API manifest read as `affordable_calls: "unlimited"`.**
  (Both ports) Manifests are third-party documents, so any API could claim unlimited
  affordability by publishing a `base_price_sats` of `0`, a string, or nothing at all. An
  unknown price now reads `"unknown"`, never "unlimited" or free. Malformed manifests can no
  longer throw and take down the whole `discover_api` call either.

- **`discover_api` and `get_all_balances` always reported a remaining budget of 0.**
  (Python) Both read `remainingSats`/`limitSats` from the budget service, which never
  emitted those keys, so every value silently defaulted to 0 and every `affordable_calls`
  computed as 0. A `get_btc_price_usd()` call to a method that does not exist also meant the
  USD annotation never rendered. Remaining budget is now derived correctly; when it cannot be
  determined it reads `null`/"unknown" rather than 0.

- **`check_budget` invented a 100,000-sat per-request limit** when no cap was configured and
  reported it to callers as if it were real. It now reports `null` — no cap configured.

### Documentation

- `PriceService` (both ports) documented a stale-price fallback that does not exist. The code
  is correct and fails closed — it raises when all three price sources fail and never serves a
  stale or hardcoded price. The docs now say so. No behavior change.

### Notes

No hardcoded BTC rate was introduced anywhere; the three-source raced, fail-closed price
design is unchanged.
