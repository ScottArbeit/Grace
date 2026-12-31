// Grace serialized the DTOs directly, without the surrounding upload decision and events.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { instanceOfUploadSessionDto, UploadSessionDtoFromJSON } from "../dist/internal/generated/openapi/models/UploadSessionDto.js";
import { ContentBlockStoragePlacementFromJSON } from "../dist/internal/generated/openapi/models/ContentBlockStoragePlacement.js";

const vectors = new URL("../../../../test-vectors/sdk/", import.meta.url);
const sessions = JSON.parse(readFileSync(new URL("upload-sessions.json", vectors), "utf8"));
const placements = JSON.parse(readFileSync(new URL("upload-placements.json", vectors), "utf8"));
const fields = ["CompletedAt", "FinalizedManifestAddress", "DedupeDiscovery",
  "CleanupReminderScheduledAt", "CleanupReminderOperationId", "LastOperationId"];

test("the generated guard requires all six keys even when their values are null", () => {
  assert.equal(instanceOfUploadSessionDto(sessions.unset), true);
  const unset = UploadSessionDtoFromJSON(sessions.unset);
  for (const field of fields) {
    assert.equal(unset[field], null, field);
    const missing = { ...sessions.unset };
    delete missing[field];
    assert.equal(instanceOfUploadSessionDto(missing), false, field);
  }
});

test("completion precedes cleanup scheduling", () => {
  const started = UploadSessionDtoFromJSON(sessions.new);
  assert.equal(started.CompletedAt, null);
  assert.equal(started.LastOperationId, "start");
  const finalized = UploadSessionDtoFromJSON(sessions.final);
  assert.equal(finalized.CompletedAt.toISOString(), "2026-01-01T00:01:00.000Z");
  assert.equal(finalized.FinalizedManifestAddress, sessions.final.FinalizedManifest.ManifestAddress);
  assert.equal(finalized.DedupeDiscovery.OperationId, "discover");
  assert.equal(finalized.CleanupReminderScheduledAt, null);
  assert.equal(finalized.CleanupReminderOperationId, null);
  assert.equal(finalized.LastOperationId, "finish");
  const pending = UploadSessionDtoFromJSON(sessions.pending);
  assert.equal(pending.CleanupReminderScheduledAt.toISOString(), "2026-01-02T00:00:00.000Z");
  assert.equal(pending.CleanupReminderOperationId, "cleanup");
  assert.equal(pending.LastOperationId, "cleanup");
});

test("the placement decoder maps absent and null ETags to undefined and keeps a supplied tag", () => {
  const missing = { ...placements.null };
  delete missing.ETag;
  assert.equal(ContentBlockStoragePlacementFromJSON(missing).ETag, undefined);
  assert.equal(ContentBlockStoragePlacementFromJSON(placements.null).ETag, undefined);
  assert.equal(ContentBlockStoragePlacementFromJSON(placements.tagged).ETag, "tag");
});
