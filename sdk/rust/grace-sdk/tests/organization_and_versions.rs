//! Decode complete synthetic Grace responses without any transport.
#[allow(dead_code)]
#[path = "../src/openapi/mod.rs"]
mod openapi;

use openapi::models::{DirectoryVersion, FileVersion, OrganizationDto};
use serde::de::DeserializeOwned;
use serde_json::Value;

/// Pass the unmodified object to the generated model, without supplying absent properties.
fn decode<T: DeserializeOwned>(key: &str) -> T {
    let cases: Value = serde_json::from_str(include_str!(
        "../../../../test-vectors/sdk/organization-and-versions.json"
    ))
    .unwrap();
    serde_json::from_value(cases.get(key).unwrap().clone()).unwrap()
}

/// The ordinary update timestamp must retain its instant and fractional seconds.
#[test]
fn updated_organization() {
    let org: OrganizationDto = decode("UpdatedOrganization");
    let wire = serde_json::to_value(org).unwrap();
    let timestamp =
        chrono::DateTime::parse_from_rfc3339(wire["UpdatedAt"].as_str().unwrap()).unwrap();
    assert_eq!(
        timestamp,
        chrono::DateTime::parse_from_rfc3339("2026-07-02T10:11:12.345Z").unwrap()
    );
}

/// No child can mask an omitted HashesValidated.
#[test]
fn empty_directory() {
    let directory: DirectoryVersion = decode("EmptyDirectory");
    assert_eq!(directory.relative_path, "vacant");
    assert_eq!(directory.size, 0);
    assert!(directory.files.is_empty());
}

/// Both children should survive in their original order.
#[test]
fn mixed_directory() {
    let directory: DirectoryVersion = decode("MixedDirectory");
    assert_eq!(directory.size, 17);
    let paths: Vec<_> = directory
        .files
        .iter()
        .map(|f| f.relative_path.as_str())
        .collect();
    assert_eq!(paths, ["notes/readme.txt", "notes/blank.txt"]);
}

/// Only the binary indicator is omitted.
#[test]
fn text() {
    let file: FileVersion = decode("Text");
    assert_eq!(file.relative_path, "notes/readme.txt");
    assert_eq!(serde_json::to_value(file).unwrap()["Size"], 17);
}

/// Both default file fields are absent.
#[test]
fn empty_text() {
    let file: FileVersion = decode("EmptyText");
    assert_eq!(file.relative_path, "notes/blank.txt");
}

/// A supplied binary flag isolates the omitted zero length.
#[test]
fn zero_binary() {
    let file: FileVersion = decode("ZeroBinary");
    assert_eq!(file.relative_path, "notes/zero.bin");
    assert_eq!(serde_json::to_value(file).unwrap()["IsBinary"], true);
}

/// Both Branch routes return a complete Reference with an object link.
#[test]
fn rebased_branch() {
    use openapi::models::{BranchApiDto, BranchDto, ReferenceType};
    let body = include_str!("../../../../test-vectors/sdk/branch-rebased.json");
    let branch: BranchApiDto = serde_json::from_str(body).unwrap();
    let listed: BranchDto = serde_json::from_str(body).unwrap();
    let reference = branch.latest_reference;
    assert_eq!(reference.reference_type, ReferenceType::Rebase);
    assert_eq!(reference.links.len(), 1);
    assert_eq!(reference.links[0]["basedOn"], branch.based_on.reference_id);
    assert_eq!(listed.latest_reference.unwrap(), reference);
    assert_eq!(listed.based_on.unwrap(), branch.based_on);
    assert_eq!(listed.updated_at, branch.updated_at);
}
