namespace Grace.Types.Tests

open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open NUnit.Framework
open System
open System.IO
open System.Text.Json
open YamlDotNet.RepresentationModel

/// Proves the typed missing-DirectoryVersion answer round-trips through Grace's JSON, and that both OpenAPI exports
/// describe it on every operation a save uses.
[<Parallelizable(ParallelScope.All)>]
type MissingDirectoryVersionsTests() =

    let openApiPath fileName = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", fileName))

    let correlationId = "missing-directory-versions-types-tests"

    /// The operations whose 400 answer can carry MissingDirectoryVersionIds.
    let operationsCarryingMissingIds =
        [
            "/directory/get"
            "/directory/saveDirectoryVersions"
            "/directory/getDirectoryVersionsRecursive"
            "/branch/save"
            "/branch/checkpoint"
            "/branch/commit"
            "/branch/tag"
            "/branch/createExternal"
        ]

    /// Serializes a typed missing answer exactly as Grace Server writes a GraceError.
    let serializedMissingAnswer (missingIds: DirectoryVersionId list) =
        GraceError.Create "DirectoryVersion 'a' references missing child DirectoryVersionIds." correlationId
        |> MissingDirectoryVersions.addTo missingIds
        |> serialize

    /// Follows a node through mapping keys.
    let descend (path: string list) (node: YamlNode) =
        (Some node, path)
        ||> List.fold (fun current key ->
            current
            |> Option.bind (OpenApiStructureWalker.tryChild key))

    /// The typed answer deserializes back to the same ids, in order and without duplicates.
    [<Test>]
    member _.``missing DirectoryVersionIds survive a JSON round trip``() =
        let first = Guid.NewGuid()
        let second = Guid.NewGuid()

        let roundTripped =
            deserialize<GraceError> (
                serializedMissingAnswer [ first
                                          second
                                          first
                                          Guid.Empty ]
            )

        Assert.That(MissingDirectoryVersions.get roundTripped, Is.EqualTo([| first; second |]))

    /// An error that is not the typed answer carries no ids and no property.
    [<Test>]
    member _.``an error without missing DirectoryVersions carries no property``() =
        let error =
            GraceError.Create "Something else failed." correlationId
            |> MissingDirectoryVersions.addTo []

        Assert.That(error.Properties.ContainsKey MissingDirectoryVersions.PropertyName, Is.False)
        Assert.That(MissingDirectoryVersions.get (deserialize<GraceError> (serialize error)), Is.Empty)

    /// Proof 9: the serialized typed answer follows the MissingDirectoryVersionsError schema in both exports.
    [<TestCase("Grace.OpenAPI.yaml")>]
    [<TestCase("Grace.OpenAPI.3.1.2.yaml")>]
    member _.``serialized missing answer follows the MissingDirectoryVersionsError schema``(exportFileName: string) =
        let root = OpenApiStructureWalker.loadDocument (openApiPath exportFileName)

        use document =
            JsonDocument.Parse(
                serializedMissingAnswer [ Guid.NewGuid()
                                          Guid.NewGuid() ]
            )

        let result = OpenApiStructureWalker.walk root "MissingDirectoryVersionsError" document.RootElement

        Assert.That(result.Structural, Is.Empty, String.Join(Environment.NewLine, result.Structural))
        Assert.That(result.Values, Is.Empty, String.Join(Environment.NewLine, result.Values))

        let idItems =
            root
            |> descend [ "components"
                         "schemas"
                         "MissingDirectoryVersionsError"
                         "properties"
                         "Properties"
                         "properties"
                         MissingDirectoryVersions.PropertyName
                         "items" ]

        Assert.That(
            idItems
            |> Option.bind (descend [ "format" ])
            |> Option.bind OpenApiStructureWalker.scalarText,
            Is.EqualTo(Some "uuid")
        )

    /// Proof 9: every operation a save uses documents the typed answer on its 400 response.
    [<TestCase("Grace.OpenAPI.yaml")>]
    [<TestCase("Grace.OpenAPI.3.1.2.yaml")>]
    member _.``save operations document the missing answer on their 400 response``(exportFileName: string) =
        let root = OpenApiStructureWalker.loadDocument (openApiPath exportFileName)

        let problems =
            operationsCarryingMissingIds
            |> List.choose (fun path ->
                let response =
                    root
                    |> descend [ "paths"
                                 path
                                 "post"
                                 "responses"
                                 "400" ]

                // A response $ref names a reusable entry in components.responses.
                let response =
                    match response
                          |> Option.bind (OpenApiStructureWalker.tryChild "$ref")
                          |> Option.bind OpenApiStructureWalker.scalarText
                        with
                    | Some reference when reference.StartsWith("#/components/responses/", StringComparison.Ordinal) ->
                        root
                        |> descend [ "components"
                                     "responses"
                                     reference.Substring("#/components/responses/".Length) ]
                    | _ -> response

                let schemaReference =
                    response
                    |> Option.bind (
                        descend [ "content"
                                  "application/json"
                                  "schema"
                                  "$ref" ]
                    )
                    |> Option.bind OpenApiStructureWalker.scalarText

                match schemaReference with
                | Some "#/components/schemas/MissingDirectoryVersionsError" -> None
                | other -> Some $"{path}: 400 schema is {other}")

        Assert.That(problems, Is.Empty, String.Join(Environment.NewLine, problems))

    /// Builds one DirectoryVersion state read for traversal tests.
    member private _.Dto(id: DirectoryVersionId, path: string, children: DirectoryVersionId list, condemned: bool) =
        let directoryVersion =
            DirectoryVersion.CreateWithHashes
                id
                Guid.Empty
                Guid.Empty
                Guid.Empty
                (RelativePath path)
                (Sha256Hash "sha256")
                (Blake3Hash "blake3")
                (System.Collections.Generic.List<DirectoryVersionId>(children))
                (System.Collections.Generic.List<FileVersion>())
                0L

        { DirectoryVersionDto.Default with
            DirectoryVersion = directoryVersion
            DeletedAt = if condemned then Some(NodaTime.Instant.FromUnixTimeSeconds 1L) else None
        }

    /// F1: a traversal that lost a grandchild under a present, unchanged parent names the grandchild.
    [<Test>]
    member this.``a traversal missing a grandchild under a present parent names the grandchild``() =
        let rootId, childId, grandchildId, siblingId = Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()
        let root = this.Dto(rootId, ".", [ childId; siblingId ], false)
        let child = this.Dto(childId, "a", [ grandchildId ], false)
        let sibling = this.Dto(siblingId, "c", [], false)

        Assert.That(MissingDirectoryVersions.inTraversal root.DirectoryVersion [ root; child; sibling ], Is.EqualTo([| grandchildId |]))

    /// A condemned DirectoryVersion in the traversal counts as missing.
    [<Test>]
    member this.``a traversal holding a condemned child names it``() =
        let rootId, childId = Guid.NewGuid(), Guid.NewGuid()
        let root = this.Dto(rootId, ".", [ childId ], false)
        let child = this.Dto(childId, "a", [], true)

        Assert.That(MissingDirectoryVersions.inTraversal root.DirectoryVersion [ root; child ], Is.EqualTo([| childId |]))

    /// A complete traversal names nothing, whether or not it lists the root itself.
    [<Test>]
    member this.``a complete traversal names nothing``() =
        let rootId, childId = Guid.NewGuid(), Guid.NewGuid()
        let root = this.Dto(rootId, ".", [ childId ], false)
        let child = this.Dto(childId, "a", [], false)

        Assert.That(MissingDirectoryVersions.inTraversal root.DirectoryVersion [ root; child ], Is.Empty)
        Assert.That(MissingDirectoryVersions.inTraversal root.DirectoryVersion [ child ], Is.Empty)
