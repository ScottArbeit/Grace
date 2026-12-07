namespace Grace.Server.Tests

open NUnit.Framework
open System
open System.IO

/// Source checks for #1117: every place that answers a missing or hidden Organization, Repository or Branch goes through
/// the one not-found answer, `EntityNotFound.respond`, and decides a denial through `DenialAnswer.decide`. They read the
/// server's source, so they need no host and no request.
[<Parallelizable(ParallelScope.All)>]
type EntityNotFoundWiringTests() =

    /// Reads one Grace.Server source file.
    let serverSource (relativePath: string) = File.ReadAllText(Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "Grace.Server", relativePath)))

    /// Returns the text of one top-level `let` in a module, from its declaration up to the next declaration at the same
    /// indentation.
    let declaration (source: string) (header: string) =
        let start = source.IndexOf(header, StringComparison.Ordinal)
        Assert.That(start, Is.GreaterThanOrEqualTo 0, $"Expected a declaration starting with '{header}'.")
        let indentation = header.Length - header.TrimStart().Length
        let nextDeclaration = "\n" + String(' ', indentation) + "let "
        let finish = source.IndexOf(nextDeclaration, start + header.Length, StringComparison.Ordinal)

        if finish < 0 then
            source.Substring start
        else
            source.Substring(start, finish - start)

    /// Requires `parts` to appear in `text` in the given order.
    let assertInOrder (text: string) (parts: string list) =
        parts
        |> List.fold
            (fun previous part ->
                let index = text.IndexOf(part, StringComparison.Ordinal)
                Assert.That(index, Is.GreaterThan previous, $"Expected '{part}' after the previous step.")
                index)
            -1
        |> ignore

    /// `POST /cache/prepareDirectoryVersionZip` reads the Repository, then checks RepositoryRead, and only then reads the
    /// DirectoryVersion. A missing repository and a hidden one both get `EntityNotFound`.
    [<Test>]
    member _.``cache preparation answers a missing or hidden repository with the shared not-found``() =
        let source = serverSource "Cache.Server.fs"
        let preparation = declaration source "    let private loadPreparation "

        assertInOrder
            preparation
            [
                "loadRepository repositoryId"
                "| None -> return Error notFound"
                "CheckForRouteAsync"
                "DenialAnswer.decide visibility"
                "DenialAnswer.NotFound -> return Error notFound"
                "loadRootDirectoryVersion repositoryId"
            ]

        Assert.That(preparation, Does.Contain "EntityNotFound.respond")

        let handler = declaration source "    let PrepareDirectoryVersionZip"
        Assert.That(handler, Does.Contain "loadPreparation context userId repositoryId directoryVersionId")
        Assert.That(handler, Does.Not.Contain "loadArtifact", "Preparation must not read the DirectoryVersion before the permission check.")
        Assert.That(handler, Does.Not.Contain "Decided (Denied", "Preparation decides a denial only through DenialAnswer.decide.")
