namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Client.Configuration
open Grace.Shared.Services
open Grace.Shared.Utilities
open Grace.Shared.Validation.Errors
open Grace.Types
open Grace.Types.Common
open Grace.Types.DirectoryVersion
open Microsoft.Azure.Cosmos
open NUnit.Framework
open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json.Nodes

/// Groups shared helpers for directory version server test helpers.
module DirectoryVersionServerTestHelpers =
    /// Captures directory version model values used by the test suite.
    type DirectoryVersionModel = Grace.Types.Common.DirectoryVersion

    /// Normalizes d directory size for hash for stable assertions.
    let normalizedDirectorySizeForHash (directoryVersion: DirectoryVersionModel) =
        if directoryVersion.Size = Constants.InitialDirectorySize then
            0L
        else
            directoryVersion.Size

    let createDirectoryVersion
        (directoryVersionId: DirectoryVersionId)
        (repositoryId: string)
        (relativePath: RelativePath)
        (childDirectoryVersions: DirectoryVersionModel seq)
        : DirectoryVersionModel
        =
        let childDirectoryVersions = childDirectoryVersions |> Seq.toArray

        let childDirectoryIds =
            childDirectoryVersions
            |> Seq.map (fun directoryVersion -> directoryVersion.DirectoryVersionId)

        let entries =
            childDirectoryVersions
            |> Seq.map (fun directoryVersion ->
                DirectoryVersionPreimageEntry.Directory
                    directoryVersion.RelativePath
                    (normalizedDirectorySizeForHash directoryVersion)
                    directoryVersion.Blake3Hash
                    directoryVersion.Sha256Hash)
            |> Seq.toArray

        let sha256Hash = computeSha256ForDirectoryEntries relativePath entries
        let blake3Hash = computeBlake3ForDirectory relativePath entries

        DirectoryVersionModel.CreateWithHashes
            directoryVersionId
            (Guid.Parse ownerId)
            (Guid.Parse organizationId)
            (Guid.Parse repositoryId)
            relativePath
            sha256Hash
            blake3Hash
            (List<DirectoryVersionId>(childDirectoryIds))
            (List<FileVersion>())
            Constants.InitialDirectorySize

    /// Builds create parameters for route calls.
    let createParameters branchId (directoryVersion: DirectoryVersionModel) =
        let parameters = Parameters.DirectoryVersion.CreateParameters(BranchId = branchId)
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- $"{directoryVersion.RepositoryId}"
        parameters.DirectoryVersionId <- $"{directoryVersion.DirectoryVersionId}"
        parameters.DirectoryVersion <- directoryVersion
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds get parameters for route calls.
    let getParameters (repositoryId: string) (directoryVersionId: DirectoryVersionId) =
        let parameters = Parameters.DirectoryVersion.GetParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.DirectoryVersionId <- $"{directoryVersionId}"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds get by SHA256 hash parameters for route calls.
    let getBySha256HashParameters (repositoryId: string) (directoryVersionId: DirectoryVersionId) (sha256Hash: Sha256Hash) =
        let parameters = Parameters.DirectoryVersion.GetBySha256HashParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.DirectoryVersionId <- $"{directoryVersionId}"
        parameters.Sha256Hash <- sha256Hash
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds get by BLAKE3 hash parameters for route calls.
    let getByBlake3HashParameters (repositoryId: string) (blake3Hash: Blake3Hash) =
        let parameters = Parameters.DirectoryVersion.GetByBlake3HashParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.Blake3Hash <- blake3Hash
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Builds save parameters for route calls.
    let saveParameters branchId (repositoryId: string) (directoryVersions: DirectoryVersionModel seq) =
        let parameters = Parameters.DirectoryVersion.SaveDirectoryVersionsParameters(BranchId = branchId)
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.CorrelationId <- generateCorrelationId ()

        for directoryVersion in directoryVersions do
            parameters.DirectoryVersions.Add(directoryVersion)

        parameters

    /// Builds get by directory ids parameters for route calls.
    let getByDirectoryIdsParameters (repositoryId: string) (directoryVersionIds: DirectoryVersionId seq) =
        let parameters = Parameters.DirectoryVersion.GetByDirectoryIdsParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.CorrelationId <- generateCorrelationId ()

        // The route names its actor by the first id, as the CLI sends it.
        match directoryVersionIds |> Seq.tryHead with
        | Some first -> parameters.DirectoryVersionId <- $"{first}"
        | None -> ()

        for directoryVersionId in directoryVersionIds do
            parameters.DirectoryIds.Add(directoryVersionId)

        parameters

    /// Builds get zip file parameters for route calls.
    let getZipFileParameters (repositoryId: string) (directoryVersionId: DirectoryVersionId) =
        let parameters = Parameters.DirectoryVersion.GetZipFileParameters()
        parameters.OwnerId <- ownerId
        parameters.OrganizationId <- organizationId
        parameters.RepositoryId <- repositoryId
        parameters.DirectoryVersionId <- $"{directoryVersionId}"
        parameters.CorrelationId <- generateCorrelationId ()
        parameters

    /// Creates an isolated public repository and returns an observable branch that can publish saves.
    let createPublicRepositoryBranchAsync repositoryNamePrefix =
        task {
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync repositoryNamePrefix
            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
            let parentBranch = branches |> Array.exactlyOne

            let! branchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    Client
                    repositoryId
                    parentBranch
                    $"{repositoryNamePrefix}{Guid.NewGuid():N}"
                    "Public"
                    "RepositoryOwned"

            let! branchResponse = BranchServerTestHelpers.getBranchResponseAsync Client repositoryId branchId
            do! BranchServerTestHelpers.assertOk branchResponse
            let! branchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> branchResponse
            return repositoryId, branchReturnValue.ReturnValue
        }

    /// Saves directory versions and publishes the supplied root through an observable reference.
    let saveDirectoryVersionsAndReferenceAsync
        (repositoryId: string)
        (branch: Branch.BranchDto)
        (root: DirectoryVersionModel)
        (directoryVersions: DirectoryVersionModel seq)
        =
        task {
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId directoryVersions

            let! referenceResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash

            do! BranchServerTestHelpers.assertOk referenceResponse
        }

    /// Deletes the published branch through the hosted route so its references are marked deleted by the test server.
    let deleteBranchReferencesAsync (repositoryId: string) (branchId: BranchId) =
        task {
            let parameters = Parameters.Branch.DeleteBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branchId}"
            parameters.Force <- true
            parameters.DeleteReason <- "Directory version reachability regression."
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Client.PostAsync("/branch/delete", createJsonContent parameters)
            do! BranchServerTestHelpers.assertOk response
        }

    /// Posts a directory get route through the supplied authenticated client.
    let getDirectoryVersionResponseAsync (client: HttpClient) repositoryId directoryVersionId =
        client.PostAsync("/directory/get", createJsonContent (getParameters repositoryId directoryVersionId))

    /// Posts a recursive directory get route through the supplied authenticated client.
    let getDirectoryVersionsRecursiveResponseAsync (client: HttpClient) repositoryId directoryVersionId =
        client.PostAsync("/directory/getDirectoryVersionsRecursive", createJsonContent (getParameters repositoryId directoryVersionId))

    /// Posts a SHA-256 directory hash lookup through the supplied authenticated client.
    let getBySha256HashResponseAsync (client: HttpClient) repositoryId directoryVersionId sha256Hash =
        client.PostAsync("/directory/getBySha256Hash", createJsonContent (getBySha256HashParameters repositoryId directoryVersionId sha256Hash))

    /// Posts a BLAKE3 directory hash lookup through the supplied authenticated client.
    let getByBlake3HashResponseAsync (client: HttpClient) repositoryId blake3Hash =
        client.PostAsync("/directory/getByBlake3Hash", createJsonContent (getByBlake3HashParameters repositoryId blake3Hash))

    /// Posts a batch directory id lookup through the supplied authenticated client.
    let getByDirectoryIdsResponseAsync (client: HttpClient) repositoryId directoryVersionIds =
        client.PostAsync("/directory/getByDirectoryIds", createJsonContent (getByDirectoryIdsParameters repositoryId directoryVersionIds))

    /// Posts a directory zip route through the supplied authenticated client.
    let getZipFileResponseAsync (client: HttpClient) repositoryId directoryVersionId =
        client.PostAsync("/directory/getZipFile", createJsonContent (getZipFileParameters repositoryId directoryVersionId))

    /// Returns the first pair of DirectoryVersions for each shared two-character SHA-256 prefix.
    let sameSha256PrefixDirectoryPairs repositoryId pathPrefix =
        let candidates =
            [|
                for index in 0..512 -> createDirectoryVersion (Guid.NewGuid()) repositoryId (RelativePath $"/{pathPrefix}/{index}/") []
            |]

        candidates
        |> Array.groupBy (fun directoryVersion -> (string directoryVersion.Sha256Hash).Substring(0, 2))
        |> Array.choose (fun (sharedPrefix, matches) -> if matches.Length >= 2 then Some(matches[0], matches[1], sharedPrefix) else None)

    /// The ambiguity test needs only the first pair.
    let createSameSha256PrefixDirectoryPair repositoryId pathPrefix =
        sameSha256PrefixDirectoryPairs repositoryId pathPrefix
        |> Array.tryHead
        |> function
            | Some pair -> pair
            | None -> failwith "Could not generate same-prefix SHA-256 directory versions for directory route tests."

    /// Asserts ok for integration responses.
    let assertOk (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)
            Assert.That(response.Content.Headers.ContentType.MediaType, Is.EqualTo("application/json"))
        }

    /// Asserts bad request grace error for integration responses.
    let assertBadRequestGraceError (expectedError: string) (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
            let error = deserialize<GraceError> body
            Assert.That(error.Error, Is.EqualTo(expectedError))
            Assert.That(error.CorrelationId, Is.Not.Empty)
        }

    /// Builds a deterministic directory version for integration setup fixture for the server integration directory Version assertions.
    let createDirectoryVersionAsync (directoryVersion: DirectoryVersionModel) =
        task {
            let! branchId = BranchServerTestHelpers.stagingBranchId (string directoryVersion.RepositoryId)
            let! response = Client.PostAsync("/directory/create", createJsonContent (createParameters branchId directoryVersion))
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<string>> response
            Assert.That(returnValue.ReturnValue, Is.EqualTo("Directory version command succeeded."))
            Assert.That(returnValue.Properties.ContainsKey(nameof DirectoryVersionId), Is.True)
        }

    /// Gets directory version from the running test server.
    let getDirectoryVersionAsync (repositoryId: string) (directoryVersionId: DirectoryVersionId) =
        task {
            let! response = Client.PostAsync("/directory/get", createJsonContent (getParameters repositoryId directoryVersionId))
            do! assertOk response
            let! returnValue = deserializeContent<GraceReturnValue<DirectoryVersionDto>> response
            return returnValue.ReturnValue
        }

    /// Asserts directory version DTO for integration responses.
    let assertDirectoryVersionDto (expected: DirectoryVersionModel) (actual: DirectoryVersionDto) =
        Assert.That(actual.DirectoryVersion.DirectoryVersionId, Is.EqualTo(expected.DirectoryVersionId))
        Assert.That(actual.DirectoryVersion.OwnerId, Is.EqualTo(expected.OwnerId))
        Assert.That(actual.DirectoryVersion.OrganizationId, Is.EqualTo(expected.OrganizationId))
        Assert.That(actual.DirectoryVersion.RepositoryId, Is.EqualTo(expected.RepositoryId))
        Assert.That(actual.DirectoryVersion.RelativePath, Is.EqualTo(expected.RelativePath))
        Assert.That(actual.DirectoryVersion.Sha256Hash, Is.EqualTo(expected.Sha256Hash))
        Assert.That(actual.DirectoryVersion.Blake3Hash, Is.EqualTo(expected.Blake3Hash))
        Assert.That(actual.DirectoryVersion.HashesValidated, Is.True)

    /// Asserts directory version for integration responses.
    let assertDirectoryVersion (expected: DirectoryVersionModel) (actual: DirectoryVersionModel) =
        Assert.That(actual.DirectoryVersionId, Is.EqualTo(expected.DirectoryVersionId))
        Assert.That(actual.OwnerId, Is.EqualTo(expected.OwnerId))
        Assert.That(actual.OrganizationId, Is.EqualTo(expected.OrganizationId))
        Assert.That(actual.RepositoryId, Is.EqualTo(expected.RepositoryId))
        Assert.That(actual.RelativePath, Is.EqualTo(expected.RelativePath))
        Assert.That(actual.Sha256Hash, Is.EqualTo(expected.Sha256Hash))
        Assert.That(actual.Blake3Hash, Is.EqualTo(expected.Blake3Hash))
        Assert.That(actual.HashesValidated, Is.True)

/// Prepare a private Save once and replay the same reads after server restart.
module PrivateDirectorySave =
    /// Keep only identities and the expected root across the restart.
    let prepareAsync (observerRole: string) =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "DirectoryHiddenIdReads"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId observerRole

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId

            let! observerBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBranches |> Array.exactlyOne

            let! privateBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"DirectoryHiddenId{Guid.NewGuid():N}"
                    "Private"
                    "ContributorOwned"

            let! privateBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk privateBranchResponse
            let! privateBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> privateBranchResponse
            let privateBranch = privateBranchReturnValue.ReturnValue

            let hiddenChild = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/hidden/{Guid.NewGuid():N}/" []

            let hiddenRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ hiddenChild ]

            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ hiddenChild; hiddenRoot ]

            let! hiddenReference =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    privateBranch
                    hiddenRoot.DirectoryVersionId
                    hiddenRoot.Sha256Hash

            do! BranchServerTestHelpers.assertOk hiddenReference

            return repositoryId, creatorUserId, observerUserId, hiddenRoot
        }

    /// Verify the contributor's read and the missing answers within this Repository.
    let verifyAsync (repositoryId, creatorUserId, observerUserId, hiddenRoot: Grace.Types.Common.DirectoryVersion) =
        task {
            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId
            let expectedMissing = DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist

            use! own = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync creatorClient repositoryId hiddenRoot.DirectoryVersionId
            do! BranchServerTestHelpers.assertOk own

            use! hash =
                DirectoryVersionServerTestHelpers.getBySha256HashResponseAsync observerClient repositoryId hiddenRoot.DirectoryVersionId hiddenRoot.Sha256Hash

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing hash
            let! getResponse = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync observerClient repositoryId hiddenRoot.DirectoryVersionId

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing getResponse

            let! recursiveResponse =
                DirectoryVersionServerTestHelpers.getDirectoryVersionsRecursiveResponseAsync observerClient repositoryId hiddenRoot.DirectoryVersionId

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing recursiveResponse

            let! batchResponse = DirectoryVersionServerTestHelpers.getByDirectoryIdsResponseAsync observerClient repositoryId [ hiddenRoot.DirectoryVersionId ]

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing batchResponse

            let! zipResponse = DirectoryVersionServerTestHelpers.getZipFileResponseAsync observerClient repositoryId hiddenRoot.DirectoryVersionId

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing zipResponse
        }

/// Covers directory version server scenarios.
[<Parallelizable(ParallelScope.Self)>]
type DirectoryVersionServer() =

    /// Read the stored Save and Promotion by ID so a path lookup cannot hide repeated FileVersions.
    [<Test; NonParallelizable>]
    member _.RebaseAfterFirstPromotionKeepsEachFileOnceOnChildAndMain() =
        /// Release the CLI's SQLite handles before each temporary working copy is deleted on Windows.
        let withWorkingCopy (action: unit -> System.Threading.Tasks.Task<'T>) =
            BranchServerTestHelpers.withExplicitSdkConfigurationForServerAsync (fun () ->
                task {
                    try
                        return! action ()
                    finally
                        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools()
                })

        withWorkingCopy (fun () ->
            task {
                let! token = BranchServerTestHelpers.createPublicCliTokenAsync ()
                Environment.SetEnvironmentVariable(Constants.EnvironmentVariables.GraceToken, token)
                let repositoryId = string (Guid.NewGuid())
                let repositoryName = $"FirstPromotion{Guid.NewGuid():N}"

                let files =
                    [|
                        "a.txt", System.Text.Encoding.UTF8.GetBytes "alpha"
                        "b.txt", System.Text.Encoding.UTF8.GetBytes "beta"
                    |]

                /// Run the public CLI against the disposable working copy and the test server.
                let runOutput args =
                    let code, output = BranchServerTestHelpers.runGraceCommandWithCapturedStdout (Array.append args [| "--output"; "Json" |])
                    Assert.That(code, Is.Zero, String.concat " " args + Environment.NewLine + output)
                    resetConfiguration ()
                    output

                /// Require success for commands whose stored effects are checked separately.
                let run args = runOutput args |> ignore

                /// Both working copies start with the same two untracked files.
                let writeFiles () =
                    for name, data in files do
                        File.WriteAllBytes(name, data)

                /// Select a Branch created through the server without switching away from the existing files.
                let configure (branch: Branch.BranchDto) =
                    let config = Current()
                    config.OwnerId <- Guid.Parse ownerId
                    config.OrganizationId <- Guid.Parse organizationId
                    config.RepositoryId <- Guid.Parse repositoryId
                    config.RepositoryName <- repositoryName
                    config.BranchId <- branch.BranchId
                    config.BranchName <- branch.BranchName
                    config.ObjectStorageProvider <- ObjectStorageProvider.AzureBlobStorage
                    saveConfigFile (Path.Combine(config.RootDirectory, Constants.GraceConfigDirectory, Constants.GraceConfigFileName)) config
                    resetConfiguration ()

                /// Compare the full list with the original bytes, including multiplicity.
                let checkFiles (reference: Reference.ReferenceDto) =
                    task {
                        use! response = DirectoryVersionServerTestHelpers.getDirectoryVersionsRecursiveResponseAsync Client repositoryId reference.DirectoryId
                        do! DirectoryVersionServerTestHelpers.assertOk response
                        let! result = deserializeContent<GraceReturnValue<DirectoryVersionDto array>> response
                        let root = (Array.exactlyOne result.ReturnValue).DirectoryVersion
                        Assert.That(root.DirectoryVersionId, Is.EqualTo reference.DirectoryId)
                        Assert.That(root.Sha256Hash, Is.EqualTo reference.Sha256Hash)
                        Assert.That(root.Blake3Hash, Is.EqualTo reference.Blake3Hash)

                        let entries =
                            root.Files
                            |> Seq.map (fun file -> file.RelativePath, file.Sha256Hash, file.Blake3Hash)
                            |> Seq.toArray

                        let expected =
                            files
                            |> Array.map (fun (path, data) -> path, BranchServerTestHelpers.sha256Hex data, BranchServerTestHelpers.blake3Hex data)

                        Assert.That(entries, Has.Length.EqualTo 2)
                        Assert.That(entries, Is.EquivalentTo expected)
                    }

                writeFiles ()

                let create =
                    Parameters.Repository.CreateRepositoryParameters(
                        OwnerId = ownerId,
                        OrganizationId = organizationId,
                        RepositoryId = repositoryId,
                        RepositoryName = repositoryName
                    )

                use! created = Client.PostAsync("/repository/create", createJsonContent create)
                do! BranchServerTestHelpers.assertOk created
                let! branches = BranchServerTestHelpers.getRepositoryBranchesAsync repositoryId
                let main = Array.exactlyOne branches
                Assert.That(main.BranchName, Is.EqualTo Constants.InitialBranchName)
                // Keep the files in local status while the new Branch still has no Save of its own.
                configure main
                run [| "repository"; "init" |]
                let! initialized = Grace.CLI.Services.readGraceStatusFile ()
                Assert.That((Grace.CLI.Services.getRootDirectoryVersion initialized).Files, Has.Count.EqualTo 2)
                let! child = BranchServerTestHelpers.createBranchAsync repositoryId main "young"
                configure child
                Assert.That(child.LatestSave.ReferenceId, Is.EqualTo Guid.Empty)
                Assert.That(child.BasedOn.ReferenceId, Is.EqualTo main.LatestPromotion.ReferenceId)
                let! seed = BranchServerTestHelpers.createBranchAsync repositoryId main "seed"

                do!
                    withWorkingCopy (fun () ->
                        task {
                            configure seed
                            writeFiles ()
                            run [| "branch"; "commit"; "-m"; "Initial files" |]
                            run [| "branch"; "promote"; "-m"; "First promotion" |]
                        })

                let! first = BranchServerTestHelpers.getBranchAsync repositoryId (string main.BranchId)
                Assert.That(first.LatestPromotion.ReferenceId, Is.Not.EqualTo child.BasedOn.ReferenceId)
                do! checkFiles first.LatestPromotion
                run [| "branch"; "rebase" |]
                let! rebased = BranchServerTestHelpers.getBranchAsync repositoryId (string child.BranchId)
                Assert.That(rebased.BasedOn.ReferenceId, Is.EqualTo first.LatestPromotion.ReferenceId)
                Assert.That(rebased.LatestSave.ReferenceId, Is.Not.EqualTo Guid.Empty)
                Assert.That(rebased.LatestSave.ReferenceText, Does.StartWith "Save after rebase from")
                Assert.That(rebased.LatestSave.DirectoryId, Is.EqualTo first.LatestPromotion.DirectoryId)
                do! checkFiles rebased.LatestSave
                run [| "branch"; "commit"; "-m"; "Rebased files" |]
                run [| "branch"; "promote"; "-m"; "Promote young" |]
                let! promoted = BranchServerTestHelpers.getBranchAsync repositoryId (string main.BranchId)
                Assert.That(promoted.LatestPromotion.ReferenceId, Is.Not.EqualTo first.LatestPromotion.ReferenceId)
                Assert.That(promoted.LatestPromotion.DirectoryId, Is.EqualTo rebased.LatestSave.DirectoryId)
                do! checkFiles promoted.LatestPromotion

                // Start a clean Branch at the exact tree already on disk. A sibling adds two nested files.
                let! clean = BranchServerTestHelpers.createBranchAsync repositoryId promoted "clean"
                configure clean
                let! before = Grace.CLI.Services.readGraceStatusFile ()
                Assert.That(before.RootDirectoryId, Is.EqualTo clean.BasedOn.DirectoryId)
                let! publisher = BranchServerTestHelpers.createBranchAsync repositoryId promoted "publisher"

                /// Keep the intermediate Save as a distinct, unambiguous input for Diff.
                let! baseline =
                    withWorkingCopy (fun () ->
                        task {
                            configure publisher
                            writeFiles ()
                            Directory.CreateDirectory("notes/deep") |> ignore
                            File.WriteAllText("notes/deep/one.txt", "one")
                            run [| "branch"; "save"; "-m"; "First nested file" |]
                            let! saved = BranchServerTestHelpers.getBranchAsync repositoryId (string publisher.BranchId)
                            File.WriteAllText("notes/deep/two.txt", "two")
                            run [| "branch"; "commit"; "-m"; "Both nested files" |]
                            run [| "branch"; "promote"; "-m"; "Publish nested files" |]
                            return saved.LatestSave
                        })

                let! updated = BranchServerTestHelpers.getBranchAsync repositoryId (string main.BranchId)
                let parent = updated.LatestPromotion
                Assert.That(parent.Blake3Hash, Has.Length.EqualTo 64)
                Assert.That(parent.Blake3Hash, Is.Not.EqualTo baseline.Blake3Hash)
                use! response = DirectoryVersionServerTestHelpers.getDirectoryVersionsRecursiveResponseAsync Client repositoryId parent.DirectoryId
                do! DirectoryVersionServerTestHelpers.assertOk response
                let! stored = deserializeContent<GraceReturnValue<DirectoryVersionDto array>> response

                let expected =
                    stored.ReturnValue
                    |> Array.map (fun dto -> dto.DirectoryVersion.RelativePath, dto.DirectoryVersion.DirectoryVersionId)

                Assert.That(expected |> Array.map fst, Is.EquivalentTo [| "."; "notes"; "notes/deep" |])

                run [| "branch"; "rebase" |]
                let! current = BranchServerTestHelpers.getBranchAsync repositoryId (string clean.BranchId)
                Assert.That(current.BasedOn.ReferenceId, Is.EqualTo parent.ReferenceId)
                Assert.That(current.LatestSave.DirectoryId, Is.EqualTo parent.DirectoryId)
                let! references = BranchServerTestHelpers.getBranchReferencesAsync repositoryId (string clean.BranchId)
                let owners = references |> Array.filter (fun r -> r.DirectoryId = parent.DirectoryId)
                Assert.That(owners |> Array.map (fun r -> r.ReferenceType), Is.EquivalentTo [| ReferenceType.Save; ReferenceType.Rebase |])
                let! status = Grace.CLI.Services.readGraceStatusFile ()

                Assert.That(
                    status.Index.Values
                    |> Seq.map (fun dv -> dv.RelativePath, dv.DirectoryVersionId),
                    Is.EquivalentTo expected
                )

                Assert.That(File.ReadAllText("notes/deep/two.txt"), Is.EqualTo "two")

                /// List-contents can print a human-readable listing before the JSON envelope.
                let readResult args =
                    let output = runOutput args
                    use document = System.Text.Json.JsonDocument.Parse(output.Substring(output.IndexOf('{')))
                    document.RootElement.GetProperty("ReturnValue").GetRawText()

                let hash = parent.Blake3Hash

                let listing =
                    readResult [| "branch"; "list-contents"; "--blake3-hash"; hash |]
                    |> deserialize<DirectoryVersionDto array>

                Assert.That(
                    listing
                    |> Array.map (fun dto -> dto.DirectoryVersion.RelativePath, dto.DirectoryVersion.DirectoryVersionId),
                    Is.EquivalentTo expected
                )

                let size =
                    readResult [| "branch"; "get-recursive-size"; "--blake3-hash"; hash |]
                    |> deserialize<int64>

                Assert.That(size, Is.EqualTo 15L)

                let diff =
                    readResult
                        [|
                            "diff"
                            "blake3"
                            "--blake3-hash-1"
                            baseline.Blake3Hash
                            "--blake3-hash-2"
                            hash
                        |]
                    |> deserialize<Diff.DiffDto>

                Assert.That([| diff.DirectoryVersionId1; diff.DirectoryVersionId2 |], Is.EquivalentTo [| baseline.DirectoryId; parent.DirectoryId |])
                Assert.That(diff.Differences |> Seq.map (fun change -> change.RelativePath), Does.Contain "notes/deep/two.txt")

                // A child-only edit must survive the next Promotion and require a different merged root.
                File.WriteAllText("local.txt", "local")
                run [| "branch"; "save"; "-m"; "Keep a child edit" |]
                let! next = BranchServerTestHelpers.createBranchAsync repositoryId updated "next"

                do!
                    withWorkingCopy (fun () ->
                        task {
                            configure next
                            writeFiles ()
                            Directory.CreateDirectory("notes/deep") |> ignore
                            File.WriteAllText("notes/deep/one.txt", "one")
                            File.WriteAllText("notes/deep/two.txt", "changed")
                            run [| "branch"; "commit"; "-m"; "Edit the nested file" |]
                            run [| "branch"; "promote"; "-m"; "Publish the edit" |]
                        })

                let! latest = BranchServerTestHelpers.getBranchAsync repositoryId (string main.BranchId)
                run [| "branch"; "rebase" |]
                let! merged = BranchServerTestHelpers.getBranchAsync repositoryId (string clean.BranchId)
                Assert.That(merged.BasedOn.ReferenceId, Is.EqualTo latest.LatestPromotion.ReferenceId)
                Assert.That(merged.LatestSave.DirectoryId, Is.Not.EqualTo latest.LatestPromotion.DirectoryId)
                Assert.That(File.ReadAllText("local.txt"), Is.EqualTo "local")
                Assert.That(File.ReadAllText("notes/deep/two.txt"), Is.EqualTo "changed")
            })

    /// Exercise two in-flight HTTP saves against a fresh ID and inspect only this test's emulator document.
    /// Without a server barrier, two conflicting successes cannot establish that both Creates ran.
    [<Test>]
    member _.HostedDirectoryVersionOverlap1805() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DirectoryOverlap"
            use cosmos = AspireTestHost.createCosmosClient HostState.Value
            let container = cosmos.GetContainer(HostState.Value.CosmosDatabaseName, HostState.Value.CosmosContainerName)

            for conflict in [ false; true ] do
                let id = Guid.NewGuid()
                let left = DirectoryVersionServerTestHelpers.createDirectoryVersion id repositoryId "/left/" []

                let right =
                    if conflict then
                        DirectoryVersionServerTestHelpers.createDirectoryVersion id repositoryId "/right/" []
                    else
                        left

                /// Serialize before starting either request so the second can follow immediately.
                let content entry =
                    DirectoryVersionServerTestHelpers.saveParameters (string branch.BranchId) repositoryId [ entry ]
                    |> createJsonContent

                use firstBody = content left
                use secondBody = content right
                let first = Client.PostAsync("/directory/saveDirectoryVersions", firstBody)
                let second = Client.PostAsync("/directory/saveDirectoryVersions", secondBody)
                let inFlight = not first.IsCompleted
                let! answers = System.Threading.Tasks.Task.WhenAll [| first; second |]
                use a = answers[0]
                use b = answers[1]
                TestContext.Out.WriteLine($"Conflict={conflict} HTTP={int a.StatusCode},{int b.StatusCode} inFlight={inFlight}")
                let winner, other, expected = if a.StatusCode = HttpStatusCode.OK then a, b, left else b, a, right
                do! DirectoryVersionServerTestHelpers.assertOk winner

                if not conflict then
                    do! DirectoryVersionServerTestHelpers.assertOk other
                elif other.StatusCode <> HttpStatusCode.OK then
                    let! error = deserializeContent<GraceError> other
                    Assert.That(other.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest))
                    Assert.That(error.Error, Does.Contain(DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryAlreadyExists))

                let key = PartitionKeyBuilder().Add(repositoryId).Add(Grace.Actors.Constants.StateName.DirectoryVersion).Add($"{id:N}").Build()
                let options = QueryRequestOptions(PartitionKey = Nullable key)
                use iterator = container.GetItemQueryIterator<JsonNode>(QueryDefinition("SELECT c.State FROM c"), requestOptions = options)
                let documents = List<JsonNode>()

                while iterator.HasMoreResults do
                    let! page = iterator.ReadNextAsync()
                    documents.AddRange(page)

                Assert.That(documents, Has.Count.EqualTo(1))
                let document = documents[0]
                let events = document["State"].AsArray()

                let created =
                    events
                    |> Seq.choose (fun e -> let event = e["Event"] in Option.ofObj event["created"])
                    |> Seq.toArray

                Assert.That(created, Has.Length.EqualTo(1))
                let saved = created[0]
                Assert.That(saved["DirectoryVersionId"].GetValue<string>(), Is.EqualTo(string id))
                TestContext.Out.WriteLine($"Conflict={conflict} documents={documents.Count} Created={created.Length}")

                if not inFlight || (conflict && other.StatusCode = HttpStatusCode.OK) then
                    Assert.Inconclusive("The requests did not demonstrate a concurrent Create race. Existing-ID resends are covered by Issue #2567.")

                Assert.That(saved["RelativePath"].GetValue<string>(), Is.EqualTo(expected.RelativePath))
                Assert.That(saved["Sha256Hash"].GetValue<string>(), Is.EqualTo(expected.Sha256Hash))
                Assert.That(saved["Blake3Hash"].GetValue<string>(), Is.EqualTo(expected.Blake3Hash))
        }

    /// Checks DirectoryVersion identity across single, hash, recursive and batch reads.
    [<Test>]
    member _.CreateGetGetByShaAndRecursiveRoutesPreserveDirectoryDtoShapeAndIdentity() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DirectoryPositiveReads"
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "/src/" []

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "/" [ child ]

            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync child
            do! DirectoryVersionServerTestHelpers.createDirectoryVersionAsync root

            // Visibility: publish the created root through a Save Reference so the reads below can observe it.
            let! referenceResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            do! BranchServerTestHelpers.assertOk referenceResponse

            let! fetched = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId rootId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto root fetched

            let getByShaParameters = DirectoryVersionServerTestHelpers.getBySha256HashParameters repositoryId rootId root.Sha256Hash

            let! getByShaResponse = Client.PostAsync("/directory/getBySha256Hash", createJsonContent getByShaParameters)
            do! DirectoryVersionServerTestHelpers.assertOk getByShaResponse
            let! getBySha = deserializeContent<GraceReturnValue<DirectoryVersionServerTestHelpers.DirectoryVersionModel>> getByShaResponse

            DirectoryVersionServerTestHelpers.assertDirectoryVersion root getBySha.ReturnValue

            let getByBlake3Parameters = DirectoryVersionServerTestHelpers.getByBlake3HashParameters repositoryId root.Blake3Hash

            let! getByBlake3Response = Client.PostAsync("/directory/getByBlake3Hash", createJsonContent getByBlake3Parameters)
            do! DirectoryVersionServerTestHelpers.assertOk getByBlake3Response
            let! getByBlake3 = deserializeContent<GraceReturnValue<DirectoryVersionServerTestHelpers.DirectoryVersionModel>> getByBlake3Response

            DirectoryVersionServerTestHelpers.assertDirectoryVersion root getByBlake3.ReturnValue

            let! recursiveResponse =
                Client.PostAsync(
                    "/directory/getDirectoryVersionsRecursive",
                    createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId rootId)
                )

            do! DirectoryVersionServerTestHelpers.assertOk recursiveResponse
            let! recursive = deserializeContent<GraceReturnValue<DirectoryVersionDto array>> recursiveResponse

            let recursiveDirectories =
                recursive.ReturnValue
                |> Seq.map (fun dto -> dto.DirectoryVersion)
                |> Seq.toArray

            Assert.That(recursiveDirectories, Has.Length.EqualTo(2))

            Assert.That(
                recursiveDirectories
                |> Array.exists (fun directoryVersion -> directoryVersion.DirectoryVersionId = rootId),
                Is.True
            )

            Assert.That(
                recursiveDirectories
                |> Array.exists (fun directoryVersion -> directoryVersion.DirectoryVersionId = childId),
                Is.True
            )

            // Omit DirectoryVersionId from the JSON entirely. The batch needs only DirectoryIds.
            let requestedIds = [| childId; rootId; childId |]

            let batch =
                {|
                    OwnerId = ownerId
                    OrganizationId = organizationId
                    RepositoryId = repositoryId
                    CorrelationId = generateCorrelationId ()
                    DirectoryIds = requestedIds
                |}

            use! batchResponse = Client.PostAsync("/directory/getByDirectoryIds", createJsonContent batch)
            do! DirectoryVersionServerTestHelpers.assertOk batchResponse
            let! result = deserializeContent<GraceReturnValue<DirectoryVersionDto array>> batchResponse

            let returnedIds =
                result.ReturnValue
                |> Array.map (fun dto -> dto.DirectoryVersion.DirectoryVersionId)

            Assert.That(returnedIds, Is.EqualTo(requestedIds), "The batch must preserve request order and duplicates.")
        }

    /// Verifies the get by SHA returns Grace's normal not-found error when no directory version matches.
    [<Test>]
    member _.GetByShaReturnsNotFoundErrorWhenNoDirectoryVersionMatches() =
        task {
            let repositoryId = repositoryIds[0]
            let missingDirectoryId = Guid.NewGuid()
            let missingSha256Hash = Sha256Hash "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"
            let getByShaParameters = DirectoryVersionServerTestHelpers.getBySha256HashParameters repositoryId missingDirectoryId missingSha256Hash

            let! getByShaResponse = Client.PostAsync("/directory/getBySha256Hash", createJsonContent getByShaParameters)

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist)
                    getByShaResponse
        }

    /// Verifies the get by SHA rejects malformed prefixes before lookup scenario.
    [<TestCase("not-a-sha")>]
    [<TestCase("f")>]
    member _.GetByShaRejectsMalformedPrefixesBeforeLookup(sha256Hash: string) =
        task {
            let repositoryId = repositoryIds[0]
            let getByShaParameters = DirectoryVersionServerTestHelpers.getBySha256HashParameters repositoryId (Guid.NewGuid()) (Sha256Hash sha256Hash)

            let! getByShaResponse = Client.PostAsync("/directory/getBySha256Hash", createJsonContent getByShaParameters)
            let! getByShaBody = getByShaResponse.Content.ReadAsStringAsync()

            Assert.That(getByShaResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), getByShaBody)
            Assert.That((deserialize<GraceError> getByShaBody).Error, Is.EqualTo(DirectoryVersionError.getErrorMessage DirectoryVersionError.InvalidSha256Hash))
        }

    /// Verifies the get by SHA rejects ambiguous prefix instead of returning default sentinel scenario.
    [<Test>]
    member _.GetByShaRejectsAmbiguousPrefixInsteadOfReturningDefaultSentinel() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DirectoryAmbiguousSha"

            /// Defines first behavior for the surrounding tests used by the server integration directory Version scenario.
            let first, second, sharedPrefix =
                DirectoryVersionServerTestHelpers.createSameSha256PrefixDirectoryPair repositoryId $"ambiguous-directory-sha/{Guid.NewGuid():N}"

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters (string branch.BranchId) repositoryId [ first; second ])
                )

            do! DirectoryVersionServerTestHelpers.assertOk saveResponse

            // Visibility: save a separate root over the pair and publish it through a Save Reference so the pair is observable.
            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ first; second ]
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root [ root ]

            let getByShaParameters = DirectoryVersionServerTestHelpers.getBySha256HashParameters repositoryId first.DirectoryVersionId (Sha256Hash sharedPrefix)

            let! getByShaResponse = Client.PostAsync("/directory/getBySha256Hash", createJsonContent getByShaParameters)
            let! getByShaBody = getByShaResponse.Content.ReadAsStringAsync()

            Assert.That(getByShaResponse.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), getByShaBody)
            Assert.That((deserialize<GraceError> getByShaBody).Error, Does.Contain("ambiguous"))
        }

    /// Verifies the save directory versions creates missing directories and keeps missing get as grace error scenario.
    [<Test>]
    member _.SaveDirectoryVersionsCreatesMissingDirectoriesAndKeepsMissingGetAsGraceError() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DirectorySaveGet"
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "/docs/" []

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "/" [ child ]

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters (string branch.BranchId) repositoryId [ child; root ])
                )

            do! DirectoryVersionServerTestHelpers.assertOk saveResponse
            let! saveReturnValue = deserializeContent<GraceReturnValue<string>> saveResponse
            Assert.That(saveReturnValue.ReturnValue, Is.EqualTo("Uploaded new directory versions."))

            // Visibility: publish the saved root through a Save Reference so the reads below can observe it.
            let! referenceResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            do! BranchServerTestHelpers.assertOk referenceResponse

            let! fetchedRoot = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId rootId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto root fetchedRoot
            Assert.That(fetchedRoot.DirectoryVersion.Directories, Has.Count.EqualTo(1))
            Assert.That(fetchedRoot.DirectoryVersion.Directories, Does.Contain(childId))

            let! fetchedChild = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId childId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto child fetchedChild

            let missingId = Guid.NewGuid()

            let! missingResponse =
                Client.PostAsync("/directory/get", createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId missingId))

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist)
                    missingResponse
        }

    /// A save reads every new whole file from object storage. It is refused while the content is missing or is not the
    /// declared content, and nothing is stored, so the same DirectoryVersion saves once the right content is there.
    [<Test>]
    member _.SaveDirectoryVersionsRefusesMissingOrWrongFileContentUntilItIsCorrect() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DirectorySaveContent"

            // Random bytes stay larger than one 64 KB read after gzip.
            let content = Array.zeroCreate<byte> 200000
            Random.Shared.NextBytes content
            let wrongContent = Array.copy content
            wrongContent[wrongContent.Length - 1] <- wrongContent[wrongContent.Length - 1] ^^^ 1uy

            use contentStream = new MemoryStream(content)
            let! sha256Hash, blake3Hash = Services.computeHashesForFile contentStream "/content.txt"
            let file = FileVersion.CreateWithHashes "/content.txt" sha256Hash blake3Hash String.Empty false (int64 content.Length)
            let rootSha256Hash, rootBlake3Hash = Grace.Actors.DirectoryVersion.computeDirectoryVersionHashesFromChildren "/" [] [ file ]

            let root =
                DirectoryVersionServerTestHelpers.DirectoryVersionModel.CreateWithHashes
                    (Guid.NewGuid())
                    (Guid.Parse ownerId)
                    (Guid.Parse organizationId)
                    (Guid.Parse repositoryId)
                    "/"
                    rootSha256Hash
                    rootBlake3Hash
                    (List<DirectoryVersionId>())
                    (List<FileVersion>([ file ]))
                    (int64 content.Length)

            let! blobClient = BranchServerTestHelpers.getFileObjectAzuriteBlockBlobClientAsync repositoryId file

            /// Puts these bytes where the server reads this file, replacing what is there.
            let store (bytes: byte array) =
                task {
                    use compressed = new MemoryStream(BranchServerTestHelpers.gzipBytes bytes, writable = false)
                    let options = Azure.Storage.Blobs.Models.BlobUploadOptions()
                    options.HttpHeaders <- Azure.Storage.Blobs.Models.BlobHttpHeaders(ContentEncoding = "gzip")
                    let! _ = blobClient.UploadAsync(compressed, options)
                    return ()
                }

            /// Sends the same save and returns its answer.
            let save () =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters (string branch.BranchId) repositoryId [ root ])
                )

            /// Requires the save to be refused for this reason.
            let assertRefused (error: DirectoryVersionError) =
                task {
                    use! response = save ()
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), body)
                    Assert.That((deserialize<GraceError> body).Error, Does.Contain(DirectoryVersionError.getErrorMessage error))
                }

            do! assertRefused DirectoryVersionError.FileNotFoundInObjectStorage
            do! store wrongContent
            do! assertRefused DirectoryVersionError.FileSha256HashDoesNotMatch
            do! store content
            use! saved = save ()
            do! DirectoryVersionServerTestHelpers.assertOk saved

            let! referenceResponse = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch root.DirectoryVersionId root.Sha256Hash
            do! BranchServerTestHelpers.assertOk referenceResponse
            let! fetched = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId root.DirectoryVersionId
            Assert.That(fetched.DirectoryVersion.Files[0].Sha256Hash, Is.EqualTo sha256Hash)
        }

    /// Verifies the save directory versions orders dot root after direct children when input is root first scenario.
    [<Test>]
    member _.SaveDirectoryVersionsOrdersDotRootAfterDirectChildrenWhenInputIsRootFirst() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DirectorySaveOrder"
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "src" []

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "." [ child ]
            let referenceRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ root ]

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters (string branch.BranchId) repositoryId [ root; child; referenceRoot ])
                )

            do! DirectoryVersionServerTestHelpers.assertOk saveResponse
            let! saveReturnValue = deserializeContent<GraceReturnValue<string>> saveResponse
            Assert.That(saveReturnValue.ReturnValue, Is.EqualTo("Uploaded new directory versions."))

            let! referenceResponse =
                BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch referenceRoot.DirectoryVersionId referenceRoot.Sha256Hash

            do! BranchServerTestHelpers.assertOk referenceResponse

            let! fetchedRoot = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId rootId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto root fetchedRoot
            Assert.That(fetchedRoot.DirectoryVersion.Directories, Has.Count.EqualTo(1))
            Assert.That(fetchedRoot.DirectoryVersion.Directories, Does.Contain(childId))

            let! fetchedChild = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId childId
            DirectoryVersionServerTestHelpers.assertDirectoryVersionDto child fetchedChild
        }

    /// Verifies that a directory whose own files total 0 bytes keeps Size = 0 through Cosmos grain storage: in the stored
    /// event, over HTTP, in the recursive graph that `grace connect` checks, and after a grain activates from the stored
    /// document. Also pins the compatibility limit: an event stored before Size was always written reads back as -1.
    /// Visibility (#638) answers a DirectoryVersion read only when a Reference the caller can see reaches it, so the root
    /// and each copied grain are published under a Save Reference on a public branch before they are read.
    [<Test>]
    member _.ZeroSizeDirectoryVersionSurvivesCosmosStorageAndRehydration() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "ZeroSizeDirectoryVersion"
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "assets" []
            child.Size <- 0L

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "." [ child ]
            root.Size <- 0L

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters (string branch.BranchId) repositoryId [ child; root ])
                )

            do! DirectoryVersionServerTestHelpers.assertOk saveResponse

            /// Publishes a saved root through a Save Reference on the public branch, so Visibility lets the caller read it.
            let publishRootAsync (publishedRoot: DirectoryVersionServerTestHelpers.DirectoryVersionModel) =
                task {
                    let! referenceResponse =
                        BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch publishedRoot.DirectoryVersionId publishedRoot.Sha256Hash

                    do! DirectoryVersionServerTestHelpers.assertOk referenceResponse
                }

            do! publishRootAsync root

            let! fetchedChild = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId childId
            Assert.That(fetchedChild.DirectoryVersion.Size, Is.EqualTo(0L))

            let! recursiveResponse =
                Client.PostAsync(
                    "/directory/getDirectoryVersionsRecursive",
                    createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId rootId)
                )

            do! DirectoryVersionServerTestHelpers.assertOk recursiveResponse
            let! recursive = deserializeContent<GraceReturnValue<DirectoryVersionDto array>> recursiveResponse

            let recursiveChild =
                recursive.ReturnValue
                |> Array.find (fun dto -> dto.DirectoryVersion.DirectoryVersionId = childId)

            Assert.That(recursiveChild.DirectoryVersion.Size, Is.EqualTo(0L))

            use cosmos = AspireTestHost.createCosmosClient HostState.Value
            let container = cosmos.GetContainer(HostState.Value.CosmosDatabaseName, HostState.Value.CosmosContainerName)


            let query =
                QueryDefinition(
                    "SELECT * FROM c WHERE c.PartitionKey = @repo AND c.PartitionKey2 = @type AND c.State[0].Event.created.DirectoryVersionId = @directoryVersionId"
                )
                    .WithParameter("@repo", repositoryId)
                    .WithParameter("@type", Grace.Actors.Constants.StateName.DirectoryVersion)
                    .WithParameter("@directoryVersionId", $"{childId}")

            use iterator = container.GetItemQueryIterator<JsonNode>(query)
            let storedDocuments = List<JsonNode>()

            while iterator.HasMoreResults do
                let! page = iterator.ReadNextAsync()
                storedDocuments.AddRange(page)

            Assert.That(storedDocuments, Has.Count.EqualTo(1), "Expected exactly one stored DirectoryVersion grain document for the child.")

            /// Returns the DirectoryVersion carried by the first (Created) event in a stored grain document.
            let createdEventOf (document: JsonNode) =
                let state = document["State"]
                let first = state[0]
                let event = first["Event"]
                event["created"]

            let storedJson = storedDocuments[0].ToJsonString()
            let storedCreated = createdEventOf storedDocuments[0]

            Assert.That(storedCreated.AsObject().ContainsKey("Size"), Is.True, storedJson)
            Assert.That(storedCreated["Size"].GetValue<int64>(), Is.EqualTo(0L), storedJson)

            /// Copies the server-written grain document to a never-activated DirectoryVersionId, so the next read
            /// activates that grain from Cosmos storage rather than from memory.
            let copyStoredDocumentAsync (removeSize: bool) =
                task {
                    let copyId = Guid.NewGuid()
                    let copy = JsonNode.Parse(storedJson).AsObject()

                    for systemProperty in
                        copy
                        |> Seq.map (fun property -> property.Key)
                        |> Seq.filter (fun key -> key.StartsWith("_", StringComparison.Ordinal))
                        |> Seq.toArray do
                        copy.Remove(systemProperty) |> ignore

                    copy["id"] <- JsonValue.Create(copy["id"].GetValue<string>().Replace($"{childId}", $"{copyId}").Replace($"{childId:N}", $"{copyId:N}"))

                    let created = (createdEventOf copy).AsObject()
                    created["DirectoryVersionId"] <- JsonValue.Create($"{copyId}")

                    if removeSize then
                        created.Remove("Size") |> ignore

                    copy["PartitionKey3"] <- JsonValue.Create($"{copyId:N}")

                    let partitionKey = PartitionKeyBuilder().Add(repositoryId).Add(Grace.Actors.Constants.StateName.DirectoryVersion).Add($"{copyId:N}").Build()

                    let! _ = container.UpsertItemAsync<JsonNode>(copy, partitionKey)
                    return copyId
                }

            /// Saves a new root over the copied grain and publishes it, so Visibility lets the caller read the copy. The
            /// root's hashes match the original root's: a directory's hash names its children's paths, sizes and hashes,
            /// never their DirectoryVersionIds, and a child stored without Size is hashed as Size 0.
            let publishCopyAsync (copyId: DirectoryVersionId) =
                task {
                    let copyChild = DirectoryVersionServerTestHelpers.createDirectoryVersion copyId repositoryId "assets" []
                    copyChild.Size <- 0L

                    let copyRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "." [ copyChild ]
                    copyRoot.Size <- 0L

                    let! copyRootSaveResponse =
                        Client.PostAsync(
                            "/directory/saveDirectoryVersions",
                            createJsonContent (DirectoryVersionServerTestHelpers.saveParameters (string branch.BranchId) repositoryId [ copyRoot ])
                        )

                    do! DirectoryVersionServerTestHelpers.assertOk copyRootSaveResponse
                    do! publishRootAsync copyRoot
                }

            let! rehydratedId = copyStoredDocumentAsync false
            do! publishCopyAsync rehydratedId
            let! rehydrated = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId rehydratedId
            Assert.That(rehydrated.DirectoryVersion.DirectoryVersionId, Is.EqualTo(rehydratedId))
            Assert.That(rehydrated.DirectoryVersion.Size, Is.EqualTo(0L))

            let! preFixId = copyStoredDocumentAsync true
            do! publishCopyAsync preFixId
            let! preFix = DirectoryVersionServerTestHelpers.getDirectoryVersionAsync repositoryId preFixId
            Assert.That(preFix.DirectoryVersion.DirectoryVersionId, Is.EqualTo(preFixId))
            Assert.That(preFix.DirectoryVersion.Size, Is.EqualTo(Constants.InitialDirectorySize))
        }

    /// Verifies hidden directory ids are treated as absent for direct, batch, recursive, and zip directory routes.
    [<TestCase("RepositoryReader")>]
    [<TestCase("RepositoryContributor")>]
    member _.HiddenDirectoryVersionIdReadsBehaveAsAbsentForRepositoryReader(observerRole: string) =
        task {
            let! saved = PrivateDirectorySave.prepareAsync observerRole
            do! PrivateDirectorySave.verifyAsync saved
        }

    /// Verifies the Branch-scope audience rule (#1247) on the Branch, Repository and DirectoryVersion routes: a BranchReader
    /// at a private contributor-owned Branch's own scope sees it; a caller whose roles are at the Repository scope without
    /// RepositoryAdmin and at another Branch's scope gets the missing answer; revoking the role or deleting the Branch
    /// hides it again on the next request. A Reference a caller finds in the Branch's list opens by ID for that caller,
    /// and one hidden from the list answers by ID as a missing Reference does.
    [<Test>]
    member _.BranchScopeRoleRevealsPrivateBranchOnEveryRouteUntilRevokedOrDeleted() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let reviewerUserId = $"{Guid.NewGuid()}"
            let outsiderUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "BranchScopeAudience"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId reviewerUserId "RepositoryReader"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId outsiderUserId "RepositoryContributor"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use reviewerClient = BranchServerTestHelpers.createClientWithUserId reviewerUserId
            use outsiderClient = BranchServerTestHelpers.createClientWithUserId outsiderUserId

            let! initialBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync creatorClient repositoryId
            let parentBranch = initialBranches |> Array.exactlyOne
            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId $"{parentBranch.BranchId}" outsiderUserId "BranchAdmin"

            let! privateBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"BranchScopeAudience{Guid.NewGuid():N}"
                    "Private"
                    "ContributorOwned"

            let! privateBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId privateBranchId
            do! BranchServerTestHelpers.assertOk privateBranchResponse
            let! privateBranch = deserializeContent<GraceReturnValue<Branch.BranchDto>> privateBranchResponse

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/audience/{Guid.NewGuid():N}/" []
            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ child ]
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ child; root ]

            let! saved =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    privateBranch.ReturnValue
                    root.DirectoryVersionId
                    root.Sha256Hash

            do! BranchServerTestHelpers.assertOk saved

            /// The References one caller finds in the private Branch's /branch/getReferences list, or none when the
            /// Branch is hidden.
            let listReferencesAsync (client: HttpClient) =
                task {
                    use! response = BranchServerTestHelpers.postBranchReferencesRouteAsync client "/branch/getReferences" repositoryId privateBranchId
                    let! body = response.Content.ReadAsStringAsync()

                    if response.IsSuccessStatusCode then
                        return (deserialize<GraceReturnValue<Reference.ReferenceDto array>> body).ReturnValue
                    else
                        return Array.empty
                }

            let! creatorReferences = listReferencesAsync creatorClient

            let savedReferenceId =
                creatorReferences
                |> Array.filter (fun referenceDto -> referenceDto.DirectoryId = root.DirectoryVersionId)
                |> Array.exactlyOne
                |> fun referenceDto -> referenceDto.ReferenceId

            /// The ReferenceId /branch/getReference returns for one ID, where a hidden or missing Reference is empty. The
            /// lookup names the public parent Branch, so the route itself can answer and only the Reference is decided.
            let openReferenceAsync (client: HttpClient) (referenceId: ReferenceId) =
                task {
                    use! response = BranchServerTestHelpers.postBranchReferenceLookupAsync client repositoryId $"{parentBranch.BranchId}" $"{referenceId}"
                    let! body = response.Content.ReadAsStringAsync()
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), body)

                    return (deserialize<GraceReturnValue<Reference.ReferenceDto>> body).ReturnValue.ReferenceId
                }

            /// Status and body of a response, with the correlation ID removed, so a hidden answer can be compared with
            /// the answer for something that never existed.
            let answerOf (response: HttpResponseMessage) =
                task {
                    let! body = response.Content.ReadAsStringAsync()

                    let error =
                        if response.IsSuccessStatusCode then
                            body
                        else
                            (deserialize<GraceError> body).Error

                    return response.StatusCode, error
                }

            /// What one caller observes of the private Branch through each route, next to the answer for a
            /// DirectoryVersion that never existed.
            let observeAsync (client: HttpClient) =
                task {
                    use! branch = BranchServerTestHelpers.getBranchResponseAsync client repositoryId privateBranchId
                    let! listed = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync client repositoryId
                    use! directory = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync client repositoryId root.DirectoryVersionId
                    use! missingDirectory = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync client repositoryId (Guid.NewGuid())

                    use! hash = DirectoryVersionServerTestHelpers.getBySha256HashResponseAsync client repositoryId root.DirectoryVersionId root.Sha256Hash

                    let! branchAnswer = answerOf branch
                    let! directoryAnswer = answerOf directory
                    let! missingDirectoryAnswer = answerOf missingDirectory
                    let! hashAnswer = answerOf hash

                    let isListed =
                        listed
                        |> Array.exists (fun branchDto -> $"{branchDto.BranchId}" = privateBranchId)

                    let! references = listReferencesAsync client
                    let mutable listedThatOpen = 0

                    for referenceDto in references do
                        let! openedListed = openReferenceAsync client referenceDto.ReferenceId

                        if openedListed = referenceDto.ReferenceId then
                            listedThatOpen <- listedThatOpen + 1

                    let! opened = openReferenceAsync client savedReferenceId
                    let! openedMissing = openReferenceAsync client (Guid.NewGuid())

                    return
                        {|
                            Branch = branchAnswer
                            Listed = isListed
                            ReferenceListed =
                                references
                                |> Array.exists (fun referenceDto -> referenceDto.ReferenceId = savedReferenceId)
                            ListedCount = references.Length
                            ListedThatOpen = listedThatOpen
                            ReferenceOpened = opened
                            MissingReferenceOpened = openedMissing
                            Directory = directoryAnswer
                            Hash = hashAnswer
                            MissingDirectory = missingDirectoryAnswer
                        |}
                }

            let assertObserves (who: string) (client: HttpClient) =
                task {
                    let! seen = observeAsync client
                    Assert.That(fst seen.Branch, Is.EqualTo(HttpStatusCode.OK), $"{who}: /branch/get {snd seen.Branch}")
                    Assert.That(seen.Listed, Is.True, $"{who}: /repository/getBranches")
                    // A Reference in the Branch's list opens by ID for the same caller.
                    Assert.That(seen.ReferenceListed, Is.True, $"{who}: /branch/getReferences")
                    Assert.That(seen.ReferenceOpened, Is.EqualTo(savedReferenceId), $"{who}: /branch/getReference")
                    Assert.That(seen.ListedThatOpen, Is.EqualTo(seen.ListedCount), $"{who}: every listed Reference opens by ID")
                    Assert.That(fst seen.Directory, Is.EqualTo(HttpStatusCode.OK), $"{who}: /directory/get {snd seen.Directory}")
                    Assert.That(fst seen.Hash, Is.EqualTo(HttpStatusCode.OK), $"{who}: /directory/getBySha256Hash {snd seen.Hash}")
                }

            let assertMissing (who: string) (client: HttpClient) =
                task {
                    let! seen = observeAsync client
                    // The hidden-Branch answer /branch/get already gives; a never-created BranchId gets 404 from ValidateIds.
                    Assert.That(
                        seen.Branch,
                        Is.EqualTo((HttpStatusCode.BadRequest, BranchError.getErrorMessage BranchError.BranchIdDoesNotExist)),
                        $"{who}: /branch/get"
                    )

                    Assert.That(seen.Listed, Is.False, $"{who}: /repository/getBranches")
                    Assert.That(seen.ReferenceListed, Is.False, $"{who}: /branch/getReferences")
                    Assert.That(seen.ReferenceOpened, Is.EqualTo(seen.MissingReferenceOpened), $"{who}: /branch/getReference")
                    Assert.That(seen.Directory, Is.EqualTo(seen.MissingDirectory), $"{who}: /directory/get")

                    Assert.That(
                        seen.Hash,
                        Is.EqualTo((HttpStatusCode.BadRequest, DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist)),
                        $"{who}: /directory/getBySha256Hash"
                    )
                }

            // Before any Branch-scope grant, only the creator sees the Branch.
            do! assertObserves "creator" creatorClient
            do! assertMissing "reviewer before the grant" reviewerClient
            do! assertMissing "outsider" outsiderClient

            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId privateBranchId reviewerUserId "BranchReader"
            do! assertObserves "reviewer" reviewerClient
            do! assertMissing "outsider after the reviewer's grant" outsiderClient

            let revoke = Parameters.Access.RevokeRoleParameters()
            revoke.OwnerId <- ownerId
            revoke.OrganizationId <- organizationId
            revoke.RepositoryId <- repositoryId
            revoke.BranchId <- privateBranchId
            revoke.ScopeKind <- "branch"
            revoke.PrincipalType <- "User"
            revoke.PrincipalId <- reviewerUserId
            revoke.RoleId <- "BranchReader"
            revoke.CorrelationId <- generateCorrelationId ()
            use! revoked = Client.PostAsync("/authorize/revoke-role", createJsonContent revoke)
            do! BranchServerTestHelpers.assertOk revoked
            do! assertMissing "reviewer after the revoke" reviewerClient

            do! BranchServerTestHelpers.grantBranchRoleAsync repositoryId privateBranchId reviewerUserId "BranchReader"
            do! assertObserves "reviewer after the second grant" reviewerClient

            let delete = Parameters.Branch.DeleteBranchParameters()
            delete.OwnerId <- ownerId
            delete.OrganizationId <- organizationId
            delete.RepositoryId <- repositoryId
            delete.BranchId <- privateBranchId
            delete.DeleteReason <- "Branch-scope audience test"
            delete.CorrelationId <- generateCorrelationId ()
            use! deleted = Client.PostAsync("/branch/delete", createJsonContent delete)
            do! BranchServerTestHelpers.assertOk deleted

            // Deleting the Branch hides its content from everyone at once, whatever their role; /branch/get keeps
            // returning the deleted Branch, as it does for any caller who could see it.
            for who, client in [ "creator", creatorClient; "reviewer", reviewerClient ] do
                let! seen = observeAsync client
                Assert.That(seen.Listed, Is.False, $"{who} after the Branch is deleted: /repository/getBranches")
                Assert.That(seen.Directory, Is.EqualTo(seen.MissingDirectory), $"{who} after the Branch is deleted: /directory/get")
        }

    /// Verifies nested DirectoryVersions follow the live paths above them on all six routes (#1247). A subdirectory
    /// saved only on a private contributor-owned Branch opens at once for its creator and for RepositoryAdmin, and answers
    /// as missing for another contributor. When a public Branch saves a root that shares the subdirectory, the other
    /// contributor can read the shared part, but not the private root; deleting the public Branch hides the shared
    /// part again, and deleting the private Branch hides it from its creator too.
    [<Test>]
    member _.NestedDirectoryVersionsFollowLivePathsOnEveryRoute() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let outsiderUserId = $"{Guid.NewGuid()}"
            let adminUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "NestedPaths"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId outsiderUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId adminUserId "RepositoryAdmin"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use outsiderClient = BranchServerTestHelpers.createClientWithUserId outsiderUserId
            use adminClient = BranchServerTestHelpers.createClientWithUserId adminUserId

            let! initialBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync creatorClient repositoryId
            let parentBranch = initialBranches |> Array.exactlyOne

            /// Creates a Branch with the given visibility and returns it as its creator sees it.
            let createBranchAsync (client: HttpClient) name visibility ownership =
                task {
                    let! branchId =
                        BranchServerTestHelpers.createBranchWithVisibilityAsync
                            client
                            repositoryId
                            parentBranch
                            $"{name}{Guid.NewGuid():N}"
                            visibility
                            ownership

                    use! response = BranchServerTestHelpers.getBranchResponseAsync client repositoryId branchId
                    do! BranchServerTestHelpers.assertOk response
                    let! branch = deserializeContent<GraceReturnValue<Branch.BranchDto>> response
                    return branch.ReturnValue
                }

            let! privateBranch = createBranchAsync creatorClient "NestedPrivate" "Private" "ContributorOwned"
            let! publicBranch = createBranchAsync Client "NestedPublic" "Public" "RepositoryOwned"

            let leaf = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/nested/{Guid.NewGuid():N}/deep/" []
            let middle = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/nested/{Guid.NewGuid():N}/" [ leaf ]
            let privateRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ middle ]

            // The first private Save on the Branch, read immediately below.
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ leaf; middle; privateRoot ]

            let! privateSave =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    privateBranch
                    privateRoot.DirectoryVersionId
                    privateRoot.Sha256Hash

            do! BranchServerTestHelpers.assertOk privateSave

            let missingMessage = DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist

            /// Status and error text, so a hidden answer can be compared with the answer for something that never existed.
            let answerOf (response: HttpResponseMessage) =
                task {
                    let! body = response.Content.ReadAsStringAsync()

                    let text =
                        if response.IsSuccessStatusCode then
                            String.Empty
                        else
                            (deserialize<GraceError> body).Error

                    return response.StatusCode, text
                }

            /// What one caller gets for a DirectoryVersion on all six routes.
            let readAllRoutesAsync (client: HttpClient) (directoryVersion: DirectoryVersionServerTestHelpers.DirectoryVersionModel) =
                task {
                    use! get = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync client repositoryId directoryVersion.DirectoryVersionId

                    use! recursive =
                        DirectoryVersionServerTestHelpers.getDirectoryVersionsRecursiveResponseAsync client repositoryId directoryVersion.DirectoryVersionId

                    use! batch = DirectoryVersionServerTestHelpers.getByDirectoryIdsResponseAsync client repositoryId [ directoryVersion.DirectoryVersionId ]
                    use! zip = DirectoryVersionServerTestHelpers.getZipFileResponseAsync client repositoryId directoryVersion.DirectoryVersionId

                    use! sha256 =
                        DirectoryVersionServerTestHelpers.getBySha256HashResponseAsync
                            client
                            repositoryId
                            directoryVersion.DirectoryVersionId
                            directoryVersion.Sha256Hash

                    use! blake3 = DirectoryVersionServerTestHelpers.getByBlake3HashResponseAsync client repositoryId directoryVersion.Blake3Hash

                    let! answers =
                        [ get; recursive; batch; zip; sha256; blake3 ]
                        |> List.map answerOf
                        |> System.Threading.Tasks.Task.WhenAll

                    return answers
                }

            let routes =
                [
                    "get"
                    "getDirectoryVersionsRecursive"
                    "getByDirectoryIds"
                    "getZipFile"
                    "getBySha256Hash"
                    "getByBlake3Hash"
                ]

            let assertReadable (who: string) client directoryVersion =
                task {
                    let! answers = readAllRoutesAsync client directoryVersion

                    for route, (status, error) in List.zip routes (List.ofArray answers) do
                        // Direct ZIP serves only root DirectoryVersions; any other is missing there for everyone.
                        if route = "getZipFile" && directoryVersion.RelativePath <> "/" then
                            Assert.That((status, error), Is.EqualTo((HttpStatusCode.BadRequest, missingMessage)), $"{who}: /directory/{route}")
                        else
                            Assert.That(status, Is.EqualTo HttpStatusCode.OK, $"{who}: /directory/{route} {directoryVersion.RelativePath} {error}")
                }

            let assertMissing (who: string) client (directoryVersion: DirectoryVersionServerTestHelpers.DirectoryVersionModel) =
                task {
                    let! answers = readAllRoutesAsync client directoryVersion

                    let! neverCreated =
                        readAllRoutesAsync client (DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/never/" [])

                    for route, (hidden, absent) in List.zip routes (List.zip (List.ofArray answers) (List.ofArray neverCreated)) do
                        Assert.That(fst hidden, Is.EqualTo HttpStatusCode.BadRequest, $"{who}: /directory/{route} {directoryVersion.RelativePath}")

                        // A hash lookup names the prefix it was given, so only its wording, not the hash, can match.
                        if route = "getByBlake3Hash" then
                            Assert.That(snd hidden, Does.StartWith "No DirectoryVersion matched the supplied BLAKE3 hash prefix", $"{who}: /directory/{route}")
                        else
                            Assert.That(hidden, Is.EqualTo absent, $"{who}: /directory/{route} {directoryVersion.RelativePath}")
                            Assert.That(snd hidden, Is.EqualTo missingMessage, $"{who}: /directory/{route}")
                }

            for directoryVersion in [ leaf; middle; privateRoot ] do
                do! assertReadable "creator after the first private Save" creatorClient directoryVersion
                do! assertReadable "RepositoryAdmin" adminClient directoryVersion
                do! assertMissing "another contributor" outsiderClient directoryVersion

            // A public root that shares the middle subdirectory and adds one of its own, so its hash differs.
            let publicOnly = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/public/{Guid.NewGuid():N}/" []
            let publicRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ middle; publicOnly ]
            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId publicBranch publicRoot [ publicOnly; publicRoot ]

            for directoryVersion in [ leaf; middle; publicRoot ] do
                do! assertReadable "another contributor through the public root" outsiderClient directoryVersion

            do! assertMissing "another contributor, private root" outsiderClient privateRoot

            // A batch answers missing when any one entry is hidden, and opens when every entry is reachable.
            use! mixedBatch =
                DirectoryVersionServerTestHelpers.getByDirectoryIdsResponseAsync
                    outsiderClient
                    repositoryId
                    [ leaf.DirectoryVersionId; privateRoot.DirectoryVersionId ]

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError missingMessage mixedBatch

            use! sharedBatch =
                DirectoryVersionServerTestHelpers.getByDirectoryIdsResponseAsync
                    outsiderClient
                    repositoryId
                    [
                        leaf.DirectoryVersionId
                        middle.DirectoryVersionId
                        publicRoot.DirectoryVersionId
                        leaf.DirectoryVersionId
                    ]

            do! DirectoryVersionServerTestHelpers.assertOk sharedBatch
            let! shared = deserializeContent<GraceReturnValue<DirectoryVersionDto array>> sharedBatch
            Assert.That(shared.ReturnValue.Length, Is.EqualTo 4, "A batch keeps its duplicate entries.")

            do! DirectoryVersionServerTestHelpers.deleteBranchReferencesAsync repositoryId publicBranch.BranchId

            for directoryVersion in [ leaf; middle ] do
                do! assertMissing "another contributor after the public Branch is deleted" outsiderClient directoryVersion
                do! assertReadable "creator after the public Branch is deleted" creatorClient directoryVersion

            do! DirectoryVersionServerTestHelpers.deleteBranchReferencesAsync repositoryId privateBranch.BranchId

            for directoryVersion in [ leaf; middle; privateRoot ] do
                do! assertMissing "creator after the private Branch is deleted" creatorClient directoryVersion
                do! assertMissing "RepositoryAdmin after the private Branch is deleted" adminClient directoryVersion
        }

    /// Verifies deleted references do not authorize directory id, hash, recursive, or zip reads.
    [<Test>]
    member _.DeletedReferenceDirectoryReadsBehaveAsAbsentForRepositoryReader() =
        task {
            let! repositoryId, branch = DirectoryVersionServerTestHelpers.createPublicRepositoryBranchAsync "DirectoryDeletedReferenceReads"
            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId $"/deleted/{Guid.NewGuid():N}/" []

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ child ]

            do! DirectoryVersionServerTestHelpers.saveDirectoryVersionsAndReferenceAsync repositoryId branch root [ child; root ]

            let! activeGetResponse = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync Client repositoryId root.DirectoryVersionId
            do! DirectoryVersionServerTestHelpers.assertOk activeGetResponse

            let! activeHashResponse = DirectoryVersionServerTestHelpers.getBySha256HashResponseAsync Client repositoryId root.DirectoryVersionId root.Sha256Hash

            do! DirectoryVersionServerTestHelpers.assertOk activeHashResponse

            let! branchAfterSave = BranchServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(branchAfterSave.LatestSave.ReferenceId, Is.Not.EqualTo(ReferenceId.Empty))
            do! DirectoryVersionServerTestHelpers.deleteBranchReferencesAsync repositoryId branchAfterSave.BranchId

            let expectedMissing = DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist

            let! getResponse = DirectoryVersionServerTestHelpers.getDirectoryVersionResponseAsync Client repositoryId root.DirectoryVersionId

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing getResponse

            let! recursiveResponse = DirectoryVersionServerTestHelpers.getDirectoryVersionsRecursiveResponseAsync Client repositoryId root.DirectoryVersionId

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing recursiveResponse

            let! batchResponse = DirectoryVersionServerTestHelpers.getByDirectoryIdsResponseAsync Client repositoryId [ root.DirectoryVersionId ]

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing batchResponse

            let! zipResponse = DirectoryVersionServerTestHelpers.getZipFileResponseAsync Client repositoryId root.DirectoryVersionId

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing zipResponse

            let! deletedShaResponse = DirectoryVersionServerTestHelpers.getBySha256HashResponseAsync Client repositoryId root.DirectoryVersionId root.Sha256Hash

            do! DirectoryVersionServerTestHelpers.assertBadRequestGraceError expectedMissing deletedShaResponse

            let deletedBlakeLookup = $"{root.Blake3Hash}"

            let! deletedBlakeResponse = DirectoryVersionServerTestHelpers.getByBlake3HashResponseAsync Client repositoryId (Blake3Hash deletedBlakeLookup)

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    $"No DirectoryVersion matched the supplied BLAKE3 hash prefix '{deletedBlakeLookup}' in repository scope."
                    deletedBlakeResponse
        }

    /// Verifies hidden directory hashes are no-match-equivalent and hidden same-prefix roots do not create ambiguity.
    [<Test>]
    member _.DirectoryHashResolutionUsesVisibleCandidateSubsetOnly() =
        task {
            let creatorUserId = $"{Guid.NewGuid()}"
            let observerUserId = $"{Guid.NewGuid()}"
            let! repositoryId = BranchServerTestHelpers.createRepositoryAsync "DirectoryVisibleHashSubset"

            do! BranchServerTestHelpers.setRepositoryVisibilityAsync repositoryId "Public"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId creatorUserId "RepositoryContributor"
            do! BranchServerTestHelpers.grantRepositoryRoleAsync repositoryId observerUserId "RepositoryReader"

            use creatorClient = BranchServerTestHelpers.createClientWithUserId creatorUserId
            use observerClient = BranchServerTestHelpers.createClientWithUserId observerUserId

            let! observerBranches = BranchServerTestHelpers.getRepositoryBranchesWithClientAsync observerClient repositoryId
            let parentBranch = observerBranches |> Array.exactlyOne

            let! visibleBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"DirectoryVisibleHash{Guid.NewGuid():N}"
                    "Public"
                    "RepositoryOwned"

            let! hiddenBranchId =
                BranchServerTestHelpers.createBranchWithVisibilityAsync
                    creatorClient
                    repositoryId
                    parentBranch
                    $"DirectoryHiddenHash{Guid.NewGuid():N}"
                    "Private"
                    "ContributorOwned"

            let! visibleBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId visibleBranchId
            do! BranchServerTestHelpers.assertOk visibleBranchResponse
            let! visibleBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> visibleBranchResponse
            let visibleBranch = visibleBranchReturnValue.ReturnValue

            let! hiddenBranchResponse = BranchServerTestHelpers.getBranchResponseAsync creatorClient repositoryId hiddenBranchId
            do! BranchServerTestHelpers.assertOk hiddenBranchResponse
            let! hiddenBranchReturnValue = deserializeContent<GraceReturnValue<Branch.BranchDto>> hiddenBranchResponse
            let hiddenBranch = hiddenBranchReturnValue.ReturnValue

            let _visibleBlakeChild, _visibleBlakeRoot, hiddenBlakeChild, hiddenBlakeRoot, _hiddenBlakePrefix =
                BranchServerTestHelpers.createSameBlake3PrefixRootPair repositoryId "hidden-blake-only"

            // Use fixed RelativePaths so the same children share a prefix on every run.
            // Exclude the initial Promotion's empty root and every other DirectoryVersion saved below.
            let emptyRootHash = computeSha256ForDirectoryEntries Constants.RootDirectoryPath Seq.empty

            let visibleRoot, hiddenRoot, visibleReferenceRoot, hiddenReferenceRoot, sharedShaPrefix =
                DirectoryVersionServerTestHelpers.sameSha256PrefixDirectoryPairs repositoryId "visible-hidden-sha"
                |> Array.tryPick (fun (visible, hidden, prefix) ->
                    let publicRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ visible ]
                    let privateRoot = DirectoryVersionServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId "/" [ hidden ]

                    let hasOtherMatch =
                        [
                            emptyRootHash
                            publicRoot.Sha256Hash
                            privateRoot.Sha256Hash
                            hiddenBlakeChild.Sha256Hash
                            hiddenBlakeRoot.Sha256Hash
                        ]
                        |> List.exists (fun hash -> hash.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))

                    if visible.Sha256Hash = hidden.Sha256Hash || hasOtherMatch then
                        None
                    else
                        Some(visible, hidden, publicRoot, privateRoot, prefix))
                |> Option.defaultWith (fun () -> failwith "Could not isolate a SHA-256 prefix shared only by the visible and hidden children.")

            do!
                BranchServerTestHelpers.saveDirectoryVersionsAsync
                    repositoryId
                    [
                        visibleRoot
                        hiddenRoot
                        visibleReferenceRoot
                        hiddenReferenceRoot
                        hiddenBlakeChild
                        hiddenBlakeRoot
                    ]

            let! visibleReference =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    visibleBranch
                    visibleReferenceRoot.DirectoryVersionId
                    visibleReferenceRoot.Sha256Hash

            do! BranchServerTestHelpers.assertOk visibleReference

            let! hiddenReference =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    hiddenBranch
                    hiddenReferenceRoot.DirectoryVersionId
                    hiddenReferenceRoot.Sha256Hash

            do! BranchServerTestHelpers.assertOk hiddenReference

            let! hiddenBlakeReference =
                BranchServerTestHelpers.saveReferenceWithClientResponseAsync
                    creatorClient
                    repositoryId
                    hiddenBranch
                    hiddenBlakeRoot.DirectoryVersionId
                    hiddenBlakeRoot.Sha256Hash

            do! BranchServerTestHelpers.assertOk hiddenBlakeReference

            let! hiddenOnlyShaResponse =
                DirectoryVersionServerTestHelpers.getBySha256HashResponseAsync observerClient repositoryId hiddenRoot.DirectoryVersionId hiddenRoot.Sha256Hash

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist)
                    hiddenOnlyShaResponse

            let hiddenBlakeLookup = $"{hiddenBlakeRoot.Blake3Hash}"

            let! hiddenOnlyBlakeResponse =
                DirectoryVersionServerTestHelpers.getByBlake3HashResponseAsync observerClient repositoryId (Blake3Hash hiddenBlakeLookup)

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    $"No DirectoryVersion matched the supplied BLAKE3 hash prefix '{hiddenBlakeLookup}' in repository scope."
                    hiddenOnlyBlakeResponse

            let! visibleSharedPrefixResponse =
                DirectoryVersionServerTestHelpers.getBySha256HashResponseAsync
                    observerClient
                    repositoryId
                    visibleRoot.DirectoryVersionId
                    (Sha256Hash sharedShaPrefix)

            do! DirectoryVersionServerTestHelpers.assertOk visibleSharedPrefixResponse
            let! visibleSharedPrefix = deserializeContent<GraceReturnValue<DirectoryVersionServerTestHelpers.DirectoryVersionModel>> visibleSharedPrefixResponse

            DirectoryVersionServerTestHelpers.assertDirectoryVersion visibleRoot visibleSharedPrefix.ReturnValue
        }

    /// Verifies a rejected save names the DirectoryVersions entry and field that failed, and saves nothing from the request.
    [<Test>]
    member _.SaveDirectoryVersionsNamesTheEntryAndFieldOfAnEmptyRepositoryId() =
        task {
            let repositoryId = repositoryIds[2]
            let childId = Guid.NewGuid()
            let rootId = Guid.NewGuid()

            let child = DirectoryVersionServerTestHelpers.createDirectoryVersion childId repositoryId "src" []

            let root = DirectoryVersionServerTestHelpers.createDirectoryVersion rootId repositoryId "." [ child ]
            root.RepositoryId <- RepositoryId.Empty

            let! saveResponse =
                Client.PostAsync(
                    "/directory/saveDirectoryVersions",
                    createJsonContent (DirectoryVersionServerTestHelpers.saveParameters repositoryDefaultBranchIds[2] repositoryId [ child; root ])
                )

            let invalidRepositoryId = DirectoryVersionError.getErrorMessage DirectoryVersionError.InvalidRepositoryId

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    $"DirectoryVersions[1].RepositoryId (RelativePath \".\", DirectoryVersionId {rootId}): {invalidRepositoryId}"
                    saveResponse

            let! childResponse = Client.PostAsync("/directory/get", createJsonContent (DirectoryVersionServerTestHelpers.getParameters repositoryId childId))

            do!
                DirectoryVersionServerTestHelpers.assertBadRequestGraceError
                    (DirectoryVersionError.getErrorMessage DirectoryVersionError.DirectoryDoesNotExist)
                    childResponse
        }
