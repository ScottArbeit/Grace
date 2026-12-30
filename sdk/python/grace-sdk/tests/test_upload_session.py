"""Decode Grace-serialized Session DTOs independently of the upload event envelope."""
import json
import unittest
from datetime import datetime, timezone
from pathlib import Path

from pydantic import ValidationError

from grace_sdk._generated.openapi.api_client import ApiClient
from grace_sdk._generated.openapi.models.upload_session_dto import UploadSessionDto

VECTORS = Path(__file__).resolve().parents[4] / "test-vectors" / "sdk"
PLACEMENTS = json.loads((VECTORS / "upload-placements.json").read_text(encoding="utf-8"))
SESSIONS = json.loads((VECTORS / "upload-sessions.json").read_text(encoding="utf-8"))


def decode(session):
    """Use the generated response decoder on the Session object alone."""
    return ApiClient().deserialize(json.dumps(session), "UploadSessionDto", "application/json")


class UploadSessionTests(unittest.TestCase):
    """Check both alternatives of the nullable fields and their validation rules."""

    def test_started_and_unset(self):
        """Starting records an operation even though completion and cleanup are pending."""
        for key, operation in [("new", "start"), ("unset", None)]:
            with self.subTest(key=key):
                session = decode(SESSIONS[key])
                self.assertEqual(session.last_operation_id, operation)
                self.assertIsNone(session.completed_at)
                self.assertIsNone(session.finalized_manifest_address)
                self.assertIsNone(session.dedupe_discovery)
                self.assertIsNone(session.cleanup_reminder_scheduled_at)
                self.assertIsNone(session.cleanup_reminder_operation_id)

    def test_finalized(self):
        """Populated dates and discovery retain their generated types."""
        session = decode(SESSIONS["final"])
        self.assertEqual(session.completed_at, datetime(2026, 1, 1, 0, 1, tzinfo=timezone.utc))
        self.assertEqual(session.finalized_manifest_address, SESSIONS["final"]["FinalizedManifest"]["ManifestAddress"])
        self.assertEqual(session.dedupe_discovery.operation_id, "discover")
        self.assertIsNone(session.cleanup_reminder_scheduled_at)
        self.assertIsNone(session.cleanup_reminder_operation_id)
        self.assertEqual(session.last_operation_id, "finish")
        self.assertIsNone(session.confirmed_block_uploads[0].storage_placement.e_tag)
        pending = decode(SESSIONS["pending"])
        self.assertEqual(pending.cleanup_reminder_scheduled_at, datetime(2026, 1, 2, tzinfo=timezone.utc))
        self.assertEqual(pending.cleanup_reminder_operation_id, "cleanup")
        self.assertEqual(pending.last_operation_id, "cleanup")

    def test_required_nullable_keys(self):
        """Direct model validation checks presence. The response decoder uses dict.get."""
        UploadSessionDto.model_validate(SESSIONS["new"])
        for field in ("CompletedAt", "FinalizedManifestAddress", "DedupeDiscovery",
                      "CleanupReminderScheduledAt", "CleanupReminderOperationId", "LastOperationId"):
            with self.subTest(field=field):
                missing = dict(SESSIONS["new"])
                del missing[field]
                with self.assertRaises(ValidationError) as error:
                    UploadSessionDto.model_validate(missing)
                self.assertEqual(error.exception.errors()[0]["loc"], (field,))
                self.assertEqual(error.exception.errors()[0]["type"], "missing")

    def test_optional_etag(self):
        """Accept missing and null ETags and preserve a supplied tag."""
        missing = dict(PLACEMENTS["null"])
        del missing["ETag"]
        for value in (missing, PLACEMENTS["null"], PLACEMENTS["tagged"]):
            with self.subTest(value=value):
                placement = ApiClient().deserialize(json.dumps(value), "ContentBlockStoragePlacement", "application/json")
                self.assertEqual(placement.e_tag, value.get("ETag"))
        with self.assertRaises(ValidationError):
            ApiClient().deserialize(json.dumps({**missing, "ETag": 3}), "ContentBlockStoragePlacement", "application/json")

    def test_invalid_values(self):
        """A non-null address still has a pattern, and StartedAt requires a timestamp."""
        for field, value in [("StartedAt", None), ("StartedAt", "invalid"), ("FinalizedManifestAddress", "bad")]:
            with self.subTest(field=field, value=value):
                with self.assertRaises(ValidationError) as error:
                    decode({**SESSIONS["final"], field: value})
                self.assertEqual(error.exception.errors()[0]["loc"], (field,))
