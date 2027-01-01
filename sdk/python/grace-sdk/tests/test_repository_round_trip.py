"""Check that the generated Repository model retains fields written by Grace."""

import json
import unittest
from pathlib import Path

from grace_sdk._generated.openapi.models.repository_dto import RepositoryDto


class RepositoryRoundTripTests(unittest.TestCase):
    """Use the same serialized Repository as the enum tests."""

    def test_repository_type_survives_round_trip(self):
        """Read RepositoryType through the model and preserve it on output."""
        path = Path(__file__).resolve().parents[4] / "test-vectors/sdk/enum-values.json"
        body = json.loads(path.read_text(encoding="utf-8"))["Repository"]
        repo = RepositoryDto.from_json(json.dumps(body))
        encoded = json.loads(repo.to_json())
        self.assertEqual(encoded["RepositoryName"], body["RepositoryName"])
        self.assertEqual(encoded.get("RepositoryType"), body["RepositoryType"])
        self.assertEqual(repo.repository_type.value, body["RepositoryType"])
