//! Decode complete responses serialized by Grace using the generated Rust models.
#[allow(dead_code)]
#[path = "../src/openapi/mod.rs"]
mod openapi;

use openapi::models::{InlineObject1, UploadSessionDecisionReturnValue};
use serde_json::{Value, from_value, to_value};

/// The approval list is an array inside the response envelope.
#[test]
fn policy_list() {
    let body = samples();
    let answer: InlineObject1 = from_value(body["policies"].clone()).unwrap();
    let result = to_value(answer).unwrap();
    assert_eq!(result["ReturnValue"][0]["Version"], 1);
    assert_eq!(result["CorrelationId"], "synthetic");
}

/// Retain the started operation and the complete finalized manifest.
#[test]
fn upload_events() {
    let body = samples();
    for key in ["start", "finish"] {
        let answer: UploadSessionDecisionReturnValue = from_value(body[key].clone()).unwrap();
        assert_eq!(answer.correlation_id, "synthetic");
        let event = to_value(&answer.return_value.events[0].event).unwrap();
        if key == "start" {
            assert_eq!(event["started"]["OperationId"], "start");
        } else {
            assert_eq!(event["finalized"]["operationId"], "finish");
            assert_eq!(
                event["finalized"]["manifest"],
                body[key]["ReturnValue"]["Session"]["FinalizedManifest"]
            );
        }
    }
}

/// Use the same Grace responses as the Python decoder.
fn samples() -> Value {
    serde_json::from_str(include_str!("../../../../test-vectors/sdk/response-envelopes.json")).unwrap()
}
