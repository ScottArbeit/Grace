module Grace.Server.Tests.ReferenceBinding

open Giraffe
open Grace.Shared.Parameters.Branch
open Grace.Shared.Parameters.Storage
open Grace.Types.Common
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open NUnit.Framework
open System.IO
open System.Text
open System.Text.Json

/// Bind a literal request body with the serializer registered by Grace Server.
let private bind<'T> (body: string) =
    task {
        use services =
            ServiceCollection()
                .AddGiraffe()
                .AddSingleton<Json.ISerializer>(Json.Serializer(Grace.Shared.Constants.JsonSerializerOptions))
                .BuildServiceProvider()

        use stream = new MemoryStream(Encoding.UTF8.GetBytes body)
        let context = DefaultHttpContext()
        context.RequestServices <- services
        context.Request.ContentType <- "application/json"
        context.Request.ContentLength <- stream.Length
        context.Request.Body <- stream
        return! context.BindJsonAsync<'T>()
    }

/// Include cases outside the default filter so an ignored property fails the test.
[<Test>]
let ``Latest references binds old and published reference types`` () =
    task {
        let expected = [| Promotion; Commit; Checkpoint; Save; Tag; External; Rebase |]

        for body in
            [
                """{"ReferenceTypes":["Promotion","Commit","Checkpoint","Save","Tag","External","Rebase"]}"""
                """{"ReferenceTypes":["promotion","commit","checkpoint","save","tag","external","rebase"]}"""
            ] do
            let! request = bind<GetLatestReferencesByReferenceTypeParameters> body
            Assert.That(request.ReferenceTypes, Is.EqualTo<ReferenceType>(expected))
    }

/// Change only the name under test, including for the unknown-name check.
let private bindUpload spelling =
    let body = sprintf """{"FileVersions":[{"ContentReference":{"Class":"FileContentReference","ReferenceType":"%s","Manifest":null}}]}""" spelling
    bind<GetUploadMetadataForFilesParameters> body

/// Exercise the nested content reference in an upload request.
[<Test>]
let ``Upload metadata binds old and published file content reference types`` () =
    task {
        for oldName, publishedName, expected in
            [
                "WholeFileContent", "wholeFileContent", FileContentReferenceType.WholeFileContent
                "FileManifest", "fileManifest", FileContentReferenceType.FileManifest
            ] do
            for spelling in [ oldName; publishedName ] do
                let! request = bindUpload spelling
                let file = Array.exactlyOne request.FileVersions
                Assert.That(file.ContentReference.ReferenceType, Is.EqualTo(expected))
    }

/// Unknown names must fail binding instead of selecting a default value.
[<Test>]
let ``Unknown reference names fail request binding`` () =
    Assert.ThrowsAsync<JsonException>(fun () -> bind<GetLatestReferencesByReferenceTypeParameters> """{"ReferenceTypes":["Unknown"]}""")
    |> ignore

    Assert.ThrowsAsync<JsonException>(fun () -> bindUpload "Unknown") |> ignore
