namespace Grace.Server.Unit.Tests

open Grace.Server
open Grace.Shared.Parameters.Approval
open Grace.Shared.Utilities
open Grace.Types.Webhooks
open NUnit.Framework
open System
open System.IO
open System.Text

/// Exercises the policy handlers with in-memory JSON requests and the policy store.
[<NonParallelizable>]
type ApprovalPolicyTimeoutTests() =

    /// Update starts with a saved policy in the same scope as the request.
    let prepareWrite verb timeout =
        let parameters =
            CreateApprovalPolicyParameters(
                RepositoryId = string (Guid.NewGuid()),
                TargetBranchId = string (Guid.NewGuid()),
                Name = "release",
                Subject = "promotion",
                RequiredResponder = "maintainer",
                TimeoutSeconds = timeout
            )

        let scope = ApprovalCommon.scopeFromPolicyParameters parameters

        let handler =
            if verb = "update" then
                let id = Guid.NewGuid()
                parameters.ApprovalPolicyId <- string id

                ApprovalStore.upsertPolicy { ApprovalPolicy.Default with ApprovalPolicyId = id; Version = 1; Scope = scope }
                |> ignore

                ApprovalPolicy.Update
            else
                ApprovalPolicy.Create

        let policies () =
            ApprovalStore.listPolicies scope true
            |> Seq.toArray

        let context = EntityNotFoundAnswers.createContext []
        context.Request.Method <- "POST"
        context.Request.ContentType <- "application/json"
        context.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes(serialize parameters))
        let write () = EntityNotFoundAnswers.run handler context
        write, policies

    /// Remove policies written by each test, including unexpected writes on failure.
    [<TearDown>]
    member _.ClearPolicies() = ApprovalStore.clearForTests ()

    /// A refused create must leave no policy, and a refused update must preserve the saved version.
    [<TestCase("create", 0)>]
    [<TestCase("create", -5)>]
    [<TestCase("update", 0)>]
    [<TestCase("update", -5)>]
    member _.RejectsNonpositiveTimeoutWithoutSaving(verb, seconds: int) =
        task {
            let write, policies = prepareWrite verb (Nullable seconds)
            let before = policies ()
            let! answer = write ()
            Assert.That(answer.Status, Is.EqualTo(400), answer.Body)
            Assert.That(EntityNotFoundAnswers.messageOf answer.Body, Does.Contain("TimeoutSeconds"))
            Assert.That(policies (), Is.EqualTo(before))
        }

    /// Omitting the timeout leaves the policy unlimited. A one-second timeout must survive the write.
    [<TestCase("create", false)>]
    [<TestCase("create", true)>]
    [<TestCase("update", false)>]
    [<TestCase("update", true)>]
    member _.SavesOptionalTimeout(verb, limited) =
        task {
            let expected = if limited then Some 1 else None
            let write, policies = prepareWrite verb (Option.toNullable expected)
            let! answer = write ()
            Assert.That(answer.Status, Is.EqualTo(200), answer.Body)
            let saved = policies () |> Array.exactlyOne
            Assert.That(saved.TimeoutSeconds, Is.EqualTo(expected))
            Assert.That(saved.Version, Is.EqualTo(if verb = "update" then 2 else 1))
        }
