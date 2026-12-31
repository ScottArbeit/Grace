"""Read complete Grace-serialized responses with the generated Python decoder."""
import json
import unittest
from pathlib import Path

from grace_sdk._generated.openapi.api_client import ApiClient


class ResponseEnvelopeTests(unittest.TestCase):
    """Keep the event payload and typed result together in each response."""

    def test_response_envelopes(self):
        """Check the policy array, start operation and full finalized manifest."""
        path = Path(__file__).resolve().parents[4] / "test-vectors/sdk/response-envelopes.json"
        samples = json.loads(path.read_text(encoding="utf-8"))
        with ApiClient() as client:
            for key, body in samples.items():
                with self.subTest(key=key):
                    model = "InlineObject1" if key == "policies" else "UploadSessionDecisionReturnValue"
                    answer = client.deserialize(json.dumps(body), model, "application/json")
                    self.assertEqual(answer.correlation_id, body["CorrelationId"])
                    result = answer.return_value
                    if key == "policies":
                        self.assertEqual([policy.version for policy in result], [1])
                    else:
                        event = result.events[0].event.actual_instance
                        if key == "start":
                            self.assertEqual(event.started.operation_id, "start")
                        else:
                            self.assertEqual(event.finalized.operation_id, "finish")
                            self.assertEqual(event.finalized.manifest.manifest_address, result.session.finalized_manifest_address)
                            self.assertEqual(event.finalized.manifest.blocks[0].size, 12)
