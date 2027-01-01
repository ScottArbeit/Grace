"""Decode complete synthetic Grace responses without any transport."""

import json
import unittest
from datetime import datetime, timezone
from pathlib import Path

from grace_sdk._generated.openapi.models.branch_api_dto import BranchApiDto
from grace_sdk._generated.openapi.models.branch_dto import BranchDto
from grace_sdk._generated.openapi.models.directory_version import DirectoryVersion
from grace_sdk._generated.openapi.models.file_version import FileVersion
from grace_sdk._generated.openapi.models.organization_dto import OrganizationDto

SAMPLES = json.loads(
    (Path(__file__).resolve().parents[4] / "test-vectors/sdk/organization-and-versions.json").read_text(encoding="utf-8")
)


class OrganizationAndVersionTests(unittest.TestCase):
    """Exercise each omission independently, without filling in defaults."""

    def test_updated_organization(self):
        """Preserve the instant and fractional seconds of a normal update."""
        org = OrganizationDto.from_dict(SAMPLES["UpdatedOrganization"])
        self.assertEqual(org.updated_at, datetime(2026, 7, 2, 10, 11, 12, 345000, timezone.utc))

    def test_empty_directory(self):
        """No child can mask an omitted HashesValidated."""
        directory = DirectoryVersion.from_dict(SAMPLES["EmptyDirectory"])
        self.assertEqual(directory.relative_path, "vacant")
        self.assertEqual(directory.size, 0)
        self.assertEqual(directory.files, [])

    def test_mixed_directory(self):
        """Keep both files in the order Grace returned them."""
        directory = DirectoryVersion.from_dict(SAMPLES["MixedDirectory"])
        self.assertEqual(directory.size, 17)
        self.assertEqual([file.relative_path for file in directory.files], ["notes/readme.txt", "notes/blank.txt"])

    def test_text(self):
        """Only the binary indicator is omitted."""
        file = FileVersion.from_dict(SAMPLES["Text"])
        self.assertEqual(file.relative_path, "notes/readme.txt")
        self.assertEqual(file.size, 17)

    def test_empty_text(self):
        """Both default file fields are absent."""
        file = FileVersion.from_dict(SAMPLES["EmptyText"])
        self.assertEqual(file.relative_path, "notes/blank.txt")

    def test_zero_binary(self):
        """A supplied binary flag isolates the omitted zero length."""
        file = FileVersion.from_dict(SAMPLES["ZeroBinary"])
        self.assertEqual(file.relative_path, "notes/zero.bin")
        self.assertIs(file.is_binary, True)

    def test_rebased_branch(self):
        """Both Branch routes return a complete Reference with an object link."""
        body = (Path(__file__).resolve().parents[4] / "test-vectors/sdk/branch-rebased.json").read_text(encoding="utf-8")
        for model in (BranchApiDto, BranchDto):
            with self.subTest(model=model.__name__):
                branch = model.from_json(body)
                reference = branch.latest_reference
                self.assertEqual(reference.reference_type.value, "rebase")
                self.assertEqual(reference.links, [{"basedOn": branch.based_on.reference_id}])
                self.assertEqual(branch.updated_at, datetime(2026, 7, 2, 10, 11, 12, 345000, timezone.utc))
