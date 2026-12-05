"""x402 ``exact``/``lnbtc`` buyer-side checks (pre-payment validation, binding, JCS, BOLT11).

Driven by the spec's shared vectors (``shared/x402-exact-lnbtc-vectors.json``, copied from
x402-foundation/x402 PR #3727, fixture_version 1) plus the shared client-side reuse table
``shared/x402-lnbtc-client-hostile-cases.json``. The .NET port runs the same files
(``X402LnbtcVectorTests``). Nothing here touches a network or a wallet.
"""

from __future__ import annotations

import base64
import hashlib
import json

import pytest

from lightning_enable_mcp import x402_lnbtc as x
from tests.x402_test_support import (
    ARTICLE_A_HASH,
    ARTICLE_A_URL,
    LNBTC_MAINNET,
    PAY_TO_1,
    SPEC_PREIMAGE,
    TEST_KEY_2,
    apply_patch,
    b64_json,
    encode_invoice,
    load_shared,
    payment_required,
    requirement,
)

VECTORS_FILE = "x402-exact-lnbtc-vectors.json"
NOW = 1700000000
ARTICLE_A = x.HttpRequestForBinding(method="GET", url=ARTICLE_A_URL)


def _vectors():
    return load_shared(VECTORS_FILE)


def _reason(fn) -> str:
    with pytest.raises(x.X402LnbtcError) as info:
        fn()
    return info.value.reason


def _select(document, request=ARTICLE_A, now=NOW, skew=60):
    return x.select_offer(b64_json(document), request, now=now, skew=skew)


# ------------------------------------------------------------------------------ JCS
class TestJcs:
    def test_sorts_members_by_utf16_code_units(self):
        # U+10000 (surrogate pair D800 DC00) sorts BEFORE U+FFFF in UTF-16 order.
        assert x.jcs_canonicalize({"￿": 1, "\U00010000": 2, "a": 3}) == '{"a":3,"\U00010000":2,"￿":1}'

    def test_string_escaping(self):
        assert x.jcs_canonicalize("\"\\\b\f\n\r\t\u0001\u001f\u007fé") == '"\\"\\\\\\b\\f\\n\\r\\t\\u0001\\u001f\u007fé"'

    @pytest.mark.parametrize(
        "value, expected",
        [
            (0.0, "0"), (-0.0, "0"), (1.0, "1"), (1e21, "1e+21"), (1e20, "100000000000000000000"),
            (1.5e-7, "1.5e-7"), (0.000001, "0.000001"), (123.456, "123.456"), (-5e-324, "-5e-324"),
            (1.7976931348623157e308, "1.7976931348623157e+308"), (9007199254740991, "9007199254740991"),
            (333333333.3333333, "333333333.3333333"), (1e-7, "1e-7"),
        ],
    )
    def test_numbers_follow_ecmascript(self, value, expected):
        assert x.jcs_canonicalize(value) == expected

    @pytest.mark.parametrize("value", [float("nan"), float("inf"), 2**53, "\ud800"])
    def test_rejects_outside_data_model(self, value):
        with pytest.raises(ValueError):
            x.jcs_canonicalize(value)

    def test_duplicate_members_rejected_by_parser(self):
        with pytest.raises(ValueError):
            x.parse_json_strict('{"a":1,"a":2}')

    def test_mcp_binding_vectors(self):
        """JCS over the mcp:1 binding object (this client never pays mcp:1, but the MCP
        vectors are the spec's richest JCS coverage: numbers, Unicode, member order)."""
        for case in _vectors()["mcp_binding"]:
            inp = case["input"]
            try:
                params = x.parse_json_strict(inp["params_json"]) if "params_json" in inp else inp["params"]
                digest, canonical = _mcp_hash(inp["server"], params, inp["bound_metadata"])
                outcome = {"request_hash": digest, "canonical_description": canonical}
            except (ValueError, x.X402LnbtcError):
                outcome = {"error": "invalid_exact_lnbtc_request_binding"}
            _assert_outcome(case, outcome)


def _mcp_hash(server, params, bound_metadata):
    """Test-side mcp:1 binding (spec § MCP Profile) built on the production JCS."""
    if not isinstance(params, dict):
        raise ValueError("params")
    name = params.get("name")
    if not isinstance(name, str) or not name:
        raise ValueError("name")
    arguments = params.get("arguments", {})
    if not isinstance(arguments, dict):
        raise ValueError("arguments")
    meta = params.get("_meta", {})
    if not isinstance(meta, dict):
        raise ValueError("_meta")
    if "#" in server or "@" in server:
        raise ValueError("server")
    previous = None
    metadata = []
    for item in bound_metadata:
        if not item or item in ("x402/payment", "progressToken"):
            raise ValueError("metadata name")
        if previous is not None and item.encode("utf-16-be") <= previous.encode("utf-16-be"):
            raise ValueError("metadata order")
        previous = item
        if item in meta:
            value_hash = hashlib.sha256(b"\x01" + x.jcs_canonicalize(meta[item]).encode("utf-8")).hexdigest()
        else:
            value_hash = hashlib.sha256(b"\x00").hexdigest()
        metadata.append({"name": item, "valueHash": value_hash})
    binding = {
        "domain": "x402:exact:lnbtc:bolt11:mcp:1",
        "server": server,
        "method": "tools/call",
        "name": name,
        "arguments": arguments,
        "metadata": metadata,
    }
    canonical = x.jcs_canonicalize(binding)
    return hashlib.sha256(canonical.encode("utf-8")).hexdigest(), canonical


def _assert_outcome(case, outcome):
    expect = case["expect"]
    if "open" in expect:
        # The spec leaves this undecided: any listed outcome is acceptable, and the
        # forbidden hash must never be produced.
        allowed = list(expect["outcomes"].values())
        assert any(
            all(outcome.get(k) == v for k, v in option.items() if k in ("request_hash", "error"))
            for option in allowed
        ), case["id"]
        if "forbidden_request_hash" in expect:
            assert outcome.get("request_hash") != expect["forbidden_request_hash"], case["id"]
        return
    if "error" in expect:
        assert outcome.get("error") == expect["error"], case["id"]
    else:
        assert outcome.get("request_hash") == expect["request_hash"], case["id"]
        if "canonical_description" in expect:
            assert outcome.get("canonical_description") == expect["canonical_description"], case["id"]


# --------------------------------------------------------------------------- http:1
class TestHttpBinding:
    def test_spec_digest_for_article_a(self):
        digest, canonical = x.compute_http_request_hash(ARTICLE_A, [])
        assert digest == ARTICLE_A_HASH
        assert canonical == (
            '{"bodyHash":"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",'
            '"domain":"x402:exact:lnbtc:bolt11:http:1","headers":[],"method":"GET",'
            '"url":"https://api.example.com/article/A"}'
        )

    def test_shared_http_binding_vectors(self):
        for case in _vectors()["http_binding"]:
            inp = case["input"]
            request = x.HttpRequestForBinding(
                method=inp["method"],
                url=inp["url"],
                body=bytes.fromhex(inp["body_hex"]),
                header_lines=[(n, v) for n, v in inp["header_lines"]],
            )
            try:
                digest, canonical = x.compute_http_request_hash(request, inp["bound_headers"])
                outcome = {"request_hash": digest, "canonical_description": canonical}
            except x.X402LnbtcError as e:
                outcome = {"error": e.reason}
            _assert_outcome(case, outcome)

    def test_port_zero_is_refused(self):
        """Open question http-port-zero: this client picks "reject"."""
        request = x.HttpRequestForBinding(method="GET", url="https://api.example.com:0/a")
        assert _reason(lambda: x.compute_http_request_hash(request, [])) == "invalid_exact_lnbtc_request_binding"


# ------------------------------------------------------------------------- BOLT11
class TestStrictBolt11:
    def test_decodes_spec_invoice_and_recovers_signer(self):
        decoded = x.decode_bolt11_strict(requirement()["extra"]["invoice"])
        assert decoded.currency == "bc"
        assert decoded.amount_msat == 25000
        assert decoded.timestamp == NOW
        assert decoded.expiry == 300
        assert decoded.payment_hash.hex() == hashlib.sha256(bytes.fromhex(SPEC_PREIMAGE)).hexdigest()
        assert [h.hex() for h in decoded.description_hashes] == [ARTICLE_A_HASH]
        assert decoded.signer.hex() == PAY_TO_1

    def test_payee_field_must_match_signature(self):
        forged = encode_invoice(payee=bytes.fromhex(PAY_TO_1), key=TEST_KEY_2)
        assert _reason(lambda: x.decode_bolt11_strict(forged)) == "invalid_exact_lnbtc_invoice_decode_failed"

    def test_amountless_invoice_is_refused(self):
        assert _reason(lambda: x.decode_bolt11_strict(encode_invoice(hrp="lnbc"))) == "invalid_exact_lnbtc_invoice_decode_failed"

    def test_default_expiry_is_3600(self):
        assert x.decode_bolt11_strict(encode_invoice(expiry=None)).expiry == 3600


# ------------------------------------------------------------------- client checks
class TestClientVectors:
    def test_shared_client_cases(self):
        """The spec's `client` cases. Pre-payment cases go through select_offer; payer-result
        cases go through verify_preimage where this client's wallet interface can express
        them (it returns a preimage, not an invoice/amount echo)."""
        vectors = _vectors()["client"]
        for case in vectors["cases"]:
            doc = apply_patch(vectors["base"], case["patch"])
            intended = doc["intended_request"]
            expect = case["expect"]
            if intended["profile"] != "http:1":
                # This client only makes HTTP requests; an MCP intended request cannot occur.
                continue
            http = intended["http"]
            request = x.HttpRequestForBinding(
                method=http["method"], url=http["url"], body=bytes.fromhex(http["body_hex"]),
                header_lines=[(n, v) for n, v in http["header_lines"]],
            )
            try:
                offer = x.select_offer(
                    b64_json(doc["payment_required"]), request, now=case["now"], skew=case["skew"]
                )
            except x.X402LnbtcError as e:
                outcome = {"error": e.reason, "payer_called": False}
            else:
                payer = doc["payer_result"]
                if payer["invoice"] != offer.invoice or payer["payment_hash"] != offer.payment_hash or payer["amount_msat"] != str(offer.amount_msat):
                    # Adapter-echo checks (payer-other-invoice/-payment-hash/-amount): this
                    # client's wallet returns only a preimage, so those fields cannot differ;
                    # the preimage hash check below still binds the proof to the invoice.
                    continue
                if payer["status"] != "paid":
                    continue  # pending / failed wallet outcomes are covered in test_x402_client.py
                try:
                    outcome = {"preimage": x.verify_preimage(payer["preimage"], offer.payment_hash)}
                except x.X402LnbtcError as e:
                    outcome = {"error": e.reason, "payer_called": True}
            if "open" in expect:
                assert any(outcome == option for option in expect["outcomes"].values()), case["id"]
                # This client's choice for client-expiry-boundary is "reject".
                if expect["open"] == "client-expiry-boundary":
                    assert outcome.get("error") == "invalid_exact_lnbtc_invoice_expired"
            elif case["id"] == "payer-preimage-uppercase":
                # Deliberate deviation: an uppercase-hex preimage is the same 32 bytes, so it
                # is normalized to lowercase (the payload is always lowercase) before the hash
                # check. The vector's uppercase value is also the WRONG preimage, so it is
                # still refused after payment — by the hash check instead of the format check.
                assert outcome == {"error": "invalid_exact_lnbtc_payer_preimage_hash_mismatch", "payer_called": True}
            else:
                assert outcome == expect, case["id"]

    def test_hostile_seller_table(self):
        """Facilitator vectors replayed as challenges a hostile seller could send."""
        vectors = _vectors()["facilitator_settle"]
        table = load_shared("x402-lnbtc-client-hostile-cases.json")["cases"]
        by_id = {c["id"]: c for c in vectors["cases"]}
        assert set(table) <= set(by_id)
        for case_id, expected in table.items():
            step = by_id[case_id]["steps"][0]
            doc = apply_patch(vectors["base"], step["patch"])
            offered = doc["requirements"]
            accepted_invoice = doc["payload"]["accepted"].get("extra", {}).get("invoice")
            if any(p["path"] == "/payload/accepted/extra/invoice" for p in step["patch"]):
                offered = json.loads(json.dumps(offered))
                offered.setdefault("extra", {})["invoice"] = accepted_invoice
            document = payment_required([offered])
            try:
                _select(document, now=step["now"], skew=step["skew"])
                outcome = "valid"
            except x.X402LnbtcError as e:
                outcome = e.reason
            assert outcome == expected, case_id


class TestHostileSeller:
    """Explicit hostile-seller cases with freshly signed invoices."""

    def _doc(self, **req_overrides):
        return payment_required([requirement(**req_overrides)])

    def _with_invoice(self, **invoice_kwargs):
        req = requirement()
        req["extra"]["invoice"] = encode_invoice(**invoice_kwargs)
        return payment_required([req])

    def test_spec_example_is_accepted(self):
        offer = _select(self._doc())
        assert offer.amount_msat == 25000 and offer.amount_sats == 25
        assert offer.network == LNBTC_MAINNET and offer.scheme == "exact"
        assert offer.payment_hash == hashlib.sha256(bytes.fromhex(SPEC_PREIMAGE)).hexdigest()

    def test_invoice_for_more_than_quoted(self):
        assert _reason(lambda: _select(self._with_invoice(hrp="lnbc2500n"))) == "invalid_exact_lnbtc_invoice_amount_mismatch"

    def test_quote_and_invoice_both_inflated_still_bound_by_amount(self):
        doc = payment_required([requirement(amount="2500000")])
        doc["accepts"][0]["extra"]["invoice"] = encode_invoice(hrp="lnbc25u")
        offer = _select(doc)
        assert offer.amount_sats == 2500  # what maxSats / the budget will see

    def test_signed_by_someone_else(self):
        assert _reason(lambda: _select(self._with_invoice(key=TEST_KEY_2))) == "invalid_exact_lnbtc_invoice_payee_mismatch"

    def test_payto_names_the_attacker_key_but_invoice_is_for_other_request(self):
        other = hashlib.sha256(b"other request").digest()
        assert _reason(lambda: _select(self._with_invoice(description_hash=other))) == "invalid_exact_lnbtc_invoice_request_mismatch"

    def test_invoice_bound_to_another_request_with_echoed_hash(self):
        """Replayed invoice for article B, with requestHash echoing B: our own hash of the
        request we send (article A) catches it before the invoice is even looked at."""
        b_hash = bytes.fromhex("4a99860f75eed1ea8178a5db488e044173bc570c8a6210f2c8590cdf8622d509")
        req = requirement()
        req["extra"]["requestHash"] = b_hash.hex()
        req["extra"]["invoice"] = encode_invoice(description_hash=b_hash)
        assert _reason(lambda: _select(payment_required([req]))) == "invalid_exact_lnbtc_request_mismatch"

    def test_expiry_mismatch(self):
        assert _reason(lambda: _select(self._with_invoice(expiry=600))) == "invalid_exact_lnbtc_invoice_expiry_mismatch"

    def test_inline_description(self):
        assert _reason(lambda: _select(self._with_invoice(description_hash=None, description="article A"))) == "invalid_exact_lnbtc_invoice_description"

    def test_expired(self):
        assert _reason(lambda: _select(self._doc(), now=NOW + 300)) == "invalid_exact_lnbtc_invoice_expired"

    def test_created_in_future_beyond_skew(self):
        assert _reason(lambda: _select(self._doc(), now=NOW - 61)) == "invalid_exact_lnbtc_invoice_created_in_future"
        _select(self._doc(), now=NOW - 60)  # boundary is valid

    def test_testnet_is_refused(self):
        assert _reason(lambda: _select(self._doc(network="lnbtc:000000000933ea01ad0ee984209779ba"))) == "unsupported_network"

    def test_wrong_scheme_asset_flow_method(self):
        assert _reason(lambda: _select(self._doc(scheme="upto"))) == "unsupported_scheme"
        assert _reason(lambda: _select(self._doc(asset="SAT"))) == "invalid_exact_lnbtc_asset"
        for flow in (None, "authorization"):
            req = requirement()
            if flow is None:
                del req["extra"]["paymentFlow"]
            else:
                req["extra"]["paymentFlow"] = flow
            assert _reason(lambda req=req: _select(payment_required([req]))) == "invalid_exact_lnbtc_payment_flow"
        req = requirement()
        req["extra"]["assetTransferMethod"] = "keysend"
        assert _reason(lambda: _select(payment_required([req]))) == "invalid_exact_lnbtc_asset_transfer_method"
        req = requirement()
        del req["extra"]["assetTransferMethod"]  # omitted defaults to bolt11
        _select(payment_required([req]))

    def test_binding_profile_rules_never_fall_back(self):
        for profile in (None, "http:2", "HTTP:1"):
            req = requirement()
            if profile is None:
                del req["extra"]["requestBindingProfile"]
            else:
                req["extra"]["requestBindingProfile"] = profile
            assert _reason(lambda req=req: _select(payment_required([req]))) == "invalid_exact_lnbtc_request_binding"
        req = requirement()
        req["extra"]["requestBindingProfile"] = "mcp:1"
        req["extra"]["requestBindingParams"] = {"server": "https://api.example.com/mcp", "metadata": []}
        assert _reason(lambda: _select(payment_required([req]))) == "invalid_exact_lnbtc_request_mismatch"
        req = requirement()
        req["extra"]["requestBindingParams"] = {"headers": [], "extra": 1}
        assert _reason(lambda: _select(payment_required([req]))) == "invalid_exact_lnbtc_request_binding"

    def test_unknown_x402_version(self):
        for version in (1, 3, "2", 2.0):
            doc = payment_required([requirement()], version=version)
            assert _reason(lambda doc=doc: _select(doc)) == "unsupported_x402_version"

    def test_non_lightning_only_challenge(self):
        evm = {"scheme": "exact", "network": "eip155:8453", "amount": "1000", "asset": "0xabc", "payTo": "0xdef", "maxTimeoutSeconds": 60}
        with pytest.raises(x.X402NoLightningOptionError):
            _select(payment_required([evm]))

    def test_non_lightning_options_are_ignored(self):
        evm = {"scheme": "exact", "network": "eip155:8453", "amount": "1", "asset": "0xabc", "payTo": "0xdef", "maxTimeoutSeconds": 60}
        offer = _select(payment_required([evm, requirement()]))
        assert offer.amount_msat == 25000

    def test_bound_header_value_must_match_what_is_sent(self):
        req = requirement()
        req["extra"]["requestBindingParams"] = {"headers": ["accept"]}
        sent = x.HttpRequestForBinding(method="GET", url=ARTICLE_A_URL, header_lines=[("Accept", "application/json")])
        digest, _ = x.compute_http_request_hash(sent, ["accept"])
        req["extra"]["requestHash"] = digest
        req["extra"]["invoice"] = encode_invoice(description_hash=bytes.fromhex(digest))
        offer = x.select_offer(b64_json(payment_required([req])), sent, now=NOW)
        assert offer.request_hash == digest
        other = x.HttpRequestForBinding(method="GET", url=ARTICLE_A_URL, header_lines=[("Accept", "text/html")])
        assert _reason(lambda: x.select_offer(b64_json(payment_required([req])), other, now=NOW)) == "invalid_exact_lnbtc_request_mismatch"

    def test_garbage_header(self):
        assert _reason(lambda: x.select_offer("not base64!!", ARTICLE_A, now=NOW)) == "invalid_payment_required"
        assert _reason(lambda: x.select_offer(b64_json([1]), ARTICLE_A, now=NOW)) == "invalid_payment_required"


class TestAfterPayment:
    def test_preimage_checks(self):
        offer = _select(payment_required([requirement()]))
        assert x.verify_preimage(SPEC_PREIMAGE.upper(), offer.payment_hash) == SPEC_PREIMAGE
        assert _reason(lambda: x.verify_preimage(None, offer.payment_hash)) == "invalid_exact_lnbtc_payer_preimage_required"
        assert _reason(lambda: x.verify_preimage("zz" * 32, offer.payment_hash)) == "invalid_exact_lnbtc_payer_preimage_malformed"
        assert _reason(lambda: x.verify_preimage("42" * 32, offer.payment_hash)) == "invalid_exact_lnbtc_payer_preimage_hash_mismatch"

    def test_payment_signature_echoes_requirement_unmodified(self):
        req = requirement()
        req["extra"]["merchantNote"] = {"z": 1, "a": [True, None]}  # server-declared extra
        offer = _select(payment_required([req]))
        header = x.build_payment_signature(offer, SPEC_PREIMAGE)
        import base64

        decoded = json.loads(base64.b64decode(header))
        assert decoded == {"x402Version": 2, "accepted": req, "payload": {"preimage": SPEC_PREIMAGE}}

    def test_payment_response_parsing_is_tolerant(self):
        ok = b64_json({"success": True, "transaction": "ab" * 32, "network": LNBTC_MAINNET})
        assert x.parse_payment_response(ok) == {"success": True, "transaction": "ab" * 32, "network": LNBTC_MAINNET}
        assert x.parse_payment_response("%%%") is None
        assert x.parse_payment_response(None) is None
        assert x.parse_payment_response(b64_json([1])) is None


class TestLiveChallengeFixture:
    def test_bitrefill_challenge_validates_at_capture_time(self):
        """Read-only capture of a live mainnet seller's 402 (nothing was paid)."""
        fixture = load_shared("x402-bitrefill-challenge.json")
        request = x.HttpRequestForBinding(method=fixture["method"], url=fixture["url"])
        offer = x.select_offer(fixture["payment_required"], request, now=fixture["captured_at_unix"])
        assert offer.network == fixture["expect"]["network"]
        assert offer.amount_msat == fixture["expect"]["amount_msat"]
        assert offer.amount_sats == fixture["expect"]["amount_sats"]
        # Five minutes later the same invoice must be refused as expired.
        assert _reason(
            lambda: x.select_offer(fixture["payment_required"], request, now=fixture["captured_at_unix"] + 3600)
        ) == "invalid_exact_lnbtc_invoice_expired"


# ------------------------------------------------------------- strictness / parity
class TestStrictnessParity:
    """Shared with the .NET port (shared/x402-lnbtc-strictness-cases.json) plus generated
    cases. Nothing is paid in any of them; the ports must agree on every refusal."""

    def test_shared_strictness_cases(self):
        for case in load_shared("x402-lnbtc-strictness-cases.json")["cases"]:
            req = apply_patch(requirement(), case["patch"])
            try:
                _select(payment_required([req]))
                outcome = "valid"
            except x.X402LnbtcError as e:
                outcome = e.reason
            assert outcome == case["expect"], case["id"]

    def test_deeply_nested_payment_required_is_a_normal_refusal(self):
        header = base64.b64encode(("[" * 5000 + "]" * 5000).encode()).decode()
        assert _reason(lambda: x.select_offer(header, ARTICLE_A, now=NOW)) == "invalid_payment_required"

    def test_nesting_just_inside_the_cap_is_parsed(self):
        doc = payment_required([requirement()])
        doc["deep"] = json.loads("[" * 60 + "]" * 60)
        _select(doc)

    def test_oversized_payment_required_is_refused(self):
        doc = payment_required([requirement()])
        doc["padding"] = "a" * 70_000
        assert _reason(lambda: _select(doc)) == "invalid_payment_required"

    def test_invalid_utf8_payment_required_is_refused(self):
        header = base64.b64encode(b'{"x402Version":2,"accepts":[1],"r":"\xff"}').decode()
        assert _reason(lambda: x.select_offer(header, ARTICLE_A, now=NOW)) == "invalid_payment_required"

    def test_base64_with_embedded_whitespace_is_refused(self):
        header = b64_json(payment_required([requirement()]))
        aligned = header[:40] + "    " + header[40:]  # length stays a multiple of 4
        assert _reason(lambda: x.select_offer(aligned, ARTICLE_A, now=NOW)) == "invalid_payment_required"
        spaced = header[:40] + " " + header[40:80] + "\n" + header[80:]
        assert _reason(lambda: x.select_offer(spaced, ARTICLE_A, now=NOW)) == "invalid_payment_required"

    def test_payment_response_never_raises(self):
        hostile = [
            base64.b64encode(("[" * 5000).encode()).decode(),
            base64.b64encode(("[" * 5000 + "]" * 5000).encode()).decode(),
            base64.b64encode(b'{"transaction":"' + b"a" * 1_000_000 + b'"}').decode(),
            base64.b64encode(b'{"transaction":"\xff\xfe"}').decode(),
            base64.b64encode(b'{"transaction":"\ud800"}').decode(),
            "!!!not base64!!!",
        ]
        for value in hostile:
            result = x.parse_payment_response(value)
            assert result is None or isinstance(result, dict)

    def test_lone_surrogate_requirement_is_echoed_as_an_escape(self):
        req = requirement()
        req["extra"]["note"] = "\ud800"
        offer = _select(payment_required([req]))
        header = x.build_payment_signature(offer, SPEC_PREIMAGE)
        text = base64.b64decode(header).decode("utf-8")
        # The seller's own text (json.dumps with ", " / ": ") is echoed byte for byte.
        assert r'"note": "\ud800"' in text
        assert json.loads(text)["accepted"]["extra"]["note"] == "\ud800"


class TestEchoParity:
    """shared/x402-lnbtc-echo-cases.json: PaymentPayload.accepted is the chosen element's
    ORIGINAL text, byte for byte, in both ports; a number that overflows a double is refused
    before paying."""

    def test_shared_echo_cases(self):
        for case in load_shared("x402-lnbtc-echo-cases.json")["cases"]:
            header = base64.b64encode(case["payment_required_text"].encode("utf-8")).decode("ascii")
            if case["expect"] != "echo":
                assert _reason(lambda h=header: x.select_offer(h, ARTICLE_A, now=NOW)) == case["expect"], case["id"]
                continue
            offer = x.select_offer(header, ARTICLE_A, now=NOW)
            sent = base64.b64decode(x.build_payment_signature(offer, SPEC_PREIMAGE)).decode("utf-8")
            assert sent == (
                '{"x402Version":2,"accepted":' + case["expect_accepted_text"]
                + ',"payload":{"preimage":"' + SPEC_PREIMAGE + '"}}'
            ), case["id"]
