// Grace serialized the DTOs directly, without the surrounding upload decision and events.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { test } from "node:test";
import { UploadSessionDtoFromJSON } from "../dist/internal/generated/openapi/models/UploadSessionDto.js";

const sessions = JSON.parse(readFileSync(new URL("../../../../test-vectors/sdk/upload-sessions.json", import.meta.url), "utf8"));

test("upload session dates stay null until populated", () => {
  const started = UploadSessionDtoFromJSON(sessions.new);
  assert.equal(started.CompletedAt, null);
  assert.equal(started.CleanupReminderScheduledAt, null);
  const finalized = UploadSessionDtoFromJSON(sessions.final);
  assert.equal(finalized.CompletedAt.toISOString(), "2026-01-01T00:01:00.000Z");
  assert.equal(finalized.CleanupReminderScheduledAt.toISOString(), "2026-01-01T00:00:00.000Z");
});
