namespace Grace.Server.Tests

open Grace.Shared
open Grace.Shared.Utilities
open Grace.Types.Common
open Grace.Types.Owner
open NUnit.Framework
open System.Net.Http

/// Covers slop scenarios.
[<TestFixture>]
type Slop() =
    // Slop guard: if OwnerDto.Class or response shape changes, this breaks.
    /// Verifies the owner get returns owner DTO class scenario.
    [<Test; Category("Slop")>]
    member _.OwnerGetReturnsOwnerDtoClass() =
        task {
            let parameters = Parameters.Owner.GetOwnerParameters()
            parameters.OwnerId <- Services.ownerId
            parameters.CorrelationId <- generateCorrelationId ()

            let! response = Services.Client.PostAsync("/owner/get", createJsonContent parameters)
            response.EnsureSuccessStatusCode() |> ignore

            let! payload = deserializeContent<GraceReturnValue<OwnerDto>> response
            Assert.That(payload.ReturnValue.Class, Is.EqualTo(nameof OwnerDto))
        }
