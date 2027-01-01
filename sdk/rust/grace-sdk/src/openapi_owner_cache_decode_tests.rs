// Decodes the Owner and Cache answers in test-vectors/sdk/owner-cache-answers.json with the generated models. Grace's F#
// types and JSON options produced that file, and the Python SDK decodes the same file, so neither check depends on a
// generated serializer. No request is sent.

use crate::openapi::models::{
    GraceReturnValueOfCacheArtifactGrantValidationKey,
    GraceReturnValueOfDirectoryVersionZipFillSource,
    GraceReturnValueOfDirectoryVersionZipPreparation, GraceReturnValueOfOwnerDto,
    GraceReturnValueOfString, OwnerType, PrepareDirectoryVersionZip403Response, SearchVisibility,
};
use std::collections::HashMap;

const ANSWERS_JSON: &str = include_str!("../../../../test-vectors/sdk/owner-cache-answers.json");

/// Decode the same saved HTTP bodies as Python, without reserializing the JSON.
#[test]
#[ignore = "requires GRACE_SDK_RESPONSE_DIRECTORY from the hosted Owner and Cache tests"]
fn saved_owner_and_cache_responses() {
    let directory =
        std::path::PathBuf::from(std::env::var_os("GRACE_SDK_RESPONSE_DIRECTORY").unwrap());
    let read = |name: &str| std::fs::read(directory.join(name)).unwrap();
    let body = read("owner-delete.json");
    let deleted: GraceReturnValueOfString = serde_json::from_slice(&body).unwrap();
    let prepared: GraceReturnValueOfDirectoryVersionZipPreparation =
        serde_json::from_slice(&read("prepareDirectoryVersionZip.json")).unwrap();
    let source: GraceReturnValueOfDirectoryVersionZipFillSource =
        serde_json::from_slice(&read("redeemDirectoryVersionZipFill.json")).unwrap();
    assert_eq!(
        deleted.return_value,
        serde_json::from_slice::<serde_json::Value>(&body).unwrap()["ReturnValue"]
    );
    assert!(!prepared.return_value.permit.is_empty());
    assert!(!source.return_value.source_uri.is_empty());
    assert_eq!(prepared.return_value.artifact, source.return_value.artifact);
}

/// Check UUID validation independently of the string returned by delete.
#[test]
fn malformed_owner_id_is_rejected() {
    let mut answers: serde_json::Value = serde_json::from_str(ANSWERS_JSON).unwrap();
    let owner = &mut answers["LiveOwner"];
    owner["ReturnValue"]["OwnerId"] = "not-a-uuid".into();
    let error = serde_json::from_value::<GraceReturnValueOfOwnerDto>(owner.take()).unwrap_err();
    assert!(error.to_string().contains("UUID"));
}

/// Reads one named answer as the type the generated client returns for its route.
fn decode<T: serde::de::DeserializeOwned>(name: &str) -> T {
    let mut answers: HashMap<String, serde_json::Value> =
        serde_json::from_str(ANSWERS_JSON).expect("answers file");
    serde_json::from_value(answers.remove(name).expect(name)).expect(name)
}

#[test]
fn owner_dates_decode_as_null_or_a_time() {
    let noon = chrono::DateTime::parse_from_rfc3339("2026-12-27T12:00:00Z").expect("noon");

    let live = decode::<GraceReturnValueOfOwnerDto>("LiveOwner").return_value;
    assert_eq!(
        (live.created_at, live.updated_at, live.deleted_at),
        (noon, None, None)
    );
    assert_eq!(
        (live.owner_type, live.search_visibility),
        (OwnerType::Public, SearchVisibility::Visible)
    );

    let deleted = decode::<GraceReturnValueOfOwnerDto>("DeletedOwner").return_value;
    assert_eq!(
        (deleted.updated_at, deleted.deleted_at),
        (Some(noon), Some(noon))
    );
    assert_eq!(deleted.delete_reason.as_str(), "retired");
    assert_eq!(
        (deleted.owner_type, deleted.search_visibility),
        (OwnerType::Private, SearchVisibility::NotVisible)
    );
}

#[test]
fn owner_text_and_organization_names_decode() {
    assert_eq!(
        decode::<GraceReturnValueOfString>("CreateOwner")
            .return_value
            .as_str(),
        "ok"
    );
    assert_eq!(
        decode::<HashMap<String, String>>("ListOrganizations")["6ef63de9-46cd-48cb-9472-dd23f56f7ce6"],
        "org"
    );
}

#[test]
fn cache_answers_decode_inside_their_wrapper() {
    let key =
        decode::<GraceReturnValueOfCacheArtifactGrantValidationKey>("ArtifactGrantValidationKey")
            .return_value;
    assert_eq!(
        (
            key.key_id.as_str(),
            key.public_jwk.x.as_str(),
            key.public_jwk.y.as_str()
        ),
        ("k", "x", "y")
    );

    let prepared =
        decode::<GraceReturnValueOfDirectoryVersionZipPreparation>("PrepareDirectoryVersionZip")
            .return_value;
    assert_eq!(
        (
            prepared.artifact_grant.as_str(),
            prepared.permit.as_str(),
            prepared.redemption_bytes.as_str()
        ),
        ("g", "p", "b")
    );
    assert_eq!(prepared.artifact.blake3_hash.as_str(), "a".repeat(64));

    let source =
        decode::<GraceReturnValueOfDirectoryVersionZipFillSource>("RedeemDirectoryVersionZipFill")
            .return_value;
    // `as_str` only compares with text when the generated field is a String, so an untyped field doesn't compile.
    assert_eq!(source.source_uri.as_str(), "https://example.invalid/zip");
    assert_eq!(source.artifact.blake3_hash.as_str(), "a".repeat(64));

    let refused =
        decode::<PrepareDirectoryVersionZip403Response>("PrepareDirectoryVersionZipRefused");
    assert_eq!(
        (refused.code.as_str(), refused.detail.as_str()),
        ("CachePermitRedemptionFailed", "no")
    );
}
