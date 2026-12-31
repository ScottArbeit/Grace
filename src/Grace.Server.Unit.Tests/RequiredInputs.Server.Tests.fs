namespace Grace.Server.Tests

open System
open Grace.Server
open Grace.Shared.Parameters.Repository
open Grace.Shared.Validation.Errors
open NUnit.Framework

/// Exercises caller decisions using only in-memory parameters.
type RequiredInputTests() =
    /// Optional selectors may be absent elsewhere, but a required read must report its own error.
    [<Test>]
    member _.RequiredReadIdRejectsMissingAndEmptyValues() =
        let error = BranchError.InvalidReferenceId

        for value in [ null; ""; " "; string Guid.Empty; "invalid" ] do
            Assert.That((RequiredInputs.validateId value error).Result, Is.EqualTo(Error error: Result<unit, BranchError>))

        let id = Guid.NewGuid()
        Assert.That(RequiredInputs.parseId (string id) error, Is.EqualTo(Ok id: Result<Guid, BranchError>))

    /// Missing lists must produce the caller's error before either list is inspected.
    [<Test>]
    member _.NullReferenceIdsReportTheRequiredList() =
        let parameters = GetReferencesByReferenceIdParameters(ReferenceIds = null)
        Assert.That(RequiredInputs.referenceIdError parameters, Is.EqualTo(Some(RepositoryError.getErrorMessage RepositoryError.ReferenceIdsAreRequired)))

    /// A null sequence cannot be materialized to count the Branches.
    [<Test>]
    member _.NullBranchIdsReportTheRequiredList() =
        let parameters = GetBranchesByBranchIdParameters(BranchIds = null)

        match RequiredInputs.branchIds parameters with
        | Error error -> Assert.That(error, Is.EqualTo(RepositoryError.BranchIdsAreRequired))
        | Ok _ -> Assert.Fail("Expected BranchIdsAreRequired.")

    /// Keep list order and duplicate IDs and distinguish an invalid element from a missing list.
    [<Test>]
    member _.PresentListsKeepTheirExistingMeaning() =
        let a, b = Guid.NewGuid(), Guid.NewGuid()
        let ids = [| a; b; a |]
        let references = GetReferencesByReferenceIdParameters(ReferenceIds = ids)
        Assert.That(RequiredInputs.referenceIdError references, Is.EqualTo(None: string option))
        references.ReferenceIds <- [| a; Guid.Empty |]
        Assert.That(RequiredInputs.referenceIdError references, Is.EqualTo(Some(ReferenceError.getErrorMessage ReferenceError.InvalidReferenceId)))

        match RequiredInputs.branchIds (GetBranchesByBranchIdParameters(BranchIds = ids)) with
        | Ok branches -> Assert.That(branches, Is.EqualTo(ids))
        | Error _ -> Assert.Fail("Expected the Branch IDs in request order.")
