# Decodes the Diff response in test-vectors/sdk/diff-return-value.json with the installed generated models. Grace.Shared.Diff
# and Grace's JSON options produced that file, and the Rust SDK decodes the same file, so neither check depends on a
# generated serializer. No request is sent.
import unittest
from pathlib import Path

from grace_sdk._generated.openapi.models.diff_return_value import DiffReturnValue

DIFF_JSON = Path(__file__).resolve().parents[4] / "test-vectors" / "sdk" / "diff-return-value.json"


def summarize(pieces):
    """Reads each DiffPiece as (Type, Position, Text), with None for a property Grace left out."""
    return [(None if piece.type is None else piece.type.value, piece.position, piece.text) for piece in pieces]


class GeneratedDiffDecodeTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.diff = DiffReturnValue.from_json(DIFF_JSON.read_text(encoding="utf-8")).return_value

    def test_differences_decode_their_camel_case_values(self):
        self.assertEqual(
            [
                (difference.difference_type.value, difference.file_system_entry_type.value, difference.relative_path)
                for difference in self.diff.differences
            ],
            [("change", "file", "src/readme.txt"), ("add", "directory", "src/docs")],
        )

    def test_inline_pieces_decode_text_types_and_an_omitted_type(self):
        self.assertEqual(
            summarize(self.diff.file_diffs[0].inline_diff[0]),
            [
                ("deleted", None, "beta"),
                ("inserted", 2, "beta changed"),
                (None, 3, "gamma"),
                (None, 4, "delta"),
            ],
        )

    def test_side_by_side_pieces_decode_imaginary_pieces_without_text(self):
        old_sections = self.diff.file_diffs[0].side_by_side_old

        modified = old_sections[0][0]
        self.assertEqual(summarize([modified]), [("modified", 2, "beta")])
        self.assertEqual(
            summarize(modified.sub_pieces),
            [(None, 1, "beta"), ("imaginary", None, None), ("imaginary", None, None)],
        )

        # An empty line keeps its empty Text, so it stays distinct from an imaginary piece without Text.
        self.assertEqual(
            summarize(old_sections[1]),
            [(None, 3, "gamma"), (None, 4, "delta"), ("imaginary", None, None), (None, 5, "")],
        )


if __name__ == "__main__":
    unittest.main()
