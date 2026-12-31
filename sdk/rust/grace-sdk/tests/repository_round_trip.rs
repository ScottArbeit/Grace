#[allow(dead_code)]
#[path = "../src/openapi/mod.rs"]
mod openapi;

use openapi::models::RepositoryDto;
use serde_json::{Value, from_str, from_value, to_value};

/// Ensure the generated Repository model retains the RepositoryType Grace wrote.
#[test]
fn repository_type_survives_round_trip() {
    let examples: Value = from_str(include_str!(
        "../../../../test-vectors/sdk/enum-values.json"
    ))
    .unwrap();
    let body = &examples["Repository"];
    let repo: RepositoryDto = from_value(body.clone()).unwrap();
    let encoded = to_value(repo).unwrap();
    assert_eq!(encoded["RepositoryName"], body["RepositoryName"]);
    assert_eq!(encoded.get("RepositoryType"), Some(&body["RepositoryType"]));
}
