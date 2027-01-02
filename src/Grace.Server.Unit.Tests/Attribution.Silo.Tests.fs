namespace Grace.Server.Tests

open Grace.Actors.Interfaces
open Grace.Server
open Grace.Server.Security
open Grace.Server.Unit.Tests
open Grace.Shared
open Grace.Types.Artifact
open Grace.Types.Common
open Grace.Types.Review
open Grace.Types.Validation
open Microsoft.AspNetCore.Authentication
open Microsoft.Extensions.Logging.Abstractions
open NUnit.Framework
open Orleans
open System
open System.Collections.Generic
open System.Security.Claims
open System.Threading.Tasks

/// Read the committed JSON, not the DTO handed to the actor or the activation's cached state.
[<NonParallelizable>]
type AttributionStorageTests() =
    /// Each scenario must keep the caller distinct from the unrelated event metadata principal.
    [<Test; Category(ActorTestHarness.InProcessGrains); Explicit(ActorTestHarness.InProcessGrainsOnly)>]
    member _.CommandsPreserveAttributionInStoredEvents() =
        task {
            use! silo = InProcessSilo.Start(TimeSpan.FromMinutes 2.)
            let factory = silo.GrainFactory

            /// Require the command to succeed before looking at the stored event.
            let send (operation: Task<GraceResult<'T>>) =
                task {
                    match! operation with
                    | Ok _ -> ()
                    | Error error -> Assert.Fail(error.Error)
                }

            /// Use distinct correlation IDs so no operation can be mistaken for a retry.
            let metadata () = EventMetadata.New (string (Guid.NewGuid())) "test-dispatcher"

            /// Save the four commands and compare the identities read from storage with the expected caller.
            let verify (principal: ClaimsPrincipal) (expected: string) =
                task {
                    let id = Guid.NewGuid()
                    let artifact = factory.GetGrain<IArtifactActor> id
                    let validationSet = factory.GetGrain<IValidationSetActor> id
                    let result = factory.GetGrain<IValidationResultActor> id
                    let review = factory.GetGrain<IReviewActor> id

                    let create = Attribution.createArtifact principal { ArtifactMetadata.Default with ArtifactId = id }
                    do! send (artifact.Handle create (metadata ()))

                    let created =
                        silo.Storage.Stored<List<ArtifactEvent>>(artifact.GetGrainId()).Value
                        |> Seq.exactlyOne

                    Assert.That(created.CreatedBy, Is.EqualTo(expected), "Artifact.CreatedBy")

                    let! savedArtifact = artifact.Get "read-artifact"
                    Assert.That(savedArtifact.Value.CreatedBy, Is.EqualTo(expected), "Artifact.Get")

                    let define = Attribution.createValidationSet principal { ValidationSetDto.Default with ValidationSetId = id }
                    do! send (validationSet.Handle define (metadata ()))

                    let defined =
                        silo.Storage.Stored<List<ValidationSetEvent>>(validationSet.GetGrainId()).Value
                        |> Seq.exactlyOne

                    match defined.Event with
                    | ValidationSetEventType.Created dto -> Assert.That(dto.CreatedBy, Is.EqualTo(expected), "ValidationSet.CreatedBy")
                    | _ -> Assert.Fail("Expected ValidationSet creation.")

                    let! savedSet = validationSet.Get "read-set"
                    Assert.That(savedSet.Value.CreatedBy, Is.EqualTo(expected), "ValidationSet.Get")

                    let record = Attribution.recordValidationResult principal { ValidationResultDto.Default with ValidationResultId = id }
                    do! send (result.Handle record (metadata ()))

                    let recorded =
                        silo.Storage.Stored<List<ValidationResultEvent>>(result.GetGrainId()).Value
                        |> Seq.exactlyOne

                    let (ValidationResultEventType.Recorded dto) = recorded.Event
                    Assert.That(dto.OnBehalfOf, Is.EqualTo([ UserId expected ]), "ValidationResult.OnBehalfOf")

                    // The read projection also includes the event principal.
                    let! savedResult = result.Get "read-result"
                    Assert.That(savedResult.Value.OnBehalfOf, Does.Contain(expected), "ValidationResult.Get")

                    let finding =
                        {
                            FindingId = Guid.NewGuid()
                            Severity = FindingSeverity.Info
                            Category = FindingCategory.Tests
                            Description = "Example"
                            Rationale = ""
                            RequiredActionType = ""
                            EvidenceReferences = []
                            ResolutionState = FindingResolutionState.Open
                            ResolvedBy = None
                            ResolvedAt = None
                            ResolutionNote = None
                        }

                    let notes = { ReviewNotes.Default with ReviewNotesId = id; Findings = [ finding ] }
                    do! send (review.Handle (ReviewCommand.UpsertNotes notes) (metadata ()))
                    let resolve = Attribution.resolveFinding principal finding.FindingId FindingResolutionState.Approved None
                    do! send (review.Handle resolve (metadata ()))
                    let saved = silo.Storage.Stored<List<ReviewEvent>>(review.GetGrainId()).Value

                    match (Seq.last saved).Event with
                    | ReviewEventType.FindingResolved(findingId, _, actor, _) ->
                        Assert.That(findingId, Is.EqualTo(finding.FindingId))
                        Assert.That(actor, Is.EqualTo(expected), "FindingResolved")
                    | _ -> Assert.Fail("Expected a saved resolution.")

                    // GetNotes loses ReviewNotes fields in the Orleans reply (ActorMessageSerializationTests.knownLosses).
                    // Replay the committed events in a fresh actor to check the stored resolver independently.
                    let document = StoredGrainDocument<List<ReviewEvent>>(box, unbox, fun () -> List<ReviewEvent>())
                    document.Document <- Some(box saved)
                    let reloaded = Grace.Actors.Review.ReviewActor(document.Activate())
                    ActorTestHarness.attachGrain reloaded (review.GetGrainId()) factory ignore
                    do! reloaded.OnActivateAsync System.Threading.CancellationToken.None
                    let! updated = (reloaded :> IReviewActor).GetNotes "read"
                    Assert.That(updated.Value.Findings.Head.ResolvedBy, Is.EqualTo(Some(UserId expected)), "Finding.ResolvedBy")
                }

            do!
                ActorTestHarness.withActorContext factory (fun () ->
                    task {
                        let mapped = Claim(PrincipalMapper.GraceUserIdClaim, "example-person")
                        // Start after validation. Neither projection needs a token, permissions or group membership.
                        let claims =
                            PersonalAccessTokenAuth.toAuthenticationClaims { TokenId = Guid.NewGuid(); UserId = "pat-person"; Claims = []; GroupIds = [] }

                        let pat = ClaimsPrincipal(ClaimsIdentity(claims, PersonalAccessTokenAuth.SchemeName))
                        Assert.That(pat.Identity.Name, Is.Null)
                        do! verify pat "pat-person"

                        let subject = ClaimsPrincipal(ClaimsIdentity([| Claim("sub", "sign-in-person") |], "Bearer"))
                        let transform = GraceClaimsTransformation(NullLogger<GraceClaimsTransformation>.Instance) :> IClaimsTransformation
                        let! signIn = transform.TransformAsync subject
                        Assert.That(signIn.Identity.Name, Is.Null)
                        do! verify signIn "sign-in-person"

                        do! verify (ClaimsPrincipal(ClaimsIdentity([| mapped; Claim(ClaimTypes.Name, "Example Name") |]))) "Example Name"
                        do! verify (ClaimsPrincipal(ClaimsIdentity([| mapped; Claim(ClaimTypes.Name, " ") |]))) "example-person"
                        do! verify (ClaimsPrincipal(ClaimsIdentity([| Claim(ClaimTypes.Name, "Name Only") |]))) "Name Only"
                        do! verify null Constants.GraceSystemUser
                    }
                    :> Task)
        }
