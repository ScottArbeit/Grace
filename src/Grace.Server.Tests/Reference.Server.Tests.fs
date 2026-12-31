namespace Grace.Server.Tests

open Grace.Server.Tests.Services
open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types
open Grace.Types.Common
open Microsoft.Azure.Cosmos
open NodaTime
open NUnit.Framework
open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// Groups route helpers for the hosted Reference ordering scenarios.
module ReferenceServerTestHelpers =

    /// Reads a response body and fails the test with it when the route did not return 200 OK.
    let private requireOkAsync (route: string) (response: HttpResponseMessage) =
        task {
            let! body = response.Content.ReadAsStringAsync()
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"POST {route}: {body}")
            return body
        }

    /// Gets one branch through the public branch route.
    let getBranchAsync (repositoryId: string) (branchId: string) =
        task {
            let parameters = Parameters.Branch.GetBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- branchId
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = Client.PostAsync("/branch/get", createJsonContent parameters)
            let! body = requireOkAsync "/branch/get" response

            return (deserialize<GraceReturnValue<Branch.BranchDto>> body).ReturnValue
        }

    /// Creates a child branch, waits until the branch route can read it, and returns it with the ReferenceId the test sent.
    /// When the parent branch has a based-on Reference, the server creates the child's Rebase Reference with that
    /// ReferenceId (Branch.Server.fs Create, Branch.Actor.fs BranchCommand.Create).
    let createBranchWithRebaseReferenceIdAsync (repositoryId: string) (parentBranch: Branch.BranchDto) =
        task {
            let branchId = Guid.NewGuid()
            let rebaseReferenceId = Guid.NewGuid()
            let parameters = Parameters.Branch.CreateBranchParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branchId}"
            parameters.BranchName <- $"ReferenceOrder{branchId:N}"
            parameters.ParentBranchId <- $"{parentBranch.BranchId}"
            parameters.ParentBranchName <- $"{parentBranch.BranchName}"
            parameters.ReferenceId <- rebaseReferenceId
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = Client.PostAsync("/branch/create", createJsonContent parameters)
            let! _ = requireOkAsync "/branch/create" response

            let timeoutAt = DateTime.UtcNow.AddSeconds(15.0)
            let mutable branch = None

            while branch.IsNone && DateTime.UtcNow < timeoutAt do
                let getParameters = Parameters.Branch.GetBranchParameters()
                getParameters.OwnerId <- ownerId
                getParameters.OrganizationId <- organizationId
                getParameters.RepositoryId <- repositoryId
                getParameters.BranchId <- $"{branchId}"
                getParameters.CorrelationId <- generateCorrelationId ()

                use! getResponse = Client.PostAsync("/branch/get", createJsonContent getParameters)

                if getResponse.StatusCode = HttpStatusCode.OK then
                    let! body = getResponse.Content.ReadAsStringAsync()

                    branch <- Some((deserialize<GraceReturnValue<Branch.BranchDto>> body).ReturnValue)
                else
                    do! Task.Delay(TimeSpan.FromMilliseconds(250.0))

            match branch with
            | Some branch -> return branch, rebaseReferenceId
            | None ->
                Assert.Fail($"Timed out waiting for branch {branchId} in repository {repositoryId}.")
                return Unchecked.defaultof<Branch.BranchDto>, rebaseReferenceId
        }

    /// Creates a child branch and waits until the branch route can read it.
    let createBranchAsync (repositoryId: string) (parentBranch: Branch.BranchDto) =
        task {
            let! branch, _ = createBranchWithRebaseReferenceIdAsync repositoryId parentBranch
            return branch
        }

    /// Creates one Reference through a public reference route and returns the ReferenceId the client chose.
    let createReferenceAsync (route: string) (repositoryId: string) (branch: Branch.BranchDto) =
        task {
            let referenceId = Guid.NewGuid()
            let parameters = Parameters.Branch.CreateReferenceParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branch.BranchId}"
            parameters.ReferenceId <- referenceId
            parameters.DirectoryVersionId <- branch.BasedOn.DirectoryId
            parameters.Sha256Hash <- branch.BasedOn.Sha256Hash
            parameters.Blake3Hash <- branch.BasedOn.Blake3Hash
            parameters.Message <- $"Issue 1237 newest-first {route}"
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = Client.PostAsync(route, createJsonContent parameters)
            let! _ = requireOkAsync route response
            return referenceId
        }

    /// Lists References through a bounded public list route; cancellationToken also bounds the request in flight.
    let listReferencesWithCancellationAsync (route: string) (repositoryId: string) (branchId: BranchId) (maxCount: int) (cancellationToken: CancellationToken) =
        task {
            let parameters = Parameters.Branch.GetReferencesParameters()
            parameters.OwnerId <- ownerId
            parameters.OrganizationId <- organizationId
            parameters.RepositoryId <- repositoryId
            parameters.BranchId <- $"{branchId}"
            parameters.MaxCount <- maxCount
            parameters.CorrelationId <- generateCorrelationId ()

            use! response = Client.PostAsync(route, createJsonContent parameters, cancellationToken)
            let! body = requireOkAsync route response

            return (deserialize<GraceReturnValue<Reference.ReferenceDto array>> body).ReturnValue
        }

    /// Names each ReferenceId by its label from `named`, in the given order; an ID not in `named` prints as "unlisted".
    /// The IDs themselves are never printed.
    let describeReferenceIds (named: (string * ReferenceId) array) (referenceIds: ReferenceId array) =
        referenceIds
        |> Array.map (fun referenceId ->
            match named |> Array.tryFind (fun (_, namedId) -> namedId = referenceId) with
            | Some(label, _) -> label
            | None -> "unlisted")
        |> String.concat ", "

    /// Writes the #1197 receipt for one bounded list request: the route, its MaxCount, and the labels of the References
    /// it returned, in the order returned.
    let writeBoundedListReceipt (scenario: string) (named: (string * ReferenceId) array) (route: string) (maxCount: int) (returned: ReferenceId array) =
        Common.writeProgressReceipt $"{scenario}: POST {route} MaxCount {maxCount} returned [{describeReferenceIds named returned}]"

    /// Lists References through a bounded public list route.
    let listReferencesAsync (route: string) (repositoryId: string) (branchId: BranchId) (maxCount: int) =
        listReferencesWithCancellationAsync route repositoryId branchId maxCount CancellationToken.None

    /// Lists the ReferenceIds a bounded public list route returns, in the route's output order.
    let listReferenceIdsAsync route repositoryId branchId maxCount =
        task {
            let! references = listReferencesAsync route repositoryId branchId maxCount

            return references |> Array.map (fun reference -> reference.ReferenceId)
        }

    /// Waits until an unbounded branch listing holds every expected Reference, so bounded reads test ordering rather than
    /// visibility, and returns the last listing, oldest first. One 15-second budget covers the polls, the delays between
    /// them, and any request still in flight, so a slow request can't overrun it.
    let waitForReferenceDtosAsync repositoryId branchId (expected: ReferenceId array) =
        task {
            use budget = new CancellationTokenSource(TimeSpan.FromSeconds(15.0))
            let mutable visible = Array.empty<Reference.ReferenceDto>

            let allVisible () =
                expected
                |> Array.forall (fun referenceId -> visible |> Array.exists (fun reference -> reference.ReferenceId = referenceId))

            try
                while not (allVisible ()) do
                    let! references = listReferencesWithCancellationAsync "/branch/getReferences" repositoryId branchId 100 budget.Token
                    visible <- references

                    if not (allVisible ()) then
                        do! Task.Delay(TimeSpan.FromMilliseconds(250.0), budget.Token)
            with :? OperationCanceledException when budget.IsCancellationRequested ->
                ()

            return visible
        }

    /// Waits as waitForReferenceDtosAsync does and returns the last listing's ReferenceIds, oldest first.
    let waitForReferencesAsync repositoryId branchId (expected: ReferenceId array) =
        task {
            let! references = waitForReferenceDtosAsync repositoryId branchId expected

            return references |> Array.map (fun reference -> reference.ReferenceId)
        }

/// Covers how hosted Reference list routes choose the newest References before applying their limit.
[<Parallelizable(ParallelScope.All)>]
type ReferenceServer() =

    /// Verifies bounded Reference lists keep the newest matching References, with branch, type, and limit filters intact.
    [<Test>]
    member _.BoundedReferenceListsReturnTheNewestMatchingReferences() =
        task {
            let repositoryId = repositoryIds[0]
            let! parentBranch = ReferenceServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = ReferenceServerTestHelpers.createBranchAsync repositoryId parentBranch
            let! siblingBranch = ReferenceServerTestHelpers.createBranchAsync repositoryId parentBranch

            // Created strictly in sequence, so each Reference's recorded creation time is later than the one before it.
            let! save1 = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId branch
            let! save2 = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId branch
            let! save3 = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId branch
            let! save4 = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId branch
            let! checkpoint = ReferenceServerTestHelpers.createReferenceAsync "/branch/checkpoint" repositoryId branch

            // Newest Reference in the same repository partition, on a different branch.
            let! siblingSave = ReferenceServerTestHelpers.createReferenceAsync "/branch/save" repositoryId siblingBranch

            let branchReferences = [| save1; save2; save3; save4; checkpoint |]

            let! visible = ReferenceServerTestHelpers.waitForReferencesAsync repositoryId branch.BranchId branchReferences
            let! siblingVisible = ReferenceServerTestHelpers.waitForReferencesAsync repositoryId siblingBranch.BranchId [| siblingSave |]

            let! newestTwo = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getReferences" repositoryId branch.BranchId 2
            let! newestTwoSaves = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getSaves" repositoryId branch.BranchId 2
            let! newestThreeSaves = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getSaves" repositoryId branch.BranchId 3
            let! newestCheckpoint = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getCheckpoints" repositoryId branch.BranchId 1
            let! newestSiblingReference = ReferenceServerTestHelpers.listReferenceIdsAsync "/branch/getReferences" repositoryId siblingBranch.BranchId 1

            // #1197 receipt: the References in creation order, then each bounded request and what it returned, in order.
            let named =
                [|
                    "save1", save1
                    "save2", save2
                    "save3", save3
                    "save4", save4
                    "checkpoint", checkpoint
                    "siblingSave", siblingSave
                |]

            let scenario = "bounded lists"
            let receipt = ReferenceServerTestHelpers.writeBoundedListReceipt scenario named

            Common.writeProgressReceipt
                $"{scenario}: created on main test branch, oldest first [{ReferenceServerTestHelpers.describeReferenceIds named branchReferences}]; then on sibling branch [{ReferenceServerTestHelpers.describeReferenceIds named [| siblingSave |]}]"

            receipt "/branch/getReferences" 2 newestTwo
            receipt "/branch/getSaves" 2 newestTwoSaves
            receipt "/branch/getSaves" 3 newestThreeSaves
            receipt "/branch/getCheckpoints" 1 newestCheckpoint

            ReferenceServerTestHelpers.writeBoundedListReceipt $"{scenario} (sibling branch)" named "/branch/getReferences" 1 newestSiblingReference

            Assert.Multiple(
                Action(fun () ->
                    // Every created Reference is visible, oldest first, and the sibling branch's Reference stays out.
                    Assert.That(
                        visible
                        |> Array.filter (fun referenceId -> Array.contains referenceId branchReferences),
                        Is.EqualTo(branchReferences)
                    )

                    Assert.That(visible, Does.Not.Contain(siblingSave))
                    Assert.That(siblingVisible, Does.Not.Contain(save4))

                    // The limit applies after choosing the newest; the routes still return the selected References oldest first.
                    Assert.That(newestTwo, Is.EqualTo([| save4; checkpoint |]), "getReferences MaxCount 2")
                    Assert.That(newestTwoSaves, Is.EqualTo([| save3; save4 |]), "getSaves MaxCount 2")
                    Assert.That(newestThreeSaves, Is.EqualTo([| save2; save3; save4 |]), "getSaves MaxCount 3")
                    Assert.That(newestCheckpoint, Is.EqualTo([| checkpoint |]), "getCheckpoints MaxCount 1")
                    Assert.That(newestSiblingReference, Is.EqualTo([| siblingSave |]), "sibling getReferences MaxCount 1"))
            )
        }

    /// Verifies bounded lists pick the newest References within one second, where stored timestamp text is out of order.
    ///
    /// Two References in one second, with chosen fractions, can't be produced reliably through the routes, so this test
    /// seeds Reference grain documents with chosen Created event timestamps straight into the hosted Cosmos container,
    /// serialized with Grace's JsonSerializerOptions (the same seam the size-diagnosis tests use). The seconds come from
    /// the Branch's own data, not the clock. It checks Cosmos's ordinal string ordering and STARTSWITH(…, false) through
    /// the real /branch/getReferences and /branch/getSaves routes. It does not measure request units or latency.
    [<Test>]
    member _.BoundedReferenceListsPickTheNewestReferencesWithinOneSecond() =
        task {
            let repositoryId = repositoryIds[0]
            let! parentBranch = ReferenceServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch, rebaseReferenceId = ReferenceServerTestHelpers.createBranchWithRebaseReferenceIdAsync repositoryId parentBranch

            // A Branch created from a parent with a based-on Reference gets a Rebase Reference with the ReferenceId this test
            // sent; with no based-on Reference there is none. Wait for that exact Reference on this Branch and read its
            // recorded time from the Branch's own listing, rather than trusting the Branch projection, which can still show
            // the parent's Reference while the server's query session hasn't seen the new one. Nothing below changes the
            // Branch, so the routes read only that Reference and the seeded documents.
            let! existing =
                if parentBranch.BasedOn.ReferenceId = ReferenceId.Empty then
                    Task.FromResult(Array.empty<Reference.ReferenceDto>)
                else
                    task {
                        let! listed = ReferenceServerTestHelpers.waitForReferenceDtosAsync repositoryId branch.BranchId [| rebaseReferenceId |]

                        let rebase =
                            listed
                            |> Array.filter (fun reference -> reference.ReferenceId = rebaseReferenceId)

                        if rebase.Length <> 1 then
                            Assert.Fail($"The Branch's Rebase Reference {rebaseReferenceId} was not listed on Branch {branch.BranchId}.")

                        Assert.That(rebase[0].ReferenceType, Is.EqualTo(ReferenceType.Rebase), "The Branch's own Reference is its Rebase Reference.")
                        return rebase
                    }

            // Seeded seconds start ten seconds after the Branch's newest recorded time, read once, so every seed is newer
            // than every Reference the Branch already has, whatever the clock says.
            let anchor =
                existing
                |> Array.map (fun reference -> reference.CreatedAt)
                |> Array.fold max branch.CreatedAt

            let boundarySecond = Instant.FromUnixTimeSeconds(anchor.ToUnixTimeSeconds() + 10L)
            let newestSecond = boundarySecond.Plus(Duration.FromSeconds(1L))
            let at (nanoseconds: int64) = boundarySecond.PlusNanoseconds(nanoseconds)

            use cosmos = AspireTestHost.createCosmosClient HostState.Value
            let container = cosmos.GetContainer(HostState.Value.CosmosDatabaseName, HostState.Value.CosmosContainerName)
            let partitionKey = $"{Guid.Parse repositoryId}"

            // Seeded ReferenceIds share 15 random bytes and differ only in the last, which Guid comparison reads last, so
            // their ID order is exactly the given rank. The ranks below follow neither the recorded-time order nor its
            // reverse, so ordering or selecting by ReferenceId instead of recorded time fails every time.
            let idPrefix = Guid.NewGuid().ToByteArray()

            let rankedId (rank: byte) =
                let bytes = Array.copy idPrefix
                bytes[15] <- rank
                Guid(bytes)

            /// Writes one Reference grain document, with the ReferenceId of the given rank, holding a Created event recorded
            /// at the given time.
            let seed (rank: byte) (referenceType: ReferenceType) (timestamp: Instant) =
                task {
                    let referenceId = rankedId rank

                    let created: Reference.ReferenceEvent =
                        {
                            Event =
                                Reference.ReferenceEventType.Created(
                                    referenceId,
                                    Guid.Parse ownerId,
                                    Guid.Parse organizationId,
                                    Guid.Parse repositoryId,
                                    branch.BranchId,
                                    branch.BasedOn.DirectoryId,
                                    branch.BasedOn.Sha256Hash,
                                    branch.BasedOn.Blake3Hash,
                                    referenceType,
                                    "Issue 1237 seeded boundary Reference",
                                    Seq.empty,
                                    System.Text.Json.Serialization.Skippable.Skip
                                )
                            Metadata =
                                {
                                    Timestamp = timestamp
                                    CorrelationId = generateCorrelationId ()
                                    Principal = "reference-ordering-seed"
                                    ClientType = None
                                    Properties = Dictionary<string, string>()
                                }
                        }

                    let document =
                        {|
                            id = $"{referenceId}"
                            PartitionKey = partitionKey
                            PartitionKey2 = Grace.Actors.Constants.StateName.Reference
                            PartitionKey3 = $"{referenceId:N}"
                            GrainType = Grace.Actors.Constants.StateName.Reference
                            State = [| created |]
                        |}

                    let! _ =
                        container.CreateItemAsync(
                            document,
                            PartitionKeyBuilder().Add(partitionKey).Add(document.PartitionKey2).Add(document.PartitionKey3).Build()
                        )

                    return referenceId
                }

            // Stored text, newest first by time, with B the boundary second and B+1 the newest second:
            // B+1.3Z, B+1Z, B.9Z, B.1234561Z, B.123456Z, B.12Z, B.1Z, BZ, B-1.5Z.
            // Ordinal text order instead puts each whole second and the shorter fractions first: B+1Z, B+1.3Z, BZ, B.9Z,
            // B.1Z, B.12Z, B.123456Z, B.1234561Z, B-1.5Z. So every limit below cuts inside a second whose text is out of
            // order: MaxCount 1 inside the newest second, and MaxCount 3 and 4 inside the boundary second.
            // ID ranks, oldest first by recorded time: 5, 1, 8, 3, 9, 2, 7, 4, 6.
            let! newestLater = seed 6uy ReferenceType.Save (newestSecond.Plus(Duration.FromMilliseconds(300L)))
            let! newestWhole = seed 4uy ReferenceType.Save newestSecond
            let! wholeSecond = seed 1uy ReferenceType.Save boundarySecond
            let! oneDigit = seed 8uy ReferenceType.Save (at 100_000_000L)
            let! twoDigits = seed 3uy ReferenceType.Save (at 120_000_000L)
            let! sixDigits = seed 9uy ReferenceType.Save (at 123_456_000L)
            let! sevenDigits = seed 2uy ReferenceType.Save (at 123_456_100L)
            let! checkpoint = seed 7uy ReferenceType.Checkpoint (at 900_000_000L)
            let! olderSecond = seed 5uy ReferenceType.Save (boundarySecond.Minus(Duration.FromMilliseconds(500L)))

            // Every Reference on the Branch, oldest first by recorded time: the Branch's own Reference first, then the seeds.
            let allOldestFirst =
                Array.append
                    (existing |> Array.map (fun reference -> reference.ReferenceId))
                    [|
                        olderSecond
                        wholeSecond
                        oneDigit
                        twoDigits
                        sixDigits
                        sevenDigits
                        checkpoint
                        newestWhole
                        newestLater
                    |]

            // The test's Cosmos client and the server's are separate sessions, and the emulator's default consistency is
            // Session, so the server is not guaranteed to read these writes at once. Wait until it lists them all.
            let! _ = ReferenceServerTestHelpers.waitForReferencesAsync repositoryId branch.BranchId allOldestFirst

            let list route maxCount = ReferenceServerTestHelpers.listReferenceIdsAsync route repositoryId branch.BranchId maxCount

            let! all = list "/branch/getReferences" 100
            let! references1 = list "/branch/getReferences" 1
            let! references2 = list "/branch/getReferences" 2
            let! references3 = list "/branch/getReferences" 3
            let! references4 = list "/branch/getReferences" 4
            let! saves1 = list "/branch/getSaves" 1
            let! saves2 = list "/branch/getSaves" 2
            let! saves3 = list "/branch/getSaves" 3
            let! saves4 = list "/branch/getSaves" 4

            // #1197 receipt: the References in recorded-time order with each seed's offset from the boundary second B,
            // then each bounded request and what it returned, in order.
            let named =
                Array.append
                    (existing |> Array.map (fun reference -> "branchRebase", reference.ReferenceId))
                    [|
                        "olderSecond(B-0.5s)", olderSecond
                        "wholeSecond(B)", wholeSecond
                        "oneDigit(B+.1)", oneDigit
                        "twoDigits(B+.12)", twoDigits
                        "sixDigits(B+.123456)", sixDigits
                        "sevenDigits(B+.1234561)", sevenDigits
                        "checkpoint(B+.9)", checkpoint
                        "newestWhole(B+1)", newestWhole
                        "newestLater(B+1.3)", newestLater
                    |]

            let scenario = "bounded lists within one second"
            let receipt = ReferenceServerTestHelpers.writeBoundedListReceipt scenario named

            Common.writeProgressReceipt $"{scenario}: oldest first by recorded time [{ReferenceServerTestHelpers.describeReferenceIds named allOldestFirst}]"

            receipt "/branch/getReferences" 100 all
            receipt "/branch/getReferences" 1 references1
            receipt "/branch/getReferences" 2 references2
            receipt "/branch/getReferences" 3 references3
            receipt "/branch/getReferences" 4 references4
            receipt "/branch/getSaves" 1 saves1
            receipt "/branch/getSaves" 2 saves2
            receipt "/branch/getSaves" 3 saves3
            receipt "/branch/getSaves" 4 saves4

            Assert.Multiple(
                Action(fun () ->
                    // The whole Branch, with the Branch's own Reference in its place, so no limit below can depend on timing.
                    Assert.That(all, Is.EqualTo(allOldestFirst), "getReferences MaxCount 100")

                    // Each route returns the newest References by recorded time, oldest first.
                    Assert.That(references1, Is.EqualTo([| newestLater |]), "getReferences MaxCount 1")
                    Assert.That(references2, Is.EqualTo([| newestWhole; newestLater |]), "getReferences MaxCount 2")

                    Assert.That(references3, Is.EqualTo([| checkpoint; newestWhole; newestLater |]), "getReferences MaxCount 3")

                    Assert.That(references4, Is.EqualTo([| sevenDigits; checkpoint; newestWhole; newestLater |]), "getReferences MaxCount 4")

                    Assert.That(saves1, Is.EqualTo([| newestLater |]), "getSaves MaxCount 1")
                    Assert.That(saves2, Is.EqualTo([| newestWhole; newestLater |]), "getSaves MaxCount 2")

                    Assert.That(saves3, Is.EqualTo([| sevenDigits; newestWhole; newestLater |]), "getSaves MaxCount 3")

                    Assert.That(saves4, Is.EqualTo([| sixDigits; sevenDigits; newestWhole; newestLater |]), "getSaves MaxCount 4"))
            )
        }

/// Runs the public Grace CLI as a separate process against the hosted server for the newest-first Reference scenario.
module ReferenceCliTestHelpers =

    /// One Grace CLI process run: its arguments, exit code, and output.
    type CliResult = { Arguments: string array; ExitCode: int; StandardOutput: string; StandardError: string }

    /// Runs the Release grace.dll in a working copy, with the token and server address set for that process only.
    let runGraceAsync (token: string) (workingDirectory: string) (arguments: string array) =
        task {
            let cliAssembly =
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))

            let startInfo = ProcessStartInfo("dotnet")
            startInfo.WorkingDirectory <- workingDirectory
            startInfo.RedirectStandardOutput <- true
            startInfo.RedirectStandardError <- true
            startInfo.UseShellExecute <- false

            startInfo.Environment[Constants.EnvironmentVariables.GraceToken] <- token

            startInfo.Environment[Constants.EnvironmentVariables.GraceServerUri] <- graceServerBaseAddress

            Grace.CLI.Tests.TestUserDirectory.addTo startInfo
            startInfo.ArgumentList.Add(cliAssembly)

            for argument in arguments do
                startInfo.ArgumentList.Add(argument)

            use cliProcess = new Process(StartInfo = startInfo)

            if not (cliProcess.Start()) then
                invalidOp "Grace CLI process did not start."

            let standardOutput = cliProcess.StandardOutput.ReadToEndAsync()
            let standardError = cliProcess.StandardError.ReadToEndAsync()
            use timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2.0))

            try
                do! cliProcess.WaitForExitAsync(timeout.Token)
            with :? OperationCanceledException ->
                cliProcess.Kill(entireProcessTree = true)
                invalidOp $"Grace CLI timed out: grace {String.Join(' ', arguments)}"

            let! output = standardOutput
            let! error = standardError
            return { Arguments = arguments; ExitCode = cliProcess.ExitCode; StandardOutput = output; StandardError = error }
        }

    /// Writes one command and its trimmed output to the test log, with the token removed.
    let report (token: string) (label: string) (result: CliResult) =
        let clean (text: string) =
            let redacted = text.Replace(token, "[redacted]").Trim()

            if redacted.Length > 4000 then
                redacted.Substring(0, 4000) + " [trimmed]"
            else
                redacted

        TestContext.Out.WriteLine($"[{label}] grace {String.Join(' ', result.Arguments)}")
        TestContext.Out.WriteLine($"[{label}] exit code {result.ExitCode}")
        TestContext.Out.WriteLine($"[{label}] stdout: {clean result.StandardOutput}")

        if not (String.IsNullOrWhiteSpace result.StandardError) then
            TestContext.Out.WriteLine($"[{label}] stderr: {clean result.StandardError}")

    /// Reads the branch ID and ReferenceIds, in output order, from `grace branch get-references|get-saves --output Json`.
    /// The CLI returns (BranchDto, ReferenceDto array); a JSON array and Item1/Item2 are both accepted.
    let parseReferenceList (output: string) =
        let start = output.IndexOf('{')
        let finish = output.LastIndexOf('}')

        if start < 0 || finish < start then
            invalidOp "The CLI printed no JSON document."

        use document = JsonDocument.Parse(output.Substring(start, finish - start + 1))
        let returnValue = document.RootElement.GetProperty("ReturnValue")

        let branch, references =
            if returnValue.ValueKind = JsonValueKind.Array then
                returnValue[0], returnValue[1]
            else
                returnValue.GetProperty("Item1"), returnValue.GetProperty("Item2")

        let branchId = branch.GetProperty("BranchId").GetGuid()

        let referenceIds =
            references.EnumerateArray()
            |> Seq.map (fun reference -> reference.GetProperty("ReferenceId").GetGuid())
            |> Seq.toArray

        branchId, referenceIds

    /// Runs one CLI command in a working copy, logs it, and requires it to succeed.
    let requireGraceAsync (token: string) (workingDirectory: string) (label: string) (arguments: string array) =
        task {
            let! result = runGraceAsync token workingDirectory arguments
            report token label result
            Assert.That(result.ExitCode, Is.Zero, $"[{label}] failed; its output is in the test log.")
            return result
        }

    /// Creates a personal access token for the CLI processes of one test.
    let createTokenRecordAsync () =
        task {
            let tokenParameters = Parameters.Auth.CreatePersonalAccessTokenParameters()
            tokenParameters.TokenName <- $"reference-cli-{Guid.NewGuid():N}"
            tokenParameters.CorrelationId <- generateCorrelationId ()
            use! tokenResponse = Client.PostAsync("/authenticate/token/create", createJsonContent tokenParameters)
            Assert.That(tokenResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK), "POST /authenticate/token/create")
            let! tokenBody = tokenResponse.Content.ReadAsStringAsync()

            return (deserialize<GraceReturnValue<PersonalAccessToken.PersonalAccessTokenCreated>> tokenBody).ReturnValue
        }

    /// Preserves the token-only result for existing callers.
    let createTokenAsync () =
        task {
            let! created = createTokenRecordAsync ()
            return created.Token
        }

    /// Revokes only the token created by this case, including when a CLI assertion fails.
    let revokeOnDispose (created: PersonalAccessToken.PersonalAccessTokenCreated) =
        { new IAsyncDisposable with
            member _.DisposeAsync() =
                ValueTask(
                    task {
                        let parameters = Parameters.Auth.RevokePersonalAccessTokenParameters()
                        parameters.TokenId <- created.Summary.TokenId
                        parameters.CorrelationId <- generateCorrelationId ()
                        use! response = Client.PostAsync("/authenticate/token/revoke", createJsonContent parameters)
                        response.EnsureSuccessStatusCode() |> ignore
                    }
                )
        }

    /// Saves an empty root directory on the branch, so `grace connect` has a Reference to start a working copy from.
    let saveEmptyRootAsync (repositoryId: string) (branch: Branch.BranchDto) =
        task {
            let initialRoot = BranchServerTestHelpers.createDirectoryVersion (Guid.NewGuid()) repositoryId (RelativePath ".") []
            do! BranchServerTestHelpers.saveDirectoryVersionsAsync repositoryId [ initialRoot ]
            use! seeded = BranchServerTestHelpers.saveReferenceResponseAsync repositoryId branch initialRoot.DirectoryVersionId initialRoot.Sha256Hash
            let! seededBody = seeded.Content.ReadAsStringAsync()
            Assert.That(seeded.IsSuccessStatusCode, Is.True, seededBody)
            let! seededBranch = ReferenceServerTestHelpers.getBranchAsync repositoryId $"{branch.BranchId}"
            Assert.That(seededBranch.LatestSave.DirectoryId, Is.EqualTo(initialRoot.DirectoryVersionId))
            return seededBranch.LatestSave.ReferenceId
        }

    /// Connects an empty working copy to one Reference of a branch with `grace connect`.
    let connectAsync (token: string) (workingDirectory: string) (repositoryId: string) (branch: Branch.BranchDto) (referenceId: ReferenceId) =
        task {
            let! _ =
                requireGraceAsync
                    token
                    workingDirectory
                    "connect"
                    [|
                        "connect"
                        "--owner-id"
                        ownerId
                        "--organization-id"
                        organizationId
                        "--repository-id"
                        repositoryId
                        "--branch-id"
                        $"{branch.BranchId}"
                        "--server-address"
                        graceServerBaseAddress
                        "--reference-id"
                        $"{referenceId}"
                    |]

            ()
        }

    /// Creates a uniquely named temporary folder for one working copy.
    let createWorkingCopy () = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"grace-reference-cli-{Guid.NewGuid():N}")).FullName

    /// Deletes a working copy, leaving it only if something still holds a file in it.
    let deleteWorkingCopy (path: string) =
        try
            Directory.Delete(path, true)
        with
        | :? IOException
        | :? UnauthorizedAccessException -> ()

/// Covers saves and bounded Reference lists through the public Grace CLI, run as a separate process.
type ReferenceCliServer() =

    /// Reads the parent Promotion and the child's Rebase back from the server after each CLI process exits.
    [<TestCase("Normal")>]
    [<TestCase("Verbose")>]
    [<TestCase("Json")>]
    [<TestCase("Minimal")>]
    [<TestCase("Silent")>]
    member _.CliPromotePersistsParentPromotionAndChildRebase(format: string) =
        task {
            let repositoryId = repositoryIds[0]
            let! main = BranchServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! parent = ReferenceServerTestHelpers.createBranchAsync repositoryId main
            let! _ = ReferenceCliTestHelpers.saveEmptyRootAsync repositoryId parent
            let! seeded = BranchServerTestHelpers.getBranchAsync repositoryId $"{parent.BranchId}"
            let! receiving = BranchServerTestHelpers.assignLatestSaveAsync repositoryId seeded
            let! child, seed = ReferenceServerTestHelpers.createBranchWithRebaseReferenceIdAsync repositoryId receiving
            Assert.That(child.BasedOn.ReferenceId, Is.EqualTo(receiving.LatestPromotion.ReferenceId))

            let! created = ReferenceCliTestHelpers.createTokenRecordAsync ()
            use _cleanup = ReferenceCliTestHelpers.revokeOnDispose created
            let token = created.Token
            let copy = ReferenceCliTestHelpers.createWorkingCopy ()

            try
                do! ReferenceCliTestHelpers.connectAsync token copy repositoryId child seed
                let run = ReferenceCliTestHelpers.requireGraceAsync token copy
                let promotionId = Guid.NewGuid()
                File.WriteAllText(Path.Combine(copy, "promote.txt"), $"{format} {promotionId}")
                let! _ = run "commit" [| "branch"; "commit"; "--message"; "Prepare Promote"; "--output"; "Json" |]
                let! source = BranchServerTestHelpers.getBranchAsync repositoryId $"{child.BranchId}"
                let root = source.LatestCommit.DirectoryId
                Assert.That(root, Is.Not.EqualTo(DirectoryVersionId.Empty))
                Assert.That(root, Is.Not.EqualTo(receiving.LatestPromotion.DirectoryId))

                let! result =
                    run
                        $"promote {format}"
                        [|
                            "branch"
                            "promote"
                            "-m"
                            "text"
                            "--reference-id"
                            $"{promotionId}"
                            "--output"
                            format
                        |]

                let output = result.StandardOutput

                match format with
                | "Json" ->
                    use document = JsonDocument.Parse(output)
                    let json = document.RootElement
                    Assert.That(json.GetProperty("ReturnValue").GetString(), Is.EqualTo("Branch command succeeded."))

                    let returned =
                        json.GetProperty("Properties").EnumerateArray()
                        |> Seq.filter (fun property -> property.GetProperty("Key").GetString() = "ReferenceId")
                        |> Seq.exactlyOne

                    Assert.That(returned.GetProperty("Value").GetGuid(), Is.EqualTo(promotionId))
                | "Minimal"
                | "Silent" -> Assert.That(output, Is.Empty)
                | "Normal" ->
                    Assert.That(output, Does.Contain("Exit code: 0."))
                    Assert.That(output, Does.Not.Contain("Finished:"))
                    Assert.That(output, Does.Not.Contain("Properties:"))
                | "Verbose" ->
                    Assert.That(output, Does.Contain("Exit code: 0. Finished:"))
                    Assert.That(output, Does.Contain("EventTime:"))
                    Assert.That(output, Does.Contain("CorrelationId:"))
                    Assert.That(output, Does.Contain("Properties:"))
                    Assert.That(output, Does.Contain($"\"ReferenceId\": \"{promotionId}\""))
                | _ -> Assert.Fail($"Unexpected output mode {format}.")

                let! updatedParent = BranchServerTestHelpers.getBranchAsync repositoryId $"{parent.BranchId}"
                let! promotion = BranchServerTestHelpers.getReferenceAsync repositoryId parent.BranchId promotionId
                Assert.That(updatedParent.LatestPromotion.ReferenceId, Is.EqualTo(promotionId))
                Assert.That(promotion.ReferenceId, Is.EqualTo(promotionId))
                Assert.That(promotion.BranchId, Is.EqualTo(parent.BranchId))
                Assert.That(promotion.ReferenceType, Is.EqualTo(ReferenceType.Promotion))
                Assert.That(promotion.DirectoryId, Is.EqualTo(root))

                let rebaseId = Grace.CLI.Command.Branch.buildPromotionRebaseReferenceId promotionId
                let! updatedChild = BranchServerTestHelpers.getBranchAsync repositoryId $"{child.BranchId}"
                let! rebase = BranchServerTestHelpers.getReferenceAsync repositoryId child.BranchId rebaseId
                Assert.That(updatedChild.BasedOn.ReferenceId, Is.EqualTo(promotionId))
                Assert.That(rebase.ReferenceId, Is.EqualTo(rebaseId))
                Assert.That(rebase.BranchId, Is.EqualTo(child.BranchId))
                Assert.That(rebase.ReferenceType, Is.EqualTo(ReferenceType.Rebase))
                Assert.That(rebase.DirectoryId, Is.EqualTo(root))
                Assert.That(rebase.Links |> Seq.contains (ReferenceLinkType.BasedOn promotionId), Is.True)
            finally
                ReferenceCliTestHelpers.deleteWorkingCopy copy
        }

    /// Verifies `grace branch get-references` and `grace branch get-saves` with --max-count return the newest References,
    /// oldest first, for References created in sequence by real `grace branch save` and `grace branch checkpoint` commands.
    [<Test>]
    member _.CliBoundedReferenceListsReturnTheNewestReferencesOldestFirst() =
        task {
            let repositoryId = repositoryIds[0]
            let! parentBranch = ReferenceServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = ReferenceServerTestHelpers.createBranchAsync repositoryId parentBranch

            let! seededReferenceId = ReferenceCliTestHelpers.saveEmptyRootAsync repositoryId branch
            let! token = ReferenceCliTestHelpers.createTokenAsync ()
            let copy = ReferenceCliTestHelpers.createWorkingCopy ()

            try
                let run = ReferenceCliTestHelpers.requireGraceAsync token copy
                do! ReferenceCliTestHelpers.connectAsync token copy repositoryId branch seededReferenceId

                /// Changes the working copy and creates one Reference with `grace branch save` or `grace branch checkpoint`.
                let create (kind: string) (index: int) =
                    task {
                        let referenceId = Guid.NewGuid()
                        File.WriteAllText(Path.Combine(copy, $"{kind}-{index}.txt"), $"Issue 1237 CLI {kind} {index}")

                        let! _ =
                            run
                                $"{kind} {index}"
                                [|
                                    "branch"
                                    kind
                                    "--reference-id"
                                    $"{referenceId}"
                                    "--message"
                                    $"Issue 1237 CLI {kind} {index}"
                                |]

                        return referenceId
                    }

                // Created strictly in sequence, each by its own CLI process, so each recorded creation time is later.
                let! save1 = create "save" 1
                let! save2 = create "save" 2
                let! save3 = create "save" 3
                let! save4 = create "save" 4
                let! checkpoint = create "checkpoint" 5

                let created = [| save1; save2; save3; save4; checkpoint |]

                let! visible = ReferenceServerTestHelpers.waitForReferencesAsync repositoryId branch.BranchId created

                /// Lists the branch's References with one bounded CLI command and returns their IDs in output order.
                let list (subcommand: string) (maxCount: int) =
                    task {
                        let label = $"{subcommand} --max-count {maxCount}"

                        let! result = run label [| "branch"; subcommand; "--max-count"; $"{maxCount}"; "--output"; "Json" |]

                        let listedBranchId, referenceIds = ReferenceCliTestHelpers.parseReferenceList result.StandardOutput
                        Assert.That(listedBranchId, Is.EqualTo(branch.BranchId), $"[{label}] listed another branch")
                        return referenceIds
                    }

                let! references1 = list "get-references" 1
                let! references2 = list "get-references" 2
                let! references3 = list "get-references" 3
                let! saves1 = list "get-saves" 1
                let! saves2 = list "get-saves" 2
                let! saves3 = list "get-saves" 3

                let cases =
                    [
                        "get-references --max-count 1", [| checkpoint |], references1
                        "get-references --max-count 2", [| save4; checkpoint |], references2
                        "get-references --max-count 3", [| save3; save4; checkpoint |], references3
                        "get-saves --max-count 1", [| save4 |], saves1
                        "get-saves --max-count 2", [| save3; save4 |], saves2
                        "get-saves --max-count 3", [| save2; save3; save4 |], saves3
                    ]

                for name, expected, actual in cases do
                    let verdict = if actual = expected then "PASS" else "FAIL"
                    let expectedIds = String.Join(", ", expected)
                    let actualIds = String.Join(", ", actual)
                    TestContext.Out.WriteLine($"[case] {verdict} {name}: expected [{expectedIds}] actual [{actualIds}]")

                Assert.Multiple(
                    Action(fun () ->
                        // Every CLI-created Reference is visible on the branch, in creation order.
                        Assert.That(visible |> Array.filter (fun referenceId -> Array.contains referenceId created), Is.EqualTo(created))

                        // The limit applies after choosing the newest; each command still returns its References oldest first.
                        for name, expected, actual in cases do
                            Assert.That(actual, Is.EqualTo(expected), name))
                )
            finally
                ReferenceCliTestHelpers.deleteWorkingCopy copy
        }

    /// Issue #1639: every quiet output mode saves a changed file, leaves nothing for the next save to send again, and
    /// prints only what the mode promises. A second working copy then connects to the last Reference and must receive
    /// every file, which it can only do if each save really uploaded its content.
    [<Test>]
    member _.CliQuietOutputModesSaveChangedFiles() =
        task {
            let repositoryId = repositoryIds[0]
            let! parentBranch = ReferenceServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = ReferenceServerTestHelpers.createBranchAsync repositoryId parentBranch
            let! seededReferenceId = ReferenceCliTestHelpers.saveEmptyRootAsync repositoryId branch
            let! token = ReferenceCliTestHelpers.createTokenAsync ()
            let copy = ReferenceCliTestHelpers.createWorkingCopy ()
            let received = ReferenceCliTestHelpers.createWorkingCopy ()

            try
                let run = ReferenceCliTestHelpers.requireGraceAsync token copy
                do! ReferenceCliTestHelpers.connectAsync token copy repositoryId branch seededReferenceId

                let saved = Dictionary<string, string>()
                let mutable lastReferenceId = ReferenceId.Empty

                for kind in [ "save"; "checkpoint"; "commit" ] do
                    for outputMode in [ "Json"; "Minimal"; "Silent" ] do
                        let label = $"{kind} --output {outputMode}"
                        // Each file is in a new folder, because adding a folder takes its own path through the save.
                        let relativePath = Path.Combine($"{kind}-{outputMode}", "file.txt")
                        let content = $"Issue 1639 {label}"

                        Directory.CreateDirectory(Path.Combine(copy, $"{kind}-{outputMode}")) |> ignore

                        File.WriteAllText(Path.Combine(copy, relativePath), content)
                        saved[relativePath] <- content
                        lastReferenceId <- Guid.NewGuid()

                        let! result =
                            run
                                label
                                [|
                                    "branch"
                                    kind
                                    "--reference-id"
                                    $"{lastReferenceId}"
                                    "--message"
                                    content
                                    "--output"
                                    outputMode
                                |]

                        if outputMode = "Json" then
                            // Parsing the whole of stdout fails if anything but the JSON document was printed.
                            use document = JsonDocument.Parse(result.StandardOutput)

                            Assert.That(document.RootElement.GetProperty("ReturnValue").ValueKind, Is.EqualTo(JsonValueKind.String), label)
                        else
                            Assert.That(result.StandardOutput.Trim(), Is.Empty, label)

                        let! scan = run $"scan after {label}" [| "maintenance"; "scan"; "--output"; "Json" |]

                        use scanned = JsonDocument.Parse(scan.StandardOutput)

                        Assert.That(
                            scanned.RootElement.GetProperty("ReturnValue").GetProperty("Differences").GetArrayLength(),
                            Is.Zero,
                            $"{label} left changes that the next save would send again."
                        )

                do! ReferenceCliTestHelpers.connectAsync token received repositoryId branch lastReferenceId

                for KeyValue(relativePath, content) in saved do
                    Assert.That(File.ReadAllText(Path.Combine(received, relativePath)), Is.EqualTo(content), relativePath)

                TestContext.Out.WriteLine($"[case] PASS a second working copy received all {saved.Count} files saved in quiet output modes")
            finally
                ReferenceCliTestHelpers.deleteWorkingCopy copy
                ReferenceCliTestHelpers.deleteWorkingCopy received
        }

/// Exercises the running CLI across a real interruption without stopping the shared server.
[<NonParallelizable>]
module WatchOutageServerTests =
    open Microsoft.AspNetCore.Builder
    open Microsoft.AspNetCore.Hosting
    open Microsoft.AspNetCore.Http
    open Microsoft.Extensions.Logging
    open System.Collections.Concurrent
    open System.Linq

    /// Forwards only this Watch process to the hosted server. Abort the active SSE stream and refuse new requests while offline.
    type private WatchEndpoint(server: Uri) =
        let builder = WebApplication.CreateBuilder()

        do
            if not server.IsLoopback then
                invalidOp "Watch requires a loopback test server."

            builder.Logging.ClearProviders() |> ignore
            builder.WebHost.UseUrls("http://127.0.0.1:0") |> ignore

        let app = builder.Build()
        let client = new HttpClient(new HttpClientHandler(AllowAutoRedirect = false, UseCookies = false, UseProxy = false), Timeout = Timeout.InfiniteTimeSpan)
        let attempts = ConcurrentQueue<TimeSpan>()
        let notifications = ConcurrentQueue<Guid>()
        let events = ConcurrentQueue<Reference.ReferenceReplayEventDto>()
        let observationErrors = ConcurrentQueue<string>()

        /// A SignalR frame can carry unrelated invocations with primitive arguments.
        let observeFrame (record: string) =
            try
                use document = JsonDocument.Parse(record)
                let message = document.RootElement

                if message.ValueKind = JsonValueKind.Object then
                    match message.TryGetProperty("target"), message.TryGetProperty("arguments") with
                    | (true, methodName), (true, arguments) when
                        methodName.ValueKind = JsonValueKind.String
                        && String.Equals(methodName.GetString(), "NotifyCurrentBranchReference", StringComparison.OrdinalIgnoreCase)
                        && arguments.ValueKind = JsonValueKind.Array
                        ->
                        for argument in arguments.EnumerateArray() do
                            if argument.ValueKind = JsonValueKind.Object then
                                for field in argument.EnumerateObject() do
                                    if
                                        field.Name.Equals("ReferenceId", StringComparison.OrdinalIgnoreCase)
                                        && field.Value.ValueKind = JsonValueKind.String
                                    then
                                        match field.Value.TryGetGuid() with
                                        | true, id -> notifications.Enqueue(id)
                                        | _ -> observationErrors.Enqueue("Invalid notification ReferenceId")
                    | _ -> ()
            with :? JsonException ->
                observationErrors.Enqueue("Invalid SignalR JSON")

        let offline = Stopwatch()
        let gate = obj ()
        let mutable stream: HttpContext option = None

        /// Relay each SSE line immediately and retain only the ReferenceId of a current-branch wake.
        let relay (ctx: HttpContext) (response: HttpResponseMessage) =
            task {
                let ct = ctx.RequestAborted
                use! body = response.Content.ReadAsStreamAsync(ct)
                use reader = new StreamReader(body)
                do! ctx.Response.StartAsync(ct)
                let mutable reading = true

                while reading do
                    let! line = reader.ReadLineAsync(ct)

                    if isNull line then
                        reading <- false
                    else
                        if
                            line.StartsWith("data:")
                            && line.Contains("NotifyCurrentBranchReference", StringComparison.OrdinalIgnoreCase)
                        then
                            for record in line.Substring(5).Split(char 30, StringSplitOptions.RemoveEmptyEntries) do
                                observeFrame record

                        do! ctx.Response.WriteAsync(line + "\n", ct)
            }

        /// Keep the original request body and credentials, and let each HTTP connection manage its own framing.
        let forward (ctx: HttpContext) =
            task {
                let req = ctx.Request

                let blocked =
                    lock gate (fun () ->
                        if offline.IsRunning && req.Path.Value = "/notifications/negotiate" then
                            attempts.Enqueue(offline.Elapsed)

                        offline.IsRunning)

                if blocked then
                    ctx.Response.StatusCode <- 503
                else
                    let url =
                        server.GetLeftPart(UriPartial.Authority)
                        + req.Path.ToUriComponent()
                        + req.QueryString.ToUriComponent()

                    use request = new HttpRequestMessage(HttpMethod(req.Method), url)

                    if req.ContentLength.HasValue || req.Headers.ContainsKey("Transfer-Encoding") then
                        request.Content <- new StreamContent(req.Body)

                    for pair in req.Headers do
                        match pair.Key.ToLowerInvariant() with
                        | "host"
                        | "transfer-encoding"
                        | "connection" -> ()
                        | _ ->
                            if
                                not (request.Headers.TryAddWithoutValidation(pair.Key, pair.Value.ToArray()))
                                && not (isNull request.Content)
                            then
                                request.Content.Headers.TryAddWithoutValidation(pair.Key, pair.Value.ToArray())
                                |> ignore

                    let replay = req.Path.Value.Equals("/branch/replayReferenceEvents", StringComparison.OrdinalIgnoreCase)

                    if replay then
                        request.Headers.AcceptEncoding.Clear()

                    let ct = ctx.RequestAborted
                    use! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    ctx.Response.StatusCode <- int response.StatusCode

                    for header in Seq.append response.Headers response.Content.Headers do
                        match header.Key.ToLowerInvariant() with
                        | "transfer-encoding"
                        | "connection" -> ()
                        | _ -> ctx.Response.Headers[header.Key] <- Microsoft.Extensions.Primitives.StringValues(Seq.toArray header.Value)

                    if
                        req.Path.Value = "/notifications"
                        && req.Method = "GET"
                        && response.IsSuccessStatusCode
                    then
                        lock gate (fun () -> stream <- Some ctx)

                        try
                            do! relay ctx response
                        finally
                            lock gate (fun () ->
                                if stream |> Option.exists (fun active -> obj.ReferenceEquals(active, ctx)) then
                                    stream <- None)
                    else
                        if replay && response.IsSuccessStatusCode then
                            let! bytes = response.Content.ReadAsByteArrayAsync(ct)

                            try
                                let result = deserialize<GraceReturnValue<Reference.ReferenceReplayDto>>(System.Text.Encoding.UTF8.GetString(bytes))

                                for event in result.ReturnValue.Events do
                                    events.Enqueue(event)
                            with ex ->
                                observationErrors.Enqueue(ex.GetType().Name)

                        do! response.Content.CopyToAsync(ctx.Response.Body, ct)
            }

        do
            app.Run(RequestDelegate(fun ctx -> forward ctx :> Task))
            app.StartAsync().GetAwaiter().GetResult()

        /// Only Watch receives this address.
        member _.Address = Seq.exactlyOne app.Urls
        /// Record the real negotiate requests that failed during the outage.
        member _.Attempts = attempts.ToArray()
        /// Check the actual hub payload independently of file convergence.
        member _.Received id = notifications |> Seq.contains id

        /// Count every replay delivery, including duplicates that leave identical file contents.
        member _.Events = events.ToArray()
        /// A parsing failure must fail the observation without disrupting the connection.
        member _.Errors = observationErrors.ToArray()

        /// Start timing at the loss of the already established connection.
        member _.Disconnect(reset: unit -> unit) =
            let active =
                lock gate (fun () ->
                    let current = stream |> Option.defaultWith (fun () -> failwith "No active Watch stream.")
                    reset ()
                    offline.Start()
                    current)

            active.Abort()

        /// Admit new requests and start a single deadline for both files.
        member _.Restore() =
            lock gate (fun () ->
                offline.Stop()
                Stopwatch.StartNew())

        interface IDisposable with
            member _.Dispose() =
                client.Dispose()
                app.DisposeAsync().AsTask().GetAwaiter().GetResult()

    /// A missed Commit must replay before a fresh Commit can wake Watch, with both files present within one minute of restoration.
    [<Test>]
    let WatchReplaysMissedCommitAndReceivesNextCommitAfterTwoMinuteOutage () =
        task {
            let repositoryId = repositoryIds[0]
            let! parent = ReferenceServerTestHelpers.getBranchAsync repositoryId repositoryDefaultBranchIds[0]
            let! branch = ReferenceServerTestHelpers.createBranchAsync repositoryId parent
            let! seed = ReferenceCliTestHelpers.saveEmptyRootAsync repositoryId branch
            let! token = ReferenceCliTestHelpers.createTokenAsync ()
            let watched = ReferenceCliTestHelpers.createWorkingCopy ()
            let publisher = ReferenceCliTestHelpers.createWorkingCopy ()

            try
                for copy in [ watched; publisher ] do
                    do! ReferenceCliTestHelpers.connectAsync token copy repositoryId branch seed

                use endpoint = new WatchEndpoint(Uri(graceServerBaseAddress))

                let info =
                    ProcessStartInfo("dotnet", WorkingDirectory = watched, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true)

                Grace.CLI.Tests.TestUserDirectory.addTo info
                info.Environment[Constants.EnvironmentVariables.GraceToken] <- token
                info.Environment[Constants.EnvironmentVariables.GraceServerUri] <- endpoint.Address

                info.ArgumentList.Add(
                    Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Grace.CLI", "bin", "Release", "net11.0", "grace.dll"))
                )

                for arg in [ "watch"; "--output"; "Verbose" ] do
                    info.ArgumentList.Add(arg)

                use watch = new Process(StartInfo = info)
                let messages = ConcurrentQueue<string>()

                let tail = ConcurrentQueue<string>()

                /// Strip terminal escapes before redacting credentials and complete URLs, including signed queries.
                let sanitize (text: string) =
                    let clean = System.Text.RegularExpressions.Regex.Replace(text, "\x1B\\[[0-?]*[ -/]*[@-~]", "").Replace(token, "[redacted]")

                    let safe =
                        System.Text.RegularExpressions.Regex.Replace(
                            clean,
                            @"(?i)https?://\S+|(?:authorization|bearer|token|password|sig=|sharedaccesskey).*",
                            "[redacted]"
                        )

                    safe.Substring(0, min 240 safe.Length)

                /// Bound the diagnostic tail independently of the status assertions.
                let observe (line: DataReceivedEventArgs) =
                    if not (isNull line.Data) then
                        let text = sanitize line.Data
                        tail.Enqueue(text)

                        while tail.Count > 16 do
                            tail.TryDequeue() |> ignore

                        for fragment in
                            [
                                "Starting timer."
                                "SignalR connection reconnecting"
                                "SignalR connection reconnected"
                            ] do
                            if text.Contains(fragment) then
                                messages.Enqueue(fragment)

                watch.OutputDataReceived.Add observe
                watch.ErrorDataReceived.Add observe

                /// Wait on a shared clock so publishing and file delivery count against the same limit.
                let wait (timer: Stopwatch) (seconds: float) (label: string) ready =
                    task {
                        let mutable observed = false

                        while timer.Elapsed.TotalSeconds < seconds && not watch.HasExited && not observed do
                            observed <- ready ()

                            if not observed then
                                do! Task.Delay(50)

                        Assert.That(watch.HasExited, Is.False, label)
                        Assert.That(observed && timer.Elapsed.TotalSeconds <= seconds, Is.True, label)
                        TestContext.Progress.WriteLine($"{label} at {timer.Elapsed.TotalSeconds:F3}s")
                    }

                /// Publish a distinct file and ReferenceId from the direct working copy.
                let commit (name: string) =
                    task {
                        let id = Guid.NewGuid()
                        File.WriteAllText(Path.Combine(publisher, name), string id)

                        let! result =
                            ReferenceCliTestHelpers.runGraceAsync token publisher [| "branch"; "commit"; "--reference-id"; string id; "--message"; name |]

                        if result.ExitCode <> 0 then
                            for line in
                                (result.StandardOutput + result.StandardError).Split('\n')
                                |> Seq.rev
                                |> Seq.truncate 8
                                |> Seq.rev do
                                TestContext.Progress.WriteLine(sanitize line)

                        Assert.That(result.ExitCode, Is.Zero, name)
                        return id
                    }

                /// Require the exact bytes rather than just the creation of a file.
                let arrived (name: string) (id: Guid) =
                    let path = Path.Combine(watched, name)

                    try
                        File.ReadAllText(path) = string id
                    with :? IOException ->
                        false

                // Count creations and atomic replacements separately from replay delivery. Changed can fire several times per write.
                use files = new FileSystemWatcher(watched, "*.txt", NotifyFilter = NotifyFilters.FileName)
                let arrivals = ConcurrentQueue<string>()
                let errors = ConcurrentQueue<string>()
                files.Created.Add(fun e -> arrivals.Enqueue(e.Name))
                files.Renamed.Add(fun e -> arrivals.Enqueue(e.Name))
                files.Error.Add(fun e -> errors.Enqueue(e.GetException().GetType().Name))
                files.EnableRaisingEvents <- true
                let db = Path.Combine(watched, Constants.GraceConfigDirectory, Constants.GraceLocalStateDbFileName)

                /// Wait for Watch to persist the exact root and cursor supplied by replay, without opening a writer.
                let acknowledged (event: Reference.ReferenceReplayEventDto) =
                    try
                        let options =
                            Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(
                                DataSource = db,
                                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                                DefaultTimeout = 1,
                                Pooling = false
                            )

                        use connection = new Microsoft.Data.Sqlite.SqliteConnection(options.ToString())
                        connection.Open()
                        use query = connection.CreateCommand()
                        query.CommandTimeout <- 1

                        query.CommandText <-
                            "SELECT root_directory_version_id, event_cursor FROM remote_reference_boundaries WHERE repository_id = $repo AND branch_id = $branch"

                        query.Parameters.AddWithValue("$repo", repositoryId) |> ignore
                        query.Parameters.AddWithValue("$branch", string branch.BranchId) |> ignore
                        use row = query.ExecuteReader()

                        row.Read()
                        && Guid.Parse(row.GetString(0)) = event.Reference.DirectoryId
                        && row.GetString(1) = event.EventCursor
                        && not (String.IsNullOrWhiteSpace event.EventCursor)
                    with :? Microsoft.Data.Sqlite.SqliteException as ex when ex.SqliteErrorCode = 5 || ex.SqliteErrorCode = 6 ->
                        false

                /// Watch may receive the same Commit again before it saves the cursor.
                let deliveriesFor id = endpoint.Events |> Array.filter (fun e -> e.Reference.ReferenceId = id)

                /// Record the count as soon as the saved root and cursor match this Commit.
                let waitForCursor timer seconds label id =
                    task {
                        let mutable count = 0

                        do!
                            wait timer seconds label (fun () ->
                                match deliveriesFor id |> Array.tryHead with
                                | Some event when acknowledged event ->
                                    count <- (deliveriesFor id).Length
                                    true
                                | _ -> false)

                        TestContext.Progress.WriteLine($"{label} ReferenceId={id} deliveries={count}")
                        return count
                    }

                /// Require one file arrival and no more deliveries after Watch saved the cursor.
                let verify name id (count: int) =
                    let deliveries = deliveriesFor id
                    Assert.That(deliveries.Length, Is.EqualTo(count), $"Replay count for {name} ({id})")
                    Assert.That(arrivals |> Seq.filter ((=) name) |> Seq.length, Is.EqualTo(1), $"File arrivals for {name}")
                    TestContext.Progress.WriteLine($"{name} ReferenceId={id} root={deliveries[0].Reference.DirectoryId} cursor={deliveries[0].EventCursor}")
                    deliveries[0].EventCursor

                Assert.That(watch.Start(), Is.True)
                let mutable passed = false

                try
                    watch.BeginOutputReadLine()
                    watch.BeginErrorReadLine()
                    do! wait (Stopwatch.StartNew()) 60.0 "Watch startup" (fun () -> messages |> Seq.contains "Starting timer.")
                    let! control = commit "control.txt"
                    do! wait (Stopwatch.StartNew()) 45.0 "Connected control" (fun () -> endpoint.Received control && arrived "control.txt" control)
                    let! controlCount = waitForCursor (Stopwatch.StartNew()) 10.0 "Control cursor" control
                    endpoint.Disconnect(messages.Clear)
                    let outage = Stopwatch.StartNew()
                    let! missed = commit "during.txt"
                    Assert.That(outage.Elapsed.TotalSeconds, Is.LessThan(120.0))

                    while outage.Elapsed.TotalSeconds < 120.0 do
                        do! Task.Delay(50)

                    Assert.That(watch.HasExited, Is.False)
                    Assert.That(File.Exists(Path.Combine(watched, "during.txt")), Is.False)
                    Assert.That(messages, Does.Contain("SignalR connection reconnecting"))
                    let attempts = endpoint.Attempts
                    let times = String.Join(", ", attempts)
                    TestContext.Progress.WriteLine($"Disconnected for {outage.Elapsed}. SignalR connection reconnecting. Failed negotiations at {times}.")
                    Assert.That(attempts.Length, Is.GreaterThanOrEqualTo(5))
                    let gaps = attempts |> Array.pairwise |> Array.map (fun (a, b) -> (b - a).TotalSeconds)
                    Assert.That(gaps |> Array.pairwise |> Array.forall (fun (a, b) -> b > a), Is.True, times)
                    Assert.That(Array.last gaps - gaps[0], Is.GreaterThan(30.0), times)
                    messages.Clear()
                    let recovery = endpoint.Restore()
                    do! wait recovery 60.0 "Automatic reconnect" (fun () -> messages |> Seq.contains "SignalR connection reconnected")
                    do! wait recovery 60.0 "Missed Commit replay" (fun () -> arrived "during.txt" missed)
                    let! missedCount = waitForCursor recovery 60.0 "Missed Commit cursor" missed
                    let missedWrite = File.GetLastWriteTimeUtc(Path.Combine(watched, "during.txt"))
                    let! next = commit "after.txt"

                    do!
                        wait recovery 60.0 "Fresh Commit notification and file" (fun () ->
                            endpoint.Received next
                            && arrived "after.txt" next
                            && arrived "during.txt" missed)

                    let! nextCount = waitForCursor recovery 60.0 "Fresh Commit cursor" next
                    // Keep observing after acceptance so a queued second application cannot pass on equal bytes alone.
                    do! Task.Delay(2000)
                    Assert.That(watch.HasExited, Is.False)
                    do! wait (Stopwatch.StartNew()) 10.0 "Fresh Commit cursor retained" (fun () -> acknowledged ((deliveriesFor next)[0]))
                    Assert.That(File.GetLastWriteTimeUtc(Path.Combine(watched, "during.txt")), Is.EqualTo(missedWrite))
                    Assert.That(errors, Is.Empty)
                    Assert.That(endpoint.Errors, Is.Empty)

                    let cursors =
                        [
                            verify "control.txt" control controlCount
                            verify "during.txt" missed missedCount
                            verify "after.txt" next nextCount
                        ]

                    Assert.That(cursors, Is.Unique)
                    passed <- true
                finally
                    let exited = watch.HasExited

                    if not passed then
                        let status = if exited then string watch.ExitCode else "still running"
                        TestContext.Progress.WriteLine($"Watch before teardown={status}")

                    try
                        if not exited then
                            watch.Kill(true)

                        if not (watch.WaitForExit(10000)) then
                            failwith "Watch did not exit within ten seconds."
                    with ex when not passed ->
                        TestContext.Progress.WriteLine($"Watch cleanup failed: {ex.GetType().Name}")

                    if not passed then
                        let status = if watch.HasExited then string watch.ExitCode else "still running"
                        let times = String.Join(", ", endpoint.Attempts)
                        TestContext.Progress.WriteLine($"Watch exit after teardown={status}, failed negotiations={times}")

                        for e in endpoint.Events do
                            TestContext.Progress.WriteLine($"Replay {e.Reference.ReferenceId} cursor={e.EventCursor}")

                        for line in tail do
                            TestContext.Progress.WriteLine(line)
            finally
                ReferenceCliTestHelpers.deleteWorkingCopy watched
                ReferenceCliTestHelpers.deleteWorkingCopy publisher
        }
