// Decodes the Diff response in test-vectors/sdk/diff-return-value.json with the generated models. Grace.Shared.Diff and
// Grace's JSON options produced that file, and the Python SDK decodes the same file, so neither check depends on a
// generated serializer. No request is sent.

use crate::openapi::models::{
    ChangeType, DiffApiDto, DiffPiece, DiffReturnValue, DifferenceType, FileSystemEntryType,
};

const DIFF_JSON: &str = include_str!("../../../../test-vectors/sdk/diff-return-value.json");

/// Decodes the shared Diff response.
fn diff() -> DiffApiDto {
    let returned: DiffReturnValue = serde_json::from_str(DIFF_JSON).expect("Diff response");
    *returned.return_value
}

/// Reads each DiffPiece as (Type, Position, Text), with None for a property Grace left out.
fn summarize(pieces: &[DiffPiece]) -> Vec<(Option<ChangeType>, Option<i32>, Option<&str>)> {
    pieces
        .iter()
        .map(|piece| (piece.r#type, piece.position, piece.text.as_deref()))
        .collect()
}

#[test]
fn differences_decode_their_camel_case_values() {
    let differences = diff().differences.expect("Differences");
    let values: Vec<_> = differences
        .iter()
        .map(|difference| {
            (
                difference.difference_type,
                difference.file_system_entry_type,
                difference.relative_path.as_str(),
            )
        })
        .collect();

    assert_eq!(
        values,
        [
            (
                DifferenceType::Change,
                FileSystemEntryType::File,
                "src/readme.txt"
            ),
            (
                DifferenceType::Add,
                FileSystemEntryType::Directory,
                "src/docs"
            ),
        ]
    );
}

#[test]
fn inline_pieces_decode_text_types_and_an_omitted_type() {
    let file_diffs = diff().file_diffs.expect("FileDiffs");

    assert_eq!(
        summarize(&file_diffs[0].inline_diff[0]),
        [
            (Some(ChangeType::Deleted), None, Some("beta")),
            (Some(ChangeType::Inserted), Some(2), Some("beta changed")),
            (None, Some(3), Some("gamma")),
            (None, Some(4), Some("delta")),
        ]
    );
}

#[test]
fn side_by_side_pieces_decode_imaginary_pieces_without_text() {
    let file_diffs = diff().file_diffs.expect("FileDiffs");
    let old_sections = &file_diffs[0].side_by_side_old;

    let modified = &old_sections[0][0];
    assert_eq!(
        summarize(std::slice::from_ref(modified)),
        [(Some(ChangeType::Modified), Some(2), Some("beta"))]
    );
    assert_eq!(
        summarize(modified.sub_pieces.as_deref().expect("SubPieces")),
        [
            (None, Some(1), Some("beta")),
            (Some(ChangeType::Imaginary), None, None),
            (Some(ChangeType::Imaginary), None, None),
        ]
    );

    // An empty line keeps its empty Text, so it stays distinct from an imaginary piece without Text.
    assert_eq!(
        summarize(&old_sections[1]),
        [
            (None, Some(3), Some("gamma")),
            (None, Some(4), Some("delta")),
            (Some(ChangeType::Imaginary), None, None),
            (None, Some(5), Some("")),
        ]
    );
}
