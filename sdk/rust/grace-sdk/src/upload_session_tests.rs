use crate::openapi::models::UploadSessionDto;
use serde_json::Value;

/// Decode Grace's Session DTOs without the upload event envelope.
#[test]
fn upload_session_wire() {
    let sessions: Value = serde_json::from_str(include_str!(
        "../../../../test-vectors/sdk/upload-sessions.json"
    ))
    .unwrap();
    for key in ["new", "unset", "final"] {
        let session: UploadSessionDto = serde_json::from_value(sessions[key].clone()).unwrap();
        let decoded = serde_json::to_value(session).unwrap();
        for field in [
            "FinalizedManifestAddress",
            "CleanupReminderOperationId",
            "LastOperationId",
        ] {
            assert_eq!(
                decoded.get(field),
                sessions[key].get(field),
                "{key}.{field}"
            );
        }
        for field in ["CompletedAt", "CleanupReminderScheduledAt"] {
            if key == "final" {
                let actual =
                    chrono::DateTime::parse_from_rfc3339(decoded[field].as_str().unwrap()).unwrap();
                let expected =
                    chrono::DateTime::parse_from_rfc3339(sessions[key][field].as_str().unwrap())
                        .unwrap();
                assert_eq!(actual, expected);
            } else {
                assert_eq!(decoded.get(field), Some(&Value::Null));
            }
        }
        if key == "final" {
            assert_eq!(decoded["DedupeDiscovery"]["OperationId"], "discover");
        } else {
            assert_eq!(decoded.get("DedupeDiscovery"), Some(&Value::Null));
        }
    }

    let mut invalid = sessions["final"].clone();
    invalid["StartedAt"] = Value::Null;
    assert!(serde_json::from_value::<UploadSessionDto>(invalid).is_err());
    let mut missing = sessions["new"].clone();
    missing.as_object_mut().unwrap().remove("CompletedAt");
    assert!(serde_json::from_value::<UploadSessionDto>(missing).is_err());
}
