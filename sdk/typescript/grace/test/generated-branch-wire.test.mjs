// Calls the built generated GetBranch operation against an in-process HTTP endpoint. The response bodies below are
// handwritten Grace envelopes with the camelCase enum values Grace Server sends, so the check does not depend on the generated serializer.
import assert from "node:assert/strict";
import { createServer } from "node:http";
import { test } from "node:test";
import { BranchesApi, Configuration } from "../dist/internal/generated/openapi/index.js";

const zero = "00000000-0000-0000-0000-000000000000";
const sha256Pattern = /^[a-f0-9]{64}$/;
const blake3Pattern = /^[a-f0-9]{64}$/;
const guidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;

const ownerId = "9dd5f81f-dc43-4839-9173-85d09394f30f";
const organizationId = "e35d64a9-b990-44f5-bf02-32ad7d15630c";
const repositoryId = "ab6f35ef-6e01-440b-8f9b-c343a5272095";
const branchId = "de7bf47d-23ae-4599-af68-68a317ea390d";

const promotion = {
  Class: "ReferenceDto",
  ReferenceId: "c8f9bac8-d489-46c7-917f-b36b7d9efa9a",
  OwnerId: ownerId,
  OrganizationId: organizationId,
  RepositoryId: repositoryId,
  BranchId: branchId,
  DirectoryId: "33a4e36b-828f-4fae-9343-50b6560dc842",
  Sha256Hash: "805331a98813206270e35564769e8bb59eea02aeb7b27c7d6c63e625e1857243",
  Blake3Hash: "9a35d91b2f631be9025de753139b88f7b1e71385c412bc3986ff2f38f230841d",
  ReferenceType: "promotion",
  ReferenceText: "Promote release candidate.",
  Links: [],
  CreatedAt: "2026-06-04T18:15:00Z",
  DeleteReason: "",
};

const absent = {
  Class: "ReferenceDto",
  ReferenceId: zero,
  OwnerId: zero,
  OrganizationId: zero,
  RepositoryId: zero,
  BranchId: zero,
  DirectoryId: zero,
  Sha256Hash: "",
  Blake3Hash: "",
  ReferenceType: "save",
  ReferenceText: "",
  Links: [],
  CreatedAt: "2000-01-01T00:00:00Z",
  DeleteReason: "",
};

function branchEnvelope(overrides = {}) {
  return {
    ReturnValue: {
      Class: "BranchDto",
      BranchId: branchId,
      BranchName: "main",
      ParentBranchId: zero,
      OwnerId: ownerId,
      OrganizationId: organizationId,
      RepositoryId: repositoryId,
      BasedOn: promotion,
      UserId: "user:alice",
      AssignEnabled: false,
      PromotionEnabled: true,
      CommitEnabled: true,
      CheckpointEnabled: true,
      SaveEnabled: true,
      TagEnabled: true,
      ExternalEnabled: false,
      AutoRebaseEnabled: true,
      PromotionMode: "IndividualOnly",
      LatestReference: promotion,
      LatestPromotion: promotion,
      LatestCommit: absent,
      LatestCheckpoint: absent,
      LatestSave: absent,
      ShouldRecomputeLatestReferences: false,
      CreatedAt: "2026-06-04T18:15:00Z",
      DeleteReason: "",
      ...overrides,
    },
    EventTime: "2026-06-04T18:15:00Z",
    CorrelationId: "cli-20260604T181500Z-0001",
    Properties: { Path: "/branch/get" },
  };
}

/**
 * Reads one type-specific latest slot from the generated model. A real Reference has a non-zero ReferenceId and both
 * hashes; absence is the canonical ReferenceDto.Default value. Anything else, including a zero ReferenceId with real
 * hashes, fails.
 */
function readLatestSlot(name, slot) {
  if (slot === null || typeof slot !== "object") {
    throw new Error(`${name} was not decoded as a Reference.`);
  }

  if (slot.ReferenceId === zero) {
    const canonical =
      slot.Class === "ReferenceDto" &&
      [slot.OwnerId, slot.OrganizationId, slot.RepositoryId, slot.BranchId, slot.DirectoryId].every((id) => id === zero) &&
      slot.Sha256Hash === "" &&
      slot.Blake3Hash === "" &&
      slot.ReferenceType === "save" &&
      slot.ReferenceText === "" &&
      Array.isArray(slot.Links) &&
      slot.Links.length === 0 &&
      slot.CreatedAt instanceof Date &&
      slot.CreatedAt.toISOString() === "2000-01-01T00:00:00.000Z" &&
      slot.CreatedBy === undefined &&
      slot.UpdatedAt === undefined &&
      slot.DeletedAt === undefined &&
      slot.DeleteReason === "";

    if (!canonical) {
      throw new Error(`${name} has a zero ReferenceId but is not the canonical absent Reference.`);
    }

    return null;
  }

  if (typeof slot.ReferenceId !== "string" || !guidPattern.test(slot.ReferenceId)) {
    throw new Error(`${name} has no ReferenceId.`);
  }

  if (!sha256Pattern.test(slot.Sha256Hash ?? "") || !blake3Pattern.test(slot.Blake3Hash ?? "")) {
    throw new Error(`${name} is a real Reference without both hashes.`);
  }

  if (!(slot.CreatedAt instanceof Date) || Number.isNaN(slot.CreatedAt.getTime())) {
    throw new Error(`${name} CreatedAt was not decoded as a date.`);
  }

  return { referenceId: slot.ReferenceId, sha256Hash: slot.Sha256Hash, blake3Hash: slot.Blake3Hash };
}

function readBranch(returnValue) {
  const branch = returnValue?.ReturnValue;
  if (!branch || typeof branch.BranchId !== "string") {
    throw new Error("GetBranch response did not decode a BranchId.");
  }

  return {
    branchId: branch.BranchId,
    latestPromotion: readLatestSlot("LatestPromotion", branch.LatestPromotion),
    latestCommit: readLatestSlot("LatestCommit", branch.LatestCommit),
  };
}

async function withBranchEndpoint(responseBody, run) {
  const requests = [];
  const server = createServer((request, response) => {
    const chunks = [];
    request.on("data", (chunk) => chunks.push(chunk));
    request.on("end", () => {
      requests.push({
        method: request.method,
        url: request.url,
        contentType: request.headers["content-type"],
        body: JSON.parse(Buffer.concat(chunks).toString("utf8")),
      });
      response.writeHead(200, { "Content-Type": "application/json" });
      response.end(JSON.stringify(responseBody));
    });
  });

  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  try {
    const { port } = server.address();
    const branches = new BranchesApi(new Configuration({ basePath: `http://127.0.0.1:${port}` }));
    return await run(branches, requests);
  } finally {
    await new Promise((resolve) => server.close(resolve));
  }
}

const selection = { OwnerId: ownerId, OrganizationId: organizationId, RepositoryId: repositoryId, BranchId: branchId };

test("generated GetBranch posts to /branch/get and reads a real promotion and an absent commit", async () => {
  await withBranchEndpoint(branchEnvelope(), async (branches, requests) => {
    const returnValue = await branches.getBranch({ getBranchParameters: selection });

    assert.equal(requests.length, 1);
    assert.equal(requests[0].method, "POST");
    assert.equal(requests[0].url, "/branch/get");
    assert.equal(requests[0].contentType, "application/json");
    assert.equal(requests[0].body.BranchId, branchId);

    assert.deepEqual(readBranch(returnValue), {
      branchId,
      latestPromotion: {
        referenceId: promotion.ReferenceId,
        sha256Hash: promotion.Sha256Hash,
        blake3Hash: promotion.Blake3Hash,
      },
      latestCommit: null,
    });
  });
});

test("a zero ReferenceId with real hashes fails the wire check", async () => {
  const malformed = { ...absent, Sha256Hash: promotion.Sha256Hash, Blake3Hash: promotion.Blake3Hash };

  await withBranchEndpoint(branchEnvelope({ LatestCommit: malformed }), async (branches) => {
    const returnValue = await branches.getBranch({ getBranchParameters: selection });
    assert.throws(() => readBranch(returnValue), /LatestCommit has a zero ReferenceId but is not the canonical absent Reference/);
  });
});

test("the wire check rejects a union decoder that drops the Reference", async () => {
  // OpenAPI Generator's camelCase property naming makes its oneOf decoder return {} for Grace's PascalCase JSON.
  await withBranchEndpoint(branchEnvelope(), async (branches) => {
    const returnValue = await branches.getBranch({ getBranchParameters: selection });
    const broken = { ...returnValue, ReturnValue: { ...returnValue.ReturnValue, LatestPromotion: {} } };
    assert.throws(() => readBranch(broken), /LatestPromotion has no ReferenceId/);
  });
});
