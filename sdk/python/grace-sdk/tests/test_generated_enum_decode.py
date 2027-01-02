"""Decode the same Grace.Types and Constants.JsonSerializerOptions output as Rust."""

import json
import unittest
from pathlib import Path

from pydantic import ValidationError

from grace_sdk._generated.openapi.api_client import ApiClient
from grace_sdk._generated.openapi.models.repository_visibility import RepositoryVisibility

VECTORS = json.loads(
    (Path(__file__).resolve().parents[4] / "test-vectors/sdk/enum-values.json").read_text(encoding="utf-8")
)


def decode(body):
    """Use the generated response decoder on one complete serialized object."""
    return ApiClient().deserialize(json.dumps(body), body["Class"], "application/json")


class GeneratedEnumDecodeTests(unittest.TestCase):
    """Check the actual model values, including enums nested in other models."""

    def test_repository(self):
        """Check both storage providers, repository status, and the case of the RepositoryType token."""
        repo = decode(VECTORS["Repository"])
        self.assertEqual(repo.object_storage_provider.value, "azureBlobStorage")
        self.assertEqual(repo.repository_status.value, "active")
        self.assertEqual(decode(VECTORS["S3Repository"]).object_storage_provider.value, "awsS3")
        self.assertEqual(RepositoryVisibility(VECTORS["Repository"]["RepositoryType"]).value, "private")
        with self.assertRaises(ValueError):
            RepositoryVisibility("Private")

    def test_approval_policy(self):
        """Decode the policy timeout in seconds and its status."""
        policy = decode(VECTORS["ApprovalPolicy"])
        self.assertEqual(policy.timeout_seconds, 60)
        self.assertEqual(policy.status.value, "disabled")

    def test_webhook_rule(self):
        """Decode nested URL safety on a webhook rule."""
        self.assertEqual(decode(VECTORS["WebhookRule"]).url.safety.value, "publicHttps")

    def test_file_version(self):
        """Decode the content reference on a nonempty binary file."""
        file = decode(VECTORS["FileVersion"])
        self.assertTrue(file.is_binary)
        self.assertEqual(file.size, 4096)
        self.assertEqual(file.content_reference.reference_type, "wholeFileContent")

    def test_upload_session(self):
        """Exercise the lifecycle enum with optional values present (Issue #1756)."""
        session = decode(VECTORS["UploadSession"])
        self.assertEqual(session.lifecycle_state.value, "finalized")
        self.assertEqual(session.finalized_manifest_address, "c" * 64)
        self.assertIsNotNone(session.completed_at)

    def test_wrong_case_is_rejected(self):
        """Change one enum at a time and require validation to reject that value."""
        for name, path, wrong in [
            ("Repository", "ObjectStorageProvider", "AzureBlobStorage"),
            ("S3Repository", "ObjectStorageProvider", "AWSS3"),
            ("Repository", "RepositoryStatus", "Active"),
            ("ApprovalPolicy", "Status", "Disabled"),
            ("WebhookRule", "Url.Safety", "PublicHttps"),
            ("FileVersion", "ContentReference.ReferenceType", "WholeFileContent"),
            ("UploadSession", "LifecycleState", "Finalized"),
        ]:
            with self.subTest(name=name, path=path):
                body = json.loads(json.dumps(VECTORS[name]))
                target = body
                *parents, field = path.split(".")
                for key in parents:
                    target = target[key]
                target[field] = wrong
                with self.assertRaises(ValidationError) as caught:
                    decode(body)
                self.assertIn(wrong, [error["input"] for error in caught.exception.errors()])


if __name__ == "__main__":
    unittest.main()
