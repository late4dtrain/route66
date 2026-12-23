import hashlib
import json
import unittest
from itertools import count
from unittest.mock import Mock, patch
from urllib.parse import parse_qs, urlsplit

import state_drill


SUBSCRIPTION = "abcdef01-1111-2222-3333-444444444444"
RUN = "ci-123-1"
CONTAINER = "shared-state"
PREFIX = f"route66/{SUBSCRIPTION}/"
GUARDS = PREFIX + "records/guards/"
KEY = PREFIX + RUN + ".tfstate"
MARKER = PREFIX + f"probes/{RUN}-lease.txt"
NONCE = "e7" * 16
DENIED = (403, "AuthorizationPermissionMismatch", None, b"")


class StateDrillTests(unittest.TestCase):
    def setUp(self):
        self.backend = self.enterContext(patch.object(state_drill, "run_backend"))
        self.enterContext(patch.object(state_drill, "print", create=True))

    def exercise(self, *, other="adjacent", tamper=False, changes=None, outside=DENIED, occupied=None,
                 conflict=(412, "LeaseIdMissing"), stale=(412, "ConditionNotMet"), release=200,
                 after=KEY, readback=None, claimed=False):
        targets = state_drill.fixtures(SUBSCRIPTION, NONCE, other)
        etags = [f'"0x{idx:016X}"' for idx in range(len(targets))]
        manifest = dict(nonce=NONCE, other=other, guards=hashlib.sha256(b"").hexdigest(), etags=etags)
        payload = json.dumps(manifest | (changes or {})).encode()
        digest = hashlib.sha256(payload).hexdigest()
        manifest_path = PREFIX + f"probes/{digest}.json"
        names = {manifest_path, PREFIX + f"probes/{RUN}.txt"}
        if occupied:
            names.add(occupied)
        self.backend.side_effect = lambda *_: names.add(after)
        self.checked = set()
        self.listed = set()
        self.lease = None
        self.released = False
        self.conditional = set()
        blob, version = None, None
        revisions = count(1)

        def listing(query):
            prefix = query["prefix"][0]
            self.listed.add(prefix)
            if not prefix.startswith(PREFIX):
                return DENIED
            matching = sorted(n for n in names if n.startswith(prefix))
            start = int(query.get("marker", ["0"])[0])
            marker = str(start + 1) if len(matching) > start + 1 else ""
            rows = "".join(f"<Blob><Name>{n}</Name></Blob>" for n in matching[start:start + 1])
            xml = (f"<EnumerationResults><Prefix>{prefix}</Prefix><Blobs>{rows}</Blobs>"
                   f"<NextMarker>{marker}</NextMarker></EnumerationResults>")
            return 200, None, None, xml.encode()

        def request(method, path, *, body=None, headers=None, other=None):
            nonlocal blob, version
            target_url = urlsplit(path)
            name, query = target_url.path, parse_qs(target_url.query)
            headers = headers or {}
            if path == PREFIX + f"probes/{digest}.used":
                self.assertEqual(method, "PUT")
                self.assertEqual(headers["If-None-Match"], "*")
                self.assertEqual(body, RUN.encode())
                return (412 if claimed else 201), None, None, b""
            if not name:
                self.assertEqual(method, "GET")
                self.assertEqual(["container"], query["restype"])
                self.assertEqual(["list"], query["comp"])
                return listing(query)
            if other is not None or not name.startswith(PREFIX):
                target = (other, name.removesuffix(".new"))
                self.assertIn(target, targets)
                if name.endswith(".new"):
                    self.assertEqual(headers["If-None-Match"], "*")
                    operation = "create"
                else:
                    self.assertEqual(headers["If-Match"], etags[targets.index(target)])
                    operation = query.get("comp", [method])[0]
                self.checked.add((target, operation))
                return outside
            if name == manifest_path:
                self.assertEqual(method, "GET")
                return 200, None, '"manifest"', payload + b" " if tamper else payload
            self.assertEqual(name, MARKER)
            if method == "GET":
                return 200, None, readback or version, blob
            self.assertEqual(method, "PUT")
            if query.get("comp") == ["lease"]:
                if headers["x-ms-lease-action"] == "acquire":
                    self.assertTrue(15 <= int(headers["x-ms-lease-duration"]) <= 60)
                    self.lease = headers["x-ms-proposed-lease-id"]
                    return 201, None, version, b""
                self.assertEqual(headers["x-ms-lease-action"], "release")
                self.assertEqual(headers["x-ms-lease-id"], self.lease)
                self.released = True
                self.lease = None
                return release, None, version, b""
            if self.lease and "x-ms-lease-id" not in headers:
                self.conditional.add("competing")
                return conflict + (None, b"")
            if "If-Match" in headers and headers["If-Match"] != version:
                self.conditional.add("stale")
                return stale + (None, b"")
            if version is None:
                self.assertEqual(headers["If-None-Match"], "*")
                names.add(name)
            if self.lease:
                self.assertEqual(headers["x-ms-lease-id"], self.lease)
                self.conditional.add("metadata" if query else "content")
            version = f'"0x{next(revisions):016X}"'
            if query.get("comp") == ["metadata"]:
                return 200, None, version, b""
            blob = body
            return 201, None, version, b""

        state_drill.run_drill(SUBSCRIPTION, RUN, CONTAINER, digest, request)

    def test_scoped_access_lease_and_paged_listing_precede_backend(self):
        self.exercise()
        self.assertTrue(self.released)
        self.assertTrue({"metadata", "content", "competing", "stale"} <= self.conditional)
        self.assertTrue({GUARDS, PREFIX, KEY} <= self.listed)
        for key in ("bootstrap", "access-main", "access-release"):
            self.assertIn(f"route66-admin/{SUBSCRIPTION}/{key}.tfstate", self.listed)
        leaf = f"probes/route66-isolation-{NONCE}.txt"
        targets = [(None, f"route66-admin/{SUBSCRIPTION}/{leaf}"),
                   (None, f"route66/{SUBSCRIPTION}x/{leaf}"),
                   (None, f"Route66/{SUBSCRIPTION}/{leaf}"), ("adjacent", PREFIX + leaf)]
        self.assertEqual({(target, op) for target in targets
                          for op in ("GET", "HEAD", "PUT", "create", "lease", "metadata")}, self.checked)
        self.backend.assert_called_once_with(SUBSCRIPTION, RUN)

    def test_no_neighbour_container(self):
        self.exercise(other=None)
        self.assertFalse(any(other for (other, _), _ in self.checked))
        self.backend.assert_called_once_with(SUBSCRIPTION, RUN)

    def test_claimed_inventory_cannot_be_reused(self):
        with self.assertRaises(ValueError):
            self.exercise(claimed=True)
        self.assertFalse(self.checked)
        self.backend.assert_not_called()

    def test_rejects_unsafe_input_before_contacting_storage(self):
        request = Mock()
        for run, digest in (("ci-123-2", "a" * 64), ("../access-main", "a" * 64), (RUN, "../access-main")):
            with self.subTest(run=run, digest=digest), self.assertRaises(ValueError):
                state_drill.run_drill(SUBSCRIPTION, run, CONTAINER, digest, request)
        request.assert_not_called()
        self.backend.assert_not_called()

    def test_listing_rejects_leaks_duplicates_and_incomplete_pagination(self):
        for names, marker in ((["unrelated/key"], "<NextMarker/>"), ([KEY, KEY], "<NextMarker/>"),
                              ([KEY], ""), ([KEY], "<NextMarker>repeated</NextMarker>")):
            rows = "".join(f"<Blob><Name>{n}</Name></Blob>" for n in names)
            xml = (f"<EnumerationResults><Prefix>{PREFIX}</Prefix><Blobs>{rows}</Blobs>"
                   f"{marker}</EnumerationResults>")
            request = Mock(return_value=(200, None, None, xml.encode()))
            with self.subTest(names=names, marker=marker), self.assertRaises(ValueError):
                state_drill._list(request, PREFIX)
            self.assertLessEqual(request.call_count, 2)

    def test_rejects_untrusted_or_misdirected_manifest_before_neighbour_requests(self):
        for changes in (dict(nonce="../state"), dict(other=CONTAINER), dict(other="bad/target"),
                        dict(etags=["*"]), dict(etags=["*"] * 4), dict(path=KEY), None):
            with self.subTest(changes=changes), self.assertRaises(ValueError):
                self.exercise(changes=changes, tamper=changes is None)
            self.assertFalse(self.checked)
        self.backend.assert_not_called()

    def test_neighbour_success_or_unrelated_error_does_not_prove_isolation(self):
        for status, code in ((200, None), (404, "BlobNotFound"), (403, "AuthenticationFailed")):
            with self.subTest(status=status), self.assertRaises(ValueError):
                self.exercise(outside=(status, code, None, b""))
        self.backend.assert_not_called()

    def test_occupied_key_or_changed_guard_inventory_prevents_terraform(self):
        for change in (dict(occupied=KEY), dict(occupied=KEY + "env:other"), dict(changes={"guards": "b" * 64})):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.exercise(**change)
        self.backend.assert_not_called()

    def test_backend_must_leave_the_expected_state_key_only(self):
        with self.assertRaises(ValueError):
            self.exercise(after=KEY + "env:wrong")
        self.backend.assert_called_once_with(SUBSCRIPTION, RUN)

    def test_failed_competition_proof_releases_lease_and_blocks_terraform(self):
        for conflict in ((201, None), (412, "ConditionNotMet")):
            with self.subTest(conflict=conflict), self.assertRaises(ValueError):
                self.exercise(conflict=conflict)
            self.assertTrue(self.released)
        self.backend.assert_not_called()

    def test_stale_write_or_release_anomalies_stop_the_drill(self):
        for change in (dict(stale=(201, None)), dict(stale=(412, "LeaseIdMissing")),
                       dict(release=409), dict(readback='"different"')):
            with self.subTest(change=change), self.assertRaises(ValueError):
                self.exercise(**change)
        self.backend.assert_not_called()
