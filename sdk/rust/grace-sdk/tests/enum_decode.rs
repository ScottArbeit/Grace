// The generated module is private to the SDK. Compile the unchanged module in this
// test crate so decoding uses its actual serde implementations.
#[allow(dead_code)]
#[path = "../src/openapi/mod.rs"]
mod openapi;

use openapi::models::{
    ApprovalPolicy, ApprovalPolicyStatus, FileVersion,
    ObjectStorageProvider, OutboundUrlSafety, RepositoryDto, RepositoryStatus,
    RepositoryVisibility, UploadSessionDto, UploadSessionLifecycleState, WebhookRule,
    file_content_reference::ReferenceType,
};
use serde::de::DeserializeOwned;
use serde_json::{Value, from_str, from_value};

/// Read the same Grace.Types and Constants.JsonSerializerOptions output as Python.
fn vectors() -> Value {
    from_str(include_str!(
        "../../../../test-vectors/sdk/enum-values.json"
    ))
    .unwrap()
}

/// Change one field in the complete object and require serde to identify the bad value.
fn reject<T: DeserializeOwned>(mut body: Value, path: &str, wrong: &str) {
    *body.pointer_mut(path).unwrap() = Value::from(wrong);
    let error = from_value::<T>(body).err().expect("accepted wrong case");
    assert!(error.to_string().contains(wrong), "{path}: {error}");
}

/// Check both storage providers, repository status, and the case of the RepositoryType token.
#[test]
fn repository() {
    let bodies = vectors();
    let repo: RepositoryDto = from_value(bodies["Repository"].clone()).unwrap();
    let s3: RepositoryDto = from_value(bodies["S3Repository"].clone()).unwrap();
    assert_eq!(
        repo.object_storage_provider,
        Some(ObjectStorageProvider::AzureBlobStorage)
    );
    assert_eq!(
        s3.object_storage_provider,
        Some(ObjectStorageProvider::AwsS3)
    );
    assert_eq!(repo.repository_status, Some(RepositoryStatus::Active));
    let visibility: RepositoryVisibility =
        from_value(bodies["Repository"]["RepositoryType"].clone()).unwrap();
    assert_eq!(visibility, RepositoryVisibility::Private);
    assert!(from_value::<RepositoryVisibility>(Value::from("Private")).is_err());
    reject::<RepositoryDto>(
        bodies["Repository"].clone(),
        "/ObjectStorageProvider",
        "AzureBlobStorage",
    );
    reject::<RepositoryDto>(
        bodies["S3Repository"].clone(),
        "/ObjectStorageProvider",
        "AWSS3",
    );
    reject::<RepositoryDto>(bodies["Repository"].clone(), "/RepositoryStatus", "Active");
}

/// Decode the policy timeout in seconds and its status.
#[test]
fn approval_policy() {
    let body = &vectors()["ApprovalPolicy"];
    let policy: ApprovalPolicy = from_value(body.clone()).unwrap();
    assert_eq!(policy.timeout_seconds, Some(60));
    assert_eq!(policy.status, Some(ApprovalPolicyStatus::Disabled));
    reject::<ApprovalPolicy>(body.clone(), "/Status", "Disabled");
}

/// Check nested URL safety on a webhook rule.
#[test]
fn webhook_rule() {
    let body = &vectors()["WebhookRule"];
    let rule: WebhookRule = from_value(body.clone()).unwrap();
    assert_eq!(rule.url.unwrap().safety, Some(OutboundUrlSafety::PublicHttps));
    reject::<WebhookRule>(body.clone(), "/Url/Safety", "PublicHttps");
}

/// Decode the content reference on a nonempty binary file.
#[test]
fn file_version() {
    let body = &vectors()["FileVersion"];
    let file: FileVersion = from_value(body.clone()).unwrap();
    assert_eq!(file.is_binary, Some(true));
    assert_eq!(file.size, Some(4096));
    assert_eq!(
        file.content_reference.reference_type,
        ReferenceType::WholeFileContent
    );
    reject::<FileVersion>(
        body.clone(),
        "/ContentReference/ReferenceType",
        "WholeFileContent",
    );
}

/// Exercise the lifecycle enum with optional values present (Issue #1756).
#[test]
fn upload_session() {
    let body = &vectors()["UploadSession"];
    let session: UploadSessionDto = from_value(body.clone()).unwrap();
    assert_eq!(
        session.lifecycle_state,
        UploadSessionLifecycleState::Finalized
    );
    assert_eq!(session.finalized_manifest_address, Some("c".repeat(64)));
    reject::<UploadSessionDto>(body.clone(), "/LifecycleState", "Finalized");
}
