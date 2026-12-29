// Exercise generated operations over loopback with handwritten Branch responses and a synthetic
// setSaveDays response serialized by Grace.Shared.

use std::io::{BufRead, BufReader, ErrorKind, Read, Write};
use std::net::TcpListener;
use std::thread;
use std::time::{Duration, Instant};

use serde_json::{Value, json};

use crate::openapi::apis::branches_api;
use crate::openapi::apis::configuration::Configuration;
use crate::openapi::models::{GetBranchParameters, TypedReferenceApiDto};

const ZERO: &str = "00000000-0000-0000-0000-000000000000";
const OWNER_ID: &str = "9dd5f81f-dc43-4839-9173-85d09394f30f";
const ORGANIZATION_ID: &str = "e35d64a9-b990-44f5-bf02-32ad7d15630c";
const REPOSITORY_ID: &str = "ab6f35ef-6e01-440b-8f9b-c343a5272095";
const BRANCH_ID: &str = "de7bf47d-23ae-4599-af68-68a317ea390d";
const PROMOTION_ID: &str = "c8f9bac8-d489-46c7-917f-b36b7d9efa9a";
const PROMOTION_SHA256: &str = "805331a98813206270e35564769e8bb59eea02aeb7b27c7d6c63e625e1857243";
const PROMOTION_BLAKE3: &str = "9a35d91b2f631be9025de753139b88f7b1e71385c412bc3986ff2f38f230841d";

fn promotion() -> Value {
    json!({
        "Class": "ReferenceDto",
        "ReferenceId": PROMOTION_ID,
        "OwnerId": OWNER_ID,
        "OrganizationId": ORGANIZATION_ID,
        "RepositoryId": REPOSITORY_ID,
        "BranchId": BRANCH_ID,
        "DirectoryId": "33a4e36b-828f-4fae-9343-50b6560dc842",
        "Sha256Hash": PROMOTION_SHA256,
        "Blake3Hash": PROMOTION_BLAKE3,
        "ReferenceType": "promotion",
        "ReferenceText": "Promote release candidate.",
        "Links": [],
        "CreatedAt": "2026-06-04T18:15:00Z",
        "DeleteReason": "",
    })
}

fn absent() -> Value {
    json!({
        "Class": "ReferenceDto",
        "ReferenceId": ZERO,
        "OwnerId": ZERO,
        "OrganizationId": ZERO,
        "RepositoryId": ZERO,
        "BranchId": ZERO,
        "DirectoryId": ZERO,
        "Sha256Hash": "",
        "Blake3Hash": "",
        "ReferenceType": "save",
        "ReferenceText": "",
        "Links": [],
        "CreatedAt": "2000-01-01T00:00:00Z",
        "DeleteReason": "",
    })
}

fn branch_envelope(latest_commit: Value) -> Value {
    json!({
        "ReturnValue": {
            "Class": "BranchDto",
            "BranchId": BRANCH_ID,
            "BranchName": "main",
            "ParentBranchId": ZERO,
            "OwnerId": OWNER_ID,
            "OrganizationId": ORGANIZATION_ID,
            "RepositoryId": REPOSITORY_ID,
            "BasedOn": promotion(),
            "UserId": "user:alice",
            "AssignEnabled": false,
            "PromotionEnabled": true,
            "CommitEnabled": true,
            "CheckpointEnabled": true,
            "SaveEnabled": true,
            "TagEnabled": true,
            "ExternalEnabled": false,
            "AutoRebaseEnabled": true,
            "PromotionMode": "IndividualOnly",
            "LatestReference": promotion(),
            "LatestPromotion": promotion(),
            "LatestCommit": latest_commit,
            "LatestCheckpoint": absent(),
            "LatestSave": absent(),
            "ShouldRecomputeLatestReferences": false,
            "CreatedAt": "2026-06-04T18:15:00Z",
            "DeleteReason": "",
        },
        "EventTime": "2026-06-04T18:15:00Z",
        "CorrelationId": "cli-20260604T181500Z-0001",
        "Properties": { "Path": "/branch/get" },
    })
}

#[derive(Debug, PartialEq)]
struct ReferenceSummary {
    reference_id: String,
    sha256_hash: String,
    blake3_hash: String,
}

fn is_lowercase_hex_64(value: &str) -> bool {
    value.len() == 64 && value.bytes().all(|byte| matches!(byte, b'0'..=b'9' | b'a'..=b'f'))
}

/// Reads one type-specific latest slot from the generated model. Absence is only the generated sentinel variant; a
/// decoded Reference must have a non-zero ReferenceId and both hashes.
fn read_latest_slot(name: &str, slot: &TypedReferenceApiDto) -> Result<Option<ReferenceSummary>, String> {
    match slot {
        TypedReferenceApiDto::ReferenceDefaultSentinel(_) => Ok(None),
        TypedReferenceApiDto::ReferenceApiDto(reference) => {
            if reference.reference_id.is_nil() {
                return Err(format!("{name} decoded as a Reference with a zero ReferenceId."));
            }

            if !is_lowercase_hex_64(&reference.sha256_hash) || !is_lowercase_hex_64(&reference.blake3_hash) {
                return Err(format!("{name} is a real Reference without both hashes."));
            }

            Ok(Some(ReferenceSummary {
                reference_id: reference.reference_id.to_string(),
                sha256_hash: reference.sha256_hash.clone(),
                blake3_hash: reference.blake3_hash.clone(),
            }))
        }
    }
}

struct RecordedRequest {
    method: String,
    path: String,
    content_type: Option<String>,
    body: Value,
}

/// Serves exactly one HTTP/1.1 request on a loopback port with the given JSON body and returns what was received.
fn serve_once(response_body: Value) -> (String, thread::JoinHandle<RecordedRequest>) {
    serve_response("application/json", response_body.to_string())
}

/// Returns the supplied media type and body unchanged for a single synthetic request.
fn serve_response(media_type: &'static str, payload: String) -> (String, thread::JoinHandle<RecordedRequest>) {
    let listener = TcpListener::bind("127.0.0.1:0").expect("bind loopback listener");
    let base_path = format!("http://{}", listener.local_addr().expect("listener address"));
    listener.set_nonblocking(true).expect("nonblocking listener");

    let handle = thread::spawn(move || {
        let deadline = Instant::now() + Duration::from_secs(30);
        let stream = loop {
            match listener.accept() {
                Ok((stream, _)) => break stream,
                Err(error) if error.kind() == ErrorKind::WouldBlock && Instant::now() < deadline => {
                    thread::sleep(Duration::from_millis(10))
                }
                Err(error) => panic!("no request reached the fixture: {error}"),
            }
        };
        stream.set_nonblocking(false).expect("blocking stream");
        stream.set_read_timeout(Some(Duration::from_secs(30))).expect("read timeout");

        let mut reader = BufReader::new(stream.try_clone().expect("clone stream"));
        let mut request_line = String::new();
        reader.read_line(&mut request_line).expect("request line");
        let mut parts = request_line.split_whitespace();
        let method = parts.next().expect("method").to_owned();
        let path = parts.next().expect("path").to_owned();

        let mut content_length = 0usize;
        let mut content_type = None;
        loop {
            let mut line = String::new();
            reader.read_line(&mut line).expect("header line");
            let line = line.trim_end();
            if line.is_empty() {
                break;
            }

            if let Some((name, value)) = line.split_once(':') {
                if name.eq_ignore_ascii_case("content-length") {
                    content_length = value.trim().parse().expect("content length");
                } else if name.eq_ignore_ascii_case("content-type") {
                    content_type = Some(value.trim().to_owned());
                }
            }
        }

        let mut body = vec![0u8; content_length];
        reader.read_exact(&mut body).expect("request body");

        let mut stream = stream;
        write!(
            stream,
            "HTTP/1.1 200 OK\r\nContent-Type: {media_type}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
            payload.len(),
            payload
        )
        .expect("write response");
        stream.flush().expect("flush response");

        RecordedRequest {
            method,
            path,
            content_type,
            body: serde_json::from_slice(&body).expect("request body is JSON"),
        }
    });

    (base_path, handle)
}

/// Decode the same synthetic Grace response as Python through the generated Repository operation.
#[tokio::test(flavor = "current_thread")]
async fn set_save_days_preserves_numeric_properties() {
    let body = include_str!("../../../../test-vectors/sdk/set-save-days.json");
    let (base_path, server) = serve_response("application/json", body.to_owned());
    let mut parameters = crate::openapi::models::SetSaveDaysParameters::new();
    parameters.repository_name = Some("sample-repository".to_owned());
    parameters.save_days = Some(30.5);
    let result = crate::openapi::apis::repositories_api::set_repository_save_days(
        &configuration(base_path),
        parameters,
    )
    .await;
    let request = server.join().expect("synthetic response");
    assert_eq!(request.path, "/repository/setSaveDays");
    assert_eq!(request.body["SaveDays"], 30.5);
    let answer = result.expect("decode setSaveDays");
    assert_eq!(answer.return_value, "Repository command succeeded.");
    assert_eq!(answer.properties["parameter:SaveDays"], 30.5);
    assert_eq!(answer.properties["Command"], "SetSaveDays");
}

/// Exercises both decoding paths without following the returned URI.
#[tokio::test(flavor = "current_thread")]
async fn download_uri_preserves_case_across_supported_media_types() {
    let uri = "https://storage.example.test/MiXeD?Key=AbC";
    for (media_type, body) in [
        ("application/vnd.grace+json", json!(uri).to_string()),
        ("Application/JsOn; charset=UTF-8", json!(uri).to_string()),
        ("APPLICATION/Vnd.Grace+JSON", json!(uri).to_string()),
        ("TeXt/PlAiN; charset=UTF-8", uri.to_owned()),
    ] {
        let (base_path, server) = serve_response(media_type, body);
        let parameters = crate::openapi::models::GetDownloadUriParameters::new(
            PROMOTION_ID.parse().unwrap(),
            "Docs/Example.txt".to_owned(),
        );
        let result = crate::openapi::apis::default_api::get_download_uri(&configuration(base_path), parameters).await;
        server.join().expect("synthetic response");
        assert_eq!(result.expect(media_type), uri);
    }
}

fn configuration(base_path: String) -> Configuration {
    Configuration {
        base_path,
        client: reqwest::Client::builder().no_proxy().build().expect("reqwest client"),
        ..Configuration::default()
    }
}

fn selection() -> GetBranchParameters {
    GetBranchParameters {
        owner_id: Some(OWNER_ID.parse().unwrap()),
        organization_id: Some(ORGANIZATION_ID.parse().unwrap()),
        repository_id: Some(REPOSITORY_ID.parse().unwrap()),
        branch_id: Some(BRANCH_ID.parse().unwrap()),
        ..GetBranchParameters::new()
    }
}

#[tokio::test(flavor = "current_thread")]
async fn generated_get_branch_posts_to_branch_get_and_reads_a_real_promotion_and_an_absent_commit() {
    let (base_path, fixture) = serve_once(branch_envelope(absent()));

    let returned = branches_api::get_branch(&configuration(base_path), selection())
        .await
        .expect("generated GetBranch call");
    let request = fixture.join().expect("fixture thread");

    assert_eq!(request.method, "POST");
    assert_eq!(request.path, "/branch/get");
    assert_eq!(request.content_type.as_deref(), Some("application/json"));
    assert_eq!(request.body["BranchId"], BRANCH_ID);

    let branch = &returned.return_value;
    assert_eq!(branch.branch_id.to_string(), BRANCH_ID);
    assert_eq!(
        read_latest_slot("LatestPromotion", &branch.latest_promotion),
        Ok(Some(ReferenceSummary {
            reference_id: PROMOTION_ID.to_owned(),
            sha256_hash: PROMOTION_SHA256.to_owned(),
            blake3_hash: PROMOTION_BLAKE3.to_owned(),
        }))
    );

    // The empty slot decodes as the generated sentinel variant, so no Reference value exists for it.
    assert!(
        matches!(*branch.latest_commit, TypedReferenceApiDto::ReferenceDefaultSentinel(_)),
        "LatestCommit decoded as {:?}",
        branch.latest_commit
    );
    assert_eq!(read_latest_slot("LatestCommit", &branch.latest_commit), Ok(None));
}

#[tokio::test(flavor = "current_thread")]
async fn a_zero_reference_id_with_real_hashes_is_not_read_as_absent_or_as_a_reference() {
    let mut malformed = absent();
    malformed["Sha256Hash"] = json!(PROMOTION_SHA256);
    malformed["Blake3Hash"] = json!(PROMOTION_BLAKE3);
    let (base_path, fixture) = serve_once(branch_envelope(malformed));

    let returned = branches_api::get_branch(&configuration(base_path), selection())
        .await
        .expect("generated GetBranch call");
    fixture.join().expect("fixture thread");

    let latest_commit = &returned.return_value.latest_commit;
    assert!(
        !matches!(**latest_commit, TypedReferenceApiDto::ReferenceDefaultSentinel(_)),
        "a sentinel with real hashes must not decode as absence"
    );
    assert_eq!(
        read_latest_slot("LatestCommit", latest_commit),
        Err("LatestCommit decoded as a Reference with a zero ReferenceId.".to_owned())
    );
}
