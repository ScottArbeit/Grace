# Decodes the Owner and Cache answers in test-vectors/sdk/owner-cache-answers.json with the installed generated models.
# Grace's F# types and JSON options produced that file, and the Rust SDK decodes the same file, so neither check depends
# on a generated serializer. No request is sent.
import json
import os
import unittest
from datetime import datetime, timezone
from pathlib import Path

from pydantic import ValidationError

from grace_sdk._generated.openapi.api_client import ApiClient

ANSWERS = json.loads(
    (Path(__file__).resolve().parents[4] / "test-vectors" / "sdk" / "owner-cache-answers.json").read_text(encoding="utf-8")
)


def decode(name, response_type):
    """Reads one answer the way the generated client reads a response body."""
    return ApiClient().deserialize(json.dumps(ANSWERS[name]), response_type, "application/json")


class GeneratedOwnerCacheDecodeTests(unittest.TestCase):
    @unittest.skipUnless(os.getenv("GRACE_SDK_RESPONSE_DIRECTORY"), "requires saved HTTP responses")
    def test_saved_owner_and_cache_responses(self):
        """Decode the deletion and the matching ZIP responses without logging permits or source URLs."""
        directory = Path(os.environ["GRACE_SDK_RESPONSE_DIRECTORY"])
        client = ApiClient()

        def saved(name, response_type):
            """Pass the original UTF-8 text to the generated decoder."""
            body = (directory / name).read_bytes().decode("utf-8")
            try:
                return client.deserialize(body, response_type, "application/json").return_value
            except Exception:
                raise AssertionError(f"Could not decode {name}") from None

        deleted = saved("owner-delete.json", "GraceReturnValueOfString")
        prepared = saved("prepareDirectoryVersionZip.json", "GraceReturnValueOfDirectoryVersionZipPreparation")
        source = saved("redeemDirectoryVersionZipFill.json", "GraceReturnValueOfDirectoryVersionZipFillSource")
        self.assertIsInstance(deleted, str)
        self.assertTrue(prepared.permit and source.source_uri)
        self.assertEqual(prepared.artifact, source.artifact)

    def test_malformed_owner_id_is_rejected(self):
        """Check UUID validation separately because delete returns text."""
        malformed = dict(ANSWERS["LiveOwner"])
        malformed["ReturnValue"] = dict(malformed["ReturnValue"], OwnerId="not-a-uuid")
        with self.assertRaisesRegex(ValidationError, "uuid_parsing"):
            ApiClient().deserialize(json.dumps(malformed), "GraceReturnValueOfOwnerDto", "application/json")

    def test_owner_dates_decode_as_null_or_a_time(self):
        noon = datetime(2026, 12, 27, 12, tzinfo=timezone.utc)

        live = decode("LiveOwner", "GraceReturnValueOfOwnerDto").return_value
        self.assertEqual((live.created_at, live.updated_at, live.deleted_at), (noon, None, None))
        self.assertEqual((live.owner_type.value, live.search_visibility.value), ("public", "visible"))

        deleted = decode("DeletedOwner", "GraceReturnValueOfOwnerDto").return_value
        self.assertEqual((deleted.updated_at, deleted.deleted_at, deleted.delete_reason), (noon, noon, "retired"))
        self.assertEqual((deleted.owner_type.value, deleted.search_visibility.value), ("private", "notVisible"))

    def test_owner_text_and_organization_names_decode(self):
        self.assertEqual(decode("CreateOwner", "GraceReturnValueOfString").return_value, "ok")
        self.assertEqual(
            decode("ListOrganizations", "Dict[str, str]"), {"6ef63de9-46cd-48cb-9472-dd23f56f7ce6": "org"}
        )

    def test_cache_answers_decode_inside_their_wrapper(self):
        key = decode("ArtifactGrantValidationKey", "GraceReturnValueOfCacheArtifactGrantValidationKey").return_value
        self.assertEqual((key.key_id, key.public_jwk.x, key.public_jwk.y), ("k", "x", "y"))

        prepared = decode("PrepareDirectoryVersionZip", "GraceReturnValueOfDirectoryVersionZipPreparation").return_value
        self.assertEqual((prepared.artifact_grant, prepared.permit, prepared.redemption_bytes), ("g", "p", "b"))
        self.assertEqual(prepared.artifact.blake3_hash, "a" * 64)

        source = decode("RedeemDirectoryVersionZipFill", "GraceReturnValueOfDirectoryVersionZipFillSource").return_value
        self.assertEqual(source.source_uri, "https://example.invalid/zip")
        self.assertEqual(source.artifact.blake3_hash, "a" * 64)

        # A field generated without a type would accept a number here.
        untyped = json.loads(json.dumps(ANSWERS["RedeemDirectoryVersionZipFill"]))
        untyped["ReturnValue"]["SourceUri"] = 5
        with self.assertRaises(ValidationError):
            ApiClient().deserialize(
                json.dumps(untyped), "GraceReturnValueOfDirectoryVersionZipFillSource", "application/json"
            )

        refused = decode("PrepareDirectoryVersionZipRefused", "PrepareDirectoryVersionZip403Response")
        self.assertEqual((refused.code, refused.detail), ("CachePermitRedemptionFailed", "no"))


if __name__ == "__main__":
    unittest.main()
