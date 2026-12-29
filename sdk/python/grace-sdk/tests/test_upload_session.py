"""Decode Grace-serialized Session DTOs independently of the upload event envelope."""
import json
import unittest
from datetime import datetime, timezone
from pathlib import Path

from pydantic import ValidationError

from grace_sdk._generated.openapi.api_client import ApiClient

SESSIONS = json.loads(
    (Path(__file__).resolve().parents[4] / "test-vectors" / "sdk" / "upload-sessions.json").read_text(encoding="utf-8")
)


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
        self.assertEqual(session.finalized_manifest_address, "b" * 64)
        self.assertEqual(session.dedupe_discovery.operation_id, "discover")
        self.assertEqual(session.cleanup_reminder_scheduled_at, session.started_at)
        self.assertEqual(session.cleanup_reminder_operation_id, "cleanup")
        self.assertEqual(session.last_operation_id, "finish")

    def test_invalid_values(self):
        """A non-null address still has a pattern, and StartedAt requires a timestamp."""
        for field, value in [("StartedAt", None), ("StartedAt", "invalid"), ("FinalizedManifestAddress", "bad")]:
            with self.subTest(field=field, value=value):
                with self.assertRaises(ValidationError) as error:
                    decode({**SESSIONS["final"], field: value})
                self.assertEqual(error.exception.errors()[0]["loc"], (field,))
