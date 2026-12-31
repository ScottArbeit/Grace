# Test generated GetBranch and setSaveDays operations over loopback with Grace-serialized responses.
import copy
import importlib
import json
import pkgutil
import re
import sys
import threading
import unittest
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from uuid import UUID

import grace_sdk
from grace_sdk._generated.openapi import ApiClient, BranchesApi, Configuration, GetBranchParameters
from grace_sdk._generated.openapi import RepositoriesApi, SetSaveDaysParameters
from grace_sdk._generated.openapi.models.reference_api_dto import ReferenceApiDto
from grace_sdk._generated.openapi.models.reference_default_sentinel import ReferenceDefaultSentinel
from grace_sdk._generated.openapi.models.typed_reference_api_dto import TypedReferenceApiDto

ZERO = "00000000-0000-0000-0000-000000000000"
HASH_PATTERN = re.compile(r"^[a-f0-9]{64}$")
RETIRED_PROTOTYPE_PACKAGE = "grace_generated_openapi_probe"

OWNER_ID = "00000000-0000-4000-8000-000000000003"
ORGANIZATION_ID = "00000000-0000-4000-8000-000000000004"
REPOSITORY_ID = "00000000-0000-4000-8000-000000000005"
BRANCH_ID = "00000000-0000-4000-8000-000000000002"

ENVELOPE = json.loads(
    (Path(__file__).resolve().parents[4] / "test-vectors/sdk/branch-no-commit.json").read_text(encoding="utf-8")
)
PROMOTION = ENVELOPE["ReturnValue"]["LatestPromotion"]
ABSENT = ENVELOPE["ReturnValue"]["LatestCommit"]


def branch_envelope(**overrides):
    """Keep mutations local to a copy of the Grace-serialized response."""
    envelope = copy.deepcopy(ENVELOPE)
    envelope["ReturnValue"].update(overrides)
    return envelope


def read_latest_slot(name, slot):
    """Reads one type-specific latest slot from the generated model. A real Reference has a non-zero ReferenceId and both
    hashes; absence is the canonical ReferenceDto.Default value, which the generated sentinel model checks field by
    field. Anything else, including a zero ReferenceId with real hashes, fails."""
    if not isinstance(slot, TypedReferenceApiDto):
        raise ValueError(f"{name} was not decoded as a Reference.")

    instance = slot.actual_instance
    if isinstance(instance, ReferenceDefaultSentinel):
        return None

    if not isinstance(instance, ReferenceApiDto):
        raise ValueError(f"{name} has no ReferenceId.")

    if instance.reference_id == UUID(ZERO):
        raise ValueError(f"{name} has a zero ReferenceId but is not the canonical absent Reference.")

    if not HASH_PATTERN.match(instance.sha256_hash or "") or not HASH_PATTERN.match(instance.blake3_hash or ""):
        raise ValueError(f"{name} is a real Reference without both hashes.")

    if not isinstance(instance.created_at, datetime):
        raise ValueError(f"{name} CreatedAt was not decoded as a date.")

    return {
        "referenceId": str(instance.reference_id),
        "sha256Hash": instance.sha256_hash,
        "blake3Hash": instance.blake3_hash,
    }


def read_branch(return_value):
    branch = return_value.return_value
    if branch is None or branch.branch_id is None:
        raise ValueError("GetBranch response did not decode a BranchId.")

    return {
        "branchId": str(branch.branch_id),
        "latestPromotion": read_latest_slot("LatestPromotion", branch.latest_promotion),
        "latestCommit": read_latest_slot("LatestCommit", branch.latest_commit),
    }


class JsonEndpoint:
    """Serves one JSON response body to every POST and records each request."""

    def __init__(self, response_body):
        self.requests = []
        endpoint = self

        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):
                length = int(self.headers.get("Content-Length", "0"))
                endpoint.requests.append(
                    {
                        "method": self.command,
                        "path": self.path,
                        "contentType": self.headers.get("Content-Type"),
                        "body": json.loads(self.rfile.read(length).decode("utf-8")),
                    }
                )
                payload = json.dumps(response_body).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)

            def log_message(self, format, *args):
                pass

        self._server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self._thread = threading.Thread(target=self._server.serve_forever, daemon=True)

    def __enter__(self):
        self._thread.start()
        host, port = self._server.server_address
        self.client = ApiClient(Configuration(host=f"http://{host}:{port}"))
        return self

    def __exit__(self, *exc_info):
        self._server.shutdown()
        self._server.server_close()
        self._thread.join()


SELECTION = GetBranchParameters(
    OwnerId=OWNER_ID, OrganizationId=ORGANIZATION_ID, RepositoryId=REPOSITORY_ID, BranchId=BRANCH_ID
)


class InstalledPackageTests(unittest.TestCase):
    def test_grace_sdk_is_imported_from_the_installed_wheel(self):
        package_path = Path(grace_sdk.__file__).resolve()
        self.assertTrue(
            package_path.is_relative_to(Path(sys.prefix).resolve()),
            f"grace_sdk was imported from {package_path}, not from the environment at {sys.prefix}.",
        )

    def test_no_module_depends_on_the_retired_prototype_package(self):
        package_root = Path(grace_sdk.__file__).resolve().parent
        importers = [
            str(path.relative_to(package_root))
            for path in package_root.rglob("*.py")
            if RETIRED_PROTOTYPE_PACKAGE in path.read_text(encoding="utf-8")
        ]
        self.assertEqual(importers, [])

        # Importing every module proves each import resolves inside the installed package and its dependencies.
        modules = [info.name for info in pkgutil.walk_packages(grace_sdk.__path__, "grace_sdk.")]
        self.assertIn("grace_sdk._generated.openapi.api.branches_api", modules)
        for module in modules:
            importlib.import_module(module)

        self.assertNotIn(RETIRED_PROTOTYPE_PACKAGE, sys.modules)


class GeneratedRepositoryWireTests(unittest.TestCase):
    """Exercise the response type selected by the generated Repository operation."""

    def test_set_save_days_preserves_numeric_properties(self):
        """Return a fractional number alongside a string in the same Properties map."""
        body = Path(__file__).resolve().parents[4] / "test-vectors" / "sdk" / "set-save-days.json"
        with JsonEndpoint(json.loads(body.read_text(encoding="utf-8"))) as endpoint:
            result = RepositoriesApi(endpoint.client).set_repository_save_days(
                SetSaveDaysParameters(RepositoryName="sample-repository", SaveDays=30.5)
            )

        self.assertEqual(endpoint.requests[0]["path"], "/repository/setSaveDays")
        self.assertEqual(endpoint.requests[0]["body"]["SaveDays"], 30.5)
        self.assertEqual(result.return_value, "Repository command succeeded.")
        self.assertEqual(result.properties["parameter:SaveDays"], 30.5)
        self.assertEqual(result.properties["Command"], "SetSaveDays")


class GeneratedBranchWireTests(unittest.TestCase):
    def test_get_branch_posts_to_branch_get_and_reads_a_real_promotion_and_an_absent_commit(self):
        with JsonEndpoint(branch_envelope()) as endpoint:
            return_value = BranchesApi(endpoint.client).get_branch(SELECTION)

        self.assertEqual(len(endpoint.requests), 1)
        request = endpoint.requests[0]
        self.assertEqual(request["method"], "POST")
        self.assertEqual(request["path"], "/branch/get")
        self.assertEqual(request["contentType"], "application/json")
        self.assertEqual(request["body"]["BranchId"], BRANCH_ID)

        self.assertEqual(
            read_branch(return_value),
            {
                "branchId": BRANCH_ID,
                "latestPromotion": {
                    "referenceId": PROMOTION["ReferenceId"],
                    "sha256Hash": PROMOTION["Sha256Hash"],
                    "blake3Hash": PROMOTION["Blake3Hash"],
                },
                "latestCommit": None,
            },
        )
        self.assertEqual(
            return_value.return_value.latest_promotion.actual_instance.created_at,
            datetime(2026, 1, 1, tzinfo=timezone.utc),
        )

    def test_a_zero_reference_id_with_real_hashes_fails_the_wire_check(self):
        malformed = dict(ABSENT, Sha256Hash=PROMOTION["Sha256Hash"], Blake3Hash=PROMOTION["Blake3Hash"])
        with JsonEndpoint(branch_envelope(LatestCommit=malformed)) as endpoint:
            return_value = BranchesApi(endpoint.client).get_branch(SELECTION)

        with self.assertRaisesRegex(
            ValueError, "LatestCommit has a zero ReferenceId but is not the canonical absent Reference"
        ):
            read_branch(return_value)

    def test_the_wire_check_rejects_a_union_decoder_that_drops_the_reference(self):
        with JsonEndpoint(branch_envelope()) as endpoint:
            return_value = BranchesApi(endpoint.client).get_branch(SELECTION)

        broken = copy.deepcopy(return_value)
        broken.return_value.latest_promotion = TypedReferenceApiDto.model_construct(actual_instance=None)
        with self.assertRaisesRegex(ValueError, "LatestPromotion has no ReferenceId"):
            read_branch(broken)


if __name__ == "__main__":
    unittest.main()
