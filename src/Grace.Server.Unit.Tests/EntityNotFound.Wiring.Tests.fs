namespace Grace.Server.Tests

open Grace.Server.Middleware
open NUnit.Framework
open System
open System.IO
open System.Reflection
open System.Text.RegularExpressions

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

    /// Startup's routes that carry a request body type, as (path, type name). A `routef` path's placeholders become `{}`.
    let routesWithBodyTypes () =
        let lines =
            (serverSource "Startup.Server.fs")
                .Replace("\r\n", "\n")
                .Split('\n')

        let start =
            lines
            |> Array.findIndex (fun line -> line = "        let endpoints =")

        let finish =
            seq { start + 1 .. lines.Length - 1 }
            |> Seq.find (fun index ->
                lines[index]
                    .StartsWith("        member ", StringComparison.Ordinal))

        // Enclosing subRoute prefixes, innermost first, each with the indentation of its `subRoute`.
        let mutable prefixes: (int * string) list = []
        let routes = ResizeArray<string * string option>()

        for index in start + 1 .. finish - 1 do
            let line = lines[index]
            let trimmed = line.Trim()
            let indentation = line.Length - line.TrimStart().Length

            if
                trimmed <> ""
                && not (trimmed.StartsWith("]", StringComparison.Ordinal))
                && not (trimmed.StartsWith("\"", StringComparison.Ordinal))
            then
                prefixes <-
                    prefixes
                    |> List.skipWhile (fun (outer, _) -> indentation <= outer)

            let prefix =
                prefixes
                |> List.rev
                |> List.map snd
                |> String.concat ""

            if trimmed.StartsWith("subRoute", StringComparison.Ordinal) then
                let inline' = Regex.Match(trimmed, "^subRoute\\s+\"([^\"]*)\"")

                let path =
                    if inline'.Success then
                        inline'.Groups[1].Value
                    else
                        Regex
                            .Match(
                                lines[ index + 1 ].Trim(),
                                "^\"([^\"]*)\""
                            )
                            .Groups[1]
                            .Value

                prefixes <- (indentation, path) :: prefixes
            else
                for route in Regex.Matches(trimmed, "\\broutef?\\s+\"([^\"]*)\"") do
                    let path = Regex.Replace(route.Groups[1].Value, "%[A-Za-z]", "{}")
                    routes.Add(prefix + path, None)

                if Regex.IsMatch(trimmed, "\\broute\\s*$") then
                    routes.Add(
                        prefix
                        + Regex
                            .Match(
                                lines[ index + 1 ].Trim(),
                                "^\"([^\"]*)\""
                            )
                            .Groups[1]
                            .Value,
                        None
                    )

                let bodyType = Regex.Match(trimmed, "addMetadata typeof<([^>]+)>")

                if bodyType.Success then
                    let path, _ = routes[routes.Count - 1]
                    routes[routes.Count - 1] <- (path, Some bodyType.Groups[1].Value)

        routes
        |> Seq.choose (fun (path, bodyType) ->
            bodyType
            |> Option.map (fun bodyType -> path, bodyType))
        |> Seq.toList

    /// Finds a request body type by the name Startup gives it, among Grace.Server and the Grace assemblies it references.
    let findBodyType =
        let serverAssembly = typeof<EntityProperties>.Assembly

        let types =
            serverAssembly
            :: (serverAssembly.GetReferencedAssemblies()
                |> Array.filter (fun (name: AssemblyName) -> name.Name.StartsWith("Grace.", StringComparison.Ordinal))
                |> Array.map (fun (name: AssemblyName) -> Assembly.Load name)
                |> Array.toList)
            |> List.collect (fun (assembly: Assembly) -> assembly.GetTypes() |> Array.toList)

        fun (name: string) ->
            let candidates =
                types
                |> List.filter (fun (candidate: Type) ->
                    let fullName = candidate.FullName.Replace("+", ".")

                    fullName = name
                    || fullName.EndsWith("." + name, StringComparison.Ordinal))

            Assert.That(candidates, Has.Length.EqualTo 1, $"Expected one request body type named '{name}'.")
            candidates.Head

    /// Whether ValidateIds resolves, rather than creates, an Organization, Repository or Branch from this route's body,
    /// so an unresolved one is refused with EntityNotFound.
    let resolvesAnEntity (path: string) (bodyType: Type) =
        let properties = ValidateIdsDecisions.discoverEntityProperties bodyType

        [
            ValidateIdsDecisions.EntityKind.Organization, properties.OrganizationId, properties.OrganizationName
            ValidateIdsDecisions.EntityKind.Repository, properties.RepositoryId, properties.RepositoryName
            ValidateIdsDecisions.EntityKind.Branch, properties.BranchId, properties.BranchName
        ]
        |> List.exists (fun (kind, idProperty, nameProperty) ->
            ValidateIdsDecisions.shouldValidateEntity None idProperty nameProperty
            && ValidateIdsDecisions.validationModeForPath kind path = ValidateIdsDecisions.EntityValidationMode.Existing)

    /// The response codes each documented operation lists, keyed by (method, path) with path parameters as `{}`.
    let documentedResponses () =
        let directory = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI"))
        let operations = Collections.Generic.Dictionary<string * string, Collections.Generic.Dictionary<string, string>>()

        for file in Directory.GetFiles(directory, "*.Paths.OpenAPI.yaml") do
            let lines =
                File
                    .ReadAllText(file)
                    .Replace("\r\n", "\n")
                    .Split('\n')

            let mutable path = ""
            let mutable pathIndentation = -1
            let mutable operation: Collections.Generic.Dictionary<string, string> = null
            let mutable inResponses = false

            for index in 0 .. lines.Length - 1 do
                let line = lines[index]
                let indentation = line.Length - line.TrimStart().Length
                let pathKey = Regex.Match(line, "^(\\s*)'?(/[^\\s':]*)'?:\\s*$")
                let methodKey = Regex.Match(line, "^\\s*(get|post|put|delete|patch):\\s*$")
                let responseKey = Regex.Match(line, "^\\s*'(\\d{3})':(.*)$")

                if pathKey.Success then
                    path <- Regex.Replace(pathKey.Groups[2].Value, "\\{[^}]*\\}", "{}")
                    pathIndentation <- pathKey.Groups[1].Length
                    operation <- null
                elif methodKey.Success
                     && pathIndentation >= 0
                     && indentation = pathIndentation + 2 then
                    operation <- Collections.Generic.Dictionary<string, string>()
                    operations[(methodKey.Groups[ 1 ].Value.ToUpperInvariant(), path.ToLowerInvariant())] <- operation
                    inResponses <- false
                elif not (isNull operation)
                     && line.Trim() = "responses:"
                     && indentation = pathIndentation + 4 then
                    inResponses <- true
                elif not (isNull operation)
                     && inResponses
                     && responseKey.Success
                     && indentation = pathIndentation + 6 then
                    let reference =
                        if String.IsNullOrWhiteSpace responseKey.Groups[2].Value then
                            lines[ index + 1 ].Trim()
                        else
                            responseKey.Groups[ 2 ].Value.Trim()

                    operation[responseKey.Groups[1].Value] <- reference

        operations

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
                "let principals = PrincipalMapper.getPrincipals context.User"
                "let claims = PrincipalMapper.getEffectiveClaims context.User"
                "CheckForRouteAsync(principals, claims, Operation.RepositoryRead, repositoryResource repository)"
                "CouldNotEvaluate ex -> return Error(permissionUnavailable context repository ex)"
                "DenialAnswer.decide visibility reason"
                "DenialAnswer.Forbidden _ -> return Error(forbidden"
                "DenialAnswer.NotFound -> return Error notFound"
                "Decided (Allowed _) ->"
                "Validations.DirectoryVersion.loadZipRoot repositoryId directoryVersionId"
            ]

        Assert.That(preparation, Does.Contain "EntityNotFound.respond")

        let handler = declaration source "    let PrepareDirectoryVersionZip"
        Assert.That(handler, Does.Contain "loadPreparation context repositoryId directoryVersionId")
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

    /// Every documented operation that can now answer EntityNotFound lists a 404: the routes whose body names an
    /// Organization, Repository or Branch that ValidateIds resolves, which includes every route a guard checks on one,
    /// plus cache preparation. `/repository/get` and cache preparation reference the shared EntityNotFound response.
    [<Test>]
    member _.``every documented route that can answer the shared not-found lists its 404``() =
        let operations = documentedResponses ()

        let changed =
            [
                for path, bodyTypeName in routesWithBodyTypes () do
                    if resolvesAnEntity path (findBodyType bodyTypeName) then
                        "POST", path.ToLowerInvariant()
                "POST", "/cache/preparedirectoryversionzip"
            ]
            |> List.distinct

        let documented = changed |> List.filter operations.ContainsKey
        Assert.That(documented.Length, Is.GreaterThan 100, "Expected the repository, branch and organization routes to be documented.")

        let missing =
            documented
            |> List.filter (fun key -> not (operations[ key ].ContainsKey "404"))

        Assert.That(missing, Is.Empty, "These operations can answer EntityNotFound but list no 404.")

        for key in
            [
                "POST", "/repository/get"
                "POST", "/cache/preparedirectoryversionzip"
                "POST", "/libraries/bootstrap/continue"
            ] do
            Assert.That(operations[key]["404"], Does.Contain "#/EntityNotFound", $"{key} must reference the shared EntityNotFound response.")

        let responses =
            File
                .ReadAllText(Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "OpenAPI", "Responses.OpenAPI.yaml")))
                .Replace("\r\n", "\n")

        /// The text of one named response in Responses.OpenAPI.yaml.
        let responseDefinition (name: string) =
            let header = $"\n    {name}:\n"
            let start = responses.IndexOf(header, StringComparison.Ordinal)
            Assert.That(start, Is.GreaterThanOrEqualTo 0, $"Responses.OpenAPI.yaml must define {name}.")
            let next = Regex.Match(responses.Substring(start + header.Length), "\n    \\S")

            if next.Success then
                responses.Substring(start, header.Length + next.Index)
            else
                responses.Substring start

        // A handler 404 with no body gets ASP.NET Core's status code page: text/plain, not a Grace error.
        let statusCodePage = "Status Code: 404; Not Found"
        Assert.That(serverSource "Startup.Server.fs", Does.Contain ".UseStatusCodePages()")

        // Content read answers a missing or hidden repository with EntityNotFound (JSON), and a content revision or
        // location the handler can't find with the status code page. Its response describes both.
        Assert.That(
            operations[("POST", "/libraries/content/read")]["404"],
            Does.Contain "#/LibraryContentReadNotFound",
            "Content read must describe both of its 404 answers."
        )

        let contentReadNotFound = responseDefinition "LibraryContentReadNotFound"
        Assert.That(contentReadNotFound, Does.Contain "the shared EntityNotFound Grace error")
        Assert.That(contentReadNotFound, Does.Contain "components/schemas/GraceError")
        Assert.That(contentReadNotFound, Does.Contain Grace.Server.Security.EntityNotFound.Message)
        Assert.That(contentReadNotFound, Does.Contain "text/plain:")
        Assert.That(contentReadNotFound, Does.Contain statusCodePage)

        // The signed-token download takes no request body, so ValidateIds never answers it, and its own 404s are the
        // status code page only.
        Assert.That(
            routesWithBodyTypes ()
            |> List.exists (fun (path, _) -> path.StartsWith("/libraries/content/{", StringComparison.Ordinal)),
            Is.False,
            "The signed-token download must have no request body type."
        )

        Assert.That(operations[("GET", "/libraries/content/{}")]["404"], Does.Contain "#/LibraryContentDownloadNotFound")
        let downloadNotFound = responseDefinition "LibraryContentDownloadNotFound"
        Assert.That(downloadNotFound, Does.Contain "text/plain:")
        Assert.That(downloadNotFound, Does.Contain statusCodePage)
        Assert.That(downloadNotFound, Does.Not.Contain "GraceError", "The download's 404 is never a Grace error.")
