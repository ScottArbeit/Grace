use crate::openapi::models::{ContentBlockStoragePlacement, UploadSessionDto};
use serde_json::Value;

/// Decode Grace's Session DTOs without the upload event envelope.
#[test]
fn upload_session_wire() {
    let sessions: Value = serde_json::from_str(include_str!(
        "../../../../test-vectors/sdk/upload-sessions.json"
    ))
    .unwrap();
    for key in ["new", "unset", "final", "pending"] {
        let wire = &sessions[key];
        let session: UploadSessionDto = serde_json::from_value(wire.clone()).unwrap();
        let decoded = serde_json::to_value(session).unwrap();
        for field in [
            "FinalizedManifestAddress",
            "CleanupReminderOperationId",
            "LastOperationId",
        ] {
            assert_eq!(decoded.get(field), wire.get(field), "{key}.{field}");
        }
        for field in ["CompletedAt", "CleanupReminderScheduledAt"] {
            if wire[field].is_null() {
                assert_eq!(decoded.get(field), Some(&Value::Null));
            } else {
                let actual =
                    chrono::DateTime::parse_from_rfc3339(decoded[field].as_str().unwrap()).unwrap();
                let expected =
                    chrono::DateTime::parse_from_rfc3339(wire[field].as_str().unwrap()).unwrap();
                assert_eq!(actual, expected);
            }
        }
        if matches!(key, "final" | "pending") {
            assert_eq!(decoded["DedupeDiscovery"]["OperationId"], "discover");
            let placement = &decoded["ConfirmedBlockUploads"][0]["StoragePlacement"];
            assert_eq!(placement.get("ETag"), Some(&Value::Null));
        } else {
            assert_eq!(decoded.get("DedupeDiscovery"), Some(&Value::Null));
        }
    }

    let mut invalid = sessions["final"].clone();
    invalid["StartedAt"] = Value::Null;
    assert!(serde_json::from_value::<UploadSessionDto>(invalid).is_err());
    for field in [
        "CompletedAt",
        "FinalizedManifestAddress",
        "DedupeDiscovery",
        "CleanupReminderScheduledAt",
        "CleanupReminderOperationId",
        "LastOperationId",
    ] {
        let mut missing = sessions["unset"].clone();
        missing.as_object_mut().unwrap().remove(field).unwrap();
        let error = serde_json::from_value::<UploadSessionDto>(missing).unwrap_err();
        assert!(error.to_string().contains(field), "{error}");
    }
}

/// The generated double option distinguishes omitted, null and populated ETags.
#[test]
fn upload_session_placement_etag() {
    let placements: Value = serde_json::from_str(include_str!(
        "../../../../test-vectors/sdk/upload-placements.json"
    ))
    .unwrap();
    let mut missing = placements["null"].clone();
    missing.as_object_mut().unwrap().remove("ETag").unwrap();
    for wire in [&missing, &placements["null"], &placements["tagged"]] {
        let placement: ContentBlockStoragePlacement = serde_json::from_value(wire.clone()).unwrap();
        assert_eq!(serde_json::to_value(placement).unwrap(), *wire);
    }
    missing["ETag"] = Value::from(3);
    assert!(serde_json::from_value::<ContentBlockStoragePlacement>(missing).is_err());
}
