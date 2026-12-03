// Generates TypeScript types from both checked-in Grace OpenAPI exports with this package's pinned openapi-typescript,
// then type-checks them with this package's locked TypeScript, including assertions that the shared GraceResult and
// Diff schemas resolve to the component types they name. Run `npm ci` first, then `npm run check:openapi-types`.
import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const packageRoot = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const openApiRoot = resolve(packageRoot, "..", "..", "..", "src", "OpenAPI");
const openapiTypescriptRoot = join(packageRoot, "node_modules", "openapi-typescript");
const typescriptRoot = join(packageRoot, "node_modules", "typescript");

const exportsToCheck = [
  { file: "Grace.OpenAPI.yaml", module: "grace-openapi-3.2", alias: "Schemas32" },
  { file: "Grace.OpenAPI.3.1.2.yaml", module: "grace-openapi-3.1.2", alias: "Schemas312" },
];

/** Reads an installed package's version so the output records which pinned tools ran. */
const installedVersion = (root) => JSON.parse(readFileSync(join(root, "package.json"), "utf8")).version;

/**
 * Builds the structural assertions for one export's generated schema types. TypeScript compares types by shape, so
 * string-valued references (RelativePath, Sha256Hash, Instant) can only be pinned as `string` here; the
 * Grace.Types.Tests OpenApiDiffStructure tests check those reference targets by name.
 */
const assertionsFor = (alias) => `
  Expect<Equal<${alias}["GraceResult"], ${alias}["GraceReturnValue"] | ${alias}["GraceError"]>>,
  Expect<Equal<${alias}["FileSystemDifference"]["DifferenceType"], "Add" | "Change" | "Delete">>,
  Expect<Equal<${alias}["FileSystemDifference"]["FileSystemEntryType"], "Directory" | "File">>,
  Expect<Equal<${alias}["FileSystemDifference"]["RelativePath"], string>>,
  Expect<Equal<${alias}["FileDiff"]["RelativePath"], string>>,
  Expect<Equal<${alias}["FileDiff"]["FileSha1"], string>>,
  Expect<Equal<${alias}["FileDiff"]["FileSha2"], string>>,
  Expect<Equal<${alias}["FileDiff"]["CreatedAt1"], string>>,
  Expect<Equal<${alias}["FileDiff"]["CreatedAt2"], string>>,
  Expect<Equal<${alias}["FileDiff"]["InlineDiff"], ${alias}["DiffPiece"][][]>>,
  Expect<Equal<${alias}["FileDiff"]["SideBySideOld"], ${alias}["DiffPiece"][][]>>,
  Expect<Equal<${alias}["FileDiff"]["SideBySideNew"], ${alias}["DiffPiece"][][]>>,
  Expect<Equal<${alias}["DiffPiece"]["SubPieces"], ${alias}["DiffPiece"][] | undefined>>,
  Expect<Equal<${alias}["DiffPiece"]["Type"], 0 | 1 | 2 | 3 | 4>>,
  Expect<Equal<${alias}["DiffReturnValue"]["ReturnValue"], ${alias}["DiffApiDto"]>>,
  Expect<Equal<NonNullable<${alias}["DiffApiDto"]["Differences"]>, ${alias}["FileSystemDifference"][]>>,
  Expect<Equal<NonNullable<${alias}["DiffApiDto"]["FileDiffs"]>, ${alias}["FileDiff"][]>>,`;

const workDirectory = mkdtempSync(join(tmpdir(), "grace-openapi-types-"));

try {
  console.log(`openapi-typescript ${installedVersion(openapiTypescriptRoot)}, typescript ${installedVersion(typescriptRoot)}`);

  for (const entry of exportsToCheck) {
    const input = join(openApiRoot, entry.file);
    const output = join(workDirectory, `${entry.module}.ts`);
    console.log(`Generating types from src/OpenAPI/${entry.file}`);
    execFileSync(process.execPath, [join(openapiTypescriptRoot, "bin", "cli.js"), input, "--output", output], { stdio: "inherit" });
  }

  const imports = exportsToCheck
    .map((entry) => `import type { components as ${entry.alias}Components } from "./${entry.module}.js";\ntype ${entry.alias} = ${entry.alias}Components["schemas"];`)
    .join("\n");

  const assertions = `${imports}

type Equal<A, B> = (<T>() => T extends A ? 1 : 2) extends <T>() => T extends B ? 1 : 2 ? true : false;
type Expect<T extends true> = T;

export type SharedSchemaAssertions = [${exportsToCheck.map((entry) => assertionsFor(entry.alias)).join("")}
  Expect<Equal<Schemas32["FileDiff"], Schemas312["FileDiff"]>>,
  Expect<Equal<Schemas32["FileSystemDifference"], Schemas312["FileSystemDifference"]>>,
];
`;

  const assertionsPath = join(workDirectory, "shared-schema-assertions.ts");
  writeFileSync(assertionsPath, assertions);

  console.log("Type-checking generated types and shared schema assertions");
  execFileSync(
    process.execPath,
    [
      join(typescriptRoot, "bin", "tsc"),
      "--noEmit",
      "--strict",
      "--target",
      "ES2022",
      "--module",
      "NodeNext",
      "--moduleResolution",
      "NodeNext",
      ...exportsToCheck.map((entry) => join(workDirectory, `${entry.module}.ts`)),
      assertionsPath,
    ],
    { stdio: "inherit" },
  );

  console.log("OpenAPI type generation and type-check passed for both exports.");
} finally {
  rmSync(workDirectory, { recursive: true, force: true });
}
