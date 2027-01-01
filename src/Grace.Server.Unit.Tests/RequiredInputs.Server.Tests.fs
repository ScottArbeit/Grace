namespace Grace.Server.Tests

open System
open Grace.Server
open Grace.Shared.Parameters.Validation
open Grace.Shared.Parameters.WorkItem
open Grace.Shared.Validation.Errors
open Grace.Shared.Validation.Utilities
open NUnit.Framework

/// Exercises caller decisions using only in-memory parameters.
type RequiredInputTests() =
    /// A valid WorkItem cannot make an omitted link destination valid.
    [<TestCase("")>]
    [<TestCase(null: string)>]
    member _.MissingLinkDestinationsNameTheirOwnField(value: string) =
        let item = Guid.NewGuid().ToString()
        let reference = LinkReferenceParameters(WorkItemId = item, ReferenceId = value)
        let promotion = LinkPromotionSetParameters(WorkItemId = item, PromotionSetId = value)
        let artifact = LinkArtifactParameters(WorkItemId = item, ArtifactId = value)

        let errors =
            [
                WorkItem.validateLinkReferenceParameters reference
                WorkItem.validateLinkPromotionSetParameters promotion
                WorkItem.validateLinkArtifactParameters artifact
            ]
            |> List.map (fun checks -> (getFirstError checks).Result)

        Assert.That(
            errors,
            Is.EqualTo(
                [
                    Some WorkItemError.InvalidReferenceId
                    Some WorkItemError.InvalidPromotionSetId
                    Some WorkItemError.InvalidArtifactId
                ]
            )
        )

    /// Validate both IDs before looking up the existing ValidationSet.
    [<Test>]
    member _.UpdateChecksTheSetBeforeTheTargetBranch() =
        let parameters = UpdateValidationSetParameters()
        let setId, branchId = Guid.NewGuid(), Guid.NewGuid()

        Assert.That(
            RequiredInputs.validationSetUpdateIds parameters,
            Is.EqualTo(Error ValidationSetError.InvalidValidationSetId: Result<Guid * Guid, ValidationSetError>)
        )

        parameters.ValidationSetId <- string setId

        Assert.That(
            RequiredInputs.validationSetUpdateIds parameters,
            Is.EqualTo(Error ValidationSetError.InvalidTargetBranchId: Result<Guid * Guid, ValidationSetError>)
        )

        parameters.TargetBranchId <- string branchId
        Assert.That(RequiredInputs.validationSetUpdateIds parameters, Is.EqualTo(Ok(setId, branchId): Result<Guid * Guid, ValidationSetError>))

    /// Optional selectors may be absent elsewhere, but a required read must report its own error.
    [<Test>]
    member _.RequiredReadIdRejectsMissingAndEmptyValues() =
        let error = BranchError.InvalidReferenceId

        for value in [ null; ""; " "; string Guid.Empty; "invalid" ] do
            Assert.That((RequiredInputs.validateId value error).Result, Is.EqualTo(Error error: Result<unit, BranchError>))

        let id = Guid.NewGuid()
        Assert.That(RequiredInputs.parseId (string id) error, Is.EqualTo(Ok id: Result<Guid, BranchError>))

    /// Both batch reads use the shared lookup limit but report different missing fields.
    [<Test>]
    member _.NullLookupListsReportTheirOwnField() =
        for error in
            [
                RepositoryError.ReferenceIdsAreRequired
                RepositoryError.BranchIdsAreRequired
            ] do
            match Repository.validateLookupIds null error with
            | Error message -> Assert.That(message, Is.EqualTo(RepositoryError.getErrorMessage error))
            | Ok _ -> Assert.Fail("A null ID list cannot be queried.")

    /// The batch reads each requested ID in order, even when the single-ID selector is absent.
    [<Test>]
    member _.BatchReadsUseOnlyDirectoryIds() =
        task {
            let a, b = Guid.NewGuid(), Guid.NewGuid()
            let ids = [| a; b; a |]

            for selector in [ None; Some(string (Guid.NewGuid())) ] do
                let parameters = Grace.Shared.Parameters.DirectoryVersion.GetByDirectoryIdsParameters()
                parameters.DirectoryIds.AddRange(ids)
                selector |> Option.iter (fun value -> parameters.DirectoryVersionId <- value)
                let reads = ResizeArray<Guid>()

                /// Record each lookup and distinguish successive results for the same ID.
                let read id =
                    reads.Add(id)
                    System.Threading.Tasks.Task.FromResult { Grace.Types.DirectoryVersion.DirectoryVersionDto.Default with RecursiveSize = int64 reads.Count }

                let! results = Grace.Server.DirectoryVersion.readBatch parameters read
                Assert.That(reads, Is.EqualTo(ids))
                Assert.That(results |> Seq.map (fun result -> result.RecursiveSize) |> Seq.toArray, Is.EqualTo([| 1L; 2L; 3L |]))
        }
