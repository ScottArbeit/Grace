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

    /// Every route guard in AuthorizationMiddleware checks through `CheckForRouteAsync`, which also says whether the caller
    /// can see the entity, and answers every denial through `answerDenial`, which calls `DenialAnswer.decide`.
    [<Test>]
    member _.``every route guard answers a denial through the single denial answer``() =
        let source = serverSource "Security/AuthorizationMiddleware.Server.fs"

        let guards =
            [
                "    let requiresPermission "
                "    let requiresAnyPermission "
                "    let requiresPermissions "
                "    let requiresPermissionResolvedWithin"
                "    let requiresPermissionResolvedOptional "
            ]

        for header in guards do
            let guard = declaration source header
            Assert.That(guard, Does.Contain "CheckForRouteAsync", $"{header.Trim()} must learn whether the caller can see the entity.")
            Assert.That(guard, Does.Not.Contain ".CheckAsync(", $"{header.Trim()} must not check without visibility.")
            Assert.That(guard, Does.Contain "answerDenial", $"{header.Trim()} must answer a denial through answerDenial.")
            Assert.That(guard, Does.Not.Contain "forbidden reason", $"{header.Trim()} must not answer a denial with 403 directly.")

        let answer = declaration source "    let private answerDenial "
        Assert.That(answer, Does.Contain "DenialAnswer.decide visibility reason")
        Assert.That(answer, Does.Contain "EntityNotFound.respond")

    /// Every permission handler Startup puts in front of a route is one of AuthorizationMiddleware's route guards.
    [<Test>]
    member _.``every Startup permission handler is an AuthorizationMiddleware route guard``() =
        let lines =
            (serverSource "Startup.Server.fs")
                .Replace("\r\n", "\n")
                .Split('\n')

        let requireStarts =
            lines
            |> Array.indexed
            |> Array.filter (fun (_, line) -> line.StartsWith("        let require", StringComparison.Ordinal))
            |> Array.map fst

        Assert.That(requireStarts, Is.Not.Empty)

        for start in requireStarts do
            let finish =
                seq { start + 1 .. lines.Length - 1 }
                |> Seq.tryFind (fun index ->
                    lines[index]
                        .StartsWith("        let ", StringComparison.Ordinal)
                    || lines[index]
                        .StartsWith("        /// ", StringComparison.Ordinal))
                |> Option.defaultValue lines.Length

            let definition = String.Join("\n", lines[start .. finish - 1])
            Assert.That(definition, Does.Contain "AuthorizationMiddleware.requires", definition)

    /// ValidateIds checks every Id and Name's format before it resolves any entity, and answers an unresolved
    /// Organization, Repository or Branch only through `unresolvedEntityRefusal` and `respondToRefusal`.
    [<Test>]
    member _.``ValidateIds checks formats first and answers an unresolved entity through the shared refusal``() =
        let middleware = serverSource "Middleware/ValidateIds.Middleware.fs"

        assertInOrder
            middleware
            [
                "ValidateIdsDecisions.firstFormatError path entityProperties requestBody"
                "resolveOwnerId "
                "resolveOrganizationId "
                "resolveRepositoryId "
                "resolveBranchId "
                "ValidateIdsDecisions.respondToRefusal refusal.Value context"
            ]

        Assert.That(middleware, Does.Not.Contain "getEntityValidationErrorMessage", "No format check may wait until after a lookup.")
        Assert.That(middleware, Does.Not.Contain "result400BadRequest", "ValidateIds answers a refusal only through respondToRefusal.")

        // Fantomas wraps long calls, so compare the source with its whitespace collapsed.
        let compact =
            Text
                .RegularExpressions
                .Regex
                .Replace(middleware, @"\s+", " ")
                .Replace("( ", "(")

        for kind in
            [
                "Owner"
                "Organization"
                "Repository"
                "Branch"
            ] do
            Assert.That(
                compact,
                Does.Contain $"refusal <- Some(ValidateIdsDecisions.unresolvedEntityRefusal ValidateIdsDecisions.EntityKind.{kind} ",
                $"An unresolved {kind} must be refused through unresolvedEntityRefusal."
            )

        let decisions = serverSource "Middleware/ValidateIds.Decisions.fs"
        let respond = declaration decisions "    let respondToRefusal "
        Assert.That(respond, Does.Contain "ValidateIdsRefusal.NotFound -> EntityNotFound.respond context")
