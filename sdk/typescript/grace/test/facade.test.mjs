import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { gzipSync } from "node:zlib";
import {
  GraceClient,
  GraceError,
  GRACE_CLIENT_TYPE,
  GRACE_CLIENT_VERSION,
  GRACE_HEADER_NAMES,
} from "../dist/index.js";

test("public exports stay facade-first", async () => {
  const exports = Object.keys(await import("../dist/index.js")).sort();

  assert.deepEqual(exports, [
    "DEFAULT_GRACE_BASE_URL",
    "DEFAULT_MANIFEST_ELIGIBILITY_POLICY",
    "GRACE_CHUNKING_SUITE_ID",
    "GRACE_CLIENT_TYPE",
    "GRACE_CLIENT_VERSION",
    "GRACE_CONTENT_BLOCK_FORMAT",
    "GRACE_HEADER_NAMES",
    "GRACE_PROTOCOL_VECTOR_SUITE",
    "GRACE_PROTOCOL_VERSION",
    "GraceClient",
    "GraceContentBlockError",
    "GraceError",
    "GraceManifestValidationError",
    "assertCanonicalGraceAddress",
    "bytesToHex",
    "computeBlake3Bytes",
    "computeBlake3Hex",
    "computeChunkAddress",
    "computeContentBlockAddress",
    "computeManifestAddress",
    "contentBlockPreimage",
    "decideManifestEligibility",
    "decodeContentBlock",
    "detectBinaryByNulScan",
    "encodeContentBlock",
    "hexToBytes",
    "isCanonicalGraceAddress",
    "manifestPreimage",
    "validateFileManifest",
  ]);
});

test("default request policy sends pinned API version and TypeScript Node identity", async () => {
  const calls = [];
  const client = new GraceClient({
    fetch: async (url, init) => {
      calls.push({ init, url });
      return jsonResponse({ ReturnValue: "ok" }, { "X-Correlation-Id": "corr-response" });
    },
  });

  const response = await client.request({ path: "/owner/get", query: { ownerName: "scott", include: true } });

  assert.equal(client.contract.apiContractVersion, "2023-10-01");
  assert.notEqual(client.apiVersion, "edge");
  assert.equal(calls[0].url.toString(), "http://localhost:5000/owner/get?ownerName=scott&include=true");
  assert.equal(calls[0].init.headers.get(GRACE_HEADER_NAMES.apiVersion), "2023-10-01");
  assert.equal(calls[0].init.headers.get(GRACE_HEADER_NAMES.clientType), GRACE_CLIENT_TYPE);
  assert.equal(calls[0].init.headers.get(GRACE_HEADER_NAMES.clientVersion), GRACE_CLIENT_VERSION);
  assert.equal(response.correlationId, "corr-response");
});

test("explicit base URL, API version, bearer auth, and correlation ID are applied", async () => {
  const calls = [];
  const client = new GraceClient({
    apiVersion: "latest",
    auth: async () => "token-value",
    baseUrl: "https://grace.example.test/api/",
    correlationId: () => "corr-option",
    fetch: async (url, init) => {
      calls.push({ init, url });
      return jsonResponse({ ReturnValue: { id: 1 } });
    },
  });

  await client.request({ body: { Name: "sample" }, path: "repository/create", correlationId: "corr-request" });

  assert.equal(calls[0].url.toString(), "https://grace.example.test/api/repository/create");
  assert.equal(calls[0].init.method, "POST");
  assert.equal(calls[0].init.headers.get(GRACE_HEADER_NAMES.apiVersion), "latest");
  assert.equal(calls[0].init.headers.get("Authorization"), "Bearer token-value");
  assert.equal(calls[0].init.headers.get(GRACE_HEADER_NAMES.correlationId), "corr-request");
  assert.equal(calls[0].init.headers.get("Content-Type"), "application/json");
  assert.equal(calls[0].init.body, '{"Name":"sample"}');
});

test("GraceError preserves non-2xx lifecycle headers and unsupported-client details", async () => {
  const client = new GraceClient({
    fetch: async () =>
      jsonResponse(
        {
          Error: "UnsupportedClientVersion",
          CorrelationId: "corr-body",
          Properties: {
            recommendedVersion: "0.2.0",
          },
        },
        {
          "X-Correlation-Id": "corr-header",
          "X-Grace-Client-Support-Status": "unsupported",
          "X-Grace-Client-Unsupported-After": "2026-12-01",
          "X-Grace-Client-Min-Version": "0.1.0",
          "X-Grace-Client-Recommended-Version": "0.2.0",
          "X-Grace-Client-Update-Url": "https://github.com/ScottArbeit/Grace/releases",
          UploadSessionLifecycleState: "Finalized",
          UploadSessionLifecycleReason: "manifest-finalized",
        },
        426,
      ),
  });

  await assert.rejects(
    client.request({ path: "/storage/startUploadSession" }),
    (error) => {
      assert.ok(error instanceof GraceError);
      assert.equal(error.status, 426);
      assert.equal(error.message, "UnsupportedClientVersion");
      assert.equal(error.correlationId, "corr-header");
      assert.equal(error.unsupportedClient, true);
      assert.equal(error.lifecycle.supportStatus, "unsupported");
      assert.equal(error.lifecycle.recommendedVersion, "0.2.0");
      assert.equal(error.lifecycle.uploadSessionState, "Finalized");
      assert.equal(error.lifecycle.uploadSessionReason, "manifest-finalized");
      assert.equal(error.properties.recommendedVersion, "0.2.0");
      return true;
    },
  );
});

test("Tier 2 upload requests a server-issued URI and uploads local bytes without leaking Grace auth", async () => {
  const temp = await mkdtemp(join(tmpdir(), "grace-upload-"));
  const sourcePath = join(temp, "hello.txt");
  await writeFile(sourcePath, "hello grace");

  const calls = [];
  const client = new GraceClient({
    auth: "secret-token",
    correlationId: () => "corr-upload",
    fetch: async (url, init) => {
      calls.push({ init, url });

      if (url.toString() === "http://localhost:5000/storage/getUploadUri") {
        const body = JSON.parse(init.body);
        assert.equal(init.headers.get(GRACE_HEADER_NAMES.apiVersion), "2023-10-01");
        assert.equal(init.headers.get(GRACE_HEADER_NAMES.clientType), GRACE_CLIENT_TYPE);
        assert.equal(init.headers.get(GRACE_HEADER_NAMES.clientVersion), GRACE_CLIENT_VERSION);
        assert.equal(init.headers.get("Authorization"), "Bearer secret-token");
        assert.equal(init.headers.get(GRACE_HEADER_NAMES.correlationId), "corr-upload");
        assert.equal(body.CorrelationId, "corr-upload");
        assert.equal(body.RepositoryName, "repo");
        assert.equal(body.FileVersions[0].RelativePath, "docs/hello.txt");
        assert.equal(body.FileVersions[0].Class, "FileVersion");
        assert.equal(body.FileVersions[0].IsBinary, true);
        assert.equal(body.FileVersions[0].Size, 11);
        assert.match(body.FileVersions[0].Sha256Hash, /^[a-f0-9]{64}$/);
        assert.equal(body.FileVersions[0].ContentReference.ReferenceType, "WholeFileContent");
        return jsonResponse({ "docs/hello.txt": "https://storage.example.test/upload?sig=hidden" }, {
          "X-Correlation-Id": "corr-upload-response",
          "X-Grace-Client-Support-Status": "supported",
        });
      }

      assert.equal(url.toString(), "https://storage.example.test/upload?sig=hidden");
      assert.equal(init.method, "PUT");
      assert.equal(init.headers.get("Authorization"), null);
      assert.equal(init.headers.get(GRACE_HEADER_NAMES.apiVersion), null);
      assert.equal(await init.body.text(), "hello grace");
      return new Response(undefined, {
        headers: { UploadSessionLifecycleState: "WholeFileUploaded" },
        status: 201,
      });
    },
  });

  try {
    const result = await client.uploadFile({
      filePath: sourcePath,
      relativePath: "docs/hello.txt",
      repositoryName: "repo",
    });

    assert.equal(result.relativePath, "docs/hello.txt");
    assert.match(result.sha256Hash, /^[a-f0-9]{64}$/);
    assert.equal(result.size, 11);
    assert.equal(result.uriRequest.correlationId, "corr-upload-response");
    assert.equal(result.uriRequest.lifecycle.supportStatus, "supported");
    assert.equal(result.transfer.status, 201);
    assert.equal(result.transfer.lifecycle.uploadSessionState, "WholeFileUploaded");
    assert.equal(calls.length, 2);
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});

/**
 * Uploads one temporary file through a fake Grace and fake storage. When replacement is given, the fake Grace rewrites
 * the file while it answers getUploadUri. Storage returns the supplied response or a successful upload by default.
 */
async function uploadThroughFakes({ content, replacement, storageResponse }) {
  const temp = await mkdtemp(join(tmpdir(), "grace-upload-integrity-"));
  const sourcePath = join(temp, "sample.txt");
  await writeFile(sourcePath, content);

  let requestedFileVersion;
  let uploadedBytes;
  const client = new GraceClient({
    fetch: async (url, init) => {
      if (url.toString() === "http://localhost:5000/storage/getUploadUri") {
        requestedFileVersion = JSON.parse(init.body).FileVersions[0];

        if (replacement !== undefined) {
          await writeFile(sourcePath, replacement);
        }

        return jsonResponse({ "docs/sample.txt": "https://storage.example.test/upload?sig=hidden" });
      }

      assert.equal(url.toString(), "https://storage.example.test/upload?sig=hidden");
      uploadedBytes = Buffer.from(await init.body.arrayBuffer());
      return storageResponse ?? new Response(undefined, { status: 201 });
    },
  });

  try {
    const result = await client.uploadFile({
      filePath: sourcePath,
      relativePath: "docs/sample.txt",
      repositoryName: "repo",
    });

    return { requestedFileVersion, result, uploadedBytes };
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
}

for (const [contentType, body, expected] of [
  ["Application/JsOn ; charset=UTF-8", '{"Error":"MiXeD"}', { Error: "MiXeD" }],
  ['text/plain; note="Application/JSON"', "Keep MiXeD", "Keep MiXeD"],
  ["application/json-seq", '{"Error":"MiXeD"}', '{"Error":"MiXeD"}'],
]) {
  test(`Tier 2 transfer errors use the media type in ${contentType}`, async () => {
    const storageResponse = new Response(body, { status: 400, headers: { "Content-Type": contentType } });
    await assert.rejects(uploadThroughFakes({ content: "sample", storageResponse }), (error) => {
      assert.ok(error instanceof GraceError, String(error));
      assert.equal(error.status, 400);
      assert.deepEqual(error.body, expected);
      return true;
    });
  });
}

test("Tier 2 upload sends and returns the whole file's BLAKE3 hash", async () => {
  const vectorPath = new URL("../../../../test-vectors/protocol/content-addresses.v1.json", import.meta.url);
  const { vectors } = JSON.parse(await readFile(vectorPath, "utf8"));

  for (const vector of vectors.blake3) {
    const { requestedFileVersion, result } = await uploadThroughFakes({ content: vector.utf8 });

    assert.equal(requestedFileVersion.Blake3Hash, vector.hash, vector.name);
    assert.equal(result.fileVersion.Blake3Hash, vector.hash, vector.name);
  }
});

test("Tier 2 upload sends the bytes it hashed when the file changes on disk during the upload", async () => {
  const { requestedFileVersion, result, uploadedBytes } = await uploadThroughFakes({
    content: "original bytes",
    replacement: "different and longer bytes",
  });

  assert.equal(uploadedBytes.toString("utf8"), "original bytes");
  assert.equal(requestedFileVersion.Sha256Hash, sha256Hex(uploadedBytes));
  assert.equal(requestedFileVersion.Size, uploadedBytes.byteLength);
  assert.equal(result.size, uploadedBytes.byteLength);
});

test("Tier 4 local progress for upload reports sanitized milestones only", async () => {
  const temp = await mkdtemp(join(tmpdir(), "grace-upload-progress-"));
  const sourcePath = join(temp, "secret-local-file.txt");
  const credentialBearingUri = "https://storage.example.test/upload/private?sig=secret-token&sp=rw";
  await writeFile(sourcePath, "hello grace");

  const progressEvents = [];
  const client = new GraceClient({
    auth: "grace-api-token",
    fetch: async (url) => {
      if (url.toString() === "http://localhost:5000/storage/getUploadUri") {
        return jsonResponse({ "docs/hello.txt": credentialBearingUri });
      }

      assert.equal(url.toString(), credentialBearingUri);
      return new Response(undefined, { status: 201 });
    },
  });

  try {
    await client.uploadFile({
      filePath: sourcePath,
      onProgress: (event) => progressEvents.push(event),
      relativePath: "docs/hello.txt",
      repositoryName: "repo",
    });

    assert.deepEqual(progressEvents, [
      {
        bytesTransferred: 0,
        operation: "upload",
        relativePath: "docs/hello.txt",
        stage: "api-requested",
        totalBytes: 11,
      },
      {
        bytesTransferred: 0,
        operation: "upload",
        relativePath: "docs/hello.txt",
        stage: "transfer-started",
        totalBytes: 11,
      },
      {
        bytesTransferred: 11,
        operation: "upload",
        relativePath: "docs/hello.txt",
        stage: "transfer-completed",
        status: 201,
        totalBytes: 11,
      },
    ]);

    const serializedProgress = JSON.stringify(progressEvents);
    assert.equal(serializedProgress.includes(sourcePath), false);
    assert.equal(serializedProgress.includes(credentialBearingUri), false);
    assert.equal(serializedProgress.includes("secret-token"), false);
    assert.equal(serializedProgress.includes("grace-api-token"), false);
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});

test("Tier 2 download requests a raw text URI and writes bytes to an existing output path", async () => {
  const temp = await mkdtemp(join(tmpdir(), "grace-download-"));
  const outputPath = join(temp, "hello.txt");

  const calls = [];
  const client = new GraceClient({
    fetch: async (url, init) => {
      calls.push({ init, url });

      if (url.toString() === "http://localhost:5000/storage/getDownloadUri") {
        const body = JSON.parse(init.body);
        assert.equal(init.headers.get("Accept"), "text/plain");
        assert.equal(body.FileVersion, undefined);
        assert.equal(body.ReferenceId, "11111111-1111-4111-8111-111111111111");
        assert.equal(body.RelativePath, "docs/hello.txt");
        assert.equal(body.Sha256Hash, sha256Hex("downloaded bytes"));
        assert.equal(body.Blake3Hash, "def456");
        return textResponse("https://storage.example.test/download?sig=hidden", {
          "X-Correlation-Id": "corr-download-response",
          "X-Grace-Client-Recommended-Version": "0.0.0-s12",
        });
      }

      assert.equal(url.toString(), "https://storage.example.test/download?sig=hidden");
      assert.equal(init.method, "GET");
      assert.equal(init.headers?.get?.("Authorization") ?? null, null);
      return new Response("downloaded bytes", {
        headers: { UploadSessionLifecycleReason: "whole-file-download" },
      });
    },
  });

  try {
    const result = await client.downloadFile({
      referenceId: "11111111-1111-4111-8111-111111111111",
      fileVersion: {
        RelativePath: "docs/hello.txt",
        Sha256Hash: sha256Hex("downloaded bytes"),
        Blake3Hash: "def456",
        IsBinary: true,
        Size: 16,
      },
      outputPath,
      repositoryName: "repo",
    });

    assert.equal(await readFile(outputPath, "utf8"), "downloaded bytes");
    assert.equal(result.bytesWritten, 16);
    assert.equal(result.uriRequest.body, "https://storage.example.test/download?sig=hidden");
    assert.equal(result.uriRequest.lifecycle.recommendedVersion, "0.0.0-s12");
    assert.equal(result.transfer.lifecycle.uploadSessionReason, "whole-file-download");
    assert.equal(calls.length, 2);
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});

test("Tier 4 local progress for download reports sanitized milestones only", async () => {
  const temp = await mkdtemp(join(tmpdir(), "grace-download-progress-"));
  const outputPath = join(temp, "secret-output.txt");
  const credentialBearingUri = "https://storage.example.test/download/private?sig=secret-download-token";

  const progressEvents = [];
  const client = new GraceClient({
    fetch: async (url) => {
      if (url.toString() === "http://localhost:5000/storage/getDownloadUri") {
        return textResponse(credentialBearingUri);
      }

      assert.equal(url.toString(), credentialBearingUri);
      return new Response("downloaded bytes", { status: 200 });
    },
  });

  try {
    await client.downloadFile({
      referenceId: "11111111-1111-4111-8111-111111111111",
      fileVersion: {
        RelativePath: "docs/hello.txt",
        Sha256Hash: sha256Hex("downloaded bytes"),
        IsBinary: true,
        Size: 16,
      },
      onProgress: (event) => progressEvents.push(event),
      outputPath,
      repositoryName: "repo",
    });

    assert.deepEqual(progressEvents, [
      {
        bytesTransferred: 0,
        operation: "download",
        relativePath: "docs/hello.txt",
        stage: "api-requested",
        totalBytes: 16,
      },
      {
        bytesTransferred: 0,
        operation: "download",
        relativePath: "docs/hello.txt",
        stage: "transfer-started",
        totalBytes: 16,
      },
      {
        bytesTransferred: 16,
        operation: "download",
        relativePath: "docs/hello.txt",
        stage: "transfer-completed",
        status: 200,
        totalBytes: 16,
      },
    ]);

    const serializedProgress = JSON.stringify(progressEvents);
    assert.equal(serializedProgress.includes(outputPath), false);
    assert.equal(serializedProgress.includes(credentialBearingUri), false);
    assert.equal(serializedProgress.includes("secret-download-token"), false);
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});

test("Tier 2 transfer failures are surfaced as GraceError", async () => {
  const temp = await mkdtemp(join(tmpdir(), "grace-transfer-fail-"));
  const sourcePath = join(temp, "hello.txt");
  await writeFile(sourcePath, "hello grace");

  const client = new GraceClient({
    fetch: async (url) => {
      if (url.toString() === "http://localhost:5000/storage/getUploadUri") {
        return jsonResponse({ "docs/hello.txt": "https://storage.example.test/upload?sig=expired" });
      }

      return textResponse("expired", {
        "X-Grace-Client-Support-Status": "unsupported",
      }, 403);
    },
  });

  try {
    await assert.rejects(
      client.uploadFile({
        filePath: sourcePath,
        relativePath: "docs/hello.txt",
        repositoryName: "repo",
      }),
      (error) => {
        assert.ok(error instanceof GraceError);
        assert.equal(error.status, 403);
        assert.equal(error.message, "expired");
        assert.equal(error.unsupportedClient, true);
        return true;
      },
    );
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});

test("Tier 2 transfer rejects local path problems before contacting Grace", async () => {
  const calls = [];
  const client = new GraceClient({
    fetch: async (...args) => {
      calls.push(args);
      return jsonResponse({});
    },
  });

  await assert.rejects(
    client.uploadFile({
      filePath: join(tmpdir(), "grace-missing-file.txt"),
      relativePath: "docs/missing.txt",
      repositoryName: "repo",
    }),
    /Input file does not exist/,
  );

  await assert.rejects(
    client.downloadFile({
      referenceId: "11111111-1111-4111-8111-111111111111",
      fileVersion: { RelativePath: "docs/hello.txt", Sha256Hash: "abc123" },
      outputPath: join(tmpdir(), "missing-parent", "hello.txt"),
      repositoryName: "repo",
    }),
    /Output directory does not exist/,
  );

  assert.equal(calls.length, 0);
});

test("Tier 4 local progress callback exceptions stop transfer before credential-bearing storage use", async () => {
  const temp = await mkdtemp(join(tmpdir(), "grace-progress-fail-"));
  const sourcePath = join(temp, "hello.txt");
  await writeFile(sourcePath, "hello grace");

  const calls = [];
  const client = new GraceClient({
    fetch: async (url) => {
      calls.push(url.toString());

      if (url.toString() === "http://localhost:5000/storage/getUploadUri") {
        return jsonResponse({ "docs/hello.txt": "https://storage.example.test/upload?sig=must-not-be-used" });
      }

      throw new Error("Storage transfer should not start after a progress callback failure.");
    },
  });

  try {
    await assert.rejects(
      client.uploadFile({
        filePath: sourcePath,
        onProgress: () => {
          throw new Error("progress failed");
        },
        relativePath: "docs/hello.txt",
        repositoryName: "repo",
      }),
      /progress failed/,
    );

    assert.deepEqual(calls, ["http://localhost:5000/storage/getUploadUri"]);
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});

test("Tier 4 download progress callback exceptions stop before credential-bearing storage use", async () => {
  const temp = await mkdtemp(join(tmpdir(), "grace-download-progress-fail-"));
  const outputPath = join(temp, "hello.txt");
  const calls = [];
  const progressStages = [];

  const client = new GraceClient({
    fetch: async (url) => {
      calls.push(url.toString());

      if (url.toString() === "http://localhost:5000/storage/getDownloadUri") {
        return textResponse("https://storage.example.test/download?sig=must-not-be-used");
      }

      throw new Error("Storage transfer should not start after a progress callback failure.");
    },
  });

  try {
    await assert.rejects(
      client.downloadFile({
        referenceId: "11111111-1111-4111-8111-111111111111",
        fileVersion: {
          RelativePath: "docs/hello.txt",
          Sha256Hash: "abc123",
          IsBinary: true,
          Size: 16,
        },
        onProgress: (event) => {
          progressStages.push(event.stage);

          if (event.stage === "transfer-started") {
            throw new Error("download progress failed");
          }
        },
        outputPath,
        repositoryName: "repo",
      }),
      /download progress failed/,
    );

    assert.deepEqual(progressStages, ["api-requested", "transfer-started"]);
    assert.deepEqual(calls, ["http://localhost:5000/storage/getDownloadUri"]);
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});

/** Grace's serialized ContentReference for each way it stores a file. ReferenceType is camelCase on the wire. */
const contentReferences = {
  fileManifest: { ReferenceType: "fileManifest", Manifest: { ManifestAddress: "unused-by-download" } },
  wholeFileContent: { ReferenceType: "wholeFileContent" },
};

/** Builds a FileVersion the way Grace serializes it, which omits IsBinary when it is false. */
function serializedFileVersion({ content, isBinary, referenceType, sha256Hash }) {
  return {
    Blake3Hash: "b".repeat(64),
    ContentReference: contentReferences[referenceType],
    ...(isBinary ? { IsBinary: true } : {}),
    RelativePath: "docs/hello.txt",
    Sha256Hash: sha256Hash ?? sha256Hex(content),
    Size: content.byteLength,
  };
}

/**
 * Downloads one FileVersion through a fake Grace whose storage answers with the given transfer. When existingOutput is
 * given, the output file already holds those bytes and may be overwritten. Returns the getDownloadUri request body, the
 * outcome, and the output file's bytes or null when there is no output file.
 */
async function downloadThroughFakes({ existingOutput, fileVersion, transferBody, transferHeaders }) {
  const temp = await mkdtemp(join(tmpdir(), "grace-download-content-"));
  const outputPath = join(temp, "hello.txt");
  let requestBody;

  if (existingOutput !== undefined) {
    await writeFile(outputPath, existingOutput);
  }

  const client = new GraceClient({
    fetch: async (url, init) => {
      if (url.toString() === "http://localhost:5000/storage/getDownloadUri") {
        requestBody = JSON.parse(init.body);
        return textResponse("https://storage.example.test/assembled?sig=hidden");
      }

      assert.equal(url.toString(), "https://storage.example.test/assembled?sig=hidden");
      return new Response(transferBody, { headers: transferHeaders ?? {} });
    },
  });

  try {
    let result;
    let error;

    try {
      result = await client.downloadFile({
        referenceId: "11111111-1111-4111-8111-111111111111",
        allowOverwrite: existingOutput !== undefined,
        fileVersion,
        outputPath,
        repositoryName: "repo",
      });
    } catch (caught) {
      error = caught;
    }

    const written = await readFile(outputPath).catch(() => null);
    return { error, requestBody, result, written };
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
}

/** Downloads one manifest-backed FileVersion through the fakes. */
function downloadManifestFile({ content, isBinary, transferBody, transferHeaders, sha256Hash }) {
  return downloadThroughFakes({
    fileVersion: serializedFileVersion({ content, isBinary, referenceType: "fileManifest", sha256Hash }),
    transferBody,
    transferHeaders,
  });
}

test("Tier 2 manifest-backed download sends the whole-file proof and gunzips the server-assembled text file", async () => {
  const content = Buffer.from("assembled from content blocks\n");
  const { error, requestBody, result, written } = await downloadManifestFile({
    content,
    isBinary: false,
    transferBody: gzipSync(content),
  });

  assert.equal(error, undefined);
  assert.deepEqual(Object.keys(requestBody).sort(), ["Blake3Hash", "ReferenceId", "RelativePath", "RepositoryName", "Sha256Hash"]);
  assert.equal(requestBody.ReferenceId, "11111111-1111-4111-8111-111111111111");
  assert.equal(requestBody.RelativePath, "docs/hello.txt");
  assert.deepEqual(written, content);
  assert.equal(result.bytesWritten, content.byteLength);
});

test("Tier 2 manifest-backed download writes a binary file's assembled bytes as stored", async () => {
  const content = Buffer.from([0x1f, 0x8b, 0x00, 0xff, 0x10]);
  const { error, written } = await downloadManifestFile({ content, isBinary: true, transferBody: content });

  assert.equal(error, undefined);
  assert.deepEqual(written, content);
});

test("Tier 2 manifest-backed download does not gunzip a text file the transport already decoded", async () => {
  const content = Buffer.from("decoded by the HTTP stack\n");
  const { error, written } = await downloadManifestFile({
    content,
    isBinary: false,
    transferBody: content,
    transferHeaders: { "Content-Encoding": "gzip" },
  });

  assert.equal(error, undefined);
  assert.deepEqual(written, content);
});

test("Tier 2 manifest-backed download writes nothing when the assembled bytes do not match the SHA-256 hash", async () => {
  const content = Buffer.from("expected\n");
  const { error, written } = await downloadManifestFile({
    content,
    isBinary: false,
    sha256Hash: sha256Hex(Buffer.from("something else\n")),
    transferBody: gzipSync(content),
  });

  assert.match(error?.message ?? "", /does not match its SHA-256 hash/);
  assert.equal(written, null);
});

test("Tier 2 manifest-backed download writes nothing when a text file's transfer is not gzip", async () => {
  const content = Buffer.from("plain text where gzip was expected\n");
  const { error, written } = await downloadManifestFile({ content, isBinary: false, transferBody: content });

  assert.match(error?.message ?? "", /could not be decompressed/);
  assert.equal(written, null);
});

test("Tier 2 whole-file download gunzips text stored without a Content-Encoding header", async () => {
  // Grace stores typed PromotionSet conflict text this way, so fetch hands over the gzip bytes unchanged.
  const content = Buffer.from("resolved with typed text: caf\u00e9\n");
  const serialized = serializedFileVersion({ content, isBinary: false, referenceType: "wholeFileContent" });
  const { ContentReference, ...withoutReference } = serialized;

  for (const fileVersion of [serialized, { ...serialized, IsBinary: false }, withoutReference]) {
    const { error, result, written } = await downloadThroughFakes({ fileVersion, transferBody: gzipSync(content) });

    assert.equal(error, undefined);
    assert.deepEqual(written, content);
    assert.equal(result.bytesWritten, content.byteLength);
  }
});

test("Tier 2 whole-file download does not gunzip text the transport already decoded", async () => {
  // The CLI stores text with Content-Encoding: gzip, so fetch decodes it and leaves the header in place.
  const content = Buffer.from("uploaded by the CLI\n");
  const { error, written } = await downloadThroughFakes({
    fileVersion: serializedFileVersion({ content, isBinary: false, referenceType: "wholeFileContent" }),
    transferBody: content,
    transferHeaders: { "Content-Encoding": "gzip" },
  });

  assert.equal(error, undefined);
  assert.deepEqual(written, content);
});

test("Tier 2 whole-file download writes a binary file that is itself gzip as stored", async () => {
  const content = gzipSync("an archive, not Grace's compression");
  const { error, written } = await downloadThroughFakes({
    fileVersion: serializedFileVersion({ content, isBinary: true, referenceType: "wholeFileContent" }),
    transferBody: content,
  });

  assert.equal(error, undefined);
  assert.deepEqual(written, content);
});

test("Tier 2 whole-file download leaves the output path alone when the bytes do not match the SHA-256 hash", async () => {
  const content = Buffer.from("expected\n");
  const corrupted = Buffer.from("corrupted\n");
  const existing = Buffer.from("existing output\n");

  for (const isBinary of [true, false]) {
    const fileVersion = serializedFileVersion({ content, isBinary, referenceType: "wholeFileContent" });
    const transferBody = isBinary ? corrupted : gzipSync(corrupted);
    const created = await downloadThroughFakes({ fileVersion, transferBody });
    const overwritten = await downloadThroughFakes({ existingOutput: existing, fileVersion, transferBody });

    assert.match(created.error?.message ?? "", /does not match its SHA-256 hash/);
    assert.equal(created.written, null);
    assert.match(overwritten.error?.message ?? "", /does not match its SHA-256 hash/);
    assert.deepEqual(overwritten.written, existing);
  }
});

test("Tier 2 download returns a FileVersion that keeps IsBinary and works for a second download", async () => {
  const content = Buffer.from("downloaded twice\n");

  for (const referenceType of Object.keys(contentReferences)) {
    for (const isBinary of [false, true]) {
      const transferBody = isBinary ? content : gzipSync(content);
      const first = await downloadThroughFakes({
        fileVersion: serializedFileVersion({ content, isBinary, referenceType }),
        transferBody,
      });

      assert.equal(first.error, undefined);
      assert.equal(first.result.fileVersion.IsBinary, isBinary);

      const second = await downloadThroughFakes({ fileVersion: first.result.fileVersion, transferBody });

      assert.equal(second.error, undefined);
      assert.equal(second.result.fileVersion.IsBinary, isBinary);
      assert.deepEqual(second.written, content);
    }
  }
});

test("Tier 2 transfer honors cancellation signals", async () => {
  const temp = await mkdtemp(join(tmpdir(), "grace-transfer-cancel-"));
  const sourcePath = join(temp, "hello.txt");
  await writeFile(sourcePath, "hello grace");
  const abortController = new AbortController();
  const seenSignals = [];

  const client = new GraceClient({
    fetch: async (url, init) => {
      seenSignals.push(init.signal);

      if (url.toString() === "http://localhost:5000/storage/getUploadUri") {
        abortController.abort();
        return jsonResponse({ "docs/hello.txt": "https://storage.example.test/upload" });
      }

      throw new DOMException("The operation was aborted.", "AbortError");
    },
  });

  try {
    await assert.rejects(
      client.uploadFile({
        filePath: sourcePath,
        relativePath: "docs/hello.txt",
        repositoryName: "repo",
        signal: abortController.signal,
      }),
      /aborted/i,
    );
    assert.deepEqual(seenSignals, [abortController.signal, abortController.signal]);
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});

function jsonResponse(body, headers = {}, status = 200) {
  return new Response(JSON.stringify(body), {
    headers: {
      "Content-Type": "application/json",
      ...headers,
    },
    status,
  });
}

/** Returns the lowercase hex SHA-256 of the given bytes. */
function sha256Hex(bytes) {
  return createHash("sha256").update(bytes).digest("hex");
}

function textResponse(body, headers = {}, status = 200) {
  return new Response(body, {
    headers: {
      "Content-Type": "text/plain",
      ...headers,
    },
    status,
  });
}
